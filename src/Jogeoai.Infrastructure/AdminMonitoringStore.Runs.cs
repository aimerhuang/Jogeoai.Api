using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AdminMonitoringStore
{
    /// <inheritdoc />
    public async Task<AdminMonitoringRunPage> ListRunsAsync(AdminMonitoringRunsQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Now();
        var limit = AdminDirectorySql.Limit(query.Limit);
        var after = AdminDirectorySql.DecodeCursor(query.Cursor);
        var filter = AdminMonitoringRules.NormalizeRunQuery(query, now);
        if (filter.IsEmpty) return new AdminMonitoringRunPage([], null);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 备用补采只在执行 093 之后存在。
        var routes = await PlatformRouteSchema.IsMigratedAsync(connection, null, cancellationToken);
        if (filter.BackupOnly && !routes) return new AdminMonitoringRunPage([], null);

        // 1. 在派生表里筛出一页轮次（design §4.6）。带 siteId / tenantId 时走 (site_id, created_at) / (tenant_id, created_at)，
        //    都不带时走 (status, created_at)；排序与游标都是 (created_at, id) 倒序。
        var parameters = new List<(string Name, object? Value)> { ("@take", limit + 1) };
        var scope = new AdminMonitoringReadScope(filter.ExcludeSystemTenants, filter.TenantId, filter.SiteId);
        var sql = new StringBuilder($"""
            SELECT BIN_TO_UUID(r.id), r.created_at
            FROM visibility_runs r JOIN tenants t ON t.id = r.tenant_id
            WHERE {TenantScopeSql(scope, "r.site_id", parameters)} AND r.status IN ({ValueList("@st", filter.Statuses, parameters)})
            """);
        if (filter.From is { } from)
        {
            sql.Append(" AND r.created_at >= @from");
            parameters.Add(("@from", UserAccountSql.Param(from)));
        }
        if (filter.To is { } to)
        {
            sql.Append(" AND r.created_at < @to");
            parameters.Add(("@to", UserAccountSql.Param(to)));
        }
        AppendCollectionFilter(sql, filter, parameters);
        if (filter.MinFailureRate is { } rate)
        {
            // 失败率 =（总数 − 成功）÷ 总数，与 AdminMonitoringRules.MeetsMinFailureRate 同式；汇总列是无符号整数，先转有符号再相减。
            sql.Append(" AND r.total_checks > 0"
                + " AND CAST(r.total_checks AS SIGNED) - CAST(r.succeeded_checks AS SIGNED) >= @rate * r.total_checks");
            parameters.Add(("@rate", rate));
        }
        if (filter.CreatedBefore is { } before)
        {
            sql.Append(" AND r.created_at <= @stuck_before");
            parameters.Add(("@stuck_before", UserAccountSql.Param(before)));
        }
        if (after is { } cursor) sql.Append(" AND ").Append(DescendingCursorSql("r.created_at", "r.id", cursor, parameters));
        sql.Append(" ORDER BY r.created_at DESC, r.id DESC LIMIT @take;");

        var page = new List<(Guid Id, DateTime CreatedAt)>();
        await using (var command = Command(connection, null, sql.ToString(), parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                page.Add((Guid.Parse(reader.GetString(0)), reader.GetDateTime(1)));
        var next = page.Count > limit ? AdminDirectorySql.EncodeCursor(page[limit - 1].CreatedAt, page[limit - 1].Id) : null;
        var ids = page.Take(limit).Select(row => row.Id).ToArray();
        if (ids.Length == 0) return new AdminMonitoringRunPage([], null);

        // 2. 按 ID 列表的批量读取（最多 100 个轮次）。
        var details = await ReadRunDetailsAsync(connection, ids, cancellationToken);
        var providers = await ReadRunProvidersAsync(connection, ids, cancellationToken);
        var notCollected = await ReadRunNotCollectedAsync(connection, ids, cancellationToken);
        var errors = await ReadRunErrorCodesAsync(connection, ids, cancellationToken);
        var backups = routes ? await ReadRunBackupTasksAsync(connection, ids, cancellationToken) : [];

        var items = ids.Where(details.ContainsKey).Select(id =>
        {
            var row = details[id];
            var list = providers.GetValueOrDefault(id) ?? [];
            var createdAt = UserAccountSql.Utc(row.CreatedAt);
            return new AdminMonitoringRunItem(id, row.Tenant, row.Site, list,
                AdminMonitoringRules.OrderChannels(list.Select(AdminMonitoringRules.Channel)), backups.GetValueOrDefault(id), AdminMonitoringRules.IsFromSchedule(row.RequestedBy),
                row.Status, AdminMonitoringRules.RunChecks(row.Total, row.Succeeded, row.Failed, notCollected.GetValueOrDefault(id)),
                createdAt, row.StartedAt, row.CompletedAt,
                AdminMonitoringRules.RunDurationSeconds(row.Status, createdAt, row.CompletedAt, now),
                AdminMonitoringRules.RunFailureRate(row.Status, row.Total, row.Succeeded),
                AdminMonitoringRules.MostFrequent(errors.GetValueOrDefault(id) ?? []));
        }).ToArray();
        return new AdminMonitoringRunPage(items, next);
    }

    private sealed record RunDetail(AdminMonitoringTenantRef Tenant, AdminMonitoringSiteRef Site, string? RequestedBy, string Status,
        long Total, long Succeeded, long Failed, DateTime CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

    private static async Task<Dictionary<Guid, RunDetail>> ReadRunDetailsAsync(MySqlConnection connection, IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@r", ids, parameters);
        var rows = new Dictionary<Guid, RunDetail>();
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(r.id), BIN_TO_UUID(t.id), t.name, t.status, BIN_TO_UUID(s.id), s.display_name, r.requested_by, r.status,
                   r.total_checks, r.succeeded_checks, r.failed_checks, r.created_at, r.started_at, r.completed_at
            FROM visibility_runs r
            JOIN tenants t ON t.id = r.tenant_id
            JOIN sites s ON s.id = r.site_id
            WHERE r.id IN ({list});
            """, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows[Guid.Parse(reader.GetString(0))] = new RunDetail(
                Tenant(Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3)),
                new AdminMonitoringSiteRef(Guid.Parse(reader.GetString(4)), reader.GetString(5)),
                NullString(reader, 6), reader.GetString(7), Int64(reader, 8), Int64(reader, 9), Int64(reader, 10),
                reader.GetDateTime(11), UserAccountSql.Utc(reader, 12), UserAccountSql.Utc(reader, 13));
        return rows;
    }

    // 平台、Provider、渠道与备用补采的筛选（D2：一个轮次可以含多个 Provider，任意一个命中即可；同时给出平台时必须是同一平台的）。
    // Provider 以检测为准：国内平台的目标（domestic_platform）只到平台，实际由哪个渠道采集写在检测上，转备用时也只改检测；其余目标的 Provider 与它的
    // 检测相同，直接看目标，不必逐条读检测。
    // 三个条件都写成标量子查询而不是 EXISTS：EXISTS 会被改写成半连接并物化，每次列表都全表扫描全部租户的目标与任务；标量子查询逐个轮次按 run_id 读取。
    private static void AppendCollectionFilter(StringBuilder sql, AdminMonitoringRunFilter filter, List<(string Name, object? Value)> parameters)
    {
        if (filter.Platform is { } platform) parameters.Add(("@platform", platform));
        var ofPlatform = filter.Platform is null ? "" : " AND e.engine = @platform";
        if (filter.Provider is { } provider) parameters.Add(("@provider", provider));
        var channel = filter.Channel is null ? "" : ValueList("@cp", AdminMonitoringRules.ChannelProviders(filter.Channel) is { Count: > 0 } own ? own
            : [.. AdminMonitoringRules.ChannelProviders(AdminMonitoringChannels.App), .. AdminMonitoringRules.ChannelProviders(AdminMonitoringChannels.Web)], parameters);
        if (filter.BackupOnly)
        {
            // 备用补采只有国内平台有，渠道与 Provider 都看补采的那条检测：同一轮次里别的平台由该渠道采集不算命中。
            sql.Append(" AND (SELECT 1 FROM collector_tasks bt JOIN visibility_checks bc ON bc.id = bt.check_id WHERE bt.run_id = r.id AND bt.route_role = 'backup'");
            if (filter.Platform is not null) sql.Append(" AND bt.platform_code = @platform");
            if (Matches("bc") is { Length: > 0 } matches) sql.Append(" AND ").Append(matches);
            sql.Append(" LIMIT 1) = 1");
            return;
        }
        if (filter.Provider is null && filter.Channel is null)
        {
            if (filter.Platform is not null)
                sql.Append(CultureInfo.InvariantCulture, $" AND (SELECT 1 FROM run_engines e WHERE e.run_id = r.id{ofPlatform} LIMIT 1) = 1");
            return;
        }
        sql.Append(CultureInfo.InvariantCulture, $"""
             AND (SELECT 1 FROM run_engines e WHERE e.run_id = r.id{ofPlatform} AND IF(COALESCE(e.provider, '') = '{DomesticPlatformDefinition.Provider}',
                EXISTS (SELECT 1 FROM visibility_checks c WHERE c.run_id = e.run_id AND c.run_target_id = e.id AND {Matches("c")}), {Matches("e")}) LIMIT 1) = 1
            """);

        string Matches(string alias)
        {
            var conditions = new List<string>();
            if (filter.Provider is not null) conditions.Add($"{alias}.provider = @provider");
            if (filter.Channel == AdminMonitoringChannels.Api) conditions.Add($"COALESCE({alias}.provider, '') NOT IN ({channel})");
            else if (filter.Channel is not null) conditions.Add($"{alias}.provider IN ({channel})");
            return string.Join(" AND ", conditions);
        }
    }

    // 由备用渠道补采的任务数（ix_collector_tasks_run）。
    private static async Task<Dictionary<Guid, long>> ReadRunBackupTasksAsync(MySqlConnection connection, IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@r", ids, parameters);
        var result = new Dictionary<Guid, long>();
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(ct.run_id), COUNT(*) FROM collector_tasks ct
            WHERE ct.run_id IN ({list}) AND ct.route_role = 'backup' GROUP BY ct.run_id;
            """, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[Guid.Parse(reader.GetString(0))] = reader.GetInt64(1);
        return result;
    }

    // Provider 列表：按 run_engines.sort_order（同序按创建时间与标识）去重，空 Provider 不列出；国内平台的目标换成它的检测实际用到的 Provider。
    private static async Task<Dictionary<Guid, List<string>>> ReadRunProvidersAsync(MySqlConnection connection, IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@r", ids, parameters);
        var result = new Dictionary<Guid, List<string>>();
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(e.run_id), e.provider
            FROM run_engines e
            WHERE e.run_id IN ({list}) AND e.provider IS NOT NULL AND e.provider <> ''
            ORDER BY e.run_id, e.sort_order, e.created_at, e.id;
            """, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var run = Guid.Parse(reader.GetString(0));
            if (!result.TryGetValue(run, out var providers)) result[run] = providers = [];
            var provider = reader.GetString(1).Trim();
            if (!providers.Contains(provider, StringComparer.Ordinal)) providers.Add(provider);
        }
        await reader.CloseAsync();
        var routed = result.Where(pair => pair.Value.Remove(DomesticPlatformDefinition.Provider)).Select(pair => pair.Key).ToArray();
        if (routed.Length == 0) return result;
        parameters = [];
        list = AdminDirectorySql.IdList("@r", routed, parameters);
        await using var checks = Command(connection, null, $"""
            SELECT DISTINCT BIN_TO_UUID(c.run_id), c.provider FROM visibility_checks c
            WHERE c.run_id IN ({list}) AND c.provider IS NOT NULL ORDER BY 1, 2;
            """, parameters);
        await using var used = await checks.ExecuteReaderAsync(cancellationToken);
        while (await used.ReadAsync(cancellationToken))
            if (result[Guid.Parse(used.GetString(0))] is var providers && !providers.Contains(used.GetString(1), StringComparer.Ordinal))
                providers.Add(used.GetString(1));
        return result;
    }

    // 未采集：cancelled 检测数，只用 ix_visibility_checks_run_status 就能得到。
    private static async Task<Dictionary<Guid, long>> ReadRunNotCollectedAsync(MySqlConnection connection, IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@r", ids, parameters);
        var result = new Dictionary<Guid, long>();
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(c.run_id), COUNT(*)
            FROM visibility_checks c FORCE INDEX (ix_visibility_checks_run_status)
            WHERE c.run_id IN ({list}) AND c.status = 'cancelled'
            GROUP BY c.run_id;
            """, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[Guid.Parse(reader.GetString(0))] = reader.GetInt64(1);
        return result;
    }

    // 错误码分布：失败与未采集检测的 error_code，加上桌面网页采集任务（terminal_failed、retryable_failed）的 last_error_code；
    // 空码记为 UNKNOWN。两者合并后由 AdminMonitoringRules.MostFrequent 取最多的一个。
    private static async Task<Dictionary<Guid, List<(string Key, long Count)>>> ReadRunErrorCodesAsync(MySqlConnection connection,
        IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@r", ids, parameters);
        var result = new Dictionary<Guid, List<(string Key, long Count)>>();
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(c.run_id), c.error_code, COUNT(*)
            FROM visibility_checks c FORCE INDEX (ix_visibility_checks_run_status)
            WHERE c.run_id IN ({list}) AND c.status IN ('failed', 'cancelled')
            GROUP BY c.run_id, c.error_code
            UNION ALL
            SELECT BIN_TO_UUID(ct.run_id), ct.last_error_code, COUNT(*)
            FROM collector_tasks ct
            WHERE ct.run_id IN ({list}) AND ct.channel = 'consumer_web' AND ct.status IN ('terminal_failed', 'retryable_failed')
            GROUP BY ct.run_id, ct.last_error_code;
            """, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var run = Guid.Parse(reader.GetString(0));
            if (!result.TryGetValue(run, out var codes)) result[run] = codes = [];
            var code = NullString(reader, 1);
            codes.Add((string.IsNullOrEmpty(code) ? AdminMonitoringRules.UnknownCode : code, reader.GetInt64(2)));
        }
        return result;
    }
}
