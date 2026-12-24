using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AdminMonitoringStore
{
    /// <inheritdoc />
    public async Task<AdminMonitoringOverview> GetOverviewAsync(AdminMonitoringOverviewQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Now();
        var part = AdminMonitoringRules.NormalizePart(query.Part);
        // window 在 part=live 时也校验，参数错误不随 part 变化。
        var range = AdminMonitoringRules.ResolveWindow(query.Window, now);
        var include = query.IncludeSystemTenants;
        var scope = new AdminMonitoringReadScope(ExcludeSystemTenants: !include);
        var flag = include ? "1" : "0";

        var live = await cache.GetAsync($"live|{flag}", "", AdminMonitoringRules.LiveCacheDuration,
            () => ReadLiveAsync(scope, CancellationToken.None), cancellationToken);
        AdminMonitoringWindowSummary? window = null;
        if (part == AdminMonitoringParts.All)
        {
            // today 的范围跨过北京时间 0 点会变：把起点当作戳，范围对不上视为未命中。滚动窗口在有效期内直接复用。
            var stamp = range.Window == AdminMonitoringWindows.Today
                ? range.From.UtcTicks.ToString(CultureInfo.InvariantCulture) : "";
            window = await cache.GetAsync($"window|{range.Window}|{flag}", stamp, AdminMonitoringRules.WindowCacheDuration,
                () => ReadWindowAsync(range, scope, CancellationToken.None), cancellationToken);
        }
        return new AdminMonitoringOverview(now, include, live, window);
    }

    /// <summary>
    /// 实时部分，不走缓存（design §4.1、§4.2）：未结束轮次下未结束检测按 <see cref="CollectionTaskStatusRules.Classify"/> 归为排队中 / 执行中，
    /// 进行中的轮次与租户数，已发布版本下未完成的规则解析与口碑判定。三类语句在同一个 RepeatableRead 只读事务里，出自同一个快照。
    /// </summary>
    /// <param name="scope">读取范围；测试可以限定单个租户或品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    internal async Task<AdminMonitoringLive> ReadLiveAsync(AdminMonitoringReadScope scope, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 038 未迁移时口碑表不能被引用，记 0；探测必须在事务开始之前执行。
        var reputationReady = await reputationProbe(connection, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true,
            cancellationToken);
        var asOf = Now();

        // 1. 排队中 / 执行中：从未结束的轮次出发（ix_visibility_runs_status_created_at），再到未结束的检测（ix_visibility_checks_run_status）
        //    与各自的采集任务（uq_collector_tasks_check）。SQL 只分组计数，归类在 C# 里调用与任务透视相同的函数。
        var groups = new Dictionary<(string PlatformKey, string Channel), LiveAccumulator>();
        var parameters = new List<(string Name, object? Value)>();
        var tenantScope = TenantScopeSql(scope, "r.site_id", parameters);
        await using (var command = Command(connection, transaction, $"""
            SELECT c.provider, c.engine, c.status, c.capture_mode, ct.status, COUNT(*), MIN(c.created_at)
            FROM visibility_runs r
            JOIN tenants t ON t.id = r.tenant_id
            JOIN visibility_checks c FORCE INDEX (ix_visibility_checks_run_status)
                 ON c.run_id = r.id AND c.status IN ('pending', 'running')
            LEFT JOIN collector_tasks ct ON ct.check_id = c.id AND ct.tenant_id = c.tenant_id
            WHERE r.status IN ('queued', 'running') AND {tenantScope}
            GROUP BY c.provider, c.engine, c.status, c.capture_mode, ct.status;
            """, parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var phase = CollectionTaskStatusRules.Classify(reader.GetString(2), NullString(reader, 3), NullString(reader, 4));
                if (phase == CollectionTaskPhase.None) continue;
                var key = GroupKey(NullString(reader, 0), reader.GetString(1));
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = new LiveAccumulator();
                var count = reader.GetInt64(5);
                if (phase == CollectionTaskPhase.Queued)
                {
                    group.Queued += count;
                    var oldest = UserAccountSql.Utc(reader.GetDateTime(6));
                    if (group.OldestQueuedAt is null || oldest < group.OldestQueuedAt) group.OldestQueuedAt = oldest;
                }
                else group.Running += count;
            }

        // 2. 进行中的轮次数与涉及的租户数。
        long activeRuns, activeTenants;
        parameters = [];
        tenantScope = TenantScopeSql(scope, "r.site_id", parameters);
        await using (var command = Command(connection, transaction, $"""
            SELECT COUNT(*), COUNT(DISTINCT r.tenant_id)
            FROM visibility_runs r JOIN tenants t ON t.id = r.tenant_id
            WHERE r.status IN ('queued', 'running') AND {tenantScope};
            """, parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            (activeRuns, activeTenants) = (Int64(reader, 0), Int64(reader, 1));
        }

        // 3. 分析中：与任务透视相同的成员条件（各品牌已发布版本下未完成的工作项、检测为 succeeded），从 site_analysis_state 出发遍历全部品牌，
        //    沿 (site_id, release_id, status) 读，不碰 064 历史补算在未发布版本下的积压。
        var mentions = await CountAnalyzingAsync(connection, transaction, scope, "analysis_check_work", "'pending', 'processing'",
            cancellationToken);
        var reputation = reputationReady
            ? await CountAnalyzingAsync(connection, transaction, scope, "reputation_check_work", "'pending', 'processing', 'retry'",
                cancellationToken)
            : 0;
        await transaction.CommitAsync(cancellationToken);

        return new AdminMonitoringLive(asOf, groups.Values.Sum(group => group.Queued), groups.Values.Sum(group => group.Running), mentions, reputation,
            activeRuns, activeTenants, groups.Values.Select(group => group.OldestQueuedAt).Min(),
            AdminMonitoringRules.GroupByPlatform(
                groups.Where(pair => pair.Value.Queued > 0 || pair.Value.Running > 0).Select(pair => (pair.Key.PlatformKey, pair.Key.Channel,
                    new AdminMonitoringLiveChannel(AdminMonitoringChannels.Of(pair.Key.Channel), pair.Value.Queued, pair.Value.Running, pair.Value.OldestQueuedAt))),
                (platform, channels) => new AdminMonitoringLivePlatform(platform, channels)));
    }

    // One row per platform and channel: the providers of a channel (web: the web node and the old desktop collector) count together.
    private static (string PlatformKey, string Channel) GroupKey(string? provider, string engine)
        => (ModelCatalog.Normalize(engine), AdminMonitoringRules.Channel(AdminMonitoringRules.GroupProvider(provider)));

    private static async Task<long> CountAnalyzingAsync(MySqlConnection connection, MySqlTransaction transaction,
        AdminMonitoringReadScope scope, string table, string statuses, CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var tenantScope = TenantScopeSql(scope, "s.id", parameters);
        await using var command = Command(connection, transaction, $"""
            SELECT COUNT(*)
            FROM site_analysis_state st
            JOIN sites s ON s.id = st.site_id
            JOIN tenants t ON t.id = s.tenant_id
            STRAIGHT_JOIN {table} w
                 ON w.site_id = st.site_id AND w.release_id = st.published_release_id AND w.status IN ({statuses})
            JOIN visibility_checks c ON c.id = w.check_id AND c.status = 'succeeded'
            WHERE {tenantScope};
            """, parameters);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 窗口部分，不走缓存（design §4.3–§4.5）：已完成（到达记录驱动，与品牌目录「今日完成」成员条件相同）、失败与未采集及原因
    /// （候选轮次 = 窗口前 9 天到窗口后 1 天，按 COALESCE(完成时间, 创建时间) 落位）、桌面网页采集器终态失败的采集任务（按 updated_at 落位）。
    /// 三条语句在同一个 RepeatableRead 只读事务里，每条单独设置 <see cref="WindowCommandTimeoutSeconds"/> 秒的命令超时。
    /// </summary>
    /// <param name="range">窗口。</param>
    /// <param name="scope">读取范围；测试可以限定单个租户或品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    internal async Task<AdminMonitoringWindowSummary> ReadWindowAsync(AdminMonitoringWindowRange range, AdminMonitoringReadScope scope,
        CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 备用补采数取自任务上的角色（迁移 093）；未执行时没有备用补采。与检测同一条语句（uq_collector_tasks_check 逐条等值），所以与三个计数是同一批检测。
        var (backup, backupJoin) = await PlatformRouteSchema.IsMigratedAsync(connection, null, cancellationToken)
            ? ("COALESCE(SUM(bt.route_role = 'backup'), 0)", "LEFT JOIN collector_tasks bt ON bt.check_id = c.id") : ("0", "");
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true,
            cancellationToken);
        var asOf = Now();
        var groups = new Dictionary<(string PlatformKey, string Channel), WindowAccumulator>();
        WindowAccumulator Group(string? provider, string engine)
        {
            var key = GroupKey(provider, engine);
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new WindowAccumulator();
            return group;
        }

        // 1. 已完成：tenants → sites → 到达记录（ix_analytics_arrivals_site_capture）→ 检测主键。采集器验证租户不写到达记录，所以不会计入。
        var parameters = WindowParameters(range);
        var tenantScope = TenantScopeSql(scope, "s.id", parameters);
        await using (var command = Command(connection, transaction, $"""
            SELECT c.provider, c.engine, COUNT(*), {backup}
            FROM tenants t
            STRAIGHT_JOIN sites s ON s.tenant_id = t.id
            STRAIGHT_JOIN analytics_check_arrivals ar
                 ON ar.site_id = s.id AND ar.captured_at >= @from AND ar.captured_at < @to
            STRAIGHT_JOIN visibility_checks c ON c.id = ar.check_id
            {backupJoin}
            WHERE {tenantScope} AND c.status = 'succeeded' AND c.captured_at >= @from AND c.captured_at < @to
            GROUP BY c.provider, c.engine;
            """, parameters, WindowCommandTimeoutSeconds))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var group = Group(NullString(reader, 0), reader.GetString(1));
                group.Completed += reader.GetInt64(2);
                group.BackupTasks += Int64(reader, 3);
            }

        // 2. 失败与未采集，同一条语句给出分组计数和原因分布。
        var reasons = new List<AdminMonitoringFailureRow>();
        parameters = WindowParameters(range);
        tenantScope = TenantScopeSql(scope, "s.id", parameters);
        await using (var command = Command(connection, transaction, $"""
            SELECT c.status, c.provider, c.engine, c.error_code, COUNT(*), {backup}
            FROM tenants t
            STRAIGHT_JOIN sites s ON s.tenant_id = t.id
            STRAIGHT_JOIN visibility_runs r FORCE INDEX (ix_visibility_runs_site_created_at)
                 ON r.site_id = s.id AND r.created_at >= @run_from AND r.created_at < @run_to
            STRAIGHT_JOIN visibility_checks c FORCE INDEX (ix_visibility_checks_run_status)
                 ON c.run_id = r.id AND c.status IN ('failed', 'cancelled')
            {backupJoin}
            WHERE {tenantScope}
              AND COALESCE(c.captured_at, c.created_at) >= @from AND COALESCE(c.captured_at, c.created_at) < @to
            GROUP BY c.status, c.provider, c.engine, c.error_code;
            """, parameters, WindowCommandTimeoutSeconds))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var category = AdminMonitoringRules.FailureCategory(reader.GetString(0));
                if (category is null) continue;
                var provider = AdminMonitoringRules.GroupProvider(NullString(reader, 1));
                var group = Group(provider, reader.GetString(2));
                var count = reader.GetInt64(4);
                group.BackupTasks += Int64(reader, 5);
                if (category == AdminMonitoringFailureCategories.Failed) group.Failed += count;
                else group.NotCollected += count;
                reasons.Add(new AdminMonitoringFailureRow(NullString(reader, 3), category, provider, count));
            }

        // 3. 桌面网页采集器的失败只改采集任务、不回写检测：单独数 terminal_failed 的 consumer_web 任务（ix_collector_tasks_run）。
        //    桌面网页轮次的 run_engines.engine 就是平台码，所以平台码直接对应分组 (domestic_collector, 平台码)。
        //    网页节点任务（required_web_executor = 'web_node'：网页端监控 web_collector 与管理员测试运行）终态失败时检测已记为未采集
        //    （cancelled），已经计入第 2 步的未采集，这里排除，避免同一次失败算两遍。
        parameters = WindowParameters(range);
        tenantScope = TenantScopeSql(scope, "s.id", parameters);
        await using (var command = Command(connection, transaction, $"""
            SELECT ct.platform_code, COUNT(*)
            FROM tenants t
            STRAIGHT_JOIN sites s ON s.tenant_id = t.id
            STRAIGHT_JOIN visibility_runs r FORCE INDEX (ix_visibility_runs_site_created_at)
                 ON r.site_id = s.id AND r.created_at >= @run_from AND r.created_at < @run_to
            STRAIGHT_JOIN collector_tasks ct ON ct.run_id = r.id
            WHERE {tenantScope}
              AND ct.channel = 'consumer_web' AND ct.status = 'terminal_failed'
              AND (ct.required_web_executor IS NULL OR ct.required_web_executor <> 'web_node')
              AND ct.updated_at >= @from AND ct.updated_at < @to
            GROUP BY ct.platform_code;
            """, parameters, WindowCommandTimeoutSeconds))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                Group(MonitoringProviders.DomesticWebProvider, reader.GetString(0)).CollectorFailedTasks += reader.GetInt64(1);
        await transaction.CommitAsync(cancellationToken);

        var completed = groups.Values.Sum(group => group.Completed);
        var failed = groups.Values.Sum(group => group.Failed);
        var notCollected = groups.Values.Sum(group => group.NotCollected);
        var platforms = AdminMonitoringRules.GroupByPlatform(
            groups.Where(pair => pair.Value.Completed + pair.Value.Failed + pair.Value.NotCollected + pair.Value.CollectorFailedTasks > 0)
                .Select(pair =>
                {
                    var (channel, value) = (pair.Key.Channel, pair.Value);
                    return (pair.Key.PlatformKey, channel, new AdminMonitoringWindowChannel(AdminMonitoringChannels.Of(channel), value.Completed, value.Failed, value.NotCollected,
                        AdminMonitoringRules.SuccessRate(value.Completed, value.Failed, value.NotCollected),
                        channel == AdminMonitoringChannels.Web ? value.CollectorFailedTasks : null, value.BackupTasks));
                }),
            (platform, channels) => new AdminMonitoringWindowPlatform(platform, channels));
        return new AdminMonitoringWindowSummary(range.Window, range.From, range.To, asOf, completed, failed, notCollected,
            AdminMonitoringRules.SuccessRate(completed, failed, notCollected), groups.Values.Sum(group => group.CollectorFailedTasks),
            platforms, AdminMonitoringRules.TopFailureReasons(reasons));
    }

    private static List<(string Name, object? Value)> WindowParameters(AdminMonitoringWindowRange range)
        =>
        [
            ("@from", UserAccountSql.Param(range.From)), ("@to", UserAccountSql.Param(range.To)),
            ("@run_from", UserAccountSql.Param(range.RunFrom)), ("@run_to", UserAccountSql.Param(range.RunTo)),
        ];

    private sealed class LiveAccumulator
    {
        public long Queued;
        public long Running;
        public DateTimeOffset? OldestQueuedAt;
    }

    private sealed class WindowAccumulator
    {
        public long Completed;
        public long Failed;
        public long NotCollected;
        public long CollectorFailedTasks;
        public long BackupTasks;
    }
}
