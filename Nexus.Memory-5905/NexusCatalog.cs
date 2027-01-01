using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Nexus.Memory;

/// <summary>
/// 常驻记忆目录：只放有界的「重要主题 + 记忆号」，细节按需 memory_search/open。
/// 目录在一个会话内保持稳定，避免每轮前缀抖动；引擎重启后才重建。
/// </summary>
public sealed partial class NexusEngine
{
    string catalogCache = "";
    DateTime catalogCacheStartedAt = DateTime.MinValue;
    int catalogCacheItems;

    void AppendCatalog(StringBuilder sb, List<NexusPromptSection> sections)
    {
        if (!config.EnableCatalogInjection) return;
        int budget = Math.Clamp(config.CatalogBudgetChars, 120, 1200);
        int topN = Math.Clamp(config.CatalogTopN, 1, 20);
        DateTime session = store.State.StartedAt;
        if (session != catalogCacheStartedAt || catalogCache.Length == 0)
        {
            catalogCacheStartedAt = session;
            catalogCache = BuildCatalogText(budget, topN, out catalogCacheItems);
        }
        if (catalogCache.Length == 0) return;
        sb.AppendLine("（我记得的几件事：）");
        sb.AppendLine(catalogCache.TrimEnd());
        sections.Add(new NexusPromptSection
        {
            Name = "目录", Budget = budget, Chars = catalogCache.Length, Items = catalogCacheItems
        });
    }

    string BuildCatalogText(int budget, int topN, out int items)
    {
        items = 0;
        var picked = store.Records
            .Where(r => r.Level >= 2 && !r.Archived && !r.Refuted)
            .Where(r => NexusChannel.IsMainScope(r.Scope))
            .Where(r => !HiddenForAuto(r.Visibility, r.KnownBy, NexusChannel.MainScope))
            .OrderByDescending(r => r.Pinned)
            .ThenByDescending(r => r.Support)
            .ThenByDescending(r => r.Importance)
            .ThenByDescending(r => r.Weight)
            .ThenByDescending(r => r.CreatedAt)
            .Take(topN)
            .ToList();
        if (picked.Count == 0) return "";

        var sb = new StringBuilder();
        foreach (NexusRecord record in picked)
        {
            string title = NexusText.Truncate(
                string.IsNullOrWhiteSpace(record.Title) ? NexusText.OneLine(record.Summary, 24) : record.Title, 24);
            if (title.Length == 0) continue;
            string id = NexusText.Truncate(record.Id, 40);
            string line = $"- 「{title}」〔{id}〕";
            if (sb.Length + line.Length + 1 > budget) break;
            sb.AppendLine(line);
            items++;
        }
        return sb.ToString();
    }
}
