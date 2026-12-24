using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AdminMonitoringStore
{
    /// <summary>
    /// 时隙执行结果（design §4.7、§5.1；与 <see cref="AdminMonitoringRules.SlotOutcome"/> 逐分支相同）。外层必须把 <c>schedule_slots</c>
    /// 命名为 <c>sl</c>、左连接的 <c>visibility_runs</c> 命名为 <c>r</c>；参数 @overdue_before = 当前时间 − 15 分钟。
    /// 列表、筛选与汇总共用这一份。
    /// </summary>
    internal static readonly string SlotOutcomeSql = $"""
        (CASE
          WHEN sl.status = 'pending' THEN IF(sl.created_at <= @overdue_before, '{AdminMonitoringSlotOutcomes.Overdue}', '{AdminMonitoringSlotOutcomes.Pending}')
          WHEN sl.status = 'skipped' THEN '{AdminMonitoringSlotOutcomes.Skipped}'
          WHEN r.id IS NULL THEN '{AdminMonitoringSlotOutcomes.Completed}'
          WHEN r.status IN ('{AdminMonitoringRunStatuses.Queued}', '{AdminMonitoringRunStatuses.Running}') THEN '{AdminMonitoringSlotOutcomes.Running}'
          WHEN r.status = '{AdminMonitoringRunStatuses.Succeeded}' THEN '{AdminMonitoringSlotOutcomes.Succeeded}'
          WHEN r.status = '{AdminMonitoringRunStatuses.PartialFailed}' THEN '{AdminMonitoringSlotOutcomes.PartialFailed}'
          WHEN r.status = '{AdminMonitoringRunStatuses.Failed}' THEN '{AdminMonitoringSlotOutcomes.Failed}'
          WHEN r.status = '{AdminMonitoringRunStatuses.Cancelled}' THEN '{AdminMonitoringSlotOutcomes.NotCollected}'
          ELSE '{AdminMonitoringSlotOutcomes.Completed}'
        END)
        """;

    /// <summary>
    /// 计划类型（design §5.2；与 <see cref="AdminMonitoringRules.ScheduleKind"/> 相同）。<c>collection_schedules.name</c> 的排序规则不区分大小写，
    /// 所以用 utf8mb4_0900_bin 精确比较；六个保留名是参数（<see cref="AddScheduleKindParameters"/>）。外层必须把计划表命名为 <c>p</c>。
    /// </summary>
    internal static readonly string ScheduleKindSql = $"""
        (CASE
          WHEN p.name COLLATE utf8mb4_0900_bin IN (@k_main, @k_night) THEN '{AdminMonitoringScheduleKinds.Daily}'
          WHEN p.name COLLATE utf8mb4_0900_bin IN (@k_app, @k_app_evening) THEN '{AdminMonitoringScheduleKinds.App}'
          WHEN p.name COLLATE utf8mb4_0900_bin = @k_web THEN '{AdminMonitoringScheduleKinds.Web}'
          WHEN p.name COLLATE utf8mb4_0900_bin = @k_domestic THEN '{AdminMonitoringScheduleKinds.Domestic}'
          ELSE '{AdminMonitoringScheduleKinds.Custom}'
        END)
        """;

    /// <summary>
    /// 异常时隙（与 <see cref="AdminMonitoringRules.IsProblem"/> 相同）：执行结果为 overdue、failed、partial_failed、not_collected，或者被跳过且原因码
    /// 不在「正常跳过」名单内（空码、名单外的码都算；精确比较，区分大小写）。名单参数由 <see cref="AddNormalSkipParameters"/> 绑定。
    /// </summary>
    internal static readonly string SlotProblemSql = $"""
        ({SlotOutcomeSql} IN ({string.Join(", ", AdminMonitoringRules.ProblemOutcomes.Select(outcome => $"'{outcome}'"))})
         OR (sl.status = 'skipped' AND (sl.skip_code IS NULL OR sl.skip_code COLLATE utf8mb4_0900_bin NOT IN ({NormalSkipParameterList}))))
        """;

    private static string NormalSkipParameterList
        => string.Join(", ", AdminMonitoringRules.NormalSkipCodes.Select((_, index) => $"@normal{index.ToString(CultureInfo.InvariantCulture)}"));

    /// <summary>绑定 <see cref="ScheduleKindSql"/> 的六个保留名（取自 <see cref="PromptMonitoringIdentity"/>）。</summary>
    internal static void AddScheduleKindParameters(List<(string Name, object? Value)> parameters)
    {
        parameters.Add(("@k_main", PromptMonitoringIdentity.ScheduleName));
        parameters.Add(("@k_night", PromptMonitoringIdentity.NightScheduleName));
        parameters.Add(("@k_app", PromptMonitoringIdentity.AppScheduleName));
        parameters.Add(("@k_app_evening", PromptMonitoringIdentity.AppEveningScheduleName));
        parameters.Add(("@k_web", PromptMonitoringIdentity.WebScheduleName));
        parameters.Add(("@k_domestic", PromptMonitoringIdentity.DomesticScheduleName));
    }

    /// <summary>绑定 <see cref="SlotProblemSql"/> 的「正常跳过」名单（取自 <see cref="AdminMonitoringRules.NormalSkipCodes"/>）。</summary>
    internal static void AddNormalSkipParameters(List<(string Name, object? Value)> parameters)
    {
        for (var index = 0; index < AdminMonitoringRules.NormalSkipCodes.Count; index++)
            parameters.Add(($"@normal{index.ToString(CultureInfo.InvariantCulture)}", AdminMonitoringRules.NormalSkipCodes[index]));
    }

    // 某一天的时隙（按物化时间归日）。时隙只有 (status, created_at) 一个带时间的索引，显式写出三个状态让它走三段范围。
    private const string SlotFromSql = """
        FROM schedule_slots sl
        JOIN collection_schedules p ON p.id = sl.schedule_id
        JOIN tenants t ON t.id = p.tenant_id
        LEFT JOIN visibility_runs r ON r.id = sl.run_id
        WHERE sl.status IN ('pending', 'completed', 'skipped')
          AND sl.created_at >= @day_from AND sl.created_at < @day_to
        """;

    private static List<(string Name, object? Value)> SlotParameters(AdminMonitoringSlotDay day, DateTimeOffset now)
    {
        var parameters = new List<(string Name, object? Value)>
        {
            ("@day_from", UserAccountSql.Param(day.From)), ("@day_to", UserAccountSql.Param(day.To)),
            ("@overdue_before", UserAccountSql.Param(now - AdminMonitoringRules.OverdueThreshold)),
        };
        AddScheduleKindParameters(parameters);
        AddNormalSkipParameters(parameters);
        return parameters;
    }

    /// <inheritdoc />
    public async Task<AdminMonitoringSlotPage> ListScheduleSlotsAsync(AdminMonitoringSlotsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Now();
        var day = AdminMonitoringRules.ResolveSlotDate(query.Date, now);
        var kind = AdminMonitoringRules.NormalizeKind(query.Kind);
        var outcomes = AdminMonitoringRules.NormalizeOutcomes(query.Outcome);
        var skipCode = AdminMonitoringRules.NormalizeSkipCode(query.SkipCode);
        var limit = AdminDirectorySql.Limit(query.Limit);
        var after = AdminDirectorySql.DecodeCursor(query.Cursor);

        // 汇总只受日期和系统租户开关影响（D7），缓存 30 秒；列表不缓存。
        var include = query.IncludeSystemTenants;
        var summary = await cache.GetAsync($"slot-summary|{day.Text}|{(include ? "1" : "0")}", "",
            AdminMonitoringRules.SlotSummaryCacheDuration,
            () => ReadSlotSummaryAsync(day, new AdminMonitoringReadScope(!include), CancellationToken.None), cancellationToken);

        var parameters = SlotParameters(day, now);
        parameters.Add(("@take", limit + 1));
        var scope = new AdminMonitoringReadScope(AdminMonitoringRules.ExcludesSystemTenants(include, query.TenantId), query.TenantId,
            query.SiteId);
        var where = new StringBuilder(" AND ").Append(TenantScopeSql(scope, "p.site_id", parameters));
        if (kind is not null)
        {
            where.Append(CultureInfo.InvariantCulture, $" AND {ScheduleKindSql} = @kind");
            parameters.Add(("@kind", kind));
        }
        if (outcomes.Count > 0)
            where.Append(CultureInfo.InvariantCulture, $" AND {SlotOutcomeSql} IN ({ValueList("@oc", outcomes, parameters)})");
        if (skipCode is not null)
        {
            // 只匹配被跳过的时隙：completed / pending 时隙上的说明码不参与（它们在 noteCode 里）。
            where.Append(" AND sl.status = 'skipped' AND sl.skip_code COLLATE utf8mb4_0900_bin = @skip_code");
            parameters.Add(("@skip_code", skipCode));
        }
        if (query.ProblemOnly) where.Append(CultureInfo.InvariantCulture, $" AND {SlotProblemSql}");
        if (after is { } cursor) where.Append(" AND ").Append(DescendingCursorSql("sl.created_at", "sl.id", cursor, parameters));

        // 派生表里取一页时隙标识，再回表取明细。任何语句都不选 selection_snapshot。
        var sql = $"""
            SELECT BIN_TO_UUID(sl.id), BIN_TO_UUID(t.id), t.name, t.status, BIN_TO_UUID(s.id), s.display_name,
                   BIN_TO_UUID(p.id), p.name, {ScheduleKindSql} AS kind, sl.local_slot_key, p.time_zone, sl.created_at, sl.status,
                   {SlotOutcomeSql} AS outcome, {SlotProblemSql} AS problem, sl.skip_code, sl.skip_message, sl.missed_slots,
                   BIN_TO_UUID(r.id), r.status, r.total_checks, r.succeeded_checks, r.failed_checks
            FROM (
                SELECT sl.id, sl.created_at
                {SlotFromSql}
                {where}
                ORDER BY sl.created_at DESC, sl.id DESC
                LIMIT @take
            ) pg
            JOIN schedule_slots sl ON sl.id = pg.id
            JOIN collection_schedules p ON p.id = sl.schedule_id
            JOIN sites s ON s.id = p.site_id
            JOIN tenants t ON t.id = p.tenant_id
            LEFT JOIN visibility_runs r ON r.id = sl.run_id
            ORDER BY sl.created_at DESC, sl.id DESC;
            """;

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var rows = new List<(AdminMonitoringSlotItem Item, DateTime CreatedAt)>();
        await using (var command = Command(connection, null, sql, parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((ReadSlotItem(reader), reader.GetDateTime(11)));
        var page = rows.Take(limit).ToArray();
        var next = rows.Count > limit ? AdminDirectorySql.EncodeCursor(page[^1].CreatedAt, page[^1].Item.SlotId) : null;
        return new AdminMonitoringSlotPage(day.Text, summary, page.Select(row => row.Item).ToArray(), next);
    }

    private static AdminMonitoringSlotItem ReadSlotItem(MySqlDataReader reader)
    {
        var name = reader.GetString(7);
        var kind = reader.GetString(8);
        var key = reader.GetString(9);
        var status = reader.GetString(12);
        var code = NullString(reader, 15);
        var message = NullString(reader, 16);
        var skipped = status == "skipped";
        AdminMonitoringSlotRun? run = reader.IsDBNull(18) ? null
            : new AdminMonitoringSlotRun(Guid.Parse(reader.GetString(18)), reader.GetString(19),
                new AdminMonitoringSlotRunChecks(Int64(reader, 20), Int64(reader, 21), Int64(reader, 22)));
        return new AdminMonitoringSlotItem(Guid.Parse(reader.GetString(0)),
            Tenant(Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3)),
            new AdminMonitoringSiteRef(Guid.Parse(reader.GetString(4)), reader.GetString(5)),
            new AdminMonitoringScheduleRef(Guid.Parse(reader.GetString(6)), name, kind, AdminMonitoringRules.ScheduleVariant(name)),
            key, reader.GetString(10),
            // 即时 / 补采时隙只对国内平台计划和它取代的 App、网页端计划有意义（15 位键），所以只在这三种类型时判定；13 位常规键不论按哪个轮次时刻生成都不是即时。
            kind is AdminMonitoringScheduleKinds.Domestic or AdminMonitoringScheduleKinds.App or AdminMonitoringScheduleKinds.Web && AppCycleRules.IsInstantSlotKey(key),
            UserAccountSql.Utc(reader.GetDateTime(11)), status, reader.GetString(13), Int64(reader, 14) != 0,
            skipped ? code : null, skipped ? message : null, skipped ? null : code, skipped ? null : message,
            (int)Int64(reader, 17), run);
    }

    /// <summary>
    /// 某一天的时隙汇总，不走缓存（design §3.3、§4.7）：一条分组语句按（租户, 计划类型, 执行结果, 是否异常, 跳过原因码）计数，
    /// 再在 C# 里聚合出计划类型 × 执行结果、跳过原因分布与异常租户；另加此刻的逾期计划数（与日期无关）。
    /// </summary>
    /// <param name="day">北京时间日期。</param>
    /// <param name="scope">读取范围（汇总只看系统租户开关；测试可以限定租户）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    internal async Task<AdminMonitoringSlotSummary> ReadSlotSummaryAsync(AdminMonitoringSlotDay day, AdminMonitoringReadScope scope,
        CancellationToken cancellationToken)
    {
        var now = Now();
        var parameters = SlotParameters(day, now);
        var tenantScope = TenantScopeSql(scope, "p.site_id", parameters);
        var groups = new List<(AdminMonitoringTenantRef Tenant, string Kind, string Outcome, bool Problem, string? SkipCode, long Count)>();
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using (var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(t.id), t.name, t.status, {ScheduleKindSql} AS kind, {SlotOutcomeSql} AS outcome, {SlotProblemSql} AS problem,
                   IF(sl.status = 'skipped', sl.skip_code COLLATE utf8mb4_0900_bin, NULL) AS skip_key, COUNT(*)
            {SlotFromSql}
              AND {tenantScope}
            GROUP BY t.id, t.name, t.status, kind, outcome, problem, skip_key;
            """, parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                groups.Add((Tenant(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2)), reader.GetString(3),
                    reader.GetString(4), Int64(reader, 5) != 0, NullString(reader, 6), reader.GetInt64(7)));
        var overdue = await CountOverdueSchedulesAsync(connection, new AdminMonitoringReadScope(scope.ExcludeSystemTenants), now,
            cancellationToken);

        var byKind = AdminMonitoringScheduleKinds.All.Select(kind =>
        {
            var rows = groups.Where(group => group.Kind == kind).ToArray();
            long Count(string outcome) => rows.Where(row => row.Outcome == outcome).Sum(row => row.Count);
            return new AdminMonitoringSlotKindSummary(kind, rows.Sum(row => row.Count), rows.Where(row => row.Problem).Sum(row => row.Count),
                new AdminMonitoringSlotOutcomeCounts(Count(AdminMonitoringSlotOutcomes.Pending), Count(AdminMonitoringSlotOutcomes.Overdue),
                    Count(AdminMonitoringSlotOutcomes.Skipped), Count(AdminMonitoringSlotOutcomes.Running),
                    Count(AdminMonitoringSlotOutcomes.Succeeded), Count(AdminMonitoringSlotOutcomes.PartialFailed),
                    Count(AdminMonitoringSlotOutcomes.Failed), Count(AdminMonitoringSlotOutcomes.NotCollected),
                    Count(AdminMonitoringSlotOutcomes.Completed)));
        }).ToArray();

        var skipReasons = groups.Where(group => group.Outcome == AdminMonitoringSlotOutcomes.Skipped)
            .GroupBy(group => AdminMonitoringRules.SkipReasonCode(group.SkipCode), StringComparer.Ordinal)
            .Select(reason => new AdminMonitoringSkipReason(reason.Key, reason.Sum(group => group.Count),
                reason.Select(group => group.Tenant.TenantId).Distinct().Count(), AdminMonitoringRules.IsNormalSkip(reason.Key)))
            .OrderByDescending(reason => reason.Count).ThenBy(reason => reason.Code, StringComparer.Ordinal)
            .ToArray();

        var problemTenants = groups.Where(group => group.Problem)
            .GroupBy(group => group.Tenant.TenantId)
            .Select(tenant => new AdminMonitoringProblemTenant(tenant.First().Tenant, tenant.Sum(group => group.Count),
                AdminMonitoringRules.MostFrequent(tenant.Select(group => (AdminMonitoringRules.ProblemReason(group.Outcome,
                    group.Outcome == AdminMonitoringSlotOutcomes.Skipped ? "skipped" : null, group.SkipCode), group.Count)))
                ?? AdminMonitoringRules.UnknownCode))
            .OrderByDescending(tenant => tenant.ProblemSlots)
            .ThenBy(tenant => tenant.Tenant.Name, StringComparer.Ordinal)
            .ThenBy(tenant => tenant.Tenant.TenantId)
            .ToArray();
        return new AdminMonitoringSlotSummary(byKind, skipReasons, problemTenants.Take(AdminMonitoringRules.ProblemTenantLimit).ToArray(),
            problemTenants.Length, overdue);
    }

    /// <inheritdoc />
    public async Task<AdminMonitoringOverduePage> ListOverdueSchedulesAsync(AdminMonitoringOverdueQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Now();
        var kind = AdminMonitoringRules.NormalizeKind(query.Kind);
        var limit = AdminDirectorySql.Limit(query.Limit);
        var after = AdminDirectorySql.DecodeCursor(query.Cursor);
        var scope = new AdminMonitoringReadScope(AdminMonitoringRules.ExcludesSystemTenants(query.IncludeSystemTenants, query.TenantId),
            query.TenantId, query.SiteId);

        var parameters = new List<(string Name, object? Value)> { ("@take", limit + 1) };
        var where = new StringBuilder(OverdueWhereSql(scope, now, parameters));
        if (kind is not null)
        {
            AddScheduleKindParameters(parameters);
            where.Append(CultureInfo.InvariantCulture, $" AND {ScheduleKindSql} = @kind");
            parameters.Add(("@kind", kind));
        }
        if (after is { } cursor)
        {
            // 正序游标：(next_slot_at, id) > (@c_at, @c_id)。
            where.Append(" AND (p.next_slot_at > @c_at OR (p.next_slot_at = @c_at AND p.id > UUID_TO_BIN(@c_id)))");
            parameters.Add(("@c_at", cursor.CreatedAt));
            parameters.Add(("@c_id", cursor.Id.ToString()));
        }

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var rows = new List<(AdminMonitoringOverdueSchedule Item, DateTime NextSlotAt)>();
        await using (var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(p.id), p.name, p.next_slot_at, p.time_zone, BIN_TO_UUID(t.id), t.name, t.status, BIN_TO_UUID(s.id), s.display_name
            FROM collection_schedules p
            JOIN tenants t ON t.id = p.tenant_id
            JOIN sites s ON s.id = p.site_id
            WHERE {where}
            ORDER BY p.next_slot_at, p.id
            LIMIT @take;
            """, parameters))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(1);
                var nextSlot = reader.GetDateTime(2);
                var nextSlotAt = UserAccountSql.Utc(nextSlot);
                rows.Add((new AdminMonitoringOverdueSchedule(Guid.Parse(reader.GetString(0)), name, AdminMonitoringRules.ScheduleKind(name),
                    AdminMonitoringRules.ScheduleVariant(name),
                    Tenant(Guid.Parse(reader.GetString(4)), reader.GetString(5), reader.GetString(6)),
                    new AdminMonitoringSiteRef(Guid.Parse(reader.GetString(7)), reader.GetString(8)), nextSlotAt,
                    Math.Max(0L, (long)Math.Floor((now - nextSlotAt).TotalSeconds)), reader.GetString(3)), nextSlot));
            }
        var page = rows.Take(limit).ToArray();
        var next = rows.Count > limit ? AdminDirectorySql.EncodeCursor(page[^1].NextSlotAt, page[^1].Item.ScheduleId) : null;
        return new AdminMonitoringOverduePage(page.Select(row => row.Item).ToArray(), next);
    }

    // 逾期计划（design §4.8）：已启用且下一个时隙时间不晚于当前时间 − 15 分钟，走 ix_collection_schedules_due (enabled, next_slot_at, id)。
    // 列表与汇总计数共用这一段条件；外层把计划表命名为 p、租户命名为 t、品牌命名为 s。
    private static string OverdueWhereSql(AdminMonitoringReadScope scope, DateTimeOffset now, List<(string Name, object? Value)> parameters)
    {
        parameters.Add(("@overdue_before", UserAccountSql.Param(now - AdminMonitoringRules.OverdueThreshold)));
        return $"p.enabled = TRUE AND p.next_slot_at <= @overdue_before AND {TenantScopeSql(scope, "p.site_id", parameters)}";
    }

    private static async Task<long> CountOverdueSchedulesAsync(MySqlConnection connection, AdminMonitoringReadScope scope,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var parameters = new List<(string Name, object? Value)>();
        await using var command = Command(connection, null, $"""
            SELECT COUNT(*)
            FROM collection_schedules p
            JOIN tenants t ON t.id = p.tenant_id
            JOIN sites s ON s.id = p.site_id
            WHERE {OverdueWhereSql(scope, now, parameters)};
            """, parameters);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }
}
