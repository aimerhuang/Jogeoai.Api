using System.Text.Json;
using MySqlConnector;
using Jogeoai.Application;
using Jogeoai.Domain;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AppCollectorPoolStore
{
    // Both the binding list and the device list expose the same dispatch fence used by the lease path.
    private static readonly string DeviceFenceJoin = $"""
        LEFT JOIN (SELECT node_id AS fence_node, device_id AS fence_device,
                          MAX({LastPossibleSend}) + INTERVAL {AppPoolRules.DeviceCooldownSeconds} SECOND AS until_at
                   FROM collector_app_device_attempts
                   WHERE lease_until > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.DeviceCooldownSeconds} SECOND
                   GROUP BY node_id, device_id) fence
        """;

    private static async Task<IReadOnlyList<AppIgnoredDevice>> RecordDevicesAsync(MySqlConnection c, MySqlTransaction t, string nodeId, IReadOnlyList<ValidBinding> observations,
        IReadOnlyList<AppDeviceReport?>? devices, string receivedAt, CancellationToken ct)
    {
        var bindingJson = JsonSerializer.Serialize(observations.Select(item => new
        {
            device = item.DeviceId, online = item.Health != AppBindingStopReason.DeviceOffline, android = item.Android,
        }));
        var ignored = new List<AppIgnoredDevice>();
        var valid = new List<AppDeviceReport>();
        if (devices is { Count: > AppPoolRules.MaxReportedBindings })
            await InsertEventAsync(c, t, new AppEvent("device_report_rejected", NodeActor(nodeId), nodeId,
                Detail: new { count = devices.Count }), ct);
        else if (devices is { Count: > 0 })
        {
            // Never narrow an unchecked ID into VARCHAR(128). Keep ordinals so NULL or malformed entries are
            // individually rejected, and compare duplicate names with exactly the database column's collation.
            var ids = devices.Select(item => item?.DeviceId is { Length: >= 1 and <= 128 } id ? id : null);
            var classifications = await QueryRowsAsync(c, t, """
                SELECT j.pos, COUNT(*) OVER (PARTITION BY j.device),
                       EXISTS (SELECT 1 FROM collector_app_bindings b WHERE b.node_id = @node AND b.device_id = j.device)
                FROM JSON_TABLE(@ids, '$[*]' COLUMNS (pos FOR ORDINALITY,
                    device VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$')) j ORDER BY j.pos;
                """, ct, ("@node", nodeId), ("@ids", JsonSerializer.Serialize(ids)));
            foreach (var row in classifications)
            {
                var item = devices[Int(row[0]) - 1];
                var reason = item?.DeviceId is not { Length: >= 1 and <= 128 } ? "INVALID_DEVICE"
                    : Int(row[1]) > 1 ? "DUPLICATE_DEVICE"
                    : item.ObservedAgeSeconds is null or < 0 or > 86400 ? "INVALID_DEVICE"
                    : !AppContractNames.All<AppDeviceDetailState>().Contains(item.State, StringComparer.Ordinal) ? "UNKNOWN_DEVICE_STATE"
                    : !Flag(row[2]) ? "DEVICE_NOT_REGISTERED" : null;
                if (reason is not null) ignored.Add(new(item?.DeviceId, reason));
                else valid.Add(item!);
            }
        }
        var rows = await QueryRowsAsync(c, t, $"""
            WITH observations AS (
                SELECT device, MAX(online) AS online, MAX(android) AS android FROM JSON_TABLE(@bindings, '$[*]' COLUMNS (
                    device VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$.device',
                    online TINYINT PATH '$.online', android VARCHAR(32) PATH '$.android')) b GROUP BY device
            ), details AS (
                SELECT device, state, age FROM JSON_TABLE(@devices, '$[*]' COLUMNS (
                    device VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$.deviceId',
                    state VARCHAR(32) PATH '$.state', age INT PATH '$.observedAgeSeconds')) s
            ), affected AS (
                SELECT device FROM observations UNION SELECT device FROM details UNION
                SELECT device_id FROM collector_app_devices WHERE node_id = @node AND detail_state IS NOT NULL
            )
            SELECT a.device, COALESCE(s.state = 'ready', b.online, d.online), b.android, d.online, {Iso("d.status_changed_at")},
                   d.detail_state, s.state, {Iso("d.detail_changed_at")}, s.age, b.device IS NOT NULL OR s.device IS NOT NULL,
                   d.android_version
            FROM affected a
            LEFT JOIN observations b ON b.device = a.device LEFT JOIN details s ON s.device = a.device
            LEFT JOIN collector_app_devices d ON d.node_id = @node AND d.device_id = a.device
            WHERE EXISTS (SELECT 1 FROM collector_app_bindings k WHERE k.node_id = @node AND k.device_id = a.device);
            """, ct, ("@node", nodeId), ("@bindings", bindingJson), ("@devices", JsonSerializer.Serialize(valid, Web)));
        // Devices whose state did not change only get their report time, in one statement however many there are.
        var same = rows.Where(row => row[3].Length > 0 && Flag(row[1]) == Flag(row[3]) && row[5] == row[6] && (row[2].Length == 0 || row[2] == row[10])).ToArray();
        if (same.Length > 0)
            await ExecuteAsync(c, t, """
                UPDATE collector_app_devices d
                JOIN JSON_TABLE(@same, '$[*]' COLUMNS (device VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$.device',
                    observed TINYINT PATH '$.observed')) j ON d.device_id = j.device
                SET d.last_reported_at = IF(j.observed, @at, d.last_reported_at), d.updated_at = @at
                WHERE d.node_id = @node;
                """, ct, ("@node", nodeId), ("@at", receivedAt),
                ("@same", JsonSerializer.Serialize(same.Select(row => new { device = row[0], observed = Flag(row[9]) ? 1 : 0 }))));
        foreach (var row in rows.Except(same))
        {
            var device = row[0];
            var online = Flag(row[1]);
            var fromState = AppAdminSql.Text(row[5]);
            var toState = AppAdminSql.Text(row[6]);
            object[] values = [("@node", nodeId), ("@device", device), ("@online", online), ("@android", AppAdminSql.Text(row[2])),
                ("@at", receivedAt), ("@state", toState), ("@age", AppAdminSql.IntOrNull(row[8])), ("@observed", Flag(row[9]))];
            if (row[3].Length == 0)
            {
                await ExecuteAsync(c, t, """
                    INSERT INTO collector_app_devices (node_id, device_id, online, status_changed_at, last_reported_at, android_version,
                        detail_state, detail_changed_at, created_at, updated_at)
                    VALUES (@node, @device, @online, @at, @at, @android, @state, CAST(@at AS DATETIME(6)) - INTERVAL @age SECOND, @at, @at);
                    """, ct, values);
                await InsertEventAsync(c, t, new AppEvent("device_registered", NodeActor(nodeId), nodeId,
                    Detail: new { deviceId = device, online }), ct);
                continue;
            }
            await ExecuteAsync(c, t, """
                UPDATE collector_app_devices SET status_changed_at = IF(online = @online, status_changed_at, @at), online = @online,
                    detail_changed_at = CASE WHEN @state IS NULL THEN NULL WHEN detail_state <=> @state THEN detail_changed_at
                        ELSE CAST(@at AS DATETIME(6)) - INTERVAL @age SECOND END, detail_state = @state,
                    last_reported_at = IF(@observed, @at, last_reported_at), android_version = COALESCE(@android, android_version), updated_at = @at
                WHERE node_id = @node AND device_id = @device;
                """, ct, values);
            await DeviceChangedEventAsync(c, t, nodeId, device, Flag(row[3]), online, fromState, toState,
                AppAdminSql.Text(row[4]), AppAdminSql.Text(row[7]), ct);
        }
        return ignored;
    }

    /// <summary>
    /// 已登记设备的状态变化事件，App 绑定上报与网页终端的在线心跳共用：在线状态翻转写 device_online / device_offline；在线状态不变而
    /// 详细状态变化写 device_state_changed；两者都没变时不写。actor 是终端，detail 为 deviceId、fromState、toState 和 since
    /// （变化之前那个状态开始的时间：翻转时取原在线状态的开始时间，否则取原详细状态的开始时间）。调用方只在设备行确实被这次观察更新时调用。
    /// </summary>
    /// <returns>是否写了事件。</returns>
    internal static async Task<bool> DeviceChangedEventAsync(MySqlConnection c, MySqlTransaction t, string nodeId, string device,
        bool wasOnline, bool online, string? fromState, string? toState, string? onlineSince, string? stateSince, CancellationToken ct)
    {
        var flipped = wasOnline != online;
        if (!flipped && fromState == toState) return false;
        var kind = flipped ? (online ? "device_online" : "device_offline") : "device_state_changed";
        await InsertEventAsync(c, t, new AppEvent(kind, NodeActor(nodeId), nodeId,
            Detail: new { deviceId = device, fromState, toState, since = flipped ? onlineSince : stateSince }), ct);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppDeviceView>> ListDevicesAsync(string? nodeId, AppDeviceState? state,
        CancellationToken cancellationToken = default)
    {
        if (nodeId is not null) nodeId = RequireNodeId(nodeId);
        await using var c = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireEnrollmentAsync(c, null, cancellationToken);
        await AppChannelSchema.RequireDeviceStatusAsync(c, null, cancellationToken);
        var rows = await QueryRowsAsync(c, null, $"""
            SELECT n.node_id, n.display_name, d.device_id,
                   IF(({AppAdminSql.TerminalState}) = 'online', IF(d.online, 'online', 'offline'), 'unknown') AS device_state,
                   d.online, {Iso("d.status_changed_at")}, {Iso("d.last_reported_at")}, d.android_version,
                   COALESCE(k.total, 0), COALESCE(k.active, 0), COALESCE(k.stopped, 0), {Iso("k.last_success")},
                   {Iso("IF(fence.until_at > UTC_TIMESTAMP(6), fence.until_at, NULL)")},
                   {AppAdminSql.TerminalState}, d.detail_state, {Iso("d.detail_changed_at")}, lease.platform_code, {Iso("lease.leased_at")}
            FROM collector_app_devices d JOIN collector_app_nodes n ON n.node_id = d.node_id
            {AppAdminSql.NodeBindingsJoin}
            LEFT JOIN (SELECT node_id, device_id, COUNT(*) AS total, SUM(status = 'active') AS active,
                              SUM(status = 'stopped' AND stop_reason <> 'device_offline') AS stopped, MAX(last_success_at) AS last_success
                       FROM collector_app_bindings GROUP BY node_id, device_id) k ON k.node_id = d.node_id AND k.device_id = d.device_id
            {DeviceFenceJoin} ON fence.fence_node = d.node_id AND fence.fence_device = d.device_id
            LEFT JOIN LATERAL (
                SELECT task.platform_code, a.leased_at FROM collector_app_device_attempts a
                JOIN collector_tasks task ON task.id = a.task_id AND task.lease_version = a.lease_version
                    AND task.lease_app_binding_id = a.binding_id AND {NodeTaskSql("task")}
                    AND task.status IN ('leased','collecting') AND task.lease_until > UTC_TIMESTAMP(6)
                WHERE a.node_id = d.node_id AND a.device_id = d.device_id ORDER BY a.leased_at DESC, a.task_id LIMIT 1
            ) lease ON TRUE
            WHERE @node IS NULL OR n.node_id = @node
            HAVING @state IS NULL OR device_state = @state
            ORDER BY COALESCE(n.display_name, n.node_id), n.node_id, d.device_id;
            """, cancellationToken, ("@node", nodeId), ("@state", state.HasValue ? AppContractNames.ToStorage(state.Value) : null),
                ("@stale", await TerminalStaleSecondsAsync(c, cancellationToken)));
        return rows.Select(row =>
        {
            var state = Enum.Parse<AppDeviceState>(row[3], true);
            if (!AppContractNames.TryParse<AppTerminalState>(row[13], out var terminal))
                throw new InvalidOperationException("无法识别终端状态。");
            var platform = state == AppDeviceState.Online ? AppAdminSql.Text(row[16]) : null;
            return new AppDeviceView(row[0], AppAdminSql.Text(row[1]), row[2], state, Flag(row[4]), ParseIso(row[5]), ParseIso(row[6]),
                AppAdminSql.Text(row[7]), Int(row[8]), Int(row[9]), Int(row[10]), ParseIsoOrNull(row[11]), ParseIsoOrNull(row[12]))
            {
                TerminalState = terminal, DetailState = AppContractNames.TryParse<AppDeviceDetailState>(row[14], out var detail) ? detail : null,
                DetailChangedAt = ParseIsoOrNull(row[15]), Activity = state != AppDeviceState.Online ? null :
                    platform is null ? AppDeviceActivity.Idle : AppDeviceActivity.Collecting,
                ActivityPlatformCode = platform, ActivitySince = platform is null ? null : ParseIsoOrNull(row[17]),
            };
        }).ToArray();
    }
}
