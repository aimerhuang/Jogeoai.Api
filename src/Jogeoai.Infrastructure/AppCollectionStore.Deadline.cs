using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>截止处理（design 4.3）：周期结束仍未成功的 App 检测置为未采集。</summary>
public sealed partial class AppCollectionStore
{
    /// <summary>Tasks handled per transaction.</summary>
    internal const int DeadlineBatchSize = 50;

    // One worker pass handles at most this many batches; the rest waits for the next pass (30 s later).
    private const int MaxDeadlineBatches = 20;

    /// <inheritdoc />
    public async Task<int> ExpireOverdueTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Before 049 there is neither a deadline column nor an App task.
        if (!await AppChannelSchema.IsMigratedAsync(connection, null, cancellationToken)) return 0;
        if (appChannel?.Value is { CandidateWait.Enabled: true } options) await StampDeadlineBlockReasonsAsync(connection, options, cancellationToken);
        var expired = 0;
        for (var batch = 0; batch < MaxDeadlineBatches; batch++)
        {
            var handled = await ExpireBatchAsync(connection, cancellationToken);
            expired += handled;
            if (handled < DeadlineBatchSize) break;
        }
        // Do not let a large retry queue delay the normal deadline pass. Without the
        // device history (051) or approvals (052), exhaustion cannot be proved.
        if (await AppChannelSchema.HasDeviceDispatchAsync(connection, null, cancellationToken)
            && await AppChannelSchema.HasBindingApprovalAsync(connection, null, cancellationToken))
        {
            var modes = await AppChannelSchema.HasAnswerModeControlAsync(connection, null, cancellationToken);
            var policy = appChannel?.Value.RetryPolicy is { Enabled: true } retry
                && await AppChannelSchema.HasCollectorWaitAsync(connection, null, cancellationToken)
                ? retry.ToPolicy() : AppRetryPolicy.Disabled;
            expired += await ExpireBatchAsync(connection, cancellationToken, ExhaustedSql(modes), policy.NotSentCap);
        }
        return expired;
    }

    /// <summary>截止前补齐阻塞原因时提前的秒数：截止时点在这之内的任务先补齐。</summary>
    internal const int DeadlineStampLeadSeconds = 60;

    /// <summary>
    /// 等待模式（AppChannel:CandidateWait:Enabled）下截止核算前的一步：开放租户里截止时点已到或 60 秒内将到、仍在等待且还没有阻塞原因的任务，
    /// 按此刻的状态补齐 platform_paused / platform_unavailable / binding_stopped（平台没有可用绑定，带要求模式的任务还要求可领它的绑定）/
    /// credit_insufficient（<see cref="AppDeadlineBlockRules.Resolve"/>）。旧模式下空领取已经写下这些原因，这里只处理仍为空的行，幂等。
    /// 一个事务，最多 <see cref="AppCollectorPoolStore.BlockReasonBatch"/> 条，跳过被别的事务锁住的任务。
    /// </summary>
    private static async Task StampDeadlineBlockReasonsAsync(MySqlConnection c, AppChannelOptions options, CancellationToken ct)
    {
        var tenants = options.Scope();
        if (tenants.IsEmpty) return;
        // The usable-binding check reads approved_at (052); without it the query would fail on every pass and so stop the deadline
        // pass itself.
        if (!await AppChannelSchema.HasBindingApprovalAsync(c, null, ct)) return;
        var answerModes = await AppChannelSchema.HasAnswerModeControlAsync(c, null, ct);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var tasks = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(task.id), task.platform_code, {(answerModes ? "task.required_answer_mode IS NOT NULL" : "0")},
                   NOT {AppDispatchSql.HeldItemExists} AND {AppDispatchSql.TenantLacksCredit(answerModes)}
            FROM collector_tasks task
            WHERE task.channel = '{AppChannelDefinition.CollectorChannel}' AND {tenants.Filter("task.tenant_id", "tenant")}
              AND task.deadline_at <= UTC_TIMESTAMP(6) + INTERVAL {DeadlineStampLeadSeconds} SECOND AND task.last_block_reason IS NULL
              AND (task.status IN ('pending', 'retryable_failed')
                   OR (task.status IN ('leased', 'collecting') AND task.lease_until <= UTC_TIMESTAMP(6)))
            ORDER BY task.deadline_at, task.id
            LIMIT {AppCollectorPoolStore.BlockReasonBatch}
            FOR UPDATE OF task SKIP LOCKED;
            """, ct, [.. tenants.Parameters("tenant").Select(parameter => (object)parameter), .. AppDispatchSql.PriceParameters()]);
        var platforms = new Dictionary<string, (bool Paused, bool Entry, bool Usable, bool ModeUsable)>(StringComparer.Ordinal);
        foreach (var platform in tasks.Select(row => row[1]).Distinct(StringComparer.Ordinal))
        {
            var state = (await QuerySingleAsync(c, t, $"""
                SELECT COALESCE((SELECT paused_at IS NOT NULL FROM collector_app_platform_states WHERE platform_code = @platform), 0),
                       EXISTS (SELECT 1 FROM collector_platform_entries WHERE platform_code = @platform
                               AND channel = '{AppChannelDefinition.CollectorChannel}' AND region = 'cn' AND enabled = TRUE),
                       EXISTS (SELECT 1 FROM collector_app_bindings WHERE platform_code = @platform AND status = 'active' AND approved_at IS NOT NULL
                               AND last_seen_at > UTC_TIMESTAMP(6) - INTERVAL @offline MINUTE),
                       {(answerModes ? """
                           COALESCE((SELECT answer_mode_control FROM collector_app_platform_states WHERE platform_code = @platform), 0) = 1
                           AND EXISTS (SELECT 1 FROM collector_app_bindings WHERE platform_code = @platform AND answer_mode_control = 1
                                       AND status = 'active' AND approved_at IS NOT NULL AND last_seen_at > UTC_TIMESTAMP(6) - INTERVAL @offline MINUTE)
                           """ : "0")};
                """, ct, ("@platform", platform), ("@offline", AppPoolRules.BindingOfflineMinutes)))!;
            platforms[platform] = (Flag(state[0]), Flag(state[1]), Flag(state[2]), Flag(state[3]));
        }
        foreach (var group in tasks.Select(row =>
                 {
                     var p = platforms[row[1]];
                     return (Id: row[0], Reason: AppDeadlineBlockRules.Resolve(p.Paused, p.Entry, Flag(row[2]) ? p.ModeUsable : p.Usable, Flag(row[3])));
                 })
                 .Where(item => item.Reason is not null).GroupBy(item => item.Reason!))
        {
            var ids = group.Select(item => item.Id).ToArray();
            await ExecuteAsync(c, t, $"""
                UPDATE collector_tasks SET last_block_reason = @reason, updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({string.Join(", ", ids.Select((_, i) => $"UUID_TO_BIN(@id{i})"))}) AND last_block_reason IS NULL;
                """, ct, [("@reason", group.Key), .. ids.Select((id, i) => (object)($"@id{i}", id))]);
        }
        await t.CommitAsync(ct);
    }

    private static bool Flag(string value) => value is "1" or "True" or "true";

    // A requeue is not a new send authorization. Allow one full UI recovery window
    // for a new binding before releasing the check. Offline, busy and cooling devices
    // still count as potential candidates. A binding waiting for human intervention
    // cannot retry by itself. Never infer exhaustion just from an empty/paused pool.
    private static string ExhaustedSql(bool modes)
    {
        // A temporary not_sent gap delays a retry; it never exhausts the device.
        var capable = modes ? " AND (task.required_answer_mode IS NULL OR b.answer_mode_control = 1)" : "";
        return $"""
            task.status = 'retryable_failed' AND task.deadline_at > UTC_TIMESTAMP(6)
            AND task.lease_owner IS NULL AND task.lease_until IS NULL AND task.failure_count > 0
            AND task.next_attempt_at <= UTC_TIMESTAMP(6) - INTERVAL 15 MINUTE
            AND EXISTS (SELECT 1 FROM collector_app_device_attempts last_try
                WHERE last_try.task_id = task.id AND last_try.lease_version = task.lease_version
                  AND last_try.failed_at <= UTC_TIMESTAMP(6) - INTERVAL 15 MINUTE)
            AND EXISTS (SELECT 1 FROM collector_app_bindings b
                WHERE b.platform_code = task.platform_code AND b.approved_at IS NOT NULL AND b.status = 'active'{capable})
            AND NOT EXISTS (SELECT 1 FROM collector_app_bindings b
                WHERE b.platform_code = task.platform_code AND b.approved_at IS NOT NULL{capable}
                  AND (b.status = 'active' OR b.stop_reason NOT IN ('login_required', 'challenge_required', 'disabled_by_operator', 'emulator_rejected'))
                  AND {AppDispatchSql.DeviceMayTake("b.node_id", "b.device_id", notSentGap: false)})
            """;
    }

    private const string OverdueSql = """
        task.deadline_at <= UTC_TIMESTAMP(6)
        AND (task.status IN ('pending', 'retryable_failed', 'terminal_failed')
             OR (task.status IN ('leased', 'collecting') AND task.lease_until <= UTC_TIMESTAMP(6)))
        """;

    // One batch in one READ COMMITTED transaction. Lock order: task → the tenant's credit account (the reservation is
    // released) → check (and the brand's analysis state, inside AnalysisEnqueue) → run, runs in id order.
    private static async Task<int> ExpireBatchAsync(MySqlConnection c, CancellationToken ct,
        string predicate = OverdueSql, int maxNotSent = AppPoolRules.MaxNotSentAttemptsPerDevice)
    {
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // The App claim index starts with the channel, so only App tasks are read and locked; a web task is never touched.
        // A task whose lease has not expired is left for a later pass, as is a task another worker is handling (SKIP LOCKED).
        // The check must still be open: an overdue task is handled exactly once.
        var tasks = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(task.id), BIN_TO_UUID(task.tenant_id), BIN_TO_UUID(task.run_id), BIN_TO_UUID(task.check_id),
                   task.failure_count, task.last_block_reason, task.last_error_code
            FROM collector_tasks task FORCE INDEX (ix_collector_tasks_app_claim)
            WHERE task.channel = '{AppChannelDefinition.CollectorChannel}'
              AND {predicate}
              AND EXISTS (SELECT 1 FROM visibility_checks c WHERE c.id = task.check_id AND c.status IN ('pending', 'running'))
            ORDER BY task.deadline_at, task.id
            LIMIT @limit
            FOR UPDATE OF task SKIP LOCKED;
            """, ct, ("@limit", DeadlineBatchSize), ("@maxNotSent", maxNotSent));
        var cancelled = 0;
        var runs = new SortedSet<string>(StringComparer.Ordinal);
        // Tenant by tenant: each task locks its tenant's credit account, so two passes take the accounts in the same order.
        foreach (var task in tasks.OrderBy(task => task[1], StringComparer.Ordinal))
        {
            var code = AppNotCollectedRules.Resolve(int.Parse(task[4], CultureInfo.InvariantCulture),
                task[5].Length == 0 ? null : task[5], task[6].Length == 0 ? null : task[6]);
            if (!await MarkNotCollectedAsync(c, t, Guid.Parse(task[0]), Guid.Parse(task[1]), Guid.Parse(task[3]), code, ct)) continue;
            runs.Add(task[2]);
            cancelled++;
        }
        foreach (var run in runs) await UpdateRunStatusAsync(c, t, Guid.Parse(run), ct);
        await t.CommitAsync(ct);
        return cancelled;
    }

    /// <summary>
    /// Makes one App task terminal and its still-open check "not collected" (cancelled with <paramref name="code"/>), and queues
    /// the check for analysis in the same transaction. Shared by the deadline pass and by a failure report that closes the
    /// task (a verification screen, an emulator rejection, a rate limit). The caller holds the task lock and updates the run
    /// afterwards. False when the check was no longer open.
    /// </summary>
    internal static async Task<bool> MarkNotCollectedAsync(MySqlConnection c, MySqlTransaction t, Guid taskId, Guid tenantId, Guid checkId,
        string code, CancellationToken ct)
    {
        // implement 6.4: a terminal task gives back the credits reserved for its check, in this transaction. The tenant's
        // account row is locked first (before the check and the analysis state), whether or not there is anything to release.
        await AppCreditReservations.ReleaseAsync(c, t, tenantId, checkId, AppNotCollectedRules.Message(code), ct);
        // The last error code and block reason stay on the task: they are the evidence for the reason code.
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks
            SET status = 'terminal_failed', lease_owner = NULL, lease_until = NULL,
                completed_at = COALESCE(completed_at, UTC_TIMESTAMP(6)), updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            """, ct, ("@id", taskId.ToString()));
        // captured_at is the moment the check was determined not collected (implement 7 follow-up A): without it the check
        // would fall outside every time window (so it could not be listed by status) and would count as "missing capture time"
        // in every analytics view of the brand, whatever its source. Written before the analysis queue, so the arrival row
        // carries the same time.
        var changed = await ExecuteAsync(c, t, """
            UPDATE visibility_checks
            SET status = 'cancelled', error_code = @code, error_message = @message,
                captured_at = COALESCE(captured_at, UTC_TIMESTAMP(6)), updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant) AND status IN ('pending', 'running');
            """, ct, ("@code", code), ("@message", AppNotCollectedRules.Message(code)), ("@check", checkId.ToString()), ("@tenant", tenantId.ToString()));
        if (changed == 0) return false;
        // Same transaction (design 4.3): without the arrival row the answer detail would report "needs refresh" forever.
        await AnalysisEnqueue.QueueAsync(c, t, checkId, ct);
        return true;
    }
}
