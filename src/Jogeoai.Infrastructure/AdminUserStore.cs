using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台用户管理（Trellis 12-10-admin-user-management）的显式 SQL 实现。
/// <list type="bullet">
/// <item>写操作的骨架：不读库的校验（原因、取值、自我保护）在打开连接之前完成 → 开事务、先锁用户行再碰其他表 → 读最新状态做 404 / 409 校验
/// → 无变化时回滚并返回 Changed = false（不写审计）→ 业务更新、同事务写审计、提交。整个事务遇 1213 / 1205 最多重试 3 次。</item>
/// <item>最后一个管理员：禁用与撤销系统管理员先快照读出全部系统管理员，再用一条语句按主键顺序锁住「全部系统管理员 + 目标」，
/// 在锁住的最新值里数「除目标外仍是启用状态的系统管理员」，为 0 时 409 LAST_SYSTEM_ADMIN（design §6）。</item>
/// <item>迁移 073 未执行时禁用照常完成，只跳过作废重置链接；详情的重置信息为空。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（迁移 072）。</param>
/// <param name="timeProvider">应用时钟：登录锁定判断、频控行与重置行的时间。</param>
public sealed partial class AdminUserStore(MySqlDatabase database, AdminAuditWriter audit, TimeProvider timeProvider) : IAdminUserStore
{
    private const string ScopeAll = "all";
    private const string ScopeSession = "session";

    /// <inheritdoc />
    public async Task<AdminUserStatusResult> SetStatusAsync(Guid userId, AdminUserStatusRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var target = request.Status?.Trim();
        if (target is not (Active or Disabled))
            throw new CollectorStoreException("INVALID_STATUS", "status 只能是 active 或 disabled。", 400);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        var disabling = target == Disabled;
        if (disabling && userId == actor.UserId) throw CannotModifySelf("不能禁用自己的账号。");

        return await InTransactionAsync(database, async (connection, transaction) =>
        {
            // Disabling always locks every system administrator as well (design §6): the target may have been granted the role
            // after the snapshot, and a single lock path keeps the lock order the same for every caller.
            var (user, locked) = disabling
                ? await LockWithSystemAdministratorsAsync(connection, transaction, userId, cancellationToken)
                : (await LockUserAsync(connection, transaction, userId, cancellationToken), []);
            if (user is null) throw UserNotFound();
            if (user.Status == Pending)
                throw new CollectorStoreException("USER_STATUS_NOT_SWITCHABLE", "待激活账号不能通过此接口切换状态。", 409);
            if (user.Status == target)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new AdminUserStatusResult(userId, user.Status, false, 0, 0);
            }
            if (disabling) EnsureAnotherActiveAdministrator(user, locked);

            await ExecuteAsync(connection, transaction,
                "UPDATE auth_users SET status = @status, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@user);",
                cancellationToken, ("@status", target), ("@user", userId.ToString()));
            var revokedSessions = 0;
            var revokedTokens = 0;
            if (disabling)
            {
                revokedSessions = await ExecuteAsync(connection, transaction, RevokeActiveSessionsSql + ";", cancellationToken,
                    ("@user", userId.ToString()));
                revokedTokens = await ExecuteAsync(connection, transaction, """
                    UPDATE mcp_access_tokens SET revoked_at = UTC_TIMESTAMP(6)
                    WHERE created_by_user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
                    """, cancellationToken, ("@user", userId.ToString()));
                await VoidOpenResetsAsync(connection, transaction, userId, cancellationToken);
            }

            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor,
                disabling ? AdminAuditActions.UserDisable : AdminAuditActions.UserEnable, AdminAuditTargetTypes.User,
                userId.ToString("D"), null, reason, new UserStatusAuditSummary(user.Status),
                disabling ? new UserDisableAfterAuditSummary(target, revokedSessions, revokedTokens) : new UserStatusAuditSummary(target)),
                cancellationToken);
            return new AdminUserStatusResult(userId, target, true, revokedSessions, revokedTokens);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AdminUserSessionsRevokeResult> RevokeSessionsAsync(Guid userId, AdminUserSessionsRevokeRequest request,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var scope = request.Scope?.Trim();
        if (scope is not (ScopeAll or ScopeSession))
            throw new CollectorStoreException("INVALID_SCOPE", "scope 只能是 all 或 session。", 400);
        if (scope == ScopeSession && request.SessionId is null)
            throw new CollectorStoreException("SESSION_ID_REQUIRED", "scope 为 session 时必须提供 sessionId。", 400);
        if (scope == ScopeAll && request.SessionId is not null)
            throw new CollectorStoreException("INVALID_SCOPE", "scope 为 all 时不能提供 sessionId。", 400);
        var reason = AdminAuditReason.NormalizeOptional(request.Reason);
        var sessionId = request.SessionId;

        return await InTransactionAsync(database, async (connection, transaction) =>
        {
            _ = await LockUserAsync(connection, transaction, userId, cancellationToken) ?? throw UserNotFound();
            if (sessionId is { } session)
            {
                await using var owned = Command(connection, transaction, """
                    SELECT 1 FROM auth_sessions WHERE id = UUID_TO_BIN(@session) AND user_id = UUID_TO_BIN(@user);
                    """, ("@session", session.ToString()), ("@user", userId.ToString()));
                if (await owned.ExecuteScalarAsync(cancellationToken) is null)
                    throw new CollectorStoreException("SESSION_NOT_FOUND", "该用户没有这个会话。", 404);
            }

            var revoked = sessionId is { } one
                ? await ExecuteAsync(connection, transaction, RevokeActiveSessionsSql + " AND id = UUID_TO_BIN(@session);",
                    cancellationToken, ("@user", userId.ToString()), ("@session", one.ToString()))
                : await ExecuteAsync(connection, transaction, RevokeActiveSessionsSql + ";", cancellationToken,
                    ("@user", userId.ToString()));
            if (revoked == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new AdminUserSessionsRevokeResult(0);
            }

            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.UserSessionsRevoke,
                AdminAuditTargetTypes.User, userId.ToString("D"), null, reason, null,
                new UserSessionsRevokeAuditSummary(scope, sessionId, revoked)), cancellationToken);
            return new AdminUserSessionsRevokeResult(revoked);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AdminUserUnlockResult> UnlockLoginAsync(Guid userId, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);

        return await InTransactionAsync(database, async (connection, transaction) =>
        {
            var user = await LockUserAsync(connection, transaction, userId, cancellationToken) ?? throw UserNotFound();
            var hash = LoginThrottleRules.AccountSubjectHash(user.Email);
            int failures;
            DateTimeOffset? lockedUntil;
            try
            {
                await using var read = Command(connection, transaction, """
                    SELECT consecutive_failures, locked_until FROM auth_login_throttle
                    WHERE scope = @scope AND subject_hash = @hash FOR UPDATE;
                    """, ("@scope", LoginThrottleRules.AccountScope), ("@hash", hash));
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    failures = 0;
                    lockedUntil = null;
                }
                else
                {
                    failures = reader.GetInt32(0);
                    lockedUntil = Utc(reader, 1);
                }
            }
            catch (MySqlException exception) when (exception.Number == 1146)
            {
                throw ThrottleNotMigrated();
            }

            if (failures == 0 && lockedUntil is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new AdminUserUnlockResult(false);
            }

            await ExecuteAsync(connection, transaction, ClearLoginThrottleSql, cancellationToken,
                ("@now", Param(timeProvider.GetUtcNow())), ("@scope", LoginThrottleRules.AccountScope), ("@hash", hash));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.UserLoginUnlock,
                AdminAuditTargetTypes.User, userId.ToString("D"), null, auditReason,
                new UserLoginThrottleAuditSummary(failures, lockedUntil), new UserLoginThrottleAuditSummary(0, null)), cancellationToken);
            return new AdminUserUnlockResult(true);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AdminUserSystemAdminResult> SetSystemAdminAsync(Guid userId, AdminUserSystemAdminRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.IsSystemAdmin is not { } grant)
            throw new CollectorStoreException("IS_SYSTEM_ADMIN_REQUIRED", "必须提供 isSystemAdmin。", 400);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        if (!grant && userId == actor.UserId) throw CannotModifySelf("不能撤销自己的系统管理员权限。");

        return await InTransactionAsync(database, async (connection, transaction) =>
        {
            var (user, locked) = grant
                ? (await LockUserAsync(connection, transaction, userId, cancellationToken), [])
                : await LockWithSystemAdministratorsAsync(connection, transaction, userId, cancellationToken);
            if (user is null) throw UserNotFound();
            if (user.IsSystemAdmin == grant)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new AdminUserSystemAdminResult(userId, grant, false);
            }
            if (grant && user.Status != Active) throw UserNotActive();
            // A disabled administrator does not count towards the active administrators, so revoking it is always allowed.
            if (!grant) EnsureAnotherActiveAdministrator(user, locked);

            await ExecuteAsync(connection, transaction,
                "UPDATE auth_users SET is_system_admin = @admin, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@user);",
                cancellationToken, ("@admin", grant), ("@user", userId.ToString()));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor,
                grant ? AdminAuditActions.UserSystemAdminGrant : AdminAuditActions.UserSystemAdminRevoke, AdminAuditTargetTypes.User,
                userId.ToString("D"), null, reason, new UserSystemAdminAuditSummary(!grant), new UserSystemAdminAuditSummary(grant)),
                cancellationToken);
            return new AdminUserSystemAdminResult(userId, grant, true);
        }, cancellationToken);
    }

    /// <summary>
    /// design §6 第 1、2 步：先快照读出全部系统管理员（只用来确定加锁集合），再用一条语句按主键顺序锁住「全部系统管理员 + 目标」，
    /// 读到的是最新已提交的值。禁用与撤销系统管理员共用。返回目标行（不存在时为空）与全部锁住的行。
    /// </summary>
    private static async Task<(LockedUser? Target, IReadOnlyList<LockedUser> Locked)> LockWithSystemAdministratorsAsync(
        MySqlConnection connection, MySqlTransaction transaction, Guid userId, CancellationToken cancellationToken)
    {
        var ids = new List<Guid> { userId };
        await using (var snapshot = Command(connection, transaction, "SELECT BIN_TO_UUID(id) FROM auth_users WHERE is_system_admin = TRUE;"))
        await using (var reader = await snapshot.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(Guid.Parse(reader.GetString(0)));

        var distinct = ids.Distinct().ToArray();
        var names = distinct.Select((_, index) => $"@id{index}").ToArray();
        var locked = new List<LockedUser>();
        await using (var command = Command(connection, transaction, $"""
            SELECT BIN_TO_UUID(id), email, status, COALESCE(is_system_admin, FALSE) FROM auth_users
            WHERE id IN ({string.Join(", ", names.Select(name => $"UUID_TO_BIN({name})"))})
            ORDER BY id FOR UPDATE;
            """, distinct.Select((id, index) => (names[index], (object?)id.ToString())).ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                locked.Add(ReadLockedUser(reader));
        return (locked.FirstOrDefault(row => row.UserId == userId), locked);
    }

    /// <summary>
    /// design §6 第 3 步：目标是启用状态的系统管理员时，锁住的行里除目标外必须还有启用状态的系统管理员，否则 409 LAST_SYSTEM_ADMIN。
    /// 快照之后才被授予权限的管理员不在加锁集合里，只会让计数偏小（最坏是拒绝一次本可成功的操作），不会破坏不变式。
    /// </summary>
    private static void EnsureAnotherActiveAdministrator(LockedUser target, IReadOnlyList<LockedUser> locked)
    {
        if (target.Status != Active || !target.IsSystemAdmin) return;
        if (!locked.Any(row => row.UserId != target.UserId && row.Status == Active && row.IsSystemAdmin))
            throw new CollectorStoreException("LAST_SYSTEM_ADMIN", "操作后将没有启用状态的系统管理员。", 409);
    }

    /// <summary>
    /// 禁用时作废该用户未使用的重置链接。迁移 073 未执行（1146）时跳过：InnoDB 把它当作语句级错误，不会中止事务，
    /// 所以只捕获这一条语句的 1146，事务继续。
    /// </summary>
    private async Task VoidOpenResetsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, transaction, """
                UPDATE auth_password_resets SET voided_at = @now
                WHERE user_id = UUID_TO_BIN(@user) AND consumed_at IS NULL AND voided_at IS NULL;
                """, cancellationToken, ("@now", Param(timeProvider.GetUtcNow())), ("@user", userId.ToString()));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            // 073 not migrated: nothing to void.
        }
    }

    private static CollectorStoreException CannotModifySelf(string message) => new("CANNOT_MODIFY_SELF", message, 409);
}
