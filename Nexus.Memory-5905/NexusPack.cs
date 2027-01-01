using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Nexus.Memory;

public sealed class NexusPackImportResult
{
    public bool Ok { get; set; }
    /// <summary>目标角色正在运行、写锁被占用，headless 入口拒绝合并。</summary>
    public bool LockConflict { get; set; }
    public string Message { get; set; } = "";
    public int AddedRecords { get; set; }
    public int MergedRecords { get; set; }
    public int ConflictRecords { get; set; }
    public int AddedFacts { get; set; }
    public int MergedFacts { get; set; }
    public int ConflictFacts { get; set; }
    public int AddedTurns { get; set; }
    public int AddedJournalBlocks { get; set; }
    public bool HistoryReplaced { get; set; }
    public List<string> Errors { get; set; } = new();
}

/// <summary>
/// 记忆包：单 zip，包含 manifest + payload（records/facts/state/archive/journal/history/正文）。
/// 导入时按 ID/语义合并，不碰 Configuration、backups、graph/vectors 等派生/本地文件。
/// </summary>
public sealed partial class NexusEngine
{
    const int PackFormatVersion = 1;
    const int PackSchemaVersion = 1;

    static readonly JsonSerializerOptions PackJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ─────────────────────────────────────────────────────────────
    // 导出
    // ─────────────────────────────────────────────────────────────

    public string ExportMemoryPack(string? outputPath = null, bool includeArchive = true, bool includeHistory = true)
    {
        if (readOnly) return "";
        try
        {
            NexusFlushResult flush = Flush();
            if (!flush.Ok)
            {
                LastError = "导出前落盘失败：" + string.Join("；", flush.Errors.Take(3));
                return "";
            }

            string fileName = $"memory-pack-{SafeName(characterName)}-{DeviceTag}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            string target;
            if (string.IsNullOrWhiteSpace(outputPath))
                target = Path.Combine(store.ExportsDir, fileName);
            else if (Directory.Exists(outputPath) || outputPath.EndsWith(Path.DirectorySeparatorChar))
                target = Path.Combine(outputPath, fileName);
            else
                target = outputPath!;
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? store.ExportsDir);

            var files = new List<PackSourceFile>();
            AddPackFile(files, store.RecordsPath, "records.json", false);
            AddPackFile(files, store.FactsPath, "facts.json", false);
            AddPackFile(files, store.StatePath, "state.json", false);
            if (includeHistory) AddPackFile(files, store.HistoryPath, "history.json", true);
            if (Directory.Exists(store.RecordsDir))
                foreach (string path in Directory.EnumerateFiles(store.RecordsDir, "*.md", SearchOption.AllDirectories))
                    AddPackFile(files, path, Relative(path), true);
            if (includeArchive && Directory.Exists(store.ArchiveDir))
                foreach (string path in Directory.EnumerateFiles(store.ArchiveDir, "*.jsonl"))
                    AddPackFile(files, path, Relative(path), true);
            string journalDir = Path.Combine(store.Root, "journal");
            if (Directory.Exists(journalDir))
                foreach (string path in Directory.EnumerateFiles(journalDir, "*.txt"))
                    AddPackFile(files, path, Relative(path), true);

            var stamps = files.Where(x => File.Exists(x.Source))
                .Select(x => new PackFileStamp
                {
                    Source = x.Source,
                    Path = x.Relative,
                    Size = new FileInfo(x.Source).Length,
                    Sha256 = NexusIntegrity.FileSha256(x.Source)
                })
                .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var manifest = new
            {
                formatVersion = PackFormatVersion,
                schemaVersion = PackSchemaVersion,
                pluginVersion = sync?.PluginVersion ?? "unknown",
                characterId = CharacterId,
                characterName,
                deviceId = sync?.DeviceId ?? "",
                createdAtUtc = DateTime.UtcNow.ToString("o"),
                generation = store.State.SyncGeneration,
                counts = new
                {
                    records = store.Records.Count,
                    facts = store.Facts.Count,
                    turns = store.Turns.Count
                },
                lastRecordId = store.Records
                    .OrderByDescending(r => r.CreatedAt == default ? r.EndTime : r.CreatedAt)
                    .FirstOrDefault()?.Id ?? "",
                lastTurnId = store.Turns.OrderByDescending(t => t.Ts).FirstOrDefault()?.Id ?? "",
                includesArchive = includeArchive,
                includesHistory = includeHistory,
                files = stamps.Select(x => new { path = x.Path, size = x.Size, sha256 = x.Sha256 }).ToList()
            };

            string tmp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
            using (ZipArchive zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                ZipArchiveEntry manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                    writer.Write(JsonSerializer.Serialize(manifest, PackJson));

                foreach (PackFileStamp stamp in stamps)
                    zip.CreateEntryFromFile(stamp.Source, "payload/" + stamp.Path, CompressionLevel.Optimal);
            }
            File.Move(tmp, target, true);
            return target;
        }
        catch (Exception e)
        {
            LastError = "导出记忆包失败：" + e.Message;
            logger.LogWarning(e, "记忆中枢：导出记忆包失败");
            return "";
        }
    }

    void AddPackFile(List<PackSourceFile> files, string source, string relative, bool optional)
    {
        if (!optional && !File.Exists(source)) return;
        files.Add(new PackSourceFile { Source = source, Relative = relative.Replace('\\', '/') });
    }

    // ─────────────────────────────────────────────────────────────
    // 导入
    // ─────────────────────────────────────────────────────────────

    public string ImportMemoryPack(string packPath, bool force = false)
    {
        NexusPackImportResult result = ImportMemoryPackCore(packPath, force);
        return result.Message;
    }

    public NexusPackImportResult ImportMemoryPackCore(string packPath, bool force = false)
    {
        var result = new NexusPackImportResult();
        if (readOnly)
        {
            result.Message = "离线只读，不能导入记忆包。";
            return result;
        }
        if (!Initialized)
        {
            result.Message = "引擎还没初始化完成，暂不能导入。";
            return result;
        }
        if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
        {
            result.Message = "找不到记忆包：" + packPath;
            return result;
        }

        string packHash = NexusIntegrity.FileSha256(packPath);
        store.State.ImportedPackHashes ??= new List<string>();
        if (!force && store.State.ImportedPackHashes.Contains(packHash, StringComparer.OrdinalIgnoreCase))
        {
            result.Ok = true;
            result.Message = "这个记忆包已经导入过，跳过。";
            return result;
        }

        NexusFlushResult flush = Flush();
        if (!flush.Ok)
        {
            result.Message = "当前库落盘失败，先别导入：" + string.Join("；", flush.Errors.Take(3));
            return result;
        }

        string backupDir = "";
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(packPath);
            PackManifest? manifest = ReadJson<PackManifest>(zip, "manifest.json");
            if (manifest == null)
            {
                result.Message = "记忆包缺少 manifest.json。";
                return result;
            }
            if (manifest.FormatVersion != PackFormatVersion)
            {
                result.Message = $"记忆包格式 {manifest.FormatVersion} 不支持（当前 {PackFormatVersion}）。";
                return result;
            }
            if (manifest.SchemaVersion > PackSchemaVersion)
            {
                result.Message = $"记忆包 schema {manifest.SchemaVersion} 比当前插件新，请先升级插件。";
                return result;
            }
            bool sameStorageKey = string.Equals(manifest.CharacterId, CharacterId, StringComparison.OrdinalIgnoreCase);
            bool sameName = !string.IsNullOrWhiteSpace(manifest.CharacterName)
                && string.Equals((manifest.CharacterName ?? "").Trim(), (characterName ?? "").Trim(),
                    StringComparison.OrdinalIgnoreCase);
            if (!sameStorageKey && !sameName)
            {
                result.Message = $"记忆包属于角色 {manifest.CharacterId}（{manifest.CharacterName}），"
                    + $"当前是 {CharacterId}（{characterName}）。";
                return result;
            }
            if (!sameStorageKey)
                result.Errors.Add($"记忆包存储键是 {manifest.CharacterId}，按角色名 {manifest.CharacterName} 兼容导入。");
            ValidatePackFiles(zip, manifest);
            if (manifest.SchemaVersion < PackSchemaVersion)
                result.Errors.Add($"记忆包 schema {manifest.SchemaVersion} 较旧，已按兼容模式导入。");
            string contentKey = "content:" + PackContentHash(manifest);
            if (!force && store.State.ImportedPackHashes.Contains(contentKey, StringComparer.OrdinalIgnoreCase))
            {
                result.Ok = true;
                result.Message = "记忆包内容没有变化，跳过。";
                return result;
            }

            List<NexusRecord> records = ReadJson<List<NexusRecord>>(zip, "payload/records.json") ?? new List<NexusRecord>();
            List<NexusFact> facts = ReadJson<List<NexusFact>>(zip, "payload/facts.json") ?? new List<NexusFact>();
            NexusState packState = ReadJson<NexusState>(zip, "payload/state.json") ?? new NexusState();
            NexusHistoryFile? packHistory = ReadJson<NexusHistoryFile>(zip, "payload/history.json");
            List<NexusTurn> turns = ReadPackTurns(zip);
            List<JournalBlock> journal = ReadPackJournal(zip);
            var contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (NexusRecord record in records)
            {
                string content = ReadEntry(zip, "payload/" + (record.ContentFile ?? "").Replace('\\', '/'))
                                 ?? record.Summary ?? "";
                contents[record.Id] = content;
            }

            backupDir = BackupBeforeImport();
            WriteImportTxn(backupDir, packPath);
            try
            {
                MergePackRecords(records, contents, manifest.DeviceId ?? "", result);
                MergePackFacts(facts, result);
                MergePackTurns(turns, manifest.DeviceId ?? "", result);
                MergePackJournal(journal, result);
                MergePackHistory(packHistory, result);
                NexusStateMerge.Merge(store.State, packState);
                store.State.StoredRounds = store.Turns.Count;
                store.State.ImportedPackHashes.Add(packHash);
                store.State.ImportedPackHashes.Add(contentKey);
                if (store.State.ImportedPackHashes.Count > 100)
                    store.State.ImportedPackHashes.RemoveRange(0, store.State.ImportedPackHashes.Count - 100);

                RebuildGraphAndIndex();
                RunHealthCheck(save: false);
                bool saved = true;
                saved &= store.SaveRecords();
                saved &= store.SaveFacts();
                saved &= store.SaveState();
                if (!saved)
                    throw new IOException("导入后落盘失败：" + store.LastWriteError);

                DeleteImportTxn();
                WriteImportReport(packPath, result);
                CleanupImportBackups();
                result.Ok = true;
                result.Message = $"已导入记忆包：记录 +{result.AddedRecords}/合并 {result.MergedRecords}/冲突 {result.ConflictRecords}，"
                    + $"事实 +{result.AddedFacts}/合并 {result.MergedFacts}/冲突 {result.ConflictFacts}，原声 +{result.AddedTurns}。";
                AddEvent("import-pack", "已导入记忆包", Path.GetFileName(packPath));
                return result;
            }
            catch
            {
                RestoreBeforeImport(backupDir);
                DeleteImportTxn();
                throw;
            }
        }
        catch (Exception e)
        {
            result.Ok = false;
            result.Errors.Add(e.Message);
            result.Message = "导入记忆包失败：" + e.Message;
            logger.LogWarning(e, "记忆中枢：导入记忆包失败");
            return result;
        }
    }

    void ValidatePackFiles(ZipArchive zip, PackManifest manifest)
    {
        foreach (PackFileInfo file in manifest.Files ?? new List<PackFileInfo>())
        {
            if (!SafeRelative(file.Path)) throw new InvalidOperationException("记忆包包含非法路径：" + file.Path);
            ZipArchiveEntry? entry = zip.GetEntry("payload/" + file.Path);
            if (entry == null) throw new InvalidOperationException("记忆包缺少文件：" + file.Path);
            if (entry.Length != file.Size) throw new InvalidOperationException("文件大小不一致：" + file.Path);
            using Stream stream = entry.Open();
            string hash = NexusIntegrity.Sha256Hex(ReadAll(stream));
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("文件校验失败：" + file.Path);
        }
    }

    /// <summary>同一份内容被重新打包（zip 哈希变化）时，用它判断“内容没变”。</summary>
    static string PackContentHash(PackManifest manifest)
    {
        var sb = new StringBuilder();
        sb.Append(manifest.CharacterId).Append('|').Append(manifest.SchemaVersion).Append('\n');
        foreach (PackFileInfo file in (manifest.Files ?? new List<PackFileInfo>())
                     .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
            sb.Append(file.Path).Append('|').Append(file.Size).Append('|').Append(file.Sha256).Append('\n');
        return NexusIntegrity.Sha256Hex(sb.ToString());
    }

    void MergePackRecords(List<NexusRecord> records, Dictionary<string, string> contents,
        string packDeviceId, NexusPackImportResult result)
    {
        var forgotten = new HashSet<string>(
            (store.State.ForgottenIds ?? new List<string>())
            .Concat(store.State.ForgottenSourceFiles ?? new List<string>()),
            StringComparer.OrdinalIgnoreCase);
        foreach (NexusRecord incoming in records)
        {
            if (string.IsNullOrWhiteSpace(incoming.Id)) continue;
            if (forgotten.Contains(incoming.Id)) continue;
            if (!string.IsNullOrWhiteSpace(incoming.SourceFile) && forgotten.Contains(incoming.SourceFile)) continue;

            string content = contents.TryGetValue(incoming.Id, out string? body)
                ? body
                : (incoming.Summary ?? "");
            string hash = NexusIntegrity.Sha256Hex(content);
            NexusRecord? local = store.Records.FirstOrDefault(x =>
                string.Equals(x.Id, incoming.Id, StringComparison.OrdinalIgnoreCase));
            if (local == null)
            {
                incoming.ContentHash = hash;
                incoming.UpdatedAt = EffectiveUpdated(incoming);
                if (string.IsNullOrWhiteSpace(incoming.OriginDeviceId))
                    incoming.OriginDeviceId = string.IsNullOrWhiteSpace(packDeviceId) ? "pack" : packDeviceId;
                store.AddOrUpdateRecord(incoming, content, preserveTimestamps: true);
                result.AddedRecords++;
                continue;
            }

            string localContent = store.ReadRecordContent(local);
            string localHash = NexusIntegrity.Sha256Hex(localContent);
            if (string.Equals(localHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                MergeRecordMeta(local, incoming);
                local.ContentHash = hash;
                store.AddOrUpdateRecord(local, localContent, preserveTimestamps: true);
                result.MergedRecords++;
                continue;
            }

            bool packNewer = EffectiveUpdated(incoming) > EffectiveUpdated(local);
            if (packNewer)
            {
                AddConflictCopy(local, localContent, packDeviceId);
                incoming.ContentHash = hash;
                MergeRecordMeta(incoming, local);
                incoming.UpdatedAt = EffectiveUpdated(incoming);
                if (string.IsNullOrWhiteSpace(incoming.OriginDeviceId))
                    incoming.OriginDeviceId = string.IsNullOrWhiteSpace(packDeviceId) ? "pack" : packDeviceId;
                store.AddOrUpdateRecord(incoming, content, preserveTimestamps: true);
            }
            else
            {
                AddConflictCopy(incoming, content, packDeviceId);
                MergeRecordMeta(local, incoming);
                store.AddOrUpdateRecord(local, localContent, preserveTimestamps: true);
            }
            result.ConflictRecords++;
        }
    }

    void MergeRecordMeta(NexusRecord target, NexusRecord other)
    {
        target.Level = Math.Max(target.Level, other.Level);
        target.Importance = Math.Max(target.Importance, other.Importance);
        target.Pinned |= other.Pinned;
        target.Archived |= other.Archived;
        target.Refuted |= other.Refuted;
        if (other.RefutedAt > target.RefutedAt) target.RefutedAt = other.RefutedAt;
        if (other.LevelChangedAt > target.LevelChangedAt) target.LevelChangedAt = other.LevelChangedAt;
        target.AccessCount = Math.Max(target.AccessCount, other.AccessCount);
        target.FetchCount = Math.Max(target.FetchCount, other.FetchCount);
        target.Support = Math.Max(target.Support, other.Support);
        target.MentionCount = Math.Max(target.MentionCount, other.MentionCount);
        bool otherNewerAccess = other.LastAccess > target.LastAccess;
        if (otherNewerAccess) target.LastAccess = other.LastAccess;
        if (other.LastUserMention > target.LastUserMention) target.LastUserMention = other.LastUserMention;
        if (other.UpdatedAt > target.UpdatedAt) target.UpdatedAt = other.UpdatedAt;
        if (other.Weight > target.Weight) target.Weight = other.Weight;
        // 褪色阶段取“更晚发生”的那一边；如果另一边最近被翻阅过，则取更清晰的阶段。
        if (other.LastFadedAt > target.LastFadedAt)
        {
            target.FadeStage = other.FadeStage;
            target.LastFadedAt = other.LastFadedAt;
        }
        if (otherNewerAccess && other.FadeStage < target.FadeStage)
            target.FadeStage = other.FadeStage;
        target.Tags = UnionStrings(target.Tags, other.Tags);
        target.Entities = UnionStrings(target.Entities, other.Entities);
        if (string.IsNullOrWhiteSpace(target.OriginDeviceId)) target.OriginDeviceId = other.OriginDeviceId;
    }

    void AddConflictCopy(NexusRecord source, string content, string packDeviceId)
    {
        var copy = new NexusRecord
        {
            Id = NewRecordId("M"),
            Level = source.Level,
            Importance = source.Importance,
            Kind = source.Kind,
            Title = (source.Title ?? "").Trim() + "（同步冲突）",
            Summary = source.Summary,
            Tags = UnionStrings(source.Tags, new[] { "同步冲突" }),
            Entities = new List<string>(source.Entities ?? new List<string>()),
            StartTime = source.StartTime,
            EndTime = source.EndTime,
            CreatedAt = source.CreatedAt,
            UpdatedAt = DateTime.Now,
            OriginDeviceId = string.IsNullOrWhiteSpace(source.OriginDeviceId)
                ? (string.IsNullOrWhiteSpace(packDeviceId) ? "pack" : packDeviceId)
                : source.OriginDeviceId,
            Weight = source.Weight,
            Pinned = false,
            Archived = false,
            Scope = source.Scope,
            Visibility = source.Visibility,
            KnownBy = new List<string>(source.KnownBy ?? new List<string>()),
            Stage = source.Stage,
            Mood = source.Mood,
            MentionCount = source.MentionCount
        };
        store.AddOrUpdateRecord(copy, content ?? source.Summary ?? "", preserveTimestamps: false);
    }

    void MergePackFacts(List<NexusFact> facts, NexusPackImportResult result)
    {
        var forgotten = new HashSet<string>(store.State.ForgottenIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (NexusFact incoming in facts)
        {
            if (string.IsNullOrWhiteSpace(incoming.Id)) incoming.Id = NewRecordId("F");
            if (!string.IsNullOrWhiteSpace(incoming.SourceRecordId) && forgotten.Contains(incoming.SourceRecordId))
                continue;

            string scope = NexusChannel.NormalizeScope(incoming.Scope);
            string attrKey = scope + "|" + NexusFact.NormalizeKey(incoming.Subject + "|" + incoming.Attribute);
            string exactKey = attrKey + "|" + NexusFact.NormalizeKey(incoming.Value);
            NexusFact? exact = store.Facts.FirstOrDefault(x =>
                NexusChannel.NormalizeScope(x.Scope) == scope
                && NexusFact.NormalizeKey(x.Subject + "|" + x.Attribute) == NexusFact.NormalizeKey(incoming.Subject + "|" + incoming.Attribute)
                && NexusFact.NormalizeKey(x.Value) == NexusFact.NormalizeKey(incoming.Value));
            if (exact != null)
            {
                MergeFactMeta(exact, incoming);
                result.MergedFacts++;
                continue;
            }

            if (store.Facts.Any(x => string.Equals(x.Id, incoming.Id, StringComparison.OrdinalIgnoreCase)))
                incoming.Id = NewRecordId("F");

            var sameAttr = store.Facts.Where(x =>
                string.Equals(x.Status, "active", StringComparison.OrdinalIgnoreCase)
                && NexusChannel.NormalizeScope(x.Scope) == scope
                && NexusFact.NormalizeKey(x.Subject + "|" + x.Attribute) == NexusFact.NormalizeKey(incoming.Subject + "|" + incoming.Attribute))
                .ToList();
            if (sameAttr.Count > 0 && string.Equals(incoming.Status, "active", StringComparison.OrdinalIgnoreCase))
            {
                incoming.Status = "conflict";
                incoming.ConflictWith = string.Join(",", sameAttr.Take(5).Select(x => x.Id));
                foreach (NexusFact old in sameAttr)
                {
                    old.Status = "conflict";
                    old.ConflictWith = UnionStrings(
                        (old.ConflictWith ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries),
                        new[] { incoming.Id }).Aggregate("", (a, b) => a.Length == 0 ? b : a + "," + b);
                }
                result.ConflictFacts++;
            }
            store.Facts.Add(incoming);
            result.AddedFacts++;
        }
        store.State.FactConflicts = store.Facts.Count(x => string.Equals(x.Status, "conflict", StringComparison.OrdinalIgnoreCase));
    }

    void MergeFactMeta(NexusFact target, NexusFact other)
    {
        target.Confidence = Math.Max(target.Confidence, other.Confidence);
        target.UpdatedAt = Max(target.UpdatedAt, other.UpdatedAt);
        target.ConfirmedAt = Max(target.ConfirmedAt, other.ConfirmedAt);
        if (other.ValidFrom != default && (target.ValidFrom == default || other.ValidFrom < target.ValidFrom))
            target.ValidFrom = other.ValidFrom;
        if (other.ValidTo > target.ValidTo) target.ValidTo = other.ValidTo;
        target.AccessCount = Math.Max(target.AccessCount, other.AccessCount);
        target.FetchCount = Math.Max(target.FetchCount, other.FetchCount);
        target.Support = Math.Max(target.Support, other.Support);
        target.Pinned |= other.Pinned;
        target.KnownBy = UnionStrings(target.KnownBy, other.KnownBy);
        target.Tags = UnionStrings(target.Tags, other.Tags);
        if (NexusFact.EvidenceRank(other.Evidence) > NexusFact.EvidenceRank(target.Evidence))
            target.Evidence = other.Evidence;
        if (VisibilityRank(other.Visibility) > VisibilityRank(target.Visibility))
            target.Visibility = other.Visibility;
        if (string.Equals(other.Status, "active", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(target.Status, "active", StringComparison.OrdinalIgnoreCase)
            && other.UpdatedAt >= target.UpdatedAt)
            target.Status = "active";
        if (string.IsNullOrWhiteSpace(target.SourceRecordId)) target.SourceRecordId = other.SourceRecordId;
    }

    void MergePackTurns(List<NexusTurn> turns, string packDeviceId, NexusPackImportResult result)
    {
        var seen = new HashSet<string>(store.Turns.Select(TurnKey), StringComparer.OrdinalIgnoreCase);
        foreach (NexusTurn turn in turns)
        {
            if (string.IsNullOrWhiteSpace(turn.Content)) continue;
            string key = TurnKey(turn);
            if (!seen.Add(key)) continue;
            if (string.IsNullOrWhiteSpace(turn.DeviceId))
                turn.DeviceId = string.IsNullOrWhiteSpace(packDeviceId) ? "pack" : packDeviceId;
            if (store.Turns.Any(x => string.Equals(x.Id, turn.Id, StringComparison.OrdinalIgnoreCase)))
                turn.Id = NewRecordId("T");
            store.AppendTurn(turn);
            result.AddedTurns++;
        }
        store.State.StoredRounds = store.Turns.Count;
    }

    void MergePackJournal(List<JournalBlock> incoming, NexusPackImportResult result)
    {
        string journalDir = Path.Combine(store.Root, "journal");
        if (incoming.Count == 0) return;
        Directory.CreateDirectory(journalDir);
        var all = new List<JournalBlock>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(journalDir, "*.txt"))
        {
            string fallbackMonth = Path.GetFileNameWithoutExtension(path);
            foreach (JournalBlock block in ParseJournal(File.ReadAllText(path), fallbackMonth))
                if (seen.Add(block.Hash)) all.Add(block);
        }
        int added = 0;
        foreach (JournalBlock block in incoming)
        {
            if (!seen.Add(block.Hash)) continue;
            all.Add(block);
            added++;
        }
        if (added == 0) return;

        foreach (IGrouping<string, JournalBlock> group in all.GroupBy(x => x.Month))
        {
            var sb = new StringBuilder();
            foreach (JournalBlock block in group.OrderBy(x => x.Ts).ThenBy(x => x.Hash, StringComparer.Ordinal))
            {
                sb.AppendLine(block.Header);
                if (block.Body.Length > 0) sb.AppendLine(block.Body);
                sb.AppendLine();
            }
            WriteAtomicText(Path.Combine(journalDir, group.Key + ".txt"), sb.ToString());
        }
        result.AddedJournalBlocks = added;
    }

    void MergePackHistory(NexusHistoryFile? packHistory, NexusPackImportResult result)
    {
        if (packHistory?.Messages == null || packHistory.Messages.Count == 0) return;
        NexusHistoryFile? local = ReadJsonFile<NexusHistoryFile>(store.HistoryPath);
        if (local != null && local.SavedAt >= packHistory.SavedAt) return;
        if (store.SaveHistory(packHistory.Messages))
            result.HistoryReplaced = true;
    }

    // ─────────────────────────────────────────────────────────────
    // 收件箱 / 发件箱 / 恢复
    // ─────────────────────────────────────────────────────────────

    int inboxProcessing;

    /// <summary>供 OnUpdate 每 5 秒轻量轮询：仅在收件箱有包且无导入事务时才真正导入，避免重复/重入。</summary>
    public string TryProcessSyncInbox()
    {
        try
        {
            string syncDir = Path.Combine(store.Root, "sync");
            string inbox = Path.Combine(syncDir, "inbox");
            if (readOnly || !Directory.Exists(inbox)) return "";
            if (File.Exists(Path.Combine(syncDir, "import.txn.json"))) return "";
            string[] pending = Directory.GetFiles(inbox, "*.zip");
            if (pending.Length == 0) return "";
            if (System.Threading.Interlocked.CompareExchange(ref inboxProcessing, 1, 0) != 0) return "";
            try { return ProcessSyncInbox(); }
            finally { System.Threading.Interlocked.Exchange(ref inboxProcessing, 0); }
        }
        catch { return ""; }
    }

    public string ProcessSyncInbox()
    {
        if (readOnly) return "离线只读，不处理同步收件箱。";
        string syncDir = Path.Combine(store.Root, "sync");
        string inbox = Path.Combine(syncDir, "inbox");
        string processed = Path.Combine(syncDir, "processed");
        string failed = Path.Combine(syncDir, "failed");
        if (!Directory.Exists(inbox)) return "同步收件箱为空。";
        string[] packs = Directory.GetFiles(inbox, "*.zip")
            .Where(x => !Path.GetFileName(x).StartsWith(".", StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (packs.Length == 0) return "同步收件箱为空。";
        Directory.CreateDirectory(processed);
        Directory.CreateDirectory(failed);
        int ok = 0, bad = 0;
        var messages = new List<string>();
        foreach (string pack in packs)
        {
            NexusPackImportResult result = ImportMemoryPackCore(pack, force: false);
            string name = Path.GetFileNameWithoutExtension(pack);
            if (result.Ok)
            {
                ok++;
                Directory.CreateDirectory(processed);
                File.WriteAllText(Path.Combine(processed, name + ".result.json"),
                    JsonSerializer.Serialize(result, PackJson), new UTF8Encoding(false));
                TryMove(pack, Path.Combine(processed, Path.GetFileName(pack)));
            }
            else
            {
                bad++;
                result.Errors.Add(result.Message);
                Directory.CreateDirectory(failed);
                File.WriteAllText(Path.Combine(failed, name + ".error.json"),
                    JsonSerializer.Serialize(result, PackJson), new UTF8Encoding(false));
                TryMove(pack, Path.Combine(failed, Path.GetFileName(pack)));
            }
            messages.Add(result.Message);
        }
        return $"同步收件箱：成功 {ok}，失败 {bad}。" + (messages.Count > 0 ? " " + string.Join("；", messages.Take(3)) : "");
    }

    public void TryProcessSyncOutbox()
    {
        if (readOnly) return;
        try
        {
            string outbox = Path.Combine(store.Root, "sync", "outbox");
            string request = Path.Combine(outbox, "export.request");
            if (!File.Exists(request)) return;
            string text = "";
            try { text = File.ReadAllText(request); } catch { }
            bool includeArchive = true;
            bool includeHistory = true;
            if (!string.IsNullOrWhiteSpace(text))
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("includeArchive", out JsonElement a)) includeArchive = a.ValueKind != JsonValueKind.False;
                if (doc.RootElement.TryGetProperty("includeHistory", out JsonElement h)) includeHistory = h.ValueKind != JsonValueKind.False;
            }
            string path = ExportMemoryPack(Path.Combine(outbox, $"memory-pack-{DeviceTag}-{DateTime.Now:yyyyMMdd-HHmmss}.zip"),
                includeArchive, includeHistory);
            var result = new
            {
                ok = path.Length > 0,
                path,
                sha256 = path.Length > 0 ? NexusIntegrity.FileSha256(path) : "",
                atUtc = DateTime.UtcNow.ToString("o"),
                counts = new { records = store.Records.Count, facts = store.Facts.Count, turns = store.Turns.Count }
            };
            File.WriteAllText(Path.Combine(outbox, "export.result.json"),
                JsonSerializer.Serialize(result, PackJson), new UTF8Encoding(false));
            try { File.Delete(request); } catch { }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：同步发件箱处理失败");
            try
            {
                string outbox = Path.Combine(store.Root, "sync", "outbox");
                Directory.CreateDirectory(outbox);
                File.WriteAllText(Path.Combine(outbox, "export.error.json"),
                    JsonSerializer.Serialize(new { ok = false, error = e.Message, atUtc = DateTime.UtcNow.ToString("o") }, PackJson),
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }

    void RecoverIncompleteImport()
    {
        try
        {
            string syncDir = Path.Combine(store.Root, "sync");
            string txn = Path.Combine(syncDir, "import.txn.json");
            if (!File.Exists(txn)) return;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(txn));
            string backup = doc.RootElement.TryGetProperty("backupDir", out JsonElement b) ? b.GetString() ?? "" : "";
            if (backup.Length > 0 && Directory.Exists(backup))
            {
                RestoreBeforeImport(backup);
                logger.LogWarning("记忆中枢：检测到未完成的包导入，已从 {Backup} 回滚", backup);
            }
            File.Delete(txn);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：包导入回滚失败");
        }
    }

    string BackupBeforeImport()
    {
        string dir = Path.Combine(store.Root, "sync", "backups",
            "pre-import-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        foreach (string path in CriticalFiles())
        {
            string relative = Relative(path);
            string target = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? dir);
            File.Copy(path, target, true);
        }
        return dir;
    }

    void RestoreBeforeImport(string backupDir)
    {
        if (!Directory.Exists(backupDir)) throw new DirectoryNotFoundException(backupDir);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(backupDir, path);
            keep.Add(relative);
            string target = Path.Combine(store.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? store.Root);
            File.Copy(path, target, true);
        }
        // 备份里没有的文件是本次导入新建的；只清理导入会写的目录，避免留下孤儿正文/归档/日志
        foreach ((string dirName, string pattern) in new[] { ("records", "*.md"), ("archive", "*.jsonl"), ("journal", "*.txt") })
        {
            string dir = Path.Combine(store.Root, dirName);
            if (!Directory.Exists(dir)) continue;
            foreach (string path in Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(store.Root, path);
                if (keep.Contains(relative)) continue;
                try { File.Delete(path); } catch { }
            }
        }
    }

    void WriteImportTxn(string backupDir, string packPath)
    {
        string syncDir = Path.Combine(store.Root, "sync");
        Directory.CreateDirectory(syncDir);
        WriteAtomicText(Path.Combine(syncDir, "import.txn.json"), JsonSerializer.Serialize(new
        {
            backupDir,
            packPath,
            startedAtUtc = DateTime.UtcNow.ToString("o")
        }, PackJson));
    }

    void DeleteImportTxn()
    {
        try { File.Delete(Path.Combine(store.Root, "sync", "import.txn.json")); } catch { }
    }

    void WriteImportReport(string packPath, NexusPackImportResult result)
    {
        try
        {
            string dir = Path.Combine(store.Root, "sync", "imports");
            Directory.CreateDirectory(dir);
            string name = Path.GetFileNameWithoutExtension(packPath);
            File.WriteAllText(Path.Combine(dir, name + ".result.json"),
                JsonSerializer.Serialize(result, PackJson), new UTF8Encoding(false));
        }
        catch { }
    }

    void CleanupImportBackups()
    {
        try
        {
            string dir = Path.Combine(store.Root, "sync", "backups");
            if (!Directory.Exists(dir)) return;
            foreach (string old in Directory.GetDirectories(dir, "pre-import-*")
                         .OrderByDescending(Directory.GetLastWriteTimeUtc).Skip(3))
                Directory.Delete(old, true);
        }
        catch { }
    }

    IEnumerable<string> CriticalFiles()
    {
        yield return store.RecordsPath;
        yield return store.FactsPath;
        yield return store.StatePath;
        if (File.Exists(store.HistoryPath)) yield return store.HistoryPath;
        if (Directory.Exists(store.RecordsDir))
            foreach (string path in Directory.EnumerateFiles(store.RecordsDir, "*.md", SearchOption.AllDirectories))
                yield return path;
        if (Directory.Exists(store.ArchiveDir))
            foreach (string path in Directory.EnumerateFiles(store.ArchiveDir, "*.jsonl"))
                yield return path;
        string journalDir = Path.Combine(store.Root, "journal");
        if (Directory.Exists(journalDir))
            foreach (string path in Directory.EnumerateFiles(journalDir, "*.txt"))
                yield return path;
    }

    // ─────────────────────────────────────────────────────────────
    // 小工具
    // ─────────────────────────────────────────────────────────────

    string CharacterId => Path.GetFileName(characterRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    List<NexusTurn> ReadPackTurns(ZipArchive zip)
    {
        var list = new List<NexusTurn>();
        foreach (ZipArchiveEntry entry in zip.Entries.Where(e =>
                     e.FullName.StartsWith("payload/archive/", StringComparison.OrdinalIgnoreCase)
                     && e.FullName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    NexusTurn? turn = JsonSerializer.Deserialize<NexusTurn>(line, PackJson);
                    if (turn != null && !string.IsNullOrWhiteSpace(turn.Content)) list.Add(turn);
                }
                catch { }
            }
        }
        return list;
    }

    List<JournalBlock> ReadPackJournal(ZipArchive zip)
    {
        var list = new List<JournalBlock>();
        foreach (ZipArchiveEntry entry in zip.Entries.Where(e =>
                     e.FullName.StartsWith("payload/journal/", StringComparison.OrdinalIgnoreCase)
                     && e.FullName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            string fallback = Path.GetFileNameWithoutExtension(entry.Name);
            list.AddRange(ParseJournal(reader.ReadToEnd(), fallback));
        }
        return list;
    }

    static List<JournalBlock> ParseJournal(string text, string fallbackMonth)
    {
        var list = new List<JournalBlock>();
        string? header = null;
        var body = new List<string>();
        void Flush()
        {
            if (header == null) return;
            string content = string.Join("\n", body).TrimEnd();
            string full = (header + "\n" + content).Trim();
            DateTime ts = DateTime.MinValue;
            string stamp = header.Length >= 18 ? header.Substring(4, 16) : "";
            DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out ts);
            string month = ts == DateTime.MinValue ? fallbackMonth : ts.ToString("yyyy-MM");
            list.Add(new JournalBlock
            {
                Header = header,
                Body = content,
                Ts = ts,
                Month = month,
                Hash = NexusIntegrity.Sha256Hex(full)
            });
            body.Clear();
        }
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                Flush();
                header = line;
            }
            else if (header != null)
                body.Add(line);
        }
        Flush();
        return list;
    }

    static string TurnKey(NexusTurn turn)
        => turn.Ts.Ticks + "|" + (turn.Role ?? "") + "|" + NexusIntegrity.Sha256Hex(turn.Content ?? "");

    static DateTime EffectiveUpdated(NexusRecord record)
        => record.UpdatedAt != default
            ? record.UpdatedAt
            : (record.LevelChangedAt != default
                ? record.LevelChangedAt
                : (record.CreatedAt != default ? record.CreatedAt : record.EndTime));

    static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    static int VisibilityRank(string? visibility) => (visibility ?? "normal").ToLowerInvariant() switch
    {
        "never_say" => 3,
        "secret" => 2,
        _ => 1
    };

    static List<string> UnionStrings(IEnumerable<string>? a, IEnumerable<string>? b)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string value in (a ?? Array.Empty<string>()).Concat(b ?? Array.Empty<string>()))
        {
            string text = (value ?? "").Trim();
            if (text.Length == 0 || !seen.Add(text)) continue;
            list.Add(text);
        }
        return list;
    }

    static bool SafeRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized = path.Replace('\\', '/');
        return !normalized.StartsWith("/", StringComparison.Ordinal)
               && !normalized.Contains("..", StringComparison.Ordinal)
               && !normalized.Contains(':');
    }

    string Relative(string path)
    {
        try { return Path.GetRelativePath(store.Root, path).Replace('\\', '/'); }
        catch { return path; }
    }

    static string SafeName(string? text)
    {
        var sb = new StringBuilder();
        foreach (char c in text ?? "memory")
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.Length == 0 ? "memory" : sb.ToString();
    }

    static string? ReadEntry(ZipArchive zip, string name)
    {
        ZipArchiveEntry? entry = zip.GetEntry(name);
        if (entry == null) return null;
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static T? ReadJson<T>(ZipArchive zip, string name)
    {
        string? text = ReadEntry(zip, name);
        return string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, PackJson);
    }

    static T? ReadJsonFile<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), PackJson);
        }
        catch { return default; }
    }

    static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    void WriteAtomicText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? store.Root);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
        File.WriteAllText(tmp, text ?? "", new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    static void TryMove(string source, string target)
    {
        try
        {
            if (File.Exists(target)) File.Delete(target);
            File.Move(source, target);
        }
        catch { }
    }

    sealed class PackSourceFile
    {
        public string Source { get; set; } = "";
        public string Relative { get; set; } = "";
    }

    sealed class PackFileStamp
    {
        public string Source { get; set; } = "";
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    sealed class PackManifest
    {
        public int FormatVersion { get; set; }
        public int SchemaVersion { get; set; }
        public string PluginVersion { get; set; } = "";
        public string CharacterId { get; set; } = "";
        public string CharacterName { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string CreatedAtUtc { get; set; } = "";
        public long Generation { get; set; }
        public PackCounts Counts { get; set; } = new();
        public string LastRecordId { get; set; } = "";
        public string LastTurnId { get; set; } = "";
        public bool IncludesArchive { get; set; }
        public bool IncludesHistory { get; set; }
        public List<PackFileInfo> Files { get; set; } = new();
    }

    sealed class PackCounts
    {
        public int Records { get; set; }
        public int Facts { get; set; }
        public int Turns { get; set; }
    }

    sealed class PackFileInfo
    {
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    sealed class JournalBlock
    {
        public string Header { get; set; } = "";
        public string Body { get; set; } = "";
        public string Month { get; set; } = "";
        public DateTime Ts { get; set; }
        public string Hash { get; set; } = "";
    }
}
