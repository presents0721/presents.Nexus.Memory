using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Nexus.Memory;

/// <summary>六层记忆中的一条记录。L0 原文不在这里（在 archive/*.jsonl），L1~L5 都是记录。</summary>
public sealed class NexusRecord
{
    public string Id { get; set; } = "";
    /// <summary>1=摘要 2=事件折叠 3=高层锚点 4=记忆卡 5=核心记忆</summary>
    public int Level { get; set; } = 1;
    public string Kind { get; set; } = "summary";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string ContentFile { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public List<string> Entities { get; set; } = new();
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastAccess { get; set; }
    /// <summary>采用次数：真正被翻阅/确认/使用时才加，决定检索权重与激活度</summary>
    public int AccessCount { get; set; }
    /// <summary>抓取次数：检索出来过，不等于被采用；只用于观察，不影响权重</summary>
    public int FetchCount { get; set; }
    /// <summary>约定卡被重复确认/提到的次数</summary>
    public int Support { get; set; }
    public double Weight { get; set; } = 1;
    public bool Pinned { get; set; }
    public bool Archived { get; set; }
    public int SourceLevel { get; set; }
    public string SourceFile { get; set; } = "";
    public List<string> SourceIds { get; set; } = new();
    public bool Imported { get; set; }
    /// <summary>main=主池（桌面/QQ私聊）；group:123=群池；shared=跨频道共享</summary>
    public string Scope { get; set; } = "main";
    /// <summary>写入时用户情绪标签（本地词典，零 token）</summary>
    public string Mood { get; set; } = "";
    /// <summary>用户主动提及的次数（只有用户消息计数，助手复述/检索/重试不算）</summary>
    public int MentionCount { get; set; }
    public DateTime LastUserMention { get; set; }
    /// <summary>detail / cold：只控制是否进近忆，不改正文、不改折叠、不影响线索检索</summary>
    public string Stage { get; set; } = "detail";
    /// <summary>可见性：normal / secret（自动不进、显式可读）/ never_say（自动和工具都不返回）</summary>
    public string Visibility { get; set; } = "normal";
    /// <summary>谁知道：空=按当前池；可写 main / group:123 / shared，限制只有这些池自动可见</summary>
    public List<string> KnownBy { get; set; } = new();
    /// <summary>最近一次人工升降层时的来源层（0 = 没改过），用于日历/列表标注「升上来的」</summary>
    public int LevelFrom { get; set; }
    public DateTime LevelChangedAt { get; set; }
    /// <summary>人工纠错：保留原文，但不再自动注入/浮现；显式搜索仍可查到</summary>
    public bool Refuted { get; set; }
    public DateTime RefutedAt { get; set; }

    [JsonIgnore] public string Content { get; set; } = "";
    [JsonIgnore] public bool ContentLoaded { get; set; }

    public string LevelText => $"L{Level}";
    public string KindText => Kind switch
    {
        "summary" => "萃取",
        "episode" => "织卷",
        "anchor" => "沉淀",
        "card" => "铭刻",
        "core" => "心核",
        "manual" => "手记",
        "rumination" => "联想",
        "study" => "学习",
        _ => Kind
    };
}

/// <summary>事实池中的一条原子事实。</summary>
public sealed class NexusFact
{
    public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Attribute { get; set; } = "";
    public string Value { get; set; } = "";
    public string Category { get; set; } = "general";
    /// <summary>self=本人佐证 / external=外部来源 / inference=模型推断；推断不当作事实展示</summary>
    public string Evidence { get; set; } = "inference";
    /// <summary>active / superseded / conflict / archived</summary>
    public string Status { get; set; } = "active";
    public double Confidence { get; set; } = 0.8;
    public string SourceRecordId { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>这条事实从什么时候开始成立（默认同创建时间）</summary>
    public DateTime ValidFrom { get; set; }
    /// <summary>最近一次被本人/新证据确认的时间；旧事实没有这个字段时按 UpdatedAt 算</summary>
    public DateTime ConfirmedAt { get; set; }
    public string Supersedes { get; set; } = "";
    public bool Pinned { get; set; }
    public List<string> Tags { get; set; } = new();
    /// <summary>被回忆/查询命中的次数，用于星体激活权重与回收</summary>
    public int AccessCount { get; set; }
    /// <summary>被抓取过、但未必被采用的次数；不影响权重</summary>
    public int FetchCount { get; set; }
    /// <summary>约定卡被重复确认/提到的次数</summary>
    public int Support { get; set; }
    /// <summary>main / group:123 / shared</summary>
    public string Scope { get; set; } = "main";
    /// <summary>可见性：normal / secret / never_say</summary>
    public string Visibility { get; set; } = "normal";
    /// <summary>谁知道：空=按当前池；可写 main / group:123 / shared</summary>
    public List<string> KnownBy { get; set; } = new();

    [JsonIgnore] public string Key => NormalizeKey(Subject + "|" + Attribute);

    public static string EvidenceLabel(string? evidence) => (evidence ?? "").Trim().ToLowerInvariant() switch
    {
        "self" => "本人佐证",
        "external" => "外部来源",
        "observed" => "直接观察",
        _ => "模型推断"
    };

    public static int EvidenceRank(string? evidence) => (evidence ?? "").Trim().ToLowerInvariant() switch
    {
        "self" => 3,
        "observed" => 3,
        "external" => 2,
        _ => 1
    };

    /// <summary>待确认：活跃、非常驻、超过 N 天没被再次确认。</summary>
    public static bool IsStale(NexusFact fact, int days)
    {
        if (fact == null || fact.Pinned) return false;
        if (!string.Equals(fact.Status, "active", StringComparison.OrdinalIgnoreCase)) return false;
        DateTime last = fact.ConfirmedAt == default ? fact.UpdatedAt : fact.ConfirmedAt;
        if (last == default) return false;
        return (DateTime.Now - last).TotalDays > Math.Max(1, days);
    }

    public static string NormalizeKey(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        Span<char> buffer = stackalloc char[Math.Min(text.Length, 256)];
        int n = 0;
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                buffer[n++] = char.ToLowerInvariant(c);
                if (n >= buffer.Length) break;
            }
        }
        return new string(buffer[..n]);
    }
}

public sealed class NexusGraphNode
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "concept";
    public int Count { get; set; }
    public List<string> RecordIds { get; set; } = new();
    public List<string> FactIds { get; set; } = new();
    public int FactCount { get; set; }
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public double Weight { get; set; } = 1;
    public int Importance { get; set; } = 1;
    /// <summary>节点上所有记忆/事实被命中的次数之和</summary>
    public int Activation { get; set; }
    public bool Pinned { get; set; }
    public bool Core { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class NexusGraphEdge
{
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    /// <summary>cooccur=共现；fact=事实关系</summary>
    public string Kind { get; set; } = "cooccur";
    public int Weight { get; set; } = 1;
    public double Confidence { get; set; } = 0.55;
    public DateTime LastSeen { get; set; }
    public List<string> RecordIds { get; set; } = new();
    public List<string> FactIds { get; set; } = new();
}

/// <summary>L0 原文档案中的一轮消息。</summary>
public sealed class NexusTurn
{
    public string Id { get; set; } = "";
    public string SessionId { get; set; } = "";
    public DateTime Ts { get; set; }
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string BatchId { get; set; } = "";
    public bool Imported { get; set; }
    public string SourceFile { get; set; } = "";
    /// <summary>main / group:123</summary>
    public string Scope { get; set; } = "main";
}

public sealed class NexusEvent
{
    public DateTime Ts { get; set; }
    public string Kind { get; set; } = "info";
    public string Message { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>没聊完的事：约定、计划、待回答的问题。跨天保留，到期标 needs_review，不自动当已完成。</summary>
public sealed class NexusOpenLoop
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Scope { get; set; } = "main";
    public DateTime CreatedAt { get; set; }
    public DateTime LastMention { get; set; }
    public DateTime? DueAt { get; set; }
    /// <summary>open / needs_review / done</summary>
    public string Status { get; set; } = "open";
}

/// <summary>记录级修订账本：supersede = 被新结论推翻；note = 普通批注。绝不改记录原文。</summary>
public sealed class NexusRevision
{
    public string OldId { get; set; } = "";
    public string NewId { get; set; } = "";
    /// <summary>supersede / note</summary>
    public string Kind { get; set; } = "note";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class NexusInjection
{
    public DateTime Ts { get; set; }
    public string Query { get; set; } = "";
    public int Hits { get; set; }
    public double TopScore { get; set; }
    public int InjectedChars { get; set; }
    public int EstimatedTokens { get; set; }
    public string Kind { get; set; } = "auto";
    public string Block { get; set; } = "";
    public string Scope { get; set; } = "main";
}

public sealed class NexusState
{
    public int StoredRounds { get; set; }
    public int PendingRounds { get; set; }
    public int RecallTriggers { get; set; }
    public int RecallHits { get; set; }
    public long InjectedChars { get; set; }
    public double InjectedTokens { get; set; }
    public int CompressionRounds { get; set; }
    public int CompressionFailures { get; set; }
    public int CompressionCharsSent { get; set; }
    public int CompressionCharsReceived { get; set; }
    public int TodayCompressionCalls { get; set; }
    public int TodayCompressionChars { get; set; }
    public string TodayKey { get; set; } = "";
    public double WaterLevel { get; set; }
    public DateTime LastCompressionAt { get; set; }
    public DateTime LastRecallAt { get; set; }
    public DateTime LastMaintainAt { get; set; }
    public DateTime LastAuditAt { get; set; }
    public DateTime LastPromptAt { get; set; }
    public DateTime StartedAt { get; set; }
    public string LastCompressionResult { get; set; } = "";
    public string LastRecallQuery { get; set; } = "";
    public string LastRecallBlock { get; set; } = "";
    public string LastError { get; set; } = "";
    public int FactConflicts { get; set; }
    public int SearchTests { get; set; }
    public long TotalSearchMilliseconds { get; set; }
    public DateTime LastSearchAt { get; set; }
    public int ImportedRecords { get; set; }
    public bool OfficialImportDone { get; set; }
    public int PurifyRuns { get; set; }
    public int PurifyRemovedMessages { get; set; }
    public long PurifyCharsSaved { get; set; }
    public DateTime LastPurifyAt { get; set; }
    public string PurifyLastResult { get; set; } = "";
    /// <summary>被手动抹去并静音的事实值，后续抽取不会再生成同值事实。</summary>
    public List<string> MutedFacts { get; set; } = new();
    /// <summary>被手动从人物档案移除的人物（池 + 名字）。只隐藏画像，不改记忆与矿脉。</summary>
    public List<string> MutedPeople { get; set; } = new();
    /// <summary>最近从 QChat 消息里看到的群名（group:id → 群名），群改名后优先用最新的。</summary>
    public Dictionary<string, string> GroupNames { get; set; } = new();
    /// <summary>群名版本号：改名后界面缓存要跟着失效。</summary>
    public int GroupNameVersion { get; set; }
    /// <summary>人物长期画像侧写缓存（人工生成，按池 + 名字）。</summary>
    public List<NexusPersonPortrait> PersonPortraits { get; set; } = new();
    /// <summary>人物关系快照：按池 + 稳定身份，避免好感度被单条摘要带飞。</summary>
    public List<NexusPersonRelation> PersonRelations { get; set; } = new();
    /// <summary>被忽略的复盘建议 key</summary>
    public List<string> DismissedSuggestions { get; set; } = new();
    /// <summary>最近一次隐私体检命中数</summary>
    public int PrivacyHits { get; set; }
    public DateTime PrivacyLastAt { get; set; }
    public string LastMoodLabel { get; set; } = "平静";
    public double LastMoodValence { get; set; }
    public double LastMoodArousal { get; set; }
    public DateTime LastMoodAt { get; set; }
    public DateTime LastUserMessageAt { get; set; }
    public string RuminationDayKey { get; set; } = "";
    public int RuminationCountToday { get; set; }
    public DateTime LastRuminationAt { get; set; }
    public string LastRuminationResult { get; set; } = "";
    /// <summary>关系基线（慢变）：熟悉度 / 信任 / 最近相处基调</summary>
    public double Familiarity { get; set; }
    public double Trust { get; set; } = 0.4;
    public double ToneValence { get; set; }
    public int InteractionCount { get; set; }
    public string RecentTone { get; set; } = "平稳";
    public DateTime RelationshipUpdatedAt { get; set; }
    public DateTime LastContinuityAt { get; set; }
    /// <summary>未完成事项</summary>
    public List<NexusOpenLoop> OpenLoops { get; set; } = new();
    /// <summary>记录级修订账本</summary>
    public List<NexusRevision> Revisions { get; set; } = new();
    /// <summary>上一轮候选旧事的 id（只活一轮，用户补充线索后重查）</summary>
    public List<string> LastRecallCandidates { get; set; } = new();
    public string LastCandidateQuery { get; set; } = "";
    /// <summary>上一次附加的近忆内容指纹；内容没变就压住，不每轮重复塞同一段旧事。</summary>
    public string LastRecentDigestKey { get; set; } = "";
    public DateTime LastRecentDigestAt { get; set; }
    /// <summary>感触日志：当日计数、最近一次，以及“有感触待写”的标记</summary>
    public string JournalDayKey { get; set; } = "";
    public int JournalCountToday { get; set; }
    public DateTime LastJournalAt { get; set; }
    public DateTime PendingJournalAt { get; set; }
    public string PendingJournalMood { get; set; } = "";
    public string PendingJournalHint { get; set; } = "";
    /// <summary>user = 从用户消息触发；reply = 从角色自己的回复触发（刷帖子/视频后有感而发）</summary>
    public string PendingJournalSource { get; set; } = "";
    /// <summary>已收进记忆的外部学习笔记指纹，避免同一条重复入库</summary>
    public List<string> ExternalNoteKeys { get; set; } = new();
    /// <summary>被手动抹去的记录 id；旧档重扫时跳过，避免「删了又回来」</summary>
    public List<string> ForgottenIds { get; set; } = new();
    /// <summary>被手动抹去的旧档来源文件；官方导入重扫时跳过</summary>
    public List<string> ForgottenSourceFiles { get; set; } = new();
    /// <summary>最近一次库体检</summary>
    public DateTime LastHealthAt { get; set; }
    public int LastHealthWarn { get; set; }
    public int LastHealthBad { get; set; }
    public int HealthRecordBaseline { get; set; }
    public int HealthFactBaseline { get; set; }
    /// <summary>弱世界状态：最近对话里活跃的人 / 地点 / 话题，只本地抽取，不调模型</summary>
    public List<NexusWorldThread> WorldThreads { get; set; } = new();
    public DateTime WorldUpdatedAt { get; set; }
    public string WorldMood { get; set; } = "";
    /// <summary>浮现频道：消息计数、每日计数、冷却与去重</summary>
    public int SurfaceMessages { get; set; }
    public string SurfaceDayKey { get; set; } = "";
    public int SurfaceCountToday { get; set; }
    public int SurfaceTotal { get; set; }
    public DateTime LastSurfaceAt { get; set; }
    public string LastSurfaceQuery { get; set; } = "";
    public string LastSurfaceBlock { get; set; } = "";
    public List<string> SurfaceRecentIds { get; set; } = new();
    public Dictionary<string, DateTime> SurfaceHistory { get; set; } = new();
    /// <summary>模型预感：待验素材、最近一次运行与计数</summary>
    public List<NexusPrescienceMaterial> PrescienceMaterials { get; set; } = new();
    public int PrescienceMessages { get; set; }
    public DateTime LastPrescienceAt { get; set; }
    public int PrescienceRuns { get; set; }
    public string LastPrescienceResult { get; set; } = "";
    /// <summary>提及账本：从 L0 发言统计「被提到的名字」，和摘要实体统计分开</summary>
    public List<NexusMentionStat> MentionStats { get; set; } = new();
    /// <summary>疑似人名：只在待确认列表里，不进主统计</summary>
    public List<NexusMentionCandidate> MentionCandidates { get; set; } = new();
    public List<string> MentionIgnored { get; set; } = new();
    public int MentionLedgerVersion { get; set; }
}

/// <summary>一个人的提及账本：明确 @ / 已知名字 / 消息条数，按池分开。</summary>
public sealed class NexusMentionStat
{
    /// <summary>池 + QQ 或池 + 名字，作为稳定键</summary>
    public string Key { get; set; } = "";
    public string Scope { get; set; } = "main";
    public string Qq { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    /// <summary>被提到的消息条数：同一条消息重复提到只算 1 条</summary>
    public int MentionMessages { get; set; }
    /// <summary>本人实际发言的条数（来自 [QQ(昵称)] 标签，群聊里最准）</summary>
    public int SpokeMessages { get; set; }
    /// <summary>明确 @ 的次数</summary>
    public int AtMentions { get; set; }
    /// <summary>明确指名（@ / QQ 标签 / 昵称(QQ号)）的次数</summary>
    public int ExplicitMentions { get; set; }
    public DateTime FirstMentionAt { get; set; }
    public DateTime LastMentionAt { get; set; }
    public DateTime FirstSpokeAt { get; set; }
    public DateTime LastSpokeAt { get; set; }
    public string LastSample { get; set; } = "";
}

/// <summary>疑似人名候选：先观察，等用户确认后才进入人名词典。</summary>
public sealed class NexusMentionCandidate
{
    public string Key { get; set; } = "";
    public string Scope { get; set; } = "main";
    public string Term { get; set; } = "";
    public int MessageCount { get; set; }
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public string Sample { get; set; } = "";
}

/// <summary>模型预感素材：一条短预感 + 检索词 + 双期限（到点后算应验窗口，超时作废）。</summary>
public sealed class NexusPrescienceMaterial
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Query { get; set; } = "";
    public double Confidence { get; set; } = 0.5;
    public DateTime CreatedAt { get; set; }
    public DateTime DueAt { get; set; }
    public DateTime RemoveAt { get; set; }
    /// <summary>pending / hit / missed / expired</summary>
    public string Status { get; set; } = "pending";
    public DateTime CheckedAt { get; set; }
    public DateTime SurfacedAt { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>弱世界模型的一条活跃线索：最近对话里反复出现的人、地点或话题。</summary>
public sealed class NexusWorldThread
{
    public string Term { get; set; } = "";
    /// <summary>person / place / concept / open_loop</summary>
    public string Kind { get; set; } = "concept";
    public string KindLabel { get; set; } = "话题";
    public double Weight { get; set; }
    public DateTime LastAt { get; set; }
}

/// <summary>一条库体检结论。</summary>
public sealed class NexusHealthCheck
{
    public string Key { get; set; } = "";
    /// <summary>ok / warn / bad</summary>
    public string Level { get; set; } = "ok";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class NexusHealthReport
{
    public DateTime At { get; set; }
    public int Warn { get; set; }
    public int Bad { get; set; }
    public string Summary { get; set; } = "";
    public List<NexusHealthCheck> Checks { get; set; } = new();
}

public sealed class NexusHistoryFile
{
    public int Version { get; set; } = 2;
    public DateTime SavedAt { get; set; }
    public List<NexusHistoryMessage> Messages { get; set; } = new();
}

public sealed class NexusHistoryMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public DateTime Ts { get; set; }
    public string MemoryId { get; set; } = "";
    public bool Synthetic { get; set; }
}

// ─────────────────────────────────────────────────────────────
// UI 快照模型（只读，供 Blazor 页面渲染）
// ─────────────────────────────────────────────────────────────

public sealed class NexusSuggestionCard
{
    public string Key { get; set; } = "";
    /// <summary>constraint / fact / duplicate / dormant</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>promote / open_facts / open_record / archive</summary>
    public string Action { get; set; } = "";
    public string ActionLabel { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string Query { get; set; } = "";
}

public sealed class NexusConstraintCard
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public int Level { get; set; }
    public int Support { get; set; }
    public bool Promoted { get; set; }
    public bool Pinned { get; set; }
    public string Scope { get; set; } = "main";
    public string ScopeLabel { get; set; } = "主池";
    public string TimeText { get; set; } = "";
}

/// <summary>常驻提示词预览：完整文本 + 分段字数/预算，供界面排查“为什么没记住”。</summary>
public sealed class NexusPromptPreview
{
    public string Text { get; set; } = "";
    public int Tokens { get; set; }
    public List<NexusPromptSection> Sections { get; set; } = new();
}

public sealed class NexusPromptSection
{
    public string Name { get; set; } = "";
    public int Chars { get; set; }
    /// <summary>该段预算，0 = 由条数/字数参数控制，没有硬预算</summary>
    public int Budget { get; set; }
    public int Items { get; set; }
    public int Skipped { get; set; }
    public bool Truncated { get; set; }
}

public sealed class NexusUiSnapshot
{
    public DateTime Now { get; set; }
    public bool Enabled { get; set; }
    public string StatusLine { get; set; } = "";
    public string StoragePath { get; set; } = "";
    public int StoredRounds { get; set; }
    public int PendingRounds { get; set; }
    public int L1Count { get; set; }
    public int L2Count { get; set; }
    public int L3Count { get; set; }
    public int L4Count { get; set; }
    public int L5Count { get; set; }
    public int L1Archived { get; set; }
    public int RecallTriggers { get; set; }
    public int RecallHits { get; set; }
    public double HitRate { get; set; }
    public long InjectedChars { get; set; }
    public double InjectedTokens { get; set; }
    public double SavedTokens { get; set; }
    public int FactCount { get; set; }
    /// <summary>群名版本：改名后人物画像缓存要失效</summary>
    public int GroupNameVersion { get; set; }
    public int FactConflicts { get; set; }
    public int FactSuperseded { get; set; }
    public int MutedFactCount { get; set; }
    public int GraphNodeCount { get; set; }
    public int GraphEdgeCount { get; set; }
    public int GraphClusterCount { get; set; }
    public int GraphIsolatedCount { get; set; }
    public int GraphPinnedCount { get; set; }
    public int GraphCoreCount { get; set; }
    public int GraphFactEdgeCount { get; set; }
    public List<NexusGraphCategoryCount> GraphCategories { get; set; } = new();
    public int PeopleCount { get; set; }
    public int VectorIndexed { get; set; }
    public bool VectorEnabled { get; set; }
    public int CompressionRounds { get; set; }
    public int CompressionFailures { get; set; }
    public int TodayCompressionCalls { get; set; }
    public int DailyCompressionLimit { get; set; }
    public int AvgSearchMs { get; set; }
    public int SearchTests { get; set; }
    public int PendingCompression { get; set; }
    public DateTime LastCompressionAt { get; set; }
    public string LastCompressionResult { get; set; } = "";
    public string CorePreview { get; set; } = "";
    public int CoreChars { get; set; }
    public int CoreBudget { get; set; }
    public string LastRecallQuery { get; set; } = "";
    public string LastRecallBlock { get; set; } = "";
    public string LastError { get; set; } = "";
    public long ArchiveBytes { get; set; }
    public int TotalRecords { get; set; }
    public int ImportedCount { get; set; }
    public bool PurifyEnabled { get; set; }
    public bool PurifyAutoDetect { get; set; }
    public int PurifyRulesCount { get; set; }
    public int PurifyRuns { get; set; }
    public int PurifyRemovedMessages { get; set; }
    public long PurifyCharsSaved { get; set; }
    public DateTime PurifyLastAt { get; set; }
    public string PurifyLastResult { get; set; } = "";
    public List<string> PurifyDetails { get; set; } = new();

    public List<NexusRecordCard> RecentRecords { get; set; } = new();
    public List<NexusRecordCard> DeepRecords { get; set; } = new();
    /// <summary>全部层级的时间倒序索引，供「近期记忆」按 L1~L5 分栏查看。</summary>
    public List<NexusRecordCard> RecordIndex { get; set; } = new();
    public List<NexusConstraintCard> Constraints { get; set; } = new();
    public List<NexusSuggestionCard> Suggestions { get; set; } = new();
    public int PrivacyHits { get; set; }
    public DateTime PrivacyLastAt { get; set; }
    public string PrivacyKindText { get; set; } = "";
    public string MoodLabel { get; set; } = "平静";
    public double MoodValence { get; set; }
    public double MoodArousal { get; set; }
    public DateTime MoodAt { get; set; }
    public int RuminationToday { get; set; }
    public int RuminationLimit { get; set; }
    public DateTime LastRuminationAt { get; set; }
    public double Familiarity { get; set; }
    public double Trust { get; set; }
    public int InteractionCount { get; set; }
    public string RecentTone { get; set; } = "平稳";
    public DateTime LastContinuityAt { get; set; }
    public List<NexusOpenLoop> OpenLoops { get; set; } = new();
    public string PrivacyPath { get; set; } = "";
    public List<NexusPrivacyHit> PrivacyRows { get; set; } = new();
    public bool JournalEnabled { get; set; }
    public string JournalPath { get; set; } = "";
    public string JournalPreview { get; set; } = "";
    public int JournalToday { get; set; }
    public int JournalDailyLimit { get; set; }
    public DateTime LastJournalAt { get; set; }
    public List<NexusFactCard> Facts { get; set; } = new();
    public List<NexusInjectionRow> Injections { get; set; } = new();
    public List<NexusEventRow> Events { get; set; } = new();
    public List<NexusGraphNodeView> GraphNodes { get; set; } = new();
    public List<NexusGraphEdgeView> GraphEdges { get; set; } = new();
    /// <summary>库体检结果（启动与手动触发时更新）</summary>
    public DateTime HealthAt { get; set; }
    public int HealthWarn { get; set; }
    public int HealthBad { get; set; }
    public string HealthSummary { get; set; } = "";
    public List<NexusHealthCheck> HealthChecks { get; set; } = new();
    /// <summary>浮现频道与弱世界状态</summary>
    public bool SurfaceEnabled { get; set; }
    public int SurfaceToday { get; set; }
    public int SurfaceDailyLimit { get; set; }
    public int SurfaceTotal { get; set; }
    public DateTime LastSurfaceAt { get; set; }
    public string LastSurfaceQuery { get; set; } = "";
    public string LastSurfaceBlock { get; set; } = "";
    public List<NexusWorldThread> WorldThreads { get; set; } = new();
    public DateTime WorldUpdatedAt { get; set; }
    public string WorldMood { get; set; } = "";
    /// <summary>到期 / 临近的未完成事项数量，供潮生旧忆面板显示</summary>
    public int DueLoopCount { get; set; }
    public int UpcomingLoopCount { get; set; }
    /// <summary>模型预感</summary>
    public bool ModelPrescienceEnabled { get; set; }
    public int PrescienceRuns { get; set; }
    public DateTime LastPrescienceAt { get; set; }
    public string LastPrescienceResult { get; set; } = "";
    public List<NexusPrescienceMaterial> PrescienceMaterials { get; set; } = new();
    /// <summary>待确认的疑似人名与已确认提及账本人数</summary>
    public List<NexusMentionCandidate> MentionCandidates { get; set; } = new();
    public int MentionStatCount { get; set; }
}

public sealed class NexusRecordCard
{
    public string Id { get; set; } = "";
    public int Level { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>未截断的完整摘要，编辑时回填用（避免把截断稿写回存档）</summary>
    public string FullSummary { get; set; } = "";
    public string TimeText { get; set; } = "";
    public string Entities { get; set; } = "";
    /// <summary>normal / secret / never_say</summary>
    public string Visibility { get; set; } = "normal";
    public bool Refuted { get; set; }
    public bool Pinned { get; set; }
    public bool Archived { get; set; }
    public bool Imported { get; set; }
    public double Weight { get; set; }
    public int AccessCount { get; set; }
    public int MentionCount { get; set; }
    public string LastMentionText { get; set; } = "";
    public bool Superseded { get; set; }
    public string RevisionMark { get; set; } = "";
    public bool Cold { get; set; }
    public int SummaryChars { get; set; }
    public string Scope { get; set; } = "main";
    public string ScopeLabel { get; set; } = "主池";
    /// <summary>写入时间（日历按天分组用）</summary>
    public DateTime CreatedAt { get; set; }
    /// <summary>最近一次人工升降层的来源层（0 = 没改过）</summary>
    public int LevelFrom { get; set; }
    public DateTime LevelChangedAt { get; set; }
    /// <summary>来源标注：升层 / 折叠自 N 条 L1 / 旧档导入 / 合并</summary>
    public string OriginText { get; set; } = "";
}

public sealed class NexusFactCard
{
    public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Attribute { get; set; } = "";
    public string Value { get; set; } = "";
    /// <summary>normal / secret / never_say</summary>
    public string Visibility { get; set; } = "normal";
    public List<string> KnownBy { get; set; } = new();
    public string Category { get; set; } = "";
    public string Status { get; set; } = "active";
    /// <summary>self / external / observed / inference</summary>
    public string Evidence { get; set; } = "inference";
    public double Confidence { get; set; }
    public string SourceRecordId { get; set; } = "";
    public string UpdatedText { get; set; } = "";
    /// <summary>这条从什么时候开始成立</summary>
    public string ValidFromText { get; set; } = "";
    /// <summary>最近一次确认</summary>
    public string ConfirmedText { get; set; } = "";
    /// <summary>超过阈值没确认，界面标待确认</summary>
    public bool Stale { get; set; }
    public bool Pinned { get; set; }
    public string Scope { get; set; } = "main";
    public string ScopeLabel { get; set; } = "主池";
}

public sealed class NexusInjectionRow
{
    public string TimeText { get; set; } = "";
    public string Query { get; set; } = "";
    public int Hits { get; set; }
    public double TopScore { get; set; }
    public int Chars { get; set; }
    public int Tokens { get; set; }
    public string Kind { get; set; } = "";
    public string Block { get; set; } = "";
    public string Scope { get; set; } = "main";
}

public sealed class NexusEventRow
{
    public string TimeText { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class NexusGraphNodeView
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "concept";
    public string KindLabel { get; set; } = "概念";
    public int Degree { get; set; }
    public int Count { get; set; }
    public int Importance { get; set; } = 1;
    public int Activation { get; set; }
    public bool Pinned { get; set; }
    public bool Core { get; set; }
    public bool Active { get; set; } = true;
    public int SourceCount { get; set; }
    public int FactCount { get; set; }
    public int Cluster { get; set; }
    public bool Isolated { get; set; }
    public bool ShowLabel { get; set; } = true;
    public string FirstSeenText { get; set; } = "";
    public string LastSeenText { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Radius { get; set; }
    public string Color { get; set; } = "#10b981";
    public string Tooltip { get; set; } = "";
}

public sealed class NexusGraphEdgeView
{
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    public string Kind { get; set; } = "cooccur";
    public string KindLabel { get; set; } = "共现";
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public int Weight { get; set; }
    public double Opacity { get; set; }
    public string Color { get; set; } = "#94a3b8";
    public string Tooltip { get; set; } = "";
}

public sealed class NexusGraphCategoryCount
{
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public string Color { get; set; } = "#10b981";
}

public sealed class NexusGraphSectorView
{
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public string Color { get; set; } = "#10b981";
    public int Count { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class NexusGraphView
{
    public List<NexusGraphNodeView> Nodes { get; set; } = new();
    public List<NexusGraphEdgeView> Edges { get; set; } = new();
    public List<NexusGraphSectorView> Sectors { get; set; } = new();
    public double Width { get; set; } = 940;
    public double Height { get; set; } = 520;
    public int TotalNodes { get; set; }
    public int TotalEdges { get; set; }
    public int VisibleNodes { get; set; }
    public int VisibleEdges { get; set; }
    public int ClusterCount { get; set; }
    public int IsolatedCount { get; set; }
    public int PinnedCount { get; set; }
    public int CoreCount { get; set; }
    public int FactEdgeCount { get; set; }
    public List<NexusGraphCategoryCount> Categories { get; set; } = new();
    public string Summary { get; set; } = "";
}

// ─────────────────────────────────────────────────────────────
// 人物画像（按 QQ 号 / 昵称 / 群组聚合）
// ─────────────────────────────────────────────────────────────

public sealed class NexusPersonCard
{
    public string Name { get; set; } = "";
    /// <summary>qq / nickname / group / self</summary>
    public string Type { get; set; } = "nickname";
    public string TypeLabel { get; set; } = "昵称";
    public string Color { get; set; } = "#8b5cf6";
    /// <summary>所属池：main / group:123</summary>
    public string Scope { get; set; } = "main";
    public string ScopeLabel { get; set; } = "主池";
    /// <summary>群昵称（优先取「昵称(QQ号)」这类主体里的昵称）</summary>
    public string Nickname { get; set; } = "";
    public string Qq { get; set; } = "";
    /// <summary>展示名：群昵称 (QQ号) / QQ号 / 昵称</summary>
    public string DisplayName { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    public int Importance { get; set; } = 1;
    public bool Pinned { get; set; }
    public bool Core { get; set; }
    public bool Active { get; set; } = true;
    public int Count { get; set; }
    public int SourceCount { get; set; }
    public int FactCount { get; set; }
    /// <summary>被提到的消息条数（L0 提及账本，明确 @ + 已知名字）</summary>
    public int MentionedMessages { get; set; }
    public int AtMentions { get; set; }
    /// <summary>疑似提及条数；只在待确认里，不算进主统计</summary>
    public int SuspectMentions { get; set; }
    public string MentionText { get; set; } = "";
    public int Degree { get; set; }
    public string FirstSeenText { get; set; } = "";
    public string LastSeenText { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>对这个人当前的好感度：-100（很反感）~ 100（很亲近）</summary>
    public int Affinity { get; set; }
    /// <summary>本次语气算出来的目标值，快照会小步往它靠</summary>
    public int LiveAffinity { get; set; }
    public string AffinityLabel { get; set; } = "中性";
    /// <summary>好感度依据：用了多少条记忆/关系事实，样本少时提示只作参考</summary>
    public string AffinityHint { get; set; } = "";
    /// <summary>稳定关系快照：熟悉度 0~100</summary>
    public int Familiarity { get; set; }
    /// <summary>稳定关系快照：信任 -100~100</summary>
    public int Trust { get; set; }
    public string RelationUpdatedText { get; set; } = "";
    /// <summary>up / down / stable</summary>
    public string RelationTrend { get; set; } = "stable";
    public string RelationEvidence { get; set; } = "";
    public List<string> Boundaries { get; set; } = new();
    public List<string> Promises { get; set; } = new();
    public List<NexusRelationPoint> RelationHistory { get; set; } = new();
    /// <summary>长期画像：跨全部记忆与事实的本地归纳，不是只取最近</summary>
    public string LongTerm { get; set; } = "";
    /// <summary>长期画像的一句话判断：像什么样的人 / 样本够不够</summary>
    public string PersonaGuess { get; set; } = "";
    /// <summary>长期话题词（来自全部记忆的标签/实体）</summary>
    public List<NexusPersonTheme> Themes { get; set; } = new();
    /// <summary>稳定特征：性格 / 喜好 / 身份类事实</summary>
    public List<NexusPersonTrait> Traits { get; set; } = new();
    public int TotalRecords { get; set; }
    public int SpanDays { get; set; }
    /// <summary>缓存的人工/模型画像侧写</summary>
    public string PortraitText { get; set; } = "";
    public string PortraitMeta { get; set; } = "";
    public string PortraitKey { get; set; } = "";
    public List<NexusPersonFact> Facts { get; set; } = new();
    /// <summary>当前成立的事实</summary>
    public List<NexusPersonFact> CurrentFacts { get; set; } = new();
    /// <summary>待确认 / 有矛盾的事实</summary>
    public List<NexusPersonFact> PendingFacts { get; set; } = new();
    /// <summary>已褪色 / 封存的历史事实</summary>
    public List<NexusPersonFact> HistoryFacts { get; set; } = new();
    public List<NexusPersonLink> Links { get; set; } = new();
    public List<NexusPersonRecord> Records { get; set; } = new();
}

/// <summary>长期话题词。</summary>
public sealed class NexusPersonTheme
{
    public string Term { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>稳定特征：一条性格/喜好/身份类事实。</summary>
public sealed class NexusPersonTrait
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string Evidence { get; set; } = "inference";
}

/// <summary>缓存的人物长期画像侧写。</summary>
public sealed class NexusPersonPortrait
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Scope { get; set; } = "main";
    public string Text { get; set; } = "";
    public DateTime At { get; set; }
    public int FactCount { get; set; }
    public int RecordCount { get; set; }
}

/// <summary>人物关系快照：按池 + 稳定身份存，不随一次摘要语气大起大落。</summary>
public sealed class NexusPersonRelation
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Scope { get; set; } = "main";
    public int Affinity { get; set; }
    public int Familiarity { get; set; }
    public int Trust { get; set; }
    /// <summary>up / down / stable</summary>
    public string Trend { get; set; } = "stable";
    public DateTime UpdatedAt { get; set; }
    public int RecordCount { get; set; }
    public int FactCount { get; set; }
    public List<string> Boundaries { get; set; } = new();
    public List<string> Promises { get; set; } = new();
    public List<NexusRelationPoint> History { get; set; } = new();
}

public sealed class NexusRelationPoint
{
    public DateTime At { get; set; }
    public int Affinity { get; set; }
    public int Familiarity { get; set; }
    public int Trust { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>人物档案里被移除、可恢复的条目。</summary>
public sealed class NexusMutedPerson
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Scope { get; set; } = "main";
    public string ScopeLabel { get; set; } = "主池";
}

public sealed class NexusPersonFact
{
    public string Id { get; set; } = "";
    public string Attribute { get; set; } = "";
    public string Value { get; set; } = "";
    public string Category { get; set; } = "general";
    public string Status { get; set; } = "active";
    /// <summary>normal / secret / never_say</summary>
    public string Visibility { get; set; } = "normal";
    /// <summary>所属池，群里的事实才能「收进主池」</summary>
    public string Scope { get; set; } = "main";
    public string Evidence { get; set; } = "inference";
    public double Confidence { get; set; }
    public string UpdatedText { get; set; } = "";
    public string ConfirmedText { get; set; } = "";
    public bool Stale { get; set; }
    public string SourceRecordId { get; set; } = "";
}

public sealed class NexusPersonLink
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "concept";
    public string KindLabel { get; set; } = "概念";
    public string Color { get; set; } = "#10b981";
    public int Weight { get; set; }
    public bool Fact { get; set; }
}

public sealed class NexusPersonRecord
{
    public string Id { get; set; } = "";
    public int Level { get; set; }
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string TimeText { get; set; } = "";
}

public sealed class NexusPeopleView
{
    public List<NexusPersonCard> Cards { get; set; } = new();
    public int TotalPeople { get; set; }
    public int QqCount { get; set; }
    public int NicknameCount { get; set; }
    public int GroupCount { get; set; }
    public int SelfCount { get; set; }
    public int LinkedCount { get; set; }
    public int FactPeopleCount { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class SearchTrace
{
    public string Query { get; set; } = "";
    public DateTime At { get; set; }
    public long ElapsedMs { get; set; }
    public List<string> Entities { get; set; } = new();
    public List<SearchStage> Stages { get; set; } = new();
    public List<SearchHit> Hits { get; set; } = new();
    public List<SearchCandidate> Candidates { get; set; } = new();
    public string FinalBlock { get; set; } = "";
    public int EstimatedTokens { get; set; }
    public bool Injected { get; set; }
    public int CandidateCount { get; set; }
    public bool VectorUsed { get; set; }
}

public sealed class SearchStage
{
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public int In { get; set; }
    public int Out { get; set; }
    public double Ms { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class SearchHit
{
    public int Rank { get; set; }
    public string RecordId { get; set; } = "";
    public string Title { get; set; } = "";
    public int Level { get; set; }
    public string LevelText => $"L{Level}";
    public string TimeText { get; set; } = "";
    public string Snippet { get; set; } = "";
    public double Score { get; set; }
    public double Bm25 { get; set; }
    public double EntityScore { get; set; }
    public double GraphScore { get; set; }
    public double VectorScore { get; set; }
    /// <summary>形状/处境/标题/时间/情绪分，用于展示「为什么被想起」</summary>
    public double ShapeScore { get; set; }
    public double SituationScore { get; set; }
    public double TitleScore { get; set; }
    public double TimeScore { get; set; }
    public double MoodScore { get; set; }
    /// <summary>命中的召回通道：字面 / 实体 / 关联 / 标题 / 向量 / 形状 / 处境 / 时间窗 / 情绪</summary>
    public List<string> Reasons { get; set; } = new();
    public bool Archived { get; set; }
    public int Chars { get; set; }
}

public sealed class SearchCandidate
{
    public string RecordId { get; set; } = "";
    public string Title { get; set; } = "";
    public int Level { get; set; }
    public double Score { get; set; }
    public string Source { get; set; } = "";
}
