using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 需要显式提供的隔离库：默认使用安卓网页测试库（库名以 jogeoai_android_web_test 开头，已执行 001–068）。
/// <paramref name="unmigrated"/> 的用例改用一个不含 collector_runtime_settings 表的库（库名含 _test）。未提供时跳过，跳过不算通过。
/// </summary>
public sealed class CollectorRuntimeSqlFactAttribute : FactAttribute
{
    internal const string Variable = AndroidWebNodeSqlFactAttribute.Variable;
    internal const string UnmigratedVariable = "JOGEOAI_COLLECTOR_RUNTIME_UNMIGRATED_TEST_CONNECTION";

    public CollectorRuntimeSqlFactAttribute(bool unmigrated = false)
    {
        var variable = unmigrated ? UnmigratedVariable : Variable;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = unmigrated
                ? $"需要未执行迁移 068 的独立测试库 {variable}（库名含 _test）。"
                : $"需要已执行 001–068 的独立测试库 {variable}（库名以 jogeoai_android_web_test 开头）。";
    }
}

/// <summary>
/// 采集端运行参数（迁移 068）在隔离库上的行为：迁移的建表、种子、CHECK、重放与回滚；参数的读写、并发保护、审计事件与缓存；
/// 未迁移时的退化；终端失联阈值与安卓网页新鲜度随参数变化：默认值下网页侧仍是 300 秒，终端失联是 max(配置值, 180)。
/// collector_runtime_settings 是全局单行表、迁移用例会执行 DDL，所以与其他 App / 安卓网页隔离库用例同一个集合（不并行），
/// 每个用例结束时把参数恢复为默认值并删除自己写入的审计事件。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectorRuntimeSettingsSqlTests
{
    internal const string Migration = "068_collector_runtime_settings.sql";
    internal const string Rollback = "rollback/068_collector_runtime_settings_rollback.sql";

    private static string ConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable(CollectorRuntimeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        return cs;
    }

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    private static async Task<string> ScalarAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => (await RowsAsync(cs, sql, args))[0][0] ?? "";

    /// <summary>按 mysql 客户端的方式逐条执行迁移文件（识别 DELIMITER）。</summary>
    internal static async Task RunFileAsync(string cs, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        var delimiter = ";";
        var statement = new StringBuilder();
        foreach (var raw in await File.ReadAllLinesAsync(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) continue;
            if (line.StartsWith("DELIMITER ", StringComparison.Ordinal)) { delimiter = line[10..].Trim(); continue; }
            statement.AppendLine(line);
            if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
            var sql = statement.ToString().TrimEnd();
            await using var command = new MySqlCommand(sql[..^delimiter.Length], connection);
            await command.ExecuteNonQueryAsync();
            statement.Clear();
        }
        Assert.Equal(0, statement.Length);
    }

    /// <summary>把参数恢复为默认值，并删除本用例操作人写入的审计事件。</summary>
    internal static async Task RestoreAsync(string cs, CollectorRuntimeSettingsStore store, Guid actor)
    {
        await store.SaveAsync(CollectorRuntimeSettings.DefaultHeartbeatIntervalSeconds, CollectorRuntimeSettings.DefaultWebProbeIntervalSeconds,
            null, actor);
        await ExecAsync(cs, "DELETE FROM collector_app_events WHERE event_kind = @kind AND actor = @actor;",
            ("@kind", CollectorRuntimeSettings.ChangedEventKind), ("@actor", $"operator:{actor:N}"));
    }

    private static Task<long> EventsAsync(string cs, Guid actor)
        => AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_app_events WHERE event_kind = @kind AND actor = @actor;",
            ("@kind", CollectorRuntimeSettings.ChangedEventKind), ("@actor", $"operator:{actor:N}"));

    [CollectorRuntimeSqlFact]
    public async Task Migration068SeedsOneRowRejectsOutOfRangeValuesReplaysAndRollsBack()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var store = new CollectorRuntimeSettingsStore(database);
        async Task<string> TablesAsync() => await ScalarAsync(cs,
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';");
        async Task<string> ColumnsAsync() => string.Join(",", (await RowsAsync(cs, """
            SELECT CONCAT(column_name, ':', data_type, ':', is_nullable) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes' AND column_name LIKE 'reported\_%' ORDER BY column_name;
            """)).Select(row => row[0]));
        async Task<string> RowAsync() => string.Join("|", (await RowsAsync(cs,
            "SELECT id, heartbeat_interval_seconds, web_probe_interval_seconds, updated_by IS NULL FROM collector_runtime_settings;"))
            .Select(row => string.Join(",", row)));
        try
        {
            // Start from a clean 067 state whatever an earlier run left behind, then apply.
            await RunFileAsync(cs, Rollback);
            Assert.Equal(("0", ""), (await TablesAsync(), await ColumnsAsync()));
            await RunFileAsync(cs, Migration);
            Assert.Equal("1", await TablesAsync());
            Assert.Equal("1,60,120,1", await RowAsync());
            Assert.Equal("reported_heartbeat_seconds:int:YES,reported_web_probe_seconds:int:YES", await ColumnsAsync());
            Assert.Equal("InnoDB|utf8mb4_0900_ai_ci", await AppCycleRunSqlTests.RowAsync(cs, """
                SELECT engine, table_collation FROM information_schema.tables
                WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';
                """));
            // Existing nodes keep NULL in the new columns.
            Assert.Equal("0", await ScalarAsync(cs,
                "SELECT COUNT(*) FROM collector_app_nodes WHERE reported_heartbeat_seconds IS NOT NULL OR reported_web_probe_seconds IS NOT NULL;"));

            // CHECK constraints refuse out-of-range values and a second row.
            foreach (var (sql, constraint) in new[]
            {
                ("UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 14 WHERE id = 1;", "ck_collector_runtime_settings_heartbeat"),
                ("UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 301 WHERE id = 1;", "ck_collector_runtime_settings_heartbeat"),
                ("UPDATE collector_runtime_settings SET web_probe_interval_seconds = 59 WHERE id = 1;", "ck_collector_runtime_settings_web_probe"),
                ("UPDATE collector_runtime_settings SET web_probe_interval_seconds = 301 WHERE id = 1;", "ck_collector_runtime_settings_web_probe"),
                ("INSERT INTO collector_runtime_settings (id, updated_at) VALUES (2, UTC_TIMESTAMP(6));", "ck_collector_runtime_settings_singleton"),
            })
            {
                var refused = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs, sql));
                Assert.Equal(3819, refused.Number);
                Assert.Contains(constraint, refused.Message, StringComparison.Ordinal);
            }
            // The boundaries themselves are accepted.
            await ExecAsync(cs, "UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 15, web_probe_interval_seconds = 60 WHERE id = 1;");
            await ExecAsync(cs, "UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 300, web_probe_interval_seconds = 300 WHERE id = 1;");

            // Replay keeps the administrator's values and leaves no helper procedure.
            await ExecAsync(cs, "UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 30, web_probe_interval_seconds = 90 WHERE id = 1;");
            await RunFileAsync(cs, Migration);
            Assert.Equal("1,30,90,1", await RowAsync());
            Assert.Equal("reported_heartbeat_seconds:int:YES,reported_web_probe_seconds:int:YES", await ColumnsAsync());
            Assert.Equal("0", await ScalarAsync(cs,
                "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = DATABASE() AND routine_name LIKE 'jogeoai\\_068\\_%';"));
            CollectorRuntimeSettingsStore.Invalidate(database);
            Assert.Equal(new CollectorRuntimeSettings(30, 90), await store.GetAsync());

            // Rollback drops the table and both columns; it is replayable. Reads fall back to the defaults although this
            // process already probed the table, and only the management calls answer 503.
            await RunFileAsync(cs, Rollback);
            await RunFileAsync(cs, Rollback);
            Assert.Equal(("0", ""), (await TablesAsync(), await ColumnsAsync()));
            CollectorRuntimeSettingsStore.Invalidate(database);
            Assert.Equal(CollectorRuntimeSettings.Default, await store.GetAsync());
            Assert.Equal((CollectorRuntimeSettings.SchemaNotMigratedCode, 503),
                Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.GetViewAsync())));
            Assert.Equal((CollectorRuntimeSettings.SchemaNotMigratedCode, 503),
                Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.SaveAsync(30, 90, null, Guid.NewGuid()))));
        }
        finally
        {
            // Every other case of this collection needs 068 with its default row.
            await RunFileAsync(cs, Migration);
            await ExecAsync(cs, "UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 60, web_probe_interval_seconds = 120, updated_by = NULL WHERE id = 1;");
            CollectorRuntimeSettingsStore.Invalidate(database);
        }
        Assert.Equal("1,60,120,1", await RowAsync());
    }

    [CollectorRuntimeSqlFact]
    public async Task SavingWritesOneAuditEventPerRealChangeAndRefusesStaleVersionsAndOutOfRangeValues()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var store = new CollectorRuntimeSettingsStore(database);
        ICollectorRuntimeSettings settings = store;
        var actor = Guid.NewGuid();
        await RestoreAsync(cs, store, actor);
        try
        {
            var initial = await settings.GetViewAsync();
            Assert.Equal(CollectorRuntimeSettings.Default, initial.Settings);
            Assert.NotNull(initial.UpdatedAt);
            Assert.Equal(CollectorRuntimeSettings.Default, await settings.GetAsync());

            // A real change: new values, the actor, a later timestamp, one event with the old and the new values.
            var saved = await settings.SaveAsync(30, 120, initial.UpdatedAt, actor);
            Assert.Equal((new CollectorRuntimeSettings(30, 120), actor), (saved.Settings, saved.UpdatedBy));
            Assert.Null(saved.UpdatedByName);
            Assert.True(saved.UpdatedAt > initial.UpdatedAt);
            // The same process sees the new values at once (its cache is invalidated by the save).
            Assert.Equal(new CollectorRuntimeSettings(30, 120), await settings.GetAsync());
            Assert.Equal(1, await EventsAsync(cs, actor));
            var first = (await RowsAsync(cs, """
                SELECT CAST(detail AS CHAR), node_id IS NULL, binding_id IS NULL, platform_code IS NULL, task_id IS NULL
                FROM collector_app_events WHERE event_kind = @kind AND actor = @actor;
                """, ("@kind", CollectorRuntimeSettings.ChangedEventKind), ("@actor", $"operator:{actor:N}")))[0];
            // The event belongs to no node, binding, platform or task.
            Assert.All(first[1..], value => Assert.Equal("1", value));
            var detail = JsonSerializer.Deserialize<JsonElement>(first[0]!);
            Assert.Equal((60, 30), (detail.GetProperty("heartbeatIntervalSeconds").GetProperty("from").GetInt32(),
                detail.GetProperty("heartbeatIntervalSeconds").GetProperty("to").GetInt32()));
            Assert.Equal((120, 120), (detail.GetProperty("webProbeIntervalSeconds").GetProperty("from").GetInt32(),
                detail.GetProperty("webProbeIntervalSeconds").GetProperty("to").GetInt32()));

            // A stale expectedUpdatedAt is refused: nothing is written and no event is added.
            var conflict = await Assert.ThrowsAsync<CollectorStoreException>(() => settings.SaveAsync(45, 150, initial.UpdatedAt, actor));
            Assert.Equal((CollectorRuntimeSettings.VersionConflictCode, 409), Code(conflict));
            var afterConflict = await settings.GetViewAsync();
            Assert.Equal((saved.Settings, saved.UpdatedAt), (afterConflict.Settings, afterConflict.UpdatedAt));
            Assert.Equal(1, await EventsAsync(cs, actor));

            // Re-sending the current values changes nothing: same timestamp, same modifier, no event.
            var other = Guid.NewGuid();
            var same = await settings.SaveAsync(30, 120, saved.UpdatedAt, other);
            Assert.Equal((saved.UpdatedAt, actor), (same.UpdatedAt, same.UpdatedBy));
            Assert.Equal((1L, 0L), (await EventsAsync(cs, actor), await EventsAsync(cs, other)));

            // Out-of-range values are refused before any write.
            foreach (var (heartbeat, probe) in new[] { (14, 120), (301, 120), (60, 59), (60, 301), (0, 0) })
                Assert.Equal((CollectorRuntimeSettings.InvalidCode, 400),
                    Code(await Assert.ThrowsAsync<CollectorStoreException>(() => settings.SaveAsync(heartbeat, probe, null, actor))));
            Assert.Equal(saved.UpdatedAt, (await settings.GetViewAsync()).UpdatedAt);
            Assert.Equal(1, await EventsAsync(cs, actor));

            // Changing only the probe interval (no expectedUpdatedAt) records the previous values of both parameters.
            var probeOnly = await settings.SaveAsync(30, 300, null, actor);
            Assert.Equal(new CollectorRuntimeSettings(30, 300), probeOnly.Settings);
            Assert.Equal(2, await EventsAsync(cs, actor));
            var second = JsonSerializer.Deserialize<JsonElement>(await ScalarAsync(cs, """
                SELECT CAST(detail AS CHAR) FROM collector_app_events WHERE event_kind = @kind AND actor = @actor ORDER BY occurred_at DESC LIMIT 1;
                """, ("@kind", CollectorRuntimeSettings.ChangedEventKind), ("@actor", $"operator:{actor:N}")));
            Assert.Equal((30, 30, 120, 300), (second.GetProperty("heartbeatIntervalSeconds").GetProperty("from").GetInt32(),
                second.GetProperty("heartbeatIntervalSeconds").GetProperty("to").GetInt32(),
                second.GetProperty("webProbeIntervalSeconds").GetProperty("from").GetInt32(),
                second.GetProperty("webProbeIntervalSeconds").GetProperty("to").GetInt32()));

            // Another process's change is seen only after the 30-second cache expires (here: after an explicit invalidation);
            // the management view and the uncached read see it at once.
            Assert.Equal(new CollectorRuntimeSettings(30, 300), await settings.GetAsync());
            await ExecAsync(cs, "UPDATE collector_runtime_settings SET heartbeat_interval_seconds = 200 WHERE id = 1;");
            Assert.Equal(new CollectorRuntimeSettings(30, 300), await settings.GetAsync());
            Assert.Equal(new CollectorRuntimeSettings(200, 300), (await settings.GetViewAsync()).Settings);
            await using (var connection = new MySqlConnection(cs))
            {
                await connection.OpenAsync();
                Assert.Equal(new CollectorRuntimeSettings(200, 300), await CollectorRuntimeSettingsStore.ReadAsync(connection, null, default));
            }
            CollectorRuntimeSettingsStore.Invalidate(database);
            Assert.Equal(new CollectorRuntimeSettings(200, 300), await settings.GetAsync());
        }
        finally { await RestoreAsync(cs, store, actor); }
        Assert.Equal(0, await EventsAsync(cs, actor));
    }

    [CollectorRuntimeSqlFact(unmigrated: true)]
    public async Task WithoutMigration068ReadsUseTheDefaultsAndOnlyTheManagementCallsAnswer503()
    {
        var cs = Environment.GetEnvironmentVariable(CollectorRuntimeSqlFactAttribute.UnmigratedVariable)!;
        Assert.Contains("_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        Assert.Equal("0", await ScalarAsync(cs,
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';"));
        var database = new MySqlDatabase(cs);
        ICollectorRuntimeSettings settings = new CollectorRuntimeSettingsStore(database);
        // Twice: the second read is served from the cache, the answer is the same.
        Assert.Equal(CollectorRuntimeSettings.Default, await settings.GetAsync());
        Assert.Equal(CollectorRuntimeSettings.Default, await settings.GetAsync());
        await using (var connection = new MySqlConnection(cs))
        {
            await connection.OpenAsync();
            Assert.Equal(CollectorRuntimeSettings.Default, await CollectorRuntimeSettingsStore.ReadAsync(connection, null, default));
            Assert.Equal(AndroidWebFreshness.Default,
                (await CollectorRuntimeSettingsStore.CurrentAsync(database, connection, null, default)).WebFreshness);
        }
        Assert.Equal((CollectorRuntimeSettings.SchemaNotMigratedCode, 503),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => settings.GetViewAsync())));
        Assert.Equal((CollectorRuntimeSettings.SchemaNotMigratedCode, 503),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => settings.SaveAsync(30, 120, null, Guid.NewGuid()))));
        // An out-of-range value is a 400 even there: the range is checked before the schema.
        Assert.Equal((CollectorRuntimeSettings.InvalidCode, 400),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => settings.SaveAsync(10, 120, null, Guid.NewGuid()))));
        Assert.Equal("0", await ScalarAsync(cs,
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';"));
    }

    [CollectorRuntimeSqlFact]
    public async Task TerminalStaleThresholdIsTheLargerOfTheConfiguredValueAndThreeHeartbeats()
    {
        var cs = ConnectionString();
        var pool = new AppLeaseSqlTests.Pool(cs);
        var settings = new CollectorRuntimeSettingsStore(pool.Database);
        var actor = Guid.NewGuid();
        await RestoreAsync(cs, settings, actor);
        var (node, _) = await pool.NodeAsync("runtime-stale");
        try
        {
            await pool.BindAsync(node, "A", "doubao", approve: false);
            var store = pool.Store();
            var configured = AppSiteTargetsSqlTests.OpenFor();
            configured.Value.TerminalStaleSeconds = 660;
            var local = new AppCollectorPoolStore(pool.Database, configured);

            // Terminal detail, terminal list and emulator list share the threshold: the three always agree.
            async Task<bool> OnlineAsync(AppCollectorPoolStore target, int secondsAgo)
            {
                await pool.ExecAsync("""
                    UPDATE collector_app_nodes SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL @s SECOND WHERE node_id = @node;
                    UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL @s SECOND WHERE node_id = @node;
                    """, ("@s", secondsAgo), ("@node", node));
                var detail = await target.GetNodeAsync(node);
                var listed = Assert.Single(await target.ListNodesAsync(), n => n.NodeId == node);
                var device = Assert.Single(await target.ListDevicesAsync(node, null));
                var online = detail.State == AppTerminalState.Online;
                Assert.Equal(online ? AppTerminalState.Online : AppTerminalState.Offline, detail.State);
                Assert.Equal((detail.State, detail.OnlineDevices), (listed.State, listed.OnlineDevices));
                Assert.Equal((detail.State, online ? AppDeviceState.Online : AppDeviceState.Unknown), (device.TerminalState, device.State));
                Assert.Equal(online ? 1 : 0, detail.OnlineDevices);
                return online;
            }

            // Defaults (60 s): exactly the configured threshold, 180 s by default and 660 s on the local machine.
            Assert.True(await OnlineAsync(store, 120));
            Assert.False(await OnlineAsync(store, 240));
            Assert.True(await OnlineAsync(local, 600));
            Assert.False(await OnlineAsync(local, 720));

            // A shorter heartbeat never detects a lost terminal sooner than today.
            await settings.SaveAsync(15, 120, null, actor);
            Assert.True(await OnlineAsync(store, 120));
            Assert.False(await OnlineAsync(store, 240));
            Assert.True(await OnlineAsync(local, 600));
            Assert.False(await OnlineAsync(local, 720));

            // 300 s heartbeat: 900 s for both configurations. The web probe interval plays no part.
            await settings.SaveAsync(300, 60, null, actor);
            Assert.True(await OnlineAsync(store, 240));
            Assert.True(await OnlineAsync(store, 840));
            Assert.False(await OnlineAsync(store, 960));
            Assert.True(await OnlineAsync(local, 840));
            Assert.False(await OnlineAsync(local, 960));

            // 100 s heartbeat: 300 s replaces the default 180 s, the configured 660 s stays.
            await settings.SaveAsync(100, 300, null, actor);
            Assert.True(await OnlineAsync(store, 240));
            Assert.False(await OnlineAsync(store, 360));
            Assert.True(await OnlineAsync(local, 600));
            Assert.False(await OnlineAsync(local, 720));
        }
        finally
        {
            await RestoreAsync(cs, settings, actor);
            await ExecAsync(cs, """
                DELETE FROM collector_app_events WHERE node_id=@n;
                DELETE FROM collector_app_bindings WHERE node_id=@n;
                DELETE FROM collector_app_devices WHERE node_id=@n;
                DELETE FROM collector_app_nodes WHERE node_id=@n;
                """, ("@n", node));
        }
    }

    [CollectorRuntimeSqlFact]
    public async Task AndroidWebFreshnessFollowsTheIntervalsAndKeepsDeviceAndProbeApart()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var settings = new CollectorRuntimeSettingsStore(database);
        var actor = Guid.NewGuid();
        await RestoreAsync(cs, settings, actor);
        var queue = Options.Create(new AndroidWebQueueOptions());
        var management = new ManagementStore(database);
        var runs = new DomesticCollectorStore(database, queue);
        var nodeStore = new AndroidWebNodeStore(database, queue);
        var admin = new AndroidWebAdminStore(database, queue);
        // 迁移 070 之后按品牌登记绑定、配置单机验收路由和提交验收只在旧口径（共享绑定开关关闭）下可用；本用例用旧口径布置存量绑定。
        var legacyAdmin = new AndroidWebAdminStore(database, Options.Create(new AndroidWebQueueOptions { SharedBindings = new() { Enabled = false } }));
        var ct = CancellationToken.None;
        var pool = new AppLeaseSqlTests.Pool(cs);
        var tenant = await SeedTenantAsync(cs);
        var (node, _) = await pool.NodeAsync("runtime-web");
        const string device = "runtime-web-device";
        const string platform = "ernie";
        try
        {
            var site = (await management.CreateBrandAsync(tenant, new BrandWrite("运行参数新鲜度",
                $"{Guid.NewGuid():N}.example", Description: "测试安卓网页新鲜度阈值。"))).SiteId;
            var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("请说明这个测试品牌的服务。", "zh-CN"));
            var account = Guid.NewGuid();
            await ExecAsync(cs, """
                UPDATE collector_app_nodes SET activated_at=UTC_TIMESTAMP(6) WHERE node_id=@node;
                INSERT INTO collector_session_profiles(id,tenant_id,platform_code,region,label,created_at,updated_at)
                VALUES(UUID_TO_BIN(@account),UUID_TO_BIN(@tenant),@platform,'cn','qa-runtime',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@node", node), ("@tenant", tenant.ToString()), ("@account", account.ToString()), ("@platform", platform));
            var binding = (await legacyAdmin.SaveBinding(tenant, site, platform, new(node, device, "com.android.browser", account,
                "test-v1", DateTimeOffset.UtcNow.AddMinutes(-1), true), ct)).BindingId;
            AndroidWebProbe Probe(int secondsAgo) => new(binding, device, "com.android.browser", "9", platform, "test-v1",
                DateTimeOffset.UtcNow.AddSeconds(-secondsAgo), "ready");
            Assert.Equal("accepted", await nodeStore.ProbeAsync(node, Probe(0), ct));
            await legacyAdmin.ConfigureRoute(tenant, site, platform, new("qualification", [device]), ct);
            var run = await runs.CreateRunAsync(new(tenant, site, [prompt.PromptId], [new(platform, $"{platform}.consumer_web")],
                Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            // The admin list reports 'ready' only for a qualified binding; qualification itself is not what this case is about.
            await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));

            // Time moves by rewriting the two timestamps the freshness rules read.
            Task AgeAsync(int deviceSeconds, int probeSeconds) => ExecAsync(cs, """
                UPDATE collector_app_devices SET last_reported_at=UTC_TIMESTAMP(6)-INTERVAL @device SECOND WHERE node_id=@node AND device_id=@dev;
                UPDATE collector_android_web_bindings SET observed_at=UTC_TIMESTAMP(6)-INTERVAL @probe SECOND WHERE id=UUID_TO_BIN(@b);
                """, ("@device", deviceSeconds), ("@probe", probeSeconds), ("@node", node), ("@dev", device), ("@b", binding.ToString()));

            // Every reader of the two thresholds, without consuming the queued task:
            // capacity snapshot reason, management availability, check wait reason, binding list state, qualification precondition.
            async Task<(string Slot, int Available, string? Queue, string? Wait, string State, string Qualify)> ReadAsync()
            {
                string slot;
                await using (var connection = new MySqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var tx = await connection.BeginTransactionAsync();
                    var fresh = (await CollectorRuntimeSettingsStore.CurrentAsync(database, connection, tx, ct)).WebFreshness;
                    var forecast = await AndroidWebRouting.Load(connection, tx, tenant, ct, fresh, includeQueuedForecast: false);
                    slot = Assert.Single(forecast.Slots, s => s.SiteId == site && s.Platform == platform).Reason;
                }
                var availability = Assert.Single((await admin.Availability(tenant, site, [platform], 1, ct)).Platforms, p => p.PlatformCode == platform);
                var wait = Assert.Single((await runs.GetChecksAsync(tenant, run.RunId, null, 10, null, ct)).Items).WebProgress!.WaitReason;
                var state = Assert.Single(await admin.Bindings(tenant, site, ct), b => b.BindingId == binding).State;
                var qualify = (await Assert.ThrowsAsync<CollectorStoreException>(() =>
                    legacyAdmin.Qualify(tenant, site, binding, new(Guid.NewGuid(), Guid.NewGuid()), ct))).Code;
                return (slot, availability.AvailableBindings, availability.QueueReason, wait, state, qualify);
            }
            Task<AndroidWebLease?> LeaseAsync() => nodeStore.LeaseAsync(node, new(binding, device), ct);

            // The qualification precondition reads the probe only: it never depended on the device row.
            var ready = ("ready", 1, (string?)null, (string?)"queued", "ready", "WEB_ANDROID_EVIDENCE_REQUIRED");
            var deviceStale = ("device_offline", 0, (string?)"binding_unavailable", (string?)"binding_unavailable", "unverified", "WEB_ANDROID_EVIDENCE_REQUIRED");
            var probeStale = ("probe_expired", 0, (string?)"binding_unavailable", (string?)"binding_unavailable", "unverified", "WEB_ANDROID_PROBE_REQUIRED");

            // 60 / 120 (defaults): both windows are the former 5 minutes.
            await AgeAsync(240, 240);
            Assert.Equal(ready, await ReadAsync());
            await AgeAsync(360, 240);
            Assert.Equal(deviceStale, await ReadAsync());
            Assert.Null(await LeaseAsync());
            await AgeAsync(240, 360);
            Assert.Equal(probeStale, await ReadAsync());
            Assert.Null(await LeaseAsync());
            await AgeAsync(600, 600);
            Assert.Null(await LeaseAsync());
            // A probe observed 10 minutes ago is outside the acceptance window.
            await AgeAsync(240, 1200);
            Assert.Equal("stale", await nodeStore.ProbeAsync(node, Probe(600), ct));

            // Heartbeat 300 s only: the device window grows to 15 minutes, the probe window stays at 5.
            await settings.SaveAsync(300, 120, null, actor);
            await AgeAsync(600, 240);
            Assert.Equal(ready, await ReadAsync());
            await AgeAsync(240, 600);
            Assert.Equal(probeStale, await ReadAsync());
            Assert.Null(await LeaseAsync());
            await AgeAsync(240, 1200);
            Assert.Equal("stale", await nodeStore.ProbeAsync(node, Probe(600), ct));

            // Web probe 300 s only: the probe window grows to 15 minutes, the device window stays at 5.
            await settings.SaveAsync(60, 300, null, actor);
            await AgeAsync(240, 600);
            Assert.Equal(ready, await ReadAsync());
            await AgeAsync(600, 240);
            Assert.Equal(deviceStale, await ReadAsync());
            Assert.Null(await LeaseAsync());
            // The probe acceptance window follows the probe interval: the same 10-minute-old observation is now accepted,
            // a 16-minute-old one is not.
            await AgeAsync(240, 1200);
            Assert.Equal("stale", await nodeStore.ProbeAsync(node, Probe(960), ct));
            Assert.Equal("accepted", await nodeStore.ProbeAsync(node, Probe(600), ct));

            // Both 300 s: a probe between 5 and 15 minutes old is still dispatchable; past 15 minutes it is not.
            await settings.SaveAsync(300, 300, null, actor);
            await AgeAsync(960, 600);
            Assert.Equal("device_offline", (await ReadAsync()).Slot);
            Assert.Null(await LeaseAsync());
            await AgeAsync(600, 960);
            Assert.Equal(probeStale, await ReadAsync());
            Assert.Null(await LeaseAsync());
            await AgeAsync(600, 600);
            Assert.Equal(ready, await ReadAsync());
            var lease = Assert.IsType<AndroidWebLease>(await LeaseAsync());
            Assert.Equal((binding, device, platform), (lease.BindingId, lease.DeviceId, lease.PlatformCode));
        }
        finally
        {
            await RestoreAsync(cs, settings, actor);
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                DELETE FROM collector_app_events WHERE node_id=@n;
                DELETE FROM collector_app_bindings WHERE node_id=@n;
                DELETE FROM collector_app_devices WHERE node_id=@n;
                DELETE FROM collector_app_nodes WHERE node_id=@n;
                """, ("@n", node));
            // collector_session_health_events is append-only: a tenant that wrote one cannot be removed.
            if (await pool.CountAsync("SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())) == 0)
                await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }
}
