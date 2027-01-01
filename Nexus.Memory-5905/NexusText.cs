using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

public sealed class FactSeed
{
    public string Subject { get; set; } = "";
    public string Attribute { get; set; } = "";
    public string Value { get; set; } = "";
    public string Category { get; set; } = "general";
    public double Confidence { get; set; } = 0.78;
    /// <summary>true = 模型/手动给出的「主体|属性|值」，允许做冲突检测；启发式抽取只追加不判冲突。</summary>
    public bool Structured { get; set; }
    /// <summary>原句里有明确替换说法（改成/换成/不再…），允许保守地自动取代同组旧事实。</summary>
    public bool Replaces { get; set; }
    /// <summary>证据来源：self / external / observed / inference；空=交给调用方决定</summary>
    public string Evidence { get; set; } = "";
}

public sealed class OfficialArchive
{
    public int Level { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Summary { get; set; } = "";
    public string RawContent { get; set; } = "";
    public string FileName { get; set; } = "";
}

/// <summary>
/// 纯本地的文本处理：分词、实体抽取、事实抽取、摘要解析、官方存档解析。
/// 这里没有任何网络/模型调用，是「不烧 token」的地基。
/// </summary>
public static class NexusText
{
    static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "的","了","是","在","我","你","他","她","它","们","这","那","有","和","与","就","都","也","很","吗","呢","吧","啊","呀","哦","嗯",
        "上","下","中","个","要","会","能","去","来","说","看","给","把","被","让","还","又","而","及","或","但","如果","因为","所以",
        "然后","一个","什么","怎么","为什么","可以","没有","不是","就是","这个","那个","自己","现在","已经","还是","不过","然而","于是",
        "the","and","for","with","that","this","from","you","are","was","were","have","has","not","but","they","his","her","its","our",
        "ваш","что","как","для","или","это","его","она","они","мы","вы"
    };

    static readonly HashSet<string> GenericEntities = new(StringComparer.OrdinalIgnoreCase)
    {
        "事件","人物","关键事实","生活轨迹与人设发展","摘要","事实","实体","核心","原则","变化","内容概述","原始内容","压缩级别","时间范围",
        "长期记忆片段","时段定位","事件线","待办","教训","结论","备注","说明","用户","助手","系统","角色","主角","我","你"
    };

    static readonly Regex BoldRegex = new(@"\*\*([^\*\r\n]{1,32})\*\*", RegexOptions.Compiled);
    static readonly Regex PersonRegex = new(@"([\u4e00-\u9fa5A-Za-z0-9_·\-]{1,18})\s*[（(](\d{5,12})[)）]", RegexOptions.Compiled);
    static readonly Regex BookRegex = new(@"《([^》\r\n]{1,48})》", RegexOptions.Compiled);
    static readonly Regex QuoteRegex = new(@"[「“\""]([^」”\""\r\n]{2,28})[」”\""]", RegexOptions.Compiled);
    static readonly Regex LatinRegex = new(@"\b([A-Z][A-Za-z0-9_\-]{2,24})\b", RegexOptions.Compiled);
    static readonly Regex HeadingRegex = new(@"^#{1,6}\s+(.+)$", RegexOptions.Compiled);
    static readonly Regex BulletRegex = new(@"^[\-\*・•]\s+(.+)$", RegexOptions.Compiled);
    static readonly Regex XmlLineRegex = new(@"^\s*</?[A-Za-z][^>]*>?\s*$", RegexOptions.Compiled);
    static readonly Regex FenceRegex = new(@"```[\s\S]*?```", RegexOptions.Compiled);
    static readonly Regex ZeroWidthRegex = new(@"[\u200B-\u200D\uFEFF]", RegexOptions.Compiled);
    static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// 消息过滤器/框架/其它插件追加在用户消息末尾的圆括号说明。
    /// 这些不是用户原话，不能进记忆，也不能出现在注入里。
    /// </summary>
    static readonly string[] AppendedMetaPhrases =
    {
        "回复时请保持发言简洁",
        "禁用旁白",
        "积极使用系统提供的图片",
        "注意遵守【对话输出规范】",
        "对话输出规范",
        "对话输出示例",
        "通用工具要求",
        "报点提示",
        "现在的你：",
        "这会儿的你：",
        "以这句为准",
        "留半句",
        "别解释这句",
        "私聊模式",
        "1-200字",
        "如有必要可无上限",
        "跟对方随意聊天",
        "可调皮撒娇",
        "不用太正经"
    };

    /// <summary>去掉插件追加在正文末尾的元指令，只保留用户真正说的话。</summary>
    public static string StripAppendedMeta(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = text;
        foreach (string phrase in AppendedMetaPhrases)
        {
            s = Regex.Replace(
                s,
                @"[\(（][^\(\)（）]*" + Regex.Escape(phrase) + @"[^\(\)（）]*[\)）]",
                "",
                RegexOptions.Multiline);
        }
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    /// <summary>
    /// 自然注入块的零宽首尾标记（两个连续零宽空格，避免和普通文本里的单个零宽字符混淆）：
    /// 模型读到的是自然句，归档/持久化时能整块剥掉，不会把「你想起一些旧事」当成用户真说过的话。
    /// </summary>
    public const string NaturalInjectionMark = "\u200B\u200B";

    static readonly Regex NaturalInjectionBlockRegex =
        new(NaturalInjectionMark + @"[\s\S]*?" + NaturalInjectionMark, RegexOptions.Compiled);

    public static string WrapNaturalInjection(string? body)
    {
        string clean = (body ?? "").Replace("\u200B", "").Replace("\uFEFF", "").Trim();
        return clean.Length == 0 ? "" : NaturalInjectionMark + clean + NaturalInjectionMark;
    }

    public static string UnwrapNaturalInjection(string? block)
    {
        // 这里接到的通常就是一段独立的注入块本身。
        // 不能直接走 StripInjection：那条正则会连同整块内容一起删掉，
        // 结果是「把一条本来能写成隐藏记忆的近忆/回忆判成空」。
        string s = (block ?? "").Trim();
        if (s.StartsWith(NaturalInjectionMark, StringComparison.Ordinal))
            s = s[NaturalInjectionMark.Length..];
        if (s.EndsWith(NaturalInjectionMark, StringComparison.Ordinal))
            s = s[..^NaturalInjectionMark.Length];
        s = s.Replace(NaturalInjectionMark, "").Replace("\uFEFF", "").Trim();
        if (s.Contains("[记忆中枢·注入开始]", StringComparison.Ordinal))
            s = StripInjection(s);
        if (s.Length >= 2 && (s[0] == '（' || s[0] == '(') && (s[^1] == '）' || s[^1] == ')'))
            return s[1..^1].Trim();
        return s;
    }

    public static bool ContainsInjection(string? text)
        => !string.IsNullOrEmpty(text)
           && (text.Contains(NaturalInjectionMark, StringComparison.Ordinal)
               || text.Contains("[记忆中枢·", StringComparison.Ordinal));

    /// <summary>只剥掉记忆注入块，保留消息里的时间/来源标签和其它元信息。</summary>
    public static string StripInjection(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = NaturalInjectionBlockRegex.Replace(text, "");
        s = Regex.Replace(s, @"\[记忆中枢·注入开始\][\s\S]*?\[记忆中枢·注入结束\]", "", RegexOptions.Multiline);
        return s.Trim();
    }

    /// <summary>
    /// 内心独白的固定类型前缀：`[内省(模块名)]`。
    /// 它由生活层 / 情绪内化 / 记忆中枢写入，表示「她心里闪过的一句话」，
    /// 不是她对对方说过的真实回复；归档、压缩、日记、事实抽取都要排除。
    /// </summary>
    public const string InnerMemoryPrefix = "[内省(";

    public static bool IsInnerMemory(string? text)
        => !string.IsNullOrEmpty(text)
           && text.TrimStart().StartsWith(InnerMemoryPrefix, StringComparison.Ordinal);

    /// <summary>
    /// [时间(...)] 来自 MessageFilter 插件（开关 + 加戳间隔都满足时才前置），
    /// 不是宿主必然添加；可能叠多层，也可能完全不出现。剥的时候必须循环。
    /// </summary>
    public static string StripLeadingTime(string? message)
    {
        string text = (message ?? "").TrimStart();
        while (text.StartsWith("[时间", StringComparison.Ordinal))
        {
            int end = text.IndexOf(']');
            if (end < 0) break;
            string next = text[(end + 1)..].TrimStart();
            if (next == text) break;
            text = next;
        }
        return text;
    }

    /// <summary>从任意位置解析 [源(模块名)]；必须按 ")]" 定界，缺右括号视为无来源。</summary>
    public static string ExtractSourceModule(string? message)
    {
        string text = StripLeadingTime(message);
        int start = text.IndexOf("[源(", StringComparison.Ordinal);
        if (start < 0) return "";
        int open = start + 3;
        int close = text.IndexOf(")]", open, StringComparison.Ordinal);
        if (close <= open) return "";
        string module = text[open..close].Trim();
        if (module.Length == 0 || module.Length > 64) return "";
        foreach (char c in module)
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.')) return "";
        return module;
    }

    public static bool HasProactiveMarker(string? message)
        => StripLeadingTime(message).Contains("[主动轮]", StringComparison.Ordinal);

    /// <summary>旧消息兼容：只认「纯 [主动轮] + 纯占位（……）」，避免用户随口打出 marker 被误判。</summary>
    public static bool LooksLikeLegacyProactive(string? message)
    {
        string text = StripLeadingTime(message);
        if (!text.Contains("[主动轮]", StringComparison.Ordinal)) return false;
        if (!text.Contains("（……）", StringComparison.Ordinal)) return false;
        string body = text.Replace("[主动轮]", "", StringComparison.Ordinal)
                          .Replace("（……）", "", StringComparison.Ordinal)
                          .Trim();
        return body.Length == 0;
    }

    /// <summary>
    /// 主动轮统一判据：marker + 任意来源，或纯占位旧消息。
    /// 普通用户文本里出现 marker 不算主动轮。
    /// </summary>
    public static bool IsProactiveTurn(string? message)
    {
        string text = StripLeadingTime(message);
        if (!text.Contains("[主动轮]", StringComparison.Ordinal)) return false;
        return ExtractSourceModule(text).Length > 0 || LooksLikeLegacyProactive(text);
    }

    /// <summary>
    /// 生活层旧版主动路径（无 marker）只认两种完整格式；
    /// 只用于归档侧跳过，不做任何主动调度判断。
    /// </summary>
    public static bool IsLegacyLifeProactive(string? message)
    {
        string text = StripLeadingTime(message);
        const string src = "[源(NexusLifeModule)]";
        int at = text.IndexOf(src, StringComparison.Ordinal);
        if (at < 0) return false;
        string body = text[(at + src.Length)..].TrimStart();
        return body.StartsWith("（这条主动消息要发到 QQ 群", StringComparison.Ordinal)
            || body.StartsWith("接着刚才手上的事，主动说一句", StringComparison.Ordinal);
    }

    /// <summary>
    /// 生活层模拟出来的世界帧 / 日程 / 活动，不是用户说过的话。
    /// 旧版生活层把这些放在 user 位，记忆中枢曾把其中的「待会儿：15:00 读序言…」
    /// 抓成用户约定；这里用固定前缀识别，既用于新消息过滤，也用于清理旧账。
    /// </summary>
    public static bool LooksLikeLifeSimulated(string? message)
    {
        string text = StripLeadingTime(message).TrimStart();
        if (text.Length == 0) return false;
        // 旧版世界帧前面可能带 [源(NexusLifeModule)]，先剥掉再按正文前缀判断。
        if (text.StartsWith("[源(", StringComparison.Ordinal))
        {
            int close = text.IndexOf(")]", StringComparison.Ordinal);
            if (close > 3) text = text[(close + 2)..].TrimStart();
        }
        foreach (string prefix in LifeSimulatedPrefixes)
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return true;
        // 旧版事实行：现在是 12:39，你醒着，精神很好。正在做午饭…
        return text.StartsWith("现在是 ", StringComparison.Ordinal)
               && (text.Contains("，你醒着，", StringComparison.Ordinal)
                   || text.Contains("，你半梦半醒，", StringComparison.Ordinal));
    }

    static readonly string[] LifeSimulatedPrefixes =
    {
        "（生活层现状：", "待会儿：", "待会儿:",
        "今天没什么特别安排了", "最近你们聊到：", "还没聊完：",
        "此刻的念头：", "你今天的小事：", "你最近在做：",
        "你昨晚的梦：", "（你正做到一半", "（这会儿没谁跟你说话",
        "接着刚才手上的事，主动说一句", "（这条主动消息要发到 QQ 群"
    };

    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = StripMeta(text);
        s = ZeroWidthRegex.Replace(s, "");
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        return s.Trim();
    }

    public static bool IsCjk(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF);

    /// <summary>中文双字 + 英文单词 + 数字。用于 BM25，不需要任何模型。</summary>
    public static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return tokens;
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length < 2) { word.Clear(); return; }
            string w = word.ToString().ToLowerInvariant();
            word.Clear();
            if (!StopWords.Contains(w)) tokens.Add(w);
        }
        string s = text;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (IsCjk(c))
            {
                Flush();
                string one = c.ToString();
                if (!StopWords.Contains(one)) tokens.Add(one);
                if (i + 1 < s.Length && IsCjk(s[i + 1]))
                {
                    string two = s.Substring(i, 2);
                    if (!StopWords.Contains(two)) tokens.Add(two);
                }
            }
            else if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
            {
                word.Append(c);
            }
            else
            {
                Flush();
            }
        }
        Flush();
        return tokens;
    }

    /// <summary>抽取人物、作品、组织、技术名等实体。宁缺毋滥，避免图谱爆炸。</summary>
    public static List<string> ExtractEntities(string? text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string s = raw.Trim().Trim('*', '`', ' ', '，', ',', '。', '.', '：', ':', '；', ';', '、', '（', '）', '(', ')');
            if (s.Length < 2 || s.Length > 30) return;
            if (GenericEntities.Contains(s)) return;
            if (s.All(char.IsDigit)) return;
            if (s.StartsWith("第") && s.Length <= 4) return;
            set.Add(s);
        }

        foreach (Match m in PersonRegex.Matches(text))
        {
            Add(m.Groups[1].Value);
        }
        foreach (Match m in BoldRegex.Matches(text))
        {
            string v = m.Groups[1].Value;
            int paren = v.IndexOfAny(new[] { '（', '(' });
            if (paren > 0) Add(v[..paren]);
            else Add(v);
        }
        foreach (Match m in BookRegex.Matches(text)) Add(m.Groups[1].Value);
        foreach (Match m in QuoteRegex.Matches(text)) Add(m.Groups[1].Value);
        foreach (Match m in LatinRegex.Matches(text)) Add(m.Groups[1].Value);

        return set
            .Where(x => !GenericEntities.Contains(x))
            .OrderByDescending(x => PersonRegex.IsMatch(x) || x.Length <= 8)
            .ThenBy(x => x.Length)
            .Take(24)
            .ToList();
    }

    /// <summary>
    /// 从摘要文本里抽取「主体/属性/值」事实，零模型调用。
    /// 只抽取人物 / 关键事实 / 原则 / 关系这几类稳定信息；事件流水不进入事实池，避免污染。
    /// </summary>
    public static List<FactSeed> ExtractFacts(string? summary, int maxFacts)
    {
        var facts = new List<FactSeed>();
        if (string.IsNullOrWhiteSpace(summary) || maxFacts <= 0) return facts;
        string section = "";
        foreach (string rawLine in summary.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            Match heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                section = heading.Groups[1].Value.Trim();
                continue;
            }

            Match bullet = BulletRegex.Match(line);
            if (!bullet.Success) continue;
            string body = bullet.Groups[1].Value.Trim();
            if (body.Length < 8) continue;
            if (IsTechnicalLine(body)) continue;

            // 模型结构化事实：主体|属性|值|类别
            if (body.Count(c => c == '|') >= 2)
            {
                string[] parts = body.Split('|');
                if (parts.Length >= 3)
                {
                    string subject = parts[0].Trim();
                    string attribute = parts[1].Trim();
                    string value = parts.Length >= 4
                        ? string.Join("|", parts.Skip(2).Take(parts.Length - 3)).Trim()
                        : string.Join("|", parts.Skip(2)).Trim();
                    if (subject.Length is > 0 and < 40 && value.Length >= 2)
                    {
                        facts.Add(new FactSeed
                        {
                            Subject = Truncate(subject, 40),
                            Attribute = attribute.Length == 0 ? "事实" : Truncate(attribute, 24),
                            Value = Truncate(value, 300),
                            Category = parts.Length >= 4 ? Truncate(parts[^1].Trim(), 16) : CategoryOf(section),
                            Confidence = 0.9,
                            Structured = true,
                            Replaces = HasReplacementCue(body)
                        });
                        if (facts.Count >= maxFacts) break;
                    }
                }
                continue;
            }

            string category = CategoryOf(section);
            // 事件流水不抽事实；事件本身已经在 L1/L2 记录里。
            if (category is "event" or "general") continue;
            if (IsLowValueLine(body)) continue;

            if (body.Length > 500) body = Truncate(body, 500);
            string boldSubject = "";
            Match bold = Regex.Match(body, @"^\*\*([^\*\r\n]{1,32})\*\*\s*[：:]\s*(.+)$");
            if (bold.Success)
            {
                boldSubject = bold.Groups[1].Value.Trim();
                body = bold.Groups[2].Value.Trim();
            }
            string plainSubject = "";
            int colon = body.IndexOfAny(new[] { '：', ':' });
            if (colon > 0 && colon <= 24)
            {
                string candidate = body[..colon].Trim().Trim('*', ' ');
                if (candidate.Length is >= 2 and <= 20 && !candidate.Contains('。'))
                {
                    plainSubject = candidate;
                    body = body[(colon + 1)..].Trim();
                }
            }
            if (body.Length < 6 || IsLowValueLine(body)) continue;

            string subjectFinal = boldSubject.Length > 0 ? boldSubject
                : category == "rule" ? "核心准则"
                : category == "person" ? "人物"
                : plainSubject.Length > 0 ? plainSubject
                : "世界";
            if (GenericEntities.Contains(subjectFinal)) subjectFinal = category == "rule" ? "核心准则" : "世界";
            string attributeFinal = category switch
            {
                "person" => "人物",
                "rule" => "原则",
                "relation" => "关系",
                _ => plainSubject.Length > 0 ? "关键事实" : "关键事实"
            };
            if (plainSubject.Length > 0 && category == "fact")
                subjectFinal = plainSubject;

            facts.Add(new FactSeed
            {
                Subject = Truncate(subjectFinal, 40),
                Attribute = attributeFinal,
                Value = Truncate(body, 300),
                Category = category,
                Confidence = boldSubject.Length > 0 || plainSubject.Length > 0 ? 0.86 : 0.74
            });
            if (facts.Count >= maxFacts) break;
        }

        // 去重（同一句只留一次）
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return facts.Where(f =>
        {
            string key = NexusFact.NormalizeKey(f.Subject + "|" + f.Attribute + "|" + f.Value);
            return key.Length > 0 && seen.Add(key);
        }).ToList();
    }

    public static bool IsLowValueLine(string body)
    {
        if (body.Length < 6) return true;
        if (Regex.IsMatch(body, @"^(程序重启|程序关闭|启动程序|关闭程序|打招呼|道别|睡觉|晚安|早安)")) return true;
        if (body.Contains("程序重启", StringComparison.Ordinal) || body.Contains("程序关闭", StringComparison.Ordinal))
            return body.Length < 60;
        return false;
    }

    /// <summary>插件标签、报错、参数、元指令、数值调试不是角色记忆，不进入事实池，也不注入对话。</summary>
    public static bool IsTechnicalLine(string? body)
    {
        string s = (body ?? "").Trim();
        if (s.Length < 6) return true;
        return s.Contains("<Speak", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<PetFace", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<PetGesture", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<QChat", StringComparison.OrdinalIgnoreCase)
            || s.Contains("报错", StringComparison.Ordinal)
            || s.Contains("编译失败", StringComparison.Ordinal)
            || s.Contains("标签执行", StringComparison.Ordinal)
            || s.Contains("插件中", StringComparison.Ordinal)
            || s.Contains("欲望±0", StringComparison.Ordinal)
            || s.Contains("私聊模式", StringComparison.Ordinal)
            || s.Contains("1-200字", StringComparison.Ordinal)
            || s.Contains("如有必要可无上限", StringComparison.Ordinal)
            || s.Contains("API", StringComparison.OrdinalIgnoreCase)
            || s.Contains("token", StringComparison.OrdinalIgnoreCase);
    }

    static string CategoryOf(string section)
    {
        if (section.Contains("人物") || section.Contains("画像") || section.Contains("角色")) return "person";
        if (section.Contains("关系") || section.Contains("人际") || section.Contains("社交")) return "relation";
        if (section.Contains("原则") || section.Contains("准则") || section.Contains("雷区") || section.Contains("偏好")
            || section.Contains("规则") || section.Contains("约定") || section.Contains("禁忌") || section.Contains("铁律"))
            return "rule";
        if (section.Contains("关键事实") || section.Contains("事实") || section.Contains("结论")
            || section.Contains("教训") || section.Contains("认知") || section.Contains("经验"))
            return "fact";
        if (section.Contains("事件") || section.Contains("时间线") || section.Contains("经历")
            || section.Contains("生活轨迹") || section.Contains("变化"))
            return "event";
        return "general";
    }

    /// <summary>解析模型返回的记忆 JSON。无论模型怎么跑偏都保证有一份可用摘要。</summary>
    public static string ParseMemoryResponse(string? raw, int maxSummaryChars,
        out List<string> rawFacts, out List<string> entities)
    {
        rawFacts = new List<string>();
        entities = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = raw.Trim();
        text = text.Replace("```json", "```").Replace("```JSON", "```");
        int fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            int end = text.IndexOf("```", fence + 3, StringComparison.Ordinal);
            if (end > fence) text = text[(fence + 3)..end];
        }
        text = text.Trim();

        int objStart = text.IndexOf('{');
        int objEnd = text.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
        {
            string json = text[objStart..(objEnd + 1)];
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                JsonElement root = doc.RootElement;
                string summary = root.TryGetProperty("summary", out JsonElement se) ? (se.GetString() ?? "") : "";
                if (root.TryGetProperty("facts", out JsonElement fe) && fe.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in fe.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            rawFacts.Add(item.GetString() ?? "");
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            string s = item.TryGetProperty("subject", out JsonElement a) ? (a.GetString() ?? "") : "";
                            string p = item.TryGetProperty("attribute", out JsonElement b) ? (b.GetString() ?? "") : "";
                            string v = item.TryGetProperty("value", out JsonElement c) ? (c.GetString() ?? "") : "";
                            string cat = item.TryGetProperty("category", out JsonElement d) ? (d.GetString() ?? "") : "";
                            if (v.Length > 0) rawFacts.Add($"{s}|{p}|{v}|{cat}");
                        }
                    }
                }
                if (root.TryGetProperty("entities", out JsonElement ee) && ee.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in ee.EnumerateArray())
                    {
                        string? v = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(v)) entities.Add(v!);
                    }
                }
                if (!string.IsNullOrWhiteSpace(summary))
                    return TruncateClean(summary, maxSummaryChars);
            }
            catch
            {
                // 继续走正则回退
            }

            Match sm = Regex.Match(json, @"""summary""\s*:\s*""((?:\\.|[^""\\])*)""", RegexOptions.Singleline);
            if (sm.Success)
            {
                try
                {
                    string decoded = JsonSerializer.Deserialize<string>("\"" + sm.Groups[1].Value + "\"") ?? "";
                    if (!string.IsNullOrWhiteSpace(decoded)) return TruncateClean(decoded, maxSummaryChars);
                }
                catch { }
            }
        }

        // 完全非 JSON：把整段当摘要（清掉 XML/代码），同时尝试找事实行
        foreach (string line in text.Split('\n'))
        {
            string t = line.Trim().TrimStart('-', '*', '・', '•', ' ').Trim();
            if (t.Count(c => c == '|') >= 2) rawFacts.Add(t);
        }
        return TruncateClean(text, maxSummaryChars);
    }

    public static string TruncateClean(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = StripAppendedMeta(RemoveJunkLines(text));
        // 保留分节结构，只折叠每行内部空白
        var lines = new List<string>();
        foreach (string raw in s.Split('\n'))
        {
            string line = WhitespaceRegex.Replace(raw, " ").Trim();
            lines.Add(line);
        }
        s = string.Join("\n", lines).Trim();
        while (s.Contains("\n\n\n")) s = s.Replace("\n\n\n", "\n\n");
        if (maxChars > 0 && s.Length > maxChars)
        {
            int cut = Math.Max(0, maxChars - 1);
            int boundary = s.LastIndexOf('\n', Math.Max(0, cut - 1));
            if (boundary > cut / 2) cut = boundary;
            else
            {
                int lastStop = -1;
                for (int i = Math.Min(cut, s.Length - 1); i > cut - 60 && i > 0; i--)
                {
                    char c = s[i];
                    if (c is '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';')
                    {
                        lastStop = i;
                        break;
                    }
                }
                if (lastStop > 0) cut = lastStop + 1;
            }
            s = s[..cut].TrimEnd();
            if (cut < maxChars - 1 && s.Length > 0 && !s.EndsWith("…", StringComparison.Ordinal))
                s += "…";
        }
        return s.Trim();
    }

    /// <summary>清掉模型偶尔混进来的工具 XML、代码围栏、纯符号行。</summary>
    public static string RemoveJunkLines(string text)
    {
        var kept = new List<string>();
        bool inFence = false;
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            string t = line.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            if (t.Length == 0) { kept.Add(""); continue; }
            if (t.StartsWith("[记忆存档(", StringComparison.Ordinal)) continue;
            if (t.StartsWith("[记忆中枢·", StringComparison.Ordinal)) continue;
            if (t.StartsWith("[消息来源(", StringComparison.Ordinal)) continue;
            if (XmlLineRegex.IsMatch(t)) continue;
            if (Regex.IsMatch(t, @"^</?[A-Za-z][^>]*>.*</[A-Za-z][^>]*>$")) continue;
            if (Regex.IsMatch(t, @"^(import |from |def |class |print\(|os\.|return |for .* in |if .*:)")) continue;
            if (t.All(c => char.IsPunctuation(c) || char.IsSymbol(c))) continue;
            kept.Add(line);
        }
        return string.Join("\n", kept).Trim();
    }

    /// <summary>零 token 抽取式摘要，作为模型失败/关闭时的回退。</summary>
    public static string ExtractiveSummary(IReadOnlyList<NexusHistoryMessage> turns, int maxChars)
    {
        if (turns.Count == 0) return "（本段没有可用的对话内容）";
        var lines = new List<string>();
        DateTime start = turns[0].Ts == default ? DateTime.Now : turns[0].Ts;
        DateTime end = turns[^1].Ts == default ? DateTime.Now : turns[^1].Ts;
        var sb = new StringBuilder();
        sb.AppendLine($"#### 事件（{start:MM-dd HH:mm} ~ {end:MM-dd HH:mm}）");
        int budget = Math.Max(120, maxChars - 60);
        foreach (NexusHistoryMessage turn in turns)
        {
            string body = RemoveJunkLines(turn.Content ?? "");
            body = WhitespaceRegex.Replace(body, " ").Trim();
            if (body.Length == 0) continue;
            if (body.Length > 90) body = Truncate(body, 90);
            string who = turn.Role.Contains("user", StringComparison.OrdinalIgnoreCase) ? "用户" : "角色";
            string line = $"- {who}：{body}";
            if (sb.Length + line.Length > budget) break;
            sb.AppendLine(line);
            lines.Add(line);
        }
        if (lines.Count == 0) sb.AppendLine("- （本段对话以寒暄/工具调用为主，无长期信息）");
        return TruncateClean(sb.ToString(), maxChars);
    }

    public static string MakeTitle(string summary, string fallback)
    {
        if (string.IsNullOrWhiteSpace(summary)) return fallback;
        string first = "";
        foreach (string raw in summary.Split('\n'))
        {
            string line = raw.Trim().Trim('#', ' ', '*', '-', '・', '•');
            if (line.Length < 4) continue;
            if (line.EndsWith("：", StringComparison.Ordinal) || line.EndsWith(":", StringComparison.Ordinal)) continue;
            first = line;
            break;
        }
        if (first.Length == 0) first = summary;
        first = first.Replace("\n", " ");
        return Truncate(first, 34);
    }

    public static string Snippet(string? summary, string query, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(summary)) return "";
        HashSet<string> qt = new(Tokenize(query), StringComparer.Ordinal);
        string best = "";
        double bestScore = -1;
        foreach (string raw in summary.Split('\n'))
        {
            string line = raw.Trim().TrimStart('#', '-', '*', '・', '•', ' ').Trim();
            if (line.Length < 4) continue;
            if (line.EndsWith("：", StringComparison.Ordinal) || line.EndsWith(":", StringComparison.Ordinal)) continue;
            double score = 0;
            foreach (string token in Tokenize(line))
                if (qt.Contains(token)) score += 1;
            score = score / Math.Max(1, Math.Sqrt(line.Length));
            if (score > bestScore)
            {
                bestScore = score;
                best = line;
            }
        }
        if (best.Length == 0) best = summary;
        return Truncate(best.Replace("\n", " "), maxChars);
    }

    public static double Similarity(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return 0;
        var sa = Bigrams(a);
        var sb = Bigrams(b);
        if (sa.Count == 0 || sb.Count == 0) return 0;
        int inter = sa.Count(x => sb.Contains(x));
        int union = sa.Count + sb.Count - inter;
        return union <= 0 ? 0 : (double)inter / union;
    }

    public static HashSet<string> Bigrams(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        string s = new string(text.Where(char.IsLetterOrDigit).ToArray());
        for (int i = 0; i + 1 < s.Length; i++)
            set.Add(s.Substring(i, 2));
        return set;
    }

    static readonly string[] ReplacementCues =
    {
        "改成", "换成", "改为", "换为", "改用", "不再", "现在是", "目前是", "以后用",
        "统一用", "统一改成", "弃用", "停止使用", "替代", "取代", "换掉", "不用了"
    };

    static readonly string[] NegationCues =
    {
        "不要", "不用", "不能", "不得", "禁止", "别再", "别用", "勿", "无需", "不必",
        "不再", "不准", "不允许", "不可以"
    };

    /// <summary>原句里有没有明确替换说法；只有这种句子才允许自动取代同组旧事实。</summary>
    public static bool HasReplacementCue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return ReplacementCues.Any(cue => text.Contains(cue, StringComparison.Ordinal));
    }

    /// <summary>两句的否定倾向是否相反；相反时不能按相似度合并。</summary>
    public static bool IsOppositePolarity(string? a, string? b)
        => HasNegationCue(a) != HasNegationCue(b);

    static bool HasNegationCue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return NegationCues.Any(cue => text.Contains(cue, StringComparison.Ordinal));
    }

    public static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (maxChars <= 0 || text.Length <= maxChars) return text;
        return text[..Math.Max(1, maxChars - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// 水填平：给一组正文算一个统一的截断上限，让它们在预算内尽量公平地各留一截。
    /// 顺序分配时，排在前面的长正文会把预算吃光，后面的短正文只能剩几个字；
    /// 统一上限则相反——不超过上限的正文一个字不动，超出的各自截到同一长度。
    /// <paramref name="floorChars"/> 是短正文保护线：预算够时，短正文完整保留，只在长正文之间水填平。
    /// 返回 0 表示预算连「每条留一个字」都放不下。
    /// </summary>
    public static int FairCap(IReadOnlyList<string> texts, int budgetChars, int floorChars = 0)
    {
        if (texts == null || texts.Count == 0 || budgetChars <= 0) return 0;
        int longest = 0;
        foreach (string text in texts)
            if (!string.IsNullOrEmpty(text) && text.Length > longest) longest = text.Length;
        if (longest == 0) return 0;
        if (CappedLength(texts, longest) <= budgetChars) return longest;

        if (floorChars > 0)
        {
            long shortCost = 0;
            int shortCount = 0;
            var longTexts = new List<string>();
            foreach (string text in texts)
            {
                if (string.IsNullOrEmpty(text)) continue;
                if (text.Length <= floorChars) { shortCost += text.Length; shortCount++; }
                else longTexts.Add(text);
            }
            if (shortCount > 0 && shortCost + longTexts.Count <= budgetChars)
                return longTexts.Count == 0 ? floorChars : BinaryCap(longTexts, (int)(budgetChars - shortCost));
        }
        return BinaryCap(texts, budgetChars);
    }

    static int BinaryCap(IReadOnlyList<string> texts, int budgetChars)
    {
        int longest = 0;
        foreach (string text in texts)
            if (!string.IsNullOrEmpty(text) && text.Length > longest) longest = text.Length;
        if (longest == 0 || budgetChars <= 0) return 0;
        int low = 0;
        int high = longest;
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            if (CappedLength(texts, mid) <= budgetChars) low = mid;
            else high = mid - 1;
        }
        return low;
    }

    static long CappedLength(IReadOnlyList<string> texts, int cap)
    {
        long total = 0;
        foreach (string text in texts)
            if (!string.IsNullOrEmpty(text)) total += Math.Min(text.Length, cap);
        return total;
    }

    public static double EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0, other = 0;
        foreach (char c in text)
            if (IsCjk(c)) cjk++;
            else if (!char.IsWhiteSpace(c)) other++;
        return cjk * 0.72 + other * 0.28;
    }

    public static string ShortDate(DateTime time)
    {
        if (time == default) return "未知时间";
        if (time.Year == DateTime.Now.Year) return time.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static string TimeRange(DateTime start, DateTime end)
    {
        if (start == default && end == default) return "未知时间";
        if (start == default) return ShortDate(end);
        if (end == default || end < start) return ShortDate(start);
        if (start.Date == end.Date) return $"{start:MM-dd HH:mm}~{end:HH:mm}";
        return $"{ShortDate(start)} ~ {ShortDate(end)}";
    }

    public static string EscapeHtml(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&#39;");
    }

    public static string OneLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = WhitespaceRegex.Replace(StripMeta(text).Replace("\n", " "), " ").Trim();
        return Truncate(s, maxChars);
    }

    /// <summary>取第一句（或第一行），用于提示词里的紧凑摘要。</summary>
    public static string FirstSentence(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string[] lines = StripMeta(text).Replace("\r\n", "\n").Split('\n');
        foreach (string raw in lines)
        {
            string s = raw.Trim().TrimStart('#', ' ', '-', '·', '*', '▌').Trim();
            if (s.Length < 8) continue;
            if (s.EndsWith("：", StringComparison.Ordinal) || s.EndsWith(":", StringComparison.Ordinal)) continue;
            if (s is "事件" or "人物" or "关键事实" or "生活轨迹与人设发展" or "时段定位" or "事件线" or "变化"
                or "长期记忆片段" or "摘要" or "原则" or "教训") continue;
            int cut = s.Length;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c is '。' or '！' or '？' or '\n' or '；')
                {
                    cut = i + 1;
                    break;
                }
            }
            s = s[..cut].Trim();
            if (s.Length > 0) return Truncate(s, maxChars);
        }
        // 全是短标题时退回原来的第一句
        string fallback = text.Trim().TrimStart('#', ' ', '-', '·', '*', '▌');
        int stop = fallback.IndexOfAny(new[] { '。', '！', '？', '\n', '；' });
        if (stop > 0) fallback = fallback[..(stop + 1)];
        return Truncate(fallback.Trim(), maxChars);
    }

    /// <summary>去掉摘要开头与标题重复的部分，避免提示词里同一句话出现两遍。</summary>
    public static string StripTitlePrefix(string? text, string? title)
    {
        string s = (text ?? "").Trim().TrimStart('#', ' ', '-', '·', '*');
        string t = (title ?? "").Trim().TrimStart('#', ' ', '-', '·', '*');
        // 标题被截断时不要硬切，避免把正文切成半句话
        if (t.EndsWith("…", StringComparison.Ordinal)) return s;
        t = t.TrimEnd('…');
        if (t.Length >= 4 && s.StartsWith(t, StringComparison.Ordinal))
            s = s[t.Length..].TrimStart('：', ':', ' ', '-', '·');
        return s;
    }

    /// <summary>解析官方 Alife.Function.Memory 的存档格式。</summary>
    public static OfficialArchive? ParseOfficialArchive(string text, string fileName)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var archive = new OfficialArchive { FileName = fileName };
        Match lm = Regex.Match(text, @"压缩级别\s*[：:]\s*(\d+)");
        int parsedLevel = 0;
        if (lm.Success) int.TryParse(lm.Groups[1].Value, out parsedLevel);
        archive.Level = parsedLevel > 0 ? parsedLevel : ParseLevelFromName(fileName);
        if (archive.Level <= 0) archive.Level = 1;

        Match tm = Regex.Match(text, @"时间范围\s*[：:]\s*([^\r\n]+)");
        if (tm.Success)
        {
            string[] parts = tm.Groups[1].Value.Split(" 到 ", StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                archive.Start = ParseLooseTime(parts[0]);
                archive.End = ParseLooseTime(parts[1]);
            }
        }

        archive.Summary = ExtractFencedBlock(text, "内容概述");
        archive.RawContent = ExtractFencedBlock(text, "原始内容");
        if (archive.Summary.Length == 0) archive.Summary = Truncate(text, 3000);
        if (archive.RawContent.Length == 0) archive.RawContent = archive.Summary;
        return archive;
    }

    static string ExtractFencedBlock(string text, string header)
    {
        int h = text.IndexOf(header, StringComparison.Ordinal);
        if (h < 0) return "";
        int start = text.IndexOf("```", h, StringComparison.Ordinal);
        if (start < 0) return "";
        int bodyStart = start + 3;
        while (bodyStart < text.Length && (text[bodyStart] == '\r' || text[bodyStart] == '\n')) bodyStart++;
        int end = text.IndexOf("```", bodyStart, StringComparison.Ordinal);
        if (end < 0) end = text.Length;
        return text[bodyStart..end].Trim();
    }

    static int ParseLevelFromName(string fileName)
    {
        Match m = Regex.Match(fileName, @"^(\d+)-");
        return m.Success && int.TryParse(m.Groups[1].Value, out int l) ? l : 0;
    }

    static DateTime ParseLooseTime(string text)
    {
        text = text.Trim();
        int plus = text.IndexOf(" +", StringComparison.Ordinal);
        if (plus > 0) text = text[..plus].Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTimeOffset dto))
            return dto.LocalDateTime;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime dt))
            return dt;
        return DateTime.Now;
    }

    /// <summary>从消息内容里解析时间戳。兼容 v5 的 [时间(yyyy-MM-dd HH:mm:ss)] 和旧格式。</summary>
    public static DateTime? ExtractTimestamp(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        Match m = Regex.Match(content, @"\[时间\((\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\)\]");
        if (!m.Success)
            m = Regex.Match(content, @"当前时间\s*[：:]\s*\[?(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]?");
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
            return dt;
        return null;
    }

    /// <summary>去掉行首时间/来源标签，得到正文。</summary>
    public static string StripMeta(string? content)
    {
        if (string.IsNullOrEmpty(content)) return "";
        // 先整段剥掉插件自己追加的注入块（自然句或旧版显式块），再做消息过滤器/行首标签清理
        string s = StripInjection(content);
        s = StripAppendedMeta(s);
        s = Regex.Replace(s, @"^\s*\[[^\r\n]{0,40}\]\s*\n?", "", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s*当前时间\s*[：:]\s*\[[^\]]*\]\s*\n?", "", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s*\[时间\([^\]]*\)\]\s*\n?", "", RegexOptions.Multiline);
        // 一行里可能连着多个来源标签（[时间][源][私聊消息]），反复剥到干净为止
        for (int i = 0; i < 4; i++)
        {
            string next = Regex.Replace(s, @"^\s*\[[^\r\n\[\]]{0,60}\]\s*", "", RegexOptions.Multiline);
            if (next == s) break;
            s = next;
        }
        return s.Trim();
    }
}
