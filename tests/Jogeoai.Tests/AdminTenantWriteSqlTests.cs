using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 后台租户写操作（Trellis 12-11-admin-tenant-brand-directory，AC16–AC21、AC24、AC26）在隔离库上的行为：冻结 / 恢复、改角色、
/// 停用 / 恢复成员、加入成员、成员上限与审计。「下一次请求生效」用真实的会话校验（<see cref="IdentityStore.ValidateSessionAsync"/>）
/// 与 MCP 令牌校验（<see cref="McpTokenStore.FindActiveByHashAsync"/>）证明。每个用例只动自己造的租户与用户，结束时删除。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class AdminTenantWriteSqlTests
{
    private const string Reason = "客服工单 #4821";

    // AC16：冻结与恢复在成员的下一次请求生效；相同状态不写审计；只改 tenants.status 一列。
    [AdminTenantsDatabaseFact]
    public async Task FreezeAndRestoreApplyOnTheNextRequestAndChangeNothingButTheStatus()
    {
        await using var s = new AdminTenantsScope();
        var clock = new AuthLoginThrottleTests.ManualTimeProvider(new DateTimeOffset(2026, 11, 3, 4, 5, 6, TimeSpan.Zero));
        var store = s.Tenants(clock);
        var admin = await s.UserAsync();
        var tenant = await s.TenantAsync("冻结");
        var owner = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, owner.Id, "owner");
        var session = await s.Sql.AddSessionAsync(owner.Id);
        var token = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(owner.Id, tenant));
        var site = await s.BrandAsync(tenant, "冻结品牌");
        await s.ScheduleAsync(tenant, site, PromptMonitoringIdentity.ScheduleName, enabled: true);
        var untouched = await SnapshotAsync();
        var before = (await s.SessionAsync(session))!.Value;
        Assert.Equal(("owner", TenantStatuses.Active), before.Teams[tenant]);

        var frozen = await store.SetStatusAsync(tenant, new("frozen", Reason), s.Actor(admin.Id));
        Assert.Equal(new AdminTenantStatusResult(tenant, TenantStatuses.Frozen, true), frozen);

        // 同一个会话的下一次请求：会话仍然有效，带出租户已冻结；MCP 令牌被拒绝但没有被吊销。
        var next = (await s.SessionAsync(session))!.Value;
        Assert.Equal(before.SessionId, next.SessionId);
        Assert.Equal(("owner", TenantStatuses.Frozen), next.Teams[tenant]);
        Assert.Null(await s.Sql.Mcp.FindActiveByHashAsync(token));
        // 除 tenants.status / updated_at 外什么都没动：计划仍启用，令牌、会话没有吊销，订阅、成员、品牌原样。
        // （会话的到期时间不在快照里：上面的会话校验本身会顺延它，与冻结无关。）
        Assert.Equal(untouched, await SnapshotAsync());
        Assert.Equal(clock.GetUtcNow().UtcDateTime, await UpdatedAtAsync());

        // 提交相同状态：成功、无变化、不写审计、连 updated_at 也不动。首尾空白不影响取值。
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(new AdminTenantStatusResult(tenant, TenantStatuses.Frozen, false),
            await store.SetStatusAsync(tenant, new(" frozen ", "重复提交"), s.Actor(admin.Id)));
        Assert.Equal(clock.GetUtcNow().AddMinutes(-5).UtcDateTime, await UpdatedAtAsync());
        Assert.Single(await s.AuditsAsync(tenant));

        var restored = await store.SetStatusAsync(tenant, new("active", "已补缴"), s.Actor(admin.Id));
        Assert.Equal(new AdminTenantStatusResult(tenant, TenantStatuses.Active, true), restored);
        Assert.Equal(("owner", TenantStatuses.Active), (await s.SessionAsync(session))!.Value.Teams[tenant]);
        // 冻结不吊销令牌：恢复后原令牌直接可用。
        Assert.NotNull(await s.Sql.Mcp.FindActiveByHashAsync(token));
        Assert.Equal(untouched, await SnapshotAsync());
        Assert.False((await store.SetStatusAsync(tenant, new("active", "重复提交"), s.Actor(admin.Id))).Changed);
        Assert.Equal([AdminAuditActions.TenantFreeze, AdminAuditActions.TenantUnfreeze], (await s.AuditsAsync(tenant)).Select(row => row.Action));

        // 冻结 / 恢复各记一条 Information 日志；两次无变化的提交不记。
        Assert.Equal(2, s.StoreLog.Entries.Count(entry => entry.Level == LogLevel.Information));

        async Task<string> SnapshotAsync() => string.Join("|", (await TeamMonitoringConfigSqlTests.RowsAsync(s.Cs, """
            SELECT (SELECT CONCAT_WS(',', name, deleted_at IS NULL, created_at) FROM tenants WHERE id = UUID_TO_BIN(@tenant)),
                (SELECT GROUP_CONCAT(CONCAT_WS(',', name, enabled, updated_at) ORDER BY name) FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant)),
                (SELECT GROUP_CONCAT(CONCAT_WS(',', HEX(id), revoked_at IS NULL, expires_at) ORDER BY id) FROM mcp_access_tokens WHERE tenant_id = UUID_TO_BIN(@tenant)),
                (SELECT GROUP_CONCAT(CONCAT_WS(',', HEX(id), revoked_at IS NULL) ORDER BY id) FROM auth_sessions WHERE user_id = UUID_TO_BIN(@user)),
                (SELECT CONCAT_WS(',', plan_code, source, COALESCE(expires_at, 'never'), updated_at) FROM tenant_subscriptions WHERE tenant_id = UUID_TO_BIN(@tenant)),
                (SELECT GROUP_CONCAT(CONCAT_WS(',', HEX(user_id), role, status, updated_at) ORDER BY user_id) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant)),
                (SELECT GROUP_CONCAT(CONCAT_WS(',', HEX(id), status, updated_at) ORDER BY id) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant)),
                (SELECT CONCAT_WS(',', available_credits, reserved_credits) FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant));
            """, ("@tenant", tenant.ToString()), ("@user", owner.Id.ToString())))[0]);

        async Task<DateTime> UpdatedAtAsync() => (DateTime)(await s.Sql.ValueAsync(
            "SELECT updated_at FROM tenants WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())))!;
    }

    // AC1、AC16：原因与取值校验、系统租户保护、不存在或已删除的租户、无法切换的状态；这些都不留审计、不改数据。
    [AdminTenantsDatabaseFact]
    public async Task RejectedWritesKeepTheirCodesAndLeaveNoAuditRow()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("校验");
        var member = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, member.Id, "admin");
        var outsider = await s.UserAsync();

        // 缺少原因：三个写操作都是 400 INVALID_REASON（缺失、全空白、超过 500 字符）。
        foreach (var reason in new[] { null, "   ", new string('长', 501) })
        {
            await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(tenant, new("frozen", reason), actor));
            await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => store.UpdateMemberAsync(tenant, member.Id, new("viewer", null, reason), actor));
            await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => store.AddMemberAsync(tenant, new(outsider.Id, null, "member", reason), actor));
        }
        // 500 个字符的原因可以接受（下面用它做一次真实写入后再恢复）。
        Assert.True((await store.SetStatusAsync(tenant, new("frozen", new string('长', 500)), actor)).Changed);
        Assert.True((await store.SetStatusAsync(tenant, new("active", Reason), actor)).Changed);
        var written = (await s.AuditsAsync(tenant)).Count;
        Assert.Equal(2, written);

        foreach (var status in new[] { null, "", "disabled", "FROZEN", "suspended" })
            await AdminUsersSql.AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(tenant, new(status, Reason), actor));

        // 全部系统租户（059 / 071 / 076）：冻结、恢复与成员操作都是 409 TENANT_PROTECTED，状态不变。
        foreach (var system in SystemTenants.All)
        {
            var status = await s.Sql.TenantStatusAsync(system);
            await AdminUsersSql.AssertCodeAsync("TENANT_PROTECTED", 409, () => store.SetStatusAsync(system, new("frozen", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_PROTECTED", 409, () => store.SetStatusAsync(system, new("active", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_PROTECTED", 409, () => store.UpdateMemberAsync(system, member.Id, new("viewer", null, Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_PROTECTED", 409, () => store.UpdateMemberAsync(system, member.Id, new(null, "suspended", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_PROTECTED", 409, () => store.AddMemberAsync(system, new(outsider.Id, null, "member", Reason), actor));
            Assert.Equal(status, await s.Sql.TenantStatusAsync(system));
            Assert.Equal(0, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id IN (UUID_TO_BIN(@a), UUID_TO_BIN(@b));",
                ("@tenant", system.ToString()), ("@a", member.Id.ToString()), ("@b", outsider.Id.ToString())));
        }

        // 不存在或已删除的租户：404 TENANT_NOT_FOUND。
        var deleted = await s.TenantAsync("校验-已删除");
        await s.Sql.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", deleted.ToString()));
        foreach (var missing in new[] { Guid.NewGuid(), deleted })
        {
            await AdminUsersSql.AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.SetStatusAsync(missing, new("frozen", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.UpdateMemberAsync(missing, member.Id, new("viewer", null, Reason), actor));
            await AdminUsersSql.AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.AddMemberAsync(missing, new(outsider.Id, null, "member", Reason), actor));
        }
        Assert.Equal(TenantStatuses.Active, await s.Sql.TenantStatusAsync(deleted));

        // 既不是 active 也不是 frozen 的历史状态：不能通过此接口切换。
        var legacy = await s.TenantAsync("校验-历史状态", "disabled");
        await AdminUsersSql.AssertCodeAsync("TENANT_STATUS_NOT_SWITCHABLE", 409, () => store.SetStatusAsync(legacy, new("frozen", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("TENANT_STATUS_NOT_SWITCHABLE", 409, () => store.SetStatusAsync(legacy, new("active", Reason), actor));
        Assert.Equal("disabled", await s.Sql.TenantStatusAsync(legacy));

        // 以上被拒绝的调用没有留下任何审计记录，也没有成功日志。
        Assert.Equal(written, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);",
            ("@actor", admin.Id.ToString())));
        Assert.Equal(("admin", "active"), await s.MemberOrNullAsync(tenant, member.Id));
        Assert.Null(await s.MemberOrNullAsync(tenant, outsider.Id));
        Assert.Equal(written, s.StoreLog.Entries.Count(entry => entry.Level == LogLevel.Information));
    }

    // 加锁顺序：冻结事务只锁租户行，不等品牌、计划行上的锁；租户行被别的事务占住时才会等。
    [AdminTenantsDatabaseFact]
    public async Task FreezeOnlyLocksTheTenantRow()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var tenant = await s.TenantAsync("加锁顺序");
        var site = await s.BrandAsync(tenant, "加锁品牌");
        await s.ScheduleAsync(tenant, site, PromptMonitoringIdentity.ScheduleName, enabled: true);

        await using (var holder = await s.Sql.OpenAsync())
        await using (var transaction = await holder.BeginTransactionAsync())
        {
            // 模拟一个正在处理时隙的事务：品牌行与计划行都被它锁住，且迟迟不提交。
            await using (var command = new MySqlCommand("""
                SELECT id FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;
                SELECT id FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;
                SELECT tenant_id FROM tenant_subscriptions WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;
                """, holder, transaction))
            {
                command.Parameters.AddWithValue("@tenant", tenant.ToString());
                await using var reader = await command.ExecuteReaderAsync();
                var sets = 0;
                do
                {
                    Assert.True(await reader.ReadAsync());
                    sets++;
                } while (await reader.NextResultAsync());
                Assert.Equal(3, sets);
            }

            var frozen = await store.SetStatusAsync(tenant, new("frozen", Reason), s.Actor(admin.Id)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(frozen.Changed);
            await transaction.RollbackAsync();
        }
        Assert.Equal(TenantStatuses.Frozen, await s.Sql.TenantStatusAsync(tenant));

        // 反过来：租户行被占住时，恢复操作在这把锁上等待，放开后完成。
        var results = await s.RaceBehindAsync("SELECT id FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", [("@tenant", tenant.ToString())],
            async () => await store.SetStatusAsync(tenant, new("active", Reason), s.Actor(admin.Id)));
        Assert.True(Assert.IsType<AdminTenantStatusResult>(results[0]).Changed);
        Assert.Equal(TenantStatuses.Active, await s.Sql.TenantStatusAsync(tenant));
    }

    // AC17：四种角色之间都可切换，下一次请求读到新角色；请求形状与取值的校验；非成员 404。
    [AdminTenantsDatabaseFact]
    public async Task RoleChangesBetweenAllFourRolesApplyOnTheNextRequest()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("角色");
        var keeper = await s.UserAsync();
        var target = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, keeper.Id, "owner");
        await s.Sql.AddMemberAsync(tenant, target.Id, "member");
        var session = await s.Sql.AddSessionAsync(target.Id);
        string[] roles = ["owner", "admin", "member", "viewer"];

        var changes = 0;
        foreach (var from in roles)
        foreach (var to in roles.Where(role => role != from))
        {
            await SetRoleAsync(target.Id, from);
            var result = await store.UpdateMemberAsync(tenant, target.Id, new(to, null, Reason), actor);
            Assert.Equal(new AdminTenantMemberResult(tenant, target.Id, to, "active", true, 0, false), result);
            changes++;
            // 下一次请求：会话里的角色就是新角色（被改为 viewer 后，各写接口按这个角色拒绝）。
            Assert.Equal((to, TenantStatuses.Active), (await s.SessionAsync(session))!.Value.Teams[tenant]);
            var audit = (await s.AuditsAsync(tenant))[^1];
            Assert.Equal(AdminAuditActions.TenantMemberRoleChange, audit.Action);
            Assert.Equal((from, to), (audit.Before!.Value.GetProperty("role").GetString(), audit.After!.Value.GetProperty("role").GetString()));
        }
        Assert.Equal(12, changes);
        Assert.Equal(12, (await s.AuditsAsync(tenant)).Count);

        // 相同角色：成功、无变化、不写审计；首尾空白不影响取值。
        await SetRoleAsync(target.Id, "viewer");
        Assert.Equal(new AdminTenantMemberResult(tenant, target.Id, "viewer", "active", false, 0, false),
            await store.UpdateMemberAsync(tenant, target.Id, new(" viewer ", null, Reason), actor));
        // 已停用的成员也可以改角色，状态不变。
        await s.Sql.ExecAsync("UPDATE tenant_members SET status = 'suspended' WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
            ("@tenant", tenant.ToString()), ("@user", target.Id.ToString()));
        Assert.Equal(new AdminTenantMemberResult(tenant, target.Id, "admin", "suspended", true, 0, false),
            await store.UpdateMemberAsync(tenant, target.Id, new("admin", "  ", Reason), actor));
        Assert.Equal(("admin", "suspended"), await s.MemberOrNullAsync(tenant, target.Id));
        var written = (await s.AuditsAsync(tenant)).Count;
        Assert.Equal(13, written);

        // role 与 status 必须且只能给一个。
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, target.Id, new("viewer", "active", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, target.Id, new(null, null, Reason), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, target.Id, new(" ", "", Reason), actor));
        foreach (var role in new[] { "superuser", "Owner", "guest" })
            await AdminUsersSql.AssertCodeAsync("INVALID_ROLE", 400, () => store.UpdateMemberAsync(tenant, target.Id, new(role, null, Reason), actor));
        foreach (var status in new[] { "invited", "disabled", "frozen", "Active" })
            await AdminUsersSql.AssertCodeAsync("INVALID_STATUS", 400, () => store.UpdateMemberAsync(tenant, target.Id, new(null, status, Reason), actor));

        // 不是这个租户的成员（含根本不存在的用户）：404 MEMBER_NOT_FOUND。
        var outsider = await s.UserAsync();
        foreach (var user in new[] { outsider.Id, Guid.NewGuid() })
        {
            await AdminUsersSql.AssertCodeAsync("MEMBER_NOT_FOUND", 404, () => store.UpdateMemberAsync(tenant, user, new("viewer", null, Reason), actor));
            await AdminUsersSql.AssertCodeAsync("MEMBER_NOT_FOUND", 404, () => store.UpdateMemberAsync(tenant, user, new(null, "suspended", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("MEMBER_NOT_FOUND", 404, () => store.UpdateMemberAsync(tenant, user, new(null, "active", Reason), actor));
        }
        Assert.Equal(written, (await s.AuditsAsync(tenant)).Count);
        Assert.Equal(("admin", "suspended"), await s.MemberOrNullAsync(tenant, target.Id));

        Task SetRoleAsync(Guid user, string role) => s.Sql.ExecAsync(
            "UPDATE tenant_members SET role = @role WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
            ("@role", role), ("@tenant", tenant.ToString()), ("@user", user.ToString()));
    }

    // AC18：停用后该用户下一次请求看不到这个团队，其他团队与会话不受影响；只吊销他在这个租户创建的有效令牌；恢复不还原令牌。
    [AdminTenantsDatabaseFact]
    public async Task SuspendingHidesTheTeamRevokesOnlyTheMembersTokensHereAndRestoreDoesNotBringThemBack()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var here = await s.TenantAsync("停用-本团队");
        var elsewhere = await s.TenantAsync("停用-其他团队");
        await s.RoomyAsync(here);
        var owner = await s.UserAsync();
        var user = await s.UserAsync();
        await s.Sql.AddMemberAsync(here, owner.Id, "owner");
        await s.Sql.AddMemberAsync(here, user.Id, "admin");
        await s.Sql.AddMemberAsync(elsewhere, user.Id, "owner");
        var session = await s.Sql.AddSessionAsync(user.Id);

        var mineHere = new[] { McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, here)), McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, here)) };
        var mineElsewhere = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, elsewhere));
        var ownersHere = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(owner.Id, here));
        // 早已吊销、早已过期的令牌不在本次吊销之列，吊销时间不被改写。
        var alreadyRevoked = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, here));
        var expired = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, here));
        await s.Sql.ExecAsync("UPDATE mcp_access_tokens SET revoked_at = '2026-01-02 03:04:05' WHERE token_hash = @hash;", ("@hash", alreadyRevoked));
        await s.Sql.ExecAsync("""
            UPDATE mcp_access_tokens SET created_at = UTC_TIMESTAMP(6) - INTERVAL 3 DAY, expires_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY
            WHERE token_hash = @hash;
            """, ("@hash", expired));

        var before = (await s.SessionAsync(session))!.Value;
        Assert.Equal(new[] { here, elsewhere }.Order(), before.Teams.Keys.Order());

        var suspended = await store.UpdateMemberAsync(here, user.Id, new(null, "suspended", Reason), actor);
        Assert.Equal(new AdminTenantMemberResult(here, user.Id, "admin", "suspended", true, 2, false), suspended);

        // 下一次请求：同一个会话仍然有效，只是团队列表里没有这个团队了。
        var next = (await s.SessionAsync(session))!.Value;
        Assert.Equal(before.SessionId, next.SessionId);
        Assert.Equal([elsewhere], next.Teams.Keys);
        Assert.Equal(("owner", TenantStatuses.Active), next.Teams[elsewhere]);
        Assert.Equal(1, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_sessions WHERE user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL;",
            ("@user", user.Id.ToString())));
        // 令牌：他在这个租户创建的两个有效令牌失效；别人在这个租户的、他在别的租户的都不受影响。
        foreach (var hash in mineHere) Assert.Null(await s.Sql.Mcp.FindActiveByHashAsync(hash));
        Assert.NotNull(await s.Sql.Mcp.FindActiveByHashAsync(mineElsewhere));
        Assert.NotNull(await s.Sql.Mcp.FindActiveByHashAsync(ownersHere));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), await s.Sql.ValueAsync("SELECT revoked_at FROM mcp_access_tokens WHERE token_hash = @hash;", ("@hash", alreadyRevoked)));
        Assert.Null(await s.Sql.ValueAsync("SELECT revoked_at FROM mcp_access_tokens WHERE token_hash = @hash;", ("@hash", expired)));
        // 所有者那边没有任何变化。
        Assert.Equal(("owner", "active"), await s.MemberOrNullAsync(here, owner.Id));

        // 再次停用：无变化，不再吊销，不写审计。
        Assert.Equal(new AdminTenantMemberResult(here, user.Id, "admin", "suspended", false, 0, false),
            await store.UpdateMemberAsync(here, user.Id, new(null, "suspended", Reason), actor));
        Assert.Single(await s.AuditsAsync(here));

        // 恢复：下一次请求又能看到这个团队；令牌不恢复。
        var restored = await store.UpdateMemberAsync(here, user.Id, new(null, "active", Reason), actor);
        Assert.Equal(new AdminTenantMemberResult(here, user.Id, "admin", "active", true, 0, false), restored);
        var after = (await s.SessionAsync(session))!.Value;
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Equal(("admin", TenantStatuses.Active), after.Teams[here]);
        Assert.Equal(("owner", TenantStatuses.Active), after.Teams[elsewhere]);
        foreach (var hash in mineHere) Assert.Null(await s.Sql.Mcp.FindActiveByHashAsync(hash));
        Assert.False((await store.UpdateMemberAsync(here, user.Id, new(null, "active", Reason), actor)).Changed);

        var audits = await s.AuditsAsync(here);
        Assert.Equal([AdminAuditActions.TenantMemberSuspend, AdminAuditActions.TenantMemberRestore], audits.Select(row => row.Action));
        Assert.Equal(2, audits[0].After!.Value.GetProperty("revokedMcpTokenCount").GetInt32());
        Assert.Empty(await s.AuditsAsync(elsewhere));
    }

    // AC18：不能停用用户唯一可用的成员关系；冻结中的租户算可用，已停用的成员关系、已删除或其他状态的租户不算。
    [AdminTenantsDatabaseFact]
    public async Task TheOnlyUsableMembershipOfAUserCannotBeSuspended()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var here = await s.TenantAsync("唯一-本团队");
        var other = await s.TenantAsync("唯一-另一个团队");
        var owner = await s.UserAsync();
        var user = await s.UserAsync();
        await s.Sql.AddMemberAsync(here, owner.Id, "owner");
        await s.Sql.AddMemberAsync(here, user.Id, "member");
        var session = await s.Sql.AddSessionAsync(user.Id);
        var token = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(user.Id, here));

        // 只有这一条成员关系。
        await RejectedAsync();
        // 另一条成员关系存在但不可用：已停用、所在租户已删除、所在租户是其他历史状态。
        await s.Sql.AddMemberAsync(other, user.Id, "member", "suspended");
        await RejectedAsync();
        await SetOtherAsync(member: "invited");
        await RejectedAsync();
        await SetOtherAsync(member: "active", tenantStatus: "disabled");
        await RejectedAsync();
        await SetOtherAsync(member: "active", tenantStatus: TenantStatuses.Active, deleted: true);
        await RejectedAsync();
        Assert.Empty(await s.AuditsAsync(here));

        // 另一条成员关系在冻结中的租户里：算可用（冻结只读，用户仍能登录），可以停用。
        await SetOtherAsync(member: "active", tenantStatus: TenantStatuses.Frozen);
        var suspended = await store.UpdateMemberAsync(here, user.Id, new(null, "suspended", Reason), actor);
        Assert.Equal((true, 1), (suspended.Changed, suspended.RevokedMcpTokenCount));
        Assert.Equal([other], (await s.SessionAsync(session))!.Value.Teams.Keys);

        // 还没接受邀请的成员关系本来就不可用，停用它不受这条规则限制。
        var invitee = await s.UserAsync();
        await s.Sql.AddMemberAsync(here, invitee.Id, "viewer", "invited");
        Assert.Equal(new AdminTenantMemberResult(here, invitee.Id, "viewer", "suspended", true, 0, false),
            await store.UpdateMemberAsync(here, invitee.Id, new(null, "suspended", Reason), actor));

        async Task RejectedAsync()
        {
            await AdminUsersSql.AssertCodeAsync("LAST_ACTIVE_MEMBERSHIP", 409,
                () => store.UpdateMemberAsync(here, user.Id, new(null, "suspended", Reason), actor));
            Assert.Equal(("member", "active"), await s.MemberOrNullAsync(here, user.Id));
            Assert.NotNull(await s.Sql.Mcp.FindActiveByHashAsync(token));
            Assert.True((await s.SessionAsync(session))!.Value.Teams.ContainsKey(here));
        }

        Task SetOtherAsync(string member, string tenantStatus = TenantStatuses.Active, bool deleted = false) => s.Sql.ExecAsync("""
            UPDATE tenant_members SET status = @member WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);
            UPDATE tenants SET status = @status, deleted_at = IF(@deleted, UTC_TIMESTAMP(6), NULL) WHERE id = UUID_TO_BIN(@tenant);
            """, ("@member", member), ("@tenant", other.ToString()), ("@user", user.Id.ToString()), ("@status", tenantStatus), ("@deleted", deleted));
    }

    // AC18：并发停用同一用户在两个租户的成员关系，恰好一个成功，至少保留一条。
    [AdminTenantsDatabaseFact]
    public async Task ConcurrentSuspensionsOfOneUserInTwoTenantsKeepOneMembership()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var first = await s.TenantAsync("并发停用-甲");
        var second = await s.TenantAsync("并发停用-乙");
        var user = await s.UserAsync();
        foreach (var tenant in new[] { first, second })
        {
            await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "owner");
            await s.Sql.AddMemberAsync(tenant, user.Id, "member");
        }
        var session = await s.Sql.AddSessionAsync(user.Id);

        for (var round = 0; round < 16; round++)
        {
            await s.Sql.ExecAsync("UPDATE tenant_members SET status = 'active' WHERE user_id = UUID_TO_BIN(@user);", ("@user", user.Id.ToString()));
            Func<Task<object>>[] operations =
            [
                async () => await store.UpdateMemberAsync(first, user.Id, new(null, "suspended", Reason), actor),
                async () => await store.UpdateMemberAsync(second, user.Id, new(null, "suspended", Reason), actor),
            ];
            // 奇数轮先占住用户行，让两个事务各自拿到租户行锁后在同一把用户行锁上等待，再同时放开。
            var results = round % 2 == 1
                ? await s.RaceBehindAsync("SELECT id FROM auth_users WHERE id = UUID_TO_BIN(@user) FOR UPDATE;", [("@user", user.Id.ToString())], operations)
                : await AdminUsersSql.RaceAsync(operations);

            var winner = Assert.Single(results.OfType<AdminTenantMemberResult>());
            Assert.True(winner.Changed);
            var loser = Assert.Single(results.OfType<Exception>());
            var error = Assert.IsType<CollectorStoreException>(loser);
            Assert.Equal(("LAST_ACTIVE_MEMBERSHIP", 409), (error.Code, error.StatusCode));
            Assert.Equal(1, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM tenant_members WHERE user_id = UUID_TO_BIN(@user) AND status = 'active';",
                ("@user", user.Id.ToString())));
            // 用户仍然能登录，看到的正是没有被停用的那个团队。
            var kept = winner.TenantId == first ? second : first;
            Assert.Equal([kept], (await s.SessionAsync(session))!.Value.Teams.Keys);
        }
        Assert.Equal(16, (await s.AuditsAsync(first)).Count + (await s.AuditsAsync(second)).Count);
    }

    // AC19：只有一个 active owner 时，降级或停用都是 409 LAST_TENANT_OWNER；已停用、未接受邀请的 owner 不算数。
    [AdminTenantsDatabaseFact]
    public async Task TheLastActiveOwnerCannotBeDemotedOrSuspended()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("最后所有者");
        var elsewhere = await s.TenantAsync("最后所有者-其他团队");
        var owner = await s.UserAsync();
        var deputy = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, owner.Id, "owner");
        await s.Sql.AddMemberAsync(tenant, deputy.Id, "admin");
        // 两人在别的团队都另有可用的成员关系，所以下面被拒绝只可能是因为最后一个所有者这条规则。
        await s.Sql.AddMemberAsync(elsewhere, owner.Id, "member");
        await s.Sql.AddMemberAsync(elsewhere, deputy.Id, "owner");

        await RejectedAsync(owner.Id);
        // 其他 owner 已停用或还没接受邀请：都不是可用的所有者。
        var dormant = await s.UserAsync();
        var invitee = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, dormant.Id, "owner", "suspended");
        await s.Sql.AddMemberAsync(tenant, invitee.Id, "owner", "invited");
        await RejectedAsync(owner.Id);
        Assert.Empty(await s.AuditsAsync(tenant));
        // 已停用的 owner 不是可用的所有者，给他改角色不受限制。
        Assert.True((await store.UpdateMemberAsync(tenant, dormant.Id, new("viewer", null, Reason), actor)).Changed);

        // 先把另一位成员升为 owner，原 owner 就可以降级了；之后新 owner 成了最后一个。
        Assert.True((await store.UpdateMemberAsync(tenant, deputy.Id, new("owner", null, Reason), actor)).Changed);
        Assert.Equal(new AdminTenantMemberResult(tenant, owner.Id, "member", "active", true, 0, false),
            await store.UpdateMemberAsync(tenant, owner.Id, new("member", null, Reason), actor));
        await RejectedAsync(deputy.Id);
        // 有两个 active owner 时停用其中一个可以，剩下的那个又成了最后一个。
        Assert.True((await store.UpdateMemberAsync(tenant, owner.Id, new("owner", null, Reason), actor)).Changed);
        Assert.True((await store.UpdateMemberAsync(tenant, deputy.Id, new(null, "suspended", Reason), actor)).Changed);
        await RejectedAsync(owner.Id);
        Assert.Equal(1, await ActiveOwnersAsync(s, tenant));

        async Task RejectedAsync(Guid user)
        {
            var written = (await s.AuditsAsync(tenant)).Count;
            foreach (var role in new[] { "admin", "member", "viewer" })
                await AdminUsersSql.AssertCodeAsync("LAST_TENANT_OWNER", 409, () => store.UpdateMemberAsync(tenant, user, new(role, null, Reason), actor));
            await AdminUsersSql.AssertCodeAsync("LAST_TENANT_OWNER", 409, () => store.UpdateMemberAsync(tenant, user, new(null, "suspended", Reason), actor));
            Assert.Equal(("owner", "active"), await s.MemberOrNullAsync(tenant, user));
            Assert.Equal(written, (await s.AuditsAsync(tenant)).Count);
        }
    }

    // AC19：只有两个 owner 时并发互相降级（或一个降级、一个停用），25 轮每轮恰好一个成功，租户始终有 active owner。
    [AdminTenantsDatabaseFact]
    public async Task TwoOwnersRemovingEachOtherConcurrentlyLeaveExactlyOneOwnerEveryRound()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("并发所有者");
        var elsewhere = await s.TenantAsync("并发所有者-其他团队");
        var first = await s.UserAsync();
        var second = await s.UserAsync();
        foreach (var user in new[] { first, second })
        {
            await s.Sql.AddMemberAsync(tenant, user.Id, "owner");
            await s.Sql.AddMemberAsync(elsewhere, user.Id, "owner");
        }

        const int rounds = 25;
        for (var round = 0; round < rounds; round++)
        {
            await s.Sql.ExecAsync("UPDATE tenant_members SET role = 'owner', status = 'active' WHERE tenant_id = UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString()));
            // 每三轮里有一轮是「一个降级、一个停用」，其余是互相降级。
            var secondRequest = round % 3 == 2
                ? new AdminTenantMemberUpdateRequest(null, "suspended", Reason)
                : new AdminTenantMemberUpdateRequest("admin", null, Reason);
            Func<Task<object>>[] operations =
            [
                async () => await store.UpdateMemberAsync(tenant, second.Id, new("member", null, Reason), actor),
                async () => await store.UpdateMemberAsync(tenant, first.Id, secondRequest, actor),
            ];
            // 奇数轮先占住租户行，让两个事务都在这把锁上等待后同时放开；偶数轮直接同时开始。
            var results = round % 2 == 1
                ? await s.RaceBehindAsync("SELECT id FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", [("@tenant", tenant.ToString())], operations)
                : await AdminUsersSql.RaceAsync(operations);

            // 恰好一个成功、一个 409；死锁或锁等待超时（1213 / 1205）不会冒出来。
            Assert.True(Assert.Single(results.OfType<AdminTenantMemberResult>()).Changed);
            var error = Assert.IsType<CollectorStoreException>(Assert.Single(results.OfType<Exception>()));
            Assert.Equal(("LAST_TENANT_OWNER", 409), (error.Code, error.StatusCode));
            Assert.Equal(1, await ActiveOwnersAsync(s, tenant));
        }
        Assert.Equal(rounds, (await s.AuditsAsync(tenant)).Count);
    }

    // AC20：按用户标识与按邮箱加入；加入后下一次请求即可看到新团队，原有团队不受影响；各种拒绝。
    [AdminTenantsDatabaseFact]
    public async Task MembersJoinByUserIdOrEmailAndSeeTheTeamOnTheNextRequest()
    {
        await using var s = new AdminTenantsScope();
        var clock = new AuthLoginThrottleTests.ManualTimeProvider(new DateTimeOffset(2026, 10, 9, 8, 7, 6, TimeSpan.Zero));
        var store = s.Tenants(clock);
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("加入");
        await s.RoomyAsync(tenant);
        var home = await s.TenantAsync("加入-原团队");
        await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "owner");
        var byId = await s.UserAsync();
        var byEmail = await s.UserAsync();
        await s.Sql.AddMemberAsync(home, byId.Id, "owner");
        await s.Sql.AddMemberAsync(home, byEmail.Id, "viewer");
        var session = await s.Sql.AddSessionAsync(byId.Id);
        Assert.Equal([home], (await s.SessionAsync(session))!.Value.Teams.Keys);

        // 按用户标识。
        var joined = await store.AddMemberAsync(tenant, new(byId.Id, null, "member", Reason), actor);
        Assert.Equal(new AdminTenantMemberResult(tenant, byId.Id, "member", "active", true, 0, false), joined);
        var next = (await s.SessionAsync(session))!.Value;
        Assert.Equal(("member", TenantStatuses.Active), next.Teams[tenant]);
        Assert.Equal(("owner", TenantStatuses.Active), next.Teams[home]);
        // 加入时间取应用时钟。
        Assert.Equal(clock.GetUtcNow().UtcDateTime, await s.Sql.ValueAsync(
            "SELECT created_at FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
            ("@tenant", tenant.ToString()), ("@user", byId.Id.ToString())));

        // 按邮箱：大小写与首尾空白不影响。
        var viaEmail = await store.AddMemberAsync(tenant, new(null, $"  {byEmail.Email.ToUpperInvariant()} ", " viewer ", Reason), actor);
        Assert.Equal(new AdminTenantMemberResult(tenant, byEmail.Id, "viewer", "active", true, 0, false), viaEmail);
        Assert.Equal(("viewer", "active"), await s.MemberOrNullAsync(tenant, byEmail.Id));
        Assert.Equal(("viewer", "active"), await s.MemberOrNullAsync(home, byEmail.Id));
        var written = (await s.AuditsAsync(tenant)).Count;
        Assert.Equal(2, written);

        // 目标的给法。
        var stranger = await s.UserAsync();
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(stranger.Id, stranger.Email, "member", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, null, "member", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, "  ", "member", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, "不是邮箱", "member", Reason), actor));
        foreach (var role in new[] { null, "", "superuser", "Member" })
            await AdminUsersSql.AssertCodeAsync("INVALID_ROLE", 400, () => store.AddMemberAsync(tenant, new(stranger.Id, null, role, Reason), actor));

        // 用户不存在 404；不是启用状态 409；已经是成员（不论成员状态）409。
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => store.AddMemberAsync(tenant, new(Guid.NewGuid(), null, "member", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404,
            () => store.AddMemberAsync(tenant, new(null, $"nobody-{Guid.NewGuid():N}@example.test", "member", Reason), actor));
        foreach (var status in new[] { "disabled", "pending" })
        {
            var inactive = await s.UserAsync(status: status);
            await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => store.AddMemberAsync(tenant, new(inactive.Id, null, "member", Reason), actor));
            await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => store.AddMemberAsync(tenant, new(null, inactive.Email, "member", Reason), actor));
            Assert.Null(await s.MemberOrNullAsync(tenant, inactive.Id));
        }
        await AdminUsersSql.AssertCodeAsync("MEMBER_ALREADY_EXISTS", 409, () => store.AddMemberAsync(tenant, new(byId.Id, null, "admin", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("MEMBER_ALREADY_EXISTS", 409, () => store.AddMemberAsync(tenant, new(null, byId.Email, "admin", Reason), actor));
        await s.Sql.ExecAsync("UPDATE tenant_members SET status = 'suspended' WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
            ("@tenant", tenant.ToString()), ("@user", byEmail.Id.ToString()));
        await AdminUsersSql.AssertCodeAsync("MEMBER_ALREADY_EXISTS", 409, () => store.AddMemberAsync(tenant, new(byEmail.Id, null, "admin", Reason), actor));
        Assert.Equal(("member", "active"), await s.MemberOrNullAsync(tenant, byId.Id));
        Assert.Equal(("viewer", "suspended"), await s.MemberOrNullAsync(tenant, byEmail.Id));
        Assert.Null(await s.MemberOrNullAsync(tenant, stranger.Id));
        Assert.Equal(written, (await s.AuditsAsync(tenant)).Count);

        // 冻结中的租户仍然可以由后台调整成员。
        await store.SetStatusAsync(tenant, new("frozen", Reason), actor);
        Assert.True((await store.AddMemberAsync(tenant, new(stranger.Id, null, "admin", Reason), actor)).Changed);
        Assert.True((await store.UpdateMemberAsync(tenant, stranger.Id, new("viewer", null, Reason), actor)).Changed);
        Assert.Equal(("viewer", "active"), await s.MemberOrNullAsync(tenant, stranger.Id));
    }

    // AC21：达到上限时加入或恢复成员被拒绝；显式允许超限时成功，列表与详情显示超出后的真实数字。
    [AdminTenantsDatabaseFact]
    public async Task TheMemberLimitRejectsAddAndRestoreUnlessExceedingIsDeclared()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var (plan, limit) = await s.LimitedPlanAsync();
        var tenant = await s.TenantAsync("上限");
        await s.SetPlanAsync(tenant, plan, "admin", DateTime.UtcNow.AddDays(30));
        await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "owner");

        // 还没到上限：加入成功，不算超限，审计里是操作后的人数。
        var early = await s.UserAsync();
        var result = await store.AddMemberAsync(tenant, new(early.Id, null, "member", Reason), actor);
        Assert.Equal((true, false), (result.Changed, result.MemberLimitExceeded));
        AssertSeat((await s.AuditsAsync(tenant))[^1], exceeded: false, limit, after: 2);

        // 填到上限：其中一位还没接受邀请（invited 也占名额）；另有一位已停用（不占名额）。
        var invitee = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, invitee.Id, "member", "invited");
        for (var seated = 3; seated < limit; seated++) await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "viewer");
        var dormant = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, dormant.Id, "member", "suspended");
        Assert.Equal(new UsageItem(limit, limit), await MembersAsync());
        var written = (await s.AuditsAsync(tenant)).Count;

        var newcomer = await s.UserAsync();
        await RejectedAsync(() => store.AddMemberAsync(tenant, new(newcomer.Id, null, "member", Reason), actor), plan, limit, limit);
        await RejectedAsync(() => store.AddMemberAsync(tenant, new(null, newcomer.Email, "member", Reason), actor), plan, limit, limit);
        await RejectedAsync(() => store.UpdateMemberAsync(tenant, dormant.Id, new(null, "active", Reason), actor), plan, limit, limit);
        Assert.Null(await s.MemberOrNullAsync(tenant, newcomer.Id));
        Assert.Equal(("member", "suspended"), await s.MemberOrNullAsync(tenant, dormant.Id));
        Assert.Equal(written, (await s.AuditsAsync(tenant)).Count);

        // 已经占着名额的 invited 成员转为 active 不再占新名额：到上限时也可以，不算超限。
        var activated = await store.UpdateMemberAsync(tenant, invitee.Id, new(null, "active", Reason), actor);
        Assert.Equal((true, "active", false), (activated.Changed, activated.Status, activated.MemberLimitExceeded));
        AssertSeat((await s.AuditsAsync(tenant))[^1], exceeded: false, limit, after: limit);
        Assert.Equal(new UsageItem(limit, limit), await MembersAsync());

        // 显式允许超限：加入成功并标记超限；列表与详情都是超出后的真实数字。
        var added = await store.AddMemberAsync(tenant, new(newcomer.Id, null, "member", Reason, AllowExceedMemberLimit: true), actor);
        Assert.Equal(new AdminTenantMemberResult(tenant, newcomer.Id, "member", "active", true, 0, true), added);
        AssertSeat((await s.AuditsAsync(tenant))[^1], exceeded: true, limit, after: limit + 1);
        Assert.Equal(new UsageItem(limit + 1, limit), await MembersAsync());

        var revived = await store.UpdateMemberAsync(tenant, dormant.Id, new(null, "active", Reason, AllowExceedMemberLimit: true), actor);
        Assert.Equal(new AdminTenantMemberResult(tenant, dormant.Id, "member", "active", true, 0, true), revived);
        AssertSeat((await s.AuditsAsync(tenant))[^1], exceeded: true, limit, after: limit + 2);
        Assert.Equal(new UsageItem(limit + 2, limit), await MembersAsync());
        var detail = await store.GetAsync(tenant);
        Assert.Equal(new UsageItem(limit + 2, limit), detail.Subscription!.Subscription.Usage.Members);
        Assert.Equal(limit + 2, detail.Members.Total);
        Assert.Equal(limit + 2, detail.Members.Items.Count(member => member.Status == "active"));

        // 超限之后，不声明就仍然加不进去（当前人数已经是超出后的数字）。
        var another = await s.UserAsync();
        await RejectedAsync(() => store.AddMemberAsync(tenant, new(another.Id, null, "member", Reason), actor), plan, limit, limit + 2);

        // 付费套餐已到期但还没被降级：按免费体验版的上限算。
        var freeLimit = Convert.ToInt32(await s.Sql.ValueAsync("SELECT max_members FROM subscription_plans WHERE code = 'free_trial';"),
            System.Globalization.CultureInfo.InvariantCulture);
        var lapsed = await s.TenantAsync("上限-已到期");
        await s.SetPlanAsync(lapsed, plan, "admin", DateTime.UtcNow.AddMinutes(-1));
        for (var seated = 0; seated < freeLimit; seated++) await s.Sql.AddMemberAsync(lapsed, (await s.UserAsync()).Id, seated == 0 ? "owner" : "member");
        await RejectedAsync(() => store.AddMemberAsync(lapsed, new(another.Id, null, "member", Reason), actor), "free_trial", freeLimit, freeLimit);

        async Task<UsageItem> MembersAsync() => Assert.Single((await store.ListAsync(new(TenantId: tenant))).Items).Members;

        static async Task RejectedAsync(Func<Task> action, string planCode, int limitValue, int currentValue)
        {
            var error = await Assert.ThrowsAsync<PlanLimitExceededException>(action);
            Assert.Equal(("PLAN_LIMIT_EXCEEDED", 409), (error.Code, error.StatusCode));
            Assert.Equal((planCode, PlanLimitKind.Members, limitValue, currentValue), (error.PlanCode, error.Limit, error.LimitValue, error.CurrentValue));
        }

        static void AssertSeat(AdminTenantsScope.AuditRow row, bool exceeded, int limit, int after)
        {
            var summary = row.After!.Value;
            Assert.Equal((exceeded, limit, after), (summary.GetProperty("limitExceeded").GetBoolean(), summary.GetProperty("memberLimit").GetInt32(),
                summary.GetProperty("memberCountAfter").GetInt32()));
        }
    }

    // AC21：只剩一个名额时并发加入多位用户，不声明超限就只有一位能加入。
    [AdminTenantsDatabaseFact]
    public async Task ConcurrentAddsNeverPassTheLimitWithoutDeclaringIt()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var (plan, limit) = await s.LimitedPlanAsync();
        var tenant = await s.TenantAsync("并发上限");
        await s.SetPlanAsync(tenant, plan, "admin", null);
        await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "owner");
        for (var seated = 1; seated < limit - 1; seated++) await s.Sql.AddMemberAsync(tenant, (await s.UserAsync()).Id, "member");
        var candidates = new List<AdminTenantsSql.TestUser>();
        for (var index = 0; index < 4; index++) candidates.Add(await s.UserAsync());

        for (var round = 0; round < 10; round++)
        {
            var operations = candidates.Select(candidate => (Func<Task<object>>)(async ()
                => await store.AddMemberAsync(tenant, new(candidate.Id, null, "member", Reason), actor))).ToArray();
            var results = round % 2 == 1
                ? await s.RaceBehindAsync("SELECT id FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", [("@tenant", tenant.ToString())], operations)
                : await AdminUsersSql.RaceAsync(operations);

            var winner = Assert.Single(results.OfType<AdminTenantMemberResult>());
            Assert.Equal((true, false), (winner.Changed, winner.MemberLimitExceeded));
            var rejected = results.OfType<Exception>().ToArray();
            Assert.Equal(candidates.Count - 1, rejected.Length);
            Assert.All(rejected, error => Assert.Equal(limit, Assert.IsType<PlanLimitExceededException>(error).CurrentValue));
            Assert.Equal(limit, await s.Sql.ScalarAsync(
                "SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('active','invited');",
                ("@tenant", tenant.ToString())));

            // 把这一轮加入的那位移走，空出一个名额给下一轮。
            await s.Sql.ExecAsync("DELETE FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
                ("@tenant", tenant.ToString()), ("@user", winner.UserId.ToString()));
        }
        Assert.Equal(10, (await s.AuditsAsync(tenant)).Count);
    }

    // AC24：6 种动作成功后各恰好一条审计，字段与摘要按设计；摘要与日志里没有邮箱，日志里没有原因原文。
    [AdminTenantsDatabaseFact]
    public async Task EachOfTheSixActionsWritesExactlyOneAuditRowWithItsSummary()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync(displayName: "审计操作人");
        var actor = s.Actor(admin.Id);
        var (plan, limit) = await s.LimitedPlanAsync();
        var tenant = await s.TenantAsync("审计");
        await s.SetPlanAsync(tenant, plan, "admin", null);
        var owner = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, owner.Id, "owner");
        var elsewhere = await s.TenantAsync("审计-其他团队");
        var target = await s.UserAsync();
        await s.Sql.AddMemberAsync(elsewhere, target.Id, "owner");
        const string freezeReason = "欠费 32 天，工单 #9001";
        var written = 0;

        await store.SetStatusAsync(tenant, new("frozen", $"  {freezeReason}  "), actor);
        var row = await NextAsync(AdminAuditActions.TenantFreeze, freezeReason);
        AssertJson("""{"status":"active"}""", row.Before);
        AssertJson("""{"status":"frozen"}""", row.After);

        await store.SetStatusAsync(tenant, new("active", "已补缴"), actor);
        row = await NextAsync(AdminAuditActions.TenantUnfreeze, "已补缴");
        AssertJson("""{"status":"frozen"}""", row.Before);
        AssertJson("""{"status":"active"}""", row.After);

        await store.AddMemberAsync(tenant, new(null, target.Email, "member", "客户申请加人"), actor);
        row = await NextAsync(AdminAuditActions.TenantMemberAdd, "客户申请加人");
        Assert.Null(row.Before);
        AssertJson($$"""{"userId":"{{target.Id:D}}","role":"member","status":"active","limitExceeded":false,"memberLimit":{{limit}},"memberCountAfter":2}""", row.After);

        await store.UpdateMemberAsync(tenant, target.Id, new("admin", null, "升为管理员"), actor);
        row = await NextAsync(AdminAuditActions.TenantMemberRoleChange, "升为管理员");
        AssertJson($$"""{"userId":"{{target.Id:D}}","role":"member"}""", row.Before);
        AssertJson($$"""{"userId":"{{target.Id:D}}","role":"admin"}""", row.After);

        await s.Sql.AddMcpTokenAsync(target.Id, tenant);
        await store.UpdateMemberAsync(tenant, target.Id, new(null, "suspended", "离职"), actor);
        row = await NextAsync(AdminAuditActions.TenantMemberSuspend, "离职");
        AssertJson($$"""{"userId":"{{target.Id:D}}","status":"active"}""", row.Before);
        AssertJson($$"""{"userId":"{{target.Id:D}}","status":"suspended","revokedMcpTokenCount":1}""", row.After);

        await store.UpdateMemberAsync(tenant, target.Id, new(null, "active", "误操作，恢复"), actor);
        row = await NextAsync(AdminAuditActions.TenantMemberRestore, "误操作，恢复");
        AssertJson($$"""{"userId":"{{target.Id:D}}","status":"suspended"}""", row.Before);
        AssertJson($$"""{"userId":"{{target.Id:D}}","status":"active","limitExceeded":false,"memberLimit":{{limit}},"memberCountAfter":2}""", row.After);

        Assert.Equal(6, written);
        // 6 条记录都记在目标租户上；另一个团队没有任何记录。
        Assert.Empty(await s.AuditsAsync(elsewhere));
        Assert.Equal(6, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);",
            ("@actor", admin.Id.ToString())));

        // 被拒绝的调用（校验失败、404、409）与无变化的提交都不新增记录。
        await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(tenant, new("frozen", null), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_ROLE", 400, () => store.UpdateMemberAsync(tenant, target.Id, new("root", null, Reason), actor));
        await AdminUsersSql.AssertCodeAsync("MEMBER_ALREADY_EXISTS", 409, () => store.AddMemberAsync(tenant, new(target.Id, null, "member", Reason), actor));
        await AdminUsersSql.AssertCodeAsync("LAST_TENANT_OWNER", 409, () => store.UpdateMemberAsync(tenant, owner.Id, new("viewer", null, Reason), actor));
        Assert.False((await store.SetStatusAsync(tenant, new("active", Reason), actor)).Changed);
        Assert.False((await store.UpdateMemberAsync(tenant, target.Id, new("admin", null, Reason), actor)).Changed);
        Assert.Equal(6, (await s.AuditsAsync(tenant)).Count);

        // 成功日志：6 条 Information，带动作码与标识，不带邮箱，也不带原因原文。
        var logs = s.StoreLog.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Text).ToArray();
        Assert.Equal(6, logs.Length);
        Assert.Contains(logs, text => text.Contains(AdminAuditActions.TenantMemberSuspend, StringComparison.Ordinal)
            && text.Contains(tenant.ToString(), StringComparison.Ordinal) && text.Contains(target.Id.ToString(), StringComparison.Ordinal)
            && text.Contains(admin.Id.ToString(), StringComparison.Ordinal));
        foreach (var text in logs.Concat(s.AuditLog.Entries.Select(entry => entry.Text)))
            AdminUsersSql.AssertNoSecret(text, [target.Email, owner.Email, admin.Email, freezeReason, "客户申请加人", "离职"]);

        async Task<AdminTenantsScope.AuditRow> NextAsync(string action, string reason)
        {
            var rows = await s.AuditsAsync(tenant);
            written++;
            Assert.Equal(written, rows.Count);
            var latest = rows[^1];
            Assert.Equal((action, admin.Id, AdminAuditTargetTypes.Tenant, tenant.ToString("D"), (Guid?)tenant, reason),
                (latest.Action, latest.Actor, latest.TargetType, latest.TargetId, latest.TenantId, latest.Reason));
            Assert.Equal((AdminTenantsScope.ClientIp, AdminTenantsScope.UserAgent), (latest.ClientIp, latest.UserAgent));
            // 摘要与整行里都没有邮箱。
            AdminUsersSql.AssertNoSecret(latest.Raw, [target.Email, owner.Email, admin.Email]);
            return latest;
        }

        static void AssertJson(string expected, JsonElement? actual)
        {
            Assert.True(actual.HasValue, "审计摘要不应为空");
            var summary = actual!.Value;
            // 键的集合与每个值都要相同（MySQL 的 JSON 列会重排键的顺序，所以按键逐个比较）。
            using var document = JsonDocument.Parse(expected);
            Assert.Equal(AdminUsersSql.Keys(document.RootElement), AdminUsersSql.Keys(summary));
            foreach (var property in document.RootElement.EnumerateObject())
                Assert.Equal(property.Value.GetRawText(), summary.GetProperty(property.Name).GetRawText());
        }
    }

    // AC24：审计写入失败时 6 种动作的业务改动全部回滚。
    [AdminTenantsDatabaseFact]
    public async Task AuditFailureRollsBackEveryWrite()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("审计失败");
        var frozenTenant = await s.TenantAsync("审计失败-已冻结", TenantStatuses.Frozen);
        var elsewhere = await s.TenantAsync("审计失败-其他团队");
        await s.RoomyAsync(tenant);
        var owner = await s.UserAsync();
        var member = await s.UserAsync();
        var dormant = await s.UserAsync();
        var newcomer = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, owner.Id, "owner");
        await s.Sql.AddMemberAsync(tenant, member.Id, "member");
        await s.Sql.AddMemberAsync(tenant, dormant.Id, "viewer", "suspended");
        await s.Sql.AddMemberAsync(elsewhere, member.Id, "owner");
        var token = McpTokenCodec.Hash(await s.Sql.AddMcpTokenAsync(member.Id, tenant));

        // 没有默认值的 NOT NULL 列让每一次审计 INSERT 都失败（1364），已有的行不受影响。
        await s.Sql.ExecAsync("ALTER TABLE admin_audit_events ADD COLUMN audit_test_block INT NOT NULL;");
        try
        {
            await FailsAsync(() => store.SetStatusAsync(tenant, new("frozen", "应回滚"), actor));
            await FailsAsync(() => store.SetStatusAsync(frozenTenant, new("active", "应回滚"), actor));
            await FailsAsync(() => store.AddMemberAsync(tenant, new(newcomer.Id, null, "member", "应回滚"), actor));
            await FailsAsync(() => store.UpdateMemberAsync(tenant, member.Id, new("admin", null, "应回滚"), actor));
            await FailsAsync(() => store.UpdateMemberAsync(tenant, member.Id, new(null, "suspended", "应回滚"), actor));
            await FailsAsync(() => store.UpdateMemberAsync(tenant, dormant.Id, new(null, "active", "应回滚"), actor));
        }
        finally
        {
            await s.Sql.ExecAsync("ALTER TABLE admin_audit_events DROP COLUMN audit_test_block;");
        }

        Assert.Equal((TenantStatuses.Active, TenantStatuses.Frozen), (await s.Sql.TenantStatusAsync(tenant), await s.Sql.TenantStatusAsync(frozenTenant)));
        Assert.Null(await s.MemberOrNullAsync(tenant, newcomer.Id));
        Assert.Equal(("member", "active"), await s.MemberOrNullAsync(tenant, member.Id));
        Assert.Equal(("viewer", "suspended"), await s.MemberOrNullAsync(tenant, dormant.Id));
        // 停用被回滚时，同一事务里的令牌吊销也一起回滚。
        Assert.NotNull(await s.Sql.Mcp.FindActiveByHashAsync(token));
        Assert.Empty(await s.AuditsAsync(tenant));
        Assert.Empty(await s.AuditsAsync(frozenTenant));
        Assert.DoesNotContain(s.StoreLog.Entries, entry => entry.Level == LogLevel.Information);

        // 审计表恢复后同样的操作照常成功。
        Assert.True((await store.UpdateMemberAsync(tenant, member.Id, new(null, "suspended", Reason), actor)).Changed);
        Assert.Single(await s.AuditsAsync(tenant));

        static async Task FailsAsync(Func<Task> action)
        {
            var error = await Assert.ThrowsAsync<MySqlException>(action);
            Assert.Equal(1364, error.Number);
        }
    }

    // AC26：072 未执行（没有审计表）时写操作照常成功并记警告；详情的冻结信息为空。
    [AdminTenantsDatabaseFact]
    public async Task WithoutTheAuditTableWritesSucceedWithAWarningAndTheDetailHasNoFreezeInfo()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        var admin = await s.UserAsync();
        var actor = s.Actor(admin.Id);
        var tenant = await s.TenantAsync("无审计表");
        await s.RoomyAsync(tenant);
        var owner = await s.UserAsync();
        var newcomer = await s.UserAsync();
        await s.Sql.AddMemberAsync(tenant, owner.Id, "owner");
        var session = await s.Sql.AddSessionAsync(owner.Id);
        AdminTenantDetailView whileMissing;

        var hidden = $"admin_audit_events_hidden_{Guid.NewGuid():N}"[..48];
        await s.Sql.ExecAsync($"RENAME TABLE admin_audit_events TO {hidden};");
        try
        {
            Assert.True((await store.SetStatusAsync(tenant, new("frozen", "072 未迁移"), actor)).Changed);
            Assert.True((await store.AddMemberAsync(tenant, new(newcomer.Id, null, "member", "072 未迁移"), actor)).Changed);
            Assert.True((await store.UpdateMemberAsync(tenant, newcomer.Id, new("viewer", null, "072 未迁移"), actor)).Changed);
            Assert.True((await store.UpdateMemberAsync(tenant, owner.Id, new("owner", null, "072 未迁移"), actor)).Changed is false);
            // 没有审计表时读详情不报错，冻结信息为空。
            whileMissing = await store.GetAsync(tenant);
        }
        finally
        {
            await s.Sql.ExecAsync($"RENAME TABLE {hidden} TO admin_audit_events;");
        }

        Assert.Equal(TenantStatuses.Frozen, whileMissing.Tenant.Status);
        Assert.Null(whileMissing.Tenant.Freeze);
        Assert.Equal(2, whileMissing.Members.Total);
        Assert.Equal(("owner", TenantStatuses.Frozen), (await s.SessionAsync(session))!.Value.Teams[tenant]);
        Assert.Equal(("viewer", "active"), await s.MemberOrNullAsync(tenant, newcomer.Id));
        // 审计表恢复之后：这次冻结没有留下记录，详情里的冻结信息仍然为空，状态仍是冻结。
        Assert.Empty(await s.AuditsAsync(tenant));
        var detail = await store.GetAsync(tenant);
        Assert.Equal((TenantStatuses.Frozen, (AdminTenantFreezeView?)null), (detail.Tenant.Status, detail.Tenant.Freeze));

        // 三次实际写入各有一条 7201 警告（带动作码与目标），警告里没有邮箱与原因。
        var warnings = s.AuditLog.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(3, warnings.Length);
        Assert.All(warnings, warning => Assert.Equal(7201, warning.EventId.Id));
        foreach (var action in new[] { AdminAuditActions.TenantFreeze, AdminAuditActions.TenantMemberAdd, AdminAuditActions.TenantMemberRoleChange })
            Assert.Contains(warnings, warning => warning.Text.Contains(action, StringComparison.Ordinal)
                && warning.Text.Contains(tenant.ToString("D"), StringComparison.Ordinal));
        foreach (var warning in warnings) AdminUsersSql.AssertNoSecret(warning.Text, [owner.Email, newcomer.Email, admin.Email, "072 未迁移"]);
    }

    private static Task<long> ActiveOwnersAsync(AdminTenantsScope s, Guid tenant) => s.Sql.ScalarAsync(
        "SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND role = 'owner' AND status = 'active';",
        ("@tenant", tenant.ToString()));
}
