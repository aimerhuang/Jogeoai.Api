using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页采集免登记接入（Trellis 12-09-zero-touch-web-onboarding）第 1–3 步在隔离库上的行为：
/// 迁移 070 / 071 的回滚、存量迁入、重复行合并、回填、约束与重放；全局账号表上的配额；共享口径的领取资格。
/// 隔离库与 <see cref="AndroidWebNodeSqlFactAttribute"/> 相同（库名以 jogeoai_android_web_test 开头，已执行到 071）。
/// 迁移用例会回滚再重放 070、071，所以与其他 App / 安卓网页隔离库用例同一个集合（不并行）。
/// 每个用例用自己的平台，结束时删除自己的终端、绑定、账号与租户。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class AndroidWebOnboardingSqlTests
{
    private const string Migration070 = "070_android_web_shared_bindings.sql";
    private const string Migration071 = "071_android_web_verification_tenant.sql";
    private const string Rollback070Data = "rollback/070_android_web_shared_bindings_rollback_data.sql";
    private const string Rollback070 = "rollback/070_android_web_shared_bindings_rollback.sql";
    private const string Rollback071 = "rollback/071_android_web_verification_tenant_rollback.sql";
    private const string NodePrefix = "web-onboarding";
    private const string Package = "com.android.browser";
    private const string Contract = "c-2026-12";

    private static string ConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable(AndroidWebNodeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        return cs;
    }

    // 迁移文件用会话变量（070 的动态 SQL、071 的固定标识），按 mysql 客户端的方式执行时需要允许用户变量。
    private static Task RunFileAsync(string cs, string relative)
        => CollectorRuntimeSettingsSqlTests.RunFileAsync(
            new MySqlConnectionStringBuilder(cs) { AllowUserVariables = true }.ConnectionString, relative);

    private static AndroidWebAdminStore Admin(Rig rig, bool shared = true) => new(rig.Database, Options(shared));

    private static IOptions<AndroidWebQueueOptions> Options(bool shared = true)
        => Microsoft.Extensions.Options.Options.Create(new AndroidWebQueueOptions { SharedBindings = new() { Enabled = shared } });

    /// <summary>一个测试场景：终端、设备、账号、绑定与租户，结束时按登记顺序清理。</summary>
    private sealed class Rig(string cs) : IAsyncDisposable
    {
        private readonly List<string> nodes = [];
        private readonly List<Guid> accounts = [];
        private readonly List<Guid> tenants = [];
        public string Cs => cs;
        public MySqlDatabase Database { get; } = new(cs);
        public AppLeaseSqlTests.Pool Pool { get; } = new(cs);

        public AndroidWebNodeStore Web(bool shared = true, bool autoApprove = true)
            => new(Database, Options(shared), Microsoft.Extensions.Options.Options.Create(new AppChannelOptions { AutoApproveBindings = autoApprove }));

        /// <summary>本场景专用的设备标识后缀：设备专属账号代号按「终端前 8 位 / 设备」生成，避免与其他场景的设备重名。</summary>
        public string Suffix { get; } = Guid.NewGuid().ToString("N")[..8];

        /// <summary>以网页协议 2 发送一次在线心跳。</summary>
        public Task<AndroidWebHeartbeatResult> BeatAsync(string node, params AndroidWebHeartbeatDevice[] devices)
            => BeatWithAsync(Web(), node, 2, devices);

        public Task<AndroidWebHeartbeatResult> BeatWithAsync(AndroidWebNodeStore store, string node, int? protocol,
            params AndroidWebHeartbeatDevice[] devices)
            => store.HeartbeatAsync(node, new AndroidWebHeartbeat("web-rev", null, devices, protocol), null, CancellationToken.None);
        public DomesticCollectorStore Runs(bool shared = true) => new(Database, Options(shared));

        public async Task<string> NodeAsync(bool defaultDeviceCap = false)
        {
            var (node, _) = await Pool.NodeAsync(NodePrefix, defaultDeviceCap);
            nodes.Add(node);
            return node;
        }

        public async Task<Guid> TenantAsync()
        {
            var tenant = await SeedTenantAsync(cs);
            tenants.Add(tenant);
            return tenant;
        }

        public async Task<(Guid Site, Guid Prompt)> BrandAsync(Guid tenant)
        {
            var site = await SeedBrandAsync(cs, tenant, "web-onboarding-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            return (site, await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "共享绑定领取题？" + Guid.NewGuid().ToString("N"), 1));
        }

        // 设备行直接写入（与管理员登记绑定时的占位相同），探测把它标成在线。
        public Task DeviceAsync(string node, string device) => ExecAsync(cs, """
            INSERT INTO collector_app_devices(node_id,device_id,online,status_changed_at,last_reported_at,created_at,updated_at)
            VALUES(@node,@device,FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@node", node), ("@device", device));

        public async Task<Guid> AccountAsync(string platform, int hourly = 4, int minInterval = 600)
        {
            var account = Guid.NewGuid();
            accounts.Add(account);
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_accounts(id,platform_code,label,status,status_changed_at,hourly_quota,min_interval_seconds,
                  created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@id),@platform,CONCAT('test-',@id),'active',UTC_TIMESTAMP(6),@hourly,@interval,'test',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@id", account.ToString()), ("@platform", platform), ("@hourly", hourly), ("@interval", minInterval));
            return account;
        }

        /// <summary>写入一条已批准、启用、已复核契约的绑定并探测为 ready。tenant / site 为空表示终端上报的共享绑定。</summary>
        public async Task<Guid> BindingAsync(string node, string device, string platform, Guid account, Guid? tenant, Guid? site,
            bool shared, bool qualified)
        {
            var binding = Guid.NewGuid();
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,browser_package,account_id,
                  enabled,contract_version,contract_reviewed_at,approved_at,shared,source,declared_at,qualified_at)
                VALUES(UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@device,@platform,@package,UUID_TO_BIN(@account),
                  TRUE,@contract,UTC_TIMESTAMP(6)-INTERVAL 365 DAY,UTC_TIMESTAMP(6),@shared,IF(@shared,'node','operator'),
                  IF(@shared,UTC_TIMESTAMP(6),NULL),IF(@qualified,UTC_TIMESTAMP(6),NULL));
                """, ("@id", binding.ToString()), ("@tenant", tenant?.ToString()), ("@site", site?.ToString()), ("@node", node),
                ("@device", device), ("@platform", platform), ("@package", Package), ("@account", account.ToString()),
                ("@contract", Contract), ("@shared", shared), ("@qualified", qualified));
            Assert.Equal("accepted", await Web().ProbeAsync(node, new AndroidWebProbe(binding, device, Package, "9", platform, Contract,
                DateTimeOffset.UtcNow, "ready"), CancellationToken.None));
            return binding;
        }

        public Task<VisibilityRunCreated> RunAsync(Guid tenant, Guid site, Guid prompt, string platform, bool shared = true)
            => Runs(shared).CreateRunAsync(new(tenant, site, [prompt], [new(platform, $"{platform}.consumer_web")], Guid.NewGuid().ToString(),
                RequiredWebExecutor: "android_browser"), CancellationToken.None);

        /// <summary>推进设备、账号与租户闸门的时钟，代替等待：结束的尝试挪到 2 分钟前，清空最近领取时间。</summary>
        public async Task ResetClocksAsync()
        {
            foreach (var node in nodes)
                await ExecAsync(cs, "UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6)-INTERVAL 2 MINUTE WHERE node_id=@n AND ended_at IS NOT NULL;",
                    ("@n", node));
            foreach (var account in accounts)
                await ExecAsync(cs, "UPDATE collector_android_web_accounts SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@id);", ("@id", account.ToString()));
            foreach (var tenant in tenants)
                await ExecAsync(cs, "UPDATE collector_platform_dispatch_states SET last_dispatched_at=NULL WHERE tenant_id=UUID_TO_BIN(@t);",
                    ("@t", tenant.ToString()));
        }

        /// <summary>未登记意图前以页面错误结束尝试：任务终态失败，绑定和设备随即空出。</summary>
        public async Task FailAsync(string node, Guid binding, string device, AndroidWebLease lease)
        {
            var receipt = await Web().AdvanceAsync(node, lease.TaskId, new AndroidWebAction(binding, device, lease.LeaseVersion,
                Code: "page_error", Phase: "open", SendState: "not_sent"), "fail", CancellationToken.None);
            Assert.True(receipt.AttemptEnded);
        }

        public async ValueTask DisposeAsync()
        {
            // 验证题在系统租户下，不随测试租户删除：按本场景绑定定向的任务找出运行，整组删掉（否则 070 的结构回滚会拒绝执行）。
            foreach (var node in nodes)
                await DeleteRunsAsync(cs, """
                    SELECT DISTINCT BIN_TO_UUID(q.run_id) FROM collector_tasks q JOIN collector_android_web_bindings b ON b.id=q.web_target_binding_id
                    WHERE b.node_id=@n;
                    """, ("@n", node));
            // 心跳自动建立的账号：先记下本终端绑定引用的账号，删完绑定后删掉不再被引用的那些。
            foreach (var node in nodes)
                foreach (var row in await RowsAsync(cs, "SELECT DISTINCT BIN_TO_UUID(account_id) FROM collector_android_web_bindings WHERE node_id=@n;", ("@n", node)))
                    if (Guid.TryParse(row[0], out var id) && !accounts.Contains(id)) accounts.Add(id);
            foreach (var node in nodes)
                await ExecAsync(cs, """
                    DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                    DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                    DELETE FROM collector_app_events WHERE node_id=@n;
                    DELETE FROM collector_app_bindings WHERE node_id=@n;
                    DELETE FROM collector_app_devices WHERE node_id=@n;
                    DELETE FROM collector_app_nodes WHERE node_id=@n;
                    """, ("@n", node));
            foreach (var account in accounts)
                await ExecAsync(cs, """
                    DELETE FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id)
                      AND NOT EXISTS (SELECT 1 FROM collector_android_web_bindings b WHERE b.account_id=UUID_TO_BIN(@id));
                    """, ("@id", account.ToString()));
            foreach (var tenant in tenants) await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }

    /// <summary>删除查询选出的运行及其检查、任务和全部从属行（本连接内关闭外键检查，表的先后不影响）。</summary>
    private static async Task DeleteRunsAsync(string cs, string selectRuns, params (string Name, object? Value)[] args)
    {
        var runs = (await RowsAsync(cs, selectRuns, args)).Select(r => r[0]!).ToArray();
        if (runs.Length == 0) return;
        string List(IEnumerable<string> ids) => string.Join(",", ids.Select(id => $"UUID_TO_BIN('{Guid.Parse(id)}')"));
        var checks = (await RowsAsync(cs, $"SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE run_id IN ({List(runs)});")).Select(r => r[0]!).ToArray();
        var tasks = (await RowsAsync(cs, $"SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id IN ({List(runs)});")).Select(r => r[0]!).ToArray();
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        async Task Exec(string sql) { await using var command = new MySqlCommand(sql, connection); await command.ExecuteNonQueryAsync(); }
        await Exec("SET SESSION foreign_key_checks = 0;");
        foreach (var (column, ids) in new[] { ("run_id", runs), ("check_id", checks), ("task_id", tasks), ("collector_task_id", tasks) })
        {
            if (ids.Length == 0) continue;
            var tables = new List<string>();
            await using (var find = new MySqlCommand("""
                SELECT c.table_name FROM information_schema.columns c
                JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
                WHERE c.table_schema = DATABASE() AND c.column_name = @column AND c.data_type = 'binary' AND t.table_type = 'BASE TABLE';
                """, connection))
            {
                find.Parameters.AddWithValue("@column", column);
                await using var reader = await find.ExecuteReaderAsync();
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            }
            foreach (var table in tables) await Exec($"DELETE FROM `{table}` WHERE `{column}` IN ({List(ids)});");
        }
        if (tasks.Length > 0) await Exec($"DELETE FROM collector_tasks WHERE id IN ({List(tasks)});");
        if (checks.Length > 0) await Exec($"DELETE FROM visibility_checks WHERE id IN ({List(checks)});");
        await Exec($"DELETE FROM outbox_events WHERE aggregate_type='visibility_run' AND aggregate_id IN ({List(runs)});");
        await Exec($"DELETE FROM visibility_runs WHERE id IN ({List(runs)}); SET SESSION foreign_key_checks = 1;");
    }

    /// <summary>
    /// 070：回滚到 068 的形态，在旧结构上按旧逻辑领取一次（缺 070 时退化），再执行 070：存量账号保留 id、同平台同代号改名、
    /// expired 迁入为 needs_verification；重复绑定合并且尝试记录改指保留行；approved_at 回填；外键、唯一键与 CHECK；重放不变。
    /// 071：回滚后重放两次，中文种子按 utf8mb4 读回。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task Migration070MovesLegacyBindingsAndAccountsAndReplays()
    {
        var cs = ConnectionString();
        var ct = CancellationToken.None;
        await using var rig = new Rig(cs);
        // 早先中断的本类用例可能留下验证题或没有桌面账号的绑定，结构回滚会拒绝；先清掉系统租户下的验证运行和本类前缀终端的绑定。
        await DeleteRunsAsync(cs, "SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE tenant_id=UUID_TO_BIN(@t) AND requested_by=@by;",
            ("@t", CollectorVerificationDefinition.TenantId.ToString()), ("@by", CollectorVerificationDefinition.RequestedBy));
        await ExecAsync(cs, """
            DELETE FROM outbox_events WHERE tenant_id=UUID_TO_BIN(@t) AND aggregate_type='visibility_run'
              AND NOT EXISTS (SELECT 1 FROM visibility_runs r WHERE r.id=outbox_events.aggregate_id);
            """, ("@t", CollectorVerificationDefinition.TenantId.ToString()));
        foreach (var row in await RowsAsync(cs, "SELECT node_id FROM collector_app_nodes WHERE node_id LIKE CONCAT(@p,'-%');", ("@p", NodePrefix)))
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                """, ("@n", row[0]));
        try
        {
            await RunFileAsync(cs, Rollback070Data);
            await RunFileAsync(cs, Rollback070);
            // 本进程里先前的用例已把「已迁移」缓存下来；结构回滚后要让探测重新读 information_schema。
            AndroidWebSharedSchema.Forget();
            Assert.Equal("0", await AppCycleRunSqlTests.RowAsync(cs, """
                SELECT COUNT(*) FROM information_schema.columns WHERE table_schema=DATABASE()
                  AND ((table_name='collector_android_web_bindings' AND column_name='shared') OR table_name='collector_android_web_accounts'
                    OR (table_name='collector_tasks' AND column_name='web_target_binding_id'));
                """));

            const string platform = "tencent_yuanbao";
            var node = await rig.NodeAsync();
            var (tenantA, tenantB) = (await rig.TenantAsync(), await rig.TenantAsync());
            var (siteA, promptA) = await rig.BrandAsync(tenantA);
            var (siteB, promptB) = await rig.BrandAsync(tenantB);
            const string dup = "dup-device";
            const string solo = "solo-device";
            await rig.DeviceAsync(node, dup);
            await rig.DeviceAsync(node, solo);
            var label = "dup-" + Guid.NewGuid().ToString("N");
            var (profileA, profileB) = (Guid.NewGuid(), Guid.NewGuid());
            var (b1, b2, b3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await ExecAsync(cs, """
                INSERT INTO collector_session_profiles (id,tenant_id,platform_code,region,label,status,cooldown_until,created_at,updated_at)
                VALUES(UUID_TO_BIN(@pa),UUID_TO_BIN(@ta),@platform,'cn',@label,'cooling',UTC_TIMESTAMP(6)+INTERVAL 1 HOUR,'2026-01-01','2026-01-01'),
                      (UUID_TO_BIN(@pb),UUID_TO_BIN(@tb),@platform,'cn',@label,'active',NULL,'2026-01-02','2026-01-02');
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,browser_package,account_id,
                  enabled,contract_version,contract_reviewed_at,qualified_at,validation_since,last_success_at)
                VALUES(UUID_TO_BIN(@b1),UUID_TO_BIN(@ta),UUID_TO_BIN(@sa),@node,@dup,@platform,@package,UUID_TO_BIN(@pa),TRUE,@contract,
                         UTC_TIMESTAMP(6),'2026-11-20 00:00:00','2026-11-10 00:00:00',UTC_TIMESTAMP(6)-INTERVAL 1 HOUR),
                      (UUID_TO_BIN(@b2),UUID_TO_BIN(@tb),UUID_TO_BIN(@sb),@node,@dup,@platform,@package,UUID_TO_BIN(@pb),TRUE,@contract,
                         UTC_TIMESTAMP(6),NULL,'2026-11-11 00:00:00',NULL),
                      (UUID_TO_BIN(@b3),UUID_TO_BIN(@ta),UUID_TO_BIN(@sa),@node,@solo,@platform,@package,UUID_TO_BIN(@pa),TRUE,@contract,
                         UTC_TIMESTAMP(6),NULL,'2026-11-12 00:00:00',NULL);
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tb),UUID_TO_BIN(@sb),@platform,'qualification',JSON_ARRAY(@dup),UTC_TIMESTAMP(6));
                """, ("@pa", profileA.ToString()), ("@pb", profileB.ToString()), ("@ta", tenantA.ToString()), ("@tb", tenantB.ToString()),
                ("@sa", siteA.ToString()), ("@sb", siteB.ToString()), ("@platform", platform), ("@label", label), ("@node", node),
                ("@dup", dup), ("@solo", solo), ("@package", Package), ("@contract", Contract),
                ("@b1", b1.ToString()), ("@b2", b2.ToString()), ("@b3", b3.ToString()));

            // 缺 070 时退化：旧结构上按上线前的逻辑探测、建单（缺路由行视为关闭）和领取（单机验收路由下未验收的绑定可领）。
            var legacy = rig.Web(shared: false);
            Assert.Equal("accepted", await legacy.ProbeAsync(node, new(b2, dup, Package, "9", platform, Contract, DateTimeOffset.UtcNow, "ready"), ct));
            var closed = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.RunAsync(tenantA, siteA, promptA, platform, shared: false));
            Assert.Equal("WEB_ANDROID_ROUTE_UNAVAILABLE", closed.Code);
            var run = await rig.RunAsync(tenantB, siteB, promptB, platform, shared: false);
            var lease = await legacy.LeaseAsync(node, new(b2, dup), ct);
            Assert.NotNull(lease);
            Assert.Equal((run.RunId, tenantB, siteB), (lease.RunId, lease.TenantId, lease.SiteId));
            Assert.Equal(profileB.ToString(), await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT BIN_TO_UUID(lease_session_profile_id) FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", lease.TaskId.ToString())));
            await ExecAsync(cs, "UPDATE collector_session_profiles SET status='expired' WHERE id=UUID_TO_BIN(@pb);", ("@pb", profileB.ToString()));
            // 迁移前的按品牌实绩与尝试（旧口径）；缺 070 时全局接口 503。
            var beforeMetrics = await Admin(rig, shared: false).Metrics(tenantB, siteB, ct);
            var beforeAttempts = await Admin(rig, shared: false).Attempts(tenantB, siteB, lease.CheckId, ct);
            Assert.Single(beforeAttempts);
            var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => Admin(rig).Matrix(ct));
            Assert.Equal(("ANDROID_WEB_SHARED_SCHEMA_NOT_MIGRATED", 503), (missing.Code, missing.StatusCode));

            await RunFileAsync(cs, Migration070);
            async Task<string> SnapshotAsync() => string.Join("\n", (await RowsAsync(cs, """
                SELECT CONCAT_WS('|',BIN_TO_UUID(w.id),w.platform_code,w.label,w.status,COALESCE(w.cooldown_until IS NOT NULL,0),w.created_by)
                FROM collector_android_web_accounts w WHERE w.id IN (UUID_TO_BIN(@pa),UUID_TO_BIN(@pb))
                UNION ALL
                SELECT CONCAT_WS('|',BIN_TO_UUID(b.id),BIN_TO_UUID(b.account_id),b.shared,b.source,
                  DATE_FORMAT(b.approved_at,'%Y-%m-%d %H:%i:%s'),COALESCE(BIN_TO_UUID(b.tenant_id),'-'))
                FROM collector_android_web_bindings b WHERE b.node_id=@node
                UNION ALL
                SELECT CONCAT_WS('|','attempt',BIN_TO_UUID(a.binding_id),BIN_TO_UUID(a.account_id))
                FROM collector_android_web_attempts a WHERE a.node_id=@node;
                """, ("@pa", profileA.ToString()), ("@pb", profileB.ToString()), ("@node", node))).Select(r => r[0]).Order(StringComparer.Ordinal));
            var after = await SnapshotAsync();
            // 按品牌实绩迁移前后一致；尝试只差合并后的绑定标识和改名后的账号代号。
            Assert.Equal(beforeMetrics, await Admin(rig).Metrics(tenantB, siteB, ct));
            Assert.Equal(beforeAttempts.Select(a => a with { BindingId = Guid.Empty, AccountAlias = "" }),
                (await Admin(rig).Attempts(tenantB, siteB, lease.CheckId, ct)).Select(a => a with { BindingId = Guid.Empty, AccountAlias = "" }));
            var renamed = $"{label}#{profileB.ToString("N")[..8]}";
            var expected = new[]
            {
                $"{profileA}|{platform}|{label}|cooling|1|migration-070",
                $"{profileB}|{platform}|{renamed}|needs_verification|0|migration-070",
                // b1 已验收，保留；b2 被合并删除，它的尝试改指 b1（账号仍是当时冻结的 pB）。
                $"{b1}|{profileA}|0|operator|2026-11-20 00:00:00|{tenantA}",
                $"{b3}|{profileA}|0|operator|2026-11-12 00:00:00|{tenantA}",
                $"attempt|{b1}|{profileB}",
            };
            Assert.Equal(string.Join("\n", expected.Order(StringComparer.Ordinal)), after);

            Assert.Equal("collector_android_web_accounts", await AppCycleRunSqlTests.RowAsync(cs, """
                SELECT referenced_table_name FROM information_schema.key_column_usage WHERE table_schema=DATABASE()
                  AND table_name='collector_android_web_bindings' AND column_name='account_id' AND referenced_table_name IS NOT NULL;
                """));
            Assert.Equal("node_id,device_id,platform_code", await AppCycleRunSqlTests.RowAsync(cs, """
                SELECT GROUP_CONCAT(column_name ORDER BY seq_in_index) FROM information_schema.statistics WHERE table_schema=DATABASE()
                  AND table_name='collector_android_web_bindings' AND index_name='uq_android_web_device_platform';
                """));

            // 重放：结构和数据都不变（存量回填只作用于尚未回填的行）。
            await RunFileAsync(cs, Migration070);
            Assert.Equal(after, await SnapshotAsync());

            // 约束：路由接受 on、拒绝未知模式；非共享绑定必须有原品牌；同一设备 × 网站不能有第二条绑定。
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,updated_at)
                VALUES(UUID_TO_BIN(@ta),UUID_TO_BIN(@sa),@platform,'on',UTC_TIMESTAMP(6));
                """, ("@ta", tenantA.ToString()), ("@sa", siteA.ToString()), ("@platform", platform));
            var badMode = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "UPDATE collector_android_web_routes SET mode='pilot_v2' WHERE tenant_id=UUID_TO_BIN(@ta);", ("@ta", tenantA.ToString())));
            Assert.Equal(3819, badMode.Number);
            var ownerless = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "UPDATE collector_android_web_bindings SET tenant_id=NULL WHERE id=UUID_TO_BIN(@b);", ("@b", b3.ToString())));
            Assert.Equal(3819, ownerless.Number);
            var duplicate = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs, """
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,browser_package,account_id,contract_version)
                SELECT UUID_TO_BIN(UUID()),tenant_id,UUID_TO_BIN(@sb),node_id,device_id,platform_code,browser_package,account_id,contract_version
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
                """, ("@sb", siteB.ToString()), ("@b", b1.ToString())));
            Assert.Equal(1062, duplicate.Number);

            // 071：回滚（没有验证运行）后重放两次，中文种子原样读回。
            await RunFileAsync(cs, Rollback071);
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs,
                "SELECT COUNT(*) FROM tenants WHERE id=UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');"));
            await RunFileAsync(cs, Migration071);
            await RunFileAsync(cs, Migration071);
            Assert.Equal("网页采集验证（系统）|最近一周国内有哪些值得关注的科技新闻？请列出来源。|e01a0710-0000-4000-8000-000000000074|1|1", await AppCycleRunSqlTests.RowAsync(cs, """
                SELECT s.display_name,p.content,BIN_TO_UUID(p.current_version_id),p.enabled+0,
                  (SELECT COUNT(*) FROM prompts x WHERE x.site_id=s.id)
                FROM sites s JOIN prompts p ON p.site_id=s.id
                WHERE s.id=UUID_TO_BIN('e01a0710-0000-4000-8000-000000000072') AND s.tenant_id=UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');
                """));
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs,
                "SELECT COUNT(*) FROM credit_accounts WHERE tenant_id=UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');"));
        }
        finally
        {
            // 无论中途在哪一步失败，都把库留在 071 的形态，供其他用例使用。
            await RunFileAsync(cs, Migration070);
            await RunFileAsync(cs, Migration071);
        }
    }

    /// <summary>同一个账号用在两个租户的存量绑定上：小时配额按账号合计，不因租户数放大。</summary>
    [AndroidWebNodeSqlFact]
    public async Task OneAccountUsedByTwoTenantsStaysWithinItsQuota()
    {
        await using var rig = new Rig(ConnectionString());
        var ct = CancellationToken.None;
        const string platform = "zhipu_qingyan";
        var node = await rig.NodeAsync();
        var (tenantA, tenantB) = (await rig.TenantAsync(), await rig.TenantAsync());
        var (siteA, promptA) = await rig.BrandAsync(tenantA);
        var (siteB, promptB) = await rig.BrandAsync(tenantB);
        await rig.DeviceAsync(node, "quota-a");
        await rig.DeviceAsync(node, "quota-b");
        var account = await rig.AccountAsync(platform, hourly: 1, minInterval: 0);
        var bindingA = await rig.BindingAsync(node, "quota-a", platform, account, tenantA, siteA, shared: false, qualified: true);
        var bindingB = await rig.BindingAsync(node, "quota-b", platform, account, tenantB, siteB, shared: false, qualified: true);
        var runA = await rig.RunAsync(tenantA, siteA, promptA, platform);
        var runB = await rig.RunAsync(tenantB, siteB, promptB, platform);

        var first = await rig.Web().LeaseAsync(node, new(bindingA, "quota-a"), ct);
        Assert.Equal(runA.RunId, first?.RunId);
        await rig.FailAsync(node, bindingA, "quota-a", first!);
        await rig.ResetClocksAsync();
        // 另一个租户、另一台设备，但账号相同：本小时的 1 次已用完。
        Assert.Null(await rig.Web().LeaseAsync(node, new(bindingB, "quota-b"), ct));
        await ExecAsync(rig.Cs, "UPDATE collector_android_web_accounts SET hourly_quota=2 WHERE id=UUID_TO_BIN(@id);", ("@id", account.ToString()));
        var second = await rig.Web().LeaseAsync(node, new(bindingB, "quota-b"), ct);
        Assert.Equal((runB.RunId, tenantB, siteB), (second?.RunId, second?.TenantId, second?.SiteId));
        Assert.Equal(2, await AppCycleRunSqlTests.CountAsync(rig.Cs,
            "SELECT COUNT(*) FROM collector_android_web_attempts WHERE account_id=UUID_TO_BIN(@id);", ("@id", account.ToString())));
        // 领取不再写任务行的租约账号，领取记录照常带账号标识。
        Assert.Equal($"∅|{account}", await AppCycleRunSqlTests.RowAsync(rig.Cs, """
            SELECT BIN_TO_UUID(q.lease_session_profile_id),BIN_TO_UUID(a.session_profile_id) FROM collector_tasks q
            JOIN collector_attempts a ON a.collector_task_id=q.id AND a.event_kind='leased' WHERE q.id=UUID_TO_BIN(@id);
            """, ("@id", second!.TaskId.ToString())));
    }

    /// <summary>
    /// 一条共享绑定领取两个租户的任务，回传入库后样本带账号、按任务的品牌归属；没有路由行视为开启；
    /// 开关关闭时旧逻辑看不到共享绑定，绑定列表也不列出它。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task OneSharedBindingServesTasksOfTwoTenants()
    {
        await using var rig = new Rig(ConnectionString());
        var ct = CancellationToken.None;
        const string platform = "kimi";
        const string device = "shared-kimi";
        var node = await rig.NodeAsync();
        var (tenantA, tenantB) = (await rig.TenantAsync(), await rig.TenantAsync());
        var (siteA, promptA) = await rig.BrandAsync(tenantA);
        var (siteB, promptB) = await rig.BrandAsync(tenantB);
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, null, null, shared: true, qualified: true);
        // 两个品牌都没有路由行：建单不被拒绝。
        Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(rig.Cs,
            "SELECT COUNT(*) FROM collector_android_web_routes WHERE site_id IN (UUID_TO_BIN(@a),UUID_TO_BIN(@b));",
            ("@a", siteA.ToString()), ("@b", siteB.ToString())));
        var runA = await rig.RunAsync(tenantA, siteA, promptA, platform);
        var runB = await rig.RunAsync(tenantB, siteB, promptB, platform);

        var first = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal((runA.RunId, tenantA, siteA), (first?.RunId, first?.TenantId, first?.SiteId));
        var action = new AndroidWebAction(binding, device, first!.LeaseVersion);
        await rig.Web().AdvanceAsync(node, first.TaskId, action, "intent", ct);
        await rig.Web().AdvanceAsync(node, first.TaskId, action, "sent", ct);
        var accepted = await rig.Web().ResultAsync(node, first.TaskId, new AndroidWebResult(binding, device, first.LeaseVersion,
            "shared-" + first.TaskId, "共享绑定的回答", [], "empty"), ct);
        Assert.Equal(CollectorResultDisposition.Accepted, accepted.Disposition);
        Assert.Equal($"succeeded|{tenantA}|{siteA}|{account}", await AppCycleRunSqlTests.RowAsync(rig.Cs, """
            SELECT status,BIN_TO_UUID(tenant_id),BIN_TO_UUID(site_id),BIN_TO_UUID(session_profile_id) FROM visibility_checks WHERE id=UUID_TO_BIN(@id);
            """, ("@id", first.CheckId.ToString())));

        await rig.ResetClocksAsync();
        var second = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal((runB.RunId, tenantB, siteB), (second?.RunId, second?.TenantId, second?.SiteId));
        await rig.FailAsync(node, binding, device, second!);
        Assert.Equal("terminal_failed", await AppCycleRunSqlTests.RowAsync(rig.Cs,
            "SELECT status FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", second!.TaskId.ToString())));

        // 共享口径的绑定列表：共享绑定不带租户和品牌。
        var listed = Assert.Single(await rig.Web().BindingsAsync(node, ct));
        Assert.Equal((binding, null, null), (listed.BindingId, listed.TenantId, listed.SiteId));
        // 内部开关关闭：旧逻辑看不到没有原品牌的共享绑定（403），绑定列表也不列出它。
        var off = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Web(shared: false).LeaseAsync(node, new(binding, device), ct));
        Assert.Equal(403, off.StatusCode);
        Assert.Empty(await rig.Web(shared: false).BindingsAsync(node, ct));
    }

    /// <summary>
    /// 品牌 A 的路由关闭只挡品牌 A：共享绑定越过更早的 A 任务领取 B；A 的建单被拒。
    /// 租户平台闸门按任务所属租户生效：A 暂停时不领 A，恢复后照常领取。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task RouteOffAndTenantGateBlockOnlyTheirOwnBrand()
    {
        await using var rig = new Rig(ConnectionString());
        var ct = CancellationToken.None;
        const string platform = "deepseek";
        const string device = "shared-deepseek";
        var node = await rig.NodeAsync();
        var (tenantA, tenantB) = (await rig.TenantAsync(), await rig.TenantAsync());
        var (siteA, promptA) = await rig.BrandAsync(tenantA);
        var (siteB, promptB) = await rig.BrandAsync(tenantB);
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, null, null, shared: true, qualified: true);
        var runA = await rig.RunAsync(tenantA, siteA, promptA, platform);
        var runB = await rig.RunAsync(tenantB, siteB, promptB, platform);
        await ExecAsync(rig.Cs, """
            INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,updated_at)
            VALUES(UUID_TO_BIN(@t),UUID_TO_BIN(@s),@p,'off',UTC_TIMESTAMP(6));
            """, ("@t", tenantA.ToString()), ("@s", siteA.ToString()), ("@p", platform));
        var rejected = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.RunAsync(tenantA, siteA, promptA, platform));
        Assert.Equal("WEB_ANDROID_ROUTE_UNAVAILABLE", rejected.Code);

        var lease = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal(runB.RunId, lease?.RunId);
        await rig.FailAsync(node, binding, device, lease!);
        await rig.ResetClocksAsync();
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));

        // 路由重新开启，但租户 A 的平台闸门暂停：仍不领 A 的任务。
        await ExecAsync(rig.Cs, """
            UPDATE collector_android_web_routes SET mode='on' WHERE site_id=UUID_TO_BIN(@s);
            INSERT INTO collector_platform_dispatch_states(tenant_id,region,platform_code,paused_at,pause_reason,created_at,updated_at)
            VALUES(UUID_TO_BIN(@t),'cn',@p,UTC_TIMESTAMP(6),'operator',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE paused_at=VALUES(paused_at),pause_reason=VALUES(pause_reason);
            """, ("@t", tenantA.ToString()), ("@s", siteA.ToString()), ("@p", platform));
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
        await ExecAsync(rig.Cs, "UPDATE collector_platform_dispatch_states SET paused_at=NULL,pause_reason=NULL WHERE tenant_id=UUID_TO_BIN(@t);",
            ("@t", tenantA.ToString()));
        var resumed = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal((runA.RunId, tenantA), (resumed?.RunId, resumed?.TenantId));
        await rig.FailAsync(node, binding, device, resumed!);
    }

    /// <summary>存量绑定（shared = FALSE）只接原品牌的任务：同租户的另一个品牌和别的租户都不接；未验收的存量绑定不接正式任务。</summary>
    [AndroidWebNodeSqlFact]
    public async Task LegacyBindingOnlyServesItsOriginalBrand()
    {
        await using var rig = new Rig(ConnectionString());
        var ct = CancellationToken.None;
        const string platform = "doubao";
        const string device = "legacy-doubao";
        var node = await rig.NodeAsync();
        var (tenantA, tenantC) = (await rig.TenantAsync(), await rig.TenantAsync());
        var (siteA, promptA) = await rig.BrandAsync(tenantA);
        var (siteA2, promptA2) = await rig.BrandAsync(tenantA);
        var (siteC, promptC) = await rig.BrandAsync(tenantC);
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, tenantA, siteA, shared: false, qualified: false);
        await rig.RunAsync(tenantA, siteA2, promptA2, platform);
        await rig.RunAsync(tenantC, siteC, promptC, platform);
        var own = await rig.RunAsync(tenantA, siteA, promptA, platform);
        // 未验收：路由默认开启（没有路由行）也不接正式任务。
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
        await ExecAsync(rig.Cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString()));
        var lease = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal((own.RunId, tenantA, siteA), (lease?.RunId, lease?.TenantId, lease?.SiteId));
        await rig.FailAsync(node, binding, device, lease!);
        await rig.ResetClocksAsync();
        // 原品牌的任务领完后，其他品牌的两条任务仍不接。
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
    }

    // ---- 第 4 步：心跳登记 ----

    private static AndroidWebSiteDeclaration Site(string platform, string? label = null, string package = Package, string contract = Contract,
        DateTimeOffset? reviewed = null)
        => new(platform, label, package, "9", contract, reviewed ?? new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

    private static AndroidWebHeartbeatDevice Device(string id, params AndroidWebSiteDeclaration?[] sites) => new(id, true, Sites: sites);

    // 设备 / 平台 / 账号 / 共享 / 来源 / 启用 / 已批准 / 会话状态 / 已验证 / 已撤回 / 契约版本，按设备和平台排序。
    private static async Task<string[]> BindingRowsAsync(string cs, string node) => (await RowsAsync(cs, """
        SELECT CONCAT_WS('|',device_id,platform_code,BIN_TO_UUID(account_id),shared+0,source,enabled+0,approved_at IS NOT NULL,session_state,
          qualified_at IS NOT NULL,undeclared_at IS NOT NULL,contract_version,COALESCE(BIN_TO_UUID(tenant_id),'-'))
        FROM collector_android_web_bindings WHERE node_id=@n ORDER BY device_id,platform_code;
        """, ("@n", node))).Select(r => r[0]!).ToArray();

    private static Task<long> EventsAsync(string cs, string node, string kind)
        => AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND event_kind=@k;", ("@n", node), ("@k", kind));

    private static async Task<Guid> BindingIdAsync(string cs, string node, string device, string platform)
        => Guid.Parse(await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT BIN_TO_UUID(id) FROM collector_android_web_bindings WHERE node_id=@n AND device_id=@d AND platform_code=@p;
            """, ("@n", node), ("@d", device), ("@p", platform)));

    private static Task<string> AccountLabelAsync(string cs, string account)
        => AppCycleRunSqlTests.RowAsync(cs, "SELECT label FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id);", ("@id", account));

    /// <summary>
    /// 心跳登记：新建共享绑定（同一代号共用账号，没声明代号用设备专属代号），平台不支持 / 重复声明进 ignoredSites；
    /// 账号变化、契约版本变化各自清空验证，浏览器包变化进入身份不符且不被探测或心跳解除；三项都没变只刷新声明时间；
    /// 没声明的绑定撤回、不再列出，重新声明且未变时验证结果保留。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task HeartbeatRegistersSharedBindingsAndAppliesDeclarationChanges()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var node = await rig.NodeAsync();
        var (d1, d2) = ($"hb-a-{rig.Suffix}", $"hb-b-{rig.Suffix}");
        var label = "豆包-" + rig.Suffix;

        var first = await rig.BeatAsync(node, Device(d1, Site("doubao", label), Site("kimi")),
            Device(d2, Site("doubao", label), Site("bing"), Site("doubao", label), Site("qwen", package: "not a package")));
        Assert.Equal(2, first.WebProtocol);
        Assert.Equal([new(d2, "bing", "platform_unsupported"), new(d2, "doubao", "duplicate_site"), new(d2, "qwen", "invalid_site")],
            first.IgnoredSites);
        var rows = await BindingRowsAsync(cs, node);
        Assert.Equal(3, rows.Length);
        var shared = rows.Select(r => r.Split('|')).ToArray();
        // 同一代号的两台设备共用一个账号；没声明代号的用设备专属代号。
        Assert.Equal(shared[0][2], shared[2][2]);
        Assert.Equal(label, await AccountLabelAsync(cs, shared[0][2]));
        Assert.Equal($"auto:{node}/{d1}", await AccountLabelAsync(cs, shared[1][2]));
        Assert.All(shared, r => Assert.Equal(("1", "node", "1", "1", "unverified", "0", "0", "-"), (r[3], r[4], r[5], r[6], r[7], r[8], r[9], r[11])));
        Assert.Equal((3L, 2L), (await EventsAsync(cs, node, "web_binding_registered"), await EventsAsync(cs, node, "web_account_registered")));
        var listed = await rig.Web().BindingsAsync(node, ct);
        Assert.Equal(3, listed.Count);
        Assert.All(listed, b => Assert.Equal((null, null), (b.TenantId, b.SiteId)));
        Assert.Equal(2, await AppCycleRunSqlTests.CountAsync(cs, "SELECT web_protocol FROM collector_app_nodes WHERE node_id=@n;", ("@n", node)));

        // 模拟三条绑定都已验证，再分别改账号代号、契约版本、浏览器包。
        await ExecAsync(cs, """
            UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6),verify_attempts=2,validation_since=UTC_TIMESTAMP(6)-INTERVAL 1 DAY
            WHERE node_id=@n;
            """, ("@n", node));
        var reviewed = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        var second = await rig.BeatAsync(node, Device(d1, Site("doubao", label + "-new"), Site("kimi", contract: "c-next", reviewed: reviewed)),
            Device(d2, Site("doubao", label, package: "com.other.browser")));
        Assert.Empty(second.IgnoredSites);
        var changed = (await BindingRowsAsync(cs, node)).Select(r => r.Split('|')).ToArray();
        Assert.NotEqual(shared[0][2], changed[0][2]);
        Assert.Equal(label + "-new", await AccountLabelAsync(cs, changed[0][2]));
        Assert.Equal(("0", Contract), (changed[0][8], changed[0][10]));
        Assert.Equal(("0", "c-next", shared[1][2]), (changed[1][8], changed[1][10], changed[1][2]));
        Assert.Equal("2026-12-08 00:00:00|0", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT DATE_FORMAT(contract_reviewed_at,'%Y-%m-%d %H:%i:%s'),verify_attempts FROM collector_android_web_bindings
            WHERE node_id=@n AND device_id=@d AND platform_code='kimi';
            """, ("@n", node), ("@d", d1)));
        // 浏览器包变化：不更新包名，进入身份不符，账号不变；与探测路径一致，清空验证、验证起点改为现在、验证进度归零。
        Assert.Equal(("identity_mismatch", shared[2][2], "0"), (changed[2][7], changed[2][2], changed[2][8]));
        const string progress = """
            SELECT CONCAT_WS('|',verify_attempts,validation_since>=UTC_TIMESTAMP(6)-INTERVAL 1 HOUR,DATE_FORMAT(validation_since,'%Y-%m-%d %H:%i:%s.%f'))
            FROM collector_android_web_bindings WHERE node_id=@n AND device_id=@d AND platform_code='doubao';
            """;
        var entered = (await AppCycleRunSqlTests.RowAsync(cs, progress, ("@n", node), ("@d", d2)))!.Split('|');
        Assert.Equal(("0", "1"), (entered[0], entered[1]));
        Assert.Equal(Package, await AppCycleRunSqlTests.RowAsync(cs, "SELECT browser_package FROM collector_android_web_bindings WHERE node_id=@n AND device_id=@d;",
            ("@n", node), ("@d", d2)));
        Assert.Equal(3, await EventsAsync(cs, node, "web_binding_changed"));

        // 三项都没变：只刷新声明时间，不写变化事件，验证结果保留。
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE node_id=@n AND device_id=@d;", ("@n", node), ("@d", d1));
        var same = new[] { Device(d1, Site("doubao", label + "-new"), Site("kimi", contract: "c-next", reviewed: reviewed)),
            Device(d2, Site("doubao", label, package: "com.other.browser")) };
        await rig.BeatAsync(node, same);
        Assert.Equal(3, await EventsAsync(cs, node, "web_binding_changed"));
        Assert.Equal(["1", "1"], (await BindingRowsAsync(cs, node)).Take(2).Select(r => r.Split('|')[8]));

        // 身份不符期间终端改报第三个包名：写一条事件（确认身份时取最新声明值），同一包名再报不重复写；已处在身份不符时不再推后验证起点。
        const string lastDeclared = """
            SELECT JSON_UNQUOTE(JSON_EXTRACT(e.detail,'$.declaredPackage')) FROM collector_app_events e
            JOIN collector_android_web_bindings b ON b.id=e.binding_id
            WHERE b.node_id=@n AND b.device_id=@d AND e.event_kind='web_binding_changed' ORDER BY e.occurred_at DESC,e.id DESC LIMIT 1;
            """;
        var third = new[] { same[0], Device(d2, Site("doubao", label, package: "com.third.browser")) };
        await rig.BeatAsync(node, third);
        await rig.BeatAsync(node, third);
        Assert.Equal(4, await EventsAsync(cs, node, "web_binding_changed"));
        Assert.Equal("com.third.browser", await AppCycleRunSqlTests.RowAsync(cs, lastDeclared, ("@n", node), ("@d", d2)));
        await rig.BeatAsync(node, same);
        Assert.Equal(5, await EventsAsync(cs, node, "web_binding_changed"));
        Assert.Equal("com.other.browser", await AppCycleRunSqlTests.RowAsync(cs, lastDeclared, ("@n", node), ("@d", d2)));
        Assert.Equal(entered[2], (await AppCycleRunSqlTests.RowAsync(cs, progress, ("@n", node), ("@d", d2)))!.Split('|')[2]);

        // 身份不符不被心跳或探测解除：声明回原来的包、探测 ready 都不行。
        var mismatched = await BindingIdAsync(cs, node, d2, "doubao");
        await rig.BeatAsync(node, same[0], Device(d2, Site("doubao", label)));
        Assert.Equal("operator_required", await rig.Web().ProbeAsync(node, new(mismatched, d2, Package, "9", "doubao", Contract, DateTimeOffset.UtcNow, "ready"), ct));
        Assert.Equal("identity_mismatch", await AppCycleRunSqlTests.RowAsync(cs, "SELECT session_state FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);",
            ("@b", mismatched.ToString())));

        // 撤回声明：只声明 d1 的 doubao，其余两条撤回、不再列出；重新声明且未变时验证结果保留。
        await rig.BeatAsync(node, Device(d1, Site("doubao", label + "-new")), Device(d2));
        Assert.Equal(2, await EventsAsync(cs, node, "web_binding_undeclared"));
        var remaining = Assert.Single(await rig.Web().BindingsAsync(node, ct));
        Assert.Equal((d1, "doubao"), (remaining.DeviceId, remaining.PlatformCode));
        await rig.BeatAsync(node, same);
        var redeclared = (await BindingRowsAsync(cs, node)).Select(r => r.Split('|')).ToArray();
        Assert.Equal(("1", "0"), (redeclared[1][8], redeclared[1][9]));
        Assert.Equal(3, (await rig.Web().BindingsAsync(node, ct)).Count);
    }

    /// <summary>
    /// 超出设备配额的模拟器被拒绝，它的网站进 ignoredSites，库里不新增设备和绑定；关闭自动批准时新绑定待批准（探测照常记录、不派单）；
    /// 上报不改变管理员暂停的绑定；终端行记录协议与被拒清单。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task HeartbeatRespectsQuotaAutoApprovalAndOperatorPause()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var node = await rig.NodeAsync(defaultDeviceCap: true);
        var devices = Enumerable.Range(0, 5).Select(i => $"quota-{i}-{rig.Suffix}").ToArray();
        var result = await rig.BeatAsync(node, devices.Select(d => Device(d, Site("deepseek"))).ToArray());
        Assert.Equal(new AppIgnoredDevice(devices[4], AppPoolRules.DeviceLimitExceededCode), Assert.Single(result.IgnoredDevices));
        Assert.Equal(new AndroidWebIgnoredSite(devices[4], "deepseek", "device_over_quota"), Assert.Single(result.IgnoredSites));
        Assert.Equal(4, (await BindingRowsAsync(cs, node)).Length);
        Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_app_devices WHERE node_id=@n AND device_id=@d;",
            ("@n", node), ("@d", devices[4])));
        Assert.Equal("2|device_over_quota", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT web_protocol,JSON_UNQUOTE(JSON_EXTRACT(web_report_summary,'$.ignoredSites[0].reason')) FROM collector_app_nodes WHERE node_id=@n;
            """, ("@n", node)));

        // 自动批准关闭：新绑定停用、待批准；探测照常记录状态，但不派单。
        var manual = rig.Web(autoApprove: false);
        var declared = devices.Take(4).Select(d => Device(d, Site("deepseek"))).ToList();
        declared[0] = Device(devices[0], Site("deepseek"), Site("kimi"));
        await rig.BeatWithAsync(manual, node, 2, declared.ToArray());
        var pending = await BindingIdAsync(cs, node, devices[0], "kimi");
        Assert.Equal("0|0", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT enabled+0,approved_at IS NOT NULL FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
            """, ("@b", pending.ToString())));
        Assert.Equal("accepted", await rig.Web().ProbeAsync(node, new(pending, devices[0], Package, "9", "kimi", Contract, DateTimeOffset.UtcNow, "ready"), ct));
        Assert.Equal("ready", await AppCycleRunSqlTests.RowAsync(cs, "SELECT session_state FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);",
            ("@b", pending.ToString())));
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", pending.ToString()));
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        await rig.RunAsync(tenant, site, prompt, "kimi");
        Assert.Null(await rig.Web().LeaseAsync(node, new(pending, devices[0]), ct));

        // 管理员暂停：上报（即使账号代号变了）不解除暂停、不改批准时间。
        var paused = await BindingIdAsync(cs, node, devices[1], "deepseek");
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET enabled=FALSE WHERE id=UUID_TO_BIN(@b);", ("@b", paused.ToString()));
        var approvedAt = await AppCycleRunSqlTests.RowAsync(cs, "SELECT DATE_FORMAT(approved_at,'%Y-%m-%d %H:%i:%s.%f') FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);",
            ("@b", paused.ToString()));
        declared[1] = Device(devices[1], Site("deepseek", "paused-" + rig.Suffix));
        await rig.BeatAsync(node, declared.ToArray());
        Assert.Equal($"0|{approvedAt}", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT enabled+0,DATE_FORMAT(approved_at,'%Y-%m-%d %H:%i:%s.%f') FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
            """, ("@b", paused.ToString())));
        Assert.Equal("paused", await rig.Web().ProbeAsync(node, new(paused, devices[1], Package, "9", "deepseek", Contract, DateTimeOffset.UtcNow, "ready"), ct));
    }

    /// <summary>
    /// 心跳的 400：webProtocol 越界、某台模拟器的 sites 超过 16 条；协议 1 或省略时忽略 sites；关闭共享绑定时忽略 sites、响应协议 1。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task HeartbeatRejectsMalformedDeclarationsAndIgnoresSitesWithoutProtocolTwo()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var node = await rig.NodeAsync();
        var device = $"proto-{rig.Suffix}";
        foreach (var protocol in new int?[] { 0, 100 })
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.BeatWithAsync(rig.Web(), node, protocol, Device(device, Site("kimi"))));
            Assert.Equal(("INVALID_ANDROID_WEB_REQUEST", 400), (error.Code, error.StatusCode));
        }
        var tooMany = Enumerable.Range(0, AndroidWebNodeStore.MaxSitesPerDevice + 1).Select(_ => (AndroidWebSiteDeclaration?)Site("kimi")).ToArray();
        Assert.Equal(400, (await Assert.ThrowsAsync<CollectorStoreException>(() => rig.BeatAsync(node, Device(device, tooMany)))).StatusCode);
        Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_app_devices WHERE node_id=@n;", ("@n", node)));

        foreach (var protocol in new int?[] { null, 1 })
        {
            var ignored = await rig.BeatWithAsync(rig.Web(), node, protocol, Device(device, Site("kimi")));
            Assert.Equal((2, 0), (ignored.WebProtocol, ignored.IgnoredSites.Count));
        }
        var off = await rig.BeatWithAsync(rig.Web(shared: false), node, 2, Device(device, Site("kimi")));
        Assert.Equal((1, 0), (off.WebProtocol, off.IgnoredSites.Count));
        Assert.Empty(await BindingRowsAsync(cs, node));
        // 字段不合规（缺契约版本、复核时间早于 2000 年）记 invalid_site，不拒绝整个心跳。
        // 账号代号用了保留前缀 auto:（大小写不敏感、去首尾空白后判断）同样记 invalid_site：终端不能挂到别的终端的设备专属账号上。
        var reserved = $"auto:{node}/{device}";
        var invalid = await rig.BeatAsync(node, Device(device, new AndroidWebSiteDeclaration("kimi", null, Package, null, null, null),
            Site("qwen", reviewed: new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero)), null,
            Site("doubao", reserved), Site("deepseek", "  AUTO:t-other/vm0 ")));
        Assert.Equal(["invalid_site", "invalid_site", "invalid_site", "invalid_site", "invalid_site"], invalid.IgnoredSites.Select(s => s.Reason));
        Assert.Empty(await BindingRowsAsync(cs, node));
        Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs,
            "SELECT COUNT(*) FROM collector_android_web_accounts WHERE label=@l OR label='AUTO:t-other/vm0';", ("@l", reserved)));
        // 不带代号的声明仍按设备专属代号登记（auto: 只是不能由终端自己写）。
        var auto = await rig.BeatAsync(node, Device(device, Site("doubao")));
        Assert.Empty(auto.IgnoredSites);
        Assert.Equal(1, await AppCycleRunSqlTests.CountAsync(cs,
            "SELECT COUNT(*) FROM collector_android_web_bindings b JOIN collector_android_web_accounts w ON w.id=b.account_id WHERE b.node_id=@n AND w.label=@l;",
            ("@n", node), ("@l", reserved)));
        // 收拾这条绑定和它的专属账号，下面的用例按「本终端只有一条绑定」核对。
        await ExecAsync(cs, "DELETE FROM collector_android_web_bindings WHERE node_id=@n;", ("@n", node));
        await ExecAsync(cs, "DELETE FROM collector_android_web_accounts WHERE label=@l;", ("@l", reserved));
        // 设备专属代号用完整终端 ID：超过 128 个字符时没声明代号的网站记 invalid_device，声明了代号的照常登记。
        var longDevice = ("long-" + rig.Suffix).PadRight(120, 'x');
        Assert.Null(AndroidWebNodeStore.AutoLabel(node, longDevice));
        var longResult = await rig.BeatAsync(node, Device(longDevice, Site("kimi"), Site("qwen", "long-" + rig.Suffix)));
        Assert.Equal(new AndroidWebIgnoredSite(longDevice, "kimi", "invalid_device"), Assert.Single(longResult.IgnoredSites));
        Assert.Equal("qwen", Assert.Single(await BindingRowsAsync(cs, node)).Split('|')[1]);
    }

    /// <summary>
    /// 关开关（旧逻辑）时，被终端声明过、账号已换成只在全局账号表里的存量绑定仍能接原品牌的任务（旧逻辑也读全局账号表），不会 403；
    /// 声明时契约复核时间在未来的绑定不派单，心跳不被拒绝。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task SwitchOffKeepsDeclaredLegacyBindingsDispatchable()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        const string platform = "ernie";
        var node = await rig.NodeAsync();
        var device = $"legacy-{rig.Suffix}";
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, tenant, site, shared: false, qualified: true);
        // 终端升级后声明它，账号换成新代号（只在全局账号表里），绑定变共享、清空验证。
        // 契约版本变化时写入声明的复核时间；这里复核时间在未来。
        var future = await rig.BeatAsync(node, Device(device, Site(platform, "legacy-" + rig.Suffix, contract: "c-next", reviewed: DateTimeOffset.UtcNow.AddDays(1))));
        Assert.Empty(future.IgnoredSites);
        var row = (await BindingRowsAsync(cs, node)).Single().Split('|');
        Assert.Equal(("1", "0", tenant.ToString()), (row[3], row[8], row[11]));
        Assert.NotEqual(account.ToString(), row[2]);
        Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_session_profiles WHERE id=UUID_TO_BIN(@id);", ("@id", row[2])));
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
        Assert.Equal("accepted", await rig.Web().ProbeAsync(node, new(binding, device, Package, "9", platform, "c-next", DateTimeOffset.UtcNow, "ready"), ct));
        Assert.Equal("ready", await AppCycleRunSqlTests.RowAsync(cs, "SELECT session_state FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString())));
        var run = await rig.RunAsync(tenant, site, prompt, platform);
        // 复核时间在未来：共享口径和旧口径都不派单。
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
        Assert.Null(await rig.Web(shared: false).LeaseAsync(node, new(binding, device), ct));
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET contract_reviewed_at=UTC_TIMESTAMP(6)-INTERVAL 1 DAY WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString()));
        // 关开关：旧逻辑要求路由行（单机验收 / 试点），接原品牌的任务，账号读全局账号表。
        await ExecAsync(cs, """
            INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,updated_at)
            VALUES(UUID_TO_BIN(@t),UUID_TO_BIN(@s),@p,'pilot',UTC_TIMESTAMP(6));
            """, ("@t", tenant.ToString()), ("@s", site.ToString()), ("@p", platform));
        var lease = await rig.Web(shared: false).LeaseAsync(node, new(binding, device), ct);
        Assert.Equal((run.RunId, tenant, site), (lease?.RunId, lease?.TenantId, lease?.SiteId));
        Assert.Equal("∅", await AppCycleRunSqlTests.RowAsync(cs, "SELECT BIN_TO_UUID(lease_session_profile_id) FROM collector_tasks WHERE id=UUID_TO_BIN(@id);",
            ("@id", lease!.TaskId.ToString())));
        Assert.NotEqual("∅", await AppCycleRunSqlTests.RowAsync(cs, "SELECT last_leased_at FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id);",
            ("@id", row[2])));
        // 旧口径的绑定列表照旧带原品牌。
        Assert.Equal((tenant, site), (Assert.Single(await rig.Web(shared: false).BindingsAsync(node, ct)).TenantId, (await rig.Web(shared: false).BindingsAsync(node, ct))[0].SiteId));
        await rig.FailAsync(node, binding, device, lease);
    }

    // ---- 第 5 步：熔断、page_unreadable 与账号恢复 ----

    /// <summary>
    /// 熔断只计已验证绑定的会话掉线并按账号去重：新终端 6 个从未验证的绑定报 login_required 不熔断；
    /// 同一账号的两台设备一起掉线只算一个账号，不熔断；再有另一个已验证账号掉线即熔断。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task CircuitCountsOnlyLostVerifiedSessionsPerAccount()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        const string platform = "zhipu_qingyan";
        const string paused = "SELECT COUNT(*) FROM collector_android_web_circuits WHERE platform_code=@p AND paused_at IS NOT NULL;";
        var node = await rig.NodeAsync();
        var fresh = Enumerable.Range(0, 6).Select(i => $"new-{i}-{rig.Suffix}").ToArray();
        var (same1, same2, other) = ($"same-1-{rig.Suffix}", $"same-2-{rig.Suffix}", $"other-{rig.Suffix}");
        // 统计窗口从这里开始（等同管理员刚恢复过），不受本库里其他用例早先的掉线影响。
        await ExecAsync(cs, "UPDATE collector_android_web_circuits SET paused_at=NULL,last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code=@p;", ("@p", platform));
        try
        {
            await rig.BeatAsync(node, [.. fresh.Select(d => Device(d, Site(platform))),
                Device(same1, Site(platform, "same-" + rig.Suffix)), Device(same2, Site(platform, "same-" + rig.Suffix)),
                Device(other, Site(platform, "other-" + rig.Suffix))]);
            Task<string> Probe(string device, string state) => rig.Web().ProbeAsync(node, new(BindingIdAsync(cs, node, device, platform).Result, device,
                Package, "9", platform, Contract, DateTimeOffset.UtcNow, state), ct);

            foreach (var device in fresh) Assert.Equal("accepted", await Probe(device, "login_required"));
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, paused, ("@p", platform)));
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs,
                "SELECT COUNT(*) FROM collector_android_web_bindings WHERE node_id=@n AND last_session_loss_at IS NOT NULL;", ("@n", node)));

            await ExecAsync(cs, """
                UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE node_id=@n AND device_id IN (@a,@b,@c);
                """, ("@n", node), ("@a", same1), ("@b", same2), ("@c", other));
            Assert.Equal("accepted", await Probe(same1, "login_required"));
            Assert.Equal("accepted", await Probe(same2, "login_required"));
            Assert.Equal(2, await AppCycleRunSqlTests.CountAsync(cs,
                "SELECT COUNT(*) FROM collector_android_web_bindings WHERE node_id=@n AND last_session_loss_at IS NOT NULL;", ("@n", node)));
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, paused, ("@p", platform)));

            Assert.Equal("accepted", await Probe(other, "challenge_required"));
            Assert.Equal(1, await AppCycleRunSqlTests.CountAsync(cs, paused, ("@p", platform)));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collector_android_web_circuits SET paused_at=NULL,last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code=@p;", ("@p", platform));
        }
    }

    /// <summary>
    /// page_unreadable 不可派单、不清空验证；账号从 needs_verification 在晚于状态变化的 ready 探测后自动恢复，早于状态变化的不算，
    /// 管理员停用的账号不恢复。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task PageUnreadableKeepsVerificationAndAccountsRecoverAfterALaterReadyProbe()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        const string platform = "qwen";
        var node = await rig.NodeAsync();
        var device = $"recover-{rig.Suffix}";
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, null, null, shared: true, qualified: true);
        AndroidWebProbe Probe(string state, DateTimeOffset? at = null) => new(binding, device, Package, "9", platform, Contract, at ?? DateTimeOffset.UtcNow, state);
        const string state = "SELECT CONCAT_WS('|',session_state,qualified_at IS NOT NULL) FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);";
        const string status = "SELECT status FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id);";
        await ExecAsync(cs, "UPDATE collector_android_web_circuits SET paused_at=NULL,last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code=@p;", ("@p", platform));
        try
        {
            var run = await rig.RunAsync(tenant, site, prompt, platform);
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("page_unreadable"), ct));
            Assert.Equal("page_unreadable|1", await AppCycleRunSqlTests.RowAsync(cs, state, ("@b", binding.ToString())));
            Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("ready"), ct));
            var lease = await rig.Web().LeaseAsync(node, new(binding, device), ct);
            Assert.Equal(run.RunId, lease?.RunId);
            await rig.FailAsync(node, binding, device, lease!);

            // 人工验证：账号待验证、绑定验证清空。之后一次 ready 探测（晚于状态变化）自动恢复账号。
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("challenge_required"), ct));
            Assert.Equal(("needs_verification", "challenge_required|0"),
                (await AppCycleRunSqlTests.RowAsync(cs, status, ("@id", account.ToString())), await AppCycleRunSqlTests.RowAsync(cs, state, ("@b", binding.ToString()))));
            // 观测时间取稍晚于现在（探测接受 5 秒内的时钟偏差），避免宿主与数据库的时钟差影响「晚于状态变化」的判断。
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("ready", DateTimeOffset.UtcNow.AddSeconds(2)), ct));
            Assert.Equal("active", await AppCycleRunSqlTests.RowAsync(cs, status, ("@id", account.ToString())));
            Assert.Equal(1, await EventsAsync(cs, node, "web_account_recovered"));
            Assert.Equal("ready|0", await AppCycleRunSqlTests.RowAsync(cs, state, ("@b", binding.ToString())));

            // 状态变化晚于这次观测：不恢复。
            await ExecAsync(cs, "UPDATE collector_android_web_accounts SET status='needs_verification',status_changed_at=UTC_TIMESTAMP(6)+INTERVAL 1 MINUTE WHERE id=UUID_TO_BIN(@id);",
                ("@id", account.ToString()));
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("ready", DateTimeOffset.UtcNow.AddSeconds(3)), ct));
            Assert.Equal("needs_verification", await AppCycleRunSqlTests.RowAsync(cs, status, ("@id", account.ToString())));
            // 管理员停用：不恢复。
            await ExecAsync(cs, "UPDATE collector_android_web_accounts SET status='disabled',status_changed_at=UTC_TIMESTAMP(6)-INTERVAL 1 MINUTE WHERE id=UUID_TO_BIN(@id);",
                ("@id", account.ToString()));
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("ready", DateTimeOffset.UtcNow.AddSeconds(4)), ct));
            Assert.Equal("disabled", await AppCycleRunSqlTests.RowAsync(cs, status, ("@id", account.ToString())));
            Assert.Equal(1, await EventsAsync(cs, node, "web_account_recovered"));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collector_android_web_circuits SET paused_at=NULL,last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code=@p;", ("@p", platform));
        }
    }

    // ---- 第 7 步：自动验证 ----

    private static AndroidWebVerificationStore Verifier(Rig rig, bool enabled = true)
        => new(rig.Database, Microsoft.Extensions.Options.Options.Create(new AndroidWebQueueOptions { Verification = new() { Enabled = enabled } }));

    // 绑定的定向验证题：任务 | 租户 | 发起方 | 任务状态，按建单先后。
    private static async Task<string[]> VerificationTasksAsync(string cs, Guid binding) => (await RowsAsync(cs, """
        SELECT CONCAT_WS('|',BIN_TO_UUID(q.id),BIN_TO_UUID(q.tenant_id),r.requested_by,q.status,BIN_TO_UUID(q.check_id))
        FROM collector_tasks q JOIN visibility_runs r ON r.id=q.run_id WHERE q.web_target_binding_id=UUID_TO_BIN(@b) ORDER BY q.created_at,q.id;
        """, ("@b", binding.ToString()))).Select(r => r[0]!).ToArray();

    private static Task<long> AnalysisRowsAsync(string cs, string check) => AppCycleRunSqlTests.CountAsync(cs, """
        SELECT (SELECT COUNT(*) FROM analysis_check_work WHERE check_id=UUID_TO_BIN(@c))
             + (SELECT COUNT(*) FROM analytics_check_arrivals WHERE check_id=UUID_TO_BIN(@c));
        """, ("@c", check));

    /// <summary>
    /// 未验证的共享绑定不接正式任务；自动验证为它建一道定向验证题（系统租户、web-verification），只被它领取，已验证的绑定拿不到；
    /// 入库成功即通过（写验证题检查号与来源读取状态、web_binding_verified），验证题不进分析和统计。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task VerificationTaskIsTargetedAndPassesOnAnAcceptedAnswer()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        const string platform = "doubao";
        var node = await rig.NodeAsync();
        await ExecAsync(cs, "UPDATE collector_app_nodes SET web_protocol=2 WHERE node_id=@n;", ("@n", node));
        var (deviceU, deviceQ) = ($"verify-u-{rig.Suffix}", $"verify-q-{rig.Suffix}");
        await rig.DeviceAsync(node, deviceU);
        await rig.DeviceAsync(node, deviceQ);
        var unverified = await rig.BindingAsync(node, deviceU, platform, await rig.AccountAsync(platform), null, null, shared: true, qualified: false);
        var verified = await rig.BindingAsync(node, deviceQ, platform, await rig.AccountAsync(platform), null, null, shared: true, qualified: true);
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        var formal = await rig.RunAsync(tenant, site, prompt, platform);
        Assert.Null(await rig.Web().LeaseAsync(node, new(unverified, deviceU), ct));

        var pass = await Verifier(rig).RunOnceAsync(ct);
        Assert.True(pass.Created >= 1);
        var created = Assert.Single(await VerificationTasksAsync(cs, unverified)).Split('|');
        Assert.Equal((CollectorVerificationDefinition.TenantId.ToString(), CollectorVerificationDefinition.RequestedBy, "pending"), (created[1], created[2], created[3]));
        Assert.Empty(await VerificationTasksAsync(cs, verified));
        // 一轮之内重复执行不重复建单（在途验证题）。
        await Verifier(rig).RunOnceAsync(ct);
        Assert.Single(await VerificationTasksAsync(cs, unverified));

        // 已验证的绑定只拿正式任务，拿不到别的绑定的验证题。
        var other = await rig.Web().LeaseAsync(node, new(verified, deviceQ), ct);
        Assert.Equal(formal.RunId, other?.RunId);
        await rig.FailAsync(node, verified, deviceQ, other!);
        await rig.ResetClocksAsync();
        Assert.Null(await rig.Web().LeaseAsync(node, new(verified, deviceQ), ct));

        var lease = await rig.Web().LeaseAsync(node, new(unverified, deviceU), ct);
        Assert.Equal((Guid.Parse(created[0]), CollectorVerificationDefinition.TenantId, CollectorVerificationDefinition.SiteId),
            (lease?.TaskId, lease?.TenantId, lease?.SiteId));
        Assert.Equal("最近一周国内有哪些值得关注的科技新闻？请列出来源。", lease!.PromptText);
        var action = new AndroidWebAction(unverified, deviceU, lease.LeaseVersion);
        await rig.Web().AdvanceAsync(node, lease.TaskId, action, "intent", ct);
        await rig.Web().AdvanceAsync(node, lease.TaskId, action, "sent", ct);
        var accepted = await rig.Web().ResultAsync(node, lease.TaskId, new AndroidWebResult(unverified, deviceU, lease.LeaseVersion,
            "verify-" + lease.TaskId, "最近一周的科技新闻如下。", [new("https://news.example.com/a")], "partial"), ct);
        Assert.Equal(CollectorResultDisposition.Accepted, accepted.Disposition);
        Assert.Equal($"1|{lease.CheckId}|partial|0", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT qualified_at IS NOT NULL,BIN_TO_UUID(qualified_short_check_id),verify_source_status,verify_attempts
            FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
            """, ("@b", unverified.ToString())));
        Assert.Equal(1, await EventsAsync(cs, node, "web_binding_verified"));
        Assert.Equal(0, await AnalysisRowsAsync(cs, lease.CheckId.ToString()));
        // 全渠道历史盘点（064）：不带租户的全局盘点不含验证租户（否则验证题会被误报为缺到达）；显式指定验证租户时照常可见。
        var history = new AnalyticsHistoryStore(rig.Database);
        var (from, to) = (DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var everyone = new List<AnalyticsHistoryRow>();
        await foreach (var row in history.AuditAsync(null, null, from, to, ct)) everyone.Add(row);
        Assert.DoesNotContain(everyone, row => row.TenantId == CollectorVerificationDefinition.TenantId);
        var system = new List<AnalyticsHistoryRow>();
        await foreach (var row in history.AuditAsync(CollectorVerificationDefinition.TenantId, null, from, to, ct)) system.Add(row);
        Assert.Contains(system, row => row.CheckId == lease.CheckId && row.NeedsQueue);
        // 通过后不再建验证题，也不记失败。
        await Verifier(rig).RunOnceAsync(ct);
        Assert.Single(await VerificationTasksAsync(cs, unverified));
        Assert.Equal(0, await EventsAsync(cs, node, "web_binding_verify_failed"));
    }

    /// <summary>
    /// 验证失败记录阶段并退避（发题前 → 5 分钟，排队到期未开始 → 15 分钟），退避期间不建单，系统租户的失败题不进分析；
    /// 关闭自动验证后不再建单。已验证的绑定掉登录后清空验证与进度，恢复 ready 后不接正式任务，自动验证从头再验一次。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task VerificationFailuresBackOffAndALostSessionIsVerifiedAgain()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        const string platform = "kimi";
        var node = await rig.NodeAsync();
        await ExecAsync(cs, "UPDATE collector_app_nodes SET web_protocol=2 WHERE node_id=@n;", ("@n", node));
        var device = $"backoff-{rig.Suffix}";
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, null, null, shared: true, qualified: false);
        const string progress = """
            SELECT CONCAT_WS('|',verify_attempts,COALESCE(verify_failed_stage,'-'),
              COALESCE(TIMESTAMPDIFF(SECOND,UTC_TIMESTAMP(6),verify_next_at) DIV 60,'-'),qualified_at IS NOT NULL)
            FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
            """;
        Task<string> Progress() => AppCycleRunSqlTests.RowAsync(cs, progress, ("@b", binding.ToString()));

        await Verifier(rig).RunOnceAsync(ct);
        var first = Assert.Single(await VerificationTasksAsync(cs, binding)).Split('|');
        var lease = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal(Guid.Parse(first[0]), lease?.TaskId);
        await rig.FailAsync(node, binding, device, lease!);
        Assert.Equal(0, await AnalysisRowsAsync(cs, first[4]));
        await Verifier(rig).RunOnceAsync(ct);
        Assert.Equal("1|before_send|4|0", await Progress());
        Assert.Equal(1, await EventsAsync(cs, node, "web_binding_verify_failed"));
        Assert.Single(await VerificationTasksAsync(cs, binding));

        // 退避到期后再建一道；排队到期仍未开始 → not_started，退避 15 分钟。
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET verify_next_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString()));
        await Verifier(rig).RunOnceAsync(ct);
        var second = (await VerificationTasksAsync(cs, binding))[1].Split('|');
        await ExecAsync(cs, "UPDATE collector_tasks SET web_queue_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@id);", ("@id", second[0]));
        await rig.Web().ExpireAsync(ct);
        Assert.Equal("terminal_failed|WEB_ANDROID_NOT_STARTED", await AppCycleRunSqlTests.RowAsync(cs,
            "SELECT status,last_error_code FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", second[0])));
        await Verifier(rig).RunOnceAsync(ct);
        Assert.Equal("2|not_started|14|0", await Progress());
        Assert.Equal(0, await AnalysisRowsAsync(cs, second[4]));

        // 关闭自动验证：退避到期也不建单。
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET verify_next_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString()));
        Assert.Equal(AndroidWebVerificationPass.Idle, await Verifier(rig, enabled: false).RunOnceAsync(ct));
        Assert.Equal(2, (await VerificationTasksAsync(cs, binding)).Length);

        // 已验证的绑定掉登录：清空验证、验证起点重置、进度归零；恢复 ready 后不接正式任务，自动验证重新建一道（幂等键从 0 次起）。
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
        var before = await AppCycleRunSqlTests.RowAsync(cs, "SELECT DATE_FORMAT(validation_since,'%Y-%m-%dT%H:%i:%s.%f') FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);",
            ("@b", binding.ToString()));
        AndroidWebProbe Probe(string state) => new(binding, device, Package, "9", platform, Contract, DateTimeOffset.UtcNow, state);
        Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("login_required"), ct));
        Assert.Equal("0|-|-|0", await Progress());
        Assert.NotEqual(before, await AppCycleRunSqlTests.RowAsync(cs,
            "SELECT DATE_FORMAT(validation_since,'%Y-%m-%dT%H:%i:%s.%f') FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString())));
        Assert.Equal("accepted", await rig.Web().ProbeAsync(node, Probe("ready"), ct));
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        await rig.RunAsync(tenant, site, prompt, platform);
        await rig.ResetClocksAsync();
        Assert.Null(await rig.Web().LeaseAsync(node, new(binding, device), ct));
        await Verifier(rig).RunOnceAsync(ct);
        var third = (await VerificationTasksAsync(cs, binding))[2].Split('|');
        Assert.Equal("pending", third[3]);
        Assert.EndsWith(":0", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT r.idempotency_key FROM collector_tasks q JOIN visibility_runs r ON r.id=q.run_id WHERE q.id=UUID_TO_BIN(@id);
            """, ("@id", third[0])), StringComparison.Ordinal);
        var retry = await rig.Web().LeaseAsync(node, new(binding, device), ct);
        Assert.Equal(Guid.Parse(third[0]), retry?.TaskId);
        await rig.FailAsync(node, binding, device, retry!);
    }

    // ---- 第 8 步：管理接口 ----

    private static Task<long> OperatorEventsAsync(string cs, Guid op, string kind) => AppCycleRunSqlTests.CountAsync(cs,
        "SELECT COUNT(*) FROM collector_app_events WHERE actor=@a AND event_kind=@k;", ("@a", $"operator:{op:N}"), ("@k", kind));

    private static Task DeleteOperatorEventsAsync(string cs, Guid op)
        => ExecAsync(cs, "DELETE FROM collector_app_events WHERE actor=@a;", ("@a", $"operator:{op:N}"));

    private static AndroidWebMatrixCell Cell(AndroidWebMatrix matrix, string node, string device, string platform)
        => Assert.Single(Assert.Single(Assert.Single(matrix.Terminals, t => t.NodeId == node).Devices, d => d.DeviceId == device).Sites,
            s => s.PlatformCode == platform);

    /// <summary>
    /// 全局矩阵的阶段与空格子原因；批准 / 暂停 / 恢复只在变化时写事件；有在途验证题时重新验证 409；立即重试清空退避；
    /// 身份不符的确认采用终端声明的新包名；不存在 404、包名不合规 400、存量绑定不能自动验证 409。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task GlobalAdminApprovesPausesResumesAndReverifies()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var op = Guid.NewGuid();
        const string platform = "ernie";
        var node = await rig.NodeAsync();
        var device = $"global-{rig.Suffix}";
        var admin = Admin(rig);
        try
        {
            await rig.BeatWithAsync(rig.Web(autoApprove: false), node, 2, Device(device, Site(platform)));
            var binding = await BindingIdAsync(cs, node, device, platform);
            Assert.Equal("accepted", await rig.Web().ProbeAsync(node, new(binding, device, Package, "9", platform, Contract, DateTimeOffset.UtcNow, "ready"), ct));
            var matrix = await admin.Matrix(ct);
            var terminal = Assert.Single(matrix.Terminals, t => t.NodeId == node);
            Assert.Equal((true, (int?)2), (terminal.Online, terminal.WebProtocol));
            Assert.Equal(AndroidWebRouting.Codes, matrix.Platforms);
            Assert.Equal("pending_approval", Cell(matrix, node, device, platform).Binding!.Stage);
            Assert.Equal(("site_not_declared", (AndroidWebGlobalBinding?)null), (Cell(matrix, node, device, "kimi").EmptyReason, Cell(matrix, node, device, "kimi").Binding));

            Assert.Equal(new AndroidWebBindingChange(binding, true, true, true), await admin.SetBindingEnabled(binding, true, op, ct));
            Assert.Equal(new AndroidWebBindingChange(binding, true, true, false), await admin.SetBindingEnabled(binding, true, op, ct));
            Assert.Equal(1, await OperatorEventsAsync(cs, op, "web_binding_approved"));
            var verifying = Cell(await admin.Matrix(ct), node, device, platform).Binding!;
            Assert.Equal(("verifying", 0, false), (verifying.Stage, verifying.Verify!.Attempts, verifying.Verify.InFlight));

            // 在途验证题时不能重新验证；验证题失败后立即重试：退避归零、验证起点更新。
            await Verifier(rig).RunOnceAsync(ct);
            Assert.True(Cell(await admin.Matrix(ct), node, device, platform).Binding!.Verify!.InFlight);
            var busy = await Assert.ThrowsAsync<CollectorStoreException>(() => admin.Reverify(binding, null, op, ct));
            Assert.Equal(("WEB_ANDROID_VERIFICATION_IN_FLIGHT", 409), (busy.Code, busy.StatusCode));
            var lease = await rig.Web().LeaseAsync(node, new(binding, device), ct);
            await rig.FailAsync(node, binding, device, lease!);
            await Verifier(rig).RunOnceAsync(ct);
            var failed = Cell(await admin.Matrix(ct), node, device, platform).Binding!.Verify!;
            Assert.Equal((1, "before_send", false), (failed.Attempts, failed.LastFailedStage, failed.NextAttemptAt is null));
            Assert.True((await admin.Reverify(binding, null, op, ct)).Changed);
            Assert.Equal(1, await OperatorEventsAsync(cs, op, "web_binding_reverify_requested"));
            var retried = Cell(await admin.Matrix(ct), node, device, platform).Binding!.Verify!;
            Assert.Equal((0, (string?)null, (DateTime?)null), (retried.Attempts, retried.LastFailedStage, retried.NextAttemptAt));

            // 暂停、恢复（恢复后需要新的探测）。
            Assert.True((await admin.SetBindingEnabled(binding, false, op, ct)).Changed);
            Assert.Equal("paused", Cell(await admin.Matrix(ct), node, device, platform).Binding!.Stage);
            Assert.False((await admin.SetBindingEnabled(binding, false, op, ct)).Changed);
            Assert.True((await admin.SetBindingEnabled(binding, true, op, ct)).Changed);
            Assert.Equal((1L, 1L), (await OperatorEventsAsync(cs, op, "web_binding_paused"), await OperatorEventsAsync(cs, op, "web_binding_resumed")));
            Assert.Equal("unverified|0", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT session_state,observed_at IS NOT NULL FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString())));

            // 终端声明了别的浏览器包：身份不符；确认后采用声明的包名作为新基准，之后的声明不再不符。
            await rig.BeatAsync(node, Device(device, Site(platform, package: "com.other.browser")));
            Assert.Equal("identity_mismatch", Cell(await admin.Matrix(ct), node, device, platform).Binding!.Stage);
            // 身份不符期间又改报一个包名：确认身份（不带包名）采用最新的声明值。
            await rig.BeatAsync(node, Device(device, Site(platform, package: "com.third.browser")));
            Assert.Equal(400, (await Assert.ThrowsAsync<CollectorStoreException>(() =>
                admin.Reverify(binding, new("not a package"), op, ct))).StatusCode);
            Assert.True((await admin.Reverify(binding, null, op, ct)).Changed);
            Assert.Equal(1, await OperatorEventsAsync(cs, op, "web_identity_confirmed"));
            await rig.BeatAsync(node, Device(device, Site(platform, package: "com.third.browser")));
            Assert.Equal("com.third.browser|unverified", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT browser_package,session_state FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString())));

            foreach (var missing in new Func<Task>[] { () => admin.Reverify(Guid.NewGuid(), null, op, ct), () => admin.SetBindingEnabled(Guid.NewGuid(), true, op, ct) })
                Assert.Equal(("WEB_ANDROID_BINDING_NOT_FOUND", 404), await CodeAsync(missing));
            // 存量（非共享）绑定不是身份不符时不能自动验证。
            var tenant = await rig.TenantAsync();
            var (site, _) = await rig.BrandAsync(tenant);
            var legacyDevice = $"global-legacy-{rig.Suffix}";
            await rig.DeviceAsync(node, legacyDevice);
            var legacy = await rig.BindingAsync(node, legacyDevice, platform, await rig.AccountAsync(platform), tenant, site, shared: false, qualified: true);
            Assert.Equal(("WEB_ANDROID_REVERIFY_UNSUPPORTED", 409), await CodeAsync(() => admin.Reverify(legacy, null, op, ct)));
        }
        finally { await DeleteOperatorEventsAsync(cs, op); }
    }

    private static async Task<(string, int)> CodeAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        return (error.Code, error.StatusCode);
    }

    /// <summary>账号列表的合计用量；改配额只在变化时写事件，范围校验 400、不存在 404；启用清除冷却；全局实绩把验证题单列。</summary>
    [AndroidWebNodeSqlFact]
    public async Task GlobalAccountsAndMetricsKeepVerificationApart()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var op = Guid.NewGuid();
        const string platform = "kimi";
        var node = await rig.NodeAsync();
        await ExecAsync(cs, "UPDATE collector_app_nodes SET web_protocol=2 WHERE node_id=@n;", ("@n", node));
        var device = $"metrics-{rig.Suffix}";
        await rig.DeviceAsync(node, device);
        var account = await rig.AccountAsync(platform);
        var binding = await rig.BindingAsync(node, device, platform, account, null, null, shared: true, qualified: false);
        var admin = Admin(rig);
        try
        {
            await Verifier(rig).RunOnceAsync(ct);
            var verification = await rig.Web().LeaseAsync(node, new(binding, device), ct);
            var action = new AndroidWebAction(binding, device, verification!.LeaseVersion);
            await rig.Web().AdvanceAsync(node, verification.TaskId, action, "intent", ct);
            await rig.Web().AdvanceAsync(node, verification.TaskId, action, "sent", ct);
            await rig.Web().ResultAsync(node, verification.TaskId, new AndroidWebResult(binding, device, verification.LeaseVersion,
                "metrics-" + verification.TaskId, "验证回答", [], "empty"), ct);
            var tenant = await rig.TenantAsync();
            var (site, prompt) = await rig.BrandAsync(tenant);
            await rig.RunAsync(tenant, site, prompt, platform);
            await rig.ResetClocksAsync();
            var formal = await rig.Web().LeaseAsync(node, new(binding, device), ct);
            await rig.FailAsync(node, binding, device, formal!);

            var row = Assert.Single(await admin.GlobalMetrics(ct), m => m.NodeId == node && m.DeviceId == device);
            Assert.Equal(new AndroidWebDeviceMetrics(node, device, platform, 1, 0, 0, 0, 0, 1, 1), row);
            var view = Assert.Single(await admin.Accounts(platform, ct), a => a.AccountId == account);
            Assert.Equal((2, 2, 1), (view.Leases1h, view.Leases24h, view.Bindings));
            Assert.Equal(("INVALID_WEB_ANDROID_CONFIG", 400), await CodeAsync(() => admin.Accounts("bing", ct)));

            var changed = await admin.UpdateAccount(account, new(HourlyQuota: 2, DailyQuota: 10, MinIntervalSeconds: 0), op, ct);
            Assert.Equal((2, 10, 0), (changed.HourlyQuota, changed.DailyQuota, changed.MinIntervalSeconds));
            await admin.UpdateAccount(account, new(HourlyQuota: 2), op, ct);
            Assert.Equal(1, await OperatorEventsAsync(cs, op, "web_account_changed"));
            foreach (var invalid in new AndroidWebAccountUpdate[] { new(HourlyQuota: 0), new(DailyQuota: 1), new(Status: "cooling"), new(MinIntervalSeconds: -1), new() })
                Assert.Equal(("INVALID_WEB_ANDROID_ACCOUNT", 400), await CodeAsync(() => admin.UpdateAccount(account, invalid, op, ct)));
            Assert.Equal(("WEB_ANDROID_ACCOUNT_NOT_FOUND", 404), await CodeAsync(() => admin.UpdateAccount(Guid.NewGuid(), new(HourlyQuota: 3), op, ct)));

            await ExecAsync(cs, """
                UPDATE collector_android_web_accounts SET status='cooling',cooldown_until=UTC_TIMESTAMP(6)+INTERVAL 1 HOUR,
                  status_changed_at=UTC_TIMESTAMP(6)-INTERVAL 1 DAY WHERE id=UUID_TO_BIN(@id);
                """, ("@id", account.ToString()));
            var stale = (await admin.Accounts(platform, ct)).Single(a => a.AccountId == account).StatusChangedAt;
            // 只改配额不动状态变化时间；改状态时状态变化时间更新为现在。
            Assert.Equal(stale, (await admin.UpdateAccount(account, new(HourlyQuota: 3), op, ct)).StatusChangedAt);
            var active = await admin.UpdateAccount(account, new(Status: "active"), op, ct);
            Assert.Equal(("active", (DateTime?)null), (active.Status, active.CooldownUntil));
            Assert.True(active.StatusChangedAt > stale.AddHours(23), "启用账号应刷新状态变化时间。");
            var disabled = await admin.UpdateAccount(account, new(Status: "disabled"), op, ct);
            Assert.Equal("disabled", disabled.Status);
            Assert.True(disabled.StatusChangedAt >= active.StatusChangedAt);
            Assert.Equal(4, await OperatorEventsAsync(cs, op, "web_account_changed"));
        }
        finally { await DeleteOperatorEventsAsync(cs, op); }
    }

    /// <summary>
    /// 按品牌：没有路由行视为开启；路由只有 on / off，旧值 pilot / qualification 当作 on 并清空候选设备，生效值变化才写事件；
    /// 登记绑定与提交验收 410；本品牌绑定列表只列共享绑定和本品牌的存量绑定，不列已撤回声明的。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task PerBrandRoutesAreOnOffAndNodeManagedEndpointsAreGone()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var op = Guid.NewGuid();
        var admin = Admin(rig);
        var tenant = await rig.TenantAsync();
        var (site, _) = await rig.BrandAsync(tenant);
        try
        {
            Assert.All((await admin.Availability(tenant, site, null, 1, ct)).Platforms, p => Assert.Equal("on", p.Mode));
            const string route = "SELECT CONCAT_WS('|',mode,candidate_devices IS NULL) FROM collector_android_web_routes WHERE site_id=UUID_TO_BIN(@s) AND platform_code=@p;";
            await admin.ConfigureRoute(tenant, site, "kimi", new("pilot", ["vm-a"]), ct, op);
            Assert.Equal("on|1", await AppCycleRunSqlTests.RowAsync(cs, route, ("@s", site.ToString()), ("@p", "kimi")));
            Assert.Equal(0, await OperatorEventsAsync(cs, op, "web_route_changed"));
            await admin.ConfigureRoute(tenant, site, "kimi", new("off", null), ct, op);
            await admin.ConfigureRoute(tenant, site, "kimi", new("off", null), ct, op);
            Assert.Equal(1, await OperatorEventsAsync(cs, op, "web_route_changed"));
            var off = Assert.Single((await admin.Availability(tenant, site, ["kimi"], 1, ct)).Platforms, p => p.PlatformCode == "kimi");
            Assert.Equal(("off", "route_off"), (off.Mode, off.QueueReason));
            await admin.ConfigureRoute(tenant, site, "kimi", new("qualification", ["vm-a"]), ct, op);
            Assert.Equal(("on|1", 2L), (await AppCycleRunSqlTests.RowAsync(cs, route, ("@s", site.ToString()), ("@p", "kimi")),
                await OperatorEventsAsync(cs, op, "web_route_changed")));
            // 存量试点行带候选设备：改为 on 清空候选设备，算一次变化。
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@t),UUID_TO_BIN(@s),'doubao','pilot',JSON_ARRAY('vm-a'),UTC_TIMESTAMP(6));
                """, ("@t", tenant.ToString()), ("@s", site.ToString()));
            await admin.ConfigureRoute(tenant, site, "doubao", new("on", null), ct, op);
            Assert.Equal(("on|1", 3L), (await AppCycleRunSqlTests.RowAsync(cs, route, ("@s", site.ToString()), ("@p", "doubao")),
                await OperatorEventsAsync(cs, op, "web_route_changed")));
            Assert.Equal(("INVALID_WEB_ANDROID_CONFIG", 400), await CodeAsync(() => admin.ConfigureRoute(tenant, site, "kimi", new("pilot_v2", null), ct, op)));
            // 旧口径不认识 on。
            Assert.Equal(400, (await CodeAsync(() => Admin(rig, shared: false).ConfigureRoute(tenant, site, "kimi", new("on", null), ct, op))).Item2);

            Assert.Equal(("WEB_BINDING_MANAGED_BY_NODE", 410), await CodeAsync(() => admin.SaveBinding(tenant, site, "kimi",
                new("node", "device", Package, Guid.NewGuid(), Contract, DateTimeOffset.UtcNow.AddMinutes(-1), true), ct)));
            Assert.Equal(("WEB_BINDING_MANAGED_BY_NODE", 410), await CodeAsync(() => admin.Qualify(tenant, site, Guid.NewGuid(),
                new(Guid.NewGuid(), Guid.NewGuid()), ct)));

            // 本品牌绑定列表：共享绑定和本品牌的存量绑定；别的品牌的存量绑定和已撤回声明的共享绑定不列出。
            var node = await rig.NodeAsync();
            var other = await rig.TenantAsync();
            var (otherSite, _) = await rig.BrandAsync(other);
            var devices = new[] { "shared", "own", "foreign", "withdrawn" }.Select(d => $"brand-{d}-{rig.Suffix}").ToArray();
            foreach (var d in devices) await rig.DeviceAsync(node, d);
            var shared = await rig.BindingAsync(node, devices[0], "qwen", await rig.AccountAsync("qwen"), null, null, shared: true, qualified: true);
            var own = await rig.BindingAsync(node, devices[1], "qwen", await rig.AccountAsync("qwen"), tenant, site, shared: false, qualified: true);
            await rig.BindingAsync(node, devices[2], "qwen", await rig.AccountAsync("qwen"), other, otherSite, shared: false, qualified: true);
            var withdrawn = await rig.BindingAsync(node, devices[3], "qwen", await rig.AccountAsync("qwen"), null, null, shared: true, qualified: true);
            await ExecAsync(cs, "UPDATE collector_android_web_bindings SET undeclared_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", withdrawn.ToString()));
            Assert.Equal(new[] { shared, own }.Order(), (await admin.Bindings(tenant, site, ct)).Select(b => b.BindingId).Order());
            Assert.All(await admin.Bindings(tenant, site, ct), b => Assert.StartsWith("test-", b.AccountAlias, StringComparison.Ordinal));

            // 按品牌的暂停 / 恢复：共享口径下 410（改用全局接口），不改绑定；旧口径照旧可用。
            const string state = "SELECT CONCAT_WS('|',enabled,session_state) FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);";
            await ExecAsync(cs, "UPDATE collector_android_web_bindings SET session_state='identity_mismatch' WHERE id=UUID_TO_BIN(@b);", ("@b", own.ToString()));
            Assert.Equal(("WEB_BINDING_MANAGED_BY_NODE", 410), await CodeAsync(() => admin.SetEnabled(tenant, site, own, false, ct)));
            Assert.Equal("1|identity_mismatch", await AppCycleRunSqlTests.RowAsync(cs, state, ("@b", own.ToString())));
            Assert.True(await Admin(rig, shared: false).SetEnabled(tenant, site, own, false, ct));
            Assert.Equal("0|unverified", await AppCycleRunSqlTests.RowAsync(cs, state, ("@b", own.ToString())));
        }
        finally { await DeleteOperatorEventsAsync(cs, op); }
    }

    /// <summary>
    /// 矩阵收录全部未吊销凭证的终端：只跑 App 的旧终端（没有网页绑定、没自报网页协议）也出现，7 个格子都是 collector_outdated；
    /// 停用的终端照实返回状态，失联时格子为 terminal_offline。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task MatrixListsAppOnlyAndDisabledTerminalsWithTheirReasons()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var appOnly = await rig.NodeAsync();
        var disabled = await rig.NodeAsync();
        var (appDevice, disabledDevice) = ($"app-only-{rig.Suffix}", $"disabled-{rig.Suffix}");
        await rig.Pool.BindAsync(appOnly, appDevice, "qwen");
        await rig.Pool.BindAsync(disabled, disabledDevice, "doubao");
        await ExecAsync(cs, """
            UPDATE collector_app_nodes SET last_seen_at=UTC_TIMESTAMP(6),web_protocol=NULL WHERE node_id=@a;
            UPDATE collector_app_nodes SET status='disabled',last_seen_at=NULL WHERE node_id=@d;
            """, ("@a", appOnly), ("@d", disabled));
        var matrix = await Admin(rig).Matrix(ct);

        var app = Assert.Single(matrix.Terminals, t => t.NodeId == appOnly);
        Assert.Equal(("active", true, (int?)null), (app.Status, app.Online, app.WebProtocol));
        var row = Assert.Single(app.Devices);
        Assert.Equal((appDevice, true), (row.DeviceId, row.Registered));
        Assert.Equal(AndroidWebRouting.Codes, row.Sites.Select(cell => cell.PlatformCode));
        Assert.All(row.Sites, cell => Assert.Equal(((AndroidWebGlobalBinding?)null, "collector_outdated"), (cell.Binding, cell.EmptyReason)));

        var off = Assert.Single(matrix.Terminals, t => t.NodeId == disabled);
        Assert.Equal(("disabled", false), (off.Status, off.Online));
        Assert.All(Assert.Single(off.Devices).Sites, cell => Assert.Equal("terminal_offline", cell.EmptyReason));
    }

    /// <summary>
    /// 安卓网页告警：绑定类告警不带品牌，以终端 / 设备 / 平台标识（共享绑定和存量绑定一样）；已撤回声明的绑定不告警；
    /// 正式检查的排队到期告警仍带品牌，验证题不出现；没有契约到期类告警（D13）。
    /// </summary>
    [AndroidWebNodeSqlFact]
    public async Task AlertsIdentifyBindingsByTerminalAndLeaveVerificationOut()
    {
        await using var rig = new Rig(ConnectionString());
        var cs = rig.Cs;
        var ct = CancellationToken.None;
        var node = await rig.NodeAsync();
        await ExecAsync(cs, "UPDATE collector_app_nodes SET web_protocol=2 WHERE node_id=@n;", ("@n", node));
        var tenant = await rig.TenantAsync();
        var (site, prompt) = await rig.BrandAsync(tenant);
        var devices = new[] { "shared", "legacy", "withdrawn", "verify" }.Select(d => $"alert-{d}-{rig.Suffix}").ToArray();
        foreach (var d in devices) await rig.DeviceAsync(node, d);
        var shared = await rig.BindingAsync(node, devices[0], "doubao", await rig.AccountAsync("doubao"), null, null, shared: true, qualified: false);
        var legacy = await rig.BindingAsync(node, devices[1], "ernie", await rig.AccountAsync("ernie"), tenant, site, shared: false, qualified: false);
        var withdrawn = await rig.BindingAsync(node, devices[2], "qwen", await rig.AccountAsync("qwen"), null, null, shared: true, qualified: false);
        var verify = await rig.BindingAsync(node, devices[3], "kimi", await rig.AccountAsync("kimi"), null, null, shared: true, qualified: false);
        AndroidWebProbe Probe(Guid binding, string device, string platform, string state)
            => new(binding, device, Package, "9", platform, Contract, DateTimeOffset.UtcNow, state);
        await rig.Web().ProbeAsync(node, Probe(shared, devices[0], "doubao", "login_required"), ct);
        await rig.Web().ProbeAsync(node, Probe(legacy, devices[1], "ernie", "identity_mismatch"), ct);
        await rig.Web().ProbeAsync(node, Probe(withdrawn, devices[2], "qwen", "login_required"), ct);
        await ExecAsync(cs, "UPDATE collector_android_web_bindings SET undeclared_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", withdrawn.ToString()));

        // 验证题和一条正式检查都排队到期未开始。
        await Verifier(rig).RunOnceAsync(ct);
        var verification = Assert.Single(await VerificationTasksAsync(cs, verify)).Split('|');
        var formal = await rig.RunAsync(tenant, site, prompt, "zhipu_qingyan");
        var formalCheck = await AppCycleRunSqlTests.RowAsync(cs, "SELECT BIN_TO_UUID(check_id) FROM collector_tasks WHERE run_id=UUID_TO_BIN(@r);",
            ("@r", formal.RunId.ToString()));
        await ExecAsync(cs, "UPDATE collector_tasks SET web_queue_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@a) OR run_id=UUID_TO_BIN(@r);",
            ("@a", verification[0]), ("@r", formal.RunId.ToString()));
        await rig.Web().ExpireAsync(ct);

        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync(ct);
        var alerts = await AndroidWebAlerts.Read(connection, ct);
        var mine = alerts.Where(a => a.NodeId == node && a.Kind == "binding").OrderBy(a => a.DeviceId, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            new AndroidWebAlert("binding", null, "ernie", devices[1], "identity_mismatch", legacy, "核对宿主节点和设备身份并恢复探测", node),
            new AndroidWebAlert("binding", null, "doubao", devices[0], "login_required", shared, "在原设备重新登录后探测", node),
        }.OrderBy(a => a.DeviceId, StringComparer.Ordinal), mine);
        Assert.DoesNotContain(alerts, a => a.ReferenceId == withdrawn);
        Assert.All(alerts.Where(a => a.Kind != "check"), a => Assert.Null(a.SiteId));
        var check = Assert.Single(alerts, a => a.ReferenceId == Guid.Parse(formalCheck));
        Assert.Equal(("check", (Guid?)site, "queue_expired", (string?)null), (check.Kind, check.SiteId, check.Reason, check.NodeId));
        Assert.DoesNotContain(alerts, a => a.ReferenceId == Guid.Parse(verification[4]));
        Assert.DoesNotContain(alerts, a => a.Reason is "expired" or "expires_within_24h");
    }
}
