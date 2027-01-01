using System;
using System.Collections.Generic;

namespace Nexus.Memory;

/// <summary>
/// 生活层生成「今天怎么过」时只读调用的桥。
/// 不引用 Nexus.Life 的任何类型，避免两个插件形成编译期依赖；
/// Life 通过反射按类型名找到它，没装记忆中枢时自然拿不到内容。
/// </summary>
public static class MemoryLifeBridge
{
    static readonly object Gate = new();
    static readonly Dictionary<string, MemoryNexusService> Services =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string owner, MemoryNexusService service)
    {
        if (service == null) return;
        lock (Gate) Services[(owner ?? "").Trim()] = service;
    }

    public static void Unregister(string owner, MemoryNexusService service)
    {
        lock (Gate)
        {
            string key = (owner ?? "").Trim();
            if (Services.TryGetValue(key, out MemoryNexusService? current)
                && ReferenceEquals(current, service))
                Services.Remove(key);
        }
    }

    /// <summary>返回提炼过的长期记忆/事实/未完成事项；没有记忆或未启用时返回空串。</summary>
    public static string GetScheduleBrief(string owner, int maxChars = 1100, string focus = "")
    {
        MemoryNexusService? service;
        lock (Gate) Services.TryGetValue((owner ?? "").Trim(), out service);
        if (service == null) return "";
        try { return service.GetLifeScheduleBrief(maxChars, focus); }
        catch { return ""; }
    }
}
