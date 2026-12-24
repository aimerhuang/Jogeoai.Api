using System.Globalization;
using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>窗口的起止时间，以及失败与未采集计数定位候选轮次用的放宽区间。</summary>
/// <param name="Window">统计窗口：today、24h、7d。</param>
/// <param name="From">窗口起点（UTC，含）。</param>
/// <param name="To">窗口终点（UTC，不含）。</param>
/// <param name="RunFrom">候选轮次创建时间下限（UTC，含），即 From − 9 天。</param>
/// <param name="RunTo">候选轮次创建时间上限（UTC，不含），即 To + 1 天。</param>
public sealed record AdminMonitoringWindowRange(string Window, DateTimeOffset From, DateTimeOffset To, DateTimeOffset RunFrom,
    DateTimeOffset RunTo);

/// <summary>校验与补齐默认值之后的轮次列表条件。</summary>
/// <param name="Statuses">要查询的轮次状态（state 与 status 的交集，再按 minFailureRate / stuckMinutes 收窄）；为空表示直接返回空页。</param>
/// <param name="From">创建时间下限（UTC，含）；为空表示不限。</param>
/// <param name="To">创建时间上限（UTC，不含）；为空表示不限。</param>
/// <param name="Provider">规范化后的 Provider；为空表示不筛选。</param>
/// <param name="MinFailureRate">失败率下限；为空表示不筛选。</param>
/// <param name="CreatedBefore">卡住筛选：只要创建时间不晚于该时刻的轮次；为空表示不筛选。</param>
/// <param name="TenantId">租户精确匹配。</param>
/// <param name="SiteId">品牌精确匹配。</param>
/// <param name="ExcludeSystemTenants">是否排除系统租户（没有开系统租户开关且没有指定租户时为是）。</param>
/// <param name="Platform">平台代码（模型目录里的引擎代码）；为空表示不筛选。</param>
/// <param name="Channel">渠道；为空表示不筛选。</param>
/// <param name="BackupOnly">只看含备用补采任务的轮次。</param>
public sealed record AdminMonitoringRunFilter(IReadOnlyList<string> Statuses, DateTimeOffset? From, DateTimeOffset? To,
    string? Provider, decimal? MinFailureRate, DateTimeOffset? CreatedBefore, Guid? TenantId, Guid? SiteId, bool ExcludeSystemTenants,
    string? Platform = null, string? Channel = null, bool BackupOnly = false)
{
    /// <summary>状态交集为空：不查库，直接返回空页。</summary>
    public bool IsEmpty => Statuses.Count == 0;
}

/// <summary>时隙列表要看的北京时间日期，以及它对应的 UTC 区间。</summary>
/// <param name="Date">北京时间日期。</param>
/// <param name="From">当天 0 点（UTC，含）。</param>
/// <param name="To">次日 0 点（UTC，不含）。</param>
public sealed record AdminMonitoringSlotDay(DateOnly Date, DateTimeOffset From, DateTimeOffset To)
{
    /// <summary>日期文本 yyyy-MM-dd。</summary>
    public string Text => Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>失败原因统计的一行输入（一条分组查询的结果行）。</summary>
/// <param name="Code">错误码；为空时按 UNKNOWN 计。</param>
/// <param name="Category">类别：failed 或 not_collected。</param>
/// <param name="Provider">Provider。</param>
/// <param name="Count">检测数。</param>
public sealed record AdminMonitoringFailureRow(string? Code, string Category, string Provider, long Count);

/// <summary>
/// 全平台任务大盘与计划时隙监控（Trellis 12-12-admin-monitoring-overview，design §3、§5、§6）的纯规则，不读库：
/// 窗口解析、15 分钟阈值、执行结果与异常判定、计划类型、「正常跳过」名单、分组排序、成功率、失败原因 Top 10、参数校验。
/// SQL 里的同名判定与这里逐条对应，SQL 测试用同一批数据断言两份实现一致。
/// </summary>
public static class AdminMonitoringRules
{
    /// <summary>pending 时隙物化至今、或启用计划的下一个时隙时间距今，达到这个时长即算逾期。</summary>
    public static readonly TimeSpan OverdueThreshold = TimeSpan.FromMinutes(15);

    /// <summary>概览实时部分的缓存时长（PRD R6 上限 10 秒）。</summary>
    public static readonly TimeSpan LiveCacheDuration = TimeSpan.FromSeconds(10);

    /// <summary>概览窗口部分的缓存时长（PRD R6 上限 60 秒）。</summary>
    public static readonly TimeSpan WindowCacheDuration = TimeSpan.FromSeconds(60);

    /// <summary>时隙当天汇总的缓存时长。</summary>
    public static readonly TimeSpan SlotSummaryCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>轮次列表只传一个时间端点、或 finished / all 不传时间范围时补齐的跨度。</summary>
    public static readonly TimeSpan DefaultRunRange = TimeSpan.FromHours(24);

    /// <summary>轮次列表时间范围的最大跨度。</summary>
    public static readonly TimeSpan MaxRunRange = TimeSpan.FromDays(7);

    /// <summary>stuckMinutes 的上限（10 天）。</summary>
    public const int MaxStuckMinutes = 14_400;

    /// <summary>时隙列表最早能看的日期距今天的天数。</summary>
    public const int SlotHistoryDays = 30;

    /// <summary>skipCode 参数的最大长度。</summary>
    public const int MaxSkipCodeLength = 64;

    /// <summary>失败原因最多返回的条数。</summary>
    public const int FailureReasonLimit = 10;

    /// <summary>时隙汇总里异常租户最多返回的个数。</summary>
    public const int ProblemTenantLimit = 50;

    /// <summary>检测上没有 Provider 时的分组名。</summary>
    public const string UnknownProvider = "unknown";

    /// <summary>错误码或跳过原因码为空时的占位码。</summary>
    public const string UnknownCode = "UNKNOWN";

    /// <summary>由计划时隙创建的轮次的 requested_by 前缀（普通计划与 App 周期都是 schedule:{scheduleId:N}）。</summary>
    public const string ScheduleRequestPrefix = "schedule:";

    /// <summary>
    /// 「正常跳过」名单（design §6.2），代码里唯一的出处，SQL 参数和 C# 判定都从这里取：
    /// 频率未到期、本周期已采集、首轮已执行、计划 / 品牌 / 目标已停用、旧渠道计划已退役。名单外的码一律算异常，包括空码和以后新增的码；
    /// MONITORING_SELECTION_EMPTY、MONITORING_ACTIVATION_PENDING 只看码分不出正常与故障，暂按异常（D3）。
    /// </summary>
    public static IReadOnlyList<string> NormalSkipCodes { get; } =
        ["MONITORING_NOT_DUE", "MONITORING_ALREADY_COLLECTED", "INITIAL_RUN_ALREADY_EXECUTED", "SCHEDULE_DISABLED", PlatformRouteRules.PlanRetiredCode];

    /// <summary>算异常的执行结果（被跳过的时隙另按原因码判断）。</summary>
    public static IReadOnlyList<string> ProblemOutcomes { get; } =
    [
        AdminMonitoringSlotOutcomes.Overdue, AdminMonitoringSlotOutcomes.Failed, AdminMonitoringSlotOutcomes.PartialFailed,
        AdminMonitoringSlotOutcomes.NotCollected,
    ];

    /// <summary>
    /// 轮次列表 provider 参数接受的取值：全部已注册的 API Provider、app_collector、web_collector（网页端采集）、
    /// domestic_collector（桌面网页采集，含管理员发起的网页节点测试运行）。
    /// </summary>
    public static IReadOnlyList<string> RunProviders { get; } =
        [.. AnswerProviderDefinition.All.Select(definition => definition.Provider), AppChannelDefinition.Provider,
            WebChannelDefinition.Provider, MonitoringProviders.DomesticWebProvider];

    // ---- 窗口 ----

    /// <summary>
    /// 解析概览窗口：today 为 <paramref name="now"/> 所在的北京时间自然日；24h、7d 为截止到 <paramref name="now"/> 的滚动窗口。
    /// 候选轮次区间用 <see cref="CollectionTaskStatusRules.FailureRunRange"/>。缺省为 today；其他取值抛出 400 INVALID_QUERY。
    /// </summary>
    /// <param name="window">窗口参数。</param>
    /// <param name="now">当前时间。</param>
    public static AdminMonitoringWindowRange ResolveWindow(string? window, DateTimeOffset now)
    {
        var value = Choose(window, AdminMonitoringWindows.All, AdminMonitoringWindows.Today, "window 只能是 today、24h 或 7d。");
        var utcNow = now.ToUniversalTime();
        var (from, to) = value switch
        {
            AdminMonitoringWindows.Today => AdminSiteRules.BeijingDay(utcNow),
            AdminMonitoringWindows.Last24Hours => (utcNow.AddHours(-24), utcNow),
            _ => (utcNow.AddHours(-168), utcNow),
        };
        var (runFrom, runTo) = CollectionTaskStatusRules.FailureRunRange(from, to);
        return new(value, from, to, runFrom, runTo);
    }

    /// <summary>概览 part 参数：缺省为 all；其他取值抛出 400 INVALID_QUERY。</summary>
    /// <param name="part">part 参数。</param>
    public static string NormalizePart(string? part)
        => Choose(part, [AdminMonitoringParts.All, AdminMonitoringParts.Live], AdminMonitoringParts.All, "part 只能是 all 或 live。");

    // ---- 执行结果与异常 ----

    /// <summary>从 <paramref name="since"/> 到 <paramref name="now"/> 是否已满 15 分钟（SQL 写作 <c>since &lt;= now − 15 分钟</c>）。</summary>
    /// <param name="since">时隙物化时间或计划的下一个时隙时间。</param>
    /// <param name="now">当前时间。</param>
    public static bool IsOverdue(DateTimeOffset since, DateTimeOffset now) => since <= now - OverdueThreshold;

    /// <summary>
    /// 时隙的执行结果（design §5.1，与 SQL 的 CASE 逐分支相同）：pending 按是否已满 15 分钟分为 pending / overdue；skipped 为 skipped；
    /// 其余看关联轮次：没有轮次为 completed，queued / running 为 running，succeeded、partial_failed、failed 原样，cancelled 为 not_collected，
    /// 不认识的轮次状态为 completed。
    /// </summary>
    /// <param name="slotStatus">时隙状态。</param>
    /// <param name="slotCreatedAt">时隙物化时间。</param>
    /// <param name="hasRun">是否有关联轮次（关联的轮次行存在）。</param>
    /// <param name="runStatus">关联轮次的状态。</param>
    /// <param name="now">当前时间。</param>
    public static string SlotOutcome(string? slotStatus, DateTimeOffset slotCreatedAt, bool hasRun, string? runStatus, DateTimeOffset now)
    {
        if (slotStatus == "pending")
            return IsOverdue(slotCreatedAt, now) ? AdminMonitoringSlotOutcomes.Overdue : AdminMonitoringSlotOutcomes.Pending;
        if (slotStatus == "skipped") return AdminMonitoringSlotOutcomes.Skipped;
        if (!hasRun) return AdminMonitoringSlotOutcomes.Completed;
        return runStatus switch
        {
            AdminMonitoringRunStatuses.Queued or AdminMonitoringRunStatuses.Running => AdminMonitoringSlotOutcomes.Running,
            AdminMonitoringRunStatuses.Succeeded => AdminMonitoringSlotOutcomes.Succeeded,
            AdminMonitoringRunStatuses.PartialFailed => AdminMonitoringSlotOutcomes.PartialFailed,
            AdminMonitoringRunStatuses.Failed => AdminMonitoringSlotOutcomes.Failed,
            AdminMonitoringRunStatuses.Cancelled => AdminMonitoringSlotOutcomes.NotCollected,
            _ => AdminMonitoringSlotOutcomes.Completed,
        };
    }

    /// <summary>跳过原因码是否在「正常跳过」名单内（区分大小写；空码不在名单内）。</summary>
    /// <param name="skipCode">跳过原因码。</param>
    public static bool IsNormalSkip(string? skipCode)
        => skipCode is not null && NormalSkipCodes.Contains(skipCode, StringComparer.Ordinal);

    /// <summary>
    /// 是否为异常时隙：执行结果为 overdue、failed、partial_failed、not_collected，或者时隙被跳过且原因码不在「正常跳过」名单内。
    /// </summary>
    /// <param name="outcome">执行结果。</param>
    /// <param name="slotStatus">时隙状态。</param>
    /// <param name="skipCode">时隙上的原因码。</param>
    public static bool IsProblem(string outcome, string? slotStatus, string? skipCode)
        => ProblemOutcomes.Contains(outcome, StringComparer.Ordinal) || slotStatus == "skipped" && !IsNormalSkip(skipCode);

    /// <summary>异常租户的原因：被跳过的时隙用原因码（空码为 UNKNOWN），其余用执行结果。</summary>
    /// <param name="outcome">执行结果。</param>
    /// <param name="slotStatus">时隙状态。</param>
    /// <param name="skipCode">时隙上的原因码。</param>
    public static string ProblemReason(string outcome, string? slotStatus, string? skipCode)
        => slotStatus == "skipped" ? SkipReasonCode(skipCode) : outcome;

    /// <summary>跳过原因分布里使用的原因码：空码为 UNKNOWN。</summary>
    /// <param name="skipCode">时隙上的原因码。</param>
    public static string SkipReasonCode(string? skipCode) => string.IsNullOrEmpty(skipCode) ? UnknownCode : skipCode;

    // ---- 计划类型 ----

    /// <summary>计划类型：主计划、（已停用的）凌晨计划为 daily，App 计划、（已停用的）App 晚间计划为 app，网页端计划为 web，国内平台计划为 domestic，其余为 custom。精确比较，区分大小写。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public static string ScheduleKind(string? scheduleName) => scheduleName switch
    {
        PromptMonitoringIdentity.ScheduleName or PromptMonitoringIdentity.NightScheduleName => AdminMonitoringScheduleKinds.Daily,
        PromptMonitoringIdentity.AppScheduleName or PromptMonitoringIdentity.AppEveningScheduleName => AdminMonitoringScheduleKinds.App,
        PromptMonitoringIdentity.WebScheduleName => AdminMonitoringScheduleKinds.Web,
        PromptMonitoringIdentity.DomesticScheduleName => AdminMonitoringScheduleKinds.Domestic,
        _ => AdminMonitoringScheduleKinds.Custom,
    };

    /// <summary>计划变体：main、domestic，以及只出现在历史时隙的 night、app、app_evening、web，其余为 custom。精确比较，区分大小写。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public static string ScheduleVariant(string? scheduleName) => scheduleName switch
    {
        PromptMonitoringIdentity.ScheduleName => AdminMonitoringScheduleVariants.Main,
        PromptMonitoringIdentity.NightScheduleName => AdminMonitoringScheduleVariants.Night,
        PromptMonitoringIdentity.AppScheduleName => AdminMonitoringScheduleVariants.App,
        PromptMonitoringIdentity.AppEveningScheduleName => AdminMonitoringScheduleVariants.AppEvening,
        PromptMonitoringIdentity.WebScheduleName => AdminMonitoringScheduleVariants.Web,
        PromptMonitoringIdentity.DomesticScheduleName => AdminMonitoringScheduleVariants.Domestic,
        _ => AdminMonitoringScheduleVariants.Custom,
    };

    // ---- 分组 ----

    /// <summary>分组用的 Provider：去首尾空白；为空时为 unknown。</summary>
    /// <param name="provider">检测上的 Provider。</param>
    public static string GroupProvider(string? provider)
    {
        var value = provider?.Trim();
        return string.IsNullOrEmpty(value) ? UnknownProvider : value;
    }

    /// <summary>
    /// 检测的渠道标签（小写）：由 <see cref="MonitoringProviders.Channel"/> 推导；unknown 归为 api。只用于检测上的 Provider：
    /// 轮次目标上的 domestic_platform 没有固定渠道，传入时报错，不会被当成 api。
    /// </summary>
    /// <param name="provider">检测的 Provider。</param>
    public static string Channel(string? provider) => MonitoringProviders.Channel(provider) switch
    {
        CollectionChannel.App => AdminMonitoringChannels.App,
        CollectionChannel.Web => AdminMonitoringChannels.Web,
        CollectionChannel.Platform => throw new ArgumentOutOfRangeException(nameof(provider), provider, "国内平台目标没有固定的采集渠道。"),
        _ => AdminMonitoringChannels.Api,
    };

    /// <summary>一个渠道包含的检测 Provider；api 返回空，表示「不属于 app 与 web 的其余全部」（含没有 Provider 的检测）。</summary>
    /// <param name="channel">渠道。</param>
    public static IReadOnlyList<string> ChannelProviders(string channel) => channel switch
    {
        AdminMonitoringChannels.App => [AppChannelDefinition.Provider],
        AdminMonitoringChannels.Web => [WebChannelDefinition.Provider, MonitoringProviders.DomesticWebProvider],
        _ => [],
    };

    /// <summary>
    /// 按平台分组：平台按模型目录顺序（目录里没有的引擎排在目录之后，按引擎代码字典序），平台内按渠道 api、app、web。
    /// </summary>
    /// <typeparam name="TRow">渠道行。</typeparam>
    /// <typeparam name="TPlatform">平台分组。</typeparam>
    /// <param name="rows">渠道行；同一平台、同一渠道只应出现一次。</param>
    /// <param name="platform">由平台代码与它的渠道行构造分组。</param>
    public static IReadOnlyList<TPlatform> GroupByPlatform<TRow, TPlatform>(IEnumerable<(string PlatformKey, string Channel, TRow Row)> rows,
        Func<string, IReadOnlyList<TRow>, TPlatform> platform)
        => rows.GroupBy(row => row.PlatformKey, StringComparer.Ordinal)
            .OrderBy(group => ModelCatalog.TryGet(group.Key)?.Order ?? int.MaxValue).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => platform(group.Key, group.OrderBy(row => ChannelRank(row.Channel)).Select(row => row.Row).ToArray()))
            .ToArray();

    /// <summary>把渠道去重并按 api、app、web 的顺序排列。</summary>
    /// <param name="channels">渠道。</param>
    public static IReadOnlyList<string> OrderChannels(IEnumerable<string> channels)
        => channels.Distinct(StringComparer.Ordinal).OrderBy(ChannelRank).ToArray();

    /// <summary>成功率 = 已完成 ÷（已完成 + 失败 + 未采集）；分母为 0 时为空。</summary>
    /// <param name="completed">已完成。</param>
    /// <param name="failed">失败。</param>
    /// <param name="notCollected">未采集。</param>
    public static double? SuccessRate(long completed, long failed, long notCollected)
    {
        var total = completed + failed + notCollected;
        return total <= 0 ? null : (double)completed / total;
    }

    // ---- 失败原因 ----

    /// <summary>检测状态对应的失败原因类别：failed → failed，cancelled → not_collected；其他状态不是失败，返回空。</summary>
    /// <param name="checkStatus">检测状态。</param>
    public static string? FailureCategory(string? checkStatus) => checkStatus switch
    {
        "failed" => AdminMonitoringFailureCategories.Failed,
        "cancelled" => AdminMonitoringFailureCategories.NotCollected,
        _ => null,
    };

    /// <summary>
    /// 失败原因 Top 10：按（原因码，类别）合并，空码记为 UNKNOWN；按数量倒序，并列时按原因码、再按类别的字典序；
    /// 每行的 Provider 去重后按字典序排列。
    /// </summary>
    /// <param name="rows">分组查询的结果行。</param>
    public static IReadOnlyList<AdminMonitoringFailureReason> TopFailureReasons(IEnumerable<AdminMonitoringFailureRow> rows)
        => rows
            .Where(row => row.Count > 0)
            .GroupBy(row => (Code: string.IsNullOrEmpty(row.Code) ? UnknownCode : row.Code, row.Category))
            .Select(group => new AdminMonitoringFailureReason(group.Key.Code, group.Key.Category, group.Sum(row => row.Count),
                group.Select(row => row.Provider).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()))
            .OrderByDescending(reason => reason.Count)
            .ThenBy(reason => reason.Code, StringComparer.Ordinal)
            .ThenBy(reason => reason.Category, StringComparer.Ordinal)
            .Take(FailureReasonLimit)
            .ToArray();

    /// <summary>出现最多的键（同一个键的计数先相加），并列时取字典序最小；没有计数大于 0 的键时为空。用于轮次的错误码和异常租户的原因。</summary>
    /// <param name="counts">键与计数。</param>
    public static string? MostFrequent(IEnumerable<(string Key, long Count)> counts)
        => counts
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => (group.Key, Count: group.Sum(item => item.Count)))
            .Where(item => item.Count > 0)
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => item.Key)
            .FirstOrDefault();

    // ---- 轮次 ----

    /// <summary>
    /// 校验轮次列表参数并补齐默认值（design §3.2、D1、D5）：
    /// <list type="bullet">
    /// <item>state 缺省为 active；status 每个值必须是 6 个轮次状态之一，与 state 取交集，交集为空时返回空的状态集合（空页），不报错。</item>
    /// <item>minFailureRate 必须在 0–1，与 state=active 同传报错，结果只保留已结束的状态；stuckMinutes 必须在 1–14400，与 state=finished
    /// 同传报错，结果只保留进行中的状态；两者同传也报错（一个只看已结束、一个只看进行中，组合永远为空）。</item>
    /// <item>时间范围按创建时间：两个都不传时 state=active 不限时间，其余为最近 24 小时；只传 to 时 from = to − 24 小时，只传 from 时
    /// to = min(from + 24 小时, now)；from 必须早于 to，跨度不超过 7 天。</item>
    /// <item>provider 必须是 <see cref="RunProviders"/> 之一（忽略首尾空白与大小写），返回规范写法。</item>
    /// <item>platform 必须是模型目录里的代码；channel 只能是 api、app 或 web。</item>
    /// </list>
    /// 以上错误都抛出 400 INVALID_QUERY。limit 与游标由 Store 校验。
    /// </summary>
    /// <param name="query">查询参数。</param>
    /// <param name="now">当前时间。</param>
    public static AdminMonitoringRunFilter NormalizeRunQuery(AdminMonitoringRunsQuery query, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(query);
        var utcNow = now.ToUniversalTime();
        var state = Choose(query.State, AdminMonitoringRunStates.Values, AdminMonitoringRunStates.Active,
            "state 只能是 active、finished 或 all。");
        IEnumerable<string> statuses = state switch
        {
            AdminMonitoringRunStates.Active => AdminMonitoringRunStatuses.Active,
            AdminMonitoringRunStates.Finished => AdminMonitoringRunStatuses.Finished,
            _ => AdminMonitoringRunStatuses.All,
        };
        var requested = NormalizeValues(query.Status, AdminMonitoringRunStatuses.All,
            "status 只能是 queued、running、succeeded、partial_failed、failed、cancelled。");
        if (requested.Count > 0) statuses = statuses.Where(status => requested.Contains(status, StringComparer.Ordinal));

        if (query.MinFailureRate is not null && query.StuckMinutes is not null)
            throw InvalidQuery("minFailureRate 只用于已结束的轮次，stuckMinutes 只用于进行中的轮次，不能同时传。");
        if (query.MinFailureRate is { } rate)
        {
            if (rate is < 0m or > 1m) throw InvalidQuery("minFailureRate 必须在 0 到 1 之间。");
            if (state == AdminMonitoringRunStates.Active) throw InvalidQuery("minFailureRate 只用于已结束的轮次，不能与 state=active 同时使用。");
            statuses = statuses.Where(status => AdminMonitoringRunStatuses.Finished.Contains(status, StringComparer.Ordinal));
        }
        DateTimeOffset? createdBefore = null;
        if (query.StuckMinutes is { } minutes)
        {
            if (minutes is < 1 or > MaxStuckMinutes) throw InvalidQuery($"stuckMinutes 必须在 1 到 {MaxStuckMinutes} 之间。");
            if (state == AdminMonitoringRunStates.Finished) throw InvalidQuery("stuckMinutes 只用于进行中的轮次，不能与 state=finished 同时使用。");
            statuses = statuses.Where(status => AdminMonitoringRunStatuses.Active.Contains(status, StringComparer.Ordinal));
            createdBefore = utcNow.AddMinutes(-minutes);
        }

        var (from, to) = RunRange(query.From?.ToUniversalTime(), query.To?.ToUniversalTime(), state, utcNow);
        var provider = NormalizeProvider(query.Provider);
        return new(statuses.ToArray(), from, to, provider, query.MinFailureRate, createdBefore, query.TenantId, query.SiteId,
            ExcludesSystemTenants(query.IncludeSystemTenants, query.TenantId), NormalizePlatform(query.Platform),
            string.IsNullOrWhiteSpace(query.Channel) ? null
                : Choose(query.Channel, AdminMonitoringChannels.All, AdminMonitoringChannels.Api, "channel 只能是 api、app 或 web。"),
            query.BackupOnly);
    }

    /// <summary>失败率是否不低于下限：检测总数大于 0 且（总数 − 成功）≥ 下限 × 总数（SQL 同式，用 decimal 比较，边界相等时命中）。</summary>
    /// <param name="total">检测总数。</param>
    /// <param name="succeeded">成功数。</param>
    /// <param name="minFailureRate">失败率下限。</param>
    public static bool MeetsMinFailureRate(long total, long succeeded, decimal minFailureRate)
        => total > 0 && total - succeeded >= minFailureRate * total;

    /// <summary>轮次的失败率 =（总数 − 成功）÷ 总数：只有已结束且总数大于 0 时有值。</summary>
    /// <param name="status">轮次状态。</param>
    /// <param name="total">检测总数。</param>
    /// <param name="succeeded">成功数。</param>
    public static double? RunFailureRate(string? status, long total, long succeeded)
        => total > 0 && IsFinished(status) ? (double)Math.Max(0, total - succeeded) / total : null;

    /// <summary>轮次是否已结束（succeeded、partial_failed、failed、cancelled）。</summary>
    /// <param name="status">轮次状态。</param>
    public static bool IsFinished(string? status)
        => status is not null && AdminMonitoringRunStatuses.Finished.Contains(status, StringComparer.Ordinal);

    /// <summary>
    /// 轮次的检测数：总数、成功、失败取轮次行汇总列，未采集取 cancelled 检测数，未结束 = max(0, 总数 − 成功 − 失败 − 未采集)。
    /// </summary>
    /// <param name="total">轮次行 total_checks。</param>
    /// <param name="succeeded">轮次行 succeeded_checks。</param>
    /// <param name="failed">轮次行 failed_checks。</param>
    /// <param name="notCollected">cancelled 检测数。</param>
    public static AdminMonitoringRunChecks RunChecks(long total, long succeeded, long failed, long notCollected)
        => new(total, succeeded, failed, notCollected, Math.Max(0, total - succeeded - failed - notCollected));

    /// <summary>
    /// 轮次耗时（秒，向下取整，不小于 0）：已结束且有结束时间的为结束时间 − 创建时间，其余为 <paramref name="now"/> − 创建时间。
    /// </summary>
    /// <param name="status">轮次状态。</param>
    /// <param name="createdAt">创建时间。</param>
    /// <param name="completedAt">结束时间。</param>
    /// <param name="now">当前时间。</param>
    public static long RunDurationSeconds(string? status, DateTimeOffset createdAt, DateTimeOffset? completedAt, DateTimeOffset now)
    {
        var end = IsFinished(status) && completedAt is { } completed ? completed : now;
        return Math.Max(0L, (long)Math.Floor((end - createdAt).TotalSeconds));
    }

    /// <summary>是否由计划时隙创建：requested_by 以 schedule: 开头（区分大小写）。</summary>
    /// <param name="requestedBy">轮次的 requested_by。</param>
    public static bool IsFromSchedule(string? requestedBy)
        => requestedBy is not null && requestedBy.StartsWith(ScheduleRequestPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 列表是否排除系统租户：没有开系统租户开关、并且没有指定租户时排除；指定了租户时以租户为准（D5）。
    /// 时隙汇总不受指定租户影响，只看开关。
    /// </summary>
    /// <param name="includeSystemTenants">系统租户开关。</param>
    /// <param name="tenantId">指定的租户。</param>
    public static bool ExcludesSystemTenants(bool includeSystemTenants, Guid? tenantId) => !includeSystemTenants && tenantId is null;

    // ---- 时隙 ----

    /// <summary>
    /// 时隙列表的日期（北京时间 yyyy-MM-dd）：缺省为今天；格式不对、早于今天往前 30 天、晚于今天都抛出 400 INVALID_QUERY。
    /// 返回当天 0 点到次日 0 点的 UTC 区间（与 <see cref="AdminSiteRules.BeijingDay"/> 相同）。
    /// </summary>
    /// <param name="date">日期参数。</param>
    /// <param name="now">当前时间。</param>
    public static AdminMonitoringSlotDay ResolveSlotDate(string? date, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.ToOffset(AdminSiteRules.BeijingOffset).DateTime);
        var text = date?.Trim();
        DateOnly day;
        if (string.IsNullOrEmpty(text)) day = today;
        else if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            throw InvalidQuery("date 必须是 yyyy-MM-dd 格式的北京时间日期。");
        if (day > today) throw InvalidQuery("date 不能晚于今天（北京时间）。");
        if (day < today.AddDays(-SlotHistoryDays)) throw InvalidQuery($"date 最早只能是 {SlotHistoryDays} 天前。");
        var start = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, AdminSiteRules.BeijingOffset);
        var (from, to) = AdminSiteRules.BeijingDay(start);
        return new(day, from, to);
    }

    /// <summary>计划类型参数：缺省不筛选；只能是 daily、domestic、app、web、custom，否则抛出 400 INVALID_QUERY。</summary>
    /// <param name="kind">计划类型参数。</param>
    public static string? NormalizeKind(string? kind)
        => string.IsNullOrWhiteSpace(kind) ? null
            : Choose(kind, AdminMonitoringScheduleKinds.All, AdminMonitoringScheduleKinds.Daily, "kind 只能是 daily、domestic、app、web 或 custom。");

    /// <summary>执行结果参数（可多个）：去重，空白项忽略；出现 9 种以外的值抛出 400 INVALID_QUERY。</summary>
    /// <param name="outcomes">执行结果参数。</param>
    public static IReadOnlyList<string> NormalizeOutcomes(IReadOnlyList<string>? outcomes)
        => NormalizeValues(outcomes, AdminMonitoringSlotOutcomes.All,
            "outcome 只能是 pending、overdue、skipped、running、succeeded、partial_failed、failed、not_collected、completed。");

    /// <summary>跳过原因码参数：去首尾空白，空白等同于不筛选；超过 64 个字符抛出 400 INVALID_QUERY。原样比较，不改大小写。</summary>
    /// <param name="skipCode">跳过原因码参数。</param>
    public static string? NormalizeSkipCode(string? skipCode)
    {
        var value = skipCode?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length > MaxSkipCodeLength ? throw InvalidQuery($"skipCode 不能超过 {MaxSkipCodeLength} 个字符。") : value;
    }

    // ---- 内部 ----

    private static (DateTimeOffset? From, DateTimeOffset? To) RunRange(DateTimeOffset? from, DateTimeOffset? to, string state,
        DateTimeOffset now)
    {
        if (from is null && to is null)
            return state == AdminMonitoringRunStates.Active ? (null, null) : (now - DefaultRunRange, now);
        var start = from ?? to!.Value - DefaultRunRange;
        var end = to ?? Min(from!.Value + DefaultRunRange, now);
        if (start >= end) throw InvalidQuery("from 必须早于 to。");
        if (end - start > MaxRunRange) throw InvalidQuery("时间范围不能超过 7 天。");
        return (start, end);
    }

    private static string? NormalizeProvider(string? provider)
    {
        var value = provider?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        return RunProviders.FirstOrDefault(known => string.Equals(known, value, StringComparison.OrdinalIgnoreCase))
            ?? throw InvalidQuery($"provider 只能是 {string.Join("、", RunProviders)} 之一。");
    }

    private static string? NormalizePlatform(string? platform)
        => string.IsNullOrWhiteSpace(platform) ? null : ModelCatalog.TryGet(platform)?.Engine ?? throw InvalidQuery("platform 不是已知的平台代码。");

    private static int ChannelRank(string channel)
    {
        for (var index = 0; index < AdminMonitoringChannels.All.Count; index++)
            if (AdminMonitoringChannels.All[index] == channel) return index;
        return AdminMonitoringChannels.All.Count;
    }

    // 去首尾空白、忽略大小写匹配到规范写法；空白取缺省值。
    private static string Choose(string? value, IReadOnlyList<string> allowed, string fallback, string message)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return fallback;
        return allowed.FirstOrDefault(item => string.Equals(item, text, StringComparison.OrdinalIgnoreCase)) ?? throw InvalidQuery(message);
    }

    // 多值参数：空白项忽略、去重，保持首次出现的顺序。
    private static IReadOnlyList<string> NormalizeValues(IReadOnlyList<string>? values, IReadOnlyList<string> allowed, string message)
    {
        if (values is null || values.Count == 0) return [];
        var result = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var known = Choose(value, allowed, "", message);
            if (!result.Contains(known, StringComparer.Ordinal)) result.Add(known);
        }
        return result;
    }

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left <= right ? left : right;

    private static CollectorStoreException InvalidQuery(string message) => new("INVALID_QUERY", message, 400);
}
