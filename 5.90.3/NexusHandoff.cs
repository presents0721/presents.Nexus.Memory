using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Nexus.Memory;

/// <summary>
/// 会话交班：对话安静一段时间后，把刚才这段收成一页「上次我们停在这里」。
/// 下次启动/隔天先读这一页，不用把整段历史重新喂一遍；关闭角色时只做本地兜底，不硬调模型。
/// </summary>
public sealed partial class NexusEngine
{
    readonly DateTime handoffSessionStartedAt = DateTime.Now;

    public bool CaptureLocalHandoff(IEnumerable<ChatMessageContent>? history, bool force = false)
    {
        if (readOnly || !config.EnableSessionHandoff || history == null) return false;
        // 交班只接主池；群聊里的临时对话不往主会话里带。
        if (!NexusChannel.IsMainScope(CurrentChannel.Scope)) return false;
        NexusState state = store.State;
        if (state.LastUserMessageAt == default) return false;
        if (!force && state.SessionHandoff.Length > 0
            && state.SessionHandoffLastTurnAt >= state.LastUserMessageAt)
            return false;

        var turns = RecentTurns(history, Math.Clamp(config.SessionHandoffMaxTurns, 4, 30));
        if (turns.Count == 0) return false;
        string text = LocalHandoff(turns);
        if (text.Length == 0) return false;
        SaveHandoff(text, "local", turns.Count, state.LastUserMessageAt);
        return true;
    }

    public async Task<string> MaybeSettleHandoffAsync(ChatBot chatBot, CancellationToken cancellationToken = default)
    {
        if (readOnly || !config.EnableSessionHandoff) return "";
        if (cancellationToken.IsCancellationRequested) return "";
        if (!NexusChannel.IsMainScope(CurrentChannel.Scope)) return "";
        NexusState state = store.State;
        if (state.LastUserMessageAt == default) return "";
        int idle = Math.Clamp(config.SessionHandoffIdleMinutes, 1, 180);
        if (DateTime.Now - state.LastUserMessageAt < TimeSpan.FromMinutes(idle)) return "";
        if (state.SessionHandoff.Length > 0
            && state.SessionHandoffLastTurnAt >= state.LastUserMessageAt)
            return "";

        var turns = RecentTurns(chatBot.ChatHistory, Math.Clamp(config.SessionHandoffMaxTurns, 4, 30));
        if (turns.Count == 0) return "";
        int maxChars = Math.Clamp(config.SessionHandoffChars, 120, 1200);

        string text = "";
        bool usedModel = false;
        ILanguageModel? model = resolveModel();
        if (model != null)
        {
            try
            {
                string? response = await CallModelAsync(model, BuildHandoffPrompt(turns),
                    "会话交班", cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(response))
                {
                    text = CleanHandoff(response, maxChars);
                    usedModel = text.Length > 0;
                }
            }
            catch (OperationCanceledException)
            {
                return "";
            }
            catch (ObjectDisposedException)
            {
                return "";
            }
        }
        if (text.Length == 0) text = LocalHandoff(turns);
        if (text.Length == 0) return "";

        SaveHandoff(text, usedModel ? "model" : "local", turns.Count, state.LastUserMessageAt);
        return usedModel ? "会话交班已收敛。" : "会话交班已用本地兜底。";
    }

    void SaveHandoff(string text, string source, int turns, DateTime lastTurnAt)
    {
        NexusState state = store.State;
        string value = source == "model"
            ? text.Replace("\r", " ").Replace("\n", " ").Trim()
            : text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        state.SessionHandoff = NexusText.Truncate(
            value, Math.Clamp(config.SessionHandoffChars, 120, 1200));
        state.SessionHandoffAt = DateTime.Now;
        state.SessionHandoffSource = source;
        state.SessionHandoffTurns = turns;
        state.SessionHandoffLastTurnAt = lastTurnAt == default ? DateTime.Now : lastTurnAt;
        store.SaveState();
        AddEvent("handoff", "交班：" + (source == "model" ? "模型收敛" : "本地兜底"),
            NexusText.Truncate(state.SessionHandoff, 100));
    }

    void AppendSessionHandoff(StringBuilder sb, List<NexusPromptSection> sections)
    {
        if (!config.EnableSessionHandoff) return;
        NexusState state = store.State;
        if (string.IsNullOrWhiteSpace(state.SessionHandoff)) return;
        // 本会话内刚生成的交班不再重复注入；它留给下一次启动/隔天接上。
        if (state.SessionHandoffAt > handoffSessionStartedAt) return;
        int age = Math.Clamp(config.SessionHandoffMaxAgeHours, 1, 720);
        if (state.SessionHandoffAt != default
            && DateTime.Now - state.SessionHandoffAt > TimeSpan.FromHours(age)) return;
        int chars = Math.Clamp(config.SessionHandoffInjectChars, 80, 1200);
        string line = state.SessionHandoffSource == "model"
            ? NexusText.Truncate(state.SessionHandoff.Replace("\r", " ").Replace("\n", " ").Trim(), chars)
            : NexusText.Truncate(state.SessionHandoff.Trim(), chars);
        if (line.Length == 0) return;
        sb.AppendLine(state.SessionHandoffSource == "model"
            ? "上次我们停在这里（收好的一页）："
            : "上次最后几句（没来得及收成一页）：");
        sb.AppendLine(line);
        sections.Add(new NexusPromptSection
        {
            Name = "交班", Budget = chars, Chars = line.Length, Items = 1
        });
    }

    string BuildHandoffPrompt(IReadOnlyList<ChatMessageContent> turns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("我在把刚才这段对话收成一页，方便下次接上。");
        sb.AppendLine("只写已经发生过的事，不新增没发生的事，不写密码、证件、隐私。");
        sb.AppendLine();
        foreach (ChatMessageContent message in turns)
        {
            string text = CleanTurn(message);
            if (text.Length == 0) continue;
            sb.AppendLine((message.Role == AuthorRole.User ? "他：" : "我：") + text);
        }
        sb.AppendLine();
        sb.AppendLine("写成 2~5 句第一人称：刚才聊到哪、他现在的状态/在意什么、我这边还惦记什么、下次可以怎么接。");
        sb.AppendLine("不要标题，不要列清单，不要解释你在做什么。");
        return sb.ToString();
    }

    string LocalHandoff(IReadOnlyList<ChatMessageContent> turns)
    {
        int userMax = Math.Clamp(config.SessionHandoffLocalUserTurns, 1, 8);
        int assistantMax = Math.Clamp(config.SessionHandoffLocalAssistantTurns, 0, 8);
        var picked = new List<(ChatMessageContent Message, int Index)>();
        picked.AddRange(turns.Select((m, i) => (Message: m, Index: i))
            .Where(x => x.Message.Role == AuthorRole.User).TakeLast(userMax));
        if (assistantMax > 0)
            picked.AddRange(turns.Select((m, i) => (Message: m, Index: i))
                .Where(x => x.Message.Role == AuthorRole.Assistant).TakeLast(assistantMax));
        if (picked.Count == 0) return "";

        var sb = new StringBuilder();
        sb.AppendLine("上次最后几句：");
        foreach (var item in picked.OrderBy(x => x.Index))
        {
            string text = CleanTurn(item.Message);
            if (text.Length == 0) continue;
            sb.AppendLine((item.Message.Role == AuthorRole.User ? "他：" : "我：") + text);
        }
        return sb.ToString().Trim();
    }

    static string CleanHandoff(string raw, int maxChars)
    {
        string text = NexusText.StripInjection(raw ?? "").Trim();
        text = text.Replace("\r", " ").Replace("\n", " ").Replace("  ", " ").Trim();
        text = text.Trim('"', '“', '”', '\'', '‘', '’');
        return NexusText.Truncate(text, maxChars);
    }

    static List<ChatMessageContent> RecentTurns(IEnumerable<ChatMessageContent> history, int max)
    {
        var turns = new List<ChatMessageContent>();
        foreach (ChatMessageContent message in history.Reverse())
        {
            if (turns.Count >= max) break;
            if (message.Role != AuthorRole.User && message.Role != AuthorRole.Assistant) continue;
            if (CleanTurn(message).Length == 0) continue;
            turns.Add(message);
        }
        turns.Reverse();
        return turns;
    }

    static string CleanTurn(ChatMessageContent message)
    {
        string raw = message.Content ?? "";
        if (raw.Length == 0) return "";
        if (message.Role == AuthorRole.Assistant && NexusText.IsInnerMemory(raw)) return "";
        if (NexusText.ContainsInjection(raw)) return "";
        string text = NexusText.StripMeta(raw);
        text = NexusText.StripInjection(text);
        if (text.StartsWith("[记忆中枢·", StringComparison.Ordinal)
            || text.StartsWith("[记忆存档(", StringComparison.Ordinal)
            || text.StartsWith("[工具文档(", StringComparison.Ordinal))
            return "";
        return NexusText.OneLine(text, 160);
    }
}
