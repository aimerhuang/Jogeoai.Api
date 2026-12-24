using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台全局品牌目录（Trellis 12-11-admin-tenant-brand-directory，design §4.4、§4.5）的显式 SQL 实现。只读，不加锁、不开事务，
/// 各列分别查询，不要求来自同一个快照。
/// <list type="bullet">
/// <item>筛选和行里显示的监控状态、失败标记用的是同一段 SQL 片段，不会出现「筛出来的行显示成另一种状态」。</item>
/// <item>今日检测数与租户侧「任务透视」（<c>AnalyticsQueryStore.MonitoringTaskStatusAsync</c>）同一种访问路径、同一套归类规则，
/// 只是把单个品牌换成一页品牌；这里不套用模型显示开关和渠道排除，有被隐藏的模型时数字会比租户页面大。</item>
/// <item>每日监控状态表达式（<see cref="MonitoringStateSql"/>）同时供租户详情的品牌列表使用。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="timeProvider">应用时钟：北京时间自然日与最近 24 小时的起止。</param>
/// <param name="appChannel">App 渠道开放名单；缺省或为空时没有租户算作已开放。</param>
public sealed class AdminSiteDirectoryStore(MySqlDatabase database, TimeProvider timeProvider,
    IOptions<AppChannelOptions>? appChannel = null) : IAdminSiteDirectoryStore
{
    private const string StatusActive = "active";
    private const string StatusArchived = "archived";

    // 没有 (site_id, name) 唯一键，同名计划取最早的一条，与现有读取（ORDER BY created_at, id LIMIT 1）一致。
    private const string MainPlanEnabledSql = """
        (SELECT cs.enabled FROM collection_schedules cs
          WHERE cs.tenant_id = s.tenant_id AND cs.site_id = s.id AND cs.name = @mon_main
          ORDER BY cs.created_at, cs.id LIMIT 1)
        """;

    private const string DomesticPlanEnabledSql = """
        (SELECT cs.enabled FROM collection_schedules cs
          WHERE cs.tenant_id = s.tenant_id AND cs.site_id = s.id AND cs.name = @mon_domestic
          ORDER BY cs.created_at, cs.id LIMIT 1)
        """;

    private const string AppPlanEnabledSql = """
        (SELECT cs.enabled FROM collection_schedules cs
          WHERE cs.tenant_id = s.tenant_id AND cs.site_id = s.id AND cs.name = @mon_app
          ORDER BY cs.created_at, cs.id LIMIT 1)
        """;

    private const string WebPlanEnabledSql = """
        (SELECT cs.enabled FROM collection_schedules cs
          WHERE cs.tenant_id = s.tenant_id AND cs.site_id = s.id AND cs.name = @mon_web
          ORDER BY cs.created_at, cs.id LIMIT 1)
        """;

    /// <summary>
    /// 最近 24 小时内落位的失败（failed）或未采集（cancelled）。外层查询必须把 <c>sites</c> 命名为 <c>s</c>；
    /// 参数 @fail_run_from / @fail_run_to（Run 创建时间的放宽区间）与 @fail_from / @fail_to（落位区间）。
    /// </summary>
    internal const string HasFailureSql = """
        EXISTS (SELECT 1 FROM visibility_runs r
                JOIN visibility_checks c FORCE INDEX (ix_visibility_checks_run_status) ON c.run_id = r.id
                WHERE r.site_id = s.id AND r.created_at >= @fail_run_from AND r.created_at < @fail_run_to
                  AND c.status IN ('failed','cancelled')
                  AND COALESCE(c.captured_at, c.created_at) >= @fail_from AND COALESCE(c.captured_at, c.created_at) < @fail_to)
        """;

    /// <summary>
    /// 最近一条成功检测的完成时间。外层查询必须把 <c>sites</c> 命名为 <c>s</c>。
    /// <para>
    /// 按 ix_analytics_arrivals_site_capture (site_id, captured_at, id) 逆序读到达记录，遇到第一条成功的检测就停，
    /// 读取量是「最新的成功记录之前有几条不成功的」，与品牌的到达记录总数无关；只有一条成功都没有的品牌才会把它的到达记录读完。
    /// 这依赖两处写法，改动前先在隔离库用 EXPLAIN ANALYZE 核对：
    /// </para>
    /// <list type="bullet">
    /// <item>ORDER BY 以 <c>ar.site_id</c> 开头。<c>ar.site_id = s.id</c> 的右边是外层引用，优化器不把它当常量；
    /// 排序里不写这一列，就认不出索引顺序，会把该品牌的全部到达记录读出来再排序。site_id 已被等值条件固定，加上它不改变结果。</item>
    /// <item>STRAIGHT_JOIN 固定由到达记录驱动。不写时优化器在某些统计下会改由检测表驱动，同样变成全量读取加排序。</item>
    /// </list>
    /// </summary>
    internal const string LastCollectedSql = """
        (SELECT STRAIGHT_JOIN ar.captured_at FROM analytics_check_arrivals ar JOIN visibility_checks c ON c.id = ar.check_id
          WHERE ar.site_id = s.id AND ar.captured_at IS NOT NULL AND c.status = 'succeeded'
          ORDER BY ar.site_id DESC, ar.captured_at DESC, ar.id DESC LIMIT 1)
        """;

    /// <summary>
    /// 每日监控状态表达式（design §4.5），取值见 <see cref="AdminSiteRules"/>：有主计划时按主计划的 enabled；
    /// 没有主计划、有国内平台计划时按它的 enabled（它取代的 App 与网页端计划在转换时已停用，不能再代表品牌的状态）；都没有时，
    /// 租户在 App 开放范围里且有 App 计划的按 App 计划的 enabled；再没有时有网页端计划（全部租户）则按网页端计划的 enabled；
    /// 其余为 none。凌晨计划和 App 晚间计划不参与。
    /// 外层查询必须把 <c>sites</c> 命名为 <c>s</c>；参数由 <see cref="AddMonitoringStateParameters"/> 绑定。
    /// </summary>
    /// <param name="openTenants">App 渠道开放范围；为空时 App 分支写成 FALSE，不生成空的 IN ()；对全部租户开放时写成 TRUE。</param>
    internal static string MonitoringStateSql(AppTenantScope openTenants)
    {
        var open = openTenants.IsEmpty ? "FALSE" : openTenants.Filter("s.tenant_id", "mon_open");
        return $"""
            CASE COALESCE({MainPlanEnabledSql}, {DomesticPlanEnabledSql}, IF({open}, {AppPlanEnabledSql}, NULL), {WebPlanEnabledSql})
              WHEN 1 THEN '{AdminSiteRules.MonitoringEnabled}' WHEN 0 THEN '{AdminSiteRules.MonitoringPaused}'
              ELSE '{AdminSiteRules.MonitoringNone}' END
            """;
    }

    /// <summary>绑定 <see cref="MonitoringStateSql"/> 用到的参数（四个计划名与开放名单）。</summary>
    internal static void AddMonitoringStateParameters(List<(string Name, object? Value)> parameters, AppTenantScope openTenants)
    {
        parameters.Add(("@mon_main", PromptMonitoringIdentity.ScheduleName));
        parameters.Add(("@mon_domestic", PromptMonitoringIdentity.DomesticScheduleName));
        parameters.Add(("@mon_app", PromptMonitoringIdentity.AppScheduleName));
        parameters.Add(("@mon_web", PromptMonitoringIdentity.WebScheduleName));
        parameters.AddRange(openTenants.Parameters("mon_open"));
    }

    /// <inheritdoc />
    public async Task<AdminSitePage> ListAsync(AdminSiteListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = AdminDirectorySql.Limit(query.Limit);
        var search = AdminDirectorySql.Search(query.Q);
        var status = NormalizeStatus(query.Status);
        var after = AdminDirectorySql.DecodeCursor(query.Cursor);

        var now = Db(timeProvider.GetUtcNow());
        var failureFrom = now.AddHours(-24);
        var (failureRunFrom, failureRunTo) = CollectionTaskStatusRules.FailureRunRange(failureFrom, now);
        var open = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        var state = MonitoringStateSql(open);

        // 先在派生表里筛选、排序并取出这一页，外层只为这一页的行计算三个相关子查询。直接把子查询写在带 ORDER BY … LIMIT 的连接查询的
        // SELECT 列表里时，优化器一旦改由 tenants 驱动（排序列在第二张表上），就会在排序之前为每一个品牌都执行一遍子查询。
        // 派生表沿用别名 s 并带出 id、tenant_id，三个片段对外层的要求不变。
        var sql = new StringBuilder($"""
            SELECT BIN_TO_UUID(s.id), s.display_name, s.host, s.status, s.created_at,
                   BIN_TO_UUID(s.tenant_id), s.tenant_name, s.tenant_status,
                   {state} AS monitoring_state, {HasFailureSql} AS has_failure, {LastCollectedSql} AS last_collected_at
            FROM (
            SELECT s.id, s.tenant_id, s.display_name, s.host, s.status, s.created_at, t.name AS tenant_name, t.status AS tenant_status
            FROM sites s JOIN tenants t ON t.id = s.tenant_id
            WHERE t.deleted_at IS NULL
            """);
        var parameters = new List<(string Name, object? Value)>
        {
            ("@take", limit + 1),
            ("@fail_run_from", Param(failureRunFrom)), ("@fail_run_to", Param(failureRunTo)),
            ("@fail_from", Param(failureFrom)), ("@fail_to", Param(now)),
        };
        AddMonitoringStateParameters(parameters, open);
        if (after is { } cursor)
        {
            sql.Append(" AND (s.created_at < @c_at OR (s.created_at = @c_at AND s.id < UUID_TO_BIN(@c_id)))");
            parameters.Add(("@c_at", cursor.CreatedAt));
            parameters.Add(("@c_id", cursor.Id.ToString()));
        }
        if (search is not null)
        {
            // display_name 用表默认的不区分大小写排序规则；host 是 utf8mb4_0900_bin，所以两边都转小写再比。
            sql.Append(" AND (s.display_name LIKE @q ESCAPE '!' OR LOWER(s.host) LIKE @q_lower ESCAPE '!')");
            parameters.Add(("@q", AdminDirectorySql.Like(search)));
            parameters.Add(("@q_lower", AdminDirectorySql.Like(search.ToLowerInvariant())));
        }
        if (query.TenantId is { } tenantId)
        {
            sql.Append(" AND s.tenant_id = UUID_TO_BIN(@tenant)");
            parameters.Add(("@tenant", tenantId.ToString()));
        }
        if (status is not null)
        {
            sql.Append(" AND s.status = @status");
            parameters.Add(("@status", status));
        }
        if (query.MonitoringEnabled is { } monitoring)
            sql.Append(CultureInfo.InvariantCulture, $" AND {state} {(monitoring ? "=" : "<>")} '{AdminSiteRules.MonitoringEnabled}'");
        if (query.HasFailure24h is { } failing)
            sql.Append(CultureInfo.InvariantCulture, $" AND {(failing ? "" : "NOT ")}{HasFailureSql}");
        sql.Append(" ORDER BY s.created_at DESC, s.id DESC LIMIT @take) s ORDER BY s.created_at DESC, s.id DESC;");

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var rows = new List<Row>();
        await using (var command = Command(connection, null, sql.ToString(), parameters.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new Row(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3), reader.GetDateTime(4), Guid.Parse(reader.GetString(5)), reader.GetString(6), reader.GetString(7),
                    reader.GetString(8), Convert.ToInt64(reader.GetValue(9), CultureInfo.InvariantCulture) != 0, Utc(reader, 10)));

        var page = rows.Take(limit).ToArray();
        var siteIds = page.Select(row => row.SiteId).ToArray();
        var (todayFrom, todayTo) = AdminSiteRules.BeijingDay(now);
        var prompts = await ReadActivePromptsAsync(connection, siteIds, cancellationToken);
        var targets = await ReadEnabledTargetsAsync(connection, siteIds, cancellationToken);
        var completed = await ReadCompletedAsync(connection, siteIds, todayFrom, todayTo, cancellationToken);
        var failed = await ReadFailedAsync(connection, siteIds, todayFrom, todayTo, cancellationToken);
        var live = await ReadLiveAsync(connection, siteIds, cancellationToken);

        var items = page.Select(row =>
        {
            var (failedCount, notCollected) = failed.GetValueOrDefault(row.SiteId);
            var (queued, running) = live.GetValueOrDefault(row.SiteId);
            return new AdminSiteListItem(row.SiteId, row.Name, row.Host, row.Status, Utc(row.CreatedAt), row.TenantId, row.TenantName,
                row.TenantStatus, prompts.GetValueOrDefault(row.SiteId), targets.GetValueOrDefault(row.SiteId), row.MonitoringState,
                row.LastCollectedAt,
                new AdminSiteTodayChecksView(completed.GetValueOrDefault(row.SiteId), queued, running, failedCount, notCollected),
                row.HasFailure);
        }).ToArray();
        var next = rows.Count > limit && page.Length > 0 ? AdminDirectorySql.EncodeCursor(page[^1].CreatedAt, page[^1].SiteId) : null;
        return new AdminSitePage(items, next);
    }

    /// <summary>每个品牌的活跃提问数（启用且未归档；不看品牌状态）。没有行的品牌不在结果里。</summary>
    internal static Task<Dictionary<Guid, int>> ReadActivePromptsAsync(MySqlConnection connection, IReadOnlyList<Guid> siteIds,
        CancellationToken cancellationToken)
        => ReadCountsAsync(connection, siteIds, ids => $"""
            SELECT BIN_TO_UUID(site_id), COUNT(*) FROM prompts
            WHERE site_id IN ({ids}) AND enabled = TRUE AND archived_at IS NULL
            GROUP BY site_id;
            """, cancellationToken);

    /// <summary>每个品牌启用的监控平台数（配置值）：同一平台有多个启用的目标（例如桌面与安卓网页）只计一次。没有行的品牌不在结果里。</summary>
    internal static Task<Dictionary<Guid, int>> ReadEnabledTargetsAsync(MySqlConnection connection, IReadOnlyList<Guid> siteIds,
        CancellationToken cancellationToken)
        => ReadCountsAsync(connection, siteIds, ids => $"""
            SELECT BIN_TO_UUID(site_id), COUNT(DISTINCT engine) FROM site_targets
            WHERE site_id IN ({ids}) AND enabled = TRUE
            GROUP BY site_id;
            """, cancellationToken);

    private static async Task<Dictionary<Guid, int>> ReadCountsAsync(MySqlConnection connection, IReadOnlyList<Guid> siteIds,
        Func<string, string> sql, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        if (siteIds.Count == 0) return counts;
        var parameters = new List<(string Name, object? Value)>();
        var ids = AdminDirectorySql.IdList("@s", siteIds, parameters);
        await using var command = Command(connection, null, sql(ids), parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            counts[Guid.Parse(reader.GetString(0))] = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        return counts;
    }

    /// <summary>
    /// 今日完成：到达记录的完成时间落在区间内、检测为 succeeded 且自身完成时间也在区间内（与租户侧任务透视的条件逐项相同）。
    /// 由到达记录驱动（ix_analytics_arrivals_site_capture），再按主键取检测。
    /// </summary>
    private static async Task<Dictionary<Guid, long>> ReadCompletedAsync(MySqlConnection connection, IReadOnlyList<Guid> siteIds,
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, long>();
        if (siteIds.Count == 0) return counts;
        var parameters = new List<(string Name, object? Value)> { ("@from", Param(from)), ("@to", Param(to)) };
        var ids = AdminDirectorySql.IdList("@s", siteIds, parameters);
        await using var command = Command(connection, null, $"""
            SELECT STRAIGHT_JOIN BIN_TO_UUID(ar.site_id), COUNT(*)
            FROM analytics_check_arrivals ar
            JOIN visibility_checks c ON c.id = ar.check_id
            WHERE ar.site_id IN ({ids}) AND ar.captured_at >= @from AND ar.captured_at < @to
              AND c.status = 'succeeded' AND c.captured_at >= @from AND c.captured_at < @to
            GROUP BY ar.site_id;
            """, parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            counts[Guid.Parse(reader.GetString(0))] = reader.GetInt64(1);
        return counts;
    }

    /// <summary>
    /// 今日失败与未采集：品牌在区间前后创建的 Run（ix_visibility_runs_site_created_at）连它们的 failed / cancelled 检测
    /// （ix_visibility_checks_run_status），按 COALESCE(完成时间, 创建时间) 落位。
    /// </summary>
    private static async Task<Dictionary<Guid, (long Failed, long NotCollected)>> ReadFailedAsync(MySqlConnection connection,
        IReadOnlyList<Guid> siteIds, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, (long Failed, long NotCollected)>();
        if (siteIds.Count == 0) return counts;
        var (runFrom, runTo) = CollectionTaskStatusRules.FailureRunRange(from, to);
        var parameters = new List<(string Name, object? Value)>
        {
            ("@from", Param(from)), ("@to", Param(to)), ("@run_from", Param(runFrom)), ("@run_to", Param(runTo)),
        };
        var ids = AdminDirectorySql.IdList("@s", siteIds, parameters);
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(r.site_id), c.status, COUNT(*)
            FROM visibility_runs r
            JOIN visibility_checks c FORCE INDEX (ix_visibility_checks_run_status) ON c.run_id = r.id
            WHERE r.site_id IN ({ids}) AND r.created_at >= @run_from AND r.created_at < @run_to
              AND c.status IN ('failed','cancelled')
              AND COALESCE(c.captured_at, c.created_at) >= @from AND COALESCE(c.captured_at, c.created_at) < @to
            GROUP BY r.site_id, c.status;
            """, parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var site = Guid.Parse(reader.GetString(0));
            var current = counts.GetValueOrDefault(site);
            var count = reader.GetInt64(2);
            counts[site] = reader.GetString(1) == "failed"
                ? (current.Failed + count, current.NotCollected)
                : (current.Failed, current.NotCollected + count);
        }
        return counts;
    }

    /// <summary>
    /// 排队中与执行中（当前值，不分哪天创建）：未结束的 Run 连它们未结束的检测和各自的采集任务，
    /// 交给 <see cref="CollectionTaskStatusRules.Tally"/> 归类。
    /// </summary>
    private static async Task<Dictionary<Guid, (long Queued, long Running)>> ReadLiveAsync(MySqlConnection connection,
        IReadOnlyList<Guid> siteIds, CancellationToken cancellationToken)
    {
        var tallies = new Dictionary<Guid, (long Queued, long Running)>();
        if (siteIds.Count == 0) return tallies;
        var parameters = new List<(string Name, object? Value)>();
        var ids = AdminDirectorySql.IdList("@s", siteIds, parameters);
        var groups = new Dictionary<Guid, List<CollectionTaskLiveGroup>>();
        await using (var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(r.site_id), c.status, c.capture_mode, t.status, COUNT(*)
            FROM visibility_runs r
            JOIN visibility_checks c ON c.run_id = r.id
            LEFT JOIN collector_tasks t ON t.check_id = c.id AND t.tenant_id = c.tenant_id
            WHERE r.site_id IN ({ids}) AND r.status IN ('queued','running') AND c.status IN ('pending','running')
            GROUP BY r.site_id, c.status, c.capture_mode, t.status;
            """, parameters.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var site = Guid.Parse(reader.GetString(0));
                if (!groups.TryGetValue(site, out var list)) groups[site] = list = [];
                list.Add(new CollectionTaskLiveGroup(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4)));
            }
        foreach (var (site, list) in groups) tallies[site] = CollectionTaskStatusRules.Tally(list);
        return tallies;
    }

    private static string? NormalizeStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        var value = status.Trim();
        return value is StatusActive or StatusArchived
            ? value
            : throw AdminDirectorySql.InvalidQuery("status 只能是 active 或 archived。");
    }

    private sealed record Row(Guid SiteId, string Name, string? Host, string Status, DateTime CreatedAt, Guid TenantId,
        string TenantName, string TenantStatus, string MonitoringState, bool HasFailure, DateTimeOffset? LastCollectedAt);
}

/// <summary>
/// 后台租户列表与品牌目录共用的分页、搜索词与 ID 列表写法。游标格式沿用后台用户列表：
/// <c>v1:{created_at 的 ticks}:{标识的 N 格式}</c> 的 base64url（无填充），不签名。
/// </summary>
internal static class AdminDirectorySql
{
    internal const int DefaultLimit = 50;
    internal const int MaxLimit = 100;
    internal const int MaxQueryLength = 200;

    /// <summary>每页数量：缺省 50，超出 1–100 抛出 400 INVALID_LIMIT。</summary>
    internal static int Limit(int? limit)
    {
        var value = limit ?? DefaultLimit;
        return value is < 1 or > MaxLimit
            ? throw new CollectorStoreException("INVALID_LIMIT", $"limit 必须在 1–{MaxLimit}。", 400)
            : value;
    }

    /// <summary>搜索词：去首尾空白，空串等同于不筛选，超过 200 字符抛出 400 INVALID_QUERY。</summary>
    internal static string? Search(string? q)
    {
        var text = q?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length > MaxQueryLength ? throw InvalidQuery($"搜索词不能超过 {MaxQueryLength} 字符。") : text;
    }

    /// <summary>包含匹配的 LIKE 串：用 <c>!</c> 转义 <c>!</c>、<c>%</c>、<c>_</c> 后两端加 <c>%</c>；语句里写 <c>ESCAPE '!'</c>。</summary>
    internal static string Like(string text) => $"%{AdminUserStore.EscapeLike(text)}%";

    /// <summary>把一组标识写成 <c>UUID_TO_BIN(@p0), UUID_TO_BIN(@p1), …</c> 并登记参数；调用方保证列表非空。</summary>
    internal static string IdList(string prefix, IReadOnlyList<Guid> ids, List<(string Name, object? Value)> parameters)
    {
        var names = new string[ids.Count];
        for (var index = 0; index < ids.Count; index++)
        {
            var name = $"{prefix}{index.ToString(CultureInfo.InvariantCulture)}";
            parameters.Add((name, ids[index].ToString()));
            names[index] = $"UUID_TO_BIN({name})";
        }
        return string.Join(", ", names);
    }

    internal static string EncodeCursor(DateTime createdAt, Guid id) => AdminUserStore.EncodeCursor(createdAt, id);

    /// <summary>解析游标；为空时返回空，超过 128 字符或无法解析时抛出 400 INVALID_CURSOR。</summary>
    internal static (DateTime CreatedAt, Guid Id)? DecodeCursor(string? cursor)
    {
        try
        {
            return AdminUserStore.DecodeCursor(cursor);
        }
        catch (CollectorStoreException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "列表游标无效。", 400);
        }
    }

    internal static CollectorStoreException InvalidQuery(string message) => new("INVALID_QUERY", message, 400);
}
