using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Alife.Foundation;
using Alife.Framework;
using Alife.Function.FunctionCaller;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Nexus.Memory;

/// <summary>
/// 记忆中枢：六层记忆穹顶（L0 原声 / L1 萃取 / L2 织卷 / L3 沉淀 / L4 铭刻 / L5 心核），
/// 本地词频 + 关系星图回溯，自发联想与浮现调度，低频模型萃取，完整可视化面板。
/// </summary>
[Module("记忆中枢",
    "六层记忆穹顶：原声封存、低频萃取、本地织卷、矿脉事实、关系星图、回溯与浮现调度。省 token，不丢旧事。",
    defaultCategory: "Nexus",
    editorUI: typeof(MemoryNexusUI),
    launchOrder: -10000)]
public class MemoryNexusService(
    XmlFunctionCaller functionCaller,
    Interactor<MemoryNexusService> interactor,
    ILogger<MemoryNexusService> logger,
    ModuleSystem moduleSystem,
    ILanguageModel? languageModel = null) :
    ChatBehaviour,
    IConfigurable<MemoryNexusConfig>
{
    public MemoryNexusConfig Configuration { get; set; } = new();
    public NexusEngine? Engine { get; private set; }
    public string StorageRoot { get; private set; } = "";

    ILanguageModel? compressModel;
    string promptSnapshot = "";
    DateTime lastPromptWrite = DateTime.MinValue;
    DateTime lastHistorySave = DateTime.MinValue;
    DateTime lastPendingRefresh = DateTime.MinValue;
    DateTime lastInboxCheck = DateTime.MinValue;
    DateTime lastContextWarning = DateTime.MinValue;
    int lastHistoryCount = -1;
    int innerEchoCount;
    readonly object backgroundGate = new();
    readonly HashSet<Task> backgroundTasks = new();
    CancellationTokenSource? engineCts;

    // ─────────────────────────────────────────────────────────────
    // 生命周期
    // ─────────────────────────────────────────────────────────────

    protected override Task OnAwake()
    {
        try
        {
            StorageRoot = Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey);
            engineCts?.Dispose();
            engineCts = CancellationTokenSource.CreateLinkedTokenSource(DestroyCancellationToken);
            Engine = new NexusEngine(StorageRoot, Character.Name, Configuration, logger,
                () => compressModel ?? languageModel ?? ChatBot.LanguageModel,
                () => functionCaller.IsIdle);

            XmlHandler handler = new(this)
            {
                Description = "六层记忆穹顶：回溯旧事、翻阅全文、铭刻记忆、按潮汐翻旧账、人物画像、关系星图",
                Explanation =
                    "记忆中枢把更早的对话收进六层穹顶：原声、萃取、织卷、沉淀、铭刻、心核。" +
                    "需要确认往事时先用 memory_search 回溯书签；需要细节用 memory_open 翻阅全文；" +
                    "确定有长期价值的信息用 memory_remember 铭刻；普通事件用 3~4，只有确认过的人格锚点、长期原则与关系定义才用 level=5 心核。" +
                    "查不到就直说没查到，不要编造。" +
                    "函数标签的参数值必须用双引号包住；不要把标签包进 <tool_call> 或代码块，否则会被当成未知函数。" +
                    "刷到帖子 / 视频 / 文章被触动时，可以用 memory_journal 写一小段自己的感触日志。"
            };
            functionCaller.RegisterHandler(handler, DocumentMode.Implicit, DestroyCancellationToken);

            ChatBot.ChatSend += OnChatSend;
            ChatBot.ChatHistoryAdd += OnChatHistoryAdd;
            ChatBot.ChatFinishedAsync += OnChatFinishedAsync;
            ChatBot.ChatHistoryRewritten += OnChatHistoryRewritten;
            MemoryLifeBridge.Register(Character?.Name ?? "default", this);
            logger.LogInformation("记忆中枢：模块已唤醒，目录 {Root}", StorageRoot);
        }
        catch (Exception e)
        {
            logger.LogError(e, "记忆中枢：OnAwake 失败");
        }
        return Task.CompletedTask;
    }

    protected override async Task OnStart()
    {
        try
        {
            if (Engine == null) return;
            Engine.SetConfiguration(Configuration);
            Engine.Initialize();
            if (!Engine.Initialized)
            {
                logger.LogWarning("记忆中枢：初始化未完成，跳过历史装载与写入");
                return;
            }
            compressModel = await ResolveCompressModelAsync().ConfigureAwait(false);
            WarnOfficialMemoryConflict();

            List<NexusHistoryMessage> history = Engine.GetHistoryMessages();
            if (history.Count > 0 || Engine.HadPersistedHistory)
            {
                await ChatBot.EditChatHistoryAsync(thread =>
                {
                    for (int i = thread.ChatHistory.Count - 1; i >= 0; i--)
                    {
                        if (thread.ChatHistory[i].Role != AuthorRole.System)
                            thread.ChatHistory.RemoveAt(i);
                    }
                    foreach (NexusHistoryMessage message in history)
                    {
                        if (string.IsNullOrWhiteSpace(message.Content)) continue;
                        var role = new AuthorRole(string.IsNullOrWhiteSpace(message.Role) ? "assistant" : message.Role);
                        var chatMessage = new ChatMessageContent(role, NexusText.StripInjection(message.Content));
                        thread.ChatHistory.Add(chatMessage);
                        Engine.RegisterMessageTime(chatMessage, message.Ts);
                    }
                    return Task.CompletedTask;
                }, "记忆中枢：装载历史").ConfigureAwait(false);
                logger.LogInformation("记忆中枢：已装载 {Count} 条历史消息", history.Count);
            }

            UpdatePrompt(force: true);
            Engine.RememberGroupNamesFromHistory(ChatBot.ChatHistory.Select(m => m.Content));
            lastHistoryCount = ChatBot.ChatHistory.Count;
            Engine.ScanExternalNotes(ChatBot.ChatHistory);
        }
        catch (Exception e)
        {
            logger.LogError(e, "记忆中枢：OnStart 失败");
        }
    }

    protected override Task OnUpdate()
    {
        try
        {
            int frames = (int)(5 / Math.Max(0.05, UpdateContext.ExpectedDeltaTime));
            if (UpdateContext.FrameCount % Math.Max(1, frames) != 0)
                return Task.CompletedTask;

            Engine?.ResetDaily();
            if (Engine != null)
            {
                Engine.SetConfiguration(Configuration);
                int count = ChatBot.ChatHistory.Count(x => x.Role != AuthorRole.System);
                if (count != lastHistoryCount)
                {
                    lastHistoryCount = count;
                    Engine.SetPendingFromHistory(count);
                    // 外部插件（如 B站）有时直接往历史里插学习笔记，不走 ChatHistoryAdd
                    Engine.ScanExternalNotes(ChatBot.ChatHistory);
                    // 不再在每条消息变化时同步全量写 history.json：对话一多这会序列化整段聊天并同步落盘，
                    // 直接堵死聊天/UI 线程。交给下面的 30 秒防抖写 + OnDestroy 最终写兜底。
                }
                if ((DateTime.Now - lastPendingRefresh).TotalSeconds >= 5)
                {
                    lastPendingRefresh = DateTime.Now;
                    UpdatePrompt(force: false);
                }
                // history.json 全量序列化很重：从每 5 秒拉长到 30 秒，且放到后台线程写，
                // 避免对话越长越卡（手机 ANR）。UI 线程只取一份快照，序列化/落盘都在后台。
                if (Configuration.PersistHistory && (DateTime.Now - lastHistorySave).TotalSeconds >= 30)
                {
                    lastHistorySave = DateTime.Now;
                    var historySnapshot = ChatBot.ChatHistory.ToList();
                    var engineRef = Engine;
                    if (engineRef != null)
                        Track(Task.Run(() => { try { engineRef.SaveHistory(historySnapshot); } catch { } }));
                }
                CheckContextWarning();
                CancellationToken token = engineCts?.Token ?? DestroyCancellationToken;
                Track(Engine.MaybePurifyAsync(ChatBot, token));
                Track(Engine.MaybePrescienceAsync(ChatBot, token));
                Track(Engine.MaintenanceAsync(ChatBot, token));
                Engine.Heartbeat(BackgroundTaskCount);
                Engine.TryProcessSyncOutbox();
                // 一键同步：inbox 收到对端 pack 后自动导入（无包时立即返回，幂等+事务保护由插件内部负责）
                if ((DateTime.Now - lastInboxCheck).TotalSeconds >= 10)
                {
                    lastInboxCheck = DateTime.Now;
                    try { Engine.TryProcessSyncInbox(); } catch { }
                }
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：OnUpdate 失败");
        }
        return Task.CompletedTask;
    }

    protected override Task OnDestroy()
    {
        bool closed = false;
        try
        {
            ChatBot.ChatSend -= OnChatSend;
            ChatBot.ChatHistoryAdd -= OnChatHistoryAdd;
            ChatBot.ChatFinishedAsync -= OnChatFinishedAsync;
            ChatBot.ChatHistoryRewritten -= OnChatHistoryRewritten;
            MemoryLifeBridge.Unregister(Character?.Name ?? "default", this);

            try { engineCts?.Cancel(); } catch { }
            bool backgroundStopped = WaitBackgroundTasks(TimeSpan.FromSeconds(5));
            if (Engine != null && Engine.Initialized)
            {
                try { Engine.CaptureLocalHandoff(ChatBot.ChatHistory); } catch { }
                bool historyOk = false;
                try { historyOk = Engine.SaveHistory(ChatBot.ChatHistory); } catch { }
                NexusFlushResult flush = Engine.Flush();
                if (!historyOk)
                {
                    flush.Ok = false;
                    flush.Errors.Add("history.json 保存失败");
                }
                if (!backgroundStopped)
                {
                    flush.Ok = false;
                    flush.Warnings.Add("后台任务未在 5 秒内结束");
                }
                Engine.CloseSyncSession(flush);
                closed = true;
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：OnDestroy 失败");
        }
        finally
        {
            if (!closed && Engine?.Initialized == true)
            {
                try { Engine.CloseSyncSession(null); } catch { }
            }
            engineCts?.Dispose();
            engineCts = null;
        }
        return Task.CompletedTask;
    }

    void Track(Task task)
    {
        if (task == null) return;
        lock (backgroundGate) backgroundTasks.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (backgroundGate) backgroundTasks.Remove(t);
        }, TaskScheduler.Default);
    }

    int BackgroundTaskCount
    {
        get { lock (backgroundGate) return backgroundTasks.Count; }
    }

    bool WaitBackgroundTasks(TimeSpan timeout)
    {
        Task[] pending;
        lock (backgroundGate) pending = backgroundTasks.ToArray();
        if (pending.Length == 0) return true;
        Task all = Task.WhenAll(pending);
        Task finished = Task.WhenAny(all, Task.Delay(timeout)).GetAwaiter().GetResult();
        return ReferenceEquals(finished, all);
    }

    void CheckContextWarning()
    {
        if (Configuration.ContextWarningTokens <= 0) return;
        if (DateTime.Now - lastContextWarning < TimeSpan.FromMinutes(10)) return;
        double tokens = 0;
        foreach (ChatMessageContent content in ChatBot.ChatHistory)
        {
            if (content.Role == AuthorRole.System) continue;
            tokens += NexusText.EstimateTokens(content.Content);
        }
        if (tokens < Configuration.ContextWarningTokens) return;
        lastContextWarning = DateTime.Now;
        string message = $"上下文估算已达 {tokens:0} tokens（警告线 {Configuration.ContextWarningTokens}）。建议压缩一次或检查 L5 核心记忆是否过大。";
        logger.LogWarning("记忆中枢：{Message}", message);
        Engine?.NoteWarning(message);
    }

    void WarnOfficialMemoryConflict()
    {
        try
        {
            string indexPath = Path.Combine(StorageRoot, "index.json");
            if (!File.Exists(indexPath)) return;
            string json = File.ReadAllText(indexPath);
            if (json.Contains("Alife.Function.Memory.MemoryService", StringComparison.Ordinal))
                logger.LogWarning("记忆中枢：检测到官方「持久记忆」仍在角色模块列表中。两个插件同时接管历史会造成双重压缩，建议在角色模块里禁用 Alife.Function.Memory.MemoryService。");
            if (json.Contains("Azuma.ContextDedup.ContextDedupModule", StringComparison.Ordinal))
                logger.LogWarning("记忆中枢：检测到 Azuma.ContextDedup 仍启用。内置「澄潮去芜」已接管上下文净化，建议关闭 Azuma.ContextDedup 或只保留一边，避免重复改历史。");
        }
        catch { }
    }

    async Task<ILanguageModel?> ResolveCompressModelAsync()
    {
        string className = Configuration.CompressModelClassName;
        if (string.IsNullOrWhiteSpace(className)) return languageModel;
        Type? type = moduleSystem.GetAllModules()
            .FirstOrDefault(t => t.Name == className || t.FullName == className);
        if (type == null) return languageModel;
        try
        {
            object instance = await ChatActivity.Container.RequireInstance(type, true).ConfigureAwait(false);
            return instance as ILanguageModel ?? languageModel;
        }
        catch
        {
            return languageModel;
        }
    }

    // ─────────────────────────────────────────────────────────────
    // 事件
    // ─────────────────────────────────────────────────────────────

    string OnChatSend(string message)
    {
        try
        {
            if (Engine == null || !Configuration.Enable) return message;
            // 主动轮（别的插件或本层将来的自发行为）不是用户搭话：不往里追加任何记忆块，
            // 否则会把「她自己发起的一轮」污染成用户线索。
            if (IsNonUserTurn(message)) return message;
            NexusChannelInfo channel = Engine.NoteChannel(message);
            if (Configuration.EnableModelPrescience && !channel.IsGroup)
                Engine.NotePrescienceMessage(message);
            string? scope = Engine.ChannelSeparation ? channel.Scope : null;
            if (Configuration.EnableWeakWorld)
                Engine.UpdateWorldState(ChatBot.ChatHistory, scope);
            var extra = new List<string>();
            bool asMemory = Configuration.RecallAsMemory && Configuration.NaturalInjection;
            string? recall = Engine.TryBuildAutoRecall(message, ChatBot.PokeMessageTag,
                Engine.ChannelSeparation ? channel.Scope : null);
            if (!string.IsNullOrWhiteSpace(recall))
            {
                // 自动回忆、近忆、候选旧事都写成她自己的隐藏记忆，不再追加到用户消息；
                // 候选也不再用「你得问问他」这种导演提示，记不清就让她自己问。
                if (asMemory)
                {
                    string inner = NexusEngine.ToInnerMemory(recall);
                    if (inner.Length > 0) InjectInnerMemory(inner);
                    else extra.Add(recall);
                }
                else extra.Add(recall);
            }
            else
            {
                string digest = channel.IsGroup
                    ? ""
                    : Engine.BuildRecentDigestBlock(ChatBot.ChatHistory);
                if (!string.IsNullOrWhiteSpace(digest))
                {
                    if (asMemory)
                    {
                        string inner = NexusEngine.ToInnerMemory(digest);
                        if (inner.Length > 0) InjectInnerMemory(inner);
                        else extra.Add(digest);
                    }
                    else extra.Add(digest);
                }
                else
                {
                    // 没有线索回溯，且本轮还没附近忆时，浮现频道才主动想起一条；
                    // 避免同一轮里「近忆 + 浮现」叠两份记忆。
                    bool surfaceAsMemory = Configuration.SurfaceAsMemory;
                    string? surface = Engine.TryBuildSurfaceBlock(message, ChatBot.ChatHistory,
                        Engine.ChannelSeparation ? channel.Scope : null, surfaceAsMemory);
                    if (!string.IsNullOrWhiteSpace(surface))
                    {
                        if (surfaceAsMemory) InjectInnerMemory(surface);
                        else extra.Add(surface);
                    }
                }
            }
            if (extra.Count == 0) return message;
            if (Configuration.NaturalInjection)
                return message + "\n" + string.Join("\n", extra);
            return message + "\n[记忆中枢·注入开始]\n" + string.Join("\n", extra) + "\n[记忆中枢·注入结束]";
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：自动回忆失败，已放过原消息");
            return message;
        }
    }

    /// <summary>
    /// 不是用户搭话的轮次：主动轮带固定 [主动轮]，其余模块推送带 [源(...)]。
    /// 宿主会把 [时间(...)] 放在最前面，所以先剥掉时间标签再判断。
    /// 这两类都不该被当成用户线索去匹配记忆，也不该在它们上面追加注入。
    /// </summary>
    static bool IsNonUserTurn(string message)
    {
        string text = NexusText.StripLeadingTime(message);
        // 主动轮：marker + 任意来源，或纯占位旧消息。
        if (NexusText.IsProactiveTurn(text)) return true;
        // 其它模块推送：有 [源(...)] 就不是用户搭话；用解析而不是 StartsWith。
        return NexusText.ExtractSourceModule(text).Length > 0;
    }

    /// <summary>生活层只读调用：给「今天怎么过」的模型提示词提供提炼过的记忆摘要。</summary>
    public string GetLifeScheduleBrief(int maxChars = 1100, string focus = "")
        => Engine?.BuildLifeScheduleBrief(maxChars, focus) ?? "";

    /// <summary>
    /// 自发浮现写成 Assistant 隐藏记忆：不加进 user 消息、不带指令，
    /// 宿主 EditChatHistory 会把 lastContentIndex 推到末尾，UI 不渲染，
    /// 但下一轮模型能从自己的历史里读到「我刚才忽然想起……」。
    /// </summary>
    void InjectInnerMemory(string text)
    {
        try
        {
            string tagged = NexusText.InnerMemoryPrefix + nameof(MemoryNexusService) + ")]" + text;
            ChatMessageContent item = new(AuthorRole.Assistant, tagged);
            ChatBot.EditChatHistory(thread => thread.ChatHistory.Add(item), "记忆中枢·隐藏记忆");
            logger.LogInformation("记忆中枢：隐藏记忆已写入（{Chars} 字）", text.Length);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：写隐藏记忆失败，本轮不注入");
        }
    }

    void OnChatHistoryAdd(ChatMessageContent content)
    {
        try
        {
            if (Engine == null || content == null) return;
            // 内心独白不是真实回复：不归档、不触发压缩、不写日记。
            if (content.Role == AuthorRole.Assistant
                && NexusText.IsInnerMemory(content.Content)) return;
            Engine.IngestMessage(content);
            if (content.Role == AuthorRole.Assistant
                && !(content.Content ?? "").StartsWith("[记忆中枢·", StringComparison.Ordinal))
            {
                CancellationToken token = engineCts?.Token ?? DestroyCancellationToken;
                Track(Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(1500, token).ConfigureAwait(false);
                        await Engine.CompressAsync(ChatBot, false, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { logger.LogWarning(e, "记忆中枢：后台压缩异常"); }
                }, token));
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：处理历史新增失败");
        }
    }

    /// <summary>
    /// 重新生成 / 编辑重发 / 回退删改过历史：立刻把本地 history.json 同步成最新的。
    /// 原本靠 OnUpdate 每 5 秒兜一次，但那一轮的 AI 回复已经落过盘，
    /// 尽快覆盖掉才不会在下次启动时又被读回来当作「她说过的话」。
    /// </summary>
    void OnChatHistoryRewritten()
    {
        try
        {
            if (Configuration.PersistHistory)
            {
                lastHistorySave = DateTime.Now;
                Engine?.SaveHistory(ChatBot.ChatHistory);
            }

            //外部插入的学习笔记等也要按新历史重扫一遍
            Engine?.ScanExternalNotes(ChatBot.ChatHistory);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：历史重写后同步失败");
        }
    }

    async Task OnChatFinishedAsync(ChatContext ctx)
    {
        if (!Configuration.Enable) return;
        try
        {
            string ai = ctx.AIMessage ?? "";
            if (!ai.Contains(NexusText.InnerMemoryPrefix, StringComparison.Ordinal)) return;
            string cleaned = System.Text.RegularExpressions.Regex.Replace(
                ai, @"\[内省\([^)]{1,64}\)\]", "").Trim();
            if (string.Equals(cleaned, ai, StringComparison.Ordinal)) return;
            bool changed = false;
            await ChatBot.EditChatHistoryAsync(thread =>
            {
                for (int i = thread.ChatHistory.Count - 1; i >= 0; i--)
                {
                    ChatMessageContent message = thread.ChatHistory[i];
                    if (message.Role == AuthorRole.Assistant
                        && string.Equals(message.Content, ai, StringComparison.Ordinal))
                    {
                        message.Content = cleaned;
                        changed = true;
                        break;
                    }
                }
                return Task.CompletedTask;
            }, "记忆中枢·剥离内省前缀");
            if (!changed) return;
            innerEchoCount++;
            logger.LogWarning("记忆中枢：模型复读了 [内省] 前缀，已从历史剥离（第 {Count} 次）", innerEchoCount);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "记忆中枢：剥离内省前缀失败");
        }
    }

    void UpdatePrompt(bool force)
    {
        if (Engine == null) return;
        if (Configuration.ExternalPromptOrchestration)
        {
            // 交给外部编排插件（如 Nexus.ContextStudio）渲染记忆段：先把自己那段清空，
            // 否则同一段记忆会在上下文里出现两次。
            if (promptSnapshot.Length > 0)
            {
                promptSnapshot = "";
                lastPromptWrite = DateTime.Now;
                try { interactor.Prompt(""); }
                catch (Exception e) { logger.LogWarning(e, "记忆中枢：清空提示词失败"); }
            }
            return;
        }
        string block = Engine.BuildPromptBlock();
        if (block == promptSnapshot) return;
        if (!force && DateTime.Now - lastPromptWrite < TimeSpan.FromSeconds(Math.Max(0, Configuration.PromptUpdateMinSeconds)))
            return;
        promptSnapshot = block;
        lastPromptWrite = DateTime.Now;
        try { interactor.Prompt(block); }
        catch (Exception e) { logger.LogWarning(e, "记忆中枢：写入提示词失败"); }
    }

    // ─────────────────────────────────────────────────────────────
    // AI 工具（Implicit 文档：平时只注入一行，调用时才展开）
    // ─────────────────────────────────────────────────────────────

    [XmlFunction(FunctionMode.OneShot, "memory_search", parallel: true)]
    [Description("回溯六层记忆穹顶，返回带 id 的旧事书签；已被取代或待核的旧值也会返回，并标注状态。我想确认往事、查来龙去脉时，会先想到它。结果会在下一轮回到我这里。")]
    public async Task<string> MemorySearch(
        [Description("关键词，可写人名/事件/时间/技术名")] string query,
        [Description("最多返回几条，默认 4，最大 8")] int? top_k = null)
    {
        try
        {
            if (Engine == null) return ToolResult("记忆中枢尚未就绪。");
            if (string.IsNullOrWhiteSpace(query)) return ToolResult("我还没拿到检索关键词。");
            int limit = Math.Clamp(top_k ?? 4, 1, 8);
            string? scope = Engine.ChannelSeparation ? Engine.CurrentScope : null;
            IndexSearchResult result = await Engine.SearchAsync(query, limit, 0.08, 0,
                DestroyCancellationToken, scope, includeArchived: true).ConfigureAwait(false);
            // 群聊里只查当前群池会漏掉主池的旧事：显式检索时再补一次全池，
            // 结果前加一句提醒；自动回忆仍然守池，避免把私事带进群里。
            bool crossPool = false;
            if (!string.IsNullOrEmpty(scope) && NexusChannel.IsGroupScope(scope))
            {
                IndexSearchResult wide = await Engine.SearchAsync(query, limit, 0.08, 0,
                    DestroyCancellationToken, null, includeArchived: true).ConfigureAwait(false);
                var seen = new HashSet<string>(result.Selected.Select(h => h.RecordId),
                    StringComparer.OrdinalIgnoreCase);
                var merged = new List<IndexHit>(result.Selected);
                foreach (IndexHit hit in wide.Selected)
                {
                    if (seen.Add(hit.RecordId)) merged.Add(hit);
                }
                crossPool = merged.Count > result.Selected.Count;
                result.Selected = merged.OrderByDescending(h => h.Score).Take(limit).ToList();
            }
            Engine.TouchSelection(result);
            string block = Engine.BuildEvidenceBlock(result.Selected, 1400, auto: false, out _, out _);
            if (crossPool && !string.IsNullOrWhiteSpace(block))
                block = "〔跨池检索：除了当前群池，我也翻了主池的旧事；群里的我会把私事留在心里。〕\n" + block;
            string gap = NexusEvidenceGap.Assess(query, result.Selected);
            if (gap.Length > 0)
                block = block.Length > 0 ? gap + "\n" + block : gap;
            if (string.IsNullOrWhiteSpace(block))
                return ToolResult("我没翻到相关记忆。我不想凭空补一个，下次可以换个关键词，或用 memory_timeline 按时间翻。");
            return ToolResult(block);
        }
        catch (Exception e)
        {
            return ToolResult("检索失败：" + e.Message);
        }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_open", parallel: true)]
    [Description("翻阅一条记忆或原声轮次的完整内容；事实会带来源等级、确认时间和取代关系。参数是 memory_search 返回的 id（M-/C-/F-/T- 开头）。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryOpen([Description("记录 id")] string id)
    {
        try { return Task.FromResult(ToolResult(Engine?.Open(id) ?? "记忆中枢尚未就绪。")); }
        catch (Exception e) { return Task.FromResult(ToolResult("打开失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.Content, "memory_remember")]
    [Description("铭刻一条长期记忆。level=3 沉淀，4 铭刻卡，5 心核；我只把确认过的人格锚点、长期原则和关系定义放进 5，普通事件和偏好我不会用 5。心核每轮都跟着我，我会写得很精简。敏感内容我可以设 visibility=secret/never_say。")]
    public void MemoryRemember(
        XmlExecutorContext ctx,
        [Description("标题，简短明确")] string title,
        [Description("正文内容")] [XmlContent] string content,
        [Description("层级 1-5，默认 3")] int? level = 3,
        [Description("标签，逗号分隔")] string tags = "",
        [Description("可见性：normal 默认 / secret 只显式可读 / never_say 自动与工具都不返回")] string visibility = "",
        [Description("谁知道：逗号分隔的池，如 main / group:123 / shared；留空=按当前池")] string known_by = "")
    {
        try
        {
            if (ctx.CallMode != CallMode.Closing) return;
            if (Engine == null) { interactor.Poke("记忆中枢尚未就绪。"); return; }
            string body = string.IsNullOrWhiteSpace(ctx.FullContent) ? content : ctx.FullContent;
            string scope = Engine.ChannelSeparation ? Engine.CurrentScope : NexusChannel.MainScope;
            string message = Engine.Remember(title, level ?? 3, tags, body, scope,
                visibility: visibility, knownBy: SplitKnownBy(known_by));
            interactor.Poke(message);
            UpdatePrompt(force: true);
        }
        catch (Exception e)
        {
            interactor.Poke("写入记忆失败：" + e.Message);
        }
    }

    static IEnumerable<string>? SplitKnownBy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Split(new[] { ',', '，', ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();
    }

    [XmlFunction(FunctionMode.Content, "memory_journal")]
    [Description("写一小段感触日志到本地 txt。刷到帖子、视频、文章，或被对话触动时，我会想用它；日志不进记忆库，也不进上下文。")]
    public void MemoryJournal(
        XmlExecutorContext ctx,
        [Description("当时的情绪，如 开心 / 难过 / 被戳中")] string mood,
        [Description("日志正文")] [XmlContent] string content)
    {
        try
        {
            if (ctx.CallMode != CallMode.Closing) return;
            if (Engine == null) { interactor.Poke("记忆中枢尚未就绪。"); return; }
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
            {
                interactor.Poke("群聊里不写主池日志。");
                return;
            }
            string body = string.IsNullOrWhiteSpace(ctx.FullContent) ? content : ctx.FullContent;
            string message = Engine.WriteJournalNow(mood, body);
            interactor.Poke(message);
        }
        catch (Exception e)
        {
            interactor.Poke("写日志失败：" + e.Message);
        }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_refute")]
    [Description("纠正一条记错的记忆或矿脉：保留原文，标记为已纠错，并记录正确说法。显式搜索仍可查到。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryRefute(
        [Description("记录或矿脉 id")] string id,
        [Description("正确的说法，简短说明哪里记错了")] string correction)
    {
        try
        {
            if (Engine == null) return Task.FromResult(ToolResult("记忆中枢尚未就绪。"));
            string result = Engine.Refute(id, correction);
            UpdatePrompt(force: true);
            return Task.FromResult(ToolResult(result));
        }
        catch (Exception e)
        {
            return Task.FromResult(ToolResult("纠错失败：" + e.Message));
        }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_forget")]
    [Description("抹去一条记忆或矿脉事实。L4/L5 需要 confirm=true 才能抹去。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryForget(
        [Description("记录 id")] string id,
        [Description("删除 L4/L5 时必须显式传 true")] bool confirm = false)
    {
        try
        {
            if (Engine == null) return Task.FromResult(ToolResult("记忆中枢尚未就绪。"));
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
            {
                string targetScope = Engine.ScopeOf(id);
                if (!string.IsNullOrEmpty(targetScope) && !NexusChannel.IsGroupScope(targetScope))
                    return Task.FromResult(ToolResult("群聊里不能抹掉主池记忆；要删请回桌面或私聊操作。"));
            }
            bool ok = Engine.Forget(id, confirm);
            if (!ok) return Task.FromResult(ToolResult("没有抹去：目标不存在，或 L4/L5 未确认。"));
            UpdatePrompt(force: true);
            return Task.FromResult(ToolResult($"已抹去 {id}。"));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("抹去失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_level")]
    [Description("按主人明确要求把一条记忆升或降到指定层级（1~5）。升到 L4/L5 需要 confirm=true。层级只是颗粒度，不改原文。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryLevel(
        [Description("记录 id")] string id,
        [Description("目标层级 1~5：1 萃取 / 2 织卷 / 3 沉淀 / 4 铭刻 / 5 心核")] int level,
        [Description("升到 L4/L5 时必须显式传 true")] bool confirm = false)
    {
        try
        {
            if (Engine == null) return Task.FromResult(ToolResult("记忆中枢尚未就绪。"));
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
            {
                string targetScope = Engine.ScopeOf(id);
                if (!string.IsNullOrEmpty(targetScope) && !NexusChannel.IsGroupScope(targetScope))
                    return Task.FromResult(ToolResult("群聊里不能改主池记忆的层级；要改请回桌面或私聊操作。"));
            }
            string result = Engine.ChangeLevel(id, level, confirm);
            UpdatePrompt(force: true);
            return Task.FromResult(ToolResult(result));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("层级调整失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_timeline", parallel: true)]
    [Description("按时间范围翻记忆潮汐。from/to 支持 今天/昨天/上周/本月/2026-10-01 等。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryTimeline(
        [Description("起始时间，留空=30天前")] string from = "",
        [Description("结束时间，留空=现在")] string to = "",
        [Description("最多几条，默认 10")] int? limit = 10)
    {
        try
        {
            string? scope = Engine == null || !Engine.ChannelSeparation ? null : Engine.CurrentScope;
            return Task.FromResult(ToolResult(Engine?.Timeline(from, to, limit ?? 10, scope) ?? "记忆中枢尚未就绪。"));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("时间线查询失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_profile", parallel: true)]
    [Description("查看某个人物的长期画像：矿脉事实、关系、相关记忆。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryProfile(
        [Description("人物名或称呼")] string who,
        [Description("最多几条，默认 20")] int? limit = 20)
    {
        try
        {
            string? scope = Engine == null || !Engine.ChannelSeparation ? null : Engine.CurrentScope;
            return Task.FromResult(ToolResult(Engine?.Profile(who, limit ?? 20, scope) ?? "记忆中枢尚未就绪。"));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("画像查询失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_link", parallel: true)]
    [Description("查看某个星体常和什么人/事/物连在一起，顺关系星图打捞旧事。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryLink([Description("实体名")] string query)
    {
        try
        {
            if (Engine == null) return Task.FromResult(ToolResult("记忆中枢尚未就绪。"));
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
                return Task.FromResult(ToolResult("群聊里不展开主池关系网；要查关系请回桌面或私聊。"));
            return Task.FromResult(ToolResult(Engine.Link(query)));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("关系查询失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_stats", parallel: true)]
    [Description("查看记忆穹顶的容量、分层、萃取与回溯状态。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryStats()
    {
        try { return Task.FromResult(ToolResult(Engine?.StatsText() ?? "记忆中枢尚未就绪。")); }
        catch (Exception e) { return Task.FromResult(ToolResult("状态查询失败：" + e.Message)); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_directory", parallel: true)]
    [Description("按时间列出最近的原声轮次目录（T- id + 首句），适合长会话先找位置，再用 memory_open 展开。调用后结果会在下一轮回到对话里。")]
    public Task<string> MemoryDirectory([Description("最多几轮，默认 12")] int? turns = null)
    {
        try
        {
            string? scope = Engine == null || !Engine.ChannelSeparation ? null : Engine.CurrentScope;
            return Task.FromResult(ToolResult(
                Engine?.BuildSessionDirectory(turns ?? 12, scope) ?? "记忆中枢尚未就绪。"));
        }
        catch (Exception e) { return Task.FromResult(ToolResult("目录生成失败：" + e.Message)); }
    }

    /// <summary>
    /// XmlFunctionCaller 的 Invoker 会丢弃方法返回值，OneShot 工具必须把结果回灌成新一轮对话。
    /// 公开版统一走官方 Interactor.Poke（不依赖定制框架的 Observe）：Poke 会让宿主立刻起一轮，
    /// 结果以 [系统推送消息][源(MemoryNexusService)] 回来；
    /// Memory 自己的 IngestMessage 会丢弃带 [源(...)] 的用户位消息，不会污染记忆。
    /// </summary>
    string ToolResult(string text)
    {
        try { interactor.Poke(text); }
        catch (Exception e) { logger.LogWarning(e, "记忆中枢：工具结果回注失败"); }
        return text;
    }

    // ─────────────────────────────────────────────────────────────
    // UI 接口
    // ─────────────────────────────────────────────────────────────

    public NexusUiSnapshot GetUiSnapshot()
    {
        try
        {
            NexusUiSnapshot snapshot = Engine?.GetSnapshot() ?? new NexusUiSnapshot { StatusLine = "引擎未就绪" };
            snapshot.Correction = GetCorrectionBrief();
            return snapshot;
        }
        catch (Exception e)
        {
            return new NexusUiSnapshot { StatusLine = "快照失败：" + e.Message, LastError = e.Message };
        }
    }

    public async Task<SearchTrace> UiSearchAsync(string query, int topK, double minScore,
        CancellationToken cancellationToken)
    {
        if (Engine == null) return new SearchTrace { Query = query, FinalBlock = "引擎未就绪" };
        return await Engine.RunSearchTraceAsync(query, topK, minScore, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> UiCompressNowAsync()
    {
        if (Engine == null) return "引擎未就绪";
        await Engine.CompressAsync(ChatBot, manual: true).ConfigureAwait(false);
        UpdatePrompt(force: true);
        return string.IsNullOrWhiteSpace(Engine.LastCompressionMessage) ? "没有可萃取的早期对话。" : Engine.LastCompressionMessage;
    }

    public string UiFoldNow()
    {
        if (Engine == null) return "引擎未就绪";
        Engine.FoldIfNeeded();
        return string.IsNullOrWhiteSpace(Engine.LastFoldMessage) ? "当前没有达到织卷条件的记录。" : Engine.LastFoldMessage;
    }

    public string UiRebuildIndex()
    {
        if (Engine == null) return "引擎未就绪";
        Engine.RebuildGraphAndIndex();
        return "回溯索引已重织：" + Engine.StatsText();
    }

    public string UiImportOfficial()
    {
        if (Engine == null) return "引擎未就绪";
        int n = Engine.ImportOfficialMemory(recordEvent: true);
        Engine.RebuildGraphAndIndex();
        UpdatePrompt(force: true);
        return n > 0 ? $"已并入 {n} 条旧档。" : "没有发现新的旧档。";
    }

    public async Task<NexusPurifyReport> UiPreviewPurifyAsync()
    {
        if (Engine == null) return new NexusPurifyReport { Message = "引擎未就绪", DryRun = true };
        return await Engine.PreviewContextPurifyAsync(ChatBot, DestroyCancellationToken).ConfigureAwait(false);
    }

    public async Task<string> UiPurifyNowAsync()
    {
        if (Engine == null) return "引擎未就绪";
        NexusPurifyReport report = await Engine.PurifyContextAsync(ChatBot, false, DestroyCancellationToken, force: true)
            .ConfigureAwait(false);
        return report.Message;
    }

    public string UiAddPurifyRule(string original, string replacement, ContextPurifyMode mode, int keepRecent)
    {
        if (string.IsNullOrWhiteSpace(original)) return "原片段不能为空。";
        Configuration.PurifyRules ??= new List<ContextPurifyRule>();
        Configuration.PurifyRules.Add(new ContextPurifyRule
        {
            Original = original,
            Replacement = replacement ?? "",
            Mode = mode,
            KeepRecent = Math.Max(0, keepRecent)
        });
        return "已添加一条澄潮规则。";
    }

    public string UiRemovePurifyRule(int index)
    {
        if (Configuration.PurifyRules == null || index < 0 || index >= Configuration.PurifyRules.Count)
            return "规则不存在。";
        Configuration.PurifyRules.RemoveAt(index);
        return "已移除该澄潮规则。";
    }

    public string UiExportGraphML() => Engine?.ExportGraphML().Message ?? "引擎未就绪";
    public string UiExportFactsCsv() => Engine?.ExportFactsCsv().Message ?? "引擎未就绪";
    public string UiOpenStarMap(string focusId = "") => Engine?.OpenStarMap(focusId) ?? "引擎未就绪";
    public string VectorStatus => Engine == null ? "引擎未就绪" : Engine.Vectors.LastError;
    public string UiGraphNode(string name) => Engine?.Link(name) ?? "引擎未就绪";

    public NexusGraphView UiGraphView(string kind, string query, int minImportance, bool coreOnly,
        string edgeKind, bool includeIsolated)
    {
        if (Engine == null) return new NexusGraphView { Summary = "引擎未就绪" };
        return Engine.BuildGraphView(kind, query, minImportance, coreOnly, edgeKind, includeIsolated);
    }

    public NexusPeopleView UiPeople(string query, string type, int limit)
    {
        if (Engine == null) return new NexusPeopleView { Summary = "引擎未就绪" };
        return Engine.BuildPeople(query, type, limit);
    }

    public NexusPersonCard? UiPerson(string key, string scope = "") => Engine?.BuildPerson(key, scope);

    public string UiSetPersonWeight(string name, string scope, int delta)
        => Engine?.SetPersonWeight(name, scope, delta) ?? "引擎未就绪";

    public string UiResetPersonWeight(string name, string scope)
        => Engine?.ResetPersonWeight(name, scope) ?? "引擎未就绪";

    public string UiRestoreRetention(string id)
        => Engine?.RestoreRecordRetention(id) ?? "引擎未就绪";

    public string UiMutePerson(string name, string scope)
        => Engine?.MutePerson(name, scope) ?? "引擎未就绪";

    public string UiDeletePerson(string name, string scope)
        => Engine?.DeletePerson(name, scope) ?? "引擎未就绪";

    public string UiUnmutePerson(string key)
        => Engine?.UnmutePerson(key) ?? "引擎未就绪";

    public List<NexusMutedPerson> UiMutedPeople()
        => Engine?.MutedPeopleList() ?? new List<NexusMutedPerson>();

    public string UiConfirmMentionCandidate(string key)
        => Engine?.ConfirmMentionCandidate(key) ?? "引擎未就绪";

    public string UiIgnoreMentionCandidate(string key)
        => Engine?.IgnoreMentionCandidate(key) ?? "引擎未就绪";

    public string UiClearMentionCandidates()
        => Engine?.ClearMentionCandidates() ?? "引擎未就绪";

    public string UiClearPersonPortrait(string name, string scope)
        => Engine?.ClearPersonPortrait(name, scope) ?? "引擎未就绪";

    public async Task<string> UiGeneratePersonPortraitAsync(string name, string scope)
    {
        if (Engine == null) return "引擎未就绪";
        string result = await Engine.GeneratePersonPortraitAsync(name, scope, DestroyCancellationToken)
            .ConfigureAwait(false);
        UpdatePrompt(force: true);
        return result;
    }

    public async Task<string> UiPrescienceNowAsync()
    {
        if (Engine == null) return "引擎未就绪";
        string result = await Engine.RunPrescienceAsync(ChatBot, manual: true, DestroyCancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    public string UiDeletePrescienceMaterial(string id)
        => Engine?.DeletePrescienceMaterial(id) ?? "引擎未就绪";

    /// <summary>打开感触日志文件夹，方便直接看角色写了什么。</summary>
    public string UiOpenJournalFolder()
    {
        if (Engine == null) return "引擎未就绪";
        string dir = Engine.JournalDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            return "已打开日志文件夹：" + dir;
        }
        catch (Exception e)
        {
            return "打开日志文件夹失败：" + e.Message;
        }
    }

    /// <summary>直接打开本月的日志文件；没有就提示还没有。</summary>
    public string UiOpenJournalFile()
    {
        if (Engine == null) return "引擎未就绪";
        string path = Engine.JournalPath;
        try
        {
            if (!File.Exists(path)) return "本月还没有日志：" + path;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return "已打开本月日志：" + path;
        }
        catch (Exception e)
        {
            return "打开日志失败：" + e.Message;
        }
    }

    /// <summary>
    /// 纠错账本摘要：数据仍然只留在编排台，这里只统计有没有积压，供总览页显示一行。
    /// </summary>
    public NexusCorrectionBrief GetCorrectionBrief()
    {
        var brief = new NexusCorrectionBrief();
        try
        {
            string dir = Path.Combine(AlifePath.StorageFolderPath, "ContextStudio", "Corrections");
            brief.FolderPath = dir;
            brief.StudioLoaded = FindContextStudioRuntime() != null;
            string path = Path.Combine(dir, LedgerFileName(Character.Name) + ".json");
            if (!File.Exists(path)) return brief;
            brief.HasLedger = true;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Events", out JsonElement events)
                || events.ValueKind != JsonValueKind.Array)
                return brief;

            DateTime today = DateTime.Today;
            var rows = new List<NexusCorrectionRow>();
            foreach (JsonElement item in events.EnumerateArray())
            {
                brief.Total++;
                bool resolved = item.TryGetProperty("Resolved", out JsonElement res)
                    && res.ValueKind == JsonValueKind.True;
                DateTime at = item.TryGetProperty("At", out JsonElement atNode)
                    && atNode.TryGetDateTime(out DateTime parsed) ? parsed : DateTime.MinValue;
                string kind = item.TryGetProperty("Kind", out JsonElement kindNode)
                    ? (kindNode.GetString() ?? "") : "";
                if (!resolved) brief.Unresolved++;
                if (at >= today) brief.Today++;
                if (at > brief.LastAt) brief.LastAt = at;
                rows.Add(new NexusCorrectionRow
                {
                    Kind = kind,
                    KindLabel = CorrectionKindLabel(kind),
                    At = at,
                    Resolved = resolved,
                    Text = CorrectionSummary(kind, item)
                });
            }
            brief.Recent = rows.OrderByDescending(x => x.At).Take(2).ToList();
        }
        catch (Exception e)
        {
            brief.Error = e.Message;
        }
        return brief;
    }

    /// <summary>打开本地纠错账本文件夹；账本是 JSON，直接用编辑器看。</summary>
    public string UiOpenCorrectionFolder()
    {
        string dir = Path.Combine(AlifePath.StorageFolderPath, "ContextStudio", "Corrections");
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            return "已打开纠错账本：" + dir;
        }
        catch (Exception e)
        {
            return "打开纠错账本失败：" + e.Message;
        }
    }

    /// <summary>跳到编排台的「纠错记录」页；编排台没加载就说明原因。</summary>
    public string UiOpenCorrectionStudio()
    {
        object? runtime = FindContextStudioRuntime();
        if (runtime == null)
            return "记忆编排台还没加载：先激活角色，等 Nexus.ContextStudio 启动后再试。";
        try
        {
            MethodInfo? open = runtime.GetType().GetMethod("OpenWindowAsync",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (open == null) return "记忆编排台版本较旧，没有窗口入口。";
            if (open.Invoke(runtime, null) is Task task)
                _ = task.ContinueWith(t => logger.LogWarning(t.Exception, "记忆中枢：打开编排台失败"),
                    TaskContinuationOptions.OnlyOnFaulted);
            return "已打开记忆编排台，左侧「纠错记录」里能逐条处理。";
        }
        catch (Exception e)
        {
            return "打开记忆编排台失败：" + e.Message;
        }
    }

    /// <summary>编排台是可选插件，用反射找它的运行实例，不建立编译依赖。</summary>
    static object? FindContextStudioRuntime()
    {
        try
        {
            Type? type = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = assembly.GetType("Nexus.ContextStudio.ContextStudioRuntime", throwOnError: false);
                if (type != null) break;
            }
            if (type == null) return null;
            FieldInfo? field = type.GetField("current",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            return field?.GetValue(null);
        }
        catch
        {
            return null;
        }
    }

    static string CorrectionKindLabel(string kind) => kind switch
    {
        "correction" => "疑似纠正",
        "tool_error" => "工具报错",
        "incomplete" => "疑似未完成",
        "recovery" => "出错后继续",
        _ => string.IsNullOrWhiteSpace(kind) ? "记录" : kind
    };

    static string CorrectionSummary(string kind, JsonElement item)
    {
        string Pick(string name)
        {
            if (!item.TryGetProperty(name, out JsonElement node) || node.ValueKind != JsonValueKind.String)
                return "";
            return NexusText.Normalize(node.GetString() ?? "");
        }

        string user = Pick("UserText");
        string error = Pick("Error");
        string assistant = Pick("AssistantText");
        string text = kind switch
        {
            "correction" => user.Length > 0 ? user : assistant,
            "tool_error" => error.Length > 0 ? error : user,
            "incomplete" => assistant.Length > 0 ? assistant : user,
            "recovery" => error.Length > 0 ? error : user,
            _ => user.Length > 0 ? user : (error.Length > 0 ? error : assistant)
        };
        return NexusText.Truncate(text, 46);
    }

    /// <summary>与 ContextCorrectionStore 的账本命名保持一致。</summary>
    static string LedgerFileName(string owner)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char c in owner ?? "")
            sb.Append(invalid.Contains(c) ? '_' : c);
        string name = sb.ToString().Trim();
        return name.Length == 0 ? "unknown" : name;
    }

    public string UiHealthCheck() => Engine == null ? "引擎未就绪" : Engine.RunHealthCheck(save: true).Summary;
    public string UiHealthFix() => Engine?.HealthFixNow() ?? "引擎未就绪";

    public string UiConfirmFact(string id) => Engine?.ConfirmFact(id) ?? "引擎未就绪";

    public string UiAuditFacts()
    {
        if (Engine == null) return "引擎未就绪";
        Engine.AuditFacts(force: true);
        return "矿脉巡检完成：" + Engine.AuditFilePath;
    }

    /// <summary>手动跑一次清醒审计：对照原文核对事实，默认只写报告。</summary>
    public Task<string> UiDreamAuditAsync()
    {
        if (Engine == null) return Task.FromResult("引擎未就绪");
        return Engine.RunDreamAuditAsync(manual: true);
    }

    public string UiOpenRecord(string id) => Engine?.Open(id, allowNeverSay: true) ?? "引擎未就绪";

    public string UiSetRecordVisibility(string id, string visibility)
        => Engine?.SetVisibility(id, visibility) ?? "引擎未就绪";

    public string UiSetFactVisibility(string id, string visibility)
        => Engine?.SetVisibility(id, visibility) ?? "引擎未就绪";

    public string UiRemember(string title, int level, string tags, string content)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.Remember(title, level, tags, content, NexusChannel.MainScope);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiDeleteRecord(string id)
    {
        if (Engine == null) return "引擎未就绪";
        NexusRecord? record = Engine.FindRecord(id);
        string label = record == null ? id : $"L{record.Level}「{record.Title}」";
        bool ok = Engine.Forget(id, confirm: true);
        if (ok) UpdatePrompt(force: true);
        return ok ? "已抹去 " + label + "，派生矿脉一并清除。" : "没有打捞到 " + id;
    }

    public string UiPinRecord(string id, bool pinned)
    {
        if (Engine == null) return "引擎未就绪";
        lock (Engine.Store.SyncRoot)
        {
            NexusRecord? record = Engine.FindRecord(id);
            if (record == null) return "没有打捞到 " + id;
            record.Pinned = pinned;
            record.Weight = pinned ? Math.Max(1.5, record.Weight) : Math.Max(0.5, record.Weight);
        }
        Engine.Store.SaveRecords();
        Engine.MarkIndexDirty();
        UpdatePrompt(force: true);
        return pinned ? "已常驻 " + id : "已取消常驻 " + id;
    }

    public string UiPromoteConstraint(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.PromoteConstraint(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiDemoteConstraint(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.DemoteConstraint(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiDismissSuggestion(string key)
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.DismissSuggestion(key);
    }

    public string UiKeepFact(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.KeepFact(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiPromoteScope(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.PromoteScope(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiChangeLevel(string id, int level, bool confirm)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.ChangeLevel(id, level, confirm);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiEditRecord(string id, string title, string summary)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.EditRecord(id, title, summary);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiArchiveRecord(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.ArchiveRecord(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiRestoreRecord(string id)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.RestoreRecord(id);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiMergeRecords(string keepId, string mergeId)
    {
        if (Engine == null) return "引擎未就绪";
        string result = Engine.MergeRecords(keepId, mergeId);
        UpdatePrompt(force: true);
        return result;
    }

    public string UiBackupNow()
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.BackupNow();
    }

    public string UiExportBundle()
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.ExportBundle();
    }

    /// <summary>导出单文件记忆包（跨端同步用），返回可直接贴给另一端的路径。</summary>
    public string UiExportMemoryPack()
    {
        if (Engine == null) return "引擎未就绪";
        try
        {
            string path = Engine.ExportMemoryPack();
            if (path.Length == 0)
                return string.IsNullOrWhiteSpace(Engine.LastError) ? "导出失败。" : Engine.LastError;
            return "已导出记忆包：" + path;
        }
        catch (Exception e)
        {
            return "导出失败：" + e.Message;
        }
    }

    /// <summary>处理 sync/inbox 里堆积的记忆包。</summary>
    public string UiProcessSyncInbox()
    {
        if (Engine == null) return "引擎未就绪";
        try
        {
            return Engine.ProcessSyncInbox();
        }
        catch (Exception e)
        {
            return "处理收件箱失败：" + e.Message;
        }
    }

    public NexusPromptPreview? UiPromptPreview()
    {
        return Engine?.BuildPromptPreview();
    }

    public string UiPrivacyAudit()
    {
        if (Engine == null) return "引擎未就绪";
        NexusPrivacyReport report = Engine.RunPrivacyAudit();
        return $"隐私体检完成：命中 {report.Hits} 条"
               + (report.Hits > 0 && report.KindText.Length > 0 ? $"（{report.KindText}）" : "")
               + (report.Path.Length > 0 ? "，报告：" + report.Path : "（只读：未写报告）");
    }

    public string UiCloseOpenLoop(string id)
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.CloseOpenLoop(id);
    }

    public string UiDeleteOpenLoop(string id)
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.DeleteOpenLoop(id);
    }

    public string UiSupersedeRecord(string oldId, string newId, string reason)
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.SupersedeRecord(oldId, newId, reason);
    }

    public string UiAnnotateRecord(string id, string note)
    {
        if (Engine == null) return "引擎未就绪";
        return Engine.AnnotateRecord(id, note);
    }

    public string UiSetFactStatus(string id, string status)
    {
        if (Engine == null) return "引擎未就绪";
        lock (Engine.Store.SyncRoot)
        {
            NexusFact? fact = Engine.Store.Facts.FirstOrDefault(x => x.Id == id);
            if (fact == null) return "矿脉里没有 " + id;
            fact.Status = status;
            fact.UpdatedAt = DateTime.Now;
        }
        Engine.Store.SaveFacts();
        Engine.MarkIndexDirty();
        return $"矿脉 {id} 状态改为 {status}";
    }

    public string UiDeleteFact(string id)
    {
        if (Engine == null) return "引擎未就绪";
        int n = Engine.PurgeFacts(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));
        return n > 0 ? $"已抹去矿脉 {id}，并记为静音，后续抽取不会再生成。" : "矿脉里没有 " + id;
    }

    public string UiPurgeFacts(string status, string category, string query, string scope = "")
    {
        if (Engine == null) return "引擎未就绪";
        string q = (query ?? "").Trim();
        int n = Engine.PurgeFacts(f =>
            (string.IsNullOrWhiteSpace(status) || string.Equals(f.Status, status, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(category) || string.Equals(f.Category, category, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(scope)
                || (scope == "main" && !NexusChannel.IsGroupScope(f.Scope))
                || (scope == "group" && NexusChannel.IsGroupScope(f.Scope)))
            && (q.Length == 0
                || f.Subject.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Attribute.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Value.Contains(q, StringComparison.OrdinalIgnoreCase)));
        return n > 0
            ? $"已抹去 {n} 条矿脉，并把它们的值记为静音，后续抽取不会再生成。"
            : "当前筛网没有可抹去的矿脉。";
    }

    public string UiClearMutedFacts()
    {
        if (Engine == null) return "引擎未就绪";
        int n = Engine.ClearMutedFacts();
        return n > 0 ? $"已解除 {n} 条静音，重新抽取时它们可能再次出现。" : "没有静音中的矿脉。";
    }

    public string UiSaveFact(string id, string subject, string attribute, string value, string category, string status)
    {
        if (Engine == null) return "引擎未就绪";
        lock (Engine.Store.SyncRoot)
        {
            NexusFact? fact = Engine.Store.Facts.FirstOrDefault(x => x.Id == id);
            if (fact == null) return "矿脉里没有 " + id;
            fact.Subject = subject ?? fact.Subject;
            fact.Attribute = attribute ?? fact.Attribute;
            fact.Value = value ?? fact.Value;
            fact.Category = category ?? fact.Category;
            fact.Status = status ?? fact.Status;
            fact.UpdatedAt = DateTime.Now;
        }
        Engine.Store.SaveFacts();
        Engine.MarkIndexDirty();
        return "已刻录矿脉 " + id;
    }

    public async Task<string> UiBuildVectorsAsync()
    {
        if (Engine == null) return "引擎未就绪";
        if (!Configuration.EnableVector || string.IsNullOrWhiteSpace(Configuration.EmbeddingEndpoint))
            return "语义回声未接通或未配置接口，无需编织。";
        try
        {
            int n = await Engine.Vectors.EnsureAsync(Engine.Store.Records, Configuration, DestroyCancellationToken)
                .ConfigureAwait(false);
            Engine.Vectors.Save();
            return n > 0 ? $"已让 {n} 条记忆发声。当前回声 {Engine.Vectors.IndexedCount} 条。" : "没有需要新发声的记录。";
        }
        catch (Exception e) { return "回声编织失败：" + e.Message; }
    }

    public string UiClearVectors()
    {
        if (Engine == null) return "引擎未就绪";
        Engine.Vectors.Clear();
        return "回声已清空。";
    }
}
