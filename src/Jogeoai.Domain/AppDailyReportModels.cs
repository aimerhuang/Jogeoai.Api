using System.Globalization;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>失联的 App 采集节点：状态为 active，超过 15 分钟没有出现（或登记后从未出现）。</summary>
/// <param name="NodeId">节点标识。</param>
/// <param name="LastActivityAt">节点最近一次出现的时间（它的绑定上报，以及它任一绑定的领取、失败上报、结果提交中最晚的一次）；从未出现时为空。</param>
/// <param name="OfflineSeconds">失联了多少秒：从最近一次出现（从未出现时从登记时间）算到数据截止时刻。</param>
public sealed record AppOfflineNodeAlert(string NodeId, DateTimeOffset? LastActivityAt, long OfflineSeconds);

/// <summary>持续掉线超过 15 分钟且终端仍有上报的模拟器。</summary>
/// <param name="NodeId">采集终端标识。</param>
/// <param name="NodeName">采集终端名称。</param>
/// <param name="DeviceId">模拟器标识。</param>
/// <param name="OfflineSince">本次掉线开始时间。</param>
/// <param name="OfflineSeconds">截至汇报时持续掉线的秒数。</param>
public sealed record AppOfflineDeviceAlert(string NodeId, string? NodeName, string DeviceId, [property: AppUtcTimestamp] DateTimeOffset OfflineSince, long OfflineSeconds);

/// <summary>停止的绑定（App 账号或网页端账号；已被运营批准过的；待批准的绑定见 <see cref="AppPendingApprovalBindingAlert"/>）。只含节点、设备、平台和账号代号，不含任何账号凭证。</summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="NodeId">所属节点。</param>
/// <param name="DeviceId">设备标识（AVD 名称）。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="AccountLabel">账号代号。</param>
/// <param name="StopReason">停止原因。</param>
/// <param name="StoppedAt">进入停止状态的时间。</param>
/// <param name="StoppedSeconds">停止了多少秒（算到数据截止时刻）。</param>
public sealed record AppStoppedBindingAlert(Guid BindingId, string NodeId, string DeviceId, string PlatformCode, string AccountLabel,
    AppBindingStopReason StopReason, DateTimeOffset StoppedAt, long StoppedSeconds)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>
/// 待批准的绑定（App 账号或网页端账号）：采集节点新登记、还没有被运营批准过。批准之前它不能领取任务，它的失败上报不写事件、不计入平台熔断。
/// 核对这台设备和账号确实是自己加的之后，调用恢复接口（POST bindings/{bindingId}/resume）批准；不认识的绑定可能意味着节点令牌泄露。
/// 只含节点、设备、平台和账号代号。
/// </summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="NodeId">所属节点。</param>
/// <param name="DeviceId">设备标识（AVD 名称）。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="AccountLabel">账号代号。</param>
/// <param name="RegisteredAt">节点第一次上报这条绑定的时间。</param>
public sealed record AppPendingApprovalBindingAlert(Guid BindingId, string NodeId, string DeviceId, string PlatformCode, string AccountLabel,
    DateTimeOffset RegisteredAt)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>一个渠道上被暂停或入口不可用的平台，每个「平台 + 渠道」一行。入口种子即为停用、原因是 APP_CONTENT_UNREADABLE 的平台（文心一言）不在这里。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Paused">平台是否被暂停。</param>
/// <param name="PauseReason">暂停原因：operator_paused 或 verification_breaker；未暂停时为空。</param>
/// <param name="PausedAt">暂停的时间；未暂停时为空。</param>
/// <param name="Unavailable">平台在该渠道上的入口是否不可用。</param>
/// <param name="UnavailableReason">入口不可用的原因码；可用时为空。</param>
public sealed record AppPlatformAlert(string PlatformCode, bool Paused, string? PauseReason, DateTimeOffset? PausedAt, bool Unavailable,
    string? UnavailableReason)
{
    /// <summary>渠道；加入网页端之前存档的汇报读作 app。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public PlatformRouteChannel Channel { get; init; } = PlatformRouteChannel.App;
}

/// <summary>过去 24 小时内被判定为未采集的监控任务数（一个平台、一个渠道、一个原因一行）；渠道是任务最终使用的渠道。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="ReasonCode">未采集原因码（APP_NOT_COLLECTED_*）。</param>
/// <param name="Count">任务数。</param>
public sealed record AppNotCollectedCount(string PlatformCode, string ReasonCode, long Count)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>一个平台在一个渠道上过去 24 小时的领取、成功与失败次数。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Leases">领取到任务的次数。</param>
/// <param name="Successes">结果被接受的次数。</param>
/// <param name="Failures">采集器带着任务上报的分类失败次数（不带任务的 probe 失败不写领取记录，不计在这里）。</param>
/// <param name="LeaseExpirations">租约过期、既没有结果也没有失败上报的次数；App 在任务重新领取时才记下，网页端在租约到期时即计入。</param>
public sealed record AppPlatformActivity(string PlatformCode, long Leases, long Successes, long Failures, long LeaseExpirations)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>一个平台在一个渠道上本周的容量占用。</summary>
/// <param name="Capacity">平台的周容量视图（design 6.5，与运营接口的容量视图相同）。</param>
/// <param name="DemandPercent">周需求占周容量的百分比（四舍五入为整数）；周容量为 0 时为空。</param>
public sealed record AppCapacityUsage(AppPlatformCapacity Capacity, int? DemandPercent)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>
/// 最近连续在发题前失败的绑定（App 账号或网页端账号）：过去 24 小时里它最近 <see cref="AppDailyReportRules.PreSendFailureStreak"/> 次已有结论的尝试都在发题前失败
/// （例如 App 界面改版后认不出发送界面）。没有自动熔断：这一项只是提示，不会停用绑定、暂停平台或改变任何状态；
/// 这些任务已经逐条转给其他设备。只含节点、设备、平台、账号代号和失败码。
/// </summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="NodeId">所属节点。</param>
/// <param name="DeviceId">设备标识（AVD 名称）。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="AccountLabel">账号代号。</param>
/// <param name="LastFailureCode">最近一次发题前失败的失败码。</param>
/// <param name="LastFailedAt">最近一次发题前失败的上报时间。</param>
public sealed record AppPreSendFailureAlert(Guid BindingId, string NodeId, string DeviceId, string PlatformCode, string AccountLabel,
    string? LastFailureCode, DateTimeOffset LastFailedAt)
{
    /// <summary>渠道：app 或 web；加入网页端之前存档的汇报读作 app。</summary>
    public string Channel { get; init; } = "app";
}

/// <summary>引用合格率过低的一个「平台 + 渠道」（Trellis 12-23-domestic-channel-unify，PRD 6）：近 7 天合格率低于 50%，且至少有 10 次引用判定。只提示，不自动切换渠道。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Channel">渠道：app 或 web。</param>
/// <param name="Judged">有引用判定的尝试数。</param>
/// <param name="CitationRate">引用合格率，0–1。</param>
/// <param name="NoCitations">没有引用来源的尝试数。</param>
/// <param name="BelowMinimum">可用来源不足 80% 的尝试数。</param>
public sealed record AppLowCitationAlert(string PlatformCode, string Channel, long Judged, double CitationRate, long NoCitations, long BelowMinimum);

/// <summary>可用网页账号不足的一个平台（Trellis 12-29-web-account-pool-rotation）。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Usable">可用的网页账号数：已批准、没有需要人工处理的停止，也不在冷却中；暂时离线的也算。</param>
/// <param name="Required">建议的最少账号数。</param>
public sealed record AppWebAccountShortageAlert(string PlatformCode, int Usable, int Required);

/// <summary>
/// 国内平台两个采集渠道（App 与网页端）当前的告警信息（results.md 8.4 的六项，加上连续发题前失败的绑定、待批准的绑定、掉线的模拟器与引用合格率过低的平台），
/// 按平台的各项都分渠道成行。运营接口的告警视图与每日汇报读同一个查询。
/// 只含节点、设备、平台、账号代号和计数：不含提问原文、租户名称、品牌名称或任何账号凭证。
/// </summary>
/// <param name="AsOf">数据截止时刻（数据库的 UTC 时间）；失联时长、停止时长和“过去 24 小时”都按它计算。</param>
/// <param name="HasAlerts">是否有告警：有失联节点、停止的绑定、暂停或不可用的平台、过去 24 小时有未采集的任务、有平台预计排不到、有绑定连续在发题前失败、有待批准的绑定、有掉线的模拟器，或者有引用合格率过低的平台。</param>
/// <param name="OfflineNodes">失联的节点（超过 15 分钟没有出现）及失联时长，按节点标识排序。</param>
/// <param name="StoppedBindings">停止的绑定及原因、停止了多久，按平台、节点、设备排序。不含待批准的绑定（它们单独列在 pendingApprovalBindings 里）。</param>
/// <param name="Platforms">被暂停或判定不可用的平台，按平台顺序。</param>
/// <param name="NotCollectedLast24Hours">过去 24 小时内未采集的任务数，按平台和原因分列。</param>
/// <param name="ActivityLast24Hours">过去 24 小时的领取、成功、失败次数，每个已知平台的每个渠道一行（先 App 后网页端）。</param>
/// <param name="Capacity">各平台本周的容量占用，每个已知平台的每个渠道一行（先 App 后网页端）。</param>
public sealed record AppAlertsView(DateTimeOffset AsOf, bool HasAlerts, IReadOnlyList<AppOfflineNodeAlert> OfflineNodes,
    IReadOnlyList<AppStoppedBindingAlert> StoppedBindings, IReadOnlyList<AppPlatformAlert> Platforms,
    IReadOnlyList<AppNotCollectedCount> NotCollectedLast24Hours, IReadOnlyList<AppPlatformActivity> ActivityLast24Hours,
    IReadOnlyList<AppCapacityUsage> Capacity)
{
    /// <summary>
    /// 最近连续在发题前失败的绑定，按平台、节点、设备排序；没有时为空数组（这一项加入之前存档的汇报里也是空数组）。
    /// 只是提示：不会因此停用绑定或暂停平台。
    /// </summary>
    public IReadOnlyList<AppPreSendFailureAlert> PreSendFailures { get; init; } = [];

    /// <summary>
    /// 待批准的绑定，按节点、设备、平台排序；没有时为空数组（这一项加入之前存档的汇报里也是空数组）。
    /// 它们不出现在 stoppedBindings 里。数量受每个节点的设备上限 × 平台数限制。
    /// </summary>
    public IReadOnlyList<AppPendingApprovalBindingAlert> PendingApprovalBindings { get; init; } = [];

    /// <summary>持续掉线超过 15 分钟的模拟器；失联终端下的设备不重复列出，旧汇报读作空数组。</summary>
    public IReadOnlyList<AppOfflineDeviceAlert> OfflineDevices { get; init; } = [];

    /// <summary>近 7 天引用合格率过低的平台与渠道；没有时为空数组（这一项加入之前存档的汇报、未执行迁移 093 时也是空数组）。只提示，不自动切换渠道。</summary>
    public IReadOnlyList<AppLowCitationAlert> LowCitationRates { get; init; } = [];

    /// <summary>
    /// 可用网页账号不足的平台：同一账号 3 个自然日内不重复回答同一条提问，少于 3 个时每天采集的提问会有轮不到账号的一天。
    /// 只列此刻由网页端采集（主渠道或备用渠道）的平台；没有时为空数组（这一项加入之前存档的汇报里也是空数组）。只提示，不停止采集。
    /// </summary>
    public IReadOnlyList<AppWebAccountShortageAlert> WebAccountShortages { get; init; } = [];
}

/// <summary>每日告警汇报的历史列表中的一项（不含内容）。</summary>
/// <param name="Id">汇报标识。</param>
/// <param name="ReportDate">汇报日期（Asia/Shanghai 本地日期），每天一份。</param>
/// <param name="GeneratedAt">生成时间。</param>
/// <param name="HasAlerts">生成时是否有告警。</param>
/// <param name="DeliveryStatus">发送状态；首期只有 not_configured（只存档，不发送）。</param>
/// <param name="SentAt">发送时间；未发送时为空。</param>
/// <param name="SendError">发送失败的原因；没有失败时为空。</param>
public sealed record AppDailyReportItem(Guid Id, DateOnly ReportDate, DateTimeOffset GeneratedAt, bool HasAlerts,
    AppDailyReportDeliveryStatus DeliveryStatus, DateTimeOffset? SentAt, string? SendError);

/// <summary>一份每日告警汇报：生成时的告警信息与据此写成的正文。</summary>
/// <param name="Id">汇报标识。</param>
/// <param name="ReportDate">汇报日期（Asia/Shanghai 本地日期）。</param>
/// <param name="GeneratedAt">生成时间。</param>
/// <param name="HasAlerts">是否有告警。</param>
/// <param name="DeliveryStatus">发送状态；首期只有 not_configured。</param>
/// <param name="SentAt">发送时间；未发送时为空。</param>
/// <param name="SendError">发送失败的原因；没有失败时为空。</param>
/// <param name="Alerts">生成时的告警信息，与运营接口的告警视图同一形状。</param>
/// <param name="Body">中文正文；没有告警时写明“无告警”。</param>
public sealed record AppDailyReportView(Guid Id, DateOnly ReportDate, DateTimeOffset GeneratedAt, bool HasAlerts,
    AppDailyReportDeliveryStatus DeliveryStatus, DateTimeOffset? SentAt, string? SendError, AppAlertsView Alerts, string Body);

/// <summary>一次生成每日汇报的结果。</summary>
/// <param name="Created">true 表示这次新生成了一份；false 表示这一天已经有了，返回的是已有的那一份。</param>
/// <param name="Report">这一天的汇报。</param>
public sealed record AppDailyReportGeneration(bool Created, AppDailyReportView Report);

/// <summary>一次发送每日汇报的结果。</summary>
/// <param name="Status">发送状态；没有配置发送渠道时为 not_configured。</param>
/// <param name="Error">发送失败的原因；其余情况为空。</param>
public sealed record AppDailyReportDelivery(AppDailyReportDeliveryStatus Status, string? Error = null);

/// <summary>每日告警汇报的纯规则（results.md 8.4）：何时到期、何时算有告警、正文的写法。不访问数据库。</summary>
public static class AppDailyReportRules
{
    /// <summary>节点超过这么多分钟没有出现视为失联；与绑定的离线判定（<see cref="AppPoolRules.BindingOfflineMinutes"/>）相同。</summary>
    public const int NodeOfflineMinutes = AppPoolRules.BindingOfflineMinutes;

    /// <summary>
    /// 一个绑定最近连续多少次已有结论的尝试都在发题前失败时，在告警信息里列出它。没有自动熔断，这个数只决定何时提示。
    /// </summary>
    public const int PreSendFailureStreak = 3;

    /// <summary>默认的生成时刻（本地时间）。</summary>
    public static readonly TimeOnly DefaultLocalTime = new(9, 30);

    /// <summary>默认的时区。</summary>
    public const string DefaultTimeZone = "Asia/Shanghai";

    /// <summary>正文的最大字符数（body 列是 TEXT，65 535 字节；按每个汉字 3 字节留出余量）。超过时从末尾截断并注明。</summary>
    public const int MaxBodyCharacters = 20_000;

    /// <summary>汇报内容（summary 列）的字节上限，与迁移 049 的 CHECK 相同。</summary>
    public const int MaxSummaryBytes = 262_144;

    /// <summary>
    /// 现在是否该生成某一天的汇报：本地时间（<paramref name="zone"/>）已到 <paramref name="localTime"/> 时返回本地的今天，否则返回空。
    /// 只返回“今天”：进程在生成时刻之后启动也会补上当天的那一份；更早漏掉的日子不补。
    /// </summary>
    /// <param name="nowUtc">当前时刻。</param>
    /// <param name="zone">本地时区。</param>
    /// <param name="localTime">每天的生成时刻（本地时间）。</param>
    public static DateOnly? DueDate(DateTimeOffset nowUtc, TimeZoneInfo zone, TimeOnly localTime)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        return TimeOnly.FromDateTime(local.DateTime) >= localTime ? DateOnly.FromDateTime(local.DateTime) : null;
    }

    /// <summary>是否有告警：任一列表非空（含待批准的绑定）、过去 24 小时有未采集的任务，或者有平台预计排不到。领取、成功、失败次数只是统计，不算告警。</summary>
    /// <param name="offline">失联的节点。</param>
    /// <param name="stopped">停止的绑定。</param>
    /// <param name="platforms">暂停或不可用的平台。</param>
    /// <param name="notCollected">过去 24 小时的未采集数。</param>
    /// <param name="capacity">容量占用。</param>
    /// <param name="preSendFailures">最近连续在发题前失败的绑定。</param>
    /// <param name="pendingApproval">待批准的绑定；不提供时按没有处理。</param>
    /// <param name="offlineDevices">掉线超过 15 分钟且终端仍有活动的模拟器。</param>
    /// <param name="lowCitationRates">近 7 天引用合格率过低的平台与渠道。</param>
    /// <param name="webAccountShortages">可用网页账号不足的平台。</param>
    public static bool HasAlerts(IReadOnlyCollection<AppOfflineNodeAlert> offline, IReadOnlyCollection<AppStoppedBindingAlert> stopped,
        IReadOnlyCollection<AppPlatformAlert> platforms, IEnumerable<AppNotCollectedCount> notCollected, IEnumerable<AppCapacityUsage> capacity,
        IReadOnlyCollection<AppPreSendFailureAlert> preSendFailures, IReadOnlyCollection<AppPendingApprovalBindingAlert>? pendingApproval = null,
        IReadOnlyCollection<AppOfflineDeviceAlert>? offlineDevices = null, IReadOnlyCollection<AppLowCitationAlert>? lowCitationRates = null,
        IReadOnlyCollection<AppWebAccountShortageAlert>? webAccountShortages = null)
        => offline.Count > 0 || stopped.Count > 0 || platforms.Count > 0 || notCollected.Any(item => item.Count > 0)
           || capacity.Any(item => item.Capacity.ExpectedUncollected > 0) || preSendFailures.Count > 0 || pendingApproval is { Count: > 0 }
           || offlineDevices is { Count: > 0 } || lowCitationRates is { Count: > 0 }
           || webAccountShortages is { Count: > 0 };

    /// <summary>周需求占周容量的百分比（四舍五入为整数）；周容量不大于 0 时为空。</summary>
    /// <param name="capacity">平台的容量视图。</param>
    public static int? DemandPercent(AppPlatformCapacity capacity)
        => capacity.WeeklyCapacity <= 0 ? null
            : (int)Math.Min(int.MaxValue, Math.Round(100m * capacity.WeeklyDemand / capacity.WeeklyCapacity, MidpointRounding.AwayFromZero));

    /// <summary>
    /// 汇报的中文正文。只用告警信息里的节点、设备、平台、账号代号、原因码和计数，没有提问原文、租户名称或品牌名称。
    /// 没有告警时第一段写明“无告警”。超过 <see cref="MaxBodyCharacters"/> 时从末尾截断并注明。
    /// </summary>
    /// <param name="reportDate">汇报日期。</param>
    /// <param name="alerts">告警信息。</param>
    public static string Render(DateOnly reportDate, AppAlertsView alerts)
    {
        ArgumentNullException.ThrowIfNull(alerts);
        var text = new StringBuilder();
        text.Append("采集渠道每日汇报：").AppendLine(reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        text.Append("数据截至：").Append(Utc(alerts.AsOf)).AppendLine("（UTC）");
        if (!alerts.HasAlerts) text.AppendLine("结论：无告警。");
        else
        {
            var parts = new List<string>();
            if (alerts.OfflineNodes.Count > 0) parts.Add($"失联节点 {alerts.OfflineNodes.Count} 个");
            if (alerts.StoppedBindings.Count > 0) parts.Add($"停止的绑定 {alerts.StoppedBindings.Count} 条");
            if (alerts.Platforms.Count > 0) parts.Add($"暂停或不可用的平台 {alerts.Platforms.Count} 个");
            var notCollected = alerts.NotCollectedLast24Hours.Sum(item => item.Count);
            if (notCollected > 0) parts.Add($"过去 24 小时未采集 {notCollected} 条");
            var shortPlatforms = alerts.Capacity.Count(item => item.Capacity.ExpectedUncollected > 0);
            if (shortPlatforms > 0) parts.Add($"预计排不到的平台 {shortPlatforms} 个");
            if (alerts.PreSendFailures.Count > 0) parts.Add($"连续发题前失败的绑定 {alerts.PreSendFailures.Count} 条");
            if (alerts.OfflineDevices.Count > 0) parts.Add($"掉线的模拟器 {alerts.OfflineDevices.Count} 台");
            if (alerts.PendingApprovalBindings.Count > 0) parts.Add($"待批准的绑定 {alerts.PendingApprovalBindings.Count} 条");
            if (alerts.LowCitationRates.Count > 0) parts.Add($"引用合格率过低的平台 {alerts.LowCitationRates.Count} 个");
            if (alerts.WebAccountShortages.Count > 0) parts.Add($"网页账号不足的平台 {alerts.WebAccountShortages.Count} 个");
            text.Append("结论：有告警（").Append(string.Join("，", parts)).AppendLine("）。");
        }

        text.AppendLine().AppendLine($"一、失联的节点（超过 {NodeOfflineMinutes} 分钟没有出现）");
        if (alerts.OfflineNodes.Count == 0) text.AppendLine("  无");
        foreach (var node in alerts.OfflineNodes)
            text.Append("  - ").Append(node.NodeId).Append("：最近出现 ")
                .Append(node.LastActivityAt is { } seen ? Utc(seen) : "从未出现").Append("，已失联 ").AppendLine(Duration(node.OfflineSeconds));

        text.AppendLine().AppendLine("二、停止的绑定");
        if (alerts.StoppedBindings.Count == 0) text.AppendLine("  无");
        foreach (var binding in alerts.StoppedBindings)
            text.Append("  - ").Append(Platform(binding.PlatformCode, binding.Channel)).Append(' ').Append(binding.NodeId).Append(" / ").Append(binding.DeviceId)
                .Append(" / ").Append(binding.AccountLabel).Append("：").Append(AppContractNames.ToStorage(binding.StopReason))
                .Append("，已停止 ").AppendLine(Duration(binding.StoppedSeconds));

        text.AppendLine().AppendLine("三、被暂停或判定不可用的平台");
        if (alerts.Platforms.Count == 0) text.AppendLine("  无");
        foreach (var platform in alerts.Platforms)
        {
            var states = new List<string>();
            if (platform.Paused) states.Add($"已暂停（{platform.PauseReason}）");
            if (platform.Unavailable) states.Add($"入口不可用（{platform.UnavailableReason ?? "未注明原因"}）");
            text.Append("  - ").Append(Platform(platform.PlatformCode, platform.Channel == PlatformRouteChannel.Web ? "web" : "app")).Append("：").AppendLine(string.Join("，", states));
        }

        text.AppendLine().AppendLine("四、过去 24 小时未采集的任务");
        if (!alerts.NotCollectedLast24Hours.Any(item => item.Count > 0)) text.AppendLine("  无");
        foreach (var item in alerts.NotCollectedLast24Hours.Where(item => item.Count > 0))
            text.Append("  - ").Append(Platform(item.PlatformCode, item.Channel)).Append("：").Append(item.ReasonCode).Append(' ').AppendLine(Count(item.Count));

        text.AppendLine().AppendLine("五、过去 24 小时的领取 / 成功 / 失败");
        foreach (var item in alerts.ActivityLast24Hours)
            text.Append("  - ").Append(Platform(item.PlatformCode, item.Channel)).Append("：领取 ").Append(Count(item.Leases)).Append("，成功 ")
                .Append(Count(item.Successes)).Append("，失败 ").Append(Count(item.Failures)).Append("，租约过期 ")
                .AppendLine(Count(item.LeaseExpirations));

        text.AppendLine().AppendLine("六、本周容量占用");
        foreach (var item in alerts.Capacity)
        {
            var capacity = item.Capacity;
            text.Append("  - ").Append(Platform(capacity.Platform, item.Channel)).Append("：");
            if (!capacity.Available) text.Append("入口不可用，");
            text.Append("需求 ").Append(Count(capacity.WeeklyDemand)).Append(" / 容量 ").Append(Count(capacity.WeeklyCapacity))
                .Append(item.DemandPercent is { } percent ? $"（{percent}%）" : "").Append("，可用绑定 ").Append(capacity.ActiveBindings)
                .Append("，预计排不到 ").AppendLine(Count(capacity.ExpectedUncollected));
        }

        text.AppendLine().AppendLine($"七、连续发题前失败的绑定（最近 {PreSendFailureStreak} 次尝试都在发题前失败；只提示，不自动停用）");
        if (alerts.PreSendFailures.Count == 0) text.AppendLine("  无");
        foreach (var binding in alerts.PreSendFailures)
            text.Append("  - ").Append(Platform(binding.PlatformCode, binding.Channel)).Append(' ').Append(binding.NodeId).Append(" / ").Append(binding.DeviceId)
                .Append(" / ").Append(binding.AccountLabel).Append("：最近一次 ").Append(binding.LastFailureCode ?? "未注明失败码")
                .Append("，").AppendLine(Utc(binding.LastFailedAt));

        text.AppendLine().AppendLine("八、待批准的绑定（新登记，批准前不能领取任务；核对后在后台调用恢复接口批准）");
        if (alerts.PendingApprovalBindings.Count == 0) text.AppendLine("  无");
        foreach (var binding in alerts.PendingApprovalBindings)
            text.Append("  - ").Append(binding.NodeId).Append(" / ").Append(binding.DeviceId).Append(" / ").Append(Platform(binding.PlatformCode, binding.Channel))
                .Append(" / ").Append(binding.AccountLabel).Append("：登记于 ").AppendLine(Utc(binding.RegisteredAt));

        text.AppendLine().AppendLine($"九、掉线的模拟器（超过 {NodeOfflineMinutes} 分钟）");
        if (alerts.OfflineDevices.Count == 0) text.AppendLine("  无");
        foreach (var device in alerts.OfflineDevices)
            text.Append("  - ").Append(device.NodeName ?? device.NodeId).Append(" / ").Append(device.DeviceId)
                .Append("，自 ").Append(Utc(device.OfflineSince)).Append(" 起掉线 ").Append(device.OfflineSeconds).AppendLine(" 秒");

        text.AppendLine().AppendLine($"十、引用合格率过低的平台（近 {PlatformRouteRules.MetricsWindowDays} 天低于 {PlatformRouteRules.LowCitationRate:P0}；只提示，不自动切换渠道）");
        if (alerts.LowCitationRates.Count == 0) text.AppendLine("  无");
        foreach (var item in alerts.LowCitationRates)
            text.Append("  - ").Append(Platform(item.PlatformCode, item.Channel)).Append("：合格率 ")
                .Append(Math.Round(item.CitationRate * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)).Append("%（判定 ")
                .Append(Count(item.Judged)).Append(" 次，无引用 ").Append(Count(item.NoCitations)).Append("，不足 80% ").Append(Count(item.BelowMinimum)).AppendLine("）");

        text.AppendLine().AppendLine($"十一、网页账号不足的平台（同一账号 {WebAccountRotationRules.WindowDays} 天内不重复回答同一条提问，每天采集至少需要 {WebAccountRotationRules.MinimumAccounts} 个可用账号；只提示）");
        if (alerts.WebAccountShortages.Count == 0) text.AppendLine("  无");
        foreach (var item in alerts.WebAccountShortages)
            text.Append("  - ").Append(Platform(item.PlatformCode, PlatformRouteRules.ChannelCode(CycleChannel.Web))).Append("：可用 ").Append(Count(item.Usable))
                .Append(" 个，建议至少 ").Append(Count(item.Required)).AppendLine(" 个");

        var body = text.ToString();
        const string truncated = "\n……（正文过长，已截断；完整内容见汇报的告警信息）";
        return body.Length <= MaxBodyCharacters ? body : body[..(MaxBodyCharacters - truncated.Length)] + truncated;
    }

    private static string Platform(string code, string channel)
        => (AppChannelDefinition.TryGetPlatform(code) is { } platform ? $"{platform.DisplayName}（{platform.Code}）" : code)
            + (channel == PlatformRouteRules.ChannelCode(CycleChannel.Web) ? " 网页端" : " App");

    private static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>把秒数写成“x 天 y 小时 z 分钟”（不足一分钟写“不到 1 分钟”）。</summary>
    /// <param name="seconds">秒数；负数按 0 计。</param>
    public static string Duration(long seconds)
    {
        seconds = Math.Max(0, seconds);
        if (seconds < 60) return "不到 1 分钟";
        var (days, hours, minutes) = (seconds / 86_400, seconds % 86_400 / 3_600, seconds % 3_600 / 60);
        var parts = new List<string>();
        if (days > 0) parts.Add($"{days} 天");
        if (hours > 0) parts.Add($"{hours} 小时");
        if (minutes > 0) parts.Add($"{minutes} 分钟");
        return string.Join(" ", parts);
    }
}
