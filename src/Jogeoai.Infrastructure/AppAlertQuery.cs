using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.AppAdminSql;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 国内平台两个采集渠道（App 与网页端）当前的告警信息（results.md 8.4，另加连续发题前失败的绑定、待批准的绑定与引用合格率过低的平台），按平台的各项都分渠道成行。运营接口的告警视图和 Worker 的每日汇报都调用这里，所以两者同源。
/// 只读、不加锁。先从数据库取一次 UTC_TIMESTAMP(6) 作为数据截止时刻，之后的失联、停止时长和“过去 24 小时”都按它计算。
/// 只读节点、绑定、平台、入口、采集任务、领取记录、设备尝试、结果的判定、审计事件和容量：不读提问、租户名称或品牌名称。
/// 这里只报告，不停用绑定、不暂停平台、不改任何状态。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="capacity">各平台、各渠道的容量视图（与运营接口的容量视图同一个查询）。</param>
public sealed class AppAlertQuery(MySqlDatabase database, IAppCapacityQuery capacity) : IAppAlertQuery
{
    private const string AppChannel = AppChannelDefinition.CollectorChannel;
    private static readonly CycleChannel[] Channels = [CycleChannel.App, CycleChannel.Web];

    /// <inheritdoc />
    public async Task<AppAlertsView> GetAlertsAsync(CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await AppChannelSchema.RequireAsync(c, null, ct);
        var clock = (await QuerySingleAsync(c, null, $"""
            SELECT DATE_FORMAT(x.now, '%Y-%m-%d %H:%i:%s.%f'), {Iso("x.now")} FROM (SELECT UTC_TIMESTAMP(6) AS now) x;
            """, ct))!;
        var now = ("@now", (object)clock[0]);
        const string Now = "CAST(@now AS DATETIME(6))";

        // 1. Active nodes not seen for 15 minutes (or never seen since they were registered).
        var offline = (await QueryRowsAsync(c, null, $"""
                SELECT n.node_id, {Iso(NodeLastActivity)}, GREATEST(0, TIMESTAMPDIFF(SECOND, COALESCE({NodeLastActivity}, n.created_at), {Now}))
                FROM collector_app_nodes n
                {NodeBindingsJoin}
                WHERE n.status = 'active'
                  AND ({NodeLastActivity} IS NULL OR {NodeLastActivity} <= {Now} - INTERVAL {AppDailyReportRules.NodeOfflineMinutes} MINUTE)
                ORDER BY n.node_id;
                """, ct, now))
            .Select(row => new AppOfflineNodeAlert(row[0], ParseIsoOrNull(row[1]), Long(row[2]))).ToArray();

        // 2. Stopped bindings with their reason and how long they have been stopped. A binding waiting for the operator's
        // approval (migration 052) is stored as stopped / disabled_by_operator; it is listed in its own category (8) and
        // not here, so it is not counted twice. Before 052 there is no approval and every stopped binding is listed.
        var approval = await AppChannelSchema.HasBindingApprovalAsync(c, null, ct);
        // 090: the App accounts and the web accounts share the table; every list below covers both and names the channel
        // (12-23-domestic-channel-unify design §10). Before 090 every binding is an App binding.
        var channel = await AppBindingChannelSql.ChannelColumnAsync(c, null, "", ct);
        var channelB = await AppBindingChannelSql.ChannelColumnAsync(c, null, "b", ct);
        var stopped = (await QueryRowsAsync(c, null, $"""
                SELECT BIN_TO_UUID(id), node_id, device_id, platform_code, account_label, stop_reason, {Iso("stopped_at")},
                       GREATEST(0, TIMESTAMPDIFF(SECOND, stopped_at, {Now})), {channel}
                FROM collector_app_bindings WHERE status = 'stopped'{(approval ? " AND approved_at IS NOT NULL" : "")}
                ORDER BY platform_code, node_id, device_id;
                """, ct, now))
            .Select(row => AppContractNames.TryParse<AppBindingStopReason>(row[5], out var reason)
                ? new AppStoppedBindingAlert(Guid.Parse(row[0]), row[1], row[2], row[3], row[4], reason, ParseIso(row[6]), Long(row[7])) { Channel = row[8] }
                : null)
            .OfType<AppStoppedBindingAlert>()
            .OrderBy(alert => PlatformOrder(alert.PlatformCode)).ThenBy(alert => alert.NodeId, StringComparer.Ordinal)
            .ThenBy(alert => alert.DeviceId, StringComparer.Ordinal).ToArray();

        // 3. Paused platforms, and platforms whose entry was found unavailable, on each channel. The seeded "content cannot be read" entry
        // (ernie on the App) is a design decision, not a finding, and would otherwise be reported every day. The web channel is watched from 093 on.
        var routes = await PlatformRouteSchema.IsMigratedAsync(c, null, ct);
        var states = (await QueryRowsAsync(c, null, $"""
                SELECT platform_code, pause_reason, {Iso("paused_at")}, 'app' FROM collector_app_platform_states WHERE paused_at IS NOT NULL
                {(routes ? $"UNION ALL SELECT platform_code, pause_reason, {Iso("paused_at")}, 'web' FROM collector_web_platform_states WHERE paused_at IS NOT NULL" : "")};
                """, ct)).ToDictionary(row => (row[0], row[3]));
        var entries = (await QueryRowsAsync(c, null, $"""
                SELECT platform_code, enabled, COALESCE(unavailable_reason, ''), channel FROM collector_platform_entries
                WHERE channel IN ('{AppChannel}', '{WebChannelDefinition.CollectorChannel}') AND region = 'cn' ORDER BY platform_code, version DESC;
                """, ct)).ToLookup(row => (row[0], row[3]));
        var platforms = new List<AppPlatformAlert>();
        foreach (var engine in AppChannelDefinition.Engines)
            foreach (var kind in routes ? Channels : [CycleChannel.App])
            {
                var code = PlatformRouteRules.ChannelCode(kind);
                var (available, reason) = AppCollectorPoolStore.EntryState([.. entries[(engine, kind.TaskChannel())]]);
                var unavailable = !available && reason != AppUnavailableReasons.ContentUnreadable;
                var paused = states.TryGetValue((engine, code), out var state);
                if (paused || unavailable)
                    platforms.Add(new AppPlatformAlert(engine, paused, paused ? Text(state![1]) : null, paused ? ParseIsoOrNull(state![2]) : null,
                        !available, available ? null : reason) { Channel = PlatformRouteStore.View(kind) });
            }

        // 4. Monitoring tasks determined "not collected" in the last 24 hours, by platform, channel (the one the task ended on) and reason.
        // An administrator's web test run is not monitoring.
        var codes = AppNotCollectedCodes.All;
        var notCollected = (await QueryRowsAsync(c, null, $"""
                SELECT task.platform_code, chk.error_code, COUNT(*), IF(task.channel = '{AppChannel}', 'app', 'web')
                FROM collector_tasks task
                JOIN visibility_checks chk ON chk.id = task.check_id
                WHERE task.channel IN ('{AppChannel}', '{WebChannelDefinition.CollectorChannel}') AND task.status = 'terminal_failed'
                  AND (task.channel = '{AppChannel}' OR chk.provider = '{WebChannelDefinition.Provider}')
                  AND task.completed_at > {Now} - INTERVAL 24 HOUR AND task.completed_at <= {Now}
                  AND chk.status = 'cancelled' AND chk.error_code IN ({string.Join(", ", codes.Select((_, i) => $"@code{i}"))})
                GROUP BY task.platform_code, chk.error_code, task.channel;
                """, ct, [now, .. codes.Select((code, i) => (object)($"@code{i}", code))]))
            .Select(row => new AppNotCollectedCount(row[0], row[1], Long(row[2])) { Channel = row[3] })
            .OrderBy(item => PlatformOrder(item.PlatformCode)).ThenBy(item => item.Channel, StringComparer.Ordinal).ThenBy(item => IndexOf(codes, item.ReasonCode)).ToArray();

        // 5. Leases, accepted results and failure reports of the last 24 hours (the rows of the node protocol are found through the
        // bindings), plus the leases that ran out without a report: for the App an audit event written when the next device takes the
        // task, for the web the device attempts nobody reported on (the event of the Worker's sweep names its channel and is not counted twice).
        var attempts = (await QueryRowsAsync(c, null, $"""
                SELECT b.platform_code, a.event_kind, COUNT(*), {channelB}
                FROM collector_app_bindings b
                JOIN collector_attempts a ON a.app_binding_id = b.id AND a.event_kind IN ('leased', 'accepted', 'failed')
                    AND a.created_at > {Now} - INTERVAL 24 HOUR AND a.created_at <= {Now}
                GROUP BY b.platform_code, a.event_kind, {channelB};
                """, ct, now)).ToDictionary(row => (row[0], row[3], row[1]), row => Long(row[2]));
        var expired = (await QueryRowsAsync(c, null, $"""
                SELECT platform_code, COUNT(*) FROM collector_app_events
                WHERE event_kind = 'lease_expired' AND occurred_at > {Now} - INTERVAL 24 HOUR AND occurred_at <= {Now} AND platform_code IS NOT NULL
                  AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(detail, '$.channel')), 'app') = 'app'
                GROUP BY platform_code;
                """, ct, now)).ToDictionary(row => (row[0], "app"), row => Long(row[1]));
        if (await AppCollectorPoolStore.HasWebNodeAsync(c, null, ct))
            foreach (var row in await QueryRowsAsync(c, null, $"""
                    SELECT b.platform_code, COUNT(*)
                    FROM collector_app_bindings b
                    JOIN collector_app_device_attempts a ON a.binding_id = b.id
                    WHERE b.channel = '{WebChannelDefinition.BindingChannel}' AND a.failed_at IS NULL
                      AND a.leased_at > {Now} - INTERVAL 48 HOUR
                      AND a.lease_until > {Now} - INTERVAL 24 HOUR AND a.lease_until <= {Now}
                      AND NOT EXISTS (SELECT 1 FROM collector_result_submissions s WHERE s.collector_task_id = a.task_id AND s.lease_version = a.lease_version)
                    GROUP BY b.platform_code;
                    """, ct, now))
                expired[(row[0], "web")] = Long(row[1]);
        var activity = AppChannelDefinition.Engines.SelectMany(engine => Channels.Select(PlatformRouteRules.ChannelCode).Select(code =>
            new AppPlatformActivity(engine, attempts.GetValueOrDefault((engine, code, "leased")), attempts.GetValueOrDefault((engine, code, "accepted")),
                attempts.GetValueOrDefault((engine, code, "failed")), expired.GetValueOrDefault((engine, code))) { Channel = code })).ToArray();

        // 6. This week's capacity use, from the same capacity view as the operator endpoint.
        var usage = new List<AppCapacityUsage>();
        foreach (var kind in Channels)
            usage.AddRange((await capacity.GetPlatformCapacitiesAsync(ct, kind))
                .Select(item => new AppCapacityUsage(item, AppDailyReportRules.DemandPercent(item)) { Channel = PlatformRouteRules.ChannelCode(kind) }));
        usage = [.. usage.OrderBy(item => PlatformOrder(item.Capacity.Platform))];

        // 7. Bindings whose most recent attempts all failed before the question was sent (an App whose screen changed keeps
        // leasing and failing; there is no breaker, so this is where it shows). Among the attempts leased in the last 24
        // hours only those with a verdict are looked at: a failure report, a send, or a lease that ran out. An attempt still
        // in flight and not yet sent is skipped, so a binding does not drop off the list each time it takes a task.
        // The attempts table arrives with migration 051; before it there is nothing to report.
        var preSend = !await AppChannelSchema.HasDeviceDispatchAsync(c, null, ct) ? [] : (await QueryRowsAsync(c, null, $"""
                SELECT BIN_TO_UUID(b.id), b.node_id, b.device_id, b.platform_code, b.account_label,
                       MAX(CASE WHEN recent.position = 1 THEN recent.failure_code END), {Iso("MAX(recent.failed_at)")}, MAX({channelB})
                FROM (SELECT binding_id, send_state, failure_code, failed_at,
                             ROW_NUMBER() OVER (PARTITION BY binding_id ORDER BY leased_at DESC, task_id, lease_version DESC) AS position
                      FROM collector_app_device_attempts
                      WHERE leased_at > {Now} - INTERVAL 24 HOUR AND leased_at <= {Now}
                        AND (failed_at IS NOT NULL OR sent_at IS NOT NULL OR lease_until <= {Now})) recent
                JOIN collector_app_bindings b ON b.id = recent.binding_id
                WHERE recent.position <= {AppDailyReportRules.PreSendFailureStreak}
                GROUP BY b.id, b.node_id, b.device_id, b.platform_code, b.account_label
                HAVING COUNT(*) = {AppDailyReportRules.PreSendFailureStreak}
                   AND COALESCE(SUM(recent.send_state = 'not_sent' AND recent.failed_at IS NOT NULL), 0) = {AppDailyReportRules.PreSendFailureStreak}
                ORDER BY b.platform_code, b.node_id, b.device_id;
                """, ct, now))
            .Select(row => new AppPreSendFailureAlert(Guid.Parse(row[0]), row[1], row[2], row[3], row[4], Text(row[5]), ParseIso(row[6])) { Channel = row[7] })
            .OrderBy(alert => PlatformOrder(alert.PlatformCode)).ThenBy(alert => alert.NodeId, StringComparer.Ordinal)
            .ThenBy(alert => alert.DeviceId, StringComparer.Ordinal).ToArray();

        // 8. Bindings waiting for the operator's approval, by node. Their number is bounded by each node's device cap times
        // the number of platforms; an unknown one may mean a leaked node token.
        var pending = !approval ? [] : (await QueryRowsAsync(c, null, $"""
                SELECT BIN_TO_UUID(id), node_id, device_id, platform_code, account_label, {Iso("created_at")}, {channel}
                FROM collector_app_bindings WHERE approved_at IS NULL
                ORDER BY node_id, device_id, platform_code;
                """, ct))
            .Select(row => new AppPendingApprovalBindingAlert(Guid.Parse(row[0]), row[1], row[2], row[3], row[4], ParseIso(row[5])) { Channel = row[6] })
            .OrderBy(alert => alert.NodeId, StringComparer.Ordinal).ThenBy(alert => alert.DeviceId, StringComparer.Ordinal)
            .ThenBy(alert => PlatformOrder(alert.PlatformCode)).ToArray();

        var offlineDevices = !await AppChannelSchema.HasEnrollmentAsync(c, null, ct) ? [] : (await QueryRowsAsync(c, null, $"""
                SELECT n.node_id, n.display_name, d.device_id, {Iso("d.status_changed_at")}, TIMESTAMPDIFF(SECOND, d.status_changed_at, {Now})
                FROM collector_app_devices d JOIN collector_app_nodes n ON n.node_id = d.node_id
                {NodeBindingsJoin}
                WHERE d.online = FALSE AND d.status_changed_at < {Now} - INTERVAL {AppDailyReportRules.NodeOfflineMinutes} MINUTE
                  AND n.status = 'active' AND n.token_hash IS NOT NULL
                  AND {NodeLastActivity} > {Now} - INTERVAL {AppDailyReportRules.NodeOfflineMinutes} MINUTE
                ORDER BY COALESCE(n.display_name, n.node_id), n.node_id, d.device_id;
                """, ct, now)).Select(row => new AppOfflineDeviceAlert(row[0], Text(row[1]), row[2], ParseIso(row[3]), Long(row[4]))).ToArray();

        // 9. Channels whose answers mostly lack the required sources (PRD 6), from the attempts the administrators' metrics count.
        var lowCitations = !routes ? [] : (await PlatformRouteMetricsQuery.ReadAttemptsAsync(c, ct))
            .Where(item => PlatformRouteRules.IsLowCitationRate(item.Value.Qualified, item.Value.Judged))
            .OrderBy(item => PlatformOrder(item.Key.Platform)).ThenBy(item => item.Key.Channel, StringComparer.Ordinal)
            .Select(item => new AppLowCitationAlert(item.Key.Platform, item.Key.Channel, item.Value.Judged, (double)item.Value.Qualified / item.Value.Judged,
                item.Value.NoCitations, item.Value.BelowMinimum)).ToArray();

        var shortages = await WebAccountShortagesAsync(c, routes, ct);

        return new AppAlertsView(ParseIso(clock[1]),
            AppDailyReportRules.HasAlerts(offline, stopped, platforms, notCollected, usage, preSend, pending, offlineDevices, lowCitations, shortages),
            offline, stopped, platforms, notCollected, activity, usage)
        { PreSendFailures = preSend, PendingApprovalBindings = pending, OfflineDevices = offlineDevices, LowCitationRates = lowCitations, WebAccountShortages = shortages };
    }

    // 10. Platforms collected on the web (now, as main or backup channel) with fewer usable web accounts than it takes to ask a daily question
    // of another account each day for three days. Nothing while the web channel or its entry is off. Before 093 there are no routes: the platforms that have any web account.
    private static async Task<AppWebAccountShortageAlert[]> WebAccountShortagesAsync(MySqlConnection c, bool routes, CancellationToken ct)
    {
        if (!await AppCollectorPoolStore.HasWebNodeAsync(c, null, ct)
            || (await CollectionChannelStore.ReadDisabledChannelsAsync(c, null, ct)).Contains(CollectionChannelSwitch.Web)) return [];
        var accounts = (await QueryRowsAsync(c, null, $"""
                SELECT b.platform_code, COALESCE(SUM({WebAccountRotationSql.Usable("b", "n")}), 0)
                FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                WHERE b.channel = '{WebChannelDefinition.BindingChannel}' GROUP BY b.platform_code;
                """, ct)).ToDictionary(row => row[0], row => Int(row[1]), StringComparer.Ordinal);
        var used = accounts.Keys.ToHashSet(StringComparer.Ordinal);
        if (routes)
        {
            var versions = (await PlatformRouteResolver.ReadRoutesAsync(c, null, ct)).ToLookup(route => route.Platform, StringComparer.Ordinal);
            used = [.. AppChannelDefinition.Engines.Where(engine => PlatformRouteRules.EffectiveRoute(versions[engine], DateTimeOffset.UtcNow) is { } route
                && (route.Primary == CycleChannel.Web || route.Backup == CycleChannel.Web))];
        }
        var entries = await QueryRowsAsync(c, null, $"""
            SELECT DISTINCT platform_code FROM collector_platform_entries
            WHERE channel = '{WebChannelDefinition.CollectorChannel}' AND region = 'cn' AND enabled = TRUE;
            """, ct);
        used.IntersectWith(entries.Select(row => row[0]));
        return [.. used.Where(platform => accounts.GetValueOrDefault(platform) < WebAccountRotationRules.MinimumAccounts).OrderBy(PlatformOrder)
            .Select(platform => new AppWebAccountShortageAlert(platform, accounts.GetValueOrDefault(platform), WebAccountRotationRules.MinimumAccounts))];
    }

    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
            if (string.Equals(values[i], value, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }
}
