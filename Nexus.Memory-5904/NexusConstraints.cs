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
    static readonly Regex MemoryNoisePattern = new(@"〔?\s*L\d\s*[·:：]\s*K-\d{6,}|K-\d{8,}|memory_open|memory_search|id\s*=\s*""", RegexOptions.Compiled);
    static readonly Regex LeadingNoisePattern = new(@"^\s*(?:>+\s*)?(?:[-*•·]\s*)?(?:\d{1,4}[-/月]\d{1,2}[-/日]?)?\s*(?:\d{1,2}:\d{2})?\s*(?:〔[^〕]*〕)?\s*", RegexOptions.Compiled);
    static readonly Regex SpacePattern = new(@"\s+", RegexOptions.Compiled);

    /// <summary>清掉引用块、列表符号、日期与记忆号，只留真正的约定句。</summary>
    public static string CleanLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = MemoryNoisePattern.Replace(text, " ");
        s = LeadingNoisePattern.Replace(s, "");
        s = SpacePattern.Replace(s, " ").Trim();
        s = s.Trim('，', ',', '“', '”', '"', '\'', '>', '-', '*', '·', ' ');
        if (s.StartsWith("约定：", StringComparison.Ordinal)) s = s[3..].Trim();
        return s;
    }

    /// <summary>抽取候选约定原句，最多 limit 条。</summary>
    public static List<string> Extract(string? text, int limit = 2, int minChars = 6, int maxChars = 160)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return result;
        string cleaned = TagPattern.Replace(text, "\n");
        foreach (string raw in Regex.Split(cleaned, @"[\r\n。！？!?；;]+"))
        {
            // 引用块里的旧事书签、记忆号、工具调用不是约定，先整行拒掉。
            if (MemoryNoisePattern.IsMatch(raw)) continue;
            string line = SpeakerPattern.Replace(raw, "").Trim().Trim('，', ',', '“', '”', '"', '\'');
            line = CleanLine(line);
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

    static readonly string[] SelfCommitmentCues =
    {
        "我会", "我以后", "我答应", "我保证", "我尽量", "我不会", "我记得", "我说好", "我约好"
    };

    static readonly string[] QuotedCommandCues =
    {
        "你让我", "你要我", "你希望我", "你要求我", "你叫我", "你喊我", "你说过", "你说以后", "你说要"
    };

    /// <summary>
    /// 只有她自己明确答应/承诺的句子，才配当“她的规矩”；
    /// 转述对方命令（你说/你让我…）不算。
    /// </summary>
    public static bool IsSelfCommitment(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (QuotedCommandCues.Any(c => text.Contains(c, StringComparison.Ordinal))) return false;
        return SelfCommitmentCues.Any(c => text.Contains(c, StringComparison.Ordinal));
    }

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
