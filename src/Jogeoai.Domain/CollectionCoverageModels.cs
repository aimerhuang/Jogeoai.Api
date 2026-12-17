using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>一个应采「提问 × 目标」在当前周期的采集状态。</summary>
public enum CollectionCoverageStatus
{
    /// <summary>已采：本周期内至少有一条检测成功。</summary>
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    /// <summary>进行中：没有成功的检测，但有排队或进行中的检测（App 渠道含普通失败后等待重新领取的检测）。</summary>
    [JsonStringEnumMemberName("in_progress")]
    InProgress,

    /// <summary>失败（缺失）：本周期内的检测都已失败（API 渠道）或已记为未采集（App 渠道）。</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>未生成（缺失）：本周期的采集已经开始，但这个组合没有任何检测。</summary>
    [JsonStringEnumMemberName("not_generated")]
    NotGenerated,

    /// <summary>未到采集时间：本周期的定时采集还没有开始，不算缺失，补采也不会提前采集。</summary>
    [JsonStringEnumMemberName("not_yet_scheduled")]
    NotYetScheduled,
}

/// <summary>API 渠道每日监控的状态。</summary>
public enum CollectionCoverageApiState
{
    /// <summary>监控进行中：每日监控主计划已启用。</summary>
    [JsonStringEnumMemberName("active")]
    Active,

    /// <summary>监控未开始：品牌还没有每日监控主计划。</summary>
    [JsonStringEnumMemberName("not_started")]
    NotStarted,

    /// <summary>监控已暂停：每日监控主计划已停用。</summary>
    [JsonStringEnumMemberName("paused")]
    Paused,
}

/// <summary>当天主时隙（主轮时刻默认 12:01，可在后台系统设置修改）的状态。</summary>
public enum CollectionCoverageSlotStatus
{
    /// <summary>当天的主时隙还没有生成（还没到主轮时刻，或计划在当天主轮时刻之后才建立）。</summary>
    [JsonStringEnumMemberName("not_generated")]
    NotGenerated,

    /// <summary>主时隙已生成，等待后台建立采集运行。</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>主时隙已建立采集运行（不表示检测已完成）。</summary>
    [JsonStringEnumMemberName("completed")]
    Completed,

    /// <summary>主时隙整轮被跳过，原因见 Code。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,
}

/// <summary>一键补采中 API 渠道的处理结果。</summary>
public enum CollectionBackfillApiStatus
{
    /// <summary>已提交：为缺失的组合建立了一轮补采运行（或按同一幂等键返回了已建立的运行）。</summary>
    [JsonStringEnumMemberName("started")]
    Started,

    /// <summary>没有可补的组合：没有缺失，或今天的定时采集还没开始（还没到采集时间的组合不提前采集）。</summary>
    [JsonStringEnumMemberName("nothing_to_backfill")]
    NothingToBackfill,

    /// <summary>未补采：原因见 ReasonCode 与 Message，没有建立运行，也没有预留积分。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,
}

/// <summary>一键补采中 App 渠道的处理结果。</summary>
public enum CollectionBackfillAppStatus
{
    /// <summary>已排队：插入了一个补采时隙，后台会为缺失的组合排入采集任务（或按同一幂等键返回了已插入的时隙）；
    /// 和 / 或把本周期还开着的任务重新下发为立即可领取（见 RequeuedCount；只重新下发时不插入时隙）。</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,

    /// <summary>没有可补的组合。</summary>
    [JsonStringEnumMemberName("nothing_to_backfill")]
    NothingToBackfill,

    /// <summary>未补采：原因见 ReasonCode 与 Message，没有插入时隙。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,
}

/// <summary>当前周期的采集完成度计数；Expected = 其余五项之和。</summary>
/// <param name="Expected">应采的「提问 × 目标」组合数（按当前配置重算，一天按 1 次计）。</param>
/// <param name="Succeeded">已采的组合数。</param>
/// <param name="InProgress">进行中的组合数。</param>
/// <param name="Failed">失败（缺失）的组合数。</param>
/// <param name="NotGenerated">未生成（缺失）的组合数。</param>
/// <param name="NotYetScheduled">未到采集时间的组合数（不算缺失）。</param>
public sealed record CollectionCoverageCounts(int Expected, int Succeeded, int InProgress, int Failed, int NotGenerated, int NotYetScheduled);

/// <summary>API 渠道缺失清单中的一个组合。</summary>
/// <param name="PromptId">提问标识。</param>
/// <param name="TargetKey">采集目标键。</param>
/// <param name="Provider">采集来源（Provider）。</param>
/// <param name="Engine">模型（引擎）标识。</param>
/// <param name="Device">Cloro 采集设备（desktop 或 android）；其他来源为空。</param>
/// <param name="Status">缺失类型：failed（检测都已失败）或 not_generated（没有检测）。</param>
/// <param name="ReasonCode">原因码：failed 时为最后一条检测的错误码（检测没有错误码时为空）；not_generated 时取当天主时隙：
/// 整轮跳过时为其跳过原因码（如 CREDIT_INSUFFICIENT、CLORO_KEY_POOL_EXHAUSTED），已建立运行但带说明码时为说明码（如 PROVIDER_TARGETS_SKIPPED），
/// 时隙还在等待处理时为 SLOT_PENDING，其余为 NOT_IN_SLOT（例如时隙生成之后才把提问加入平台范围）。</param>
public sealed record CollectionCoverageMissingItem(Guid PromptId, string TargetKey, string Provider, string Engine, string? Device,
    CollectionCoverageStatus Status, string? ReasonCode);

/// <summary>当天主时隙的状态与原因码。</summary>
/// <param name="Status">时隙状态。</param>
/// <param name="Code">跳过原因码，或已建立运行时的说明码；没有时为空。</param>
public sealed record CollectionCoverageSlotView(CollectionCoverageSlotStatus Status, string? Code);

/// <summary>API 渠道（Cloro 与国内 API）当天的采集完成度：按主计划时区的品牌本地日计算。</summary>
/// <param name="State">每日监控状态；not_started 时计数全为 0、缺失清单为空。</param>
/// <param name="LocalDate">品牌本地日期（主计划时区；没有主计划时为品牌时区）。</param>
/// <param name="TimeZone">计算所用的 IANA 时区。</param>
/// <param name="Slot">当天主时隙（主轮时刻）。</param>
/// <param name="Counts">计数。只统计首轮、立即采集（含补采）、主计划与（已停用的）凌晨计划的检测；手动运行与自定义计划不计入。</param>
/// <param name="Missing">缺失的组合（failed 与 not_generated），不截断，按提问标识、目标键排序。</param>
/// <param name="EstimatedBackfillCredits">补采全部缺失组合的预计积分（缺失组合数 × 采样数 × 单价）；查看者角色为空。</param>
public sealed record CollectionCoverageApiView(CollectionCoverageApiState State, DateOnly LocalDate, string TimeZone,
    CollectionCoverageSlotView Slot, CollectionCoverageCounts Counts, IReadOnlyList<CollectionCoverageMissingItem> Missing,
    decimal? EstimatedBackfillCredits);

/// <summary>App 渠道缺失清单中的一个组合（平台由所在的平台项给出）。</summary>
/// <param name="PromptId">提问标识。</param>
/// <param name="Status">缺失类型：failed（本周期内已记为未采集）或 not_generated（本周期没有采集任务）。</param>
/// <param name="ReasonCode">原因码：failed 时为未采集原因码（APP_NOT_COLLECTED_*）；not_generated 时为该品牌最近一个 App 时隙的跳过原因码，
/// 没有时为 NOT_IN_CYCLE。</param>
public sealed record CollectionCoverageAppMissingItem(Guid PromptId, CollectionCoverageStatus Status, string? ReasonCode);

/// <summary>App 渠道一个平台当前周期的采集完成度。</summary>
/// <param name="Engine">App 平台标识。</param>
/// <param name="CycleStartsAt">当前周期开始时间（UTC）；平台还没有开始任何周期时为空。</param>
/// <param name="CycleEndsAt">当前周期结束时间（UTC，即该平台按当前采集频率的下一个到期时隙）；平台还没有开始任何周期时为空。</param>
/// <param name="Counts">计数。应采 = 规划会产生的组合（不含被 App 提问规则或运营人员排除的提问，平台入口不可用时为 0）。</param>
/// <param name="ExcludedPrompts">不进入 App 渠道的提问，按原因码计数（不计入应采）。</param>
/// <param name="LastCycleNotCollected">上一周期已记为未采集的检测数，只作参考，不进入缺失清单。</param>
/// <param name="Missing">缺失的组合（failed 与 not_generated），不截断。</param>
public sealed record CollectionCoverageAppPlatformView(string Engine, DateTimeOffset? CycleStartsAt, DateTimeOffset? CycleEndsAt,
    CollectionCoverageCounts Counts, IReadOnlyList<AppReasonCount> ExcludedPrompts, int LastCycleNotCollected,
    IReadOnlyList<CollectionCoverageAppMissingItem> Missing);

/// <summary>App 渠道的采集完成度：每个平台按它当前采集频率的周期分别计算。</summary>
/// <param name="Platforms">已启用的 App 平台，按目录顺序。</param>
/// <param name="EstimatedBackfillCredits">补采全部缺失组合的预计积分（缺失组合数 × 单价；App 在领取时逐条预留）；查看者角色为空。</param>
public sealed record CollectionCoverageAppView(IReadOnlyList<CollectionCoverageAppPlatformView> Platforms, decimal? EstimatedBackfillCredits);

/// <summary>品牌当前周期的采集完成度复核：应采多少、已采多少、缺哪些「提问 × 目标」。API 与 App 两个渠道的口径分开返回。</summary>
/// <param name="GeneratedAt">计算时刻（UTC）。</param>
/// <param name="Api">API 渠道；品牌没有可监控的 API 目标时为空。</param>
/// <param name="App">App 渠道；团队未开放 App 渠道或品牌没有 App 目标时为空。</param>
public sealed record CollectionCoverageView(DateTimeOffset GeneratedAt, CollectionCoverageApiView? Api, CollectionCoverageAppView? App);

/// <summary>一键补采中 API 渠道的结果。</summary>
/// <param name="Status">处理结果。</param>
/// <param name="RunId">补采运行标识；没有建立运行时为空。</param>
/// <param name="CheckCount">补采的检测次数；未建立运行时为本次预计的检测次数，无法计算时为 0。</param>
/// <param name="EstimatedCredits">预计积分（每次检测 10 积分，与每日监控同价）。</param>
/// <param name="ReasonCode">未补采或没有可补组合的原因码：NOTHING_TO_BACKFILL、SCHEDULED_SLOT_PENDING（定时采集进行中）、MONITORING_NOT_STARTED、
/// MONITORING_PAUSED、CREDIT_INSUFFICIENT、TARGET_UNAVAILABLE / CLORO_KEY_POOL_EXHAUSTED（Provider 未配置或 Key 池耗尽）、MONITORING_BUSY、
/// MONITORING_TOO_LARGE 或其他业务错误码；已提交时为空。</param>
/// <param name="Message">面向用户的中文说明。</param>
/// <param name="Replayed">是否按同一幂等键返回了之前建立的运行。</param>
/// <param name="Shortfall">余额不足时的积分缺口；其他情况为空。</param>
public sealed record CollectionBackfillApiResult(CollectionBackfillApiStatus Status, Guid? RunId, int CheckCount, decimal EstimatedCredits,
    string? ReasonCode, string Message, bool Replayed, decimal? Shortfall = null)
{
    /// <summary>正在采集中、本次跳过的「提问 × 目标」组合数：今天已有排队或进行中检测的组合（API 检测有超时，最终成功或失败；失败后再次补采即可补上）。
    /// 重放、或在判断组合之前就未补采时为 0。</summary>
    public int LeasedCount { get; init; }
}

/// <summary>补采时没有排队的 App 平台及原因。</summary>
/// <param name="Engine">App 平台标识。</param>
/// <param name="ReasonCode">原因码：APP_PLATFORM_UNAVAILABLE（平台没有可用入口）。暂停的平台照常排队，不在这里出现，见 PausedPlatforms。</param>
public sealed record CollectionBackfillPlatformSkip(string Engine, string ReasonCode);

/// <summary>一键补采中 App 渠道的结果。</summary>
/// <param name="Status">处理结果。queued 表示有新排队的组合（插入了补采时隙）或有重新下发的任务（只重新下发时不插入时隙，SlotId 为空）。</param>
/// <param name="SlotId">补采时隙标识；没有插入时隙时为空。</param>
/// <param name="PairCount">新排队的「提问 × 平台」组合数（本周期已记为未采集或还没有任务的组合），不含重新下发的任务。</param>
/// <param name="EstimatedCredits">预计积分（组合数 × 单价）；App 在领取时逐条预留，余额用完后剩余组合以 APP_NOT_COLLECTED_CREDIT 结束，不扣费。</param>
/// <param name="DeadlineAt">补采任务的截止时间（本周期结束，UTC）；没有插入时隙时为空。</param>
/// <param name="SkippedPlatforms">没有排队的平台及原因。</param>
/// <param name="ReasonCode">未补采或没有可补组合的原因码：NOTHING_TO_BACKFILL、SCHEDULED_SLOT_PENDING、APP_CHANNEL_NOT_OPEN、MONITORING_NOT_STARTED、
/// MONITORING_PAUSED、CREDIT_INSUFFICIENT、TENANT_FROZEN（只在重放时出现：补采时隙排队之后、后台展开之前团队被冻结，该时隙已被跳过；
/// 团队恢复后换一个幂等键即可重新补采）或其他业务错误码；已排队时为空。</param>
/// <param name="Message">面向用户的中文说明。</param>
/// <param name="Replayed">是否按同一幂等键返回了之前插入的补采时隙。</param>
public sealed record CollectionBackfillAppResult(CollectionBackfillAppStatus Status, Guid? SlotId, int PairCount, decimal EstimatedCredits,
    DateTimeOffset? DeadlineAt, IReadOnlyList<CollectionBackfillPlatformSkip> SkippedPlatforms, string? ReasonCode, string Message, bool Replayed)
{
    /// <summary>重新下发的组合数：本周期还开着的任务（排队未领取、失败后等待重试、被重试预算暂停、租约已过期）被原地重置为立即可领取，
    /// 不新建任务、不新增或释放积分预留，截止时间不变。</summary>
    public int RequeuedCount { get; init; }

    /// <summary>正在采集中、本次跳过的组合数：设备正持有有效租约的任务（不打断、不重发；它失败或租约过期后再次补采即可补上）。</summary>
    public int LeasedCount { get; init; }

    /// <summary>本次排队或重新下发、但平台当前处于暂停（运营暂停或验证熔断）的 App 平台标识：任务照常下发，平台恢复后才会被领取；
    /// 周期结束仍未恢复的按未采集作废，不扣费。</summary>
    public IReadOnlyList<string> PausedPlatforms { get; init; } = [];
}

/// <summary>一键补采的结果：两个渠道分别说明提交了多少、预计积分，以及没有提交的原因。</summary>
/// <param name="Api">API 渠道；品牌没有可监控的 API 目标时为空。</param>
/// <param name="App">App 渠道；团队未开放 App 渠道或品牌没有 App 目标时为空。</param>
public sealed record CollectionBackfillView(CollectionBackfillApiResult? Api, CollectionBackfillAppResult? App);

/// <summary>采集完成度复核与补采使用的原因码。</summary>
public static class CollectionCoverageCodes
{
    /// <summary>品牌还没有开启每日监控（没有主计划或 App 计划）；补采不会自动开启监控。</summary>
    public const string MonitoringNotStarted = "MONITORING_NOT_STARTED";

    /// <summary>没有可补的组合：没有缺失，或今天的定时采集还没开始。</summary>
    public const string NothingToBackfill = "NOTHING_TO_BACKFILL";

    /// <summary>定时采集进行中：主计划或已停用的凌晨计划（App 渠道为 App 计划或已停用的 App 晚间计划）有已生成但还没处理的时隙，稍后再试。</summary>
    public const string ScheduledSlotPending = "SCHEDULED_SLOT_PENDING";

    /// <summary>App 平台已被运营暂停。2026-12-17 起补采不再因平台暂停跳过（照常排队，结果的 PausedPlatforms 给出提示），保留常量只为兼容旧结果。</summary>
    public const string AppPlatformPaused = "APP_PLATFORM_PAUSED";

    /// <summary>未生成的原因：当天主时隙已生成，还在等待后台建立运行。</summary>
    public const string SlotPending = "SLOT_PENDING";

    /// <summary>未生成的原因：当天主时隙已建立运行，但这个组合不在其中（例如时隙生成之后才加入）。</summary>
    public const string NotInSlot = "NOT_IN_SLOT";

    /// <summary>未生成的原因：App 平台当前周期没有为这个组合排入任务，最近一个 App 时隙也没有跳过原因。</summary>
    public const string NotInCycle = "NOT_IN_CYCLE";
}
