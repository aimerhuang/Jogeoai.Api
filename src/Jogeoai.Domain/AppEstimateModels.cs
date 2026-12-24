namespace Jogeoai.Domain;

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
