using Jogeoai.Application;
using System.Globalization;
using System.Text;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

public sealed partial class AdminTenantStore
{
    private const string FreeTrial = "free_trial";
    private const string ExpiryExpired = "expired";
    private const string ExpiryExpiring = "expiring";
    private const string ExpiryNone = "none";
    private const int DefaultExpiringDays = 7;
    private const int MaxExpiringDays = 90;
    private const int MaxPlanCodeLength = 32;
    private const int MaxDetailMembers = 200;
    private const int MaxDetailBrands = 200;
    private const int RecentLedgerEntries = 10;
    private static readonly TimeSpan ChecksWindow = TimeSpan.FromDays(7);

    // 到期筛选与行里的到期状态是同一条规则（ExpiryState 是它的 C# 写法）。s 是 tenant_subscriptions；没有订阅行的租户两者都不匹配。
    private const string ExpiredSql =
        "(s.source = 'expiry' OR (s.plan_code <> 'free_trial' AND s.expires_at IS NOT NULL AND s.expires_at <= @now))";

    private const string ExpiringSql = "(s.plan_code <> 'free_trial' AND s.expires_at > @now AND s.expires_at <= @expiring_until)";

    /// <inheritdoc />
    public async Task<AdminTenantPage> ListAsync(AdminTenantListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // 1. Everything that can be rejected without the database.
        var limit = AdminDirectorySql.Limit(query.Limit);
        var search = AdminDirectorySql.Search(query.Q);
        var status = NormalizeStatusFilter(query.Status);
        var expiry = NormalizeExpiryFilter(query.Expiry);
        if (query.ExpiringWithinDays is < 1 or > MaxExpiringDays)
            throw AdminDirectorySql.InvalidQuery($"expiringWithinDays 必须在 1–{MaxExpiringDays}。");
        // The window only takes effect together with expiry=expiring; rows otherwise show their state against the default window.
        var expiringDays = expiry == ExpiryExpiring ? query.ExpiringWithinDays ?? DefaultExpiringDays : DefaultExpiringDays;
        var memberEmail = NormalizeMemberEmail(query.MemberEmail);
        var planCode = NormalizePlanCode(query.PlanCode);
        var after = AdminDirectorySql.DecodeCursor(query.Cursor);
        var open = OpenTenants();
        var now = Db(timeProvider.GetUtcNow());

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (planCode is not null && !await PlanExistsAsync(connection, planCode, cancellationToken))
            throw AdminDirectorySql.InvalidQuery("planCode 不存在。");
        // An empty open list: nobody is open, and an empty IN () is never generated. Open to every tenant: nobody is closed.
        if ((query.AppChannelOpen == true && open.IsEmpty) || (query.AppChannelOpen == false && open.All)) return new AdminTenantPage([], null);

        // 2. The page. Dynamic WHERE, one extra row to know whether there is a next page.
        var sql = new StringBuilder("""
            SELECT BIN_TO_UUID(t.id), t.name, t.status, t.created_at
            FROM tenants t
            LEFT JOIN tenant_subscriptions s ON s.tenant_id = t.id
            WHERE t.deleted_at IS NULL
            """);
        var parameters = new List<(string Name, object? Value)>
        {
            ("@take", limit + 1), ("@now", Param(now)), ("@expiring_until", Param(now.AddDays(expiringDays))),
        };
        if (after is { } cursor)
        {
            sql.Append(" AND (t.created_at < @c_at OR (t.created_at = @c_at AND t.id < UUID_TO_BIN(@c_id)))");
            parameters.Add(("@c_at", cursor.CreatedAt));
            parameters.Add(("@c_id", cursor.Id.ToString()));
        }
        if (search is not null)
        {
            // tenants.name uses the table default utf8mb4_0900_ai_ci, so LIKE is already case-insensitive.
            sql.Append(" AND t.name LIKE @q ESCAPE '!'");
            parameters.Add(("@q", AdminDirectorySql.Like(search)));
        }
        if (query.TenantId is { } tenantId)
        {
            sql.Append(" AND t.id = UUID_TO_BIN(@tenant)");
            parameters.Add(("@tenant", tenantId.ToString()));
        }
        if (status is not null)
        {
            sql.Append(" AND t.status = @status");
            parameters.Add(("@status", status));
        }
        if (memberEmail is not null)
        {
            // Any membership status. auth_users.email is utf8mb4_0900_bin and stored normalized: exact match on uq_auth_users_email.
            sql.Append("""
                 AND EXISTS (SELECT 1 FROM tenant_members m JOIN auth_users u ON u.id = m.user_id
                             WHERE m.tenant_id = t.id AND u.email = @member_email)
                """);
            parameters.Add(("@member_email", memberEmail));
        }
        if (planCode is not null)
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND {TenantUsageSql.EffectivePlan("@now")} = @plan_code");
            parameters.Add(("@plan_code", planCode));
        }
        if (expiry is not null) sql.Append(" AND ").Append(expiry == ExpiryExpired ? ExpiredSql : ExpiringSql);
        if (query.AppChannelOpen is { } wantOpen && !open.IsEmpty && !open.All)
            sql.Append(CultureInfo.InvariantCulture,
                $" AND t.id {(wantOpen ? "IN" : "NOT IN")} ({AdminDirectorySql.IdList("@open", open.Tenants, parameters)})");
        sql.Append(" ORDER BY t.created_at DESC, t.id DESC LIMIT @take;");

        var rows = new List<TenantRow>();
        await using (var command = Command(connection, null, sql.ToString(), parameters.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new TenantRow(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3)));

        // 3. Per-page aggregates, one statement each, at most 100 tenant ids.
        var page = rows.Take(limit).ToArray();
        var ids = page.Select(row => row.TenantId).ToArray();
        var owners = await ReadOwnersAsync(connection, ids, cancellationToken);
        var plans = await ReadPlansAsync(connection, ids, now, cancellationToken);
        var credits = await ReadCreditsAsync(connection, ids, cancellationToken);
        var brands = await ReadTenantCountsAsync(connection, ids, list => $"""
            SELECT BIN_TO_UUID(tenant_id), COUNT(*) FROM sites
            WHERE tenant_id IN ({list}) AND {TenantUsageSql.ActiveBrand}
            GROUP BY tenant_id;
            """, null, cancellationToken);
        var members = await ReadTenantCountsAsync(connection, ids, list => $"""
            SELECT BIN_TO_UUID(tenant_id), COUNT(*) FROM tenant_members
            WHERE tenant_id IN ({list}) AND {TenantUsageSql.SeatedMember}
            GROUP BY tenant_id;
            """, null, cancellationToken);
        var prompts = await ReadTenantCountsAsync(connection, ids, list => $"""
            SELECT BIN_TO_UUID(s.tenant_id), COUNT(*) FROM {TenantUsageSql.PromptsWithBrand}
            WHERE s.tenant_id IN ({list}) AND {TenantUsageSql.ActivePrompt}
            GROUP BY s.tenant_id;
            """, null, cancellationToken);
        // Every check created in the last 7 × 24 hours, whatever its status or channel (ix_visibility_checks_tenant_created).
        var checks = await ReadTenantCountsAsync(connection, ids, list => $"""
            SELECT BIN_TO_UUID(tenant_id), COUNT(*) FROM visibility_checks
            WHERE tenant_id IN ({list}) AND created_at >= @since
            GROUP BY tenant_id;
            """, ("@since", Param(now - ChecksWindow)), cancellationToken);

        var items = page.Select(row =>
        {
            var plan = plans.GetValueOrDefault(row.TenantId);
            var account = credits.GetValueOrDefault(row.TenantId);
            return new AdminTenantListItem(row.TenantId, row.Name, row.Status, SystemTenants.IsSystem(row.TenantId), Utc(row.CreatedAt),
                owners.GetValueOrDefault(row.TenantId), plan?.ToView(now, expiringDays), account.Available, account.Reserved,
                new UsageItem((int)brands.GetValueOrDefault(row.TenantId), plan?.MaxBrands),
                new UsageItem((int)prompts.GetValueOrDefault(row.TenantId), plan?.MaxPrompts),
                new UsageItem((int)members.GetValueOrDefault(row.TenantId), plan?.MaxMembers),
                checks.GetValueOrDefault(row.TenantId), open.Contains(row.TenantId));
        }).ToArray();
        var next = rows.Count > limit && page.Length > 0 ? AdminDirectorySql.EncodeCursor(page[^1].CreatedAt, page[^1].TenantId) : null;
        return new AdminTenantPage(items, next);
    }

    /// <inheritdoc />
    public async Task<AdminTenantDetailView> GetAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var tenant = tenantId.ToString();

        // 1. Tenant row.
        string name, status;
        DateTimeOffset createdAt, updatedAt;
        await using (var command = Command(connection, null, """
            SELECT name, status, created_at, updated_at FROM tenants
            WHERE id = UUID_TO_BIN(@tenant) AND deleted_at IS NULL;
            """, ("@tenant", tenant)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw TenantNotFound();
            name = reader.GetString(0);
            status = reader.GetString(1);
            createdAt = Utc(reader.GetDateTime(2));
            updatedAt = Utc(reader.GetDateTime(3));
        }

        // 2. Freeze information comes from the latest tenant.freeze audit row, written in the same transaction as the status change.
        var freeze = TenantStatuses.IsFrozen(status) ? await ReadFreezeAsync(connection, tenantId, cancellationToken) : null;

        // 3. Members (every status, owners first) and their total.
        var memberItems = new List<AdminTenantMemberView>();
        var memberTotal = 0;
        await using (var command = Command(connection, null, """
            SELECT BIN_TO_UUID(u.id), u.email, u.display_name, u.status, m.role, m.status, m.created_at
            FROM tenant_members m JOIN auth_users u ON u.id = m.user_id
            WHERE m.tenant_id = UUID_TO_BIN(@tenant)
            ORDER BY (m.role = 'owner') DESC, m.created_at, m.user_id
            LIMIT @limit;
            SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant), ("@limit", MaxDetailMembers)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                memberItems.Add(new AdminTenantMemberView(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    Utc(reader.GetDateTime(6))));
            if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
                memberTotal = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        }

        // 4. Subscription and quota: the admin subscription view itself, so the two endpoints cannot disagree.
        AdminTenantSubscriptionView? subscription;
        try
        {
            subscription = await subscriptions.GetForAdminAsync(tenantId, cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.Code == "SUBSCRIPTION_NOT_FOUND")
        {
            // Only the system tenants have no subscription row.
            subscription = null;
        }

        // 5. Credits: read the account directly (ICreditStore.GetAccountAsync would INSERT IGNORE a row); no row counts as zero.
        decimal available = 0, reserved = 0, lifetimeGranted = 0, lifetimeCaptured = 0;
        var entries = new List<AdminTenantLedgerEntryView>();
        await using (var command = Command(connection, null, """
            SELECT available_credits, reserved_credits, lifetime_granted, lifetime_captured FROM credit_accounts
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            SELECT BIN_TO_UUID(id), entry_type, amount, balance_after, reason, created_at FROM credit_ledger
            WHERE tenant_id = UUID_TO_BIN(@tenant)
            ORDER BY created_at DESC, id DESC
            LIMIT @limit;
            """, ("@tenant", tenant), ("@limit", RecentLedgerEntries)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                available = reader.GetDecimal(0);
                reserved = reader.GetDecimal(1);
                lifetimeGranted = reader.GetDecimal(2);
                lifetimeCaptured = reader.GetDecimal(3);
            }
            if (await reader.NextResultAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                    entries.Add(new AdminTenantLedgerEntryView(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetDecimal(2),
                        reader.GetDecimal(3), reader.IsDBNull(4) ? null : reader.GetString(4), Utc(reader.GetDateTime(5))));
        }

        // 6. Brands (archived ones included, oldest first) with the same monitoring-state expression the brand directory uses.
        var open = OpenTenants();
        var brandRows = new List<(Guid SiteId, string Name, string? Host, string Status, DateTime CreatedAt, string Monitoring)>();
        var brandTotal = 0;
        var brandParameters = new List<(string Name, object? Value)> { ("@tenant", tenant), ("@limit", MaxDetailBrands) };
        AdminSiteDirectoryStore.AddMonitoringStateParameters(brandParameters, open);
        await using (var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(s.id), s.display_name, s.host, s.status, s.created_at,
                   {AdminSiteDirectoryStore.MonitoringStateSql(open)} AS monitoring_state
            FROM sites s
            WHERE s.tenant_id = UUID_TO_BIN(@tenant)
            ORDER BY s.created_at, s.id
            LIMIT @limit;
            SELECT COUNT(*) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, brandParameters.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                brandRows.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3), reader.GetDateTime(4), reader.GetString(5)));
            if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
                brandTotal = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        }
        var siteIds = brandRows.Select(row => row.SiteId).ToArray();
        var activePrompts = await AdminSiteDirectoryStore.ReadActivePromptsAsync(connection, siteIds, cancellationToken);
        var enabledTargets = await AdminSiteDirectoryStore.ReadEnabledTargetsAsync(connection, siteIds, cancellationToken);
        var brandItems = brandRows.Select(row => new AdminTenantBrandView(row.SiteId, row.Name, row.Host, row.Status,
            activePrompts.GetValueOrDefault(row.SiteId), enabledTargets.GetValueOrDefault(row.SiteId), row.Monitoring,
            Utc(row.CreatedAt))).ToArray();

        // 7. Features. Active MCP tokens of this tenant (044 is a prerequisite of the current API).
        int activeMcpTokens;
        await using (var command = Command(connection, null, """
            SELECT COUNT(*) FROM mcp_access_tokens
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
            """, ("@tenant", tenant)))
            activeMcpTokens = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        return new AdminTenantDetailView(
            new AdminTenantBaseView(tenantId, name, status, SystemTenants.IsSystem(tenantId), createdAt, updatedAt, freeze),
            new AdminTenantMembersView(memberItems, memberTotal),
            subscription,
            new AdminTenantCreditsView(available, reserved, lifetimeGranted, lifetimeCaptured, entries),
            new AdminTenantBrandsView(brandItems, brandTotal),
            new AdminTenantFeaturesView(subscription?.Subscription.Plan.Features, open.Contains(tenantId),
                tenantId == FreeCheckDefinition.TenantId, activeMcpTokens));
    }

    /// <summary>最近一条冻结审计记录；072 未执行（1146）或没有记录时为空。</summary>
    private static async Task<AdminTenantFreezeView?> ReadFreezeAsync(MySqlConnection connection, Guid tenantId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = Command(connection, null, """
                SELECT e.created_at, e.reason, BIN_TO_UUID(e.actor_user_id), u.email, u.display_name
                FROM admin_audit_events e LEFT JOIN auth_users u ON u.id = e.actor_user_id
                WHERE e.target_type = @target_type AND e.target_id = @target_id AND e.action = @action
                ORDER BY e.seq DESC LIMIT 1;
                """, ("@target_type", AdminAuditTargetTypes.Tenant), ("@target_id", tenantId.ToString("D")),
                ("@action", AdminAuditActions.TenantFreeze));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            return new AdminTenantFreezeView(Utc(reader.GetDateTime(0)), reader.IsDBNull(1) ? null : reader.GetString(1),
                Guid.Parse(reader.GetString(2)), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            return null;
        }
    }

    /// <summary>每个租户的所有者：最早加入的 active owner。</summary>
    private static async Task<Dictionary<Guid, AdminTenantOwnerView>> ReadOwnersAsync(MySqlConnection connection,
        IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken)
    {
        var owners = new Dictionary<Guid, AdminTenantOwnerView>();
        if (tenantIds.Count == 0) return owners;
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@t", tenantIds, parameters);
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(m.tenant_id), BIN_TO_UUID(u.id), u.email, u.display_name
            FROM tenant_members m JOIN auth_users u ON u.id = m.user_id
            WHERE m.tenant_id IN ({list}) AND m.role = 'owner' AND m.status = 'active'
            ORDER BY m.tenant_id, m.created_at, m.user_id;
            """, parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            // Rows arrive oldest first within a tenant: keep the first one.
            owners.TryAdd(Guid.Parse(reader.GetString(0)), new AdminTenantOwnerView(Guid.Parse(reader.GetString(1)), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return owners;
    }

    /// <summary>每个租户的生效套餐、三项上限与订阅的原始字段；没有订阅行的租户不在结果里。</summary>
    private static async Task<Dictionary<Guid, PlanRow>> ReadPlansAsync(MySqlConnection connection, IReadOnlyList<Guid> tenantIds,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var plans = new Dictionary<Guid, PlanRow>();
        if (tenantIds.Count == 0) return plans;
        var parameters = new List<(string Name, object? Value)> { ("@now", Param(now)) };
        var list = AdminDirectorySql.IdList("@t", tenantIds, parameters);
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(s.tenant_id), p.code, p.name, p.max_brands, p.max_members, p.max_prompts,
                   s.plan_code, s.source, s.expires_at
            FROM tenant_subscriptions s
            JOIN subscription_plans p ON p.code = {TenantUsageSql.EffectivePlan("@now")}
            WHERE s.tenant_id IN ({list});
            """, parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            plans[Guid.Parse(reader.GetString(0))] = new PlanRow(reader.GetString(1), reader.GetString(2), NullableInt(reader, 3),
                NullableInt(reader, 4), NullableInt(reader, 5), reader.GetString(6), reader.GetString(7), Utc(reader, 8));
        return plans;
    }

    private static async Task<Dictionary<Guid, (decimal Available, decimal Reserved)>> ReadCreditsAsync(MySqlConnection connection,
        IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken)
    {
        var credits = new Dictionary<Guid, (decimal Available, decimal Reserved)>();
        if (tenantIds.Count == 0) return credits;
        var parameters = new List<(string Name, object? Value)>();
        var list = AdminDirectorySql.IdList("@t", tenantIds, parameters);
        await using var command = Command(connection, null, $"""
            SELECT BIN_TO_UUID(tenant_id), available_credits, reserved_credits FROM credit_accounts
            WHERE tenant_id IN ({list});
            """, parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            credits[Guid.Parse(reader.GetString(0))] = (reader.GetDecimal(1), reader.GetDecimal(2));
        return credits;
    }

    /// <summary>执行一条「租户标识, COUNT(*)」的分组语句；没有行的租户不在结果里（按 0 处理）。</summary>
    private static async Task<Dictionary<Guid, long>> ReadTenantCountsAsync(MySqlConnection connection, IReadOnlyList<Guid> tenantIds,
        Func<string, string> sql, (string Name, object? Value)? extra, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, long>();
        if (tenantIds.Count == 0) return counts;
        var parameters = new List<(string Name, object? Value)>();
        if (extra is { } parameter) parameters.Add(parameter);
        var list = AdminDirectorySql.IdList("@t", tenantIds, parameters);
        await using var command = Command(connection, null, sql(list), parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            counts[Guid.Parse(reader.GetString(0))] = reader.GetInt64(1);
        return counts;
    }

    private static async Task<bool> PlanExistsAsync(MySqlConnection connection, string planCode, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, "SELECT 1 FROM subscription_plans WHERE code = @code;", ("@code", planCode));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// 到期状态，与列表的到期筛选同一条规则：来源为 expiry，或付费套餐的到期时间已过 → expired；
    /// 付费套餐未到期且在窗口内到期 → expiring；其余 → none。
    /// </summary>
    internal static string ExpiryState(string planCode, string source, DateTimeOffset? expiresAt, DateTimeOffset now, int expiringDays)
    {
        var paid = planCode != FreeTrial;
        if (source == "expiry" || (paid && expiresAt is { } past && past <= now)) return ExpiryExpired;
        if (paid && expiresAt is { } soon && soon > now && soon <= now.AddDays(expiringDays)) return ExpiryExpiring;
        return ExpiryNone;
    }

    // The App channel's open tenants: the list, or every tenant when AppChannel:OpenToAllTenants is on.
    private AppTenantScope OpenTenants() => appChannel?.Value.Scope() ?? AppTenantScope.Closed;

    private static string? NormalizeStatusFilter(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        var value = status.Trim();
        return TenantStatuses.IsSwitchable(value) ? value : throw AdminDirectorySql.InvalidQuery("status 只能是 active 或 frozen。");
    }

    private static string? NormalizeExpiryFilter(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry)) return null;
        var value = expiry.Trim();
        return value is ExpiryExpired or ExpiryExpiring
            ? value
            : throw AdminDirectorySql.InvalidQuery("expiry 只能是 expired 或 expiring。");
    }

    /// <summary>成员邮箱按登录时的规则规范化后精确匹配；格式不对的邮箱不可能对应任何用户，按参数非法处理。</summary>
    private static string? NormalizeMemberEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        try
        {
            return IdentityStore.NormalizeEmail(email);
        }
        catch (CollectorStoreException)
        {
            throw AdminDirectorySql.InvalidQuery("memberEmail 格式无效。");
        }
    }

    private static string? NormalizePlanCode(string? planCode)
    {
        if (string.IsNullOrWhiteSpace(planCode)) return null;
        var value = planCode.Trim();
        return value.Length > MaxPlanCodeLength ? throw AdminDirectorySql.InvalidQuery("planCode 不存在。") : value;
    }

    private static int? NullableInt(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private sealed record TenantRow(Guid TenantId, string Name, string Status, DateTime CreatedAt);

    /// <summary>生效套餐（编码、名称、三项上限）与订阅行的原始字段（套餐、来源、到期时间）。</summary>
    private sealed record PlanRow(string Code, string Name, int? MaxBrands, int? MaxMembers, int? MaxPrompts, string PlanCode,
        string Source, DateTimeOffset? ExpiresAt)
    {
        /// <summary>到期时间的显示沿用订阅视图的做法：已到期时为空。</summary>
        internal AdminTenantPlanView ToView(DateTimeOffset now, int expiringDays)
            => new(Code, Name, ExpiresAt is { } at && at > now ? at : null, ExpiryState(PlanCode, Source, ExpiresAt, now, expiringDays));
    }
}
