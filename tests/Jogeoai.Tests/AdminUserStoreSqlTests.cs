using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 后台用户管理（<see cref="AdminUserStore"/>）在隔离库 <c>jogeoai_admin_users_test</c>（已执行 001–073）上的端到端行为：
/// 列表筛选、翻页与游标精度、详情各部分、禁用 / 启用的同事务吊销、踢下线、解除锁定、授予 / 撤销系统管理员、最后一个管理员（含并发）、
/// 审计字段与「无变化 / 校验失败不写、审计失败回滚」。需要 <c>JOGEOAI_ADMIN_USERS_TEST_CONNECTION</c>；未配置时跳过，绝不连接业务库。
/// 系统管理员是全局状态，本类与 <see cref="PasswordResetSqlTests"/> 在同一个禁用并行的集合里顺序执行；涉及管理员数量的用例开头先把库里的
/// 管理员全部降级。库会被重复使用：列表用例用每次运行唯一的邮箱片段隔离，不依赖全库计数。
/// </summary>
[Collection(AdminUsersSqlCollection.Name)]
public sealed class AdminUserStoreSqlTests
{
    [AdminUsersDatabaseFact]
    public async Task UnknownUserAnswers404FromEveryPerUserMethodAndWritesNoAudit()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var missing = Guid.NewGuid();
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.GetAsync(missing, null));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.SetStatusAsync(missing, new("disabled", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.SetStatusAsync(missing, new("active", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(missing, new("all"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(missing, new("session", Guid.NewGuid()), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.UnlockLoginAsync(missing, null, actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.SetSystemAdminAsync(missing, new(true, "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Users.SetSystemAdminAsync(missing, new(false, "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_FOUND", 404, () => f.Resets.RequestAsync(missing, null, actor));
        Assert.Equal(0, await f.AuditCountByActorAsync(actor.UserId));
        Assert.Empty(f.Mail.Sent);
    }

    [AdminUsersDatabaseFact]
    public async Task ListFiltersWorkAloneAndCombinedAndSearchIsCaseInsensitive()
    {
        var f = new AdminUsersSql();
        var run = Guid.NewGuid().ToString("N")[..10];
        var one = await f.CreateUserAsync($"au-{run}-one@example.test", displayName: "User One", tenant: false);
        var two = await f.CreateUserAsync($"au-{run}-two@example.test", status: "disabled", displayName: "User Two", tenant: false);
        var three = await f.CreateUserAsync($"au-{run}-three@example.test", status: "pending", tenant: false);
        var four = await f.CreateUserAsync($"au4-{Guid.NewGuid():N}@example.test", admin: true,
            displayName: $"Mixed-{run.ToUpperInvariant()}-Name", tenant: false);

        async Task<Guid[]> Ids(AdminUserListQuery query) => (await f.Users.ListAsync(query with { Limit = 100 })).Items.Select(i => i.UserId).ToArray();

        // Newest first; q matches the e-mail (stored lowercase) and the display name, in any case.
        Assert.Equal([four.Id, three.Id, two.Id, one.Id], await Ids(new(Q: run)));
        Assert.Equal([four.Id, three.Id, two.Id, one.Id], await Ids(new(Q: run.ToUpperInvariant())));
        Assert.Equal([one.Id], await Ids(new(Q: $"  {run}-ONE ")));
        Assert.Equal([four.Id], await Ids(new(Q: $"mixed-{run}")));
        Assert.Equal([three.Id, two.Id], await Ids(new(Q: $"AU-{run}-T")));
        // LIKE wildcards in the term are literal.
        Assert.Empty(await Ids(new(Q: run + "%")));
        Assert.Empty(await Ids(new(Q: run + "_one")));

        Assert.Equal([four.Id, one.Id], await Ids(new(Q: run, Status: "active")));
        Assert.Equal([two.Id], await Ids(new(Q: run, Status: "disabled")));
        Assert.Equal([three.Id], await Ids(new(Q: run, Status: "pending")));
        Assert.Equal([four.Id], await Ids(new(Q: run, IsSystemAdmin: true)));
        Assert.Equal([three.Id, two.Id, one.Id], await Ids(new(Q: run, IsSystemAdmin: false)));
        Assert.Equal([one.Id], await Ids(new(Q: run, Status: "active", IsSystemAdmin: false)));
        Assert.Empty(await Ids(new(Q: run, Status: "disabled", IsSystemAdmin: true)));
        // Filters without q: every returned row honours them.
        var admins = (await f.Users.ListAsync(new(Status: "active", IsSystemAdmin: true, Limit: 100))).Items;
        Assert.Contains(admins, item => item.UserId == four.Id);
        Assert.All(admins, item => Assert.Equal(("active", true), (item.Status, item.IsSystemAdmin)));

        var row = (await f.Users.ListAsync(new(Q: $"{run}-two"))).Items.Single();
        Assert.Equal((two.Id, two.Email, "User Two", "disabled", false, 0, (DateTimeOffset?)null, false),
            (row.UserId, row.Email, row.DisplayName, row.Status, row.IsSystemAdmin, row.TenantCount, row.LastActiveAt, row.IsLoginLocked));
        Assert.Equal(await f.CreatedAtAsync(two.Id), row.CreatedAt);
        Assert.Null((await f.Users.ListAsync(new(Q: $"{run}-three"))).Items.Single().DisplayName);
    }

    [AdminUsersDatabaseFact]
    public async Task ListPagingIsStableWhileUsersRegisterBetweenPages()
    {
        var f = new AdminUsersSql();
        var run = Guid.NewGuid().ToString("N")[..10];
        var users = new List<AdminUsersSql.TestUser>();
        for (var i = 1; i <= 5; i++) users.Add(await f.CreateUserAsync($"au-{run}-p{i}@example.test", tenant: false));
        var query = new AdminUserListQuery(Q: run, Limit: 2);

        var first = await f.Users.ListAsync(query);
        Assert.Equal([users[4].Id, users[3].Id], first.Items.Select(i => i.UserId));
        Assert.NotNull(first.NextCursor);
        // Two registrations land between pages: they must not show up on later pages, and nothing is skipped.
        var late1 = await f.CreateUserAsync($"au-{run}-late1@example.test", tenant: false);
        var late2 = await f.CreateUserAsync($"au-{run}-late2@example.test", tenant: false);
        var second = await f.Users.ListAsync(query with { Cursor = first.NextCursor });
        Assert.Equal([users[2].Id, users[1].Id], second.Items.Select(i => i.UserId));
        var third = await f.Users.ListAsync(query with { Cursor = second.NextCursor });
        Assert.Equal([users[0].Id], third.Items.Select(i => i.UserId));
        Assert.Null(third.NextCursor);

        var fresh = await f.Users.ListAsync(query with { Limit = 100 });
        Assert.Equal([late2.Id, late1.Id, users[4].Id, users[3].Id, users[2].Id, users[1].Id, users[0].Id], fresh.Items.Select(i => i.UserId));
        Assert.Null(fresh.NextCursor);
        // Exactly limit rows left: no phantom next page.
        Assert.Null((await f.Users.ListAsync(query with { Limit = 7 })).NextCursor);
        Assert.NotNull((await f.Users.ListAsync(query with { Limit = 6 })).NextCursor);
    }

    [AdminUsersDatabaseFact]
    public async Task CursorKeepsMicrosecondsAndTiesOnCreatedAtPageByIdWithoutGapsOrDuplicates()
    {
        var f = new AdminUsersSql();
        var run = Guid.NewGuid().ToString("N")[..10];
        var users = new List<AdminUsersSql.TestUser>();
        for (var i = 1; i <= 7; i++) users.Add(await f.CreateUserAsync($"au-{run}-tie{i}@example.test", tenant: false));
        // T has a full six-digit fraction; neighbours differ by exactly one microsecond, three rows share T exactly.
        var at = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(-3), DateTimeKind.Utc);
        at = new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond + 1_234_560, DateTimeKind.Utc);
        var micro = TimeSpan.FromTicks(10);
        var stamps = new[] { at + micro, at, at, at, at - micro, at - micro - micro, at - micro - micro };
        for (var i = 0; i < users.Count; i++) await f.SetCreatedAtAsync(users[i].Id, stamps[i]);

        // Expected order: created_at DESC, then the BINARY(16) id DESC (= the hex text of the UUID, descending).
        var expected = users.Select((user, index) => (user.Id, At: stamps[index]))
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id.ToString("N"), StringComparer.Ordinal)
            .ToArray();

        foreach (var limit in new[] { 1, 2, 3 })
        {
            var seen = new List<AdminUserListItem>();
            string? cursor = null;
            do
            {
                var page = await f.Users.ListAsync(new(Q: run, Cursor: cursor, Limit: limit));
                Assert.True(page.Items.Count <= limit);
                seen.AddRange(page.Items);
                if (page.NextCursor is { } next)
                {
                    // The cursor carries the last row's DATETIME(6) value to the microsecond.
                    var decoded = AdminUserStore.DecodeCursor(next)!.Value;
                    Assert.Equal((page.Items[^1].CreatedAt.UtcTicks, page.Items[^1].UserId), (decoded.CreatedAt.Ticks, decoded.UserId));
                }
                cursor = page.NextCursor;
            } while (cursor is not null);
            Assert.Equal(expected.Select(row => row.Id), seen.Select(item => item.UserId));
            Assert.Equal(expected.Select(row => new DateTimeOffset(row.At)), seen.Select(item => item.CreatedAt));
        }
    }

    [AdminUsersDatabaseFact]
    public async Task ListRowsReportTenantCountLastActivityAndLockStateFromTheDatabase()
    {
        var f = new AdminUsersSql();
        var run = Guid.NewGuid().ToString("N")[..10];
        var never = await f.CreateUserAsync($"au-{run}-never@example.test");
        var busy = await f.CreateUserAsync($"au-{run}-busy@example.test");
        await f.AddMembershipAsync(busy.Id, role: "viewer", memberStatus: "suspended");
        await f.AddMembershipAsync(busy.Id, tenantDeleted: true);
        var now = AdminUsersSql.Micro(DateTime.UtcNow);
        await f.AddSessionAsync(busy.Id, lastSeen: now.AddMinutes(-10));
        await f.AddSessionAsync(busy.Id, "revoked", lastSeen: now.AddMinutes(-2));
        await f.AddSessionAsync(busy.Id, "expired", lastSeen: now.AddMinutes(-30));
        await f.SetThrottleAsync(busy.Email, 30, f.Clock.GetUtcNow().AddMinutes(1));
        await f.SetThrottleAsync(never.Email, 3, null);

        async Task<AdminUserListItem> Row(AdminUsersSql.TestUser user)
            => (await f.Users.ListAsync(new(Q: user.Email))).Items.Single();

        var neverRow = await Row(never);
        Assert.Equal((1, (DateTimeOffset?)null, false), (neverRow.TenantCount, neverRow.LastActiveAt, neverRow.IsLoginLocked));
        // Deleted tenants are not counted; suspended memberships are. Revoked / expired sessions still count for activity.
        var busyRow = await Row(busy);
        Assert.Equal((2, (DateTimeOffset?)new DateTimeOffset(now.AddMinutes(-2)), true), (busyRow.TenantCount, busyRow.LastActiveAt, busyRow.IsLoginLocked));
        Assert.Equal(2L, await f.ScalarAsync("""
            SELECT COUNT(*) FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.user_id = UUID_TO_BIN(@user) AND t.deleted_at IS NULL;
            """, ("@user", busy.Id.ToString())));

        // After every session is revoked the last activity stays.
        Assert.Equal(1, (await f.Users.RevokeSessionsAsync(busy.Id, new("all"), f.ActorFor(Guid.NewGuid()))).RevokedSessionCount);
        Assert.Equal((DateTimeOffset?)new DateTimeOffset(now.AddMinutes(-2)), (await Row(busy)).LastActiveAt);
        // The lock has expired once the application clock passes locked_until.
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False((await Row(busy)).IsLoginLocked);
    }

    [AdminUsersDatabaseFact]
    public async Task DetailReturnsEverySectionAndNoSecret()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(displayName: "详情用户", password: "Detail-passw0rd");
        var suspendedTenant = await f.AddMembershipAsync(user.Id, role: "viewer", memberStatus: "suspended");
        var deletedTenant = await f.AddMembershipAsync(user.Id, tenantDeleted: true);
        var now = AdminUsersSql.Micro(DateTime.UtcNow);
        var current = await f.AddSessionAsync(user.Id, lastSeen: now.AddSeconds(1), ip: "203.0.113.77", agent: "Current/1.0");
        var others = new List<(Guid Id, string Token)>();
        for (var i = 0; i < 101; i++) others.Add(await f.AddSessionAsync(user.Id, lastSeen: now.AddSeconds(-i)));
        var revoked = await f.AddSessionAsync(user.Id, "revoked", lastSeen: now.AddSeconds(5));
        var expired = await f.AddSessionAsync(user.Id, "expired", lastSeen: now.AddSeconds(6));
        var mcp = new[]
        {
            await f.AddMcpTokenAsync(user.Id, user.TenantId!.Value), await f.AddMcpTokenAsync(user.Id, user.TenantId.Value),
            await f.AddMcpTokenAsync(user.Id, user.TenantId.Value, "revoked"), await f.AddMcpTokenAsync(user.Id, user.TenantId.Value, "expired"),
        };
        await f.SetThrottleAsync(user.Email, 3, null);
        var requestedAt = UserAccountSql.Db(f.Clock.GetUtcNow());
        var reset = await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        var link = f.Mail.Sent.Single();

        var detail = await f.Users.GetAsync(user.Id, current.Id);
        Assert.Equal((user.Id, user.Email, "详情用户", "active", false), (detail.UserId, detail.Email, detail.DisplayName, detail.Status, detail.IsSystemAdmin));
        Assert.NotNull(detail.EmailVerifiedAt);
        Assert.Equal(await f.CreatedAtAsync(user.Id), detail.CreatedAt);
        Assert.True(detail.UpdatedAt >= detail.CreatedAt);

        // Every membership, whatever its status, ordered by join time.
        Assert.Equal(
            [(user.TenantId.Value, false, "owner", "active"), (suspendedTenant, false, "viewer", "suspended"), (deletedTenant, true, "member", "active")],
            detail.Memberships.Select(m => (m.TenantId, m.TenantDeleted, m.Role, m.MemberStatus)));
        Assert.All(detail.Memberships, m => Assert.Equal(("测试租户", "active"), (m.TenantName, m.TenantStatus)));
        Assert.Equal(detail.Memberships.OrderBy(m => m.JoinedAt).Select(m => m.TenantId), detail.Memberships.Select(m => m.TenantId));

        // 100 most recently seen active sessions, the total, the current marker; revoked / expired ones are absent.
        Assert.Equal(100, detail.Sessions.Count);
        Assert.Equal(102, detail.ActiveSessionCount);
        Assert.Equal(new[] { current.Id }.Concat(others.Take(99).Select(s => s.Id)), detail.Sessions.Select(s => s.SessionId));
        Assert.DoesNotContain(detail.Sessions, s => s.SessionId == revoked.Id || s.SessionId == expired.Id);
        var first = detail.Sessions[0];
        Assert.Equal((true, "203.0.113.77", "Current/1.0", new DateTimeOffset(now.AddSeconds(1))),
            (first.IsCurrent, first.CreatedIp, first.UserAgent, first.LastSeenAt!.Value));
        Assert.Single(detail.Sessions, s => s.IsCurrent);
        Assert.All(detail.Sessions, s => Assert.True(s.ExpiresAt > DateTimeOffset.UtcNow && s.CreatedAt < s.ExpiresAt));

        Assert.Equal(new AdminUserLoginThrottleView(3, null, false), detail.LoginThrottle);
        Assert.Equal(2, detail.ActiveMcpTokenCount);
        Assert.Equal(new AdminUserPasswordResetView(requestedAt, reset.ExpiresAt, PasswordResetRules.Pending, PasswordResetRules.OriginAdmin), detail.PasswordReset);
        Assert.Null((await f.Users.GetAsync(user.Id, null)).Sessions.FirstOrDefault(s => s.IsCurrent));

        // The serialized response carries no password hash, session / MCP / reset token, or any of their hashes.
        var json = JsonSerializer.Serialize(detail, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var secrets = new List<string> { await f.PasswordHashAsync(user.Id), "Detail-passw0rd", link.Link, link.Token, IdentityStore.TokenHash(link.Token) };
        foreach (var session in others.Append(current).Append(revoked).Append(expired))
            secrets.AddRange([session.Token, IdentityStore.TokenHash(session.Token)]);
        foreach (var token in mcp) secrets.AddRange([token, McpTokenCodec.Hash(token)]);
        AdminUsersSql.AssertNoSecret(json, secrets);
        Assert.DoesNotContain("hash", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pbkdf2", json, StringComparison.OrdinalIgnoreCase);
    }

    [AdminUsersDatabaseFact]
    public async Task DisableRevokesSessionsMcpTokensAndResetLinksTogetherAndEnableRestoresNothing()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        const string password = "Disable-passw0rd";
        var user = await f.CreateUserAsync(password: password);
        var bystander = await f.CreateUserAsync();
        var sessions = new[] { await f.AddSessionAsync(user.Id), await f.AddSessionAsync(user.Id), await f.AddSessionAsync(user.Id) };
        await f.AddSessionAsync(user.Id, "revoked");
        await f.AddSessionAsync(user.Id, "expired");
        var bystanderSession = await f.AddSessionAsync(bystander.Id);
        var tenant = user.TenantId!.Value;
        var tokens = new[] { await f.AddMcpTokenAsync(user.Id, tenant), await f.AddMcpTokenAsync(user.Id, tenant) };
        await f.AddMcpTokenAsync(user.Id, tenant, "revoked");
        await f.AddMcpTokenAsync(user.Id, tenant, "expired");
        // A token in the same tenant created by someone else stays usable.
        await f.AddMembershipAsync(bystander.Id, tenantId: tenant);
        var bystanderToken = await f.AddMcpTokenAsync(bystander.Id, tenant);
        await f.Resets.RequestAsync(user.Id, null, actor);
        var link = f.Mail.Sent.Single();

        foreach (var session in sessions) Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));
        foreach (var token in tokens) Assert.NotNull(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(token)));
        var activeSessions = await f.ActiveSessionCountAsync(user.Id);
        var activeTokens = await f.ActiveMcpCountAsync(user.Id);
        Assert.Equal((3L, 2L), (activeSessions, activeTokens));
        var revokedSessionsBefore = await f.ScalarAsync("SELECT COUNT(*) FROM auth_sessions WHERE user_id = UUID_TO_BIN(@u) AND revoked_at IS NOT NULL;",
            ("@u", user.Id.ToString()));

        var disabled = await f.Users.SetStatusAsync(user.Id, new("disabled", "  违规封停 "), actor);
        Assert.Equal(new AdminUserStatusResult(user.Id, "disabled", true, 3, 2), disabled);
        // The reported counts are the rows that really changed.
        Assert.Equal((0L, 0L), (await f.ActiveSessionCountAsync(user.Id), await f.ActiveMcpCountAsync(user.Id)));
        Assert.Equal(revokedSessionsBefore + disabled.RevokedSessionCount, await f.ScalarAsync(
            "SELECT COUNT(*) FROM auth_sessions WHERE user_id = UUID_TO_BIN(@u) AND revoked_at IS NOT NULL;", ("@u", user.Id.ToString())));
        Assert.Equal(3L, await f.ScalarAsync("""
            SELECT COUNT(*) FROM mcp_access_tokens WHERE created_by_user_id = UUID_TO_BIN(@u) AND revoked_at IS NOT NULL;
            """, ("@u", user.Id.ToString()))); // the 2 just revoked + the one revoked before
        Assert.Equal("disabled", await f.StatusAsync(user.Id));

        // The next request with the old cookie / MCP token is rejected; the reset link is void; login is refused.
        foreach (var session in sessions) Assert.Null(await f.Identity.ValidateSessionAsync(session.Token));
        foreach (var token in tokens) Assert.Null(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(token)));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(bystanderSession.Token));
        Assert.NotNull(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(bystanderToken)));
        Assert.NotNull((await f.ResetRowAsync(link.Token)).VoidedAt);
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(link.Token, "Another-passw0rd")));
        Assert.Null(await f.Identity.LoginAsync(new(user.Email, password), new()));
        var detail = await f.Users.GetAsync(user.Id, null);
        Assert.Equal(("disabled", 0, 0, PasswordResetRules.Voided),
            (detail.Status, detail.ActiveSessionCount, detail.ActiveMcpTokenCount, detail.PasswordReset!.Status));

        var audit = (await f.AuditsAsync(user.Id)).Single(row => row.Action == AdminAuditActions.UserDisable);
        Assert.Equal(disabled.RevokedSessionCount, audit.After!.Value.GetProperty("revokedSessionCount").GetInt32());
        Assert.Equal(disabled.RevokedMcpTokenCount, audit.After.Value.GetProperty("revokedMcpTokenCount").GetInt32());

        // Enabling only flips the status back: nothing revoked comes back, but a fresh login works.
        var enabled = await f.Users.SetStatusAsync(user.Id, new("active", "申诉通过"), actor);
        Assert.Equal(new AdminUserStatusResult(user.Id, "active", true, 0, 0), enabled);
        foreach (var session in sessions) Assert.Null(await f.Identity.ValidateSessionAsync(session.Token));
        foreach (var token in tokens) Assert.Null(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(token)));
        Assert.Equal(PasswordResetRules.Voided, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);
        var login = await f.Identity.LoginAsync(new(user.Email, password), new());
        Assert.NotNull(login);
        Assert.NotNull(await f.Identity.ValidateSessionAsync(login.SessionToken!));
        Assert.Equal([AdminAuditActions.UserPasswordResetSend, AdminAuditActions.UserDisable, AdminAuditActions.UserEnable],
            (await f.AuditsAsync(user.Id)).Select(row => row.Action));
    }

    [AdminUsersDatabaseFact]
    public async Task StatusGuardsRejectAndRepeatingTheCurrentStatusChangesNothing()
    {
        var f = new AdminUsersSql();
        var self = await f.CreateUserAsync();
        var actor = f.ActorFor(self.Id);
        var active = await f.CreateUserAsync();
        var activeSession = await f.AddSessionAsync(active.Id);
        var disabled = await f.CreateUserAsync(status: "disabled");
        // A disabled account with a session row left over (written directly): the no-change path must not touch it.
        var leftover = await f.AddSessionAsync(disabled.Id);
        var pending = await f.CreateUserAsync(status: "pending");
        var updatedAt = await f.UpdatedAtAsync(active.Id);

        await AdminUsersSql.AssertCodeAsync("CANNOT_MODIFY_SELF", 409, () => f.Users.SetStatusAsync(self.Id, new("disabled", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_STATUS_NOT_SWITCHABLE", 409, () => f.Users.SetStatusAsync(pending.Id, new("active", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_STATUS_NOT_SWITCHABLE", 409, () => f.Users.SetStatusAsync(pending.Id, new("disabled", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => f.Users.SetStatusAsync(active.Id, new("disabled", null), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => f.Users.SetStatusAsync(active.Id, new("disabled", " "), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_STATUS", 400, () => f.Users.SetStatusAsync(active.Id, new("pending", "原因"), actor));

        Assert.Equal(new AdminUserStatusResult(active.Id, "active", false, 0, 0),
            await f.Users.SetStatusAsync(active.Id, new("active", "重复提交"), actor));
        Assert.Equal(new AdminUserStatusResult(disabled.Id, "disabled", false, 0, 0),
            await f.Users.SetStatusAsync(disabled.Id, new("disabled", "重复提交"), actor));
        // Enabling yourself is not a self-protection case and simply has nothing to change.
        Assert.False((await f.Users.SetStatusAsync(self.Id, new("active", "重复提交"), actor)).Changed);

        Assert.Equal(("active", "active", "disabled", "pending"),
            (await f.StatusAsync(self.Id), await f.StatusAsync(active.Id), await f.StatusAsync(disabled.Id), await f.StatusAsync(pending.Id)));
        Assert.Equal(updatedAt, await f.UpdatedAtAsync(active.Id));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(activeSession.Token));
        Assert.Equal(1L, await f.ScalarAsync("SELECT COUNT(*) FROM auth_sessions WHERE id = UUID_TO_BIN(@s) AND revoked_at IS NULL;",
            ("@s", leftover.Id.ToString())));
        Assert.Equal(0, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public async Task RevokeSessionsCoversBothScopesOwnershipAndNothingToRevoke()
    {
        var f = new AdminUsersSql();
        var admin = await f.CreateUserAsync();
        var actor = f.ActorFor(admin.Id);
        const string password = "Kick-passw0rd";
        var user = await f.CreateUserAsync(password: password);
        var other = await f.CreateUserAsync();
        var s1 = await f.AddSessionAsync(user.Id);
        var s2 = await f.AddSessionAsync(user.Id);
        var s3 = await f.AddSessionAsync(user.Id);
        var gone = await f.AddSessionAsync(user.Id, "revoked");
        var stale = await f.AddSessionAsync(user.Id, "expired");
        var foreign = await f.AddSessionAsync(other.Id);

        await AdminUsersSql.AssertCodeAsync("INVALID_SCOPE", 400, () => f.Users.RevokeSessionsAsync(user.Id, new(null), actor));
        await AdminUsersSql.AssertCodeAsync("SESSION_ID_REQUIRED", 400, () => f.Users.RevokeSessionsAsync(user.Id, new("session"), actor));
        await AdminUsersSql.AssertCodeAsync("SESSION_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(user.Id, new("session", foreign.Id), actor));
        await AdminUsersSql.AssertCodeAsync("SESSION_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(user.Id, new("session", Guid.NewGuid()), actor));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(foreign.Token));

        Assert.Equal(1, (await f.Users.RevokeSessionsAsync(user.Id, new("session", s1.Id, " 丢失手机 "), actor)).RevokedSessionCount);
        Assert.Null(await f.Identity.ValidateSessionAsync(s1.Token));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(s2.Token));
        // Already revoked / expired / just revoked: success with 0 and no audit.
        foreach (var session in new[] { s1, gone, stale })
            Assert.Equal(0, (await f.Users.RevokeSessionsAsync(user.Id, new("session", session.Id), actor)).RevokedSessionCount);

        Assert.Equal(2, (await f.Users.RevokeSessionsAsync(user.Id, new("all"), actor)).RevokedSessionCount);
        Assert.Null(await f.Identity.ValidateSessionAsync(s2.Token));
        Assert.Null(await f.Identity.ValidateSessionAsync(s3.Token));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(foreign.Token));
        Assert.Equal(0, (await f.Users.RevokeSessionsAsync(user.Id, new("all"), actor)).RevokedSessionCount);
        // Ownership is checked from both sides: the session belongs to user, not to other.
        await AdminUsersSql.AssertCodeAsync("SESSION_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(other.Id, new("session", s2.Id), actor));
        Assert.Equal(0L, await f.ActiveSessionCountAsync(user.Id));

        // The account status does not change and the user can log in again at once.
        Assert.Equal("active", await f.StatusAsync(user.Id));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, password), new()));

        // An administrator may sign themselves out.
        var own = await f.AddSessionAsync(admin.Id);
        Assert.Equal(1, (await f.Users.RevokeSessionsAsync(admin.Id, new("all"), actor)).RevokedSessionCount);
        Assert.Null(await f.Identity.ValidateSessionAsync(own.Token));

        var rows = await f.AuditsAsync(user.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["revokedSessionCount", "scope", "sessionId"], AdminUsersSql.Keys(rows[0].After));
        Assert.Equal(("session", s1.Id.ToString(), 1, "丢失手机"), (rows[0].After!.Value.GetProperty("scope").GetString(),
            rows[0].After!.Value.GetProperty("sessionId").GetString(), rows[0].After!.Value.GetProperty("revokedSessionCount").GetInt32(), rows[0].Reason));
        Assert.Equal(["revokedSessionCount", "scope"], AdminUsersSql.Keys(rows[1].After));
        Assert.Equal(("all", 2, (string?)null), (rows[1].After!.Value.GetProperty("scope").GetString(),
            rows[1].After!.Value.GetProperty("revokedSessionCount").GetInt32(), rows[1].Reason));
        Assert.Single(await f.AuditsAsync(admin.Id));
    }

    [AdminUsersDatabaseFact]
    public async Task UnlockClearsTheLockSoTheCorrectPasswordLogsInAtOnce()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        const string password = "Unlock-passw0rd";
        var user = await f.CreateUserAsync(password: password);
        var hash = LoginThrottleRules.AccountSubjectHash(user.Email);
        var lockedUntil = UserAccountSql.Db(f.Clock.GetUtcNow().AddMinutes(8));
        await f.SetThrottleAsync(user.Email, 31, lockedUntil);

        Assert.False((await f.Throttle.CheckAsync(hash, f.Clock.GetUtcNow())).IsAllowed);
        Assert.Equal(new AdminUserLoginThrottleView(31, lockedUntil, true), (await f.Users.GetAsync(user.Id, null)).LoginThrottle);
        Assert.True((await f.Users.ListAsync(new(Q: user.Email))).Items.Single().IsLoginLocked);

        Assert.True((await f.Users.UnlockLoginAsync(user.Id, "  客服工单 #42 ", actor)).Changed);
        Assert.True((await f.Throttle.CheckAsync(hash, f.Clock.GetUtcNow())).IsAllowed);
        Assert.Equal((0, (DateTime?)null), await f.ThrottleAsync(user.Email));
        Assert.Equal(new AdminUserLoginThrottleView(0, null, false), (await f.Users.GetAsync(user.Id, null)).LoginThrottle);
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, password), new()));
        Assert.Equal("active", await f.StatusAsync(user.Id));

        // Nothing left to clear, or no throttle row at all: success without audit.
        Assert.False((await f.Users.UnlockLoginAsync(user.Id, null, actor)).Changed);
        var clean = await f.CreateUserAsync();
        Assert.False((await f.Users.UnlockLoginAsync(clean.Id, null, actor)).Changed);
        Assert.Null(await f.ThrottleAsync(clean.Email));
        // Failures below the threshold (no lock) are still cleared.
        var counted = await f.CreateUserAsync();
        await f.SetThrottleAsync(counted.Email, 4, null);
        Assert.True((await f.Users.UnlockLoginAsync(counted.Id, null, actor)).Changed);
        Assert.Equal((0, (DateTime?)null), await f.ThrottleAsync(counted.Email));

        // Unlocking a disabled account only affects the throttle: the account still cannot log in.
        var banned = await f.CreateUserAsync(status: "disabled", password: password);
        await f.SetThrottleAsync(banned.Email, 30, f.Clock.GetUtcNow().AddMinutes(1));
        Assert.True((await f.Users.UnlockLoginAsync(banned.Id, null, actor)).Changed);
        Assert.Equal("disabled", await f.StatusAsync(banned.Id));
        Assert.Null(await f.Identity.LoginAsync(new(banned.Email, password), new()));

        var row = Assert.Single(await f.AuditsAsync(user.Id));
        Assert.Equal((AdminAuditActions.UserLoginUnlock, "客服工单 #42"), (row.Action, row.Reason));
        Assert.Equal(3, await f.AuditCountByActorAsync(actor.UserId)); // user, counted, banned
    }

    [AdminUsersDatabaseFact]
    public async Task GrantAndRevokeTakeEffectOnTheNextRequestWithGuards()
    {
        var f = new AdminUsersSql();
        await f.DemoteAllAdminsAsync();
        var admin = await f.CreateUserAsync(admin: true);
        var actor = f.ActorFor(admin.Id);
        var target = await f.CreateUserAsync();
        var targetSession = await f.AddSessionAsync(target.Id);

        async Task<int> ListAs(AdminUsersSql.TestUser user)
        {
            var context = new DefaultHttpContext();
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(user.Id, user.Email, null, "active", []), Guid.NewGuid(), "session");
            var controller = new AdminUsersController(f.Users, f.Resets, f.Research) { ControllerContext = new() { HttpContext = context } };
            var result = (await controller.List(null, null, null, null, 1)).Result;
            return Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;
        }

        Assert.Equal(403, await ListAs(target));
        Assert.Equal(new AdminUserSystemAdminResult(target.Id, true, true),
            await f.Users.SetSystemAdminAsync(target.Id, new(true, "  值班 "), actor));
        Assert.True(await f.Research.IsSystemAdministratorAsync(target.Id));
        Assert.Equal(200, await ListAs(target));
        Assert.Equal(new AdminUserSystemAdminResult(target.Id, true, false),
            await f.Users.SetSystemAdminAsync(target.Id, new(true, "重复"), actor));

        Assert.Equal(new AdminUserSystemAdminResult(target.Id, false, true),
            await f.Users.SetSystemAdminAsync(target.Id, new(false, "轮岗"), actor));
        Assert.False(await f.Research.IsSystemAdministratorAsync(target.Id));
        Assert.Equal(403, await ListAs(target));
        Assert.Equal(new AdminUserSystemAdminResult(target.Id, false, false),
            await f.Users.SetSystemAdminAsync(target.Id, new(false, "重复"), actor));
        // Granting and revoking never sign the user out.
        Assert.NotNull(await f.Identity.ValidateSessionAsync(targetSession.Token));

        await AdminUsersSql.AssertCodeAsync("CANNOT_MODIFY_SELF", 409, () => f.Users.SetSystemAdminAsync(admin.Id, new(false, "原因"), actor));
        var disabled = await f.CreateUserAsync(status: "disabled");
        var pending = await f.CreateUserAsync(status: "pending");
        await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => f.Users.SetSystemAdminAsync(disabled.Id, new(true, "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => f.Users.SetSystemAdminAsync(pending.Id, new(true, "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => f.Users.SetSystemAdminAsync(target.Id, new(true, null), actor));
        await AdminUsersSql.AssertCodeAsync("IS_SYSTEM_ADMIN_REQUIRED", 400, () => f.Users.SetSystemAdminAsync(target.Id, new(null, "原因"), actor));
        Assert.False(await f.IsAdminAsync(disabled.Id));

        // A disabled administrator does not count, so revoking it is allowed even with a single active administrator.
        var dormant = await f.CreateUserAsync(status: "disabled", admin: true);
        Assert.True((await f.Users.SetSystemAdminAsync(dormant.Id, new(false, "清理"), actor)).Changed);

        Assert.Equal([AdminAuditActions.UserSystemAdminGrant, AdminAuditActions.UserSystemAdminRevoke],
            (await f.AuditsAsync(target.Id)).Select(row => row.Action));
        Assert.Equal("值班", (await f.AuditsAsync(target.Id))[0].Reason);
        Assert.Single(await f.AuditsAsync(dormant.Id));
        Assert.Equal(3, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public async Task TheLastActiveAdministratorCanNeitherBeDisabledNorRevoked()
    {
        var f = new AdminUsersSql();
        await f.DemoteAllAdminsAsync();
        var only = await f.CreateUserAsync(admin: true, tenant: false);
        var actor = f.ActorFor(Guid.NewGuid()); // the operator is not re-checked inside the transaction
        await f.CreateUserAsync(status: "disabled", admin: true, tenant: false); // a disabled administrator does not count

        await AdminUsersSql.AssertCodeAsync("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetStatusAsync(only.Id, new("disabled", "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetSystemAdminAsync(only.Id, new(false, "原因"), actor));
        Assert.Equal(("active", true), (await f.StatusAsync(only.Id), await f.IsAdminAsync(only.Id)));
        Assert.Equal(0, await f.AuditCountByActorAsync(actor.UserId));

        // With a second active administrator the first can go, and then the second is the last one.
        var second = await f.CreateUserAsync(admin: true, tenant: false);
        Assert.True((await f.Users.SetStatusAsync(only.Id, new("disabled", "离职"), actor)).Changed);
        await AdminUsersSql.AssertCodeAsync("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetSystemAdminAsync(second.Id, new(false, "原因"), actor));
        await AdminUsersSql.AssertCodeAsync("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetStatusAsync(second.Id, new("disabled", "原因"), actor));
        Assert.Equal(1L, await f.ActiveAdminCountAsync());
        Assert.Equal(1, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public Task TwoAdministratorsDisablingEachOtherConcurrentlyLeaveExactlyOne()
        => RaceTwoAdministratorsAsync(
            (f, self, other) => f.Users.SetStatusAsync(other.Id, new("disabled", "并发禁用"), f.ActorFor(self.Id)),
            (f, self, other) => f.Users.SetStatusAsync(other.Id, new("disabled", "并发禁用"), f.ActorFor(self.Id)));

    [AdminUsersDatabaseFact]
    public Task TwoAdministratorsRevokingEachOtherConcurrentlyLeaveExactlyOne()
        => RaceTwoAdministratorsAsync(
            (f, self, other) => f.Users.SetSystemAdminAsync(other.Id, new(false, "并发撤销"), f.ActorFor(self.Id)),
            (f, self, other) => f.Users.SetSystemAdminAsync(other.Id, new(false, "并发撤销"), f.ActorFor(self.Id)));

    [AdminUsersDatabaseFact]
    public Task OneDisablingWhileTheOtherRevokesConcurrentlyLeavesExactlyOne()
        => RaceTwoAdministratorsAsync(
            (f, self, other) => f.Users.SetStatusAsync(other.Id, new("disabled", "并发禁用"), f.ActorFor(self.Id)),
            (f, self, other) => f.Users.SetSystemAdminAsync(other.Id, new(false, "并发撤销"), f.ActorFor(self.Id)));

    [AdminUsersDatabaseFact]
    public async Task EverySuccessfulWriteAppendsExactlyOneAuditRowWithTheDocumentedSummary()
    {
        var f = new AdminUsersSql();
        await f.DemoteAllAdminsAsync();
        var admin = await f.CreateUserAsync(admin: true);
        var actor = f.ActorFor(admin.Id);
        var target = await f.CreateUserAsync();
        var tenant = target.TenantId!.Value;
        var s1 = await f.AddSessionAsync(target.Id);
        await f.AddSessionAsync(target.Id);
        await f.AddMcpTokenAsync(target.Id, tenant);

        await f.Users.RevokeSessionsAsync(target.Id, new("session", s1.Id, "  换机 "), actor);
        await f.Users.RevokeSessionsAsync(target.Id, new("all"), actor);
        var lockedUntil = UserAccountSql.Db(f.Clock.GetUtcNow().AddMinutes(4));
        await f.SetThrottleAsync(target.Email, 31, lockedUntil);
        await f.Users.UnlockLoginAsync(target.Id, "解锁", actor);
        var reset = await f.Resets.RequestAsync(target.Id, " 忘记密码 ", actor);
        await f.Users.SetSystemAdminAsync(target.Id, new(true, "授权"), actor);
        await f.Users.SetSystemAdminAsync(target.Id, new(false, "撤权"), actor);
        await f.AddSessionAsync(target.Id);
        await f.AddMcpTokenAsync(target.Id, tenant);
        await f.Users.SetStatusAsync(target.Id, new("disabled", "封停"), actor);
        await f.Users.SetStatusAsync(target.Id, new("active", "解封"), actor);

        var rows = await f.AuditsAsync(target.Id);
        Assert.Equal(
        [
            AdminAuditActions.UserSessionsRevoke, AdminAuditActions.UserSessionsRevoke, AdminAuditActions.UserLoginUnlock,
            AdminAuditActions.UserPasswordResetSend, AdminAuditActions.UserSystemAdminGrant, AdminAuditActions.UserSystemAdminRevoke,
            AdminAuditActions.UserDisable, AdminAuditActions.UserEnable,
        ], rows.Select(row => row.Action));
        Assert.Equal(["换机", null, "解锁", "忘记密码", "授权", "撤权", "封停", "解封"], rows.Select(row => row.Reason));
        Assert.All(rows, row =>
        {
            Assert.Equal((admin.Id, AdminAuditTargetTypes.User, target.Id.ToString("D"), true, AdminUsersSql.ClientIp, AdminUsersSql.UserAgent),
                (row.Actor, row.TargetType, row.TargetId, row.TenantIsNull, row.ClientIp, row.UserAgent));
            Assert.True(row.CreatedAt > DateTime.UtcNow.AddMinutes(-5) && row.CreatedAt < DateTime.UtcNow.AddMinutes(1));
        });

        Assert.Null(rows[0].Before);
        Assert.Equal(["revokedSessionCount", "scope", "sessionId"], AdminUsersSql.Keys(rows[0].After));
        Assert.Null(rows[1].Before);
        Assert.Equal(["revokedSessionCount", "scope"], AdminUsersSql.Keys(rows[1].After));
        Assert.Equal(("all", 1), (rows[1].After!.Value.GetProperty("scope").GetString(), rows[1].After!.Value.GetProperty("revokedSessionCount").GetInt32()));

        Assert.Equal(["consecutiveFailures", "lockedUntil"], AdminUsersSql.Keys(rows[2].Before));
        Assert.Equal((31, lockedUntil), (rows[2].Before!.Value.GetProperty("consecutiveFailures").GetInt32(),
            rows[2].Before!.Value.GetProperty("lockedUntil").GetDateTimeOffset()));
        Assert.Equal(["consecutiveFailures", "lockedUntil"], AdminUsersSql.Keys(rows[2].After));
        Assert.Equal((0, JsonValueKind.Null), (rows[2].After!.Value.GetProperty("consecutiveFailures").GetInt32(),
            rows[2].After!.Value.GetProperty("lockedUntil").ValueKind));

        Assert.Null(rows[3].Before);
        Assert.Equal(["expiresAt"], AdminUsersSql.Keys(rows[3].After));
        Assert.Equal(reset.ExpiresAt, rows[3].After!.Value.GetProperty("expiresAt").GetDateTimeOffset());

        Assert.Equal((false, true), (rows[4].Before!.Value.GetProperty("isSystemAdmin").GetBoolean(), rows[4].After!.Value.GetProperty("isSystemAdmin").GetBoolean()));
        Assert.Equal((true, false), (rows[5].Before!.Value.GetProperty("isSystemAdmin").GetBoolean(), rows[5].After!.Value.GetProperty("isSystemAdmin").GetBoolean()));
        foreach (var index in new[] { 4, 5 })
        {
            Assert.Equal(["isSystemAdmin"], AdminUsersSql.Keys(rows[index].Before));
            Assert.Equal(["isSystemAdmin"], AdminUsersSql.Keys(rows[index].After));
        }

        Assert.Equal(["status"], AdminUsersSql.Keys(rows[6].Before));
        Assert.Equal("active", rows[6].Before!.Value.GetProperty("status").GetString());
        Assert.Equal(["revokedMcpTokenCount", "revokedSessionCount", "status"], AdminUsersSql.Keys(rows[6].After));
        Assert.Equal(("disabled", 1, 2), (rows[6].After!.Value.GetProperty("status").GetString(),
            rows[6].After!.Value.GetProperty("revokedSessionCount").GetInt32(), rows[6].After!.Value.GetProperty("revokedMcpTokenCount").GetInt32()));
        Assert.Equal(["status"], AdminUsersSql.Keys(rows[7].Before));
        Assert.Equal(["status"], AdminUsersSql.Keys(rows[7].After));
        Assert.Equal(("disabled", "active"), (rows[7].Before!.Value.GetProperty("status").GetString(), rows[7].After!.Value.GetProperty("status").GetString()));

        // No e-mail, password hash, token or token hash anywhere in the stored rows.
        var link = f.Mail.Sent.Single();
        var secrets = new[] { target.Email, await f.PasswordHashAsync(target.Id), link.Link, link.Token, IdentityStore.TokenHash(link.Token),
            LoginThrottleRules.AccountSubjectHash(target.Email) };
        foreach (var row in rows) AdminUsersSql.AssertNoSecret(row.Raw, secrets);
        Assert.Equal(8, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public async Task ValidationFailuresWriteNoAuditRow()
    {
        var f = new AdminUsersSql();
        await f.DemoteAllAdminsAsync();
        var only = await f.CreateUserAsync(admin: true, tenant: false);
        var self = await f.CreateUserAsync(tenant: false);
        var actor = f.ActorFor(self.Id);
        var user = await f.CreateUserAsync();
        var pending = await f.CreateUserAsync(status: "pending");
        var disabled = await f.CreateUserAsync(status: "disabled");
        var foreign = await f.AddSessionAsync(only.Id);
        await f.Resets.RequestAsync(user.Id, null, actor);
        var before = await f.AuditCountByActorAsync(actor.UserId);
        Assert.Equal(1, before);
        var tooLong = new string('因', 501);
        var missing = Guid.NewGuid();

        var failures = new (string Code, int Status, Func<Task> Action)[]
        {
            ("USER_NOT_FOUND", 404, () => f.Users.SetStatusAsync(missing, new("disabled", "原因"), actor)),
            ("USER_NOT_FOUND", 404, () => f.Users.UnlockLoginAsync(missing, null, actor)),
            ("SESSION_NOT_FOUND", 404, () => f.Users.RevokeSessionsAsync(user.Id, new("session", foreign.Id), actor)),
            ("CANNOT_MODIFY_SELF", 409, () => f.Users.SetStatusAsync(self.Id, new("disabled", "原因"), actor)),
            ("CANNOT_MODIFY_SELF", 409, () => f.Users.SetSystemAdminAsync(self.Id, new(false, "原因"), actor)),
            ("USER_STATUS_NOT_SWITCHABLE", 409, () => f.Users.SetStatusAsync(pending.Id, new("active", "原因"), actor)),
            ("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetStatusAsync(only.Id, new("disabled", "原因"), actor)),
            ("LAST_SYSTEM_ADMIN", 409, () => f.Users.SetSystemAdminAsync(only.Id, new(false, "原因"), actor)),
            ("USER_NOT_ACTIVE", 409, () => f.Users.SetSystemAdminAsync(disabled.Id, new(true, "原因"), actor)),
            ("USER_NOT_ACTIVE", 409, () => f.Resets.RequestAsync(disabled.Id, null, actor)),
            ("USER_NOT_ACTIVE", 409, () => f.Resets.RequestAsync(pending.Id, null, actor)),
            ("PASSWORD_RESET_RATE_LIMITED", 429, () => f.Resets.RequestAsync(user.Id, null, actor)),
            ("INVALID_REASON", 400, () => f.Users.SetStatusAsync(user.Id, new("disabled", ""), actor)),
            ("INVALID_REASON", 400, () => f.Users.SetSystemAdminAsync(user.Id, new(true, tooLong), actor)),
            ("INVALID_REASON", 400, () => f.Users.RevokeSessionsAsync(user.Id, new("all", null, tooLong), actor)),
            ("INVALID_REASON", 400, () => f.Users.UnlockLoginAsync(user.Id, tooLong, actor)),
            ("INVALID_REASON", 400, () => f.Resets.RequestAsync(user.Id, tooLong, actor)),
            ("INVALID_SCOPE", 400, () => f.Users.RevokeSessionsAsync(user.Id, new("everything"), actor)),
            ("SESSION_ID_REQUIRED", 400, () => f.Users.RevokeSessionsAsync(user.Id, new("session"), actor)),
            ("IS_SYSTEM_ADMIN_REQUIRED", 400, () => f.Users.SetSystemAdminAsync(user.Id, new(null, "原因"), actor)),
            ("INVALID_STATUS", 400, () => f.Users.SetStatusAsync(user.Id, new("locked", "原因"), actor)),
        };
        foreach (var (code, status, action) in failures) await AdminUsersSql.AssertCodeAsync(code, status, action);

        Assert.Equal(before, await f.AuditCountByActorAsync(actor.UserId));
        Assert.Equal(("active", true), (await f.StatusAsync(only.Id), await f.IsAdminAsync(only.Id)));
        Assert.Single(f.Mail.Sent);
    }

    [AdminUsersDatabaseFact]
    public async Task AuditInsertFailureRollsBackEveryBusinessChange()
    {
        var f = new AdminUsersSql();
        await f.DemoteAllAdminsAsync();
        var admin = await f.CreateUserAsync(admin: true);
        var actor = f.ActorFor(admin.Id);
        var target = await f.CreateUserAsync();
        var session = await f.AddSessionAsync(target.Id);
        var token = await f.AddMcpTokenAsync(target.Id, target.TenantId!.Value);
        var lockedUntil = UserAccountSql.Db(f.Clock.GetUtcNow().AddMinutes(4));
        await f.SetThrottleAsync(target.Email, 31, lockedUntil);
        var dormant = await f.CreateUserAsync(status: "disabled");
        var coAdmin = await f.CreateUserAsync(admin: true, tenant: false);
        await f.Resets.RequestAsync(target.Id, null, actor);
        var oldLink = f.Mail.Sent.Single();
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        var auditBefore = await f.AuditCountByActorAsync(actor.UserId);

        // A NOT NULL column without default makes every audit INSERT fail (1364) without touching existing rows.
        await f.ExecAsync("ALTER TABLE admin_audit_events ADD COLUMN audit_test_block INT NOT NULL;");
        try
        {
            async Task Fails(Func<Task> action)
            {
                var error = await Assert.ThrowsAsync<MySqlException>(action);
                Assert.Equal(1364, error.Number);
            }

            await Fails(() => f.Users.SetStatusAsync(target.Id, new("disabled", "应回滚"), actor));
            await Fails(() => f.Users.SetStatusAsync(dormant.Id, new("active", "应回滚"), actor));
            await Fails(() => f.Users.RevokeSessionsAsync(target.Id, new("all"), actor));
            await Fails(() => f.Users.RevokeSessionsAsync(target.Id, new("session", session.Id), actor));
            await Fails(() => f.Users.UnlockLoginAsync(target.Id, null, actor));
            await Fails(() => f.Users.SetSystemAdminAsync(target.Id, new(true, "应回滚"), actor));
            await Fails(() => f.Users.SetSystemAdminAsync(coAdmin.Id, new(false, "应回滚"), actor));
            await Fails(() => f.Resets.RequestAsync(target.Id, null, actor));

            Assert.Equal(("active", "disabled"), (await f.StatusAsync(target.Id), await f.StatusAsync(dormant.Id)));
            Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));
            Assert.NotNull(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(token)));
            Assert.Equal((31, (DateTime?)lockedUntil.UtcDateTime), await f.ThrottleAsync(target.Email));
            Assert.Equal((false, true), (await f.IsAdminAsync(target.Id), await f.IsAdminAsync(coAdmin.Id)));
            // The mail went out but the delivery mark and the voiding of older links were rolled back with the audit row:
            // the new link is unusable, the old one still is.
            var newLink = f.Mail.Sent.Last();
            var fresh = await f.ResetRowAsync(newLink.Token);
            Assert.Null(fresh.DeliveredAt);
            var old = await f.ResetRowAsync(oldLink.Token);
            Assert.Equal((false, (DateTime?)null, (DateTime?)null), (old.DeliveredAt is null, old.ConsumedAt, old.VoidedAt));
        }
        finally
        {
            await f.ExecAsync("ALTER TABLE admin_audit_events DROP COLUMN audit_test_block;");
        }

        Assert.Equal(auditBefore, await f.AuditCountByActorAsync(actor.UserId));
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400,
            () => f.Resets.ConfirmAsync(new(f.Mail.Sent.Last().Token, "Rolled-back-passw0rd")));
        await f.Resets.ConfirmAsync(new(oldLink.Token, "Still-usable-passw0rd"));
    }

    [AdminUsersDatabaseFact]
    public async Task MissingAuditTableLetsWritesSucceedWithAWarningThatCarriesNoSecret()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        var session = await f.AddSessionAsync(user.Id);
        var other = await f.CreateUserAsync();
        var hidden = $"admin_audit_events_hidden_{Guid.NewGuid():N}"[..48];
        await f.ExecAsync($"RENAME TABLE admin_audit_events TO {hidden};");
        try
        {
            Assert.Equal(1, (await f.Users.SetStatusAsync(user.Id, new("disabled", "072 未迁移"), actor)).RevokedSessionCount);
            Assert.Null(await f.Identity.ValidateSessionAsync(session.Token));
            await f.Resets.RequestAsync(other.Id, null, actor);
        }
        finally
        {
            await f.ExecAsync($"RENAME TABLE {hidden} TO admin_audit_events;");
        }
        Assert.Equal("disabled", await f.StatusAsync(user.Id));
        Assert.Null((await f.ResetRowAsync(f.Mail.Sent.Single().Token)).VoidedAt);
        Assert.Equal(0, await f.AuditCountByActorAsync(actor.UserId));

        var warnings = f.AuditLog.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, warning => Assert.Equal(7201, warning.EventId.Id));
        Assert.Contains(warnings, w => w.Text.Contains(AdminAuditActions.UserDisable, StringComparison.Ordinal) && w.Text.Contains(user.Id.ToString("D"), StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Text.Contains(AdminAuditActions.UserPasswordResetSend, StringComparison.Ordinal) && w.Text.Contains(other.Id.ToString("D"), StringComparison.Ordinal));
        var mail = f.Mail.Sent.Single();
        f.AssertLogsHaveNoSecret([mail.Token, IdentityStore.TokenHash(mail.Token), mail.Link, other.Email, user.Email, session.Token,
            IdentityStore.TokenHash(session.Token), await f.PasswordHashAsync(other.Id)]);
    }

    /// <summary>
    /// 只有两个系统管理员时让两个会减少启用管理员集合的操作并发执行，至少 20 轮：每轮恰好一个成功、一个 409 LAST_SYSTEM_ADMIN，
    /// 库里仍恰好剩一个启用的管理员，死锁或锁等待超时（1213 / 1205）不会冒出来。
    /// </summary>
    private static async Task RaceTwoAdministratorsAsync(
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserStatusResult>> first,
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserStatusResult>> second)
        => await RaceCoreAsync(async (f, a, b) => await first(f, a, b), async (f, a, b) => await second(f, a, b));

    private static async Task RaceTwoAdministratorsAsync(
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserSystemAdminResult>> first,
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserSystemAdminResult>> second)
        => await RaceCoreAsync(async (f, a, b) => await first(f, a, b), async (f, a, b) => await second(f, a, b));

    private static async Task RaceTwoAdministratorsAsync(
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserStatusResult>> first,
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<AdminUserSystemAdminResult>> second)
        => await RaceCoreAsync(async (f, a, b) => await first(f, a, b), async (f, a, b) => await second(f, a, b));

    private static async Task RaceCoreAsync(
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<object>> first,
        Func<AdminUsersSql, AdminUsersSql.TestUser, AdminUsersSql.TestUser, Task<object>> second)
    {
        const int Rounds = 25;
        var f = new AdminUsersSql();
        for (var round = 1; round <= Rounds; round++)
        {
            await f.DemoteAllAdminsAsync();
            var a = await f.CreateUserAsync(admin: true, tenant: false);
            var b = await f.CreateUserAsync(admin: true, tenant: false);
            Assert.Equal(2L, await f.ActiveAdminCountAsync());

            // Odd rounds hold both administrator rows from a third transaction first, so both operations have taken their snapshot
            // of the administrators and wait on the same row locks before either can go on (the case design §6 is about).
            var results = round % 2 == 1
                ? await f.RaceBehindUserLocksAsync([a.Id, b.Id], () => first(f, a, b), () => second(f, b, a))
                : await AdminUsersSql.RaceAsync(() => first(f, a, b), () => second(f, b, a));

            var successes = results.Where(result => result is not Exception).ToArray();
            var failures = results.OfType<Exception>().ToArray();
            Assert.True(successes.Length == 1, $"第 {round} 轮应恰好一个成功：{string.Join(" | ", results)}");
            var failure = Assert.IsType<CollectorStoreException>(Assert.Single(failures));
            Assert.Equal(("LAST_SYSTEM_ADMIN", 409), (failure.Code, failure.StatusCode));
            Assert.Equal(1L, await f.ActiveAdminCountAsync());
            // The winner's target is the one that lost its active-administrator standing; the other is untouched.
            var winnerTargetsB = ReferenceEquals(results[0], successes[0]);
            var survivor = winnerTargetsB ? a : b;
            Assert.Equal(("active", true), (await f.StatusAsync(survivor.Id), await f.IsAdminAsync(survivor.Id)));
            Assert.Single(await f.AuditsAsync(winnerTargetsB ? b.Id : a.Id));
            Assert.Empty(await f.AuditsAsync(survivor.Id));
        }
    }
}

/// <summary>系统管理员是全局状态：用户管理与密码重置的隔离库测试互相独占，顺序执行。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdminUsersSqlCollection
{
    public const string Name = "Admin users isolated SQL";
}

/// <summary>需要隔离测试库 jogeoai_admin_users_test（已执行 001–085）；缺少连接串即跳过。</summary>
public sealed class AdminUsersDatabaseFactAttribute : FactAttribute
{
    public const string Variable = "JOGEOAI_ADMIN_USERS_TEST_CONNECTION";

    public AdminUsersDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = "需要隔离测试库 jogeoai_admin_users_test（已执行 001–085）；不能使用业务库。";
    }
}

/// <summary>
/// 用户管理与密码重置隔离库测试的共用夹具：真实 Store（应用时钟用 <see cref="AuthLoginThrottleTests.ManualTimeProvider"/>）、
/// 可控的邮件替身、捕获日志，以及直接写库造数（用户、成员关系、会话、MCP 令牌、频控行）与读库核对的辅助方法。
/// 会话与 MCP 令牌按真实格式写入（令牌哈希与 <see cref="IdentityStore"/> / <see cref="McpTokenCodec"/> 一致），
/// 因此可以用 <see cref="IdentityStore.ValidateSessionAsync"/> 与 <see cref="McpTokenStore.FindActiveByHashAsync"/> 证明它们是否有效。
/// </summary>
internal sealed class AdminUsersSql
{
    internal const string TestDatabase = "jogeoai_admin_users_test";
    internal const string ClientIp = "203.0.113.21";
    internal const string UserAgent = "AdminUsersSqlTest/1.0 (测试)";
    internal const string SiteUrl = "http://localhost:3000";

    internal AdminUsersSql()
    {
        Connection = ConnectionString;
        Database = new MySqlDatabase(Connection);
        Writer = new AdminAuditWriter(AuditLog);
        Users = new AdminUserStore(Database, Writer, Clock);
        Resets = CreateResetStore(Mail, SiteUrl);
        Schema = new PasswordSelfServiceSchema(Database, Clock);
        Passwords = CreatePasswordStore(Mail);
        Identity = new IdentityStore(Database, new UnusedRegistrationMail());
        Mcp = new McpTokenStore(Database);
        Throttle = new MySqlLoginThrottleStore(Database, Options.Create(new LoginThrottleOptions()));
        Research = new ResearchStore(Database);
    }

    internal static string ConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(AdminUsersDatabaseFactAttribute.Variable)!;
            Assert.Equal(TestDatabase, new MySqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    internal string Connection { get; }
    internal MySqlDatabase Database { get; }
    internal AuthLoginThrottleTests.ManualTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    internal CapturingLogger<AdminAuditWriter> AuditLog { get; } = new();
    internal CapturingLogger<PasswordResetStore> ResetLog { get; } = new();
    internal CapturingLogger<AccountPasswordStore> PasswordLog { get; } = new();
    internal FakeResetMail Mail { get; } = new();
    internal AdminAuditWriter Writer { get; }
    internal AdminUserStore Users { get; }
    internal PasswordResetStore Resets { get; }
    internal PasswordSelfServiceSchema Schema { get; }
    internal AccountPasswordStore Passwords { get; }
    internal IdentityStore Identity { get; }
    internal McpTokenStore Mcp { get; }
    internal MySqlLoginThrottleStore Throttle { get; }
    internal ResearchStore Research { get; }

    internal PasswordResetStore CreateResetStore(IPasswordResetEmailSender mail, string? siteUrl)
        => new(Database, mail, Options.Create(new PasswordResetOptions { SiteUrl = siteUrl }), Writer, Clock, ResetLog);

    /// <summary>修改密码存储：默认参数（5 次 / 5 分钟 / 60 分钟），可以换成别的邮件替身或 084 探测。</summary>
    internal AccountPasswordStore CreatePasswordStore(IPasswordResetEmailSender mail, IPasswordSelfServiceSchema? schema = null)
        => new(Database, mail, schema ?? Schema, Options.Create(new PasswordChangeThrottleOptions()), Clock, PasswordLog);

    internal AdminActor ActorFor(Guid userId) => new(userId, ClientIp, UserAgent);

    internal sealed record TestUser(Guid Id, string Email, Guid? TenantId);

    internal sealed record ResetRow(string TokenHash, DateTime CreatedAt, DateTime ExpiresAt, DateTime? DeliveredAt, DateTime? ConsumedAt,
        DateTime? VoidedAt, string Raw);

    internal sealed record AuditRow(string Action, Guid Actor, string TargetType, string TargetId, bool TenantIsNull, string? Reason,
        string? ClientIp, string? UserAgent, JsonElement? Before, JsonElement? After, DateTime CreatedAt, string Raw);

    /// <summary>DATETIME(6) 精度（截断到微秒）的 UTC 时间。</summary>
    internal static DateTime Micro(DateTime value) => new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    internal async Task<TestUser> CreateUserAsync(string? email = null, string status = "active", bool admin = false, string? displayName = null,
        string? password = null, bool tenant = true)
    {
        var id = Guid.NewGuid();
        email ??= $"au-{id:N}@example.test";
        await ExecAsync("""
            INSERT INTO auth_users (id, email, password_hash, display_name, status, is_system_admin, email_verified_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @email, @hash, @name, @status, @admin, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", id.ToString()), ("@email", email), ("@hash", password is null ? "not-a-login" : IdentityStore.HashPassword(password)),
            ("@name", displayName), ("@status", status), ("@admin", admin));
        Guid? tenantId = tenant ? await AddMembershipAsync(id, role: "owner") : null;
        return new TestUser(id, email, tenantId);
    }

    /// <summary>为用户加一条成员关系；未给出租户时新建一个租户（可标记为已删除）。</summary>
    internal async Task<Guid> AddMembershipAsync(Guid userId, string role = "member", string memberStatus = "active", bool tenantDeleted = false,
        Guid? tenantId = null)
    {
        var tenant = tenantId ?? Guid.NewGuid();
        if (tenantId is null)
            await ExecAsync("""
                INSERT INTO tenants (id, name, status, deleted_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), '测试租户', 'active', IF(@deleted, UTC_TIMESTAMP(6), NULL), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@tenant", tenant.ToString()), ("@deleted", tenantDeleted));
        await ExecAsync("""
            INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@user), @role, @status, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@user", userId.ToString()), ("@role", role), ("@status", memberStatus));
        return tenant;
    }

    /// <summary>直接写入一个会话（state：active / revoked / expired，按数据库时钟）；返回会话标识与可被 IdentityStore 校验的令牌。</summary>
    internal async Task<(Guid Id, string Token)> AddSessionAsync(Guid userId, string state = "active", DateTime? lastSeen = null,
        string? ip = "203.0.113.5", string? agent = "Browser/1.0")
    {
        var id = Guid.NewGuid();
        var token = IdentityStore.CreateToken();
        var (created, expires, revoked) = Window(state);
        await ExecAsync($"""
            INSERT INTO auth_sessions (id, user_id, token_hash, expires_at, revoked_at, last_seen_at, created_at, created_ip, user_agent)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @hash, {expires}, {revoked}, @seen, {created}, @ip, @agent);
            """, ("@id", id.ToString()), ("@user", userId.ToString()), ("@hash", IdentityStore.TokenHash(token)), ("@seen", lastSeen),
            ("@ip", ip), ("@agent", agent));
        return (id, token);
    }

    /// <summary>直接写入一个 MCP 令牌（state：active / revoked / expired）；返回明文。</summary>
    internal async Task<string> AddMcpTokenAsync(Guid userId, Guid tenantId, string state = "active")
    {
        var token = McpTokenCodec.Generate();
        var (created, expires, revoked) = Window(state);
        await ExecAsync($"""
            INSERT INTO mcp_access_tokens (id, tenant_id, name, token_prefix, token_hash, site_ids, created_by_user_id, created_at, expires_at, revoked_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), '测试令牌', @prefix, @hash, NULL, UUID_TO_BIN(@user), {created}, {expires}, {revoked});
            """, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenantId.ToString()), ("@prefix", McpTokenCodec.DisplayPrefix(token)),
            ("@hash", McpTokenCodec.Hash(token)), ("@user", userId.ToString()));
        return token;
    }

    private static (string Created, string Expires, string Revoked) Window(string state) => state switch
    {
        "active" => ("UTC_TIMESTAMP(6) - INTERVAL 1 HOUR", "UTC_TIMESTAMP(6) + INTERVAL 1 DAY", "NULL"),
        "revoked" => ("UTC_TIMESTAMP(6) - INTERVAL 1 HOUR", "UTC_TIMESTAMP(6) + INTERVAL 1 DAY", "UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE"),
        "expired" => ("UTC_TIMESTAMP(6) - INTERVAL 2 DAY", "UTC_TIMESTAMP(6) - INTERVAL 1 DAY", "NULL"),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    internal Task SetThrottleAsync(string email, int failures, DateTimeOffset? lockedUntil)
        => ExecAsync("""
            DELETE FROM auth_login_throttle WHERE scope = 'account' AND subject_hash = @hash;
            INSERT INTO auth_login_throttle (scope, subject_hash, consecutive_failures, locked_until, updated_at)
            VALUES ('account', @hash, @failures, @until, UTC_TIMESTAMP(6));
            """, ("@hash", LoginThrottleRules.AccountSubjectHash(email)), ("@failures", failures),
            ("@until", lockedUntil is { } until ? UserAccountSql.Param(until) : null));

    internal async Task<(int Failures, DateTime? LockedUntil)?> ThrottleAsync(string email)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT consecutive_failures, locked_until FROM auth_login_throttle WHERE scope = 'account' AND subject_hash = @hash;
            """, connection);
        command.Parameters.AddWithValue("@hash", LoginThrottleRules.AccountSubjectHash(email));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
    }

    internal Task DemoteAllAdminsAsync() => ExecAsync("UPDATE auth_users SET is_system_admin = FALSE WHERE is_system_admin = TRUE;");

    internal Task<long> ActiveAdminCountAsync()
        => ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE status = 'active' AND is_system_admin = TRUE;");

    internal Task<long> ActiveSessionCountAsync(Guid userId) => ScalarAsync("""
        SELECT COUNT(*) FROM auth_sessions WHERE user_id = UUID_TO_BIN(@u) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
        """, ("@u", userId.ToString()));

    internal Task<long> ActiveMcpCountAsync(Guid userId) => ScalarAsync("""
        SELECT COUNT(*) FROM mcp_access_tokens WHERE created_by_user_id = UUID_TO_BIN(@u) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
        """, ("@u", userId.ToString()));

    internal Task SetCreatedAtAsync(Guid userId, DateTime createdAt)
        => ExecAsync("UPDATE auth_users SET created_at = @at WHERE id = UUID_TO_BIN(@u);", ("@at", createdAt), ("@u", userId.ToString()));

    internal async Task<DateTimeOffset> CreatedAtAsync(Guid userId)
        => new(DateTime.SpecifyKind((DateTime)(await ValueAsync("SELECT created_at FROM auth_users WHERE id = UUID_TO_BIN(@u);",
            ("@u", userId.ToString())))!, DateTimeKind.Utc));

    internal async Task<DateTime> UpdatedAtAsync(Guid userId)
        => (DateTime)(await ValueAsync("SELECT updated_at FROM auth_users WHERE id = UUID_TO_BIN(@u);", ("@u", userId.ToString())))!;

    internal async Task<string> StatusAsync(Guid userId)
        => (string)(await ValueAsync("SELECT status FROM auth_users WHERE id = UUID_TO_BIN(@u);", ("@u", userId.ToString())))!;

    internal async Task<bool> IsAdminAsync(Guid userId)
        => Convert.ToInt64(await ValueAsync("SELECT is_system_admin FROM auth_users WHERE id = UUID_TO_BIN(@u);", ("@u", userId.ToString())),
            CultureInfo.InvariantCulture) != 0;

    internal async Task<string> PasswordHashAsync(Guid userId)
        => (string)(await ValueAsync("SELECT password_hash FROM auth_users WHERE id = UUID_TO_BIN(@u);", ("@u", userId.ToString())))!;

    internal Task<long> ResetCountAsync(Guid userId, string condition = "TRUE", params (string Name, object? Value)[] args)
        => ScalarAsync($"SELECT COUNT(*) FROM auth_password_resets WHERE user_id = UUID_TO_BIN(@u) AND {condition};",
            [("@u", userId.ToString()), .. args]);

    internal async Task<ResetRow> ResetRowAsync(string token)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT token_hash, created_at, expires_at, delivered_at, consumed_at, voided_at,
                CONCAT_WS('|', HEX(id), HEX(user_id), token_hash, created_at, expires_at, COALESCE(delivered_at, ''),
                    COALESCE(consumed_at, ''), COALESCE(voided_at, ''))
            FROM auth_password_resets WHERE token_hash = @hash;
            """, connection);
        command.Parameters.AddWithValue("@hash", IdentityStore.TokenHash(token));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "找不到这条重置记录");
        DateTime? At(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
        return new ResetRow(reader.GetString(0), reader.GetDateTime(1), reader.GetDateTime(2), At(3), At(4), At(5), reader.GetString(6));
    }

    /// <summary>一条重置记录的来源（迁移 084 的 origin 列）。</summary>
    internal async Task<string> OriginAsync(string token)
        => (string)(await ValueAsync("SELECT origin FROM auth_password_resets WHERE token_hash = @hash;",
            ("@hash", IdentityStore.TokenHash(token))))!;

    internal Task<long> ColumnCountAsync(string table, string column) => ScalarAsync("""
        SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = @t AND column_name = @c;
        """, ("@t", table), ("@c", column));

    internal async Task<string> CheckClauseAsync(string constraint)
        => (string)(await ValueAsync("""
            SELECT check_clause FROM information_schema.check_constraints WHERE constraint_schema = DATABASE() AND constraint_name = @c;
            """, ("@c", constraint)))!;

    /// <summary>修改密码失败计数行（scope = pwd_change）；没有时为空。</summary>
    internal async Task<(int Failures, DateTime? LockedUntil)?> PasswordChangeThrottleAsync(Guid userId)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT consecutive_failures, locked_until FROM auth_login_throttle WHERE scope = 'pwd_change' AND subject_hash = @hash;
            """, connection);
        command.Parameters.AddWithValue("@hash", PasswordChangeRules.SubjectHash(userId));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
    }

    internal async Task<List<AuditRow>> AuditsAsync(Guid userId)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT action, BIN_TO_UUID(actor_user_id), target_type, target_id, tenant_id IS NULL, reason, client_ip, user_agent,
                CAST(before_json AS CHAR), CAST(after_json AS CHAR), created_at,
                CONCAT_WS('|', BIN_TO_UUID(id), created_at, BIN_TO_UUID(actor_user_id), action, target_type, target_id,
                    COALESCE(BIN_TO_UUID(tenant_id), ''), COALESCE(reason, ''), COALESCE(client_ip, ''), COALESCE(user_agent, ''),
                    COALESCE(CAST(before_json AS CHAR), ''), COALESCE(CAST(after_json AS CHAR), ''))
            FROM admin_audit_events WHERE target_type = 'user' AND target_id = @target ORDER BY seq;
            """, connection);
        command.Parameters.AddWithValue("@target", userId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<AuditRow>();
        while (await reader.ReadAsync())
            rows.Add(new AuditRow(reader.GetString(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) != 0, reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                Json(reader, 8), Json(reader, 9), reader.GetDateTime(10), reader.GetString(11)));
        return rows;

        static JsonElement? Json(MySqlDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal)) return null;
            using var document = JsonDocument.Parse(reader.GetString(ordinal));
            return document.RootElement.Clone();
        }
    }

    internal async Task<int> AuditCountByActorAsync(Guid actor)
        => (int)await ScalarAsync("SELECT COUNT(*) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@a);", ("@a", actor.ToString()));

    internal async Task<string> ShowCreateTableAsync(string table)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand($"SHOW CREATE TABLE {table};", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetString(1);
    }

    internal async Task<bool> TableExistsAsync(string table)
        => await ScalarAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = @t;",
            ("@t", table)) > 0;

    /// <summary>从迁移文件中取出某张表的 <c>CREATE TABLE IF NOT EXISTS</c> 语句（不含 DELIMITER 与存储过程），用于缺表用例结束时重建。</summary>
    internal static string MigrationCreateTable(string file, string table)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var text = File.ReadAllText(Path.Combine(directory.FullName, "db", "migrations", file));
        var start = text.IndexOf($"CREATE TABLE IF NOT EXISTS {table} (", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{file} 中没有 {table} 的建表语句");
        var end = text.IndexOf(';', start);
        return text[start..(end + 1)];
    }

    internal async Task ExecAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] args)
        => Convert.ToInt64(await ValueAsync(sql, args), CultureInfo.InvariantCulture);

    private async Task<object?> ValueAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await command.ExecuteScalarAsync();
    }

    private async Task<MySqlConnection> OpenAsync()
    {
        var connection = new MySqlConnection(Connection);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>审计日志、重置存储与修改密码存储捕获到的全部日志文本里都找不到任何给定的秘密。</summary>
    internal void AssertLogsHaveNoSecret(IEnumerable<string> secrets)
    {
        var list = secrets.ToArray();
        foreach (var entry in AuditLog.Entries.Concat(ResetLog.Entries).Concat(PasswordLog.Entries)) AssertNoSecret(entry.Text, list);
    }

    internal static void AssertNoSecret(string text, IEnumerable<string> secrets)
    {
        foreach (var secret in secrets.Where(secret => !string.IsNullOrEmpty(secret)))
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            if (secret.All(char.IsAsciiHexDigit)) Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static string[] Keys(JsonElement? element)
        => element is { ValueKind: JsonValueKind.Object } value
            ? value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray()
            : [];

    internal static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    /// <summary>
    /// 先用第三个事务以 <c>SELECT … FOR UPDATE</c> 锁住给定的用户行，再启动全部操作；确认它们都卡在这些行锁上（没有一个能完成）后放开，
    /// 使它们在同一把锁上真正竞争。返回各自的结果或异常（按传入顺序）。
    /// </summary>
    internal async Task<object?[]> RaceBehindUserLocksAsync(Guid[] users, params Func<Task<object>>[] operations)
    {
        await using var gate = await OpenAsync();
        await using var transaction = await gate.BeginTransactionAsync();
        var names = users.Select((_, index) => $"@u{index}").ToArray();
        await using (var command = new MySqlCommand(
            $"SELECT id FROM auth_users WHERE id IN ({string.Join(", ", names.Select(name => $"UUID_TO_BIN({name})"))}) ORDER BY id FOR UPDATE;",
            gate, transaction))
        {
            for (var index = 0; index < users.Length; index++) command.Parameters.AddWithValue(names[index], users[index].ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var locked = 0;
            while (await reader.ReadAsync()) locked++;
            Assert.Equal(users.Length, locked);
        }
        var racing = RaceAsync(operations);
        await Task.Delay(150);
        Assert.False(racing.IsCompleted, "并发操作应当都在被锁住的用户行上等待");
        await transaction.RollbackAsync();
        return await racing;
    }

    /// <summary>
    /// 按 mysql 客户端的方式逐条执行一个迁移脚本（支持 <c>DELIMITER</c>；语句之前的整行注释跳过）。MySqlConnector 默认使用 utf8mb4。
    /// </summary>
    internal async Task RunMigrationScriptAsync(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var delimiter = ";";
        var statement = new System.Text.StringBuilder();
        foreach (var raw in File.ReadAllLines(Path.Combine(directory.FullName, "db", "migrations", relativePath)))
        {
            var line = raw.Trim();
            if (line.StartsWith("DELIMITER ", StringComparison.OrdinalIgnoreCase))
            {
                delimiter = line["DELIMITER ".Length..].Trim();
                continue;
            }
            if (statement.Length == 0 && (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal))) continue;
            statement.AppendLine(raw);
            if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
            var sql = statement.ToString().TrimEnd();
            await ExecAsync(sql[..^delimiter.Length]);
            statement.Clear();
        }
        Assert.True(statement.ToString().Trim().Length == 0, $"{relativePath} 末尾有未结束的语句");
    }

    /// <summary>让两个操作尽量同时开始，返回各自的结果或异常（按传入顺序）。</summary>
    internal static async Task<object?[]> RaceAsync(params Func<Task<object>>[] operations)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ready = new CountdownEvent(operations.Length);
        var tasks = operations.Select(operation => Task.Run(async () =>
        {
            ready.Signal();
            await start.Task;
            try { return (object?)await operation(); }
            catch (Exception exception) { return exception; }
        })).ToArray();
        ready.Wait(TimeSpan.FromSeconds(10));
        start.SetResult();
        return await Task.WhenAll(tasks);
    }

    /// <summary>可控的重置邮件替身：记录每封邮件（含失败的那次），发送回调可以改库、执行另一个操作或抛出发送失败。</summary>
    internal sealed class FakeResetMail : IPasswordResetEmailSender
    {
        private readonly ConcurrentQueue<SentMail> sent = new();
        private readonly ConcurrentQueue<(string Email, DateTimeOffset ChangedAt)> changed = new();

        /// <summary>管理员发起与自助申请的重置邮件（含发送失败的那次），按发送顺序。</summary>
        internal IReadOnlyList<SentMail> Sent => sent.ToArray();

        /// <summary>「密码已修改」通知（含发送失败的那次）。</summary>
        internal IReadOnlyList<(string Email, DateTimeOffset ChangedAt)> Changed => changed.ToArray();

        internal Func<SentMail, Task>? OnSend { get; set; }

        internal Func<Task>? OnChanged { get; set; }

        public Task SendLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => RecordAsync(new SentMail(email, link, expiresAt, PasswordResetRules.OriginAdmin));

        public void EnsureConfigured() { }

        public Task SendSelfServiceLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => RecordAsync(new SentMail(email, link, expiresAt, PasswordResetRules.OriginSelf));

        public async Task SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default)
        {
            changed.Enqueue((email, changedAt));
            if (OnChanged is { } hook) await hook();
        }

        private async Task RecordAsync(SentMail mail)
        {
            sent.Enqueue(mail);
            if (OnSend is { } hook) await hook(mail);
        }
    }

    internal sealed record SentMail(string Email, string Link, DateTimeOffset ExpiresAt, string Template = PasswordResetRules.OriginAdmin)
    {
        internal string Token => Uri.UnescapeDataString(Link[(Link.IndexOf("#token=", StringComparison.Ordinal) + "#token=".Length)..]);
    }

    /// <summary>收集格式化文本、结构化字段与异常全文的日志记录器。</summary>
    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        internal ConcurrentQueue<(LogLevel Level, EventId EventId, string Text)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            Entries.Enqueue((logLevel, eventId, $"{formatter(state, exception)} | {fields} | {exception}"));
        }
    }

    private sealed class UnusedRegistrationMail : IRegistrationEmailSender
    {
        public void EnsureConfigured() => throw new NotSupportedException();

        public Task SendCodeAsync(string email, string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
