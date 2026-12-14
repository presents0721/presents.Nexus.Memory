using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

/// <summary>
/// 约定抽取：从用户消息里找祈使/规则句，保留原句。纯本地，零 token。
/// 只负责“候选”，是否升 L4 由引擎按支持度/明确要求决定。
/// </summary>
public static class NexusConstraints
{
    static readonly string[] Cues =
    {
        "不要", "别", "不许", "不准", "不能", "必须", "一定要", "只能", "记得", "记住",
        "以后", "每次", "答应我", "说好了", "约定", "约好", "规矩", "禁止", "别再", "别再叫"
    };

    static readonly string[] ExplicitCues =
    {
        "记住", "答应我", "说好了", "约好", "以后都", "以后一直", "这是规矩", "不许再", "不准再", "再也不要"
    };

    static readonly Regex TagPattern = new(@"\[(?:群聊消息|私聊消息)\([^)]*\)\]", RegexOptions.Compiled);
    static readonly Regex SpeakerPattern = new(@"^\s*\[[^\]]{1,20}\]\s*", RegexOptions.Compiled);
    static readonly Regex PunctPattern = new(@"[^\p{L}\p{N}]", RegexOptions.Compiled);

    /// <summary>抽取候选约定原句，最多 limit 条。</summary>
    public static List<string> Extract(string? text, int limit = 2, int minChars = 6, int maxChars = 160)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return result;
        string cleaned = TagPattern.Replace(text, "\n");
        foreach (string raw in Regex.Split(cleaned, @"[\r\n。！？!?；;]+"))
        {
            string line = SpeakerPattern.Replace(raw, "").Trim().Trim('，', ',', '“', '”', '"', '\'');
            if (line.Length < minChars || line.Length > maxChars) continue;
            if (line.StartsWith("[记忆中枢", StringComparison.Ordinal)) continue;
            if (line.EndsWith("吗", StringComparison.Ordinal) || line.EndsWith("呢", StringComparison.Ordinal)) continue;
            if (!Cues.Any(c => line.Contains(c, StringComparison.Ordinal))) continue;
            if (!result.Any(x => string.Equals(x, line, StringComparison.Ordinal))) result.Add(line);
            if (result.Count >= limit) break;
        }
        return result;
    }

    /// <summary>这句话是不是在明确要求“记下来/说定了”。</summary>
    public static bool IsExplicit(string text)
        => !string.IsNullOrWhiteSpace(text) && ExplicitCues.Any(c => text.Contains(c, StringComparison.Ordinal));

    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = PunctPattern.Replace(text, "");
        foreach (string lead in new[] { "以后", "请你", "请", "你", "我", "咱们", "我们" })
        {
            if (s.StartsWith(lead, StringComparison.Ordinal)) s = s[lead.Length..];
        }
        foreach (string neg in new[] { "不许", "不准", "禁止", "不可以", "不能", "不要", "别" })
            s = s.Replace(neg, "不要", StringComparison.Ordinal);
        foreach (string must in new[] { "一定要", "必须", "务必" })
            s = s.Replace(must, "必须", StringComparison.Ordinal);
        return s.ToLowerInvariant();
    }

    /// <summary>是否同一条约定：归一化相同，或两字重叠足够且否定极性一致。</summary>
    public static bool IsSame(string a, string b)
    {
        string na = Normalize(a), nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0) return false;
        if (string.Equals(na, nb, StringComparison.Ordinal)) return true;
        if (HasNegation(na) != HasNegation(nb)) return false;
        var sa = Bigrams(na);
        var sb = Bigrams(nb);
        if (sa.Count == 0 || sb.Count == 0) return false;
        double inter = sa.Intersect(sb).Count();
        double smaller = Math.Min(sa.Count, sb.Count);
        return smaller > 0 && inter / smaller >= 0.72;
    }

    static bool HasNegation(string s)
        => s.Contains("不要", StringComparison.Ordinal) || s.Contains("别", StringComparison.Ordinal)
           || s.Contains("不许", StringComparison.Ordinal) || s.Contains("不准", StringComparison.Ordinal)
           || s.Contains("不能", StringComparison.Ordinal) || s.Contains("禁止", StringComparison.Ordinal)
           || s.Contains("不准", StringComparison.Ordinal) || s.StartsWith("不", StringComparison.Ordinal);

    static HashSet<string> Bigrams(string s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < s.Length; i++) set.Add(s.Substring(i, 2));
        return set;
    }
}
