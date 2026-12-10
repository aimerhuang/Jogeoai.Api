using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页终端的在线心跳（迁移 068 的设计第 3.3 节）与运行参数的下发。心跳不依赖绑定：只跑网页采集的终端靠它显示在线，
/// 没有绑定的新终端靠它出现在设备列表里。
/// 审计事件与 App 绑定上报一致：新登记写 device_registered，已登记设备的在线状态翻转写 device_online / device_offline，
/// 只有详细状态变化写 device_state_changed；观察时间早于已记录时间、没有更新设备行的不写事件。
/// 加锁顺序与 App 绑定上报相同：终端行 → 设备行。探测与领取先锁设备行、再在同一条查询里锁绑定和终端行，两个方向相遇时由 InnoDB
/// 判定死锁，双方的事务方法都会整体重试；App 绑定上报与探测之间本来就是这个关系。
/// </summary>
public sealed partial class AndroidWebNodeStore
{
    /// <summary>一次在线心跳最多声明的模拟器数：终端设备配额的最大值。</summary>
    internal const int MaxHeartbeatDevices = AppPoolRules.MaxDevicesPerNodeLimit;

    // The observation time of one device: receipt time minus the age of the scan.
    private const string Observed = "(CAST(@at AS DATETIME(6)) - INTERVAL @age SECOND)";

    /// <inheritdoc/>
    public async Task<CollectorRuntimeIntervals> RuntimeAsync(CancellationToken ct)
        => (await CollectorRuntimeSettingsStore.CurrentAsync(database, ct)).ToRuntime();

    /// <inheritdoc/>
    public Task<AndroidWebHeartbeatResult> HeartbeatAsync(string node, AndroidWebHeartbeat heartbeat, string? remoteIp, CancellationToken ct)
    {
        var revision = heartbeat?.CollectorBuildRevision?.Trim();
        if (revision is not { Length: >= 1 and <= 128 } || heartbeat!.Devices is { Count: > MaxHeartbeatDevices })
            throw Invalid($"collectorBuildRevision 必须为 1–128 个字符，devices 最多 {MaxHeartbeatDevices} 条。");
        if (heartbeat.WebProtocol is < 1 or > 99 || heartbeat.Devices?.Any(device => device?.Sites is { Count: > MaxSitesPerDevice }) == true)
            throw Invalid($"webProtocol 必须为 1–99，每台模拟器的 sites 最多 {MaxSitesPerDevice} 条。");
        var devices = heartbeat.Devices ?? [];
        var terminal = heartbeat.Terminal;
        return Transaction(async (c, t, token) =>
        {
            // The same prerequisites as an App bindings report (049, 052 max_devices, 053 devices, 054 detail columns).
            await AppChannelSchema.RequireAsync(c, t, token);
            await AppChannelSchema.RequireBindingApprovalAsync(c, t, token);
            await AppChannelSchema.RequireEnrollmentAsync(c, t, token);
            await AppChannelSchema.RequireDeviceStatusAsync(c, t, token);
            // The node row lock of an App bindings report and of the operator's max-devices change: reports of one node
            // run one at a time, so the device quota cannot be passed concurrently.
            var locked = await QuerySingleAsync(c, t, "SELECT max_devices FROM collector_app_nodes WHERE node_id=@n FOR UPDATE;", token, ("@n", node))
                ?? throw new CollectorStoreException("APP_NODE_NOT_FOUND", "采集终端不存在。", 404);
            var maxDevices = int.Parse(locked[0], CultureInfo.InvariantCulture);
            // Without the 068 columns the heartbeat still refreshes the terminal; the self-reported intervals are not recorded.
            var reported = await CollectorRuntimeSettingsSchema.HasNodeReportColumnsAsync(c, t, token)
                ? ",reported_heartbeat_seconds=@heartbeat,reported_web_probe_seconds=@probe" : "";
            await ExecuteAsync(c, t, $"""
                UPDATE collector_app_nodes SET last_seen_at=UTC_TIMESTAMP(6),last_seen_ip=@ip,collector_build_revision=@revision,
                    updated_at=UTC_TIMESTAMP(6){reported} WHERE node_id=@n;
                """, token, ("@n", node), ("@ip", remoteIp), ("@revision", revision),
                ("@heartbeat", CollectorRuntimeSettings.ReportedInterval(terminal?.HeartbeatIntervalSeconds)),
                ("@probe", CollectorRuntimeSettings.ReportedInterval(terminal?.WebProbeIntervalSeconds)));
            var time = (await QuerySingleAsync(c, t, $"""
                SELECT DATE_FORMAT(last_seen_at,'%Y-%m-%d %H:%i:%s.%f'),{AppAdminSql.Iso("last_seen_at")} FROM collector_app_nodes WHERE node_id=@n;
                """, token, ("@n", node)))!;
            var ignored = await RecordHeartbeatDevices(c, t, node, maxDevices, devices, time[0], token);
            // 网站声明（迁移 070 且开关开启时）：协议 2 及以上的心跳是该终端的全量声明。其余情况忽略 sites，响应协议 1。
            var shared = await AndroidWebSharedSchema.SharedModeAsync(options.Value, c, t, token);
            IReadOnlyList<AndroidWebIgnoredSite> ignoredSites = shared && heartbeat.WebProtocol >= WebProtocol
                ? await DeclareSitesAsync(c, t, node, devices, ignored, token)
                : [];
            if (shared) await RecordWebReportAsync(c, t, node, heartbeat.WebProtocol, ignored, ignoredSites, token);
            var runtime = (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, t, token)).ToRuntime();
            return new AndroidWebHeartbeatResult(time[1], runtime, ignored) { WebProtocol = shared ? WebProtocol : 1, IgnoredSites = ignoredSites };
        }, ct);
    }

    // Same rule as the admin's binding registration, so a device registered here can be bound later.
    private static bool ValidDeviceId(string? id) => id is { Length: >= 1 and <= 128 } && id.Trim() == id && !id.Any(char.IsControl);

    private static async Task<IReadOnlyList<AppIgnoredDevice>> RecordHeartbeatDevices(MySqlConnection c, MySqlTransaction t, string node,
        int maxDevices, IReadOnlyList<AndroidWebHeartbeatDevice?> devices, string receivedAt, CancellationToken ct)
    {
        var ignored = new List<AppIgnoredDevice>();
        if (devices.Count == 0) return ignored;
        // As in the App report: an unchecked ID is never narrowed into VARCHAR(128), ordinals keep NULL or malformed entries
        // individually rejectable, and duplicates and the existing row are matched with exactly the column's collation.
        var ids = devices.Select(item => ValidDeviceId(item?.DeviceId) ? item!.DeviceId : null);
        var rows = await QueryRowsAsync(c, t, """
            SELECT j.pos, COUNT(*) OVER (PARTITION BY j.device), d.device_id IS NOT NULL
            FROM JSON_TABLE(@ids, '$[*]' COLUMNS (pos FOR ORDINALITY,
                device VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$')) j
            LEFT JOIN collector_app_devices d ON d.node_id=@node AND d.device_id=j.device ORDER BY j.pos;
            """, ct, ("@node", node), ("@ids", JsonSerializer.Serialize(ids)));
        var states = AppContractNames.All<AppDeviceDetailState>();
        foreach (var row in rows)
        {
            var item = devices[int.Parse(row[0], CultureInfo.InvariantCulture) - 1];
            var android = string.IsNullOrWhiteSpace(item?.AndroidVersion) ? null : item!.AndroidVersion!.Trim();
            var state = item?.State;
            var reason = !ValidDeviceId(item?.DeviceId) ? "INVALID_DEVICE"
                : int.Parse(row[1], CultureInfo.InvariantCulture) > 1 ? "DUPLICATE_DEVICE"
                : item!.ObservedAgeSeconds is < 0 or > 86400 || android is { Length: > 32 } || (state is null && item.Online is null) ? "INVALID_DEVICE"
                : state is not null && !states.Contains(state, StringComparer.Ordinal) ? "UNKNOWN_DEVICE_STATE" : null;
            if (reason is not null)
            {
                ignored.Add(new(item?.DeviceId, reason));
                continue;
            }
            // The detailed state decides when it is given; without it the coarse flag maps to the two states a probe writes.
            var online = state is null ? item!.Online!.Value : state == "ready";
            var detail = state ?? (online ? "ready" : "not_running");
            object[] values = [("@node", node), ("@device", item!.DeviceId), ("@online", online),
                ("@detail", detail), ("@android", android), ("@at", receivedAt),
                ("@age", item.ObservedAgeSeconds ?? 0)];
            if (Flag(row[2]))
            {
                // Same rule as a probe: only an observation that is not older than the recorded one changes the row.
                // The row is locked and read first (terminal row → device row, the order of the update itself), so the
                // state it had before this observation, and whether the observation applies, are exact.
                var before = await QuerySingleAsync(c, t, $"""
                    SELECT device_id,online,detail_state,{AppAdminSql.Iso("status_changed_at")},{AppAdminSql.Iso("detail_changed_at")},
                           last_reported_at IS NULL OR last_reported_at<={Observed}
                    FROM collector_app_devices WHERE node_id=@node AND device_id=@device FOR UPDATE;
                    """, ct, values);
                // An older observation changes nothing and leaves no event.
                if (before is null || !Flag(before[5])) continue;
                // The heartbeat never touches a binding: whether a binding may be dispatched still depends on its own probe.
                await ExecuteAsync(c, t, $"""
                    UPDATE collector_app_devices SET status_changed_at=IF(online<>@online,{Observed},status_changed_at),
                      detail_changed_at=IF(NOT(detail_state<=>@detail),{Observed},detail_changed_at),online=@online,detail_state=@detail,
                      last_reported_at={Observed},android_version=COALESCE(@android,android_version),updated_at=UTC_TIMESTAMP(6)
                    WHERE node_id=@node AND device_id=@device AND (last_reported_at IS NULL OR last_reported_at<={Observed});
                    """, ct, values);
                // The same events as an App bindings report: device_online / device_offline when the online state flips,
                // device_state_changed when only the detailed state changes. Named by the stored device id.
                await AppCollectorPoolStore.DeviceChangedEventAsync(c, t, node, before[0], Flag(before[1]), online,
                    AppAdminSql.Text(before[2]), detail, AppAdminSql.Text(before[3]), AppAdminSql.Text(before[4]), ct);
                continue;
            }
            // A device the terminal has not registered yet: the quota check shared with the App bindings report.
            if (!await AppCollectorPoolStore.DeviceWithinQuotaAsync(c, t, node, item.DeviceId!, maxDevices, ct))
            {
                ignored.Add(new(item.DeviceId, AppPoolRules.DeviceLimitExceededCode));
                continue;
            }
            try
            {
                await ExecuteAsync(c, t, $"""
                    INSERT INTO collector_app_devices(node_id,device_id,online,status_changed_at,last_reported_at,android_version,
                        detail_state,detail_changed_at,created_at,updated_at)
                    VALUES(@node,@device,@online,{Observed},{Observed},@android,@detail,{Observed},@at,@at);
                    """, ct, values);
            }
            // The admin's binding registration inserts device rows without the node lock. A row that appeared between the
            // lookup and this insert is kept as it is; the next heartbeat updates it.
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { continue; }
            await AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent("device_registered",
                AppCollectorPoolStore.NodeActor(node), node,
                Detail: new { deviceId = item.DeviceId, online, source = "android_web_heartbeat" }), ct);
        }
        return ignored;
    }
}
