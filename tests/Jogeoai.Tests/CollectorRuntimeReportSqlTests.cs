using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 采集接口上的运行参数（迁移 068 的设计第 3 节）在隔离库上的行为：激活、App 绑定上报、网页绑定列表下发 runtime；
/// 终端自报的两个间隔写入终端行，缺这两列时跳过写入、不报错；网页终端的在线心跳刷新终端、在配额内登记模拟器并刷新它的在线状态，
/// 心跳单独就能让设备保持在线、绑定可领取；已登记的模拟器在超配额的终端上也不被拒绝，并发登记不越过配额；
/// 已登记模拟器的在线状态翻转、详细状态变化由心跳写审计事件（与 App 上报同样的写法），较早的观察不写；
/// 终端视图的设备数和调低设备上限时的下限与配额同一口径（App 绑定的设备 ∪ 设备行）；
/// 心跳与探测加锁顺序相反而死锁时由重试完成。
/// 与其他 App / 安卓网页隔离库用例同一个集合（不并行）。每个用例只用自己新建的终端和租户，结束时把参数恢复为默认值、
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

    private static AndroidWebNodeStore WebStore(MySqlDatabase database) => new(database, Options.Create(new AndroidWebQueueOptions()));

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

    // device_id:online:detail_state, ordered by device.
    private static async Task<string> DevicesAsync(string cs, string node)
        => string.Join(",", (await RowsAsync(cs, """
            SELECT CONCAT(device_id, ':', online, ':', COALESCE(detail_state, '-')) FROM collector_app_devices WHERE node_id = @n ORDER BY device_id;
            """, ("@n", node))).Select(row => row[0]));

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

        // A saved change is in the next response of the report, of the web bindings list and of an activation.
        await settings.SaveAsync(30, 90, null, actor);
        var changed = new CollectorRuntimeIntervals(30, 90);
        Assert.Equal(changed, (await Report(Terminal(30))).Runtime);
        Assert.Equal(changed, await WebStore(pool.Database).RuntimeAsync(Ct));
        var issued = await store.EnrollNodeAsync(new($"终端-{Guid.NewGuid():N}"), actor);
        pool.Track(issued.NodeId);
        var activated = await store.ActivateNodeAsync(new(issued.Code, "install-0123456789", "mac-mini", "rev"), Ip);
        Assert.Equal((issued.NodeId, changed), (activated.NodeId, activated.Runtime));

        await CollectorRuntimeSettingsSqlTests.RestoreAsync(cs, settings, actor);
        Assert.Equal(Defaults, (await Report(null)).Runtime);
        Assert.Equal(Defaults, await WebStore(pool.Database).RuntimeAsync(Ct));
    });

    [CollectorRuntimeSqlFact]
    public Task WebHeartbeatRefreshesTheTerminalAndRegistersDevicesWithinTheQuotaSharedWithAppReports() => RunAsync(async (cs, pool, settings, actor) =>
    {
        var app = pool.Store();
        var web = WebStore(pool.Database);
        var (node, _) = await pool.NodeAsync("runtime-heartbeat", defaultDeviceCap: true);
        Task<AndroidWebHeartbeatResult> Beat(AppTerminalReport? terminal, params AndroidWebHeartbeatDevice?[] devices)
            => web.HeartbeatAsync(node, new("web-rev", terminal, devices), Ip, Ct);
        Task<long> Registered() => pool.CountAsync(
            "SELECT COUNT(*) FROM collector_app_events WHERE node_id = @n AND event_kind = 'device_registered';", ("@n", node));
        // device_online | device_offline | device_state_changed events of the terminal.
        Task<string> Transitions() => pool.RowAsync("""
            SELECT COALESCE(SUM(event_kind = 'device_online'), 0), COALESCE(SUM(event_kind = 'device_offline'), 0),
                   COALESCE(SUM(event_kind = 'device_state_changed'), 0)
            FROM collector_app_events WHERE node_id = @n AND event_kind IN ('device_online', 'device_offline', 'device_state_changed');
            """, ("@n", node));
        // actor | deviceId | fromState | toState | since of the latest event of a kind.
        Task<string> LastTransition(string kind) => pool.RowAsync("""
            SELECT actor, JSON_UNQUOTE(detail->'$.deviceId'), JSON_UNQUOTE(detail->'$.fromState'), JSON_UNQUOTE(detail->'$.toState'),
                   JSON_UNQUOTE(detail->'$.since')
            FROM collector_app_events WHERE node_id = @n AND event_kind = @kind ORDER BY occurred_at DESC, id DESC LIMIT 1;
            """, ("@n", node), ("@kind", kind));
        // When the recorded online state (status_changed_at) or detailed state (detail_changed_at) of a device began, as events write it.
        Task<string> Since(string device, string column) => pool.RowAsync($"""
            SELECT CONCAT(DATE_FORMAT({column}, '%Y-%m-%dT%H:%i:%s.'), LPAD(FLOOR(MICROSECOND({column}) / 1000), 3, '0'), 'Z')
            FROM collector_app_devices WHERE node_id = @n AND device_id = @d;
            """, ("@n", node), ("@d", device));

        // A terminal that never reported anything is offline; one heartbeat with no device and no binding brings it online.
        Assert.Equal(AppTerminalState.Offline, (await app.GetNodeAsync(node)).State);
        var first = await Beat(null);
        Assert.Equal((Defaults, 0), (first.Runtime, first.IgnoredDevices.Count));
        Assert.Equal($"1|{Ip}|web-rev|∅|∅", await pool.RowAsync("""
            SELECT last_seen_at >= UTC_TIMESTAMP(6) - INTERVAL 30 SECOND, last_seen_ip, collector_build_revision,
                   reported_heartbeat_seconds, reported_web_probe_seconds FROM collector_app_nodes WHERE node_id = @n;
            """, ("@n", node)));
        var online = await app.GetNodeAsync(node);
        Assert.Equal((AppTerminalState.Online, "web-rev", 0), (online.State, online.CollectorBuildRevision, online.Bindings));
        // serverTime is the terminal's recorded last-seen time, ISO 8601 UTC with milliseconds.
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", first.ServerTime);
        Assert.Equal(online.LastSeenAt, DateTimeOffset.Parse(first.ServerTime, CultureInfo.InvariantCulture));
        Assert.Empty(await app.ListDevicesAsync(node, null));

        // Both self-reported intervals are stored and shown in the terminal views; a heartbeat without them clears both.
        await Beat(Terminal(30, 90));
        Assert.Equal("30|90", await ReportedAsync(pool, node));
        var view = Assert.Single(await app.ListNodesAsync(), n => n.NodeId == node);
        Assert.Equal((30, 90), (view.ReportedHeartbeatSeconds, view.ReportedWebProbeSeconds));
        await Beat(Terminal(0, 86_401));
        Assert.Equal("∅|∅", await ReportedAsync(pool, node));
        await Beat(Terminal(15, 300));
        await Beat(null);
        Assert.Equal("∅|∅", await ReportedAsync(pool, node));

        // Four emulators fit the default quota of 4. The detailed state decides when given; the coarse flag maps to ready / not_running.
        var four = await Beat(Terminal(60, 120), new("A", true), new("B", State: "booting"), new("C", false),
            new("D", Online: false, State: "ready", ObservedAgeSeconds: 2, AndroidVersion: " 15 "));
        Assert.Empty(four.IgnoredDevices);
        Assert.Equal("A:1:ready,B:0:booting,C:0:not_running,D:1:ready", await DevicesAsync(cs, node));
        Assert.Equal(4, await Registered());
        var detail = JsonSerializer.Deserialize<JsonElement>((await RowsAsync(cs, """
            SELECT CAST(detail AS CHAR) FROM collector_app_events WHERE node_id = @n AND event_kind = 'device_registered'
              AND JSON_UNQUOTE(JSON_EXTRACT(detail, '$.deviceId')) = 'A';
            """, ("@n", node)))[0][0]!);
        Assert.Equal(("A", true, "android_web_heartbeat"), (detail.GetProperty("deviceId").GetString(), detail.GetProperty("online").GetBoolean(),
            detail.GetProperty("source").GetString()));
        Assert.Equal("15|1", await pool.RowAsync("""
            SELECT android_version, last_reported_at <= (SELECT last_seen_at FROM collector_app_nodes WHERE node_id = @n) - INTERVAL 1 SECOND
            FROM collector_app_devices WHERE node_id = @n AND device_id = 'D';
            """, ("@n", node)));
        // The emulators show up in the device list with no binding at all; the terminal is online, so each has a definite state.
        var devices = await app.ListDevicesAsync(node, null);
        Assert.Equal(["A", "B", "C", "D"], devices.Select(d => d.DeviceId));
        Assert.All(devices, d => Assert.Equal((AppTerminalState.Online, 0), (d.TerminalState, d.Bindings)));
        Assert.Equal([AppDeviceState.Online, AppDeviceState.Offline, AppDeviceState.Offline, AppDeviceState.Online], devices.Select(d => d.State));
        // The terminal view counts the four emulators although none has an App binding: the number the quota check uses.
        var counted = await app.GetNodeAsync(node);
        Assert.Equal((0, 0, 4, 2, 4), (counted.Bindings, counted.ActiveBindings, counted.Devices, counted.OnlineDevices, counted.MaxDevices));
        // A registration is not a transition.
        Assert.Equal("0|0|0", await Transitions());

        // A fifth emulator is beyond the quota: not registered, reported back; the known ones are still updated.
        var bootingSince = await Since("B", "status_changed_at");
        var fifth = await Beat(null, new("E", true), new("B", true));
        Assert.Equal(new AppIgnoredDevice("E", AppPoolRules.DeviceLimitExceededCode), Assert.Single(fifth.IgnoredDevices));
        Assert.Equal("A:1:ready,B:1:ready,C:0:not_running,D:1:ready", await DevicesAsync(cs, node));
        Assert.Equal(4, await Registered());
        // B came online: one device_online written as the App report writes it (the terminal as actor; since is when the
        // state it left began). The refused emulator leaves no event.
        Assert.Equal("1|0|0", await Transitions());
        Assert.Equal($"node:{node}|B|booting|ready|{bootingSince}", await LastTransition("device_online"));

        // Raising the quota lets the next heartbeat register it.
        Assert.True(await app.SetNodeMaxDevicesAsync(node, 5, null));
        Assert.Empty((await Beat(null, new AndroidWebHeartbeatDevice("E", true))).IgnoredDevices);
        Assert.Equal(5, await Registered());
        Assert.Equal(5, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_devices WHERE node_id = @n;", ("@n", node)));
        // The quota cannot go back below the five emulators the terminal holds, none of which has an App binding.
        Assert.Equal(5, (await app.GetNodeAsync(node)).Devices);
        Assert.Equal(("APP_NODE_MAX_DEVICES_BELOW_REGISTERED", 409), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => app.SetNodeMaxDevicesAsync(node, 4, null))));
        Assert.Equal("5", await pool.RowAsync("SELECT max_devices FROM collector_app_nodes WHERE node_id = @n;", ("@n", node)));

        // Malformed entries are refused one by one; the valid ones of the same heartbeat are applied.
        // Validation comes before the quota: an unknown state or an over-long version on a new emulator is not a quota refusal.
        var mixed = await Beat(null, null, new(" bad ", true), new("B", true), new("b", false), new("G", State: "flying"), new("C"),
            new("D", true, ObservedAgeSeconds: -1), new("E", true, ObservedAgeSeconds: 86_401),
            new("H", true, AndroidVersion: new string('9', 33)), new("A", false));
        Assert.Equal([
            new AppIgnoredDevice(null, "INVALID_DEVICE"), new AppIgnoredDevice(" bad ", "INVALID_DEVICE"),
            new AppIgnoredDevice("B", "DUPLICATE_DEVICE"), new AppIgnoredDevice("b", "DUPLICATE_DEVICE"),
            new AppIgnoredDevice("G", "UNKNOWN_DEVICE_STATE"), new AppIgnoredDevice("C", "INVALID_DEVICE"),
            new AppIgnoredDevice("D", "INVALID_DEVICE"), new AppIgnoredDevice("E", "INVALID_DEVICE"),
            new AppIgnoredDevice("H", "INVALID_DEVICE"),
        ], mixed.IgnoredDevices);
        Assert.Equal("A:0:not_running,B:1:ready,C:0:not_running,D:1:ready,E:1:ready", await DevicesAsync(cs, node));
        // Of that heartbeat only A was applied, and it went offline; the refused entries leave no event.
        Assert.Equal("1|1|0", await Transitions());
        Assert.StartsWith($"node:{node}|A|ready|not_running|", await LastTransition("device_offline"));

        // Only an observation that is not older than the recorded one changes the row.
        await Beat(null, new AndroidWebHeartbeatDevice("A", false));
        Assert.Equal("0|not_running", await pool.RowAsync("SELECT online + 0, detail_state FROM collector_app_devices WHERE node_id = @n AND device_id = 'A';", ("@n", node)));
        // The same state again is not a transition.
        Assert.Equal("1|1|0", await Transitions());
        var before = await pool.RowAsync("SELECT DATE_FORMAT(last_reported_at, '%Y-%m-%d %H:%i:%s.%f'), DATE_FORMAT(status_changed_at, '%Y-%m-%d %H:%i:%s.%f') FROM collector_app_devices WHERE node_id = @n AND device_id = 'A';", ("@n", node));
        var offlineSince = await Since("A", "status_changed_at");
        Assert.Empty((await Beat(null, new AndroidWebHeartbeatDevice("A", true, ObservedAgeSeconds: 120))).IgnoredDevices);
        Assert.Equal($"0|not_running|{before}", await pool.RowAsync("""
            SELECT online + 0, detail_state, DATE_FORMAT(last_reported_at, '%Y-%m-%d %H:%i:%s.%f'), DATE_FORMAT(status_changed_at, '%Y-%m-%d %H:%i:%s.%f')
            FROM collector_app_devices WHERE node_id = @n AND device_id = 'A';
            """, ("@n", node)));
        // The older observation said "online" but did not change the row: no event for it.
        Assert.Equal("1|1|0", await Transitions());
        await Beat(null, new AndroidWebHeartbeatDevice("A", true));
        Assert.Equal("1|ready|1", await pool.RowAsync("""
            SELECT online + 0, detail_state, status_changed_at = last_reported_at FROM collector_app_devices WHERE node_id = @n AND device_id = 'A';
            """, ("@n", node)));
        Assert.Equal("2|1|0", await Transitions());
        Assert.Equal($"node:{node}|A|not_running|ready|{offlineSince}", await LastTransition("device_online"));
        // The Android version is kept when a later heartbeat does not send it.
        await Beat(null, new AndroidWebHeartbeatDevice("D", true));
        Assert.Equal("15", await pool.RowAsync("SELECT android_version FROM collector_app_devices WHERE node_id = @n AND device_id = 'D';", ("@n", node)));
        Assert.Equal("2|1|0", await Transitions());

        // A detailed state that changes while the emulator stays offline is a device_state_changed, written once; since is
        // when the detailed state it left began. The stored device name is used, whatever case the heartbeat sent.
        var notRunningSince = await Since("C", "detail_changed_at");
        Assert.Empty((await Beat(null, new AndroidWebHeartbeatDevice("c", State: "booting"))).IgnoredDevices);
        Assert.Equal("2|1|1", await Transitions());
        Assert.Equal($"node:{node}|C|not_running|booting|{notRunningSince}", await LastTransition("device_state_changed"));
        await Beat(null, new AndroidWebHeartbeatDevice("C", State: "booting"));
        Assert.Equal("2|1|1", await Transitions());
        Assert.Equal("C:0:booting", (await DevicesAsync(cs, node)).Split(',')[2]);

        // The heartbeat never touches a binding.
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_bindings WHERE node_id = @n;", ("@n", node)));

        // Request validation and an unknown terminal.
        foreach (var revision in new[] { null, "", "   ", new string('r', 129) })
            Assert.Equal(("INVALID_ANDROID_WEB_REQUEST", 400), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
                => web.HeartbeatAsync(node, new(revision), Ip, Ct))));
        var tooMany = Enumerable.Range(0, AndroidWebNodeStore.MaxHeartbeatDevices + 1).Select(i => new AndroidWebHeartbeatDevice($"X{i}", true)).ToArray();
        Assert.Equal(("INVALID_ANDROID_WEB_REQUEST", 400), Code(await Assert.ThrowsAsync<CollectorStoreException>(() => Beat(null, tooMany))));
        Assert.Equal(("APP_NODE_NOT_FOUND", 404), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => web.HeartbeatAsync($"missing-{Guid.NewGuid():N}", new("web-rev"), Ip, Ct))));
        Assert.Equal(5, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_devices WHERE node_id = @n;", ("@n", node)));

        // A saved change is in the next heartbeat response.
        await settings.SaveAsync(15, 300, null, actor);
        Assert.Equal(new CollectorRuntimeIntervals(15, 300), (await Beat(null)).Runtime);
    });

    [CollectorRuntimeSqlFact]
    public Task TheDeviceQuotaIsOneCountSharedByTheWebHeartbeatAndTheAppReport() => RunAsync(async (cs, pool, _, _) =>
    {
        var app = pool.Store();
        var web = WebStore(pool.Database);
        var (node, _) = await pool.NodeAsync("runtime-quota", defaultDeviceCap: true);
        Assert.True(await app.SetNodeMaxDevicesAsync(node, 2, null));
        AppBindingReport Binding(string device) => new(device, "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok");

        // P is registered by a heartbeat and has no binding. In the App report it is one of the terminal's two emulators:
        // a binding on P is accepted (the same emulator counts once), X takes the second place, Y is beyond the quota.
        Assert.Empty((await web.HeartbeatAsync(node, new("web-rev", null, [new("P", true)]), Ip, Ct)).IgnoredDevices);
        var reported = await app.ReportBindingsAsync(new AppBindingReportCommand(node, "app-rev", [Binding("P"), Binding("X"), Binding("Y")], Ip));
        Assert.Equal(["P", "X"], reported.Bindings.Select(b => b.DeviceId).Order());
        var rejected = Assert.Single(reported.Rejected);
        Assert.Equal(("Y", AppPoolRules.DeviceLimitExceededCode), (rejected.DeviceId, rejected.Code));

        // The other direction: X was registered by the App report. The heartbeat updates both (matched case-insensitively,
        // like the column) and refuses a third.
        var result = await web.HeartbeatAsync(node, new("web-rev", null, [new("x", false), new("P", true), new("Z", true)]), Ip, Ct);
        Assert.Equal(new AppIgnoredDevice("Z", AppPoolRules.DeviceLimitExceededCode), Assert.Single(result.IgnoredDevices));
        Assert.Equal("P:1:ready,X:0:not_running", await DevicesAsync(cs, node));
        Assert.Equal(2, await pool.CountAsync(
            "SELECT COUNT(*) FROM collector_app_events WHERE node_id = @n AND event_kind = 'device_registered';", ("@n", node)));
        Assert.Equal(2, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_bindings WHERE node_id = @n;", ("@n", node)));
        // X was online by the App report and the heartbeat took it offline: one device_offline, under the stored device name.
        Assert.Equal($"node:{node}|X|not_running", await pool.RowAsync("""
            SELECT actor, JSON_UNQUOTE(detail->'$.deviceId'), JSON_UNQUOTE(detail->'$.toState')
            FROM collector_app_events WHERE node_id = @n AND event_kind = 'device_offline';
            """, ("@n", node)));
        Assert.Equal(0, await pool.CountAsync(
            "SELECT COUNT(*) FROM collector_app_events WHERE node_id = @n AND event_kind = 'device_online';", ("@n", node)));
        // The terminal view shows the same two emulators the quota counted, each once.
        var view = await app.GetNodeAsync(node);
        Assert.Equal((2, 2, 2), (view.Devices, view.MaxDevices, view.Bindings));
    });

    [CollectorRuntimeSqlFact]
    public Task EmulatorsAlreadyRegisteredAreNeverRefusedOnATerminalThatIsOverItsQuota() => RunAsync(async (cs, pool, _, _) =>
    {
        var app = pool.Store();
        var web = WebStore(pool.Database);
        var (node, _) = await pool.NodeAsync("runtime-over-quota", defaultDeviceCap: true);
        var suffix = Guid.NewGuid().ToString("N");
        AppBindingReport Binding(string device, string platform)
            => new(device, platform, $"{platform}-{device}-{suffix}", $"pkg.{platform}", "1.0", "1.0", "15", "ok");
        Task<AndroidWebHeartbeatResult> Beat(params AndroidWebHeartbeatDevice?[] devices) => web.HeartbeatAsync(node, new("web-rev", null, devices), Ip, Ct);

        // Four emulators under the default quota of 4: A1 has an App binding, W1 and W2 were declared by heartbeats, W3 has
        // only the device row the administrator's web binding registration writes (that path has no quota).
        Assert.Empty((await app.ReportBindingsAsync(new(node, "app-rev", [Binding("A1", "doubao")], Ip))).Rejected);
        Assert.Empty((await Beat(new("W1", true), new("W2", true))).IgnoredDevices);
        await ExecAsync(cs, """
            INSERT INTO collector_app_devices(node_id,device_id,online,status_changed_at,last_reported_at,created_at,updated_at)
            VALUES(@n,'W3',FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@n", node));
        // All four hold a place, whichever side registered them: the terminal view says 4, and the administrator cannot lower
        // the quota below that (3 would have been accepted when only the emulator with an App binding was counted).
        Assert.Equal((4, 1), ((await app.GetNodeAsync(node)).Devices, (await app.GetNodeAsync(node)).Bindings));
        Assert.Equal(("APP_NODE_MAX_DEVICES_BELOW_REGISTERED", 409), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => app.SetNodeMaxDevicesAsync(node, 3, null))));
        // The quota is then below what is registered (written directly, like the other fixture knobs).
        await ExecAsync(cs, "UPDATE collector_app_nodes SET max_devices = 2 WHERE node_id = @n;", ("@n", node));

        // The heartbeat still updates every registered emulator, whichever side registered it; only the new one is refused.
        var beat = await Beat(new("W1", false), new("W2", true), new("W3", true), new("a1", State: "booting"), new("N1", true));
        Assert.Equal(new AppIgnoredDevice("N1", AppPoolRules.DeviceLimitExceededCode), Assert.Single(beat.IgnoredDevices));
        Assert.Equal("A1:0:booting,W1:0:not_running,W2:1:ready,W3:1:ready", await DevicesAsync(cs, node));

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

    // Two heartbeats and an App report of one terminal arrive together, each with a different new emulator, and one place is
    // free: all three wait behind the terminal row, and exactly one emulator is registered.
    [CollectorRuntimeSqlFact]
    public Task HeartbeatsAndAnAppReportArrivingTogetherCannotPassTheQuota() => RunAsync(async (cs, pool, _, _) =>
    {
        var app = pool.Store();
        var web = WebStore(pool.Database);
        var (node, _) = await pool.NodeAsync("runtime-quota-race", defaultDeviceCap: true);
        Assert.True(await app.SetNodeMaxDevicesAsync(node, 2, null));
        Assert.Empty((await web.HeartbeatAsync(node, new("web-rev", null, [new("P", true)]), Ip, Ct)).IgnoredDevices);
        Task<int> BeatAsync(string device)
            => Task.Run(async () => (await web.HeartbeatAsync(node, new("web-rev", null, [new(device, true)]), Ip, Ct)).IgnoredDevices.Count);

        for (var round = 0; round < 3; round++)
        {
            Task<int>[] running;
            await using (var holder = new MySqlConnection(cs))
            {
                await holder.OpenAsync();
                await using var transaction = await holder.BeginTransactionAsync();
                await using (var command = new MySqlCommand("SELECT 1 FROM collector_app_nodes WHERE node_id = @n FOR UPDATE;", holder, transaction))
                {
                    command.Parameters.AddWithValue("@n", node);
                    await command.ExecuteNonQueryAsync();
                }
                running =
                [
                    BeatAsync("H1"), BeatAsync("H2"),
                    Task.Run(async () => (await app.ReportBindingsAsync(new(node, "app-rev",
                        [new("R1", "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok")], Ip))).Rejected.Count),
                ];
                await AppLeaseSqlTests.BlockedAsync(pool, "%SELECT max_devices FROM collector_app_nodes WHERE node_id%FOR UPDATE%", 3);
                Assert.All(running, task => Assert.False(task.IsCompleted));
                await transaction.CommitAsync();
            }
            // Two of the three were refused, and the terminal has exactly its two emulators.
            Assert.Equal(2, (await Task.WhenAll(running)).Sum());
            Assert.Equal(2, await pool.CountAsync("""
                SELECT COUNT(*) FROM (SELECT device_id FROM collector_app_bindings WHERE node_id = @n
                    UNION SELECT device_id FROM collector_app_devices WHERE node_id = @n) registered;
                """, ("@n", node)));
            // Back to one emulator for the next round.
            await ExecAsync(cs, """
                DELETE FROM collector_app_bindings WHERE node_id = @n AND device_id = 'R1';
                DELETE FROM collector_app_devices WHERE node_id = @n AND device_id IN ('H1', 'H2', 'R1');
                """, ("@n", node));
        }
    });

    [CollectorRuntimeSqlFact]
    public Task WithoutTheTwoNodeColumnsReportsAndHeartbeatsWorkAndTheIntervalsAreNotRecorded() => RunAsync(async (cs, pool, settings, actor) =>
    {
        async Task<string> ColumnsAsync() => (await RowsAsync(cs, """
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes' AND column_name LIKE 'reported\_%';
            """))[0][0]!;
        var app = pool.Store();
        var web = WebStore(pool.Database);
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
            var beat = await web.HeartbeatAsync(node, new("web-rev", Terminal(30, 90), [new("A", true), new("B", true)]), Ip, Ct);
            Assert.Equal((changed, 0), (beat.Runtime, beat.IgnoredDevices.Count));
            Assert.Equal("A:1:ready,B:1:ready", await DevicesAsync(cs, node));
            Assert.Equal($"1|{Ip}|web-rev", await pool.RowAsync("""
                SELECT last_seen_at >= UTC_TIMESTAMP(6) - INTERVAL 30 SECOND, last_seen_ip, collector_build_revision
                FROM collector_app_nodes WHERE node_id = @n;
                """, ("@n", node)));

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
        // With the columns back the same calls record the intervals again.
        await web.HeartbeatAsync(node, new("web-rev", Terminal(30, 90)), Ip, Ct);
        Assert.Equal("30|90", await ReportedAsync(pool, node));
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
        var web = WebStore(pool.Database);
        var (node, _) = await pool.NodeAsync("runtime-no-068", defaultDeviceCap: true);
        var binding = new AppBindingReport("A", "doubao", $"label-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok");
        // Configured values that must not survive the rollback, in the table or in this process's cache.
        await settings.SaveAsync(30, 90, null, actor);
        Assert.Equal(new CollectorRuntimeIntervals(30, 90), await web.RuntimeAsync(Ct));
        try
        {
            await CollectorRuntimeSettingsSqlTests.RunFileAsync(cs, CollectorRuntimeSettingsSqlTests.Rollback);
            CollectorRuntimeSettingsStore.Invalidate(pool.Database);
            Assert.Equal("0", await ObjectsAsync());

            Assert.Equal(Defaults, await web.RuntimeAsync(Ct));
            var reported = await app.ReportBindingsAsync(new AppBindingReportCommand(node, "app-rev", [binding], Ip, Terminal(30, 90)));
            Assert.Equal((Defaults, true, 1, 0), (reported.Runtime, reported.TerminalAccepted, reported.Bindings.Count, reported.Rejected.Count));
            // The heartbeat refreshes the terminal, updates A and registers B, C and D; E is beyond the default quota of 4.
            var beat = await web.HeartbeatAsync(node, new("web-rev", Terminal(30, 90),
                [new("A", false), new("B", true), new("C", true), new("D", true), new("E", true)]), Ip, Ct);
            Assert.Equal(Defaults, beat.Runtime);
            Assert.Equal(new AppIgnoredDevice("E", AppPoolRules.DeviceLimitExceededCode), Assert.Single(beat.IgnoredDevices));
            Assert.Equal("A:0:not_running,B:1:ready,C:1:ready,D:1:ready", await DevicesAsync(cs, node));
            Assert.Equal("web-rev", await pool.RowAsync("SELECT collector_build_revision FROM collector_app_nodes WHERE node_id = @n;", ("@n", node)));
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
        Assert.Equal(Defaults, await web.RuntimeAsync(Ct));
    });

    [CollectorRuntimeSqlFact(unmigrated: true)]
    public async Task OnADatabaseWithoutTheTerminalTablesTheHeartbeatAnswers503AndTheRuntimeIsTheDefault()
    {
        var cs = Environment.GetEnvironmentVariable(CollectorRuntimeSqlFactAttribute.UnmigratedVariable)!;
        Assert.Contains("_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        Assert.Equal("0", (await RowsAsync(cs, """
            SELECT COUNT(*) FROM information_schema.tables
            WHERE table_schema = DATABASE() AND table_name IN ('collector_runtime_settings', 'collector_app_nodes');
            """))[0][0]);
        var web = WebStore(new MySqlDatabase(cs));
        Assert.Equal(CollectorRuntimeIntervals.Default, await web.RuntimeAsync(Ct));
        Assert.Equal(("APP_CHANNEL_SCHEMA_NOT_MIGRATED", 503), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => web.HeartbeatAsync("node", new("web-rev", Terminal(60, 120), [new("A", true)]), Ip, Ct))));
        // The request itself is checked before the schema.
        Assert.Equal(("INVALID_ANDROID_WEB_REQUEST", 400), Code(await Assert.ThrowsAsync<CollectorStoreException>(()
            => web.HeartbeatAsync("node", new(null), Ip, Ct))));
    }

    [CollectorRuntimeSqlFact]
    public Task HeartbeatAloneKeepsTheDeviceOnlineBetweenSlowProbesAndItsBindingStaysLeasable() => RunAsync(async (cs, pool, settings, actor) =>
    {
        var database = pool.Database;
        var queue = Options.Create(new AndroidWebQueueOptions());
        var management = new ManagementStore(database);
        var runs = new DomesticCollectorStore(database, queue);
        var web = new AndroidWebNodeStore(database, queue);
        // 迁移 070 之后按品牌登记绑定和配置单机验收路由只在旧口径（共享绑定开关关闭）下可用；本用例用旧口径布置存量绑定。
        var admin = new AndroidWebAdminStore(database, Options.Create(new AndroidWebQueueOptions { SharedBindings = new() { Enabled = false } }));
        var app = pool.Store();
        var tenant = await SeedTenantAsync(cs);
        var (node, _) = await pool.NodeAsync("runtime-heartbeat-web");
        const string device = "runtime-heartbeat-device";
        const string platform = "ernie";
        try
        {
            var site = (await management.CreateBrandAsync(tenant, new BrandWrite("心跳维持在线",
                $"{Guid.NewGuid():N}.example", Description: "测试只靠在线心跳维持设备在线。"))).SiteId;
            var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("请说明这个测试品牌的服务。", "zh-CN"));
            var account = Guid.NewGuid();
            await ExecAsync(cs, """
                UPDATE collector_app_nodes SET activated_at=UTC_TIMESTAMP(6) WHERE node_id=@node;
                INSERT INTO collector_session_profiles(id,tenant_id,platform_code,region,label,created_at,updated_at)
                VALUES(UUID_TO_BIN(@account),UUID_TO_BIN(@tenant),@platform,'cn','qa-heartbeat',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@node", node), ("@tenant", tenant.ToString()), ("@account", account.ToString()), ("@platform", platform));
            var binding = (await admin.SaveBinding(tenant, site, platform, new(node, device, "com.android.browser", account,
                "test-v1", DateTimeOffset.UtcNow.AddMinutes(-1), true), Ct)).BindingId;
            Assert.Equal("accepted", await web.ProbeAsync(node, new(binding, device, "com.android.browser", "9", platform, "test-v1",
                DateTimeOffset.UtcNow, "ready"), Ct));
            await admin.ConfigureRoute(tenant, site, platform, new("qualification", [device]), Ct);
            await runs.CreateRunAsync(new(tenant, site, [prompt.PromptId], [new(platform, $"{platform}.consumer_web")],
                Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), Ct);
            await ExecAsync(cs, "UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));

            // Heartbeat every 60 s, probe every 300 s: the device window is 300 s, the probe window 900 s.
            await settings.SaveAsync(60, 300, null, actor);
            Assert.Equal(new AndroidWebFreshness(300, 900), (await settings.GetAsync()).WebFreshness);

            // The capacity snapshot reason, the binding list state and the age (seconds) of the device row and of the probe.
            async Task<(string Slot, string State)> ReadAsync()
            {
                await using var connection = new MySqlConnection(cs);
                await connection.OpenAsync();
                await using var tx = await connection.BeginTransactionAsync();
                var fresh = (await CollectorRuntimeSettingsStore.CurrentAsync(database, connection, tx, Ct)).WebFreshness;
                var forecast = await AndroidWebRouting.Load(connection, tx, tenant, Ct, fresh, includeQueuedForecast: false);
                var slot = Assert.Single(forecast.Slots, s => s.SiteId == site && s.Platform == platform).Reason;
                return (slot, Assert.Single(await admin.Bindings(tenant, site, Ct), b => b.BindingId == binding).State);
            }
            Task<long> AgeOfAsync(string sql) => pool.CountAsync(sql, ("@node", node), ("@dev", device), ("@b", binding.ToString()));
            Task<long> DeviceAgeAsync() => AgeOfAsync(
                "SELECT TIMESTAMPDIFF(SECOND, last_reported_at, UTC_TIMESTAMP(6)) FROM collector_app_devices WHERE node_id=@node AND device_id=@dev;");
            Task<long> ProbeAgeAsync() => AgeOfAsync(
                "SELECT TIMESTAMPDIFF(SECOND, observed_at, UTC_TIMESTAMP(6)) FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);");
            Task<AndroidWebLease?> LeaseAsync() => web.LeaseAsync(node, new(binding, device), Ct);
            Task<AndroidWebHeartbeatResult> Beat(bool online, long? age = null)
                => web.HeartbeatAsync(node, new("web-rev", Terminal(60, 300), [new(device, online, ObservedAgeSeconds: age)]), Ip, Ct);

            // The last probe was 5.5 minutes ago and nothing else has refreshed the device row since: the device is past its
            // 300-second window although the probe itself is well inside its 900 seconds. Without a heartbeat nothing is dispatched.
            await ExecAsync(cs, """
                UPDATE collector_app_devices SET last_reported_at=UTC_TIMESTAMP(6)-INTERVAL 330 SECOND WHERE node_id=@node AND device_id=@dev;
                UPDATE collector_android_web_bindings SET observed_at=UTC_TIMESTAMP(6)-INTERVAL 330 SECOND WHERE id=UUID_TO_BIN(@b);
                """, ("@node", node), ("@dev", device), ("@b", binding.ToString()));
            Assert.Equal(("device_offline", "unverified"), await ReadAsync());
            Assert.Null(await LeaseAsync());
            Assert.Equal(AppTerminalState.Offline, (await app.GetNodeAsync(node)).State);

            // A heartbeat whose scan is older than the recorded observation changes nothing on the device row.
            Assert.Empty((await Beat(true, age: 600)).IgnoredDevices);
            Assert.InRange(await DeviceAgeAsync(), 330, 400);
            Assert.Equal(("device_offline", "unverified"), await ReadAsync());

            // A heartbeat that sees the emulator stopped refreshes the row but the device stays undispatchable.
            Assert.Empty((await Beat(false)).IgnoredDevices);
            Assert.InRange(await DeviceAgeAsync(), 0, 30);
            Assert.Equal(("device_offline", "device_offline"), await ReadAsync());
            Assert.Null(await LeaseAsync());

            // Identity stays the probe's business: with the binding marked identity_mismatch, a heartbeat that reports the
            // emulator online refreshes the device row and still leaves the binding undispatchable.
            await ExecAsync(cs, "UPDATE collector_android_web_bindings SET session_state='identity_mismatch' WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Empty((await Beat(true)).IgnoredDevices);
            Assert.Equal("1", await pool.RowAsync("SELECT online + 0 FROM collector_app_devices WHERE node_id=@node AND device_id=@dev;", ("@node", node), ("@dev", device)));
            Assert.NotEqual("ready", (await ReadAsync()).Slot);
            Assert.Null(await LeaseAsync());
            Assert.Equal("identity_mismatch", await pool.RowAsync("SELECT session_state FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString())));
            await ExecAsync(cs, """
                UPDATE collector_android_web_bindings SET session_state='ready' WHERE id=UUID_TO_BIN(@b);
                UPDATE collector_app_devices SET online=0, detail_state='not_running' WHERE node_id=@node AND device_id=@dev;
                """, ("@b", binding.ToString()), ("@node", node), ("@dev", device));
            Assert.Equal(("device_offline", "device_offline"), await ReadAsync());

            // The heartbeat alone brings the device back: the row is fresh and online, the probe is still the 5.5-minute-old one
            // (the heartbeat does not touch the binding), the terminal is online, and the binding can lease.
            var beat = await Beat(true);
            Assert.Equal((new CollectorRuntimeIntervals(60, 300), 0), (beat.Runtime, beat.IgnoredDevices.Count));
            Assert.InRange(await DeviceAgeAsync(), 0, 30);
            Assert.InRange(await ProbeAgeAsync(), 330, 400);
            Assert.Equal(("ready", "ready"), await ReadAsync());
            var terminal = await app.GetNodeAsync(node);
            Assert.Equal((AppTerminalState.Online, 60, 300), (terminal.State, terminal.ReportedHeartbeatSeconds, terminal.ReportedWebProbeSeconds));
            var listed = Assert.Single(await app.ListDevicesAsync(node, null));
            Assert.Equal((device, AppDeviceState.Online, AppTerminalState.Online), (listed.DeviceId, listed.State, listed.TerminalState));
            var lease = Assert.IsType<AndroidWebLease>(await LeaseAsync());
            Assert.Equal((binding, device, platform), (lease.BindingId, lease.DeviceId, lease.PlatformCode));

            // Opposite lock orders: a probe holds the device row and wants the terminal row, the heartbeat holds the terminal
            // row and wants the device row. Once both are waiting as asserted below, the cycle is certain when the holder lets
            // go (the probe's statement locks the terminal row too): InnoDB rolls one of them back, its store method runs
            // again, and both succeed. Without the retry one of the two calls would throw the deadlock error (1213).
            Task<string> probing;
            Task<AndroidWebHeartbeatResult> beating;
            await using (var holder = new MySqlConnection(cs))
            {
                await holder.OpenAsync();
                await using var transaction = await holder.BeginTransactionAsync();
                // The probe locks the device row first, then stops here, before it reaches the terminal row.
                await using (var command = new MySqlCommand("SELECT id FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b) FOR UPDATE;", holder, transaction))
                {
                    command.Parameters.AddWithValue("@b", binding.ToString());
                    await command.ExecuteNonQueryAsync();
                }
                probing = Task.Run(() => web.ProbeAsync(node, new(binding, device, "com.android.browser", "9", platform, "test-v1",
                    DateTimeOffset.UtcNow, "ready"), Ct));
                await AppLeaseSqlTests.BlockedAsync(pool, "%FROM collector_android_web_bindings b JOIN collector_app_devices d%FOR UPDATE%", 1);
                beating = Task.Run(() => Beat(true));
                // The heartbeat has the terminal row and waits for the device row the probe holds (its locking read of the
                // row's state before the update, which is what the transition events are decided from).
                await AppLeaseSqlTests.BlockedAsync(pool, "%SELECT device_id,online,detail_state,%FROM collector_app_devices WHERE node_id=%FOR UPDATE%", 1);
                Assert.False(probing.IsCompleted || beating.IsCompleted);
                await transaction.CommitAsync();
            }
            Assert.Equal("accepted", await probing);
            Assert.Empty((await beating).IgnoredDevices);
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                """, ("@n", node));
            // The settings row is restored and the terminal's own rows are removed by RunAsync.
            // collector_session_health_events is append-only: a tenant that wrote one cannot be removed.
            if (await pool.CountAsync("SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())) == 0)
                await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    });
}
