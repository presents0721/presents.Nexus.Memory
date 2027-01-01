using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Memory;

/// <summary>
/// 双端状态合并：只合并语义字段，不把临时计数/会话窗口硬拼在一起。
/// 删除、静音、忽略这类“用户决策”永远并集；关系/交班/画像取更晚的一份。
/// </summary>
public static class NexusStateMerge
{
    public static void Merge(NexusState local, NexusState incoming)
    {
        if (incoming == null) return;

        local.ForgottenIds = Union(local.ForgottenIds, incoming.ForgottenIds);
        local.ForgottenSourceFiles = Union(local.ForgottenSourceFiles, incoming.ForgottenSourceFiles);
        local.MutedFacts = Union(local.MutedFacts, incoming.MutedFacts);
        local.MutedPeople = Union(local.MutedPeople, incoming.MutedPeople);
        local.DismissedSuggestions = Union(local.DismissedSuggestions, incoming.DismissedSuggestions);
        local.ExternalNoteKeys = Union(local.ExternalNoteKeys, incoming.ExternalNoteKeys);
        local.MentionIgnored = Union(local.MentionIgnored, incoming.MentionIgnored);

        MergeOpenLoops(local, incoming);
        local.Revisions = UnionRevisions(local.Revisions, incoming.Revisions);

        if (incoming.RelationshipUpdatedAt > local.RelationshipUpdatedAt)
        {
            local.Familiarity = incoming.Familiarity;
            local.Trust = incoming.Trust;
            local.ToneValence = incoming.ToneValence;
            local.InteractionCount = Math.Max(local.InteractionCount, incoming.InteractionCount);
            local.RecentTone = incoming.RecentTone;
            local.RelationshipUpdatedAt = incoming.RelationshipUpdatedAt;
        }

        if (incoming.SessionHandoffAt > local.SessionHandoffAt)
        {
            local.SessionHandoff = incoming.SessionHandoff;
            local.SessionHandoffAt = incoming.SessionHandoffAt;
            local.SessionHandoffLastTurnAt = incoming.SessionHandoffLastTurnAt;
            local.SessionHandoffSource = incoming.SessionHandoffSource;
            local.SessionHandoffTurns = incoming.SessionHandoffTurns;
        }

        if (string.CompareOrdinal(incoming.LastLifeMemoryDate ?? "", local.LastLifeMemoryDate ?? "") > 0)
            local.LastLifeMemoryDate = incoming.LastLifeMemoryDate;

        MergeGroupNames(local, incoming);
        MergePortraits(local, incoming);
        MergeRelations(local, incoming);
        MergeWorld(local, incoming);
        MergePrescience(local, incoming);

        if (incoming.LastMoodAt > local.LastMoodAt)
        {
            local.LastMoodLabel = incoming.LastMoodLabel;
            local.LastMoodValence = incoming.LastMoodValence;
            local.LastMoodArousal = incoming.LastMoodArousal;
            local.LastMoodAt = incoming.LastMoodAt;
        }

        local.OfficialImportDone |= incoming.OfficialImportDone;
        local.ImportedRecords = Math.Max(local.ImportedRecords, incoming.ImportedRecords);
        local.MentionLedgerVersion = Math.Max(local.MentionLedgerVersion, incoming.MentionLedgerVersion);
        local.FactConflicts = Math.Max(local.FactConflicts, incoming.FactConflicts);
        local.WaterLevel = Math.Max(local.WaterLevel, incoming.WaterLevel);

        local.RecallTriggers = Math.Max(local.RecallTriggers, incoming.RecallTriggers);
        local.RecallHits = Math.Max(local.RecallHits, incoming.RecallHits);
        local.InjectedChars = Math.Max(local.InjectedChars, incoming.InjectedChars);
        local.InjectedTokens = Math.Max(local.InjectedTokens, incoming.InjectedTokens);
        local.CompressionRounds = Math.Max(local.CompressionRounds, incoming.CompressionRounds);
        local.CompressionFailures = Math.Max(local.CompressionFailures, incoming.CompressionFailures);
        local.CompressionCharsSent = Math.Max(local.CompressionCharsSent, incoming.CompressionCharsSent);
        local.CompressionCharsReceived = Math.Max(local.CompressionCharsReceived, incoming.CompressionCharsReceived);
        local.PurifyRuns = Math.Max(local.PurifyRuns, incoming.PurifyRuns);
        local.PurifyRemovedMessages = Math.Max(local.PurifyRemovedMessages, incoming.PurifyRemovedMessages);
        local.PurifyCharsSaved = Math.Max(local.PurifyCharsSaved, incoming.PurifyCharsSaved);
        local.SurfaceTotal = Math.Max(local.SurfaceTotal, incoming.SurfaceTotal);
        local.PrescienceRuns = Math.Max(local.PrescienceRuns, incoming.PrescienceRuns);
        local.DreamAuditRuns = Math.Max(local.DreamAuditRuns, incoming.DreamAuditRuns);
        local.ConsolidationRuns = Math.Max(local.ConsolidationRuns, incoming.ConsolidationRuns);
        local.SyncGeneration = Math.Max(local.SyncGeneration, incoming.SyncGeneration);
        local.SyncBundleHash = "";

        if (string.Equals(local.TodayKey, incoming.TodayKey, StringComparison.Ordinal))
        {
            local.TodayCompressionCalls = Math.Max(local.TodayCompressionCalls, incoming.TodayCompressionCalls);
            local.TodayCompressionChars = Math.Max(local.TodayCompressionChars, incoming.TodayCompressionChars);
        }
        if (string.Equals(local.JournalDayKey, incoming.JournalDayKey, StringComparison.Ordinal))
            local.JournalCountToday = Math.Max(local.JournalCountToday, incoming.JournalCountToday);
        if (local.PendingJournalAt == default && incoming.PendingJournalAt != default)
        {
            local.PendingJournalAt = incoming.PendingJournalAt;
            local.PendingJournalMood = incoming.PendingJournalMood;
            local.PendingJournalHint = incoming.PendingJournalHint;
            local.PendingJournalSource = incoming.PendingJournalSource;
        }

        local.HealthRecordBaseline = 0;
        local.HealthFactBaseline = 0;
    }

    static List<string> Union(IEnumerable<string>? a, IEnumerable<string>? b)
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

    static void MergeOpenLoops(NexusState local, NexusState incoming)
    {
        local.OpenLoops ??= new List<NexusOpenLoop>();
        foreach (NexusOpenLoop source in incoming.OpenLoops ?? new List<NexusOpenLoop>())
        {
            NexusOpenLoop? target = local.OpenLoops.FirstOrDefault(x =>
                string.Equals(x.Id, source.Id, StringComparison.OrdinalIgnoreCase));
            target ??= local.OpenLoops.FirstOrDefault(x =>
                string.Equals(x.Scope, source.Scope, StringComparison.OrdinalIgnoreCase)
                && NexusText.Similarity(x.Text, source.Text) >= 0.86);
            if (target == null)
            {
                local.OpenLoops.Add(source);
                continue;
            }
            if (string.Equals(source.Status, "done", StringComparison.OrdinalIgnoreCase))
                target.Status = "done";
            else if (!string.Equals(target.Status, "done", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(source.Status, "needs_review", StringComparison.OrdinalIgnoreCase))
                target.Status = "needs_review";
            if (source.LastMention > target.LastMention) target.LastMention = source.LastMention;
            if (source.DueAt.HasValue && (!target.DueAt.HasValue || source.DueAt.Value > target.DueAt.Value))
                target.DueAt = source.DueAt;
            if (source.CreatedAt != default && (target.CreatedAt == default || source.CreatedAt < target.CreatedAt))
                target.CreatedAt = source.CreatedAt;
            if ((source.Text ?? "").Length > (target.Text ?? "").Length) target.Text = source.Text;
        }
        var active = local.OpenLoops.Where(x => x.Status != "done").ToList();
        if (active.Count > 30)
        {
            foreach (NexusOpenLoop old in active.OrderBy(x => x.LastMention).Take(active.Count - 30))
                local.OpenLoops.Remove(old);
        }
    }

    static List<NexusRevision> UnionRevisions(IEnumerable<NexusRevision>? a, IEnumerable<NexusRevision>? b)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<NexusRevision>();
        foreach (NexusRevision r in (a ?? Array.Empty<NexusRevision>()).Concat(b ?? Array.Empty<NexusRevision>()))
        {
            string key = string.Join("|", r.OldId, r.NewId, r.Kind, r.CreatedAt.Ticks, NexusIntegrity.Sha256Hex(r.Text));
            if (!seen.Add(key)) continue;
            list.Add(r);
        }
        return list.OrderByDescending(x => x.CreatedAt).Take(500).ToList();
    }

    static void MergeGroupNames(NexusState local, NexusState incoming)
    {
        local.GroupNames ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool incomingNewer = incoming.GroupNameVersion > local.GroupNameVersion;
        if (incomingNewer) local.GroupNameVersion = incoming.GroupNameVersion;
        foreach (KeyValuePair<string, string> pair in incoming.GroupNames ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
            if (!local.GroupNames.ContainsKey(pair.Key) || incomingNewer)
                local.GroupNames[pair.Key] = pair.Value;
        }
    }

    static void MergePortraits(NexusState local, NexusState incoming)
    {
        local.PersonPortraits ??= new List<NexusPersonPortrait>();
        foreach (NexusPersonPortrait source in incoming.PersonPortraits ?? new List<NexusPersonPortrait>())
        {
            NexusPersonPortrait? target = local.PersonPortraits.FirstOrDefault(x =>
                string.Equals(x.Key, source.Key, StringComparison.OrdinalIgnoreCase));
            if (target == null) { local.PersonPortraits.Add(source); continue; }
            if (source.At > target.At)
            {
                int idx = local.PersonPortraits.IndexOf(target);
                local.PersonPortraits[idx] = source;
            }
        }
        if (local.PersonPortraits.Count > 200)
            local.PersonPortraits = local.PersonPortraits.OrderByDescending(x => x.At).Take(200).ToList();
    }

    static void MergeRelations(NexusState local, NexusState incoming)
    {
        local.PersonRelations ??= new List<NexusPersonRelation>();
        foreach (NexusPersonRelation source in incoming.PersonRelations ?? new List<NexusPersonRelation>())
        {
            NexusPersonRelation? target = local.PersonRelations.FirstOrDefault(x =>
                string.Equals(x.Key, source.Key, StringComparison.OrdinalIgnoreCase));
            if (target == null) { local.PersonRelations.Add(source); continue; }
            if (source.UpdatedAt > target.UpdatedAt)
            {
                target.Affinity = source.Affinity;
                target.Familiarity = source.Familiarity;
                target.Trust = source.Trust;
                target.Trend = source.Trend;
                target.UpdatedAt = source.UpdatedAt;
                target.RecordCount = Math.Max(target.RecordCount, source.RecordCount);
                target.FactCount = Math.Max(target.FactCount, source.FactCount);
            }
            target.Boundaries = Union(target.Boundaries, source.Boundaries);
            target.Promises = Union(target.Promises, source.Promises);
            // 分量：手动值优先；两端都手动就取更晚的；否则取更晚算出的自动值。
            if (source.WeightManual && (!target.WeightManual || source.WeightUpdatedAt > target.WeightUpdatedAt))
            {
                target.Weight = source.Weight;
                target.WeightManual = true;
                target.WeightUpdatedAt = source.WeightUpdatedAt;
            }
            else if (!target.WeightManual && !source.WeightManual
                     && source.WeightUpdatedAt > target.WeightUpdatedAt)
            {
                target.Weight = source.Weight;
                target.WeightUpdatedAt = source.WeightUpdatedAt;
            }
            target.History = (target.History ?? new List<NexusRelationPoint>())
                .Concat(source.History ?? new List<NexusRelationPoint>())
                .GroupBy(x => x.At.Ticks)
                .Select(g => g.OrderByDescending(x => x.At).First())
                .OrderBy(x => x.At)
                .TakeLast(100)
                .ToList();
        }
    }

    static void MergeWorld(NexusState local, NexusState incoming)
    {
        if (incoming.WorldUpdatedAt <= local.WorldUpdatedAt) return;
        local.WorldThreads = incoming.WorldThreads ?? new List<NexusWorldThread>();
        local.WorldUpdatedAt = incoming.WorldUpdatedAt;
        local.WorldMood = incoming.WorldMood;
    }

    static void MergePrescience(NexusState local, NexusState incoming)
    {
        local.PrescienceMaterials ??= new List<NexusPrescienceMaterial>();
        foreach (NexusPrescienceMaterial source in incoming.PrescienceMaterials ?? new List<NexusPrescienceMaterial>())
        {
            NexusPrescienceMaterial? target = local.PrescienceMaterials.FirstOrDefault(x =>
                string.Equals(x.Id, source.Id, StringComparison.OrdinalIgnoreCase)
                || NexusText.Similarity(x.Text, source.Text) >= 0.86);
            if (target == null) { local.PrescienceMaterials.Add(source); continue; }
            if (source.CheckedAt > target.CheckedAt) target.Status = source.Status;
            if (source.Confidence > target.Confidence) target.Confidence = source.Confidence;
            if (source.DueAt > target.DueAt) target.DueAt = source.DueAt;
            if (source.RemoveAt > target.RemoveAt) target.RemoveAt = source.RemoveAt;
        }
        if (local.PrescienceMaterials.Count > 200)
            local.PrescienceMaterials = local.PrescienceMaterials.OrderByDescending(x => x.CreatedAt).Take(200).ToList();
    }
}
