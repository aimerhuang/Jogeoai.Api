using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.AppAdminSql;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 主备渠道的观察指标（Trellis 12-23-domestic-channel-unify-api，design §10，PRD 5.2）。任务与检测只反映最终渠道，所以分渠道的数字一律从
/// 每次采集尝试（collector_app_device_attempts，一次租约一行）按绑定的渠道计算：转备用后主渠道那次仍计在主渠道。不含管理员测试运行。只读，不加锁。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围，决定各品牌的任务由哪个渠道采集；不提供时没有开放的租户。</param>
public sealed class PlatformRouteMetricsQuery(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null) : IPlatformRouteMetricsQuery
{
    /// <summary>一个平台的一个渠道在统计窗口内的尝试计数。</summary>
    internal sealed record Attempts(long Concluded, long Accepted, long Judged, long Qualified, long NoCitations, long BelowMinimum, long TotalsNotReported,
        long DuplicateSends)
    {
        internal static readonly Attempts None = new(0, 0, 0, 0, 0, 0, 0, 0);
    }

    /// <inheritdoc />
    public async Task<PlatformRouteMetricsView> GetAsync(CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await PlatformRouteSchema.RequireAsync(c, null, ct);
        // The settings as they stand now: what the administrator is looking at, not what the current round still runs on.
        var routes = (await PlatformRouteResolver.ReadRoutesAsync(c, null, ct)).GroupBy(route => route.Platform, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(route => route.Version)!, StringComparer.Ordinal);
        var hours = (await PlatformRouteResolver.ReadSettingsAsync(c, null, ct)).MaxBy(settings => settings.Version)!.SwitchAfterHours;
        var attempts = await ReadAttemptsAsync(c, ct);
        var backups = (await QueryRowsAsync(c, null, BackupSql, ct)).ToLookup(row => row[0], StringComparer.Ordinal);
        var scope = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        var capacities = new Dictionary<CycleChannel, AppCapacityQuery.Snapshot>
        {
            [CycleChannel.App] = await AppCapacityQuery.ReadAsync(c, null, scope, ct),
            [CycleChannel.Web] = await AppCapacityQuery.ReadWebAsync(c, null, ct, scope),
        };
        return new(PlatformRouteRules.MetricsWindowDays, AppChannelDefinition.Engines.Select(platform =>
        {
            var primary = AppCapacityRules.Compute(capacities[routes[platform].Primary].Platforms[platform]);
            var rows = backups[platform].Select(row => (Backup: row[1] == "backup", Reason: row[2], Count: Long(row[3]))).ToArray();
            var total = rows.Sum(row => row.Count);
            var backup = rows.Where(row => row.Backup).Sum(row => row.Count);
            return new PlatformRoutePlatformMetrics(platform, PlatformRouteRules.CapacityBeforeSwitch(primary.WeeklyCapacity, hours),
                capacities.Values.Sum(snapshot => snapshot.Demands.GetValueOrDefault(platform, []).Sum(demand => demand.RoundTasks)),
                new(backup, total, Rate(backup, total), rows.Where(row => row.Backup).OrderByDescending(row => row.Count)
                    .ThenBy(row => row.Reason, StringComparer.Ordinal).Select(row => new PlatformBackupReason(row.Reason, row.Count)).ToArray()),
                [Channel(platform, CycleChannel.App), Channel(platform, CycleChannel.Web)]);
        }).ToArray());

        PlatformRouteChannelMetrics Channel(string platform, CycleChannel channel)
        {
            var row = attempts.GetValueOrDefault((platform, PlatformRouteRules.ChannelCode(channel)), Attempts.None);
            return new(PlatformRouteStore.View(channel), row.Concluded, row.Accepted, Rate(row.Accepted, row.Concluded), row.Judged,
                Rate(row.Qualified, row.Judged), row.NoCitations, row.BelowMinimum, row.TotalsNotReported,
                PlatformRouteRules.IsLowCitationRate(row.Qualified, row.Judged), row.DuplicateSends);
        }
    }

    private static double? Rate(long part, long total) => total == 0 ? null : (double)part / total;

    private static readonly string RunStatuses = string.Join(", ", AdminMonitoringRunStatuses.All.Select(status => $"'{status}'"));

    // A collector's own refusal without any count (a node from before the counts were reported): the answer had too few sources or none at all,
    // nobody can tell which, so it is counted as not reported instead of as "below 80%".
    private const string UncountedSql = "(a.citation_basis <=> 'collector' AND a.citation_verdict <=> 'below_minimum' AND a.citations_displayed IS NULL)";

    // An administrator's web test run can be collected for 24 hours (DomesticCollectorStore writes that deadline).
    private const int TestRunMaxDays = 2;

    // The tasks created by the main / backup settings in the window. From the runs of the window (ix_visibility_runs_status_created_at) to their
    // tasks: collector_tasks has no index by creation time.
    internal static readonly string BackupSql = $"""
        SELECT task.platform_code, task.route_role, COALESCE(task.route_reason, ''), COUNT(*)
        FROM visibility_runs r FORCE INDEX (ix_visibility_runs_status_created_at)
        STRAIGHT_JOIN collector_tasks task ON task.run_id = r.id
        WHERE r.status IN ({RunStatuses})
          AND r.created_at >= UTC_TIMESTAMP(6) - INTERVAL {PlatformRouteRules.MetricsWindowDays} DAY AND task.route_version IS NOT NULL
        GROUP BY task.platform_code, task.route_role, COALESCE(task.route_reason, '');
        """;

    /// <summary>
    /// 近 <see cref="PlatformRouteRules.MetricsWindowDays"/> 天各「平台 + 渠道」的尝试计数；没有尝试的不在结果里。告警与后台指标共用。需要迁移 093。
    /// </summary>
    internal static async Task<IReadOnlyDictionary<(string Platform, string Channel), Attempts>> ReadAttemptsAsync(MySqlConnection c, CancellationToken ct)
    {
        var bindings = (await QueryRowsAsync(c, null, "SELECT BIN_TO_UUID(id) FROM collector_app_bindings;", ct)).Select(row => row[0]).ToArray();
        if (bindings.Length == 0) return new Dictionary<(string, string), Attempts>();
        return (await QueryRowsAsync(c, null, AttemptsSql(bindings.Length), ct, [.. bindings.Select((id, i) => (object)($"@b{i}", id))]))
            .ToDictionary(row => (row[0], row[1]), row => new Attempts(Long(row[2]), Long(row[3]), Long(row[4]), Long(row[5]), Long(row[6]), Long(row[7]),
                Long(row[8]), Long(row[9])));
    }

    /// <summary>
    /// 尝试计数的语句。绑定逐个列出，使 ix_app_device_binding_leased (binding_id, leased_at) 只读窗口内的部分；先按任务合并，才能数出同一任务的重复发题。
    /// 测试运行很少，先从运行找出它们的任务再排除，不必为每次尝试读任务与检测；窗口内的尝试只会属于窗口前 <see cref="TestRunMaxDays"/> 天以来发起的测试运行。
    /// </summary>
    internal static string AttemptsSql(int bindings) => $"""
        SELECT x.platform_code, x.channel, SUM(x.concluded), SUM(x.accepted), SUM(x.judged), SUM(x.qualified), SUM(x.without), SUM(x.below),
               SUM(x.unreported), SUM(GREATEST(x.sent - 1, 0))
        FROM (
            SELECT b.platform_code, b.channel, a.task_id,
                   SUM(a.failed_at IS NOT NULL OR a.lease_until <= UTC_TIMESTAMP(6) OR done.id IS NOT NULL) AS concluded, SUM(done.id IS NOT NULL) AS accepted,
                   SUM(a.citation_verdict IS NOT NULL) AS judged, COALESCE(SUM(a.citation_verdict = 'qualified'), 0) AS qualified,
                   COALESCE(SUM(a.citation_verdict = 'none'), 0) AS without, COALESCE(SUM(a.citation_verdict = 'below_minimum' AND NOT {UncountedSql}), 0) AS below,
                   COALESCE(SUM(a.citation_basis = 'submitted_partial' OR {UncountedSql}), 0) AS unreported,
                   CAST(SUM(a.sent_at IS NOT NULL OR COALESCE(a.send_state, '') IN ('sent', 'unknown')) AS SIGNED) AS sent
            FROM collector_app_device_attempts a FORCE INDEX (ix_app_device_binding_leased)
            JOIN collector_app_bindings b ON b.id = a.binding_id
            LEFT JOIN collector_result_submissions done
              ON done.collector_task_id = a.task_id AND done.lease_version = a.lease_version AND done.disposition = 'accepted'
            WHERE a.binding_id IN ({string.Join(", ", Enumerable.Range(0, bindings).Select(i => $"UUID_TO_BIN(@b{i})"))})
              AND a.leased_at >= UTC_TIMESTAMP(6) - INTERVAL {PlatformRouteRules.MetricsWindowDays} DAY
              AND a.task_id NOT IN (
                SELECT test.id FROM visibility_runs r FORCE INDEX (ix_visibility_runs_status_created_at)
                JOIN run_engines te ON te.run_id = r.id AND te.provider = '{MonitoringProviders.DomesticWebProvider}'
                JOIN collector_tasks test ON test.run_id = r.id
                WHERE r.status IN ({RunStatuses}) AND r.created_at >= UTC_TIMESTAMP(6) - INTERVAL {PlatformRouteRules.MetricsWindowDays + TestRunMaxDays} DAY)
            GROUP BY b.platform_code, b.channel, a.task_id
        ) x
        GROUP BY x.platform_code, x.channel;
        """;
}
