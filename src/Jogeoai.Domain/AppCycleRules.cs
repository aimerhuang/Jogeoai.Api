using System.Globalization;

namespace Jogeoai.Domain;

/// <summary>
/// App 周期 Run 的纯规则（design 4.2 / 4.3 / 6.4）：截止时点、排队序号和 Run 状态汇总。不访问数据库，同样的输入结果恒定。
/// </summary>
public static class AppCycleRules
{
    /// <summary>1次/周 App 目标一个周期的天数：周期在到期时隙开始，截止时点是 7 天后同一时刻（即下一个到期时隙）。</summary>
    public const int CycleDays = 7;

    /// <summary>App 计划时隙的本地时刻（12:01，与每日监控主计划同时）。</summary>
    public static TimeOnly MorningSlotTime { get; } = CollectionScheduleCalendar.ParseLocalTime(PromptMonitoringIdentity.AppLocalTime);

    /// <summary>App 晚间计划时隙的本地时刻（21:11，只有 2次/天 的目标在这个时隙到期）。</summary>
    public static TimeOnly EveningSlotTime { get; } = CollectionScheduleCalendar.ParseLocalTime(PromptMonitoringIdentity.AppEveningLocalTime);

    /// <summary>App Run 状态：还有待采集或采集中的检测。</summary>
    public const string StatusRunning = "running";

    /// <summary>App Run 状态：全部检测成功。</summary>
    public const string StatusSucceeded = "succeeded";

    /// <summary>App Run 状态：全部检测未采集（cancelled）。</summary>
    public const string StatusCancelled = "cancelled";

    /// <summary>App Run 状态：全部检测失败。</summary>
    public const string StatusFailed = "failed";

    /// <summary>App Run 状态：已全部结束，但不是同一种结果（例如有成功也有未采集）。</summary>
    public const string StatusPartialFailed = "partial_failed";

    /// <summary>
    /// 1次/周 常规时隙的截止时点（UTC）：时隙的当地时刻加 <see cref="CycleDays"/> 天，即下一个到期时隙的时刻。
    /// 等于 <see cref="NextDueUtc"/> 对 1次/周、锚点与时隙同一星期几时的结果；按频率计算截止用 <see cref="SlotDeadlineUtc"/>。
    /// 夏令时的处理与计划时隙相同：落在不存在的当地时刻时顺延到第一个有效分钟；落在重复的当地时刻时取较早的 UTC 时刻。
    /// </summary>
    /// <param name="localSlotKey">时隙键 <c>yyyyMMddTHHmm</c>（<see cref="CollectionScheduleCalendar.LocalSlotKey"/>）；即时时隙键 <c>yyyyMMddTHHmmss</c> 也能解析，但即时时隙按平台用 <see cref="InstantDeadlineUtc"/>。</param>
    /// <param name="zone">计划的时区。</param>
    /// <exception cref="FormatException">时隙键不是 <c>yyyyMMddTHHmm</c> 或 <c>yyyyMMddTHHmmss</c>。</exception>
    public static DateTimeOffset DeadlineUtc(string localSlotKey, TimeZoneInfo zone)
        => ResolveUtc(ParseKey(localSlotKey).AddDays(CycleDays), zone);

    /// <summary>
    /// 时隙的名义时刻（UTC）：时隙键的当地日期与时刻，按 <paramref name="zone"/> 换算；夏令时处理与 <see cref="DeadlineUtc"/> 相同。
    /// 用于判断一个「提问 × 平台」在该时隙是否已被当前周期覆盖（任务截止晚于这个时刻）。
    /// </summary>
    /// <param name="localSlotKey">时隙键 <c>yyyyMMddTHHmm</c>，或即时时隙键 <c>yyyyMMddTHHmmss</c>。</param>
    /// <param name="zone">计划的时区。</param>
    /// <exception cref="FormatException">时隙键不是这两种格式。</exception>
    public static DateTimeOffset NominalUtc(string localSlotKey, TimeZoneInfo zone) => ResolveUtc(ParseKey(localSlotKey), zone);

    /// <summary>当地时刻按 <paramref name="zone"/> 换算成 UTC；夏令时处理与 <see cref="DeadlineUtc"/> 相同。</summary>
    /// <param name="local">计划时区的当地时刻。</param>
    /// <param name="zone">计划的时区。</param>
    public static DateTimeOffset LocalToUtc(DateTime local, TimeZoneInfo zone) => ResolveUtc(local, zone);

    /// <summary>时隙键的当地日期与时刻（<c>yyyyMMddTHHmm</c> 或 <c>yyyyMMddTHHmmss</c>）。</summary>
    /// <param name="localSlotKey">时隙键。</param>
    /// <exception cref="FormatException">时隙键不是这两种格式。</exception>
    public static DateTime SlotLocal(string localSlotKey) => ParseKey(localSlotKey);

    /// <summary>
    /// App 即时时隙的键：当地时刻精确到秒（<c>yyyyMMddTHHmmss</c>），与常规时隙键（<c>yyyyMMddTHHmm</c>）长度不同，不会相撞；
    /// 同一分钟里先后两次变更（例如先启用平台、再新增提问）各得一个键。
    /// </summary>
    /// <param name="local">计划时区的当地时刻。</param>
    public static string InstantSlotKey(DateTime local) => local.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);

    /// <summary>
    /// 是否为 App 即时时隙：键为 <c>yyyyMMddTHHmmss</c>（<see cref="InstantSlotKey"/>），或为时刻部分不是 App 计划固定时刻
    /// （<see cref="PromptMonitoringIdentity.AppLocalTime"/> 12:01 与 <see cref="PromptMonitoringIdentity.AppEveningLocalTime"/> 21:11，
    /// 以及迁移 080 之前的 09:11）的
    /// <c>yyyyMMddTHHmm</c>。即时时隙在新启用 App 目标或新增提问后立即插入，只展开当前周期尚未覆盖的「提问 × 平台」。
    /// 只对 App 渠道计划的时隙有意义；键格式不对时返回 false。
    /// </summary>
    /// <param name="localSlotKey">时隙键。</param>
    public static bool IsInstantSlotKey(string? localSlotKey)
        => localSlotKey is { Length: 15 }
            ? DateTime.TryParseExact(localSlotKey, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            : localSlotKey is { Length: 13 }
              && DateTime.TryParseExact(localSlotKey, "yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
              && !IsRegularSlotSuffix(localSlotKey[9..]);

    /// <summary>
    /// App 常规时隙键的时刻部分（<c>HHmm</c>）：1201 与 2111，另加迁移 080 之前的早间时刻 0911。0911 不再产生，只用于识别历史时隙
    /// （以及迁移时仍待处理的时隙），使它们继续按常规时隙处理，不被当成即时时隙。
    /// </summary>
    public static IReadOnlyList<string> RegularSlotSuffixes { get; } =
        [Suffix(PromptMonitoringIdentity.AppLocalTime), Suffix(PromptMonitoringIdentity.AppEveningLocalTime),
            Suffix(PromptMonitoringIdentity.LegacyAppLocalTime)];

    private static bool IsRegularSlotSuffix(string hhmm) => RegularSlotSuffixes.Contains(hhmm, StringComparer.Ordinal);

    private static string Suffix(string localTime) => localTime.Replace(":", "", StringComparison.Ordinal);

    /// <summary>
    /// 某个频率下，严格晚于 <paramref name="afterLocal"/> 的第一个到期 App 时隙（当地时刻）：沿 12:01（<see cref="MonitoringSlotKind.App"/>）
    /// 与 21:11（<see cref="MonitoringSlotKind.AppEvening"/>）时隙向后找，按 <see cref="MonitoringFrequencyRules.IsDue"/> 判定。
    /// 锚点为空时按锚点 = <paramref name="afterLocal"/> 的日期计算（只出现在历史数据或期间停用的目标上）。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    /// <param name="anchor">目标的周期锚点（frequency_anchor）。</param>
    /// <param name="afterLocal">计划时区的当地时刻。</param>
    public static DateTime NextDueLocal(MonitoringFrequency frequency, DateOnly? anchor, DateTime afterLocal)
    {
        var from = DateOnly.FromDateTime(afterLocal);
        var start = anchor ?? from;
        var last = (start > from ? start : from).AddDays(CycleDays + 1);
        for (var date = from; date <= last; date = date.AddDays(1))
            foreach (var (local, kind) in SlotsOn(date))
                if (local > afterLocal && MonitoringFrequencyRules.IsDue(frequency, start, date, kind)) return local;
        throw new InvalidOperationException($"频率 {frequency} 在 {afterLocal:O} 之后没有到期的 App 时隙。");
    }

    /// <summary>
    /// 某个频率下不晚于 <paramref name="atOrBeforeLocal"/> 的最后一个到期 App 时隙（当地时刻）；锚点为空，或锚点之后还没有到期时隙时返回空。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    /// <param name="anchor">目标的周期锚点。</param>
    /// <param name="atOrBeforeLocal">计划时区的当地时刻。</param>
    public static DateTime? PreviousDueLocal(MonitoringFrequency frequency, DateOnly? anchor, DateTime atOrBeforeLocal)
    {
        if (anchor is not { } start) return null;
        var from = DateOnly.FromDateTime(atOrBeforeLocal);
        for (var date = from; date >= start && date >= from.AddDays(-(CycleDays + 1)); date = date.AddDays(-1))
            foreach (var (local, kind) in Enumerable.Reverse(SlotsOn(date)))
                if (local <= atOrBeforeLocal && MonitoringFrequencyRules.IsDue(frequency, start, date, kind)) return local;
        return null;
    }

    /// <summary>
    /// 一个到期时隙按频率的节奏往前推一个周期的时隙（当地时刻），不看锚点：2次/天 为前一个 12:01 / 21:11，
    /// 其他频率为 1 / 2 / 3 / 7 天前的同一时刻。用于由截止时点反推它所结束的周期从哪里开始。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    /// <param name="dueLocal">到期时隙的当地时刻。</param>
    public static DateTime PreviousPatternLocal(MonitoringFrequency frequency, DateTime dueLocal) => frequency switch
    {
        MonitoringFrequency.TwiceDaily => SlotsOn(DateOnly.FromDateTime(dueLocal)).Concat(SlotsOn(DateOnly.FromDateTime(dueLocal).AddDays(-1)))
            .Select(slot => slot.Local).Where(local => local < dueLocal).Max(),
        MonitoringFrequency.Daily => dueLocal.AddDays(-1),
        MonitoringFrequency.EveryOtherDay => dueLocal.AddDays(-2),
        MonitoringFrequency.EveryThreeDays => dueLocal.AddDays(-3),
        MonitoringFrequency.Weekly => dueLocal.AddDays(-CycleDays),
        _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, null),
    };

    /// <summary>
    /// 覆盖判定的创建时间下限（UTC）：本周期截止上限 <paramref name="deadlineBoundUtc"/> 按频率的节奏往前推两个周期（<see cref="PreviousPatternLocal"/>）。
    /// 属于本周期的任务都不早于它：常规时隙的任务创建于上限前一个周期，即时时隙的截止最多比它的下一个到期时隙再晚一个周期。
    /// 频率变化时，旧周期留下的任务即使截止时点恰好等于本周期上限，也早于这个下限，不再被算作覆盖。
    /// </summary>
    /// <param name="frequency">该平台目标的采集频率。</param>
    /// <param name="deadlineBoundUtc">本时隙给该平台的截止时点（覆盖上限）。</param>
    /// <param name="zone">计划的时区。</param>
    public static DateTimeOffset CoverCreatedFromUtc(MonitoringFrequency frequency, DateTimeOffset deadlineBoundUtc, TimeZoneInfo zone)
    {
        var boundLocal = TimeZoneInfo.ConvertTime(deadlineBoundUtc, zone).DateTime;
        return ResolveUtc(PreviousPatternLocal(frequency, PreviousPatternLocal(frequency, boundLocal)), zone);
    }

    /// <summary>
    /// <see cref="NextDueLocal"/> 换算成 UTC：App 周期的截止时点，即该频率下一个到期的 App 时隙。1次/周 的常规时隙结果与
    /// <see cref="DeadlineUtc"/> 相同（时隙 + 7 天）。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    /// <param name="anchor">目标的周期锚点。</param>
    /// <param name="afterLocal">计划时区的当地时刻（时隙的当地时刻）。</param>
    /// <param name="zone">计划的时区。</param>
    public static DateTimeOffset NextDueUtc(MonitoringFrequency frequency, DateOnly? anchor, DateTime afterLocal, TimeZoneInfo zone)
        => ResolveUtc(NextDueLocal(frequency, anchor, afterLocal), zone);

    /// <summary>
    /// 即时时隙里某个平台的截止时点（UTC）。先取该平台按其频率与锚点、严格晚于即时时刻的下一个到期常规时隙（12:01 / 21:11）：
    /// <list type="bullet">
    /// <item>它与即时时隙在同一个当地日期 → 截止为该常规时隙自己的截止（它之后按频率的下一个到期时隙）：这个当天的常规时隙由即时周期覆盖，
    /// 不再重复采集；</item>
    /// <item>否则 → 截止就是这个常规时隙。</item>
    /// </list>
    /// 除 2次/天 外的频率只有 12:01 到期，结果都是「日期晚于即时时隙日期」的第一个到期时隙（与按日期计算的历史规则逐字节相同；1次/周即
    /// 「晚于时隙日期、不早于锚点、与锚点同一星期几」的最早日期的 12:01）。2次/天：12:01 之前的即时时隙截止为当天 21:11（覆盖当天 12:01，
    /// 21:11 照常采集）；12:01 与 21:11 之间的截止为次日 12:01（覆盖当天 21:11）；21:11 之后的截止为次日 12:01。
    /// 锚点为空时按锚点 = 即时时隙的日期计算（1次/周即时隙日期 + <see cref="CycleDays"/> 天）。
    /// </summary>
    /// <param name="instantLocal">即时时隙的当地时刻（<see cref="SlotLocal"/>）。</param>
    /// <param name="anchor">该平台目标的周期锚点（frequency_anchor）。</param>
    /// <param name="zone">计划的时区。</param>
    /// <param name="frequency">该平台目标的采集频率；省略时为 1次/周。</param>
    public static DateTimeOffset InstantDeadlineUtc(DateTime instantLocal, DateOnly? anchor, TimeZoneInfo zone,
        MonitoringFrequency frequency = MonitoringFrequency.Weekly)
        => ResolveUtc(InstantDeadlineLocal(frequency, anchor, instantLocal), zone);

    /// <summary><see cref="InstantDeadlineUtc"/> 的当地时刻版本：即时时隙所在周期的截止时隙（当地时刻）。</summary>
    /// <param name="frequency">该平台目标的采集频率。</param>
    /// <param name="anchor">该平台目标的周期锚点；为空时按即时时隙的日期。</param>
    /// <param name="instantLocal">即时时隙的当地时刻。</param>
    public static DateTime InstantDeadlineLocal(MonitoringFrequency frequency, DateOnly? anchor, DateTime instantLocal)
    {
        var start = anchor ?? DateOnly.FromDateTime(instantLocal);
        var next = NextDueLocal(frequency, start, instantLocal);
        return next.Date == instantLocal.Date ? NextDueLocal(frequency, start, next) : next;
    }

    /// <summary>
    /// 一个 App 时隙里某个平台的截止时点（UTC）：即时时隙用 <see cref="InstantDeadlineUtc"/>；常规时隙（12:01 / 21:11）为该平台按其频率
    /// 在时隙之后的下一个到期时隙（<see cref="NextDueUtc"/>）。
    /// </summary>
    /// <param name="localSlotKey">时隙键。</param>
    /// <param name="frequency">该平台目标的采集频率。</param>
    /// <param name="anchor">该平台目标的周期锚点。</param>
    /// <param name="zone">计划的时区。</param>
    /// <exception cref="FormatException">时隙键格式不对。</exception>
    public static DateTimeOffset SlotDeadlineUtc(string localSlotKey, MonitoringFrequency frequency, DateOnly? anchor, TimeZoneInfo zone)
        => IsInstantSlotKey(localSlotKey)
            ? InstantDeadlineUtc(ParseKey(localSlotKey), anchor, zone, frequency)
            : NextDueUtc(frequency, anchor, ParseKey(localSlotKey), zone);

    // The App slots of one local date in time order: 12:01 (App plan) and 21:11 (App evening plan).
    private static (DateTime Local, MonitoringSlotKind Kind)[] SlotsOn(DateOnly date)
        => [(date.ToDateTime(MorningSlotTime), MonitoringSlotKind.App), (date.ToDateTime(EveningSlotTime), MonitoringSlotKind.AppEvening)];

    private static DateTime ParseKey(string localSlotKey)
        => DateTime.ParseExact(localSlotKey, ["yyyyMMdd'T'HHmm", "yyyyMMdd'T'HHmmss"], CultureInfo.InvariantCulture, DateTimeStyles.None);

    private static DateTimeOffset ResolveUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>
    /// 排队序号（collector_tasks.fair_rank）：提问在「本 Run × 本平台」里从 1 开始的序号，按提问的创建顺序排。
    /// 领取时先比序号，所以所有品牌的第 1 条提问排在任何品牌的第 2 条之前，提问多的品牌不会挡住别人。
    /// 序号只由输入决定；同一平台内同一提问出现多次时序号相同。
    /// </summary>
    /// <param name="promptsInCreationOrder">本 Run 的提问，按创建时间、再按标识排好序。不在其中的提问排在最后，彼此按标识的字符串序。</param>
    /// <param name="pairs">本 Run 的「提问 × 平台」。</param>
    /// <returns>与 <paramref name="pairs"/> 逐项对应的序号。</returns>
    public static IReadOnlyList<int> FairRanks(IReadOnlyList<Guid> promptsInCreationOrder,
        IReadOnlyList<(Guid PromptId, string Platform)> pairs)
    {
        var position = new Dictionary<Guid, int>();
        for (var i = 0; i < promptsInCreationOrder.Count; i++) position.TryAdd(promptsInCreationOrder[i], i);
        var ranks = new Dictionary<(Guid, string), int>();
        foreach (var platform in pairs.GroupBy(pair => pair.Platform, StringComparer.Ordinal))
        {
            var ordered = platform.Select(pair => pair.PromptId).Distinct()
                .OrderBy(id => position.TryGetValue(id, out var index) ? index : int.MaxValue)
                .ThenBy(id => id.ToString("N"), StringComparer.Ordinal);
            var rank = 0;
            foreach (var prompt in ordered) ranks[(prompt, platform.Key)] = ++rank;
        }
        return pairs.Select(pair => ranks[(pair.PromptId, pair.Platform)]).ToArray();
    }

    /// <summary>
    /// App 周期 Run 的状态汇总（design 4.3）。App Run 不能用现有的两个汇总：未采集的检测是 cancelled，
    /// API 的汇总会让这样的 Run 一直停在 running，国内网页的汇总按任务状态算、不认识截止。
    /// <list type="bullet">
    /// <item>还有 pending 或 running 的检测 → running；</item>
    /// <item>全部 succeeded → succeeded；全部 cancelled → cancelled；全部 failed → failed；</item>
    /// <item>其余（例如有成功也有未采集）→ partial_failed。</item>
    /// </list>
    /// </summary>
    /// <param name="total">检测总数，必须大于 0。</param>
    /// <param name="open">pending 与 running 的检测数。</param>
    /// <param name="succeeded">succeeded 的检测数。</param>
    /// <param name="failed">failed 的检测数。</param>
    /// <param name="cancelled">cancelled（未采集）的检测数。</param>
    /// <exception cref="ArgumentOutOfRangeException">检测总数不大于 0。</exception>
    public static string RunStatus(int total, int open, int succeeded, int failed, int cancelled)
    {
        if (total <= 0) throw new ArgumentOutOfRangeException(nameof(total), total, null);
        if (open > 0) return StatusRunning;
        if (succeeded == total) return StatusSucceeded;
        if (cancelled == total) return StatusCancelled;
        return failed == total ? StatusFailed : StatusPartialFailed;
    }
}

/// <summary>
/// App 任务最近一次“想领取但没领到”的原因（collector_tasks.last_block_reason）中，决定未采集原因码的取值。
/// 取值与领取接口返回空的原因（<see cref="AppLeaseEmptyReason"/> 的字符串）一致；领取到任务时应清空该列。
/// </summary>
public static class AppTaskBlockReasons
{
    /// <summary>余额不足：领取时可用积分不够一次检测。</summary>
    public const string CreditInsufficient = "credit_insufficient";

    /// <summary>绑定已停止（离线、需要登录、需要人工验证、契约或版本问题、被运营停用）。</summary>
    public const string BindingStopped = "binding_stopped";

    /// <summary>平台被运营暂停或熔断。</summary>
    public const string PlatformPaused = "platform_paused";

    /// <summary>平台的 App 入口已停用（判定为不可用）。</summary>
    public const string PlatformUnavailable = "platform_unavailable";

    /// <summary>
    /// 同一任务累计的发题前契约异常达到重试预算（AppChannel:RetryPolicy:TaskContractBudget），任务停到截止（迁移 079 之后、开关开启时才会写入）。
    /// 截止时按「尝试采集但都失败」记为未采集；领取清空阻塞原因的步骤不清空它。
    /// </summary>
    public const string ContractRetryPaused = "contract_retry_paused";
}

/// <summary>周期截止时仍未成功的 App 任务的未采集原因（design 4.3）。纯函数。</summary>
public static class AppNotCollectedRules
{
    /// <summary>
    /// 由任务截止时的状态得出未采集原因码（<see cref="AppNotCollectedCodes"/> 之一），按下列顺序判断：
    /// <list type="number">
    /// <item>失败次数已达 <see cref="AppFailureRules.MaxTaskFailures"/>（多次尝试都失败；这只是原因的判断，不是重试上限）→ <see cref="AppNotCollectedCodes.Failed"/>；</item>
    /// <item>最近一次没领到的原因：余额不足 → <see cref="AppNotCollectedCodes.Credit"/>；绑定已停止 → <see cref="AppNotCollectedCodes.Binding"/>；
    /// 平台暂停或不可用 → <see cref="AppNotCollectedCodes.Platform"/>；契约异常的重试预算用尽 → <see cref="AppNotCollectedCodes.Failed"/>；</item>
    /// <item>有过计入次数的失败 → <see cref="AppNotCollectedCodes.Failed"/>；</item>
    /// <item>最近一次失败码：使绑定停止的（需要登录、需要人工验证、契约与版本问题、设备离线）→ <see cref="AppNotCollectedCodes.Binding"/>；
    /// App 拒绝模拟器 → <see cref="AppNotCollectedCodes.Platform"/>；频率受限 → <see cref="AppNotCollectedCodes.Capacity"/>；
    /// 其他非空的失败码（尝试过但失败）→ <see cref="AppNotCollectedCodes.Failed"/>；</item>
    /// <item>其余（从未因别的原因被挡住，只是没有排到）→ <see cref="AppNotCollectedCodes.Capacity"/>。</item>
    /// </list>
    /// 未知的取值按“没有记录”处理，不会抛出异常。
    /// </summary>
    /// <param name="failureCount">任务计入次数的失败数（collector_tasks.failure_count）。</param>
    /// <param name="lastBlockReason">最近一次没领到的原因（collector_tasks.last_block_reason，<see cref="AppTaskBlockReasons"/>）；可空。</param>
    /// <param name="lastErrorCode">最近一次失败码（collector_tasks.last_error_code，<see cref="AppFailureCode"/> 的字符串）；可空。</param>
    public static string Resolve(int failureCount, string? lastBlockReason, string? lastErrorCode)
    {
        if (failureCount >= AppFailureRules.MaxTaskFailures) return AppNotCollectedCodes.Failed;
        switch (lastBlockReason?.Trim().ToLowerInvariant())
        {
            case AppTaskBlockReasons.CreditInsufficient: return AppNotCollectedCodes.Credit;
            case AppTaskBlockReasons.BindingStopped: return AppNotCollectedCodes.Binding;
            case AppTaskBlockReasons.PlatformPaused or AppTaskBlockReasons.PlatformUnavailable: return AppNotCollectedCodes.Platform;
            case AppTaskBlockReasons.ContractRetryPaused: return AppNotCollectedCodes.Failed;
        }
        if (failureCount > 0) return AppNotCollectedCodes.Failed;
        if (string.IsNullOrWhiteSpace(lastErrorCode)) return AppNotCollectedCodes.Capacity;
        if (!AppContractNames.TryParse<AppFailureCode>(lastErrorCode, out var failure)) return AppNotCollectedCodes.Failed;
        return failure switch
        {
            AppFailureCode.EmulatorRejected => AppNotCollectedCodes.Platform,
            AppFailureCode.RateLimited => AppNotCollectedCodes.Capacity,
            _ => AppFailureRules.BindingStopReason(failure) is not null ? AppNotCollectedCodes.Binding : AppNotCollectedCodes.Failed,
        };
    }

    /// <summary>未采集原因码对应的简短说明（visibility_checks.error_message）；未知的原因码返回通用说明。</summary>
    /// <param name="code">未采集原因码。</param>
    public static string Message(string code) => code switch
    {
        AppNotCollectedCodes.Capacity => "未采集：本周期内 App 采集容量不足，没有排到。",
        AppNotCollectedCodes.Credit => "未采集：本周期内可用积分不足。",
        AppNotCollectedCodes.Binding => "未采集：本周期内该平台的 App 账号不可用（离线或需要人工处理）。",
        AppNotCollectedCodes.Platform => "未采集：本周期内该平台的 App 采集被暂停或不可用。",
        AppNotCollectedCodes.Failed => "未采集：本周期内尝试采集但都失败。",
        _ => "未采集：本周期内没有完成 App 采集。",
    };
}
