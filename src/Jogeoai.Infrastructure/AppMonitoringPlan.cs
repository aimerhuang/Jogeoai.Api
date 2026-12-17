using System.Data;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The App channel's plans (design 4.1, KD-24): one <c>collection_schedules</c> row per brand, named
/// <see cref="PromptMonitoringIdentity.AppScheduleName"/>, daily at the main round time (<see cref="MonitoringRoundTimes.Main"/>): one
/// monitoring round a day (12-16-monitoring-three-rounds). The App evening plan <see cref="PromptMonitoringIdentity.AppEveningScheduleName"/>
/// (old twice_daily second round) is retired: never created or enabled, an enabled row is disabled by the reconcile. A new plan takes the current round time (read in its transaction with a shared lock,
/// <see cref="MonitoringRoundSettingsStore.ReadAsync"/>); an existing plan keeps its row's local_time, which the round-time setting
/// aligns when it is saved. Each App target is due at these slots by its own frequency
/// (<see cref="MonitoringFrequencyRules.IsDue"/>). The App plan is independent of the main plan: a brand may have
/// either plan or both. Their snapshots hold App cells only and are written with their own SQL — they never go through
/// <c>CollectionScheduleStore.Normalize</c>, which refuses providers outside the API registry. Nothing here creates a run,
/// a collector task or a credit reservation: a due slot is left pending and <see cref="AppCollectionStore.CreateCycleRunAsync"/>
/// expands it into the cycle run.
/// A tenant the App channel is not open for (Collector:AppTenantIds / AppChannel:OpenToAllTenants) is never read or written by this class.
/// </summary>
internal static class AppMonitoringPlan
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly CollectionScheduleSelection Empty = new([], [], 1);

    /// <summary>Slot skip code: the App channel is not open for the tenant (not listed in Collector:AppTenantIds and AppChannel:OpenToAllTenants off).</summary>
    internal const string NotOpenCode = "APP_CHANNEL_NOT_OPEN";

    /// <summary>
    /// Slot skip code: every platform that still has a prompt to collect lost its enabled consumer_app entry between the
    /// materialization of the slot and the creation of its cycle run, so nothing can be collected.
    /// </summary>
    internal const string PlatformUnavailableCode = "APP_PLATFORM_UNAVAILABLE";

    /// <summary>Slot skip code: the brand's main plan is paused and the App plan has not been reconciled to follow it yet.</summary>
    internal const string MainPausedCode = "SCHEDULE_DISABLED";

    internal const string TooLargeCode = "MONITORING_TOO_LARGE";
    internal const string SelectionEmptyCode = "MONITORING_SELECTION_EMPTY";

    /// <summary>A planned App slot: the frozen slot selection and, when the slot is not submitted, the skip code.</summary>
    internal sealed record SlotPlan(CollectionScheduleSelection Selected, string? SkipCode);

    /// <summary>
    /// The App plan snapshot: enabled prompts × enabled App targets. An 'all' prompt takes every App target, a custom prompt
    /// its scope ∩ App targets, and a custom prompt without an enabled App target in its scope is not part of the snapshot
    /// (never widened to all). API target keys in a scope do not match anything here.
    /// </summary>
    internal static CollectionScheduleSelection Snapshot(IReadOnlyList<MonitoringPromptScope> prompts,
        IReadOnlyList<AutomaticMonitoringSelection.Target> appTargets)
        => AutomaticMonitoringSelection.Select(prompts, appTargets, Empty);

    /// <summary>
    /// Pause is one brand-level switch: with a main plan the App plan follows it, without one the App plan's own flag is
    /// the switch and is left as it is.
    /// </summary>
    /// <param name="mainEnabled">The main plan's enabled flag; null when the brand has no main plan.</param>
    /// <param name="appEnabled">The App plan's current enabled flag.</param>
    internal static bool MirroredEnabled(bool? mainEnabled, bool appEnabled) => mainEnabled ?? appEnabled;

    /// <summary>
    /// Decides one App slot (<paramref name="kind"/>: the App slot at the main round time, the only App slot kind). Skipped, in this
    /// order: tenant not open → <see cref="NotOpenCode"/>; main plan paused → <see cref="MainPausedCode"/>; no App target due
    /// on <paramref name="slotLocalDate"/> → MONITORING_NOT_DUE; more than 200 prompts → MONITORING_TOO_LARGE; no prompt ×
    /// due target pair → MONITORING_SELECTION_EMPTY. Otherwise the slot is left pending with the due selection frozen. The
    /// 20-target and 1000-check limits of the API round do not apply.
    /// </summary>
    internal static SlotPlan PlanSlot(bool open, bool? mainEnabled, IReadOnlyList<MonitoringPromptScope> prompts,
        IReadOnlyList<AutomaticMonitoringSelection.Target> appTargets, DateOnly slotLocalDate,
        MonitoringSlotKind kind = MonitoringSlotKind.App)
    {
        if (kind != MonitoringSlotKind.App) throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        var due = appTargets.Where(t => MonitoringFrequencyRules.IsDue(t.Frequency, t.Anchor, slotLocalDate, kind)).ToArray();
        var selected = Snapshot(prompts, due);
        var skip = !open ? NotOpenCode
            : mainEnabled == false ? MainPausedCode
            : due.Length == 0 ? AutomaticMonitoringSelection.NotDueCode
            : prompts.Count > MonitoringMatrix.MaxPrompts ? TooLargeCode
            : selected.PromptIds.Count == 0 ? SelectionEmptyCode
            : null;
        return new(selected, skip);
    }

    /// <summary>The message stored with a skipped App slot.</summary>
    internal static string SkipMessage(string code) => code switch
    {
        NotOpenCode => "App 渠道尚未对该团队开放，本时隙未提交，也未预留积分。",
        MainPausedCode => "品牌监控已暂停，App 时隙未提交，也未预留积分。",
        AutomaticMonitoringSelection.NotDueCode => "本时隙没有按采集频率到期的 App 目标，未提交，也未预留积分。",
        TooLargeCode => "品牌启用的提问超过 200 个，App 时隙未提交。",
        AutomaticMonitoringSelection.AlreadyCollectedCode => "本时隙的 App 提问与平台已在当前周期内排入采集，未重复提交，也未预留积分。",
        PlatformUnavailableCode => "到期的 App 平台当前都不可用，本时隙未提交，也未预留积分。",
        _ => "没有可在 App 渠道采集的提问与目标，本时隙未提交。",
    };

    /// <summary>
    /// Plans a due App plan slot inside the materialization transaction (the plan row is already
    /// locked). Plain reads only. A tenant that is not open is skipped without reading anything; its slot freezes the stored
    /// plan snapshot.
    /// </summary>
    internal static async Task<(string SelectionJson, string? SkipCode, int UnmatchedPrompts)> PlanSlotAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenant, Guid site, bool open, string planSelectionJson, string localSlotKey, CancellationToken ct,
        MonitoringSlotKind kind = MonitoringSlotKind.App)
    {
        if (!open) return (planSelectionJson, NotOpenCode, 0);
        var main = await MainPlanAsync(connection, tx, tenant, site, ct);
        var targets = await TargetsAsync(connection, tx, tenant, site, ct);
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct);
        var plan = PlanSlot(true, main?.Enabled, prompts, targets, AutomaticMonitoringSelection.SlotLocalDate(localSlotKey), kind);
        return (JsonSerializer.Serialize(plan.Selected, Json), plan.SkipCode, AutomaticMonitoringSelection.UnmatchedCustomCount(prompts, plan.Selected));
    }

    /// <summary>
    /// The brand's enabled App targets (known platforms only) with their frequency and anchor; empty before 047. A frequency
    /// that cannot be parsed reads as <see cref="AppChannelDefinition.DefaultFrequency"/> (weekly).
    /// </summary>
    internal static async Task<IReadOnlyList<AutomaticMonitoringSelection.Target>> TargetsAsync(MySqlConnection connection,
        MySqlTransaction? tx, Guid tenant, Guid site, CancellationToken ct)
    {
        // App targets carry a frequency and an anchor, which cannot be stored before 047.
        if (!await AnswerModeSchema.IsMigratedAsync(connection, tx, ct)) return [];
        await using var query = Scoped(connection, tx, """
            SELECT BIN_TO_UUID(id), engine, monitoring_enabled_at, frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d')
            FROM site_targets WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND enabled=TRUE AND provider=@provider ORDER BY id;
            """, tenant, site);
        query.Parameters.AddWithValue("@provider", AppChannelDefinition.Provider);
        var result = new List<AutomaticMonitoringSelection.Target>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var engine = reader.GetString(1);
            if (!AppChannelDefinition.SupportsEngine(engine)) continue;
            result.Add(new(Guid.Parse(reader.GetString(0)),
                AutomaticMonitoringSelection.StoredTarget(AppChannelDefinition.Provider, engine, AppChannelDefinition.Locale,
                    AppChannelDefinition.Country, null),
                reader.IsDBNull(2) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)),
                MonitoringFrequencyRules.TryParse(reader.IsDBNull(3) ? null : reader.GetString(3), out var frequency)
                    ? frequency : AppChannelDefinition.DefaultFrequency,
                reader.IsDBNull(4) ? null : DateOnly.ParseExact(reader.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }
        return result;
    }

    /// <summary>
    /// Reconciles the App plan of one brand, at the moments the main plan is reconciled (after a site-target save, lazily
    /// on prompt-monitoring GET/POST and before main slots) and when monitoring is started.
    /// <list type="bullet">
    /// <item>Missing plan: created when the brand has an enabled App target and either monitoring is being started
    /// (<paramref name="starting"/>) or the brand already monitors (its main plan exists). Created enabled like the main
    /// plan (enabled without one), in the main plan's zone (brand zone without one), first slot at the next main round time.</item>
    /// <item>Existing plan: the snapshot is refreshed, and the version only moves when something changed. With a main plan
    /// the enabled flag and the zone follow it; without one they are left alone. A brand without enabled App targets keeps
    /// its plan and its flag (its slots simply have nothing due).</item>
    /// <item>Retired App evening plan, in the same transaction: an enabled row is disabled (<see cref="RetireEveningAsync"/>).</item>
    /// </list>
    /// Lock order: site → App plan row → App evening plan row. Does nothing for a tenant the App channel is not open for,
    /// and nothing for a brand whose tenant is not active (frozen included): the tenant is read in a subquery of the site
    /// lock statement, so no tenant row lock is taken and the lock order is unchanged.
    /// </summary>
    internal static async Task ReconcileAsync(MySqlDatabase database, Guid tenant, Guid site, bool open, bool starting, CancellationToken ct)
    {
        if (!open) return;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        string? brandZone;
        await using (var siteLock = Scoped(connection, tx, """
            SELECT COALESCE(b.time_zone, '') FROM sites s
            LEFT JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id=UUID_TO_BIN(@tenant) AND s.id=UUID_TO_BIN(@site) AND s.status='active'
              AND EXISTS (SELECT 1 FROM tenants t WHERE t.id = s.tenant_id AND t.status = 'active' AND t.deleted_at IS NULL)
            FOR UPDATE OF s;
            """, tenant, site))
            brandZone = await siteLock.ExecuteScalarAsync(ct) as string;
        if (brandZone is null) return;
        // Round times before any plan row lock (site → settings → plans): a save of the setting holds its row first and then the
        // plan rows, so a plan inserted here lands either before the save (and is aligned by it) or after it (with the new time).
        var times = await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct, forShare: true);
        var targets = await TargetsAsync(connection, tx, tenant, site, ct);
        var main = await MainPlanAsync(connection, tx, tenant, site, ct);
        Guid? appId = null;
        var enabled = false;
        var zone = "";
        var localTime = times.Main;
        CollectionScheduleSelection? old = null;
        await using (var query = Scoped(connection, tx, """
            SELECT BIN_TO_UUID(id), enabled, time_zone, selection_snapshot, TIME_FORMAT(local_time, '%H:%i') FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1 FOR UPDATE;
            """, tenant, site))
        {
            query.Parameters.AddWithValue("@name", PromptMonitoringIdentity.AppScheduleName);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                appId = Guid.Parse(reader.GetString(0));
                enabled = reader.GetBoolean(1);
                zone = reader.GetString(2);
                old = JsonSerializer.Deserialize<CollectionScheduleSelection>(reader.GetString(3), Json);
                localTime = CollectionScheduleCalendar.ParseLocalTime(reader.GetString(4));
            }
        }
        if (appId is null && (targets.Count == 0 || !(starting || main is not null))) return;
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct);
        var selection = Snapshot(prompts, targets);
        var json = JsonSerializer.Serialize(selection, Json);
        var now = DateTimeOffset.UtcNow;
        if (appId is null)
        {
            var planZone = main?.TimeZone ?? ValidZone(brandZone);
            var start = main?.Enabled ?? true;
            var planId = Guid.NewGuid();
            await using var insert = new MySqlCommand("""
                INSERT INTO collection_schedules
                    (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                     selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', NULL,
                        @local, @zone, @selection, @enabled, @next, 0, @now, @now);
                """, connection, tx);
            insert.Parameters.AddWithValue("@id", planId.ToString());
            insert.Parameters.AddWithValue("@tenant", tenant.ToString());
            insert.Parameters.AddWithValue("@site", site.ToString());
            insert.Parameters.AddWithValue("@name", PromptMonitoringIdentity.AppScheduleName);
            insert.Parameters.AddWithValue("@local", MonitoringRoundTimes.Format(times.Main));
            insert.Parameters.AddWithValue("@zone", planZone);
            insert.Parameters.AddWithValue("@selection", json);
            insert.Parameters.AddWithValue("@enabled", start);
            insert.Parameters.AddWithValue("@next", start ? NextSlot(planZone, now, times.Main).UtcDateTime : DBNull.Value);
            insert.Parameters.AddWithValue("@now", now.UtcDateTime);
            await insert.ExecuteNonQueryAsync(ct);
            if (start) await TryInsertInstantSlotAsync(connection, tx, tenant, site, planId, planZone, json, selection, now, ct);
            await RetireEveningAsync(connection, tx, tenant, site, now, ct);
            await tx.CommitAsync(ct);
            return;
        }
        var wanted = MirroredEnabled(main?.Enabled, enabled);
        // The zone only follows a main plan (anchors use the main plan's zone once it exists); without one it stays.
        var newZone = main?.TimeZone ?? zone;
        var zoneChanged = !string.Equals(zone, newZone, StringComparison.Ordinal);
        if (wanted == enabled && !zoneChanged && old is not null
            && CollectionIdentity.SelectionHash(old) == CollectionIdentity.SelectionHash(selection))
        {
            if (wanted) await TryInsertInstantSlotAsync(connection, tx, tenant, site, appId.Value, zone, json, selection, now, ct);
            await RetireEveningAsync(connection, tx, tenant, site, now, ct);
            await tx.CommitAsync(ct);
            return;
        }
        // Same next-slot rule as a schedule update: none while paused, the next slot at the row's own time when resumed or re-zoned,
        // else unchanged.
        var retime = wanted && (!enabled || zoneChanged);
        await using var update = new MySqlCommand($"""
            UPDATE collection_schedules SET enabled=@enabled, time_zone=@zone, selection_snapshot=@selection,
                {(!wanted ? "next_slot_at=NULL, " : retime ? "next_slot_at=@next, " : "")}version=version+1, updated_at=@now
            WHERE id=UUID_TO_BIN(@id);
            """, connection, tx);
        update.Parameters.AddWithValue("@id", appId.Value.ToString());
        update.Parameters.AddWithValue("@enabled", wanted);
        update.Parameters.AddWithValue("@zone", newZone);
        update.Parameters.AddWithValue("@selection", json);
        if (retime) update.Parameters.AddWithValue("@next", NextSlot(newZone, now, localTime).UtcDateTime);
        update.Parameters.AddWithValue("@now", now.UtcDateTime);
        await update.ExecuteNonQueryAsync(ct);
        if (wanted) await TryInsertInstantSlotAsync(connection, tx, tenant, site, appId.Value, newZone, json, selection, now, ct);
        await RetireEveningAsync(connection, tx, tenant, site, now, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// The App evening plan is retired (12-16-monitoring-three-rounds: one monitoring round a day, no twice_daily): every enabled
    /// App evening plan row of the brand is disabled (<c>enabled = FALSE</c>, <c>next_slot_at = NULL</c>); nothing is created or
    /// enabled. Its slots materialized before this end on their own App path. Runs inside the App plan's reconcile transaction,
    /// after the App plan row is locked (lock order site → App plan → App evening plan, as before).
    /// </summary>
    internal static async Task RetireEveningAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenant, Guid site,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var disable = Scoped(connection, tx, """
            UPDATE collection_schedules SET enabled=FALSE, next_slot_at=NULL, version=version+1, updated_at=@now
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name AND enabled=TRUE;
            """, tenant, site);
        disable.Parameters.AddWithValue("@name", PromptMonitoringIdentity.AppEveningScheduleName);
        disable.Parameters.AddWithValue("@now", now.UtcDateTime);
        await disable.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Inserts a pending instant slot (key: the current local second, <see cref="AppCycleRules.InstantSlotKey"/>) when the brand has enabled prompt × App
    /// platform pairs that the current cycle does not cover yet — a newly enabled App target, a new or newly enabled prompt,
    /// a prompt scope widened to an App platform (design: 11-27-app-first-cycle-now). The Worker expands it within its next
    /// pass through <see cref="AppCollectionStore.CreateCycleRunAsync"/>, which plans the same pairs with the same rules.
    /// Runs inside the reconcile transaction (site and App plan rows locked) for an open tenant and an enabled plan. Nothing is
    /// inserted while the plan's regular slot is due (the Worker takes it), while any slot of the plan is still pending (the
    /// Worker reconciles again after each App slot), after the plan's latest slot was skipped as APP_CHANNEL_NOT_OPEN (the
    /// Worker's tenant list differs from this process's), after a TENANT_FROZEN skip that no later App slot has followed
    /// (<see cref="FrozenSkipSql"/>: a cycle skipped while the tenant was frozen is not collected again after it is restored),
    /// or when every pair is covered or would be skipped. No run, task or reservation is written here.
    /// </summary>
    private static async Task TryInsertInstantSlotAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenant, Guid site,
        Guid planId, string zoneId, string selectionJson, CollectionScheduleSelection selection, DateTimeOffset now, CancellationToken ct)
    {
        if (selection.PromptIds.Count == 0 || selection.Targets.Count == 0) return;
        if (!await AppChannelSchema.IsMigratedAsync(connection, tx, ct)) return;
        var zone = CollectionScheduleCalendar.ParseTimeZone(zoneId);
        var key = AppCycleRules.InstantSlotKey(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        await using (var state = new MySqlCommand($"""
            SELECT plan.next_slot_at IS NULL OR plan.next_slot_at <= @now,
                   EXISTS (SELECT 1 FROM schedule_slots slot WHERE slot.schedule_id = plan.id
                           AND (slot.status = 'pending' OR slot.local_slot_key = @key))
                   OR COALESCE((SELECT last.skip_code = @closed FROM schedule_slots last WHERE last.schedule_id = plan.id
                                ORDER BY last.created_at DESC, last.id DESC LIMIT 1), FALSE)
                   OR {FrozenSkipSql}
            FROM collection_schedules plan WHERE plan.id = UUID_TO_BIN(@plan);
            """, connection, tx))
        {
            state.Parameters.AddWithValue("@now", now.UtcDateTime);
            state.Parameters.AddWithValue("@key", key);
            // The Worker answered the last slot with "not open": its Collector:AppTenantIds differs from this process's. No more
            // instant slots until a slot of the plan is expanded again, or each reconcile would add one that is skipped.
            state.Parameters.AddWithValue("@closed", NotOpenCode);
            AddFrozenSkipParameters(state);
            state.Parameters.AddWithValue("@plan", planId.ToString());
            await using var reader = await state.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetBoolean(0) || reader.GetBoolean(1)) return;
        }
        // Same per-platform deadline bound as the expansion of this instant slot, so a pair whose task was queued under a lower
        // frequency (longer deadline) gets an instant slot after the frequency is raised.
        var coverBound = AppCollectionStore.CoverBoundFunc(await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct), key, zone,
            await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct));
        var plan = await AppCollectionStore.PlanPairsAsync(connection, tx, tenant, site, selection,
            AppCycleRules.NominalUtc(key, zone), ct, coverBound);
        if (plan.Skip is not null) return;
        await using var insert = new MySqlCommand("""
            INSERT INTO schedule_slots
                (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), @key, @selection, NULL, 0, @now, 'pending', NULL, NULL);
            """, connection, tx);
        insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString());
        insert.Parameters.AddWithValue("@plan", planId.ToString());
        insert.Parameters.AddWithValue("@key", key);
        insert.Parameters.AddWithValue("@selection", selectionJson);
        insert.Parameters.AddWithValue("@now", now.UtcDateTime);
        await insert.ExecuteNonQueryAsync(ct);
    }

    // Tenant freeze (12-11-admin-tenant-brand-directory, design 6.4), a boolean SQL expression over the App plan row aliased
    // "plan": the App plan's latest slot was skipped as TENANT_FROZEN. One App plan per brand since the App evening plan was retired
    // (12-16-monitoring-three-rounds), so only that plan is read. The stop ends by itself with the next App slot, which is newer than
    // the frozen one: the next regular slot, or a manual backfill slot (InsertBackfillSlotAsync does not apply this stop). Used by
    // the automatic instant slot only.
    private const string FrozenSkipSql = """
        COALESCE((SELECT last.skip_code = @frozen FROM schedule_slots last WHERE last.schedule_id = plan.id
                  ORDER BY last.created_at DESC, last.id DESC LIMIT 1), FALSE)
        """;

    private static void AddFrozenSkipParameters(MySqlCommand command) => command.Parameters.AddWithValue("@frozen", TenantFreeze.Code);

    /// <summary>
    /// Inserts the App part of a one-click backfill (task 12-07-collection-completeness-coverage, design「补采 / App 渠道」): one
    /// pending instant slot of the App plan whose snapshot keeps only the pairs to queue again and carries
    /// <c>"backfill": {"keyHash": …, "requeueCancelled": true}</c>. The Worker expands it like any instant slot, except that a pair
    /// whose check of this cycle is cancelled (written off, credit released) is no longer covered
    /// (<see cref="AppCollectionStore.CoveredPairsAsync"/> with requeueCancelled). Pairs still queued are never queued twice.
    /// <para>Whatever the collectors did (task 12-17-backfill-today-regardless-collector, design §2.2): a pair of the cycle whose check
    /// is still open and whose task is queued, waiting for a retry (backoff, retry budget) or behind an expired lease is requeued in
    /// place in the same transaction (<see cref="RequeueOpenTasksAsync"/>; RequeuedCount); a pair a device holds under a live lease is
    /// left alone (LeasedCount); a pair with a succeeded check is collected. Paused platforms are queued and requeued too and only
    /// reported (PausedPlatforms). Only requeued, nothing new → no slot is inserted (status queued, SlotId null).</para>
    /// <para>One READ COMMITTED transaction, the reconcile lock order: site <c>FOR UPDATE</c> → App plan row <c>FOR UPDATE</c> → the tasks
    /// requeued (<c>FOR UPDATE SKIP LOCKED</c>). In order:
    /// a slot of this plan with the same key hash → returned as it is (replay); no visible enabled App target → null (channel not
    /// applicable); no App plan → MONITORING_NOT_STARTED; plan paused → MONITORING_PAUSED; latest slot APP_CHANNEL_NOT_OPEN → same
    /// code; regular slot due (the App plan's or the App evening plan's), a pending slot of either plan or a slot with this second's
    /// key → SCHEDULED_SLOT_PENDING; then planning (pairs not
    /// covered or cancelled, platforms with an entry, platforms whose current cycle has started) and the open tasks of the covered
    /// pairs; nothing to queue or requeue → NOTHING_TO_BACKFILL; new pairs and a balance below one check → CREDIT_INSUFFICIENT (the open
    /// tasks are then not requeued either).</para>
    /// Tenant freeze: an App slot skipped as TENANT_FROZEN does not hold a backfill back (only the automatic instant slot stops,
    /// <see cref="FrozenSkipSql"/>). The tenant status is not read here: a backfill slot queued for a tenant that is frozen before
    /// the Worker expands it is skipped there as TENANT_FROZEN, and a replay of its key then returns that skipped slot.
    /// No run, task or reservation is written here. Returns null for a tenant the channel is not open for or before 049.
    /// <para>The admin「补采今日」(task 12-15-model-reenable-admin-backfill) passes <paramref name="onlyEngine"/> (only that platform's
    /// App target is kept, so no target of it → null) and <paramref name="requireFullCredits"/> (the balance must cover the estimated
    /// credits of the new pairs, not just one check); the admin global backfill passes <paramref name="requireFullCredits"/> only.
    /// The defaults keep the brand-side backfill's rules.</para>
    /// </summary>
    internal static async Task<CollectionBackfillAppResult?> InsertBackfillSlotAsync(MySqlDatabase database, Guid tenant, Guid site, bool open,
        string keyDigest, CancellationToken ct, DateTimeOffset? nowUtc = null, string? onlyEngine = null, bool requireFullCredits = false)
    {
        if (!open) return null;
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        if (!await AppChannelSchema.IsMigratedAsync(connection, null, ct)) return null;
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var siteLock = Scoped(connection, tx, """
            SELECT s.id FROM sites s WHERE s.tenant_id=UUID_TO_BIN(@tenant) AND s.id=UUID_TO_BIN(@site) AND s.status='active' FOR UPDATE OF s;
            """, tenant, site))
            if (await siteLock.ExecuteScalarAsync(ct) is null)
                throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(connection, tx, ct);
        var targets = (await TargetsAsync(connection, tx, tenant, site, ct)).Where(target => !exclusion.IsExcluded(target.Value)).ToArray();
        if (onlyEngine is not null)
            targets = targets.Where(target => string.Equals(ModelCatalog.Normalize(target.Value.Engine), onlyEngine, StringComparison.Ordinal)).ToArray();
        (Guid Id, bool Enabled, string Zone, DateTimeOffset? Next)? plan = null;
        await using (var query = Scoped(connection, tx, """
            SELECT BIN_TO_UUID(id), enabled, time_zone, next_slot_at FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1 FOR UPDATE;
            """, tenant, site))
        {
            query.Parameters.AddWithValue("@name", PromptMonitoringIdentity.AppScheduleName);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                plan = (Guid.Parse(reader.GetString(0)), reader.GetBoolean(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
        }
        if (plan is { } existingPlan && await BackfillSlotAsync(connection, tx, tenant, site, existingPlan.Id, existingPlan.Zone, keyDigest, ct) is { } replay)
            return replay;
        if (targets.Length == 0) return null;
        if (plan is not { } app) return Skipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启 App 监控，未补采。");
        if (!app.Enabled) return Skipped("MONITORING_PAUSED", "品牌监控已暂停，未补采。");

        var zone = CollectionScheduleCalendar.ParseTimeZone(app.Zone);
        var key = AppCycleRules.InstantSlotKey(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        // The retired App evening plan stays in this read-only check: an evening slot made before it was disabled may still be
        // pending on the release day, and a backfill must not queue that cycle ahead of it (plain read; lock order unchanged).
        // A TENANT_FROZEN skip is not a stop here (unlike the automatic instant slot, FrozenSkipSql): a backfill is the tenant's own
        // request after it is restored and is charged as usual; while the tenant is frozen the endpoint is refused before it gets here.
        await using (var state = new MySqlCommand("""
            SELECT plan.next_slot_at IS NULL OR plan.next_slot_at <= @now
                   OR EXISTS (SELECT 1 FROM collection_schedules evening WHERE evening.tenant_id = plan.tenant_id
                              AND evening.site_id = plan.site_id AND evening.name = @evening AND evening.enabled = TRUE
                              AND evening.next_slot_at <= @now),
                   EXISTS (SELECT 1 FROM schedule_slots slot WHERE slot.schedule_id = plan.id
                           AND (slot.status = 'pending' OR slot.local_slot_key = @key))
                   OR EXISTS (SELECT 1 FROM schedule_slots slot JOIN collection_schedules evening ON evening.id = slot.schedule_id
                              WHERE evening.tenant_id = plan.tenant_id AND evening.site_id = plan.site_id AND evening.name = @evening
                              AND slot.status = 'pending'),
                   COALESCE((SELECT last.skip_code = @closed FROM schedule_slots last WHERE last.schedule_id = plan.id
                             ORDER BY last.created_at DESC, last.id DESC LIMIT 1), FALSE)
            FROM collection_schedules plan WHERE plan.id = UUID_TO_BIN(@plan);
            """, connection, tx))
        {
            state.Parameters.AddWithValue("@now", now.UtcDateTime);
            state.Parameters.AddWithValue("@key", key);
            state.Parameters.AddWithValue("@closed", NotOpenCode);
            state.Parameters.AddWithValue("@plan", app.Id.ToString());
            state.Parameters.AddWithValue("@evening", PromptMonitoringIdentity.AppEveningScheduleName);
            await using var reader = await state.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            // The Worker answered the last slot with "not open": its Collector:AppTenantIds differs from this process's.
            if (reader.GetBoolean(2)) return Skipped(NotOpenCode, "App 渠道的采集服务尚未对该团队开放，未补采。");
            if (reader.GetBoolean(0) || reader.GetBoolean(1))
                return Skipped(CollectionCoverageCodes.ScheduledSlotPending, "App 定时采集进行中，稍后再试。");
        }

        // The pairs not covered, or covered only by a check written off in this cycle; same rules as the slot's expansion.
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct);
        var selection = Snapshot(prompts, targets);
        var cadences = await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct);
        var times = await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct);
        var coverBound = AppCollectionStore.CoverBoundFunc(times, key, zone, cadences);
        var nominal = AppCycleRules.NominalUtc(key, zone);
        var planned = await AppCollectionStore.PlanPairsAsync(connection, tx, tenant, site, selection, nominal, ct, coverBound, requeueCancelled: true);
        // Every pair covered no longer means nothing to do (12-17): a covered pair may still be an open task to requeue in place.
        if (planned.Skip is { } stopped && stopped.SkipCode != AutomaticMonitoringSelection.AlreadyCollectedCode)
            return stopped.SkipCode is SelectionEmptyCode
                ? Nothing("当前周期没有缺失的 App 组合，没有可补的组合。", [], 0)
                : Skipped(stopped.SkipCode!, stopped.SkipMessage ?? "未补采。");
        var skipped = planned.Skip is null
            ? planned.Unavailable.Select(engine => new CollectionBackfillPlatformSkip(engine, PlatformUnavailableCode)).ToList()
            : [];
        // Pairs not due yet are never collected ahead of the schedule: a platform whose current cycle has not started (no due slot
        // yet and no task of the cycle) is left out.
        var cycle = await AppCollectionStore.CycleTaskStatesAsync(connection, tx, tenant, site, nominal, ct, coverBound);
        var cyclePlatforms = cycle.Select(task => task.Platform).ToHashSet(StringComparer.Ordinal);
        var startedEngines = targets.Where(target => cyclePlatforms.Contains(target.Value.Engine)
                || AppCycleCalendar.CurrentCycleStart(times, target.Frequency, target.Anchor, now, zone) is not null)
            .Select(target => target.Value.Engine).ToHashSet(StringComparer.Ordinal);
        var pairs = planned.Skip is null
            ? planned.Pairs.Where(pair => startedEngines.Contains(planned.Targets[pair.TargetIndex].Engine)).ToArray()
            : [];

        // The covered pairs of the cycle (12-17-backfill-today-regardless-collector, design §2.2), among the pairs the slot would plan:
        // a succeeded check → collected, nothing to do; a live lease (or another state still in progress, such as a result being
        // stored) → left alone and counted as leased; otherwise an open check whose task is queued, waiting for a retry (backoff,
        // retry budget) or behind an expired lease → requeued in place below. Written-off pairs are not covered (requeueCancelled) and
        // are in `pairs`.
        var eligible = await AppCollectionStore.EligiblePairsAsync(connection, tx, tenant, site, selection, ct);
        var queuedPairs = pairs.Select(pair => (pair.PromptId, planned.Targets[pair.TargetIndex].Engine)).ToHashSet();
        var leased = 0;
        var openTasks = new List<(string Platform, Guid[] Tasks)>();
        foreach (var group in cycle.Where(task => startedEngines.Contains(task.Platform) && eligible.Contains((task.PromptId, task.Platform))
                         && !queuedPairs.Contains((task.PromptId, task.Platform)))
                     .GroupBy(task => (task.PromptId, task.Platform)))
        {
            var live = group.Where(task => task.CheckStatus is "pending" or "running").ToArray();
            if (live.Length == 0 || group.Any(task => task.CheckStatus == "succeeded")) continue;
            var resettable = live.Where(task => task.Leasable && !task.LeaseValid).Select(task => task.TaskId).ToArray();
            if (live.Any(task => task.LeaseValid) || resettable.Length == 0) leased++;
            else openTasks.Add((group.Key.Platform, resettable));
        }
        if (pairs.Length == 0 && openTasks.Count == 0)
            return Nothing(NothingMessage(leased), skipped, leased);

        // The checks are priced by their platform's target mode as the Worker will write them (12-12-app-answer-mode-deep: a deep
        // check is 15, AppAnswerModeControl.TaskModesAsync); without a deep target this is pairs × 10, as before. Only new pairs are
        // priced: a requeued task keeps its check and its reservation (held for a regular slot, taken on lease otherwise).
        var modes = await AppAnswerModeControl.TaskModesAsync(connection, tx, tenant, site, ct);
        var estimated = EstimateCredits(pairs.Select(pair => planned.Targets[pair.TargetIndex].Engine), modes);

        // Credits are reserved per check when leased; refuse only when not even one check can be paid for. Only checked when new pairs
        // are queued; a refusal leaves the open tasks as they are too (the whole App part is not backfilled).
        if (pairs.Length > 0)
            await using (var balance = Scoped(connection, tx, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant, site))
            {
                var value = await balance.ExecuteScalarAsync(ct);
                var available = value is null or DBNull ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (available < PromptMonitoringPricing.UnitPrice)
                    return new(CollectionBackfillAppStatus.Skipped, null, pairs.Length, estimated, null, skipped,
                        "CREDIT_INSUFFICIENT", $"余额不足，未补采：当前可用 {available:0.###} 积分，不足一次检测（{PromptMonitoringPricing.UnitPrice:0} 积分）。", false)
                    { LeasedCount = leased };
                // Admin「补采今日」/ global backfill: the whole batch must be affordable now (credits already held by the API backfill are not available).
                if (requireFullCredits && available < estimated)
                    return new(CollectionBackfillAppStatus.Skipped, null, pairs.Length, estimated, null, skipped,
                        "CREDIT_INSUFFICIENT", $"余额不足，未补采：本次需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分。", false)
                    { LeasedCount = leased };
            }

        // Requeue in place: a task locked right now (being leased, or handled by the deadline pass) is skipped and counted as leased;
        // the next backfill looks at it again.
        var reset = await RequeueOpenTasksAsync(connection, tx, openTasks.SelectMany(pair => pair.Tasks).ToArray(), ct);
        var requeued = openTasks.Where(pair => pair.Tasks.Any(reset.Contains)).ToArray();
        leased += openTasks.Count - requeued.Length;
        if (pairs.Length == 0 && requeued.Length == 0)
            return Nothing(NothingMessage(leased), skipped, leased);

        // R4: a paused platform is queued and requeued like any other; it is only reported (collected once it is resumed; a cycle that
        // ends first writes the pair off as not collected, nothing charged).
        var pausedSet = await PausedPlatformsAsync(connection, tx, ct);
        var paused = pairs.Select(pair => planned.Targets[pair.TargetIndex].Engine).Concat(requeued.Select(pair => pair.Platform))
            .Where(pausedSet.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        Guid? slotId = null;
        DateTimeOffset? deadline = null;
        if (pairs.Length > 0)
        {
            var frozen = InstantCollectionPlanner.BuildRun(pairs.Select(pair => new PromptTargetPair(pair.PromptId, pair.TargetKey)).ToArray(),
                planned.Targets, 1);
            var snapshot = JsonSerializer.SerializeToNode(frozen, Json)!.AsObject();
            snapshot["backfill"] = new System.Text.Json.Nodes.JsonObject { ["keyHash"] = keyDigest, ["requeueCancelled"] = true };
            slotId = Guid.NewGuid();
            await using (var insert = new MySqlCommand("""
                INSERT INTO schedule_slots
                    (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), @key, @selection, NULL, 0, @now, 'pending', NULL, NULL);
                """, connection, tx))
            {
                insert.Parameters.AddWithValue("@id", slotId.Value.ToString());
                insert.Parameters.AddWithValue("@plan", app.Id.ToString());
                insert.Parameters.AddWithValue("@key", key);
                insert.Parameters.AddWithValue("@selection", snapshot.ToJsonString(Json));
                insert.Parameters.AddWithValue("@now", now.UtcDateTime);
                await insert.ExecuteNonQueryAsync(ct);
            }
            // The deadline the Worker gives these tasks (CreateCycleRunAsync with the backfill marker): the end of the current cycle.
            var deadlineOf = AppCollectionStore.DeadlineFunc(times, key, zone, cadences, backfill: true);
            deadline = pairs.Select(pair => deadlineOf(planned.Targets[pair.TargetIndex].Engine)).Max();
        }
        await tx.CommitAsync(ct);

        var parts = new List<string>();
        if (pairs.Length > 0)
            parts.Add($"已排入 App 补采：{pairs.Length} 个组合，约 {estimated:0.###} 积分（领取时逐条预留），截止 {deadline:yyyy-MM-dd HH:mm} UTC");
        if (requeued.Length > 0) parts.Add($"已重新下发 {requeued.Length} 个本周期还没采到的 App 任务（立即可领取，不另预留积分）");
        if (leased > 0) parts.Add($"{leased} 个组合正在采集中");
        if (paused.Length > 0) parts.Add($"平台 {string.Join("、", paused)} 暂停中，恢复后才会采集");
        return new(CollectionBackfillAppStatus.Queued, slotId, pairs.Length, estimated, deadline, skipped, null, string.Join("；", parts) + "。", false)
        {
            RequeuedCount = requeued.Length, LeasedCount = leased, PausedPlatforms = paused,
        };

        static string NothingMessage(int leased) => leased > 0
            ? $"当前周期没有缺失的 App 组合，{leased} 个组合正在采集中。"
            : "当前周期没有缺失的 App 组合，没有可补的组合。";
        static CollectionBackfillAppResult Skipped(string code, string message)
            => new(CollectionBackfillAppStatus.Skipped, null, 0, 0m, null, [], code, message, false);
        static CollectionBackfillAppResult Nothing(string message, IReadOnlyList<CollectionBackfillPlatformSkip> platforms, int leased)
            => new(CollectionBackfillAppStatus.NothingToBackfill, null, 0, 0m, null, platforms, CollectionCoverageCodes.NothingToBackfill, message, false)
            { LeasedCount = leased };
    }

    /// <summary>
    /// Requeues open App tasks of the current cycle in place (12-17-backfill-today-regardless-collector, design §2.2), inside the
    /// backfill transaction after the site and App plan locks. Each task is locked <c>FOR UPDATE SKIP LOCKED</c> and re-checked: still
    /// in <see cref="AppDispatchSql.LeasableStatus"/> (queued, waiting for a retry, or behind an expired lease), its deadline not passed and
    /// its check still pending / running. For those, the claim gates a task carries itself are cleared: <c>next_attempt_at</c> = now
    /// (no backoff, no retry-budget stop), <c>last_block_reason</c> = NULL (incl. contract_retry_paused) and <c>failure_count</c> = 0.
    /// Status, lease columns, deadline, attempt count, the check and every credit row stay as they are: an expired lease is already
    /// leasable (the next lease records it as that attempt's failure), and the device-level gates (same-device five minutes, cooldown)
    /// are device protection, not task state. No lock is waited for (SKIP LOCKED), so the lease (binding → device → platform → task →
    /// credit account) and the deadline pass (task → credit account → check → run) cannot deadlock with it. Returns the tasks reset.
    /// </summary>
    private static async Task<HashSet<Guid>> RequeueOpenTasksAsync(MySqlConnection connection, MySqlTransaction tx, IReadOnlyList<Guid> tasks,
        CancellationToken ct)
    {
        var reset = new HashSet<Guid>();
        var leasable = AppDispatchSql.LeasableStatus.Replace("status", "task.status", StringComparison.Ordinal)
            .Replace("lease_until", "task.lease_until", StringComparison.Ordinal);
        foreach (var chunk in tasks.Chunk(500))
        {
            var ids = string.Join(", ", chunk.Select((_, i) => $"UUID_TO_BIN(@t{i})"));
            var locked = new List<Guid>();
            await using (var select = new MySqlCommand($"""
                SELECT BIN_TO_UUID(task.id) FROM collector_tasks task
                WHERE task.id IN ({ids}) AND task.channel = @channel AND task.deadline_at > UTC_TIMESTAMP(6) AND {leasable}
                  AND EXISTS (SELECT 1 FROM visibility_checks chk WHERE chk.id = task.check_id AND chk.status IN ('pending', 'running'))
                FOR UPDATE OF task SKIP LOCKED;
                """, connection, tx))
            {
                select.Parameters.AddWithValue("@channel", AppChannelDefinition.CollectorChannel);
                for (var i = 0; i < chunk.Length; i++) select.Parameters.AddWithValue($"@t{i}", chunk[i].ToString());
                await using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) locked.Add(Guid.Parse(reader.GetString(0)));
            }
            if (locked.Count == 0) continue;
            await using (var update = new MySqlCommand($"""
                UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6), last_block_reason = NULL, failure_count = 0,
                    updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({string.Join(", ", locked.Select((_, i) => $"UUID_TO_BIN(@t{i})"))});
                """, connection, tx))
            {
                for (var i = 0; i < locked.Count; i++) update.Parameters.AddWithValue($"@t{i}", locked[i].ToString());
                await update.ExecuteNonQueryAsync(ct);
            }
            reset.UnionWith(locked);
        }
        return reset;
    }

    // A backfill slot of the plan with the same key hash, reported as it stands (its pairs, its current status). A skipped one
    // keeps the code the Worker gave it, TENANT_FROZEN included (queued, then the tenant was frozen before the slot was expanded).
    private static async Task<CollectionBackfillAppResult?> BackfillSlotAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenant,
        Guid site, Guid planId, string zoneId, string keyDigest, CancellationToken ct)
    {
        string id, status, slotKey, json;
        string? skipCode, skipMessage;
        await using (var query = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), status, skip_code, skip_message, local_slot_key, CAST(selection_snapshot AS CHAR) FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@plan) AND JSON_UNQUOTE(JSON_EXTRACT(selection_snapshot, '$.backfill.keyHash')) = @hash
            ORDER BY created_at, id LIMIT 1;
            """, connection, tx))
        {
            query.Parameters.AddWithValue("@plan", planId.ToString());
            query.Parameters.AddWithValue("@hash", keyDigest);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            (id, status, skipCode, skipMessage, slotKey, json) = (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5));
        }
        var selection = JsonSerializer.Deserialize<CollectionScheduleSelection>(json, Json) ?? Empty;
        var pairs = (int)MonitoringMatrix.CountChecks(selection);
        // Priced like the first answer (EstimateCredits with the brand's current target modes); without a deep target: pairs × 10.
        var modes = await AppAnswerModeControl.TaskModesAsync(connection, tx, tenant, site, ct);
        var credits = modes.DeepTargets.Count == 0 ? PromptMonitoringPricing.Estimate((long)pairs)
            : EstimateCredits(MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
                .SelectMany(pair => Enumerable.Repeat(selection.Targets[pair.TargetIndex].Engine, Math.Max(0, selection.SampleCount))), modes);
        if (status == "skipped")
            return new(CollectionBackfillAppStatus.Skipped, Guid.Parse(id), pairs, credits, null, [], skipCode,
                skipMessage ?? "同一幂等键的 App 补采时隙已被跳过。", true);
        var zone = CollectionScheduleCalendar.ParseTimeZone(zoneId);
        var deadlineOf = AppCollectionStore.DeadlineFunc(await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct), slotKey, zone,
            await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct), backfill: true);
        DateTimeOffset? deadline = selection.Targets.Count == 0 ? null : selection.Targets.Select(target => deadlineOf(target.Engine)).Max();
        return new(CollectionBackfillAppStatus.Queued, Guid.Parse(id), pairs, credits, deadline, [], null,
            $"同一幂等键的 App 补采已排队：{pairs} 个组合，约 {credits:0.###} 积分。", true);
    }

    // One entry per check (its platform): fast checks at 10 and deep ones at 15 (AppChannelPricing.Estimate).
    private static decimal EstimateCredits(IEnumerable<string> checkEngines, AppAnswerModeControl.TaskModes modes)
    {
        var engines = checkEngines.ToArray();
        var deep = engines.LongCount(engine => modes.CheckMode(engine) == AnswerMode.Deep);
        return AppChannelPricing.Estimate(engines.Length - deep, deep);
    }

    private static async Task<HashSet<string>> PausedPlatformsAsync(MySqlConnection connection, MySqlTransaction tx, CancellationToken ct)
    {
        var paused = new HashSet<string>(StringComparer.Ordinal);
        await using var query = new MySqlCommand(
            "SELECT platform_code FROM collector_app_platform_states WHERE paused_at IS NOT NULL;", connection, tx);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) paused.Add(reader.GetString(0));
        return paused;
    }

    private sealed record MainPlan(bool Enabled, string TimeZone);

    // Plain read: every caller either holds the site lock (which serializes schedule updates) or only needs the latest
    // committed flag.
    private static async Task<MainPlan?> MainPlanAsync(MySqlConnection connection, MySqlTransaction? tx, Guid tenant, Guid site,
        CancellationToken ct)
    {
        await using var plan = Scoped(connection, tx, """
            SELECT enabled, time_zone FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1;
            """, tenant, site);
        plan.Parameters.AddWithValue("@name", PromptMonitoringIdentity.ScheduleName);
        await using var reader = await plan.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetBoolean(0), reader.GetString(1)) : null;
    }

    private static DateTimeOffset NextSlot(string zone, DateTimeOffset now, TimeOnly localTime)
        => CollectionScheduleCalendar.NextAfter("daily", null, localTime, CollectionScheduleCalendar.ParseTimeZone(zone), now);

    // Same fallback as the frequency anchors (ManagementStore.BrandLocalDate): an invalid brand zone reads as Asia/Shanghai.
    private static string ValidZone(string? timeZone)
    {
        try { return CollectionScheduleCalendar.ParseTimeZone(timeZone ?? "").Id; }
        catch (CollectorStoreException) { return CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai").Id; }
    }

    private static MySqlCommand Scoped(MySqlConnection connection, MySqlTransaction? tx, string sql, Guid tenant, Guid site)
    {
        var command = new MySqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("@tenant", tenant.ToString());
        command.Parameters.AddWithValue("@site", site.ToString());
        return command;
    }
}
