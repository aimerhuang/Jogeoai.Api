using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>一个应采「提问 × 目标」在当前周期的采集状态。</summary>
public enum CollectionCoverageStatus
{
    /// <summary>已采：本周期内至少有一条检测成功。</summary>
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    /// <summary>进行中：没有成功的检测，但有排队或进行中的检测（含失败后等待重试的）。</summary>
    [JsonStringEnumMemberName("in_progress")]
    InProgress,

    /// <summary>失败（缺失）：本周期内的检测都已结束且未采到。</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>未生成（缺失）：本周期的采集已经开始，但这个组合没有任何检测。</summary>
    [JsonStringEnumMemberName("not_generated")]
    NotGenerated,

    /// <summary>未到采集时间：本周期的定时采集还没有开始，或已安排、等待后台处理；不算缺失，补采也不会提前采集。</summary>
    [JsonStringEnumMemberName("not_yet_scheduled")]
    NotYetScheduled,
}

/// <summary>品牌每日监控的状态，国内与国外平台合并。</summary>
public enum CollectionCoverageState
{
    /// <summary>监控进行中。</summary>
    [JsonStringEnumMemberName("active")]
    Active,

    /// <summary>监控未开始：品牌还没有每日监控计划。</summary>
    [JsonStringEnumMemberName("not_started")]
    NotStarted,

    /// <summary>监控已暂停。</summary>
    [JsonStringEnumMemberName("paused")]
    Paused,
}

/// <summary>当前周期的采集完成度计数；Expected = 其余五项之和。</summary>
/// <param name="Expected">应采的「提问 × 平台」组合数，按当前配置重算；平台暂不可用时只含本周期已有任务的组合。</param>
/// <param name="Succeeded">已采的组合数。</param>
/// <param name="InProgress">进行中的组合数。</param>
/// <param name="Failed">失败（缺失）的组合数。</param>
/// <param name="NotGenerated">未生成（缺失）的组合数。</param>
/// <param name="NotYetScheduled">未到采集时间的组合数（不算缺失）。</param>
public sealed record CollectionCoverageCounts(int Expected, int Succeeded, int InProgress, int Failed, int NotGenerated, int NotYetScheduled);

/// <summary>一个平台缺失清单中的一条提问；每条提问只出现一次。</summary>
/// <param name="PromptId">提问标识。</param>
/// <param name="Status">缺失类型：failed（本周期的采集都已结束且未采到）或 not_generated（本周期没有采集任务）。</param>
/// <param name="ReasonCode">原因码：NOT_COLLECTED_CITATIONS（未获取到足够的引用来源）、NOT_COLLECTED_CREDIT（积分不足）、NOT_COLLECTED_CAPACITY、
/// NOT_COLLECTED_BINDING、NOT_COLLECTED_PLATFORM、NOT_COLLECTED_FAILED 或 PLATFORM_UNAVAILABLE；没有可说明的原因时为空。</param>
public sealed record CollectionCoverageMissingPrompt(Guid PromptId, CollectionCoverageStatus Status, string? ReasonCode);

/// <summary>一个平台当前周期的采集完成度：任一次采集成功即算已采。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">平台当前是否可用；为 false 时不再新采，只统计本周期已有的任务。</param>
/// <param name="CycleStartsAt">当前周期开始时间（UTC），长度随平台的采集频率；还没有开始任何周期时为空。</param>
/// <param name="CycleEndsAt">当前周期结束时间（UTC），即该平台下一次到期的每日监控时刻；还没有开始任何周期时为空。</param>
/// <param name="Counts">计数。国外平台只统计今天到期的采集。</param>
/// <param name="ExcludedPrompts">采集范围含该平台、但因提问规则或人工排除不能在国内平台采集的提问，按原因码计数，不计入应采；国外平台为空列表。</param>
/// <param name="Missing">缺失的提问（failed 与 not_generated），不截断，按提问标识排序。</param>
public sealed record CollectionCoveragePlatformView(string PlatformKey, PlatformGroup Group, bool Available,
    DateTimeOffset? CycleStartsAt, DateTimeOffset? CycleEndsAt, CollectionCoverageCounts Counts,
    IReadOnlyList<ExcludedPromptReason> ExcludedPrompts, IReadOnlyList<CollectionCoverageMissingPrompt> Missing);

/// <summary>品牌当前周期的采集完成度复核：每个已启用的平台应采多少、已采多少、缺哪些提问。</summary>
/// <param name="GeneratedAt">计算时刻（UTC）。</param>
/// <param name="State">品牌的监控状态。</param>
/// <param name="LocalDate">品牌本地日期。</param>
/// <param name="TimeZone">计算所用的 IANA 时区（监控计划的时区；还没有计划时为品牌时区）。</param>
/// <param name="EstimatedBackfillCredits">补采全部缺失组合的预计积分，不含暂不可用的平台；查看者角色为空。</param>
/// <param name="Platforms">已启用的平台，按目录顺序。</param>
public sealed record CollectionCoverageView(DateTimeOffset GeneratedAt, CollectionCoverageState State, DateOnly LocalDate, string TimeZone,
    decimal? EstimatedBackfillCredits, IReadOnlyList<CollectionCoveragePlatformView> Platforms);

/// <summary>采集完成度复核与补采使用的原因码。</summary>
public static class CollectionCoverageCodes
{
    /// <summary>品牌还没有开启每日监控；补采不会自动开启监控。</summary>
    public const string MonitoringNotStarted = "MONITORING_NOT_STARTED";

    /// <summary>没有可补的组合：没有缺失，或今天的定时采集还没开始。</summary>
    public const string NothingToBackfill = "NOTHING_TO_BACKFILL";

    /// <summary>定时采集进行中：监控计划有已生成但还没处理的时隙，稍后再试。</summary>
    public const string ScheduledSlotPending = "SCHEDULED_SLOT_PENDING";
}
