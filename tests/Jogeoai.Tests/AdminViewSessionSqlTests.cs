using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 系统管理员只读视角的视图会话（迁移 077）在隔离库 jogeoai_admin_view_test 上的行为：创建、续期、过期后重新进入、主动结束，
/// 同事务审计（impersonation.view_start / view_end）、事务内复核管理员标记、审计失败回滚、审计表与视图会话表缺失、并发创建，以及
/// <see cref="AdminViewSessionStore.FindGrantAsync"/> 的各种返回值。时间用可拨动的应用时钟。
/// </summary>
[Collection(AdminViewSqlCollection.Name)]
public sealed class AdminViewSessionSqlTests
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

    [AdminViewDatabaseFact]
    public async Task StartCreatesOneSixtyMinuteSessionAndOneAudit()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("进入");
        var site = await v.S.BrandAsync(tenant, "入口品牌");

        var view = await v.Store(clock).StartAsync(new(tenant, site, "  排查客户反馈  "), v.S.Actor(admin));

        var now = AdminTenantsScope.Micro(Start.UtcDateTime);
        Assert.Equal(new AdminViewSessionTenantView(tenant, $"{v.S.Token} 进入", TenantStatuses.Active, false), view.Tenant);
        Assert.Equal(site, view.SiteId);
        Assert.Equal(new DateTimeOffset(now.AddMinutes(60)), view.ExpiresAt);
        var row = Assert.Single(await v.RowsAsync(admin));
        Assert.Equal((view.ViewSessionId, tenant, (Guid?)site, "排查客户反馈"), (row.Id, row.TenantId, row.SiteId, row.Reason));
        Assert.Equal(now, row.CreatedAt);
        Assert.Equal(TimeSpan.FromMinutes(60), row.ExpiresAt - row.CreatedAt);
        Assert.Equal(((DateTime?)null, (string?)null), (row.EndedAt, row.EndReason));

        var audit = Assert.Single(await v.AuditsAsync(tenant));
        Assert.Equal((AdminAuditActions.ImpersonationViewStart, admin, AdminAuditTargetTypes.Impersonation, view.ViewSessionId.ToString("D"), (Guid?)tenant),
            (audit.Action, audit.Actor, audit.TargetType, audit.TargetId, audit.TenantId));
        Assert.Equal(("排查客户反馈", AdminTenantsScope.ClientIp, AdminTenantsScope.UserAgent), (audit.Reason, audit.ClientIp, audit.UserAgent));
        Assert.Null(audit.Before);
        var after = audit.After!.Value;
        Assert.Equal(new[] { "expiresAt", "siteId", "tenantId" }, after.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(tenant, after.GetProperty("tenantId").GetGuid());
        Assert.Equal(site, after.GetProperty("siteId").GetGuid());
        Assert.Equal(view.ExpiresAt, after.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Contains(v.StoreLog.Entries, entry => entry.Level == LogLevel.Information
            && entry.Text.Contains(AdminAuditActions.ImpersonationViewStart, StringComparison.Ordinal)
            && !entry.Text.Contains("排查客户反馈", StringComparison.Ordinal));
    }

    [AdminViewDatabaseFact]
    public async Task StartingAgainBeforeExpiryRenewsAndAuditsRenewedFrom()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("续期");
        var store = v.Store(clock);

        var first = await store.StartAsync(new(tenant, null, "第一次"), v.S.Actor(admin));
        clock.Advance(TimeSpan.FromMinutes(59));
        var second = await store.StartAsync(new(tenant, null, "续期"), v.S.Actor(admin));

        var rows = (await v.RowsAsync(admin)).ToDictionary(row => row.Id);
        Assert.Equal(2, rows.Count);
        var renewedAt = AdminTenantsScope.Micro(Start.AddMinutes(59).UtcDateTime);
        Assert.Equal(((DateTime?)renewedAt, "renewed"), (rows[first.ViewSessionId].EndedAt, rows[first.ViewSessionId].EndReason));
        Assert.Equal(((DateTime?)null, (string?)null), (rows[second.ViewSessionId].EndedAt, rows[second.ViewSessionId].EndReason));
        Assert.Equal(renewedAt, rows[second.ViewSessionId].CreatedAt);
        Assert.Equal(1, await v.OpenCountAsync(admin, tenant));

        var audits = await v.AuditsAsync(tenant);
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.Equal(AdminAuditActions.ImpersonationViewStart, audit.Action));
        Assert.False(audits[0].After!.Value.TryGetProperty("renewedFrom", out _));
        Assert.Equal(first.ViewSessionId, audits[1].After!.Value.GetProperty("renewedFrom").GetGuid());
        Assert.Equal(second.ViewSessionId.ToString("D"), audits[1].TargetId);
        Assert.Equal("续期", audits[1].Reason);
        Assert.True((await store.FindGrantAsync(admin, tenant)).ViewSessionId == second.ViewSessionId);
    }

    [AdminViewDatabaseFact]
    public async Task StartingAfterExpiryClosesTheOldRowAsExpiredWithoutRenewedFrom()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("过期");
        var store = v.Store(clock);

        var first = await store.StartAsync(new(tenant, null, "第一次"), v.S.Actor(admin));
        clock.Advance(TimeSpan.FromMinutes(60)); // expires_at > now no longer holds
        Assert.Null((await store.FindGrantAsync(admin, tenant)).ViewSessionId);
        var second = await store.StartAsync(new(tenant, null, "重新进入"), v.S.Actor(admin));

        var rows = (await v.RowsAsync(admin)).ToDictionary(row => row.Id);
        Assert.Equal("expired", rows[first.ViewSessionId].EndReason);
        Assert.Equal(AdminTenantsScope.Micro(Start.AddMinutes(60).UtcDateTime), rows[first.ViewSessionId].EndedAt);
        Assert.Null(rows[second.ViewSessionId].EndedAt);
        Assert.Equal(1, await v.OpenCountAsync(admin, tenant));
        var audits = await v.AuditsAsync(tenant);
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.False(audit.After!.Value.TryGetProperty("renewedFrom", out _)));
    }

    [AdminViewDatabaseFact]
    public async Task EndingClosesTheSessionOnceAndAuditsOnce()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("结束");
        var store = v.Store(clock);
        var view = await store.StartAsync(new(tenant, null, "进入"), v.S.Actor(admin));
        clock.Advance(TimeSpan.FromMinutes(5));

        var ended = await store.EndAsync(view.ViewSessionId, v.S.Actor(admin));

        var endedAt = AdminTenantsScope.Micro(Start.AddMinutes(5).UtcDateTime);
        Assert.Equal(new AdminViewSessionEndResult(view.ViewSessionId, true, new DateTimeOffset(endedAt)), ended);
        var row = Assert.Single(await v.RowsAsync(admin));
        Assert.Equal(((DateTime?)endedAt, "ended"), (row.EndedAt, row.EndReason));
        var audits = await v.AuditsAsync(tenant);
        Assert.Equal(2, audits.Count);
        var end = audits[1];
        Assert.Equal((AdminAuditActions.ImpersonationViewEnd, AdminAuditTargetTypes.Impersonation, view.ViewSessionId.ToString("D"), (Guid?)tenant, (string?)null),
            (end.Action, end.TargetType, end.TargetId, end.TenantId, end.Reason));
        Assert.Null(end.Before);
        Assert.Equal(new[] { "endedAt" }, end.After!.Value.EnumerateObject().Select(p => p.Name));
        Assert.Equal(new DateTimeOffset(endedAt), end.After.Value.GetProperty("endedAt").GetDateTimeOffset());
        Assert.Null((await store.FindGrantAsync(admin, tenant)).ViewSessionId);

        // Ending again changes nothing and writes no audit.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new AdminViewSessionEndResult(view.ViewSessionId, false, new DateTimeOffset(endedAt)),
            await store.EndAsync(view.ViewSessionId, v.S.Actor(admin)));
        Assert.Equal(2, (await v.AuditsAsync(tenant)).Count);
        Assert.Equal(((DateTime?)endedAt, "ended"), ((await v.RowsAsync(admin))[0].EndedAt, (await v.RowsAsync(admin))[0].EndReason));
    }

    [AdminViewDatabaseFact]
    public async Task EndingAnExpiredSessionChangesNothing()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("到期后结束");
        var store = v.Store(clock);
        var view = await store.StartAsync(new(tenant, null, "进入"), v.S.Actor(admin));
        clock.Advance(TimeSpan.FromMinutes(61));

        Assert.Equal(new AdminViewSessionEndResult(view.ViewSessionId, false, view.ExpiresAt), await store.EndAsync(view.ViewSessionId, v.S.Actor(admin)));
        var row = Assert.Single(await v.RowsAsync(admin));
        Assert.Equal(((DateTime?)null, (string?)null), (row.EndedAt, row.EndReason));
        Assert.Single(await v.AuditsAsync(tenant));
    }

    [AdminViewDatabaseFact]
    public async Task EndingSomebodyElsesOrAMissingSessionIsNotFound()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var owner = await v.AdminAsync();
        var other = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("别人的会话");
        var store = v.Store(clock);
        var view = await store.StartAsync(new(tenant, null, "进入"), v.S.Actor(owner));

        await AssertCodeAsync("ADMIN_VIEW_SESSION_NOT_FOUND", 404, () => store.EndAsync(view.ViewSessionId, v.S.Actor(other)));
        await AssertCodeAsync("ADMIN_VIEW_SESSION_NOT_FOUND", 404, () => store.EndAsync(Guid.NewGuid(), v.S.Actor(owner)));
        var row = Assert.Single(await v.RowsAsync(owner));
        Assert.Equal(((DateTime?)null, (string?)null), (row.EndedAt, row.EndReason));
        Assert.Single(await v.AuditsAsync(tenant));
        Assert.Equal(view.ViewSessionId, (await store.FindGrantAsync(owner, tenant)).ViewSessionId);
    }

    [AdminViewDatabaseFact]
    public async Task FrozenSystemAndOwnTenantsCanBeViewedButMissingTenantsAndForeignSitesCannot()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var store = v.Store(clock);
        var actor = v.S.Actor(admin);

        var frozen = await v.S.TenantAsync("已冻结", TenantStatuses.Frozen);
        Assert.Equal(TenantStatuses.Frozen, (await store.StartAsync(new(frozen, null, "冻结租户"), actor)).Tenant.Status);
        Assert.Equal(TenantStatuses.Frozen, (await store.FindGrantAsync(admin, frozen)).TenantStatus);

        var system = SystemTenants.All[0];
        var systemView = await store.StartAsync(new(system, null, "系统租户"), actor);
        Assert.True(systemView.Tenant.IsSystemTenant);
        Assert.True((await store.FindGrantAsync(admin, system)).Granted);

        // The administrator is an owner of the target tenant: still allowed (the view itself stays read-only).
        var own = await v.S.TenantAsync("自己的团队");
        await v.S.Sql.AddMemberAsync(own, admin, "owner");
        var archived = await v.S.BrandAsync(own, "已归档品牌", status: "archived");
        Assert.Equal(archived, (await store.StartAsync(new(own, archived, "自己的团队"), actor)).SiteId);

        var deleted = await v.S.TenantAsync("已删除");
        await v.S.Sql.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", deleted.ToString()));
        await AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.StartAsync(new(deleted, null, "已删除"), actor));
        await AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.StartAsync(new(Guid.NewGuid(), null, "不存在"), actor));
        Assert.Equal(AdminViewGrantLookup.TenantMissing, await store.FindGrantAsync(admin, deleted));

        var elsewhere = await v.S.TenantAsync("别的团队");
        var foreignSite = await v.S.BrandAsync(elsewhere, "别的团队的品牌");
        await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => store.StartAsync(new(own, foreignSite, "品牌不属于该租户"), actor));
        await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => store.StartAsync(new(own, Guid.NewGuid(), "品牌不存在"), actor));

        Assert.Equal(3, (await v.RowsAsync(admin)).Count);
        Assert.Empty(await v.AuditsAsync(deleted));
        Assert.Empty(await v.AuditsAsync(elsewhere));
        Assert.Single(await v.AuditsAsync(own));
    }

    [AdminViewDatabaseFact]
    public async Task FindGrantReportsTheTenantAndOnlyThisAdministratorsLiveSession()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var other = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("查询");
        var second = await v.S.TenantAsync("另一个租户");
        var store = v.Store(clock);

        Assert.Equal(new AdminViewGrantLookup(true, TenantStatuses.Active, null, null), await store.FindGrantAsync(admin, tenant));
        var view = await store.StartAsync(new(tenant, null, "进入"), v.S.Actor(admin));

        var live = await store.FindGrantAsync(admin, tenant);
        Assert.Equal(new AdminViewGrantLookup(true, TenantStatuses.Active, view.ViewSessionId, view.ExpiresAt), live);
        Assert.True(live.Granted);
        // Another administrator, another tenant, a missing tenant.
        Assert.Equal(new AdminViewGrantLookup(true, TenantStatuses.Active, null, null), await store.FindGrantAsync(other, tenant));
        Assert.Equal(new AdminViewGrantLookup(true, TenantStatuses.Active, null, null), await store.FindGrantAsync(admin, second));
        Assert.Equal(AdminViewGrantLookup.TenantMissing, await store.FindGrantAsync(admin, Guid.NewGuid()));

        // One tick before expiry the session is still valid; at the expiry instant it is not.
        clock.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromTicks(10));
        Assert.True((await store.FindGrantAsync(admin, tenant)).Granted);
        clock.Advance(TimeSpan.FromTicks(10));
        Assert.False((await store.FindGrantAsync(admin, tenant)).Granted);

        // Ended.
        var again = await store.StartAsync(new(tenant, null, "再次进入"), v.S.Actor(admin));
        Assert.Equal(again.ViewSessionId, (await store.FindGrantAsync(admin, tenant)).ViewSessionId);
        await store.EndAsync(again.ViewSessionId, v.S.Actor(admin));
        Assert.Equal(new AdminViewGrantLookup(true, TenantStatuses.Active, null, null), await store.FindGrantAsync(admin, tenant));
    }

    [AdminViewDatabaseFact]
    public async Task StartRechecksTheAdministratorInsideTheTransaction()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var tenant = await v.S.TenantAsync("复核");
        var store = v.Store(clock);

        var revoked = await v.AdminAsync();
        await v.S.Sql.ExecAsync("UPDATE auth_users SET is_system_admin = FALSE WHERE id = UUID_TO_BIN(@user);", ("@user", revoked.ToString()));
        await AssertCodeAsync("ADMIN_REQUIRED", 403, () => store.StartAsync(new(tenant, null, "已撤销"), v.S.Actor(revoked)));

        var disabled = await v.AdminAsync();
        await v.S.Sql.ExecAsync("UPDATE auth_users SET status = 'disabled' WHERE id = UUID_TO_BIN(@user);", ("@user", disabled.ToString()));
        await AssertCodeAsync("ADMIN_REQUIRED", 403, () => store.StartAsync(new(tenant, null, "已禁用"), v.S.Actor(disabled)));

        await AssertCodeAsync("ADMIN_REQUIRED", 403, () => store.StartAsync(new(tenant, null, "不存在的用户"), v.S.Actor(Guid.NewGuid())));

        Assert.Empty(await v.RowsAsync(revoked));
        Assert.Empty(await v.RowsAsync(disabled));
        Assert.Equal(0, await v.S.Sql.ScalarAsync("SELECT COUNT(*) FROM admin_view_sessions WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString())));
        Assert.Empty(await v.AuditsAsync(tenant));
    }

    [AdminViewDatabaseFact]
    public async Task AuditFailureRollsBackTheSessionWrite()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("审计失败");
        var store = v.Store(clock);
        var open = await store.StartAsync(new(tenant, null, "先进入"), v.S.Actor(admin));
        clock.Advance(TimeSpan.FromMinutes(1));

        // A NOT NULL column without a default makes every audit INSERT fail (1364); existing rows are untouched.
        await v.S.Sql.ExecAsync("ALTER TABLE admin_audit_events ADD COLUMN audit_test_block INT NOT NULL;");
        try
        {
            await Assert.ThrowsAsync<MySqlException>(() => store.StartAsync(new(tenant, null, "续期应回滚"), v.S.Actor(admin)));
            await Assert.ThrowsAsync<MySqlException>(() => store.EndAsync(open.ViewSessionId, v.S.Actor(admin)));
        }
        finally
        {
            await v.S.Sql.ExecAsync("ALTER TABLE admin_audit_events DROP COLUMN audit_test_block;");
        }

        // The renewal (closing the old row and inserting the new one) and the end were both rolled back.
        var row = Assert.Single(await v.RowsAsync(admin));
        Assert.Equal((open.ViewSessionId, (DateTime?)null, (string?)null), (row.Id, row.EndedAt, row.EndReason));
        Assert.Single(await v.AuditsAsync(tenant));
        Assert.Single(v.StoreLog.Entries, entry => entry.Level == LogLevel.Information);
    }

    [AdminViewDatabaseFact]
    public async Task MissingAuditTableLetsTheSessionWriteSucceedWithAWarning()
    {
        await using var v = new ViewScope();
        var clock = Clock();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("审计表缺失");
        var store = v.Store(clock);
        var hidden = $"admin_audit_events_hidden_{Guid.NewGuid():N}"[..48];
        await v.S.Sql.ExecAsync($"RENAME TABLE admin_audit_events TO {hidden};");
        AdminViewSessionView view;
        AdminViewSessionEndResult ended;
        try
        {
            view = await store.StartAsync(new(tenant, null, "未迁移审计"), v.S.Actor(admin));
            ended = await store.EndAsync(view.ViewSessionId, v.S.Actor(admin));
        }
        finally
        {
            await v.S.Sql.ExecAsync($"RENAME TABLE {hidden} TO admin_audit_events;");
        }

        Assert.True(ended.Changed);
        var row = Assert.Single(await v.RowsAsync(admin));
        Assert.Equal((view.ViewSessionId, "ended"), (row.Id, row.EndReason));
        var warnings = v.S.AuditLog.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, warning => Assert.Contains("072", warning.Text, StringComparison.Ordinal));
        Assert.Contains(warnings, warning => warning.Text.Contains(AdminAuditActions.ImpersonationViewStart, StringComparison.Ordinal)
            && warning.Text.Contains(view.ViewSessionId.ToString(), StringComparison.Ordinal));
        Assert.Contains(warnings, warning => warning.Text.Contains(AdminAuditActions.ImpersonationViewEnd, StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, warning => warning.Text.Contains("未迁移审计", StringComparison.Ordinal));
        Assert.Empty(await v.AuditsAsync(tenant));
    }

    [AdminViewDatabaseFact]
    public async Task MissingViewSessionTableAnswers503FromAllThreeMethods()
    {
        await using var v = new ViewScope();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("视图会话表缺失");
        var store = v.Store(Clock());
        var hidden = $"admin_view_sessions_hidden_{Guid.NewGuid():N}"[..48];
        await v.S.Sql.ExecAsync($"RENAME TABLE admin_view_sessions TO {hidden};");
        try
        {
            await AssertCodeAsync("ADMIN_VIEW_SCHEMA_NOT_MIGRATED", 503, () => store.StartAsync(new(tenant, null, "未迁移"), v.S.Actor(admin)));
            await AssertCodeAsync("ADMIN_VIEW_SCHEMA_NOT_MIGRATED", 503, () => store.EndAsync(Guid.NewGuid(), v.S.Actor(admin)));
            await AssertCodeAsync("ADMIN_VIEW_SCHEMA_NOT_MIGRATED", 503, () => store.FindGrantAsync(admin, tenant));
        }
        finally
        {
            await v.S.Sql.ExecAsync($"RENAME TABLE {hidden} TO admin_view_sessions;");
        }
        Assert.Empty(await v.AuditsAsync(tenant));
    }

    [AdminViewDatabaseFact]
    public async Task ConcurrentStartsBySameAdministratorLeaveExactlyOneOpenRow()
    {
        await using var v = new ViewScope();
        var admin = await v.AdminAsync();
        var tenant = await v.S.TenantAsync("并发");
        var store = v.Store(TimeProvider.System);
        var successes = 0;

        for (var round = 0; round < 25; round++)
        {
            var results = await AdminUsersSql.RaceAsync(Enumerable.Range(0, 4)
                .Select(index => (Func<Task<object>>)(async () => await store.StartAsync(new(tenant, null, $"并发 {round}-{index}"), v.S.Actor(admin))))
                .ToArray());
            Assert.All(results, result => Assert.IsType<AdminViewSessionView>(result));
            successes += results.Length;
            Assert.Equal(1, await v.OpenCountAsync(admin, tenant));
        }

        var rows = await v.RowsAsync(admin);
        Assert.Equal(successes, rows.Count);
        Assert.Single(rows, row => row.EndedAt is null);
        Assert.All(rows.Where(row => row.EndedAt is not null), row => Assert.Equal("renewed", row.EndReason));
        var audits = await v.AuditsAsync(tenant);
        Assert.Equal(successes, audits.Count);
        Assert.Equal(rows.Select(row => row.Id.ToString("D")).Order(), audits.Select(audit => audit.TargetId).Order());
        // Every start but the first replaced a live session.
        Assert.Equal(successes - 1, audits.Count(audit => audit.After!.Value.TryGetProperty("renewedFrom", out _)));
    }

    [AdminViewDatabaseFact]
    public async Task MigrationReplaysWithoutChangeAndRollbackThenReapplyRebuildsTheTable()
    {
        var sql = ViewScope.NewSql();
        var root = Root();
        var migration = await File.ReadAllTextAsync(Path.Combine(root, "db", "migrations", "077_admin_view_sessions.sql"));
        var rollback = await File.ReadAllTextAsync(Path.Combine(root, "db", "migrations", "rollback", "077_admin_view_sessions_rollback.sql"));
        Assert.DoesNotContain("DELIMITER", migration, StringComparison.Ordinal);
        var original = await CreateTableAsync(sql);
        Assert.NotNull(original);
        Assert.Equal(0, await sql.ScalarAsync("SELECT COUNT(*) FROM admin_view_sessions;"));
        try
        {
            await sql.ExecAsync(migration);
            Assert.Equal(original, await CreateTableAsync(sql));

            await sql.ExecAsync(rollback);
            Assert.Null(await CreateTableAsync(sql));
            await sql.ExecAsync(rollback); // replayable: no table, nothing to do
        }
        finally
        {
            await sql.ExecAsync(migration);
        }
        Assert.Equal(original, await CreateTableAsync(sql));
    }

    private static async Task<string?> CreateTableAsync(AdminTenantsSql sql)
    {
        if (await sql.ScalarAsync("""
                SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_view_sessions';
                """) == 0)
            return null;
        await using var connection = await sql.OpenAsync();
        await using var command = new MySqlCommand("SHOW CREATE TABLE admin_view_sessions;", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetString(1);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return directory.FullName;
    }

    private static AuthLoginThrottleTests.ManualTimeProvider Clock() => new(Start);

    private static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    /// <summary>
    /// 一个用例的作用域：在 <see cref="AdminTenantsScope"/>（连 jogeoai_admin_view_test）之上记录本用例的管理员，结束时先删他们的视图会话
    /// （包括对系统租户的会话，它们不随租户删除），再交给 <see cref="AdminTenantsScope"/> 删租户、用户与以他们为操作人的审计。
    /// </summary>
    private sealed class ViewScope : IAsyncDisposable
    {
        private readonly List<Guid> admins = [];

        internal AdminTenantsScope S { get; } = new(NewSql());

        internal AdminUsersSql.CapturingLogger<AdminViewSessionStore> StoreLog { get; } = new();

        internal static AdminTenantsSql NewSql() => new(AdminViewDatabaseFactAttribute.Variable, AdminViewDatabaseFactAttribute.TestDatabase);

        internal AdminViewSessionStore Store(TimeProvider clock) => new(S.Sql.Database, new AdminAuditWriter(S.AuditLog), clock, StoreLog);

        /// <summary>新建一个系统管理员（不属于任何租户）。</summary>
        internal async Task<Guid> AdminAsync()
        {
            var user = await S.UserAsync();
            await S.Sql.ExecAsync("UPDATE auth_users SET is_system_admin = TRUE WHERE id = UUID_TO_BIN(@user);", ("@user", user.Id.ToString()));
            admins.Add(user.Id);
            return user.Id;
        }

        internal async Task<List<SessionRow>> RowsAsync(Guid admin)
        {
            await using var connection = await S.Sql.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT BIN_TO_UUID(id), BIN_TO_UUID(tenant_id), BIN_TO_UUID(site_id), reason, created_at, expires_at, ended_at, end_reason
                FROM admin_view_sessions WHERE admin_user_id = UUID_TO_BIN(@admin) ORDER BY created_at, id;
                """, connection);
            command.Parameters.AddWithValue("@admin", admin.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<SessionRow>();
            while (await reader.ReadAsync())
                rows.Add(new SessionRow(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), reader.GetString(3), Utc(reader.GetDateTime(4)),
                    Utc(reader.GetDateTime(5)), reader.IsDBNull(6) ? null : Utc(reader.GetDateTime(6)), reader.IsDBNull(7) ? null : reader.GetString(7)));
            return rows;
        }

        internal Task<long> OpenCountAsync(Guid admin, Guid tenant)
            => S.Sql.ScalarAsync("""
                SELECT COUNT(*) FROM admin_view_sessions
                WHERE admin_user_id = UUID_TO_BIN(@admin) AND tenant_id = UUID_TO_BIN(@tenant) AND ended_at IS NULL;
                """, ("@admin", admin.ToString()), ("@tenant", tenant.ToString()));

        /// <summary>关联该租户的 impersonation 审计记录，按写入顺序。</summary>
        internal async Task<List<AdminTenantsScope.AuditRow>> AuditsAsync(Guid tenant)
        {
            await using var connection = await S.Sql.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT action, BIN_TO_UUID(actor_user_id), target_type, target_id, BIN_TO_UUID(tenant_id), reason, client_ip, user_agent,
                    CAST(before_json AS CHAR), CAST(after_json AS CHAR)
                FROM admin_audit_events WHERE target_type = 'impersonation' AND tenant_id = UUID_TO_BIN(@tenant) ORDER BY seq;
                """, connection);
            command.Parameters.AddWithValue("@tenant", tenant.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<AdminTenantsScope.AuditRow>();
            while (await reader.ReadAsync())
                rows.Add(new AdminTenantsScope.AuditRow(reader.GetString(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    Json(reader, 8), Json(reader, 9), string.Empty));
            return rows;

            static JsonElement? Json(MySqlDataReader reader, int ordinal)
                => reader.IsDBNull(ordinal) ? null : JsonDocument.Parse(reader.GetString(ordinal)).RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var admin in admins)
                await S.Sql.ExecAsync("DELETE FROM admin_view_sessions WHERE admin_user_id = UUID_TO_BIN(@admin);", ("@admin", admin.ToString()));
            await S.DisposeAsync();
        }

        private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    internal sealed record SessionRow(Guid Id, Guid TenantId, Guid? SiteId, string Reason, DateTime CreatedAt, DateTime ExpiresAt, DateTime? EndedAt,
        string? EndReason);
}

/// <summary>只读视角的隔离库测试共用一个集合，顺序执行（用例会临时改名或改结构审计表与视图会话表）。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdminViewSqlCollection
{
    public const string Name = "Admin view isolated SQL";
}

/// <summary>
/// 需要隔离测试库 jogeoai_admin_view_test（已按文件名顺序执行 001–077；枚举系统租户的用例要求 059 / 071 / 076 的租户行都在）；
/// 缺少连接串即跳过；库名不对时用例失败。不能使用业务库。
/// </summary>
public sealed class AdminViewDatabaseFactAttribute : FactAttribute
{
    public const string Variable = "JOGEOAI_ADMIN_VIEW_TEST_CONNECTION";

    public const string TestDatabase = "jogeoai_admin_view_test";

    public AdminViewDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = "需要隔离测试库 jogeoai_admin_view_test（已执行 001–077）；不能使用业务库。";
    }
}
