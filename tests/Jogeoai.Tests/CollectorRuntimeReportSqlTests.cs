using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 采集接口上的运行参数（迁移 068 的设计第 3 节）在隔离库上的行为：激活、App 绑定上报下发 runtime；
/// 终端自报的心跳间隔写入终端行，缺这两列时跳过写入、不报错；已登记的模拟器在超配额的终端上也不被 App 上报拒绝；
/// 终端视图的设备数和调低设备上限时的下限与配额同一口径（App 绑定的设备 ∪ 设备行）。
/// 安卓网页采集已于 2026-12-11 下线，网页终端在线心跳的用例随之删除。
/// 与其他 App 隔离库用例同一个集合（不并行）。每个用例只用自己新建的终端和租户，结束时把参数恢复为默认值、
/// 删除自己写入的行和审计事件；缺列和回滚 068 的两个用例在结束时重放迁移 068，把表和两列加回。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectorRuntimeReportSqlTests
{
    private const string Ip = "192.0.2.68";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly CollectorRuntimeIntervals Defaults = new(60, 120);

    private static string ConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable(CollectorRuntimeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        return cs;
    }

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    private static AppTerminalReport Terminal(long? heartbeat = null, long? probe = null)
        => new(Guid.NewGuid().ToString("N"), 5) { HeartbeatIntervalSeconds = heartbeat, WebProbeIntervalSeconds = probe };

    /// <summary>一个用例：自己的终端池和操作人；结束时恢复默认参数，删除新写入的事件和本用例终端名下的全部行。</summary>
    private static async Task RunAsync(Func<string, AppLeaseSqlTests.Pool, CollectorRuntimeSettingsStore, Guid, Task> body)
    {
        var cs = ConnectionString();
        var pool = new AppLeaseSqlTests.Pool(cs);
        var settings = new CollectorRuntimeSettingsStore(pool.Database);
        var actor = Guid.NewGuid();
        await CollectorRuntimeSettingsSqlTests.RestoreAsync(cs, settings, actor);
        var eventsBefore = (await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM collector_app_events;")).Select(row => row[0]!).ToHashSet();
        try { await body(cs, pool, settings, actor); }
        finally
        {
            await CollectorRuntimeSettingsSqlTests.RestoreAsync(cs, settings, actor);
            await pool.CleanAsync(eventsBefore, [], []);
        }
    }

    // reported_heartbeat_seconds | reported_web_probe_seconds, "∅" for NULL.
    private static Task<string> ReportedAsync(AppLeaseSqlTests.Pool pool, string node)
        => pool.RowAsync("SELECT reported_heartbeat_seconds, reported_web_probe_seconds FROM collector_app_nodes WHERE node_id = @n;", ("@n", node));

    [CollectorRuntimeSqlFact]
    public Task AppReportAndActivationCarryTheRuntimeAndTheReportRecordsTheSelfReportedHeartbeat() => RunAsync(async (cs, pool, settings, actor) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("runtime-report");
        var binding = new AppBindingReport("A", "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok");
        Task<AppBindingReportResult> Report(AppTerminalReport? terminal)
            => store.ReportBindingsAsync(new AppBindingReportCommand(node, "rev", [binding], Ip, terminal));

        // An old collector: no terminal block. The response carries the defaults, nothing is recorded.
        var legacy = await Report(null);
        Assert.Equal((Defaults, false), (legacy.Runtime, legacy.TerminalAccepted));
        Assert.Single(legacy.Bindings);
        Assert.Equal("∅|∅", await ReportedAsync(pool, node));
        var view = await store.GetNodeAsync(node);
        Assert.Equal((null, null), (view.ReportedHeartbeatSeconds, view.ReportedWebProbeSeconds));

        // The self-reported heartbeat is stored; an App report never records the web probe interval.
        var reported = await Report(Terminal(30, 90));
        Assert.True(reported.TerminalAccepted);
        Assert.Equal("30|∅", await ReportedAsync(pool, node));
        view = await store.GetNodeAsync(node);
        Assert.Equal((30, null), (view.ReportedHeartbeatSeconds, view.ReportedWebProbeSeconds));
        var listed = Assert.Single(await store.ListNodesAsync(), n => n.NodeId == node);
        Assert.Equal((30, null), (listed.ReportedHeartbeatSeconds, listed.ReportedWebProbeSeconds));
        // The value is what the terminal says, not restricted to the range an administrator may configure.
        Assert.True((await Report(Terminal(1))).TerminalAccepted);
        Assert.Equal("1|∅", await ReportedAsync(pool, node));
        Assert.True((await Report(Terminal(86_400))).TerminalAccepted);
        Assert.Equal("86400|∅", await ReportedAsync(pool, node));

        // An invalid value is recorded as empty; the rest of the report is processed as usual.
        foreach (var invalid in new long[] { 0, -1, 86_401, long.MaxValue })
        {
            await Report(Terminal(45));
            var result = await Report(Terminal(invalid));
            Assert.True(result.TerminalAccepted);
            Assert.Single(result.Bindings);
            Assert.Equal("∅|∅", await ReportedAsync(pool, node));
        }
        // A report without the value clears what an earlier report said.
        await Report(Terminal(45));
        Assert.Equal("45|∅", await ReportedAsync(pool, node));
        await Report(new AppTerminalReport(Guid.NewGuid().ToString("N"), 6));
        Assert.Equal("∅|∅", await ReportedAsync(pool, node));

        // A saved change is in the next response of the report and of an activation.
        await settings.SaveAsync(30, 90, null, actor);
        var changed = new CollectorRuntimeIntervals(30, 90);
        Assert.Equal(changed, (await Report(Terminal(30))).Runtime);
        var issued = await store.EnrollNodeAsync(new($"终端-{Guid.NewGuid():N}"), actor);
        pool.Track(issued.NodeId);
        var activated = await store.ActivateNodeAsync(new(issued.Code, "install-0123456789", "mac-mini", "rev"), Ip);
        Assert.Equal((issued.NodeId, changed), (activated.NodeId, activated.Runtime));

        await CollectorRuntimeSettingsSqlTests.RestoreAsync(cs, settings, actor);
        Assert.Equal(Defaults, (await Report(null)).Runtime);
    });

    [CollectorRuntimeSqlFact]
    public Task EmulatorsAlreadyRegisteredAreNeverRefusedOnATerminalThatIsOverItsQuota() => RunAsync(async (cs, pool, _, _) =>
    {
        var app = pool.Store();
        var (node, _) = await pool.NodeAsync("runtime-over-quota", defaultDeviceCap: true);
        var suffix = Guid.NewGuid().ToString("N");
        AppBindingReport Binding(string device, string platform)
            => new(device, platform, $"{platform}-{device}-{suffix}", $"pkg.{platform}", "1.0", "1.0", "15", "ok");

        // Four emulators under the default quota of 4: A1 has an App binding; W1, W2 and W3 only have device rows (written
        // directly, like the rows the retired Android web heartbeat and binding registration left behind).
        Assert.Empty((await app.ReportBindingsAsync(new(node, "app-rev", [Binding("A1", "doubao")], Ip))).Rejected);
        await ExecAsync(cs, """
            INSERT INTO collector_app_devices(node_id,device_id,online,status_changed_at,last_reported_at,created_at,updated_at)
            VALUES(@n,'W1',FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
                  (@n,'W2',FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
                  (@n,'W3',FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@n", node));
        // All four hold a place, whichever side registered them: the terminal view says 4, and the administrator cannot lower
        // the quota below that (3 would have been accepted when only the emulator with an App binding was counted).
        Assert.Equal((4, 1), ((await app.GetNodeAsync(node)).Devices, (await app.GetNodeAsync(node)).Bindings));
        Assert.Equal(("APP_NODE_MAX_DEVICES_BELOW_REGISTERED", 409), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => app.SetNodeMaxDevicesAsync(node, 3, null))));
        // The quota is then below what is registered (written directly, like the other fixture knobs).
        await ExecAsync(cs, "UPDATE collector_app_nodes SET max_devices = 2 WHERE node_id = @n;", ("@n", node));

        // The App report: the existing binding, another platform on the same emulator and the first binding on an emulator
        // that so far only had a device row are accepted; a new emulator is refused. The same report again answers the same.
        for (var round = 0; round < 2; round++)
        {
            var reported = await app.ReportBindingsAsync(new(node, "app-rev",
                [Binding("A1", "doubao"), Binding("A1", "deepseek"), Binding("W3", "doubao"), Binding("N2", "doubao")], Ip));
            Assert.Equal(["A1|doubao", "A1|deepseek", "W3|doubao"], reported.Bindings.Select(b => $"{b.DeviceId}|{b.PlatformCode}"));
            var rejected = Assert.Single(reported.Rejected);
            Assert.Equal(("N2", AppPoolRules.DeviceLimitExceededCode), (rejected.DeviceId, rejected.Code));
        }
        Assert.Equal("A1,W1,W2,W3", string.Join(",", (await RowsAsync(cs,
            "SELECT device_id FROM collector_app_devices WHERE node_id = @n ORDER BY device_id;", ("@n", node))).Select(row => row[0])));
        Assert.Equal(3, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_bindings WHERE node_id = @n;", ("@n", node)));
    });

    [CollectorRuntimeSqlFact]
    public Task WithoutTheTwoNodeColumnsReportsWorkAndTheIntervalsAreNotRecorded() => RunAsync(async (cs, pool, settings, actor) =>
    {
        async Task<string> ColumnsAsync() => (await RowsAsync(cs, """
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes' AND column_name LIKE 'reported\_%';
            """))[0][0]!;
        var app = pool.Store();
        var (node, _) = await pool.NodeAsync("runtime-columns");
        var binding = new AppBindingReport("A", "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok");
        Assert.Equal("2", await ColumnsAsync());
        try
        {
            // The state AppChannelMigrationTests leaves behind: 049's node table recreated, the settings table still there.
            await ExecAsync(cs, "ALTER TABLE collector_app_nodes DROP COLUMN reported_heartbeat_seconds, DROP COLUMN reported_web_probe_seconds;");
            Assert.Equal("0", await ColumnsAsync());
            Assert.Equal("1", (await RowsAsync(cs, """
                SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';
                """))[0][0]);

            // The settings table is still read: the runtime that goes out is the configured one.
            await settings.SaveAsync(30, 90, null, actor);
            var changed = new CollectorRuntimeIntervals(30, 90);
            var reported = await app.ReportBindingsAsync(new AppBindingReportCommand(node, "app-rev", [binding], Ip, Terminal(30, 90)));
            Assert.Equal((changed, true, 1), (reported.Runtime, reported.TerminalAccepted, reported.Bindings.Count));

            // The terminal views answer with empty interval fields instead of failing.
            var view = await app.GetNodeAsync(node);
            Assert.Equal((AppTerminalState.Online, null, null), (view.State, view.ReportedHeartbeatSeconds, view.ReportedWebProbeSeconds));
            var listed = Assert.Single(await app.ListNodesAsync(), n => n.NodeId == node);
            Assert.Equal((null, null), (listed.ReportedHeartbeatSeconds, listed.ReportedWebProbeSeconds));
        }
        finally
        {
            // Every other case of this collection needs 068 with both columns.
            await CollectorRuntimeSettingsSqlTests.RunFileAsync(cs, CollectorRuntimeSettingsSqlTests.Migration);
        }
        Assert.Equal("2", await ColumnsAsync());
        // With the columns back the same report records the heartbeat again (an App report never records the web probe interval).
        await app.ReportBindingsAsync(new AppBindingReportCommand(node, "app-rev", [binding], Ip, Terminal(30, 90)));
        Assert.Equal("30|∅", await ReportedAsync(pool, node));
    });

    // The acceptance item "without migration 068 the collector endpoints work and answer the default intervals", on a
    // database that has everything else (001–067): neither the settings table nor the two terminal columns exist.
    [CollectorRuntimeSqlFact]
    public Task WithoutMigration068EveryCollectorCallWorksAndAnswersTheDefaultIntervals() => RunAsync(async (cs, pool, settings, actor) =>
    {
        async Task<string> ObjectsAsync() => (await RowsAsync(cs, """
            SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings')
                 + (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes'
                      AND column_name LIKE 'reported\_%');
            """))[0][0]!;
        var app = pool.Store();
        var (node, _) = await pool.NodeAsync("runtime-no-068", defaultDeviceCap: true);
        var binding = new AppBindingReport("A", "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok");
        // Configured values that must not survive the rollback, in the table or in this process's cache.
        await settings.SaveAsync(30, 90, null, actor);
        Assert.Equal(new CollectorRuntimeIntervals(30, 90), (await settings.GetAsync()).ToRuntime());
        try
        {
            await CollectorRuntimeSettingsSqlTests.RunFileAsync(cs, CollectorRuntimeSettingsSqlTests.Rollback);
            CollectorRuntimeSettingsStore.Invalidate(pool.Database);
            Assert.Equal("0", await ObjectsAsync());

            Assert.Equal(Defaults, (await settings.GetAsync()).ToRuntime());
            var reported = await app.ReportBindingsAsync(new AppBindingReportCommand(node, "app-rev", [binding], Ip, Terminal(30, 90)));
            Assert.Equal((Defaults, true, 1, 0), (reported.Runtime, reported.TerminalAccepted, reported.Bindings.Count, reported.Rejected.Count));
            var view = await app.GetNodeAsync(node);
            Assert.Equal((AppTerminalState.Online, null, null), (view.State, view.ReportedHeartbeatSeconds, view.ReportedWebProbeSeconds));
            var issued = await app.EnrollNodeAsync(new($"终端-{Guid.NewGuid():N}"), actor);
            pool.Track(issued.NodeId);
            Assert.Equal(Defaults, (await app.ActivateNodeAsync(new(issued.Code, "install-0123456789", "mac-mini", "rev"), Ip)).Runtime);
            // Only the management calls answer 503.
            Assert.Equal((CollectorRuntimeSettings.SchemaNotMigratedCode, 503),
                Code(await Assert.ThrowsAsync<CollectorStoreException>(() => settings.GetViewAsync())));
        }
        finally
        {
            // Every other case of this collection needs 068 with its default row; RunAsync restores the values after this.
            await CollectorRuntimeSettingsSqlTests.RunFileAsync(cs, CollectorRuntimeSettingsSqlTests.Migration);
            CollectorRuntimeSettingsStore.Invalidate(pool.Database);
        }
        Assert.Equal("3", await ObjectsAsync());
        Assert.Equal(Defaults, (await settings.GetAsync()).ToRuntime());
    });
}
