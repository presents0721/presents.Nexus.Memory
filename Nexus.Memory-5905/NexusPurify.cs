using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Nexus.Memory;

public sealed class NexusPurifyAction
{
    public int Index { get; set; }
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public string Reason { get; set; } = "";
    public bool Remove { get; set; }
}

public sealed class NexusPurifyReport
{
    public DateTime At { get; set; }
    public bool DryRun { get; set; }
    public bool Applied { get; set; }
    public int Scanned { get; set; }
    public int Changed { get; set; }
    public int Removed { get; set; }
    public int CharsSaved { get; set; }
    public int EstimatedTokensSaved { get; set; }
    public string Message { get; set; } = "";
    public List<string> Details { get; set; } = new();
}

/// <summary>
/// 内置「澄潮去芜」：只改运行中的 User 消息，清掉重复长行和配置好的字面片段。
/// 不碰 System/Assistant，不碰落盘原文；试算模式只读不写。
/// </summary>
public sealed partial class NexusEngine
{
    const string PurifyMarker = "〔重复片段已折叠〕";
    static readonly Regex PurifyTimestampRegex = new(@"^\s*\[时间\([^\]]*\)\]\s*", RegexOptions.Compiled);
    static readonly Regex PurifySpacesRegex = new(@"\s+", RegexOptions.Compiled);

    public Task<NexusPurifyReport> PreviewContextPurifyAsync(ChatBot chatBot, CancellationToken cancellationToken)
        => PurifyContextAsync(chatBot, true, cancellationToken);

    public async Task MaybePurifyAsync(ChatBot chatBot, CancellationToken cancellationToken = default)
    {
        if (readOnly || cancellationToken.IsCancellationRequested) return;
        if (!config.EnableContextPurify) return;
        if (DateTime.Now - lastPurifyAt < TimeSpan.FromMinutes(Math.Max(1, config.PurifyIntervalMinutes))) return;
        try { await PurifyContextAsync(chatBot, false, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch { }
    }

    public async Task<NexusPurifyReport> PurifyContextAsync(ChatBot chatBot, bool dryRun,
        CancellationToken cancellationToken, bool force = false)
    {
        var report = new NexusPurifyReport { At = DateTime.Now, DryRun = dryRun };
        if (readOnly && !dryRun)
        {
            report.Message = "离线只读模式，不能改动上下文。";
            return report;
        }
        if (!dryRun && !config.EnableContextPurify)
        {
            report.Message = "澄潮未启用。";
            return report;
        }
        if (!dryRun && !force && contextIdle != null && !contextIdle())
        {
            report.Message = "AI 正在忙，本轮澄潮跳过。";
            return report;
        }
        if (!await purifyLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            report.Message = "上一轮澄潮尚未结束。";
            return report;
        }
        try
        {
            List<ChatMessageContent>? snapshot = null;
            await chatBot.EditChatHistoryAsync(thread =>
            {
                snapshot = thread.ChatHistory.ToList();
                return Task.CompletedTask;
            }, "记忆中枢：澄潮快照").ConfigureAwait(false);
            if (snapshot == null)
            {
                report.Message = "读不到当前上下文。";
                return report;
            }
            report.Scanned = snapshot.Count;
            List<NexusPurifyAction> actions = BuildPurifyPlan(snapshot, report);
            report.Changed = actions.Count(a => !a.Remove);
            report.Removed = actions.Count(a => a.Remove);
            report.EstimatedTokensSaved = (int)Math.Round(report.CharsSaved / 1.5);

            if (actions.Count == 0)
            {
                report.Message = "没有发现可净化的重复片段。";
                LastPurifyReport = report;
                return report;
            }
            if (dryRun)
            {
                report.Message = $"试算：将改写 {report.Changed} 条、整条移除 {report.Removed} 条，预计省 {report.CharsSaved} 字 / 约 {report.EstimatedTokensSaved} tokens。";
                LastPurifyReport = report;
                return report;
            }

            bool applied = false;
            bool mismatch = false;
            await chatBot.EditChatHistoryAsync(thread =>
            {
                var history = thread.ChatHistory;
                if (history.Count != snapshot.Count) { mismatch = true; return Task.CompletedTask; }
                foreach (NexusPurifyAction action in actions)
                {
                    if (action.Index < 0 || action.Index >= history.Count
                        || !ReferenceEquals(history[action.Index], snapshot[action.Index]))
                    {
                        mismatch = true;
                        return Task.CompletedTask;
                    }
                }
                if (mismatch) return Task.CompletedTask;

                foreach (NexusPurifyAction action in actions.Where(a => !a.Remove).OrderBy(a => a.Index))
                    history[action.Index].Content = action.After;
                foreach (NexusPurifyAction action in actions.Where(a => a.Remove).OrderByDescending(a => a.Index))
                    history.RemoveAt(action.Index);
                applied = true;
                return Task.CompletedTask;
            }, "记忆中枢：应用澄潮").ConfigureAwait(false);

            if (!applied)
            {
                report.Message = mismatch ? "上下文已变化，本轮澄潮放弃。" : "澄潮未应用。";
                LastPurifyReport = report;
                return report;
            }

            report.Applied = true;
            report.Message = $"澄潮完成：改写 {report.Changed} 条、移除 {report.Removed} 条，省下 {report.CharsSaved} 字 / 约 {report.EstimatedTokensSaved} tokens。";
            LastPurifyReport = report;
            lastPurifyAt = DateTime.Now;
            store.State.PurifyRuns++;
            store.State.PurifyRemovedMessages += report.Removed;
            store.State.PurifyCharsSaved += report.CharsSaved;
            store.State.LastPurifyAt = lastPurifyAt;
            store.State.PurifyLastResult = report.Message;
            store.SaveState();
            try { SaveHistory(chatBot.ChatHistory); } catch { }
            MarkIndexDirty();
            AddEvent("purify", report.Message, $"扫描 {report.Scanned} 条 / {report.Details.Count} 处改动");
            return report;
        }
        catch (Exception e)
        {
            report.Message = "澄潮失败：" + e.Message;
            LastPurifyReport = report;
            logger.LogWarning(e, "记忆中枢：澄潮失败");
            return report;
        }
        finally
        {
            if (!dryRun) lastPurifyAt = DateTime.Now;
            purifyLock.Release();
        }
    }

    List<NexusPurifyAction> BuildPurifyPlan(List<ChatMessageContent> snapshot, NexusPurifyReport report)
    {
        int keepRecent = Math.Max(0, config.PurifyKeepRecentMessages);
        int protectStart = Math.Max(0, snapshot.Count - keepRecent);
        int maxMessages = Math.Max(1, config.PurifyMaxMessagesPerRun);
        int maxChars = Math.Max(80, config.PurifyMaxCharsPerRun);

        var contents = new Dictionary<int, string>();
        var removed = new HashSet<int>();
        var reasons = new Dictionary<int, string>();

        for (int i = 0; i < protectStart; i++)
        {
            ChatMessageContent message = snapshot[i];
            if (message.Role != AuthorRole.User) continue;
            string content = message.Content ?? "";
            if (string.IsNullOrWhiteSpace(content)) continue;
            if (content.Contains("[记忆中枢·", StringComparison.Ordinal)) continue;
            if (NexusText.ContainsInjection(content)) continue;
            if (content.Contains("[记忆存档(", StringComparison.Ordinal)) continue;
            contents[i] = content;
        }

        // 配置好的字面规则
        foreach (ContextPurifyRule rule in (config.PurifyRules ?? new List<ContextPurifyRule>()))
        {
            if (rule == null || string.IsNullOrEmpty(rule.Original)) continue;
            string original = rule.Original;
            string replacement = rule.Replacement ?? "";
            bool whole = rule.Mode == ContextPurifyMode.WholeMessage;
            List<int> hits = contents.Keys
                .Where(i => whole ? string.Equals(contents[i], original, StringComparison.Ordinal)
                                  : contents[i].Contains(original, StringComparison.Ordinal))
                .OrderBy(i => i)
                .ToList();
            if (hits.Count == 0) continue;
            int keep = Math.Max(0, rule.KeepRecent);
            int processCount = Math.Max(0, hits.Count - keep);
            foreach (int index in hits.Take(processCount))
            {
                string content = contents[index];
                if (whole)
                {
                    if (string.IsNullOrEmpty(replacement))
                    {
                        removed.Add(index);
                        reasons[index] = "规则·整条";
                    }
                    else
                    {
                        contents[index] = replacement;
                        reasons[index] = "规则·整条";
                    }
                }
                else
                {
                    string cleaned = content.Replace(original, replacement, StringComparison.Ordinal).Trim();
                    if (string.IsNullOrWhiteSpace(cleaned))
                    {
                        if (config.PurifyEmptyAsMarker)
                        {
                            contents[index] = PurifyMarker;
                            reasons[index] = "规则·段级";
                        }
                        else
                        {
                            removed.Add(index);
                            reasons[index] = "规则·段级";
                        }
                    }
                    else
                    {
                        contents[index] = cleaned;
                        reasons[index] = "规则·段级";
                    }
                }
            }
        }

        // 自动识别重复长行
        if (config.PurifyAutoDetect)
        {
            int minChars = Math.Max(16, config.PurifyMinFragmentChars);
            int minOccurrences = Math.Max(2, config.PurifyMinOccurrences);
            int keepLatest = Math.Max(0, config.PurifyAutoKeepLatest);
            var linesByIndex = new Dictionary<int, List<string>>();
            var occurrences = new Dictionary<string, List<(int Index, int Line)>>(StringComparer.Ordinal);

            foreach (int index in contents.Keys.OrderBy(x => x))
            {
                List<string> lines = contents[index].Replace("\r\n", "\n").Split('\n').ToList();
                linesByIndex[index] = lines;
                for (int line = 0; line < lines.Count; line++)
                {
                    string normalized = NormalizePurifyLine(lines[line]);
                    if (normalized.Length < minChars) continue;
                    if (normalized.StartsWith("[记忆中枢·", StringComparison.Ordinal)) continue;
                    if (!occurrences.TryGetValue(normalized, out var list))
                    {
                        list = new List<(int, int)>();
                        occurrences[normalized] = list;
                    }
                    list.Add((index, line));
                }
            }

            var removeLines = new Dictionary<int, HashSet<int>>();
            foreach (var group in occurrences.Where(x => x.Value.Count >= minOccurrences))
            {
                var ordered = group.Value.OrderBy(x => x.Index).ThenBy(x => x.Line).ToList();
                int removeCount = Math.Max(0, ordered.Count - keepLatest);
                foreach ((int index, int line) in ordered.Take(removeCount))
                {
                    if (!removeLines.TryGetValue(index, out HashSet<int>? set))
                    {
                        set = new HashSet<int>();
                        removeLines[index] = set;
                    }
                    set.Add(line);
                    reasons[index] = "自动·重复长行";
                }
            }

            foreach ((int index, HashSet<int> lineSet) in removeLines)
            {
                List<string> lines = linesByIndex[index];
                string content = string.Join("\n", lines.Where((_, li) => !lineSet.Contains(li))).Trim();
                if (string.IsNullOrWhiteSpace(content))
                {
                    if (config.PurifyEmptyAsMarker)
                    {
                        contents[index] = PurifyMarker;
                    }
                    else
                    {
                        removed.Add(index);
                    }
                }
                else
                {
                    contents[index] = content;
                }
            }
        }

        var result = new List<NexusPurifyAction>();
        int charsBudget = maxChars;
        foreach (int index in contents.Keys.Union(removed).OrderBy(x => x))
        {
            if (result.Count >= maxMessages) break;
            bool remove = removed.Contains(index);
            string before = snapshot[index].Content ?? "";
            string after = remove ? "" : contents[index];
            if (!remove && string.Equals(before, after, StringComparison.Ordinal)) continue;
            int saved = Math.Max(0, before.Length - after.Length);
            if (saved > charsBudget) continue;
            charsBudget -= saved;
            report.CharsSaved += saved;
            string reason = reasons.TryGetValue(index, out string? r) ? r : "澄潮";
            result.Add(new NexusPurifyAction
            {
                Index = index,
                Before = before,
                After = after,
                Reason = reason,
                Remove = remove
            });
            if (report.Details.Count < 30)
                report.Details.Add($"#{index} [{(remove ? "移除" : "改写")}] {reason}：{NexusText.OneLine(before, 70)} → {(remove ? "（空）" : NexusText.OneLine(after, 70))}");
        }
        return result;
    }

    static string NormalizePurifyLine(string line)
    {
        string s = PurifyTimestampRegex.Replace(line.Trim(), "");
        s = s.TrimStart('>', '-', '*', '•', '・', ' ');
        s = PurifySpacesRegex.Replace(s, " ").Trim();
        return s;
    }
}
