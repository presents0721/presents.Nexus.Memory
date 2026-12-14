using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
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
    DateTime lastContextWarning = DateTime.MinValue;
    int lastHistoryCount = -1;

    // ─────────────────────────────────────────────────────────────
    // 生命周期
    // ─────────────────────────────────────────────────────────────

    protected override Task OnAwake()
    {
        try
        {
            StorageRoot = Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey);
            Engine = new NexusEngine(StorageRoot, Character.Name, Configuration, logger,
                () => compressModel ?? languageModel ?? ChatBot.LanguageModel,
                () => functionCaller.IsIdle);

            XmlHandler handler = new(this)
            {
                Description = "六层记忆穹顶：回溯旧事、翻阅全文、铭刻记忆、按潮汐翻旧账、人物画像、关系星图",
                Explanation =
                    "记忆中枢把更早的对话收进六层穹顶：原声、萃取、织卷、沉淀、铭刻、心核。" +
                    "需要确认往事时先用 memory_search 回溯书签；需要细节用 memory_open 翻阅全文；" +
                    "确定有长期价值的信息用 memory_remember 铭刻。查不到就直说没查到，不要编造。" +
                    "刷到帖子 / 视频 / 文章被触动时，可以用 memory_journal 写一小段自己的感触日志。"
            };
            functionCaller.RegisterHandler(handler, DocumentMode.Implicit, DestroyCancellationToken);

            ChatBot.ChatSend += OnChatSend;
            ChatBot.ChatHistoryAdd += OnChatHistoryAdd;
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
            compressModel = await ResolveCompressModelAsync().ConfigureAwait(false);
            WarnOfficialMemoryConflict();

            List<NexusHistoryMessage> history = Engine.GetHistoryMessages();
            if (history.Count > 0)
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
                        var chatMessage = new ChatMessageContent(role, message.Content);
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
                }
                if ((DateTime.Now - lastPendingRefresh).TotalSeconds >= 5)
                {
                    lastPendingRefresh = DateTime.Now;
                    UpdatePrompt(force: false);
                }
                if (Configuration.PersistHistory && (DateTime.Now - lastHistorySave).TotalSeconds >= 5)
                {
                    lastHistorySave = DateTime.Now;
                    Engine.SaveHistory(ChatBot.ChatHistory);
                }
                CheckContextWarning();
                _ = Engine.MaybePurifyAsync(ChatBot);
                _ = Engine.MaybePrescienceAsync(ChatBot);
                _ = Engine.MaintenanceAsync(ChatBot);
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
        try
        {
            ChatBot.ChatSend -= OnChatSend;
            ChatBot.ChatHistoryAdd -= OnChatHistoryAdd;
            if (Engine != null)
            {
                try { Engine.SaveHistory(ChatBot.ChatHistory); } catch { }
                Engine.Flush();
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：OnDestroy 失败");
        }
        return Task.CompletedTask;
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
            NexusChannelInfo channel = Engine.NoteChannel(message);
            if (Configuration.EnableModelPrescience && !channel.IsGroup)
                Engine.NotePrescienceMessage(message);
            string? scope = Engine.ChannelSeparation ? channel.Scope : null;
            if (Configuration.EnableWeakWorld)
                Engine.UpdateWorldState(ChatBot.ChatHistory, scope);
            var extra = new List<string>();
            if (!channel.IsGroup)
            {
                // 近忆/开场连续性只给桌面与 QQ 私聊；群聊人多、轮次密，每轮几百 token 攒起来太贵
                string continuity = Engine.BuildContinuityBlock();
                if (!string.IsNullOrWhiteSpace(continuity)) extra.Add(continuity);
                string digest = Engine.BuildRecentDigestBlock(ChatBot.ChatHistory);
                if (!string.IsNullOrWhiteSpace(digest)) extra.Add(digest);
            }
            string? block = Engine.TryBuildAutoRecall(message, ChatBot.PokeMessageTag,
                Engine.ChannelSeparation ? channel.Scope : null);
            if (!string.IsNullOrWhiteSpace(block)) extra.Add(block);
            else if (extra.Count == 0)
            {
                // 没有线索回溯，且本轮还没附开场连续性/近忆时，浮现频道才主动想起一条；
                // 避免同一轮里「近忆 + 浮现」叠两份记忆。
                string? surface = Engine.TryBuildSurfaceBlock(message, ChatBot.ChatHistory,
                    Engine.ChannelSeparation ? channel.Scope : null);
                if (!string.IsNullOrWhiteSpace(surface)) extra.Add(surface);
            }
            if (extra.Count == 0) return message;
            return message + "\n[记忆中枢·注入开始]\n" + string.Join("\n", extra) + "\n[记忆中枢·注入结束]";
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：自动回忆失败，已放过原消息");
            return message;
        }
    }

    void OnChatHistoryAdd(ChatMessageContent content)
    {
        try
        {
            if (Engine == null) return;
            Engine.IngestMessage(content);
            if (content.Role == AuthorRole.Assistant
                && !(content.Content ?? "").StartsWith("[记忆中枢·", StringComparison.Ordinal))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(1500, DestroyCancellationToken).ConfigureAwait(false);
                        await Engine.CompressAsync(ChatBot).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { logger.LogWarning(e, "记忆中枢：后台压缩异常"); }
                });
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：处理历史新增失败");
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

    [XmlFunction(FunctionMode.OneShot, "memory_search")]
    [Description("回溯六层记忆穹顶，返回带 id 的旧事书签。确认往事、查来龙去脉时先用它。")]
    public async Task<string> MemorySearch(
        [Description("关键词，可写人名/事件/时间/技术名")] string query,
        [Description("最多返回几条，默认 4，最大 8")] int? top_k = null)
    {
        try
        {
            if (Engine == null) return "记忆中枢尚未就绪。";
            if (string.IsNullOrWhiteSpace(query)) return "请提供检索关键词。";
            int limit = Math.Clamp(top_k ?? 4, 1, 8);
            string? scope = Engine.ChannelSeparation ? Engine.CurrentScope : null;
            IndexSearchResult result = await Engine.SearchAsync(query, limit, 0.08, 0,
                DestroyCancellationToken, scope).ConfigureAwait(false);
            Engine.TouchSelection(result);
            string block = Engine.BuildEvidenceBlock(result.Selected, 1400, auto: false, out _, out _);
            if (string.IsNullOrWhiteSpace(block))
                return "没有检索到相关记忆。不要编造，可换个关键词，或用 memory_timeline 按时间翻。";
            return block;
        }
        catch (Exception e)
        {
            return "检索失败：" + e.Message;
        }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_open")]
    [Description("翻阅一条记忆或原声轮次的完整内容。参数是 memory_search 返回的 id（M-/C-/F-/T- 开头）。")]
    public Task<string> MemoryOpen([Description("记录 id")] string id)
    {
        try { return Task.FromResult(Engine?.Open(id) ?? "记忆中枢尚未就绪。"); }
        catch (Exception e) { return Task.FromResult("打开失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.Content, "memory_remember")]
    [Description("铭刻一条长期记忆。level=3 沉淀，4 铭刻卡，5 心核（常驻，务必精简）。敏感内容可设 visibility=secret/never_say。")]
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
    [Description("写一小段感触日志到本地 txt。刷到帖子/视频/文章，或对话里被触动时可以用；日志不进记忆库、不进上下文。")]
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
    [Description("纠正一条记错的记忆或矿脉：保留原文，标记为已纠错，并记录正确说法。显式搜索仍可查到。")]
    public Task<string> MemoryRefute(
        [Description("记录或矿脉 id")] string id,
        [Description("正确的说法，简短说明哪里记错了")] string correction)
    {
        try
        {
            if (Engine == null) return Task.FromResult("记忆中枢尚未就绪。");
            string result = Engine.Refute(id, correction);
            UpdatePrompt(force: true);
            return Task.FromResult(result);
        }
        catch (Exception e)
        {
            return Task.FromResult("纠错失败：" + e.Message);
        }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_forget")]
    [Description("抹去一条记忆或矿脉事实。L4/L5 需要 confirm=true 才能抹去。")]
    public Task<string> MemoryForget(
        [Description("记录 id")] string id,
        [Description("删除 L4/L5 时必须显式传 true")] bool confirm = false)
    {
        try
        {
            if (Engine == null) return Task.FromResult("记忆中枢尚未就绪。");
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
            {
                string targetScope = Engine.ScopeOf(id);
                if (!string.IsNullOrEmpty(targetScope) && !NexusChannel.IsGroupScope(targetScope))
                    return Task.FromResult("群聊里不能抹掉主池记忆；要删请回桌面或私聊操作。");
            }
            bool ok = Engine.Forget(id, confirm);
            if (!ok) return Task.FromResult("没有抹去：目标不存在，或 L4/L5 未确认。");
            UpdatePrompt(force: true);
            return Task.FromResult($"已抹去 {id}。");
        }
        catch (Exception e) { return Task.FromResult("抹去失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_level")]
    [Description("按主人明确要求把一条记忆升或降到指定层级（1~5）。升到 L4/L5 需要 confirm=true。层级只是颗粒度，不改原文。")]
    public Task<string> MemoryLevel(
        [Description("记录 id")] string id,
        [Description("目标层级 1~5：1 萃取 / 2 织卷 / 3 沉淀 / 4 铭刻 / 5 心核")] int level,
        [Description("升到 L4/L5 时必须显式传 true")] bool confirm = false)
    {
        try
        {
            if (Engine == null) return Task.FromResult("记忆中枢尚未就绪。");
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
            {
                string targetScope = Engine.ScopeOf(id);
                if (!string.IsNullOrEmpty(targetScope) && !NexusChannel.IsGroupScope(targetScope))
                    return Task.FromResult("群聊里不能改主池记忆的层级；要改请回桌面或私聊操作。");
            }
            string result = Engine.ChangeLevel(id, level, confirm);
            UpdatePrompt(force: true);
            return Task.FromResult(result);
        }
        catch (Exception e) { return Task.FromResult("层级调整失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_timeline")]
    [Description("按时间范围翻记忆潮汐。from/to 支持 今天/昨天/上周/本月/2026-10-01 等。")]
    public Task<string> MemoryTimeline(
        [Description("起始时间，留空=30天前")] string from = "",
        [Description("结束时间，留空=现在")] string to = "",
        [Description("最多几条，默认 10")] int? limit = 10)
    {
        try
        {
            string? scope = Engine == null || !Engine.ChannelSeparation ? null : Engine.CurrentScope;
            return Task.FromResult(Engine?.Timeline(from, to, limit ?? 10, scope) ?? "记忆中枢尚未就绪。");
        }
        catch (Exception e) { return Task.FromResult("时间线查询失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_profile")]
    [Description("查看某个人物的长期画像：矿脉事实、关系、相关记忆。")]
    public Task<string> MemoryProfile(
        [Description("人物名或称呼")] string who,
        [Description("最多几条，默认 20")] int? limit = 20)
    {
        try
        {
            string? scope = Engine == null || !Engine.ChannelSeparation ? null : Engine.CurrentScope;
            return Task.FromResult(Engine?.Profile(who, limit ?? 20, scope) ?? "记忆中枢尚未就绪。");
        }
        catch (Exception e) { return Task.FromResult("画像查询失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_link")]
    [Description("查看某个星体常和什么人/事/物连在一起，顺关系星图打捞旧事。")]
    public Task<string> MemoryLink([Description("实体名")] string query)
    {
        try
        {
            if (Engine == null) return Task.FromResult("记忆中枢尚未就绪。");
            if (Engine.ChannelSeparation && Engine.CurrentChannel.IsGroup)
                return Task.FromResult("群聊里不展开主池关系网；要查关系请回桌面或私聊。");
            return Task.FromResult(Engine.Link(query));
        }
        catch (Exception e) { return Task.FromResult("关系查询失败：" + e.Message); }
    }

    [XmlFunction(FunctionMode.OneShot, "memory_stats")]
    [Description("查看记忆穹顶的容量、分层、萃取与回溯状态。")]
    public Task<string> MemoryStats()
    {
        try { return Task.FromResult(Engine?.StatsText() ?? "记忆中枢尚未就绪。"); }
        catch (Exception e) { return Task.FromResult("状态查询失败：" + e.Message); }
    }

    // ─────────────────────────────────────────────────────────────
    // UI 接口
    // ─────────────────────────────────────────────────────────────

    public NexusUiSnapshot GetUiSnapshot()
    {
        try { return Engine?.GetSnapshot() ?? new NexusUiSnapshot { StatusLine = "引擎未就绪" }; }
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

    public string UiHealthCheck() => Engine == null ? "引擎未就绪" : Engine.RunHealthCheck(save: true).Summary;

    public string UiHealthFix() => Engine?.HealthFixNow() ?? "引擎未就绪";

    public string UiConfirmFact(string id) => Engine?.ConfirmFact(id) ?? "引擎未就绪";

    public string UiAuditFacts()
    {
        if (Engine == null) return "引擎未就绪";
        Engine.AuditFacts(force: true);
        return "矿脉巡检完成：" + Engine.AuditFilePath;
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
