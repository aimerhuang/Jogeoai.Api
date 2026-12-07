namespace Jogeoai.Domain;

/// <summary>一条未结束检测在任务透视里的实时阶段。</summary>
public enum CollectionTaskPhase
{
    /// <summary>不计入实时采集（检测已结束：succeeded、failed、cancelled 或不认识的状态）。</summary>
    None,

    /// <summary>排队中：尚未被执行端领取。</summary>
    Queued,

    /// <summary>执行中：API 正在请求，或 App / 国内网页采集任务已被领取、正在采集。</summary>
    Running,
}

/// <summary>按（检测状态、采集方式、采集任务状态）分组的未结束检测数，是实时采集计数的输入。</summary>
/// <param name="CheckStatus">visibility_checks.status。</param>
/// <param name="CaptureMode">visibility_checks.capture_mode（api、scraped、app）；历史数据可能为空。</param>
/// <param name="CollectorTaskStatus">collector_tasks.status；API 检测没有采集任务，为空。</param>
/// <param name="Count">该组检测数。</param>
public sealed record CollectionTaskLiveGroup(string CheckStatus, string? CaptureMode, string? CollectorTaskStatus, long Count);

/// <summary>
/// 任务透视（monitoring/task-status）的纯函数：把一条检测归类为排队中 / 执行中，并把各段计数合成响应。不访问数据库。
/// </summary>
public static class CollectionTaskStatusRules
{
    /// <summary>
    /// 区间失败 / 未采集计数按采集轮次的创建时间定位候选轮次时，向前放宽的时长。检测的采集时间（App 未采集时为判定未采集的时刻）
    /// 可能晚于轮次创建：App 1次/周 的截止最长约八天，另留截止任务的处理延迟，因此取九天。
    /// </summary>
    public static readonly TimeSpan FailureRunLookback = TimeSpan.FromDays(9);

    /// <summary>区间失败 / 未采集计数定位候选轮次时，向后放宽的时长（检测与轮次的创建时间可能有先后）。</summary>
    public static readonly TimeSpan FailureRunLookahead = TimeSpan.FromDays(1);

    /// <summary>
    /// 把一条检测归类为实时阶段：
    /// <list type="bullet">
    /// <item>检测为 running → 执行中（API 检测已提交 Provider，含可重试失败后仍保持 running 的检测）；</item>
    /// <item>检测为 pending 且不是 API 采集、采集任务为 leased 或 collecting → 执行中（App 与国内网页领取后检测仍是 pending）；</item>
    /// <item>检测为 pending 的其余情况（采集任务待领取、等待重试，或没有采集任务的 API 检测）→ 排队中；</item>
    /// <item>其他检测状态 → 不计入。</item>
    /// </list>
    /// API 检测（采集方式 api）不经采集任务执行，即使存在同检测的采集任务状态也只看检测自身状态。
    /// </summary>
    /// <param name="checkStatus">检测状态。</param>
    /// <param name="captureMode">采集方式（api、scraped、app）；可为空。</param>
    /// <param name="collectorTaskStatus">采集任务状态；没有采集任务时为空。</param>
    public static CollectionTaskPhase Classify(string? checkStatus, string? captureMode, string? collectorTaskStatus)
        => checkStatus switch
        {
            "running" => CollectionTaskPhase.Running,
            "pending" when captureMode != "api" && collectorTaskStatus is "leased" or "collecting" => CollectionTaskPhase.Running,
            "pending" => CollectionTaskPhase.Queued,
            _ => CollectionTaskPhase.None
        };

    /// <summary>按 <see cref="Classify"/> 汇总分组计数，返回（排队中, 执行中）。</summary>
    /// <param name="groups">分组计数。</param>
    public static (long Queued, long Running) Tally(IEnumerable<CollectionTaskLiveGroup> groups)
    {
        long queued = 0, running = 0;
        foreach (var group in groups)
        {
            switch (Classify(group.CheckStatus, group.CaptureMode, group.CollectorTaskStatus))
            {
                case CollectionTaskPhase.Queued: queued += group.Count; break;
                case CollectionTaskPhase.Running: running += group.Count; break;
            }
        }
        return (queued, running);
    }

    /// <summary>区间失败 / 未采集计数的候选轮次创建时间范围 [from − 九天, to + 一天)。</summary>
    /// <param name="from">区间起点（含）。</param>
    /// <param name="to">区间终点（不含）。</param>
    public static (DateTimeOffset From, DateTimeOffset To) FailureRunRange(DateTimeOffset from, DateTimeOffset to)
        => (from - FailureRunLookback, to + FailureRunLookahead);

    /// <summary>合成任务透视响应；<c>Active</c> 为实时三项（排队中 + 执行中 + 解析中）之和大于 0。</summary>
    /// <param name="asOf">服务端读取时间。</param>
    /// <param name="queued">排队中。</param>
    /// <param name="running">执行中。</param>
    /// <param name="analyzing">解析中（按检测去重）。</param>
    /// <param name="analyzingMentions">提及与排名解析未完成数。</param>
    /// <param name="analyzingReputation">口碑判定未完成数。</param>
    /// <param name="completed">区间已完成数。</param>
    /// <param name="failed">区间采集失败数。</param>
    /// <param name="notCollected">区间 App 未采集数。</param>
    public static MonitoringTaskStatusView Compose(DateTimeOffset asOf, long queued, long running, long analyzing,
        long analyzingMentions, long analyzingReputation, long completed, long failed, long notCollected)
        => new(asOf, queued + running + analyzing > 0,
            new MonitoringTaskStatusLive(queued, running, analyzing, analyzingMentions, analyzingReputation),
            new MonitoringTaskStatusWindow(completed, failed, notCollected));
}
