using System.Collections.Concurrent;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 失败重试预算（AppChannel:RetryPolicy，迁移 079 之后才生效）：在失败上报的同一事务里，对「发题前 contract_changed」执行
/// 任务预算、绑定连续异常的暂停 / 停止与同平台聚合告警。计数全部来自数据库（设备尝试的 failure_code / failure_phase / failed_at、
/// 绑定的 last_success_at、审计事件），所以不受进程重启、终端心跳或其他绑定成功的影响；重复或过期的回执在进入这里之前就按 stale 返回，不重复计数。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    /// <summary>同平台发题前契约异常聚合告警的窗口（分钟）与阈值（不同设备数）。</summary>
    internal const int PlatformContractWarnWindowMinutes = 10;
    internal const int PlatformContractWarnDevices = 2;

    // One warning per platform per window and per process.
    private static readonly ConcurrentDictionary<string, DateTimeOffset> PlatformContractWarnings = new(StringComparer.Ordinal);

    // The moment a binding's streak starts over: its last accepted result, or the last time an operator resumed it.
    private const string StreakResetSql = """
        GREATEST(COALESCE((SELECT last_success_at FROM collector_app_bindings WHERE id = UUID_TO_BIN(@binding)), '1000-01-01'),
                 COALESCE((SELECT MAX(r.occurred_at) FROM collector_app_events r
                           WHERE r.binding_id = UUID_TO_BIN(@binding) AND r.event_kind = 'binding_resumed' AND r.actor LIKE 'operator%'),
                          '1000-01-01'))
        """;

    /// <summary>
    /// 任务预算：该任务（跨设备）累计的发题前 contract_changed 达到 <see cref="AppRetryPolicy.TaskContractBudget"/> 时，任务停到截止
    /// （next_attempt_at = deadline_at，last_block_reason = contract_retry_paused），写事件 task_contract_retry_paused。
    /// 截止时由现有的截止处理记为未采集并释放积分。首版没有截止前的恢复入口。返回任务是否因此停到截止：不会再在本渠道重试，
    /// 由调用方尝试转备用渠道。转备用之后只统计备用渠道上的尝试。
    /// </summary>
    private static async Task<bool> ApplyTaskContractBudgetAsync(MySqlConnection c, MySqlTransaction t, string nodeId, BindingRow binding,
        ReportedTaskRow task, AppRetryPolicy policy, CancellationToken ct)
    {
        if (policy.TaskContractBudget <= 0) return false;
        var sinceTransfer = await PlatformRouteSchema.IsMigratedAsync(c, t, ct) ? $" AND {PlatformTaskTransfer.SinceTransferSql("attempt")}" : "";
        var count = (int)(await QuerySingleAsync(c, t, $"""
            SELECT COUNT(*) FROM collector_app_device_attempts attempt
            WHERE task_id = UUID_TO_BIN(@task) AND failure_code = 'contract_changed' AND failure_phase = 'pre_send'{sinceTransfer};
            """, ct, ("@task", task.Id.ToString())) is { } row ? long.Parse(row[0], System.Globalization.CultureInfo.InvariantCulture) : 0);
        if (!policy.TaskBudgetExhausted(count)) return false;
        await ExecuteAsync(c, t, $"""
            UPDATE collector_tasks SET next_attempt_at = GREATEST(next_attempt_at, deadline_at), last_block_reason = '{AppTaskBlockReasons.ContractRetryPaused}',
                updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@task) AND status = 'retryable_failed' AND deadline_at IS NOT NULL;
            """, ct, ("@task", task.Id.ToString()));
        await InsertEventAsync(c, t, new AppEvent("task_contract_retry_paused", NodeActor(nodeId), nodeId, binding.Id, binding.PlatformCode, task.Id,
            new { preSendContractFailures = count, budget = policy.TaskContractBudget }), ct);
        return true;
    }

    /// <summary>
    /// 绑定连续异常：最近 <see cref="AppRetryPolicy.BindingContractStreak"/> 次已结束的尝试都是窗口内的发题前契约异常 → 冷却
    /// <see cref="AppRetryPolicy.BindingContractPauseMinutes"/> 分钟并写 contract_paused；上次清零之后已暂停过（期满后的那一次试探又失败）→ 停止，
    /// 停止原因 contract_changed，写 contract_review_required，只有运营恢复（之后的 ok 上报不解除，见 Bindings）。只在绑定仍为 active 时处理：
    /// 更严格的停止原因不被覆盖。返回停止时的停止原因，其余为空。
    /// </summary>
    private static async Task<AppBindingStopReason?> ApplyBindingContractStreakAsync(MySqlConnection c, MySqlTransaction t, string nodeId,
        BindingRow binding, AppRetryPolicy policy, CancellationToken ct)
    {
        var id = ("@binding", (object)binding.Id.ToString());
        var paused = await QuerySingleAsync(c, t, $"""
            SELECT 1 FROM collector_app_events
            WHERE binding_id = UUID_TO_BIN(@binding) AND event_kind = 'contract_paused' AND occurred_at > {StreakResetSql} LIMIT 1;
            """, ct, id) is not null;
        var latest = (await QueryRowsAsync(c, t, $"""
            SELECT failure_code = 'contract_changed' AND failure_phase = 'pre_send',
                   failed_at > UTC_TIMESTAMP(6) - INTERVAL @window MINUTE
            FROM collector_app_device_attempts
            WHERE binding_id = UUID_TO_BIN(@binding) AND failed_at IS NOT NULL AND failed_at > {StreakResetSql}
            ORDER BY failed_at DESC
            LIMIT @streak;
            """, ct, id, ("@window", policy.BindingContractWindowMinutes), ("@streak", policy.BindingContractStreak)))
            .Select(row => (Flag(row[0]), Flag(row[1]))).ToArray();
        switch (policy.BindingAction(true, binding.Status == "active", paused, latest))
        {
            case AppBindingContractAction.Pause:
                await ExecuteAsync(c, t, """
                    UPDATE collector_app_bindings
                    SET cooldown_until = GREATEST(COALESCE(cooldown_until, UTC_TIMESTAMP(6)), UTC_TIMESTAMP(6) + INTERVAL @pause MINUTE),
                        updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@binding) AND status = 'active';
                    """, ct, id, ("@pause", policy.BindingContractPauseMinutes));
                await InsertEventAsync(c, t, new AppEvent("contract_paused", NodeActor(nodeId), nodeId, binding.Id, binding.PlatformCode,
                    Detail: new { streak = policy.BindingContractStreak, windowMinutes = policy.BindingContractWindowMinutes,
                        pauseMinutes = policy.BindingContractPauseMinutes }), ct);
                return null;
            case AppBindingContractAction.Stop:
                var stopped = await ExecuteAsync(c, t, """
                    UPDATE collector_app_bindings
                    SET status = 'stopped', stop_reason = 'contract_changed', stopped_at = COALESCE(stopped_at, UTC_TIMESTAMP(6)),
                        updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@binding) AND status = 'active';
                    """, ct, id);
                if (stopped == 0) return null;
                await InsertEventAsync(c, t, new AppEvent("contract_review_required", NodeActor(nodeId), nodeId, binding.Id, binding.PlatformCode,
                    Detail: new { from = (string?)null, to = "contract_changed", source = "retry_policy" }), ct);
                return AppBindingStopReason.ContractChanged;
            default:
                return null;
        }
    }

    /// <summary>
    /// 同平台聚合告警：窗口内同一平台、同一已审阅版本有不少于 2 台不同设备出现发题前契约异常时记一条警告日志（每个平台每个窗口在本进程最多一条）。
    /// 不自动暂停平台。
    /// </summary>
    private async Task WarnPlatformContractChangesAsync(MySqlConnection c, MySqlTransaction t, string platformCode, CancellationToken ct)
    {
        if (logger is null) return;
        var now = DateTimeOffset.UtcNow;
        if (PlatformContractWarnings.TryGetValue(platformCode, out var last) && now - last < TimeSpan.FromMinutes(PlatformContractWarnWindowMinutes)) return;
        // App bindings only (090): a web account's page is not the App's.
        var rows = await QueryRowsAsync(c, t, $"""
            SELECT COALESCE(b.reviewed_app_version, ''), COUNT(DISTINCT a.node_id, a.device_id)
            FROM collector_app_bindings b
            JOIN collector_app_device_attempts a ON a.binding_id = b.id
            WHERE b.platform_code = @platform{await AppBindingChannelSql.AppOnlyAsync(c, t, "b", ct)} AND a.failed_at > UTC_TIMESTAMP(6) - INTERVAL @window MINUTE
              AND a.failure_code = 'contract_changed' AND a.failure_phase = 'pre_send'
            GROUP BY COALESCE(b.reviewed_app_version, '')
            HAVING COUNT(DISTINCT a.node_id, a.device_id) >= @devices;
            """, ct, ("@platform", platformCode), ("@window", PlatformContractWarnWindowMinutes), ("@devices", PlatformContractWarnDevices));
        if (rows.Count == 0) return;
        PlatformContractWarnings[platformCode] = now;
        foreach (var row in rows)
            logger.LogWarning("App platform {PlatformCode} (reviewed version {ReviewedVersion}): {Devices} devices reported a pre-send contract change within {Window} minutes; the page may have changed.",
                platformCode, row[0].Length == 0 ? "-" : row[0], row[1], PlatformContractWarnWindowMinutes);
    }
}
