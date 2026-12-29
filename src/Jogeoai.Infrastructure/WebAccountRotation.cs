using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页任务失败后的去向（Trellis 12-29-web-account-pool-rotation，design §4）。失败上报、租约扫描与补采共用这一个判断：
/// 能换号就回网页队列；不能换号（或已到切换时刻）先转备用渠道；都不行时，问过的账号不足 <see cref="WebAccountRotationRules.MaxAccountsPerTask"/> 个的
/// 留在队列等待，已经达到的结束。同一检测始终只有一条任务和一笔预留，所以换号不会重复计费。
/// </summary>
internal static class WebAccountRotation
{
    private const int SweepBatchSize = 50;
    private const int MaxSweepBatches = 20;

    private const string Expired = $"""
        task.lease_until <= UTC_TIMESTAMP(6) AND task.status IN ('leased', 'collecting')
          AND task.channel = '{WebChannelDefinition.CollectorChannel}' AND task.required_web_executor = '{WebChannelDefinition.Executor}'
          AND (task.deadline_at IS NULL OR task.deadline_at > UTC_TIMESTAMP(6))
          AND EXISTS (SELECT 1 FROM visibility_checks chk WHERE chk.id = task.check_id AND chk.status IN ('pending', 'running'))
        """;

    /// <summary>
    /// 网页任务此刻能否换号：问过它的不同网页账号数，是否有可用账号在窗口内没有问过它的题，以及是否已过截止。普通读，调用方持有任务行锁，
    /// 并已写下刚结束的那次尝试和它对账号的影响（停用、冷却）。不是网页任务时返回空值。
    /// 网页平台已暂停或入口已停用时谁也领不到，视为没有可用账号。暂时离线的账号只在任务还有切换时刻时算数：没有切换时刻的任务
    /// 不会按时间转备用，等一个可能不回来的账号会一直等到截止。
    /// </summary>
    internal static async Task<(int Asked, bool Available, bool Late)?> StateAsync(MySqlConnection c, MySqlTransaction t, Guid taskId, CancellationToken ct)
    {
        var routes = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
        var paused = routes
            ? "AND NOT EXISTS (SELECT 1 FROM collector_web_platform_states gate WHERE gate.platform_code = task.platform_code AND gate.paused_at IS NOT NULL)" : "";
        var reachable = routes ? $"""
             AND (task.switch_at IS NOT NULL OR b.status = 'active' AND b.last_seen_at > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.BindingOfflineMinutes} MINUTE)
            """ : "";
        var row = await QuerySingleAsync(c, t, $"""
            SELECT (SELECT COUNT(DISTINCT used.binding_id) FROM collector_app_device_attempts used
                    JOIN collector_app_bindings mine ON mine.id = used.binding_id AND mine.channel = '{AppCollectorPoolStore.WebBindingChannel}'
                    WHERE used.task_id = task.id AND ({AppDispatchSql.LastPossibleSendOf("used")}) IS NOT NULL),
                   EXISTS (SELECT 1 FROM collector_platform_entries e WHERE e.platform_code = task.platform_code
                           AND e.channel = '{AppCollectorPoolStore.WebNodeTaskChannel}' AND e.region = 'cn' AND e.enabled = TRUE) {paused}
                     AND {WebAccountRotationSql.AccountLeft("task", reachable)},
                   COALESCE(task.deadline_at <= UTC_TIMESTAMP(6), FALSE)
            FROM collector_tasks task
            WHERE task.id = UUID_TO_BIN(@id) AND {AppCollectorPoolStore.WebNodeTaskSql("task")};
            """, ct, ("@id", taskId.ToString()));
        return row is null ? null : (int.Parse(row[0], CultureInfo.InvariantCulture), row[1] is "1" or "True", row[2] is "1" or "True");
    }

    /// <summary>
    /// 决定一个刚失败的网页任务的去向，必要时转备用渠道。返回 false 时已过截止，或网页端已经用尽、也转不出去，由调用方结束任务并退回积分；
    /// 返回 true 时任务继续：在网页队列里（调用方已置为可重新领取），或已在备用渠道。
    /// </summary>
    /// <param name="c">数据库连接。</param>
    /// <param name="t">调用方事务，持有任务行锁。</param>
    /// <param name="taskId">任务。</param>
    /// <param name="switchDue">是否已到切换时刻：先转备用，转不成才换号。</param>
    /// <param name="reason">因为不能换号而转备用时记下的原因。</param>
    /// <param name="transfer">按给定原因转备用；转成时返回 true。</param>
    /// <param name="ct">取消令牌。</param>
    internal static async Task<(bool GoesOn, bool Transferred)> ContinueAsync(MySqlConnection c, MySqlTransaction t, Guid taskId, bool switchDue,
        string reason, Func<string, Task<bool>> transfer, CancellationToken ct)
    {
        var (asked, available, late) = await StateAsync(c, t, taskId, ct) ?? throw new InvalidOperationException("不是网页任务。");
        if (late) return (false, false);
        var rotate = WebAccountRotationRules.CanRotate(asked, available);
        if ((!rotate || switchDue) && await transfer(rotate ? PlatformRouteRules.SwitchDue : reason)) return (true, true);
        return (rotate || !WebAccountRotationRules.Exhausted(asked), false);
    }

    /// <summary>
    /// 租约到期而没有任何上报的网页任务（可能已经发出，算这个账号问过）：换号、转备用或结束。由 Worker 在切换扫描之前运行，不依赖迁移 093；
    /// 已过截止的留给截止扫尾。可由多个 Worker 同时运行。返回转到备用渠道的任务数。
    /// </summary>
    internal static async Task<int> SweepExpiredLeasesAsync(MySqlConnection c, AppTenantScope openTenants, CancellationToken ct)
    {
        if (!await AppCollectorPoolStore.HasWebNodeAsync(c, null, ct)) return 0;
        var total = 0;
        for (var batch = 0; batch < MaxSweepBatches; batch++)
        {
            var (found, handled, moved) = await SweepBatchAsync(c, openTenants, ct);
            total += moved;
            if (found < SweepBatchSize || handled == 0) break;
        }
        return total;
    }

    private static async Task<(int Found, int Handled, int Moved)> SweepBatchAsync(MySqlConnection c, AppTenantScope openTenants, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                // Found without a lock, then locked by primary key and checked again, like every sweep of these tasks (PlatformTaskTransfer).
                var found = (await QueryRowsAsync(c, t, $"""
                    SELECT BIN_TO_UUID(task.id) FROM collector_tasks task FORCE INDEX (ix_collector_tasks_lease_until)
                    WHERE {Expired} ORDER BY task.lease_until LIMIT {SweepBatchSize};
                    """, ct)).Select(row => row[0]).ToArray();
                if (found.Length == 0) return (0, 0, 0);
                var routes = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
                var rows = await QueryRowsAsync(c, t, $"""
                    SELECT BIN_TO_UUID(task.id), BIN_TO_UUID(task.tenant_id), BIN_TO_UUID(task.run_id), BIN_TO_UUID(task.check_id), task.platform_code,
                           task.lease_owner, BIN_TO_UUID(task.lease_app_binding_id), task.lease_version, task.failure_count, task.last_block_reason,
                           {(routes ? "task.citation_rule, COALESCE(task.switch_at <= UTC_TIMESTAMP(6), FALSE)" : "0, 0")}
                    FROM collector_tasks task FORCE INDEX (PRIMARY)
                    WHERE task.id IN ({string.Join(", ", found.Select((_, i) => $"UUID_TO_BIN(@id{i})"))}) AND {Expired}
                    FOR UPDATE OF task SKIP LOCKED;
                    """, ct, [.. found.Select((id, i) => (object)($"@id{i}", id))]);
                var runs = new SortedSet<string>(StringComparer.Ordinal);
                var moved = 0;
                // Tenant by tenant: a task that ends locks its tenant's credit account, so two passes take the accounts in the same order.
                foreach (var row in rows.OrderBy(row => row[1], StringComparer.Ordinal))
                {
                    if (await SettleAsync(c, t, row, openTenants, ct)) moved++;
                    runs.Add(row[2]);
                }
                foreach (var run in runs) await AppCollectionStore.UpdateRunStatusAsync(c, t, Guid.Parse(run), ct);
                await t.CommitAsync(ct);
                return (found.Length, rows.Count, moved);
            }
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.LockDeadlock && attempt < 3)
            {
            }
        }
    }

    // One locked task whose lease ran out. The attempt row stays as it is: without a verdict it counts as possibly sent until lease_until.
    private static async Task<bool> SettleAsync(MySqlConnection c, MySqlTransaction t, string[] row, AppTenantScope openTenants, CancellationToken ct)
    {
        var id = Guid.Parse(row[0]);
        Guid? binding = row[6].Length == 0 ? null : Guid.Parse(row[6]);
        var (goesOn, transferred) = await ContinueAsync(c, t, id, row[11] is "1" or "True", PlatformRouteRules.LeaseLost,
            reason => PlatformTaskTransfer.TryTransferAsync(c, t, id, reason, openTenants, new("worker"), ct), ct);
        if (transferred) return true;
        var failures = int.Parse(row[8], CultureInfo.InvariantCulture) + 1;
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks
            SET status = @status, lease_owner = NULL, lease_until = NULL, failure_count = @failures, next_attempt_at = UTC_TIMESTAMP(6),
                last_error_code = @code, last_error_message = 'Web node lease expired without a result or a failure report', updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            """, ct, ("@id", row[0]), ("@status", goesOn ? "retryable_failed" : "terminal_failed"), ("@failures", failures),
            ("@code", AppPoolRules.LeaseExpiredErrorCode));
        if (!goesOn)
            await AppCollectionStore.MarkNotCollectedAsync(c, t, id, Guid.Parse(row[1]), Guid.Parse(row[3]),
                AppNotCollectedRules.Resolve(failures, row[9].Length == 0 ? null : row[9], AppPoolRules.LeaseExpiredErrorCode, row[10] is "1" or "True"), ct);
        await AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent("lease_expired", "worker", row[5], binding, row[4], id, new
        {
            channel = AppCollectorPoolStore.WebBindingChannel, leaseVersion = int.Parse(row[7], CultureInfo.InvariantCulture), failureCount = failures,
            taskDisposition = AppContractNames.ToStorage(goesOn ? CollectorTaskDisposition.Requeued : CollectorTaskDisposition.Failed),
        }), ct);
        return false;
    }
}
