using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Nexus.Memory;

public enum ContextPurifyMode
{
    [Description("段级替换")]
    Segment,
    [Description("整条替换")]
    WholeMessage
}

public class ContextPurifyRule
{
    [DisplayName("原片段")]
    [Description("要匹配的固定文本。段级：消息包含即命中；整条：整条消息完全相等才命中。严格匹配，不做模糊。")]
    public string Original { get; set; } = "";

    [DisplayName("替换为")]
    [Description("命中后替换成这段。留空：段级删掉命中段；整条删掉整条消息。")]
    public string Replacement { get; set; } = "";

    [DisplayName("处理模式")]
    [Description("段级：只替换命中片段，保留消息其它内容；整条：整条消息等于原片段才处理。")]
    public ContextPurifyMode Mode { get; set; } = ContextPurifyMode.Segment;

    [DisplayName("保留最近几条")]
    [Description("命中的消息里保留最近 N 条不动，只处理更早的。默认 1。")]
    public int KeepRecent { get; set; } = 1;
}

/// <summary>
/// 记忆中枢配置。所有默认值都按「质量优先、token 克制」调过：
/// 压缩只在攒够一批后调用一次模型；检索、折叠、事实抽取、图谱全部本地完成，不烧 token。
/// </summary>
public class MemoryNexusConfig
{
    // ─────────────────────────────────────────────────────────────
    // 总开关
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用记忆中枢")]
    [Description("关闭后只保留已有记忆的读取与手动工具，不再自动归档、压缩、检索注入。")]
    public bool Enable { get; set; } = true;

    [DisplayName("接管聊天历史持久化")]
    [Description("把当前对话历史保存到 MemoryNexus/history.json，重启后自动恢复。若仍启用官方「持久记忆」，请关闭本项，避免两边同时写历史。")]
    public bool PersistHistory { get; set; } = true;

    [DisplayName("自动归档 L0 原文")]
    [Description("每条消息都追加到 MemoryNexus/archive 的 JSONL 原文档案，永不丢失，也永不注入上下文。")]
    public bool ArchiveTurns { get; set; } = true;

    [DisplayName("自然语言注入")]
    [Description("常驻提示词已统一为第一人称自然注入，保留此开关只为兼容旧配置。自动回忆、近忆、主动浮现不再出现模块标题、分数和条数统计；"
        + "显式检索工具的结果仍保留 ID，方便 memory_open 回看原文。")]
    public bool NaturalInjection { get; set; } = true;

    // ─────────────────────────────────────────────────────────────
    // 压缩（唯一会调用模型的地方）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用自动 L1 萃取")]
    [Description("攒够阈值后，把较早的对话交给模型萃取成一条 L1 摘要，并从上下文中移除原文，显著省 token。")]
    public bool AutoCompress { get; set; } = true;

    [DisplayName("萃取用模型")]
    [Description("关闭则使用完全本地的抽取式摘要（零 token），质量较粗但可用。开启后仍会在模型失败时自动回退本地摘要。")]
    public bool UseLlmCompression { get; set; } = true;

    [DisplayName("萃取模型类名")]
    [Description("用于萃取的语言模型模块类名（简单名或全名）。留空使用角色当前语言模型。")]
    public string CompressModelClassName { get; set; } = "";

    [DisplayName("萃取时启用思考")]
    [Description("默认关闭：记忆整理不需要深度思考，关掉可显著减少 token。")]
    public bool ThinkingCompress { get; set; }

    [DisplayName("L1 触发轮数")]
    [Description("未归档的上下文达到这么多条消息后触发一次萃取。默认 36 条（约 18 轮对话）。")]
    public int L1TriggerTurns { get; set; } = 36;

    [DisplayName("L1 触发字数")]
    [Description("未归档的上下文超过这么多字也触发萃取（与轮数满足其一即可）。默认 12000。")]
    public int L1TriggerChars { get; set; } = 12000;

    [DisplayName("L1 最少轮数")]
    [Description("少于这么多条消息绝不调用模型，避免零碎萃取浪费 token。默认 12。")]
    public int L1MinTurns { get; set; } = 12;

    [DisplayName("压缩证据门控")]
    [Description("开启后按真人发言数 / 内容量 / 工具工作量算证据分，薄对话（嗯、好、收到）不触发自动萃取，省 token。手动萃取不受影响。默认开。")]
    public bool EnableCompressionGuard { get; set; } = true;

    [DisplayName("压缩证据阈值")]
    [Description("证据分低于此值就跳过这次自动萃取，默认 0.8。")]
    public double CompressionGuardScore { get; set; } = 0.8;

    [DisplayName("强制压缩轮数")]
    [Description("待归档消息达到这么多条时，不管证据分都强制压缩一次，避免长会话早期内容一直不落库。默认 60。")]
    public int CompressionForceTurns { get; set; } = 60;

    [DisplayName("萃取冷却秒数")]
    [Description("两次自动萃取之间的最小间隔，防止连续触发。默认 180 秒。")]
    public int CompressionCooldownSeconds { get; set; } = 180;

    [DisplayName("萃取采样概率")]
    [Description("每次达到阈值时实际执行萃取的概率（0~1）。1 = 必取；0.6 = 平均省下四成调用。默认 0.6。")]
    public double CompressionProbability { get; set; } = 0.6;

    [DisplayName("单次萃取字数上限")]
    [Description("要求模型输出的摘要长度上限，默认 360 字。短而密，后续可按需展开原文。")]
    public int L1SummaryChars { get; set; } = 360;

    [DisplayName("单次事实条数上限")]
    [Description("每次萃取在本地淘出的事实条数上限，默认 12。")]
    public int L1FactMax { get; set; } = 12;

    [DisplayName("写入前筛选")]
    [Description("萃取摘要时先按“未来是否仍有用、是否能从环境重新观察到”筛选；只是提示模型取舍，不是关键词开关。默认开。")]
    public bool EnableSalienceGate { get; set; } = true;

    [DisplayName("喂给模型的原文上限（字）")]
    [Description("单次萃取最多送入模型的对话字符数，默认 12000。超出部分只保留首尾。")]
    public int MaxModelInputChars { get; set; } = 12000;

    [DisplayName("上下文保留轮数")]
    [Description("萃取时始终留在上下文里的最近消息条数，默认 40。")]
    public int KeepRecentTurns { get; set; } = 40;

    [DisplayName("萃取后移除原文")]
    [Description("开启：归档后把旧原文从上下文移除（最省 token）。关闭：原文留在上下文，只新增摘要记录。")]
    public bool RemoveArchivedFromHistory { get; set; } = true;

    [DisplayName("插入归档边界提示")]
    [Description("在移除原文的位置留一条极短的归档标记，让模型知道更早的对话已进入长期记忆，避免「断片感」。")]
    public bool InsertBoundaryAnchor { get; set; } = true;

    [DisplayName("每日萃取调用上限")]
    [Description("每天最多调用多少次萃取模型，默认 24。达到上限后改用零 token 本地淘洗。")]
    public int DailyCompressionCallLimit { get; set; } = 24;

    [DisplayName("每日萃取字符预算")]
    [Description("每天最多送进萃取模型的字符数（粗略 token 预算），默认 60000。超过后改用本地淘洗。")]
    public int DailyCompressionCharBudget { get; set; } = 60000;

    // ─────────────────────────────────────────────────────────────
    // 分层折叠（完全本地，零 token）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用本地织卷")]
    [Description("L1 攒多后本地编织成 L2 事件，L2 再编织成 L3 高层，全程不调用模型。")]
    public bool EnableFolding { get; set; } = true;

    [DisplayName("L1→L2 条数")]
    [Description("多少条 L1 织卷成一条 L2，默认 6。0 = 关闭。")]
    public int FoldL1ToL2 { get; set; } = 6;

    [DisplayName("L2→L3 条数")]
    [Description("多少条 L2 织卷成一条 L3，默认 5。0 = 关闭。")]
    public int FoldL2ToL3 { get; set; } = 5;

    [DisplayName("L3→L4 条数")]
    [Description("多少条 L3 织卷成一条 L4 铭刻卡，默认 0（关闭，推荐手动/AI 维护 L4）。")]
    public int FoldL3ToL4 { get; set; }

    [DisplayName("每次织卷条数")]
    [Description("一次织卷合并多少条同级记录，默认 4。越大越省条数但细节损失越多。")]
    public int FoldBatch { get; set; } = 4;

    [DisplayName("织卷后封存源记录")]
    [Description("开启后源记录标记为已织卷，不再出现在近忆里，但仍可被回溯和打开。")]
    public bool ArchiveFoldedSources { get; set; } = true;

    [DisplayName("单条记录字数上限")]
    [Description("L2/L3 织卷记录与手动铭刻的正文上限，默认 2400。")]
    public int RecordMaxChars { get; set; } = 2400;

    // ─────────────────────────────────────────────────────────────
    // 检索与自动回忆
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用自发联想")]
    [Description("用户消息命中潮汐线索或相关度很高时，在消息末尾追加一小段旧事书签（不塞全文）。")]
    public bool AutoRecall { get; set; } = true;

    [DisplayName("回忆写成她自己的记忆")]
    [Description("开：自动回忆/近忆/候选旧事都写成 Assistant 隐藏记忆，不再追加到用户消息，也不会出现「用户 · 观点」这种字段腔。默认开。")]
    public bool RecallAsMemory { get; set; } = true;

    [DisplayName("只由用户消息触发")]
    [Description("只让用户发来的消息触发冷检索；工具输出、系统事件、定时唤醒、心跳等一律不触发，避免 AI 自己想起自己。默认开。")]
    public bool RecallUserMessagesOnly { get; set; } = true;

    [DisplayName("冷召回不看年代")]
    [Description("明确线索（还记得 / 上次 / 那年）触发的回溯不按时间衰减降权，久远旧事也能公平排到前面。默认开。")]
    public bool RecallIgnoreRecency { get; set; } = true;

    [DisplayName("情绪门控回忆")]
    [Description("检测到用户情绪明显（烦躁 / 低落 / 兴奋）时，即使没有「还记得」这类线索，也允许触发一次旧事回溯。默认开。")]
    public bool EnableMoodRecall { get; set; } = true;

    [DisplayName("难过时不翻旧伤")]
    [Description("用户明显低落或烦躁时，如果旧事本身也是负面的，就不注入（先沉默）；温暖旧事仍然可以浮现。默认开。")]
    public bool MoodSilenceOnNegative { get; set; } = true;

    [DisplayName("情绪亲和权重")]
    [Description("检索时给「当时的情绪与现在相近」的记录一点加成，默认 0.06；0 = 关闭。只影响排序，不改数据。")]
    public double MoodAffinityWeight { get; set; } = 0.06;

    [DisplayName("空闲联想")]
    [Description("长时间没说话时，本地抽取旧记忆生成一条「联想」记录（不发事实、不进铭刻、低权重、每日限量）。默认关闭；开启后联想不进近忆，避免把旧事日期搅乱。")]
    public bool EnableRumination { get; set; }

    [DisplayName("空闲阈值（分钟）")]
    [Description("多久没有用户消息后允许产生一次联想，默认 90 分钟。")]
    public int RuminationIdleMinutes { get; set; } = 90;

    [DisplayName("每日联想上限")]
    [Description("每天最多产生几条联想，默认 2。合成想法不写入矿脉，也不会自动升为深层记忆。")]
    public int RuminationDailyLimit { get; set; } = 2;

    [DisplayName("关系基线")]
    [Description("本地维护熟悉度 / 信任 / 最近相处基调，每次互动只小幅变化，跨天与重启继承，不在零点清零。")]
    public bool EnableRelationshipState { get; set; } = true;

    [DisplayName("未完成事项")]
    [Description("从用户消息里本地识别「改天 / 下次 / 还没 / 要不要」这类约定与计划，跨天保留；到期标记待复核，不自动当已完成。")]
    public bool EnableOpenLoops { get; set; } = true;

    [DisplayName("未完成事项复核天数")]
    [Description("超过这么多天没再被提到、或已过约定时间的未完成事项，标为待复核（不会自动标成完成）。默认 14 天。")]
    public int OpenLoopReviewDays { get; set; } = 14;

    // ─────────────────────────────────────────────────────────────
    // 感触日志（有情绪时写一小段，落到独立 txt）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("感触日志")]
    [Description("检测到明显情绪时，让角色用第一人称写一小段日志，追加到 MemoryNexus/journal/年-月.txt。默认开；有每日上限与冷却。")]
    public bool EnableJournal { get; set; } = true;

    [DisplayName("日志借用模型")]
    [Description("开启时走萃取模型通道写日志（更像角色自己写的）；关闭则用本地模板拼一段，零 token。")]
    public bool JournalUseModel { get; set; } = true;

    [DisplayName("日志情绪阈值")]
    [Description("情绪强度（0~1，取情绪值与唤醒度的较大者）达到这个值才记下「有感触」，默认 0.5。")]
    public double JournalMoodThreshold { get; set; } = 0.5;

    [DisplayName("日志每日上限")]
    [Description("每天最多写几条感触日志，默认 2。")]
    public int JournalDailyLimit { get; set; } = 2;

    [DisplayName("日志冷却（分钟）")]
    [Description("两条日志之间至少间隔多久，默认 120 分钟。")]
    public int JournalCooldownMinutes { get; set; } = 120;

    [DisplayName("日志延迟（秒）")]
    [Description("触发后先等几秒再写，避免刚说完就关角色、模型被释放把日志打断；默认 10 秒，0 = 不等待。")]
    public int JournalDelaySeconds { get; set; } = 10;

    [DisplayName("按内容触发日志")]
    [Description("默认开。AI 感触判断关闭时，才用这条本地兜底：话够具体、带自己的感受或近况也记一次。开启 AI 判断后以模型判断为准。")]
    public bool JournalContentTrigger { get; set; } = true;

    [DisplayName("内容触发最少字数")]
    [Description("默认 18。太短的「嗯/在吗」不会触发。")]
    public int JournalContentMinChars { get; set; } = 18;

    [DisplayName("AI 判断感触")]
    [Description("默认开。对话安静一会儿后，让模型回看最近几条，自己判断有没有值得写进私人日志的感触（喜悦/幸福/兴奋/安心/失落/失望/委屈/烦/累等），而不是只靠本地情绪词典。")]
    public bool JournalAiJudge { get; set; } = true;

    [DisplayName("AI 判断空闲分钟")]
    [Description("默认 6。对话安静这么久后才判断一次，避免每句话都调模型；有新消息才重新判断。")]
    public int JournalAiJudgeIdleMinutes { get; set; } = 6;

    [DisplayName("AI 判断读几条")]
    [Description("默认 8。判断时最多回看最近几条消息。")]
    public int JournalAiJudgeMaxTurns { get; set; } = 8;

    [DisplayName("AI 判断 · 至少几条新消息")]
    [Description("默认 6。就算对话一直没安静到 6 分钟，只要累计了这么多条新用户消息，也会判断一次；0 = 只按安静时间。")]
    public int JournalAiJudgeMinNewMessages { get; set; } = 6;

    [DisplayName("AI 判断 · 最短间隔分钟")]
    [Description("默认 15。两次 AI 判断之间至少隔这么久，避免连续聊天时每几条就调一次模型。")]
    public int JournalAiJudgeMinIntervalMinutes { get; set; } = 15;

    [DisplayName("日志字数")]
    [Description("单条日志的字数上限，默认 240。")]
    public int JournalChars { get; set; } = 240;

    [DisplayName("日常小结")]
    [Description("默认开。到晚上如果当天还没有写过日志，就把今天聊到的日常写成一段平淡小结；每天最多一次，仍受每日上限约束。")]
    public bool EnableJournalDailyNote { get; set; } = true;

    [DisplayName("日常小结时间")]
    [Description("HH:mm，默认 22:00。到这个时间之后，如果今天还没有写过日志，就补一段日常小结。")]
    public string JournalDailyNoteTime { get; set; } = "22:00";

    [DisplayName("日常小结最少消息")]
    [Description("今天至少有多少条你的消息才补日常小结，默认 6；太少就不写，避免把一句「嗯」写成日记。")]
    public int JournalDailyNoteMinMessages { get; set; } = 6;

    [DisplayName("导入生活层夜间回顾")]
    [Description("默认开。每天把生活层『今天大概是这样』那一段写成一条 L1 记忆，让她记得自己昨天做了什么；只进这一条，不把模拟日程写成事实。")]
    public bool ImportLifeReflection { get; set; } = true;

    [DisplayName("生活层回顾字数")]
    [Description("默认 220。导入时截断，避免一条生活记录占太多预算。")]
    public int LifeReflectionChars { get; set; } = 220;

    [DisplayName("夜间巩固")]
    [Description("默认开。把最近的情景记忆合并成一条主题记忆（L3 沉淀），和清醒审计分开；审计核对事实，巩固负责合并。失败不影响正常记忆。")]
    public bool EnableConsolidation { get; set; } = true;

    [DisplayName("巩固间隔（小时）")]
    [Description("默认 24。两次夜间巩固之间至少隔这么久。")]
    public int ConsolidationIntervalHours { get; set; } = 24;

    [DisplayName("巩固窗口（小时）")]
    [Description("默认 36。只合并最近这段时间内的情景记忆。")]
    public int ConsolidationWindowHours { get; set; } = 36;

    [DisplayName("巩固最少几条")]
    [Description("默认 4。少于这个条数就不硬合并。")]
    public int ConsolidationMinRecords { get; set; } = 4;

    [DisplayName("巩固最多读几条")]
    [Description("默认 12。一次巩固最多读入的情景记忆条数。")]
    public int ConsolidationMaxRecords { get; set; } = 12;

    [DisplayName("巩固摘要字数")]
    [Description("默认 500。合并出来的主题记忆字数上限。")]
    public int ConsolidationChars { get; set; } = 500;

    // ─────────────────────────────────────────────────────────────
    // 外部笔记（社区阅读感受等；B站/视频学习笔记已改由 Nexus.Knowledge 知识库接收）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("接收外部笔记")]
    [Description("识别聊天里由别的插件写入的社区阅读感受等笔记，整理成一条 L3 记忆：可检索、可进星图，但不进近忆、不参与压缩。感受类会收成 L3 情绪记忆。B站/视频学习笔记请交给「知识库」插件，不要在这里重复接收。默认开。")]
    public bool EnableExternalNotes { get; set; } = true;

    [DisplayName("外部笔记标记")]
    [Description("逗号分隔。消息以「[标记]」「【标记】」或标记本身开头时，当作外部笔记收进记忆。带「感受/感慨/心情」的标记会记成情绪记忆。默认只保留社区阅读类；学习笔记已归知识库。")]
    public string ExternalNoteMarkers { get; set; } = "我的社区阅读笔记,我的阅读感受";

    [DisplayName("提及热度")]
    [Description("只统计用户主动提及（助手复述 / 检索 / 重试不算），用于折叠保护与近忆排序。默认开。")]
    public bool EnableMentionHeat { get; set; } = true;

    [DisplayName("人物提及账本")]
    [Description("从 L0 发言里统计「被提到的名字」：明确 @ / QQ 标签 / 已知人名才算准；启发式候选只进待确认，不混进主统计。默认开。")]
    public bool EnableMentionLedger { get; set; } = true;

    [DisplayName("疑似人名上限")]
    [Description("每个池最多保留多少条待确认的疑似人名，默认 60。确认后才开始精确计数。")]
    public int MentionCandidateLimit { get; set; } = 60;

    [DisplayName("折叠保护提及数")]
    [Description("用户提及达到这个次数的记录不参与自动折叠，默认 2 次。置顶 / 心核本来就永久保护。")]
    public int FoldProtectMentionCount { get; set; } = 2;

    [DisplayName("候选旧事")]
    [Description("两条旧事分数很接近时，不硬选一条，而是给两张候选卡并请你补线索。默认开。")]
    public bool EnableRecallCandidates { get; set; } = true;

    [DisplayName("候选分差阈值（%）")]
    [Description("前两名分数差小于这个百分比就视为「拿不准」，默认 4%（也就是 0.04）。填整数，建议 1~20。")]
    public int CandidateScoreGapPercent { get; set; } = 4;

    [DisplayName("RRF 排名共识")]
    [Description("把 BM25 / 实体 / 图谱 / 向量各自的排名用 RRF 融合，给多路都认可的记录一点加成。默认开，权重很小，不会打乱原有排序。")]
    public bool UseRrfFusion { get; set; } = true;

    [DisplayName("RRF 加成权重")]
    [Description("RRF 共识在最终分数里的占比，默认 0.10；0 = 关闭。")]
    public double RrfBoostWeight { get; set; } = 0.10;

    [DisplayName("近忆冷却")]
    [Description("只把长期不再提的记录标为冷存：不进近忆/提示词，但原文和线索检索不变。默认开。")]
    public bool EnableStageCooling { get; set; } = true;

    [DisplayName("零提及冷存天数")]
    [Description("没有任何用户提及、且超过这么多天，标为冷存，默认 7 天。")]
    public int StageHeatDays { get; set; } = 7;

    [DisplayName("无提及冷存天数")]
    [Description("无论热度，超过这么多天没被提及就标为冷存，默认 14 天。")]
    public int StageColdDays { get; set; } = 14;

    [DisplayName("只在潮汐线索浮现")]
    [Description("开启：只有「还记得/上次/之前/曾经…」等线索或强实体命中才注入，避免每句都回溯。关闭：任意消息达到相关度就浮现。")]
    public bool RecallOnlyOnCue { get; set; } = true;

    [DisplayName("潮汐线索词")]
    [Description("逗号分隔。命中这些词时认为用户在问过去，触发回溯。")]
    public string RecallCues { get; set; } =
        "记得,还记得,上次,之前,以前,曾经,那天,当时,后来,说过,答应,忘了,回忆,往事,那时候,上次说,你记不记得";

    [DisplayName("书签条数")]
    [Description("每次浮现最多列几条记忆书签，默认 4。")]
    public int RecallTopK { get; set; } = 4;

    [DisplayName("书签最低共鸣")]
    [Description("合流相关度低于此值就不浮现，默认 0.18。越高越保守。")]
    public double RecallMinScore { get; set; } = 0.18;

    [DisplayName("书签预算（字）")]
    [Description("单次浮现书签的字符上限，默认 480。超出按共鸣截断。")]
    public int RecallBudgetChars { get; set; } = 480;

    [DisplayName("联想冷却秒数")]
    [Description("两次自发联想之间的最小间隔，默认 20 秒。")]
    public int RecallCooldownSeconds { get; set; } = 20;

    [DisplayName("联想水位（字）")]
    [Description("没有明确潮汐线索时，累积这么多有效字符才允许自发联想；有线索时立即触发。默认 12。")]
    public int RecallWaterChars { get; set; } = 12;

    [DisplayName("回忆不应期")]
    [Description("同一条旧事刚被自动注入过，就在接下来一段时间里降权，避免连续几轮反复提同一件事。默认开。")]
    public bool EnableRecallFatigue { get; set; } = true;

    [DisplayName("不应期小时")]
    [Description("默认 6 小时。窗口内再次被检索到会降权，不是完全屏蔽；显式搜索不受影响。")]
    public int RecallFatigueHours { get; set; } = 6;

    [DisplayName("不应期降权")]
    [Description("0~0.5，默认 0.22。越大越少重复；太高会让刚提过的事完全想不起来。")]
    public double RecallFatiguePenalty { get; set; } = 0.22;

    [DisplayName("最短线索字数")]
    [Description("用户消息有效字符少于此值不回溯，默认 3。")]
    public int RecallMinQueryChars { get; set; } = 3;

    [DisplayName("跳过新鲜记忆天数")]
    [Description("自发联想时跳过最近这么多天的记录（刚聊过的事不值得再提示），默认 1。0 = 不跳过。")]
    public int RecallSkipRecentDays { get; set; } = 1;

    [DisplayName("浮现尾巴提示")]
    [Description("书签末尾追加的一行提示，提醒模型用工具看详情、不要编造。")]
    public string RecallTailHint { get; set; } =
        "需要细节就调 <memory_open id=\"...\"/>；查不到就直说没查到，不要编。";

    // ─────────────────────────────────────────────────────────────
    // 浮现频道（主动想起）与弱世界模型
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用浮现频道")]
    [Description("不依赖用户线索，按条数 / 时间主动浮现一条旧事。有线索回溯时让位，每轮最多一次。默认关闭；频率、预算、挑选方式都可调。")]
    public bool EnableSurfaceChannel { get; set; }

    [DisplayName("浮现写成自传体记忆")]
    [Description("开：自发浮现写成她自己的第一人称过去时记忆（Assistant 隐藏历史），不再拼进用户消息；关：沿用旧版注入块。默认开。")]
    public bool SurfaceAsMemory { get; set; } = true;

    [DisplayName("浮现间隔（条）")]
    [Description("累计这么多条用户消息后允许一次浮现，默认 12。0 = 关闭条数触发。")]
    public int SurfaceEveryMessages { get; set; } = 12;

    [DisplayName("浮现间隔（分钟）")]
    [Description("距上次浮现超过这么多分钟也允许一次，默认 30。0 = 关闭时间触发。与条数触发取先到者。")]
    public int SurfaceEveryMinutes { get; set; } = 30;

    [DisplayName("浮现冷却（分钟）")]
    [Description("两次主动浮现之间至少间隔多久，默认 45。")]
    public int SurfaceCooldownMinutes { get; set; } = 45;

    [DisplayName("醒目/到期冷却（分钟）")]
    [Description("纪念日、到期约定、预感应验这类「有明确理由」的浮现之间也留一点间隔，默认 30；0 = 不额外冷却。")]
    public int TimedSurfaceCooldownMinutes { get; set; } = 30;

    [DisplayName("每日浮现上限")]
    [Description("每天最多主动浮现几次，默认 3。")]
    public int SurfaceDailyLimit { get; set; } = 3;

    [DisplayName("单次浮现条数")]
    [Description("一次浮现几条旧事，默认 1；多给容易抢话头。")]
    public int SurfaceTopK { get; set; } = 1;

    [DisplayName("浮现预算（字）")]
    [Description("主动浮现的字符上限，默认 180。")]
    public int SurfaceBudgetChars { get; set; } = 180;

    [DisplayName("浮现最低相关度")]
    [Description("与当前线索低于此值就不浮现，默认 0.15。")]
    public double SurfaceMinScore { get; set; } = 0.15;

    [DisplayName("浮现触发概率")]
    [Description("满足间隔后按此概率真正浮现，默认 0.7；1 = 必定，0 = 关闭。")]
    public double SurfaceChance { get; set; } = 0.7;

    [DisplayName("浮现挑选方式")]
    [Description("related = 顺着当前线索；forgotten = 最久没被想起；important = 层级与采用最多；random = 随机；recent = 最近。默认 related。")]
    public string SurfaceMode { get; set; } = "related";

    [DisplayName("允许群聊浮现")]
    [Description("默认关：群聊里不主动翻主池旧事。开启后只在当前群池内浮现；想在群里用主池旧事，需要再开启下一项。")]
    public bool SurfaceAllowGroup { get; set; }

    [DisplayName("群聊可用主池旧事")]
    [Description("默认关。开启后，群聊里的主动浮现可以把主池旧事带进群；只建议私人群使用，公开群慎开。需要同时开启「允许群聊浮现」。")]
    public bool SurfaceMainPoolInGroup { get; set; }

    [DisplayName("浮现跳过新鲜天数")]
    [Description("刚聊过的记忆不主动浮现，默认 2 天。0 = 不跳过。")]
    public int SurfaceSkipRecentDays { get; set; } = 2;

    [DisplayName("浮现去重（小时）")]
    [Description("同一条记忆在这么多小时内不重复浮现，默认 24。")]
    public int SurfaceDedupeHours { get; set; } = 24;

    [DisplayName("安静时段开始")]
    [Description("这个时间之后不主动浮现，默认 23:00；留空 = 不启用安静时段。支持 23:00 或 23。")]
    public string SurfaceQuietStart { get; set; } = "23:00";

    [DisplayName("安静时段结束")]
    [Description("这个时间之后恢复主动浮现，默认 08:00。")]
    public string SurfaceQuietEnd { get; set; } = "08:00";

    [DisplayName("浮现前缀")]
    [Description("浮现记忆的开头；{{threads}} 会替换成当前世界线索。留空用默认（没有线索时用「刚才停下手里的活，忽然想起」）。")]
    public string SurfacePrefix { get; set; } = "";

    [DisplayName("浮现尾巴提示")]
    [Description("浮现块末尾给模型的提示；留空用默认。")]
    public string SurfaceTailHint { get; set; } = "（不是用户刚问的事；想接就自然提一句，不想接就略过。）";

    [DisplayName("弱世界模型")]
    [Description("本地维护最近对话里的活跃人物 / 地点 / 话题（不调模型、不读屏幕），只用于挑选与当前情境相关的旧事。默认开。")]
    public bool EnableWeakWorld { get; set; } = true;

    [DisplayName("弱世界窗口（条）")]
    [Description("看最近多少条消息更新世界线索，默认 12。")]
    public int WeakWorldWindowMessages { get; set; } = 12;

    [DisplayName("弱世界线索上限")]
    [Description("最多保留几条活跃线索，默认 6。")]
    public int WeakWorldMaxThreads { get; set; } = 6;

    [DisplayName("弱世界人物权重")]
    [Description("人物线索在浮现挑选时的加成，默认 0.25；0 = 不加成。")]
    public double WeakWorldPersonWeight { get; set; } = 0.25;

    [DisplayName("弱世界地点权重")]
    [Description("地点线索在浮现挑选时的加成，默认 0.20；0 = 不加成。")]
    public double WeakWorldPlaceWeight { get; set; } = 0.2;

    [DisplayName("纪念日召回")]
    [Description("记录里写了今天的月日（生日 / 纪念 / 约定等），当天主动想起一次。默认开；只认带纪念线索词的日期，避免把时间戳当纪念日。")]
    public bool EnableAnniversaryRecall { get; set; } = true;

    [DisplayName("纪念日线索词")]
    [Description("逗号分隔。记录里要命中这些词之一，里面的日期才算纪念日。")]
    public string AnniversaryCues { get; set; } =
        "生日,纪念,周年,约定,约好,认识,第一次,那天,每年,结婚,忌日,祭日,节日,跨年,开始,离开";

    [DisplayName("纪念日前缀")]
    [Description("纪念日浮现的开头；{{date}} 会替换成「10月31日」。留空用默认。")]
    public string AnniversaryPrefix { get; set; } = "今天刚好是 {{date}}，翻到一件和这天有关的旧事：";

    [DisplayName("未完成事项到期召回")]
    [Description("之前记下的「明天 / 周末 / 下周」等约定到点后，主动提一次，每个事项每天最多一次。默认开。")]
    public bool EnableOpenLoopDueRecall { get; set; } = true;

    [DisplayName("轻预感")]
    [Description("约定了还没到期的事，在临近时提前提一句；配合弱世界线索，不调模型、零 token。默认开。")]
    public bool EnableLightPrescience { get; set; } = true;

    [DisplayName("预感视野（天）")]
    [Description("提前多少天提示还没落地的约定，默认 3 天。")]
    public int PrescienceHorizonDays { get; set; } = 3;

    [DisplayName("到期 / 预感尾巴")]
    [Description("到期提醒和轻预感的结尾提示；留空用默认。")]
    public string DueTailHint { get; set; } = "（如果用户没接这个话头，别硬催；自然问一句就好。）";

    [DisplayName("模型预感")]
    [Description("可选：低频调用一次萃取模型，生成 1~2 条「接下来可能聊到」的短预感，带双期限；聊到就应验，过期作废。默认关闭，需要模型通道。")]
    public bool EnableModelPrescience { get; set; }

    [DisplayName("模型预感间隔（条）")]
    [Description("累计这么多条主池用户消息后跑一次预感，默认 30；0 = 关闭条数触发。")]
    public int PrescienceEveryMessages { get; set; } = 30;

    [DisplayName("模型预感间隔（小时）")]
    [Description("距上次预感超过这么多小时也跑一次，默认 4；0 = 关闭时间触发。与条数触发取先到者。")]
    public int PrescienceEveryHours { get; set; } = 4;

    [DisplayName("单次预感上限")]
    [Description("一次最多生成几条预感素材，默认 2。素材不写成事实，也不进人物画像。")]
    public int PrescienceMaxMaterials { get; set; } = 2;

    [DisplayName("预感作废（小时）")]
    [Description("预感素材最多保留多少小时，默认 48。到点还没聊到就标「未应验」，然后作废。")]
    public int PrescienceTtlHours { get; set; } = 48;

    [DisplayName("预感参照消息数")]
    [Description("跑预感时看最近多少条消息，默认 8。")]
    public int PrescienceRecentMessages { get; set; } = 8;


    // ─────────────────────────────────────────────────────────────
    // 频道隔离（桌面/私聊 = 主池，QQ 群聊 = 群池）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用频道隔离")]
    [Description("开启后，群聊消息只进群池，不参与主池的模型萃取、人设与事实；自动回忆也只捞本群。")]
    public bool EnableChannelSeparation { get; set; } = true;

    [DisplayName("群聊书签预算（字）")]
    [Description("群聊里单次自动回忆的字符上限，默认 260，比主池更省。")]
    public int GroupRecallBudgetChars { get; set; } = 260;

    [DisplayName("群聊可铭刻层级")]
    [Description("群聊里允许写入的最高层级，默认 3（沉淀）。L4/L5 只能在主池写。")]
    public int GroupMaxRememberLevel { get; set; } = 3;

    // ─────────────────────────────────────────────────────────────
    // 约定卡（本地抽取，先候选后铭刻）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("抓取约定卡")]
    [Description("从用户消息里本地抽取「不要/必须/记住/答应我」这类规则句，先存为 L2 候选，零 token。")]
    public bool EnableConstraintCapture { get; set; } = true;

    [DisplayName("允许自动升为铭刻")]
    [Description("重复达到次数，或用户明确说「记住/说好了」，才把候选升为 L4 常驻。关闭后只能手动提升。")]
    public bool ConstraintAutoPromote { get; set; } = true;

    [DisplayName("约定升铭刻支持数")]
    [Description("同一条约定被重复提到多少次后自动升为 L4，默认 3。")]
    public int ConstraintPromoteSupport { get; set; } = 3;

    [DisplayName("每条消息最多抓几条")]
    [Description("一条消息里最多抽取几条约定，默认 2，避免长文刷屏。")]
    public int ConstraintMaxPerMessage { get; set; } = 2;

    [DisplayName("约定最短字数")]
    [Description("太短的句子不抓，默认 6 字。")]
    public int ConstraintMinChars { get; set; } = 6;

    [DisplayName("约定最长字数")]
    [Description("超过这个长度的句子截断保存，默认 160 字。")]
    public int ConstraintMaxChars { get; set; } = 160;

    [DisplayName("复盘建议")]
    [Description("本地生成「可升铭刻 / 事实冲突 / 重复记录 / 沉睡记忆」的建议，人工采纳或忽略，不自动改行为。")]
    public bool EnableSuggestions { get; set; } = true;

    [DisplayName("建议出现支持数")]
    [Description("约定候选被提到这么多次才进建议，默认 2 次。")]
    public int SuggestionMinSupport { get; set; } = 2;

    [DisplayName("重复记忆建议")]
    [Description("本地比对近期的 L1/L2 摘要，高度重合时提示「留一条」，只提案不自动删。")]
    public bool EnableDuplicateSuggestions { get; set; } = true;

    [DisplayName("重复判定相似度（%）")]
    [Description("两条摘要相似度达到这个百分比才提示重复，默认 90%。")]
    public int DuplicateSuggestPercent { get; set; } = 90;

    [DisplayName("沉睡记忆建议")]
    [Description("长期没被回忆、也没置顶的 L3+ 记忆，提示归档封存（不删数据）。")]
    public bool EnableDormantSuggestions { get; set; } = true;

    [DisplayName("沉睡判定天数")]
    [Description("超过这么多天零命中才提示沉睡，默认 90 天。")]
    public int SuggestionDormantDays { get; set; } = 90;

    // ─────────────────────────────────────────────────────────────
    // 常驻提示词（每轮都省着用）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("心核常驻")]
    [Description("把 L5 心核记忆（人格锚点、原则、长期约定）常驻在提示词中。")]
    public bool InjectCoreMemory { get; set; } = true;

    [DisplayName("心核预算（字）")]
    [Description("L5 心核记忆常驻字符上限，默认 1200。超出按置顶与权重截断。")]
    public int CoreBudgetChars { get; set; } = 1200;

    [DisplayName("心核索引模式")]
    [Description("开：常驻心核前几条保留全文，其余压成“标题+一句线索+记忆号”的索引，避免后面的心核被静默截断。关：沿用旧的全量截断。默认开。")]
    public bool CoreIndexMode { get; set; } = true;

    [DisplayName("心核全文条数")]
    [Description("索引模式下，前几条心核保留全文，默认 3。关系/人格/约定优先。")]
    public int CoreFullCount { get; set; } = 3;

    [DisplayName("近忆常驻")]
    [Description("只在桌面与 QQ 私聊按轮附带最近几条记忆摘要，维持连续感；QQ 群聊不附（人多轮密，每轮几百 token 攒起来太贵）。默认开。")]
    public bool InjectRecentDigest { get; set; } = true;

    [DisplayName("近忆条数")]
    [Description("桌面/私聊每条附带几条近期记忆，默认 2。")]
    public int RecentDigestCount { get; set; } = 2;

    [DisplayName("近忆每条字数")]
    [Description("每条近期记忆截断到多少字，默认 160。")]
    public int RecentDigestChars { get; set; } = 160;

    [DisplayName("近忆重复抑制（分钟）")]
    [Description("同一批近忆在这么多分钟内不重复附加到消息上；近忆内容变了（有新记录或状态变化）才提前再附一次。默认 30，0 = 不去重。")]
    public int RecentDigestRepeatMinutes { get; set; } = 30;

    [DisplayName("提示词刷新间隔（秒）")]
    [Description("内容变化后，最短隔多久重写一次常驻提示词，默认 30。避免频繁扰动上下文缓存。")]
    public int PromptUpdateMinSeconds { get; set; } = 30;

    [DisplayName("记忆目录常驻")]
    [Description("默认开。常驻只放一小段有界目录（重要主题的标题+记忆号），细节仍用 memory_search / memory_open 按需展开；目录在一个会话内保持稳定，避免每轮前缀抖动。")]
    public bool EnableCatalogInjection { get; set; } = true;

    [DisplayName("目录预算（字）")]
    [Description("目录最多占多少字，默认 360。")]
    public int CatalogBudgetChars { get; set; } = 360;

    [DisplayName("目录最多几条")]
    [Description("目录最多列几条主题，默认 6。")]
    public int CatalogTopN { get; set; } = 6;

    [DisplayName("会话交班")]
    [Description("默认开。对话安静一段时间后，把刚才这段收成一页「上次我们停在这里」，下次启动/隔天接上；关闭角色时只做本地兜底，不硬调模型。")]
    public bool EnableSessionHandoff { get; set; } = true;

    [DisplayName("交班空闲分钟")]
    [Description("默认 30。对话安静这么久后，才用高质量模型收敛一次交班摘要；太短会频繁调用，也容易把还没聊完的话题截断。")]
    public int SessionHandoffIdleMinutes { get; set; } = 30;

    [DisplayName("交班字数")]
    [Description("默认 500。交班摘要的字数上限。")]
    public int SessionHandoffChars { get; set; } = 500;

    [DisplayName("交班注入字数")]
    [Description("默认 320。每次常驻提示词里最多展示多少字，避免交班摘要吃太多上下文。")]
    public int SessionHandoffInjectChars { get; set; } = 320;

    [DisplayName("交班最长保留（小时）")]
    [Description("默认 72。超过这么久的交班不再注入，避免拿几天前的话硬接。")]
    public int SessionHandoffMaxAgeHours { get; set; } = 72;

    [DisplayName("交班读几条")]
    [Description("默认 10。生成交班摘要时最多读最近几条消息。")]
    public int SessionHandoffMaxTurns { get; set; } = 10;

    [DisplayName("交班本地 · 他的话几条")]
    [Description("默认 3。AI 交班不可用时，本地兜底保留最近几条用户消息。")]
    public int SessionHandoffLocalUserTurns { get; set; } = 3;

    [DisplayName("交班本地 · 我的话几条")]
    [Description("默认 2。AI 交班不可用时，本地兜底保留最近几条角色回复；有时角色自己的话比用户的话更重要，可以调大。")]
    public int SessionHandoffLocalAssistantTurns { get; set; } = 2;

    [DisplayName("铭刻卡常驻")]
    [Description("把 L4 常驻铭刻卡（原则、雷区、长期约定）常驻进提示词，避免它们在萃取后消失。")]
    public bool InjectPinnedCards { get; set; } = true;

    [DisplayName("铭刻卡条数")]
    [Description("最多常驻几条 L4 铭刻卡，默认 2。")]
    public int PinnedCardCount { get; set; } = 2;

    [DisplayName("铭刻卡每条字数")]
    [Description("每条铭刻卡截断到多少字，默认 150。")]
    public int PinnedCardChars { get; set; } = 150;

    [DisplayName("铭刻卡预算（字）")]
    [Description("所有铭刻卡合计的字符预算，默认 420。")]
    public int PinnedCardBudgetChars { get; set; } = 420;

    [DisplayName("交给外部编排接管")]
    [Description("启用后不再往提示词里写入长期记忆块，改由 Nexus.ContextStudio 之类的编排插件按需渲染，"
        + "避免同一段记忆在上下文里出现两次。默认关闭（自己注入）。")]
    public bool ExternalPromptOrchestration { get; set; }

    // ─────────────────────────────────────────────────────────────
    // 事实池与图谱
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用事实矿脉")]
    [Description("从记忆中本地淘出「主体/属性/值」事实，供回溯、画像和矛盾巡检使用。零 token。")]
    public bool EnableFactPool { get; set; } = true;

    [DisplayName("人物事实需本人佐证")]
    [Description("开：模型萃取的人物事实，只有本人在本批对话里真的发过言、且内容和本人说的对得上才收，避免把 A 的特征写到 B 头上。关：来者不拒（老行为）。默认开。")]
    public bool EnableFactGrounding { get; set; } = true;

    [DisplayName("事实多久没确认算待确认")]
    [Description("活跃事实超过这么多天没被本人/新证据确认，界面标「待确认」，检索时降权；不会自动删除。默认 45 天。")]
    public int FactConfirmStaleDays { get; set; } = 45;

    [DisplayName("启用关系星图")]
    [Description("从记忆记录打捞人物/作品/技术实体并建立共现关系，用于回溯扩展与星图可视化。零 token。")]
    public bool EnableGraph { get; set; } = true;

    [DisplayName("星图扩散跳数")]
    [Description("关系星图最多扩散几跳。0=只用直接命中的实体，1=直接邻居，2=两跳联想（默认）。跳数越多越容易想起间接相关旧事，也越容易带进杂音。")]
    public int GraphMaxHops { get; set; } = 2;

    [DisplayName("星图扩散衰减")]
    [Description("每多一跳，激活度乘这个系数。默认 0.55；越高间接联想越强，越低越只信直接关系。")]
    public double GraphHopDecay { get; set; } = 0.55;

    [DisplayName("星图节点预算")]
    [Description("一次扩散最多处理多少个实体节点，默认 64。防止大星图里联想扩散过宽。")]
    public int GraphNodeBudget { get; set; } = 64;

    [DisplayName("显式回忆允许图联想")]
    [Description("当用户明确说「还记得/上次」或点名实体时，允许纯图关系命中填补剩余名额；普通闲聊不启用。默认开。")]
    public bool EnableGraphAssociativeRecall { get; set; } = true;

    [DisplayName("图联想门槛")]
    [Description("纯图关系命中的最低激活度，默认 0.08。越高越保守，越低越容易联想起间接旧事；只影响显式回忆。")]
    public double GraphAssociativeFloor { get; set; } = 0.08;

    [DisplayName("形状/处境重排")]
    [Description("开：召回时按「此刻情绪与需求（低/高/卡、要人靠近/要结论/要做事）」和「处境」补分，并且没有字面/标题/实体/时间证据时宁可空手，不硬凑记忆。关：退回纯字面分数。默认开。")]
    public bool EnableShapeRecall { get; set; } = true;

    [DisplayName("人物卡显示 QQ 头像")]
    [Description("开：人物画像用 QQ 号向腾讯头像图床取头像（只传号码，不传昵称），方便认人。关：只显示首字头像。默认开。")]
    public bool EnablePeopleAvatars { get; set; } = true;

    [DisplayName("星图最大星体")]
    [Description("内存中保留的最大实体节点数，默认 240。")]
    public int GraphMaxNodes { get; set; } = 240;

    [DisplayName("星图最大连线")]
    [Description("内存中保留的最大关系边数，默认 1600。")]
    public int GraphMaxEdges { get; set; } = 1600;

    [DisplayName("回收沉睡星体")]
    [Description("开启后，从未被回忆、出现很少、没有事实支撑且很久没更新的星体会在重建时回收；常驻/核心星永不删。")]
    public bool GraphPruneEnabled { get; set; } = true;

    [DisplayName("沉睡星体保留天数")]
    [Description("超过这么多天没再出现、也没被回忆过的边角星体才会被回收，默认 60 天。")]
    public int GraphPruneDays { get; set; } = 60;

    [DisplayName("小库即时重建星图")]
    [Description("记录数不超过此值时，新增记忆立刻重建星图；超过则等后台维护重建，避免大库每次写入都全量重算。默认 60。")]
    public int GraphImmediateRecordLimit { get; set; } = 60;

    [DisplayName("记忆衰减基准（天）")]
    [Description("普通记忆的排序衰减基准，默认 45 天。L4 铭刻按 4 倍算，L5 心核与常驻不衰减，L1 约按 0.47 倍算。只影响排序，不删数据。")]
    public int DecayHalfLifeDays { get; set; } = 45;

    [DisplayName("自动矿脉巡检")]
    [Description("定期本地扫描重复/矛盾事实并写入巡检报告（不自动改）。默认开。")]
    public bool AutoFactAudit { get; set; } = true;

    [DisplayName("巡检间隔（分钟）")]
    [Description("两次本地矿脉巡检的间隔，默认 120 分钟。")]
    public int AuditIntervalMinutes { get; set; } = 120;

    [DisplayName("清醒审计")]
    [Description("定期让模型对照原始对话核对长期事实，只写报告；默认每天最多一次、只在有矛盾/低置信/久未确认事实时才调用模型。")]
    public bool EnableDreamAudit { get; set; } = true;

    [DisplayName("清醒审计间隔（分钟）")]
    [Description("两次自动清醒审计的最小间隔，默认 720 分钟（12 小时）。")]
    public int DreamAuditIntervalMinutes { get; set; } = 720;

    [DisplayName("清醒审计每日上限")]
    [Description("每天最多自动跑几次，默认 1；手动按钮不受此限制。")]
    public int DreamAuditDailyLimit { get; set; } = 1;

    [DisplayName("清醒审计每次条数")]
    [Description("每次最多核对几条事实，默认 6。条数越多越花 token。")]
    public int DreamAuditMaxFacts { get; set; } = 6;

    [DisplayName("清醒审计自动改写")]
    [Description("默认关闭：只写报告。开启后，原文明确纠正/否定的事实才会被替换或归档，且保留修订账本、永不删除。")]
    public bool DreamAuditAutoApply { get; set; } = false;

    // ─────────────────────────────────────────────────────────────
    // 可选向量（默认关闭，零 token）
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用语义回声检索")]
    [Description("默认关闭。开启后调用 OpenAI 兼容的 /embeddings 接口，只对新记录发声一次并缓存；失败自动回退本地词频。")]
    public bool EnableVector { get; set; }

    [DisplayName("回声接口地址")]
    [Description("OpenAI 兼容的 embeddings 基础地址，例如 https://api.siliconflow.cn/v1 。留空则视为未接通。")]
    public string EmbeddingEndpoint { get; set; } = "";

    [DisplayName("回声 API Key")]
    [Description("语义回声接口密钥。只保存在本角色配置里，不会写进记忆文件。")]
    public string EmbeddingApiKey { get; set; } = "";

    [DisplayName("回声模型")]
    [Description("例如 BAAI/bge-m3、text-embedding-3-small。留空则视为未接通。")]
    public string EmbeddingModel { get; set; } = "";

    [DisplayName("回声批大小")]
    [Description("一次请求最多让多少条记录发声，默认 32。")]
    public int EmbeddingBatchSize { get; set; } = 32;

    [DisplayName("回声权重")]
    [Description("合流排序时语义相似度占的权重（0~1），默认 0.35。其余权重会自动归一。")]
    public double VectorWeight { get; set; } = 0.35;

    // ─────────────────────────────────────────────────────────────
    // 兼容导入
    // ─────────────────────────────────────────────────────────────

    [DisplayName("导入官方记忆存档")]
    [Description("首次启动时把角色 Memory/L*/ 下的官方存档（含 L100 原则）并入本插件，原文件只读、不改动。")]
    public bool ImportOfficialMemory { get; set; } = true;

    [DisplayName("导入官方聊天历史")]
    [Description("若本插件还没有 history.json，则从官方 Memory/History.json 导入最近若干轮，保证换插件后对话不断档。")]
    public bool ImportOfficialHistory { get; set; } = true;

    [DisplayName("导入历史最大轮数")]
    [Description("从官方 History.json 最多导入多少条消息，默认 40。")]
    public int ImportHistoryMaxTurns { get; set; } = 40;

    [DisplayName("启动时重新扫描导入")]
    [Description("每次启动都扫描官方存档目录，把新增存档并入（按来源文件去重）。默认开。")]
    public bool RescanOfficialOnStart { get; set; } = true;

    // ─────────────────────────────────────────────────────────────
    // 维护与界面
    // ─────────────────────────────────────────────────────────────

    [DisplayName("后台维护间隔（分钟）")]
    [Description("定期织卷、巡检、落盘的间隔，默认 20 分钟。")]
    public int MaintainIntervalMinutes { get; set; } = 20;

    [DisplayName("每日自动备份")]
    [Description("每天首次维护时把 records/facts/graph/state/history 与记录正文复制到 backups/日期/，只读模式不备份。")]
    public bool BackupEnabled { get; set; } = true;

    [DisplayName("备份保留天数")]
    [Description("保留最近几天的每日备份，默认 7 天；更早的自动清理。")]
    public int BackupKeepDays { get; set; } = 7;

    [DisplayName("库体检：多久没新记忆就提醒")]
    [Description("超过这么多天没有新记录/新事实，体检会提醒归档链路可能断了。默认 7 天。")]
    public int HealthStaleDays { get; set; } = 7;

    [DisplayName("库体检：条数骤降阈值")]
    [Description("记录或事实比上次体检少这么多比例（0.3 = 30%）就报异常，默认 0.3。")]
    public double HealthDropPercent { get; set; } = 0.3;

    [DisplayName("上下文 token 警告线")]
    [Description("估算上下文超过此值时在日志与界面提示人工检查，默认 120000。")]
    public int ContextWarningTokens { get; set; } = 120000;

    [DisplayName("界面自动刷新间隔（秒）")]
    [Description("记忆穹顶页面自动刷新快照的间隔，默认 4 秒。0 = 关闭自动刷新。")]
    public int UiRefreshSeconds { get; set; } = 4;

    [DisplayName("星图显示星体上限")]
    [Description("关系星图页最多画多少个星体，默认 50。")]
    public int GraphDisplayNodes { get; set; } = 50;

    [DisplayName("启用潮汐记录")]
    [Description("把存储/萃取/回溯/浮现等事件写入记忆潮汐时间线，默认开。")]
    public bool EnableEventLog { get; set; } = true;

    [DisplayName("隐私体检敏感词")]
    [Description("逗号分隔。隐私体检除了手机号 / 邮箱 / 证件号 / 凭据词，还会扫描这些自定义词（例如别的项目名）。只报告、只打码，不自动删除。")]
    public string PrivacySensitiveWords { get; set; } = "";

    // ─────────────────────────────────────────────────────────────
    // 澄潮去芜：运行中上下文净化
    // ─────────────────────────────────────────────────────────────

    [DisplayName("启用澄潮去芜")]
    [Description("周期性清理运行中对话历史里重复的 User 片段。只动 User，不动 System/Assistant，不碰落盘原文。")]
    public bool EnableContextPurify { get; set; } = true;

    [DisplayName("澄潮去芜间隔（分钟）")]
    [Description("每隔多少分钟扫描一次运行中的临时上下文。默认 10 分钟，避免频繁改历史。")]
    public int PurifyIntervalMinutes { get; set; } = 10;

    [DisplayName("保护最近消息数")]
    [Description("最近这么多条消息一律不动，避免刚说完的话被清掉。默认 4。")]
    public int PurifyKeepRecentMessages { get; set; } = 4;

    [DisplayName("自动识别重复长行")]
    [Description("本地统计 User 消息里重复出现的长行，保留最新一次，清掉更早的副本。零 token、零模型。")]
    public bool PurifyAutoDetect { get; set; } = true;

    [DisplayName("自动识别最短字符")]
    [Description("只处理长度达到此值的重复行，默认 48 字。太短的行容易误伤正常对话。")]
    public int PurifyMinFragmentChars { get; set; } = 48;

    [DisplayName("自动识别最少出现次数")]
    [Description("同一行至少出现这么多次才视为重复，默认 2。")]
    public int PurifyMinOccurrences { get; set; } = 2;

    [DisplayName("自动保留最新条数")]
    [Description("同一段重复内容保留最新几次，默认 1，其余旧副本清掉。")]
    public int PurifyAutoKeepLatest { get; set; } = 1;

    [DisplayName("重复整条留标记")]
    [Description("如果清完只剩空白，保留一条极短标记而不是删掉整条消息，避免对话轮次断裂。默认开。")]
    public bool PurifyEmptyAsMarker { get; set; } = true;

    [DisplayName("单次最多处理消息")]
    [Description("一次澄潮最多改写多少条消息，默认 8。防止一次动太多。")]
    public int PurifyMaxMessagesPerRun { get; set; } = 8;

    [DisplayName("单次最多清掉字符")]
    [Description("一次澄潮最多清掉多少字符，默认 4000。")]
    public int PurifyMaxCharsPerRun { get; set; } = 4000;

    [DisplayName("萃取前先澄潮")]
    [Description("每次 L1 萃取前先做一遍澄潮，避免把重复包装文本一起萃取进摘要。默认开。")]
    public bool PurifyBeforeCompress { get; set; } = true;

    [DisplayName("字面净化规则")]
    [Description("按固定原文本替换/删除 User 片段。可设置段级或整条模式，以及每条规则保留最近几条。")]
    public List<ContextPurifyRule> PurifyRules { get; set; } = new();

    // 供 UI 快速拿到线索词数组
    public string[] GetRecallCues()
    {
        if (string.IsNullOrWhiteSpace(RecallCues))
            return Array.Empty<string>();
        return RecallCues.Split(new[] { ',', '，', ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries);
    }
}
