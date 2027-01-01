using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.Extensions.Logging;

namespace Nexus.Memory;

/// <summary>
/// 夜间巩固：把最近的情景记忆合并成一条主题记忆（L3 沉淀）。
/// 和清醒审计分工：审计核对事实真假，巩固只负责合并与压缩，不新增没发生的事。
/// </summary>
public sealed partial class NexusEngine
{
    public async Task<string> MaybeConsolidateAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        if (readOnly) return "离线只读，不做夜间巩固。";
        if (!manual && !config.EnableConsolidation) return "夜间巩固未启用。";
        if (cancellationToken.IsCancellationRequested) return "已取消。";

        DateTime now = DateTime.Now;
        int interval = Math.Clamp(config.ConsolidationIntervalHours, 1, 168);
        if (!manual && store.State.LastConsolidationAt != default
            && now - store.State.LastConsolidationAt < TimeSpan.FromHours(interval))
            return "还没到下一次夜间巩固。";

        int window = Math.Clamp(config.ConsolidationWindowHours, 2, 240);
        int min = Math.Clamp(config.ConsolidationMinRecords, 2, 40);
        int max = Math.Clamp(config.ConsolidationMaxRecords, min, 40);
        DateTime from = now.AddHours(-window);

        List<NexusRecord> candidates = store.Records
            .Where(r => !r.Archived
                        && !r.Refuted
                        && r.Level <= 2
                        && r.CreatedAt >= from
                        && !r.Tags.Any(t => string.Equals(t, "夜间巩固", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(t, "已巩固", StringComparison.OrdinalIgnoreCase))
                        && !string.Equals(r.Kind, "rumination", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.CreatedAt)
            .Take(max)
            .ToList();
        if (candidates.Count < min)
        {
            store.State.LastConsolidationAt = now;
            store.State.LastConsolidationResult = $"候选不足（{candidates.Count}/{min}），本轮跳过。";
            store.SaveState();
            return store.State.LastConsolidationResult;
        }

        string title;
        string summary;
        List<string> tags = new();
        ILanguageModel? model = resolveModel();
        bool usedModel = false;
        if (model != null)
        {
            try
            {
                string? response = await CallModelAsync(model, BuildConsolidationPrompt(candidates),
                    "夜间巩固", cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(response))
                {
                    if (TryParseConsolidation(response, out string parsedTitle, out string parsedSummary,
                            out List<string> parsedTags))
                    {
                        title = parsedTitle;
                        summary = parsedSummary;
                        tags = parsedTags;
                        usedModel = true;
                    }
                    else
                    {
                        title = "";
                        summary = "";
                    }
                }
                else
                {
                    title = "";
                    summary = "";
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "记忆中枢：夜间巩固模型调用失败，回退本地合并");
                title = "";
                summary = "";
            }
        }
        else
        {
            title = "";
            summary = "";
        }

        if (!usedModel)
        {
            title = "最近这段时间的主题";
            summary = string.Join("\n", candidates
                .OrderBy(r => r.CreatedAt)
                .Select(r => "· " + NexusText.OneLine(r.Title + "：" + r.Summary, 120)));
            tags.Add("本地合并");
        }

        summary = NexusText.OneLine(summary, Math.Clamp(config.ConsolidationChars, 120, 1200));
        title = NexusText.OneLine(title, 40);
        if (title.Length == 0) title = "最近这段时间的主题";

        string scope = candidates
            .GroupBy(r => NexusChannel.NormalizeScope(r.Scope), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault() ?? NexusChannel.MainScope;

        var record = new NexusRecord
        {
            Id = NewRecordId("M"),
            Level = 3,
            Kind = "anchor",
            Title = title,
            Summary = summary,
            Tags = new List<string> { "夜间巩固" }.Concat(tags).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList(),
            Entities = NexusText.ExtractEntities(summary).Take(24).ToList(),
            StartTime = candidates.Min(r => r.StartTime == default ? r.CreatedAt : r.StartTime),
            EndTime = candidates.Max(r => r.EndTime == default ? r.CreatedAt : r.EndTime),
            CreatedAt = now,
            LastAccess = now,
            Weight = 1.1,
            Scope = scope,
            Mood = candidates.OrderByDescending(r => r.CreatedAt).FirstOrDefault()?.Mood ?? store.State.LastMoodLabel,
            SourceIds = candidates.Select(r => r.Id).ToList()
        };
        string content = summary + "\n\n---\n#### 来源记录\n" +
                         string.Join(", ", record.SourceIds.Take(40)) +
                         "\n（夜间巩固合并；需要细节可用 memory_open 回溯来源）";
        store.AddOrUpdateRecord(record, content);
        foreach (NexusRecord source in candidates)
        {
            if (!source.Tags.Any(t => string.Equals(t, "已巩固", StringComparison.OrdinalIgnoreCase)))
                source.Tags.Add("已巩固");
        }

        store.State.LastConsolidationAt = now;
        store.State.ConsolidationRuns++;
        store.State.LastConsolidationResult = $"{record.Id} · {title} · {candidates.Count} 条 → {summary.Length} 字";
        store.SaveRecords();
        store.SaveState();
        MarkIndexDirty();
        AddEvent("consolidate", store.State.LastConsolidationResult,
            usedModel ? "模型合并" : "本地合并");
        return "夜间巩固完成：" + store.State.LastConsolidationResult;
    }

    string BuildConsolidationPrompt(IReadOnlyList<NexusRecord> records)
    {
        var sb = new StringBuilder();
        sb.AppendLine("我在把最近这些事收成一页，方便以后想起来。");
        sb.AppendLine("只合并下面已经发生过的内容，不新增没发生的事，不写猜测，不写密码/证件/隐私。");
        sb.AppendLine("保留原记录里的不确定语气、进行时和来源（好像/可能/暂时/正在/打算/听说），不要把试探、传闻或暂时状态写成确定事实；保留时间顺序和具体原话。");
        sb.AppendLine("用第一人称写，像我自己在回忆；1~2 段自然叙述，不要小标题、不要分点、不要写字段。");
        sb.AppendLine("只写真正值得记住的 1~2 个瞬间，不要把每条流水都搬进去。");
        sb.AppendLine("保留具体的人、事、动作或一句原话（用「」标出且必须来自下面记录）；不要只写抽象概括。");
        sb.AppendLine();
        foreach (NexusRecord record in records.OrderBy(r => r.CreatedAt))
        {
            sb.AppendLine("---");
            sb.AppendLine("时间：" + record.CreatedAt.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine("标题：" + record.Title);
            sb.AppendLine("内容：" + NexusText.OneLine(record.Summary, 300));
            if (record.Tags.Count > 0) sb.AppendLine("标签：" + string.Join(" / ", record.Tags.Take(5)));
        }
        sb.AppendLine();
        sb.AppendLine("我要写出一页主题记忆：");
        sb.AppendLine("- title 短一点，能看出这段时间在讲什么。");
        sb.AppendLine("- summary 2~6 句，保留具体的人、事、时间；合并重复，不丢关键细节。");
        sb.AppendLine("- tags 2~4 个短标签。");
        sb.AppendLine("- 只输出 JSON：{\"title\":\"...\",\"summary\":\"...\",\"tags\":[\"...\",\"...\"]}");
        return sb.ToString();
    }

    static bool TryParseConsolidation(string raw, out string title, out string summary, out List<string> tags)
    {
        title = "";
        summary = "";
        tags = new List<string>();
        string text = (raw ?? "").Trim();
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text[start..(end + 1)]);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                title = (t.GetString() ?? "").Trim();
            if (root.TryGetProperty("summary", out JsonElement s) && s.ValueKind == JsonValueKind.String)
                summary = (s.GetString() ?? "").Trim();
            if (summary.Length == 0) return false;
            if (root.TryGetProperty("tags", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in tagEl.EnumerateArray())
                {
                    string tag = (item.GetString() ?? "").Trim();
                    if (tag.Length > 0 && !tags.Contains(tag)) tags.Add(tag);
                    if (tags.Count >= 4) break;
                }
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
