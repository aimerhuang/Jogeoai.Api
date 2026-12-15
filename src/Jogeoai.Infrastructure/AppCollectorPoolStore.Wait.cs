using Jogeoai.Domain;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 终端轻心跳（候选等待模式，POST terminal/heartbeat）。不开事务、不加锁：一条节点 UPDATE、一条绑定 UPDATE（自动提交），再读一次节点记录判断 resync。
/// 不改变进程运行标识与启动时间（它们只由绑定上报写入），所以需要重新上报时 resync 会一直为 true，直到上报成功；不改绑定的健康状态与停止原因。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    /// <inheritdoc />
    public async Task<AppTerminalHeartbeatResult> TerminalHeartbeatAsync(AppTerminalHeartbeatCommand command, CancellationToken cancellationToken = default)
    {
        if (command.RunId is not { Length: >= 16 and <= 64 } runId || !runId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            throw new CollectorStoreException("INVALID_HEARTBEAT", "runId 必须为 16–64 个字母、数字、- 或 _。", 400);
        if (command.UptimeSeconds is < 0 or > 31_536_000)
            throw new CollectorStoreException("INVALID_HEARTBEAT", "uptimeSeconds 必须在 0–31536000 之间。", 400);
        if (command.CollectorBuildRevision is { } revision && revision.Trim() is not { Length: >= 1 and <= 128 })
            throw new CollectorStoreException("INVALID_HEARTBEAT", "collectorBuildRevision 必须为 1–128 个字符。", 400);
        if (command.InventoryRevision is not null && !AppInventoryRevision.IsWellFormed(command.InventoryRevision))
            throw new CollectorStoreException("INVALID_HEARTBEAT", "inventoryRevision 必须是 16 个小写十六进制字符。", 400);

        await using var c = database.CreateConnection();
        await c.OpenAsync(cancellationToken);
        await AppChannelSchema.RequireAsync(c, null, cancellationToken);
        await AppChannelSchema.RequireBindingApprovalAsync(c, null, cancellationToken);
        await AppChannelSchema.RequireDeviceStatusAsync(c, null, cancellationToken);
        var reportedHeartbeat = await CollectorRuntimeSettingsSchema.HasNodeReportColumnsAsync(c, null, cancellationToken)
            ? ", reported_heartbeat_seconds = @reported_heartbeat" : "";
        var touched = await ExecuteAsync(c, null, $"""
            UPDATE collector_app_nodes SET last_seen_at = UTC_TIMESTAMP(6), last_seen_ip = @ip, updated_at = UTC_TIMESTAMP(6){reportedHeartbeat}
            WHERE node_id = @node;
            """, cancellationToken, ("@ip", command.RemoteIp), ("@node", command.NodeId),
            ("@reported_heartbeat", CollectorRuntimeSettings.ReportedInterval(command.HeartbeatIntervalSeconds)));
        if (touched == 0) throw new CollectorStoreException("APP_NODE_NOT_FOUND", "采集终端不存在。", 404);
        // The terminal is alive, so are its registered and approved bindings: the 15-minute offline rule now rests on it.
        // Health, stop reasons and cooldowns are not touched; a device is not reported as ok here.
        await ExecuteAsync(c, null, """
            UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6)
            WHERE node_id = @node AND approved_at IS NOT NULL;
            """, cancellationToken, ("@node", command.NodeId));
        var inventory = await AppChannelSchema.HasCollectorWaitAsync(c, null, cancellationToken);
        var node = await QuerySingleAsync(c, null, $"""
            SELECT COALESCE(process_run_id, ''), {(inventory ? "COALESCE(inventory_revision, '')" : "''")}
            FROM collector_app_nodes WHERE node_id = @node;
            """, cancellationToken, ("@node", command.NodeId));
        var resync = node is null || node[0].Length == 0 || !string.Equals(node[0], runId, StringComparison.Ordinal)
            || inventory && !string.Equals(node[1], command.InventoryRevision ?? "", StringComparison.Ordinal);
        var runtime = (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, null, cancellationToken)).ToRuntime();
        return new AppTerminalHeartbeatResult(runtime, resync);
    }
}
