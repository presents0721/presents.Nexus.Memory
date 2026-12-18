using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Nexus.Memory;

/// <summary>
/// AI 判断「这一段有没有值得写进私人日志的感触」。
/// 不靠本地情绪词典硬判：喜悦、幸福、兴奋、安心、失落、失望、委屈、烦、累，都交给模型看上下文。
/// </summary>
public sealed partial class NexusEngine
{
    public async Task<bool> MaybeJudgeJournalAsync(ChatBot chatBot, CancellationToken cancellationToken = default)
    {
        if (readOnly || !config.EnableJournal || !config.JournalAiJudge) return false;
        if (cancellationToken.IsCancellationRequested) return false;
        ResetDaily();
        NexusState state = store.State;
        int limit = Math.Clamp(config.JournalDailyLimit, 1, 10);
        if (state.JournalCountToday >= limit) return false;
        if (state.PendingJournalAt != default) return false;
        if (state.LastUserMessageAt == default) return false;
        if (state.JournalJudgeLastTurnAt >= state.LastUserMessageAt) return false;

        DateTime now = DateTime.Now;
        int minInterval = Math.Clamp(config.JournalAiJudgeMinIntervalMinutes, 1, 180);
        bool intervalReady = state.JournalJudgeLastAt == default
            || now - state.JournalJudgeLastAt >= TimeSpan.FromMinutes(minInterval);
        if (!intervalReady) return false;

        int idle = Math.Clamp(config.JournalAiJudgeIdleMinutes, 1, 180);
        bool idleReady = now - state.LastUserMessageAt >= TimeSpan.FromMinutes(idle);
        int minNew = Math.Clamp(config.JournalAiJudgeMinNewMessages, 0, 50);
        int newUsers = Math.Max(0, state.JournalUserMessagesToday - state.JournalJudgeUserCount);
        bool volumeReady = minNew > 0 && newUsers >= minNew;
        // 不要求一定要安静 6 分钟：一直聊的话，累计够几条新消息也会判断一次。
        if (!idleReady && !volumeReady) return false;

        List<ChatMessageContent> turns = RecentTurns(
            chatBot.ChatHistory, Math.Clamp(config.JournalAiJudgeMaxTurns, 4, 30));
        if (turns.Count == 0) return false;
        ILanguageModel? model = resolveModel();
        if (model == null) return false;

        // 这一段已经判断过；即使失败也不在同一个片段上反复烧模型，等新消息再说。
        state.JournalJudgeLastTurnAt = state.LastUserMessageAt;
        state.JournalJudgeLastAt = now;
        state.JournalJudgeUserCount = state.JournalUserMessagesToday;
        string? response;
        try
        {
            response = await CallModelAsync(model, BuildJournalJudgePrompt(turns),
                "感触判断", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            LastError = e.Message;
            return false;
        }
        if (string.IsNullOrWhiteSpace(response)) return false;
        if (!TryParseJournalJudge(response, out bool worthy, out string mood, out string hint, out string reason))
            return false;
        if (!worthy || hint.Length == 0) return false;

        state.PendingJournalAt = DateTime.Now;
        state.PendingJournalMood = mood.Length > 0 ? mood : "平常";
        state.PendingJournalHint = NexusText.Truncate(NexusText.OneLine(hint, 80), 80);
        state.PendingJournalSource = "ai";
        store.SaveState();
        AddEvent("journal-judge", "AI 觉得这一段值得写：" + NexusText.OneLine(reason, 60), state.PendingJournalHint);
        return true;
    }

    string BuildJournalJudgePrompt(IReadOnlyList<ChatMessageContent> turns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("我在回看刚才这段对话，想判断有没有值得写进私人日志的感触。");
        sb.AppendLine("不是每句话都值得写；只有真的让我心里动了一下的才写。");
        sb.AppendLine("可能是喜悦、幸福、兴奋、安心，也可能是失落、失望、委屈、烦、累，或者一种说不清的酸涩。");
        sb.AppendLine("不写密码、证件、隐私；不把没发生的事写成发生。");
        sb.AppendLine();
        foreach (ChatMessageContent message in turns)
        {
            string text = CleanTurn(message);
            if (text.Length == 0) continue;
            sb.AppendLine((message.Role == AuthorRole.User ? "他：" : "我：") + text);
        }
        sb.AppendLine();
        sb.AppendLine("如果值得写：mood 给一个情绪词；hint 给一个具体片段（30 字以内）；reason 一句话说明为什么。");
        sb.AppendLine("如果不值得：worthy=false，别的可以留空。");
        sb.AppendLine("只输出 JSON：{\"worthy\":true,\"mood\":\"...\",\"hint\":\"...\",\"reason\":\"...\"}");
        return sb.ToString();
    }

    static bool TryParseJournalJudge(string raw, out bool worthy, out string mood,
        out string hint, out string reason)
    {
        worthy = false;
        mood = "";
        hint = "";
        reason = "";
        string text = (raw ?? "").Trim();
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text[start..(end + 1)]);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("worthy", out JsonElement w))
            {
                if (w.ValueKind == JsonValueKind.True) worthy = true;
                else if (w.ValueKind == JsonValueKind.False) worthy = false;
                else if (w.ValueKind == JsonValueKind.String)
                    worthy = string.Equals(w.GetString(), "true", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(w.GetString(), "是", StringComparison.Ordinal);
            }
            if (root.TryGetProperty("mood", out JsonElement m) && m.ValueKind == JsonValueKind.String)
                mood = (m.GetString() ?? "").Trim();
            if (root.TryGetProperty("hint", out JsonElement h) && h.ValueKind == JsonValueKind.String)
                hint = (h.GetString() ?? "").Trim();
            if (root.TryGetProperty("reason", out JsonElement r) && r.ValueKind == JsonValueKind.String)
                reason = (r.GetString() ?? "").Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
