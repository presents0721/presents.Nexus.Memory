using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Alife.Foundation;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nexus.Memory;

/// <summary>
/// 记忆中枢可视化面板：总览 / 检索流水线 / 事实池 / 注入门控 / 向量侧车 / 实体图谱 / 实时流程。
/// 手写渲染树（非 razor），避免插件热编译对 razor 的限制。
/// </summary>
public class MemoryNexusUI : ModuleUIBase<MemoryNexusService, MemoryNexusConfig>, IDisposable
{
    string activeTab = "overview";
    NexusUiSnapshot snapshot = new();
    Timer? timer;
    volatile bool refreshing;
    bool autoRefresh = true;
    bool disposed;
    // 首次加载在后台线程做（离线引擎初始化是同步重活，放 UI 线程会触发 Android ANR）
    volatile bool uiLoading = true;

    [Inject] public ConfigurationSystem ConfigurationSystem { get; set; } = null!;

    // 离线只读：角色未启动时直接读存档
    NexusEngine? offlineEngine;
    bool offlineReadOnly;
    DateTime offlineAttempt;
    List<string> offlineCharacters = new();
    string offlinePick = "";

    // 检索测试
    string query = "";
    int topK = 4;
    double minScore = 0.15;
    SearchTrace? trace;
    bool searching;
    string detailText = "";
    string detailId = "";
    string message = "";
    string recordPurgeArmed = "";
    string recordLevelArmed = "";
    string levelEditorId = "";
    string levelEditMessage = "";
    string recentLevel = "";
    /// <summary>近期记忆排序：desc = 新到老，asc = 老到新</summary>
    string recentSort = "desc";
    /// <summary>近期记忆视图：列表 / 日历</summary>
    bool recentCalendar;
    /// <summary>近期记忆默认只显示一小段，避免一多就要划很久。</summary>
    bool recentExpanded;
    const int RecentCollapsedCount = 12;
    /// <summary>配置大组展开状态；常用/注入默认展开，其余收起。</summary>
    readonly HashSet<string> configOpen = new(StringComparer.OrdinalIgnoreCase) { "quick", "inject" };
    string calendarMonth = "";
    string selectedDay = "";

    // 摘要修正
    string editRecordId = "";
    string editTitle = "";
    string editSummary = "";

    // 修订账本
    string revisionOldId = "";
    string revisionNoteId = "";
    string revisionNoteText = "";

    // 事实池筛选
    string factQuery = "";
    string factStatus = "";
    string factCategory = "";
    string factScope = "";
    bool factPurgeArmed;

    // 新增记忆卡
    string newTitle = "";
    int newLevel = 4;
    string newTags = "";
    string newContent = "";

    // 图谱
    string selectedNode = "";
    string nodeDetail = "";
    NexusGraphView? graphView;
    string graphQuery = "";
    string graphKind = "";
    int graphMinImportance;
    bool graphCoreOnly;
    string graphEdgeKind = "";
    bool graphIncludeIsolated = true;
    bool graphBusy;
    SearchTrace? graphTrace;

    // 人物画像
    NexusPeopleView? peopleView;
    string peopleQuery = "";
    string peopleType = "";
    string selectedPerson = "";
    string selectedScope = "main";
    NexusPersonCard? personCard;
    SearchTrace? personTrace;
    bool personBusy;
    bool personMuteArmed;
    bool personDeleteArmed;
    bool portraitBusy;
    int peopleStamp = -1;

    // 库体检
    bool healthBusy;

    // 澄潮
    NexusPurifyReport? purifyReport;
    bool purifyBusy;
    string newRuleOriginal = "";
    string newRuleReplacement = "";
    bool newRuleWhole;
    int newRuleKeep = 1;

    // 实时流程筛选
    string eventFilter = "";

    protected override void OnInitialized()
    {
        base.OnInitialized();
        // 重活（读 500KB+ 存档、重建索引）放后台线程，但【只计算、不改任何组件字段】。
        // 之前后台直接调 RefreshNow/EnsureOffline 改 offlineCharacters(List) 与 UI 渲染遍历并发，
        // 触发 "Collection was modified" 导致 Blazor 渲染线程崩 → 整个 App 闪退。
        // 现在后台仅返回局部结果，统一 InvokeAsync 回 UI 线程提交。
        uiLoading = true;
        message = "记忆数据加载中…（首次读取存档可能需要几秒）";
        _ = LoadSnapshotInBackgroundAsync();

        // 手机上把刷新间隔拉长：每 4 秒全量重建快照（读盘+LINQ 全表扫描）会持续吃内存/CPU，
        // 多次后可能被系统 OOM 杀掉，表现为"点开几秒后闪退"。最低 10 秒。
        int seconds = Configuration?.UiRefreshSeconds ?? 10;
        if (seconds < 10) seconds = 10;
        timer = new Timer(_ =>
        {
            // 【关键】Timer 回调跑在线程池线程，绝不能在这里直接读写 Blazor 组件字段
            // （autoRefresh/refreshing/disposed/uiLoading/offlineReadOnly 都是组件状态）。
            // 之前在这里判断+调 RefreshAsync，与 UI 渲染线程竞态 → 有时闪退有时正常。
            // 统一 InvokeAsync 切回 UI 线程再做所有状态判断和刷新。
            _ = InvokeAsync(() => {
                if (disposed || refreshing || uiLoading || !autoRefresh) return;
                // 离线只读：磁盘静态快照无需反复重建；只有角色在线才拉实时数据
                if (offlineReadOnly) return;
                refreshing = true;
                _ = RefreshAsync();
            });
        }, null, seconds * 1000, seconds * 1000);
    }

    /// <summary>后台线程只做纯读盘/建引擎，返回局部结果；绝不触碰组件字段。</summary>
    static OfflineLoadResult ComputeSnapshotOffline(
        MemoryNexusService? module, string storageKey, string charName,
        MemoryNexusConfig? config, NexusEngine? existingEngine, DateTime offlineAttempt)
    {
        if (module != null)
            return new OfflineLoadResult(module.GetUiSnapshot(), null, false, "", null);

        if (existingEngine != null)
        {
            NexusUiSnapshot snap = existingEngine.GetSnapshot();
            snap.StatusLine = "离线只读 · 数据来自磁盘存档，不写盘也不调模型";
            return new OfflineLoadResult(snap, null, true, "", null);
        }

        if (DateTime.Now - offlineAttempt < TimeSpan.FromSeconds(15))
            return new OfflineLoadResult(null, null, false, "", null); // 太快，跳过

        string key = storageKey;
        // 用 StartAttempt 通知 UI 线程记录本次尝试时间（后台不改组件字段），避免每 4 秒重复扫盘
        if (string.IsNullOrWhiteSpace(key))
            return new OfflineLoadResult(null, null, false, "", null) { ShouldMarkAttempt = true };
        string root = Path.Combine(AlifePath.StorageFolderPath, key);
        if (!Directory.Exists(Path.Combine(root, "MemoryNexus")))
            return new OfflineLoadResult(null, null, false, "", null) { ShouldMarkAttempt = true };
        try
        {
            var engine = new NexusEngine(root, string.IsNullOrWhiteSpace(charName) ? key : charName,
                config ?? new MemoryNexusConfig(), NullLogger.Instance, () => null, () => true, readOnly: true);
            engine.Initialize();
            NexusUiSnapshot snap = engine.GetSnapshot();
            snap.StatusLine = "离线只读 · 数据来自磁盘存档，不写盘也不调模型";
            return new OfflineLoadResult(snap, engine, true, "", null);
        }
        catch (Exception e)
        {
            return new OfflineLoadResult(null, null, false, "读取快照失败：" + e.Message, null);
        }
    }

    sealed record OfflineLoadResult(
        NexusUiSnapshot? Snapshot, NexusEngine? Engine, bool ReadOnly, string Error, object? _unused)
    {
        public bool ShouldMarkAttempt { get; init; }
    }

    async Task LoadSnapshotInBackgroundAsync()
    {
        // 捕获当前引用到局部（后台线程不读组件属性）
        MemoryNexusService? module = Module;
        string key = Character?.StorageKey ?? "";
        string name = Character?.Name ?? "";
        MemoryNexusConfig? cfg = Configuration;
        NexusEngine? engine = offlineEngine;
        DateTime attempt = offlineAttempt;

        OfflineLoadResult result;
        try
        {
            result = await Task.Run(() => ComputeSnapshotOffline(module, key, name, cfg, engine, attempt))
                .ConfigureAwait(true);
        }
        catch (Exception e)
        {
            result = new OfflineLoadResult(null, null, false, "读取快照失败：" + e.Message, null);
        }

        // 回到 UI 线程统一提交所有字段（Blazor 组件字段只能从渲染线程改）
        if (disposed) return;
        try
        {
            await InvokeAsync(() => {
                if (disposed) return;
                if (result.Snapshot != null) snapshot = result.Snapshot;
                if (result.Engine != null) { offlineEngine = result.Engine; offlinePick = key; }
                offlineReadOnly = result.ReadOnly;
                if (result.ReadOnly || result.Engine != null || result.ShouldMarkAttempt) offlineAttempt = DateTime.Now;
                if (string.IsNullOrEmpty(result.Error) == false) message = result.Error;
                uiLoading = false;
                StateHasChanged();
            });
        }
        catch { uiLoading = false; }
    }

    public void Dispose()
    {
        disposed = true;
        timer?.Dispose();
        timer = null;
    }

    void RefreshNow()
    {
        try
        {
            if (Module != null)
            {
                snapshot = Module.GetUiSnapshot();
                offlineReadOnly = false;
                return;
            }
            if (EnsureOffline() && offlineEngine != null)
            {
                offlineReadOnly = true;
                snapshot = offlineEngine.GetSnapshot();
                snapshot.StatusLine = "离线只读 · 数据来自磁盘存档，不写盘也不调模型";
                return;
            }
            offlineReadOnly = false;
            snapshot = new NexusUiSnapshot
            {
                StatusLine = "模块未激活：启动角色可实时查看；若只是想翻旧账，需要角色存档里已有 MemoryNexus 目录"
            };
        }
        catch (Exception e) { message = "读取快照失败：" + e.Message; }
    }

    /// <summary>角色未启动时，用只读引擎直接读该角色的存档目录。</summary>
    bool EnsureOffline()
    {
        if (Module != null) return false;
        if (offlineEngine != null) return true;
        if (DateTime.Now - offlineAttempt < TimeSpan.FromSeconds(15)) return false;
        offlineAttempt = DateTime.Now;
        try
        {
            if (offlineCharacters.Count == 0) ScanOfflineCharacters();
            string key = !string.IsNullOrWhiteSpace(offlinePick)
                ? offlinePick
                : Character?.StorageKey ?? "";
            if (string.IsNullOrWhiteSpace(key) && offlineCharacters.Count == 1)
                key = offlineCharacters[0];
            if (string.IsNullOrWhiteSpace(key)) return false;
            string root = Path.Combine(AlifePath.StorageFolderPath, key);
            if (!Directory.Exists(Path.Combine(root, "MemoryNexus"))) return false;
            offlinePick = key;
            var engine = new NexusEngine(root, Character?.Name ?? key, Configuration ?? new MemoryNexusConfig(),
                NullLogger.Instance, () => null, () => true, readOnly: true);
            engine.Initialize();
            offlineEngine = engine;
            return true;
        }
        catch
        {
            offlineEngine = null;
            return false;
        }
    }

    void ScanOfflineCharacters()
    {
        offlineCharacters.Clear();
        try
        {
            string baseDir = AlifePath.StorageFolderPath;
            if (!Directory.Exists(baseDir)) return;
            foreach (string dir in Directory.GetDirectories(baseDir))
            {
                if (Directory.Exists(Path.Combine(dir, "MemoryNexus")))
                    offlineCharacters.Add(Path.GetFileName(dir));
            }
            offlineCharacters.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch { }
    }

    string OpenRecord(string id)
        => Module?.UiOpenRecord(id) ?? offlineEngine?.Open(id) ?? "模块未激活";

    async Task RefreshAsync()
    {
        // 与首次加载同一套：后台只计算、UI 线程提交，避免与渲染遍历并发改字段。
        // 调用方必须在 UI 线程（timer 的 InvokeAsync 或 UI 按钮事件）。
        try
        {
            await LoadSnapshotInBackgroundAsync();
        }
        finally
        {
            // 刷新结束才释放标志；之前在 timer 线程池里 fire-and-forget 后立即置 false 是无效的，
            // 会让并发刷新叠在一起。这里在 UI 线程释放，保证同一时刻只有一个刷新在跑。
            refreshing = false;
        }
    }

    // ─────────────────────────────────────────────────────────────
    // 渲染树
    // ─────────────────────────────────────────────────────────────

    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        base.BuildRenderTree(b);
        int seq = 0;
        b.AddMarkupContent(seq++, "<style>" + Css + "</style>");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-root");

        RenderHeader(b, ref seq);
        RenderTabs(b, ref seq);

        if (!string.IsNullOrWhiteSpace(message))
            AddHtml(b, ref seq, $"<div class=\"nx-message\">{E(message)}</div>");

        if (!string.IsNullOrWhiteSpace(detailText))
            RenderDetail(b, ref seq);

        switch (activeTab)
        {
            case "pipeline": RenderPipelineTab(b, ref seq); break;
            case "facts": RenderFactsTab(b, ref seq); break;
            case "gating": RenderGatingTab(b, ref seq); break;
            case "surface": RenderSurfaceTab(b, ref seq); break;
            case "vector": RenderVectorTab(b, ref seq); break;
            case "graph": RenderGraphTab(b, ref seq); break;
            case "people": RenderPeopleTab(b, ref seq); break;
            case "purify": RenderPurifyTab(b, ref seq); break;
            case "flow": RenderFlowTab(b, ref seq); break;
            default: RenderOverviewTab(b, ref seq); break;
        }

        RenderConfigPanel(b, ref seq);
        b.CloseElement();
    }

    void RenderHeader(RenderTreeBuilder b, ref int seq)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-hero");
        AddHtml(b, ref seq, $"""
            <div class="nx-hero-top">
              <div class="nx-brand">
                <div class="nx-logo"><span>记</span></div>
                <div>
                  <div class="nx-title">记忆中枢</div>
                  <div class="nx-sub">MEMORY NEXUS · SIX-LAYER DOME</div>
                </div>
              </div>
              <div class="nx-head-right">
                <div class="nx-pill"><span class="nx-dot {(!offlineReadOnly && snapshot.Enabled ? "on" : "off")}"></span>{(offlineReadOnly ? "离线只读" : snapshot.Enabled ? "潮汐在线" : "已静默")}</div>
                <div class="nx-pill">角色 · {E(Character?.Name ?? "—")}</div>
                {(offlineReadOnly ? "<div class=\"nx-pill\">不写盘 · 不调模型</div>" : "")}
                <div class="nx-pill">六层 {snapshot.TotalRecords} 条 · 星图 {snapshot.GraphNodeCount}</div>
              </div>
            </div>
            """);
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-hero-actions");
        Button(b, ref seq, autoRefresh ? "● 潮汐在线" : "○ 潮汐暂歇", "nx-ghost", () =>
        {
            autoRefresh = !autoRefresh;
            StateHasChanged();
        });
        Button(b, ref seq, "刷新快照", "nx-ghost", async () => { await RefreshAsync(); message = "已刷新。"; });
        if (Module == null)
        {
            if (offlineCharacters.Count == 0) ScanOfflineCharacters();
            if (offlineCharacters.Count > 0)
            {
                b.OpenElement(seq++, "select");
                b.AddAttribute(seq++, "class", "nx-input mini");
                b.AddAttribute(seq++, "title", "不启动角色，直接读存档");
                b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
                {
                    offlinePick = e.Value?.ToString() ?? "";
                    offlineEngine = null;
                    offlineAttempt = default;
                    graphView = null;
                    peopleView = null;
                    personCard = null;
                    RefreshNow();
                    StateHasChanged();
                }));
                b.AddMarkupContent(seq++, $"<option value=\"\"{(offlinePick.Length == 0 ? " selected" : "")}>离线查看角色…</option>");
                foreach (string name in offlineCharacters)
                    b.AddMarkupContent(seq++, $"<option value=\"{E(name)}\"{(string.Equals(offlinePick, name, StringComparison.Ordinal) ? " selected" : "")}>{E(name)}</option>");
                b.CloseElement();
            }
        }
        Button(b, ref seq, "萃取一次", "nx-ghost", async () =>
        {
            message = "萃取中…";
            await InvokeAsync(StateHasChanged);
            message = await (Module?.UiCompressNowAsync() ?? Task.FromResult("模块未激活"));
            await RefreshAsync();
        }, disabled: offlineReadOnly);
        Button(b, ref seq, "本地织卷", "nx-ghost", () =>
        {
            message = Module?.UiFoldNow() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly);
        Button(b, ref seq, "并入旧档", "nx-ghost", () =>
        {
            message = Module?.UiImportOfficial() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly);
        b.CloseElement();
        b.CloseElement();
    }

    void RenderTabs(RenderTreeBuilder b, ref int seq)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-tabs");
        Tab(b, ref seq, "overview", "记忆穹顶", "◇", snapshot.TotalRecords);
        Tab(b, ref seq, "pipeline", "联想回溯", "↺", snapshot.SearchTests);
        Tab(b, ref seq, "facts", "事实矿脉", "◈", snapshot.FactCount);
        Tab(b, ref seq, "gating", "浮现调度", "◎", snapshot.RecallTriggers);
        Tab(b, ref seq, "surface", "潮生旧忆", "↯", snapshot.SurfaceToday);
        Tab(b, ref seq, "vector", "语义回声", "✧", snapshot.VectorEnabled ? snapshot.VectorIndexed : 0);
        Tab(b, ref seq, "graph", "关系星图", "✦", snapshot.GraphNodeCount);
        Tab(b, ref seq, "people", "人物画像", "◍", snapshot.PeopleCount);
        Tab(b, ref seq, "purify", "澄潮去芜", "⌇", snapshot.PurifyRulesCount);
        Tab(b, ref seq, "flow", "记忆潮汐", "≋", snapshot.Events.Count);
        b.CloseElement();
    }

    void Tab(RenderTreeBuilder b, ref int seq, string key, string label, string icon, int badge = 0)
    {
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "class", "nx-tab" + (activeTab == key ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            activeTab = key;
            message = "";
            recordPurgeArmed = "";
            recordLevelArmed = "";
            levelEditorId = "";
            levelEditMessage = "";
            StateHasChanged();
        }));
        b.AddContent(seq++, icon + " " + label);
        if (badge > 0)
            b.AddMarkupContent(seq++, $"<span class=\"nx-tab-badge\">{badge}</span>");
        b.CloseElement();
    }

    void RenderDetail(RenderTreeBuilder b, ref int seq)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-detail");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-detail-head");
        b.AddMarkupContent(seq++, $"<b>详情</b><span class=\"nx-muted\">{E(detailId)}</span>");
        if (snapshot.RecordIndex.Any(r => string.Equals(r.Id, detailId, StringComparison.OrdinalIgnoreCase)))
        {
            Button(b, ref seq, "在星河中定位", "nx-ghost small", () =>
            {
                message = Module?.UiOpenStarMap(detailId)
                    ?? offlineEngine?.OpenStarMap(detailId)
                    ?? "模块未激活";
                StateHasChanged();
            });
        }
        Button(b, ref seq, "关闭", "nx-ghost small", () =>
        {
            detailText = "";
            detailId = "";
            recordLevelArmed = "";
            StateHasChanged();
        });
        b.CloseElement();
        b.OpenElement(seq++, "pre");
        b.AddAttribute(seq++, "class", "nx-pre");
        b.AddContent(seq++, detailText);
        b.CloseElement();
        b.CloseElement();
    }

    // ─────────────────────────────────────────────────────────────
    // 总览
    // ─────────────────────────────────────────────────────────────

    void RenderOverviewTab(RenderTreeBuilder b, ref int seq)
    {
        int pending = snapshot.PendingRounds;
        int l1 = snapshot.L1Count;
        int l2 = snapshot.L2Count;
        int l3 = snapshot.L3Count;
        int l4 = snapshot.L4Count;
        int l5 = snapshot.L5Count;

        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">记忆穹顶</div><div class="nx-section-sub">L0 → L5 · 原声永不丢弃，越高层越凝练</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip green">原声 {snapshot.StoredRounds}</span>
                <span class="nx-chip blue">待归档 {pending}</span>
                <span class="nx-chip purple">矿脉 {snapshot.FactCount}</span>
                {(snapshot.ImportedCount > 0 ? $"<span class=\"nx-chip orange\">旧档 {snapshot.ImportedCount}</span>" : "")}
              </div>
            </div>
            <div class="nx-trail">
              {TrailNode("L0", "原声", snapshot.StoredRounds, "#10b981")}
              <span class="nx-trail-line"></span>
              {TrailNode("L1", "萃取", l1, "#0ea5e9")}
              <span class="nx-trail-line"></span>
              {TrailNode("L2", "织卷", l2, "#6366f1")}
              <span class="nx-trail-line"></span>
              {TrailNode("L3", "沉淀", l3, "#8b5cf6")}
              <span class="nx-trail-line"></span>
              {TrailNode("L4", "铭刻", l4, "#ec4899")}
              <span class="nx-trail-line"></span>
              {TrailNode("L5", "心核", l5, "#f59e0b")}
            </div>
            <div class="nx-layer-grid">
              {LayerCard("l0", "L0", "原声", "逐字封存，永不注入上下文", snapshot.StoredRounds, "条", $"{pending} 条待归档", "◧")}
              {LayerCard("l1", "L1", "萃取", "低频模型提炼 / 本地回退", l1, "条", $"{snapshot.L1Archived} 条已织卷", "▤")}
              {LayerCard("l2", "L2", "织卷", "多条萃取本地编织成事件", l2, "条", "本地编织 · 零调用", "⧉")}
              {LayerCard("l3", "L3", "沉淀", "跨层锚点，关键事实成礁", l3, "条", "跨层沉淀", "⌁", true)}
              {LayerCard("l4", "L4", "铭刻", "人物/规则/世界，可手动刻录", l4, "张", "常驻候选", "▣")}
              {LayerCard("l5", "L5", "心核", "人格锚点，始终随行", l5, "条", $"{snapshot.CoreChars}/{snapshot.CoreBudget} 字", "★")}
            </div>
            """);

        AddHtml(b, ref seq, $"""
            <div class="nx-metric-grid">
              {Metric("原声存量", snapshot.StoredRounds.ToString(), "L0 逐字封存", "green")}
              {Metric("联想次数", snapshot.RecallTriggers.ToString(), $"浮现 {snapshot.RecallHits}", "blue")}
              {Metric("浮现命中率", $"{snapshot.HitRate:P1}", "自发联想", "green")}
              {Metric("回忆采用率", $"{snapshot.RecallAdoptionRate:P1}", $"打开 {snapshot.RecallAdopted}/{snapshot.RecallShown}", snapshot.RecallShown > 0 ? "green" : "blue")}
              {Metric("浮现开销", snapshot.InjectedTokens.ToString("0"), $"{snapshot.InjectedChars} 字", "blue")}
              {Metric("压缩省额", snapshot.SavedTokens.ToString("0"), "萃取省下的 token", "green")}
              {Metric("萃取条目", l1.ToString(), $"织卷 {snapshot.L1Archived}", "purple")}
              {Metric("矿脉事实", snapshot.FactCount.ToString(), $"矛盾 {snapshot.FactConflicts}", snapshot.FactConflicts > 0 ? "orange" : "green")}
              {Metric("星图体/线", $"{snapshot.GraphNodeCount}/{snapshot.GraphEdgeCount}", "实体共现", "purple")}
              {Metric("语义回声", snapshot.VectorEnabled ? snapshot.VectorIndexed.ToString() : "—", snapshot.VectorEnabled ? "embeddings" : "静默中", "blue")}
              {Metric("萃取调用", $"{snapshot.TodayCompressionCalls}/{snapshot.DailyCompressionLimit}", $"累计 {snapshot.CompressionRounds}", "orange")}
              {Metric("回溯耗时", snapshot.AvgSearchMs + " ms", $"试炼 {snapshot.SearchTests} 次", "green")}
              {Metric("异常计数", snapshot.CompressionFailures.ToString(), snapshot.LastError.Length > 0 ? "有异常" : "潮汐平稳", snapshot.CompressionFailures > 0 ? "red" : "green")}
            </div>
            """);

        // 库体检
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        string healthChip = snapshot.HealthBad > 0 ? "red" : snapshot.HealthWarn > 0 ? "orange" : "green";
        AddHtml(b, ref seq, $"""
            <div class="nx-card-title">库体检 <span class="nx-muted">启动自检 · 只报告，不删改</span> <span class="nx-chip {healthChip}">{E(snapshot.HealthSummary)}</span>{(snapshot.HealthAt == default ? "" : $"<span class=\"nx-muted\"> · {E(snapshot.HealthAt.ToString("MM-dd HH:mm"))}</span>")}</div>
            """);
        if (snapshot.HealthChecks.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没跑过体检。点下面的「重新体检」。</div>");
        else
        {
            foreach (NexusHealthCheck check in snapshot.HealthChecks)
            {
                string level = check.Level == "bad" ? "red" : check.Level == "warn" ? "orange" : "green";
                AddHtml(b, ref seq, $"""
                    <div class="nx-health-row">
                      <i class="nx-health-dot {level}"></i>
                      <b>{E(check.Title)}</b>
                      <span class="nx-muted">{E(check.Detail)}</span>
                    </div>
                    """);
            }
        }
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, healthBusy ? "体检中…" : "重新体检", "nx-btn", () =>
        {
            healthBusy = true;
            message = "";
            StateHasChanged();
            try
            {
                message = Module?.UiHealthCheck() ?? offlineEngine?.RunHealthCheck(save: false).Summary ?? "引擎未就绪";
            }
            finally
            {
                healthBusy = false;
                RefreshNow();
                StateHasChanged();
            }
        }, disabled: healthBusy);
        Button(b, ref seq, "一键修复（归位·重建·备份）", "nx-btn primary", () =>
        {
            healthBusy = true;
            message = "";
            StateHasChanged();
            try
            {
                message = Module?.UiHealthFix() ?? "离线只读，不能修复。";
            }
            finally
            {
                healthBusy = false;
                RefreshNow();
                StateHasChanged();
            }
        }, disabled: healthBusy || offlineReadOnly || Module == null);
        b.CloseElement();
        b.CloseElement();

        // 心核 + 铭刻
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-two-col");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">★ L5 心核 <span class=\"nx-muted\">每轮随行的永久锚点</span></div>");
        if (string.IsNullOrWhiteSpace(snapshot.CorePreview))
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">心核还未点亮。心核每轮随行，只放人格锚点、长期原则与关系定义；可以从下面已有的铭刻里直接点亮一条，或自己写一张。</div>");
            var coreCandidates = snapshot.DeepRecords
                .Where(r => r.Level >= 4 && !r.Archived && !r.Refuted)
                .OrderByDescending(r => r.Pinned)
                .ThenByDescending(r => r.CreatedAt)
                .Take(3)
                .ToList();
            if (coreCandidates.Count > 0)
            {
                b.AddMarkupContent(seq++, "<div class=\"nx-core-pick-label\">可直接点亮的铭刻（最多列 3 条）</div>");
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-core-pick");
                foreach (NexusRecordCard candidate in coreCandidates)
                {
                    b.OpenElement(seq++, "div");
                    b.AddAttribute(seq++, "class", "nx-core-pick-item");
                    b.OpenElement(seq++, "div");
                    b.AddAttribute(seq++, "class", "nx-core-pick-main");
                    b.AddMarkupContent(seq++, $"<div class=\"nx-core-pick-title\">{E(candidate.Title)}</div>");
                    string sub = string.IsNullOrWhiteSpace(candidate.Summary)
                        ? "L" + candidate.Level + " · 点击右侧点亮为 L5"
                        : "L" + candidate.Level + " · " + E(NexusText.Truncate(candidate.Summary, 60));
                    b.AddMarkupContent(seq++, $"<div class=\"nx-core-pick-sub\">{sub}</div>");
                    b.CloseElement();
                    Button(b, ref seq, "点亮", "nx-btn primary", () =>
                    {
                        message = Module == null
                            ? "离线只读：启动角色后才能点亮。"
                            : Module.UiChangeLevel(candidate.Id, 5, true);
                        RefreshNow();
                        StateHasChanged();
                    });
                    b.CloseElement();
                }
                b.CloseElement();
                if (Module == null)
                    b.AddMarkupContent(seq++, "<div class=\"nx-muted\">离线只读：启动角色后这里可以直接点亮。</div>");
            }
            else if (snapshot.L4Count > 0)
            {
                b.AddMarkupContent(seq++, $"<div class=\"nx-muted\">深层记忆里有 {snapshot.L4Count} 条 L4，但这次快照没取到卡片；点上方「刷新快照」或去「深层记忆」里查看。</div>");
            }
            else
            {
                b.AddMarkupContent(seq++, "<div class=\"nx-muted\">深层记忆里还没有可点亮的 L4 铭刻；先在右侧「铭刻一张记忆」写一张 L4，回来就能一键点亮。</div>");
            }
        }
        else
        {
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, snapshot.CorePreview);
            b.CloseElement();
        }
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">＋ 铭刻一张记忆 <span class=\"nx-muted\">L4 铭刻 / L5 心核</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-form-grid");
        TextInput(b, ref seq, "标题", newTitle, v => newTitle = v, "例如：角色的偏好与雷区");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, "<label>层级</label>");
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            int.TryParse(e.Value?.ToString(), out int lv);
            newLevel = lv is 4 or 5 ? lv : 4;
        }));
        b.AddMarkupContent(seq++, $"<option value=\"4\"{(newLevel == 4 ? " selected" : "")}>L4 铭刻卡</option>");
        b.AddMarkupContent(seq++, $"<option value=\"5\"{(newLevel == 5 ? " selected" : "")}>L5 心核</option>");
        b.CloseElement();
        b.CloseElement();
        TextInput(b, ref seq, "标签", newTags, v => newTags = v, "逗号分隔");
        b.CloseElement();
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, "<label>正文</label>");
        b.OpenElement(seq++, "textarea");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "rows", 4);
        b.AddAttribute(seq++, "placeholder", "写清楚、写精简；L5 会每轮随行，务必控制长度。");
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => newContent = e.Value?.ToString() ?? ""));
        b.AddContent(seq++, newContent);
        b.CloseElement();
        b.CloseElement();
        Button(b, ref seq, "铭刻进记忆", "nx-btn primary", () =>
        {
            if (string.IsNullOrWhiteSpace(newContent))
            {
                message = "正文为空，未铭刻。";
                StateHasChanged();
                return;
            }
            message = Module?.UiRemember(newTitle, newLevel, newTags, newContent) ?? "模块未激活";
            newTitle = "";
            newTags = "";
            newContent = "";
            RefreshNow();
            StateHasChanged();
        });
        b.CloseElement();

        b.CloseElement();

        // 复盘建议：本地生成，只提案，不自动改
        if (snapshot.Suggestions.Count > 0)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">复盘建议 <span class=\"nx-muted\">本地生成 · 采纳或忽略，不会自动改人设</span></div>");
            foreach (NexusSuggestionCard card in snapshot.Suggestions)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-suggest");
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-suggest-main");
                string chip = card.Kind switch
                {
                    "fact" => "<span class=\"nx-chip tiny orange\">事实</span>",
                    "duplicate" => "<span class=\"nx-chip tiny blue\">重复</span>",
                    "dormant" => "<span class=\"nx-chip tiny\">沉睡</span>",
                    _ => "<span class=\"nx-chip tiny purple\">约定</span>"
                };
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-suggest-title");
                b.AddMarkupContent(seq++, chip);
                b.AddContent(seq++, card.Title);
                b.CloseElement();
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-suggest-detail");
                b.AddContent(seq++, card.Detail);
                b.CloseElement();
                b.CloseElement();
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-suggest-actions");
                if (card.Kind == "fact")
                {
                    Button(b, ref seq, "保留这条", "nx-linkbtn", () =>
                    {
                        message = Module?.UiKeepFact(card.TargetId) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                }
                if (card.Kind == "duplicate")
                {
                    Button(b, ref seq, "合并", "nx-linkbtn", () =>
                    {
                        message = Module?.UiMergeRecords(card.TargetId, card.Query) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                }
                Button(b, ref seq, card.ActionLabel, "nx-linkbtn", () =>
                {
                    if (card.Action == "promote")
                    {
                        message = Module?.UiPromoteConstraint(card.TargetId) ?? "模块未激活";
                    }
                    else if (card.Action == "open_facts")
                    {
                        factQuery = card.Query;
                        factStatus = "";
                        factCategory = "";
                        factScope = "";
                        activeTab = "facts";
                        message = $"已按「{card.Query}」筛出矿脉。";
                    }
                    else if (card.Action == "open_record")
                    {
                        detailId = card.TargetId;
                        detailText = OpenRecord(card.TargetId);
                    }
                    else if (card.Action == "archive")
                    {
                        message = Module?.UiArchiveRecord(card.TargetId) ?? "模块未激活";
                    }
                    RefreshNow();
                    StateHasChanged();
                }, disabled: (card.Action is "promote" or "archive") && (offlineReadOnly || Module == null));
                Button(b, ref seq, "忽略", "nx-linkbtn", () =>
                {
                    message = Module?.UiDismissSuggestion(card.Key) ?? "模块未激活";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
        }

        // 约定卡：本地抽取，先候选，够支持或明确要求才升铭刻
        if (snapshot.Constraints.Count > 0)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">约定卡 / 对方要求 <span class=\"nx-muted\">用户提出的要求只当候选，永不自动升 L4；只有她自己答应的才是约定</span></div>");
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>状态</th><th>原文</th><th>支持</th><th>频道</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusConstraintCard card in snapshot.Constraints)
            {
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, card.Kind == "request"
                    ? "<td><span class=\"nx-badge l2\">要求</span></td>"
                    : card.Promoted
                        ? "<td><span class=\"nx-badge l4\">铭刻</span></td>"
                        : "<td><span class=\"nx-badge l2\">候选</span></td>");
                b.AddMarkupContent(seq++, $"<td>{E(card.Text)}</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{card.Support} 次</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(card.ScopeLabel)}</td>");
                b.OpenElement(seq++, "td");
                Button(b, ref seq, "查看", "nx-linkbtn", () =>
                {
                    detailId = card.Id;
                    detailText = OpenRecord(card.Id);
                    StateHasChanged();
                });
                if (card.Promoted)
                {
                    Button(b, ref seq, "降候选", "nx-linkbtn", () =>
                    {
                        message = Module?.UiDemoteConstraint(card.Id) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                }
                else
                {
                    Button(b, ref seq, "升铭刻", "nx-linkbtn", () =>
                    {
                        message = Module?.UiPromoteConstraint(card.Id) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                }
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
            b.CloseElement();
        }

        // 标记过期：选一条新结论
        if (revisionOldId.Length > 0)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">标记过期 <span class=\"nx-muted\">{E(revisionOldId)} · 选择取代它的新记录</span></div>");
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-btn-row");
            Button(b, ref seq, "仅标记过期（不指定新记录）", "nx-btn", () =>
            {
                message = Module?.UiSupersedeRecord(revisionOldId, "", "人工标记过期") ?? "模块未激活";
                revisionOldId = "";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
            Button(b, ref seq, "取消", "nx-ghost", () =>
            {
                revisionOldId = "";
                StateHasChanged();
            });
            b.CloseElement();
            foreach (NexusRecordCard card in snapshot.RecordIndex
                         .Where(x => !string.Equals(x.Id, revisionOldId, StringComparison.OrdinalIgnoreCase))
                         .Take(8))
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-btn-row");
                AddHtml(b, ref seq, $"<span class=\"nx-muted\">L{card.Level}「{E(card.Title)}」</span>");
                Button(b, ref seq, "取代它", "nx-linkbtn", () =>
                {
                    message = Module?.UiSupersedeRecord(revisionOldId, card.Id, "人工标记过期") ?? "模块未激活";
                    revisionOldId = "";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                b.CloseElement();
            }
            b.CloseElement();
        }

        // 批注
        if (revisionNoteId.Length > 0)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">批注 <span class=\"nx-muted\">{E(revisionNoteId)} · 不改原文</span></div>");
            b.OpenElement(seq++, "textarea");
            b.AddAttribute(seq++, "class", "nx-input nx-edit-area");
            b.AddAttribute(seq++, "placeholder", "补充语境、提醒别当结论用…");
            b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { revisionNoteText = e.Value?.ToString() ?? ""; }));
            b.AddContent(seq++, revisionNoteText);
            b.CloseElement();
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-btn-row");
            Button(b, ref seq, "保存批注", "nx-btn primary", () =>
            {
                message = Module?.UiAnnotateRecord(revisionNoteId, revisionNoteText) ?? "模块未激活";
                revisionNoteId = "";
                revisionNoteText = "";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
            Button(b, ref seq, "取消", "nx-ghost", () =>
            {
                revisionNoteId = "";
                revisionNoteText = "";
                StateHasChanged();
            });
            b.CloseElement();
            b.CloseElement();
        }

        // 摘要修正：压缩写错了就地改，不用删整条记忆
        if (editRecordId.Length > 0)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">修正记忆 <span class=\"nx-muted\">{E(editRecordId)} · 只改标题与摘要，原文保留</span></div>");
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-edit-grid");
            b.OpenElement(seq++, "input");
            b.AddAttribute(seq++, "class", "nx-input");
            b.AddAttribute(seq++, "placeholder", "标题");
            b.AddAttribute(seq++, "value", editTitle);
            b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { editTitle = e.Value?.ToString() ?? ""; }));
            b.CloseElement();
            b.OpenElement(seq++, "textarea");
            b.AddAttribute(seq++, "class", "nx-input nx-edit-area");
            b.AddAttribute(seq++, "placeholder", "摘要正文");
            b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { editSummary = e.Value?.ToString() ?? ""; }));
            b.AddContent(seq++, editSummary);
            b.CloseElement();
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-btn-row");
            Button(b, ref seq, "保存修正", "nx-btn primary", () =>
            {
                message = Module?.UiEditRecord(editRecordId, editTitle, editSummary) ?? "模块未激活";
                editRecordId = "";
                editTitle = "";
                editSummary = "";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
            Button(b, ref seq, "取消", "nx-ghost", () =>
            {
                editRecordId = "";
                editTitle = "";
                editSummary = "";
                StateHasChanged();
            });
            AddHtml(b, ref seq, "<span class=\"nx-muted\">保存后会重算实体、索引与星图；已派生的事实不会自动改写。</span>");
            b.CloseElement();
            b.CloseElement();
            b.CloseElement();
        }

        // 深层记忆：L3 以上会常驻或高权重影响检索，单独列出来方便清理
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">深层记忆 <span class=\"nx-muted\">L3 沉淀 / L4 铭刻 / L5 心核 · 常驻或高权重，写错了副作用最大</span></div>");
        if (snapshot.DeepRecords.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有深层记忆。L3 以上会长期影响检索与提示词，写入前先确认值得。</div>");
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>层级</th><th>标题</th><th>时间</th><th>凝缩</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusRecordCard record in snapshot.DeepRecords)
            {
                RecordTableRow(b, ref seq, record);
            }
            b.CloseElement();
            b.CloseElement();
        }
        b.CloseElement();

        // 最近记录：按 L1~L5 分栏
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">近期记忆 <span class=\"nx-muted\">按层级分栏 · 可排序 · 日历按天看</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cat-row");
        RecentLevelChip(b, ref seq, "", "全部", snapshot.TotalRecords, "#64748b");
        RecentLevelChip(b, ref seq, "1", "L1", snapshot.L1Count, "#0ea5e9");
        RecentLevelChip(b, ref seq, "2", "L2", snapshot.L2Count, "#6366f1");
        RecentLevelChip(b, ref seq, "3", "L3", snapshot.L3Count, "#8b5cf6");
        RecentLevelChip(b, ref seq, "4", "L4", snapshot.L4Count, "#ec4899");
        RecentLevelChip(b, ref seq, "5", "L5", snapshot.L5Count, "#f59e0b");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cat-row");
        Button(b, ref seq, "新→老", "nx-cat-chip" + (recentSort == "desc" ? " on" : ""), () =>
        {
            recentSort = "desc";
            StateHasChanged();
        });
        Button(b, ref seq, "老→新", "nx-cat-chip" + (recentSort == "asc" ? " on" : ""), () =>
        {
            recentSort = "asc";
            StateHasChanged();
        });
        b.AddMarkupContent(seq++, "<span class=\"nx-muted\" style=\"align-self:center\">·</span>");
        Button(b, ref seq, "列表", "nx-cat-chip" + (!recentCalendar ? " on" : ""), () =>
        {
            recentCalendar = false;
            StateHasChanged();
        });
        Button(b, ref seq, "日历", "nx-cat-chip" + (recentCalendar ? " on" : ""), () =>
        {
            recentCalendar = true;
            selectedDay = "";
            StateHasChanged();
        });
        b.CloseElement();

        List<NexusRecordCard> recentRows = snapshot.RecordIndex
            .Where(r => recentLevel.Length == 0 || string.Equals(r.Level.ToString(), recentLevel, StringComparison.Ordinal))
            .ToList();
        recentRows = recentSort == "asc"
            ? recentRows.OrderBy(r => r.CreatedAt).ThenBy(r => r.Level).ToList()
            : recentRows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Level).ToList();

        if (recentCalendar)
            RenderRecordCalendar(b, ref seq);
        else
        {
            int total = recentRows.Count;
            var visible = recentExpanded
                ? recentRows.Take(120).ToList()
                : recentRows.Take(RecentCollapsedCount).ToList();
            RenderRecordList(b, ref seq, visible);
            if (total > RecentCollapsedCount)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-chip-row");
                Button(b, ref seq, recentExpanded
                    ? $"收起（只显示前 {RecentCollapsedCount} 条）"
                    : $"展开全部（共 {total} 条）", "nx-cat-chip" + (recentExpanded ? " on" : ""), () =>
                {
                    recentExpanded = !recentExpanded;
                    StateHasChanged();
                });
                b.AddMarkupContent(seq++, $"<span class=\"nx-muted\" style=\"align-self:center\">当前显示 {visible.Count} / {total} 条</span>");
                b.CloseElement();
            }
        }
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">感触日志 <span class=\"nx-muted\">{E(snapshot.JournalPath)}</span></div>");
        AddHtml(b, ref seq, "<div class=\"nx-chip-row\">"
            + $"<span class=\"nx-chip {(snapshot.JournalEnabled ? "green" : "")}\">{(snapshot.JournalEnabled ? "开" : "关")}</span>"
            + $"<span class=\"nx-chip blue\">今日 {snapshot.JournalToday}/{snapshot.JournalDailyLimit}</span>"
            + (snapshot.LastJournalAt == default ? "" : $"<span class=\"nx-chip\">最近 {snapshot.LastJournalAt:MM-dd HH:mm}</span>")
            + $"<span class=\"nx-chip {(Configuration?.EnableJournalDailyNote == true ? "blue" : "gray")}\">日常小结 {(Configuration?.EnableJournalDailyNote == true ? E(Configuration.JournalDailyNoteTime) : "关")}</span>"
            + "</div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-chip-row");
        Button(b, ref seq, "打开日志文件夹", "nx-btn", () =>
        {
            message = Module?.UiOpenJournalFolder() ?? "模块未激活";
            StateHasChanged();
        });
        Button(b, ref seq, "打开本月日志", "nx-btn", () =>
        {
            message = Module?.UiOpenJournalFile() ?? "模块未激活";
            StateHasChanged();
        });
        b.CloseElement();
        if (string.IsNullOrWhiteSpace(snapshot.JournalPreview))
            AddHtml(b, ref seq, "<div class=\"nx-empty\">还没有日志。等一次明显的情绪，维护时她会自己写一段；模型没响应就跳过，不反复重试。</div>");
        else
        {
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, snapshot.JournalPreview);
            b.CloseElement();
        }
        b.CloseElement();

        // 最近纠错：数据留在编排台，这里只借一条线看有没有积压。
        NexusCorrectionBrief correction = snapshot.Correction ?? new NexusCorrectionBrief();
        string correctionChip = !correction.HasLedger ? "gray"
            : correction.Unresolved > 0 ? "orange" : "green";
        string correctionChipText = !correction.HasLedger ? "还没有记录"
            : correction.Unresolved > 0 ? $"待看 {correction.Unresolved} 条" : "没有积压";
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">最近纠错 <span class=\"nx-muted\">记录在编排台，不进注入</span></div>");
        AddHtml(b, ref seq, "<div class=\"nx-chip-row\">"
            + $"<span class=\"nx-chip {correctionChip}\">{E(correctionChipText)}</span>"
            + $"<span class=\"nx-chip blue\">今日 {correction.Today}</span>"
            + (correction.LastAt == default ? "" : $"<span class=\"nx-chip\">最近 {correction.LastAt:MM-dd HH:mm}</span>")
            + $"<span class=\"nx-chip {(correction.StudioLoaded ? "green" : "gray")}\">{(correction.StudioLoaded ? "编排台在线" : "编排台未加载")}</span>"
            + "</div>");
        if (correction.Recent.Count == 0)
            AddHtml(b, ref seq, "<div class=\"nx-empty\">还没有纠错记录。等她说错、做错时，编排台会自己记下；这里只看最近两条。</div>");
        else
        {
            var rows = new StringBuilder();
            foreach (NexusCorrectionRow row in correction.Recent)
            {
                string chip = row.Resolved ? "gray" : row.Kind switch
                {
                    "tool_error" => "red",
                    "incomplete" => "orange",
                    "recovery" => "blue",
                    _ => "purple"
                };
                string at = row.At == default ? "时间未知" : row.At.ToString("MM-dd HH:mm");
                rows.Append("<div class=\"nx-correction-row\">")
                    .Append($"<span class=\"nx-chip {chip}\">{E(row.KindLabel)}</span>")
                    .Append($"<span class=\"nx-muted\">{E(at)}</span>")
                    .Append($"<span class=\"nx-correction-text\">{E(row.Text)}</span>")
                    .Append("</div>");
            }
            AddHtml(b, ref seq, rows.ToString());
        }
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-chip-row");
        Button(b, ref seq, "去编排台看看", "nx-btn", () =>
        {
            message = Module?.UiOpenCorrectionStudio() ?? "模块未激活";
            StateHasChanged();
        }, disabled: Module == null || offlineReadOnly);
        Button(b, ref seq, "打开账本文件夹", "nx-btn", () =>
        {
            message = Module?.UiOpenCorrectionFolder() ?? "模块未激活";
            StateHasChanged();
        }, disabled: Module == null || offlineReadOnly);
        b.CloseElement();
        AddHtml(b, ref seq, "<div class=\"nx-muted\" style=\"margin-top:8px;font-size:12px\">账本由 Nexus.ContextStudio 记录：只读展示，不进提示词、不改人设、不影响回忆。逐条处理请去编排台的「纠错记录」。</div>");
        if (!string.IsNullOrWhiteSpace(correction.Error))
            AddHtml(b, ref seq, $"<div class=\"nx-muted\" style=\"margin-top:6px;font-size:12px\">读取账本时出错：{E(correction.Error)}</div>");
        b.CloseElement();

        if (!string.IsNullOrWhiteSpace(snapshot.StatusLine))
            AddHtml(b, ref seq, $"<div class=\"nx-foot\">{E(snapshot.StatusLine)}　·　{E(snapshot.StoragePath)}</div>");
    }

    /// <summary>记忆卡片的行内操作：查看 / 置顶 / 抹去（两段确认，防止误删深层记忆）。</summary>
    void RecordActions(RenderTreeBuilder b, ref int seq, NexusRecordCard record, bool withDelete)
    {
        Button(b, ref seq, "查看", "nx-linkbtn", () =>
        {
            detailId = record.Id;
            detailText = OpenRecord(record.Id);
            StateHasChanged();
        });
        Button(b, ref seq, record.Pinned ? "取消置顶" : "置顶", "nx-linkbtn", () =>
        {
            message = Module?.UiPinRecord(record.Id, !record.Pinned) ?? "";
            RefreshNow();
            StateHasChanged();
        });
        Button(b, ref seq, "改摘要", "nx-linkbtn", () =>
        {
            editRecordId = record.Id;
            editTitle = record.Title;
            editSummary = record.FullSummary;
            message = "在「修正记忆」里改标题与摘要，保存后重算索引。";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "改层级", "nx-linkbtn", () =>
        {
            levelEditorId = string.Equals(levelEditorId, record.Id, StringComparison.OrdinalIgnoreCase) ? "" : record.Id;
            levelEditMessage = "";
            recordLevelArmed = "";
            recordPurgeArmed = "";
            message = "";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, VisibilityAction(record.Visibility), "nx-linkbtn", () =>
        {
            message = Module?.UiSetRecordVisibility(record.Id, NextVisibility(record.Visibility)) ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        if (NexusChannel.IsGroupScope(record.Scope))
        {
            Button(b, ref seq, "收进主池", "nx-linkbtn", () =>
            {
                message = Module?.UiPromoteScope(record.Id) ?? "模块未激活";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
        }
        if (record.Archived)
        {
            Button(b, ref seq, "恢复", "nx-linkbtn", () =>
            {
                message = Module?.UiRestoreRecord(record.Id) ?? "模块未激活";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
        }
        if (record.FadeStage > 0 && !record.Archived)
        {
            Button(b, ref seq, "养回来", "nx-linkbtn", () =>
            {
                message = Module?.UiRestoreRetention(record.Id) ?? "模块未激活";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
        }
        Button(b, ref seq, "批注", "nx-linkbtn", () =>
        {
            revisionNoteId = record.Id;
            revisionNoteText = "";
            revisionOldId = "";
            message = "给这条记忆写一句批注，不会改原文。";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "标过期", "nx-linkbtn", () =>
        {
            revisionOldId = record.Id;
            revisionNoteId = "";
            revisionNoteText = "";
            message = "选择一条新记录作为新结论；也可以只标记过期。";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        if (!withDelete) return;

        bool armed = string.Equals(recordPurgeArmed, record.Id, StringComparison.OrdinalIgnoreCase);
        if (armed)
        {
            Button(b, ref seq, "确认抹去", "nx-linkbtn danger", () =>
            {
                message = Module?.UiDeleteRecord(record.Id) ?? "模块未激活";
                recordPurgeArmed = "";
                levelEditorId = "";
                levelEditMessage = "";
                RefreshNow();
                StateHasChanged();
            });
            Button(b, ref seq, "取消", "nx-linkbtn", () =>
            {
                recordPurgeArmed = "";
                message = "已取消抹去。";
                StateHasChanged();
            });
            return;
        }

        Button(b, ref seq, "抹去", "nx-linkbtn danger", () =>
        {
            recordPurgeArmed = record.Id;
            recordLevelArmed = "";
            levelEditMessage = "";
            message = $"再点一次确认：抹去 L{record.Level}「{record.Title}」及其派生矿脉。"
                + (record.Level >= 5 ? "L5 心核会立即从随行提示词里消失。" : record.Level == 4 ? "L4 铭刻卡不再常驻。" : "L3 沉淀不再参与高权重检索。")
                + " 不想删就点「取消」。";
            StateHasChanged();
        });
    }

    void RecentLevelChip(RenderTreeBuilder b, ref int seq, string level, string label, int count, string color)
    {
        bool on = string.Equals(recentLevel, level, StringComparison.Ordinal);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-cat-chip" + (on ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            recentLevel = level;
            recentExpanded = false;
            StateHasChanged();
        }));
        b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{color}\"></i>");
        b.AddContent(seq++, $"{label} {count}");
        b.CloseElement();
    }

    // ─────────────────────────────────────────────────────────────
    // 近期记忆：排序 / 按天分组 / 日历
    // ─────────────────────────────────────────────────────────────

    static string DayKeyOf(NexusRecordCard card)
        => card.CreatedAt == default ? "" : card.CreatedAt.ToString("yyyy-MM-dd");

    static string DayLabelOf(DateTime date)
    {
        string[] week = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
        return $"{date:MM-dd} {week[(int)date.DayOfWeek]}";
    }

    static bool IsPromotedCard(NexusRecordCard card)
        => card.LevelFrom > 0
           || card.OriginText.StartsWith("升", StringComparison.Ordinal)
           || card.OriginText.StartsWith("折叠", StringComparison.Ordinal);

    void RecordTableRow(RenderTreeBuilder b, ref int seq, NexusRecordCard record)
    {
        b.OpenElement(seq++, "tr");
        b.AddMarkupContent(seq++, $"<td><span class=\"nx-badge l{record.Level}\">L{record.Level}</span></td>");
        string origin = record.OriginText.Length > 0
            ? $" <span class=\"nx-chip tiny orange\">{E(record.OriginText)}</span>"
            : "";
        b.AddMarkupContent(seq++, $"<td><b>{E(record.Title)}</b>{(record.Pinned ? " <span class=\"nx-pin\">常驻</span>" : "")}{VisibilityChip(record.Visibility)}{(record.Refuted ? " <span class=\"nx-chip tiny red\">已纠错</span>" : "")}{(NexusChannel.IsGroupScope(record.Scope) ? " <span class=\"nx-chip tiny blue\">群</span>" : "")}{(record.Kind == "联想" ? " <span class=\"nx-chip tiny purple\">联想</span>" : "")}{(record.MentionCount > 0 ? $" <span class=\"nx-chip tiny green\">热 {record.MentionCount}</span>" : "")}{(record.Superseded ? " <span class=\"nx-chip tiny orange\">已过期</span>" : record.RevisionMark.Length > 0 ? " <span class=\"nx-chip tiny green\">批注</span>" : "")}{(record.Cold ? " <span class=\"nx-chip tiny\">冷存</span>" : "")}{(record.FadeStage > 0 ? $" <span class=\"nx-chip tiny {(record.FadeStage >= 3 ? "red" : record.FadeStage == 2 ? "orange" : "")}\">褪色 {record.FadeStage}/3</span>" : "")}{origin}{(record.Archived ? " <span class=\"nx-muted\">已归档</span>" : "")}</td>");
        b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(record.TimeText)}</td>");
        b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(NexusText.Truncate(record.Summary, 90))}</td>");
        b.OpenElement(seq++, "td");
        RecordActions(b, ref seq, record, withDelete: true);
        b.CloseElement();
        b.CloseElement();
        if (string.Equals(levelEditorId, record.Id, StringComparison.OrdinalIgnoreCase))
            RenderLevelEditorRow(b, ref seq, record);
    }

    void RenderLevelEditorRow(RenderTreeBuilder b, ref int seq, NexusRecordCard record)
    {
        b.OpenElement(seq++, "tr");
        b.AddAttribute(seq++, "class", "nx-level-edit");
        b.OpenElement(seq++, "td");
        b.AddAttribute(seq++, "colspan", "5");
        b.AddMarkupContent(seq++, "<span class=\"nx-muted\">改层级：</span>");
        for (int lv = 1; lv <= 5; lv++)
        {
            int target = lv;
            bool current = record.Level == target;
            bool armed = string.Equals(recordLevelArmed, record.Id + ":" + target, StringComparison.Ordinal);
            Button(b, ref seq, current ? $"L{lv} 当前" : armed ? $"L{lv} 确认?" : $"L{lv}",
                "nx-linkbtn" + (current ? " on" : ""), () =>
            {
                string key = record.Id + ":" + target;
                if (target >= 4 && !string.Equals(recordLevelArmed, key, StringComparison.Ordinal))
                {
                    recordLevelArmed = key;
                    levelEditMessage = $"再点一次确认：升到 L{target}（{(target == 5 ? "心核，永远随行" : "铭刻，常驻")}）。";
                    StateHasChanged();
                    return;
                }
                levelEditMessage = Module?.UiChangeLevel(record.Id, target, true) ?? "模块未激活";
                message = levelEditMessage;
                recordLevelArmed = "";
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null || current);
        }
        Button(b, ref seq, "收起", "nx-linkbtn", () =>
        {
            levelEditorId = "";
            levelEditMessage = "";
            recordLevelArmed = "";
            StateHasChanged();
        });
        if (levelEditMessage.Length > 0)
            b.AddMarkupContent(seq++, $"<span class=\"nx-level-msg\">{E(levelEditMessage)}</span>");
        b.CloseElement();
        b.CloseElement();
    }

    void RenderRecordList(RenderTreeBuilder b, ref int seq, List<NexusRecordCard> rows)
    {
        if (rows.Count == 0)
        {
            b.AddMarkupContent(seq++, snapshot.RecordIndex.Count == 0
                ? "<div class=\"nx-empty\">穹顶还空着。开始聊天，或把旧存档并进来。</div>"
                : "<div class=\"nx-empty\">这一层还没有记忆。换个层级看看。</div>");
            return;
        }

        Dictionary<string, int> counts = rows.GroupBy(DayKeyOf).ToDictionary(g => g.Key, g => g.Count());
        b.OpenElement(seq++, "table");
        b.AddAttribute(seq++, "class", "nx-table");
        b.AddMarkupContent(seq++, "<thead><tr><th>层级</th><th>标题</th><th>时间</th><th>凝缩</th><th>操作</th></tr></thead>");
        b.OpenElement(seq++, "tbody");
        string lastDay = "";
        foreach (NexusRecordCard record in rows)
        {
            string day = DayKeyOf(record);
            if (day != lastDay)
            {
                string label = record.CreatedAt == default ? "未知日期" : DayLabelOf(record.CreatedAt);
                b.AddMarkupContent(seq++, $"<tr class=\"nx-day-sep\"><td colspan=\"5\">{E(label)} · {counts[day]} 条</td></tr>");
                lastDay = day;
            }
            RecordTableRow(b, ref seq, record);
        }
        b.CloseElement();
        b.CloseElement();
    }

    void RenderRecordCalendar(RenderTreeBuilder b, ref int seq)
    {
        DateTime month = string.IsNullOrWhiteSpace(calendarMonth) ? DefaultCalendarMonth() : ParseCalendarMonth(calendarMonth);
        DateTime first = new(month.Year, month.Month, 1);
        int offset = ((int)first.DayOfWeek + 6) % 7;
        int days = DateTime.DaysInMonth(month.Year, month.Month);
        Dictionary<string, List<NexusRecordCard>> byDay = snapshot.RecordIndex
            .Where(r => DayKeyOf(r).Length > 0)
            .GroupBy(DayKeyOf)
            .ToDictionary(g => g.Key, g => g.ToList());

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cal-nav");
        Button(b, ref seq, "‹", "nx-ghost small", () =>
        {
            calendarMonth = month.AddMonths(-1).ToString("yyyy-MM");
            selectedDay = "";
            StateHasChanged();
        });
        b.AddMarkupContent(seq++, $"<b>{month:yyyy年M月}</b>");
        Button(b, ref seq, "›", "nx-ghost small", () =>
        {
            calendarMonth = month.AddMonths(1).ToString("yyyy-MM");
            selectedDay = "";
            StateHasChanged();
        });
        Button(b, ref seq, "本月", "nx-ghost small", () =>
        {
            DateTime now = DateTime.Now;
            calendarMonth = new DateTime(now.Year, now.Month, 1).ToString("yyyy-MM");
            selectedDay = "";
            StateHasChanged();
        });
        if (selectedDay.Length > 0)
        {
            Button(b, ref seq, "清除选择", "nx-ghost small", () =>
            {
                selectedDay = "";
                StateHasChanged();
            });
        }
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cal");
        foreach (string w in new[] { "一", "二", "三", "四", "五", "六", "日" })
            b.AddMarkupContent(seq++, $"<div class=\"nx-cal-head\">{w}</div>");
        for (int i = 0; i < offset; i++)
            b.AddMarkupContent(seq++, "<div class=\"nx-cal-cell empty\"></div>");
        for (int d = 1; d <= days; d++)
        {
            DateTime date = new(month.Year, month.Month, d);
            string key = date.ToString("yyyy-MM-dd");
            List<NexusRecordCard> dayRows = byDay.TryGetValue(key, out List<NexusRecordCard>? found)
                ? found
                : new List<NexusRecordCard>();
            bool has = dayRows.Count > 0;
            bool on = string.Equals(selectedDay, key, StringComparison.Ordinal);
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-cal-cell" + (has ? " has" : "") + (on ? " on" : ""));
            if (has)
            {
                b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
                {
                    selectedDay = on ? "" : key;
                    calendarMonth = month.ToString("yyyy-MM");
                    StateHasChanged();
                }));
            }
            string badges = "";
            for (int lv = 1; lv <= 5; lv++)
            {
                int n = dayRows.Count(r => r.Level == lv);
                if (n > 0) badges += $"<span class=\"nx-badge l{lv}\">L{lv}·{n}</span>";
            }
            int up = dayRows.Count(IsPromotedCard);
            string upHtml = up > 0 ? $"<span class=\"nx-cal-up\">↑{up}</span>" : "";
            b.AddMarkupContent(seq++, $"<div class=\"nx-cal-date\">{d}</div><div class=\"nx-cal-badges\">{badges}{upHtml}</div>");
            b.CloseElement();
        }
        b.CloseElement();

        if (selectedDay.Length == 0)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">点日历里的一天，看那天写了什么；↑ 是升上来的（折叠 / 手动升层）。</div>");
            return;
        }

        DateTime selected = ParseCalendarDay(selectedDay);
        List<NexusRecordCard> rows = snapshot.RecordIndex
            .Where(r => string.Equals(DayKeyOf(r), selectedDay, StringComparison.Ordinal))
            .Where(r => recentLevel.Length == 0 || string.Equals(r.Level.ToString(), recentLevel, StringComparison.Ordinal))
            .ToList();
        rows = recentSort == "asc"
            ? rows.OrderBy(r => r.CreatedAt).ThenBy(r => r.Level).ToList()
            : rows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Level).ToList();
        b.AddMarkupContent(seq++, $"<div class=\"nx-cal-day-head\">{E(DayLabelOf(selected))} · 当天 {rows.Count} 条 <span class=\"nx-muted\">（{(recentSort == "asc" ? "老→新" : "新→老")}，按写入时间）</span></div>");
        if (rows.Count == 0)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">这天没有符合条件的记忆。换个层级或换一天。</div>");
            return;
        }
        b.OpenElement(seq++, "table");
        b.AddAttribute(seq++, "class", "nx-table");
        b.AddMarkupContent(seq++, "<thead><tr><th>层级</th><th>标题</th><th>时间</th><th>凝缩</th><th>操作</th></tr></thead>");
        b.OpenElement(seq++, "tbody");
        foreach (NexusRecordCard record in rows)
            RecordTableRow(b, ref seq, record);
        b.CloseElement();
        b.CloseElement();
    }

    DateTime DefaultCalendarMonth()
    {
        DateTime latest = DateTime.MinValue;
        foreach (NexusRecordCard card in snapshot.RecordIndex)
            if (card.CreatedAt != default && card.CreatedAt > latest) latest = card.CreatedAt;
        if (latest == DateTime.MinValue) latest = DateTime.Now;
        return new DateTime(latest.Year, latest.Month, 1);
    }

    static DateTime ParseCalendarMonth(string text)
    {
        if (DateTime.TryParseExact(text.Trim(), "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime month))
            return new DateTime(month.Year, month.Month, 1);
        DateTime now = DateTime.Now;
        return new DateTime(now.Year, now.Month, 1);
    }

    static DateTime ParseCalendarDay(string text)
    {
        if (DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime day))
            return day;
        return DateTime.Now;
    }

    static string TrailNode(string level, string name, int count, string color)
    {
        return $"""
            <div class="nx-trail-node">
              <span class="nx-trail-dot" style="background:{color};box-shadow:0 0 0 5px {color}22"></span>
              <b>{level}</b><span>{name}</span><em>{count}</em>
            </div>
            """;
    }

    static string LayerCard(string klass, string level, string title, string desc, int count,
        string unit, string secondaryText, string icon, bool highlight = false)
    {
        string extra = highlight ? " highlight" : "";
        return $"""
            <div class="nx-layer {klass}{extra}">
              <div class="nx-layer-top"><span class="nx-layer-icon">{icon}</span><span class="nx-layer-badge">{level}</span></div>
              <div class="nx-layer-title">{title} <span class="nx-muted">{level}</span></div>
              <div class="nx-layer-desc">{desc}</div>
              <div class="nx-layer-count">{count}<span class="nx-unit">{unit}</span></div>
              <div class="nx-layer-foot">{secondaryText}</div>
            </div>
            """;
    }

    static string Metric(string label, string value, string sub, string color)
    {
        return $"""
            <div class="nx-metric c-{color}">
              <div class="nx-metric-label"><span class="nx-mini-dot {color}"></span>{E(label)}</div>
              <div class="nx-metric-value">{E(value)}</div>
              <div class="nx-metric-sub">{E(sub)}</div>
            </div>
            """;
    }

    // ─────────────────────────────────────────────────────────────
    // 检索流水线
    // ─────────────────────────────────────────────────────────────

    void RenderPipelineTab(RenderTreeBuilder b, ref int seq)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">↺ 联想回溯 <span class=\"nx-muted\">本地词频 · 名字共鸣 · 关系涟漪 · 分光去重 · 预算收束</span></div>");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-searchbar");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input grow");
        b.AddAttribute(seq++, "placeholder", "输入测试查询，例如：角色的生日是什么时候？ / 上次排查视觉链路发生了什么");
        b.AddAttribute(seq++, "value", query);
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => query = e.Value?.ToString() ?? ""));
        b.CloseElement();
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input small");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => int.TryParse(e.Value?.ToString(), out topK)));
        for (int k = 1; k <= 10; k++)
            b.AddMarkupContent(seq++, $"<option value=\"{k}\"{(topK == k ? " selected" : "")}>Top-{k}</option>");
        b.CloseElement();
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input small");
        b.AddAttribute(seq++, "type", "number");
        b.AddAttribute(seq++, "step", "0.01");
        b.AddAttribute(seq++, "min", "0.01");
        b.AddAttribute(seq++, "max", "0.9");
        b.AddAttribute(seq++, "value", minScore.ToString("0.00"));
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (double.TryParse(e.Value?.ToString(), out double v)) minScore = Math.Clamp(v, 0.01, 0.9);
        }));
        b.CloseElement();
        Button(b, ref seq, searching ? "回溯中…" : "▷ 启动回溯", "nx-btn primary", async () =>
        {
            if (searching) return;
            if (string.IsNullOrWhiteSpace(query)) { message = "先给回溯一个线索。"; StateHasChanged(); return; }
            searching = true;
            message = "";
            StateHasChanged();
            try
            {
                trace = Module != null
                    ? await Module.UiSearchAsync(query, topK, minScore, CancellationToken.None)
                    : offlineEngine != null
                        ? await offlineEngine.RunSearchTraceAsync(query, topK, minScore, CancellationToken.None)
                        : null;
                if (trace != null) message = $"回溯完成：{trace.Hits.Count} 条 / {trace.ElapsedMs} ms / 约 {trace.EstimatedTokens} tokens";
            }
            catch (Exception e) { message = "回溯异常：" + e.Message; }
            finally
            {
                searching = false;
                RefreshNow();
                StateHasChanged();
            }
        }, disabled: searching);
        b.CloseElement();

        // 阶段节点
        List<SearchStage> stages = trace?.Stages ?? DefaultStages();
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-pipeline");
        for (int i = 0; i < stages.Count; i++)
        {
            SearchStage stage = stages[i];
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-stage");
            b.AddMarkupContent(seq++, $"<div class=\"nx-stage-dot {(i < 7 ? "g" : i < 10 ? "o" : "p")}\">{E(stage.Icon)}</div>");
            b.AddMarkupContent(seq++, $"<div class=\"nx-stage-name\">{E(stage.Name)}</div>");
            b.AddMarkupContent(seq++, stage.Out > 0 ? $"<div class=\"nx-stage-out\">{stage.Out}</div>" : "<div class=\"nx-stage-out dim\">—</div>");
            b.CloseElement();
            if (i < stages.Count - 1)
                AddHtml(b, ref seq, "<div class=\"nx-connector\"></div>");
        }
        b.CloseElement();

        if (trace == null)
        {
            AddHtml(b, ref seq, "<div class=\"nx-empty\">给中枢一个线索，看看潮水带回什么：每个阶段的候选数、耗时、最终手稿与 token 估算都会摊开。试炼不写入记忆，也不调用模型。</div>");
        }
        else
        {
            // 实体
            AddHtml(b, ref seq, $"<div class=\"nx-tagline\">拾到的名字：{(trace.Entities.Count == 0 ? "<span class=nx-muted>这次没有具名实体，只走词频</span>" : string.Join("、", trace.Entities.Select(E)))}</div>");

            // 阶段详情
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-stage-table");
            for (int i = 0; i < trace.Stages.Count; i++)
            {
                SearchStage stage = trace.Stages[i];
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-stage-row");
                b.AddMarkupContent(seq++, $"<span class=\"nx-stage-idx\">{i + 1:D2}</span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-stage-rname\">{E(stage.Icon)} {E(stage.Name)}</span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-stage-io\">{stage.In} → <b>{stage.Out}</b></span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-stage-ms\">{(stage.Ms > 0 ? stage.Ms.ToString("0.0") + " ms" : "")}</span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-stage-detail\">{E(stage.Detail)}</span>");
                b.CloseElement();
            }
            b.CloseElement();

            // 结果
            b.AddMarkupContent(seq++, "<div class=\"nx-card-title\" style=\"margin-top:16px\">回溯结果</div>");
            if (trace.Hits.Count == 0)
                AddHtml(b, ref seq, "<div class=\"nx-empty\">潮水没有带回东西。换个线索，或把分数闸门放低一点。</div>");
            foreach (SearchHit hit in trace.Hits)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-hit");
                b.AddMarkupContent(seq++, $"<div class=\"nx-hit-head\"><span class=\"nx-badge l{hit.Level}\">{E(hit.LevelText)}</span><b>{E(hit.Title)}</b><span class=\"nx-score\">{hit.Score:0.000}</span></div>");
                string reasonChips = string.Concat(hit.Reasons.Select(r => $"<span class=\"nx-chip tiny {ReasonClass(r)}\">{E(r)}</span>"));
                b.AddMarkupContent(seq++, $"<div class=\"nx-hit-meta\">{reasonChips}<span class=\"nx-muted\">{E(hit.TimeText)} · {E(hit.RecordId)} · BM25 {hit.Bm25:0.00} / 实体 {hit.EntityScore:0.00} / 图谱 {hit.GraphScore:0.00} / 形状 {hit.ShapeScore:0.00} / 处境 {hit.SituationScore:0.00}</span></div>");
                b.AddMarkupContent(seq++, $"<div class=\"nx-hit-text\">{E(hit.Snippet)}</div>");
                Button(b, ref seq, "翻阅全文", "nx-linkbtn", () =>
                {
                    detailId = hit.RecordId;
                    detailText = OpenRecord(hit.RecordId);
                    StateHasChanged();
                });
                b.CloseElement();
            }

            // 最终浮现手稿
            AddHtml(b, ref seq, $"<div class=\"nx-card-title\" style=\"margin-top:16px\">浮现手稿 <span class=\"nx-muted\">约 {trace.EstimatedTokens} tokens</span></div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre block");
            b.AddContent(seq++, string.IsNullOrWhiteSpace(trace.FinalBlock) ? "（空）" : trace.FinalBlock);
            b.CloseElement();

            // 候选
            if (trace.Candidates.Count > 0)
            {
                AddHtml(b, ref seq, "<div class=\"nx-card-title\" style=\"margin-top:16px\">候选潮汐（前 30）</div>");
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-candidate-grid");
                foreach (SearchCandidate c in trace.Candidates)
                    b.AddMarkupContent(seq++, $"<div class=\"nx-candidate\"><span class=\"nx-badge l{c.Level}\">L{c.Level}</span><span class=\"nx-cand-title\">{E(NexusText.Truncate(c.Title, 30))}</span><span class=\"nx-cand-score\">{c.Score:0.00}</span></div>");
                b.CloseElement();
            }
        }
        b.CloseElement();
    }

    static List<SearchStage> DefaultStages()
    {
        string[] names = { "唤醒判定", "名字拾取", "词粒切分", "词频共鸣", "熟人命中", "关系涟漪", "语义回声", "多路合流", "新近调序", "分光去重", "杂音滤除", "预算收束", "回溯完成" };
        string[] icons = { "◉", "◈", "⌘", "▤", "◎", "⌁", "✧", "∑", "⇅", "⋔", "⌫", "▣", "✓" };
        var list = new List<SearchStage>();
        for (int i = 0; i < names.Length; i++)
            list.Add(new SearchStage { Name = names[i], Icon = icons[i], In = 0, Out = 0, Detail = "" });
        return list;
    }

    // ─────────────────────────────────────────────────────────────
    // 事实池
    // ─────────────────────────────────────────────────────────────

    void RenderFactsTab(RenderTreeBuilder b, ref int seq)
    {
        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">事实矿脉</div><div class="nx-section-sub">从记忆里淘出的主体/属性/值 · 矛盾只标记、不自动注入，等拍板</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip green">在脉 {snapshot.Facts.Count(f => f.Status == "active")}</span>
                <span class="nx-chip orange">矛盾 {snapshot.FactConflicts}</span>
                <span class="nx-chip gray">褪色 {snapshot.FactSuperseded}</span>
                {(snapshot.MutedFactCount > 0 ? $"<span class=\"nx-chip gray\">静音 {snapshot.MutedFactCount}</span>" : "")}
              </div>
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-searchbar");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input grow");
        b.AddAttribute(seq++, "placeholder", "过滤：主体 / 属性 / 值");
        b.AddAttribute(seq++, "value", factQuery);
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { factQuery = e.Value?.ToString() ?? ""; factPurgeArmed = false; StateHasChanged(); }));
        b.CloseElement();
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input small");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { factStatus = e.Value?.ToString() ?? ""; factPurgeArmed = false; StateHasChanged(); }));
        b.AddMarkupContent(seq++, $"<option value=\"\"{(factStatus == "" ? " selected" : "")}>全部矿层</option>");
        b.AddMarkupContent(seq++, $"<option value=\"active\"{(factStatus == "active" ? " selected" : "")}>在脉</option>");
        b.AddMarkupContent(seq++, $"<option value=\"conflict\"{(factStatus == "conflict" ? " selected" : "")}>矛盾</option>");
        b.AddMarkupContent(seq++, $"<option value=\"superseded\"{(factStatus == "superseded" ? " selected" : "")}>褪色</option>");
        b.CloseElement();
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input small");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => { factCategory = e.Value?.ToString() ?? ""; factPurgeArmed = false; StateHasChanged(); }));
        b.AddMarkupContent(seq++, $"<option value=\"\"{(factCategory == "" ? " selected" : "")}>全部分类</option>");
        foreach (string cat in snapshot.Facts.Select(x => x.Category).Distinct().OrderBy(x => x).Take(30))
            b.AddMarkupContent(seq++, $"<option value=\"{E(cat)}\"{(factCategory == cat ? " selected" : "")}>{E(CategoryText(cat))}</option>");
        b.CloseElement();
        Button(b, ref seq, "矿脉巡检", "nx-ghost", () =>
        {
            message = Module?.UiAuditFacts() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        });
        Button(b, ref seq, "清醒审计", "nx-ghost", async () =>
        {
            message = "正在对照原文核对事实……";
            StateHasChanged();
            message = Module == null ? "模块未激活" : await Module.UiDreamAuditAsync();
            RefreshNow();
            StateHasChanged();
        });
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cat-row");
        FactScopeChip(b, ref seq, "", "全部矿层", snapshot.Facts.Count, "#64748b");
        FactScopeChip(b, ref seq, "main", "主池", snapshot.Facts.Count(f => !NexusChannel.IsGroupScope(f.Scope)), "#10b981");
        FactScopeChip(b, ref seq, "group", "群池", snapshot.Facts.Count(f => NexusChannel.IsGroupScope(f.Scope)), "#0ea5e9");
        b.CloseElement();

        List<NexusFactCard> facts = snapshot.Facts
            .Where(f => string.IsNullOrWhiteSpace(factScope)
                        || (factScope == "main" && !NexusChannel.IsGroupScope(f.Scope))
                        || (factScope == "group" && NexusChannel.IsGroupScope(f.Scope)))
            .Where(f => string.IsNullOrWhiteSpace(factStatus) || f.Status == factStatus)
            .Where(f => string.IsNullOrWhiteSpace(factCategory) || f.Category == factCategory)
            .Where(f => string.IsNullOrWhiteSpace(factQuery)
                        || f.Subject.Contains(factQuery, StringComparison.OrdinalIgnoreCase)
                        || f.Attribute.Contains(factQuery, StringComparison.OrdinalIgnoreCase)
                        || f.Value.Contains(factQuery, StringComparison.OrdinalIgnoreCase))
            .Take(200)
            .ToList();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, factPurgeArmed ? $"确认抹去 {facts.Count} 条" : $"抹去筛出的 {facts.Count} 条",
            factPurgeArmed ? "nx-btn danger" : "nx-ghost", () =>
        {
            if (!factPurgeArmed)
            {
                if (facts.Count == 0) { message = "当前筛网没有可抹去的矿脉。"; StateHasChanged(); return; }
                factPurgeArmed = true;
                message = $"再点一次确认：将抹去当前筛出的 {facts.Count} 条矿脉，并静音这些值（以后不会再抽取）。";
                StateHasChanged();
                return;
            }
            message = Module?.UiPurgeFacts(factStatus, factCategory, factQuery, factScope) ?? "模块未激活";
            factPurgeArmed = false;
            RefreshNow();
            StateHasChanged();
        }, disabled: facts.Count == 0);
        if (snapshot.MutedFactCount > 0)
            Button(b, ref seq, $"解除静音 {snapshot.MutedFactCount}", "nx-ghost", () =>
            {
                message = Module?.UiClearMutedFacts() ?? "模块未激活";
                RefreshNow();
                StateHasChanged();
            });
        AddHtml(b, ref seq, "<span class=\"nx-muted\">「褪色」只停用；「抹去」会连值一起静音，防止下次萃取又抽出来。</span>");
        b.CloseElement();

        if (facts.Count == 0)
            AddHtml(b, ref seq, "<div class=\"nx-empty\">这段矿脉还没有可用事实。萃取后会自动淘出；也可以在铭刻 L3 时写“主体|属性|值”。</div>");
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table facts");
            b.AddMarkupContent(seq++, "<thead><tr><th>主体</th><th>属性</th><th>值</th><th>矿类</th><th>证据</th><th>状态</th><th>矿源</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusFactCard fact in facts)
            {
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td><b>{E(fact.Subject)}</b>{(fact.Pinned ? " <span class=\"nx-pin\">常驻</span>" : "")}{VisibilityChip(fact.Visibility)}</td>");
                b.AddMarkupContent(seq++, $"<td>{E(fact.Attribute)}</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-fact-value\">{E(NexusText.Truncate(fact.Value, 160))}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny\">{E(CategoryText(fact.Category))}</span></td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny {EvidenceClass(fact.Evidence)}\">{E(EvidenceText(fact.Evidence))}</span>{(fact.Stale ? " <span class=\"nx-chip tiny orange\">待确认</span>" : "")}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-status {E(fact.Status)}\">{StatusText(fact.Status)}</span></td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{(NexusChannel.IsGroupScope(fact.Scope) ? $"<span class=\"nx-chip tiny blue\">{E(fact.ScopeLabel)}</span> " : "")}{E(fact.SourceRecordId)}<br/>确认 {E(fact.ConfirmedText)}{(fact.AuditText.Length > 0 ? $" <span class=\"nx-chip tiny gray\">{E(fact.AuditText)}</span>" : "")}</td>");
                b.OpenElement(seq++, "td");
                if (fact.Status != "conflict" && fact.Stale)
                    Button(b, ref seq, "确认", "nx-linkbtn", () =>
                    {
                        message = Module?.UiConfirmFact(fact.Id) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                if (fact.Status == "conflict")
                    Button(b, ref seq, "保留这条", "nx-linkbtn", () =>
                    {
                        message = Module?.UiKeepFact(fact.Id) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                if (NexusChannel.IsGroupScope(fact.Scope))
                    Button(b, ref seq, "收进主池", "nx-linkbtn", () =>
                    {
                        message = Module?.UiPromoteScope(fact.Id) ?? "模块未激活";
                        RefreshNow();
                        StateHasChanged();
                    }, disabled: offlineReadOnly || Module == null);
                if (fact.Status != "active")
                    Button(b, ref seq, "归脉", "nx-linkbtn", () =>
                    {
                        message = Module?.UiSetFactStatus(fact.Id, "active") ?? "";
                        RefreshNow();
                        StateHasChanged();
                    });
                if (fact.Status == "active")
                    Button(b, ref seq, "褪色", "nx-linkbtn", () =>
                    {
                        message = Module?.UiSetFactStatus(fact.Id, "superseded") ?? "";
                        RefreshNow();
                        StateHasChanged();
                    });
                Button(b, ref seq, VisibilityAction(fact.Visibility), "nx-linkbtn", () =>
                {
                    message = Module?.UiSetFactVisibility(fact.Id, NextVisibility(fact.Visibility)) ?? "";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                Button(b, ref seq, "抹去", "nx-linkbtn danger", () =>
                {
                    message = Module?.UiDeleteFact(fact.Id) ?? "";
                    RefreshNow();
                    StateHasChanged();
                });
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }
        b.CloseElement();
    }

    static string VisibilityChip(string? visibility)
        => NexusEngine.NormalizeVisibility(visibility) switch
        {
            "secret" => " <span class=\"nx-chip tiny orange\">秘密</span>",
            "never_say" => " <span class=\"nx-chip tiny red\">禁言</span>",
            _ => ""
        };

    static string NextVisibility(string? visibility)
        => NexusEngine.NormalizeVisibility(visibility) switch
        {
            "normal" => "secret",
            "secret" => "never_say",
            _ => "normal"
        };

    static string VisibilityAction(string? visibility)
        => NexusEngine.NormalizeVisibility(visibility) switch
        {
            "normal" => "设秘密",
            "secret" => "设禁言",
            _ => "恢复自动"
        };

    static string StatusText(string status) => status switch
    {
        "active" => "在脉",
        "conflict" => "矛盾",
        "superseded" => "褪色",
        "archived" => "封存",
        _ => status
    };

    static string EvidenceText(string? evidence) => NexusFact.EvidenceLabel(evidence);

    static string ReasonClass(string? reason) => (reason ?? "") switch
    {
        "字面" => "blue",
        "实体" => "purple",
        "关联" => "orange",
        "标题" => "purple",
        "向量" => "blue",
        "形状" => "green",
        "处境" => "green",
        "时间窗" => "gray",
        "情绪" => "orange",
        _ => "gray"
    };

    static string EvidenceClass(string? evidence) => (evidence ?? "").Trim().ToLowerInvariant() switch
    {
        "self" => "green",
        "observed" => "green",
        "external" => "blue",
        _ => "gray"
    };

    static string CategoryText(string category) => category switch
    {
        "person" => "人物",
        "event" => "事件",
        "fact" => "事实",
        "rule" => "规则",
        "relation" => "关系",
        "general" => "杂项",
        _ => category
    };

    // ─────────────────────────────────────────────────────────────
    // 浮现调度
    // ─────────────────────────────────────────────────────────────

    NexusPromptPreview? PromptPreview()
    {
        try
        {
            if (Module != null) return Module.UiPromptPreview();
            if (offlineEngine != null) return offlineEngine.BuildPromptPreview();
        }
        catch { }
        return null;
    }

    void RenderSurfaceTab(RenderTreeBuilder b, ref int seq)
    {
        bool surfaceOn = Configuration?.EnableSurfaceChannel == true;
        string mode = (Configuration?.SurfaceMode ?? "related").Trim().ToLowerInvariant();
        string modeText = mode switch
        {
            "forgotten" => "最久没被想起",
            "important" => "重要优先",
            "random" => "随机",
            "recent" => "最近优先",
            _ => "顺着当前线索"
        };
        string lastAt = snapshot.LastSurfaceAt == default ? "还没浮现过" : NexusText.ShortDate(snapshot.LastSurfaceAt);
        string dailyLimitText = snapshot.SurfaceDailyLimit > 0 ? snapshot.SurfaceDailyLimit.ToString() : "不限";
        bool atDailyLimit = snapshot.SurfaceDailyLimit > 0 && snapshot.SurfaceToday >= snapshot.SurfaceDailyLimit;

        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">潮生旧忆</div><div class="nx-section-sub">线索之外的主动想起 · 纪念日 / 到期约定 / 轻预感 / 弱世界线索 · 参数全可调</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip {(surfaceOn ? "green" : "gray")}">{(surfaceOn ? "频道在线" : "频道静默")}</span>
                <span class="nx-chip blue">{E(modeText)}</span>
                <span class="nx-chip orange">到期 {snapshot.DueLoopCount}</span>
                <span class="nx-chip purple">临近 {snapshot.UpcomingLoopCount}</span>
                <span class="nx-chip purple">今日 {snapshot.SurfaceToday}/{E(dailyLimitText)}</span>
              </div>
            </div>
            <div class="nx-metric-grid four">
              {Metric("今日浮现", $"{snapshot.SurfaceToday} / {E(dailyLimitText)}", "每日上限", atDailyLimit ? "orange" : "green")}
              {Metric("累计浮现", snapshot.SurfaceTotal.ToString(), lastAt, "blue")}
              {Metric("世界线索", snapshot.WorldThreads.Count.ToString(), "人物 / 地点 / 话题", "purple")}
              {Metric("单次预算", $"{Configuration?.SurfaceBudgetChars ?? 0} 字", $"取 {Configuration?.SurfaceTopK ?? 0} 条", "orange")}
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">频道开关 <span class=\"nx-muted\">改动即时生效，数值参数在下方中枢调参</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-toggle-grid");
        Toggle(b, ref seq, "启用浮现频道", surfaceOn, v => Configuration!.EnableSurfaceChannel = v);
        Toggle(b, ref seq, "浮现写成自传体记忆", Configuration?.SurfaceAsMemory == true, v => Configuration!.SurfaceAsMemory = v);
        Toggle(b, ref seq, "回忆写成她自己的记忆", Configuration?.RecallAsMemory == true, v => Configuration!.RecallAsMemory = v);
        Toggle(b, ref seq, "允许群聊浮现", Configuration?.SurfaceAllowGroup == true, v => Configuration!.SurfaceAllowGroup = v);
        Toggle(b, ref seq, "群聊可用主池旧事", Configuration?.SurfaceMainPoolInGroup == true, v => Configuration!.SurfaceMainPoolInGroup = v);
        Toggle(b, ref seq, "弱世界模型", Configuration?.EnableWeakWorld == true, v => Configuration!.EnableWeakWorld = v);
        Toggle(b, ref seq, "纪念日召回", Configuration?.EnableAnniversaryRecall == true, v => Configuration!.EnableAnniversaryRecall = v);
        Toggle(b, ref seq, "未完成到期提醒", Configuration?.EnableOpenLoopDueRecall == true, v => Configuration!.EnableOpenLoopDueRecall = v);
        Toggle(b, ref seq, "轻预感", Configuration?.EnableLightPrescience == true, v => Configuration!.EnableLightPrescience = v);
        b.CloseElement();
        AddHtml(b, ref seq, $"""
            <div class="nx-chip-row" style="margin-top:9px">
              <span class="nx-chip">间隔 {Configuration?.SurfaceEveryMessages ?? 0} 条</span>
              <span class="nx-chip">间隔 {Configuration?.SurfaceEveryMinutes ?? 0} 分</span>
              <span class="nx-chip">冷却 {Configuration?.SurfaceCooldownMinutes ?? 0} 分</span>
              <span class="nx-chip">醒目冷却 {Configuration?.TimedSurfaceCooldownMinutes ?? 0} 分</span>
              <span class="nx-chip">概率 {(Configuration?.SurfaceChance ?? 0):P0}</span>
              <span class="nx-chip">去重 {Configuration?.SurfaceDedupeHours ?? 0} 小时</span>
              <span class="nx-chip">预感视野 {Configuration?.PrescienceHorizonDays ?? 0} 天</span>
              <span class="nx-chip">安静 {E(Configuration?.SurfaceQuietStart ?? "")}~{E(Configuration?.SurfaceQuietEnd ?? "")}</span>
            </div>
            """);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">弱世界线索 <span class=\"nx-muted\">最近对话里还在活跃的人 / 地点 / 话题 · 本地抽取，不调模型</span></div>");
        if (snapshot.WorldThreads.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有世界线索。聊几句，或刷新快照后再看。</div>");
        else
        {
            var worldChips = new System.Text.StringBuilder();
            foreach (NexusWorldThread thread in snapshot.WorldThreads)
            {
                string tone = thread.Kind switch { "person" => "purple", "place" => "blue", "open_loop" => "orange", _ => "green" };
                worldChips.Append($"<span class=\"nx-chip tiny {tone}\">{E(thread.KindLabel)} · {E(thread.Term)}</span>");
            }
            AddHtml(b, ref seq, "<div class=\"nx-chip-row\">" + worldChips + "</div>");
            AddHtml(b, ref seq, $"<span class=\"nx-muted\">更新于 {E(lastAt)} · 情绪 {E(snapshot.WorldMood)}</span>");
        }
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">挑选方式 <span class=\"nx-muted\">在中枢调参里改；主池 / 群池规则不变</span></div>");
        AddHtml(b, ref seq, """
            <div class="nx-chip-row">
              <span class="nx-chip green">related · 顺当前线索</span>
              <span class="nx-chip blue">forgotten · 最久没被想起</span>
              <span class="nx-chip purple">important · 层级与采用最多</span>
              <span class="nx-chip orange">random · 随机</span>
              <span class="nx-chip gray">recent · 最近优先</span>
            </div>
            <div class="nx-muted" style="margin-top:7px">有线索回溯的那一轮会让位；secret / never_say 永不浮现；同一条在去重窗口内不重复；浮现不算「采用」，只记「抓取」与保鲜。</div>
            """);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">模型预感 <span class=\"nx-muted\">可选 · 低频调用萃取模型 · 只作素材，不写成事实</span></div>");
        AddHtml(b, ref seq, $"""
            <div class="nx-chip-row">
              <span class="nx-chip {(snapshot.ModelPrescienceEnabled ? "green" : "gray")}">{(snapshot.ModelPrescienceEnabled ? "已启用" : "已关闭")}</span>
              <span class="nx-chip blue">运行 {snapshot.PrescienceRuns} 次</span>
              <span class="nx-chip purple">素材 {snapshot.PrescienceMaterials.Count}</span>
              <span class="nx-chip">{E(Configuration?.PrescienceEveryMessages.ToString() ?? "0")} 条触发</span>
              <span class="nx-chip">{E(Configuration?.PrescienceEveryHours.ToString() ?? "0")} 小时触发</span>
              <span class="nx-chip">作废 {E(Configuration?.PrescienceTtlHours.ToString() ?? "0")} 小时</span>
            </div>
            """);
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-toggle-grid");
        Toggle(b, ref seq, "启用模型预感", snapshot.ModelPrescienceEnabled, v => Configuration!.EnableModelPrescience = v);
        b.CloseElement();
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "跑一次预感", "nx-btn", async () =>
        {
            message = "模型正在酝酿预感…";
            await InvokeAsync(StateHasChanged);
            message = await (Module?.UiPrescienceNowAsync() ?? Task.FromResult("模块未激活"));
            await RefreshAsync();
        }, disabled: offlineReadOnly || Module == null);
        b.CloseElement();
        AddHtml(b, ref seq, "<div class=\"nx-muted\" style=\"margin-top:6px\">自动运行要同时启用浮现频道；手动试跑不受限。素材只作提示，不写成事实、不进画像。</div>");
        if (snapshot.PrescienceMaterials.Count == 0)
            AddHtml(b, ref seq, "<div class=\"nx-empty\">还没有模型预感素材。启用后攒够消息或到时间才会跑一次；也可以手动试跑。素材只是提示，不会写成事实。</div>");
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>预感</th><th>检索词</th><th>状态</th><th>期限</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusPrescienceMaterial material in snapshot.PrescienceMaterials)
            {
                string statusText = material.Status switch
                {
                    "hit" => "应验",
                    "missed" => "未应验",
                    "expired" => "过期",
                    _ => "待验"
                };
                string tone = material.Status switch
                {
                    "hit" => "green",
                    "missed" => "gray",
                    "expired" => "gray",
                    _ => "orange"
                };
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td>{E(material.Text)}<div class=\"nx-muted\">置信 {(material.Confidence * 100):0}%</div></td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(NexusText.Truncate(material.Query, 40))}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny {tone}\">{E(statusText)}</span>{(material.Status == "hit" ? " <span class=\"nx-chip tiny blue\">聊到了</span>" : "")}</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">到点 {E(NexusText.ShortDate(material.DueAt))}<br/>作废 {E(NexusText.ShortDate(material.RemoveAt))}</td>");
                b.OpenElement(seq++, "td");
                Button(b, ref seq, "删掉", "nx-linkbtn danger", () =>
                {
                    message = Module?.UiDeletePrescienceMaterial(material.Id) ?? "模块未激活";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }
        AddHtml(b, ref seq, $"<span class=\"nx-muted\">{E(snapshot.LastPrescienceResult)}</span>");
        b.CloseElement();

        if (!string.IsNullOrWhiteSpace(snapshot.LastSurfaceBlock))
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">最近一次浮现 <span class=\"nx-muted\">{E(lastAt)} · {E(NexusText.Truncate(snapshot.LastSurfaceQuery, 40))}</span></div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre block");
            b.AddContent(seq++, snapshot.LastSurfaceBlock);
            b.CloseElement();
            b.CloseElement();
        }
        else
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有主动浮现。先启用频道，等累计消息或时间到点；有线索回溯的那一轮会让位。</div>");
            b.CloseElement();
        }
    }

    void RenderGatingTab(RenderTreeBuilder b, ref int seq)
    {
        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">浮现调度</div><div class="nx-section-sub">决定哪些旧事、在什么时候、以多大预算浮出水面</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip green">浮现命中 {snapshot.HitRate:P1}</span>
                <span class="nx-chip blue">浮现开销 {snapshot.InjectedTokens:0} tokens</span>
                <span class="nx-chip {(snapshot.MoodValence >= 0.2 ? "green" : snapshot.MoodValence <= -0.2 ? "orange" : "purple")}">情绪 {E(snapshot.MoodLabel)}</span>
                <span class="nx-chip purple">联想 {snapshot.RuminationToday}/{snapshot.RuminationLimit}</span>
                <span class="nx-chip purple">冷却 {Configuration?.RecallCooldownSeconds ?? 0}s</span>
                <span class="nx-chip purple">不应期 {Configuration?.RecallFatigueHours ?? 0}h</span>
                <span class="nx-chip blue">星图 {Configuration?.GraphMaxHops ?? 0} 跳 · λ{Configuration?.GraphHopDecay ?? 0:0.00}</span>
                <span class="nx-chip {(Configuration?.EnableGraphAssociativeRecall == true ? "green" : "gray")}">图联想 ≥{Configuration?.GraphAssociativeFloor ?? 0:0.00}</span>
              </div>
            </div>
            <div class="nx-metric-grid four">
              {Metric("自发联想", Configuration?.AutoRecall == true ? "开" : "关", $"线索优先 {(Configuration?.RecallOnlyOnCue == true ? "是" : "否")}", Configuration?.AutoRecall == true ? "green" : "red")}
              {Metric("书签预算", $"{Configuration?.RecallBudgetChars ?? 0} 字", $"取回 {Configuration?.RecallTopK ?? 0} 条", "blue")}
              {Metric("心核常驻", Configuration?.InjectCoreMemory == true ? $"{snapshot.CoreChars} 字" : "关", $"预算 {snapshot.CoreBudget}", "purple")}
              {Metric("近忆（桌面/私聊）", Configuration?.InjectRecentDigest == true ? $"{Configuration?.RecentDigestCount ?? 0} 条" : "关", $"每条 {Configuration?.RecentDigestChars ?? 0} 字 · 群聊不附", "orange")}
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">调度开关 <span class=\"nx-muted\">改动即时生效，并同步到下方中枢调参</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-toggle-grid");

        Toggle(b, ref seq, "自然语言注入", Configuration?.NaturalInjection == true, v => Configuration!.NaturalInjection = v);
        Toggle(b, ref seq, "自发联想", Configuration?.AutoRecall == true, v => Configuration!.AutoRecall = v);
        Toggle(b, ref seq, "只在潮汐线索浮现", Configuration?.RecallOnlyOnCue == true, v => Configuration!.RecallOnlyOnCue = v);
        Toggle(b, ref seq, "回忆不应期", Configuration?.EnableRecallFatigue == true, v => Configuration!.EnableRecallFatigue = v);
        Toggle(b, ref seq, "显式回忆图联想", Configuration?.EnableGraphAssociativeRecall == true, v => Configuration!.EnableGraphAssociativeRecall = v);
        Toggle(b, ref seq, "自动萃取 L1", Configuration?.AutoCompress == true, v => Configuration!.AutoCompress = v);
        Toggle(b, ref seq, "萃取时借用模型", Configuration?.UseLlmCompression == true, v => Configuration!.UseLlmCompression = v);
        Toggle(b, ref seq, "心核常驻", Configuration?.InjectCoreMemory == true, v => Configuration!.InjectCoreMemory = v);
        Toggle(b, ref seq, "近忆（桌面/私聊）", Configuration?.InjectRecentDigest == true, v => Configuration!.InjectRecentDigest = v);
        Toggle(b, ref seq, "铭刻卡常驻", Configuration?.InjectPinnedCards == true, v => Configuration!.InjectPinnedCards = v);
        Toggle(b, ref seq, "本地织卷", Configuration?.EnableFolding == true, v => Configuration!.EnableFolding = v);
        Toggle(b, ref seq, "事实矿脉", Configuration?.EnableFactPool == true, v => Configuration!.EnableFactPool = v);
        Toggle(b, ref seq, "关系星图", Configuration?.EnableGraph == true, v => Configuration!.EnableGraph = v);
        Toggle(b, ref seq, "潮汐记录", Configuration?.EnableEventLog == true, v => Configuration!.EnableEventLog = v);
        b.CloseElement();
        b.CloseElement();

        // 关系基线 + 未完成事项
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">关系与未完成事项 <span class=\"nx-muted\">慢变状态 · 跨天继承 · 只记录不替你决定</span></div>");
        AddHtml(b, ref seq, $"<div class=\"nx-chip-row\"><span class=\"nx-chip blue\">熟悉度 {snapshot.Familiarity:P0}</span><span class=\"nx-chip green\">信任 {snapshot.Trust:P0}</span><span class=\"nx-chip purple\">互动 {snapshot.InteractionCount}</span><span class=\"nx-chip {(snapshot.RecentTone == "亲近" ? "green" : snapshot.RecentTone == "有点疏远" ? "orange" : "blue")}\">最近 {E(snapshot.RecentTone)}</span></div>");
        if (snapshot.OpenLoops.Count == 0)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有没聊完的事。出现「改天 / 下次 / 还没 / 要不要」这类约定时会自动记下。</div>");
        }
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>事项</th><th>状态</th><th>最近提及</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusOpenLoop loop in snapshot.OpenLoops)
            {
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td>{E(loop.Text)}</td>");
                b.AddMarkupContent(seq++, loop.Status == "needs_review"
                    ? "<td><span class=\"nx-chip tiny orange\">待复核</span></td>"
                    : "<td><span class=\"nx-chip tiny blue\">进行中</span></td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(NexusText.ShortDate(loop.LastMention))}</td>");
                b.OpenElement(seq++, "td");
                Button(b, ref seq, "了结", "nx-linkbtn", () =>
                {
                    message = Module?.UiCloseOpenLoop(loop.Id) ?? "模块未激活";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                Button(b, ref seq, "删除", "nx-linkbtn danger", () =>
                {
                    message = Module?.UiDeleteOpenLoop(loop.Id) ?? "模块未激活";
                    RefreshNow();
                    StateHasChanged();
                }, disabled: offlineReadOnly || Module == null);
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }
        AddHtml(b, ref seq, "<span class=\"nx-muted\">到了约定时间或长期没再提，会标「待复核」；不会自动当已完成。</span>");
        b.CloseElement();

        // 常驻提示词预览：本地拼装，零 token
        NexusPromptPreview? preview = PromptPreview();
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">常驻提示词预览 <span class=\"nx-muted\">本地拼装 · 零 token · 每轮随行的心核 / 铭刻 / 近忆</span></div>");
        if (preview == null || preview.Text.Length == 0)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">模块未激活，或常驻段已全部关闭。</div>");
        }
        else
        {
            var chips = new System.Text.StringBuilder();
            chips.Append($"<span class=\"nx-chip blue\">{preview.Text.Length} 字</span>");
            chips.Append($"<span class=\"nx-chip purple\">约 {preview.Tokens} tokens</span>");
            foreach (NexusPromptSection section in preview.Sections)
            {
                string tone = section.Truncated ? "orange" : section.Items > 0 ? "green" : "";
                string size = section.Budget > 0 ? $"{section.Chars}/{section.Budget}" : section.Chars.ToString();
                string skip = section.Skipped > 0 ? $" · 跳过 {section.Skipped}" : "";
                string indexed = section.Indexed > 0 ? $" · 索引 {section.Indexed}" : "";
                chips.Append($"<span class=\"nx-chip {tone}\">{E(section.Name)} {size}{skip}{indexed}</span>");
            }
            AddHtml(b, ref seq, "<div class=\"nx-chip-row\">" + chips + "</div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, preview.Text);
            b.CloseElement();
            AddHtml(b, ref seq, "<div class=\"nx-muted\" style=\"margin-top:6px\">心核溢出不丢：前几条保留全文，其余只留标题与记忆号；原文用 memory_open 读回。</div>");
        }
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">最近浮现</div>");
        if (snapshot.Injections.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有旧的潮水浮上来。聊天里出现「上次 / 之前 / 还记得」或明确名字时，调度才会放行。</div>");
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>时间</th><th>线索</th><th>带回</th><th>共鸣</th><th>字数</th><th>Token</th><th>方式</th><th>手稿</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusInjectionRow row in snapshot.Injections)
            {
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(row.TimeText)}</td>");
                b.AddMarkupContent(seq++, $"<td>{E(NexusText.Truncate(row.Query, 40))}</td>");
                b.AddMarkupContent(seq++, $"<td>{row.Hits}</td>");
                b.AddMarkupContent(seq++, $"<td>{row.TopScore:0.00}</td>");
                b.AddMarkupContent(seq++, $"<td>{row.Chars}</td>");
                b.AddMarkupContent(seq++, $"<td>{row.Tokens}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny\">{E(row.Kind)}</span>{(NexusChannel.IsGroupScope(row.Scope) ? $" <span class=\"nx-chip tiny blue\">{E(NexusChannel.ScopeLabel(row.Scope))}</span>" : "")}</td>");
                b.OpenElement(seq++, "td");
                Button(b, ref seq, "重温", "nx-linkbtn", () =>
                {
                    detailId = row.TimeText;
                    detailText = row.Block;
                    StateHasChanged();
                });
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }
        b.CloseElement();

        if (!string.IsNullOrWhiteSpace(snapshot.LastRecallBlock))
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-card");
            b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">最近浮现手稿 <span class=\"nx-muted\">{E(snapshot.LastRecallQuery)}</span></div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre block");
            b.AddContent(seq++, snapshot.LastRecallBlock);
            b.CloseElement();
            b.CloseElement();
        }
    }

    void SaveConfig()
    {
        ConfigurationSystem.SetConfiguration(ModuleType, Configuration, Character?.StorageKey ?? "");
        if (Module != null) Module.Configuration = Configuration;
    }

    void Toggle(RenderTreeBuilder b, ref int seq, string label, bool value, Action<bool> setter)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "class", "nx-toggle");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "checkbox");
        b.AddAttribute(seq++, "checked", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            bool v = e.Value is bool bv ? bv : string.Equals(e.Value?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
            setter(v);
            SaveConfig();
            StateHasChanged();
        }));
        b.CloseElement();
        b.AddMarkupContent(seq++, $"<span>{E(label)}</span>");
        b.CloseElement();
    }

    // ─────────────────────────────────────────────────────────────
    // 语义回声
    // ─────────────────────────────────────────────────────────────

    void RenderVectorTab(RenderTreeBuilder b, ref int seq)
    {
        bool configured = snapshot.VectorEnabled;
        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">语义回声</div><div class="nx-section-sub">可选语义增强 · 默认静默 · 只对新记录发声一次</div></div>
              <div class="nx-chip-row"><span class="nx-chip {(configured ? "green" : "gray")}">{(configured ? "已接通" : "静默中")}</span></div>
            </div>
            <div class="nx-card">
              <div class="nx-vector-status">
                <div class="nx-vector-ring {(configured ? "on" : "")}"><span>{snapshot.VectorIndexed}</span><small>已有回声</small></div>
                <div class="nx-vector-copy">
                  <div class="nx-card-title">{(configured ? "语义回声已接通" : "当前只靠本地潮汐，零 token")}</div>
                  <div class="nx-muted">{(configured ? $"接口：{E(MaskEndpoint(Configuration?.EmbeddingEndpoint))} · 模型：{E(Configuration?.EmbeddingModel ?? "")} · 回声 {snapshot.VectorIndexed} 条" : "需要 OpenAI 兼容的 /embeddings 接口。接通后只对新记录发声一次并缓存；接口失败会自动回退本地词频，不影响主流程。")}</div>
                  {(string.IsNullOrWhiteSpace(Module?.VectorStatus) ? "" : $"<div class=\"nx-muted\">回声状态：{E(Module.VectorStatus)}</div>")}
                </div>
              </div>
              <div class="nx-btn-row">
                {(configured ? "" : "<span class=\"nx-muted\">在下方中枢调参里填写接口地址、Key、模型，并勾选「启用语义回声检索」。</span>")}
              </div>
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "启用 / 停用语义回声", "nx-btn", () =>
        {
            Configuration!.EnableVector = !Configuration.EnableVector;
            message = Configuration.EnableVector ? "语义回声已启用；请确认接口与模型已填写。" : "语义回声已静默。";
            StateHasChanged();
        });
        Button(b, ref seq, "编织 / 更新回声", "nx-btn primary", async () =>
        {
            message = "正在让记忆发声…";
            StateHasChanged();
            message = await (Module?.UiBuildVectorsAsync() ?? Task.FromResult("模块未激活"));
            RefreshNow();
            StateHasChanged();
        });
        Button(b, ref seq, "清空回声", "nx-ghost", () =>
        {
            message = Module?.UiClearVectors() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        });
        b.CloseElement();

        AddHtml(b, ref seq, """
            <div class="nx-card">
              <div class="nx-card-title">为什么默认静默</div>
              <div class="nx-bullets">
                <div>• 大多数回忆靠词频、名字与关系就能捞回，语义向量只是补一层“说法不同”的回声。</div>
                <div>• Embeddings 会产生额外费用与网络等待；静默时整条回溯链路 0 token、0 网络。</div>
                <div>• 接通后只对新记录发声一次，旧回声不会重复计费；失败自动回退，不阻塞聊天。</div>
                <div>• 同一句线索按文本哈希缓存回声，不会反复请求。</div>
              </div>
            </div>
            """);
    }

    static string MaskEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "未接通";
        if (endpoint.Length <= 24) return endpoint;
        return endpoint[..12] + "…" + endpoint[^8..];
    }

    // ─────────────────────────────────────────────────────────────
    // 关系星图
    // ─────────────────────────────────────────────────────────────

    int graphStamp = -1;

    /// <summary>按当前筛网取视图；数据或筛选变化才重排，自动刷新不会反复跑力导向。</summary>
    NexusGraphView EnsureGraphView()
    {
        int stamp = snapshot.TotalRecords * 131 + snapshot.FactCount * 17 + snapshot.GraphNodeCount * 7;
        if (graphView == null || stamp != graphStamp)
        {
            graphStamp = stamp;
            graphView = Module?.UiGraphView(graphKind, graphQuery, graphMinImportance,
                    graphCoreOnly, graphEdgeKind, graphIncludeIsolated)
                ?? offlineEngine?.BuildGraphView(graphKind, graphQuery, graphMinImportance,
                    graphCoreOnly, graphEdgeKind, graphIncludeIsolated);
            if (graphView == null) graphView = new NexusGraphView { Summary = "模块未激活" };
        }
        return graphView;
    }

    void SelectGraphNode(string name)
    {
        selectedNode = name;
        nodeDetail = Module?.UiGraphNode(name) ?? offlineEngine?.Link(name) ?? "";
        graphTrace = null;
        StateHasChanged();
    }

    void RenderGraphTab(RenderTreeBuilder b, ref int seq)
    {
        NexusGraphView view = EnsureGraphView();
        NexusGraphNodeView? selected = string.IsNullOrWhiteSpace(selectedNode)
            ? null
            : view.Nodes.FirstOrDefault(n => string.Equals(n.Name, selectedNode, StringComparison.OrdinalIgnoreCase));
        var neighbors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selected != null)
        {
            neighbors.Add(selected.Name);
            foreach (NexusGraphEdgeView edge in view.Edges)
            {
                if (string.Equals(edge.A, selected.Name, StringComparison.OrdinalIgnoreCase)) neighbors.Add(edge.B);
                else if (string.Equals(edge.B, selected.Name, StringComparison.OrdinalIgnoreCase)) neighbors.Add(edge.A);
            }
        }
        double avgImportance = view.Nodes.Count == 0 ? 0 : view.Nodes.Average(n => n.Importance);

        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">关系星图</div><div class="nx-section-sub">内置简版用于快速核对；完整漫游请用「星河星图」网页版，记忆卡是星，标签/实体是星座</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip purple">星体 {view.VisibleNodes}/{view.TotalNodes}</span>
                <span class="nx-chip blue">连线 {view.VisibleEdges}/{view.TotalEdges}</span>
                <span class="nx-chip green">群落 {view.ClusterCount}</span>
                <span class="nx-chip orange">核心星 {view.CoreCount}</span>
              </div>
            </div>
            <div class="nx-card nx-starmap-cta">
              <div class="nx-starmap-cta-main">
                <div class="nx-card-title">✦ 星河星图（网页版） <span class="nx-muted">独立页面 · 可旋转缩放 · 点击看正文摘录与相关事实</span></div>
                <div class="nx-starmap-cta-desc">按层级发光的记忆星体，按标签/实体聚成星座；连线只来自真实共现，不再硬判人物概念。支持搜索、层级筛选、时间漫游、复制记忆号，点开就是全屏，不再挤在插件里。</div>
              </div>
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "✦ 打开星河星图", "nx-btn primary", () =>
        {
            message = Module?.UiOpenStarMap()
                ?? offlineEngine?.OpenStarMap()
                ?? "模块未激活";
            StateHasChanged();
        });
        AddHtml(b, ref seq, "<span class=\"nx-muted\">网页会写到 MemoryNexus/starmap/starmap.html，用系统浏览器打开；离线只读时写临时目录。在任意记录详情里还能「在星河中定位」。</span>");
        b.CloseElement();

        AddHtml(b, ref seq, $"""
            <div class="nx-metric-grid four">
              {Metric("可见星体", view.VisibleNodes.ToString(), $"总 {view.TotalNodes} · 孤星 {view.IsolatedCount}", "purple")}
              {Metric("可见连线", view.VisibleEdges.ToString(), $"事实边 {view.FactEdgeCount} · 总 {view.TotalEdges}", "blue")}
              {Metric("群落 / 核心星", $"{view.ClusterCount} / {view.CoreCount}", $"常驻 {view.PinnedCount} 颗", "green")}
              {Metric("平均星等", avgImportance.ToString("0.0"), "5 等长期核心 · 1 等微光", "orange")}
            </div>
            """);

        // 筛网
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card nx-graph-filters");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">星图筛网 <span class=\"nx-muted\">改动即时重排 · 全部本地计算，零 token</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-searchbar");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input grow");
        b.AddAttribute(seq++, "placeholder", "搜索星体名，例如：角色名 / 昵称 / 代号");
        b.AddAttribute(seq++, "value", graphQuery);
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            graphQuery = e.Value?.ToString() ?? "";
            graphView = null;
            StateHasChanged();
        }));
        b.CloseElement();

        InlineSelect(b, ref seq, "分类", graphKind,
            new (string, string)[] { ("", "全部分类") }
                .Concat(NexusGraphEngine.KindOrder.Select(k => (k, NexusGraphEngine.KindLabel(k))))
                .ToList(),
            v => { graphKind = v; graphView = null; StateHasChanged(); });
        InlineSelect(b, ref seq, "最低星等", graphMinImportance.ToString(),
            new (string, string)[] { ("0", "全部星等"), ("3", "≥3 等"), ("4", "≥4 等"), ("5", "5 等") },
            v => { graphMinImportance = int.TryParse(v, out int n) ? n : 0; graphView = null; StateHasChanged(); });
        InlineSelect(b, ref seq, "连线类型", graphEdgeKind,
            new (string, string)[] { ("", "全部连线"), ("cooccur", "只看共现"), ("fact", "只看事实") },
            v => { graphEdgeKind = v; graphView = null; StateHasChanged(); });
        GraphToggle(b, ref seq, "只看核心星", graphCoreOnly, v => { graphCoreOnly = v; graphView = null; });
        GraphToggle(b, ref seq, "保留孤星", graphIncludeIsolated, v => { graphIncludeIsolated = v; graphView = null; });
        Button(b, ref seq, "重置筛网", "nx-ghost", () =>
        {
            graphQuery = "";
            graphKind = "";
            graphMinImportance = 0;
            graphCoreOnly = false;
            graphEdgeKind = "";
            graphIncludeIsolated = true;
            graphView = null;
            StateHasChanged();
        });
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "重绘星图", "nx-btn", () =>
        {
            graphView = null;
            RefreshNow();
            StateHasChanged();
        });
        Button(b, ref seq, "导出星图", "nx-ghost", () =>
        {
            message = Module?.UiExportGraphML() ?? "模块未激活";
            StateHasChanged();
        });
        Button(b, ref seq, "导出矿脉 CSV", "nx-ghost", () =>
        {
            message = Module?.UiExportFactsCsv() ?? "模块未激活";
            StateHasChanged();
        });
        AddHtml(b, ref seq, "<span class=\"nx-muted\">点星体看星等、来源与邻域；侧栏的「回溯星体」会直接把它的记忆捞出来。</span>");
        b.CloseElement();

        // 分类分布
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cat-row");
        GraphKindChip(b, ref seq, "", "全部", view.TotalNodes, "#64748b");
        foreach (NexusGraphCategoryCount cat in (snapshot.GraphCategories.Count > 0 ? snapshot.GraphCategories : view.Categories))
            GraphKindChip(b, ref seq, cat.Kind, cat.Label, cat.Count, cat.Color);
        b.CloseElement();
        b.CloseElement();

        if (view.Nodes.Count == 0)
        {
            AddHtml(b, ref seq, $"<div class=\"nx-empty\">{(view.TotalNodes == 0 ? "星图还没有亮起。并入旧档或聊一段时间，人物与关系会自己长出来。" : "这套筛网没有捞到星体。放宽星等、关掉核心星过滤，或清空搜索词。")}</div>");
            return;
        }

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-graph-layout");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-graph-panel");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-graph-wrap");
        b.AddMarkupContent(seq++, BuildGraphSvg(view, selected));
        foreach (NexusGraphSectorView sector in view.Sectors)
        {
            b.AddMarkupContent(seq++, $"<div class=\"nx-graph-sector\" style=\"left:{sector.X / view.Width * 100:0.0}%;top:{sector.Y / view.Height * 100:0.0}%;color:{sector.Color};border-color:{sector.Color}66\">{E(sector.Label)} {sector.Count}</div>");
        }
        foreach (NexusGraphNodeView node in view.Nodes)
            RenderGraphNode(b, ref seq, node, selected, neighbors, view.Width, view.Height);
        b.CloseElement();

        var legend = new StringBuilder("<div class=\"nx-legend\">");
        foreach (NexusGraphCategoryCount cat in view.Categories)
            legend.Append($"<span><i class=\"nx-legend-dot\" style=\"background:{cat.Color}\"></i>{E(cat.Label)} {cat.Count}</span>");
        legend.Append("<span><i class=\"nx-legend-line solid\"></i>共现边</span>");
        legend.Append("<span><i class=\"nx-legend-line dashed\"></i>事实边</span>");
        legend.Append("<span class=\"nx-muted\">大小 = 星等 × 连线 · 点击星体高亮邻域</span></div>");
        AddHtml(b, ref seq, legend.ToString());
        AddHtml(b, ref seq, $"<div class=\"nx-foot\">{E(view.Summary)}</div>");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-graph-side");
        RenderGraphHubs(b, ref seq, view, selected);
        RenderGraphNodeCard(b, ref seq, selected);
        b.CloseElement();

        b.CloseElement();
    }

    static string BuildGraphSvg(NexusGraphView view, NexusGraphNodeView? selected)
    {
        double width = view.Width <= 0 ? 940 : view.Width;
        double height = view.Height <= 0 ? 520 : view.Height;
        var svg = new StringBuilder();
        svg.Append($"<svg class=\"nx-graph-svg\" viewBox=\"0 0 {width:0} {height:0}\" preserveAspectRatio=\"none\">");
        foreach (NexusGraphEdgeView edge in view.Edges)
        {
            bool related = selected == null
                || string.Equals(edge.A, selected.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(edge.B, selected.Name, StringComparison.OrdinalIgnoreCase);
            double opacity = related ? edge.Opacity : Math.Min(0.05, edge.Opacity);
            double strokeWidth = Math.Min(3.2, 0.7 + edge.Weight * 0.16);
            string dash = edge.Kind == "fact" ? " stroke-dasharray=\"5 4\"" : "";
            svg.Append($"<line x1=\"{edge.X1:0.0}\" y1=\"{edge.Y1:0.0}\" x2=\"{edge.X2:0.0}\" y2=\"{edge.Y2:0.0}\" stroke=\"{edge.Color}\" stroke-width=\"{strokeWidth:0.0}\" opacity=\"{opacity:0.00}\"{dash} />");
        }
        svg.Append("</svg>");
        return svg.ToString();
    }

    void RenderGraphNode(RenderTreeBuilder b, ref int seq, NexusGraphNodeView node,
        NexusGraphNodeView? selected, HashSet<string> neighbors, double width, double height)
    {
        if (width <= 0) width = 940;
        if (height <= 0) height = 520;
        bool isSelected = selected != null && string.Equals(selected.Name, node.Name, StringComparison.OrdinalIgnoreCase);
        bool dim = selected != null && !neighbors.Contains(node.Name);
        double size = Math.Max(22, node.Radius * 2);
        string klass = "nx-graph-node" + (node.Core ? " core" : "") + (isSelected ? " selected" : "") + (dim ? " dim" : "");
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", klass);
        b.AddAttribute(seq++, "style", $"left:{node.X / width * 100:0.0}%;top:{node.Y / height * 100:0.0}%;width:{size:0.0}px;height:{size:0.0}px;background:{node.Color};");
        b.AddAttribute(seq++, "title", node.Tooltip);
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => SelectGraphNode(node.Name)));
        b.AddContent(seq++, NexusText.Truncate(node.Name, 4));
        b.CloseElement();

        if (node.ShowLabel || isSelected)
        {
            b.AddMarkupContent(seq++, $"<div class=\"nx-graph-label{(dim ? " dim" : "")}\" style=\"left:{node.X / width * 100:0.0}%;top:calc({node.Y / height * 100:0.0}% + {node.Radius + 5:0}px)\">{E(NexusText.Truncate(node.Name, 10))}</div>");
        }
    }

    void RenderGraphHubs(RenderTreeBuilder b, ref int seq, NexusGraphView view, NexusGraphNodeView? selected)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">引力榜 <span class=\"nx-muted\">连线与星等</span></div>");
        List<NexusGraphNodeView> hubs = view.Nodes
            .OrderByDescending(n => n.Degree)
            .ThenByDescending(n => n.Importance)
            .ThenByDescending(n => n.Count)
            .Take(8)
            .ToList();
        if (hubs.Count == 0)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">暂时没有可排的星体。</div>");
        }
        else
        {
            foreach (NexusGraphNodeView hub in hubs)
            {
                bool on = selected != null && string.Equals(selected.Name, hub.Name, StringComparison.OrdinalIgnoreCase);
                b.OpenElement(seq++, "button");
                b.AddAttribute(seq++, "type", "button");
                b.AddAttribute(seq++, "class", "nx-graph-hub" + (on ? " on" : ""));
                b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => SelectGraphNode(hub.Name)));
                b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{hub.Color}\"></i><span class=\"nx-hub-name\">{E(NexusText.Truncate(hub.Name, 10))}</span><span class=\"nx-hub-meta\">{E(hub.KindLabel)} · {hub.Degree}</span>");
                b.CloseElement();
            }
        }
        b.CloseElement();
    }

    void RenderGraphNodeCard(RenderTreeBuilder b, ref int seq, NexusGraphNodeView? node)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">星体详情 <span class=\"nx-muted\">点一颗星</span></div>");
        if (node == null)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">点一颗星，看它的星等、来源、事实与群落；再用「回溯星体」直接打捞相关记忆。</div>");
            b.CloseElement();
            return;
        }

        NexusGraphNodeView current = node;
        var head = new StringBuilder();
        head.Append($"<div class=\"nx-node-head\"><span class=\"nx-kind\" style=\"background:{current.Color}1f;color:{current.Color}\">{E(current.KindLabel)}</span><b>{E(current.Name)}</b>");
        if (current.Core) head.Append("<span class=\"nx-pin\">核心星</span>");
        else if (current.Pinned) head.Append("<span class=\"nx-pin\">常驻</span>");
        if (!current.Active) head.Append("<span class=\"nx-chip tiny gray\">已沉淀</span>");
        head.Append("</div>");
        head.Append("<div class=\"nx-importance\">");
        for (int i = 1; i <= 5; i++) head.Append($"<i class=\"{(i <= current.Importance ? "on" : "")}\"></i>");
        head.Append($"<span class=\"nx-muted\">星等 {current.Importance}/5</span></div>");
        head.Append("<div class=\"nx-node-stats\">");
        head.Append($"<div class=\"nx-node-stat\"><span>关联记忆</span><b>{current.Count}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>来源</span><b>{current.SourceCount}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>事实</span><b>{current.FactCount}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>激活</span><b>{current.Activation}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>连线</span><b>{current.Degree}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>群落</span><b>{(current.Cluster > 0 ? current.Cluster.ToString() : "—")}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>首次</span><b>{E(current.FirstSeenText)}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>最近</span><b>{E(current.LastSeenText)}</b></div>");
        head.Append("</div>");
        b.AddMarkupContent(seq++, head.ToString());

        if (!string.IsNullOrWhiteSpace(nodeDetail))
        {
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, nodeDetail);
            b.CloseElement();
        }

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, graphBusy ? "回溯中…" : "↺ 回溯星体", "nx-btn primary", async () =>
        {
            if (graphBusy) return;
            graphBusy = true;
            message = "";
            StateHasChanged();
            try
            {
                graphTrace = Module != null
                    ? await Module.UiSearchAsync(current.Name, 4, 0.12, CancellationToken.None)
                    : offlineEngine != null
                        ? await offlineEngine.RunSearchTraceAsync(current.Name, 4, 0.12, CancellationToken.None)
                        : null;
                if (graphTrace != null)
                    message = $"星体回溯：{current.Name} · {graphTrace.Hits.Count} 条 / {graphTrace.ElapsedMs} ms / 约 {graphTrace.EstimatedTokens} tokens";
            }
            catch (Exception e) { message = "星体回溯异常：" + e.Message; }
            finally
            {
                graphBusy = false;
                StateHasChanged();
            }
        }, disabled: graphBusy);
        Button(b, ref seq, "清空选择", "nx-ghost", () =>
        {
            selectedNode = "";
            nodeDetail = "";
            graphTrace = null;
            StateHasChanged();
        });
        b.CloseElement();

        if (graphTrace != null)
        {
            AddHtml(b, ref seq, $"<div class=\"nx-card-title\" style=\"margin-top:10px\">回溯手稿 <span class=\"nx-muted\">约 {graphTrace.EstimatedTokens} tokens</span></div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, string.IsNullOrWhiteSpace(graphTrace.FinalBlock) ? "（这次没有捞到相关记忆）" : graphTrace.FinalBlock);
            b.CloseElement();
        }
        b.CloseElement();
    }

    void GraphKindChip(RenderTreeBuilder b, ref int seq, string kind, string label, int count, string color)
    {
        bool on = string.Equals(graphKind, kind, StringComparison.OrdinalIgnoreCase);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-cat-chip" + (on ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            graphKind = kind;
            graphView = null;
            StateHasChanged();
        }));
        b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{color}\"></i>");
        b.AddContent(seq++, $"{label} {count}");
        b.CloseElement();
    }

    void GraphToggle(RenderTreeBuilder b, ref int seq, string label, bool value, Action<bool> setter)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "class", "nx-toggle mini");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "checkbox");
        b.AddAttribute(seq++, "checked", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            bool v = e.Value is bool bv ? bv : string.Equals(e.Value?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
            setter(v);
            StateHasChanged();
        }));
        b.CloseElement();
        b.AddMarkupContent(seq++, $"<span>{E(label)}</span>");
        b.CloseElement();
    }

    void InlineSelect(RenderTreeBuilder b, ref int seq, string title, string value,
        IReadOnlyList<(string Value, string Text)> options, Action<string> setter)
    {
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input mini");
        b.AddAttribute(seq++, "title", title);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this,
            e => setter(e.Value?.ToString() ?? "")));
        foreach ((string optionValue, string optionText) in options)
        {
            b.OpenElement(seq++, "option");
            b.AddAttribute(seq++, "value", optionValue);
            if (string.Equals(optionValue, value, StringComparison.Ordinal)) b.AddAttribute(seq++, "selected", true);
            b.AddContent(seq++, optionText);
            b.CloseElement();
        }
        b.CloseElement();
    }

    // ─────────────────────────────────────────────────────────────
    // 人物画像：按 QQ 号 / 昵称 / 群组聚合
    // ─────────────────────────────────────────────────────────────

    NexusPeopleView EnsurePeopleView()
    {
        int stamp = snapshot.TotalRecords * 131 + snapshot.FactCount * 17 + snapshot.GraphNodeCount * 7
                    + snapshot.GroupNameVersion * 997;
        if (peopleView == null || stamp != peopleStamp)
        {
            peopleStamp = stamp;
            peopleView = Module?.UiPeople(peopleQuery, peopleType, 48)
                ?? offlineEngine?.BuildPeople(peopleQuery, peopleType, 48);
            if (peopleView == null) peopleView = new NexusPeopleView { Summary = "模块未激活" };
            if (!string.IsNullOrWhiteSpace(selectedPerson))
            {
                personCard = Module?.UiPerson(selectedPerson, selectedScope) ?? offlineEngine?.BuildPerson(selectedPerson, selectedScope);
                if (personCard == null) selectedPerson = "";
            }
        }
        return peopleView;
    }

    void SelectPerson(string name, string scope)
    {
        selectedPerson = name;
        selectedScope = NexusChannel.NormalizeScope(scope);
        personCard = Module?.UiPerson(name, selectedScope) ?? offlineEngine?.BuildPerson(name, selectedScope);
        personTrace = null;
        personMuteArmed = false;
        personDeleteArmed = false;
        StateHasChanged();
    }

    /// <summary>矿脉操作后刷新当前人物卡与列表计数。</summary>
    void RefreshPersonCard()
    {
        peopleView = null;
        peopleStamp = -1;
        if (string.IsNullOrWhiteSpace(selectedPerson))
        {
            personCard = null;
            return;
        }
        personCard = Module?.UiPerson(selectedPerson, selectedScope) ?? offlineEngine?.BuildPerson(selectedPerson, selectedScope);
        if (personCard == null) selectedPerson = "";
    }

    void LocateInGraph(string name)
    {
        graphQuery = name;
        graphKind = "";
        graphMinImportance = 0;
        graphCoreOnly = false;
        graphEdgeKind = "";
        graphIncludeIsolated = true;
        graphView = null;
        graphStamp = -1;
        selectedNode = "";
        nodeDetail = "";
        graphTrace = null;
        activeTab = "graph";
        message = "";
        StateHasChanged();
    }

    void RenderPeopleTab(RenderTreeBuilder b, ref int seq)
    {
        NexusPeopleView view = EnsurePeopleView();
        NexusPersonCard? card = personCard;
        List<NexusMutedPerson> mutedPeople = Module?.UiMutedPeople()
            ?? offlineEngine?.MutedPeopleList()
            ?? new List<NexusMutedPerson>();

        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">人物画像</div><div class="nx-section-sub">按群聊分开 · 群昵称 (QQ号) · 头像 · 好感度 · 长期画像 · 事实 · 关系 · 近期记忆</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip purple">人物 {view.TotalPeople}</span>
                <span class="nx-chip blue">QQ号 {view.QqCount}</span>
                <span class="nx-chip orange">群池 {view.GroupCount}</span>
                <span class="nx-chip green">有关系 {view.LinkedCount}</span>
                {(mutedPeople.Count > 0 ? $"<span class=\"nx-chip gray\">已移除 {mutedPeople.Count}</span>" : "")}
              </div>
            </div>
            <div class="nx-metric-grid four">
              {Metric("可见人物卡", view.Cards.Count.ToString(), $"总 {view.TotalPeople} · 群池 {view.GroupCount}", "purple")}
              {Metric("QQ 号", view.QqCount.ToString(), "5–12 位纯数字", "blue")}
              {Metric("有事实", view.FactPeopleCount.ToString(), "矿脉有落脚", "green")}
              {Metric("有关系", view.LinkedCount.ToString(), "星图有连线", "orange")}
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card nx-graph-filters");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">人物筛网 <span class=\"nx-muted\">按号码、昵称或事实内容搜 · 改动即时重排</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-searchbar");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input grow");
        b.AddAttribute(seq++, "placeholder", "搜索：QQ号 / 昵称 / 群名 / 事实关键词，例如：123456789 / 小明");
        b.AddAttribute(seq++, "value", peopleQuery);
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            peopleQuery = e.Value?.ToString() ?? "";
            peopleView = null;
            StateHasChanged();
        }));
        b.CloseElement();
        Button(b, ref seq, "重置", "nx-ghost", () =>
        {
            peopleQuery = "";
            peopleType = "";
            peopleView = null;
            StateHasChanged();
        });
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cat-row");
        PeopleTypeChip(b, ref seq, "", "全部", view.TotalPeople, "#64748b");
        PeopleTypeChip(b, ref seq, "qq", "QQ号", view.QqCount, NexusPeopleEngine.TypeColor("qq"));
        PeopleTypeChip(b, ref seq, "nickname", "昵称", view.NicknameCount, NexusPeopleEngine.TypeColor("nickname"));
        b.CloseElement();
        b.CloseElement();

        if (view.Cards.Count == 0 && mutedPeople.Count == 0 && snapshot.MentionCandidates.Count == 0)
        {
            AddHtml(b, ref seq, $"<div class=\"nx-empty\">{(view.TotalPeople == 0 ? "还没有人物星体。聊一段时间，或把旧档并进来，人物会自己长出来。" : "这套筛网没有捞到人物。换个号码或昵称试试。")}</div>");
            return;
        }

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-people-layout");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-people-sections");
        IEnumerable<IGrouping<string, NexusPersonCard>> groups = view.Cards
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Scope) ? NexusChannel.MainScope : x.Scope)
            .OrderBy(g => NexusChannel.IsMainScope(g.Key) ? 0 : 1)
            .ThenBy(g => NexusChannel.IsGroupScope(g.Key) ? g.Key : "~" + g.Key);
        foreach (IGrouping<string, NexusPersonCard> group in groups)
        {
            NexusPersonCard first = group.First();
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-people-group");
            AddHtml(b, ref seq, $"""
                <div class="nx-group-head">
                  <span class="nx-group-title">{E(first.ScopeLabel)}</span>
                  <span class="nx-muted">{group.Count()} 人 · {group.Sum(x => x.FactCount)} 条事实</span>
                </div>
                """);
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-person-grid");
            foreach (NexusPersonCard person in group)
                RenderPersonCard(b, ref seq, person, card);
            b.CloseElement();
            b.CloseElement();
        }
        if (view.Cards.Count == 0)
            AddHtml(b, ref seq, "<div class=\"nx-empty\">这套筛网没有捞到人物；已经移除的可以从下面放回来。</div>");
        RenderMentionCandidates(b, ref seq);
        RenderMutedPeople(b, ref seq, mutedPeople);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-people-side");
        RenderPersonDetail(b, ref seq, card);
        b.CloseElement();

        b.CloseElement();
    }

    void FactScopeChip(RenderTreeBuilder b, ref int seq, string scope, string label, int count, string color)
    {
        bool on = string.Equals(factScope, scope, StringComparison.Ordinal);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-cat-chip" + (on ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            factScope = scope;
            factPurgeArmed = false;
            StateHasChanged();
        }));
        b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{color}\"></i>");
        b.AddContent(seq++, $"{label} {count}");
        b.CloseElement();
    }

    void PeopleTypeChip(RenderTreeBuilder b, ref int seq, string type, string label, int count, string color)
    {
        bool on = string.Equals(peopleType, type, StringComparison.OrdinalIgnoreCase);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-cat-chip" + (on ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            peopleType = type;
            peopleView = null;
            if (type.Length > 0 && personCard != null && personCard.Type != type)
            {
                selectedPerson = "";
                personCard = null;
            }
            StateHasChanged();
        }));
        b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{color}\"></i>");
        b.AddContent(seq++, $"{label} {count}");
        b.CloseElement();
    }

    void RenderPersonCard(RenderTreeBuilder b, ref int seq, NexusPersonCard person, NexusPersonCard? current)
    {
        string name = person.DisplayName.Length > 0 ? person.DisplayName : person.Name;
        bool on = current != null
                  && string.Equals(current.Name, person.Name, StringComparison.OrdinalIgnoreCase)
                  && string.Equals(current.Scope, person.Scope, StringComparison.OrdinalIgnoreCase);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-person-card" + (on ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => SelectPerson(person.Name, person.Scope)));
        string initial = string.IsNullOrEmpty(person.Name) ? "?" : person.Name.Substring(0, 1);
        string badge = person.Core ? "<span class=\"nx-pin\">核心</span>" : person.Pinned ? "<span class=\"nx-pin\">常驻</span>" : "";
        string face = person.AvatarUrl.Length > 0
            ? $"<span class=\"nx-person-avatar has-img\" style=\"background:{person.Color}1f;color:{person.Color}\"><b>{E(initial)}</b><img src=\"{E(person.AvatarUrl)}\" alt=\"\" loading=\"lazy\" onerror=\"this.remove()\"/></span>"
            : $"<span class=\"nx-person-avatar\" style=\"background:{person.Color}1f;color:{person.Color}\">{E(initial)}</span>";
        b.AddMarkupContent(seq++, $"""
            <div class="nx-person-top">
              {face}
              <span class="nx-person-id"><b>{E(name)}</b><span>{E(person.TypeLabel)}{(person.Active ? "" : " · 已沉淀")}</span></span>
              {badge}
              <span class="nx-person-imp">{person.Importance}</span>
            </div>
            <div class="nx-person-summary">{E(person.Summary)}</div>
            <div class="nx-person-stats"><span>关联记忆 <b>{person.SourceCount}</b></span><span>事实 <b>{person.FactCount}</b></span><span>关系 <b>{person.Degree}</b></span></div>
            {(person.MentionText.Length > 0 ? $"<div class=\"nx-person-mention\">{E(person.MentionText)}</div>" : "")}
            """);
        b.CloseElement();
    }

    void RenderPersonDetail(RenderTreeBuilder b, ref int seq, NexusPersonCard? person)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">人物档案 <span class=\"nx-muted\">点左侧卡片切换</span></div>");
        if (person == null)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">点一张人物卡：看他的 QQ 号/别名、矿脉事实、关系人，以及最近出现在哪些记忆里。</div>");
            b.CloseElement();
            return;
        }

        NexusPersonCard current = person;
        string display = current.DisplayName.Length > 0 ? current.DisplayName : current.Name;
        string initial = string.IsNullOrEmpty(current.Name) ? "?" : current.Name.Substring(0, 1);
        string face = current.AvatarUrl.Length > 0
            ? $"<span class=\"nx-person-avatar lg has-img\" style=\"background:{current.Color}1f;color:{current.Color}\"><b>{E(initial)}</b><img src=\"{E(current.AvatarUrl)}\" alt=\"\" loading=\"lazy\" onerror=\"this.remove()\"/></span>"
            : $"<span class=\"nx-person-avatar lg\" style=\"background:{current.Color}1f;color:{current.Color}\">{E(initial)}</span>";
        var head = new StringBuilder();
        head.Append("<div class=\"nx-node-head\">");
        head.Append(face);
        head.Append($"<span class=\"nx-kind\" style=\"background:{current.Color}1f;color:{current.Color}\">{E(current.TypeLabel)}</span>");
        head.Append($"<b>{E(display)}</b>");
        if (current.Core) head.Append("<span class=\"nx-pin\">核心</span>");
        else if (current.Pinned) head.Append("<span class=\"nx-pin\">常驻</span>");
        if (!current.Active) head.Append("<span class=\"nx-chip tiny gray\">已沉淀</span>");
        head.Append("</div>");
        head.Append("<div class=\"nx-chip-row\" style=\"margin:6px 0\">");
        head.Append($"<span class=\"nx-chip tiny blue\">{E(current.ScopeLabel)}</span>");
        if (current.Qq.Length > 0)
            head.Append($"<span class=\"nx-chip tiny\">QQ {E(current.Qq)}</span>");
        if (current.Nickname.Length > 0 && !string.Equals(current.Nickname, current.Name, StringComparison.OrdinalIgnoreCase))
            head.Append($"<span class=\"nx-chip tiny purple\">群昵称 {E(current.Nickname)}</span>");
        head.Append("</div>");
        if (current.Aliases.Count > 0)
        {
            head.Append("<div class=\"nx-alias-row\">");
            foreach (string alias in current.Aliases)
                head.Append($"<span class=\"nx-alias\">{E(alias)}</span>");
            head.Append("</div>");
        }
        head.Append("<div class=\"nx-importance\">");
        for (int i = 1; i <= 5; i++) head.Append($"<i class=\"{(i <= current.Importance ? "on" : "")}\"></i>");
        head.Append($"<span class=\"nx-muted\">星等 {current.Importance}/5</span></div>");
        head.Append("<div class=\"nx-node-stats\">");
        head.Append($"<div class=\"nx-node-stat\"><span>关联记忆</span><b>{current.SourceCount}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>星图关联</span><b>{current.Count}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>事实</span><b>{current.FactCount}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>关系</span><b>{current.Degree}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>首次</span><b>{E(current.FirstSeenText)}</b></div>");
        head.Append($"<div class=\"nx-node-stat\"><span>最近</span><b>{E(current.LastSeenText)}</b></div>");
        head.Append("</div>");
        head.Append($"<div class=\"nx-person-brief\">{E(current.Summary)}</div>");
        b.AddMarkupContent(seq++, head.ToString());

        double marker = (current.Affinity + 100) / 200.0 * 100;
        string tone = current.Affinity > 15 ? "pos" : current.Affinity < -15 ? "neg" : "zero";
        string trend = current.RelationTrend == "up" ? "↑" : current.RelationTrend == "down" ? "↓" : "·";
        string trendClass = current.RelationTrend == "up" ? "up" : current.RelationTrend == "down" ? "down" : "";
        double trustWidth = (current.Trust + 100) / 200.0 * 100;
        var relationChips = new StringBuilder();
        foreach (string boundary in current.Boundaries.Take(4))
            relationChips.Append($"<span class=\"nx-chip tiny orange\">边界：{E(boundary)}</span>");
        foreach (string promise in current.Promises.Take(4))
            relationChips.Append($"<span class=\"nx-chip tiny blue\">约定：{E(promise)}</span>");
        var historyChips = new StringBuilder();
        foreach (NexusRelationPoint point in current.RelationHistory.TakeLast(5))
            historyChips.Append($"<span class=\"nx-rel-point\">{NexusText.ShortDate(point.At)} <b>{point.Affinity:+0;-0;0}</b></span>");
        AddHtml(b, ref seq, $"""
            <div class="nx-affinity">
              <div class="nx-affinity-head">
                <span>好感度 <b class="nx-affinity-value {tone}">{current.Affinity:+0;-0;0}</b> <em class="nx-affinity-trend {trendClass}">{trend}</em></span>
                <span class="nx-affinity-label {tone}">{E(current.AffinityLabel)}</span>
              </div>
              <div class="nx-affinity-bar"><i class="nx-affinity-marker" style="left:{marker:0.0}%"></i></div>
              <div class="nx-affinity-scale"><span>-100 反感</span><span>0</span><span>+100 亲近</span></div>
              <div class="nx-affinity-metrics">
                <div class="nx-affinity-metric"><span>分量</span><b>{current.Weight}/100</b><i class="nx-affinity-mini"><em style="width:{current.Weight}%"></em></i></div>
                <div class="nx-affinity-metric"><span>熟悉</span><b>{current.Familiarity}/100</b><i class="nx-affinity-mini"><em style="width:{current.Familiarity}%"></em></i></div>
                <div class="nx-affinity-metric"><span>信任</span><b>{current.Trust:+0;-0;0}</b><i class="nx-affinity-mini trust"><em style="width:{trustWidth:0.0}%"></em></i></div>
              </div>
              <div class="nx-chip-row" style="margin-top:4px"><span class="nx-chip tiny purple">{E(current.WeightLabel)} · {(current.WeightManual ? "你定的" : "她掂量")}</span><span class="nx-muted">分量越高，关于这个人的记忆褪得越慢</span></div>
              {(relationChips.Length > 0 ? $"<div class=\"nx-chip-row\" style=\"margin-top:6px\">{relationChips}</div>" : "")}
              <div class="nx-affinity-hint">{E(current.AffinityHint)}</div>
              {(historyChips.Length > 0 ? $"<div class=\"nx-rel-history\">{historyChips}</div>" : "")}
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "分量 -10", "nx-ghost", () =>
        {
            message = Module?.UiSetPersonWeight(current.Name, current.Scope, -10) ?? "模块未激活";
            personCard = Module?.UiPerson(current.Name, current.Scope) ?? offlineEngine?.BuildPerson(current.Name, current.Scope);
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "分量 +10", "nx-ghost", () =>
        {
            message = Module?.UiSetPersonWeight(current.Name, current.Scope, 10) ?? "模块未激活";
            personCard = Module?.UiPerson(current.Name, current.Scope) ?? offlineEngine?.BuildPerson(current.Name, current.Scope);
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "交还给她掂量", "nx-ghost", () =>
        {
            message = Module?.UiResetPersonWeight(current.Name, current.Scope) ?? "模块未激活";
            personCard = Module?.UiPerson(current.Name, current.Scope) ?? offlineEngine?.BuildPerson(current.Name, current.Scope);
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, personBusy ? "回溯中…" : "↺ 回溯此人", "nx-btn primary", async () =>
        {
            if (personBusy) return;
            personBusy = true;
            message = "";
            StateHasChanged();
            try
            {
                string searchName = current.Nickname.Length > 0 ? current.Nickname : current.Name;
                personTrace = Module != null
                    ? await Module.UiSearchAsync(searchName, 4, 0.12, CancellationToken.None)
                    : offlineEngine != null
                        ? await offlineEngine.RunSearchTraceAsync(searchName, 4, 0.12, CancellationToken.None)
                        : null;
                if (personTrace != null)
                    message = $"人物回溯：{current.Name} · {personTrace.Hits.Count} 条 / {personTrace.ElapsedMs} ms / 约 {personTrace.EstimatedTokens} tokens";
            }
            catch (Exception e) { message = "人物回溯异常：" + e.Message; }
            finally
            {
                personBusy = false;
                StateHasChanged();
            }
        }, disabled: personBusy);
        Button(b, ref seq, "在星图中定位", "nx-ghost", () => LocateInGraph(current.Name));
        Button(b, ref seq, personMuteArmed ? "确认移除" : "从档案移除",
            personMuteArmed ? "nx-btn danger" : "nx-ghost", () =>
        {
            if (!personMuteArmed)
            {
                personMuteArmed = true;
                personDeleteArmed = false;
                message = $"再点一次确认：只把「{display}」从人物档案隐藏，记忆和矿脉都不动，随时能放回。";
                StateHasChanged();
                return;
            }
            message = Module?.UiMutePerson(current.Name, current.Scope) ?? "模块未激活";
            personMuteArmed = false;
            selectedPerson = "";
            personCard = null;
            personTrace = null;
            peopleView = null;
            peopleStamp = -1;
            RefreshNow();
            StateHasChanged();
        }, disabled: Module == null);
        Button(b, ref seq, personDeleteArmed ? "确认彻底删除" : "彻底删除",
            personDeleteArmed ? "nx-btn danger" : "nx-ghost", () =>
        {
            if (!personDeleteArmed)
            {
                personDeleteArmed = true;
                personMuteArmed = false;
                message = $"再点一次确认：删除「{display}」的人物档案，并抹去当前池里与他相关的矿脉事实；记忆原文保留。";
                StateHasChanged();
                return;
            }
            message = Module?.UiDeletePerson(current.Name, current.Scope) ?? "模块未激活";
            personDeleteArmed = false;
            selectedPerson = "";
            personCard = null;
            personTrace = null;
            peopleView = null;
            peopleStamp = -1;
            RefreshNow();
            StateHasChanged();
        }, disabled: Module == null);
        Button(b, ref seq, "清空选择", "nx-ghost", () =>
        {
            selectedPerson = "";
            personCard = null;
            personTrace = null;
            personMuteArmed = false;
            personDeleteArmed = false;
            StateHasChanged();
        });
        b.CloseElement();

        if (!string.IsNullOrWhiteSpace(current.LongTerm))
        {
            AddHtml(b, ref seq, $"""
                <div class="nx-card-title" style="margin-top:8px">长期画像
                  <span class="nx-muted">从全部记忆和事实归纳 · 不只看最近</span>
                </div>
                <div class="nx-portrait">{E(current.LongTerm)}</div>
                """);
            var chips = new StringBuilder();
            foreach (NexusPersonTrait trait in current.Traits.Take(6))
                chips.Append($"<span class=\"nx-chip tiny {EvidenceClass(trait.Evidence)}\">{E(trait.Label)}：{E(trait.Value)}</span>");
            foreach (NexusPersonTheme theme in current.Themes.Take(6))
                chips.Append($"<span class=\"nx-chip tiny\">{E(theme.Term)} <em>{theme.Count}</em></span>");
            if (chips.Length > 0)
                AddHtml(b, ref seq, $"<div class=\"nx-chip-row nx-portrait-chips\">{chips}</div>");
            if (!string.IsNullOrWhiteSpace(current.PersonaGuess))
                AddHtml(b, ref seq, $"<div class=\"nx-persona-guess\">{E(current.PersonaGuess)}</div>");
        }

        AddHtml(b, ref seq, $"""
            <div class="nx-card-title" style="margin-top:10px">画像侧写
              <span class="nx-muted">让模型只基于这个人的长期记忆写一段判断</span>
            </div>
            {(string.IsNullOrWhiteSpace(current.PortraitText)
                ? "<div class=\"nx-empty\">还没有侧写。上面的长期画像是本地归纳；想听模型整体判断，可以点下面的按钮写一次，结果会缓存。</div>"
                : $"<div class=\"nx-portrait-text\">{E(current.PortraitText)}</div><div class=\"nx-muted\" style=\"font-size:10px;margin-top:4px\">{E(current.PortraitMeta)}</div>")}
            """);
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, portraitBusy ? "写侧写中…" : (string.IsNullOrWhiteSpace(current.PortraitText) ? "写画像侧写" : "重写侧写"),
            "nx-btn primary", async () =>
        {
            if (portraitBusy) return;
            portraitBusy = true;
            message = "";
            StateHasChanged();
            try
            {
                message = Module == null
                    ? "模块未激活"
                    : await Module.UiGeneratePersonPortraitAsync(current.Name, current.Scope);
                RefreshPersonCard();
            }
            catch (Exception e)
            {
                message = "画像侧写异常：" + e.Message;
            }
            finally
            {
                portraitBusy = false;
                StateHasChanged();
            }
        }, disabled: portraitBusy || Module == null || (current.TotalRecords == 0 && current.FactCount == 0));
        if (!string.IsNullOrWhiteSpace(current.PortraitText))
            Button(b, ref seq, "清除侧写", "nx-ghost", () =>
            {
                message = Module?.UiClearPersonPortrait(current.Name, current.Scope) ?? "模块未激活";
                RefreshPersonCard();
                StateHasChanged();
            }, disabled: Module == null);
        AddHtml(b, ref seq, "<span class=\"nx-muted\">侧写会按当前证据缓存；记忆变了可以重写。</span>");
        b.CloseElement();

        int factTotal = current.CurrentFacts.Count + current.PendingFacts.Count + current.HistoryFacts.Count;
        if (factTotal > 0)
        {
            AddHtml(b, ref seq, $"""
                <div class="nx-card-title" style="margin-top:4px">矿脉事实
                  <span class="nx-chip tiny green">当前 {current.CurrentFacts.Count}</span>
                  <span class="nx-chip tiny orange">待确认 {current.PendingFacts.Count}</span>
                  <span class="nx-chip tiny gray">历史 {current.HistoryFacts.Count}</span>
                </div>
                """);
            if (current.CurrentFacts.Count > 0)
            {
                AddHtml(b, ref seq, $"<div class=\"nx-fact-group-title\">当前成立 · {current.CurrentFacts.Count} <span class=\"nx-muted\">现在还作数</span></div>");
                foreach (NexusPersonFact fact in current.CurrentFacts)
                    RenderPersonFactRow(b, ref seq, fact, historical: false);
            }
            if (current.PendingFacts.Count > 0)
            {
                AddHtml(b, ref seq, $"<div class=\"nx-fact-group-title\">待确认 / 有矛盾 · {current.PendingFacts.Count} <span class=\"nx-muted\">先用着，等一次确认或拍板</span></div>");
                foreach (NexusPersonFact fact in current.PendingFacts)
                    RenderPersonFactRow(b, ref seq, fact, historical: false);
            }
            if (current.HistoryFacts.Count > 0)
            {
                AddHtml(b, ref seq, $"<div class=\"nx-fact-group-title\">历史版本 · {current.HistoryFacts.Count} <span class=\"nx-muted\">过去的说法，不再当现在用</span></div>");
                foreach (NexusPersonFact fact in current.HistoryFacts)
                    RenderPersonFactRow(b, ref seq, fact, historical: true);
            }
        }
        else
        {
            AddHtml(b, ref seq, "<div class=\"nx-empty\">这个人物还没有矿脉事实。等萃取或铭刻写下与他相关的“主体|属性|值”，画像会长肉。</div>");
        }

        if (current.Links.Count > 0)
        {
            AddHtml(b, ref seq, "<div class=\"nx-card-title\" style=\"margin-top:12px\">关系人 <span class=\"nx-muted\">点一下去星图定位</span></div>");
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-person-links");
            foreach (NexusPersonLink link in current.Links)
            {
                b.OpenElement(seq++, "button");
                b.AddAttribute(seq++, "type", "button");
                b.AddAttribute(seq++, "class", "nx-person-link");
                b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => LocateInGraph(link.Name)));
                b.AddMarkupContent(seq++, $"<i class=\"nx-cat-dot\" style=\"background:{link.Color}\"></i>{E(link.Name)}<em>{(link.Fact ? "事实" : "共现")} {link.Weight}</em>");
                b.CloseElement();
            }
            b.CloseElement();
        }

        if (current.Records.Count > 0)
        {
            AddHtml(b, ref seq, "<div class=\"nx-card-title\" style=\"margin-top:12px\">最近记忆</div>");
            foreach (NexusPersonRecord record in current.Records)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-person-record");
                b.AddMarkupContent(seq++, $"<span class=\"nx-badge l{record.Level}\">L{record.Level}</span><span class=\"nx-person-rectitle\">{E(NexusText.Truncate(record.Title, 28))}</span><span class=\"nx-muted\">{E(record.TimeText)}</span>");
                Button(b, ref seq, "翻阅", "nx-linkbtn", () =>
                {
                    detailId = record.Id;
                    detailText = OpenRecord(record.Id);
                    StateHasChanged();
                });
                b.CloseElement();
            }
        }

        if (personTrace != null)
        {
            AddHtml(b, ref seq, $"<div class=\"nx-card-title\" style=\"margin-top:12px\">回溯手稿 <span class=\"nx-muted\">约 {personTrace.EstimatedTokens} tokens</span></div>");
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, string.IsNullOrWhiteSpace(personTrace.FinalBlock) ? "（这次没有捞到相关记忆）" : personTrace.FinalBlock);
            b.CloseElement();
        }
        b.CloseElement();
    }

    void RenderMentionCandidates(RenderTreeBuilder b, ref int seq)
    {
        List<NexusMentionCandidate> list = snapshot.MentionCandidates;
        if (list.Count == 0) return;
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card nx-muted-people");
        AddHtml(b, ref seq, $"""
            <div class="nx-card-title">待确认人名 · {list.Count}
              <span class="nx-muted">只收「X说 / 叫X」这类强线索；确认后才计数，不是人就点「不是人名」</span>
            </div>
            """);
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "清空全部待确认", "nx-ghost", () =>
        {
            message = Module?.UiClearMentionCandidates() ?? "模块未激活";
            peopleView = null;
            peopleStamp = -1;
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        b.CloseElement();
        b.OpenElement(seq++, "table");
        b.AddAttribute(seq++, "class", "nx-table");
        b.AddMarkupContent(seq++, "<thead><tr><th>词</th><th>池</th><th>疑似条数</th><th>例句</th><th>操作</th></tr></thead>");
        b.OpenElement(seq++, "tbody");
        foreach (NexusMentionCandidate candidate in list)
        {
            b.OpenElement(seq++, "tr");
            b.AddMarkupContent(seq++, $"<td><b>{E(candidate.Term)}</b></td>");
            b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(NexusChannel.ScopeLabel(candidate.Scope))}</td>");
            b.AddMarkupContent(seq++, $"<td>{candidate.MessageCount}</td>");
            b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(NexusText.Truncate(candidate.Sample, 60))}</td>");
            b.OpenElement(seq++, "td");
            Button(b, ref seq, "是人名", "nx-linkbtn", () =>
            {
                message = Module?.UiConfirmMentionCandidate(candidate.Key) ?? "模块未激活";
                peopleView = null;
                peopleStamp = -1;
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
            Button(b, ref seq, "不是人名", "nx-linkbtn", () =>
            {
                message = Module?.UiIgnoreMentionCandidate(candidate.Key) ?? "模块未激活";
                peopleView = null;
                peopleStamp = -1;
                RefreshNow();
                StateHasChanged();
            }, disabled: offlineReadOnly || Module == null);
            b.CloseElement();
            b.CloseElement();
        }
        b.CloseElement();
        b.CloseElement();
        b.CloseElement();
    }

    void RenderMutedPeople(RenderTreeBuilder b, ref int seq, List<NexusMutedPerson> people)
    {
        if (people.Count == 0) return;
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card nx-muted-people");
        AddHtml(b, ref seq, $"""
            <div class="nx-card-title">已移除 / 删除 · {people.Count}
              <span class="nx-muted">放回只恢复档案；彻底删除时抹去的矿脉不会回来</span>
            </div>
            """);
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-muted-people-row");
        foreach (NexusMutedPerson person in people)
        {
            b.OpenElement(seq++, "span");
            b.AddAttribute(seq++, "class", "nx-muted-person");
            b.AddMarkupContent(seq++, $"<b>{E(person.Name)}</b><span class=\"nx-muted\">{E(person.ScopeLabel)}</span>");
            Button(b, ref seq, "放回", "nx-linkbtn", () =>
            {
                message = Module?.UiUnmutePerson(person.Key) ?? "模块未激活";
                peopleView = null;
                peopleStamp = -1;
                RefreshNow();
                StateHasChanged();
            }, disabled: Module == null);
            b.CloseElement();
        }
        b.CloseElement();
        b.CloseElement();
    }

    void RenderPersonFactRow(RenderTreeBuilder b, ref int seq, NexusPersonFact fact, bool historical)
    {
        string cls = historical ? "nx-person-fact history" : "nx-person-fact";
        string stale = !historical && fact.Stale ? "<span class=\"nx-chip tiny orange\">待确认</span>" : "";
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", cls);
        b.AddMarkupContent(seq++, $"<span class=\"nx-person-factattr\">{E(fact.Attribute)}</span><span class=\"nx-person-factval\">{E(fact.Value)}</span>{VisibilityChip(fact.Visibility)}<span class=\"nx-chip tiny {EvidenceClass(fact.Evidence)}\">{E(EvidenceText(fact.Evidence))}</span>{stale}<span class=\"nx-muted\">确认 {E(fact.ConfirmedText)}</span><span class=\"nx-status {E(fact.Status)}\">{StatusText(fact.Status)}</span>");
        b.OpenElement(seq++, "span");
        b.AddAttribute(seq++, "class", "nx-person-fact-actions");
        bool canAct = Module != null;
        void Act(Func<string> action)
        {
            message = action();
            RefreshPersonCard();
            RefreshNow();
            StateHasChanged();
        }
        if (!historical && fact.Status != "conflict" && fact.Stale)
            Button(b, ref seq, "确认", "nx-linkbtn", () => Act(() => Module!.UiConfirmFact(fact.Id)), disabled: !canAct);
        if (fact.Status == "conflict")
            Button(b, ref seq, "保留这条", "nx-linkbtn", () => Act(() => Module!.UiKeepFact(fact.Id)), disabled: !canAct);
        if (NexusChannel.IsGroupScope(fact.Scope))
            Button(b, ref seq, "收进主池", "nx-linkbtn", () => Act(() => Module!.UiPromoteScope(fact.Id)), disabled: !canAct);
        if (fact.Status != "active")
            Button(b, ref seq, "归脉", "nx-linkbtn", () => Act(() => Module!.UiSetFactStatus(fact.Id, "active")), disabled: !canAct);
        if (fact.Status == "active")
            Button(b, ref seq, "褪色", "nx-linkbtn", () => Act(() => Module!.UiSetFactStatus(fact.Id, "superseded")), disabled: !canAct);
        Button(b, ref seq, VisibilityAction(fact.Visibility), "nx-linkbtn",
            () => Act(() => Module!.UiSetFactVisibility(fact.Id, NextVisibility(fact.Visibility))), disabled: !canAct);
        Button(b, ref seq, "抹去", "nx-linkbtn danger", () => Act(() => Module!.UiDeleteFact(fact.Id)), disabled: !canAct);
        b.CloseElement();
        b.CloseElement();
    }


    // ─────────────────────────────────────────────────────────────
    // 澄潮：运行中上下文净化
    // ─────────────────────────────────────────────────────────────

    void RenderPurifyTab(RenderTreeBuilder b, ref int seq)
    {
        List<ContextPurifyRule> rules = Configuration?.PurifyRules ?? new List<ContextPurifyRule>();
        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">澄潮去芜</div><div class="nx-section-sub">只清运行中的 User 字面重复 · 不动 System/Assistant · 不碰落盘原声</div></div>
              <div class="nx-chip-row">
                <span class="nx-chip {(snapshot.PurifyEnabled ? "green" : "gray")}">{(snapshot.PurifyEnabled ? "澄潮在线" : "已静默")}</span>
                <span class="nx-chip blue">规则 {rules.Count}</span>
                <span class="nx-chip purple">已省 {snapshot.PurifyCharsSaved} 字</span>
              </div>
            </div>
            <div class="nx-metric-grid four">
              {Metric("澄潮状态", snapshot.PurifyEnabled ? "开" : "关", $"间隔 {Configuration?.PurifyIntervalMinutes ?? 0} 分", snapshot.PurifyEnabled ? "green" : "red")}
              {Metric("净化规则", rules.Count.ToString(), $"自动长行 {(snapshot.PurifyAutoDetect ? "开" : "关")}", "blue")}
              {Metric("已清字符", snapshot.PurifyCharsSaved.ToString(), $"移除 {snapshot.PurifyRemovedMessages} 条", "purple")}
              {Metric("累计运行", snapshot.PurifyRuns.ToString(), snapshot.PurifyLastAt == default ? "还没跑过" : NexusText.ShortDate(snapshot.PurifyLastAt), "orange")}
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">澄潮开关 <span class=\"nx-muted\">实时生效，规则与阈值在下方中枢调参</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-toggle-grid");
        Toggle(b, ref seq, "启用澄潮", Configuration?.EnableContextPurify == true, v => Configuration!.EnableContextPurify = v);
        Toggle(b, ref seq, "自动识别重复长行", Configuration?.PurifyAutoDetect == true, v => Configuration!.PurifyAutoDetect = v);
        Toggle(b, ref seq, "重复整条留标记", Configuration?.PurifyEmptyAsMarker == true, v => Configuration!.PurifyEmptyAsMarker = v);
        Toggle(b, ref seq, "萃取前先澄潮", Configuration?.PurifyBeforeCompress == true, v => Configuration!.PurifyBeforeCompress = v);
        b.CloseElement();
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, purifyBusy ? "处理中…" : "试算预览", "nx-btn", async () =>
        {
            if (purifyBusy) return;
            purifyBusy = true;
            StateHasChanged();
            try
            {
                purifyReport = Module == null ? null : await Module.UiPreviewPurifyAsync();
                message = purifyReport?.Message ?? "试算失败。";
            }
            finally
            {
                purifyBusy = false;
                RefreshNow();
                StateHasChanged();
            }
        }, disabled: purifyBusy);
        Button(b, ref seq, purifyBusy ? "处理中…" : "立即澄潮", "nx-btn primary", async () =>
        {
            if (purifyBusy) return;
            purifyBusy = true;
            StateHasChanged();
            try
            {
                message = Module == null ? "模块未激活" : await Module.UiPurifyNowAsync();
                purifyReport = null;
            }
            finally
            {
                purifyBusy = false;
                RefreshNow();
                StateHasChanged();
            }
        }, disabled: purifyBusy);
        AddHtml(b, ref seq, "<span class=\"nx-muted\">试算只读；立即澄潮会保留最近消息并写回当前 history.json。</span>");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">字面规则 <span class=\"nx-muted\">段级只替换命中段；整条要求完全相等</span></div>");
        if (rules.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有规则。自动长行已经能处理大部分群聊包装重复；固定前缀可以在这里加一条。</div>");
        else
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table");
            b.AddMarkupContent(seq++, "<thead><tr><th>原片段</th><th>替换为</th><th>模式</th><th>保留最近</th><th>操作</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            for (int i = 0; i < rules.Count; i++)
            {
                ContextPurifyRule rule = rules[i];
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td class=\"nx-fact-value\">{E(NexusText.Truncate(rule.Original, 90))}</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{(string.IsNullOrEmpty(rule.Replacement) ? "（删除）" : E(NexusText.Truncate(rule.Replacement, 60)))}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny\">{(rule.Mode == ContextPurifyMode.WholeMessage ? "整条" : "段级")}</span></td>");
                b.AddMarkupContent(seq++, $"<td>{Math.Max(0, rule.KeepRecent)}</td>");
                b.OpenElement(seq++, "td");
                Button(b, ref seq, "移除", "nx-linkbtn danger", () =>
                {
                    message = Module?.UiRemovePurifyRule(i) ?? "模块未激活";
                    purifyReport = null;
                    StateHasChanged();
                });
                b.CloseElement();
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-form-grid");
        TextInput(b, ref seq, "原片段", newRuleOriginal, v => newRuleOriginal = v, "固定出现的包装文本 / 重复引用");
        TextInput(b, ref seq, "替换为（留空=删除）", newRuleReplacement, v => newRuleReplacement = v, "可留空");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, "<label>模式</label>");
        b.OpenElement(seq++, "select");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            newRuleWhole = string.Equals(e.Value?.ToString(), "WholeMessage", StringComparison.Ordinal);
        }));
        b.AddMarkupContent(seq++, $"<option value=\"Segment\"{(!newRuleWhole ? " selected" : "")}>段级替换</option>");
        b.AddMarkupContent(seq++, $"<option value=\"WholeMessage\"{(newRuleWhole ? " selected" : "")}>整条替换</option>");
        b.CloseElement();
        b.CloseElement();
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, "<label>保留最近几条</label>");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "type", "number");
        b.AddAttribute(seq++, "min", "0");
        b.AddAttribute(seq++, "value", newRuleKeep.ToString());
        b.AddAttribute(seq++, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (int.TryParse(e.Value?.ToString(), out int k)) newRuleKeep = Math.Max(0, k);
        }));
        b.CloseElement();
        b.CloseElement();
        b.CloseElement();
        Button(b, ref seq, "添加规则", "nx-btn", () =>
        {
            message = Module?.UiAddPurifyRule(newRuleOriginal, newRuleReplacement,
                newRuleWhole ? ContextPurifyMode.WholeMessage : ContextPurifyMode.Segment, newRuleKeep) ?? "模块未激活";
            newRuleOriginal = "";
            newRuleReplacement = "";
            newRuleWhole = false;
            newRuleKeep = 1;
            purifyReport = null;
            StateHasChanged();
        });
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">最近一次澄潮 <span class=\"nx-muted\">试算与真实执行都会列出改动</span></div>");
        string reportMessage = purifyReport?.Message ?? snapshot.PurifyLastResult;
        if (!string.IsNullOrWhiteSpace(reportMessage))
            b.AddMarkupContent(seq++, $"<div class=\"nx-tagline\">{E(reportMessage)}</div>");
        List<string> details = purifyReport?.Details ?? snapshot.PurifyDetails;
        if (details.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有澄潮报告。点「试算预览」先看看会动哪些消息。</div>");
        else
        {
            b.OpenElement(seq++, "pre");
            b.AddAttribute(seq++, "class", "nx-pre");
            b.AddContent(seq++, string.Join("\n", details));
            b.CloseElement();
        }
        b.CloseElement();
        // 隐私体检：只报告不删
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, "<div class=\"nx-card-title\">隐私体检 <span class=\"nx-muted\">手机号 / 邮箱 / 证件号 / 凭据词 / 自定义词 · 只报告不删，命中处打码</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "扫描全库", "nx-btn", () =>
        {
            message = Module?.UiPrivacyAudit() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        if (snapshot.PrivacyHits > 0)
            AddHtml(b, ref seq, $"<span class=\"nx-chip orange\">命中 {snapshot.PrivacyHits} 条</span>");
        else if (snapshot.PrivacyLastAt != default)
            AddHtml(b, ref seq, "<span class=\"nx-chip green\">上次体检未发现可疑项</span>");
        if (snapshot.PrivacyLastAt != default)
            AddHtml(b, ref seq, $"<span class=\"nx-muted\">上次 {E(NexusText.ShortDate(snapshot.PrivacyLastAt))}</span>");
        b.CloseElement();
        if (snapshot.PrivacyRows.Count > 0)
        {
            b.OpenElement(seq++, "table");
            b.AddAttribute(seq++, "class", "nx-table facts");
            b.AddMarkupContent(seq++, "<thead><tr><th>来源</th><th>编号</th><th>类型</th><th>片段（已打码）</th></tr></thead>");
            b.OpenElement(seq++, "tbody");
            foreach (NexusPrivacyHit hit in snapshot.PrivacyRows)
            {
                b.OpenElement(seq++, "tr");
                b.AddMarkupContent(seq++, $"<td>{E(hit.Source)}</td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-muted\">{E(hit.Id)}</td>");
                b.AddMarkupContent(seq++, $"<td><span class=\"nx-chip tiny orange\">{E(hit.Kind)}</span></td>");
                b.AddMarkupContent(seq++, $"<td class=\"nx-fact-value\">{E(hit.Snippet)}</td>");
                b.CloseElement();
            }
            b.CloseElement();
            b.CloseElement();
        }
        else if (snapshot.PrivacyLastAt != default)
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">上次体检没有发现可疑项。定期扫一次即可。</div>");
        }
        else
        {
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">还没有跑过体检。它会本地扫描记录摘要、矿脉与最近 5000 条原文，只报告不删除。</div>");
        }
        AddHtml(b, ref seq, "<span class=\"nx-muted\">确认不该留下的，去对应页签人工抹去；体检不会自动删除任何东西。</span>");
        b.CloseElement();
    }

    // ─────────────────────────────────────────────────────────────
    // 记忆潮汐
    // ─────────────────────────────────────────────────────────────

    void RenderFlowTab(RenderTreeBuilder b, ref int seq)
    {
        AddHtml(b, ref seq, $"""
            <div class="nx-section-head">
              <div><div class="nx-section-title">记忆潮汐</div><div class="nx-section-sub">封存 · 并入 · 萃取 · 织卷 · 回溯 · 浮现 · 巡检 · 异常</div></div>
              <div class="nx-chip-row"><span class="nx-chip green">潮汐在线</span><span class="nx-chip blue">{snapshot.Events.Count} 条浪花</span></div>
            </div>
            """);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-filter-row");
        FlowChip(b, ref seq, "全部", "");
        FlowChip(b, ref seq, "封存 · 并入", "store");
        FlowChip(b, ref seq, "萃取 · 织卷", "compress");
        FlowChip(b, ref seq, "回溯", "search");
        FlowChip(b, ref seq, "浮现", "inject");
        FlowChip(b, ref seq, "澄潮", "purify");
        FlowChip(b, ref seq, "异常", "error");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        List<NexusEventRow> events = snapshot.Events
            .Where(e => string.IsNullOrWhiteSpace(eventFilter) || EventMatches(e, eventFilter))
            .ToList();
        if (events.Count == 0)
            b.AddMarkupContent(seq++, "<div class=\"nx-empty\">潮面还很平静。中枢在后台工作，每一次封存、萃取、回溯与浮现都会留下浪花。</div>");
        else
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-timeline");
            foreach (NexusEventRow evt in events)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "nx-event " + EventClass(evt.Kind));
                b.AddMarkupContent(seq++, $"<span class=\"nx-event-time\">{E(evt.TimeText)}</span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-event-kind\">{E(EventLabel(evt.Kind))}</span>");
                b.AddMarkupContent(seq++, $"<span class=\"nx-event-msg\">{E(evt.Message)}</span>");
                if (!string.IsNullOrWhiteSpace(evt.Detail))
                    b.AddMarkupContent(seq++, $"<span class=\"nx-event-detail\">{E(NexusText.Truncate(evt.Detail, 120))}</span>");
                b.CloseElement();
            }
            b.CloseElement();
        }
        b.CloseElement();

        // 数据安全：每日快照 + 整库导出
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-card");
        b.AddMarkupContent(seq++, $"<div class=\"nx-card-title\">数据安全 <span class=\"nx-muted\">每天首次维护自动快照，保留 {Configuration?.BackupKeepDays ?? 7} 天 · 不含原始档案</span></div>");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-btn-row");
        Button(b, ref seq, "立即备份", "nx-ghost", () =>
        {
            message = Module?.UiBackupNow() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "导出整库 zip", "nx-ghost", () =>
        {
            message = Module?.UiExportBundle() ?? "模块未激活";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "导出记忆包（跨端同步）", "nx-ghost", () =>
        {
            message = Module?.UiExportMemoryPack() ?? "模块未激活";
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        Button(b, ref seq, "处理同步收件箱", "nx-ghost", () =>
        {
            message = Module?.UiProcessSyncInbox() ?? "模块未激活";
            RefreshNow();
            StateHasChanged();
        }, disabled: offlineReadOnly || Module == null);
        b.CloseElement();
        AddHtml(b, ref seq, $"<span class=\"nx-muted\">备份目录：{E(snapshot.StoragePath)}　/　backups　·　记忆包：/　exports　·　收件箱：/　sync/inbox</span>");
        b.CloseElement();
    }

    void FlowChip(RenderTreeBuilder b, ref int seq, string label, string key)
    {
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "class", "nx-chip" + (eventFilter == key ? " on" : ""));
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            eventFilter = key;
            StateHasChanged();
        }));
        b.AddContent(seq++, label);
        b.CloseElement();
    }

    static bool EventMatches(NexusEventRow evt, string filter) => filter switch
    {
        "store" => evt.Kind is "init" or "import" or "remember" or "forget" or "open"
            or "merge" or "archive" or "restore" or "edit" or "scope" or "backup" or "fact",
        "compress" => evt.Kind is "compress" or "compress-skip" or "fold" or "audit",
        "search" => evt.Kind is "search",
        "inject" => evt.Kind is "inject",
        "purify" => evt.Kind is "purify",
        "error" => evt.Kind is "error" or "warning",
        _ => true
    };

    static string EventClass(string kind) => kind switch
    {
        "error" => "red",
        "warning" => "orange",
        "compress" or "fold" => "purple",
        "inject" => "green",
        "search" => "blue",
        "purify" => "green",
        "init" => "green",
        "import" => "orange",
        "archive" => "gray",
        "scope" => "blue",
        "backup" => "green",
        "privacy" => "orange",
        "rumination" => "purple",
        "merge" => "purple",
        _ => "gray"
    };

    static string EventLabel(string kind) => kind switch
    {
        "init" => "点亮",
        "import" => "并入",
        "compress" => "萃取",
        "compress-skip" => "暂缓",
        "fold" => "织卷",
        "search" => "回溯",
        "inject" => "浮现",
        "remember" => "铭刻",
        "forget" => "抹去",
        "open" => "翻阅",
        "audit" => "巡检",
        "purify" => "澄潮",
        "constraint" => "约定",
        "fact" => "矿脉",
        "edit" => "修正",
        "archive" => "归档",
        "restore" => "恢复",
        "merge" => "合并",
        "scope" => "频道",
        "backup" => "备份",
        "privacy" => "体检",
        "rumination" => "联想",
        "revision" => "修订",
        "warning" => "潮讯",
        "error" => "异常",
        _ => kind
    };

    // ─────────────────────────────────────────────────────────────
    // 配置面板
    // ─────────────────────────────────────────────────────────────

    void RenderConfigPanel(RenderTreeBuilder b, ref int seq)
    {
        b.OpenElement(seq++, "details");
        b.AddAttribute(seq++, "class", "nx-config");
        b.AddAttribute(seq++, "open", true);
        b.OpenElement(seq++, "summary");
        b.AddContent(seq++, "⚙ 中枢调参（点大组展开，常用项不再埋进全部参数）");
        b.CloseElement();

        if (Configuration == null)
        {
            b.AddContent(seq++, DefaultUI);
            b.CloseElement();
            return;
        }

        bool open = OpenCfgGroup(b, ref seq, "quick", "常用开关", "一眼能改的关键开关，不用翻全部参数", "teal");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "启用记忆中枢", Configuration.Enable, v => Configuration.Enable = v);
            Toggle(b, ref seq, "自动萃取 L1", Configuration.AutoCompress, v => Configuration.AutoCompress = v);
            Toggle(b, ref seq, "萃取时启用思考", Configuration.ThinkingCompress, v => Configuration.ThinkingCompress = v);
            Toggle(b, ref seq, "AI 判断感触", Configuration.JournalAiJudge, v => Configuration.JournalAiJudge = v);
            Toggle(b, ref seq, "会话交班", Configuration.EnableSessionHandoff, v => Configuration.EnableSessionHandoff = v);
            Toggle(b, ref seq, "夜间巩固", Configuration.EnableConsolidation, v => Configuration.EnableConsolidation = v);
            Toggle(b, ref seq, "记忆目录常驻", Configuration.EnableCatalogInjection, v => Configuration.EnableCatalogInjection = v);
            Toggle(b, ref seq, "心核常驻", Configuration.InjectCoreMemory, v => Configuration.InjectCoreMemory = v);
            Toggle(b, ref seq, "模型预感", Configuration.EnableModelPrescience, v => Configuration.EnableModelPrescience = v);
            Toggle(b, ref seq, "浮现频道", Configuration.EnableSurfaceChannel, v => Configuration.EnableSurfaceChannel = v);
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "inject", "注入与回忆", "自然语言注入 / 冷召回 / 近忆 / 心核 / 铭刻卡 / 目录", "blue");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "自然语言注入", Configuration.NaturalInjection, v => Configuration.NaturalInjection = v);
            Toggle(b, ref seq, "自发联想", Configuration.AutoRecall, v => Configuration.AutoRecall = v);
            Toggle(b, ref seq, "只在潮汐线索浮现", Configuration.RecallOnlyOnCue, v => Configuration.RecallOnlyOnCue = v);
            Toggle(b, ref seq, "只由用户消息触发", Configuration.RecallUserMessagesOnly, v => Configuration.RecallUserMessagesOnly = v);
            Toggle(b, ref seq, "冷召回不看年代", Configuration.RecallIgnoreRecency, v => Configuration.RecallIgnoreRecency = v);
            Toggle(b, ref seq, "情绪门控回忆", Configuration.EnableMoodRecall, v => Configuration.EnableMoodRecall = v);
            Toggle(b, ref seq, "难过时不翻旧伤", Configuration.MoodSilenceOnNegative, v => Configuration.MoodSilenceOnNegative = v);
            Toggle(b, ref seq, "候选旧事", Configuration.EnableRecallCandidates, v => Configuration.EnableRecallCandidates = v);
            Toggle(b, ref seq, "回忆不应期", Configuration.EnableRecallFatigue, v => Configuration.EnableRecallFatigue = v);
            Toggle(b, ref seq, "近忆常驻", Configuration.InjectRecentDigest, v => Configuration.InjectRecentDigest = v);
            Toggle(b, ref seq, "心核常驻", Configuration.InjectCoreMemory, v => Configuration.InjectCoreMemory = v);
            Toggle(b, ref seq, "心核索引模式", Configuration.CoreIndexMode, v => Configuration.CoreIndexMode = v);
            Toggle(b, ref seq, "铭刻卡常驻", Configuration.InjectPinnedCards, v => Configuration.InjectPinnedCards = v);
            Toggle(b, ref seq, "交给外部编排接管", Configuration.ExternalPromptOrchestration, v => Configuration.ExternalPromptOrchestration = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "书签条数", Configuration.RecallTopK, v => { Configuration.RecallTopK = Math.Clamp(v, 1, 8); SaveConfig(); });
            NumberInput(b, ref seq, "书签预算（字）", Configuration.RecallBudgetChars, v => { Configuration.RecallBudgetChars = Math.Clamp(v, 80, 2000); SaveConfig(); });
            DecimalInput(b, ref seq, "书签最低共鸣", Configuration.RecallMinScore, v => { Configuration.RecallMinScore = Math.Clamp(v, 0.02, 1.0); SaveConfig(); });
            NumberInput(b, ref seq, "候选分差（%）", Configuration.CandidateScoreGapPercent, v => { Configuration.CandidateScoreGapPercent = Math.Clamp(v, 1, 20); SaveConfig(); });
            DecimalInput(b, ref seq, "情绪亲和权重", Configuration.MoodAffinityWeight, v => { Configuration.MoodAffinityWeight = Math.Clamp(v, 0, 0.5); SaveConfig(); });
            NumberInput(b, ref seq, "不应期小时", Configuration.RecallFatigueHours, v => { Configuration.RecallFatigueHours = Math.Clamp(v, 0, 72); SaveConfig(); });
            DecimalInput(b, ref seq, "不应期降权", Configuration.RecallFatiguePenalty, v => { Configuration.RecallFatiguePenalty = Math.Clamp(v, 0, 0.5); SaveConfig(); });
            NumberInput(b, ref seq, "最短线索字数", Configuration.RecallMinQueryChars, v => { Configuration.RecallMinQueryChars = Math.Clamp(v, 1, 30); SaveConfig(); });
            NumberInput(b, ref seq, "联想水位（字）", Configuration.RecallWaterChars, v => { Configuration.RecallWaterChars = Math.Clamp(v, 0, 200); SaveConfig(); });
            NumberInput(b, ref seq, "近忆条数", Configuration.RecentDigestCount, v => { Configuration.RecentDigestCount = Math.Clamp(v, 0, 6); SaveConfig(); });
            NumberInput(b, ref seq, "近忆每条字数", Configuration.RecentDigestChars, v => { Configuration.RecentDigestChars = Math.Clamp(v, 40, 600); SaveConfig(); });
            NumberInput(b, ref seq, "近忆重复抑制（分钟）", Configuration.RecentDigestRepeatMinutes, v => { Configuration.RecentDigestRepeatMinutes = Math.Clamp(v, 0, 240); SaveConfig(); });
            NumberInput(b, ref seq, "心核预算（字）", Configuration.CoreBudgetChars, v => { Configuration.CoreBudgetChars = Math.Clamp(v, 120, 4000); SaveConfig(); });
            NumberInput(b, ref seq, "心核全文条数", Configuration.CoreFullCount, v => { Configuration.CoreFullCount = Math.Clamp(v, 1, 8); SaveConfig(); });
            NumberInput(b, ref seq, "铭刻卡条数", Configuration.PinnedCardCount, v => { Configuration.PinnedCardCount = Math.Clamp(v, 0, 8); SaveConfig(); });
            NumberInput(b, ref seq, "铭刻卡每条字数", Configuration.PinnedCardChars, v => { Configuration.PinnedCardChars = Math.Clamp(v, 40, 500); SaveConfig(); });
            NumberInput(b, ref seq, "铭刻卡预算（字）", Configuration.PinnedCardBudgetChars, v => { Configuration.PinnedCardBudgetChars = Math.Clamp(v, 80, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "目录预算（字）", Configuration.CatalogBudgetChars, v => { Configuration.CatalogBudgetChars = Math.Clamp(v, 120, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "目录最多几条", Configuration.CatalogTopN, v => { Configuration.CatalogTopN = Math.Clamp(v, 1, 20); SaveConfig(); });
            NumberInput(b, ref seq, "提示词刷新间隔（秒）", Configuration.PromptUpdateMinSeconds, v => { Configuration.PromptUpdateMinSeconds = Math.Clamp(v, 5, 300); SaveConfig(); });
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            TextInput(b, ref seq, "潮汐线索词", Configuration.RecallCues, v => { Configuration.RecallCues = v; SaveConfig(); }, "记得,上次,以前,那时候…（逗号分隔）");
            TextInput(b, ref seq, "回忆尾巴提示", Configuration.RecallTailHint, v => { Configuration.RecallTailHint = v; SaveConfig(); }, "留空用默认");
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "journal", "日志与日常", "AI 判断感触 / 日常小结 / 生活层回顾 / 外部笔记", "violet");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "感触日志", Configuration.EnableJournal, v => Configuration.EnableJournal = v);
            Toggle(b, ref seq, "日志借用模型", Configuration.JournalUseModel, v => Configuration.JournalUseModel = v);
            Toggle(b, ref seq, "AI 判断感触", Configuration.JournalAiJudge, v => Configuration.JournalAiJudge = v);
            Toggle(b, ref seq, "按内容触发日志", Configuration.JournalContentTrigger, v => Configuration.JournalContentTrigger = v);
            Toggle(b, ref seq, "日常小结", Configuration.EnableJournalDailyNote, v => Configuration.EnableJournalDailyNote = v);
            Toggle(b, ref seq, "导入生活层回顾", Configuration.ImportLifeReflection, v => Configuration.ImportLifeReflection = v);
            Toggle(b, ref seq, "接收外部笔记", Configuration.EnableExternalNotes, v => Configuration.EnableExternalNotes = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "日志每日上限", Configuration.JournalDailyLimit, v => { Configuration.JournalDailyLimit = Math.Clamp(v, 1, 10); SaveConfig(); });
            DecimalInput(b, ref seq, "日志情绪阈值", Configuration.JournalMoodThreshold, v => { Configuration.JournalMoodThreshold = Math.Clamp(v, 0.1, 1.0); SaveConfig(); });
            NumberInput(b, ref seq, "日志冷却（分钟）", Configuration.JournalCooldownMinutes, v => { Configuration.JournalCooldownMinutes = Math.Clamp(v, 5, 1440); SaveConfig(); });
            NumberInput(b, ref seq, "日志字数", Configuration.JournalChars, v => { Configuration.JournalChars = Math.Clamp(v, 80, 800); SaveConfig(); });
            NumberInput(b, ref seq, "日志延迟（秒）", Configuration.JournalDelaySeconds, v => { Configuration.JournalDelaySeconds = Math.Clamp(v, 0, 120); SaveConfig(); });
            NumberInput(b, ref seq, "内容触发最少字数", Configuration.JournalContentMinChars, v => { Configuration.JournalContentMinChars = Math.Clamp(v, 0, 200); SaveConfig(); });
            NumberInput(b, ref seq, "AI 判断空闲分钟", Configuration.JournalAiJudgeIdleMinutes, v => { Configuration.JournalAiJudgeIdleMinutes = Math.Clamp(v, 1, 180); SaveConfig(); });
            NumberInput(b, ref seq, "AI 判断新消息数", Configuration.JournalAiJudgeMinNewMessages, v => { Configuration.JournalAiJudgeMinNewMessages = Math.Clamp(v, 0, 50); SaveConfig(); });
            NumberInput(b, ref seq, "AI 判断最短间隔", Configuration.JournalAiJudgeMinIntervalMinutes, v => { Configuration.JournalAiJudgeMinIntervalMinutes = Math.Clamp(v, 1, 180); SaveConfig(); });
            NumberInput(b, ref seq, "AI 判断读几条", Configuration.JournalAiJudgeMaxTurns, v => { Configuration.JournalAiJudgeMaxTurns = Math.Clamp(v, 4, 30); SaveConfig(); });
            NumberInput(b, ref seq, "日常小结最少消息", Configuration.JournalDailyNoteMinMessages, v => { Configuration.JournalDailyNoteMinMessages = Math.Clamp(v, 1, 200); SaveConfig(); });
            TextInput(b, ref seq, "日常小结时间", Configuration.JournalDailyNoteTime, v => { Configuration.JournalDailyNoteTime = v; SaveConfig(); }, "22:00");
            NumberInput(b, ref seq, "生活层回顾字数", Configuration.LifeReflectionChars, v => { Configuration.LifeReflectionChars = Math.Clamp(v, 80, 600); SaveConfig(); });
            TextInput(b, ref seq, "外部笔记标记", Configuration.ExternalNoteMarkers, v => { Configuration.ExternalNoteMarkers = v; SaveConfig(); }, "我的社区阅读笔记,我的阅读感受");
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "prescience", "预感与到期", "轻预感 / 模型预感 / 纪念日 / 未完成约定", "amber");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "轻预感", Configuration.EnableLightPrescience, v => Configuration.EnableLightPrescience = v);
            Toggle(b, ref seq, "模型预感", Configuration.EnableModelPrescience, v => Configuration.EnableModelPrescience = v);
            Toggle(b, ref seq, "纪念日召回", Configuration.EnableAnniversaryRecall, v => Configuration.EnableAnniversaryRecall = v);
            Toggle(b, ref seq, "未完成到期提醒", Configuration.EnableOpenLoopDueRecall, v => Configuration.EnableOpenLoopDueRecall = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "预感视野（天）", Configuration.PrescienceHorizonDays, v => { Configuration.PrescienceHorizonDays = Math.Clamp(v, 1, 30); SaveConfig(); });
            NumberInput(b, ref seq, "预感间隔（消息）", Configuration.PrescienceEveryMessages, v => { Configuration.PrescienceEveryMessages = Math.Clamp(v, 0, 200); SaveConfig(); });
            NumberInput(b, ref seq, "预感间隔（小时）", Configuration.PrescienceEveryHours, v => { Configuration.PrescienceEveryHours = Math.Clamp(v, 0, 72); SaveConfig(); });
            NumberInput(b, ref seq, "预感素材条数", Configuration.PrescienceMaxMaterials, v => { Configuration.PrescienceMaxMaterials = Math.Clamp(v, 1, 6); SaveConfig(); });
            NumberInput(b, ref seq, "预感保留（小时）", Configuration.PrescienceTtlHours, v => { Configuration.PrescienceTtlHours = Math.Clamp(v, 1, 240); SaveConfig(); });
            NumberInput(b, ref seq, "预感读几条", Configuration.PrescienceRecentMessages, v => { Configuration.PrescienceRecentMessages = Math.Clamp(v, 2, 30); SaveConfig(); });
            NumberInput(b, ref seq, "醒目/到期冷却（分钟）", Configuration.TimedSurfaceCooldownMinutes, v => { Configuration.TimedSurfaceCooldownMinutes = Math.Clamp(v, 0, 240); SaveConfig(); });
            TextInput(b, ref seq, "纪念日线索词", Configuration.AnniversaryCues, v => { Configuration.AnniversaryCues = v; SaveConfig(); }, "生日,纪念,周年,约定…");
            TextInput(b, ref seq, "纪念日前缀", Configuration.AnniversaryPrefix, v => { Configuration.AnniversaryPrefix = v; SaveConfig(); }, "今天刚好是 {{date}}…");
            TextInput(b, ref seq, "到期/预感尾巴", Configuration.DueTailHint, v => { Configuration.DueTailHint = v; SaveConfig(); }, "留空用默认");
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "surface", "浮现频道", "不靠线索，按条数 / 时间主动想起一点旧事", "pink");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "启用浮现频道", Configuration.EnableSurfaceChannel, v => Configuration.EnableSurfaceChannel = v);
            Toggle(b, ref seq, "浮现写成自传体记忆", Configuration.SurfaceAsMemory, v => Configuration.SurfaceAsMemory = v);
            Toggle(b, ref seq, "回忆写成她自己的记忆", Configuration.RecallAsMemory, v => Configuration.RecallAsMemory = v);
            Toggle(b, ref seq, "弱世界模型", Configuration.EnableWeakWorld, v => Configuration.EnableWeakWorld = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "浮现间隔（消息）", Configuration.SurfaceEveryMessages, v => { Configuration.SurfaceEveryMessages = Math.Clamp(v, 1, 200); SaveConfig(); });
            NumberInput(b, ref seq, "浮现间隔（分钟）", Configuration.SurfaceEveryMinutes, v => { Configuration.SurfaceEveryMinutes = Math.Clamp(v, 1, 240); SaveConfig(); });
            NumberInput(b, ref seq, "浮现冷却（分钟）", Configuration.SurfaceCooldownMinutes, v => { Configuration.SurfaceCooldownMinutes = Math.Clamp(v, 1, 240); SaveConfig(); });
            NumberInput(b, ref seq, "每日浮现上限", Configuration.SurfaceDailyLimit, v => { Configuration.SurfaceDailyLimit = Math.Clamp(v, 1, 20); SaveConfig(); });
            NumberInput(b, ref seq, "浮现条数", Configuration.SurfaceTopK, v => { Configuration.SurfaceTopK = Math.Clamp(v, 1, 5); SaveConfig(); });
            NumberInput(b, ref seq, "浮现预算（字）", Configuration.SurfaceBudgetChars, v => { Configuration.SurfaceBudgetChars = Math.Clamp(v, 80, 800); SaveConfig(); });
            DecimalInput(b, ref seq, "浮现最低相关度", Configuration.SurfaceMinScore, v => { Configuration.SurfaceMinScore = Math.Clamp(v, 0.02, 1.0); SaveConfig(); });
            DecimalInput(b, ref seq, "浮现触发概率", Configuration.SurfaceChance, v => { Configuration.SurfaceChance = Math.Clamp(v, 0, 1.0); SaveConfig(); });
            NumberInput(b, ref seq, "浮现跳过新鲜天数", Configuration.SurfaceSkipRecentDays, v => { Configuration.SurfaceSkipRecentDays = Math.Clamp(v, 0, 30); SaveConfig(); });
            NumberInput(b, ref seq, "浮现去重（小时）", Configuration.SurfaceDedupeHours, v => { Configuration.SurfaceDedupeHours = Math.Clamp(v, 0, 720); SaveConfig(); });
            TextInput(b, ref seq, "安静时段开始", Configuration.SurfaceQuietStart, v => { Configuration.SurfaceQuietStart = v; SaveConfig(); }, "23:00，留空 = 不启用");
            TextInput(b, ref seq, "安静时段结束", Configuration.SurfaceQuietEnd, v => { Configuration.SurfaceQuietEnd = v; SaveConfig(); }, "08:00");
            NumberInput(b, ref seq, "弱世界窗口（条）", Configuration.WeakWorldWindowMessages, v => { Configuration.WeakWorldWindowMessages = Math.Clamp(v, 2, 60); SaveConfig(); });
            NumberInput(b, ref seq, "弱世界线索上限", Configuration.WeakWorldMaxThreads, v => { Configuration.WeakWorldMaxThreads = Math.Clamp(v, 1, 20); SaveConfig(); });
            DecimalInput(b, ref seq, "弱世界人物权重", Configuration.WeakWorldPersonWeight, v => { Configuration.WeakWorldPersonWeight = Math.Clamp(v, 0, 1.0); SaveConfig(); });
            DecimalInput(b, ref seq, "弱世界地点权重", Configuration.WeakWorldPlaceWeight, v => { Configuration.WeakWorldPlaceWeight = Math.Clamp(v, 0, 1.0); SaveConfig(); });
            TextInput(b, ref seq, "浮现挑选方式", Configuration.SurfaceMode, v => { Configuration.SurfaceMode = v; SaveConfig(); }, "related / forgotten / important / random / recent");
            TextInput(b, ref seq, "浮现前缀", Configuration.SurfacePrefix, v => { Configuration.SurfacePrefix = v; SaveConfig(); }, "留空用默认");
            TextInput(b, ref seq, "浮现尾巴提示", Configuration.SurfaceTailHint, v => { Configuration.SurfaceTailHint = v; SaveConfig(); }, "留空用默认");
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "channel", "群聊与频道", "主池 / 群池隔离，群里能想起什么", "cyan");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "启用频道隔离", Configuration.EnableChannelSeparation, v => Configuration.EnableChannelSeparation = v);
            Toggle(b, ref seq, "允许群聊浮现", Configuration.SurfaceAllowGroup, v => Configuration.SurfaceAllowGroup = v);
            Toggle(b, ref seq, "群聊可用主池旧事", Configuration.SurfaceMainPoolInGroup, v => Configuration.SurfaceMainPoolInGroup = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "群聊书签预算（字）", Configuration.GroupRecallBudgetChars, v => { Configuration.GroupRecallBudgetChars = Math.Clamp(v, 60, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "群聊可铭刻层级", Configuration.GroupMaxRememberLevel, v => { Configuration.GroupMaxRememberLevel = Math.Clamp(v, 1, 5); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "heat", "热度与联想", "提及热度 / 冷存 / 关系基线 / 空闲联想", "slate");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "提及热度", Configuration.EnableMentionHeat, v => Configuration.EnableMentionHeat = v);
            Toggle(b, ref seq, "人物提及账本", Configuration.EnableMentionLedger, v => Configuration.EnableMentionLedger = v);
            Toggle(b, ref seq, "近忆冷却", Configuration.EnableStageCooling, v => Configuration.EnableStageCooling = v);
            Toggle(b, ref seq, "关系基线", Configuration.EnableRelationshipState, v => Configuration.EnableRelationshipState = v);
            Toggle(b, ref seq, "空闲联想", Configuration.EnableRumination, v => Configuration.EnableRumination = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "疑似人名上限", Configuration.MentionCandidateLimit, v => { Configuration.MentionCandidateLimit = Math.Clamp(v, 0, 500); SaveConfig(); });
            NumberInput(b, ref seq, "折叠保护提及数", Configuration.FoldProtectMentionCount, v => { Configuration.FoldProtectMentionCount = Math.Clamp(v, 1, 50); SaveConfig(); });
            NumberInput(b, ref seq, "零提及冷存天数", Configuration.StageHeatDays, v => { Configuration.StageHeatDays = Math.Clamp(v, 1, 365); SaveConfig(); });
            NumberInput(b, ref seq, "无提及冷存天数", Configuration.StageColdDays, v => { Configuration.StageColdDays = Math.Clamp(v, 1, 365); SaveConfig(); });
            NumberInput(b, ref seq, "记忆衰减基准（天）", Configuration.DecayHalfLifeDays, v => { Configuration.DecayHalfLifeDays = Math.Clamp(v, 1, 365); SaveConfig(); });
            NumberInput(b, ref seq, "空闲阈值（分钟）", Configuration.RuminationIdleMinutes, v => { Configuration.RuminationIdleMinutes = Math.Clamp(v, 5, 1440); SaveConfig(); });
            NumberInput(b, ref seq, "每日联想上限", Configuration.RuminationDailyLimit, v => { Configuration.RuminationDailyLimit = Math.Clamp(v, 1, 20); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "compress", "压缩与织卷", "萃取细节 / 证据门控 / 本地织卷 / 夜间巩固", "indigo");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "自动萃取 L1", Configuration.AutoCompress, v => Configuration.AutoCompress = v);
            Toggle(b, ref seq, "萃取借用模型", Configuration.UseLlmCompression, v => Configuration.UseLlmCompression = v);
            Toggle(b, ref seq, "萃取时启用思考", Configuration.ThinkingCompress, v => Configuration.ThinkingCompress = v);
            Toggle(b, ref seq, "压缩证据门控", Configuration.EnableCompressionGuard, v => Configuration.EnableCompressionGuard = v);
            Toggle(b, ref seq, "写入前筛选", Configuration.EnableSalienceGate, v => Configuration.EnableSalienceGate = v);
            Toggle(b, ref seq, "萃取后移除原文", Configuration.RemoveArchivedFromHistory, v => Configuration.RemoveArchivedFromHistory = v);
            Toggle(b, ref seq, "插入归档边界提示", Configuration.InsertBoundaryAnchor, v => Configuration.InsertBoundaryAnchor = v);
            Toggle(b, ref seq, "本地织卷", Configuration.EnableFolding, v => Configuration.EnableFolding = v);
            Toggle(b, ref seq, "织卷后封存源记录", Configuration.ArchiveFoldedSources, v => Configuration.ArchiveFoldedSources = v);
            Toggle(b, ref seq, "夜间巩固", Configuration.EnableConsolidation, v => Configuration.EnableConsolidation = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            TextInput(b, ref seq, "萃取模型类名", Configuration.CompressModelClassName, v => { Configuration.CompressModelClassName = v; SaveConfig(); }, "留空用角色当前模型");
            NumberInput(b, ref seq, "L1 触发轮数", Configuration.L1TriggerTurns, v => { Configuration.L1TriggerTurns = Math.Clamp(v, 6, 200); SaveConfig(); });
            NumberInput(b, ref seq, "L1 触发字数", Configuration.L1TriggerChars, v => { Configuration.L1TriggerChars = Math.Clamp(v, 1000, 100000); SaveConfig(); });
            NumberInput(b, ref seq, "L1 最少轮数", Configuration.L1MinTurns, v => { Configuration.L1MinTurns = Math.Clamp(v, 2, 100); SaveConfig(); });
            DecimalInput(b, ref seq, "压缩证据阈值", Configuration.CompressionGuardScore, v => { Configuration.CompressionGuardScore = Math.Clamp(v, 0, 3.0); SaveConfig(); });
            NumberInput(b, ref seq, "强制压缩轮数", Configuration.CompressionForceTurns, v => { Configuration.CompressionForceTurns = Math.Clamp(v, 10, 500); SaveConfig(); });
            NumberInput(b, ref seq, "萃取冷却（秒）", Configuration.CompressionCooldownSeconds, v => { Configuration.CompressionCooldownSeconds = Math.Clamp(v, 30, 3600); SaveConfig(); });
            DecimalInput(b, ref seq, "萃取采样概率", Configuration.CompressionProbability, v => { Configuration.CompressionProbability = Math.Clamp(v, 0, 1.0); SaveConfig(); });
            NumberInput(b, ref seq, "单次萃取字数", Configuration.L1SummaryChars, v => { Configuration.L1SummaryChars = Math.Clamp(v, 80, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "单次事实条数上限", Configuration.L1FactMax, v => { Configuration.L1FactMax = Math.Clamp(v, 0, 60); SaveConfig(); });
            NumberInput(b, ref seq, "喂给模型的原文上限（字）", Configuration.MaxModelInputChars, v => { Configuration.MaxModelInputChars = Math.Clamp(v, 1000, 200000); SaveConfig(); });
            NumberInput(b, ref seq, "上下文保留轮数", Configuration.KeepRecentTurns, v => { Configuration.KeepRecentTurns = Math.Clamp(v, 4, 200); SaveConfig(); });
            NumberInput(b, ref seq, "每日萃取调用上限", Configuration.DailyCompressionCallLimit, v => { Configuration.DailyCompressionCallLimit = Math.Clamp(v, 0, 500); SaveConfig(); });
            NumberInput(b, ref seq, "每日萃取字符预算", Configuration.DailyCompressionCharBudget, v => { Configuration.DailyCompressionCharBudget = Math.Clamp(v, 0, 1000000); SaveConfig(); });
            NumberInput(b, ref seq, "L1→L2 条数", Configuration.FoldL1ToL2, v => { Configuration.FoldL1ToL2 = Math.Clamp(v, 0, 50); SaveConfig(); });
            NumberInput(b, ref seq, "L2→L3 条数", Configuration.FoldL2ToL3, v => { Configuration.FoldL2ToL3 = Math.Clamp(v, 0, 50); SaveConfig(); });
            NumberInput(b, ref seq, "L3→L4 条数", Configuration.FoldL3ToL4, v => { Configuration.FoldL3ToL4 = Math.Clamp(v, 0, 50); SaveConfig(); });
            NumberInput(b, ref seq, "每次织卷条数", Configuration.FoldBatch, v => { Configuration.FoldBatch = Math.Clamp(v, 2, 20); SaveConfig(); });
            NumberInput(b, ref seq, "单条记录字数上限", Configuration.RecordMaxChars, v => { Configuration.RecordMaxChars = Math.Clamp(v, 200, 10000); SaveConfig(); });
            NumberInput(b, ref seq, "巩固间隔（小时）", Configuration.ConsolidationIntervalHours, v => { Configuration.ConsolidationIntervalHours = Math.Clamp(v, 1, 168); SaveConfig(); });
            NumberInput(b, ref seq, "巩固窗口（小时）", Configuration.ConsolidationWindowHours, v => { Configuration.ConsolidationWindowHours = Math.Clamp(v, 2, 240); SaveConfig(); });
            NumberInput(b, ref seq, "巩固最少几条", Configuration.ConsolidationMinRecords, v => { Configuration.ConsolidationMinRecords = Math.Clamp(v, 2, 40); SaveConfig(); });
            NumberInput(b, ref seq, "巩固最多读几条", Configuration.ConsolidationMaxRecords, v => { Configuration.ConsolidationMaxRecords = Math.Clamp(v, 2, 40); SaveConfig(); });
            NumberInput(b, ref seq, "巩固摘要字数", Configuration.ConsolidationChars, v => { Configuration.ConsolidationChars = Math.Clamp(v, 120, 1200); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "rules", "约定与复盘", "未完成事项 / 约定卡 / 复盘建议", "orange");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "未完成事项", Configuration.EnableOpenLoops, v => Configuration.EnableOpenLoops = v);
            Toggle(b, ref seq, "抓取约定卡", Configuration.EnableConstraintCapture, v => Configuration.EnableConstraintCapture = v);
            Toggle(b, ref seq, "允许自动升为铭刻", Configuration.ConstraintAutoPromote, v => Configuration.ConstraintAutoPromote = v);
            Toggle(b, ref seq, "复盘建议", Configuration.EnableSuggestions, v => Configuration.EnableSuggestions = v);
            Toggle(b, ref seq, "重复记忆建议", Configuration.EnableDuplicateSuggestions, v => Configuration.EnableDuplicateSuggestions = v);
            Toggle(b, ref seq, "沉睡记忆建议", Configuration.EnableDormantSuggestions, v => Configuration.EnableDormantSuggestions = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "未完成事项复核天数", Configuration.OpenLoopReviewDays, v => { Configuration.OpenLoopReviewDays = Math.Clamp(v, 1, 365); SaveConfig(); });
            NumberInput(b, ref seq, "约定升铭刻支持数", Configuration.ConstraintPromoteSupport, v => { Configuration.ConstraintPromoteSupport = Math.Clamp(v, 1, 20); SaveConfig(); });
            NumberInput(b, ref seq, "每条消息最多抓几条", Configuration.ConstraintMaxPerMessage, v => { Configuration.ConstraintMaxPerMessage = Math.Clamp(v, 1, 10); SaveConfig(); });
            NumberInput(b, ref seq, "约定最短字数", Configuration.ConstraintMinChars, v => { Configuration.ConstraintMinChars = Math.Clamp(v, 1, 100); SaveConfig(); });
            NumberInput(b, ref seq, "约定最长字数", Configuration.ConstraintMaxChars, v => { Configuration.ConstraintMaxChars = Math.Clamp(v, 20, 1000); SaveConfig(); });
            NumberInput(b, ref seq, "建议出现支持数", Configuration.SuggestionMinSupport, v => { Configuration.SuggestionMinSupport = Math.Clamp(v, 1, 20); SaveConfig(); });
            NumberInput(b, ref seq, "重复判定相似度（%）", Configuration.DuplicateSuggestPercent, v => { Configuration.DuplicateSuggestPercent = Math.Clamp(v, 50, 100); SaveConfig(); });
            NumberInput(b, ref seq, "沉睡判定天数", Configuration.SuggestionDormantDays, v => { Configuration.SuggestionDormantDays = Math.Clamp(v, 7, 3650); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "handoff", "交班与衔接", "下次启动先接上上次，不吃整段上下文", "green");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "会话交班", Configuration.EnableSessionHandoff, v => Configuration.EnableSessionHandoff = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "交班空闲分钟", Configuration.SessionHandoffIdleMinutes, v => { Configuration.SessionHandoffIdleMinutes = Math.Clamp(v, 1, 180); SaveConfig(); });
            NumberInput(b, ref seq, "交班字数", Configuration.SessionHandoffChars, v => { Configuration.SessionHandoffChars = Math.Clamp(v, 120, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "交班注入字数", Configuration.SessionHandoffInjectChars, v => { Configuration.SessionHandoffInjectChars = Math.Clamp(v, 80, 1200); SaveConfig(); });
            NumberInput(b, ref seq, "交班保留小时", Configuration.SessionHandoffMaxAgeHours, v => { Configuration.SessionHandoffMaxAgeHours = Math.Clamp(v, 1, 720); SaveConfig(); });
            NumberInput(b, ref seq, "交班读几条", Configuration.SessionHandoffMaxTurns, v => { Configuration.SessionHandoffMaxTurns = Math.Clamp(v, 4, 30); SaveConfig(); });
            NumberInput(b, ref seq, "交班本地 · 他的话几条", Configuration.SessionHandoffLocalUserTurns, v => { Configuration.SessionHandoffLocalUserTurns = Math.Clamp(v, 1, 8); SaveConfig(); });
            NumberInput(b, ref seq, "交班本地 · 我的话几条", Configuration.SessionHandoffLocalAssistantTurns, v => { Configuration.SessionHandoffLocalAssistantTurns = Math.Clamp(v, 0, 8); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "facts", "事实与星图", "矿脉 / 佐证 / 图联想 / 巡检 / 清醒审计", "yellow");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "事实矿脉", Configuration.EnableFactPool, v => Configuration.EnableFactPool = v);
            Toggle(b, ref seq, "人物事实需本人佐证", Configuration.EnableFactGrounding, v => Configuration.EnableFactGrounding = v);
            Toggle(b, ref seq, "关系星图", Configuration.EnableGraph, v => Configuration.EnableGraph = v);
            Toggle(b, ref seq, "显式回忆图联想", Configuration.EnableGraphAssociativeRecall, v => Configuration.EnableGraphAssociativeRecall = v);
            Toggle(b, ref seq, "形状/处境重排", Configuration.EnableShapeRecall, v => Configuration.EnableShapeRecall = v);
            Toggle(b, ref seq, "回收沉睡星体", Configuration.GraphPruneEnabled, v => Configuration.GraphPruneEnabled = v);
            Toggle(b, ref seq, "自动矿脉巡检", Configuration.AutoFactAudit, v => Configuration.AutoFactAudit = v);
            Toggle(b, ref seq, "清醒审计", Configuration.EnableDreamAudit, v => Configuration.EnableDreamAudit = v);
            Toggle(b, ref seq, "审计自动改写", Configuration.DreamAuditAutoApply, v => Configuration.DreamAuditAutoApply = v);
            Toggle(b, ref seq, "人物卡显示 QQ 头像", Configuration.EnablePeopleAvatars, v => Configuration.EnablePeopleAvatars = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "事实多久没确认算待确认（天）", Configuration.FactConfirmStaleDays, v => { Configuration.FactConfirmStaleDays = Math.Clamp(v, 1, 3650); SaveConfig(); });
            NumberInput(b, ref seq, "星图扩散跳数", Configuration.GraphMaxHops, v => { Configuration.GraphMaxHops = Math.Clamp(v, 0, 4); SaveConfig(); });
            DecimalInput(b, ref seq, "星图扩散衰减", Configuration.GraphHopDecay, v => { Configuration.GraphHopDecay = Math.Clamp(v, 0.1, 1.0); SaveConfig(); });
            DecimalInput(b, ref seq, "图联想门槛", Configuration.GraphAssociativeFloor, v => { Configuration.GraphAssociativeFloor = Math.Clamp(v, 0.01, 0.5); SaveConfig(); });
            NumberInput(b, ref seq, "星图节点预算", Configuration.GraphNodeBudget, v => { Configuration.GraphNodeBudget = Math.Clamp(v, 8, 512); SaveConfig(); });
            NumberInput(b, ref seq, "最大星体", Configuration.GraphMaxNodes, v => { Configuration.GraphMaxNodes = Math.Clamp(v, 20, 2000); SaveConfig(); });
            NumberInput(b, ref seq, "最大连线", Configuration.GraphMaxEdges, v => { Configuration.GraphMaxEdges = Math.Clamp(v, 50, 10000); SaveConfig(); });
            NumberInput(b, ref seq, "沉睡星体保留天数", Configuration.GraphPruneDays, v => { Configuration.GraphPruneDays = Math.Clamp(v, 1, 3650); SaveConfig(); });
            NumberInput(b, ref seq, "小库即时重建星图", Configuration.GraphImmediateRecordLimit, v => { Configuration.GraphImmediateRecordLimit = Math.Clamp(v, 0, 5000); SaveConfig(); });
            NumberInput(b, ref seq, "巡检间隔（分钟）", Configuration.AuditIntervalMinutes, v => { Configuration.AuditIntervalMinutes = Math.Clamp(v, 10, 10080); SaveConfig(); });
            NumberInput(b, ref seq, "审计间隔（分钟）", Configuration.DreamAuditIntervalMinutes, v => { Configuration.DreamAuditIntervalMinutes = Math.Clamp(v, 30, 10080); SaveConfig(); });
            NumberInput(b, ref seq, "审计每日上限", Configuration.DreamAuditDailyLimit, v => { Configuration.DreamAuditDailyLimit = Math.Clamp(v, 1, 12); SaveConfig(); });
            NumberInput(b, ref seq, "审计每次条数", Configuration.DreamAuditMaxFacts, v => { Configuration.DreamAuditMaxFacts = Math.Clamp(v, 1, 12); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "purify", "澄潮去芜", "运行中上下文净化，只动 User 消息", "mint");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "启用澄潮去芜", Configuration.EnableContextPurify, v => Configuration.EnableContextPurify = v);
            Toggle(b, ref seq, "自动识别重复长行", Configuration.PurifyAutoDetect, v => Configuration.PurifyAutoDetect = v);
            Toggle(b, ref seq, "重复整条留标记", Configuration.PurifyEmptyAsMarker, v => Configuration.PurifyEmptyAsMarker = v);
            Toggle(b, ref seq, "萃取前先澄潮", Configuration.PurifyBeforeCompress, v => Configuration.PurifyBeforeCompress = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "澄潮间隔（分钟）", Configuration.PurifyIntervalMinutes, v => { Configuration.PurifyIntervalMinutes = Math.Clamp(v, 1, 240); SaveConfig(); });
            NumberInput(b, ref seq, "保护最近消息数", Configuration.PurifyKeepRecentMessages, v => { Configuration.PurifyKeepRecentMessages = Math.Clamp(v, 0, 50); SaveConfig(); });
            NumberInput(b, ref seq, "自动识别最短字符", Configuration.PurifyMinFragmentChars, v => { Configuration.PurifyMinFragmentChars = Math.Clamp(v, 8, 500); SaveConfig(); });
            NumberInput(b, ref seq, "自动识别最少出现次数", Configuration.PurifyMinOccurrences, v => { Configuration.PurifyMinOccurrences = Math.Clamp(v, 2, 20); SaveConfig(); });
            NumberInput(b, ref seq, "自动保留最新条数", Configuration.PurifyAutoKeepLatest, v => { Configuration.PurifyAutoKeepLatest = Math.Clamp(v, 1, 10); SaveConfig(); });
            NumberInput(b, ref seq, "单次最多处理消息", Configuration.PurifyMaxMessagesPerRun, v => { Configuration.PurifyMaxMessagesPerRun = Math.Clamp(v, 1, 50); SaveConfig(); });
            NumberInput(b, ref seq, "单次最多清掉字符", Configuration.PurifyMaxCharsPerRun, v => { Configuration.PurifyMaxCharsPerRun = Math.Clamp(v, 100, 50000); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "vector", "语义回声", "可选向量检索，接 OpenAI 兼容 embeddings", "sky");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "启用语义回声检索", Configuration.EnableVector, v => Configuration.EnableVector = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            TextInput(b, ref seq, "回声接口地址", Configuration.EmbeddingEndpoint, v => { Configuration.EmbeddingEndpoint = v; SaveConfig(); }, "https://api.siliconflow.cn/v1");
            TextInput(b, ref seq, "回声 API Key", Configuration.EmbeddingApiKey, v => { Configuration.EmbeddingApiKey = v; SaveConfig(); }, "只保存在本角色配置里");
            TextInput(b, ref seq, "回声模型", Configuration.EmbeddingModel, v => { Configuration.EmbeddingModel = v; SaveConfig(); }, "BAAI/bge-m3 / text-embedding-3-small");
            NumberInput(b, ref seq, "回声批大小", Configuration.EmbeddingBatchSize, v => { Configuration.EmbeddingBatchSize = Math.Clamp(v, 1, 128); SaveConfig(); });
            DecimalInput(b, ref seq, "回声权重", Configuration.VectorWeight, v => { Configuration.VectorWeight = Math.Clamp(v, 0, 1.0); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "import", "导入与兼容", "官方存档 / 聊天历史导入", "stone");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "导入官方记忆存档", Configuration.ImportOfficialMemory, v => Configuration.ImportOfficialMemory = v);
            Toggle(b, ref seq, "导入官方聊天历史", Configuration.ImportOfficialHistory, v => Configuration.ImportOfficialHistory = v);
            Toggle(b, ref seq, "启动时重新扫描导入", Configuration.RescanOfficialOnStart, v => Configuration.RescanOfficialOnStart = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "导入历史最大轮数", Configuration.ImportHistoryMaxTurns, v => { Configuration.ImportHistoryMaxTurns = Math.Clamp(v, 2, 500); SaveConfig(); });
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        open = OpenCfgGroup(b, ref seq, "maintenance", "存储·备份·界面", "聊天历史 / 原文归档 / 备份 / 体检 / 刷新", "gray");
        if (open)
        {
            OpenGrid(b, ref seq, "nx-toggle-grid");
            Toggle(b, ref seq, "接管聊天历史持久化", Configuration.PersistHistory, v => Configuration.PersistHistory = v);
            Toggle(b, ref seq, "自动归档 L0 原文", Configuration.ArchiveTurns, v => Configuration.ArchiveTurns = v);
            Toggle(b, ref seq, "每日自动备份", Configuration.BackupEnabled, v => Configuration.BackupEnabled = v);
            Toggle(b, ref seq, "启用潮汐记录", Configuration.EnableEventLog, v => Configuration.EnableEventLog = v);
            CloseGrid(b, ref seq);
            OpenGrid(b, ref seq, "nx-param-grid");
            NumberInput(b, ref seq, "维护间隔（分钟）", Configuration.MaintainIntervalMinutes, v => { Configuration.MaintainIntervalMinutes = Math.Clamp(v, 5, 240); SaveConfig(); });
            NumberInput(b, ref seq, "备份保留天数", Configuration.BackupKeepDays, v => { Configuration.BackupKeepDays = Math.Clamp(v, 1, 30); SaveConfig(); });
            NumberInput(b, ref seq, "多久没新记忆就提醒（天）", Configuration.HealthStaleDays, v => { Configuration.HealthStaleDays = Math.Clamp(v, 1, 365); SaveConfig(); });
            DecimalInput(b, ref seq, "条数骤降阈值", Configuration.HealthDropPercent, v => { Configuration.HealthDropPercent = Math.Clamp(v, 0.05, 0.95); SaveConfig(); });
            NumberInput(b, ref seq, "上下文 token 警告线", Configuration.ContextWarningTokens, v => { Configuration.ContextWarningTokens = Math.Clamp(v, 1000, 1000000); SaveConfig(); });
            NumberInput(b, ref seq, "界面自动刷新（秒）", Configuration.UiRefreshSeconds, v => { Configuration.UiRefreshSeconds = Math.Clamp(v, 0, 120); SaveConfig(); });
            NumberInput(b, ref seq, "星图显示星体上限", Configuration.GraphDisplayNodes, v => { Configuration.GraphDisplayNodes = Math.Clamp(v, 10, 500); SaveConfig(); });
            TextInput(b, ref seq, "隐私体检敏感词", Configuration.PrivacySensitiveWords, v => { Configuration.PrivacySensitiveWords = v; SaveConfig(); }, "逗号分隔，只报告、只打码");
            CloseGrid(b, ref seq);
        }
        CloseCfgGroup(b, ref seq, open);

        b.OpenElement(seq++, "details");
        b.AddAttribute(seq++, "class", "nx-config");
        b.OpenElement(seq++, "summary");
        b.AddContent(seq++, "高级参数 · 全部参数");
        b.CloseElement();
        b.AddContent(seq++, DefaultUI);
        b.CloseElement();

        b.CloseElement();
    }

    bool OpenCfgGroup(RenderTreeBuilder b, ref int seq, string key, string title, string sub, string tone = "teal")
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-cfg-group t-" + tone);
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", "nx-cfg-head");
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
        {
            if (!configOpen.Add(key)) configOpen.Remove(key);
            StateHasChanged();
        }));
        b.AddMarkupContent(seq++, $"<span class=\"nx-cfg-title\">{E(title)}</span><span class=\"nx-cfg-sub\">{E(sub)}</span><span class=\"nx-cfg-arrow\">{(configOpen.Contains(key) ? "▾" : "▸")}</span>");
        b.CloseElement();
        bool open = configOpen.Contains(key);
        if (open)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "nx-cfg-body");
        }
        return open;
    }

    void CloseCfgGroup(RenderTreeBuilder b, ref int seq, bool open)
    {
        if (open) b.CloseElement();
        b.CloseElement();
    }

    void OpenGrid(RenderTreeBuilder b, ref int seq, string cls)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", cls);
    }

    void CloseGrid(RenderTreeBuilder b, ref int seq) => b.CloseElement();

    // ─────────────────────────────────────────────────────────────
    // 小工具
    // ─────────────────────────────────────────────────────────────

    void AddHtml(RenderTreeBuilder b, ref int seq, string html) => b.AddMarkupContent(seq++, html);

    void Button(RenderTreeBuilder b, ref int seq, string label, string style, Action handler, bool disabled = false)
    {
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", style);
        if (disabled) b.AddAttribute(seq++, "disabled", true);
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, handler));
        b.AddContent(seq++, label);
        b.CloseElement();
    }

    void Button(RenderTreeBuilder b, ref int seq, string label, string style, Func<Task> handler, bool disabled = false)
    {
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", style);
        if (disabled) b.AddAttribute(seq++, "disabled", true);
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, async () => await handler()));
        b.AddContent(seq++, label);
        b.CloseElement();
    }

    void TextInput(RenderTreeBuilder b, ref int seq, string label, string value, Action<string> setter, string placeholder)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, $"<label>{E(label)}</label>");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "value", value);
        b.AddAttribute(seq++, "placeholder", placeholder);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => setter(e.Value?.ToString() ?? "")));
        b.CloseElement();
        b.CloseElement();
    }

    void NumberInput(RenderTreeBuilder b, ref int seq, string label, int value, Action<int> setter)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, $"<label>{E(label)}</label>");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "type", "number");
        b.AddAttribute(seq++, "step", "1");
        b.AddAttribute(seq++, "value", value.ToString(CultureInfo.InvariantCulture));
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            {
                setter(v);
                StateHasChanged();
            }
        }));
        b.CloseElement();
        b.CloseElement();
    }

    void DecimalInput(RenderTreeBuilder b, ref int seq, string label, double value, Action<double> setter)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "nx-field");
        b.AddMarkupContent(seq++, $"<label>{E(label)}</label>");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "class", "nx-input");
        b.AddAttribute(seq++, "type", "number");
        b.AddAttribute(seq++, "step", "0.01");
        b.AddAttribute(seq++, "value", value.ToString("0.###", CultureInfo.InvariantCulture));
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (double.TryParse(e.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                setter(v);
                StateHasChanged();
            }
        }));
        b.CloseElement();
        b.CloseElement();
    }

    static string E(string? text) => NexusText.EscapeHtml(text ?? "");

    // ─────────────────────────────────────────────────────────────
    // CSS
    // ─────────────────────────────────────────────────────────────

    const string Css = """
    .nx-root{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;color:#24303d;background:radial-gradient(1100px 380px at 0% -8%,#e7fbf4 0%,transparent 55%),radial-gradient(900px 360px at 100% 0%,#eef2ff 0%,transparent 52%),#f6f9fb;border-radius:18px;padding:18px 18px 22px;line-height:1.55}
    .nx-root *{box-sizing:border-box}
    .nx-hero{position:relative;overflow:hidden;background:radial-gradient(760px 220px at 0% 0%,rgba(16,185,129,.16),transparent 62%),radial-gradient(680px 220px at 100% 0%,rgba(99,102,241,.15),transparent 62%),linear-gradient(135deg,#f0fdfa 0%,#f8fafc 55%,#f5f3ff 100%);border:1px solid #dff0ea;border-radius:20px;padding:16px 18px 12px;margin-bottom:14px;box-shadow:0 10px 30px rgba(15,23,42,.05)}
    .nx-hero:after{content:"";position:absolute;right:-56px;bottom:-96px;width:240px;height:240px;border-radius:50%;background:radial-gradient(circle,rgba(167,243,208,.55),transparent 70%);pointer-events:none}
    .nx-hero-top{position:relative;z-index:1;display:flex;justify-content:space-between;align-items:center;gap:16px;flex-wrap:wrap}
    .nx-hero-actions{position:relative;z-index:1;display:flex;gap:8px;flex-wrap:wrap;margin-top:13px}
    .nx-brand{display:flex;align-items:center;gap:12px}
    .nx-logo{width:46px;height:46px;border-radius:16px;background:linear-gradient(135deg,#0f766e,#0ea5e9 58%,#4338ca);color:#fff;display:flex;align-items:center;justify-content:center;font-weight:850;font-size:20px;box-shadow:0 8px 20px rgba(15,118,110,.28),inset 0 1px 0 rgba(255,255,255,.35)}
    .nx-title{font-size:26px;font-weight:850;letter-spacing:.01em;background:linear-gradient(135deg,#0f766e,#334155 55%,#4338ca);-webkit-background-clip:text;background-clip:text;color:transparent}
    .nx-sub{font-size:9.5px;letter-spacing:.26em;color:#7c8da1;font-weight:700}
    .nx-head-right{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
    .nx-pill{display:inline-flex;align-items:center;gap:6px;background:rgba(255,255,255,.72);border:1px solid rgba(15,118,110,.12);border-radius:999px;padding:6px 11px;font-size:12px;color:#475569;backdrop-filter:blur(8px);box-shadow:0 2px 8px rgba(15,23,42,.03)}
    .nx-dot{width:7px;height:7px;border-radius:50%;background:#cbd5e1}
    .nx-dot.on{background:#10b981;box-shadow:0 0 0 4px rgba(16,185,129,.14)}
    .nx-dot.off{background:#f59e0b}
    .nx-tabs{display:flex;gap:6px;flex-wrap:wrap;background:#fff;border:1px solid #e8eef3;border-radius:16px;padding:6px;margin-bottom:14px;box-shadow:0 4px 16px rgba(15,23,42,.04)}
    .nx-tab{display:inline-flex;align-items:center;gap:6px;border:0;background:transparent;color:#64748b;padding:8px 13px;border-radius:11px;font-size:14px;cursor:pointer;font-weight:700;transition:background .15s,color .15s,transform .15s}
    .nx-tab:hover{background:#eef4f8;color:#334155;transform:translateY(-1px)}
    .nx-tab.on{background:linear-gradient(135deg,#0f766e,#0ea5e9);color:#fff;box-shadow:0 6px 16px rgba(14,165,233,.22)}
    .nx-tab-badge{display:inline-flex;align-items:center;justify-content:center;min-width:17px;height:17px;border-radius:999px;padding:0 5px;font-size:9.5px;font-weight:800;background:#eef4f8;color:#64748b}
    .nx-tab.on .nx-tab-badge{background:rgba(255,255,255,.22);color:#fff}
    .nx-trail{display:flex;align-items:center;gap:6px;flex-wrap:wrap;padding:10px 12px;background:linear-gradient(90deg,#f0fdfa,#f8fafc 55%,#f5f3ff);border:1px solid #e8eef3;border-radius:14px;margin-bottom:12px;overflow:hidden}
    .nx-trail-node{display:inline-flex;align-items:center;gap:6px;font-size:10.5px;color:#64748b;background:rgba(255,255,255,.72);border:1px solid #eef2f7;border-radius:999px;padding:4px 9px;font-weight:600}
    .nx-trail-node b{color:#334155;font-size:10px;letter-spacing:.04em}
    .nx-trail-node em{font-style:normal;font-weight:850;color:#0f766e}
    .nx-trail-dot{width:7px;height:7px;border-radius:50%;flex:0 0 7px}
    .nx-trail-line{flex:1;min-width:12px;height:2px;background:repeating-linear-gradient(90deg,#cbd5e1 0 3px,transparent 3px 6px)}
    .nx-card{background:#fff;border:1px solid #e8eef3;border-radius:16px;padding:16px;margin-bottom:14px;box-shadow:0 2px 12px rgba(15,23,42,.035)}
    .nx-card-title{font-size:14px;font-weight:800;color:#1e293b;margin-bottom:10px;display:flex;align-items:center;gap:8px;flex-wrap:wrap}
    .nx-muted{color:#94a3b8;font-size:11.5px;font-weight:500}
    .nx-section-head{display:flex;justify-content:space-between;align-items:flex-end;gap:12px;flex-wrap:wrap;margin:2px 0 12px}
    .nx-section-title{font-size:16px;font-weight:800}
    .nx-section-sub{font-size:11.5px;color:#94a3b8;margin-top:2px}
    .nx-chip-row{display:flex;gap:6px;flex-wrap:wrap}
    .nx-chip{display:inline-flex;align-items:center;gap:4px;border-radius:999px;padding:4px 10px;font-size:11px;background:#f1f5f9;color:#475569;border:1px solid transparent;font-weight:600}
    .nx-chip.tiny{padding:2px 7px;font-size:10px}
    .nx-chip.green{background:#ecfdf5;color:#047857}
    .nx-chip.blue{background:#eff6ff;color:#1d4ed8}
    .nx-chip.purple{background:#f5f3ff;color:#6d28d9}
    .nx-chip.orange{background:#fff7ed;color:#c2410c}
    .nx-chip.gray{background:#f1f5f9;color:#64748b}
    .nx-chip.red{background:#fef2f2;color:#b91c1c}
    .nx-chip.on{background:#0f766e;color:#fff}
    .nx-layer-grid{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:10px;margin-bottom:14px}
    .nx-layer{background:#fff;border:1px solid #e8eef3;border-radius:14px;padding:13px;min-height:150px;display:flex;flex-direction:column;position:relative;overflow:hidden}
    .nx-layer:before{content:"";position:absolute;left:0;right:0;top:0;height:3px;background:#10b981;opacity:.7}
    .nx-layer.l0:before{background:#10b981}.nx-layer.l1:before{background:#0ea5e9}.nx-layer.l2:before{background:#6366f1}
    .nx-layer.l3:before{background:#8b5cf6}.nx-layer.l4:before{background:#ec4899}.nx-layer.l5:before{background:#f59e0b}
    .nx-layer.highlight{box-shadow:0 0 0 2px #c4b5fd,0 10px 24px rgba(139,92,246,.12)}
    .nx-layer-top{display:flex;justify-content:space-between;align-items:center;margin-bottom:6px}
    .nx-layer-icon{width:30px;height:30px;border-radius:9px;background:#f8fafc;display:flex;align-items:center;justify-content:center;font-size:15px;color:#64748b}
    .nx-layer-badge{font-size:10px;font-weight:800;color:#94a3b8;background:#f8fafc;border-radius:6px;padding:2px 6px}
    .nx-layer-title{font-size:14px;font-weight:800;margin-bottom:3px}
    .nx-layer-desc{font-size:10.5px;color:#94a3b8;line-height:1.45;min-height:30px}
    .nx-layer-count{font-size:24px;font-weight:850;margin-top:auto;letter-spacing:-.02em}
    .nx-unit{font-size:10px;color:#94a3b8;font-weight:600;margin-left:4px}
    .nx-layer-foot{font-size:10.5px;color:#10b981;font-weight:600}
    .nx-metric-grid{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:10px;margin-bottom:14px}
    .nx-metric-grid.four{grid-template-columns:repeat(4,minmax(0,1fr))}
    .nx-metric{background:#fff;border:1px solid #e8eef3;border-radius:13px;padding:12px}
    .nx-metric-label{display:flex;align-items:center;gap:6px;font-size:10.5px;color:#94a3b8;font-weight:600}
    .nx-mini-dot{width:6px;height:6px;border-radius:50%;background:#10b981}
    .nx-mini-dot.blue{background:#0ea5e9}.nx-mini-dot.purple{background:#8b5cf6}.nx-mini-dot.orange{background:#f59e0b}.nx-mini-dot.red{background:#ef4444}.nx-mini-dot.green{background:#10b981}
    .nx-metric-value{font-size:20px;font-weight:850;margin:3px 0 1px}
    .nx-metric-sub{font-size:10px;color:#94a3b8}
    .nx-two-col{display:grid;grid-template-columns:minmax(0,1.25fr) minmax(0,1fr);gap:14px}
    .nx-two-col>*{min-width:0}
    .nx-form-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px}
    .nx-field{display:flex;flex-direction:column;gap:4px;font-size:11.5px;color:#64748b;font-weight:600}
    .nx-input{width:100%;border:1px solid #dbe5ee;border-radius:9px;padding:8px 10px;font-size:12.5px;background:#fff;color:#1e293b;outline:none;font-family:inherit}
    .nx-input:focus{border-color:#10b981;box-shadow:0 0 0 3px rgba(16,185,129,.12)}
    .nx-input.grow{flex:1;min-width:220px}
    .nx-input.small{width:92px}
    .nx-searchbar{display:flex;gap:8px;flex-wrap:wrap;align-items:center;margin-bottom:14px}
    .nx-btn{border:0;border-radius:9px;padding:8px 14px;font-size:12.5px;font-weight:700;cursor:pointer;background:#eef4f8;color:#334155}
    .nx-btn:hover{filter:brightness(.97)}
    .nx-btn.primary{background:linear-gradient(135deg,#0f766e,#10b981);color:#fff;box-shadow:0 4px 12px rgba(16,185,129,.2)}
    .nx-btn.danger{background:linear-gradient(135deg,#dc2626,#ef4444);color:#fff;box-shadow:0 4px 12px rgba(239,68,68,.24)}
    .nx-btn:disabled{opacity:.55;cursor:not-allowed}
    .nx-ghost{border:1px solid #dbe5ee;background:#fff;color:#475569;border-radius:9px;padding:7px 12px;font-size:12px;cursor:pointer}
    .nx-ghost:hover{border-color:#a7f3d0;color:#0f766e}
    .nx-ghost.small{padding:4px 9px;font-size:11px}
    .nx-btn-row{display:flex;gap:8px;flex-wrap:wrap;align-items:center;margin:10px 0}
    .nx-empty{padding:22px 14px;text-align:center;color:#94a3b8;font-size:12.5px;background:#fbfdff;border:1px dashed #dbe5ee;border-radius:12px}
    .nx-core-pick-label{font-size:12px;font-weight:800;color:#0f766e;margin:12px 0 8px}
    .nx-core-pick{display:flex;flex-direction:column;gap:8px}
    .nx-core-pick-item{display:flex;align-items:center;gap:12px;border:1px solid #e6eef6;background:#fbfdff;border-radius:12px;padding:10px 12px}
    .nx-core-pick-main{flex:1;min-width:0}
    .nx-core-pick-title{font-size:13px;font-weight:800;color:#334155;margin:0;line-height:1.45;word-break:break-word;overflow:hidden;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical}
    .nx-core-pick-sub{font-size:11px;color:#94a3b8;margin-top:3px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
    .nx-core-pick-item .nx-btn{flex:0 0 auto;padding:7px 14px;font-size:12px;white-space:nowrap}
    .nx-correction-row{display:flex;align-items:center;gap:8px;padding:8px 10px;margin-top:6px;background:#fbfdff;border:1px solid #e6eef6;border-radius:10px;font-size:12.5px;color:#475569}
    .nx-correction-text{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#334155}
    .nx-message{background:#ecfdf5;border:1px solid #bbf7d0;color:#047857;border-radius:10px;padding:8px 12px;font-size:12px;margin-bottom:12px;white-space:pre-wrap}
    .nx-detail{background:#fff;border:1px solid #dbe5ee;border-radius:14px;padding:12px;margin-bottom:14px;box-shadow:0 8px 24px rgba(15,23,42,.08)}
    .nx-detail-head{display:flex;justify-content:space-between;align-items:center;font-size:12.5px;margin-bottom:8px}
    .nx-pre{margin:0;white-space:pre-wrap;word-break:break-word;font-family:"Cascadia Code","Consolas","PingFang SC",monospace;font-size:11.5px;line-height:1.65;color:#334155;background:#fbfdff;border:1px solid #eef2f7;border-radius:10px;padding:10px 12px;max-height:280px;overflow:auto}
    .nx-pre.block{max-height:360px;background:#0f172a;color:#d7e3f0;border-color:#1e293b}
    .nx-table{width:100%;border-collapse:collapse;font-size:12px}
    .nx-table th{text-align:left;color:#94a3b8;font-weight:700;font-size:10.5px;letter-spacing:.04em;padding:7px 8px;border-bottom:1px solid #eef2f7;white-space:nowrap}
    .nx-table td{padding:8px;border-bottom:1px solid #f4f7fa;vertical-align:top}
    .nx-table tr:hover td{background:#fbfdff}
    .nx-table.facts td{font-size:11.5px}
    .nx-fact-value{max-width:420px}
    .nx-badge{display:inline-block;border-radius:6px;padding:2px 6px;font-size:10px;font-weight:800;background:#f1f5f9;color:#475569}
    .nx-badge.l0{background:#ecfdf5;color:#047857}.nx-badge.l1{background:#eff6ff;color:#1d4ed8}.nx-badge.l2{background:#eef2ff;color:#4338ca}
    .nx-badge.l3{background:#f5f3ff;color:#6d28d9}.nx-badge.l4{background:#fdf2f8;color:#be185d}.nx-badge.l5{background:#fffbeb;color:#b45309}
    .nx-pin{font-size:9.5px;background:#fef3c7;color:#b45309;border-radius:5px;padding:1px 5px;font-weight:700}
    .nx-linkbtn{border:0;background:transparent;color:#0f766e;font-size:11.5px;font-weight:700;cursor:pointer;padding:2px 6px;border-radius:5px}
    .nx-linkbtn:hover{background:#ecfdf5}
    .nx-linkbtn.on{background:#0f766e;color:#fff}
    .nx-linkbtn.danger{color:#dc2626}.nx-linkbtn.danger:hover{background:#fef2f2}
    .nx-level-edit td{background:#f8fafc;padding:6px 8px}
    .nx-level-msg{margin-left:10px;font-size:11.5px;color:#0f766e;font-weight:600}
    .nx-status{font-size:10.5px;font-weight:700;border-radius:5px;padding:2px 6px}
    .nx-status.active{background:#ecfdf5;color:#047857}.nx-status.conflict{background:#fff7ed;color:#c2410c}.nx-status.superseded{background:#f1f5f9;color:#64748b}
    .nx-pipeline{display:flex;align-items:flex-start;gap:2px;flex-wrap:wrap;padding:14px 6px 10px;background:#fbfdff;border:1px solid #eef2f7;border-radius:12px;margin-bottom:12px}
    .nx-stage{display:flex;flex-direction:column;align-items:center;width:66px}
    .nx-stage-dot{width:42px;height:42px;border-radius:50%;display:flex;align-items:center;justify-content:center;font-size:16px;color:#fff;background:linear-gradient(135deg,#10b981,#0ea5e9);box-shadow:0 4px 10px rgba(16,185,129,.2)}
    .nx-stage-dot.o{background:linear-gradient(135deg,#f59e0b,#f97316);box-shadow:0 4px 10px rgba(245,158,11,.2)}
    .nx-stage-dot.p{background:linear-gradient(135deg,#8b5cf6,#6366f1);box-shadow:0 4px 10px rgba(139,92,246,.2)}
    .nx-stage-name{font-size:9.5px;color:#64748b;margin-top:5px;text-align:center;line-height:1.25;font-weight:600}
    .nx-stage-out{font-size:9px;color:#0f766e;font-weight:800;margin-top:2px}
    .nx-stage-out.dim{color:#cbd5e1}
    .nx-connector{height:2px;flex:0 0 10px;background:repeating-linear-gradient(90deg,#cbd5e1 0 4px,transparent 4px 7px);margin-top:20px}
    .nx-tagline{font-size:11.5px;color:#475569;background:#f8fafc;border-radius:8px;padding:6px 10px;margin-bottom:10px}
    .nx-stage-table{border:1px solid #eef2f7;border-radius:10px;overflow:hidden}
    .nx-stage-row{display:grid;grid-template-columns:34px 150px 70px 52px 1fr;gap:6px;align-items:center;padding:7px 9px;font-size:11px;border-bottom:1px solid #f4f7fa}
    .nx-stage-row:last-child{border-bottom:0}
    .nx-stage-row:hover{background:#fbfdff}
    .nx-stage-idx{color:#cbd5e1;font-weight:800;font-size:10px}
    .nx-stage-rname{font-weight:700;color:#334155}
    .nx-stage-io{color:#64748b}
    .nx-stage-io b{color:#0f766e}
    .nx-stage-ms{color:#94a3b8;font-size:10px}
    .nx-stage-detail{color:#94a3b8;font-size:10.5px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
    .nx-hit{border:1px solid #eef2f7;border-radius:11px;padding:10px 12px;margin-bottom:8px;background:#fff}
    .nx-hit-head{display:flex;align-items:center;gap:8px;font-size:12.5px}
    .nx-score{margin-left:auto;font-weight:800;color:#0f766e;font-size:11.5px}
    .nx-hit-meta{font-size:10px;color:#94a3b8;margin:3px 0 5px}
    .nx-hit-text{font-size:11.5px;color:#475569;line-height:1.55}
    .nx-candidate-grid{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:6px}
    .nx-candidate{display:flex;align-items:center;gap:6px;background:#fbfdff;border:1px solid #eef2f7;border-radius:8px;padding:6px 8px;font-size:10.5px}
    .nx-cand-title{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#475569}
    .nx-cand-score{font-weight:800;color:#0f766e}
    .nx-toggle-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:4px 26px}
    .nx-param-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:14px 18px;margin-top:12px}
    .nx-toggle{display:flex;align-items:center;gap:11px;font-size:14px;color:#334155;padding:11px 8px;cursor:pointer;border-bottom:1px solid #f4f7fa;border-radius:9px;min-width:0;transition:background .15s}
    .nx-toggle:hover{background:#f8fbfd}
    .nx-toggle input{width:19px;height:19px;accent-color:#10b981;flex:0 0 auto;cursor:pointer}
    .nx-vector-status{display:flex;align-items:center;gap:18px;flex-wrap:wrap}
    .nx-vector-ring{width:92px;height:92px;border-radius:50%;border:7px solid #eef2f7;display:flex;flex-direction:column;align-items:center;justify-content:center;color:#94a3b8}
    .nx-vector-ring.on{border-color:#a7f3d0;color:#0f766e;background:#f0fdf4}
    .nx-vector-ring span{font-size:22px;font-weight:850;line-height:1}
    .nx-vector-ring small{font-size:9px;margin-top:2px}
    .nx-vector-copy{flex:1;min-width:240px}
    .nx-bullets{font-size:12px;color:#475569;line-height:1.8}
    .nx-graph-wrap{position:relative;height:520px;background:radial-gradient(circle at 50% 40%,#fbfdff,#f1f5f9);border:1px solid #eef2f7;border-radius:16px;overflow:hidden}
    .nx-graph-svg{position:absolute;inset:0;width:100%;height:100%}
    .nx-graph-node{position:absolute;transform:translate(-50%,-50%);border:2px solid #fff;border-radius:50%;color:#fff;font-size:9px;font-weight:800;cursor:pointer;display:flex;align-items:center;justify-content:center;padding:0;box-shadow:0 4px 12px rgba(15,23,42,.16);transition:transform .15s}
    .nx-graph-node:hover{transform:translate(-50%,-50%) scale(1.12);z-index:3}
    .nx-graph-label{position:absolute;transform:translateX(-50%);font-size:8.5px;color:#64748b;white-space:nowrap;pointer-events:none;font-weight:600}
    .nx-graph-sector{position:absolute;transform:translate(-50%,-50%);font-size:9px;font-weight:800;letter-spacing:.04em;padding:2px 7px;border:1px solid;border-radius:999px;background:rgba(255,255,255,.86);pointer-events:none;white-space:nowrap;opacity:.85;backdrop-filter:blur(2px)}
    .nx-legend{display:flex;gap:14px;flex-wrap:wrap;font-size:10.5px;color:#64748b;margin:10px 2px 14px}
    .nx-legend-dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:5px}
    .nx-filter-row{display:flex;gap:6px;flex-wrap:wrap;margin-bottom:10px}
    .nx-timeline{position:relative;padding-left:18px}
    .nx-timeline:before{content:"";position:absolute;left:6px;top:4px;bottom:4px;width:2px;background:#e2e8f0}
    .nx-event{position:relative;display:flex;gap:8px;flex-wrap:wrap;align-items:baseline;padding:7px 0;border-bottom:1px solid #f4f7fa;font-size:11.5px}
    .nx-event:before{content:"";position:absolute;left:-15px;top:12px;width:8px;height:8px;border-radius:50%;background:#cbd5e1;border:2px solid #fff}
    .nx-event.green:before{background:#10b981}.nx-event.blue:before{background:#0ea5e9}.nx-event.purple:before{background:#8b5cf6}
    .nx-event.orange:before{background:#f59e0b}.nx-event.red:before{background:#ef4444}
    .nx-event-time{color:#94a3b8;font-size:10px;min-width:86px}
    .nx-event-kind{font-size:9.5px;font-weight:800;border-radius:5px;padding:1px 6px;background:#f1f5f9;color:#475569}
    .nx-event-msg{color:#334155;font-weight:600;flex:1;min-width:220px}
    .nx-event-detail{color:#94a3b8;font-size:10.5px;flex-basis:100%;margin-left:96px}
    .nx-foot{font-size:10.5px;color:#94a3b8;padding:6px 2px}
    .nx-config{margin-top:18px;border-top:1px dashed #dbe5ee;padding-top:12px}
    .nx-config summary{cursor:pointer;font-size:12px;font-weight:700;color:#64748b;padding:4px 0}
    .nx-cfg-group{margin:10px 0;border:1px solid #e4edf3;border-left:4px solid #10b981;border-radius:14px;background:#fff;overflow:hidden;box-shadow:0 2px 10px rgba(15,23,42,.03)}
    .nx-cfg-head{width:100%;display:flex;align-items:center;gap:12px;padding:12px 15px;border:0;background:linear-gradient(135deg,#f8fafc,#f0fdfa);cursor:pointer;text-align:left}
    .nx-cfg-head:hover{background:linear-gradient(135deg,#f0fdfa,#eef2ff)}
    .nx-cfg-title{font-size:14px;font-weight:850;color:#0f766e;white-space:nowrap}
    .nx-cfg-sub{font-size:11.5px;color:#8b98a8;flex:1;min-width:0}
    .nx-cfg-arrow{font-size:13px;color:#94a3b8;flex:0 0 auto}
    .nx-cfg-body{padding:8px 15px 16px;border-top:1px dashed #eef2f7}
    .nx-cfg-body .nx-toggle:last-child{border-bottom:0}
    .nx-cfg-group.t-blue{border-left-color:#3b82f6}.nx-cfg-group.t-blue .nx-cfg-title{color:#1d4ed8}
    .nx-cfg-group.t-violet{border-left-color:#8b5cf6}.nx-cfg-group.t-violet .nx-cfg-title{color:#6d28d9}
    .nx-cfg-group.t-amber{border-left-color:#f59e0b}.nx-cfg-group.t-amber .nx-cfg-title{color:#b45309}
    .nx-cfg-group.t-pink{border-left-color:#ec4899}.nx-cfg-group.t-pink .nx-cfg-title{color:#be185d}
    .nx-cfg-group.t-cyan{border-left-color:#06b6d4}.nx-cfg-group.t-cyan .nx-cfg-title{color:#0e7490}
    .nx-cfg-group.t-slate{border-left-color:#64748b}.nx-cfg-group.t-slate .nx-cfg-title{color:#475569}
    .nx-cfg-group.t-indigo{border-left-color:#6366f1}.nx-cfg-group.t-indigo .nx-cfg-title{color:#4338ca}
    .nx-cfg-group.t-orange{border-left-color:#f97316}.nx-cfg-group.t-orange .nx-cfg-title{color:#c2410c}
    .nx-cfg-group.t-green{border-left-color:#22c55e}.nx-cfg-group.t-green .nx-cfg-title{color:#15803d}
    .nx-cfg-group.t-yellow{border-left-color:#eab308}.nx-cfg-group.t-yellow .nx-cfg-title{color:#a16207}
    .nx-cfg-group.t-mint{border-left-color:#2dd4bf}.nx-cfg-group.t-mint .nx-cfg-title{color:#0f766e}
    .nx-cfg-group.t-sky{border-left-color:#0ea5e9}.nx-cfg-group.t-sky .nx-cfg-title{color:#0369a1}
    .nx-cfg-group.t-stone{border-left-color:#a8a29e}.nx-cfg-group.t-stone .nx-cfg-title{color:#57534e}
    .nx-cfg-group.t-gray{border-left-color:#94a3b8}.nx-cfg-group.t-gray .nx-cfg-title{color:#64748b}
    .nx-field{display:flex;flex-direction:column;gap:7px;font-size:13px;color:#64748b;font-weight:650}
    .nx-input{width:100%;border:1px solid #dbe5ee;border-radius:11px;padding:11px 13px;font-size:14px;background:#fff;color:#1e293b;outline:none;font-family:inherit;font-weight:500;transition:border-color .15s,box-shadow .15s}
    .nx-section-title{background:linear-gradient(135deg,#0f766e,#334155 60%,#4338ca);-webkit-background-clip:text;background-clip:text;color:transparent}
    .nx-card{background:linear-gradient(180deg,#fff,#fcfdff);transition:box-shadow .18s ease,transform .18s ease}
    .nx-card:hover{box-shadow:0 12px 30px rgba(15,23,42,.06)}
    .nx-starmap-cta{background:radial-gradient(560px 150px at 0% 0%,rgba(56,189,248,.20),transparent 62%),radial-gradient(520px 150px at 100% 100%,rgba(139,92,246,.20),transparent 62%),linear-gradient(135deg,#0a1220,#111a2e 55%,#1a1030);border:1px solid rgba(125,211,252,.24);box-shadow:0 14px 34px rgba(8,15,30,.20)}
    .nx-starmap-cta .nx-card-title{color:#eaf2ff}
    .nx-starmap-cta .nx-muted{color:#8fa3bb}
    .nx-starmap-cta-desc{font-size:12px;line-height:1.8;color:#a9bad0;margin-top:6px;max-width:900px}
    .nx-layer{background:linear-gradient(180deg,#fff,#fbfdff);transition:transform .18s ease,box-shadow .18s ease}
    .nx-layer:hover{transform:translateY(-2px);box-shadow:0 12px 26px rgba(15,23,42,.07)}
    .nx-layer.l0 .nx-layer-icon{background:#ecfdf5;color:#047857}
    .nx-layer.l1 .nx-layer-icon{background:#eff6ff;color:#1d4ed8}
    .nx-layer.l2 .nx-layer-icon{background:#eef2ff;color:#4338ca}
    .nx-layer.l3 .nx-layer-icon{background:#f5f3ff;color:#6d28d9}
    .nx-layer.l4 .nx-layer-icon{background:#fdf2f8;color:#be185d}
    .nx-layer.l5 .nx-layer-icon{background:#fffbeb;color:#b45309}
    .nx-metric{position:relative;overflow:hidden;background:linear-gradient(180deg,#fff,#fbfdff);transition:transform .16s ease,box-shadow .16s ease}
    .nx-metric:hover{transform:translateY(-1px);box-shadow:0 10px 24px rgba(15,23,42,.06)}
    .nx-metric:before{content:"";position:absolute;left:0;top:11px;bottom:11px;width:3px;border-radius:3px;background:#10b981}
    .nx-metric.c-blue:before{background:#0ea5e9}.nx-metric.c-purple:before{background:#8b5cf6}
    .nx-metric.c-orange:before{background:#f59e0b}.nx-metric.c-red:before{background:#ef4444}
    .nx-metric.c-green:before{background:#10b981}
    .nx-metric-value{font-size:21px;color:#1e293b}
    .nx-ghost{background:rgba(255,255,255,.72);backdrop-filter:blur(8px);transition:border-color .15s,color .15s,transform .15s,box-shadow .15s}
    .nx-ghost:hover{border-color:#5eead4;color:#0f766e;transform:translateY(-1px);box-shadow:0 6px 14px rgba(15,118,110,.08)}
    .nx-btn{transition:transform .15s,box-shadow .15s,filter .15s}
    .nx-btn:hover{transform:translateY(-1px)}
    .nx-btn.primary{background:linear-gradient(135deg,#0f766e,#10b981 58%,#0ea5e9);box-shadow:0 6px 16px rgba(16,185,129,.24)}
    .nx-graph-wrap{background:radial-gradient(circle at 50% 42%,#ffffff 0%,#f8fafc 55%,#f1f5f9 100%);box-shadow:inset 0 1px 0 #fff,0 8px 24px rgba(15,23,42,.04)}
    .nx-graph-wrap:before{content:"";position:absolute;inset:0;background-image:linear-gradient(rgba(148,163,184,.07) 1px,transparent 1px),linear-gradient(90deg,rgba(148,163,184,.07) 1px,transparent 1px);background-size:30px 30px;pointer-events:none}
    .nx-graph-node{box-shadow:0 5px 14px rgba(15,23,42,.18),0 0 0 4px rgba(16,185,129,.08);transition:transform .15s,box-shadow .15s}
    .nx-graph-node:hover{transform:translate(-50%,-50%) scale(1.14);box-shadow:0 8px 20px rgba(15,23,42,.24),0 0 0 6px rgba(16,185,129,.12);z-index:3}
    .nx-graph-node.core{box-shadow:0 0 0 4px rgba(245,158,11,.24),0 8px 20px rgba(245,158,11,.25)}
    .nx-graph-node.selected{box-shadow:0 0 0 5px rgba(255,255,255,.9),0 0 0 8px rgba(14,165,233,.32),0 8px 22px rgba(15,23,42,.26);z-index:4}
    .nx-graph-node.dim{opacity:.28;filter:grayscale(.45)}
    .nx-graph-label.dim{opacity:.3}
    .nx-graph-layout{display:grid;grid-template-columns:1fr 300px;gap:14px;align-items:start}
    .nx-graph-panel{min-width:0}
    .nx-graph-side{display:flex;flex-direction:column;gap:14px;min-width:0}
    .nx-graph-filters{background:linear-gradient(180deg,#f8fafc,#fff)}
    .nx-graph-hub{display:flex;align-items:center;gap:7px;width:100%;text-align:left;border:1px solid #eef2f7;background:#fbfdff;border-radius:9px;padding:7px 9px;margin-bottom:5px;cursor:pointer;font-size:11.5px;transition:border-color .15s,transform .15s,box-shadow .15s}
    .nx-graph-hub:hover{border-color:#a7f3d0;transform:translateX(2px);box-shadow:0 4px 10px rgba(15,118,110,.07)}
    .nx-graph-hub.on{border-color:#0ea5e9;background:#eff6ff;box-shadow:0 4px 12px rgba(14,165,233,.14)}
    .nx-cat-dot{display:inline-block;width:8px;height:8px;border-radius:50%;flex:0 0 8px}
    .nx-hub-name{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-weight:700;color:#334155}
    .nx-hub-meta{font-size:10px;color:#94a3b8;font-weight:600}
    .nx-cat-row{display:flex;gap:6px;flex-wrap:wrap;margin:2px 0 12px}
    .nx-suggest{display:flex;align-items:flex-start;gap:12px;padding:10px 0;border-bottom:1px dashed #eef2f7}
    .nx-suggest:last-child{border-bottom:0;padding-bottom:2px}
    .nx-suggest-main{flex:1;min-width:0;text-align:left}
    .nx-suggest-title{display:flex;align-items:center;gap:6px;flex-wrap:wrap;justify-content:flex-start;font-weight:700;font-size:12.5px;color:#0f172a;line-height:1.5;text-align:left}
    .nx-suggest-detail{font-size:11.5px;color:#64748b;margin-top:3px;line-height:1.65}
    .nx-suggest-actions{display:flex;gap:6px;flex:0 0 auto;align-items:center}
    .nx-edit-grid{display:flex;flex-direction:column;gap:8px;margin-bottom:10px}
    .nx-edit-area{width:100%;min-height:96px;resize:vertical;font-size:12px;line-height:1.7;font-family:inherit;padding:10px 12px;border:1px solid #e2e8f0;border-radius:10px;background:#fbfdff;color:#0f172a;outline:none}
    .nx-edit-area:focus{border-color:#0f766e;background:#fff;box-shadow:0 0 0 3px rgba(15,118,110,.08)}
    .nx-cat-chip{display:inline-flex;align-items:center;gap:5px;border:1px solid #e8eef3;background:#fff;color:#475569;border-radius:999px;padding:4px 10px;font-size:11px;font-weight:600;cursor:pointer;transition:border-color .15s,color .15s,transform .15s}
    .nx-cat-chip:hover{border-color:#a7f3d0;color:#0f766e;transform:translateY(-1px)}
    .nx-cat-chip.on{border-color:#0f766e;background:#0f766e;color:#fff}
    .nx-importance{display:flex;align-items:center;gap:4px;margin:8px 0 2px}
    .nx-importance i{width:13px;height:7px;border-radius:3px;background:#e2e8f0}
    .nx-importance i.on{background:linear-gradient(90deg,#f59e0b,#f97316);box-shadow:0 2px 6px rgba(245,158,11,.3)}
    .nx-importance .nx-muted{margin-left:6px}
    .nx-node-head{display:flex;align-items:center;gap:7px;flex-wrap:wrap;font-size:13px}
    .nx-node-head b{font-size:15px}
    .nx-kind{border-radius:6px;padding:2px 8px;font-size:10.5px;font-weight:800}
    .nx-node-stats{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:6px;margin-top:9px}
    .nx-node-stat{background:#f8fafc;border:1px solid #eef2f7;border-radius:8px;padding:6px 8px;text-align:center}
    .nx-node-stat span{display:block;font-size:9px;color:#94a3b8;font-weight:600}
    .nx-node-stat b{font-size:13px;color:#334155}
    .nx-legend-line{display:inline-block;width:14px;height:2px;margin-right:5px;vertical-align:middle;background:#94a3b8}
    .nx-legend-line.dashed{background:repeating-linear-gradient(90deg,#f59e0b 0 5px,transparent 5px 8px);height:2px}
    .nx-input.mini{width:auto;display:inline-block;padding:6px 8px;font-size:11.5px;border-radius:8px}
    .nx-toggle.mini{display:inline-flex;align-items:center;gap:5px;font-size:11.5px;padding:5px 8px;border:1px solid #eef2f7;border-radius:8px;background:#fff;margin:0}
    .nx-toggle.mini input{width:14px;height:14px;margin:0}
    .nx-people-layout{display:grid;grid-template-columns:minmax(0,1fr) 340px;gap:14px;align-items:start}
    .nx-people-side{min-width:0;position:sticky;top:8px;max-height:calc(100vh - 76px);overflow-y:auto;overscroll-behavior:contain;padding-right:2px}
    .nx-person-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px}
    .nx-person-card{text-align:left;background:#fff;border:1px solid #e8eef3;border-radius:14px;padding:12px;cursor:pointer;font-family:inherit;color:#24303d;transition:transform .15s,box-shadow .15s,border-color .15s}
    .nx-person-card:hover{transform:translateY(-2px);box-shadow:0 10px 24px rgba(15,23,42,.07);border-color:#cfe9df}
    .nx-person-card.on{border-color:#0ea5e9;box-shadow:0 0 0 2px rgba(14,165,233,.18),0 10px 24px rgba(14,165,233,.12)}
    .nx-person-top{display:flex;align-items:center;gap:9px}
    .nx-person-avatar{width:34px;height:34px;border-radius:11px;display:flex;align-items:center;justify-content:center;font-weight:850;font-size:15px;flex:0 0 34px}
    .nx-person-avatar.lg{width:42px;height:42px;border-radius:14px;font-size:18px;flex:0 0 42px}
    .nx-person-avatar.has-img{position:relative;overflow:hidden}
    .nx-person-avatar.has-img img{position:absolute;inset:0;width:100%;height:100%;object-fit:cover;z-index:1;background:#eef2f7}
    .nx-people-sections{display:flex;flex-direction:column;gap:14px;min-width:0}
    .nx-people-group{border:1px solid #eef2f7;border-radius:14px;padding:10px 12px;background:#fbfdff}
    .nx-group-head{display:flex;align-items:baseline;gap:8px;margin-bottom:9px}
    .nx-group-title{font-size:13px;font-weight:800;color:#0f172a}
    .nx-health-row{display:flex;gap:8px;align-items:baseline;padding:6px 0;border-bottom:1px solid #f4f7fa;font-size:11.5px;flex-wrap:wrap}
    .nx-health-row b{font-size:12px;color:#0f172a}
    .nx-health-dot{width:8px;height:8px;border-radius:50%;flex:0 0 8px;align-self:center}
    .nx-health-dot.green{background:#10b981}
    .nx-health-dot.orange{background:#f59e0b}
    .nx-health-dot.red{background:#ef4444}
    .nx-person-id{flex:1;min-width:0;display:flex;flex-direction:column;line-height:1.3}
    .nx-person-id b{font-size:13px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
    .nx-person-id span{font-size:10px;color:#94a3b8}
    .nx-person-imp{font-size:10px;font-weight:800;color:#b45309;background:#fffbeb;border-radius:6px;padding:2px 6px}
    .nx-person-summary{font-size:10.5px;color:#64748b;margin-top:8px;line-height:1.5;min-height:30px;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}
    .nx-person-stats{display:flex;gap:10px;flex-wrap:wrap;margin-top:7px;font-size:10px;color:#94a3b8;border-top:1px dashed #eef2f7;padding-top:7px}
    .nx-person-stats b{color:#334155;font-weight:800}
    .nx-person-mention{margin-top:4px;font-size:10px;color:#0f766e;font-weight:700}
    .nx-person-brief{font-size:11.5px;color:#475569;background:#f8fafc;border:1px solid #eef2f7;border-radius:9px;padding:7px 9px;margin-top:9px;line-height:1.55}
    .nx-affinity{background:linear-gradient(135deg,#f8fafc,#fbfdff);border:1px solid #eef2f7;border-radius:10px;padding:8px 10px;margin-top:8px}
    .nx-affinity-head{display:flex;justify-content:space-between;align-items:baseline;gap:8px;font-size:11px;color:#64748b}
    .nx-affinity-value{font-size:16px;font-weight:850;margin-left:3px}
    .nx-affinity-value.pos{color:#059669}.nx-affinity-value.neg{color:#dc2626}.nx-affinity-value.zero{color:#64748b}
    .nx-affinity-label{font-size:11px;font-weight:800}
    .nx-affinity-label.pos{color:#059669}.nx-affinity-label.neg{color:#dc2626}.nx-affinity-label.zero{color:#64748b}
    .nx-affinity-bar{position:relative;height:7px;border-radius:999px;background:linear-gradient(90deg,#fecaca 0%,#f1f5f9 50%,#bbf7d0 100%);margin:8px 0 3px}
    .nx-affinity-bar:after{content:"";position:absolute;left:50%;top:-2px;bottom:-2px;width:1px;background:#cbd5e1}
    .nx-affinity-marker{position:absolute;top:-3px;width:3px;height:13px;border-radius:2px;background:#0f172a;transform:translateX(-50%);z-index:1}
    .nx-affinity-scale{display:flex;justify-content:space-between;font-size:9px;color:#94a3b8}
    .nx-affinity-trend{font-style:normal;font-size:12px;font-weight:800;color:#94a3b8}
    .nx-affinity-trend.up{color:#059669}.nx-affinity-trend.down{color:#dc2626}
    .nx-affinity-metrics{display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-top:7px}
    .nx-affinity-metric{font-size:10px;color:#64748b}
    .nx-affinity-metric b{float:right;color:#334155}
    .nx-affinity-mini{display:block;height:5px;border-radius:999px;background:#eef2f7;margin-top:3px;overflow:hidden}
    .nx-affinity-mini em{display:block;height:100%;border-radius:999px;background:linear-gradient(90deg,#0f766e,#10b981)}
    .nx-affinity-mini.trust em{background:linear-gradient(90deg,#f59e0b,#0ea5e9)}
    .nx-affinity-hint{font-size:9.5px;color:#94a3b8;margin-top:5px;line-height:1.5}
    .nx-rel-history{display:flex;gap:4px;flex-wrap:wrap;margin-top:4px}
    .nx-rel-point{font-size:9px;color:#94a3b8;background:#f8fafc;border:1px solid #eef2f7;border-radius:5px;padding:1px 5px}
    .nx-rel-point b{color:#0f766e;margin-left:2px}
    .nx-alias-row{display:flex;gap:5px;flex-wrap:wrap;margin-top:7px}
    .nx-alias{font-size:10px;background:#f1f5f9;color:#475569;border-radius:6px;padding:2px 7px;font-weight:700}
    .nx-person-fact{display:flex;gap:8px;align-items:baseline;padding:6px 0;border-bottom:1px solid #f4f7fa;font-size:11.5px;flex-wrap:wrap}
    .nx-person-fact.history{opacity:.62}
    .nx-person-fact-actions{display:flex;gap:1px;flex-wrap:wrap;flex-basis:100%;padding-left:70px}
    .nx-portrait{white-space:pre-line;background:linear-gradient(135deg,#f0fdfa,#f8fafc);border:1px solid #dff0ea;border-radius:10px;padding:9px 11px;font-size:11.5px;line-height:1.7;color:#334155}
    .nx-portrait-chips{margin-top:6px}
    .nx-portrait-chips em{font-style:normal;color:#94a3b8;font-size:9px;margin-left:2px}
    .nx-persona-guess{font-size:11.5px;color:#0f766e;background:#ecfdf5;border:1px solid #bbf7d0;border-radius:9px;padding:7px 9px;margin-top:7px;line-height:1.6}
    .nx-portrait-text{font-size:12px;line-height:1.7;color:#334155;background:#fbfdff;border:1px solid #eef2f7;border-radius:10px;padding:9px 11px;white-space:pre-wrap}
    .nx-muted-people-row{display:flex;flex-wrap:wrap;gap:6px}
    .nx-muted-person{display:inline-flex;align-items:center;gap:4px;border:1px solid #eef2f7;background:#fbfdff;border-radius:999px;padding:3px 6px 3px 10px;font-size:10.5px}
    .nx-muted-person .nx-linkbtn{font-size:10px;padding:1px 5px}
    .nx-fact-group-title{font-size:11px;font-weight:800;color:#334155;margin:9px 0 2px}
    .nx-person-factattr{flex:0 0 62px;color:#0f766e;font-weight:700}
    .nx-person-factval{flex:1;color:#475569;line-height:1.5;word-break:break-word}
    .nx-person-links{display:flex;flex-wrap:wrap;gap:6px}
    .nx-person-link{display:inline-flex;align-items:center;gap:5px;border:1px solid #eef2f7;background:#fbfdff;border-radius:999px;padding:4px 9px;font-size:10.5px;color:#334155;cursor:pointer;font-weight:600}
    .nx-person-link:hover{border-color:#a7f3d0;color:#0f766e}
    .nx-person-link em{font-style:normal;color:#94a3b8;font-size:9.5px;font-weight:600}
    .nx-person-record{display:flex;align-items:center;gap:7px;padding:6px 0;border-bottom:1px solid #f4f7fa;font-size:11.5px}
    .nx-person-rectitle{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-weight:600;color:#334155}
    .nx-empty{background:linear-gradient(180deg,#fbfdff,#f7fbfd)}
    .nx-timeline:before{background:linear-gradient(180deg,#a7f3d0,#bfdbfe,#ddd6fe);width:2px}
    .nx-tab-badge{flex:0 0 auto}
    .nx-pill{white-space:nowrap}
    .nx-cal-nav{display:flex;align-items:center;gap:8px;margin:4px 0 10px;font-size:12px}
    .nx-cal{display:grid;grid-template-columns:repeat(7,minmax(0,1fr));gap:6px}
    .nx-cal-head{text-align:center;font-size:11px;color:#94a3b8;font-weight:700}
    .nx-cal-cell{min-height:64px;border:1px solid #e8eef3;border-radius:10px;padding:4px 5px;background:#fff;display:flex;flex-direction:column;gap:3px;transition:border-color .15s,box-shadow .15s}
    .nx-cal-cell.has{background:#f8fafc;cursor:pointer}
    .nx-cal-cell.has:hover{border-color:#a7f3d0;box-shadow:0 4px 10px rgba(15,118,110,.08)}
    .nx-cal-cell.on{border-color:#0f766e;box-shadow:0 0 0 2px rgba(15,118,110,.16) inset}
    .nx-cal-cell.empty{border:none;background:transparent}
    .nx-cal-date{font-size:11px;font-weight:700;color:#334155}
    .nx-cal-badges{display:flex;flex-wrap:wrap;gap:2px}
    .nx-cal-badges .nx-badge{font-size:9px;padding:1px 4px}
    .nx-cal-up{font-size:9.5px;font-weight:800;color:#b45309;background:#fffbeb;border-radius:5px;padding:1px 4px}
    .nx-cal-day-head{font-weight:700;font-size:12.5px;color:#0f172a;margin:12px 0 6px}
    .nx-day-sep td{background:#f1f5f9;color:#475569;font-size:11px;font-weight:700;padding:5px 8px}
    @media (max-width:1100px){.nx-graph-layout{grid-template-columns:1fr}.nx-people-layout{grid-template-columns:1fr}.nx-people-side{position:static;max-height:none;overflow:visible}.nx-graph-side{flex-direction:row;flex-wrap:wrap}.nx-graph-side .nx-card{flex:1 1 280px}.nx-layer-grid{grid-template-columns:repeat(3,minmax(0,1fr))}.nx-metric-grid{grid-template-columns:repeat(4,minmax(0,1fr))}.nx-two-col{grid-template-columns:1fr}.nx-trail-line{min-width:8px}}
    @media (max-width:760px){.nx-person-grid{grid-template-columns:1fr}.nx-node-stats{grid-template-columns:repeat(2,minmax(0,1fr))}.nx-layer-grid{grid-template-columns:repeat(2,minmax(0,1fr))}.nx-metric-grid{grid-template-columns:repeat(2,minmax(0,1fr))}.nx-two-col{grid-template-columns:1fr}.nx-toggle-grid{grid-template-columns:1fr}.nx-candidate-grid{grid-template-columns:1fr}.nx-stage-row{grid-template-columns:28px 110px 60px 1fr}.nx-stage-detail{display:none}.nx-tab{font-size:13px;padding:8px 10px}.nx-title{font-size:23px}.nx-hero{padding:14px}.nx-trail{display:none}}
    """;
}
