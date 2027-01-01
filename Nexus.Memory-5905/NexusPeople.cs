using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

/// <summary>
/// 人物画像引擎：把星图里的人物节点（含 QQ 号、昵称、群组）按人聚合别名、事实、关系与近期记忆。
/// 卡片按池（主池 / 各群池）分开，显示「群昵称 (QQ号)」并可带 QQ 头像。纯本地字符串匹配，零 token、零网络。
/// </summary>
public static class NexusPeopleEngine
{
    static readonly Regex NumberPattern = new(@"\d{5,12}", RegexOptions.Compiled);
    static readonly Regex QuotedPattern = new(@"[""“”「」『』']([^""“”「」『』']{1,12})[""“”「」『』']", RegexOptions.Compiled);
    /// <summary>「昵称(QQ号)」这类主体，用来把号码和群昵称对上。</summary>
    static readonly Regex NickQqPattern = new(@"^(.{1,24}?)\s*[（(]\s*(\d{5,12})\s*[)）]$", RegexOptions.Compiled);

    /// <summary>泛称不算人物卡，避免「QQ」「用户」这类词占位。</summary>
    static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "QQ", "用户", "助手", "世界", "群友", "群成员", "大家", "朋友", "某人",
        "对方", "我", "自己", "本喵", "本尊", "本人"
    };

    /// <summary>长期话题里不想要的泛词。</summary>
    static readonly HashSet<string> GenericThemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "聊天", "对话", "消息", "群聊", "私聊", "QQ", "记忆", "摘要", "讨论", "日常", "今天", "最近",
        "群聊待归", "学习", "陪伴", "交流", "内容"
    };

    /// <summary>能当「性格 / 喜好 / 身份」用的属性词。</summary>
    static readonly string[] TraitCues =
    {
        "性格", "脾气", "为人", "人品", "习惯", "爱好", "偏好", "喜好", "喜欢", "讨厌", "在意",
        "擅长", "说话", "语气", "风格", "待人", "态度", "身份", "职业", "工作", "年龄",
        "称呼", "昵称", "别名", "住处", "家庭"
    };

    /// <summary>好感度：句子里明确的正向相处词。</summary>
    static readonly string[] PositiveAffinityCues =
    {
        "帮", "谢谢", "夸", "靠谱", "可靠", "温柔", "有趣", "照顾", "陪", "好人", "厉害",
        "道歉", "和好", "信任", "很好", "不错", "耐心", "大方", "真诚", "友好", "讲道理"
    };

    /// <summary>好感度：句子里明确的负向相处词。</summary>
    static readonly string[] NegativeAffinityCues =
    {
        "骗", "敷衍", "冷漠", "凶", "骂", "欺负", "拉黑", "失望", "不靠谱", "阴阳", "甩锅",
        "放鸽子", "爽约", "吵架", "争执", "冷战", "不回", "失约", "翻脸", "刻薄", "自私", "不理人"
    };

    static readonly Regex SentenceSplit = new(@"[。！？!?；;\n\r]+", RegexOptions.Compiled);
    /// <summary>摘要里直接写「群123456789」这类群号。</summary>
    static readonly Regex GroupIdMention = new(@"群\s*[（(]?\s*\d{5,12}", RegexOptions.Compiled);
    /// <summary>「群123456789（示例群名）」这类群号+群名。</summary>
    static readonly Regex GroupIdNamePattern = new(@"群\s*(\d{5,12})\s*[（(]\s*([^）)\r\n]{1,24})\s*[)）]", RegexOptions.Compiled);

    /// <summary>人物档案键：池 + 名字，用于移除与画像缓存。</summary>
    public static string PersonKey(string name, string scope)
        => NexusChannel.NormalizeScope(scope) + "\u0001" + (name ?? "").Trim();

    static bool IsMuted(IEnumerable<string>? muted, string name, string scope)
    {
        if (muted == null) return false;
        string key = PersonKey(name, scope);
        foreach (string item in muted)
            if (string.Equals(item, key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>把「池 + 名字」拆回展示用条目。</summary>
    public static NexusMutedPerson ParseMuted(string key)
    {
        string raw = key ?? "";
        int split = raw.IndexOf('\u0001');
        string scope = split >= 0 ? raw[..split] : NexusChannel.MainScope;
        string name = split >= 0 ? raw[(split + 1)..] : raw;
        return new NexusMutedPerson
        {
            Key = raw,
            Name = name,
            Scope = NexusChannel.NormalizeScope(scope),
            ScopeLabel = NexusChannel.ScopeLabel(scope)
        };
    }

    /// <summary>从记录/事实的作用域里收集群号，用来避免把群号当成人 QQ 号。</summary>
    static HashSet<string> CollectGroupIds(IEnumerable<NexusRecord> records, IEnumerable<NexusFact> facts)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? scope)
        {
            string value = NexusChannel.NormalizeScope(scope);
            if (NexusChannel.IsGroupScope(value)) ids.Add(value[6..]);
        }
        foreach (NexusRecord record in records) Add(record.Scope);
        foreach (NexusFact fact in facts) Add(fact.Scope);
        return ids;
    }

    static bool RecordInScope(Dictionary<string, NexusRecord> recordById, string id, string targetScope, string personName)
    {
        NexusRecord? record = recordById.TryGetValue(id, out NexusRecord? found) ? found : null;
        if (record == null) return false;
        string scope = NexusChannel.NormalizeScope(record.Scope);
        if (!string.Equals(scope, targetScope, StringComparison.OrdinalIgnoreCase)) return false;
        if (NexusChannel.IsMainScope(scope) && IsGroupDigestRecord(record)
                                               && !PrivateMention(record, personName))
            return false;
        return true;
    }

    /// <summary>跨群摘要里是否有一句同时写到这个人 + 「私聊」，有才把他算进主池。</summary>
    static bool PrivateMention(NexusRecord record, params string[] names)
    {
        string text = (record.Title ?? "") + "\n" + (record.Summary ?? "");
        foreach (string raw in SentenceSplit.Split(text))
        {
            string sentence = raw.Trim();
            if (sentence.Length == 0 || !sentence.Contains("私聊", StringComparison.Ordinal)) continue;
            if (sentence.Contains("没有私聊", StringComparison.Ordinal)
                || sentence.Contains("没私聊", StringComparison.Ordinal)
                || sentence.Contains("不是私聊", StringComparison.Ordinal)
                || sentence.Contains("未私聊", StringComparison.Ordinal)
                || sentence.Contains("非私聊", StringComparison.Ordinal))
                continue;
            foreach (string name in names)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (sentence.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    static bool IsGroupDigestFact(NexusFact fact, Dictionary<string, NexusRecord> recordById, string personName)
    {
        if (!NexusChannel.IsMainScope(fact.Scope)) return false;
        if (!string.IsNullOrWhiteSpace(fact.Value)
            && fact.Value.Contains("私聊", StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(fact.SourceRecordId)) return false;
        NexusRecord? source = recordById.TryGetValue(fact.SourceRecordId, out NexusRecord? found) ? found : null;
        if (source == null || !IsGroupDigestRecord(source)) return false;
        return !PrivateMention(source, personName);
    }

    /// <summary>
    /// 主池里的跨群摘要：标题/摘要里出现群聊、群成员、群内或群名群号。
    /// 这类记录只用于回溯，不拿来给人物定池，免得群友被记成私聊熟人。
    /// </summary>
    static bool IsGroupDigestRecord(NexusRecord record)
    {
        string text = (record.Title ?? "") + "\n" + (record.Summary ?? "");
        if (NexusChannel.HasGroupMarker(text)) return true;
        if (NexusChannel.GroupNamePairs(text).Any()) return true;
        if (GroupIdMention.IsMatch(text)) return true;
        if (text.Contains("群聊", StringComparison.Ordinal)
            || text.Contains("群成员", StringComparison.Ordinal)
            || text.Contains("群内", StringComparison.Ordinal)
            || text.Contains("QQ群", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string tag in record.Tags)
        {
            if (tag.Contains("群聊", StringComparison.Ordinal)
                || tag.Contains("群组", StringComparison.Ordinal)
                || tag.Contains("群池", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static string TypeLabel(string type) => type switch
    {
        "qq" => "QQ号",
        "group" => "群组",
        "self" => "自我",
        _ => "昵称"
    };

    public static string TypeColor(string type) => type switch
    {
        "qq" => "#0ea5e9",
        "group" => "#f59e0b",
        "self" => "#0f766e",
        _ => "#8b5cf6"
    };

    /// <summary>5–12 位纯数字视为号码（QQ 号 / 群号）。</summary>
    public static bool IsQqNumber(string? name)
    {
        string value = (name ?? "").Trim();
        if (value.Length is < 5 or > 12) return false;
        if (value[0] == '0') return false;
        foreach (char c in value)
            if (!char.IsDigit(c)) return false;
        return true;
    }

    public static string PersonType(NexusGraphNode node)
    {
        string kind = node.Kind ?? "";
        if (string.Equals(kind, "group", StringComparison.OrdinalIgnoreCase)) return "group";
        if (string.Equals(kind, "self", StringComparison.OrdinalIgnoreCase)) return "self";
        if (IsQqNumber(node.Name)) return "qq";
        string name = node.Name ?? "";
        if (name.StartsWith("QQ群", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("群聊", StringComparison.OrdinalIgnoreCase)) return "group";
        return "nickname";
    }

    static bool LooksLikeGroupName(string name)
        => name.Contains("群", StringComparison.Ordinal)
           || name.StartsWith("QQ", StringComparison.OrdinalIgnoreCase);

    static readonly HashSet<string> NonPersonNodeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "知识库", "记忆库", "记忆中枢", "生活层", "知识图库", "主池", "群池", "私聊", "群聊",
        "助手", "用户", "角色", "系统", "模型", "插件", "工具", "状态", "配置", "路径", "命令",
        "提示词", "生命体征", "生命套件", "音频", "转写", "源码", "数学", "背景", "立冬",
        "对方", "别人", "妹妹", "姐姐", "哥哥", "弟弟", "对方", "表情包", "表情", "语音",
        "视频", "图片", "文件", "目录", "数据", "内容", "结果", "原因", "情况", "部分",
        "全部", "世界", "日常", "生活", "工作", "学习", "聊天", "对话", "关系", "记忆",
        "事实", "事件", "记录", "时间", "时候", "今天", "明天", "昨天", "现在", "刚才"
    };

    /// <summary>
    /// 人物列表的硬门槛：群名、知识库/记忆层级、常见功能词不进人物卡；
    /// 中文昵称要么像“姓氏+名”，要么是 小X/老X/阿X/大X/叠字，要么有真实发言/@ 证据。
    /// </summary>
    static bool IsPlausiblePersonNode(NexusGraphNode node, HashSet<string> groupNames,
        Dictionary<string, string> qqByNick, IReadOnlyList<NexusMentionStat>? mentionStats)
    {
        string name = (node.Name ?? "").Trim();
        if (name.Length == 0) return false;
        if (IsQqNumber(name) || NickQqPattern.IsMatch(name)) return true;
        string plainName = name.Trim('「', '」', '『', '』', '“', '”', '"', '\'', '（', '）', '(', ')');
        if (groupNames.Contains(name) || groupNames.Contains(plainName) || LooksLikeGroupName(plainName)) return false;
        if (qqByNick.ContainsKey(name)) return true;
        if (GenericNames.Contains(name) || NonPersonNodeNames.Contains(name)) return false;
        if (Regex.IsMatch(name, @"^L\d(?:\s*[-~至]\s*L?\d)?$", RegexOptions.IgnoreCase)) return false;
        if (name.Contains("知识库", StringComparison.Ordinal)
            || name.Contains("记忆库", StringComparison.Ordinal)) return false;

        if (mentionStats != null)
        {
            foreach (NexusMentionStat stat in mentionStats)
            {
                bool named = string.Equals((stat.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)
                             || (stat.Aliases ?? new List<string>()).Any(a =>
                                 string.Equals((a ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
                if (!named) continue;
                // 群名 + 群号在账本里也有 @ 记录，别拿它当人物证据
                string statPlain = (stat.Name ?? "").Trim()
                    .Trim('「', '」', '『', '』', '“', '”', '"', '\'', '（', '）', '(', ')');
                if (groupNames.Contains(statPlain)) continue;
                if (stat.SpokeMessages > 0 || stat.AtMentions > 0 || stat.ExplicitMentions > 0)
                    return true;
            }
        }

        if (NexusGraphEngine.IsLikelyPersonName(name))
        {
            if (NexusGraphEngine.HasNicknameShape(name)) return true;
            // 单姓只信 2~3 字：4 字短语（宣布完成/成功案例/文件名坑）首字常是姓氏，不能当人名
            if (name.Length <= 3 && NexusGraphEngine.HasKnownSurname(name)) return true;
            if (name.Length == 4 && NexusGraphEngine.HasCompoundSurname(name)) return true;
            return false;
        }
        return Regex.IsMatch(name, @"^[A-Z][A-Za-z'\-]+(?: [A-Z][A-Za-z'\-]+){0,2}$");
    }

    /// <summary>QQ 头像（腾讯图床，仅用号码，不传昵称）。</summary>
    public static string AvatarUrl(string qq)
        => IsQqNumber(qq) ? "https://q1.qlogo.cn/g?b=sdk&s=100&nk=" + qq : "";

    /// <summary>从事实主体里捞「昵称(QQ号)」，建立号码↔昵称的对照。</summary>
    static void CollectNamedPairs(IEnumerable<NexusFact> facts,
        Dictionary<string, string> nickByQq, Dictionary<string, string> qqByNick)
    {
        foreach (NexusFact fact in facts)
        {
            Match match = NickQqPattern.Match((fact.Subject ?? "").Trim());
            if (!match.Success) continue;
            string nick = match.Groups[1].Value.Trim().TrimEnd('～', '~', ' ');
            string qq = match.Groups[2].Value;
            if (nick.Length < 1 || !IsQqNumber(qq)) continue;
            if (!nickByQq.ContainsKey(qq)) nickByQq[qq] = nick;
            if (!qqByNick.ContainsKey(nick)) qqByNick[nick] = qq;
        }
    }

    /// <summary>把 L0 提及账本里的昵称也并进「昵称 ↔ QQ」表：没有事实的群友也能显示昵称。</summary>
    static void MergeMentionNames(IReadOnlyList<NexusMentionStat>? mentionStats,
        Dictionary<string, string> nickByQq, Dictionary<string, string> qqByNick)
    {
        if (mentionStats == null) return;
        // 先收录主昵称，再用别名补空：同一个 QQ 以主昵称优先，避免别名抢了正名
        foreach (NexusMentionStat stat in mentionStats)
        {
            string qq = (stat.Qq ?? "").Trim();
            string name = (stat.Name ?? "").Trim();
            if (!IsQqNumber(qq) || name.Length < 1 || IsQqNumber(name)) continue;
            if (!nickByQq.ContainsKey(qq)) nickByQq[qq] = name;
            if (!qqByNick.ContainsKey(name)) qqByNick[name] = qq;
        }
        foreach (NexusMentionStat stat in mentionStats)
        {
            string qq = (stat.Qq ?? "").Trim();
            if (!IsQqNumber(qq)) continue;
            foreach (string alias in stat.Aliases ?? new List<string>())
            {
                string name = (alias ?? "").Trim();
                if (name.Length < 1 || IsQqNumber(name)) continue;
                if (!nickByQq.ContainsKey(qq)) nickByQq[qq] = name;
                if (!qqByNick.ContainsKey(name)) qqByNick[name] = qq;
            }
        }
    }

    static Dictionary<string, string> CollectScopeNames(IEnumerable<NexusRecord> records, IEnumerable<NexusFact> facts,
        IReadOnlyDictionary<string, string>? knownGroupNames = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void SetName(string scope, string? name)
        {
            string value = (name ?? "").Trim().Trim('「', '」', '『', '』', '“', '”', '"', '\'', '（', '）', '(', ')');
            if (value.Length is < 2 or > 24) return;
            if (NexusPeopleEngine.IsQqNumber(value)) return;
            string key = NexusChannel.NormalizeScope(scope);
            if (!map.TryGetValue(key, out string? old) || old.Length < value.Length) map[key] = value;
        }
        foreach (NexusRecord record in records)
        {
            foreach ((string name, string scope) in NexusChannel.GroupNamePairs(record.Title + "\n" + record.Summary))
                SetName(scope, name);
            foreach (Match match in GroupIdNamePattern.Matches(record.Title + "\n" + record.Summary))
                SetName("group:" + match.Groups[1].Value, match.Groups[2].Value);
        }
        foreach (NexusFact fact in facts)
        {
            string subject = (fact.Subject ?? "").Trim();
            string attribute = (fact.Attribute ?? "").Trim();
            string value = (fact.Value ?? "").Trim();
            foreach (Match match in GroupIdNamePattern.Matches(subject))
                SetName("group:" + match.Groups[1].Value, match.Groups[2].Value);
            Match idOnly = Regex.Match(subject, @"^群\s*(\d{5,12})$");
            if (idOnly.Success && (attribute.Contains("群名", StringComparison.Ordinal)
                                   || attribute.Contains("名称", StringComparison.Ordinal)
                                   || attribute.Contains("名字", StringComparison.Ordinal)))
                SetName("group:" + idOnly.Groups[1].Value, value);
            if (subject.StartsWith("QQ群", StringComparison.OrdinalIgnoreCase)
                && (attribute.Contains("targetId", StringComparison.OrdinalIgnoreCase)
                    || attribute.Contains("群号", StringComparison.Ordinal)
                    || attribute.Contains("群id", StringComparison.OrdinalIgnoreCase))
                && NexusPeopleEngine.IsQqNumber(value))
            {
                string name = subject.Length > 3
                    ? subject[3..].Trim().Trim('「', '」', '『', '』', '“', '”', '"', '\'')
                    : "";
                if (name.Length > 0) SetName("group:" + value, name);
            }
            if (subject.Contains('「', StringComparison.Ordinal) && NexusPeopleEngine.IsQqNumber(value))
            {
                Match named = Regex.Match(subject, @"QQ群\s*[「『]\s*([^」』]{1,24})[」』]");
                if (named.Success) SetName("group:" + value, named.Groups[1].Value);
            }
        }
        // QChat 里最近看到的群名优先：群改过名时，旧记忆里的叫法要给最新名字让位
        if (knownGroupNames != null)
        {
            foreach (KeyValuePair<string, string> pair in knownGroupNames)
            {
                string name = (pair.Value ?? "").Trim();
                if (name.Length is < 2 or > 24) continue;
                map[NexusChannel.NormalizeScope(pair.Key)] = name;
            }
        }
        return map;
    }

    static string ScopeLabelOf(string scope, Dictionary<string, string> scopeNames)
    {
        string normalized = NexusChannel.NormalizeScope(scope);
        if (NexusChannel.IsMainScope(normalized)) return "主池 / 私聊";
        if (string.Equals(normalized, NexusChannel.SharedScope, StringComparison.OrdinalIgnoreCase)) return "共享池";
        if (NexusChannel.IsGroupScope(normalized))
        {
            string id = normalized[6..];
            string name = scopeNames.TryGetValue(normalized, out string? found) ? found : "";
            return name.Length > 0 ? $"{name} · {id}" : $"群 {id}";
        }
        return normalized;
    }

    public static NexusPeopleView Build(
        IEnumerable<NexusGraphNode>? nodes, IEnumerable<NexusGraphEdge>? edges,
        IEnumerable<NexusFact>? facts, IEnumerable<NexusRecord>? records,
        string query, string type, int limit, bool detail, bool avatars = true, int factStaleDays = 0,
        IEnumerable<string>? mutedPeople = null, IReadOnlyDictionary<string, string>? knownGroupNames = null,
        IEnumerable<string>? selfNames = null, IReadOnlyList<NexusMentionStat>? mentionStats = null,
        IReadOnlyDictionary<string, List<string>>? groupScopesByQq = null,
        IEnumerable<string>? privateQqs = null)
    {
        var view = new NexusPeopleView();
        List<NexusGraphNode> nodeList = nodes?.ToList() ?? new List<NexusGraphNode>();
        List<NexusGraphEdge> edgeList = edges?.ToList() ?? new List<NexusGraphEdge>();
        List<NexusFact> factList = facts?.ToList() ?? new List<NexusFact>();
        List<NexusRecord> recordList = records?.ToList() ?? new List<NexusRecord>();
        HashSet<string> groupIds = CollectGroupIds(recordList, factList);
        Dictionary<string, string> nickByQq = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> qqByNick = new(StringComparer.OrdinalIgnoreCase);
        CollectNamedPairs(factList, nickByQq, qqByNick);
        // 发言/被 @ 里学到的「昵称 ↔ QQ」也补进来：只在事实里找会漏掉没有事实的 QQ 名。
        MergeMentionNames(mentionStats, nickByQq, qqByNick);
        if (nodeList.Count == 0 && (mentionStats == null || mentionStats.Count == 0))
        {
            view.Summary = "星图还没有人物";
            return view;
        }

        Dictionary<string, string> scopeNames = CollectScopeNames(recordList, factList, knownGroupNames);
        var groupDisplayNames = new HashSet<string>(
            scopeNames.Values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var privateQqSet = new HashSet<string>(privateQqs ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var knownGroupQqIds = new HashSet<string>(groupIds, StringComparer.OrdinalIgnoreCase);
        if (knownGroupNames != null)
        {
            foreach (string key in knownGroupNames.Keys)
                if (key.StartsWith("group:", StringComparison.OrdinalIgnoreCase) && key.Length > 6)
                    knownGroupQqIds.Add(key[6..]);
        }

        List<NexusGraphNode> people = nodeList
            .Where(n => string.Equals(n.Kind, "person", StringComparison.OrdinalIgnoreCase)
                        || IsQqNumber(n.Name)
                        || HasKnownQq(n.Name, qqByNick)
                        || NickQqPattern.IsMatch((n.Name ?? "").Trim()))
            .Where(n => !GenericNames.Contains((n.Name ?? "").Trim()))
            .Where(n => selfNames == null || !selfNames.Any(s =>
                string.Equals((s ?? "").Trim(), (n.Name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)))
            .Where(n => !(IsQqNumber(n.Name) && knownGroupQqIds.Contains(n.Name ?? "")))
            .Where(n => IsPlausiblePersonNode(n, groupDisplayNames, qqByNick, mentionStats))
            .ToList();

        // 只在 L0 提及账本里出现、还没进星图的群友：也要在人物档案里出现（否则群里聊过的人全被漏掉）
        var knownNames = new HashSet<string>(people.Select(n => (n.Name ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
        var knownQqs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphNode node in people)
        {
            string nodeName = (node.Name ?? "").Trim();
            if (IsQqNumber(nodeName))
            {
                knownQqs.Add(nodeName);
                continue;
            }
            Match pair = NickQqPattern.Match(nodeName);
            if (pair.Success && IsQqNumber(pair.Groups[2].Value))
            {
                knownQqs.Add(pair.Groups[2].Value);
                continue;
            }
            if (qqByNick.TryGetValue(nodeName, out string? linked) && linked.Length > 0) knownQqs.Add(linked);
        }
        if (mentionStats != null)
        {
            foreach (NexusMentionStat stat in mentionStats)
            {
                if (stat == null) continue;
                string qq = (stat.Qq ?? "").Trim();
                string name = (stat.Name ?? "").Trim();
                if (name.Length == 0) name = qq;
                if (name.Length == 0) continue;
                if (stat.SpokeMessages <= 0 && stat.AtMentions <= 0 && stat.ExplicitMentions <= 0) continue;
                if (qq.Length == 0 && stat.SpokeMessages <= 0) continue; // 只有被 @ 的名字不算本人
                if (selfNames != null && selfNames.Any(s =>
                        string.Equals((s ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)
                        || (qq.Length > 0 && string.Equals((s ?? "").Trim(), qq, StringComparison.OrdinalIgnoreCase))))
                    continue;
                if (groupDisplayNames.Contains(name)) continue;
                if (qq.Length > 0 && knownGroupQqIds.Contains(qq)) continue;
                // 只被 @、从没发言的怪名字/工具输出不当人物；正常形状的名字可以只靠 @ 留档
                bool plausibleName = NexusGraphEngine.IsLikelyPersonName(name)
                                     || Regex.IsMatch(name, @"^[A-Z][A-Za-z'\-]+(?: [A-Z][A-Za-z'\-]+){0,2}$");
                if (stat.SpokeMessages <= 0 && !plausibleName) continue;
                if (knownNames.Contains(name) || (qq.Length > 0 && knownQqs.Contains(qq))) continue;
                var synthetic = new NexusGraphNode
                {
                    Name = name,
                    Kind = "person",
                    Count = stat.SpokeMessages,
                    Importance = 1,
                    Active = true
                };
                if (!IsPlausiblePersonNode(synthetic, groupDisplayNames, qqByNick, mentionStats)) continue;
                people.Add(synthetic);
                knownNames.Add(name);
                if (qq.Length > 0) knownQqs.Add(qq);
            }
        }
        view.TotalPeople = people.Count;
        view.QqCount = people.Count(n => PersonType(n) == "qq");
        view.GroupCount = people.Count(n => PersonType(n) == "group");
        view.SelfCount = people.Count(n => PersonType(n) == "self");
        view.NicknameCount = people.Count(n => PersonType(n) == "nickname");
        var linkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphEdge edge in edgeList)
        {
            linkedNames.Add(edge.A);
            linkedNames.Add(edge.B);
        }
        view.LinkedCount = people.Count(n => linkedNames.Contains(n.Name));
        if (people.Count == 0)
        {
            view.Summary = "还没有人物星体";
            return view;
        }

        var nodeByName = nodeList.ToDictionary(n => n.Name, n => n, StringComparer.OrdinalIgnoreCase);
        var recordById = new Dictionary<string, NexusRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusRecord record in recordList)
        {
            if (!string.IsNullOrWhiteSpace(record.Id)) recordById[record.Id] = record;
        }

        string typeFilter = (type ?? "").Trim();
        string queryText = (query ?? "").Trim();
        var matched = new List<(NexusGraphNode Node, List<NexusFact> Facts, string Scope, List<string> ScopeRecordIds)>();
        foreach (NexusGraphNode node in people)
        {
            string nodeName = node.Name ?? "";
            string nodeType = PersonType(node);
            List<NexusFact> nodeFacts = factList.Where(f => FactMatchesPerson(f, nodeName)).ToList();
            string qq = ResolveQq(node, nodeFacts, nickByQq, qqByNick);
            if (nodeType == "group" && qq.Length > 0 && !LooksLikeGroupName(nodeName))
                nodeType = "nickname";
            if (typeFilter.Length > 0 && !string.Equals(nodeType, typeFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (queryText.Length > 0)
            {
                bool hit = nodeName.Contains(queryText, StringComparison.OrdinalIgnoreCase);
                if (!hit)
                {
                    foreach (NexusFact fact in nodeFacts)
                    {
                        if ((fact.Attribute ?? "").Contains(queryText, StringComparison.OrdinalIgnoreCase)
                            || (fact.Value ?? "").Contains(queryText, StringComparison.OrdinalIgnoreCase))
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (!hit) continue;
            }

            // 这个人出现在哪些池：从他的记忆和事实的归属里收集
            var scopes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var recordsByScope = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string recordId in node.RecordIds)
            {
                NexusRecord? record = recordById.TryGetValue(recordId, out NexusRecord? found) ? found : null;
                string scope = NexusChannel.NormalizeScope(record?.Scope);
                // 主池里的跨群摘要不参与人物归属；只有同一句写明「私聊」才算主池
                if (record != null && NexusChannel.IsMainScope(scope) && IsGroupDigestRecord(record)
                                    && !PrivateMention(record, nodeName))
                    continue;
                scopes.Add(scope);
                if (!recordsByScope.TryGetValue(scope, out List<string>? ids) || ids == null)
                    recordsByScope[scope] = ids = new List<string>();
                ids.Add(recordId);
            }
            foreach (NexusFact fact in nodeFacts)
            {
                if (IsGroupDigestFact(fact, recordById, nodeName)) continue;
                scopes.Add(NexusChannel.NormalizeScope(fact.Scope));
            }
            // 只有 L0 提及账本、没有事实/记忆的人（常见于刚发言的群友）：按账本里的池补上
            if (scopes.Count == 0 && mentionStats != null)
            {
                foreach (NexusMentionStat stat in mentionStats)
                {
                    bool sameQq = qq.Length > 0 && string.Equals(stat.Qq, qq, StringComparison.OrdinalIgnoreCase);
                    bool sameName = string.Equals((stat.Name ?? "").Trim(), nodeName, StringComparison.OrdinalIgnoreCase)
                                    || (stat.Aliases ?? new List<string>()).Any(a =>
                                        string.Equals((a ?? "").Trim(), nodeName, StringComparison.OrdinalIgnoreCase));
                    if (sameQq || sameName)
                        scopes.Add(NexusChannel.NormalizeScope(stat.Scope));
                }
            }
            if (scopes.Count == 0) continue; // 只有跨群摘要提到，不给这个人定池

            // 群成员归属：没有私聊证据时，主池里的“群友”其实来自没带群标记的推送批次，放回群池
            List<string>? memberGroups = null;
            bool liftMain = false;
            if (qq.Length > 0 && !privateQqSet.Contains(qq)
                && groupScopesByQq != null
                && groupScopesByQq.TryGetValue(qq, out List<string>? foundGroups)
                && foundGroups != null && foundGroups.Count > 0)
            {
                memberGroups = foundGroups;
                liftMain = true;
                scopes.Clear();
                foreach (string groupScope in foundGroups)
                    scopes.Add(NexusChannel.NormalizeScope(groupScope));
            }

            foreach (string scope in scopes)
            {
                string recordScope = NexusChannel.NormalizeScope(scope);
                if (IsMuted(mutedPeople, nodeName, recordScope)) continue;
                bool liftThis = liftMain && memberGroups != null
                                && string.Equals(recordScope, NexusChannel.NormalizeScope(memberGroups[0]),
                                    StringComparison.OrdinalIgnoreCase);
                List<string> scopeRecordIds =
                    recordsByScope.TryGetValue(recordScope, out List<string>? ids2) ? ids2 : new List<string>();
                if (liftThis && recordsByScope.TryGetValue(NexusChannel.MainScope, out List<string>? mainIds))
                    scopeRecordIds = scopeRecordIds.Concat(mainIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                List<NexusFact> scopedFacts = nodeFacts
                    .Where(f => string.Equals(NexusChannel.NormalizeScope(f.Scope), recordScope, StringComparison.OrdinalIgnoreCase)
                                || (liftThis && NexusChannel.IsMainScope(f.Scope)))
                    .Where(f => !IsGroupDigestFact(f, recordById, nodeName))
                    .ToList();
                matched.Add((node, scopedFacts, recordScope, scopeRecordIds));
            }
        }

        var cards = new List<NexusPersonCard>();
        foreach ((NexusGraphNode node, List<NexusFact> nodeFacts, string scope, List<string> scopeRecordIds) in matched
                     .OrderByDescending(x => x.Node.Importance)
                     .ThenByDescending(x => x.Facts.Count)
                     .ThenByDescending(x => x.Node.Count)
                     .ThenByDescending(x => x.Node.LastSeen)
                     .Take(Math.Max(1, limit)))
        {
            cards.Add(BuildCard(node, nodeFacts, scope, scopeRecordIds, edgeList, nodeByName, recordById,
                nickByQq, qqByNick, scopeNames, avatars, detail, factStaleDays));
        }
        view.Cards = MergeByPersonAndScope(cards, detail ? 36 : 3, detail ? 10 : 3, detail ? 14 : 4);
        if (mentionStats != null)
            foreach (NexusPersonCard card in view.Cards)
                AttachMentionStats(card, mentionStats);
        view.TotalPeople = view.Cards.Select(CardIdentity).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        view.QqCount = view.Cards.Where(c => c.Type == "qq").Select(c => c.Qq).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        view.NicknameCount = view.Cards.Where(c => c.Type == "nickname").Select(c => CardIdentity(c)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        view.GroupCount = view.Cards
            .Select(c => NexusChannel.NormalizeScope(c.Scope))
            .Where(NexusChannel.IsGroupScope)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        view.SelfCount = view.Cards.Where(c => c.Type == "self").Select(c => CardIdentity(c)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        view.FactPeopleCount = view.Cards.Count(c => c.FactCount > 0);
        view.Summary = $"人物 {view.TotalPeople} · QQ号 {view.QqCount} · 群池 {view.GroupCount} · 有事实 {view.FactPeopleCount}";
        return view;
    }

    static bool HasKnownQq(string? name, Dictionary<string, string> qqByNick)
    {
        string value = (name ?? "").Trim();
        if (value.Length == 0) return false;
        if (qqByNick.ContainsKey(value)) return true;
        string trimmed = value.TrimEnd('～', '~', ' ');
        return trimmed.Length > 0 && trimmed != value && qqByNick.ContainsKey(trimmed);
    }

    /// <summary>同一个人的多个别名节点（昵称 / QQ号 / 昵称(QQ号)）并成一个卡，按池再分开。</summary>
    static List<NexusPersonCard> MergeByPersonAndScope(List<NexusPersonCard> cards, int maxFacts, int maxRecords, int maxLinks)
    {
        if (cards.Count <= 1) return cards;
        var merged = new List<NexusPersonCard>();
        foreach (IGrouping<string, NexusPersonCard> group in cards.GroupBy(
                     c => CardIdentity(c) + "\u0002" + NexusChannel.NormalizeScope(c.Scope),
                     StringComparer.OrdinalIgnoreCase))
            merged.Add(MergeCardGroup(group.ToList(), maxFacts, maxRecords, maxLinks));
        return merged;
    }

    static string CardIdentity(NexusPersonCard card)
    {
        if (string.Equals(card.Type, "group", StringComparison.OrdinalIgnoreCase))
            return "group:" + NexusFact.NormalizeKey(card.Name);
        if (card.Qq.Length > 0) return "qq:" + card.Qq;
        return "name:" + NexusFact.NormalizeKey(card.Nickname.Length > 0 ? card.Nickname : card.Name);
    }

    static double CardRank(NexusPersonCard card)
        => (card.Type == "group" ? 0 : card.Qq.Length > 0 ? 100 : 0)
           + card.FactCount * 8 + card.SourceCount * 2 + card.Importance * 3 + card.Count;

    static NexusPersonCard MergeCardGroup(List<NexusPersonCard> group, int maxFacts, int maxRecords, int maxLinks)
    {
        if (group.Count == 1) return group[0];
        NexusPersonCard best = group[0];
        foreach (NexusPersonCard card in group.Skip(1))
            if (CardRank(card) > CardRank(best)) best = card;

        NexusPersonCard? qqSource = group
            .Where(c => c.Type != "group" && c.Qq.Length > 0)
            .OrderByDescending(CardRank)
            .FirstOrDefault();
        if (qqSource != null && best.Qq.Length == 0)
        {
            best.Qq = qqSource.Qq;
            best.Nickname = qqSource.Nickname;
            best.AvatarUrl = qqSource.AvatarUrl;
        }
        if (best.Type != "group" && best.Qq.Length > 0)
        {
            best.Type = "qq";
            best.TypeLabel = TypeLabel("qq");
            best.Color = TypeColor("qq");
        }
        best.DisplayName = best.Nickname.Length > 0 && best.Qq.Length > 0
            ? $"{best.Nickname} ({best.Qq})"
            : best.Qq.Length > 0 ? best.Qq
            : best.Nickname.Length > 0 ? best.Nickname : best.Name;

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusPersonCard card in group)
        {
            void AddAlias(string? value)
            {
                string text = (value ?? "").Trim();
                if (text.Length is < 2 or > 24) return;
                if (!string.Equals(text, best.Name, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(text, best.Nickname, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(text, best.Qq, StringComparison.OrdinalIgnoreCase))
                    aliases.Add(text);
            }
            AddAlias(card.Name);
            AddAlias(card.Nickname);
            foreach (string alias in card.Aliases) AddAlias(alias);
        }
        best.Aliases = aliases.Take(6).ToList();

        best.Count = group.Max(c => c.Count);
        best.SourceCount = group.Max(c => c.SourceCount);
        best.FactCount = group.Max(c => c.FactCount);
        best.Degree = group.Max(c => c.Degree);
        best.Importance = group.Max(c => c.Importance);
        best.Pinned |= group.Any(c => c.Pinned);
        best.Core |= group.Any(c => c.Core);
        best.Active |= group.Any(c => c.Active);

        best.Links = group.SelectMany(c => c.Links)
            .GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(l => l.Weight).First())
            .OrderByDescending(l => l.Fact)
            .ThenByDescending(l => l.Weight)
            .Take(maxLinks)
            .ToList();

        List<NexusPersonFact> facts = group.SelectMany(c => c.Facts)
            .Where(f => !string.IsNullOrWhiteSpace(f.Id))
            .GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (facts.Count > 0)
        {
            best.Facts = facts.Take(maxFacts).ToList();
            best.CurrentFacts = facts.Where(f => f.Status == "active" && !f.Stale).Take(maxFacts).ToList();
            best.PendingFacts = facts.Where(f => f.Status == "conflict" || (f.Status == "active" && f.Stale)).Take(maxFacts).ToList();
            best.HistoryFacts = facts.Where(f => f.Status is "superseded" or "archived").Take(maxFacts).ToList();
        }

        List<NexusPersonRecord> records = group.SelectMany(c => c.Records)
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(r => r.TimeText)
            .Take(maxRecords)
            .ToList();
        if (records.Count > 0) best.Records = records;
        best.TotalRecords = Math.Max(best.TotalRecords, group.Max(c => c.TotalRecords));
        return best;
    }

    public static NexusPersonCard? BuildOne(
        IEnumerable<NexusGraphNode>? nodes, IEnumerable<NexusGraphEdge>? edges,
        IEnumerable<NexusFact>? facts, IEnumerable<NexusRecord>? records, string key, string scope = "", bool avatars = true,
        int factStaleDays = 0, IEnumerable<string>? mutedPeople = null,
        IReadOnlyDictionary<string, string>? knownGroupNames = null, IEnumerable<string>? selfNames = null,
        IReadOnlyList<NexusMentionStat>? mentionStats = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        List<NexusGraphNode> nodeList = nodes?.ToList() ?? new List<NexusGraphNode>();
        NexusGraphNode? node = nodeList.FirstOrDefault(n => string.Equals(n.Name, key.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? nodeList.FirstOrDefault(n => n.Name.Contains(key.Trim(), StringComparison.OrdinalIgnoreCase));
        // 只存在于提及账本的人（还没进星图）：详情页也要能打开
        if (node == null && mentionStats != null)
        {
            NexusMentionStat? stat = mentionStats.FirstOrDefault(s =>
                string.Equals((s.Name ?? "").Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals((s.Qq ?? "").Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase));
            if (stat != null)
            {
                string statName = (stat.Name ?? "").Trim();
                if (statName.Length == 0) statName = (stat.Qq ?? "").Trim();
                if (statName.Length > 0)
                    node = new NexusGraphNode { Name = statName, Kind = "person", Count = stat.SpokeMessages };
            }
        }
        if (node == null) return null;
        List<NexusGraphEdge> edgeList = edges?.ToList() ?? new List<NexusGraphEdge>();
        List<NexusFact> factList = facts?.ToList() ?? new List<NexusFact>();
        List<NexusRecord> recordList = records?.ToList() ?? new List<NexusRecord>();
        HashSet<string> groupIds = CollectGroupIds(recordList, factList);
        var nodeByName = nodeList.ToDictionary(n => n.Name, n => n, StringComparer.OrdinalIgnoreCase);
        var recordById = new Dictionary<string, NexusRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusRecord record in recordList)
        {
            if (!string.IsNullOrWhiteSpace(record.Id)) recordById[record.Id] = record;
        }
        Dictionary<string, string> nickByQq = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> qqByNick = new(StringComparer.OrdinalIgnoreCase);
        CollectNamedPairs(factList, nickByQq, qqByNick);
        MergeMentionNames(mentionStats, nickByQq, qqByNick);
        Dictionary<string, string> scopeNames = CollectScopeNames(recordList, factList, knownGroupNames);
        string targetScope = NexusChannel.NormalizeScope(scope);
        if (IsMuted(mutedPeople, node.Name, targetScope)) return null;
        if (selfNames != null && selfNames.Any(s =>
                string.Equals((s ?? "").Trim(), (node.Name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)))
            return null;
        if (IsQqNumber(node.Name) && groupIds.Contains(node.Name)) return null;

        List<NexusFact> FactsOf(string name) => factList
            .Where(f => FactMatchesPerson(f, name))
            .Where(f => string.IsNullOrWhiteSpace(scope)
                        || string.Equals(NexusChannel.NormalizeScope(f.Scope), targetScope, StringComparison.OrdinalIgnoreCase))
            .Where(f => !IsGroupDigestFact(f, recordById, name))
            .ToList();
        bool isGroup = string.Equals(PersonType(node), "group", StringComparison.OrdinalIgnoreCase)
                       || LooksLikeGroupName(node.Name);
        string primaryQq = ResolveQq(node, FactsOf(node.Name), nickByQq, qqByNick);
        List<NexusGraphNode> aliasNodes;
        if (isGroup)
        {
            aliasNodes = new List<NexusGraphNode> { node };
        }
        else if (primaryQq.Length > 0)
        {
            aliasNodes = nodeList.Where(n =>
            {
                if (IsQqNumber(n.Name) && groupIds.Contains(n.Name)) return false;
                if (string.Equals(PersonType(n), "group", StringComparison.OrdinalIgnoreCase)) return false;
                string otherQq = ResolveQq(n, FactsOf(n.Name), nickByQq, qqByNick);
                return string.Equals(otherQq, primaryQq, StringComparison.OrdinalIgnoreCase);
            }).ToList();
        }
        else
        {
            string keyName = NexusFact.NormalizeKey(node.Name);
            aliasNodes = nodeList.Where(n =>
                string.Equals(NexusFact.NormalizeKey(n.Name), keyName, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        aliasNodes = aliasNodes
            .OrderByDescending(n => string.Equals(n.Name, node.Name, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Count)
            .ThenByDescending(n => n.Importance)
            .Take(8)
            .ToList();
        if (aliasNodes.Count == 0) aliasNodes.Add(node);

        var cards = new List<NexusPersonCard>();
        foreach (NexusGraphNode alias in aliasNodes)
        {
            List<NexusFact> aliasFacts = FactsOf(alias.Name);
            List<string> aliasRecordIds = alias.RecordIds
                .Where(id => string.IsNullOrWhiteSpace(scope) || RecordInScope(recordById, id, targetScope, alias.Name))
                .ToList();
            NexusPersonCard? aliasCard = BuildCard(alias, aliasFacts, targetScope, aliasRecordIds, edgeList,
                nodeByName, recordById, nickByQq, qqByNick, scopeNames, avatars, detail: true, factStaleDays);
            if (aliasCard == null) continue;
            if (aliasCard.SourceCount == 0 && aliasCard.FactCount == 0
                && !string.Equals(alias.Name, node.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            cards.Add(aliasCard);
        }
        if (cards.Count == 0) return null;
        NexusPersonCard result = cards.Count == 1 ? cards[0] : MergeCardGroup(cards, 36, 10, 14);
        if (mentionStats != null) AttachMentionStats(result, mentionStats);
        return result;
    }

    /// <summary>把 L0 提及账本挂到人物卡：QQ 优先精确匹配；昵称只在没有歧义时匹配。</summary>
    static void AttachMentionStats(NexusPersonCard card, IReadOnlyList<NexusMentionStat> stats)
    {
        string scope = NexusChannel.NormalizeScope(card.Scope);
        var scoped = stats.Where(s => string.Equals(NexusChannel.NormalizeScope(s.Scope), scope, StringComparison.OrdinalIgnoreCase)).ToList();
        var matchedStats = new List<NexusMentionStat>();
        if (card.Qq.Length > 0)
        {
            matchedStats = scoped.Where(s => string.Equals(s.Qq, card.Qq, StringComparison.OrdinalIgnoreCase)).ToList();
            // 群成员被从主池放回副池后，他的账本还记在主池：按 QQ 兜底，别让“发言 N 条”丢掉
            if (matchedStats.Count == 0)
                matchedStats = stats.Where(s => string.Equals(s.Qq, card.Qq, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (matchedStats.Count == 0)
        {
            var byAlias = scoped.Where(s =>
                (!string.IsNullOrWhiteSpace(card.Name) && string.Equals(s.Name, card.Name, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(card.Nickname) && string.Equals(s.Name, card.Nickname, StringComparison.OrdinalIgnoreCase))
                || s.Aliases.Any(a => !string.IsNullOrWhiteSpace(a)
                                      && (string.Equals(a, card.Name, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(a, card.Nickname, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(a, card.DisplayName, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (byAlias.Count == 1) matchedStats.Add(byAlias[0]);
        }
        if (matchedStats.Count == 0) return;
        int spoke = matchedStats.Sum(s => s.SpokeMessages);
        int mentioned = matchedStats.Sum(s => s.MentionMessages);
        int at = matchedStats.Sum(s => s.AtMentions);
        card.MentionedMessages = mentioned;
        card.AtMentions = at;
        var parts = new List<string>();
        if (spoke > 0) parts.Add($"发言 {spoke} 条");
        if (mentioned > 0) parts.Add($"被提到 {mentioned} 条");
        if (at > 0) parts.Add($"@ {at}");
        card.MentionText = string.Join(" · ", parts);
    }

    static string ResolveQq(NexusGraphNode node, List<NexusFact> nodeFacts,
        Dictionary<string, string> nickByQq, Dictionary<string, string> qqByNick)
    {
        string name = (node.Name ?? "").Trim();
        if (IsQqNumber(name)) return name;
        foreach (Match match in NumberPattern.Matches(name))
            if (IsQqNumber(match.Value)) return match.Value;
        string trimmed = name.TrimEnd('～', '~', ' ');
        if (qqByNick.TryGetValue(name, out string? byNick) && byNick.Length > 0) return byNick;
        if (trimmed.Length > 0 && trimmed != name
            && qqByNick.TryGetValue(trimmed, out string? byTrimmed) && byTrimmed.Length > 0) return byTrimmed;
        foreach (NexusFact fact in nodeFacts)
        {
            Match pair = NickQqPattern.Match((fact.Subject ?? "").Trim());
            if (pair.Success && IsQqNumber(pair.Groups[2].Value)) return pair.Groups[2].Value;
        }
        return "";
    }

    static NexusPersonCard BuildCard(
        NexusGraphNode node, List<NexusFact> nodeFacts, string scope, List<string> scopeRecordIds,
        List<NexusGraphEdge> edges, Dictionary<string, NexusGraphNode> nodeByName,
        Dictionary<string, NexusRecord> recordById,
        Dictionary<string, string> nickByQq, Dictionary<string, string> qqByNick,
        Dictionary<string, string> scopeNames, bool avatars, bool detail, int factStaleDays)
    {
        string nodeName = node.Name ?? "";
        string type = PersonType(node);
        if (type == "group" && !LooksLikeGroupName(nodeName) && qqByNick.ContainsKey(nodeName.Trim()))
            type = "nickname";
        string qq = ResolveQq(node, nodeFacts, nickByQq, qqByNick);
        string nickname = nickByQq.TryGetValue(qq, out string? nick) ? nick : "";
        if (type == "group")
        {
            // 群名/群号不是人，别拿群号当 QQ 头像
            qq = "";
            nickname = "";
        }
        else if (qq.Length > 0)
        {
            // 解析出 QQ 号的人一律归到「QQ号」，昵称也能按号码筛出来
            type = "qq";
        }

        int activeRecordCount = scopeRecordIds.Count(id =>
            recordById.TryGetValue(id, out NexusRecord? found) && found != null && !found.Archived);
        var card = new NexusPersonCard
        {
            Name = nodeName,
            Type = type,
            TypeLabel = TypeLabel(type),
            Color = TypeColor(type),
            Scope = NexusChannel.NormalizeScope(scope),
            ScopeLabel = ScopeLabelOf(scope, scopeNames),
            Nickname = nickname,
            Qq = qq,
            DisplayName = nickname.Length > 0 && qq.Length > 0 ? $"{nickname} ({qq})"
                : qq.Length > 0 ? qq
                : nickname.Length > 0 ? nickname : nodeName,
            AvatarUrl = avatars ? AvatarUrl(qq) : "",
            Importance = node.Importance,
            Pinned = node.Pinned,
            Core = node.Core,
            Active = node.Active,
            Count = node.Count,
            SourceCount = activeRecordCount,
            FactCount = nodeFacts.Count,
            FirstSeenText = node.FirstSeen == default ? "—" : NexusText.ShortDate(node.FirstSeen),
            LastSeenText = node.LastSeen == default ? "—" : NexusText.ShortDate(node.LastSeen)
        };
        card.Aliases = CollectAliases(nodeName, nodeFacts);

        List<NexusPersonFact> mappedFacts = nodeFacts
            .OrderByDescending(f => f.Status == "active" ? 1 : 0)
            .ThenByDescending(f => f.Pinned)
            .ThenByDescending(f => f.UpdatedAt)
            .Select(f => new NexusPersonFact
            {
                Id = f.Id,
                Attribute = f.Attribute,
                Value = NexusText.OneLine(f.Value, 200),
                Category = f.Category,
                Status = f.Status,
                Visibility = NexusEngine.NormalizeVisibility(f.Visibility),
                Scope = NexusChannel.NormalizeScope(f.Scope),
                Evidence = f.Evidence,
                Confidence = f.Confidence,
                UpdatedText = f.UpdatedAt == default ? "" : NexusText.ShortDate(f.UpdatedAt),
                ConfirmedText = NexusText.ShortDate(f.ConfirmedAt == default ? f.UpdatedAt : f.ConfirmedAt),
                Stale = factStaleDays > 0 && NexusFact.IsStale(f, factStaleDays),
                SourceRecordId = f.SourceRecordId
            }).ToList();
        card.Facts = mappedFacts.Take(detail ? 36 : 3).ToList();
        // 人物卡按「当前 / 待确认 / 历史」分组：当前优先，其次要人拍板/待核，最后才是旧版本
        card.CurrentFacts = mappedFacts
            .Where(f => f.Status == "active" && !f.Stale)
            .Take(detail ? 14 : 3).ToList();
        card.PendingFacts = mappedFacts
            .Where(f => f.Status == "conflict" || (f.Status == "active" && f.Stale))
            .Take(detail ? 10 : 0).ToList();
        card.HistoryFacts = mappedFacts
            .Where(f => f.Status is "superseded" or "archived")
            .Take(detail ? 10 : 0).ToList();

        var scopeRecordSet = new HashSet<string>(scopeRecordIds, StringComparer.OrdinalIgnoreCase);
        var linkSource = new List<(NexusGraphEdge Edge, string Other)>();
        foreach (NexusGraphEdge edge in edges)
        {
            if (edge.RecordIds.Count > 0 && !edge.RecordIds.Any(scopeRecordSet.Contains)) continue;
            string other;
            if (string.Equals(edge.A, node.Name, StringComparison.OrdinalIgnoreCase)) other = edge.B;
            else if (string.Equals(edge.B, node.Name, StringComparison.OrdinalIgnoreCase)) other = edge.A;
            else continue;
            if (string.IsNullOrWhiteSpace(other) || string.Equals(other, node.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            linkSource.Add((edge, other));
        }
        card.Degree = linkSource.Sum(x => x.Edge.Weight);
        card.Links = linkSource
            .OrderByDescending(x => x.Edge.Kind == "fact")
            .ThenByDescending(x => x.Edge.Weight)
            .Take(detail ? 14 : 4)
            .Select(x =>
            {
                nodeByName.TryGetValue(x.Other, out NexusGraphNode? otherNode);
                string otherKind = otherNode?.Kind ?? "concept";
                return new NexusPersonLink
                {
                    Name = x.Other,
                    Kind = otherKind,
                    KindLabel = NexusGraphEngine.KindLabel(otherKind),
                    Color = NexusGraphEngine.KindColor(otherKind),
                    Weight = x.Edge.Weight,
                    Fact = string.Equals(x.Edge.Kind, "fact", StringComparison.OrdinalIgnoreCase)
                };
            }).ToList();

        List<NexusRecord> scopeRecords = scopeRecordIds
            .Select(id => recordById.TryGetValue(id, out NexusRecord? record) ? record : null)
            .Where(r => r != null)
            .Select(r => r!)
            .OrderByDescending(r => r.EndTime)
            .ToList();
        card.Records = scopeRecords
            .Take(detail ? 10 : 3)
            .Select(r => new NexusPersonRecord
            {
                Id = r.Id,
                Level = r.Level,
                Title = r.Title,
                Summary = NexusText.OneLine(r.Summary, 90),
                TimeText = NexusText.ShortDate(r.EndTime)
            }).ToList();

        card.Summary = BuildSummary(card, nodeFacts);
        if (detail)
        {
            card.PortraitKey = PersonKey(nodeName, scope);
            card.TotalRecords = scopeRecords.Count;
            BuildLongTerm(card, nodeFacts, scopeRecords);
            ComputeAffinity(card, nodeFacts, scopeRecords);
        }
        return card;
    }

    /// <summary>
    /// 长期画像：把这个人全部相关记忆与事实摊开归纳，给出轨迹、长期主题、稳定特征、
    /// 关系位置和变化；样本不足时明确说不够，不硬贴性格标签。
    /// </summary>
    static void BuildLongTerm(NexusPersonCard card, List<NexusFact> facts, List<NexusRecord> records)
    {
        int current = facts.Count(f => f.Status == "active");
        int conflict = facts.Count(f => string.Equals(f.Status, "conflict", StringComparison.OrdinalIgnoreCase));
        int history = facts.Count(f => f.Status is "superseded" or "archived");

        var dated = records.Where(r => r.StartTime != default || r.EndTime != default).ToList();
        DateTime first = default;
        DateTime last = default;
        foreach (NexusRecord record in dated)
        {
            DateTime start = record.StartTime == default ? record.EndTime : record.StartTime;
            DateTime end = record.EndTime == default ? record.StartTime : record.EndTime;
            if (first == default || start < first) first = start;
            if (last == default || end > last) last = end;
        }
        card.SpanDays = first == default || last == default ? 0 : Math.Max(0, (int)(last.Date - first.Date).TotalDays);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { card.Name, card.Nickname, card.Qq };
        foreach (string alias in card.Aliases) excluded.Add(alias);
        void AddTerm(string? raw, int weight)
        {
            string term = (raw ?? "").Trim().Trim('。', '，', ',', '.', '；', ';', '、', '「', '」', '『', '』', '（', '）', '(', ')');
            if (term.Length is < 2 or > 12) return;
            if (GenericNames.Contains(term) || GenericThemes.Contains(term)) return;
            if (excluded.Contains(term)) return;
            if (NexusPeopleEngine.IsQqNumber(term)) return;
            counts[term] = counts.TryGetValue(term, out int old) ? old + weight : weight;
        }
        foreach (NexusRecord record in records)
        {
            foreach (string tag in record.Tags) AddTerm(tag, 3);
            foreach (string entity in record.Entities) AddTerm(entity, 1);
        }
        card.Themes = counts
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key)
            .Take(8)
            .Select(x => new NexusPersonTheme { Term = x.Key, Count = x.Value })
            .ToList();

        card.Traits = facts
            .Where(f => f.Status == "active")
            .Where(f => string.Equals(f.Visibility ?? "normal", "normal", StringComparison.OrdinalIgnoreCase))
            .Where(f => TraitCues.Any(cue => (f.Attribute ?? "").Contains(cue, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f => NexusFact.EvidenceRank(f.Evidence))
            .ThenByDescending(f => f.ConfirmedAt == default ? f.UpdatedAt : f.ConfirmedAt)
            .Take(8)
            .Select(f => new NexusPersonTrait
            {
                Label = f.Attribute,
                Value = NexusText.OneLine(f.Value, 40),
                Evidence = f.Evidence
            })
            .ToList();

        var lines = new List<string>();
        if (dated.Count > 0)
        {
            string span = card.SpanDays > 0 ? $"跨度 {card.SpanDays} 天" : "都在同一天";
            lines.Add($"轨迹：{first:yyyy-MM-dd} → {last:yyyy-MM-dd} · {span} · 关联 {dated.Count} 条记忆");
        }
        else
        {
            lines.Add($"轨迹：星图里出现 {card.Count} 次，还没攒到带日期的长期记忆");
        }
        if (card.Themes.Count > 0)
        {
            string themes = string.Join("、", card.Themes
                .Where(x => x.Count >= 2)
                .Take(6)
                .Select(x => x.Term));
            if (themes.Length == 0) themes = string.Join("、", card.Themes.Take(4).Select(x => x.Term));
            lines.Add("长期主题：" + themes);
        }
        if (card.Traits.Count > 0)
        {
            lines.Add("稳定特征：" + string.Join("；", card.Traits.Take(5).Select(t => $"{t.Label}：{t.Value}")));
        }
        else
        {
            lines.Add("稳定特征：还没有直接写性格、喜好的事实，先不硬判");
        }
        if (card.Links.Count > 0)
        {
            string links = string.Join("、", card.Links.Take(3)
                .Select(x => $"{x.Name}（{(x.Fact ? "事实" : "共现")} {x.Weight}）"));
            lines.Add("关系位置：常和 " + links + " 一起出现");
        }
        lines.Add($"变化：当前成立 {current} 条 · 旧说法 {history} 条 · 矛盾 {conflict} 条");
        card.LongTerm = string.Join("\n", lines);

        string traitText = string.Join("、", card.Traits.Take(3).Select(t => NexusText.OneLine(t.Value, 26)));
        bool direct = card.Traits.Any(t => NexusFact.EvidenceRank(t.Evidence) >= 2);
        if (card.Traits.Count > 0 && direct)
            card.PersonaGuess = $"长期记忆里，{card.DisplayName} 更像是个{traitText}的人；这是 {card.Traits.Count} 条有证据的侧面，不是定论。";
        else if (card.Traits.Count > 0)
            card.PersonaGuess = $"从零散记录看，{traitText}；证据还偏推断，先当相处参考。";
        else if (records.Count >= 5)
            card.PersonaGuess = $"长期样本 {records.Count} 条记忆、{facts.Count} 条事实，性格证据还不够；先看长期主题，不硬贴标签。";
        else
            card.PersonaGuess = $"只攒到 {records.Count} 条记忆 / {facts.Count} 条事实，样本太少，暂时看不出是个什么样的人。";
    }

    /// <summary>
    /// 好感度：只看和这个人有关的句子/关系事实里的相处语气，按时间衰减累计，
    /// 再压成 -100~100。样本少时不会冲到两端，界面会标明依据条数。
    /// </summary>
    static void ComputeAffinity(NexusPersonCard card, List<NexusFact> facts, List<NexusRecord> records)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            card.Name, card.Nickname, card.Qq, card.DisplayName
        };
        foreach (string alias in card.Aliases) ids.Add(alias);
        ids.RemoveWhere(x => string.IsNullOrWhiteSpace(x));

        double raw = 0;
        int usedRecords = 0;
        int usedFacts = 0;
        DateTime now = DateTime.Now;
        foreach (NexusRecord record in records)
        {
            string text = record.Title + "\n" + record.Summary;
            List<string> hit = SentenceSplit.Split(text)
                .Where(sentence => !string.IsNullOrWhiteSpace(sentence)
                                   && ids.Any(id => sentence.Contains(id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            double value;
            if (hit.Count > 0)
            {
                value = hit.Average(AffinityOfSentence);
                // 句子里没抓到明显语气时，用那条记忆留下的整体情绪兜个底
                double moodPolarity = NexusMood.Polarity(record.Mood);
                if (Math.Abs(value) < 0.1 && moodPolarity != 0) value = moodPolarity * 0.35;
            }
            else
            {
                double polarity = NexusMood.Polarity(record.Mood);
                if (polarity == 0) continue;
                value = polarity * 0.5;
            }
            double ageDays = record.EndTime == default ? 0 : Math.Max(0, (now - record.EndTime).TotalDays);
            double recency = 0.55 + 0.45 * Math.Exp(-ageDays / 180.0);
            double level = record.Level >= 4 ? 1.3 : 1.0;
            if (record.Archived) level *= 0.5;
            raw += value * recency * level;
            usedRecords++;
        }
        foreach (NexusFact fact in facts)
        {
            if (fact.Status != "active") continue;
            if (!string.Equals(fact.Visibility ?? "normal", "normal", StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsRelationFact(fact)) continue;
            double value = AffinityOfSentence(fact.Value);
            if (Math.Abs(value) < 0.03) continue;
            double weight = NexusFact.EvidenceRank(fact.Evidence) >= 2 ? 2.8 : 1.2;
            raw += value * weight;
            usedFacts++;
        }

        card.Affinity = (int)Math.Round(100 * Math.Tanh(raw / 10.0));
        card.AffinityLabel = AffinityLabelOf(card.Affinity);
        int samples = usedRecords + usedFacts;
        card.AffinityHint = samples == 0
            ? "还没有足够的关系记忆，先按中性看"
            : $"按当前池 {usedRecords} 条记忆 / {usedFacts} 条关系事实的相处语气归纳"
              + (samples < 5 ? "；样本少，先当参考" : "");
    }

    public static bool IsRelationFact(NexusFact fact)
    {
        string attr = fact.Attribute ?? "";
        return string.Equals(fact.Category, "relation", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("关系", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("好感", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("印象", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("态度", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("相处", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("感情", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("信任", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("反感", StringComparison.OrdinalIgnoreCase)
               || attr.Contains("讨厌", StringComparison.OrdinalIgnoreCase);
    }

    static double AffinityOfSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        double value = NexusMoodReader.Detect(text).Valence;
        int positive = PositiveAffinityCues.Count(cue => AffinityCueHit(text, cue));
        int negative = NegativeAffinityCues.Count(cue => AffinityCueHit(text, cue));
        value += Math.Min(3, positive) * 0.35;
        value -= Math.Min(3, negative) * 0.45;
        return Math.Clamp(value, -1.6, 1.6);
    }

    /// <summary>「不靠谱」里的「靠谱」、「没耐心」里的「耐心」不算正向。</summary>
    static bool AffinityCueHit(string text, string cue)
    {
        if (!text.Contains(cue, StringComparison.OrdinalIgnoreCase)) return false;
        if (cue.StartsWith('不') || cue.StartsWith('没')) return true;
        if (text.Contains("不" + cue, StringComparison.OrdinalIgnoreCase)) return false;
        if (text.Contains("没" + cue, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static string AffinityLabelOf(int value) => value switch
    {
        >= 70 => "很亲近",
        >= 40 => "亲近",
        >= 15 => "顺眼",
        > -15 => "中性",
        > -40 => "有点隔阂",
        > -70 => "不喜欢",
        _ => "很反感"
    };

    static string BuildSummary(NexusPersonCard card, List<NexusFact> facts)
    {
        var parts = new List<string>();
        if (card.Aliases.Count > 0) parts.Add("又称 " + string.Join("、", card.Aliases.Take(2)));
        foreach (NexusFact fact in facts.Where(f => f.Status == "active").Take(2))
            parts.Add($"{fact.Attribute}：{NexusText.OneLine(fact.Value, 32)}");
        if (parts.Count == 0) parts.Add($"出现 {card.Count} 次 · 关联 {card.SourceCount} 条记忆");
        return string.Join(" · ", parts);
    }

    static List<string> CollectAliases(string name, IEnumerable<NexusFact> facts)
    {
        var aliases = new List<string>();
        void Add(string? value)
        {
            string text = (value ?? "").Trim().Trim('。', '，', ',', '.', ' ', '；', ';');
            if (text.Length is < 2 or > 20) return;
            if (string.Equals(text, name, StringComparison.OrdinalIgnoreCase)) return;
            if (!aliases.Contains(text, StringComparer.OrdinalIgnoreCase)) aliases.Add(text);
        }
        foreach (NexusFact fact in facts)
        {
            string attr = fact.Attribute ?? "";
            bool aboutId = attr.Contains("qq", StringComparison.OrdinalIgnoreCase)
                || attr.Contains("号", StringComparison.Ordinal)
                || attr.Contains("昵称", StringComparison.Ordinal)
                || attr.Contains("别名", StringComparison.Ordinal)
                || attr.Contains("名字", StringComparison.Ordinal)
                || attr.Contains("称呼", StringComparison.Ordinal);
            if (!aboutId) continue;
            string value = fact.Value ?? "";
            foreach (Match m in NumberPattern.Matches(value))
                if (IsQqNumber(m.Value)) Add(m.Value);
            if (attr.Contains("昵称", StringComparison.Ordinal) || attr.Contains("别名", StringComparison.Ordinal)
                || attr.Contains("名字", StringComparison.Ordinal) || attr.Contains("称呼", StringComparison.Ordinal))
            {
                Match quoted = QuotedPattern.Match(value);
                if (quoted.Success) Add(quoted.Groups[1].Value);
                else if (value.Length is >= 2 and <= 12) Add(value);
            }
        }
        return aliases.Take(6).ToList();
    }

    public static bool FactMatchesPerson(NexusFact fact, string name)
    {
        if (fact == null || string.IsNullOrWhiteSpace(fact.Subject)) return false;
        if (string.IsNullOrWhiteSpace(name)) return false;
        string subject = fact.Subject.Trim();
        if (string.Equals(subject, name, StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Length >= 3 && subject.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
