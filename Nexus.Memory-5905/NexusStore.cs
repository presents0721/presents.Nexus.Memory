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
    /// <summary>由引擎注入的当前设备号；新记录会自动带上来源。</summary>
    public string OriginDeviceId { get; set; } = "";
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
    /// <summary>清醒审计报告：对照原文核对事实结论，不自动改事实。</summary>
    public string DreamAuditPath { get; }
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
    /// <summary>启动加载异常：文件在但没读出来，或加载结果远少于备份。</summary>
    public string LoadWarning { get; private set; } = "";
    /// <summary>最近一次原子写失败的原因；写成功时清空。</summary>
    public string LastWriteError { get; private set; } = "";
    /// <summary>是否已经完整加载过；未加载完成时拒绝任何落盘，防止空库覆盖旧档。</summary>
    public bool Ready { get; private set; }
    /// <summary>本实例是否拥有写权；只读降级实例即使 Ready 也不落盘。</summary>
    public bool Writable { get; set; } = true;
    /// <summary>启动加载时是否有文件损坏被隔离；headless 合并据此拒绝在残缺库上继续。</summary>
    public bool LoadQuarantined { get; private set; }

    readonly object gate = new();
    public object SyncRoot => gate;
    readonly JsonSerializerOptions json = new()
    {
        // 对话多了以后 history/records 全量序列化很重：关掉缩进可显著减小体积和 CPU，
        // 手机上一度因每 5 秒全量写 history 卡死主线程。旧 JSON 照样能读（读取选项不变）。
        WriteIndented = false,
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
        DreamAuditPath = Path.Combine(Root, "dream_audit.md");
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
            foreach (NexusRecord record in Records)
            {
                if (record.UpdatedAt == default)
                {
                    record.UpdatedAt = record.LevelChangedAt != default
                        ? record.LevelChangedAt
                        : (record.CreatedAt != default ? record.CreatedAt : record.EndTime);
                }
            }
            State.StoredRounds = Turns.Count;
            PruneEvents();
            Ready = true;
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
        LoadQuarantined = true;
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
            if (!Ready || !Writable) return;
            Turns.Add(turn);
            State.StoredRounds = Turns.Count;
            try
            {
                string file = Path.Combine(ArchiveDir, $"{turn.Ts:yyyyMM}.jsonl");
                // 按月单文件会无限增长（聊多了几十 MB），启动逐行反序列化全量会越来越慢。
                // 超过 8MB 滚一个新分片 yyyyMM-2.jsonl / -3 ...；读取用 *.jsonl glob 已自动覆盖。
                const long MaxArchiveBytes = 8L * 1024 * 1024;
                // 用下划线+两位编号：字典序里主文件 yyyyMM.jsonl 排最前，分片 _02/_03 依次在后，
                // LoadTurns 按文件名排序后时间线才不会乱（若用 yyyyMM-2 会因 '-' < '.' 排到主文件前面）。
                for (int part = 2; File.Exists(file) && new FileInfo(file).Length > MaxArchiveBytes; part++)
                    file = Path.Combine(ArchiveDir, $"{turn.Ts:yyyyMM}_{part:00}.jsonl");
                string line = JsonSerializer.Serialize(turn, json).Replace("\r\n", " ").Replace("\n", " ");
                File.AppendAllText(file, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                // 磁盘满/权限问题不能静默：记下来让 UI/Flush 能看到"存不下"的真实原因
                LastWriteError = "原声归档失败：" + e.Message;
            }
        }
    }

    public void AddOrUpdateRecord(NexusRecord record, string content, bool preserveTimestamps = false)
    {
        lock (gate)
        {
            if (record.Importance <= 0)
                record.Importance = Math.Clamp(record.Level, 1, 5);
            string body = content ?? record.Summary ?? "";
            record.ContentHash = NexusIntegrity.Sha256Hex(body);
            if (record.CreatedAt == default) record.CreatedAt = DateTime.Now;
            if (record.UpdatedAt == default) record.UpdatedAt = record.CreatedAt;
            if (string.IsNullOrWhiteSpace(record.OriginDeviceId)) record.OriginDeviceId = OriginDeviceId;

            NexusRecord? existing = Records.FirstOrDefault(x => x.Id == record.Id);
            if (existing == null) Records.Add(record);
            else
            {
                if (!preserveTimestamps) record.UpdatedAt = DateTime.Now;
                record.CreatedAt = existing.CreatedAt;
                record.AccessCount = Math.Max(record.AccessCount, existing.AccessCount);
                record.FetchCount = Math.Max(record.FetchCount, existing.FetchCount);
                record.Support = Math.Max(record.Support, existing.Support);
                record.MentionCount = Math.Max(record.MentionCount, existing.MentionCount);
                if (record.LastAccess < existing.LastAccess) record.LastAccess = existing.LastAccess;
                if (record.LastUserMention < existing.LastUserMention) record.LastUserMention = existing.LastUserMention;
                if (string.IsNullOrWhiteSpace(record.OriginDeviceId)) record.OriginDeviceId = existing.OriginDeviceId;
                int idx = Records.IndexOf(existing);
                Records[idx] = record;
            }
            try
            {
                string dir = Path.Combine(RecordsDir, $"L{record.Level}");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, SafeId(record.Id) + ".md");
                AtomicWrite(file, body);
                record.ContentFile = Path.GetRelativePath(Root, file).Replace('\\', '/');
                record.Content = body;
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
            if (string.IsNullOrWhiteSpace(record.ContentHash))
                record.ContentHash = NexusIntegrity.Sha256Hex(record.Content);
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

    public bool SaveState() => AtomicWrite(StatePath, JsonSerializer.Serialize(State, json));
    public bool SaveRecords(bool allowEmpty = false)
    {
        lock (gate)
        {
            // 防丢档：内存里 0 条、磁盘上却有内容，多半是加载失败后的空状态；先不覆盖。
            if (!allowEmpty && Records.Count == 0 && HasContentOnDisk(RecordsPath))
            {
                LoadWarning = "records.json 读出来是空的，已阻止用空列表覆盖旧档：" + RecordsPath;
                return false;
            }
            return AtomicWrite(RecordsPath, JsonSerializer.Serialize(Records, json));
        }
    }

    public bool SaveFacts(bool allowEmpty = false)
    {
        lock (gate)
        {
            if (!allowEmpty && Facts.Count == 0 && HasContentOnDisk(FactsPath))
            {
                LoadWarning = "facts.json 读出来是空的，已阻止用空列表覆盖旧档：" + FactsPath;
                return false;
            }
            return AtomicWrite(FactsPath, JsonSerializer.Serialize(Facts, json));
        }
    }

    static bool HasContentOnDisk(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 4; }
        catch { return false; }
    }

    /// <summary>最近一份有内容的备份里有多少条记录；只用来看「今天是不是明显少了」。</summary>
    public int LatestBackupRecordCount()
    {
        try
        {
            var dir = new DirectoryInfo(BackupDir);
            if (!dir.Exists) return 0;
            foreach (DirectoryInfo sub in dir.GetDirectories().OrderByDescending(d => d.Name))
            {
                string path = Path.Combine(sub.FullName, "records.json");
                if (!File.Exists(path)) continue;
                List<NexusRecord>? list = JsonSerializer.Deserialize<List<NexusRecord>>(
                    File.ReadAllText(path), json);
                if (list != null && list.Count > 0) return list.Count;
            }
        }
        catch { }
        return 0;
    }
    public bool SaveGraph()
    {
        lock (gate)
        {
            var file = new GraphFile { Nodes = Nodes.ToList(), Edges = Edges.ToList() };
            return AtomicWrite(GraphPath, JsonSerializer.Serialize(file, json));
        }
    }
    public bool SaveEvents() { lock (gate) return AtomicWrite(EventsPath, JsonSerializer.Serialize(Events, json)); }
    public bool SaveInjections() { lock (gate) return AtomicWrite(InjectionsPath, JsonSerializer.Serialize(Injections, json)); }

    public void FlushAll()
    {
        try { SaveState(); } catch { }
        try { SaveRecords(); } catch { }
        try { SaveFacts(); } catch { }
        try { SaveGraph(); } catch { }
        try { SaveEvents(); } catch { }
        try { SaveInjections(); } catch { }
    }

    bool AtomicWrite(string path, string content)
    {
        if (!Ready || !Writable)
        {
            LastWriteError = Ready ? "当前实例只读，拒绝写入：" + path : "存储尚未加载完成，拒绝写入：" + path;
            return false;
        }
        try
        {
            string dir = Path.GetDirectoryName(path) ?? Root;
            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
            File.WriteAllText(tmp, content ?? "", new UTF8Encoding(false));
            File.Move(tmp, path, true);
            LastWriteError = "";
            return true;
        }
        catch (Exception e)
        {
            LastWriteError = e.Message;
            return false;
        }
    }

    public static string SafeId(string id)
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

    public bool SaveHistory(IEnumerable<NexusHistoryMessage> messages)
    {
        var file = new NexusHistoryFile { SavedAt = DateTime.Now, Messages = messages.ToList() };
        return AtomicWrite(HistoryPath, JsonSerializer.Serialize(file, json));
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
