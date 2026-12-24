using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>全平台任务大盘的统计窗口取值。</summary>
public static class AdminMonitoringWindows
{
    /// <summary>北京时间当天（0 点到次日 0 点）。</summary>
    public const string Today = "today";

    /// <summary>最近 24 小时（滚动窗口）。</summary>
    public const string Last24Hours = "24h";

    /// <summary>最近 7 天（滚动窗口，168 小时）。</summary>
    public const string Last7Days = "7d";

    /// <summary>全部取值。</summary>
    public static IReadOnlyList<string> All { get; } = [Today, Last24Hours, Last7Days];
}

/// <summary>概览接口 <c>part</c> 参数的取值。</summary>
public static class AdminMonitoringParts
{
    /// <summary>实时部分与窗口部分都返回（默认）。</summary>
    public const string All = "all";

    /// <summary>只返回实时部分，窗口部分为空；供 15 秒轮询使用。</summary>
    public const string Live = "live";
}

/// <summary>轮次列表 <c>state</c> 参数的取值。</summary>
public static class AdminMonitoringRunStates
{
    /// <summary>进行中：queued、running（默认）。</summary>
    public const string Active = "active";

    /// <summary>已结束：succeeded、partial_failed、failed、cancelled。</summary>
    public const string Finished = "finished";

    /// <summary>全部状态。</summary>
    public const string All = "all";

    /// <summary>全部取值。</summary>
    public static IReadOnlyList<string> Values { get; } = [Active, Finished, All];
}

/// <summary>采集轮次（visibility_runs.status）的状态取值。</summary>
public static class AdminMonitoringRunStatuses
{
    /// <summary>排队中。</summary>
    public const string Queued = "queued";

    /// <summary>执行中。</summary>
    public const string Running = "running";

    /// <summary>全部成功。</summary>
    public const string Succeeded = "succeeded";

    /// <summary>部分失败（含 App 轮次「有成功也有未采集」）。</summary>
    public const string PartialFailed = "partial_failed";

    /// <summary>全部失败。</summary>
    public const string Failed = "failed";

    /// <summary>已取消（App 轮次全部未采集）。</summary>
    public const string Cancelled = "cancelled";

    /// <summary>进行中的两个状态。</summary>
    public static IReadOnlyList<string> Active { get; } = [Queued, Running];

    /// <summary>已结束的四个状态。</summary>
    public static IReadOnlyList<string> Finished { get; } = [Succeeded, PartialFailed, Failed, Cancelled];

    /// <summary>全部六个状态。</summary>
    public static IReadOnlyList<string> All { get; } = [Queued, Running, Succeeded, PartialFailed, Failed, Cancelled];
}

/// <summary>计划时隙的执行结果（由时隙状态、关联轮次状态与物化时间派生，共 9 种）。</summary>
public static class AdminMonitoringSlotOutcomes
{
    /// <summary>时隙待处理，物化至今不到 15 分钟。</summary>
    public const string Pending = "pending";

    /// <summary>时隙待处理，物化至今已满 15 分钟（算异常）。</summary>
    public const string Overdue = "overdue";

    /// <summary>时隙被跳过；原因不在「正常跳过」名单内时算异常。</summary>
    public const string Skipped = "skipped";

    /// <summary>时隙已完成，关联轮次排队中或执行中。</summary>
    public const string Running = "running";

    /// <summary>时隙已完成，关联轮次全部成功。</summary>
    public const string Succeeded = "succeeded";

    /// <summary>时隙已完成，关联轮次部分失败（算异常）。</summary>
    public const string PartialFailed = "partial_failed";

    /// <summary>时隙已完成，关联轮次全部失败（算异常）。</summary>
    public const string Failed = "failed";

    /// <summary>时隙已完成，关联轮次已取消即全部未采集（算异常）。</summary>
    public const string NotCollected = "not_collected";

    /// <summary>时隙已完成，但没有关联轮次（或轮次状态不认识）。</summary>
    public const string Completed = "completed";

    /// <summary>全部取值。</summary>
    public static IReadOnlyList<string> All { get; } =
        [Pending, Overdue, Skipped, Running, Succeeded, PartialFailed, Failed, NotCollected, Completed];
}

/// <summary>计划类型（按计划名称判定）。</summary>
public static class AdminMonitoringScheduleKinds
{
    /// <summary>每日监控：主计划（每日监控时刻），以及已停用的凌晨计划（只出现在历史时隙）。</summary>
    public const string Daily = "daily";

    /// <summary>国内平台：国内平台计划（每日监控时刻，12-23-domestic-channel-unify 起），取代 App 计划与网页端计划。</summary>
    public const string Domestic = "domestic";

    /// <summary>App 采集：已退役的 App 计划与 App 晚间计划（只出现在历史时隙）。</summary>
    public const string App = "app";

    /// <summary>网页端采集：已退役的网页端计划（只出现在历史时隙）。</summary>
    public const string Web = "web";

    /// <summary>客户自建的计划。</summary>
    public const string Custom = "custom";

    /// <summary>全部取值。</summary>
    public static IReadOnlyList<string> All { get; } = [Daily, Domestic, App, Web, Custom];
}

/// <summary>计划变体（按计划名称判定）。</summary>
public static class AdminMonitoringScheduleVariants
{
    /// <summary>每日监控主计划（每日监控时刻，默认 12:01，可在后台系统设置修改）。</summary>
    public const string Main = "main";

    /// <summary>凌晨计划（已停用）：原「1天2次」的官方接口第二轮，只出现在停用前的历史时隙；时刻以时隙键为准。</summary>
    public const string Night = "night";

    /// <summary>国内平台计划（每日监控时刻，默认 12:01，可在后台系统设置修改）。</summary>
    public const string Domestic = "domestic";

    /// <summary>App 计划（已退役）：由国内平台计划取代，只出现在历史时隙。</summary>
    public const string App = "app";

    /// <summary>App 晚间计划（已停用）：原「1天2次」的 App 第二轮，只出现在停用前的历史时隙；时刻以时隙键为准。</summary>
    public const string AppEvening = "app_evening";

    /// <summary>网页端计划（已退役）：由国内平台计划取代，只出现在历史时隙。</summary>
    public const string Web = "web";

    /// <summary>自建计划。</summary>
    public const string Custom = "custom";
}

/// <summary>任务监控的采集渠道；比主备渠道多一个 api。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AdminMonitoringChannel>))]
public enum AdminMonitoringChannel
{
    /// <summary>国外平台、公开榜单与历史官方接口。</summary>
    [JsonStringEnumMemberName(AdminMonitoringChannels.Api)]
    Api,

    /// <summary>手机 App。</summary>
    [JsonStringEnumMemberName(AdminMonitoringChannels.App)]
    App,

    /// <summary>网页端，含旧桌面网页采集与网页节点测试运行。</summary>
    [JsonStringEnumMemberName(AdminMonitoringChannels.Web)]
    Web,
}

/// <summary>采集渠道标签（由 Provider 推导，见 <see cref="MonitoringProviders.Channel"/>）。</summary>
public static class AdminMonitoringChannels
{
    /// <summary>API 渠道：Cloro 与各国内官方接口。</summary>
    public const string Api = "api";

    /// <summary>App 渠道：app_collector。</summary>
    public const string App = "app";

    /// <summary>网页渠道（显示为「网页」）：网页端采集 web_collector 与桌面网页采集 domestic_collector。</summary>
    public const string Web = "web";

    /// <summary>全部取值，按展示顺序。</summary>
    public static IReadOnlyList<string> All { get; } = [Api, App, Web];

    /// <summary>标签对应的枚举值。</summary>
    /// <param name="channel">渠道标签，<see cref="All"/> 之一。</param>
    public static AdminMonitoringChannel Of(string channel) => channel switch
    {
        Api => AdminMonitoringChannel.Api,
        App => AdminMonitoringChannel.App,
        Web => AdminMonitoringChannel.Web,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null),
    };
}

/// <summary>失败原因的类别。</summary>
public static class AdminMonitoringFailureCategories
{
    /// <summary>采集失败（检测状态 failed）。</summary>
    public const string Failed = "failed";

    /// <summary>未采集（检测状态 cancelled，App 截止时未采到）。</summary>
    public const string NotCollected = "not_collected";
}

/// <summary>概览查询参数。</summary>
/// <param name="Window">统计窗口：today（北京时间当天，默认）、24h、7d。</param>
/// <param name="IncludeSystemTenants">是否计入系统租户，默认否。</param>
/// <param name="Part">返回范围：all（默认，实时与窗口都返回）或 live（只返回实时部分）。</param>
public sealed record AdminMonitoringOverviewQuery(string? Window = null, bool IncludeSystemTenants = false, string? Part = null);

/// <summary>轮次列表查询参数。省略的条件不过滤。</summary>
/// <param name="State">状态范围：active（默认，queued 与 running）、finished（四个已结束状态）、all。</param>
/// <param name="Status">轮次状态，可多个；与 <paramref name="State"/> 取交集，交集为空时返回空页。</param>
/// <param name="TenantId">租户精确匹配；传了系统租户时不受 <paramref name="IncludeSystemTenants"/> 影响。</param>
/// <param name="SiteId">品牌精确匹配。</param>
/// <param name="Provider">Provider：7 个 API Provider、app_collector、web_collector（网页端采集）或 domestic_collector（桌面网页采集）之一；轮次里任意一条检测由它采集即命中。</param>
/// <param name="MinFailureRate">失败率下限（0–1，含边界）：只看已结束且检测总数大于 0 的轮次；失败率 =（检测总数 − 成功）÷ 检测总数。</param>
/// <param name="StuckMinutes">卡住超过 N 分钟（1–14400）：只看创建时间早于 N 分钟前的进行中轮次。</param>
/// <param name="From">创建时间下限（含）。</param>
/// <param name="To">创建时间上限（不含）。</param>
/// <param name="IncludeSystemTenants">是否包含系统租户，默认否。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
/// <param name="Platform">平台代码（模型引擎代码）：轮次里有该平台的目标即命中；与渠道、Provider 或备用补采同时使用时，要求是该平台的检测满足。</param>
/// <param name="Channel">渠道：api、app 或 web；轮次里任意一条检测由该渠道采集即命中。</param>
/// <param name="BackupOnly">只看含备用补采任务的轮次。</param>
public sealed record AdminMonitoringRunsQuery(string? State = null, IReadOnlyList<string>? Status = null, Guid? TenantId = null,
    Guid? SiteId = null, string? Provider = null, decimal? MinFailureRate = null, int? StuckMinutes = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, bool IncludeSystemTenants = false, string? Cursor = null, int? Limit = null,
    string? Platform = null, string? Channel = null, bool BackupOnly = false);

/// <summary>时隙列表查询参数。省略的条件不过滤；汇总（summary）只受日期和系统租户开关影响。</summary>
/// <param name="Date">北京时间日期 yyyy-MM-dd，默认今天，最早 30 天前；按时隙的物化时间归日。</param>
/// <param name="Kind">计划类型：daily、domestic（国内平台计划）、app、web、custom。</param>
/// <param name="Outcome">执行结果，可多个，取值见 <see cref="AdminMonitoringSlotOutcomes"/>。</param>
/// <param name="SkipCode">跳过原因码（1–64 个字符），只匹配被跳过的时隙。</param>
/// <param name="ProblemOnly">只看异常时隙。</param>
/// <param name="TenantId">租户精确匹配；传了系统租户时列表不受 <paramref name="IncludeSystemTenants"/> 影响。</param>
/// <param name="SiteId">品牌精确匹配。</param>
/// <param name="IncludeSystemTenants">是否包含系统租户，默认否。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminMonitoringSlotsQuery(string? Date = null, string? Kind = null, IReadOnlyList<string>? Outcome = null,
    string? SkipCode = null, bool ProblemOnly = false, Guid? TenantId = null, Guid? SiteId = null, bool IncludeSystemTenants = false,
    string? Cursor = null, int? Limit = null);

/// <summary>逾期计划查询参数。三个筛选项都不传时，总条数等于时隙汇总里的逾期计划数。</summary>
/// <param name="Kind">计划类型：daily、domestic（国内平台计划）、app、web、custom。</param>
/// <param name="TenantId">租户精确匹配；传了系统租户时不受 <paramref name="IncludeSystemTenants"/> 影响。</param>
/// <param name="SiteId">品牌精确匹配。</param>
/// <param name="IncludeSystemTenants">是否包含系统租户，默认否。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminMonitoringOverdueQuery(string? Kind = null, Guid? TenantId = null, Guid? SiteId = null,
    bool IncludeSystemTenants = false, string? Cursor = null, int? Limit = null);

/// <summary>任务监控里的租户。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="Name">租户名称。</param>
/// <param name="Status">租户状态：active（正常）或 frozen（已冻结）；历史数据可能出现其他值。</param>
/// <param name="IsSystemTenant">是否为系统租户（免费体检、网页采集验证题、公开榜单）。</param>
public sealed record AdminMonitoringTenantRef(Guid TenantId, string Name, string Status, bool IsSystemTenant);

/// <summary>任务监控里的品牌。</summary>
/// <param name="SiteId">品牌标识。</param>
/// <param name="Name">品牌名称。</param>
public sealed record AdminMonitoringSiteRef(Guid SiteId, string Name);

/// <summary>全平台任务大盘概览。</summary>
/// <param name="GeneratedAt">响应生成时间（UTC）。</param>
/// <param name="IncludeSystemTenants">是否计入了系统租户。</param>
/// <param name="Live">实时部分（不受窗口影响，最多缓存 10 秒）。</param>
/// <param name="Window">窗口部分（最多缓存 60 秒）；part=live 时为空。</param>
public sealed record AdminMonitoringOverview(DateTimeOffset GeneratedAt, bool IncludeSystemTenants, AdminMonitoringLive Live,
    AdminMonitoringWindowSummary? Window);

/// <summary>实时部分：此刻的排队、执行与分析中的数量。排队中、执行中的判定与租户侧「任务透视」相同。</summary>
/// <param name="AsOf">这份实时数据的计算时间（UTC）。</param>
/// <param name="Queued">排队中的检测数。</param>
/// <param name="Running">执行中的检测数。</param>
/// <param name="AnalyzingMentions">规则解析（提及与排名）未完成的检测数，只算各品牌已发布版本下的工作项。</param>
/// <param name="AnalyzingReputation">口碑判定未完成的检测数；口碑表未迁移时为 0。</param>
/// <param name="ActiveRuns">进行中（queued、running）的轮次数。</param>
/// <param name="ActiveTenants">有进行中轮次的租户数。</param>
/// <param name="OldestQueuedAt">最早一条仍在排队的检测的创建时间（UTC）；没有排队的检测时为空。</param>
/// <param name="Platforms">按平台、再按渠道的分组，只列出计数不全为 0 的渠道；按模型目录顺序。</param>
public sealed record AdminMonitoringLive(DateTimeOffset AsOf, long Queued, long Running, long AnalyzingMentions,
    long AnalyzingReputation, long ActiveRuns, long ActiveTenants, DateTimeOffset? OldestQueuedAt,
    IReadOnlyList<AdminMonitoringLivePlatform> Platforms);

/// <summary>实时部分的一个平台。</summary>
/// <param name="PlatformKey">平台代码（模型引擎代码）。</param>
/// <param name="Channels">各渠道的计数，按 api、app、web 的顺序。</param>
public sealed record AdminMonitoringLivePlatform(string PlatformKey, IReadOnlyList<AdminMonitoringLiveChannel> Channels);

/// <summary>实时部分的一个渠道行。</summary>
/// <param name="Channel">渠道：api（国外平台、公开榜单与历史官方接口）、app、web（网页端，含旧桌面网页采集与网页节点测试运行）。</param>
/// <param name="Queued">排队中的检测数。</param>
/// <param name="Running">执行中的检测数。</param>
/// <param name="OldestQueuedAt">该渠道最早一条仍在排队的检测的创建时间（UTC）；没有时为空。</param>
public sealed record AdminMonitoringLiveChannel(AdminMonitoringChannel Channel, long Queued, long Running, DateTimeOffset? OldestQueuedAt);

/// <summary>窗口部分：一段时间内的已完成、失败、未采集与失败原因。口径与品牌目录的「今日检测数」相同，不套用模型显示开关和渠道开关。</summary>
/// <param name="Window">统计窗口：today、24h、7d。</param>
/// <param name="From">窗口起点（UTC，含）。</param>
/// <param name="To">窗口终点（UTC，不含）。</param>
/// <param name="AsOf">这份窗口数据的计算时间（UTC）。</param>
/// <param name="Completed">已完成的检测数（按完成时间归入窗口）。</param>
/// <param name="Failed">采集失败的检测数（按完成时间归入窗口，没有完成时间的按创建时间）。</param>
/// <param name="NotCollected">未采集的检测数（同上）。</param>
/// <param name="SuccessRate">成功率 = 已完成 ÷（已完成 + 失败 + 未采集），0–1；分母为 0 时为空。</param>
/// <param name="CollectorFailedTasks">桌面网页采集器终态失败的采集任务数；这类失败不回写检测状态，不计入失败和成功率。网页节点任务（网页端采集与网页节点测试运行）终态失败时检测记为未采集，计入未采集，不在这里。</param>
/// <param name="Platforms">按平台、再按渠道的分组，只列出计数不全为 0 的渠道；按模型目录顺序。</param>
/// <param name="FailureReasons">失败原因，数量最多的 10 个（原因码与类别的组合）。</param>
public sealed record AdminMonitoringWindowSummary(string Window, DateTimeOffset From, DateTimeOffset To, DateTimeOffset AsOf,
    long Completed, long Failed, long NotCollected, double? SuccessRate, long CollectorFailedTasks,
    IReadOnlyList<AdminMonitoringWindowPlatform> Platforms, IReadOnlyList<AdminMonitoringFailureReason> FailureReasons);

/// <summary>窗口部分的一个平台。</summary>
/// <param name="PlatformKey">平台代码（模型引擎代码）。</param>
/// <param name="Channels">各渠道的计数，按 api、app、web 的顺序。</param>
public sealed record AdminMonitoringWindowPlatform(string PlatformKey, IReadOnlyList<AdminMonitoringWindowChannel> Channels);

/// <summary>窗口部分的一个渠道行。检测转备用后只计在最终的渠道上。</summary>
/// <param name="Channel">渠道：api（国外平台、公开榜单与历史官方接口）、app、web（网页端，含旧桌面网页采集与网页节点测试运行）。</param>
/// <param name="Completed">已完成的检测数。</param>
/// <param name="Failed">采集失败的检测数。</param>
/// <param name="NotCollected">未采集的检测数。</param>
/// <param name="SuccessRate">该渠道的成功率，0–1；分母为 0 时为空。</param>
/// <param name="CollectorFailedTasks">桌面网页采集器终态失败的采集任务数（不含网页节点任务）；只有 web 渠道有值，其余为空。</param>
/// <param name="BackupTasks">已完成、失败与未采集的检测里，由备用渠道补采的任务数。</param>
public sealed record AdminMonitoringWindowChannel(AdminMonitoringChannel Channel, long Completed, long Failed, long NotCollected, double? SuccessRate,
    long? CollectorFailedTasks, long BackupTasks);

/// <summary>失败原因的一行。</summary>
/// <param name="Code">错误码；检测上没有错误码时为 UNKNOWN。</param>
/// <param name="Category">类别：failed（采集失败）或 not_collected（未采集）。</param>
/// <param name="Count">检测数。</param>
/// <param name="Providers">涉及的 Provider，去重后按字典序排列。</param>
public sealed record AdminMonitoringFailureReason(string Code, string Category, long Count, IReadOnlyList<string> Providers);

/// <summary>轮次列表的一页（按创建时间倒序，同一时间按轮次标识倒序）。</summary>
/// <param name="Items">本页轮次。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminMonitoringRunPage(IReadOnlyList<AdminMonitoringRunItem> Items, string? NextCursor);

/// <summary>轮次列表的一行。</summary>
/// <param name="RunId">轮次标识。</param>
/// <param name="Tenant">所属租户。</param>
/// <param name="Site">所属品牌。</param>
/// <param name="Providers">实际采集用到的 Provider，去重（一个轮次可以含多个）：国内平台的轮次取检测上的，其余按目标顺序。</param>
/// <param name="Channels">实际采集用到的渠道，按 api、app、web 的顺序；没有目标时为空数组。</param>
/// <param name="BackupTasks">由备用渠道补采的任务数。</param>
/// <param name="FromSchedule">是否由计划时隙创建（requested_by 以 schedule: 开头）。</param>
/// <param name="Status">轮次状态：queued、running、succeeded、partial_failed、failed、cancelled。</param>
/// <param name="Checks">检测数。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="StartedAt">开始时间（UTC）；尚未开始时为空。</param>
/// <param name="CompletedAt">结束时间（UTC）；尚未结束时为空。</param>
/// <param name="DurationSeconds">耗时（秒）：已结束为结束时间减创建时间，进行中为当前时间减创建时间。</param>
/// <param name="FailureRate">失败率 =（检测总数 − 成功）÷ 检测总数，0–1；只有已结束且检测总数大于 0 时有值。</param>
/// <param name="TopErrorCode">出现最多的错误码，并列时取字典序最小；没有失败时为空。桌面网页轮次同时统计采集任务的错误码。</param>
public sealed record AdminMonitoringRunItem(Guid RunId, AdminMonitoringTenantRef Tenant, AdminMonitoringSiteRef Site,
    IReadOnlyList<string> Providers, IReadOnlyList<string> Channels, long BackupTasks, bool FromSchedule, string Status, AdminMonitoringRunChecks Checks,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, long DurationSeconds, double? FailureRate,
    string? TopErrorCode);

/// <summary>
/// 轮次的检测数。总数、成功、失败取轮次行上的汇总列：API 与 App 轮次的失败只数失败的检测；桌面网页轮次按采集任务计，
/// 失败包含仍会重试的任务，所以进行中的桌面网页轮次失败偏大、未结束偏小。
/// </summary>
/// <param name="Total">检测总数。</param>
/// <param name="Succeeded">成功数。</param>
/// <param name="Failed">失败数。</param>
/// <param name="NotCollected">未采集数（cancelled 的检测，只有 App 轮次会出现）。</param>
/// <param name="Open">未结束数 = max(0, 总数 − 成功 − 失败 − 未采集)。</param>
public sealed record AdminMonitoringRunChecks(long Total, long Succeeded, long Failed, long NotCollected, long Open);

/// <summary>时隙列表的一页。</summary>
/// <param name="Date">北京时间日期 yyyy-MM-dd。</param>
/// <param name="Summary">当天汇总：只受日期和系统租户开关影响，不受其余筛选项影响。</param>
/// <param name="Items">本页时隙（按物化时间倒序，同一时间按时隙标识倒序）。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminMonitoringSlotPage(string Date, AdminMonitoringSlotSummary Summary,
    IReadOnlyList<AdminMonitoringSlotItem> Items, string? NextCursor);

/// <summary>某一天的时隙汇总。</summary>
/// <param name="ByKind">计划类型 × 执行结果，固定五行：daily、domestic、app、web、custom。</param>
/// <param name="SkipReasons">当天被跳过的时隙按原因码的分布；原因码为空时为 UNKNOWN。</param>
/// <param name="ProblemTenants">有异常时隙的租户，按异常时隙数倒序，最多 50 个。</param>
/// <param name="ProblemTenantCount">有异常时隙的租户总数（不截断）。</param>
/// <param name="OverdueSchedules">此刻逾期未生成时隙的计划数（与日期无关）。</param>
public sealed record AdminMonitoringSlotSummary(IReadOnlyList<AdminMonitoringSlotKindSummary> ByKind,
    IReadOnlyList<AdminMonitoringSkipReason> SkipReasons, IReadOnlyList<AdminMonitoringProblemTenant> ProblemTenants,
    long ProblemTenantCount, long OverdueSchedules);

/// <summary>一种计划类型当天的时隙数。</summary>
/// <param name="Kind">计划类型：daily、domestic（国内平台计划）、app、web、custom。</param>
/// <param name="Total">时隙总数。</param>
/// <param name="Problem">异常时隙数。</param>
/// <param name="Outcomes">按执行结果的时隙数。</param>
public sealed record AdminMonitoringSlotKindSummary(string Kind, long Total, long Problem, AdminMonitoringSlotOutcomeCounts Outcomes);

/// <summary>按执行结果的时隙数（9 种执行结果各一项）。</summary>
/// <param name="Pending">待处理（不到 15 分钟）。</param>
/// <param name="Overdue">待处理已满 15 分钟。</param>
/// <param name="Skipped">被跳过。</param>
/// <param name="Running">关联轮次进行中。</param>
/// <param name="Succeeded">关联轮次全部成功。</param>
/// <param name="PartialFailed">关联轮次部分失败。</param>
/// <param name="Failed">关联轮次全部失败。</param>
/// <param name="NotCollected">关联轮次全部未采集。</param>
/// <param name="Completed">已完成但没有关联轮次。</param>
public sealed record AdminMonitoringSlotOutcomeCounts(long Pending, long Overdue, long Skipped, long Running, long Succeeded,
    long PartialFailed, long Failed, long NotCollected, long Completed);

/// <summary>跳过原因的一行。</summary>
/// <param name="Code">跳过原因码；为空时为 UNKNOWN。</param>
/// <param name="Count">被跳过的时隙数。</param>
/// <param name="Tenants">涉及的租户数。</param>
/// <param name="Normal">
/// 是否在「正常跳过」名单内（MONITORING_NOT_DUE、MONITORING_ALREADY_COLLECTED、INITIAL_RUN_ALREADY_EXECUTED、SCHEDULE_DISABLED、PLAN_RETIRED）。
/// 名单外的码一律算异常，包括 UNKNOWN 和以后新增的码。
/// </param>
public sealed record AdminMonitoringSkipReason(string Code, long Count, long Tenants, bool Normal);

/// <summary>有异常时隙的租户。</summary>
/// <param name="Tenant">租户。</param>
/// <param name="ProblemSlots">异常时隙数。</param>
/// <param name="TopReason">出现最多的异常原因：被跳过的用原因码，其余用执行结果（overdue、failed、partial_failed、not_collected）；并列时取字典序最小。</param>
public sealed record AdminMonitoringProblemTenant(AdminMonitoringTenantRef Tenant, long ProblemSlots, string TopReason);

/// <summary>时隙列表的一行。</summary>
/// <param name="SlotId">时隙标识。</param>
/// <param name="Tenant">所属租户。</param>
/// <param name="Site">所属品牌。</param>
/// <param name="Schedule">所属计划。</param>
/// <param name="LocalSlotKey">本地时隙键（计划时区）。</param>
/// <param name="TimeZone">计划时区。</param>
/// <param name="Instant">是否为国内平台计划（以及历史的 App、网页端计划）的即时或补采时隙。</param>
/// <param name="CreatedAt">物化时间（UTC）。</param>
/// <param name="Status">时隙原始状态：pending、completed、skipped。</param>
/// <param name="Outcome">执行结果，取值见 <see cref="AdminMonitoringSlotOutcomes"/>。</param>
/// <param name="Problem">是否为异常时隙。</param>
/// <param name="SkipCode">跳过原因码；只有被跳过的时隙有值。</param>
/// <param name="SkipMessage">跳过说明；只有被跳过的时隙有值。</param>
/// <param name="NoteCode">已完成或待处理时隙上的说明码（例如部分目标被裁掉）；不参与异常判定。</param>
/// <param name="NoteMessage">已完成或待处理时隙上的说明。</param>
/// <param name="MissedSlots">物化时累计错过的时隙数。</param>
/// <param name="Run">关联轮次；没有时为空。</param>
public sealed record AdminMonitoringSlotItem(Guid SlotId, AdminMonitoringTenantRef Tenant, AdminMonitoringSiteRef Site,
    AdminMonitoringScheduleRef Schedule, string LocalSlotKey, string TimeZone, bool Instant, DateTimeOffset CreatedAt,
    string Status, string Outcome, bool Problem, string? SkipCode, string? SkipMessage, string? NoteCode, string? NoteMessage,
    int MissedSlots, AdminMonitoringSlotRun? Run);

/// <summary>时隙所属的计划。</summary>
/// <param name="ScheduleId">计划标识。</param>
/// <param name="Name">计划名称。</param>
/// <param name="Kind">计划类型：daily、domestic（国内平台计划）、app、web、custom。</param>
/// <param name="Variant">计划变体：main、domestic（国内平台计划）、custom，以及只出现在历史时隙的 night（凌晨计划）、app（App 计划）、app_evening（App 晚间计划）、web（网页端计划）。</param>
public sealed record AdminMonitoringScheduleRef(Guid ScheduleId, string Name, string Kind, string Variant);

/// <summary>时隙关联的轮次。</summary>
/// <param name="RunId">轮次标识。</param>
/// <param name="Status">轮次状态。</param>
/// <param name="Checks">轮次行上的检测汇总。</param>
public sealed record AdminMonitoringSlotRun(Guid RunId, string Status, AdminMonitoringSlotRunChecks Checks);

/// <summary>时隙关联轮次的检测汇总（轮次行上的汇总列）。</summary>
/// <param name="Total">检测总数。</param>
/// <param name="Succeeded">成功数。</param>
/// <param name="Failed">失败数。</param>
public sealed record AdminMonitoringSlotRunChecks(long Total, long Succeeded, long Failed);

/// <summary>逾期计划列表的一页（逾期最久的在前）。</summary>
/// <param name="Items">本页计划。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminMonitoringOverduePage(IReadOnlyList<AdminMonitoringOverdueSchedule> Items, string? NextCursor);

/// <summary>逾期未生成时隙的计划：已启用，下一个时隙时间早于当前时间 15 分钟以上。</summary>
/// <param name="ScheduleId">计划标识。</param>
/// <param name="Name">计划名称。</param>
/// <param name="Kind">计划类型：daily、domestic（国内平台计划）、app、web、custom。</param>
/// <param name="Variant">计划变体：main、domestic（国内平台计划）、custom，以及只出现在历史时隙的 night（凌晨计划）、app（App 计划）、app_evening（App 晚间计划）、web（网页端计划）。</param>
/// <param name="Tenant">所属租户。</param>
/// <param name="Site">所属品牌。</param>
/// <param name="NextSlotAt">应执行时间（UTC）。</param>
/// <param name="OverdueSeconds">已逾期的秒数（当前时间减应执行时间）。</param>
/// <param name="TimeZone">计划时区。</param>
public sealed record AdminMonitoringOverdueSchedule(Guid ScheduleId, string Name, string Kind, string Variant,
    AdminMonitoringTenantRef Tenant, AdminMonitoringSiteRef Site, DateTimeOffset NextSlotAt, long OverdueSeconds, string TimeZone);
