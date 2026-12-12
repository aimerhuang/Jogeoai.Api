using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 系统管理员只读视角的视图会话（Trellis 12-12-admin-view-backend，迁移 077）的显式 SQL 实现。
/// <list type="bullet">
/// <item>创建：不读库的校验（原因、租户标识）在打开连接之前完成 → 开事务锁操作人自己的 <c>auth_users</c> 行并复核系统管理员标记
/// → 读租户（不加锁）与品牌归属 → 锁住同一管理员对同一租户未结束的行并关闭它 → 新建一行 → 同事务写审计 → 提交。</item>
/// <item>结束：锁住视图会话行 → 不存在或不是自己的 404 → 已结束或已到期回滚并返回 Changed = false → 关闭、写审计、提交。</item>
/// <item>加锁顺序：创建为 <c>auth_users</c> → <c>admin_view_sessions</c> → <c>admin_audit_events</c>；结束为 <c>admin_view_sessions</c> →
/// <c>admin_audit_events</c>。都不锁 <c>tenants</c>、<c>sites</c>、成员、时隙与计划行，不会与租户写入、冻结或时隙事务成环。
/// 整个事务遇 1213 / 1205 最多重试 3 次。</item>
/// <item>时间：<c>created_at</c>、<c>expires_at</c>、<c>ended_at</c> 与有效性判断都用应用时钟（<see cref="TimeProvider"/>）。</item>
/// <item>未执行 077（1146）：三个方法都抛出 503 <see cref="AdminViewSessionRules.SchemaNotMigratedCode"/>。审计表（072）未迁移时
/// 沿用 <see cref="AdminAuditWriter"/> 的行为：视图会话照常创建并记一条 Warning。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（迁移 072）。</param>
/// <param name="timeProvider">应用时钟。</param>
/// <param name="logger">日志；创建与真正结束时记一条 Information（动作、租户、视图会话、操作人），不记原因原文。</param>
public sealed class AdminViewSessionStore(MySqlDatabase database, AdminAuditWriter audit, TimeProvider timeProvider,
    ILogger<AdminViewSessionStore>? logger = null) : IAdminViewSessionStore
{
    /// <inheritdoc />
    public async Task<AdminViewSessionView> StartAsync(AdminViewSessionCreateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        if (request.TenantId is not { } tenantId || tenantId == Guid.Empty)
            throw AdminViewSessionRules.Error(AdminViewSessionRules.InvalidTenantCode);
        var siteId = request.SiteId;

        var view = await Guard(() => InTransactionAsync(database, async (connection, transaction) =>
        {
            // The operator's own row first: serializes concurrent starts by the same administrator and re-checks the flag inside the
            // transaction (revoked or disabled after the controller check).
            var operatorRow = await LockUserAsync(connection, transaction, actor.UserId, cancellationToken);
            if (operatorRow is null || operatorRow.Status != Active || !operatorRow.IsSystemAdmin)
                throw AdminViewSessionRules.Error(AdminViewSessionRules.AdminRequiredCode);

            var tenant = await ReadTenantAsync(connection, transaction, tenantId, cancellationToken)
                ?? throw AdminViewSessionRules.Error(AdminViewSessionRules.TenantNotFoundCode);
            if (siteId is { } site && !await SiteBelongsAsync(connection, transaction, tenantId, site, cancellationToken))
                throw AdminViewSessionRules.Error(AdminViewSessionRules.SiteNotFoundCode);

            var now = Db(timeProvider.GetUtcNow());
            Guid? renewedFrom = null;
            if (await LockOpenAsync(connection, transaction, actor.UserId, tenantId, cancellationToken) is { } open)
            {
                var stillValid = open.ExpiresAt > now;
                await ExecuteAsync(connection, transaction, """
                    UPDATE admin_view_sessions SET ended_at = @now, end_reason = @reason WHERE id = UUID_TO_BIN(@id);
                    """, cancellationToken, ("@now", Param(now)),
                    ("@reason", stillValid ? AdminViewSessionRules.EndReasonRenewed : AdminViewSessionRules.EndReasonExpired),
                    ("@id", open.Id.ToString()));
                if (stillValid) renewedFrom = open.Id;
            }

            var id = Guid.NewGuid();
            var expiresAt = Db(now + AdminViewSessionRules.Lifetime);
            await ExecuteAsync(connection, transaction, """
                INSERT INTO admin_view_sessions (id, admin_user_id, tenant_id, site_id, reason, created_at, expires_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@admin), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @reason, @created, @expires);
                """, cancellationToken, ("@id", id.ToString()), ("@admin", actor.UserId.ToString()), ("@tenant", tenantId.ToString()),
                ("@site", siteId?.ToString()), ("@reason", reason), ("@created", Param(now)), ("@expires", Param(expiresAt)));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ImpersonationViewStart,
                AdminAuditTargetTypes.Impersonation, id.ToString("D"), tenantId, reason, null,
                new ImpersonationViewStartAuditSummary(tenantId, siteId, expiresAt, renewedFrom)), cancellationToken);
            return new AdminViewSessionView(id, new AdminViewSessionTenantView(tenantId, tenant.Name, tenant.Status, SystemTenants.IsSystem(tenantId)),
                siteId, expiresAt);
        }, cancellationToken));

        LogApplied(AdminAuditActions.ImpersonationViewStart, tenantId, view.ViewSessionId, actor);
        return view;
    }

    /// <inheritdoc />
    public async Task<AdminViewSessionEndResult> EndAsync(Guid viewSessionId, AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var (result, tenantId) = await Guard(() => InTransactionAsync(database, async (connection, transaction) =>
        {
            SessionRow? row;
            await using (var command = Command(connection, transaction, """
                SELECT BIN_TO_UUID(admin_user_id), BIN_TO_UUID(tenant_id), expires_at, ended_at
                FROM admin_view_sessions WHERE id = UUID_TO_BIN(@id) FOR UPDATE;
                """, ("@id", viewSessionId.ToString())))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                row = await reader.ReadAsync(cancellationToken)
                    ? new SessionRow(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Utc(reader.GetDateTime(2)), Utc(reader, 3))
                    : null;
            // Somebody else's session answers exactly like a missing one.
            if (row is null || row.AdminUserId != actor.UserId)
                throw AdminViewSessionRules.Error(AdminViewSessionRules.SessionNotFoundCode);

            var now = Db(timeProvider.GetUtcNow());
            if (row.EndedAt is not null || row.ExpiresAt <= now)
            {
                await transaction.RollbackAsync(cancellationToken);
                return (new AdminViewSessionEndResult(viewSessionId, false, row.EndedAt ?? row.ExpiresAt), row.TenantId);
            }

            await ExecuteAsync(connection, transaction, """
                UPDATE admin_view_sessions SET ended_at = @now, end_reason = @reason WHERE id = UUID_TO_BIN(@id);
                """, cancellationToken, ("@now", Param(now)), ("@reason", AdminViewSessionRules.EndReasonEnded), ("@id", viewSessionId.ToString()));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ImpersonationViewEnd,
                AdminAuditTargetTypes.Impersonation, viewSessionId.ToString("D"), row.TenantId, null, null,
                new ImpersonationViewEndAuditSummary(now)), cancellationToken);
            return (new AdminViewSessionEndResult(viewSessionId, true, now), row.TenantId);
        }, cancellationToken));

        if (result.Changed) LogApplied(AdminAuditActions.ImpersonationViewEnd, tenantId, viewSessionId, actor);
        return result;
    }

    /// <inheritdoc />
    public Task<AdminViewGrantLookup> FindGrantAsync(Guid adminUserId, Guid tenantId, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            // tenants by primary key, admin_view_sessions by uq_admin_view_sessions_open: at most one row each.
            await using var command = Command(connection, null, """
                SELECT t.status, BIN_TO_UUID(s.id), s.expires_at
                FROM tenants t
                LEFT JOIN admin_view_sessions s
                       ON s.admin_user_id = UUID_TO_BIN(@admin) AND s.open_key = t.id AND s.expires_at > @now
                WHERE t.id = UUID_TO_BIN(@tenant) AND t.deleted_at IS NULL
                LIMIT 1;
                """, ("@admin", adminUserId.ToString()), ("@tenant", tenantId.ToString()), ("@now", Param(timeProvider.GetUtcNow())));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return AdminViewGrantLookup.TenantMissing;
            return reader.IsDBNull(1)
                ? new AdminViewGrantLookup(true, reader.GetString(0), null, null)
                : new AdminViewGrantLookup(true, reader.GetString(0), Guid.Parse(reader.GetString(1)), Utc(reader.GetDateTime(2)));
        });

    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            // auth_users, tenants and sites always exist; the audit writer absorbs its own 1146. A missing table here is 077's.
            throw AdminViewSessionRules.Error(AdminViewSessionRules.SchemaNotMigratedCode);
        }
    }

    private static async Task<TenantRow?> ReadTenantAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            "SELECT name, status FROM tenants WHERE id = UUID_TO_BIN(@tenant) AND deleted_at IS NULL;", ("@tenant", tenantId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new TenantRow(reader.GetString(0), reader.GetString(1)) : null;
    }

    private static async Task<bool> SiteBelongsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        CancellationToken cancellationToken)
    {
        // Only ownership counts: the brand's status does not matter, it only records where the administrator came in.
        await using var command = Command(connection, transaction,
            "SELECT EXISTS (SELECT 1 FROM sites WHERE id = UUID_TO_BIN(@site) AND tenant_id = UUID_TO_BIN(@tenant));",
            ("@site", siteId.ToString()), ("@tenant", tenantId.ToString()));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<OpenRow?> LockOpenAsync(MySqlConnection connection, MySqlTransaction transaction, Guid adminUserId, Guid tenantId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT BIN_TO_UUID(id), expires_at FROM admin_view_sessions
            WHERE admin_user_id = UUID_TO_BIN(@admin) AND open_key = UUID_TO_BIN(@tenant) FOR UPDATE;
            """, ("@admin", adminUserId.ToString()), ("@tenant", tenantId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new OpenRow(Guid.Parse(reader.GetString(0)), Utc(reader.GetDateTime(1))) : null;
    }

    private void LogApplied(string action, Guid tenantId, Guid viewSessionId, AdminActor actor)
        => logger?.LogInformation("后台只读视角操作 {Action} 已完成：租户 {TenantId}，视图会话 {ViewSessionId}，操作人 {ActorUserId}。",
            action, tenantId, viewSessionId, actor.UserId);

    private sealed record TenantRow(string Name, string Status);

    private sealed record OpenRow(Guid Id, DateTimeOffset ExpiresAt);

    private sealed record SessionRow(Guid AdminUserId, Guid TenantId, DateTimeOffset ExpiresAt, DateTimeOffset? EndedAt);
}
