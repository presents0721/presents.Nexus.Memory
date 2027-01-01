using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

/// <summary>
/// 显式检索的证据缺口提示：借鉴 dsh-soul 2.2 的「证据回查」，
/// 只在问历史/原因/是否成功、且命中里没有可核对原文时提醒模型别把推断说成定论。
/// 不改变检索本身，只加一行提示，避免桌宠硬编往事。
/// </summary>
public static class NexusEvidenceGap
{
    static readonly Regex Historical = new("当时|之前|原来|上次|昨天|前天|过去|历史|曾经|那时|那次",
        RegexOptions.Compiled);
    static readonly Regex Causal = new("为什么|为何|原因|是不是|是否|成功|完成|结果|后来",
        RegexOptions.Compiled);

    public static string Assess(string? query, IReadOnlyList<IndexHit>? hits)
    {
        string text = (query ?? "").Trim();
        if (text.Length == 0 || hits == null || hits.Count == 0) return "";
        if (!Historical.IsMatch(text) && !Causal.IsMatch(text)) return "";

        // 有原文轮次命中，模型可以直接打开核对，不需要额外提醒。
        if (hits.Any(h => string.Equals(h.Kind, "turn", StringComparison.OrdinalIgnoreCase)))
            return "";

        bool conflict = hits.Any(h => string.Equals(h.Kind, "fact", StringComparison.OrdinalIgnoreCase)
            && (IsStatus(h.Status, "conflict") || IsStatus(h.Status, "superseded")));
        if (conflict)
            return "〔证据提醒：结果里有旧值或冲突值，别当现状；以最新确认或原文为准。〕";

        bool solid = hits.Any(h => string.Equals(h.Kind, "fact", StringComparison.OrdinalIgnoreCase)
            && IsStatus(h.Status, "active") && !h.Stale && IsSolidEvidence(h.Evidence));
        if (solid) return "";

        return "〔证据提醒：只有提炼记录或推断，没有可核对的原文；别把推测说成确定发生过。需要原话就用 memory_open 翻对应轮次，或直接说记不清。〕";
    }

    static bool IsStatus(string? value, string expected)
        => string.Equals((value ?? "").Trim(), expected, StringComparison.OrdinalIgnoreCase);

    static bool IsSolidEvidence(string? evidence)
    {
        string value = (evidence ?? "").Trim().ToLowerInvariant();
        return value is "self" or "external" or "observed";
    }
}
