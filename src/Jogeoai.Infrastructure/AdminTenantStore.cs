using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台租户管理（Trellis 12-11-admin-tenant-brand-directory）的显式 SQL 实现。查询在 <c>AdminTenantStore.Queries.cs</c>。
/// <list type="bullet">
/// <item>写操作的骨架：不读库的校验（原因、取值、系统租户保护）在打开连接之前完成 → 开事务按固定顺序加锁 → 读最新状态做 404 / 409 校验
/// → 无变化时回滚并返回 Changed = false（不写审计）→ 业务更新、同事务写审计、提交。整个事务遇 1213 / 1205 最多重试 3 次。</item>
/// <item>加锁顺序：<c>tenants</c> 行（FOR UPDATE）→ <c>auth_users</c> 行 → <c>tenant_members</c> → <c>mcp_access_tokens</c> →
/// <c>admin_audit_events</c>。租户行锁让同一租户的最后一个所有者检查、成员上限计数与写入串行；用户行锁让同一用户在不同租户上的并发停用串行。
/// 冻结 / 恢复事务只锁租户行，不碰品牌、时隙、计划行：App 时隙事务的顺序是 site → slot → schedule → tenant，这里不反向取那些锁就不会成环。</item>
/// <item>冻结 / 恢复只改 <c>tenants.status</c> 一列，不动计划、令牌、会话、任务和订阅；状态随会话每次请求读出，下一次请求生效。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（迁移 072）。</param>
/// <param name="timeProvider">应用时钟：列表与详情的「现在」、写操作的 updated_at。</param>
/// <param name="subscriptions">订阅 Store：详情里的订阅与配额直接取它的后台视图，所以与后台订阅接口必然相同。</param>
/// <param name="appChannel">App 渠道开放名单；缺省或为空时没有租户算作已开放。</param>
/// <param name="logger">日志；写操作成功时记一条 Information（动作、租户、目标用户、操作人），不记邮箱和原因原文。</param>
public sealed partial class AdminTenantStore(MySqlDatabase database, AdminAuditWriter audit, TimeProvider timeProvider,
    ISubscriptionStore subscriptions, IOptions<AppChannelOptions>? appChannel = null, ILogger<AdminTenantStore>? logger = null)
    : IAdminTenantStore
{
    private const string RoleOwner = "owner";
    private const string MemberActive = "active";
    private const string MemberSuspended = "suspended";

    /// <inheritdoc />
    public async Task<AdminTenantStatusResult> SetStatusAsync(Guid tenantId, AdminTenantStatusRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        var target = request.Status?.Trim();
        if (!TenantStatuses.IsSwitchable(target))
            throw new CollectorStoreException("INVALID_STATUS", "status 只能是 active 或 frozen。", 400);
        EnsureNotSystemTenant(tenantId);
        var freezing = TenantStatuses.IsFrozen(target);

        var result = await InTransactionAsync(database, async (connection, transaction) =>
        {
            // The tenant row is the only lock this transaction takes before the audit insert.
            var current = await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
            if (!TenantStatuses.IsSwitchable(current))
                throw new CollectorStoreException("TENANT_STATUS_NOT_SWITCHABLE", "该租户当前状态既不是 active 也不是 frozen，不能通过此接口切换。", 409);
            if (current == target)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new AdminTenantStatusResult(tenantId, current, false);
            }

            await ExecuteAsync(connection, transaction,
                "UPDATE tenants SET status = @status, updated_at = @now WHERE id = UUID_TO_BIN(@tenant);", cancellationToken,
                ("@status", target), ("@now", Param(timeProvider.GetUtcNow())), ("@tenant", tenantId.ToString()));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor,
                freezing ? AdminAuditActions.TenantFreeze : AdminAuditActions.TenantUnfreeze, AdminAuditTargetTypes.Tenant,
                tenantId.ToString("D"), tenantId, reason, new TenantStatusAuditSummary(current), new TenantStatusAuditSummary(target!)),
                cancellationToken);
            return new AdminTenantStatusResult(tenantId, target!, true);
        }, cancellationToken);

        if (result.Changed)
            LogApplied(freezing ? AdminAuditActions.TenantFreeze : AdminAuditActions.TenantUnfreeze, tenantId, null, actor);
        return result;
    }

    /// <inheritdoc />
    public async Task<AdminTenantMemberResult> UpdateMemberAsync(Guid tenantId, Guid userId, AdminTenantMemberUpdateRequest request,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        var role = Given(request.Role);
        var status = Given(request.Status);
        if ((role is null) == (status is null))
            throw new CollectorStoreException("INVALID_MEMBER_UPDATE", "role 与 status 必须且只能提供一个。", 400);
        if (role is not null && !IsRole(role)) throw InvalidRole();
        if (status is not (null or MemberActive or MemberSuspended))
            throw new CollectorStoreException("INVALID_STATUS", "status 只能是 active 或 suspended。", 400);
        EnsureNotSystemTenant(tenantId);

        var (result, action) = await InTransactionAsync(database, async (connection, transaction) =>
        {
            await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
            // A missing user and a user who is not a member answer the same 404.
            if (await LockUserAsync(connection, transaction, userId, cancellationToken) is null) throw MemberNotFound();
            var member = await LockMemberAsync(connection, transaction, tenantId, userId, cancellationToken) ?? throw MemberNotFound();

            if (role is not null) return await ChangeRoleAsync(connection, transaction, tenantId, userId, member, role, reason, actor, cancellationToken);
            return status == MemberSuspended
                ? await SuspendAsync(connection, transaction, tenantId, userId, member, reason, actor, cancellationToken)
                : await RestoreAsync(connection, transaction, tenantId, userId, member, request.AllowExceedMemberLimit, reason, actor,
                    cancellationToken);
        }, cancellationToken);

        if (result.Changed) LogApplied(action, tenantId, userId, actor);
        return result;
    }

    /// <inheritdoc />
    public async Task<AdminTenantMemberResult> AddMemberAsync(Guid tenantId, AdminTenantMemberAddRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var reason = AdminAuditReason.NormalizeRequired(request.Reason);
        var emailText = Given(request.Email);
        if ((request.UserId is null) == (emailText is null))
            throw InvalidMemberTarget("userId 与 email 必须且只能提供一个。");
        var role = Given(request.Role);
        if (role is null || !IsRole(role)) throw InvalidRole();
        string? email = null;
        if (emailText is not null)
        {
            // auth_users.email is stored normalized (utf8mb4_0900_bin), so the lookup uses the normalized value.
            try { email = IdentityStore.NormalizeEmail(emailText); }
            catch (CollectorStoreException) { throw InvalidMemberTarget("email 格式无效。"); }
        }
        EnsureNotSystemTenant(tenantId);

        var result = await InTransactionAsync(database, async (connection, transaction) =>
        {
            // A frozen tenant may still receive members: the row only has to exist and not be deleted.
            await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
            var user = (request.UserId is { } id
                ? await LockUserAsync(connection, transaction, id, cancellationToken)
                : await LockUserByEmailAsync(connection, transaction, email!, cancellationToken)) ?? throw UserNotFound();
            if (user.Status != Active) throw UserNotActive();
            if (await LockMemberAsync(connection, transaction, tenantId, user.UserId, cancellationToken) is not null)
                throw MemberAlreadyExists();
            var seat = await TakeSeatAsync(connection, transaction, tenantId, request.AllowExceedMemberLimit, cancellationToken);

            try
            {
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at)
                    VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@user), @role, 'active', @now, @now);
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@user", user.UserId.ToString()), ("@role", role),
                    ("@now", Param(timeProvider.GetUtcNow())));
            }
            catch (MySqlException exception) when (exception.Number == 1062)
            {
                throw MemberAlreadyExists();
            }

            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.TenantMemberAdd,
                AdminAuditTargetTypes.Tenant, tenantId.ToString("D"), tenantId, reason, null,
                new TenantMemberAddAuditSummary(user.UserId, role, MemberActive, seat.Exceeded, seat.Limit, seat.CountAfter)),
                cancellationToken);
            return new AdminTenantMemberResult(tenantId, user.UserId, role, MemberActive, true, 0, seat.Exceeded);
        }, cancellationToken);

        LogApplied(AdminAuditActions.TenantMemberAdd, tenantId, result.UserId, actor);
        return result;
    }

    private async Task<(AdminTenantMemberResult Result, string Action)> ChangeRoleAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid tenantId, Guid userId, MemberRow member, string role, string reason, AdminActor actor,
        CancellationToken cancellationToken)
    {
        const string action = AdminAuditActions.TenantMemberRoleChange;
        if (member.Role == role)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (Unchanged(tenantId, userId, member), action);
        }
        // The new role differs from the current one, so an owner here is being demoted.
        if (member.Role == RoleOwner && member.Status == MemberActive)
            await EnsureAnotherActiveOwnerAsync(connection, transaction, tenantId, userId, cancellationToken);

        await ExecuteAsync(connection, transaction, """
            UPDATE tenant_members SET role = @role, updated_at = @now
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);
            """, cancellationToken, ("@role", role), ("@now", Param(timeProvider.GetUtcNow())), ("@tenant", tenantId.ToString()),
            ("@user", userId.ToString()));
        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, action, AdminAuditTargetTypes.Tenant,
            tenantId.ToString("D"), tenantId, reason, new TenantMemberRoleAuditSummary(userId, member.Role),
            new TenantMemberRoleAuditSummary(userId, role)), cancellationToken);
        return (new AdminTenantMemberResult(tenantId, userId, role, member.Status, true, 0, false), action);
    }

    private async Task<(AdminTenantMemberResult Result, string Action)> SuspendAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid tenantId, Guid userId, MemberRow member, string reason, AdminActor actor,
        CancellationToken cancellationToken)
    {
        const string action = AdminAuditActions.TenantMemberSuspend;
        if (member.Status == MemberSuspended)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (Unchanged(tenantId, userId, member), action);
        }
        if (member.Status == MemberActive)
        {
            if (member.Role == RoleOwner)
                await EnsureAnotherActiveOwnerAsync(connection, transaction, tenantId, userId, cancellationToken);
            // Only an active membership is usable; suspending one that is not (invited) takes nothing away from the user.
            await EnsureAnotherUsableMembershipAsync(connection, transaction, tenantId, userId, cancellationToken);
        }

        await SetMemberStatusAsync(connection, transaction, tenantId, userId, MemberSuspended, cancellationToken);
        // Only the tokens this user created in this tenant; restoring the member does not bring them back.
        var revoked = await ExecuteAsync(connection, transaction, """
            UPDATE mcp_access_tokens SET revoked_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND created_by_user_id = UUID_TO_BIN(@user)
              AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()));
        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, action, AdminAuditTargetTypes.Tenant,
            tenantId.ToString("D"), tenantId, reason, new TenantMemberStatusAuditSummary(userId, member.Status),
            new TenantMemberSuspendAuditSummary(userId, MemberSuspended, revoked)), cancellationToken);
        return (new AdminTenantMemberResult(tenantId, userId, member.Role, MemberSuspended, true, revoked, false), action);
    }

    private async Task<(AdminTenantMemberResult Result, string Action)> RestoreAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid tenantId, Guid userId, MemberRow member, bool allowExceed, string reason, AdminActor actor,
        CancellationToken cancellationToken)
    {
        const string action = AdminAuditActions.TenantMemberRestore;
        if (member.Status == MemberActive)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (Unchanged(tenantId, userId, member), action);
        }
        // A suspended member does not hold a seat, so restoring takes one; an invited member already holds it.
        Seat seat;
        if (member.Status == MemberSuspended)
        {
            seat = await TakeSeatAsync(connection, transaction, tenantId, allowExceed, cancellationToken);
        }
        else
        {
            var (limit, current) = await SubscriptionLimitGuard.ReadMemberUsageAsync(connection, transaction, tenantId, cancellationToken);
            seat = new Seat(limit, current, limit is { } max && current > max);
        }

        await SetMemberStatusAsync(connection, transaction, tenantId, userId, MemberActive, cancellationToken);
        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, action, AdminAuditTargetTypes.Tenant,
            tenantId.ToString("D"), tenantId, reason, new TenantMemberStatusAuditSummary(userId, member.Status),
            new TenantMemberRestoreAuditSummary(userId, MemberActive, seat.Exceeded, seat.Limit, seat.CountAfter)), cancellationToken);
        return (new AdminTenantMemberResult(tenantId, userId, member.Role, MemberActive, true, 0, seat.Exceeded), action);
    }

    /// <summary>
    /// design §7.6：占用一个成员名额。没有声明允许超限时由 <see cref="SubscriptionLimitGuard.EnsureMembersAsync"/> 拒绝（409 PLAN_LIMIT_EXCEEDED）；
    /// 声明了则不拒绝。两种情况都用同一个类的上限与同一条计数语句算出操作后的人数，供审计与结果使用。
    /// 调用方已持有租户行锁，计数与随后的写入之间不会有别的成员写入插进来。024 未执行时抛出 503 SUBSCRIPTION_SCHEMA_NOT_MIGRATED。
    /// </summary>
    private static async Task<Seat> TakeSeatAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        bool allowExceed, CancellationToken cancellationToken)
    {
        if (!allowExceed) await SubscriptionLimitGuard.EnsureMembersAsync(connection, transaction, tenantId, 1, cancellationToken);
        var (limit, current) = await SubscriptionLimitGuard.ReadMemberUsageAsync(connection, transaction, tenantId, cancellationToken);
        var after = current + 1;
        return new Seat(limit, after, limit is { } max && after > max);
    }

    /// <summary>锁住租户行并返回它的状态；不存在或已删除时 404 TENANT_NOT_FOUND。</summary>
    private static async Task<string> LockTenantAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            "SELECT status FROM tenants WHERE id = UUID_TO_BIN(@tenant) AND deleted_at IS NULL FOR UPDATE;",
            ("@tenant", tenantId.ToString()));
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? throw TenantNotFound();
    }

    /// <summary>按规范化邮箱锁住一个用户行（列与 <see cref="LockUserAsync"/> 相同）；不存在时返回空。</summary>
    private static async Task<LockedUser?> LockUserByEmailAsync(MySqlConnection connection, MySqlTransaction transaction, string email,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT BIN_TO_UUID(id), email, status, COALESCE(is_system_admin, FALSE)
            FROM auth_users WHERE email = @email FOR UPDATE;
            """, ("@email", email));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLockedUser(reader) : null;
    }

    /// <summary>锁住成员行并返回角色与状态；不是成员时返回空。</summary>
    private static async Task<MemberRow?> LockMemberAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        Guid userId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT role, status FROM tenant_members
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user) FOR UPDATE;
            """, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new MemberRow(reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>
    /// 最后一个所有者：在锁住的最新值里数该租户除目标外的 active owner，为 0 时 409 LAST_TENANT_OWNER。
    /// 租户行锁已经让同一租户的成员操作串行，这里的加锁读保证读到的是已提交的最新值。
    /// </summary>
    private static async Task EnsureAnotherActiveOwnerAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        Guid userId, CancellationToken cancellationToken)
    {
        var others = 0;
        await using (var command = Command(connection, transaction, """
            SELECT BIN_TO_UUID(user_id) FROM tenant_members
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND role = 'owner' AND status = 'active' FOR UPDATE;
            """, ("@tenant", tenantId.ToString())))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                if (Guid.Parse(reader.GetString(0)) != userId) others++;
        if (others == 0)
            throw new CollectorStoreException("LAST_TENANT_OWNER", "操作后该租户将没有可用的所有者。", 409);
    }

    /// <summary>
    /// 最后一条可用成员关系：数该用户在其他租户的可用成员关系（成员 active，租户 active 或 frozen 且未删除），为 0 时
    /// 409 LAST_ACTIVE_MEMBERSHIP。没有任何可用成员关系的用户无法登录；要让某人完全不能使用，应该禁用账号。
    /// 用户行锁让同一用户在不同租户上的并发停用串行；只对成员行加共享锁，不锁其他租户的行（那会与加锁顺序相反）。
    /// </summary>
    private static async Task EnsureAnotherUsableMembershipAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT 1 FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.user_id = UUID_TO_BIN(@user) AND m.tenant_id <> UUID_TO_BIN(@tenant) AND m.status = 'active'
              AND t.status IN ('active','frozen') AND t.deleted_at IS NULL
            LIMIT 1 FOR SHARE OF m;
            """, ("@user", userId.ToString()), ("@tenant", tenantId.ToString()));
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new CollectorStoreException("LAST_ACTIVE_MEMBERSHIP",
                "这是该用户唯一可用的成员关系，停用后将无法登录；如需完全停用该用户，请禁用账号。", 409);
    }

    private async Task SetMemberStatusAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid userId,
        string status, CancellationToken cancellationToken)
        => await ExecuteAsync(connection, transaction, """
            UPDATE tenant_members SET status = @status, updated_at = @now
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);
            """, cancellationToken, ("@status", status), ("@now", Param(timeProvider.GetUtcNow())), ("@tenant", tenantId.ToString()),
            ("@user", userId.ToString()));

    private void LogApplied(string action, Guid tenantId, Guid? targetUserId, AdminActor actor)
        => logger?.LogInformation("后台租户操作 {Action} 已完成：租户 {TenantId}，目标用户 {TargetUserId}，操作人 {ActorUserId}。",
            action, tenantId, targetUserId, actor.UserId);

    private static AdminTenantMemberResult Unchanged(Guid tenantId, Guid userId, MemberRow member)
        => new(tenantId, userId, member.Role, member.Status, false, 0, false);

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsRole(string role) => role is RoleOwner or "admin" or "member" or "viewer";

    private static void EnsureNotSystemTenant(Guid tenantId)
    {
        if (SystemTenants.IsSystem(tenantId))
            throw new CollectorStoreException("TENANT_PROTECTED", "系统租户不能冻结，也不能做成员操作。", 409);
    }

    private static CollectorStoreException TenantNotFound() => new("TENANT_NOT_FOUND", "租户不存在。", 404);

    private static CollectorStoreException MemberNotFound() => new("MEMBER_NOT_FOUND", "该用户不是这个租户的成员。", 404);

    private static CollectorStoreException MemberAlreadyExists() => new("MEMBER_ALREADY_EXISTS", "该用户已经是这个租户的成员。", 409);

    private static CollectorStoreException InvalidRole() => new("INVALID_ROLE", "role 只能是 owner、admin、member 或 viewer。", 400);

    private static CollectorStoreException InvalidMemberTarget(string message) => new("INVALID_MEMBER_TARGET", message, 400);

    private sealed record MemberRow(string Role, string Status);

    /// <summary>占用名额后的情况：生效套餐的成员上限（空为不限）、操作后的人数、是否超过上限。</summary>
    private readonly record struct Seat(int? Limit, int CountAfter, bool Exceeded);
}
