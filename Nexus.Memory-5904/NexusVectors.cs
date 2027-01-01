using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Memory;

public sealed class NexusVectorEntry
{
    public string Key { get; set; } = "";
    public string Hash { get; set; } = "";
    public float[] Vector { get; set; } = Array.Empty<float>();
}

sealed class NexusVectorFile
{
    public int Version { get; set; } = 1;
    public string Model { get; set; } = "";
    public List<NexusVectorEntry> Entries { get; set; } = new();
}

/// <summary>
/// 可选的向量缓存：默认关闭，只有用户显式配置 OpenAI 兼容 embeddings 接口后才工作。
/// 只对新记录编码一次并缓存，失败自动回退 BM25，绝不影响主流程。
/// </summary>
public sealed class NexusVectors
{
    readonly string path;
    readonly Dictionary<string, NexusVectorEntry> entries = new(StringComparer.Ordinal);
    readonly Dictionary<string, float[]> queryCache = new(StringComparer.Ordinal);
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(90) };
    readonly object gate = new();
    readonly JsonSerializerOptions json = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public string LastError { get; private set; } = "";
    public DateTime LastRun { get; private set; }
    public int IndexedCount { get { lock (gate) return entries.Count; } }
    public string LastModel { get; private set; } = "";

    public NexusVectors(string root)
    {
        path = Path.Combine(root, "vectors.json");
        Load();
    }

    void Load()
    {
        try
        {
            if (!File.Exists(path)) return;
            NexusVectorFile? file = JsonSerializer.Deserialize<NexusVectorFile>(File.ReadAllText(path), json);
            if (file?.Entries == null) return;
            foreach (NexusVectorEntry entry in file.Entries)
                if (!string.IsNullOrWhiteSpace(entry.Key) && entry.Vector.Length > 0)
                    entries[entry.Key] = entry;
            LastModel = file.Model ?? "";
        }
        catch { }
    }

    public void Save()
    {
        try
        {
            lock (gate)
            {
                var file = new NexusVectorFile
                {
                    Model = LastModel,
                    Entries = entries.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToList()
                };
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(file, json), new UTF8Encoding(false));
                File.Move(tmp, path, true);
            }
        }
        catch { }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            queryCache.Clear();
        }
        LastError = "";
        Save();
    }

    public Dictionary<string, float[]> Snapshot()
    {
        lock (gate)
            return entries.ToDictionary(x => x.Key, x => x.Value.Vector, StringComparer.Ordinal);
    }

    public bool IsConfigured(MemoryNexusConfig config) =>
        config.EnableVector
        && !string.IsNullOrWhiteSpace(config.EmbeddingEndpoint)
        && !string.IsNullOrWhiteSpace(config.EmbeddingModel);

    public async Task<int> EnsureAsync(IReadOnlyList<NexusRecord> records, MemoryNexusConfig config,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured(config)) { LastError = "未配置向量接口"; return 0; }
        var pending = new List<NexusRecord>();
        lock (gate)
        {
            foreach (NexusRecord record in records)
            {
                if (record.Archived) continue;
                string text = BuildText(record);
                if (text.Length < 12) continue;
                string hash = Hash(text);
                if (entries.TryGetValue(record.Id, out NexusVectorEntry? entry) && entry.Hash == hash)
                    continue;
                pending.Add(record);
            }
        }
        if (pending.Count == 0) { LastError = ""; LastRun = DateTime.Now; return 0; }

        int done = 0;
        int batchSize = Math.Clamp(config.EmbeddingBatchSize, 1, 128);
        for (int offset = 0; offset < pending.Count; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<NexusRecord> batch = pending.Skip(offset).Take(batchSize).ToList();
            List<string> texts = batch.Select(BuildText).ToList();
            try
            {
                List<float[]>? vectors = await RequestAsync(texts, config, cancellationToken).ConfigureAwait(false);
                if (vectors == null || vectors.Count != batch.Count)
                {
                    LastError = "向量接口返回数量不匹配";
                    break;
                }
                lock (gate)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        entries[batch[i].Id] = new NexusVectorEntry
                        {
                            Key = batch[i].Id,
                            Hash = Hash(texts[i]),
                            Vector = Normalize(vectors[i])
                        };
                    }
                    LastModel = config.EmbeddingModel;
                }
                done += batch.Count;
                LastError = "";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                LastError = e.Message.Length > 200 ? e.Message[..200] : e.Message;
                break;
            }
        }
        LastRun = DateTime.Now;
        if (done > 0) Save();
        return done;
    }

    public async Task<float[]?> EmbedQueryAsync(string query, MemoryNexusConfig config,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured(config) || string.IsNullOrWhiteSpace(query)) return null;
        string key = Hash(query.Trim().ToLowerInvariant());
        lock (gate)
        {
            if (queryCache.TryGetValue(key, out float[]? cached)) return cached;
        }
        try
        {
            List<float[]>? vectors = await RequestAsync(new List<string> { query }, config, cancellationToken).ConfigureAwait(false);
            if (vectors == null || vectors.Count == 0) return null;
            float[] v = Normalize(vectors[0]);
            lock (gate)
            {
                if (queryCache.Count > 300) queryCache.Clear();
                queryCache[key] = v;
            }
            LastError = "";
            return v;
        }
        catch (Exception e)
        {
            LastError = e.Message.Length > 200 ? e.Message[..200] : e.Message;
            return null;
        }
    }

    async Task<List<float[]>?> RequestAsync(List<string> texts, MemoryNexusConfig config,
        CancellationToken cancellationToken)
    {
        string endpoint = config.EmbeddingEndpoint.Trim().TrimEnd('/');
        if (!endpoint.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
            endpoint += "/embeddings";
        var payload = new Dictionary<string, object>
        {
            ["model"] = config.EmbeddingModel,
            ["input"] = texts
        };
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(config.EmbeddingApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.EmbeddingApiKey.Trim());
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)response.StatusCode}: {NexusText.Truncate(body, 160)}");
        using JsonDocument doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            throw new Exception("响应缺少 data 数组");
        var result = new List<(int Index, float[] Vector)>();
        int fallbackIndex = 0;
        foreach (JsonElement item in data.EnumerateArray())
        {
            int index = item.TryGetProperty("index", out JsonElement ie) && ie.ValueKind == JsonValueKind.Number
                ? ie.GetInt32() : fallbackIndex;
            if (!item.TryGetProperty("embedding", out JsonElement ee) || ee.ValueKind != JsonValueKind.Array)
                continue;
            var vector = new List<float>();
            foreach (JsonElement v in ee.EnumerateArray()) vector.Add(v.GetSingle());
            if (vector.Count > 0) result.Add((index, vector.ToArray()));
            fallbackIndex++;
        }
        return result.OrderBy(x => x.Index).Select(x => x.Vector).ToList();
    }

    static string BuildText(NexusRecord record)
    {
        string text = $"{record.Title}\n{record.Summary}";
        return NexusText.Truncate(text, 1600);
    }

    static string Hash(string text)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    static float[] Normalize(float[] vector)
    {
        double norm = 0;
        foreach (float v in vector) norm += v * v;
        norm = Math.Sqrt(norm);
        if (norm < 1e-9) return vector;
        var result = new float[vector.Length];
        for (int i = 0; i < vector.Length; i++) result[i] = (float)(vector[i] / norm);
        return result;
    }
}
