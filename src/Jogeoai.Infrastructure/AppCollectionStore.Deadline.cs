using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 截止处理（design 4.3）：周期结束仍未成功的 App 检测置为未采集。网页节点任务（consumer_web + web_node，12-21-web-channel-monitoring）
/// 另走一遍同样的扫尾：过了截止、仍在排队 / 等待重试或租约已过期的，按未采集收尾并释放积分，从不重新派发；租约仍有效的等租约结束后再收尾。
/// 网页监控任务与管理员发起的网页节点测试运行都在内。
/// </summary>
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
            var (found, handled) = await ExpireBatchAsync(connection, cancellationToken);
            expired += handled;
            if (found < DeadlineBatchSize || handled == 0) break;
        }
        // Web node tasks (090) need the web_node executor value; before 090 there is none.
        if (await AppCollectorPoolStore.HasWebNodeAsync(connection, null, cancellationToken))
            for (var batch = 0; batch < MaxDeadlineBatches; batch++)
            {
                var (found, handled) = await ExpireBatchAsync(connection, cancellationToken, CycleChannel.Web);
                expired += handled;
                if (found < DeadlineBatchSize || handled == 0) break;
            }
        return expired;
    }

    /// <inheritdoc />
    public async Task<int> TransferDueTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var openTenants = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        return await WebAccountRotation.SweepExpiredLeasesAsync(connection, openTenants, cancellationToken)
            + await PlatformTaskTransfer.SweepAsync(connection, openTenants, cancellationToken);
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
        // From 090 web bindings (channel = 'web') share the table: only App bindings can take these App tasks.
        var appBindings = await AppBindingChannelSql.AppOnlyAsync(c, null, "", ct);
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
                               AND last_seen_at > UTC_TIMESTAMP(6) - INTERVAL @offline MINUTE{appBindings}),
                       {(answerModes ? $"""
                           COALESCE((SELECT answer_mode_control FROM collector_app_platform_states WHERE platform_code = @platform), 0) = 1
                           AND EXISTS (SELECT 1 FROM collector_app_bindings WHERE platform_code = @platform AND answer_mode_control = 1
                                       AND status = 'active' AND approved_at IS NOT NULL AND last_seen_at > UTC_TIMESTAMP(6) - INTERVAL @offline MINUTE{appBindings})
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

    // One batch in one READ COMMITTED transaction. Lock order: task → the tenant's credit account (the reservation is
    // released) → check (and the brand's analysis state, inside AnalysisEnqueue) → run, runs in id order.
    // The web channel (12-21-web-channel-monitoring) takes the same steps over web node tasks (consumer_web + web_node): an overdue
    // task that is queued, waiting for a retry or behind an expired lease is written off (never dispatched again, its credits
    // released); a live lease is left until it runs out. The old desktop web tasks (no executor) are never touched.
    private static async Task<(int Found, int Handled)> ExpireBatchAsync(MySqlConnection c, CancellationToken ct, CycleChannel channel = CycleChannel.App)
    {
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // A task whose lease has not expired is left for a later pass, as is a task another worker is handling (SKIP LOCKED).
        // The check must still be open: an overdue task is handled exactly once.
        var overdue = $"""
            task.channel = '{channel.TaskChannel()}'{(channel == CycleChannel.Web ? $" AND task.required_web_executor = '{WebChannelDefinition.Executor}'" : "")}
              AND task.deadline_at <= UTC_TIMESTAMP(6)
              AND (task.status IN ('pending', 'retryable_failed', 'terminal_failed')
                   OR (task.status IN ('leased', 'collecting') AND task.lease_until <= UTC_TIMESTAMP(6)))
              AND EXISTS (SELECT 1 FROM visibility_checks c WHERE c.id = task.check_id AND c.status IN ('pending', 'running'))
            """;
        // Found without a lock (the App claim index starts with the channel, so only the channel's tasks are read), then locked by primary key
        // and checked again, like the switch sweep (PlatformTaskTransfer). A locking read of the index keeps the index entries of the tasks it
        // skips: a result being accepted holds the credit account and waits for its task's entry, this pass would hold the entry and wait for
        // the account.
        var found = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(task.id) FROM collector_tasks task FORCE INDEX (ix_collector_tasks_app_claim)
            WHERE {overdue}
            ORDER BY task.deadline_at, task.id
            LIMIT @limit;
            """, ct, ("@limit", DeadlineBatchSize));
        if (found.Count == 0) return (0, 0);
        var citationRules = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
        var tasks = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(task.id), BIN_TO_UUID(task.tenant_id), BIN_TO_UUID(task.run_id), BIN_TO_UUID(task.check_id),
                   task.failure_count, task.last_block_reason, task.last_error_code, {(citationRules ? "task.citation_rule" : "NULL")}, task.platform_code
            FROM collector_tasks task FORCE INDEX (PRIMARY)
            WHERE task.id IN ({string.Join(", ", found.Select((_, i) => $"UUID_TO_BIN(@id{i})"))}) AND {overdue}
            FOR UPDATE OF task SKIP LOCKED;
            """, ct, [.. found.Select((row, i) => (object)($"@id{i}", row[0]))]);
        var blocked = channel == CycleChannel.Web ? await StampWebBlockReasonsAsync(c, t, tasks, citationRules, ct) : new(StringComparer.Ordinal);
        var cancelled = 0;
        var runs = new SortedSet<string>(StringComparer.Ordinal);
        // Tenant by tenant: each task locks its tenant's credit account, so two passes take the accounts in the same order.
        foreach (var task in tasks.OrderBy(task => task[1], StringComparer.Ordinal))
        {
            var code = AppNotCollectedRules.Resolve(int.Parse(task[4], CultureInfo.InvariantCulture),
                task[5].Length == 0 ? blocked.GetValueOrDefault(task[0]) : task[5], task[6].Length == 0 ? null : task[6], task[7] == "1");
            if (!await MarkNotCollectedAsync(c, t, Guid.Parse(task[0]), Guid.Parse(task[1]), Guid.Parse(task[3]), code, ct)) continue;
            runs.Add(task[2]);
            cancelled++;
        }
        foreach (var run in runs) await UpdateRunStatusAsync(c, t, Guid.Parse(run), ct);
        await t.CommitAsync(ct);
        return (found.Count, cancelled);
    }

    // A web lease that comes back empty leaves no reason on the waiting tasks, so a paused platform (093) or a disabled web entry is read when they
    // are written off (AppDeadlineBlockRules). Without it they would read as "not enough capacity". Kept on the tasks as the evidence for the
    // reason code. The rows are locked by the caller.
    private static async Task<Dictionary<string, string>> StampWebBlockReasonsAsync(MySqlConnection c, MySqlTransaction t, List<string[]> tasks,
        bool pauses, CancellationToken ct)
    {
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var platform in tasks.Where(task => task[5].Length == 0).GroupBy(task => task[8], StringComparer.Ordinal))
        {
            var state = (await QuerySingleAsync(c, t, $"""
                SELECT {(pauses ? "EXISTS (SELECT 1 FROM collector_web_platform_states WHERE platform_code = @platform AND paused_at IS NOT NULL)" : "0")},
                       EXISTS (SELECT 1 FROM collector_platform_entries WHERE platform_code = @platform
                               AND channel = '{WebChannelDefinition.CollectorChannel}' AND region = 'cn' AND enabled = TRUE);
                """, ct, ("@platform", platform.Key)))!;
            if (AppDeadlineBlockRules.Resolve(Flag(state[0]), Flag(state[1]), usableBinding: true, creditBlocked: false) is not { } reason) continue;
            var ids = platform.Select(task => task[0]).ToArray();
            await ExecuteAsync(c, t, $"""
                UPDATE collector_tasks SET last_block_reason = @reason, updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({string.Join(", ", ids.Select((_, i) => $"UUID_TO_BIN(@id{i})"))});
                """, ct, [("@reason", reason), .. ids.Select((id, i) => (object)($"@id{i}", id))]);
            foreach (var id in ids) reasons[id] = reason;
        }
        // Every usable account had asked the question already: no reason code of its own, only the evidence on the task.
        var open = tasks.Where(task => task[5].Length == 0 && !reasons.ContainsKey(task[0])).Select(task => task[0]).ToArray();
        var used = open.Length == 0 ? [] : (await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(waiting.id) FROM collector_tasks waiting
                WHERE waiting.id IN ({string.Join(", ", open.Select((_, i) => $"UUID_TO_BIN(@id{i})"))}) 
                  AND {WebAccountRotationSql.AnyAccount("waiting")} AND NOT {WebAccountRotationSql.AccountLeft("waiting")};
                """, ct, [.. open.Select((id, i) => (object)($"@id{i}", id))])).Select(row => row[0]).ToArray();
        if (used.Length > 0)
            await ExecuteAsync(c, t, $"""
                UPDATE collector_tasks SET last_block_reason = @reason, updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({string.Join(", ", used.Select((_, i) => $"UUID_TO_BIN(@id{i})"))});
                """, ct, [("@reason", AppTaskBlockReasons.WebAccountsExhausted), .. used.Select((id, i) => (object)($"@id{i}", id))]);
        return reasons;
    }

    /// <summary>
    /// Makes one App task terminal and its still-open check "not collected" (cancelled with <paramref name="code"/>, or with
    /// <see cref="AppNotCollectedCodes.Citations"/> when it was moved to the backup channel for an answer without enough sources), and queues
    /// the check for analysis in the same transaction. Shared by the deadline pass and by a failure report that closes the
    /// task (a verification screen, an emulator rejection, a rate limit). The caller holds the task lock and updates the run
    /// afterwards. False when the check was no longer open.
    /// </summary>
    internal static async Task<bool> MarkNotCollectedAsync(MySqlConnection c, MySqlTransaction t, Guid taskId, Guid tenantId, Guid checkId,
        string code, CancellationToken ct)
    {
        var routed = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
        // The main channel got an answer without enough sources and the backup did not get one either: that is what the customer is told,
        // not what went wrong on the backup (design §9.4). The transfer cleared the task's own error code.
        if (routed && code != AppNotCollectedCodes.Citations && await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_task_transfers WHERE task_id = UUID_TO_BIN(@id) AND from_error_code = @citations;
                """, ct, ("@id", taskId.ToString()), ("@citations", AppContractNames.ToStorage(AppFailureCode.CitationIncomplete))) is not null)
            code = AppNotCollectedCodes.Citations;
        // implement 6.4: a terminal task gives back the credits reserved for its check, in this transaction. The tenant's
        // account row is locked first (before the check and the analysis state), whether or not there is anything to release.
        await AppCreditReservations.ReleaseAsync(c, t, tenantId, checkId, AppNotCollectedRules.Message(code), ct);
        // The last error code and block reason stay on the task: they are the evidence for the reason code. From 093 its switch time goes.
        var switchAt = routed ? " switch_at = NULL," : "";
        await ExecuteAsync(c, t, $"""
            UPDATE collector_tasks
            SET status = 'terminal_failed', lease_owner = NULL, lease_until = NULL,{switchAt}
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
