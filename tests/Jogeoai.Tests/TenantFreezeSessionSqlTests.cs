using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 租户冻结对会话、MCP 令牌与后台发放的影响（真实 Store + 隔离库）：
/// 冻结后原会话仍有效、成员关系带出 <c>frozen</c>、只属于冻结租户的用户可以登录；其他非 active 状态照旧被排除；
/// MCP 令牌在冻结期间被拒绝、恢复后可用；冻结期间后台仍能指定套餐和发放积分；
/// 会话拦截之外的 Store 兜底（建品牌、建 Run 返回 403 TENANT_FROZEN）与采集计划列表这条读路径在冻结时可用。
/// 本类用直接 SQL 改租户状态：冻结 / 恢复接口本身（审计、系统租户、无变化）由 AdminTenantWriteSqlTests 覆盖。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class TenantFreezeSessionSqlTests
{
    private const string Password = "Frozen-tenant-login-1";

    [AdminTenantsDatabaseFact]
    public async Task FrozenTenantKeepsTheSessionAndReportsItsStatus()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var user = await f.CreateUserAsync();
        await f.AddMemberAsync(tenant, user.Id, "owner");
        var token = await f.AddSessionAsync(user.Id);

        var before = await f.Identity.ValidateSessionAsync(token);
        Assert.NotNull(before);
        Assert.Equal(TenantStatuses.Active, Assert.Single(before.User.Memberships).TenantStatus);

        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        // 同一个会话下一次请求仍然有效，成员关系原样保留，只是带出租户已冻结。
        var frozen = await f.Identity.ValidateSessionAsync(token);
        Assert.NotNull(frozen);
        Assert.Equal(before.SessionId, frozen.SessionId);
        var membership = Assert.Single(frozen.User.Memberships);
        Assert.Equal((tenant, "owner", "active", TenantStatuses.Frozen),
            (membership.TenantId, membership.Role, membership.Status, membership.TenantStatus));

        await f.SetTenantStatusAsync(tenant, TenantStatuses.Active);

        var restored = await f.Identity.ValidateSessionAsync(token);
        Assert.NotNull(restored);
        Assert.Equal(TenantStatuses.Active, Assert.Single(restored.User.Memberships).TenantStatus);
    }

    [AdminTenantsDatabaseFact]
    public async Task UserOfAFrozenTenantOnlyCanLogIn()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var user = await f.CreateUserAsync(Password);
        await f.AddMemberAsync(tenant, user.Id, "member");
        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        var login = await f.Identity.LoginAsync(new LoginRequest(user.Email, Password), new SessionMetadata("203.0.113.31", "TenantFreezeSqlTest/1.0"));

        Assert.NotNull(login);
        var membership = Assert.Single(login.User.Memberships);
        Assert.Equal((tenant, TenantStatuses.Frozen), (membership.TenantId, membership.TenantStatus));
        // 新登录得到的会话同样可用。
        var session = await f.Identity.ValidateSessionAsync(login.SessionToken!);
        Assert.NotNull(session);
        Assert.Equal(TenantStatuses.Frozen, Assert.Single(session.User.Memberships).TenantStatus);
    }

    [AdminTenantsDatabaseFact]
    public async Task EachMembershipCarriesItsOwnTenantStatus()
    {
        var f = new AdminTenantsSql();
        var frozenTenant = await f.CreateTenantAsync();
        var activeTenant = await f.CreateTenantAsync();
        var user = await f.CreateUserAsync(Password);
        await f.AddMemberAsync(frozenTenant, user.Id, "admin");
        await f.AddMemberAsync(activeTenant, user.Id, "viewer");
        var token = await f.AddSessionAsync(user.Id);
        await f.SetTenantStatusAsync(frozenTenant, TenantStatuses.Frozen);

        var session = await f.Identity.ValidateSessionAsync(token);
        var login = await f.Identity.LoginAsync(new LoginRequest(user.Email, Password), new SessionMetadata());

        Assert.NotNull(session);
        Assert.NotNull(login);
        foreach (var memberships in new[] { session.User.Memberships, login.User.Memberships })
        {
            Assert.Equal(2, memberships.Count);
            Assert.Equal(("admin", TenantStatuses.Frozen), Status(memberships, frozenTenant));
            Assert.Equal(("viewer", TenantStatuses.Active), Status(memberships, activeTenant));
        }

        static (string Role, string TenantStatus) Status(IReadOnlyList<TenantMembershipView> memberships, Guid tenant)
        {
            var item = Assert.Single(memberships, membership => membership.TenantId == tenant);
            return (item.Role, item.TenantStatus);
        }
    }

    /// <summary>读取端只多认了 frozen 一个取值：其他非 active 状态、已删除的租户仍然不算成员关系，会话与登录照旧无效。</summary>
    [AdminTenantsDatabaseFact]
    public async Task OtherInactiveTenantStatesStillInvalidateTheSession()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var user = await f.CreateUserAsync(Password);
        await f.AddMemberAsync(tenant, user.Id, "owner");
        var token = await f.AddSessionAsync(user.Id);

        await f.SetTenantStatusAsync(tenant, "disabled");
        Assert.Null(await f.Identity.ValidateSessionAsync(token));
        Assert.Null(await f.Identity.LoginAsync(new LoginRequest(user.Email, Password), new SessionMetadata()));

        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);
        await f.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
        Assert.Null(await f.Identity.ValidateSessionAsync(token));
        Assert.Null(await f.Identity.LoginAsync(new LoginRequest(user.Email, Password), new SessionMetadata()));
    }

    [AdminTenantsDatabaseFact]
    public async Task McpTokenIsRejectedWhileFrozenAndWorksAgainAfterRestore()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var user = await f.CreateUserAsync();
        await f.AddMemberAsync(tenant, user.Id, "owner");
        var hash = McpTokenCodec.Hash(await f.AddMcpTokenAsync(user.Id, tenant));

        var before = await f.Mcp.FindActiveByHashAsync(hash);
        Assert.NotNull(before);
        Assert.Equal(tenant, before.TenantId);

        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);
        Assert.Null(await f.Mcp.FindActiveByHashAsync(hash));

        // 冻结不吊销令牌：恢复后原令牌直接可用。
        await f.SetTenantStatusAsync(tenant, TenantStatuses.Active);
        var restored = await f.Mcp.FindActiveByHashAsync(hash);
        Assert.NotNull(restored);
        Assert.Equal(before.TokenId, restored.TokenId);
    }

    [AdminTenantsDatabaseFact]
    public async Task SubscriptionAssignAndCreditGrantSucceedWhileFrozen()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var admin = await f.CreateUserAsync();
        var actor = new AdminActor(admin.Id, "203.0.113.32", "TenantFreezeSqlTest/1.0");
        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        var subscription = await f.Subscriptions.AssignAsync(tenant, actor, new AssignSubscriptionRequest("basic", 1, null, "冻结期间指定套餐"));

        Assert.Equal("basic", subscription.Plan.Code);
        Assert.Equal("basic", (await f.Subscriptions.GetAsync(tenant)).Plan.Code);

        var available = await f.AvailableCreditsAsync(tenant);
        var entry = await f.Credits.GrantAsync(tenant, 100m, $"tenant-freeze-{Guid.NewGuid():N}", actor, "冻结期间发放积分");

        Assert.Equal(100m, entry.Amount);
        Assert.Equal(available + 100m, await f.AvailableCreditsAsync(tenant));
        // 发放不会顺带解除冻结。
        Assert.Equal(TenantStatuses.Frozen, await f.TenantStatusAsync(tenant));
    }

    /// <summary>
    /// 会话拦截之外的 Store 兜底与一处读路径（Development 兼容桥、通过拦截之后才被冻结的请求会走到这里）：
    /// 冻结的租户建品牌、建 Run 都是 403 TENANT_FROZEN，不留下任何行、不预占积分；采集计划列表是读路径，冻结时照常可用。
    /// 其他非 active 状态保持原行为，三处都是 404。
    /// 建 Run 的命令本身是有效的（提问存在、余额足够）：末尾的对照在恢复后用同一条命令建出 Run 和一条监控预占，
    /// 所以冻结时「没有预占」不是因为命令本来就建不出来。监控 Run 的预占在 monitoring_credit_reservations（019）；
    /// credit_reservations（014）是文章生成任务的预占，与监控无关。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public async Task StoreGuardsRejectBrandAndRunCreationWhileFrozenAndThePlanListStaysReadable()
    {
        var f = new AdminTenantsSql();
        var tenant = await f.CreateTenantAsync();
        var management = new ManagementStore(f.Database);
        var schedules = new CollectionScheduleStore(f.Database);
        var runs = new CloroVisibilityStore(f.Database);
        var brand = await management.CreateBrandAsync(tenant, Brand("冻结前的品牌"));
        var prompt = await AppCycleRunSqlTests.SeedPromptAsync(f.Connection, brand.SiteId, "哪个记账工具好用？", 1);
        await f.ExecAsync("UPDATE credit_accounts SET available_credits = 100, lifetime_granted = 100 WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString()));
        Assert.Empty((await schedules.ListAsync(tenant, brand.SiteId, null, 50)).Items);

        await f.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        // 读：冻结的租户照常读到采集计划列表。
        Assert.Empty((await schedules.ListAsync(tenant, brand.SiteId, null, 50)).Items);
        // 写：在租户行锁内读到 frozen，整个事务回滚。
        AssertFrozen(await Assert.ThrowsAsync<CollectorStoreException>(() => management.CreateBrandAsync(tenant, Brand("冻结后的品牌"))));
        AssertFrozen(await Assert.ThrowsAsync<CollectorStoreException>(() => runs.CreateRunAsync(Run(tenant, brand.SiteId, prompt))));
        Assert.Equal(1, await CountAsync("sites"));
        Assert.Equal(0, await CountAsync("visibility_runs"));
        Assert.Equal(0, await CountAsync("monitoring_credit_reservations"));
        Assert.Equal(0, await CountAsync("credit_reservations"));
        Assert.Equal(0, await CountAsync("credit_ledger"));
        Assert.Equal(100m, await f.AvailableCreditsAsync(tenant));

        // 读取端只多认了 frozen：其他非 active 状态下读写都还是 404。
        await f.SetTenantStatusAsync(tenant, "disabled");
        AssertNotFound(await Assert.ThrowsAsync<CollectorStoreException>(() => schedules.ListAsync(tenant, brand.SiteId, null, 50)));
        AssertNotFound(await Assert.ThrowsAsync<CollectorStoreException>(() => management.CreateBrandAsync(tenant, Brand("停用后的品牌"))));
        AssertNotFound(await Assert.ThrowsAsync<CollectorStoreException>(() => runs.CreateRunAsync(Run(tenant, brand.SiteId, prompt))));
        Assert.Equal(1, await CountAsync("sites"));
        Assert.Equal(0, await CountAsync("visibility_runs"));
        Assert.Equal(0, await CountAsync("monitoring_credit_reservations"));

        // 对照：恢复为 active 后，同样的命令建出 Run，并在监控预占表里留下恰好一条预占、扣掉一次检测的积分。
        await f.SetTenantStatusAsync(tenant, TenantStatuses.Active);
        await runs.CreateRunAsync(Run(tenant, brand.SiteId, prompt));
        Assert.Equal(1, await CountAsync("visibility_runs"));
        Assert.Equal(1, await CountAsync("monitoring_credit_reservations"));
        Assert.Equal(0, await CountAsync("credit_reservations"));
        Assert.Equal(100m - PromptMonitoringPricing.UnitPrice, await f.AvailableCreditsAsync(tenant));
        await AppSiteTargetsSqlTests.DeleteTenantAsync(f.Connection, tenant);

        Task<long> CountAsync(string table)
            => f.ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));

        static BrandWrite Brand(string name)
            => new(name, $"{Guid.NewGuid():N}.freeze.test", TimeZone: "UTC", Description: "租户冻结测试用的品牌介绍。");

        static CreateCloroVisibilityRunCommand Run(Guid tenantId, Guid siteId, Guid promptId)
            => new(tenantId, siteId, [promptId], [new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US", "{}")],
                $"tenant-freeze-{Guid.NewGuid():N}", "user:tenant-freeze-test", ChargeMonitoringCredits: true);

        static void AssertFrozen(CollectorStoreException exception)
            => Assert.Equal((TenantFreeze.Code, 403, TenantFreeze.Message), (exception.Code, exception.StatusCode, exception.Message));

        static void AssertNotFound(CollectorStoreException exception)
            => Assert.Equal(("RESOURCE_NOT_FOUND", 404), (exception.Code, exception.StatusCode));
    }
}

/// <summary>
/// 后台租户管理、全局品牌目录与租户冻结的隔离库测试共用一个集合，顺序执行：
/// 租户列表、品牌目录和 Worker 的时隙物化都是全库范围的读写，并行时会互相看到对方的数据。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdminTenantsSqlCollection
{
    public const string Name = "Admin tenants isolated SQL";
}

/// <summary>
/// 需要隔离测试库 jogeoai_admin_tenants_test（已按文件名顺序执行 001–076：枚举系统租户的用例要求 059 / 071 / 076 的租户行都在）；
/// 缺少连接串即跳过。
/// </summary>
public sealed class AdminTenantsDatabaseFactAttribute : FactAttribute
{
    public const string Variable = "JOGEOAI_ADMIN_TENANTS_TEST_CONNECTION";

    public AdminTenantsDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = "需要隔离测试库 jogeoai_admin_tenants_test（已执行 001–076）；不能使用业务库。";
    }
}

/// <summary>
/// 后台租户相关隔离库测试的共用夹具：真实 Store，加上直接写库造数（租户、用户、成员关系、会话、MCP 令牌）与读库核对的辅助方法。
/// 会话与 MCP 令牌按真实格式写入（令牌哈希与 <see cref="IdentityStore"/> / <see cref="McpTokenCodec"/> 一致），
/// 因此可以用 <see cref="IdentityStore.ValidateSessionAsync"/> 与 <see cref="McpTokenStore.FindActiveByHashAsync"/> 证明它们是否有效。
/// </summary>
internal sealed class AdminTenantsSql
{
    internal const string TestDatabase = "jogeoai_admin_tenants_test";

    /// <param name="variable">连接串环境变量；默认 <see cref="AdminTenantsDatabaseFactAttribute.Variable"/>。</param>
    /// <param name="testDatabase">连接串里必须恰好是的库名；默认 <see cref="TestDatabase"/>。</param>
    internal AdminTenantsSql(string? variable = null, string? testDatabase = null)
    {
        Connection = ConnectionStringFor(variable ?? AdminTenantsDatabaseFactAttribute.Variable, testDatabase ?? TestDatabase);
        Database = new MySqlDatabase(Connection);
        Identity = new IdentityStore(Database, new UnusedRegistrationMail());
        Mcp = new McpTokenStore(Database);
        Subscriptions = new SubscriptionStore(Database, Options.Create(new SubscriptionOptions()), TestAudit.Writer);
        Credits = new CreditStore(Database, TestAudit.Writer);
    }

    /// <summary>隔离库连接串；库名不是 <see cref="TestDatabase"/> 时直接失败，防止误连业务库。</summary>
    internal static string ConnectionString => ConnectionStringFor(AdminTenantsDatabaseFactAttribute.Variable, TestDatabase);

    /// <summary>按环境变量取隔离库连接串；库名不是 <paramref name="testDatabase"/> 时直接失败，防止误连业务库。</summary>
    internal static string ConnectionStringFor(string variable, string testDatabase)
    {
        var value = Environment.GetEnvironmentVariable(variable)!;
        Assert.Equal(testDatabase, new MySqlConnectionStringBuilder(value).Database);
        return value;
    }

    internal string Connection { get; }
    internal MySqlDatabase Database { get; }
    internal IdentityStore Identity { get; }
    internal McpTokenStore Mcp { get; }
    internal SubscriptionStore Subscriptions { get; }
    internal CreditStore Credits { get; }

    internal sealed record TestUser(Guid Id, string Email);

    /// <summary>新建一个租户，带免费试用订阅和积分账户（与注册后的状态一致）。</summary>
    internal async Task<Guid> CreateTenantAsync(string name = "冻结测试租户", string status = TenantStatuses.Active)
    {
        var tenant = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), @name, @status, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO tenant_subscriptions (id, tenant_id, plan_code, source, started_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), 'free_trial', 'registration', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO credit_accounts (tenant_id, updated_at) VALUES (UUID_TO_BIN(@tenant), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@name", name), ("@status", status));
        return tenant;
    }

    /// <summary>新建一个不属于任何租户的活动用户；给出密码时可以用它登录。</summary>
    internal async Task<TestUser> CreateUserAsync(string? password = null)
    {
        var id = Guid.NewGuid();
        var email = $"at-{id:N}@example.test";
        await ExecAsync("""
            INSERT INTO auth_users (id, email, password_hash, display_name, status, is_system_admin, email_verified_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @email, @hash, NULL, 'active', FALSE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", id.ToString()), ("@email", email), ("@hash", password is null ? "not-a-login" : IdentityStore.HashPassword(password)));
        return new TestUser(id, email);
    }

    internal Task AddMemberAsync(Guid tenantId, Guid userId, string role, string status = "active")
        => ExecAsync("""
            INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@user), @role, @status, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()), ("@role", role), ("@status", status));

    /// <summary>直接写入一个有效会话；返回可被 IdentityStore 校验的令牌。</summary>
    internal async Task<string> AddSessionAsync(Guid userId)
    {
        var token = IdentityStore.CreateToken();
        await ExecAsync("""
            INSERT INTO auth_sessions (id, user_id, token_hash, expires_at, revoked_at, last_seen_at, created_at, created_ip, user_agent)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @hash, UTC_TIMESTAMP(6) + INTERVAL 1 DAY, NULL, NULL,
                UTC_TIMESTAMP(6) - INTERVAL 1 HOUR, '203.0.113.30', 'TenantFreezeSqlTest/1.0');
            """, ("@id", Guid.NewGuid().ToString()), ("@user", userId.ToString()), ("@hash", IdentityStore.TokenHash(token)));
        return token;
    }

    /// <summary>直接写入一个有效的 MCP 令牌；返回明文。</summary>
    internal async Task<string> AddMcpTokenAsync(Guid userId, Guid tenantId)
    {
        var token = McpTokenCodec.Generate();
        await ExecAsync("""
            INSERT INTO mcp_access_tokens (id, tenant_id, name, token_prefix, token_hash, site_ids, created_by_user_id, created_at, expires_at, revoked_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), '测试令牌', @prefix, @hash, NULL, UUID_TO_BIN(@user),
                UTC_TIMESTAMP(6) - INTERVAL 1 HOUR, UTC_TIMESTAMP(6) + INTERVAL 1 DAY, NULL);
            """, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenantId.ToString()), ("@prefix", McpTokenCodec.DisplayPrefix(token)),
            ("@hash", McpTokenCodec.Hash(token)), ("@user", userId.ToString()));
        return token;
    }

    /// <summary>直接改租户状态，不经过后台接口：只用于与冻结 / 恢复接口本身无关的用例。</summary>
    internal Task SetTenantStatusAsync(Guid tenantId, string status)
        => ExecAsync("UPDATE tenants SET status = @status, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenantId.ToString()), ("@status", status));

    internal async Task<string> TenantStatusAsync(Guid tenantId)
        => (string)(await ValueAsync("SELECT status FROM tenants WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", tenantId.ToString())))!;

    internal async Task<decimal> AvailableCreditsAsync(Guid tenantId)
        => Convert.ToDecimal(await ValueAsync("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenantId.ToString())), System.Globalization.CultureInfo.InvariantCulture);

    internal async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] args)
        => Convert.ToInt64(await ValueAsync(sql, args), System.Globalization.CultureInfo.InvariantCulture);

    internal async Task<object?> ValueAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = await OpenAsync();
        await using var command = Command(connection, sql, args);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    internal async Task ExecAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = await OpenAsync();
        await using var command = Command(connection, sql, args);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<MySqlConnection> OpenAsync()
    {
        var connection = new MySqlConnection(Connection);
        await connection.OpenAsync();
        return connection;
    }

    private static MySqlCommand Command(MySqlConnection connection, string sql, (string Name, object? Value)[] args)
    {
        var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private sealed class UnusedRegistrationMail : IRegistrationEmailSender
    {
        public void EnsureConfigured() => throw new NotSupportedException();

        public Task SendCodeAsync(string email, string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
