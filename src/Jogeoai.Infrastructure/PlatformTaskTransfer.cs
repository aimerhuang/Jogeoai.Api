using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 国内平台的主渠道任务转备用渠道（Trellis 12-23-domestic-channel-unify-api，design §4）：改写原任务与原检测，不新建。检测标识、预留的积分、
/// 截止时间与排队序号都不变，所以同一单位始终只有一条检测、一个计费项。每个任务最多转一次，三层防重：任务行锁、collector_task_transfers 的主键、
/// route_role 的复核。备用渠道取任务生成时记下的 route_backup，是否可用按此刻的开关、入口、暂停与账号普通读取。
/// 加锁顺序：任务 → 检测 → Run；不碰积分账户，也不锁任何平台行、品牌行或计划行。
/// </summary>
internal static class PlatformTaskTransfer
{
    /// <summary>切换扫描每个事务处理的任务数。</summary>
    internal const int SweepBatchSize = 50;

    // One pass handles at most this many batches per query; the rest waits for the next pass (30 s later).
    private const int MaxSweepBatches = 20;

    /// <summary>触发转换的一方，写入审计事件 task_transferred。</summary>
    /// <param name="Actor">事件的 actor。</param>
    /// <param name="NodeId">上报的节点；切换扫描为空。</param>
    /// <param name="BindingId">上报的绑定；切换扫描为空。</param>
    internal sealed record Trigger(string Actor, string? NodeId = null, Guid? BindingId = null);

    private static readonly Trigger Worker = new("worker");

    private sealed record TaskRow(Guid Id, Guid TenantId, Guid RunId, Guid CheckId, string Platform, string Channel, CycleChannel Backup,
        int LeaseVersion, int AttemptCount, int FailureCount, string? ErrorCode, bool LeaseExpired);

    private const string Columns = """
        BIN_TO_UUID(task.id), BIN_TO_UUID(task.tenant_id), BIN_TO_UUID(task.run_id), BIN_TO_UUID(task.check_id), task.platform_code, task.channel,
        task.route_backup, task.lease_version, task.attempt_count, task.failure_count, task.last_error_code, task.status IN ('leased', 'collecting')
        """;

    // What a task must still be to be transferred, whoever asks: on its primary channel with a backup, before its deadline, under no live
    // lease (a report has ended its own lease by now), its check open and its credits still held, never transferred before.
    private const string Transferable = $"""
        task.route_role = 'primary' AND task.route_backup IS NOT NULL AND task.deadline_at > UTC_TIMESTAMP(6) AND task.status <> 'succeeded'
          AND NOT (task.status IN ('leased', 'collecting') AND task.lease_until > UTC_TIMESTAMP(6))
          AND EXISTS (SELECT 1 FROM visibility_checks chk WHERE chk.id = task.check_id AND chk.status IN ('pending', 'running'))
          AND {AppDispatchSql.HeldItemExists}
          AND NOT EXISTS (SELECT 1 FROM collector_task_transfers done WHERE done.task_id = task.id)
        """;

    private static readonly string QueuedOnTheWeb = $"{AppCollectorPoolStore.WebNodeTaskSql("task")} AND task.status IN ('pending', 'retryable_failed')";
    private const string SwitchIsDue = "task.switch_at <= UTC_TIMESTAMP(6) AND task.status IN ('pending', 'retryable_failed', 'leased', 'collecting')";

    /// <summary>One query of the sweep. <paramref name="Recheck"/> is what is looked at again under the row lock.</summary>
    private sealed record Sweep(string Index, string Due, string Recheck, string Order, string Reason, int Size, int Batches);

    // The two queries of the sweep, read in the order of their index. A web lease that ran out without a report
    // is settled before this sweep runs (WebAccountRotation.SweepExpiredLeasesAsync).
    private static readonly Sweep[] Sweeps =
    [
        // Every usable web account of the platform has asked this question within its three days: nobody on the web may take the task, so it does not
        // wait for its switch time (12-29-web-account-pool-rotation R4). A platform whose accounts are only offline is not meant.
        // What the accounts have asked takes most of a second to work out with many accounts, so it is not repeated under the locks, and a pass takes a
        // few large batches; the rest waits for the next pass. An account that became free in between only means one question more for the backup.
        new("ix_collector_tasks_app_claim", $"{QueuedOnTheWeb} AND {WebAccountRotationSql.Exhausted("task")}", QueuedOnTheWeb, "task.created_at",
            PlatformRouteRules.WebAccountsExhausted, 200, 3),
        new("ix_collector_tasks_switch", SwitchIsDue, SwitchIsDue, "task.switch_at", PlatformRouteRules.SwitchDue, SweepBatchSize, MaxSweepBatches),
    ];

    /// <summary>
    /// 只看任务转备用之后的设备尝试（没有转过时为全部），SQL 布尔表达式；<paramref name="attempt"/> 是 collector_app_device_attempts 的别名。
    /// 需要迁移 093。
    /// </summary>
    internal static string SinceTransferSql(string attempt) => $"""
        {attempt}.lease_version > COALESCE((SELECT transfer.from_lease_version FROM collector_task_transfers transfer
                                            WHERE transfer.task_id = {attempt}.task_id), 0)
        """;

    /// <summary>
    /// 把一个主渠道任务转到备用渠道；调用方在同一事务里持有任务行锁，并已结束正在上报的那次租约。必须在释放积分
    /// （<see cref="AppCollectionStore.MarkNotCollectedAsync"/>）之前调用：释放后无法再沿用预留。返回 false 时什么都没写：任务不按主备采集、
    /// 已在备用渠道、已过截止、检测已结束，或备用渠道此刻不可用。返回 true 后由调用方更新所属 Run。
    /// </summary>
    /// <param name="c">数据库连接。</param>
    /// <param name="t">调用方事务（READ COMMITTED）。</param>
    /// <param name="taskId">任务标识。</param>
    /// <param name="reason">原因（<see cref="PlatformRouteRules"/> 的转备用原因）。</param>
    /// <param name="openTenants">App 渠道的开放范围：备用为 App 时租户须在范围内。</param>
    /// <param name="trigger">触发的一方。</param>
    /// <param name="ct">取消令牌。</param>
    internal static async Task<bool> TryTransferAsync(MySqlConnection c, MySqlTransaction t, Guid taskId, string reason, AppTenantScope openTenants,
        Trigger trigger, CancellationToken ct)
    {
        if (!await PlatformRouteSchema.IsMigratedAsync(c, t, ct)) return false;
        var row = await QuerySingleAsync(c, t, $"SELECT {Columns} FROM collector_tasks task WHERE task.id = UUID_TO_BIN(@id) AND {Transferable} FOR UPDATE OF task;",
            ct, ("@id", taskId.ToString()));
        if (row is null) return false;
        var task = Read(row);
        if (task.Backup == CycleChannel.App && !openTenants.Contains(task.TenantId)) return false;
        var states = await PlatformRouteResolver.ReadChannelStatesAsync(c, t, ct);
        return states.TryGetValue((task.Platform, task.Backup), out var state) && state.Available
            && (await AppCollectionStore.EnabledEntriesAsync(c, t, ct, task.Backup)).TryGetValue(task.Platform, out var entry)
            && await MoveAsync(c, t, task, entry, await AppAnswerModeControl.ControlledPlatformsAsync(c, t, ct), reason, trigger, ct);
    }

    /// <summary>
    /// 切换扫描的一遍：全部可用网页账号都在避让期内问过的，和到了切换时刻仍不在有效租约中的主渠道任务，备用渠道可用时转过去。备用不可用的任务在查询里就被排除，
    /// 不会占满批次，switch_at 保留，恢复后仍可转。可由多个 Worker 同时运行：正被别的事务处理的任务跳过，留给对方或下一遍。返回转换的任务数。
    /// </summary>
    /// <param name="c">数据库连接，不在事务中。</param>
    /// <param name="openTenants">App 渠道的开放范围。</param>
    /// <param name="ct">取消令牌。</param>
    internal static async Task<int> SweepAsync(MySqlConnection c, AppTenantScope openTenants, CancellationToken ct)
    {
        if (!await PlatformRouteSchema.IsMigratedAsync(c, null, ct)) return 0;
        var total = 0;
        foreach (var sweep in Sweeps)
            for (var batch = 0; batch < sweep.Batches; batch++)
            {
                var (found, moved) = await SweepBatchAsync(c, sweep, openTenants, ct);
                total += moved;
                if (found < sweep.Size || moved == 0) break;
            }
        return total;
    }

    private static async Task<(int Found, int Moved)> SweepBatchAsync(MySqlConnection c, Sweep sweep,
        AppTenantScope openTenants, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var states = await PlatformRouteResolver.ReadChannelStatesAsync(c, t, ct);
                var entries = new Dictionary<CycleChannel, Dictionary<string, Guid>>
                {
                    [CycleChannel.App] = await AppCollectionStore.EnabledEntriesAsync(c, t, ct, CycleChannel.App),
                    [CycleChannel.Web] = await AppCollectionStore.EnabledEntriesAsync(c, t, ct, CycleChannel.Web),
                };
                var backups = states.Where(item => item.Value.Available && entries[item.Key.Channel].ContainsKey(item.Key.Platform)
                        && (item.Key.Channel != CycleChannel.App || !openTenants.IsEmpty))
                    .Select(item => item.Key).ToArray();
                if (backups.Length == 0) return (0, 0);
                // Found without a lock, then locked by primary key and checked again. A locking read of the index would also keep the index
                // entries of the tasks it skips; the transaction working on those (the deadline pass) then waits for this one, and this one
                // for the entries its scan keeps: a deadlock.
                var found = (await QueryRowsAsync(c, t, SweepSql(sweep, backups.Length, openTenants), ct, SweepParameters(backups, openTenants)))
                    .Select(row => row[0]).ToArray();
                if (found.Length == 0) return (0, 0);
                var rows = await QueryRowsAsync(c, t, $"""
                    SELECT {Columns} FROM collector_tasks task FORCE INDEX (PRIMARY)
                    WHERE task.id IN ({string.Join(", ", found.Select((_, i) => $"UUID_TO_BIN(@id{i})"))}) AND {sweep.Recheck} AND {Transferable}
                    FOR UPDATE OF task SKIP LOCKED;
                    """, ct, [.. found.Select((id, i) => (object)($"@id{i}", id))]);
                var controlled = await AppAnswerModeControl.ControlledPlatformsAsync(c, t, ct);
                var runs = new SortedSet<string>(StringComparer.Ordinal);
                var moved = 0;
                foreach (var task in rows.Select(Read))
                {
                    var lost = task.LeaseExpired && task.Channel == WebChannelDefinition.CollectorChannel;
                    if (!await MoveAsync(c, t, task, entries[task.Backup][task.Platform], controlled,
                            lost ? PlatformRouteRules.LeaseLost : sweep.Reason, Worker, ct)) continue;
                    runs.Add(task.RunId.ToString());
                    moved++;
                }
                foreach (var run in runs) await AppCollectionStore.UpdateRunStatusAsync(c, t, Guid.Parse(run), ct);
                await t.CommitAsync(ct);
                return (found.Length, moved);
            }
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.LockDeadlock && attempt < 3)
            {
            }
        }
    }

    /// <summary>切换扫描的两条查询（<paramref name="index"/> 为 0 或 1），供核对执行计划。</summary>
    internal static (string Sql, object[] Parameters) SweepQuery(int index, IReadOnlyList<(string Platform, CycleChannel Channel)> backups,
        AppTenantScope openTenants)
        => (SweepSql(Sweeps[index], backups.Count, openTenants), SweepParameters(backups, openTenants));

    private static string SweepSql(Sweep sweep, int backups, AppTenantScope openTenants) => $"""
        SELECT BIN_TO_UUID(task.id)
        FROM collector_tasks task FORCE INDEX ({sweep.Index})
        WHERE {sweep.Due}
          AND {Transferable}
          AND (task.platform_code, task.route_backup) IN ({string.Join(", ", Enumerable.Range(0, backups).Select(i => $"(@p{i}, @c{i})"))})
          AND (task.route_backup <> 'app' OR {(openTenants.IsEmpty ? "FALSE" : openTenants.Filter("task.tenant_id", "tenant"))})
        ORDER BY {sweep.Order}
        LIMIT {sweep.Size};
        """;

    private static object[] SweepParameters(IReadOnlyList<(string Platform, CycleChannel Channel)> backups, AppTenantScope openTenants)
        => [.. backups.SelectMany((item, i) => new object[] { ($"@p{i}", item.Platform), ($"@c{i}", PlatformRouteRules.ChannelCode(item.Channel)) }),
            .. openTenants.Parameters("tenant").Select(parameter => (object)parameter)];

    private static TaskRow Read(string[] row)
        => new(Guid.Parse(row[0]), Guid.Parse(row[1]), Guid.Parse(row[2]), Guid.Parse(row[3]), row[4], row[5],
            PlatformRouteRules.TryParseChannel(row[6], out var backup) ? backup : throw new InvalidOperationException($"未知的采集渠道：{row[6]}"),
            int.Parse(row[7], CultureInfo.InvariantCulture), int.Parse(row[8], CultureInfo.InvariantCulture), int.Parse(row[9], CultureInfo.InvariantCulture),
            row[10].Length == 0 ? null : row[10], row[11] is "1" or "True");

    // The writes. The task row is locked and was checked under that lock.
    private static async Task<bool> MoveAsync(MySqlConnection c, MySqlTransaction t, TaskRow task, Guid entry, IReadOnlySet<string> controlledPlatforms,
        string reason, Trigger trigger, CancellationToken ct)
    {
        var from = PlatformRouteRules.ChannelCode(task.Channel == WebChannelDefinition.CollectorChannel ? CycleChannel.Web : CycleChannel.App);
        var to = PlatformRouteRules.ChannelCode(task.Backup);
        // A lease that ran out left no error of its own on the task.
        var error = task.LeaseExpired ? AppPoolRules.LeaseExpiredErrorCode : task.ErrorCode;
        try
        {
            await ExecuteAsync(c, t, """
                INSERT INTO collector_task_transfers (task_id, tenant_id, platform_code, from_channel, to_channel, reason, from_lease_version,
                    from_attempt_count, from_failure_count, from_error_code, transferred_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), @platform, @from, @to, @reason, @version, @attempts, @failures, @error, UTC_TIMESTAMP(6));
                """, ct, ("@id", task.Id.ToString()), ("@tenant", task.TenantId.ToString()), ("@platform", task.Platform), ("@from", from), ("@to", to),
                ("@reason", reason), ("@version", task.LeaseVersion), ("@attempts", task.AttemptCount), ("@failures", task.FailureCount), ("@error", error));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return false;
        }
        // The lease version moves on, so nothing of the old lease is current any more. attempt_count starts over: the App lease orders by it.
        // The deadline, the creation time and the fair rank stay. Domestic platforms answer fast only (design §6).
        var web = task.Backup == CycleChannel.Web;
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks
            SET channel = @channel, platform_entry_id = UUID_TO_BIN(@entry), required_web_executor = @executor, required_answer_mode = @mode,
                status = 'pending', next_attempt_at = UTC_TIMESTAMP(6), lease_version = lease_version + 1, lease_owner = NULL, lease_until = NULL,
                lease_app_binding_id = NULL, attempt_count = 0, failure_count = 0, last_error_code = NULL, last_error_message = NULL,
                last_block_reason = NULL, completed_at = NULL, route_role = 'backup', route_reason = @reason, switch_at = NULL,
                updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            """, ct, ("@id", task.Id.ToString()), ("@channel", task.Backup.TaskChannel()), ("@entry", entry.ToString()),
            ("@executor", web ? WebChannelDefinition.Executor : null),
            ("@mode", web ? null : AppAnswerModeControl.RequiredMode(AnswerMode.Fast, controlledPlatforms.Contains(task.Platform))), ("@reason", reason));
        await ExecuteAsync(c, t, """
            UPDATE visibility_checks SET status = 'pending', provider = @provider, capture_mode = @capture, evidence_class = @evidence,
                updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant) AND status IN ('pending', 'running');
            """, ct, ("@check", task.CheckId.ToString()), ("@tenant", task.TenantId.ToString()), ("@provider", task.Backup.Provider()),
            ("@capture", task.Backup.CheckCaptureMode()), ("@evidence", task.Backup.EvidenceClass()));
        await AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent("task_transferred", trigger.Actor, trigger.NodeId,
            trigger.BindingId, task.Platform, task.Id, new { from, to, reason, leaseVersion = task.LeaseVersion, errorCode = error }), ct);
        return true;
    }
}
