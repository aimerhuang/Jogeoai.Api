using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppLeaseSqlTests;

namespace Jogeoai.Tests;

[Collection(AppChannelSqlCollection.Name)]
public sealed class AppDeviceStatusSqlTests
{
    [AppChannelMySqlFact]
    public Task ReportsMergeBindingsAndTrackOnlyRealDeviceTransitions() => PoolAsync(async (pool, _) =>
    {
        var store = new AppCollectorPoolStore(pool.Database);
        var (node, _) = await pool.NodeAsync("device");
        await store.SetNodeMaxDevicesAsync(node, 1, null);
        var label = Guid.NewGuid().ToString("N");
        AppBindingReport Item(string device, string platform, string health)
            => new(device, platform, label, "pkg", null, null, "15", health);
        Task<AppBindingReportResult> Report(params AppBindingReport[] items)
            => store.ReportBindingsAsync(new(node, "build", items, "192.0.2.42"));
        Task<long> Events(string kind) => pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id = @n AND event_kind = @e;",
            ("@n", node), ("@e", kind));

        var first = await Report(Item("AVD", "doubao", "device_offline"), Item("avd", "kimi", "login_required"), Item("OTHER", "qwen", "ok"));
        Assert.Equal(AppPoolRules.DeviceLimitExceededCode, Assert.Single(first.Rejected).Code);
        var online = Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Online));
        Assert.True(online.ReportedOnline);
        Assert.Equal(("15", 2, 0, 1), (online.AndroidVersion, online.Bindings, online.ActiveBindings, online.StoppedBindings));
        Assert.Equal("192.0.2.42", await pool.RowAsync("SELECT last_seen_ip FROM collector_app_nodes WHERE node_id = @n;", ("@n", node)));
        Assert.Equal(1, await Events("device_registered"));

        await Report(Item("AVD", "doubao", "device_offline"), Item("avd", "kimi", "device_offline"));
        var offline = Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Offline));
        Assert.False(offline.ReportedOnline);
        Assert.True(offline.StateChangedAt > online.StateChangedAt);
        await Report(Item("avd", "doubao", "device_offline"));
        var again = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.Equal(offline.StateChangedAt, again.StateChangedAt);
        Assert.True(again.LastReportedAt > offline.LastReportedAt);
        Assert.Equal(1, await Events("device_offline"));

        await Report(Item("AVD", "doubao", "ok"));
        Assert.Equal(1, await Events("device_online"));
        Assert.Equal(1, Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Online)).ActiveBindings);
        await pool.ExecAsync("""
            UPDATE collector_app_nodes SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 181 SECOND WHERE node_id = @n;
            UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 181 SECOND WHERE node_id = @n;
            """, ("@n", node));
        Assert.Empty(await store.ListDevicesAsync(node, AppDeviceState.Online));
        var unknown = Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Unknown));
        Assert.True(unknown.ReportedOnline);
    });

    [AppChannelMySqlFact]
    public Task DetailedSnapshotsUseScanAgeAndEachTransitionProducesOneDeviceEvent() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("detail");
        var legacy = new AppBindingReport("A", "doubao", node, "pkg", null, null, "15", "ok");
        var run = new AppTerminalReport("synthetic_run_001", 90);
        Task<AppBindingReportResult> Report(string state) => store.ReportBindingsAsync(new(node, "build", [], Terminal: run,
            Devices: [new("A", state, 7)]));
        Task<long> Events() => pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND event_kind LIKE 'device_%';", ("@n", node));
        await store.ReportBindingsAsync(new(node, "old", [legacy]));
        var originalNode = await store.GetNodeAsync(node);
        Assert.Null(originalNode.ProcessStartedAt);
        Assert.False(originalNode.DeviceDetailSupported);
        Assert.Null(Assert.Single(await store.ListDevicesAsync(node, null)).DetailState);
        DateTimeOffset? startedAt = null;
        foreach (var state in AppContractNames.All<AppDeviceDetailState>())
        {
            var before = await Events();
            var result = await Report(state);
            Assert.True(result.TerminalAccepted);
            Assert.Empty(result.IgnoredDevices);
            var device = Assert.Single(await store.ListDevicesAsync(node, null));
            Assert.Equal(state, AppContractNames.ToStorage(device.DetailState!.Value));
            Assert.Equal(TimeSpan.FromSeconds(7), device.LastReportedAt - device.DetailChangedAt!.Value);
            Assert.Equal(state == "ready", device.ReportedOnline);
            Assert.Equal(before + 1, await Events());
            var terminal = await store.GetNodeAsync(node);
            Assert.True(terminal.DeviceDetailSupported);
            startedAt ??= terminal.ProcessStartedAt;
            Assert.Equal(startedAt, terminal.ProcessStartedAt);
            Assert.InRange(terminal.SecondsSinceLastActivity!.Value, 0L, 5L);
        }
        var previous = Assert.Single(await store.ListDevicesAsync(node, null));
        var events = await Events();
        for (var i = 0; i < 10; i++) await Report("adb_unavailable");
        Assert.Equal(events, await Events());
        Assert.Equal(previous.DetailChangedAt, Assert.Single(await store.ListDevicesAsync(node, null)).DetailChangedAt);
        var json = await pool.RowAsync("""
            SELECT JSON_UNQUOTE(detail->'$.fromState'), JSON_UNQUOTE(detail->'$.toState'), JSON_UNQUOTE(detail->'$.deviceId')
            FROM collector_app_events WHERE node_id=@n AND event_kind='device_state_changed' ORDER BY occurred_at DESC LIMIT 1;
            """, ("@n", node));
        Assert.Equal("ambiguous|adb_unavailable|A", json);
        await pool.ExecAsync("""
            UPDATE collector_app_nodes SET last_seen_at=UTC_TIMESTAMP(6)-INTERVAL 185 SECOND WHERE node_id=@n;
            UPDATE collector_app_bindings SET last_seen_at=UTC_TIMESTAMP(6)-INTERVAL 185 SECOND WHERE node_id=@n;
            """, ("@n", node));
        var stale = Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Unknown));
        Assert.Equal((AppTerminalState.Offline, AppDeviceDetailState.AdbUnavailable), (stale.TerminalState, stale.DetailState));
        Assert.Null(stale.Activity);
        Assert.True((await store.GetNodeAsync(node)).SecondsSinceLastActivity >= 185);
        await store.SetNodeStatusAsync(node, AppNodeStatus.Disabled, null);
        Assert.Equal(AppTerminalState.Disabled, Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Unknown)).TerminalState);
    });

    [AppChannelMySqlFact]
    public Task BadMetadataCannotPreventRegistrationAndDowngradeClearsOnlyDetailedKnowledge() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("ignored");
        var binding = new AppBindingReport("A", "doubao", node, "pkg", null, null, "15", "ok");
        var command = new AppBindingReportCommand(node, "build", [binding], Terminal: new("synthetic_run_aaa", 900),
            Devices: [new("A", "ready", 0)]);
        var first = await store.ReportBindingsAsync(command);
        Assert.Empty(first.IgnoredDevices);
        var start = (await store.GetNodeAsync(node)).ProcessStartedAt!.Value;
        var same = await store.ReportBindingsAsync(command with { Terminal = command.Terminal! with { UptimeSeconds = 1 } });
        Assert.True(same.TerminalAccepted);
        Assert.Equal(start, (await store.GetNodeAsync(node)).ProcessStartedAt);
        var badRun = await store.ReportBindingsAsync(command with { Terminal = new("!", 31536001) });
        Assert.False(badRun.TerminalAccepted);
        Assert.Single(badRun.Bindings);
        Assert.Equal(start, (await store.GetNodeAsync(node)).ProcessStartedAt);
        var bad = await store.ReportBindingsAsync(command with { Terminal = new("synthetic_run_AAA", 20), Devices = [
            new("A", "booting", 0), new("B", "future", 0), new("C", "ready", 0), new("Ému", "ready", 0), new("emu", "ready", 0),
            new("D", "ready", -1), new("E", "ready", 86401), new(null, "ready", 0), null] });
        Assert.Single(bad.Bindings);
        Assert.Equal(["UNKNOWN_DEVICE_STATE", "DEVICE_NOT_REGISTERED", "DUPLICATE_DEVICE", "DUPLICATE_DEVICE",
            "INVALID_DEVICE", "INVALID_DEVICE", "INVALID_DEVICE", "INVALID_DEVICE"], bad.IgnoredDevices.Select(item => item.Code));
        Assert.Null(bad.IgnoredDevices[^1].DeviceId);
        var terminal = await store.GetNodeAsync(node);
        Assert.Equal(TimeSpan.FromSeconds(20), terminal.LastSeenAt!.Value - terminal.ProcessStartedAt!.Value);
        Assert.True(terminal.ProcessStartedAt > start);
        var before = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.Equal(AppDeviceDetailState.Booting, before.DetailState);
        Assert.False(before.ReportedOnline);
        await store.ReportBindingsAsync(new(node, "old", []));
        var omitted = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.Equal(before.LastReportedAt, omitted.LastReportedAt);
        Assert.Null(omitted.DetailState);
        Assert.Null(omitted.DetailChangedAt);
        Assert.False((await store.GetNodeAsync(node)).DeviceDetailSupported);
        Assert.Null((await store.GetNodeAsync(node)).ProcessStartedAt);
        var oversized = await store.ReportBindingsAsync(command with { Devices = Enumerable.Repeat<AppDeviceReport?>(new("A", "booting", 0), AppPoolRules.MaxReportedBindings + 1).ToArray() });
        Assert.Empty(oversized.IgnoredDevices);
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND event_kind='device_report_rejected';", ("@n", node)));
        var fallback = Assert.Single(await store.ListDevicesAsync(node, AppDeviceState.Online));
        Assert.True(fallback.ReportedOnline);
        Assert.Null(fallback.DetailState);
    });

    [AppChannelMySqlFact]
    public Task ConcurrentEmptyReportCannotDiscardARegisteredDeviceObservation() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("overlap");
        var binding = new AppBindingReport("A", "doubao", node, "pkg", null, null, "15", "device_offline");
        Task<AppBindingReportResult> earlier;
        Task<AppBindingReportResult> later;
        await using (var connection = new MySqlConnection(pool.Cs))
        {
            await connection.OpenAsync();
            await using var hold = await connection.BeginTransactionAsync();
            await using var guard = new MySqlCommand("SELECT node_id FROM collector_app_nodes WHERE node_id=@node FOR UPDATE", connection, hold);
            guard.Parameters.AddWithValue("@node", node);
            await guard.ExecuteNonQueryAsync();
            const string pending = "%SELECT max_devices FROM collector_app_nodes WHERE node_id =%FOR UPDATE%";
            earlier = store.ReportBindingsAsync(new(node, "new", [binding], Devices: [new("A", "booting", 2)]));
            await BlockedAsync(pool, pending, 1);
            later = store.ReportBindingsAsync(new(node, "legacy", []));
            await BlockedAsync(pool, pending, 2);
            await hold.CommitAsync();
        }
        await Task.WhenAll(earlier, later);
        var observed = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.False(observed.ReportedOnline);
        Assert.Null(observed.DetailState);
        Assert.False((await store.GetNodeAsync(node)).DeviceDetailSupported);
        Assert.Equal(2, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND event_kind IN ('device_registered','device_state_changed');", ("@n", node)));
    });

    [AppChannelMySqlFact]
    public Task ActiveLeaseAndCooldownFollowTaskLifecycle() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = AppCycleRunSqlTests.Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        await CycleAsync(rig, "模拟器状态", 1, "doubao");
        var (node, _) = await pool.NodeAsync("activity");
        var binding = await pool.BindAsync(node, "A", "doubao");
        var task = (await store.LeaseAsync(new(node, binding, 60))).Task!;
        var busy = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.Equal(AppDeviceActivity.Collecting, busy.Activity);
        Assert.Equal("doubao", busy.ActivityPlatformCode);
        Assert.NotNull(busy.ActivitySince);
        var sent = DateTimeOffset.UtcNow;
        await store.ReportSentAsync(new(node, binding, task.Id, task.LeaseVersion, sent));
        await store.ReportFailureAsync(new(node, binding, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend,
            new(task.Id, task.LeaseVersion), "sent", sent));
        var idle = Assert.Single(await store.ListDevicesAsync(node, null));
        Assert.Equal(AppDeviceActivity.Idle, idle.Activity);
        Assert.Null(idle.ActivityPlatformCode);
        Assert.Null(idle.ActivitySince);
        Assert.NotNull(idle.CooldownUntil);
    });
}
