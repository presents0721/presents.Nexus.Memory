using System;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

/// <summary>
/// 从用户线索里认出时间表达，给「那年 / 去年夏天 / 5 月 12 号」这类召回加一个时间窗。
/// 只做软加成，不做硬过滤：认错时最多不加分，不会把正确旧事排除掉。
/// </summary>
public static class NexusTimeFacet
{
    static readonly Regex ExplicitDate = new(@"(?<y>19\d{2}|20\d{2})\s*年\s*(?<m>1[0-2]|[1-9])\s*月\s*(?<d>1?[0-9]|[12][0-9]|3[01])\s*[日号]?", RegexOptions.Compiled);
    static readonly Regex ExplicitMonth = new(@"(?<y>19\d{2}|20\d{2})\s*年\s*(?<m>1[0-2]|[1-9])\s*月", RegexOptions.Compiled);
    static readonly Regex ExplicitYear = new(@"(?<y>19\d{2}|20\d{2})\s*年", RegexOptions.Compiled);
    static readonly Regex RelativeYearMonth = new(@"(?<rel>前年|去年|今年)\s*(?<m>1[0-2]|[1-9])\s*月", RegexOptions.Compiled);
    static readonly Regex RelativeDay = new(@"(?<rel>前天|昨天|今天)", RegexOptions.Compiled);
    static readonly Regex RelativeMonth = new(@"(?<rel>上上个月|上个月|这个月|本月)", RegexOptions.Compiled);
    static readonly Regex RelativeWeek = new(@"(?<rel>上上周|上周|这周|本周)", RegexOptions.Compiled);
    static readonly Regex RelativeYear = new(@"(?<rel>前年|去年|今年)", RegexOptions.Compiled);
    static readonly Regex RelativeSeason = new(@"(?<rel>前年|去年|今年)?\s*(?<s>春|夏|秋|冬)天?", RegexOptions.Compiled);
    static readonly Regex BareDate = new(@"(?<m>1[0-2]|[1-9])\s*月\s*(?<d>1?[0-9]|[12][0-9]|3[01])\s*[日号]", RegexOptions.Compiled);
    static readonly Regex BareMonth = new(@"(?<m>1[0-2]|[1-9])\s*月", RegexOptions.Compiled);

    public sealed class Facet
    {
        public DateTime? Start { get; init; }
        public DateTime? End { get; init; }
        public string Label { get; init; } = "";
        public bool HasRange => Start.HasValue && End.HasValue;
    }

    public static Facet Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new Facet();
        DateTime now = DateTime.Now;

        Match m = ExplicitDate.Match(query);
        if (m.Success) return Range(
            new DateTime(Int(m, "y"), Int(m, "m"), Int(m, "d")),
            new DateTime(Int(m, "y"), Int(m, "m"), Int(m, "d")).AddDays(1),
            m.Value.Trim());

        m = ExplicitMonth.Match(query);
        if (m.Success) return MonthRange(Int(m, "y"), Int(m, "m"), m.Value.Trim());

        m = RelativeYearMonth.Match(query);
        if (m.Success)
        {
            int year = RelativeYearValue(m.Groups["rel"].Value, now);
            return MonthRange(year, Int(m, "m"), m.Value.Trim());
        }

        m = ExplicitYear.Match(query);
        if (m.Success) return YearRange(Int(m, "y"), m.Value.Trim());

        m = RelativeSeason.Match(query);
        if (m.Success)
        {
            int year = m.Groups["rel"].Success ? RelativeYearValue(m.Groups["rel"].Value, now) : now.Year;
            (DateTime start, DateTime end, string label) = SeasonRange(year, m.Groups["s"].Value, now);
            if (start > now) (start, end, label) = SeasonRange(year - 1, m.Groups["s"].Value, now);
            return Range(start, end, label);
        }

        m = RelativeDay.Match(query);
        if (m.Success)
        {
            int days = m.Groups["rel"].Value == "前天" ? 2 : m.Groups["rel"].Value == "昨天" ? 1 : 0;
            DateTime day = now.Date.AddDays(-days);
            return Range(day, day.AddDays(1), m.Value);
        }

        m = RelativeMonth.Match(query);
        if (m.Success)
        {
            int back = m.Groups["rel"].Value is "上上个月" ? 2 : m.Groups["rel"].Value is "上个月" ? 1 : 0;
            DateTime month = new DateTime(now.Year, now.Month, 1).AddMonths(-back);
            return MonthRange(month.Year, month.Month, m.Value);
        }

        m = RelativeWeek.Match(query);
        if (m.Success)
        {
            int back = m.Groups["rel"].Value is "上上周" ? 2 : m.Groups["rel"].Value is "上周" ? 1 : 0;
            DateTime monday = now.Date.AddDays(-((((int)now.DayOfWeek + 6) % 7) + 7 * back));
            return Range(monday, monday.AddDays(7), m.Value);
        }

        m = RelativeYear.Match(query);
        if (m.Success) return YearRange(RelativeYearValue(m.Groups["rel"].Value, now), m.Value);

        m = BareDate.Match(query);
        if (m.Success)
        {
            int year = now.Year;
            DateTime date = new DateTime(year, Int(m, "m"), Int(m, "d"));
            if (date > now.Date) date = new DateTime(year - 1, Int(m, "m"), Int(m, "d"));
            return Range(date, date.AddDays(1), m.Value.Trim());
        }

        m = BareMonth.Match(query);
        if (m.Success)
        {
            int month = Int(m, "m");
            int year = now.Month >= month ? now.Year : now.Year - 1;
            return MonthRange(year, month, m.Value.Trim());
        }

        return new Facet();
    }

    static Facet Range(DateTime start, DateTime end, string label)
        => new() { Start = start.Date, End = end.Date, Label = label };

    static Facet MonthRange(int year, int month, string label)
    {
        DateTime start = new(year, month, 1);
        return Range(start, start.AddMonths(1), label);
    }

    static Facet YearRange(int year, string label)
        => Range(new DateTime(year, 1, 1), new DateTime(year + 1, 1, 1), label);

    static (DateTime Start, DateTime End, string Label) SeasonRange(int year, string season, DateTime now)
    {
        int month = season switch { "春" => 3, "夏" => 6, "秋" => 9, _ => 12 };
        DateTime start = new(year, month, 1);
        return (start, start.AddMonths(3), $"{year}年{season}季");
    }

    static int RelativeYearValue(string rel, DateTime now)
        => rel switch { "前年" => now.Year - 2, "去年" => now.Year - 1, _ => now.Year };

    static int Int(Match match, string group)
        => int.Parse(match.Groups[group].Value);
}

/// <summary>
/// 结构化日期语义：MM-DD / M月D日 按每年重复，YYYY-MM-DD 只算当年一次；
/// 明天 / 后天 / 周末 / 下周 这类相对日期落成具体日子。纪念日与未完成事项共用这一套。
/// </summary>
public static class NexusEventDates
{
    static readonly Regex IsoDate = new(@"(\d{4})[-/](\d{1,2})[-/](\d{1,2})", RegexOptions.Compiled);
    static readonly Regex MonthDay = new(@"(?<![\d])(\d{1,2})月(\d{1,2})[日号]", RegexOptions.Compiled);
    static readonly Regex DashDay = new(@"(?<![\d])(\d{1,2})[-/](\d{1,2})(?![\d])", RegexOptions.Compiled);
    static readonly Regex WeekDay = new(@"下周([一二三四五六日天])", RegexOptions.Compiled);

    public sealed class EventDate
    {
        public DateTime At { get; init; }
        /// <summary>true = 每年重复（生日 / 纪念日）；false = 只发生一次</summary>
        public bool Annual { get; init; }
        public string Text { get; init; } = "";
    }

    public static bool TryParse(string? text, DateTime now, out EventDate? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string value = text;

        Match iso = IsoDate.Match(value);
        if (iso.Success)
        {
            int y = int.Parse(iso.Groups[1].Value);
            int m = int.Parse(iso.Groups[2].Value);
            int d = int.Parse(iso.Groups[3].Value);
            if (ValidDate(y, m, d)) { date = new EventDate { At = new DateTime(y, m, d), Annual = false, Text = iso.Value }; return true; }
        }

        if (value.Contains("大后天", StringComparison.Ordinal)) { date = new EventDate { At = now.Date.AddDays(3).AddHours(20), Annual = false, Text = "大后天" }; return true; }
        if (value.Contains("后天", StringComparison.Ordinal)) { date = new EventDate { At = now.Date.AddDays(2).AddHours(20), Annual = false, Text = "后天" }; return true; }
        if (value.Contains("明天", StringComparison.Ordinal)) { date = new EventDate { At = now.Date.AddDays(1).AddHours(20), Annual = false, Text = "明天" }; return true; }
        if (value.Contains("今天", StringComparison.Ordinal)) { date = new EventDate { At = now.Date.AddHours(20), Annual = false, Text = "今天" }; return true; }

        Match weekday = WeekDay.Match(value);
        if (weekday.Success)
        {
            int target = weekday.Groups[1].Value switch
            {
                "一" => 1, "二" => 2, "三" => 3, "四" => 4, "五" => 5, "六" => 6, _ => 0
            };
            DateTime monday = now.Date.AddDays(7 - (((int)now.DayOfWeek + 6) % 7));
            DateTime targetDay = target == 0 ? monday.AddDays(6) : monday.AddDays(target - 1);
            date = new EventDate { At = targetDay.AddHours(20), Annual = false, Text = weekday.Value };
            return true;
        }
        if (value.Contains("下周", StringComparison.Ordinal))
        {
            date = new EventDate { At = now.Date.AddDays(7).AddHours(20), Annual = false, Text = "下周" };
            return true;
        }

        if (value.Contains("周末", StringComparison.Ordinal))
        {
            int add = 7 - ((int)now.DayOfWeek + 6) % 7;
            date = new EventDate { At = now.Date.AddDays(add).AddHours(20), Annual = false, Text = "周末" };
            return true;
        }

        string rest = IsoDate.Replace(value, " ");
        Match md = MonthDay.Match(rest);
        if (!md.Success) md = DashDay.Match(rest);
        if (md.Success
            && int.TryParse(md.Groups[1].Value, out int month)
            && int.TryParse(md.Groups[2].Value, out int day)
            && ValidDate(now.Year, month, day))
        {
            date = new EventDate { At = new DateTime(now.Year, month, day), Annual = true, Text = md.Value.Trim() };
            return true;
        }
        return false;
    }

    /// <summary>文本里任意一个日期命中今天（年度日期按月日，一次性按完整日期）。</summary>
    public static bool MentionsToday(string? text, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match iso in IsoDate.Matches(text))
        {
            if (!int.TryParse(iso.Groups[1].Value, out int y) || !int.TryParse(iso.Groups[2].Value, out int m)
                || !int.TryParse(iso.Groups[3].Value, out int d)) continue;
            if (y == now.Year && m == now.Month && d == now.Day) return true;
        }
        string rest = IsoDate.Replace(text, " ");
        foreach (Match md in MonthDay.Matches(rest))
        {
            if (int.TryParse(md.Groups[1].Value, out int m) && int.TryParse(md.Groups[2].Value, out int d)
                && m == now.Month && d == now.Day) return true;
        }
        foreach (Match md in DashDay.Matches(rest))
        {
            if (int.TryParse(md.Groups[1].Value, out int m) && int.TryParse(md.Groups[2].Value, out int d)
                && ValidDate(now.Year, m, d) && m == now.Month && d == now.Day) return true;
        }
        return false;
    }

    /// <summary>把约定句落成下一次发生的时间；年度日期取下一次月日。</summary>
    public static bool TryNextOccurrence(string? text, DateTime now, out DateTime due)
    {
        due = default;
        if (!TryParse(text, now, out EventDate? date) || date == null) return false;
        if (!date.Annual)
        {
            due = date.At;
            return true;
        }
        DateTime at = new DateTime(now.Year, date.At.Month, Math.Min(date.At.Day, DateTime.DaysInMonth(now.Year, date.At.Month)), 20, 0, 0);
        if (at <= now) at = at.AddYears(1);
        due = at;
        return true;
    }

    static bool ValidDate(int year, int month, int day)
        => year >= 1900 && month >= 1 && month <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, Math.Clamp(month, 1, 12));
}
