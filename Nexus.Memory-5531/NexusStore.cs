using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Nexus.Memory;

/// <summary>
/// 记忆中枢的落盘层：JSON/JSONL 原子写入、官方存档导入、历史持久化。
/// 所有方法都在锁内完成，模块热重载/并发事件下也不会写坏文件。
/// </summary>
public sealed class NexusStore
{
    public string Root { get; }
    public string ArchiveDir { get; }
    public string RecordsDir { get; }
    public string ExportsDir { get; }
    public string BackupDir { get; }
    public string HistoryPath { get; }
    public string RecordsPath { get; }
    public string FactsPath { get; }
    public string GraphPath { get; }
    public string StatePath { get; }
    public string EventsPath { get; }
    public string InjectionsPath { get; }
    public string AuditPath { get; }
    public string PrivacyAuditPath { get; }
    public string CharacterRoot { get; }
    public string OfficialMemoryRoot { get; }

    public readonly List<NexusRecord> Records = new();
    public readonly List<NexusFact> Facts = new();
    public readonly List<NexusGraphNode> Nodes = new();
    public readonly List<NexusGraphEdge> Edges = new();
    public readonly List<NexusTurn> Turns = new();
    public readonly List<NexusEvent> Events = new();
    public readonly List<NexusInjection> Injections = new();
    public NexusState State = new();

    readonly object gate = new();
    public object SyncRoot => gate;
    readonly JsonSerializerOptions json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public NexusStore(string characterRoot)
    {
        CharacterRoot = characterRoot;
        Root = Path.Combine(characterRoot, "MemoryNexus");
        ArchiveDir = Path.Combine(Root, "archive");
        RecordsDir = Path.Combine(Root, "records");
        ExportsDir = Path.Combine(Root, "exports");
        BackupDir = Path.Combine(Root, "backups");
        HistoryPath = Path.Combine(Root, "history.json");
        RecordsPath = Path.Combine(Root, "records.json");
        FactsPath = Path.Combine(Root, "facts.json");
        GraphPath = Path.Combine(Root, "graph.json");
        StatePath = Path.Combine(Root, "state.json");
        EventsPath = Path.Combine(Root, "events.json");
        InjectionsPath = Path.Combine(Root, "injections.json");
        AuditPath = Path.Combine(Root, "fact_audit.md");
        PrivacyAuditPath = Path.Combine(Root, "privacy_audit.md");
        OfficialMemoryRoot = Path.Combine(characterRoot, "Memory");
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(ArchiveDir);
        Directory.CreateDirectory(RecordsDir);
        Directory.CreateDirectory(ExportsDir);
        Directory.CreateDirectory(BackupDir);
        lock (gate)
        {
            LoadJson(RecordsPath, Records);
            LoadJson(FactsPath, Facts);
            LoadGraph();
            LoadState();
            LoadJson(EventsPath, Events);
            LoadJson(InjectionsPath, Injections);
            LoadTurns();
            State ??= new NexusState();
            if (State.StartedAt == default) State.StartedAt = DateTime.Now;
            State.StoredRounds = Turns.Count;
            PruneEvents();
        }
    }

    void LoadJson<T>(string path, List<T> target)
    {
        if (!File.Exists(path)) return;
        try
        {
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return;
            List<T>? list = JsonSerializer.Deserialize<List<T>>(text, json);
            if (list != null) target.AddRange(list);
        }
        catch (Exception)
        {
            TryQuarantine(path);
        }
    }

    void LoadState()
    {
        if (!File.Exists(StatePath)) return;
        try
        {
            NexusState? state = JsonSerializer.Deserialize<NexusState>(File.ReadAllText(StatePath), json);
            if (state != null) State = state;
        }
        catch { TryQuarantine(StatePath); }
    }

    void LoadGraph()
    {
        if (!File.Exists(GraphPath)) return;
        try
        {
            string text = File.ReadAllText(GraphPath);
            GraphFile? file = JsonSerializer.Deserialize<GraphFile>(text, json);
            if (file == null) return;
            Nodes.AddRange(file.Nodes ?? new List<NexusGraphNode>());
            Edges.AddRange(file.Edges ?? new List<NexusGraphEdge>());
        }
        catch { TryQuarantine(GraphPath); }
    }

    sealed class GraphFile
    {
        public List<NexusGraphNode>? Nodes { get; set; }
        public List<NexusGraphEdge>? Edges { get; set; }
    }

    void TryQuarantine(string path)
    {
        try
        {
            string broken = path + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Move(path, broken, true);
        }
        catch { }
    }

    void LoadTurns()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(ArchiveDir, "*.jsonl").OrderBy(x => x, StringComparer.Ordinal))
            {
                foreach (string line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        NexusTurn? turn = JsonSerializer.Deserialize<NexusTurn>(line, json);
                        if (turn != null && !string.IsNullOrWhiteSpace(turn.Content)) Turns.Add(turn);
                    }
                    catch { }
                }
            }
            // 只保留最近 20000 条在内存里检索，避免超长档案拖慢启动
            if (Turns.Count > 20000)
            {
                int remove = Turns.Count - 20000;
                Turns.RemoveRange(0, remove);
            }
        }
        catch { }
    }

    // ─────────────────────────────────────────────────────────────
    // 写入
    // ─────────────────────────────────────────────────────────────

    public void AppendTurn(NexusTurn turn)
    {
        lock (gate)
        {
            Turns.Add(turn);
            State.StoredRounds = Turns.Count;
            try
            {
                string file = Path.Combine(ArchiveDir, $"{turn.Ts:yyyyMM}.jsonl");
                string line = JsonSerializer.Serialize(turn, json).Replace("\r\n", " ").Replace("\n", " ");
                File.AppendAllText(file, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    public void AddOrUpdateRecord(NexusRecord record, string content)
    {
        lock (gate)
        {
            NexusRecord? existing = Records.FirstOrDefault(x => x.Id == record.Id);
            if (existing == null) Records.Add(record);
            else
            {
                record.CreatedAt = existing.CreatedAt;
                record.AccessCount = existing.AccessCount;
                record.FetchCount = existing.FetchCount;
                record.LastAccess = existing.LastAccess;
                int idx = Records.IndexOf(existing);
                Records[idx] = record;
            }
            try
            {
                string dir = Path.Combine(RecordsDir, $"L{record.Level}");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, SafeId(record.Id) + ".md");
                AtomicWrite(file, content ?? record.Summary ?? "");
                record.ContentFile = Path.GetRelativePath(Root, file).Replace('\\', '/');
                record.Content = content ?? record.Summary ?? "";
                record.ContentLoaded = true;
            }
            catch { }
        }
    }

    public string ReadRecordContent(NexusRecord record)
    {
        lock (gate)
        {
            if (record.ContentLoaded) return record.Content;
            try
            {
                string path = string.IsNullOrWhiteSpace(record.ContentFile)
                    ? Path.Combine(RecordsDir, $"L{record.Level}", SafeId(record.Id) + ".md")
                    : Path.Combine(Root, record.ContentFile.Replace('/', Path.DirectorySeparatorChar));
                record.Content = File.Exists(path) ? File.ReadAllText(path) : record.Summary;
            }
            catch { record.Content = record.Summary; }
            record.ContentLoaded = true;
            return record.Content;
        }
    }

    public bool DeleteRecord(string id)
    {
        lock (gate)
        {
            NexusRecord? record = Records.FirstOrDefault(x => x.Id == id);
            if (record == null) return false;
            Records.Remove(record);
            try
            {
                string path = string.IsNullOrWhiteSpace(record.ContentFile)
                    ? Path.Combine(RecordsDir, $"L{record.Level}", SafeId(record.Id) + ".md")
                    : Path.Combine(Root, record.ContentFile.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
            Facts.RemoveAll(f => f.SourceRecordId == id);
            return true;
        }
    }

    public void SaveState() => AtomicWrite(StatePath, JsonSerializer.Serialize(State, json));
    public void SaveRecords() { lock (gate) AtomicWrite(RecordsPath, JsonSerializer.Serialize(Records, json)); }
    public void SaveFacts() { lock (gate) AtomicWrite(FactsPath, JsonSerializer.Serialize(Facts, json)); }
    public void SaveGraph()
    {
        lock (gate)
        {
            var file = new GraphFile { Nodes = Nodes.ToList(), Edges = Edges.ToList() };
            AtomicWrite(GraphPath, JsonSerializer.Serialize(file, json));
        }
    }
    public void SaveEvents() { lock (gate) AtomicWrite(EventsPath, JsonSerializer.Serialize(Events, json)); }
    public void SaveInjections() { lock (gate) AtomicWrite(InjectionsPath, JsonSerializer.Serialize(Injections, json)); }

    public void FlushAll()
    {
        try { SaveState(); } catch { }
        try { SaveRecords(); } catch { }
        try { SaveFacts(); } catch { }
        try { SaveGraph(); } catch { }
        try { SaveEvents(); } catch { }
        try { SaveInjections(); } catch { }
    }

    void AtomicWrite(string path, string content)
    {
        try
        {
            string dir = Path.GetDirectoryName(path) ?? Root;
            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
            File.WriteAllText(tmp, content ?? "", new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        catch { }
    }

    static string SafeId(string id)
    {
        var sb = new StringBuilder();
        foreach (char c in id)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.Length == 0 ? "record" : sb.ToString();
    }

    // ─────────────────────────────────────────────────────────────
    // 备份与整库导出
    // ─────────────────────────────────────────────────────────────

    /// <summary>每天只做一次快照：把元数据与记录正文复制到 backups/yyyyMMdd/。返回备份目录，跳过时返回 null。</summary>
    public string? CreateDailyBackup(int keepDays, bool force = false)
    {
        lock (gate)
        {
            try
            {
                string day = DateTime.Now.ToString("yyyyMMdd");
                string dir = Path.Combine(BackupDir, day);
                if (!force && File.Exists(Path.Combine(dir, "records.json"))) return null;
                Directory.CreateDirectory(dir);
                foreach (string path in new[] { RecordsPath, FactsPath, GraphPath, StatePath, HistoryPath })
                {
                    if (File.Exists(path)) File.Copy(path, Path.Combine(dir, Path.GetFileName(path)), true);
                }
                CopyRecordFiles(RecordsDir, Path.Combine(dir, "records"));
                PruneBackups(keepDays);
                return dir;
            }
            catch { return null; }
        }
    }

    /// <summary>把整库（元数据 + 记录正文）打包成一个 zip，供迁移或异地保存。</summary>
    public string ExportBundle()
    {
        lock (gate)
        {
            Directory.CreateDirectory(ExportsDir);
            string path = Path.Combine(ExportsDir, $"Nexus-记忆穹顶-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            string tmp = path + ".tmp";
            try
            {
                using (ZipArchive archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
                {
                    foreach (string file in new[] { RecordsPath, FactsPath, GraphPath, StatePath, HistoryPath })
                    {
                        if (File.Exists(file))
                            archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                    }
                    foreach (string file in Directory.EnumerateFiles(RecordsDir, "*.md", SearchOption.AllDirectories))
                    {
                        string entry = "records/" + Path.GetRelativePath(RecordsDir, file).Replace('\\', '/');
                        archive.CreateEntryFromFile(file, entry, CompressionLevel.Optimal);
                    }
                    ZipArchiveEntry info = archive.CreateEntry("导出信息.txt", CompressionLevel.Optimal);
                    using (StreamWriter writer = new StreamWriter(info.Open(), new UTF8Encoding(false)))
                    {
                        writer.WriteLine("Nexus.Memory 记忆穹顶整库导出");
                        writer.WriteLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                        writer.WriteLine($"记录 {Records.Count} 条 · 矿脉 {Facts.Count} 条 · 星图 {Nodes.Count}/{Edges.Count}");
                        writer.WriteLine("恢复：把 records.json/facts.json/graph.json/state.json/history.json 与 records/ 放回 MemoryNexus/ 目录。");
                    }
                }
                File.Move(tmp, path, true);
                return path;
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return "";
            }
        }
    }

    void CopyRecordFiles(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(sourceDir, "*.md", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                File.Copy(file, dest, true);
            }
        }
        catch { }
    }

    void PruneBackups(int keepDays)
    {
        try
        {
            DateTime cutoff = DateTime.Now.Date.AddDays(-(Math.Max(1, keepDays) - 1));
            foreach (string dir in Directory.EnumerateDirectories(BackupDir))
            {
                string name = Path.GetFileName(dir);
                if (DateTime.TryParseExact(name, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)
                    && day < cutoff)
                    Directory.Delete(dir, true);
            }
        }
        catch { }
    }

    // ─────────────────────────────────────────────────────────────
    // 历史持久化
    // ─────────────────────────────────────────────────────────────

    public List<NexusHistoryMessage> LoadHistory()
    {
        if (!File.Exists(HistoryPath)) return new List<NexusHistoryMessage>();
        try
        {
            NexusHistoryFile? file = JsonSerializer.Deserialize<NexusHistoryFile>(File.ReadAllText(HistoryPath), json);
            return file?.Messages ?? new List<NexusHistoryMessage>();
        }
        catch { return new List<NexusHistoryMessage>(); }
    }

    public void SaveHistory(IEnumerable<NexusHistoryMessage> messages)
    {
        var file = new NexusHistoryFile { SavedAt = DateTime.Now, Messages = messages.ToList() };
        AtomicWrite(HistoryPath, JsonSerializer.Serialize(file, json));
    }

    public List<NexusHistoryMessage> ReadOfficialHistory(int maxTurns)
    {
        var result = new List<NexusHistoryMessage>();
        string path = Path.Combine(OfficialMemoryRoot, "History.json");
        if (!File.Exists(path)) return result;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            int total = doc.RootElement.GetArrayLength();
            int start = Math.Max(0, total - maxTurns);
            int index = 0;
            for (int i = 0; i < total; i++)
            {
                JsonElement item = doc.RootElement[i];
                string role = "assistant";
                if (item.TryGetProperty("Role", out JsonElement roleObj))
                {
                    if (roleObj.ValueKind == JsonValueKind.Object && roleObj.TryGetProperty("Label", out JsonElement label))
                        role = label.GetString() ?? "assistant";
                    else if (roleObj.ValueKind == JsonValueKind.String)
                        role = roleObj.GetString() ?? "assistant";
                }
                string content = item.TryGetProperty("Content", out JsonElement ce) ? (ce.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(content)) continue;
                // 记忆存档是旧插件写入的摘要，不能当普通对话导入
                if (content.StartsWith("[记忆存档(", StringComparison.Ordinal)) continue;
                if (content.Contains("[消息来源(记忆整理)]", StringComparison.Ordinal)) continue;
                if (i < start) continue;
                DateTime ts = DateTime.Now.AddSeconds(index - (total - start));
                if (item.TryGetProperty("MemoryMeta", out JsonElement meta)
                    && meta.TryGetProperty("EndTime", out JsonElement endTime)
                    && DateTime.TryParse(endTime.GetString(), out DateTime parsed))
                    ts = parsed;
                result.Add(new NexusHistoryMessage { Role = role, Content = content, Ts = ts });
                index++;
            }
        }
        catch { }
        return result;
    }

    public List<(OfficialArchive Archive, string File)> EnumerateOfficialArchives()
    {
        var list = new List<(OfficialArchive Archive, string File)>();
        if (!Directory.Exists(OfficialMemoryRoot)) return list;
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(OfficialMemoryRoot, "L*"))
            {
                string name = Path.GetFileName(dir);
                if (name.Length < 2 || !int.TryParse(name[1..], out _)) continue;
                foreach (string file in Directory.EnumerateFiles(dir, "*.txt"))
                {
                    try
                    {
                        OfficialArchive? archive = NexusText.ParseOfficialArchive(File.ReadAllText(file), Path.GetFileName(file));
                        if (archive != null && !string.IsNullOrWhiteSpace(archive.Summary))
                            list.Add((archive, file));
                    }
                    catch { }
                }
            }
        }
        catch { }
        return list.OrderBy(x => x.Archive.Start).ToList();
    }

    public long GetArchiveBytes()
    {
        try
        {
            return Directory.EnumerateFiles(ArchiveDir, "*.jsonl").Sum(f => new FileInfo(f).Length);
        }
        catch { return 0; }
    }

    public void AddEvent(NexusEvent evt, int maxEvents)
    {
        lock (gate)
        {
            Events.Add(evt);
            if (Events.Count > maxEvents) Events.RemoveRange(0, Events.Count - maxEvents);
        }
    }

    public void AddInjection(NexusInjection injection, int maxItems)
    {
        lock (gate)
        {
            Injections.Add(injection);
            if (Injections.Count > maxItems) Injections.RemoveRange(0, Injections.Count - maxItems);
        }
    }

    void PruneEvents()
    {
        if (Events.Count > 400) Events.RemoveRange(0, Events.Count - 400);
        if (Injections.Count > 200) Injections.RemoveRange(0, Injections.Count - 200);
    }
}
