using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Alife.Foundation;
using Microsoft.Extensions.Logging;

namespace Nexus.Memory;

/// <summary>一次落盘里单个文件的校验结果。</summary>
public sealed class NexusFlushFileResult
{
    public string Path { get; set; } = "";
    public bool Ok { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public bool Optional { get; set; }
}

/// <summary>Flush 的完整结果：哪些文件写成功、大小、哈希、代际。</summary>
public sealed class NexusFlushResult
{
    public bool Ok { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
    public bool CleanShutdown { get; set; }
    public long Generation { get; set; }
    public string SemanticStateHash { get; set; } = "";
    public string BundleHash { get; set; } = "";
    public List<NexusFlushFileResult> Files { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// 双端同步的运行状态容器：
/// - .writer.lock：插件活着时独占持有，外部同步可据此判断是否有人在写；
/// - sync/heartbeat.json：每 5 秒写一次，进程被杀后自然过期；
/// - sync/manifest.json：关键文件清单 + 代际 + 语义哈希；
/// - sync/closed.json：完整 flush 后的干净关闭标记。
/// 它不改记忆格式，只增加旁路状态文件。
/// </summary>
public sealed class NexusSyncManager
{
    public const int FormatVersion = 1;
    public const int SchemaVersion = 1;
    // 与 manifest.json 保持同步；读不到插件 manifest 时兜底。
    const string FallbackPluginVersion = "5.90.3";

    readonly NexusStore store;
    readonly string characterId;
    readonly string characterName;
    readonly ILogger logger;
    readonly string syncDir;
    readonly string lockPath;
    readonly string heartbeatPath;
    readonly string manifestPath;
    readonly string closedPath;
    readonly string sessionId = Guid.NewGuid().ToString("N")[..12];
    readonly DateTime startedAtUtc = DateTime.UtcNow;
    FileStream? lockStream;
    string? deviceId;
    string? pluginVersion;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public NexusSyncManager(NexusStore store, string characterRoot, string characterName, ILogger logger)
    {
        this.store = store;
        this.characterName = characterName;
        this.logger = logger;
        characterId = Path.GetFileName(characterRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        syncDir = Path.Combine(store.Root, "sync");
        lockPath = Path.Combine(store.Root, ".writer.lock");
        heartbeatPath = Path.Combine(syncDir, "heartbeat.json");
        manifestPath = Path.Combine(syncDir, "manifest.json");
        closedPath = Path.Combine(syncDir, "closed.json");
    }

    public bool Locked => lockStream != null;
    public string SessionId => sessionId;
    /// <summary>headless 入口可从 Storage/Device/device.json 注入真实设备号，避免使用机器名回退。</summary>
    public string? DeviceIdOverride { get; set; }
    public string DeviceId => DeviceIdOverride ?? (deviceId ??= ResolveDeviceId());
    public string PluginVersion => pluginVersion ??= ResolvePluginVersion();

    public bool AcquireWriterLock()
    {
        if (lockStream != null) return true;
        // 自愈陈旧锁：上次进程被强杀/崩溃时可能留下 .writer.lock，若记录的 pid 已不存在，
        // 这个文件会误导同步侧、也可能让本实例误判"另一个实例在写"而降级只读/卡住加载。
        // 删掉再抢（删的是已死进程的锁，安全）。
        try
        {
            if (File.Exists(lockPath))
            {
                string text = File.ReadAllText(lockPath);
                int pid = -1;
                var m = System.Text.RegularExpressions.Regex.Match(text, "\"pid\"\\s*:\\s*(\\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out pid) && pid > 0)
                {
                    bool alive = false;
                    try { using var p = System.Diagnostics.Process.GetProcessById(pid); alive = !p.HasExited; }
                    catch (ArgumentException) { alive = false; } // 进程不存在
                    catch { alive = true; }                      // 查不到就保守当它还活着
                    if (!alive) File.Delete(lockPath);
                }
            }
        }
        catch { }
        try
        {
            Directory.CreateDirectory(syncDir);
            lockStream = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var info = new
            {
                sessionId,
                pid = Environment.ProcessId,
                startedAtUtc = startedAtUtc.ToString("o"),
                characterId,
                deviceId = DeviceId,
                pluginVersion = PluginVersion
            };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(info, Json));
            lockStream.Write(bytes, 0, bytes.Length);
            lockStream.Flush();
            // 上次干净关闭的标记不能留给新会话复用，否则同步侧会误以为这次也是干净关闭。
            try { if (File.Exists(closedPath)) File.Delete(closedPath); } catch { }
            try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
            return true;
        }
        catch (Exception e)
        {
            try { lockStream?.Dispose(); } catch { }
            lockStream = null;
            logger.LogWarning(e, "记忆中枢：写锁获取失败，可能有另一个实例正在运行");
            return false;
        }
    }

    public void ReleaseWriterLock()
    {
        try { lockStream?.Dispose(); } catch { }
        lockStream = null;
    }

    /// <summary>每 5 秒写一次。即使没有新记忆，也证明这个角色还活着。</summary>
    public void Heartbeat(int busyTasks = 0)
    {
        if (lockStream == null) return;
        try
        {
            var payload = new
            {
                sessionId,
                pid = Environment.ProcessId,
                startedAtUtc = startedAtUtc.ToString("o"),
                updatedAtUtc = DateTime.UtcNow.ToString("o"),
                characterId,
                characterName,
                deviceId = DeviceId,
                pluginVersion = PluginVersion,
                generation = store.State.SyncGeneration,
                counts = Counts(),
                busyTasks,
                cleanShutdown = false
            };
            WriteAtomic(heartbeatPath, JsonSerializer.Serialize(payload, CompactJson));
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "记忆中枢：心跳写入失败");
        }
    }

    /// <summary>
    /// 保存完成后发布 manifest。cleanShutdown=false 用于运行期/Flush，
    /// true 用于 OnDestroy 的最终标记。
    /// </summary>
    public NexusFlushResult Publish(bool cleanShutdown, IEnumerable<string>? priorErrors = null,
        IEnumerable<string>? priorWarnings = null)
    {
        var result = new NexusFlushResult
        {
            At = DateTime.Now,
            CleanShutdown = cleanShutdown
        };
        if (priorErrors != null) result.Errors.AddRange(priorErrors);
        if (priorWarnings != null) result.Warnings.AddRange(priorWarnings);

        try
        {
            string semanticHash = ComputeSemanticStateHash();
            List<NexusFlushFileResult> core = HashCoreFiles(result);
            string bundleHash = ComputeBundleHash(core, semanticHash);

            if (!string.Equals(bundleHash, store.State.SyncBundleHash, StringComparison.Ordinal))
            {
                store.State.SyncBundleHash = bundleHash;
                store.State.SyncGeneration++;
                if (!store.SaveState())
                    result.Errors.Add("state.json 保存失败（同步代际）");
            }

            result.Generation = store.State.SyncGeneration;
            result.SemanticStateHash = semanticHash;
            result.BundleHash = bundleHash;
            result.Files.AddRange(core);
            result.Files.Add(HashFile(store.StatePath, "state.json", false, result));
            if (File.Exists(store.HistoryPath))
                result.Files.Add(HashFile(store.HistoryPath, "history.json", true, result));

            result.Ok = result.Errors.Count == 0
                && result.Files.Where(f => !f.Optional).All(f => f.Ok);

            WriteManifest(result);
            if (cleanShutdown) WriteClosed(result);
        }
        catch (Exception e)
        {
            result.Ok = false;
            result.Errors.Add(e.Message);
            logger.LogWarning(e, "记忆中枢：同步清单写入失败");
            try { WriteManifest(result); } catch { }
        }
        return result;
    }

    /// <summary>干净关闭：再发布一次 cleanShutdown=true，然后释放写锁。</summary>
    public void Close(NexusFlushResult? last)
    {
        if (lockStream == null) return;
        try
        {
            Publish(true, last?.Errors, last?.Warnings);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：关闭标记写入失败");
            try
            {
                WriteAtomic(closedPath, JsonSerializer.Serialize(new
                {
                    cleanShutdown = false,
                    error = e.Message,
                    closedAtUtc = DateTime.UtcNow.ToString("o")
                }, Json));
            }
            catch { }
        }
        finally
        {
            ReleaseWriterLock();
        }
    }

    List<NexusFlushFileResult> HashCoreFiles(NexusFlushResult result)
    {
        var files = new List<(string Path, bool Optional)>
        {
            (store.RecordsPath, false),
            (store.FactsPath, false)
        };
        if (Directory.Exists(store.RecordsDir))
            files.AddRange(Directory.EnumerateFiles(store.RecordsDir, "*.md", SearchOption.AllDirectories)
                .Select(x => (x, true)));
        if (Directory.Exists(store.ArchiveDir))
            files.AddRange(Directory.EnumerateFiles(store.ArchiveDir, "*.jsonl")
                .Select(x => (x, true)));
        string journalDir = Path.Combine(store.Root, "journal");
        if (Directory.Exists(journalDir))
            files.AddRange(Directory.EnumerateFiles(journalDir, "*.txt")
                .Select(x => (x, true)));

        var stamps = new List<NexusFlushFileResult>();
        foreach ((string path, bool optional) in files.OrderBy(x => Relative(x.Path), StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && optional) continue;
            stamps.Add(HashFile(path, Relative(path), optional, result));
        }
        return stamps;
    }

    NexusFlushFileResult HashFile(string path, string relative, bool optional, NexusFlushResult result)
    {
        var stamp = new NexusFlushFileResult { Path = relative, Optional = optional };
        try
        {
            if (!File.Exists(path))
            {
                stamp.Ok = false;
                result.Errors.Add(relative + " 不见了");
                return stamp;
            }
            var info = new FileInfo(path);
            stamp.Size = info.Length;
            using FileStream fs = File.OpenRead(path);
            stamp.Sha256 = Hex(SHA256.HashData(fs));
            stamp.Ok = true;
        }
        catch (Exception e)
        {
            stamp.Ok = false;
            result.Errors.Add(relative + ": " + e.Message);
        }
        return stamp;
    }

    string ComputeBundleHash(IReadOnlyList<NexusFlushFileResult> core, string semanticHash)
    {
        var sb = new StringBuilder();
        foreach (NexusFlushFileResult f in core.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(f.Path).Append(':').Append(f.Ok ? f.Sha256 : "MISSING").Append('\n');
        }
        sb.Append("semantic:").Append(semanticHash);
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>只摘要 state 里“会改变语义”的字段，避免启动时间/体检基线导致同步误判。</summary>
    string ComputeSemanticStateHash()
    {
        NexusState s = store.State;
        var projection = new
        {
            s.LastLifeMemoryDate,
            s.SessionHandoff,
            s.SessionHandoffAt,
            s.SessionHandoffLastTurnAt,
            s.SessionHandoffSource,
            s.SessionHandoffTurns,
            s.MutedFacts,
            s.MutedPeople,
            s.GroupNames,
            s.GroupNameVersion,
            s.PersonPortraits,
            s.PersonRelations,
            s.DismissedSuggestions,
            s.Familiarity,
            s.Trust,
            s.ToneValence,
            s.InteractionCount,
            s.RecentTone,
            s.RelationshipUpdatedAt,
            s.OpenLoops,
            s.Revisions,
            s.ForgottenIds,
            s.ForgottenSourceFiles,
            s.ExternalNoteKeys,
            s.WorldThreads,
            s.WorldMood,
            s.WorldUpdatedAt,
            s.LastMoodLabel,
            s.LastMoodValence,
            s.LastMoodArousal,
            s.PrescienceMaterials,
            s.MentionIgnored
        };
        string json = JsonSerializer.Serialize(projection, CompactJson);
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    void WriteManifest(NexusFlushResult result)
    {
        var payload = new
        {
            formatVersion = FormatVersion,
            schemaVersion = SchemaVersion,
            pluginVersion = PluginVersion,
            characterId,
            characterName,
            deviceId = DeviceId,
            generation = result.Generation,
            semanticStateHash = result.SemanticStateHash,
            bundleHash = result.BundleHash,
            updatedAtUtc = DateTime.UtcNow.ToString("o"),
            cleanShutdown = result.CleanShutdown && result.Ok,
            counts = Counts(),
            lastRecordId = LastRecordId(),
            lastTurnId = store.Turns.OrderByDescending(t => t.Ts).FirstOrDefault()?.Id ?? "",
            files = result.Files.Select(f => new
            {
                path = f.Path,
                size = f.Size,
                sha256 = f.Sha256,
                ok = f.Ok,
                optional = f.Optional
            }).ToList(),
            errors = result.Errors,
            warnings = result.Warnings
        };
        WriteAtomic(manifestPath, JsonSerializer.Serialize(payload, Json));
    }

    void WriteClosed(NexusFlushResult result)
    {
        var payload = new
        {
            formatVersion = FormatVersion,
            schemaVersion = SchemaVersion,
            pluginVersion = PluginVersion,
            characterId,
            characterName,
            deviceId = DeviceId,
            sessionId,
            generation = result.Generation,
            semanticStateHash = result.SemanticStateHash,
            bundleHash = result.BundleHash,
            closedAtUtc = DateTime.UtcNow.ToString("o"),
            cleanShutdown = result.Ok,
            flushOk = result.Ok,
            counts = Counts(),
            errors = result.Errors,
            warnings = result.Warnings
        };
        WriteAtomic(closedPath, JsonSerializer.Serialize(payload, Json));
    }

    object Counts() => new
    {
        records = store.Records.Count,
        facts = store.Facts.Count,
        turns = store.Turns.Count
    };

    string LastRecordId() => store.Records
        .OrderByDescending(r => r.CreatedAt == default ? r.EndTime : r.CreatedAt)
        .FirstOrDefault()?.Id ?? "";

    string Relative(string path)
    {
        try { return Path.GetRelativePath(store.Root, path).Replace('\\', '/'); }
        catch { return path; }
    }

    void WriteAtomic(string path, string content)
    {
        string dir = Path.GetDirectoryName(path) ?? syncDir;
        Directory.CreateDirectory(dir);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
        File.WriteAllText(tmp, content ?? "", new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    string ResolvePluginVersion()
    {
        try
        {
            string[] candidates =
            {
                Path.Combine(AlifePath.StorageFolderPath, "Plugins", "Nexus.Memory", "manifest.json"),
                Path.Combine(AppContext.BaseDirectory, "Storage", "Plugins", "Nexus.Memory", "manifest.json"),
                Path.Combine(AppContext.BaseDirectory, "manifest.json")
            };
            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Version", out JsonElement version)
                    && !string.IsNullOrWhiteSpace(version.GetString()))
                    return version.GetString()!.Trim();
            }
        }
        catch { }
        return FallbackPluginVersion;
    }

    string ResolveDeviceId()
    {
        string? env = Environment.GetEnvironmentVariable("NEXUS_SYNC_DEVICE_ID");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        try
        {
            string dir = Path.Combine(AlifePath.StorageFolderPath, "Device");
            string path = Path.Combine(dir, "device.json");
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Id", out JsonElement id)
                    && !string.IsNullOrWhiteSpace(id.GetString()))
                    return id.GetString()!.Trim();
            }
            Directory.CreateDirectory(dir);
            string value = Guid.NewGuid().ToString("N")[..12];
            WriteAtomic(path, JsonSerializer.Serialize(new
            {
                Id = value,
                CreatedAt = DateTime.UtcNow.ToString("o")
            }, Json));
            return value;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：设备号读取失败，使用机器名回退");
            string fallback = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName)))[..12];
            return "device-" + fallback;
        }
    }

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
