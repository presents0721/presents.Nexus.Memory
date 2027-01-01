using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

public sealed class NexusPrivacyHit
{
    public string Source { get; set; } = "";
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Snippet { get; set; } = "";
}

public sealed class NexusPrivacyReport
{
    public DateTime At { get; set; } = DateTime.Now;
    public int Scanned { get; set; }
    public string Path { get; set; } = "";
    public List<NexusPrivacyHit> Rows { get; set; } = new();
    public Dictionary<string, int> ByKind { get; set; } = new();
    public int Hits => Rows.Count;
    public string KindText => string.Join(" · ", ByKind.OrderByDescending(x => x.Value).Select(x => x.Key + " " + x.Value));
}

/// <summary>
/// 本地隐私体检：扫记录摘要、矿脉与最近原文，找出手机号 / 邮箱 / 证件号 / 凭据词 / 自定义敏感词。
/// 只报告、只打码，绝不自动删除；确认后由用户到对应页签人工抹去。
/// </summary>
public static class NexusPrivacy
{
    static readonly Regex Phone = new(@"1[3-9]\d{9}", RegexOptions.Compiled);
    static readonly Regex Email = new(@"[\w.+-]+@[\w-]+\.[\w.]{2,}", RegexOptions.Compiled);
    static readonly Regex IdCard = new(@"\b\d{17}[\dXx]\b", RegexOptions.Compiled);
    static readonly Regex BankCard = new(@"\b\d{16,19}\b", RegexOptions.Compiled);
    static readonly Regex Credential = new(@"(?i)(password|passwd|token|api[_-]?key|secret|密码|密钥|口令|凭据)", RegexOptions.Compiled);

    public static NexusPrivacyReport Scan(IEnumerable<NexusRecord> records, IEnumerable<NexusFact> facts,
        IEnumerable<NexusTurn> turns, string reportPath, string extraWords, bool readOnly)
    {
        var report = new NexusPrivacyReport { At = DateTime.Now };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extra = (extraWords ?? "")
            .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length >= 2).Distinct().Take(20).ToList();

        int scanned = 0;
        void ScanText(string source, string id, string text)
        {
            if (report.Rows.Count >= 300 || string.IsNullOrWhiteSpace(text)) return;
            scanned++;
            Add(report, seen, "个人身份", source, id, text, Phone);
            Add(report, seen, "个人身份", source, id, text, Email);
            Add(report, seen, "个人身份", source, id, text, IdCard);
            Add(report, seen, "个人身份", source, id, text, BankCard);
            Add(report, seen, "凭据", source, id, text, Credential);
            foreach (string word in extra)
            {
                if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
                    AddHit(report, seen, "自定义敏感词", source, id, word, text, text.IndexOf(word, StringComparison.OrdinalIgnoreCase));
            }
        }

        foreach (NexusRecord record in records)
            ScanText("记录", record.Id, record.Title + " " + record.Summary);
        foreach (NexusFact fact in facts)
            ScanText("矿脉", fact.Id, fact.Subject + "·" + fact.Attribute + "：" + fact.Value);
        foreach (NexusTurn turn in turns.OrderByDescending(t => t.Ts).Take(5000))
            ScanText("原文", turn.Id, turn.Content);

        report.Scanned = scanned;
        report.ByKind = report.Rows.GroupBy(x => x.Kind, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        if (!readOnly)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# 记忆隐私体检");
                sb.AppendLine();
                sb.AppendLine($"生成时间：{report.At:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"扫描：{scanned} 段文本（记录摘要 / 矿脉 / 最近 5000 条原文）");
                sb.AppendLine($"命中：{report.Hits} 条" + (report.KindText.Length > 0 ? "（" + report.KindText + "）" : ""));
                sb.AppendLine();
                sb.AppendLine("本报告只做本地正则检查并打码，不自动删除任何东西；确认后请在对应页签人工抹去。");
                sb.AppendLine();
                if (report.Rows.Count == 0)
                {
                    sb.AppendLine("- 未发现明显的身份信息、凭据词或自定义敏感词。");
                }
                else
                {
                    sb.AppendLine("## 命中明细");
                    foreach (NexusPrivacyHit hit in report.Rows)
                        sb.AppendLine($"- [{hit.Source}] {hit.Id} · {hit.Kind} · {hit.Snippet}");
                }
                string? dir = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
                report.Path = reportPath;
            }
            catch { report.Path = ""; }
        }
        return report;
    }

    static void Add(NexusPrivacyReport report, HashSet<string> seen, string kind, string source, string id,
        string text, Regex pattern)
    {
        Match match = pattern.Match(text);
        if (!match.Success) return;
        AddHit(report, seen, kind, source, id, match.Value, text, match.Index);
    }

    static void AddHit(NexusPrivacyReport report, HashSet<string> seen, string kind, string source, string id,
        string matched, string text, int index)
    {
        string key = source + "|" + id + "|" + kind;
        if (!seen.Add(key)) return;
        int start = Math.Max(0, index - 34);
        int length = Math.Min(text.Length - start, 34 + Math.Max(0, matched.Length) + 34);
        string snippet = text.Substring(start, Math.Max(0, length)).Replace("\r", " ").Replace("\n", " ").Trim();
        snippet = Mask(snippet, matched);
        report.Rows.Add(new NexusPrivacyHit { Source = source, Id = id, Kind = kind, Snippet = snippet });
    }

    static string Mask(string text, string matched)
    {
        string result = text;
        foreach (Match m in Regex.Matches(text, @"\d{6,}"))
        {
            string digits = m.Value;
            string masked = digits.Length >= 11
                ? digits[..3] + "****" + digits[^4..]
                : digits[..Math.Min(3, digits.Length)] + "****";
            result = result.Replace(digits, masked);
        }
        if (matched.Contains('@', StringComparison.Ordinal))
        {
            int at = result.IndexOf('@', StringComparison.Ordinal);
            int left = at > 0 ? Math.Max(0, at - 12) : 0;
            if (at > left) result = result[..left] + "***" + result[at..];
        }
        return result;
    }
}
