namespace Jogeoai.Domain;

/// <summary>按原因码汇总的计数。</summary>
/// <param name="ReasonCode">原因码：提问未进入 App 渠道时是 <see cref="AppPromptRules"/> 的原因码（含被运营人员排除的 EXCLUDED_BY_OPERATOR，
/// 以及周期 Run 展开时提问已停用或归档的 PROMPT_UNAVAILABLE）；未采集时是 <see cref="AppNotCollectedCodes"/> 之一。</param>
/// <param name="Count">数量。</param>
public sealed record AppReasonCount(string ReasonCode, int Count);

/// <summary>预估中 API 渠道的部分（每日监控）。</summary>
/// <param name="Targets">已启用的 API 单元格数。</param>
/// <param name="WeeklyChecks">API 渠道每周检测次数（与没有 App、网页端单元格时顶层的 weeklyChecks 相同）。</param>
/// <param name="WeeklyCredits">API 渠道每周积分。</param>
public sealed record ApiChannelEstimate(int Targets, decimal WeeklyChecks, decimal WeeklyCredits);

/// <summary>预估中一个 App 平台的容量（design 6.5）。是估算，不阻止保存。</summary>
/// <param name="Engine">平台代码（App 目标的引擎）。</param>
/// <param name="WeeklyCapacity">该平台的周容量（全部开放团队共用）；平台的 App 入口不可用时为 0。</param>
/// <param name="WeeklyDemand">该平台的周需求：全部开放团队里启用了该平台 App 目标的品牌的“通过检查的启用提问数 × 该目标频率的每周次数”之和
/// （每周次数不是整数时向上取整），本品牌按草稿计算。</param>
/// <param name="ExpectedUncollected">该平台预计排不到的检测数：max(0, 周需求 − 周容量)。</param>
public sealed record AppPlatformEstimate(string Engine, long WeeklyCapacity, long WeeklyDemand, long ExpectedUncollected);

/// <summary>预估中 App 渠道的部分（按各单元格的采集频率，以每周为单位，按次计费）。</summary>
/// <param name="Targets">草稿中已启用的 App 单元格数。</param>
/// <param name="WeeklyChecks">App 渠道每周检测次数：通过检查的提问数 × 单元格频率的每周次数（按配置的全部需求计算，不受平台容量限制）。
/// 容量不足时排不到的部分见 Platforms 的 ExpectedUncollected。</param>
/// <param name="WeeklyCredits">App 渠道每周积分：每个单元格的每周检测次数 × 该单元格的单价（快速回答 10，开启深度思考 15）。App 按实际采到的检测扣费，排不到或未采到的检测释放预占，实际扣费可能低于此值。</param>
/// <param name="ExcludedPrompts">不进入 App 渠道的启用提问（只数平台范围包含至少一个草稿 App 单元格的提问），按原因码汇总，按原因码排序；没有时为空列表。</param>
/// <param name="Platforms">草稿中每个已启用 App 单元格所在平台的容量，按目录顺序排列。</param>
/// <param name="FirstResultAt">预计首次结果时间（UTC）：草稿 App 单元格里预计排得到检测的那些，按各自频率下一个到期的 App 时隙
/// （计划时区的每日监控时刻，默认 12:01，可在后台系统设置修改）中最早的一个；
/// 新启用的 App 目标在保存后立即开始第一个周期（即时时隙），此时为当前时刻。没有预计排得到的检测时为空。</param>
public sealed record AppChannelEstimate(int Targets, decimal WeeklyChecks, decimal WeeklyCredits, IReadOnlyList<AppReasonCount> ExcludedPrompts,
    IReadOnlyList<AppPlatformEstimate> Platforms, DateTimeOffset? FirstResultAt);

/// <summary>预估中一个网页端平台的容量。是估算，不阻止保存。</summary>
/// <param name="Engine">平台代码（网页端目标的引擎，含文心 ernie）。</param>
/// <param name="WeeklyCapacity">该平台网页端的周容量（全部租户共用，只按网页节点的网页账号绑定 channel = web 计算）；平台的网页入口不可用或没有可用的网页账号时为 0。</param>
/// <param name="WeeklyDemand">该平台网页端的周需求：全部租户里启用了该平台网页端目标的品牌的“通过检查的启用提问数 × 该目标频率的每周次数”之和
/// （每周次数不是整数时向上取整），本品牌按草稿计算。</param>
/// <param name="ExpectedUncollected">该平台网页端预计排不到的检测数：max(0, 周需求 − 周容量)。排不到的检测不扣积分。</param>
public sealed record WebPlatformEstimate(string Engine, long WeeklyCapacity, long WeeklyDemand, long ExpectedUncollected);

/// <summary>预估中网页端渠道的部分（国内大模型网页版，由网页节点采集；按各单元格的采集频率，以每周为单位，按次计费；只有快速回答）。</summary>
/// <param name="Targets">草稿中已启用的网页端单元格数；草稿没有网页端单元格时为 0。</param>
/// <param name="WeeklyChecks">网页端每周检测次数：通过检查的提问数 × 单元格频率的每周次数（3天1次按 7/3，合计保留 2 位小数；按配置的全部需求计算，不受平台容量限制）。
/// 网页端提问检查与 App 的静态检查相同（过长、过短等），但运营人员对 App 的人工排除不作用于网页端。容量不足时排不到的部分见 Platforms 的 ExpectedUncollected。</param>
/// <param name="WeeklyCredits">网页端每周积分：WeeklyChecks × 10（网页端只有快速回答，没有深度思考加价）。网页端按实际采到的检测扣费，
/// 排不到或未采到的检测释放预留，实际扣费可能低于此值。</param>
/// <param name="Platforms">草稿中每个已启用网页端单元格所在平台的容量，按目录顺序排列；没有网页端单元格时为空列表。</param>
public sealed record WebChannelEstimate(int Targets, decimal WeeklyChecks, decimal WeeklyCredits, IReadOnlyList<WebPlatformEstimate> Platforms);

/// <summary>
/// 预估的渠道分项。只在草稿含已启用的 App 或网页端单元格时出现，此时 Api、App、Web 三项都返回（草稿没有某个渠道的单元格时，该项各数值为 0、列表为空）；
/// 两种单元格都没有时响应里没有这个字段，与引入 App 渠道之前完全相同。
/// </summary>
/// <param name="Api">API 渠道（每日监控）的部分。</param>
/// <param name="App">App 渠道（按单元格的采集频率）的部分；草稿没有 App 单元格时 Targets 为 0。</param>
/// <param name="Web">网页端渠道（按单元格的采集频率）的部分；草稿没有网页端单元格时 Targets 为 0。</param>
public sealed record MonitoringEstimateChannels(ApiChannelEstimate Api, AppChannelEstimate App, WebChannelEstimate Web);

/// <summary>
/// App 周期的日历（design 3.5 / 4.1 / 4.2）：App 目标从锚点日开始，按采集频率在计划时区的到期时隙（每日监控时刻，
/// 见 <see cref="MonitoringRoundTimes"/>）开始一个周期，截止时点是下一个到期时隙（<see cref="AppCycleRules.NextDueLocal"/>）。
/// 不带频率的方法是 1次/周（每 7 天一个周期）的形式。纯函数，不访问数据库。
/// </summary>
public static class AppCycleCalendar
{
    /// <summary>
    /// 某个本地日期的 App 时隙（主轮）对应的 UTC 时刻。夏令时的处理与 <see cref="AppCycleRules.DeadlineUtc"/> 相同：
    /// 落在不存在的当地时刻时顺延到第一个有效分钟；落在重复的当地时刻时取较早的 UTC 时刻。
    /// </summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="date">本地日期。</param>
    /// <param name="zone">计划时区。</param>
    public static DateTimeOffset SlotUtc(MonitoringRoundTimes times, DateOnly date, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(times);
        ArgumentNullException.ThrowIfNull(zone);
        return AppCycleRules.LocalToUtc(date.ToDateTime(times.Main, DateTimeKind.Unspecified), zone);
    }

    /// <summary>某个周期起始日在当前主轮时刻下的时隙键（<c>yyyyMMddTHHmm</c>，与 schedule_slots.local_slot_key 相同）。</summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="cycleStart">周期起始的本地日期。</param>
    public static string SlotKey(MonitoringRoundTimes times, DateOnly cycleStart)
    {
        ArgumentNullException.ThrowIfNull(times);
        return CollectionScheduleCalendar.LocalSlotKey(cycleStart, times.Main);
    }

    /// <summary>某个周期起始时隙的时隙键（<c>yyyyMMddTHHmm</c>，App 计划）。</summary>
    /// <param name="cycleStart">周期起始时隙的当地时刻。</param>
    public static string SlotKey(DateTime cycleStart)
        => CollectionScheduleCalendar.LocalSlotKey(DateOnly.FromDateTime(cycleStart), TimeOnly.FromDateTime(cycleStart));

    /// <summary>
    /// 1次/周：包含 <paramref name="nowUtc"/> 的周期的起始日期：不晚于现在、不早于锚点、与锚点同一星期几的最近一个时隙。
    /// 锚点为空，或第一个周期还没有开始时返回空。
    /// </summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="anchor">目标的周期锚点（frequency_anchor）。</param>
    /// <param name="nowUtc">现在。</param>
    /// <param name="zone">计划时区。</param>
    public static DateOnly? CurrentCycleStart(MonitoringRoundTimes times, DateOnly? anchor, DateTimeOffset nowUtc, TimeZoneInfo zone)
        => CurrentCycleStart(times, MonitoringFrequency.Weekly, anchor, nowUtc, zone) is { } start ? DateOnly.FromDateTime(start) : null;

    /// <summary>1次/周：下一个（严格晚于现在的）周期的起始日期；锚点在未来时就是锚点。锚点为空时返回空。</summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="anchor">目标的周期锚点。</param>
    /// <param name="nowUtc">现在。</param>
    /// <param name="zone">计划时区。</param>
    public static DateOnly? NextCycleStart(MonitoringRoundTimes times, DateOnly? anchor, DateTimeOffset nowUtc, TimeZoneInfo zone)
        => NextCycleStart(times, MonitoringFrequency.Weekly, anchor, nowUtc, zone) is { } start ? DateOnly.FromDateTime(start) : null;

    /// <summary>
    /// 包含 <paramref name="nowUtc"/> 的周期的起始时隙（当地时刻）：该频率下不晚于现在、不早于锚点的最后一个到期时隙。
    /// 锚点为空，或第一个周期还没有开始时返回空。
    /// </summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="frequency">目标的采集频率。</param>
    /// <param name="anchor">目标的周期锚点。</param>
    /// <param name="nowUtc">现在。</param>
    /// <param name="zone">计划时区。</param>
    public static DateTime? CurrentCycleStart(MonitoringRoundTimes times, MonitoringFrequency frequency, DateOnly? anchor, DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        // A slot whose resolved instant is still ahead (DST) has not started yet; step back past it.
        while (AppCycleRules.PreviousDueLocal(times, frequency, anchor, local) is { } start)
        {
            if (AppCycleRules.LocalToUtc(start, zone) <= nowUtc) return start;
            local = start.AddTicks(-1);
        }
        return null;
    }

    /// <summary>该频率下一个（严格晚于现在的）周期的起始时隙（当地时刻）；锚点为空时返回空。</summary>
    /// <param name="times">当前的监控轮次时刻。</param>
    /// <param name="frequency">目标的采集频率。</param>
    /// <param name="anchor">目标的周期锚点。</param>
    /// <param name="nowUtc">现在。</param>
    /// <param name="zone">计划时区。</param>
    public static DateTime? NextCycleStart(MonitoringRoundTimes times, MonitoringFrequency frequency, DateOnly? anchor, DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (anchor is null) return null;
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime.AddMinutes(-1);
        while (true)
        {
            var next = AppCycleRules.NextDueLocal(times, frequency, anchor, local);
            if (AppCycleRules.LocalToUtc(next, zone) > nowUtc) return next;
            local = next;
        }
    }
}
