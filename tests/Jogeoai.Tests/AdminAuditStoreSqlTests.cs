using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 后台审计日志（072）在隔离库 <c>jogeoai_admin_audit_test</c>（已执行 001–072）上的端到端写入与查询：7 个写操作各恰好一条、
/// 卡密不入审计、重放与无变化不写、业务失败不写、审计失败时业务回滚、未迁移时放行并告警、筛选 / 校验与翻页稳定。
/// 需要 <c>JOGEOAI_ADMIN_AUDIT_TEST_CONNECTION</c>；未配置时跳过，绝不连接业务库。本类独占该库（模型开关、渠道开关、套餐目录是全局表；
/// 部分用例临时改表结构），用例结束时把全局状态与表结构恢复原样。xUnit 同一类内的用例顺序执行。
/// </summary>
public sealed class AdminAuditStoreSqlTests
{
    private const string TestDatabase = "jogeoai_admin_audit_test";
    private const string UserAgent = "AdminAuditSqlTest/1.0 (测试)";
    private const string ClientIp = "203.0.113.9";

    private static string ConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("JOGEOAI_ADMIN_AUDIT_TEST_CONNECTION")!;
            Assert.Equal(TestDatabase, new MySqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    [AdminAuditDatabaseFact]
    public async Task EverySuccessfulAdminWriteAppendsExactlyOneWhitelistedRowAndNoChangeWritesNothing()
    {
        var f = await Fixture.CreateAsync();
        var actor = f.Actor;

        // plan_code.batch_create: after holds batch metadata only; no plaintext, hash or last-4 anywhere in the row (AC3).
        var before = await f.CountAsync();
        var batch = await f.Subscriptions.CreateCodeBatchAsync(new("basic", 3, 4, null, "审计批次", "  发给渠道 "), actor);
        Assert.Equal(before + 1, await f.CountAsync());
        var batchRow = await f.SingleAsync(AdminAuditActions.PlanCodeBatchCreate, batch.Batch.BatchId.ToString());
        f.AssertCommon(batchRow, AdminAuditTargetTypes.PlanCode, null, "发给渠道");
        Assert.Null(batchRow.Before);
        Assert.Equal(["batchId", "expiresAt", "months", "note", "planCode", "quantity"], Keys(batchRow.After));
        Assert.Equal(("basic", 3, 4, "审计批次"), (batchRow.After!.Value.GetProperty("planCode").GetString(),
            batchRow.After.Value.GetProperty("months").GetInt32(), batchRow.After.Value.GetProperty("quantity").GetInt32(),
            batchRow.After.Value.GetProperty("note").GetString()));
        var secrets = await f.CodeSecretsAsync(batch.Batch.BatchId);
        Assert.Equal(4, secrets.Count);
        var rowText = await f.RawRowTextAsync(batchRow.Id);
        foreach (var plaintext in batch.Codes)
        {
            Assert.DoesNotContain(plaintext, rowText, StringComparison.Ordinal);
            Assert.DoesNotContain(plaintext.Replace("-", ""), rowText, StringComparison.Ordinal);
            Assert.DoesNotContain(PlanCodeFormat.Hint(plaintext), rowText, StringComparison.Ordinal);
        }
        foreach (var (hash, hint) in secrets)
        {
            Assert.DoesNotContain(hash, rowText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(hint, rowText, StringComparison.Ordinal);
        }

        // plan_code.revoke with a real actor (AC6); revoking an already revoked code writes nothing (AC4).
        var page = await f.Subscriptions.ListCodesAsync(batch.Batch.BatchId, null, null, null, 10);
        var code = page.Items[0];
        before = await f.CountAsync();
        await f.Subscriptions.RevokeCodeAsync(code.CodeId, actor, null);
        await f.Subscriptions.RevokeCodeAsync(code.CodeId, actor, "再次作废");
        Assert.Equal(before + 1, await f.CountAsync());
        var revokeRow = await f.SingleAsync(AdminAuditActions.PlanCodeRevoke, code.CodeId.ToString());
        f.AssertCommon(revokeRow, AdminAuditTargetTypes.PlanCode, null, null);
        Assert.Equal(("unused", "basic", batch.Batch.BatchId.ToString()), (revokeRow.Before!.Value.GetProperty("status").GetString(),
            revokeRow.Before.Value.GetProperty("planCode").GetString(), revokeRow.Before.Value.GetProperty("batchId").GetString()));
        Assert.Equal(["status"], Keys(revokeRow.After));
        Assert.Equal("revoked", revokeRow.After!.Value.GetProperty("status").GetString());
        Assert.DoesNotContain(code.CodeHint, await f.RawRowTextAsync(revokeRow.Id), StringComparison.Ordinal);

        // subscription.assign: tenant-scoped, required reason, plan/time summary only.
        before = await f.CountAsync();
        await f.Subscriptions.AssignAsync(f.Tenant, actor, new("basic", 1, null, "  客户签约 "));
        Assert.Equal(before + 1, await f.CountAsync());
        var assignRow = await f.SingleAsync(AdminAuditActions.SubscriptionAssign, f.Tenant.ToString());
        f.AssertCommon(assignRow, AdminAuditTargetTypes.Subscription, f.Tenant, "客户签约");
        Assert.Equal(("free_trial", "basic"), (assignRow.Before!.Value.GetProperty("planCode").GetString(),
            assignRow.After!.Value.GetProperty("planCode").GetString()));
        Assert.Equal(["effectivePlanCode", "expiresAt", "periodEndsAt", "periodIndex", "periodStartedAt", "planCode", "source", "startedAt"],
            Keys(assignRow.After));

        // plan.update: only changed fields; an update with no field change writes nothing (AC4); actor recorded (AC6).
        var original = (await f.Subscriptions.ListPlansAsync(null)).Single(plan => plan.Code == "starter");
        try
        {
            before = await f.CountAsync();
            await f.Subscriptions.UpdatePlanAsync("starter", new(Tagline: original.Tagline + "（审计）", Recommended: original.Recommended,
                Reason: "调整文案"), actor);
            await f.Subscriptions.UpdatePlanAsync("starter", new(Tagline: original.Tagline + "（审计）", Reason: "重复提交"), actor);
            Assert.Equal(before + 1, await f.CountAsync());
            var planRow = await f.SingleAsync(AdminAuditActions.PlanUpdate, "starter");
            f.AssertCommon(planRow, AdminAuditTargetTypes.Plan, null, "调整文案");
            Assert.Equal(["tagline"], Keys(planRow.Before));
            Assert.Equal(["tagline"], Keys(planRow.After));
            Assert.Equal((original.Tagline, original.Tagline + "（审计）"), (planRow.Before!.Value.GetProperty("tagline").GetString(),
                planRow.After!.Value.GetProperty("tagline").GetString()));
        }
        finally
        {
            await f.Subscriptions.UpdatePlanAsync("starter", new(Tagline: original.Tagline), actor);
        }

        // credit.grant: new entry audited; replay by external reference writes nothing (AC4).
        var reference = $"audit-grant-{Guid.NewGuid():N}";
        var available = await f.AvailableCreditsAsync();
        before = await f.CountAsync();
        var entry = await f.Credits.GrantAsync(f.Tenant, 100m, reference, actor, "  补偿 ");
        var replay = await f.Credits.GrantAsync(f.Tenant, 100m, reference, actor, "补偿");
        Assert.Equal(entry.EntryId, replay.EntryId);
        Assert.Equal(before + 1, await f.CountAsync());
        var grantRow = await f.SingleAsync(AdminAuditActions.CreditGrant, entry.EntryId.ToString());
        f.AssertCommon(grantRow, AdminAuditTargetTypes.Credit, f.Tenant, "补偿");
        Assert.Equal(available, grantRow.Before!.Value.GetProperty("availableCredits").GetDecimal());
        Assert.Equal((entry.EntryId.ToString(), 100m, available + 100m, reference), (grantRow.After!.Value.GetProperty("ledgerEntryId").GetString(),
            grantRow.After.Value.GetProperty("amount").GetDecimal(), grantRow.After.Value.GetProperty("balanceAfter").GetDecimal(),
            grantRow.After.Value.GetProperty("externalReference").GetString()));
        Assert.Equal("100", grantRow.After.Value.GetProperty("amount").GetRawText());

        // Both feature flags: a real change is audited, re-sending the current value is not (AC4).
        try
        {
            before = await f.CountAsync();
            await f.Models.SetAsync("kimi", true, null, actor, null); // missing row = already enabled
            await f.Models.SetAsync("kimi", false, null, actor, "临时下线");
            await f.Models.SetAsync("kimi", false, null, actor, "重复");
            Assert.Equal(before + 1, await f.CountAsync());
            var modelRow = await f.SingleAsync(AdminAuditActions.ModelVisibilitySet, "kimi");
            f.AssertCommon(modelRow, AdminAuditTargetTypes.FeatureFlag, null, "临时下线");
            Assert.Equal((true, false), (modelRow.Before!.Value.GetProperty("enabled").GetBoolean(), modelRow.After!.Value.GetProperty("enabled").GetBoolean()));

            before = await f.CountAsync();
            await f.Channels.SetAsync("app", false, null, actor, "App 维护");
            await f.Channels.SetAsync("app", false, null, actor, null);
            Assert.Equal(before + 1, await f.CountAsync());
            var channelRow = await f.SingleAsync(AdminAuditActions.CollectionChannelSet, "app");
            f.AssertCommon(channelRow, AdminAuditTargetTypes.FeatureFlag, null, "App 维护");
            Assert.Equal(["enabled"], Keys(channelRow.Before));
        }
        finally
        {
            await f.Models.SetAsync("kimi", true, null, actor, null);
            await f.Channels.SetAsync("app", true, null, actor, null);
        }
    }

    [AdminAuditDatabaseFact]
    public async Task BusinessValidationFailuresWriteNoAuditRow()
    {
        var f = await Fixture.CreateAsync();
        var before = await f.CountAsync();
        var tooLong = new string('因', 501);
        await AssertCode(404, () => f.Subscriptions.RevokeCodeAsync(Guid.NewGuid(), f.Actor, null));
        await AssertCode(400, () => f.Subscriptions.RevokeCodeAsync(Guid.NewGuid(), f.Actor, tooLong));
        await AssertCode(404, () => f.Subscriptions.AssignAsync(f.Tenant, f.Actor, new("no_such_plan", 1, null, "x")));
        await AssertCode(400, () => f.Subscriptions.AssignAsync(f.Tenant, f.Actor, new("basic", 1, null, " ")));
        await AssertCode(400, () => f.Subscriptions.UpdatePlanAsync("free_trial", new(Enabled: false), f.Actor));
        await AssertCode(400, () => f.Subscriptions.UpdatePlanAsync("starter", new(Tagline: "x", Reason: tooLong), f.Actor));
        await AssertCode(400, () => f.Subscriptions.CreateCodeBatchAsync(new("basic", 3, 1, null, null, tooLong), f.Actor));
        await AssertCode(400, () => f.Subscriptions.CreateCodeBatchAsync(new("free_trial", 3, 1), f.Actor));
        var reference = $"audit-conflict-{Guid.NewGuid():N}";
        await f.Credits.GrantAsync(f.Tenant, 5m, reference, f.Actor, "首笔");
        var afterFirst = await f.CountAsync();
        await AssertCode(409, () => f.Credits.GrantAsync(f.Tenant, 6m, reference, f.Actor, "冲突"));
        await AssertCode(404, () => f.Models.SetAsync("wenxin", false, null, f.Actor, null));
        await AssertCode(400, () => f.Models.SetAsync("kimi", false, null, f.Actor, tooLong));
        await AssertCode(404, () => f.Channels.SetAsync("web", false, null, f.Actor, null));
        await AssertCode(409, () => f.Channels.SetAsync("app", false, DateTimeOffset.UnixEpoch, f.Actor, null));
        Assert.Equal(before + 1, afterFirst);
        Assert.Equal(afterFirst, await f.CountAsync());
        Assert.Equal(5m, await f.AvailableCreditsAsync());
    }

    [AdminAuditDatabaseFact]
    public async Task AuditInsertFailureRollsBackTheBusinessChange()
    {
        var f = await Fixture.CreateAsync();
        var reference = $"audit-rollback-{Guid.NewGuid():N}";
        var available = await f.AvailableCreditsAsync();
        // A NOT NULL column without default makes every audit INSERT fail (1364) without touching existing rows.
        await f.ExecAsync("ALTER TABLE admin_audit_events ADD COLUMN audit_test_block INT NOT NULL;");
        try
        {
            var grant = await Assert.ThrowsAsync<MySqlException>(() => f.Credits.GrantAsync(f.Tenant, 50m, reference, f.Actor, "应回滚"));
            Assert.NotEqual(1146, grant.Number);
            Assert.Equal(available, await f.AvailableCreditsAsync());
            Assert.Equal(0L, await f.ScalarAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND external_reference = @reference;",
                ("@tenant", f.Tenant.ToString()), ("@reference", reference)));

            await Assert.ThrowsAsync<MySqlException>(() => f.Models.SetAsync("kimi", false, null, f.Actor, null));
            Assert.Equal(0L, await f.ScalarAsync("SELECT COUNT(*) FROM model_visibility WHERE engine = 'kimi' AND enabled = FALSE;"));

            var batchesBefore = await f.ScalarAsync("SELECT COUNT(*) FROM plan_code_batches;");
            await Assert.ThrowsAsync<MySqlException>(() => f.Subscriptions.CreateCodeBatchAsync(new("basic", 1, 2), f.Actor));
            Assert.Equal(batchesBefore, await f.ScalarAsync("SELECT COUNT(*) FROM plan_code_batches;"));

            await Assert.ThrowsAsync<MySqlException>(() => f.Subscriptions.AssignAsync(f.Tenant, f.Actor, new("basic", 1, null, "应回滚")));
            Assert.Equal("free_trial", (await f.Subscriptions.GetAsync(f.Tenant)).Plan.Code);
        }
        finally
        {
            await f.ExecAsync("ALTER TABLE admin_audit_events DROP COLUMN audit_test_block;");
        }
    }

    [AdminAuditDatabaseFact]
    public async Task MissingTableLetsWritesSucceedWithAWarningAndTheQueryReturns503()
    {
        var f = await Fixture.CreateAsync();
        var hidden = $"admin_audit_events_hidden_{Guid.NewGuid():N}"[..48];
        await f.ExecAsync($"RENAME TABLE admin_audit_events TO {hidden};");
        try
        {
            var reference = $"audit-missing-{Guid.NewGuid():N}";
            var entry = await f.Credits.GrantAsync(f.Tenant, 7m, reference, f.Actor, "未迁移");
            Assert.Equal(7m, entry.Amount);
            await f.Models.SetAsync("kimi", false, null, f.Actor, null);
            await f.Models.SetAsync("kimi", true, null, f.Actor, null);
            var batch = await f.Subscriptions.CreateCodeBatchAsync(new("basic", 1, 1), f.Actor);
            Assert.Single(batch.Codes);
            Assert.Equal(4, f.Log.Warnings.Count);
            Assert.All(f.Log.Warnings, warning => Assert.Contains("072", warning, StringComparison.Ordinal));
            Assert.Contains(f.Log.Warnings, warning => warning.Contains(AdminAuditActions.CreditGrant, StringComparison.Ordinal)
                && warning.Contains(entry.EntryId.ToString(), StringComparison.Ordinal));
            Assert.DoesNotContain(f.Log.Warnings, warning => warning.Contains(batch.Codes[0], StringComparison.Ordinal));

            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Audit.ListAsync(new AdminAuditLogQuery()));
            Assert.Equal((AdminAuditStore.SchemaNotMigratedCode, 503), (error.Code, error.StatusCode));
        }
        finally
        {
            await f.ExecAsync($"RENAME TABLE {hidden} TO admin_audit_events;");
        }
    }

    [AdminAuditDatabaseFact]
    public async Task FiltersWorkAloneAndCombinedAndUnknownValuesMatchNothing()
    {
        var f = await Fixture.CreateAsync();
        var otherActor = new AdminActor(Guid.NewGuid(), null, null);
        var otherTenant = Guid.NewGuid();
        var run = Guid.NewGuid().ToString("N")[..8]; // rows of earlier runs stay in the isolated database
        var (t1, u1, u2) = ($"t-1-{run}", $"u-1-{run}", $"u-2-{run}");
        await f.AppendAsync(f.Actor, "test.alpha", AdminAuditTargetTypes.Tenant, t1, f.Tenant);
        await f.AppendAsync(f.Actor, "test.beta", AdminAuditTargetTypes.User, u1, null);
        await f.AppendAsync(otherActor, "test.alpha", AdminAuditTargetTypes.Tenant, t1, otherTenant);
        await f.AppendAsync(otherActor, "test.beta", AdminAuditTargetTypes.User, u2, f.Tenant);

        async Task<int> Count(AdminAuditLogQuery query) => (await f.Audit.ListAsync(query with { Limit = 100 })).Items.Count;
        Assert.Equal(2, await Count(new(ActorUserId: f.Actor.UserId)));
        Assert.Equal(2, await Count(new(ActorUserId: otherActor.UserId)));
        Assert.Equal(1, await Count(new(ActorUserId: otherActor.UserId, Action: "test.alpha")));
        Assert.Equal(2, await Count(new(TenantId: f.Tenant)));
        Assert.Equal(1, await Count(new(TenantId: f.Tenant, ActorUserId: f.Actor.UserId)));
        Assert.Equal(1, await Count(new(TenantId: otherTenant)));
        Assert.Equal(1, await Count(new(ActorUserId: f.Actor.UserId, TargetType: AdminAuditTargetTypes.User)));
        Assert.Equal(1, await Count(new(TargetType: AdminAuditTargetTypes.User, TargetId: u2)));
        Assert.Equal(2, await Count(new(TargetType: AdminAuditTargetTypes.Tenant, TargetId: t1, Action: "test.alpha")));
        Assert.Equal(0, await Count(new(ActorUserId: f.Actor.UserId, Action: "test.unknown")));
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(2, await Count(new(ActorUserId: f.Actor.UserId, From: now.AddMinutes(-5), To: now.AddMinutes(5))));
        Assert.Equal(0, await Count(new(ActorUserId: f.Actor.UserId, From: now.AddHours(1))));
        Assert.Equal(0, await Count(new(ActorUserId: f.Actor.UserId, To: now.AddHours(-1))));

        // Joined display fields: the fixture admin and tenant exist; the other actor / tenant do not and show as null.
        var mine = (await f.Audit.ListAsync(new(ActorUserId: f.Actor.UserId, Action: "test.alpha"))).Items.Single();
        Assert.Equal((f.Actor.UserId, "审计管理员", f.Email, f.Tenant, "审计租户"),
            (mine.Actor.UserId, mine.Actor.DisplayName, mine.Actor.Email, mine.TenantId, mine.TenantName));
        Assert.Equal((ClientIp, UserAgent), (mine.ClientIp, mine.UserAgent));
        var theirs = (await f.Audit.ListAsync(new(ActorUserId: otherActor.UserId, Action: "test.alpha"))).Items.Single();
        Assert.Equal(((string?)null, (string?)null, (string?)null), (theirs.Actor.Email, theirs.TenantName, theirs.ClientIp));

        var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Audit.ListAsync(new(Cursor: "%%%")));
        Assert.Equal("INVALID_CURSOR", invalid.Code);
    }

    [AdminAuditDatabaseFact]
    public async Task PagingIsStableWhileNewRowsArriveBetweenPages()
    {
        var f = await Fixture.CreateAsync();
        var actor = new AdminActor(Guid.NewGuid(), null, null);
        for (var i = 1; i <= 5; i++) await f.AppendAsync(actor, "test.page", AdminAuditTargetTypes.Tenant, $"p-{i}", null);
        var query = new AdminAuditLogQuery(ActorUserId: actor.UserId, Limit: 2);

        var first = await f.Audit.ListAsync(query);
        Assert.Equal(["p-5", "p-4"], first.Items.Select(item => item.TargetId));
        Assert.NotNull(first.NextCursor);
        // Two new rows land between pages: they must not appear on later pages.
        await f.AppendAsync(actor, "test.page", AdminAuditTargetTypes.Tenant, "late-1", null);
        await f.AppendAsync(actor, "test.page", AdminAuditTargetTypes.Tenant, "late-2", null);
        var second = await f.Audit.ListAsync(query with { Cursor = first.NextCursor });
        Assert.Equal(["p-3", "p-2"], second.Items.Select(item => item.TargetId));
        var third = await f.Audit.ListAsync(query with { Cursor = second.NextCursor });
        Assert.Equal(["p-1"], third.Items.Select(item => item.TargetId));
        Assert.Null(third.NextCursor);

        var fresh = await f.Audit.ListAsync(query with { Limit = 100 });
        Assert.Equal(["late-2", "late-1", "p-5", "p-4", "p-3", "p-2", "p-1"], fresh.Items.Select(item => item.TargetId));
        Assert.Null(fresh.NextCursor);
    }

    private static string[] Keys(JsonElement? element)
        => element is { ValueKind: JsonValueKind.Object } value ? value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray() : [];

    private static async Task AssertCode(int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal(status, error.StatusCode);
    }

    private sealed class Fixture
    {
        private Fixture(string connection)
        {
            ConnectionString = connection;
            var database = new MySqlDatabase(connection);
            Writer = new AdminAuditWriter(Log);
            Subscriptions = new SubscriptionStore(database, Options.Create(new SubscriptionOptions()), Writer);
            Credits = new CreditStore(database, Writer);
            Models = new ModelVisibilityStore(database, Writer);
            Channels = new CollectionChannelStore(database, Writer);
            Audit = new AdminAuditStore(database);
            Actor = new AdminActor(AdminUser, ClientIp, UserAgent);
        }

        public string ConnectionString { get; }
        public Guid Tenant { get; } = Guid.NewGuid();
        public Guid AdminUser { get; } = Guid.NewGuid();
        public string Email => $"audit-{AdminUser:N}@example.test";
        public AdminActor Actor { get; }
        public ListLogger Log { get; } = new();
        public AdminAuditWriter Writer { get; }
        public SubscriptionStore Subscriptions { get; }
        public CreditStore Credits { get; }
        public ModelVisibilityStore Models { get; }
        public CollectionChannelStore Channels { get; }
        public AdminAuditStore Audit { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture(AdminAuditStoreSqlTests.ConnectionString);
            await fixture.ExecAsync("""
                INSERT INTO tenants (id, name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), '审计租户', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO auth_users (id, email, password_hash, display_name, status, is_system_admin, created_at, updated_at)
                VALUES (UUID_TO_BIN(@user), @email, 'not-a-login', '审计管理员', 'active', TRUE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO tenant_subscriptions (id, tenant_id, plan_code, source, started_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), 'free_trial', 'registration', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO credit_accounts (tenant_id, updated_at) VALUES (UUID_TO_BIN(@tenant), UTC_TIMESTAMP(6));
                """, ("@tenant", fixture.Tenant.ToString()), ("@user", fixture.AdminUser.ToString()), ("@email", fixture.Email));
            return fixture;
        }

        public Task<long> CountAsync() => ScalarAsync("SELECT COUNT(*) FROM admin_audit_events;");

        public async Task<decimal> AvailableCreditsAsync()
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", connection);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            return Convert.ToDecimal(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public async Task<AdminAuditLogView> SingleAsync(string action, string targetId)
        {
            var page = await Audit.ListAsync(new AdminAuditLogQuery(ActorUserId: AdminUser, Action: action, Limit: 100));
            return Assert.Single(page.Items, item => item.TargetId == targetId);
        }

        public void AssertCommon(AdminAuditLogView row, string targetType, Guid? tenant, string? reason)
        {
            Assert.Equal((targetType, tenant, reason, AdminUser, ClientIp, UserAgent),
                (row.TargetType, row.TenantId, row.Reason, row.Actor.UserId, row.ClientIp, row.UserAgent));
            Assert.True(row.OccurredAt > DateTimeOffset.UtcNow.AddMinutes(-5) && row.OccurredAt < DateTimeOffset.UtcNow.AddMinutes(1));
        }

        /// <summary>The whole stored row as text (every column, JSON included) for secret-absence assertions.</summary>
        public async Task<string> RawRowTextAsync(Guid id)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT CONCAT_WS('|', BIN_TO_UUID(id), created_at, BIN_TO_UUID(actor_user_id), action, target_type, target_id,
                    COALESCE(BIN_TO_UUID(tenant_id), ''), COALESCE(reason, ''), COALESCE(client_ip, ''), COALESCE(user_agent, ''),
                    COALESCE(CAST(before_json AS CHAR), ''), COALESCE(CAST(after_json AS CHAR), ''))
                FROM admin_audit_events WHERE id = UUID_TO_BIN(@id);
                """, connection);
            command.Parameters.AddWithValue("@id", id.ToString());
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }

        public async Task<List<(string Hash, string Hint)>> CodeSecretsAsync(Guid batchId)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("SELECT code_sha256, code_hint FROM plan_codes WHERE batch_id = UUID_TO_BIN(@batch);", connection);
            command.Parameters.AddWithValue("@batch", batchId.ToString());
            var result = new List<(string, string)>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add((reader.GetString(0), reader.GetString(1)));
            return result;
        }

        public async Task AppendAsync(AdminActor actor, string action, string targetType, string targetId, Guid? tenant)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Writer.AppendAsync(connection, transaction, new AdminAuditEntry(actor, action, targetType, targetId, tenant, null, null,
                new FeatureFlagAuditSummary(true)), default);
            await transaction.CommitAsync();
        }

        public async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] args)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public async Task ExecAsync(string sql, params (string Name, object? Value)[] args)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class ListLogger : ILogger<AdminAuditWriter>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) lock (Warnings) Warnings.Add(formatter(state, exception));
        }
    }
}

/// <summary>需要隔离测试库 jogeoai_admin_audit_test（已执行 001–072）；缺少连接串即跳过。</summary>
public sealed class AdminAuditDatabaseFactAttribute : FactAttribute
{
    public AdminAuditDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_ADMIN_AUDIT_TEST_CONNECTION")))
            Skip = "需要隔离测试库 jogeoai_admin_audit_test（已执行 001–072）；不能使用业务库。";
    }
}
