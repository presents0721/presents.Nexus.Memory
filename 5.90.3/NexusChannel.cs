using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Nexus.Memory;

/// <summary>一条消息来自哪个频道：桌面 / QQ 私聊 / QQ 群聊。</summary>
public sealed class NexusChannelInfo
{
    /// <summary>desktop / private / group</summary>
    public string Kind { get; init; } = "desktop";
    /// <summary>main / group:123</summary>
    public string Scope { get; init; } = NexusChannel.MainScope;
    public string Label { get; init; } = "桌面";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsGroup => string.Equals(Kind, "group", StringComparison.Ordinal);
}

/// <summary>
/// 频道识别与作用域规则。QChat 的消息自带 [群聊消息(id,name)] / [私聊消息(id,name)] 标记，
/// 桌面消息没有标记。
/// </summary>
public static class NexusChannel
{
    public const string MainScope = "main";
    public const string SharedScope = "shared";

    static readonly Regex TagPattern = new(@"\[(群聊消息|私聊消息)\((\d+)(?:,([^)]+))?\)\]", RegexOptions.Compiled);

    // QQ 系统推送的群消息批次：&#91;group_name: xxx group_id: 123&#93;（也兼容未转义的半角）
    static readonly Regex GroupMetaPattern = new(
        @"(?:&#91;|\[)\s*group_name\s*[:：]\s*([^\r\n\]&]{1,40}?)\s+group_id\s*[:：]\s*(\d{5,12})\s*(?:&#93;|\])",
        RegexOptions.Compiled);
    static readonly Regex GroupMetaIdPattern = new(
        @"(?:&#91;|\[)[^\]\r\n]{0,60}?group_id\s*[:：]\s*(\d{5,12})[^\]\r\n]{0,60}?(?:&#93;|\])",
        RegexOptions.Compiled);

    // 摘要里留下的群聊痕迹：QQ群「名字」(群号) / QQ群(群号) / QQ群 群号
    static readonly Regex GroupNamedPattern = new(
        @"QQ群[「『""]?\s*([^」』""\r\n]{1,24})\s*[」』""]?[（(]\s*(\d{5,})\s*[)）]", RegexOptions.Compiled);
    static readonly Regex GroupBarePattern = new(
        @"QQ群\s*[（(]?\s*(\d{5,})\s*[)）]?", RegexOptions.Compiled);
    // 只有群名、没有群号（摘要被截断时常这样）
    static readonly Regex GroupNameOnlyPattern = new(
        @"QQ群[「『]\s*([^」』\r\n]{1,24})[」』]", RegexOptions.Compiled);
    static readonly Regex GroupMarkerPattern = new(
        @"\[群聊消息\(|QQ群[「『（(]|QQ群\d{5,}", RegexOptions.Compiled);

    public static NexusChannelInfo Detect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new NexusChannelInfo();
        Match meta = GroupMetaPattern.Match(text);
        if (meta.Success)
        {
            string metaId = meta.Groups[2].Value;
            string metaName = meta.Groups[1].Value.Trim();
            return new NexusChannelInfo
            {
                Kind = "group",
                Scope = "group:" + metaId,
                Id = metaId,
                Name = metaName,
                Label = metaName.Length > 0 ? $"群聊 · {metaName}" : $"群聊 · {metaId}"
            };
        }
        Match metaIdMatch = GroupMetaIdPattern.Match(text);
        if (metaIdMatch.Success)
        {
            string metaOnlyId = metaIdMatch.Groups[1].Value;
            return new NexusChannelInfo
            {
                Kind = "group",
                Scope = "group:" + metaOnlyId,
                Id = metaOnlyId,
                Label = $"群聊 · {metaOnlyId}"
            };
        }
        Match match = TagPattern.Match(text);
        if (!match.Success) return new NexusChannelInfo();
        string kind = match.Groups[1].Value;
        string id = match.Groups[2].Value;
        string name = match.Groups[3].Success ? match.Groups[3].Value.Trim() : "";
        if (kind == "群聊消息")
        {
            return new NexusChannelInfo
            {
                Kind = "group",
                Scope = "group:" + id,
                Id = id,
                Name = name,
                Label = name.Length > 0 ? $"群聊 · {name}" : $"群聊 · {id}"
            };
        }
        return new NexusChannelInfo
        {
            Kind = "private",
            Scope = MainScope,
            Id = id,
            Name = name,
            Label = name.Length > 0 ? $"私聊 · {name}" : $"私聊 · {id}"
        };
    }

    /// <summary>
    /// 从文本里推断群作用域：优先看 QChat 的 [群聊消息(id,…)] 标记，再看摘要里留下的
    /// 「QQ群「名字」(群号)」痕迹。推断不出来返回空串。只用于给记录/事实补归属，不改正文。
    /// </summary>
    public static string InferGroupScope(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        Match tag = TagPattern.Match(text);
        if (tag.Success && tag.Groups[1].Value == "群聊消息")
            return "group:" + tag.Groups[2].Value;
        Match meta = GroupMetaPattern.Match(text);
        if (meta.Success) return "group:" + meta.Groups[2].Value;
        Match metaId = GroupMetaIdPattern.Match(text);
        if (metaId.Success) return "group:" + metaId.Groups[1].Value;
        Match named = GroupNamedPattern.Match(text);
        if (named.Success) return "group:" + named.Groups[2].Value;
        Match bare = GroupBarePattern.Match(text);
        if (bare.Success) return "group:" + bare.Groups[1].Value;
        return "";
    }

    /// <summary>文本里是否有明确的群聊痕迹（群标记 / QQ群「名字」/ QQ群+群号）。</summary>
    public static bool HasGroupMarker(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        Match tag = TagPattern.Match(text);
        if (tag.Success && tag.Groups[1].Value == "群聊消息") return true;
        if (GroupMetaIdPattern.IsMatch(text)) return true;
        return GroupMarkerPattern.IsMatch(text);
    }

    /// <summary>
    /// 记录是否明显来自群聊。标题优先、摘要只看开头一小段，避免把「聊天里提到某个群」误判成群记忆。
    /// 用于近忆等展示层的兜底过滤：即使作用域没归位，也不把群聊摘要塞进主池。
    /// </summary>
    public static bool IsGroupDerived(string? title, string? summary)
    {
        if (HasGroupMarker(title)) return true;
        if (string.IsNullOrEmpty(summary)) return false;
        return HasGroupMarker(summary.Length > 160 ? summary[..160] : summary);
    }

    /// <summary>打捞出「群名 → 群池作用域」的对应关系，用于给只有群名、没有群号的摘要补归属。</summary>
    public static IEnumerable<(string Name, string Scope)> GroupNamePairs(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match match in GroupNamedPattern.Matches(text))
        {
            string name = match.Groups[1].Value.Trim().TrimEnd('…', '.', ' ');
            if (name.Length < 2) continue;
            yield return (name, "group:" + match.Groups[2].Value);
        }
    }

    /// <summary>按群名前缀（摘要截断时保留前几个字）在映射里找唯一群池；找不到或撞名返回空串。</summary>
    public static string ResolveGroupScopeByName(string? text, IReadOnlyDictionary<string, string> nameMap)
    {
        if (string.IsNullOrEmpty(text) || nameMap.Count == 0) return "";
        foreach (Match match in GroupNameOnlyPattern.Matches(text))
        {
            string name = match.Groups[1].Value.Trim().TrimEnd('…', '.', ' ');
            if (name.Length < 2) continue;
            string found = "";
            foreach (var pair in nameMap)
            {
                if (!pair.Key.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (found.Length > 0 && !string.Equals(found, pair.Value, StringComparison.OrdinalIgnoreCase))
                    return "";
                found = pair.Value;
            }
            if (found.Length > 0) return found;
        }
        return "";
    }

    public static bool IsGroupScope(string? scope)
        => !string.IsNullOrEmpty(scope) && scope.StartsWith("group:", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否主池（桌面 / QQ 私聊）。空作用域按主池算，兼容旧记录。</summary>
    public static bool IsMainScope(string? scope)
        => string.IsNullOrEmpty(scope) || string.Equals(scope, MainScope, StringComparison.OrdinalIgnoreCase);

    /// <summary>统一作用域写法：空串按主池，其余原样返回，便于比较/分组。</summary>
    public static string NormalizeScope(string? scope)
        => string.IsNullOrWhiteSpace(scope) ? MainScope : scope;

    public static string ScopeLabel(string? scope)
    {
        if (string.IsNullOrEmpty(scope) || string.Equals(scope, MainScope, StringComparison.OrdinalIgnoreCase))
            return "主池";
        if (string.Equals(scope, SharedScope, StringComparison.OrdinalIgnoreCase)) return "共享";
        return IsGroupScope(scope) ? "群池 " + scope[6..] : scope;
    }

    /// <summary>条目作用域是否落在查询作用域里；shared 两边都可见。</summary>
    public static bool Allows(string? itemScope, string? queryScope)
    {
        if (string.IsNullOrEmpty(queryScope)) return true;
        if (string.Equals(itemScope, queryScope, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(itemScope, SharedScope, StringComparison.OrdinalIgnoreCase);
    }
}
