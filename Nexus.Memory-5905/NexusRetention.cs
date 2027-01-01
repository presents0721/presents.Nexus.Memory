using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Nexus.Memory;

/// <summary>
/// 渐进遗忘：不是到点一刀归档，而是按「人物分量 + 最近被想起 + 层级」一层层褪色；
/// 褪到沉睡仍可搜索/翻阅，重新想起会回温。人物分量越高，关于他的记忆褪得越慢。
/// </summary>
public sealed partial class NexusEngine
{
    public static string PersonWeightLabel(int weight) => weight switch
    {
        >= 85 => "刻骨",
        >= 65 => "很重要",
        >= 45 => "亲近",
        >= 25 => "熟人",
        >= 10 => "认识",
        _ => "路过"
    };

    /// <summary>由证据算分量：留下多少、事实多少、认识多久、相处体验。</summary>
    public static int ComputePersonWeight(int records, int facts, int familiarity, int affinity)
    {
        double score = 12
                       + Math.Min(28, Math.Max(0, records) * 2)
                       + Math.Min(20, Math.Max(0, facts) * 2)
                       + Math.Clamp(familiarity, 0, 100) * 0.25
                       + Math.Max(0, affinity) * 0.15;
        return Math.Clamp((int)Math.Round(score), 0, 100);
    }

    /// <summary>按名字/池找关系快照；找不到再按名字跨池找。</summary>
    NexusPersonRelation? FindPersonRelation(string name, string scope)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return null;
        string normalized = NexusChannel.NormalizeScope(scope);
        List<NexusPersonRelation> list = store.State.PersonRelations ?? new List<NexusPersonRelation>();
        return list.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(NexusChannel.NormalizeScope(x.Scope), normalized, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>UI：把某个人的分量往上/往下挪。挪过之后就按你的判断，不再被自动值盖回去。</summary>
    public string SetPersonWeight(string name, string scope, int delta)
    {
        if (readOnly) return "离线只读，不能改分量。";
        NexusPersonRelation? relation;
        int weight;
        lock (store.SyncRoot)
        {
            relation = FindPersonRelation(name, scope);
            if (relation == null) return "先打开一次这个人的画像，再调分量。";
            relation.Weight = Math.Clamp(relation.Weight + delta, 0, 100);
            relation.WeightManual = true;
            relation.WeightUpdatedAt = DateTime.Now;
            weight = relation.Weight;
        }
        store.SaveState();
        MarkIndexDirty();
        return $"已把「{name}」的分量调到 {weight}/100（{PersonWeightLabel(weight)}）。";
    }

    /// <summary>UI：交还给她自己掂量。</summary>
    public string ResetPersonWeight(string name, string scope)
    {
        if (readOnly) return "离线只读，不能改分量。";
        NexusPersonRelation? relation;
        int weight;
        lock (store.SyncRoot)
        {
            relation = FindPersonRelation(name, scope);
            if (relation == null) return "先打开一次这个人的画像，再改分量。";
            weight = ComputePersonWeight(relation.RecordCount, relation.FactCount, relation.Familiarity, relation.Affinity);
            relation.Weight = weight;
            relation.WeightManual = false;
            relation.WeightUpdatedAt = DateTime.Now;
        }
        store.SaveState();
        MarkIndexDirty();
        return $"已交还给她自己掂量：「{name}」现在是 {weight}/100（{PersonWeightLabel(weight)}）。";
    }

    /// <summary>UI：把一条已经褪色的记忆重新养回来（只回温，不改正文，也不自动取消人工归档）。</summary>
    public string RestoreRecordRetention(string id)
    {
        if (readOnly) return "离线只读，不能改记忆。";
        lock (store.SyncRoot)
        {
            NexusRecord? record = FindRecord(id);
            if (record == null) return "没有打捞到 " + id;
            record.FadeStage = 0;
            record.LastAccess = DateTime.Now;
            record.LastFadedAt = DateTime.Now;
        }
        store.SaveRecords();
        MarkIndexDirty();
        return "已把这条记忆养回来，下次会正常想起。";
    }

    /// <summary>名字 → 分量。用于索引估算半衰期；没有关系快照时退回提及账本，再退回 50。</summary>
    internal Dictionary<string, int> BuildPersonWeightMap()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusPersonRelation relation in store.State.PersonRelations ?? new List<NexusPersonRelation>())
        {
            if (string.IsNullOrWhiteSpace(relation.Name)) continue;
            map[relation.Name] = Math.Clamp(relation.Weight <= 0 ? 50 : relation.Weight, 0, 100);
        }
        foreach (NexusMentionStat stat in store.State.MentionStats ?? new List<NexusMentionStat>())
        {
            if (string.IsNullOrWhiteSpace(stat.Name) || NexusPeopleEngine.IsQqNumber(stat.Name)) continue;
            if (map.ContainsKey(stat.Name.Trim())) continue;
            int weight = 20 + Math.Min(40, stat.MentionMessages * 2) + Math.Min(30, stat.SpokeMessages * 3);
            weight = Math.Clamp(weight, 0, 100);
            map[stat.Name.Trim()] = weight;
            foreach (string alias in stat.Aliases ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(alias) && !NexusPeopleEngine.IsQqNumber(alias))
                    map[alias.Trim()] = weight;
        }
        foreach (NexusPersonPortrait portrait in store.State.PersonPortraits ?? new List<NexusPersonPortrait>())
            if (!string.IsNullOrWhiteSpace(portrait.Name) && !map.ContainsKey(portrait.Name.Trim()))
                map[portrait.Name.Trim()] = 50;
        return map;
    }

    int PersonWeightForRecord(NexusRecord record, Dictionary<string, int> map)
    {
        int best = -1;
        foreach (string entity in record.Entities ?? new List<string>())
        {
            string name = (entity ?? "").Trim();
            if (name.Length == 0) continue;
            if (!map.TryGetValue(name, out int weight)) continue;
            if (weight > best) best = weight;
        }
        return best >= 0 ? best : 50;
    }

    /// <summary>
    /// 维护周期里跑一次渐进遗忘：每次最多褪一层，避免一口气把旧记忆全埋掉。
    /// 层级越高、人物分量越高，半衰期越长；L4/L5、置顶、约定不参与自动褪色。
    /// </summary>
    public int ApplyRetention(DateTime now)
    {
        if (readOnly) return 0;
        Dictionary<string, int> weights = BuildPersonWeightMap();
        int changed = 0;
        int archived = 0;
        lock (store.SyncRoot)
        {
            foreach (NexusRecord record in store.Records)
            {
                if (record.Pinned || record.Archived || record.Refuted) continue;
                if (record.Level is < 1 or > 3) continue;
                if (string.Equals(record.Kind, "constraint", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Kind, "request", StringComparison.OrdinalIgnoreCase)) continue;

                DateTime last = MaxTime(record.LastAccess, record.LastUserMention, record.UpdatedAt,
                    record.CreatedAt != default ? record.CreatedAt : record.EndTime);
                double ageDays = Math.Max(0, (now - last).TotalDays);
                int personWeight = PersonWeightForRecord(record, weights);
                double levelFactor = record.Level switch { 3 => 2.0, 2 => 1.4, _ => 1.0 };
                double halfLife = (7 + personWeight * 0.55) * levelFactor;
                if (halfLife <= 0) continue;

                int target = ageDays < halfLife * 0.6 ? 0
                    : ageDays < halfLife * 1.2 ? 1
                    : ageDays < halfLife * 2.4 ? 2
                    : 3;
                int stage = Math.Clamp(record.FadeStage, 0, 3);
                if (target == stage) continue;

                int next = target > stage ? stage + 1 : stage - 1;
                record.FadeStage = Math.Clamp(next, 0, 3);
                record.LastFadedAt = now;
                changed++;
                if (record.FadeStage >= 3)
                    AddEvent("fade", $"记忆沉睡：{record.Title}", record.Id);

                // 只让低层、长期没被真正用过的记忆沉睡归档；L3 只沉睡、不自动归档。
                if (record.FadeStage >= 3 && record.Level <= 2
                    && ageDays > halfLife * 3.5 && record.AccessCount <= 1)
                {
                    record.Archived = true;
                    archived++;
                    AddEvent("fade", $"记忆归档：{record.Title}", $"L{record.Level} · 沉睡 {record.FadeStage}/3");
                }
            }
        }
        if (changed > 0)
        {
            store.SaveRecords();
            MarkIndexDirty();
        }
        if (changed > 0 || archived > 0)
            logger.LogInformation("记忆中枢：渐进遗忘更新 {Changed} 条，归档 {Archived} 条", changed, archived);
        return changed;
    }

    static DateTime MaxTime(params DateTime[] values)
    {
        DateTime best = DateTime.MinValue;
        foreach (DateTime value in values)
            if (value > best) best = value;
        return best;
    }
}
