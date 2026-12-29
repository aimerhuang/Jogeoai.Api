using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The domestic platforms' part of a backfill (12-23-domestic-channel-unify, design §8): one flow for the brand's own backfill, the
/// per-model「补采今日」and the global backfill. The unit is prompt × platform × cycle, whichever channel its task is on.
/// </summary>
internal static partial class AppMonitoringPlan
{
    private const int MaxBackfillAttempts = 3;

    private static readonly PlatformTaskTransfer.Trigger BackfillTrigger = new("backfill");

    /// <summary>
    /// Backfills the domestic platforms of one brand. Null when there is nothing this applies to: the stored configuration is not converted
    /// yet (094), or the brand has no visible enabled domestic platform (of <paramref name="onlyEngine"/>). Per pair of the current cycle:
    /// <list type="bullet">
    /// <item>collected on either channel → left alone;</item>
    /// <item>a task under a live lease → counted as leased;</item>
    /// <item>an open task that may be asked again (<see cref="AppCollectionStore.LeasableSql"/>) → requeued in place
    /// (<see cref="RequeueOpenTasksAsync"/>), no new task and no credits;</item>
    /// <item>an open task that may have been sent and has no live lease any more → back in the web queue for another account, else moved to its
    /// backup channel, or put back in the queue when it cannot move (<see cref="ReopenSentTasksAsync"/>);</item>
    /// <item>only ended tasks, none collected, or no task at all → a new check in a backfill slot on the channel the platform is routed to
    /// now. A platform with neither channel available gets none (PLATFORM_UNAVAILABLE), and within 30 minutes of the plan's next regular
    /// slot nothing new is queued (SCHEDULED_SLOT_PENDING): a task of a platform due in that round would be past its deadline already.</item>
    /// </list>
    /// <para>The slot is a pending instant slot of the domestic plan with <c>"backfill": {"keyHash", "requeueCancelled": true,
    /// "requireFullCredits", "skippedForCredits"}</c> next to its frozen pairs; the Worker expands it and reserves it as a whole. Credits
    /// (plain read here, judged again under the account lock when the slot runs): the brand's own backfill queues as many pairs as the
    /// balance covers, by prompt creation order and platform catalog order; with <paramref name="requireFullCredits"/> (administrators)
    /// the balance must cover every new pair, otherwise nothing of this part is done, the open tasks included.</para>
    /// <para>A key already used by a slot of the plan answers from that slot (Replayed). A call that only requeued left no slot, so its retry
    /// looks again. No monitoring plan → MONITORING_NOT_STARTED; paused → MONITORING_PAUSED; the regular slot due, a pending slot, or a
    /// slot with this second's key → SCHEDULED_SLOT_PENDING.</para>
    /// One READ COMMITTED transaction, repeated after a deadlock. Lock order: site → plan → tasks (SKIP LOCKED) → checks → runs (by id); the
    /// credit account is never locked.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="site">The brand.</param>
    /// <param name="openTenants">The tenants the App channel is open for: one condition of using it, as primary and as backup.</param>
    /// <param name="keyDigest">The digest of the caller's idempotency key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="nowUtc">The clock (tests); null = now.</param>
    /// <param name="onlyEngine">Only this platform; null = every platform.</param>
    /// <param name="requireFullCredits">All new pairs or none.</param>
    internal static async Task<CollectionBackfillView?> InsertBackfillSlotAsync(MySqlDatabase database, Guid tenant, Guid site,
        AppTenantScope openTenants, string keyDigest, CancellationToken ct, DateTimeOffset? nowUtc = null, string? onlyEngine = null,
        bool requireFullCredits = false)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        if (!await PlatformRouteSchema.IsConvertedAsync(connection, null, ct)) return null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await BackfillAsync(connection, tenant, site, openTenants, keyDigest, nowUtc ?? DateTimeOffset.UtcNow, onlyEngine,
                    requireFullCredits, ct);
            }
            // Rolled back as a whole: nothing of the attempt is left.
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.LockDeadlock && attempt < MaxBackfillAttempts)
            {
            }
        }
    }

    // The counts of one platform while the backfill is judged.
    private sealed class PlatformCounts
    {
        internal int Queued, Requeued, Leased, Unpaid;
        internal string? Reason;
    }

    private static async Task<CollectionBackfillView?> BackfillAsync(MySqlConnection connection, Guid tenant, Guid site, AppTenantScope openTenants,
        string keyDigest, DateTimeOffset now, string? onlyEngine, bool requireFullCredits, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var siteLock = Scoped(connection, tx, """
            SELECT s.id FROM sites s WHERE s.tenant_id=UUID_TO_BIN(@tenant) AND s.id=UUID_TO_BIN(@site) AND s.status='active' FOR UPDATE OF s;
            """, tenant, site))
            if (await siteLock.ExecuteScalarAsync(ct) is null)
                throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        (Guid Id, bool Enabled, string Zone)? found = null;
        await using (var query = Scoped(connection, tx, """
            SELECT BIN_TO_UUID(id), enabled, time_zone FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1 FOR UPDATE;
            """, tenant, site))
        {
            query.Parameters.AddWithValue("@name", CycleChannel.Platform.ScheduleName());
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) found = (Guid.Parse(reader.GetString(0)), reader.GetBoolean(1), reader.GetString(2));
        }
        if (found is { } existing && await ReplayAsync(connection, tx, existing.Id, existing.Zone, tenant, site, keyDigest, ct) is { } replay) return replay;

        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(connection, tx, ct);
        var targets = (await TargetsAsync(connection, tx, tenant, site, ct, CycleChannel.Platform)).Where(target => !exclusion.IsExcluded(target.Value)
            && (onlyEngine is null || string.Equals(target.Value.Engine, onlyEngine, StringComparison.Ordinal))).ToArray();
        if (targets.Length == 0) return null;
        if (found is not { } plan) return Skipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启监控，未补采。");
        if (!plan.Enabled) return Skipped("MONITORING_PAUSED", "品牌监控已暂停，未补采。");

        var zone = CollectionScheduleCalendar.ParseTimeZone(plan.Zone);
        var key = AppCycleRules.InstantSlotKey(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        bool nearRound;
        // A TENANT_FROZEN skip is not a stop here (unlike the automatic instant slot, FrozenSkipSql): a backfill is an explicit request.
        await using (var state = new MySqlCommand("""
            SELECT plan.next_slot_at IS NULL OR plan.next_slot_at <= @now
                   OR EXISTS (SELECT 1 FROM schedule_slots slot WHERE slot.schedule_id = plan.id AND (slot.status = 'pending' OR slot.local_slot_key = @key)),
                   COALESCE(plan.next_slot_at <= @lead, FALSE)
            FROM collection_schedules plan WHERE plan.id = UUID_TO_BIN(@plan);
            """, connection, tx))
        {
            state.Parameters.AddWithValue("@now", now.UtcDateTime);
            state.Parameters.AddWithValue("@lead", (now + CycleChannel.Platform.DeadlineLead()).UtcDateTime);
            state.Parameters.AddWithValue("@key", key);
            state.Parameters.AddWithValue("@plan", plan.Id.ToString());
            await using var reader = await state.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (reader.GetBoolean(0)) return Skipped(CollectionCoverageCodes.ScheduledSlotPending, "定时采集进行中，稍后再试。");
            nearRound = reader.GetBoolean(1);
        }

        // What the slot would plan, with the rules of its expansion, and the tasks of the cycle.
        var selection = Snapshot(await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct), targets);
        var cadences = await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct, CycleChannel.Platform);
        var times = await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct);
        var platformCycle = AppCollectionStore.PlatformCycle.For(times, key, zone, cadences, openTenants.Contains(tenant));
        var coverBound = AppCollectionStore.CoverBoundFunc(times, key, zone, cadences, CycleChannel.Platform);
        var nominal = AppCycleRules.NominalUtc(key, zone);
        var planned = await AppCollectionStore.PlanPairsAsync(connection, tx, tenant, site, selection, nominal, ct, coverBound, requeueCancelled: true,
            channel: CycleChannel.Platform, platform: platformCycle);
        // Every pair covered, or no platform available, still leaves open tasks to look at.
        if (planned.Skip is { } stopped && stopped.SkipCode is not (AutomaticMonitoringSelection.AlreadyCollectedCode or PlatformUnavailableCode))
            return stopped.SkipCode == SelectionEmptyCode ? CollectionBackfillRules.Of([]) : Skipped(stopped.SkipCode!, stopped.SkipMessage ?? "未补采。");
        var cycle = await AppCollectionStore.CycleTaskStatesAsync(connection, tx, tenant, site, nominal, ct, coverBound);
        var eligible = await AppCollectionStore.EligiblePairsAsync(connection, tx, tenant, site, selection, ct);
        // Never ahead of the schedule: a platform whose current cycle has not started (no due slot yet and no task of the cycle) is left out.
        var cyclePlatforms = cycle.Select(task => task.Platform).ToHashSet(StringComparer.Ordinal);
        var started = targets.Where(target => cyclePlatforms.Contains(target.Value.Engine)
                || AppCycleCalendar.CurrentCycleStart(times, target.Frequency, target.Anchor, now, zone) is not null)
            .Select(target => target.Value.Engine).ToHashSet(StringComparer.Ordinal);
        eligible.RemoveWhere(pair => !started.Contains(pair.Platform));
        var platforms = new Dictionary<string, PlatformCounts>(StringComparer.Ordinal);
        PlatformCounts Of(string engine) => platforms.TryGetValue(engine, out var counts) ? counts : platforms[engine] = new();

        // New pairs. The deadline is the one the Worker gives them: the end of the current cycle.
        var deadlineOf = AppCollectionStore.DeadlineFunc(times, key, zone, cadences, backfill: true, CycleChannel.Platform);
        string EngineOf(MonitoringCheckPair pair) => planned.Targets[pair.TargetIndex].Engine;
        var missing = planned.Skip is null ? planned.Pairs.Where(pair => started.Contains(EngineOf(pair))).ToArray() : [];
        var wanted = missing.Where(pair => !nearRound && deadlineOf(EngineOf(pair)) > now).ToArray();
        foreach (var pair in missing.Except(wanted)) Of(EngineOf(pair)).Reason = CollectionCoverageCodes.ScheduledSlotPending;
        if (planned.Unavailable.Length > 0)
        {
            var covered = cycle.Where(task => task.CheckStatus != "cancelled").Select(task => (task.PromptId, task.Platform)).ToHashSet();
            covered.UnionWith(await AppCollectionStore.ApiCoveredPairsAsync(connection, tx, tenant, site, platformCycle.PeriodStart, ct));
            foreach (var pair in eligible.Where(pair => planned.Unavailable.Contains(pair.Platform) && !covered.Contains(pair)))
                Of(pair.Platform).Reason = CollectionBackfillRules.PlatformUnavailableCode;
        }

        // The pairs with an open task. One a collector works on is left alone; otherwise the open task is the one to go on with.
        var newPairs = missing.Select(pair => (pair.PromptId, EngineOf(pair))).ToHashSet();
        var open = new List<(string Platform, Guid[] Tasks, bool Sent)>();
        foreach (var pair in cycle.Where(task => eligible.Contains((task.PromptId, task.Platform)) && !newPairs.Contains((task.PromptId, task.Platform)))
                     .GroupBy(task => (task.PromptId, task.Platform)))
        {
            var live = pair.Where(task => task.CheckStatus is "pending" or "running").ToArray();
            if (live.Length == 0 || pair.Any(task => task.CheckStatus == "succeeded")) continue;
            var waiting = live.Where(task => task.Leasable).Select(task => task.TaskId).ToArray();
            if (live.Any(task => task.LeaseValid)) Of(pair.Key.Platform).Leased++;
            else if (waiting.Length > 0) open.Add((pair.Key.Platform, waiting, false));
            else open.Add((pair.Key.Platform, live.Select(task => task.TaskId).ToArray(), true));
        }

        var paid = wanted;
        if (wanted.Length > 0)
        {
            var affordable = AppCollectionStore.AffordableChecks(await AvailableCreditsAsync(connection, tx, tenant, ct));
            if (affordable < wanted.Length)
            {
                paid = requireFullCredits ? [] : AppCollectionStore.InCollectionOrder(wanted, planned.CreationOrder, planned.Targets).Take(affordable).ToArray();
                foreach (var pair in wanted.Except(paid))
                {
                    Of(EngineOf(pair)).Unpaid++;
                    Of(EngineOf(pair)).Reason = CollectionBackfillRules.CreditInsufficientCode;
                }
                if (requireFullCredits) return CollectionBackfillRules.Of(Rows(platforms));
            }
        }

        // A task locked right now (being leased, transferred or closed) is skipped and counted as being collected.
        var handled = await RequeueOpenTasksAsync(connection, tx, open.Where(item => !item.Sent).SelectMany(item => item.Tasks).ToArray(), ct);
        handled.UnionWith(await ReopenSentTasksAsync(connection, tx, open.Where(item => item.Sent).SelectMany(item => item.Tasks).ToArray(), openTenants, ct));
        foreach (var item in open)
            if (item.Tasks.Any(handled.Contains)) Of(item.Platform).Requeued++;
            else Of(item.Platform).Leased++;

        DateTimeOffset? deadline = null;
        if (paid.Length > 0)
        {
            foreach (var pair in paid) Of(EngineOf(pair)).Queued++;
            var frozen = InstantCollectionPlanner.BuildRun(paid.Select(pair => new PromptTargetPair(pair.PromptId, pair.TargetKey)).ToArray(), planned.Targets, 1);
            var snapshot = JsonSerializer.SerializeToNode(frozen, Json)!.AsObject();
            snapshot["backfill"] = new JsonObject
            {
                ["keyHash"] = keyDigest, ["requeueCancelled"] = true, ["requireFullCredits"] = requireFullCredits,
                ["skippedForCredits"] = new JsonObject(platforms.Where(item => item.Value.Unpaid > 0).Select(item => KeyValuePair.Create(item.Key, (JsonNode?)item.Value.Unpaid))),
            };
            await using var insert = new MySqlCommand("""
                INSERT INTO schedule_slots
                    (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), @key, @selection, NULL, 0, @now, 'pending', NULL, NULL);
                """, connection, tx);
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString());
            insert.Parameters.AddWithValue("@plan", plan.Id.ToString());
            insert.Parameters.AddWithValue("@key", key);
            insert.Parameters.AddWithValue("@selection", snapshot.ToJsonString(Json));
            insert.Parameters.AddWithValue("@now", now.UtcDateTime);
            await insert.ExecuteNonQueryAsync(ct);
            deadline = paid.Max(pair => deadlineOf(EngineOf(pair)));
        }
        await tx.CommitAsync(ct);
        return CollectionBackfillRules.Of(Rows(platforms), deadline);

        static CollectionBackfillView Skipped(string code, string message) => CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, code, message);
    }

    private static CollectionBackfillPlatformView[] Rows(Dictionary<string, PlatformCounts> platforms)
        => platforms.Select(item => new CollectionBackfillPlatformView(item.Key, item.Value.Queued, item.Value.Requeued, item.Value.Leased,
            item.Value.Unpaid, item.Value.Reason)).ToArray();

    /// <summary>
    /// Requeues open tasks of the current cycle in place (12-17-backfill-today-regardless-collector), inside the backfill transaction. Each
    /// task is locked <c>FOR UPDATE SKIP LOCKED</c> and re-checked: still <see cref="AppCollectionStore.LeasableSql"/>, its deadline not
    /// passed and its check still open. For those, the claim gates a task carries itself are cleared: <c>next_attempt_at</c> = now
    /// (no backoff, no retry-budget stop), <c>last_block_reason</c> = NULL (incl. contract_retry_paused) and <c>failure_count</c> = 0.
    /// Status, lease columns, deadline, switch time, attempt count, the check and every credit row stay as they are: an expired App lease is
    /// already leasable (the next lease records it as that attempt's failure), and the device-level gates (same-device five minutes,
    /// cooldown) are device protection, not task state. Returns the tasks reset.
    /// </summary>
    internal static async Task<HashSet<Guid>> RequeueOpenTasksAsync(MySqlConnection connection, MySqlTransaction tx, IReadOnlyList<Guid> tasks,
        CancellationToken ct)
    {
        var reset = new HashSet<Guid>();
        foreach (var chunk in tasks.Chunk(500))
        {
            var locked = (await LockOpenTasksAsync(connection, tx, chunk, AppCollectionStore.LeasableSql, ct)).Select(task => task.Id).ToArray();
            if (locked.Length == 0) continue;
            await using (var update = new MySqlCommand($"""
                UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6), last_block_reason = NULL, failure_count = 0,
                    updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({Ids(locked)});
                """, connection, tx))
            {
                AddIds(update, locked);
                await update.ExecuteNonQueryAsync(ct);
            }
            reset.UnionWith(locked);
        }
        return reset;
    }

    /// <summary>
    /// The open tasks whose question may have been sent and that nobody holds any more: a web lease that ran out without a report, or an ended
    /// task whose check is still open. The task is the one to go on with (PRD 4.1), never closed to make a new one: a web task that another
    /// account may take goes back to the web queue (<see cref="WebAccountRotation"/>); otherwise it moves to its backup channel
    /// (<see cref="PlatformTaskTransfer.TryTransferAsync"/>, the user accepted that the question may be asked twice); a task without a usable
    /// backup goes back to the queue of its channel without a lease, and waits there for an account that may ask it. A web task that three
    /// accounts have asked and that cannot move is left to the Worker's sweep, which ends it. Its
    /// reservation and deadline stay either way. Locked and re-checked like <see cref="RequeueOpenTasksAsync"/>. A late report of the old
    /// lease is only audited. Returns the tasks handled.
    /// </summary>
    private static async Task<HashSet<Guid>> ReopenSentTasksAsync(MySqlConnection connection, MySqlTransaction tx, IReadOnlyList<Guid> tasks,
        AppTenantScope openTenants, CancellationToken ct)
    {
        var handled = new HashSet<Guid>();
        var runs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var chunk in tasks.Chunk(500))
        {
            var back = new List<(Guid Id, Guid Check)>();
            const string notHeld = "task.status <> 'succeeded' AND NOT (task.status IN ('leased', 'collecting') AND task.lease_until > UTC_TIMESTAMP(6))";
            foreach (var task in await LockOpenTasksAsync(connection, tx, chunk, notHeld, ct))
            {
                var web = await WebAccountRotation.StateAsync(connection, tx, task.Id, ct);
                if ((web is not { } state || !WebAccountRotationRules.CanRotate(state.Asked, state.Available))
                    && await PlatformTaskTransfer.TryTransferAsync(connection, tx, task.Id, task.Leased ? PlatformRouteRules.LeaseLost : PlatformRouteRules.TerminalFailure,
                        openTenants, BackfillTrigger, ct)) runs.Add(task.Run.ToString());
                else if (task.Leased && web is { } used && WebAccountRotationRules.Exhausted(used.Asked)) continue;
                else back.Add((task.Id, task.Check));
                handled.Add(task.Id);
            }
            if (back.Count == 0) continue;
            await using (var update = new MySqlCommand($"""
                UPDATE collector_tasks SET status = 'pending', next_attempt_at = UTC_TIMESTAMP(6), lease_owner = NULL, lease_until = NULL,
                    lease_app_binding_id = NULL, failure_count = 0, last_block_reason = NULL, completed_at = NULL, updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({Ids(back)});
                """, connection, tx))
            {
                AddIds(update, back.Select(task => task.Id));
                await update.ExecuteNonQueryAsync(ct);
            }
            await using var checks = new MySqlCommand($"""
                UPDATE visibility_checks SET status = 'pending', updated_at = UTC_TIMESTAMP(6) WHERE id IN ({Ids(back)}) AND status = 'running';
                """, connection, tx);
            AddIds(checks, back.Select(task => task.Check));
            await checks.ExecuteNonQueryAsync(ct);
        }
        foreach (var run in runs) await AppCollectionStore.UpdateRunStatusAsync(connection, tx, Guid.Parse(run), ct);
        return handled;
    }

    // Locks the given tasks that still meet the condition, before their deadline and with their check open; a task locked elsewhere is left out.
    private static async Task<List<(Guid Id, Guid Run, Guid Check, bool Leased)>> LockOpenTasksAsync(MySqlConnection connection, MySqlTransaction tx,
        IReadOnlyList<Guid> tasks, string condition, CancellationToken ct)
    {
        await using var select = new MySqlCommand($"""
            SELECT BIN_TO_UUID(task.id), BIN_TO_UUID(task.run_id), BIN_TO_UUID(task.check_id), task.status IN ('leased', 'collecting') FROM collector_tasks task FORCE INDEX (PRIMARY)
            WHERE task.id IN ({Ids(tasks)}) AND task.deadline_at > UTC_TIMESTAMP(6) AND {condition}
              AND EXISTS (SELECT 1 FROM visibility_checks chk WHERE chk.id = task.check_id AND chk.status IN ('pending', 'running'))
            FOR UPDATE OF task SKIP LOCKED;
            """, connection, tx);
        AddIds(select, tasks);
        var locked = new List<(Guid, Guid, Guid, bool)>();
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) locked.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), reader.GetBoolean(3)));
        return locked;
    }

    private static string Ids<T>(IReadOnlyCollection<T> ids) => string.Join(", ", ids.Select((_, i) => $"UUID_TO_BIN(@t{i})"));

    private static void AddIds(MySqlCommand command, IEnumerable<Guid> ids)
    {
        foreach (var (id, i) in ids.Select((id, i) => (id, i))) command.Parameters.AddWithValue($"@t{i}", id.ToString());
    }

    // The backfill slot of the plan with the same key hash, reported as it stands: queued (pending, or the checks of its run) or the reason the
    // Worker skipped it for. Requeued tasks are not repeated in the answer.
    private static async Task<CollectionBackfillView?> ReplayAsync(MySqlConnection connection, MySqlTransaction tx, Guid planId, string zoneId, Guid tenant,
        Guid site, string keyDigest, CancellationToken ct)
    {
        string status, slotKey, json;
        string? run, skipCode, skipMessage;
        await using (var query = new MySqlCommand("""
            SELECT status, skip_code, skip_message, local_slot_key, CAST(selection_snapshot AS CHAR), BIN_TO_UUID(run_id) FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@plan) AND JSON_UNQUOTE(JSON_EXTRACT(selection_snapshot, '$.backfill.keyHash')) = @hash
            ORDER BY created_at, id LIMIT 1;
            """, connection, tx))
        {
            query.Parameters.AddWithValue("@plan", planId.ToString());
            query.Parameters.AddWithValue("@hash", keyDigest);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            (status, skipCode, skipMessage, slotKey, json, run) = (reader.GetString(0), Text(1), Text(2), reader.GetString(3), reader.GetString(4), Text(5));
        }
        var selection = JsonSerializer.Deserialize<CollectionScheduleSelection>(json, Json) ?? Empty;
        var pairs = MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
            .GroupBy(pair => selection.Targets[pair.TargetIndex].Engine, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        // The pairs the balance did not cover when the backfill was asked for: they are not in the slot's selection.
        var refused = (JsonNode.Parse(json)?["backfill"]?["skippedForCredits"] as JsonObject ?? []).ToDictionary(item => item.Key, item => (int?)item.Value ?? 0, StringComparer.Ordinal);
        if (status == "skipped")
        {
            var held = refused.Select(item => new CollectionBackfillPlatformView(item.Key, 0, 0, 0, item.Value, CollectionBackfillRules.CreditInsufficientCode));
            if (skipCode is AutomaticMonitoringSelection.AlreadyCollectedCode or SelectionEmptyCode) return CollectionBackfillRules.Of(held, replayed: true);
            var code = skipCode == PlatformUnavailableCode ? CollectionBackfillRules.PlatformUnavailableCode : skipCode;
            var unpaid = code == CollectionBackfillRules.CreditInsufficientCode;
            var rows = pairs.Select(item => new CollectionBackfillPlatformView(item.Key, 0, 0, 0, unpaid ? item.Value : 0, code)).Concat(held).ToArray();
            return unpaid || code == CollectionBackfillRules.PlatformUnavailableCode ? CollectionBackfillRules.Of(rows, replayed: true)
                : CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, code, skipMessage ?? "同一幂等键的补采已被跳过。", rows, replayed: true);
        }
        var platforms = pairs.ToDictionary(item => item.Key, item => new PlatformCounts { Queued = item.Value }, StringComparer.Ordinal);
        foreach (var (engine, count) in refused)
            (platforms.TryGetValue(engine, out var counts) ? counts : platforms[engine] = new()).Unpaid = count;
        if (run is not null)
        {
            var collected = await RunChecksAsync(connection, tx, run, ct);
            foreach (var (engine, counts) in platforms)
            {
                var queued = collected.GetValueOrDefault(engine);
                // The balance had dropped by the time the slot ran.
                if (skipCode == AppCollectionStore.CreditPartialCode) counts.Unpaid += Math.Max(0, counts.Queued - queued);
                counts.Queued = queued;
            }
        }
        foreach (var counts in platforms.Values.Where(counts => counts.Unpaid > 0)) counts.Reason = CollectionBackfillRules.CreditInsufficientCode;
        var deadlineOf = AppCollectionStore.DeadlineFunc(await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct), slotKey,
            CollectionScheduleCalendar.ParseTimeZone(zoneId), await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct, CycleChannel.Platform),
            backfill: true, CycleChannel.Platform);
        return CollectionBackfillRules.Of(Rows(platforms), pairs.Count == 0 ? null : pairs.Keys.Max(deadlineOf), replayed: true);
    }

    /// <summary>The checks of a run by engine.</summary>
    internal static async Task<Dictionary<string, int>> RunChecksAsync(MySqlConnection connection, MySqlTransaction? tx, string run, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var query = new MySqlCommand("SELECT engine, COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) GROUP BY engine;", connection, tx);
        query.Parameters.AddWithValue("@run", run);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var engine = ModelCatalog.Normalize(reader.GetString(0));
            counts[engine] = counts.GetValueOrDefault(engine) + Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        }
        return counts;
    }
}
