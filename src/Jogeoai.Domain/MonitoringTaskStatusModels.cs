namespace Jogeoai.Domain;

/// <summary>
/// 回答记录页「任务透视」：当前品牌采集任务所处阶段的计数。实时三项（排队中、执行中、解析中）只随模型与采集范围筛选变化，
/// 区间三项（已完成、采集失败、App 未采集）按所选日期范围统计。不使用分析快照，每次请求都读取当时的状态。
/// </summary>
/// <param name="AsOf">服务端读取状态的时间（UTC）。</param>
/// <param name="Active">实时三项（排队中 + 执行中 + 解析中）之和是否大于 0；前端据此选择轮询间隔。</param>
/// <param name="Live">实时计数，忽略 from / to。</param>
/// <param name="Window">所选区间内的计数。</param>
public sealed record MonitoringTaskStatusView(DateTimeOffset AsOf, bool Active,
    MonitoringTaskStatusLive Live, MonitoringTaskStatusWindow Window);

/// <summary>任务透视的实时计数：只统计状态仍为 queued / running 的采集轮次下未结束的检测，以及当前生效分析版本的待解析工作。</summary>
/// <param name="Queued">排队中：未结束且尚未被执行端领取的检测数（API 检测为 pending；App 与国内网页检测的采集任务为待领取或等待重试）。</param>
/// <param name="Running">执行中：API 检测为 running，或 App 与国内网页检测的采集任务已被领取、正在采集。</param>
/// <param name="Analyzing">解析中：已采集成功、但提及与排名解析或口碑判定任一段尚未完成的检测数，按检测去重。</param>
/// <param name="AnalyzingMentions">提及与排名解析未完成（规则解析工作为 pending 或 processing）的检测数。</param>
/// <param name="AnalyzingReputation">口碑判定未完成（判定工作为 pending、processing 或 retry）的检测数；口碑迁移 038 未部署时为 0。</param>
public sealed record MonitoringTaskStatusLive(long Queued, long Running, long Analyzing,
    long AnalyzingMentions, long AnalyzingReputation);

/// <summary>任务透视的区间计数（所选 from / to 与时区）。</summary>
/// <param name="Completed">已完成：区间内已到达的成功回答数（按采集时间），与回答记录列表的数据来源一致；不受列表的搜索与提及筛选影响。</param>
/// <param name="Failed">采集失败：区间内（按采集时间，没有采集时间时按创建时间）状态为 failed 的检测数。</param>
/// <param name="NotCollected">App 未采集：区间内（同上）到截止时间仍未采集、状态为 cancelled 的检测数。</param>
public sealed record MonitoringTaskStatusWindow(long Completed, long Failed, long NotCollected);
