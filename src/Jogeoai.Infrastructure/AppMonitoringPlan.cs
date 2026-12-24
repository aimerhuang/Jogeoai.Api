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
/// <para>The web channel's plan (<see cref="PromptMonitoringIdentity.WebScheduleName"/>, 12-21-web-channel-monitoring) is kept by the same
/// code, parameterized by <see cref="CycleChannel"/>: web_collector targets only, open to every tenant (no App open list), its
/// enabled flag following the main plan, or the App plan when the brand has no main plan; a missing web plan is created when
/// monitoring is started or the brand already monitors (main or App plan). Both plans are retired: the reconcile leaves them alone.</para>
/// <para>The domestic platform plan (<see cref="PromptMonitoringIdentity.DomesticScheduleName"/>, 12-23-domestic-channel-unify) replaces both once
/// the stored configuration is converted (migration 094): domestic_platform targets, one plan per brand following the main plan, each
/// platform collected on the channel its main / backup settings give it. Entry point: <see cref="DomesticMonitoringPlan.ReconcileAsync"/>;
/// the backfill of its missing pairs is in AppMonitoringPlan.Backfill.cs.</para>
/// </summary>
internal static partial class AppMonitoringPlan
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
    /// What a reconcile decided about collecting now, for the result of a write (12-23-domestic-channel-unify, design §6).
    /// </summary>
    /// <param name="Missing">The prompt × platform pairs the current cycle does not cover yet. An instant slot for them was inserted, unless
    /// (platform plan) the balance does not cover a single one.</param>
    /// <param name="Code">Why nothing is missing or nothing may be collected now; null when <paramref name="Missing"/> is positive.</param>
    /// <param name="Message">The message that goes with <paramref name="Code"/>.</param>
    internal sealed record InstantPlan(int Missing, string? Code = null, string? Message = null)
    {
        /// <summary>The missing pairs of the brand in the order the slot collects them (platform plan); null when nothing is missing.</summary>
        public IReadOnlyList<(Guid PromptId, string Platform)>? Pairs { get; init; }

        /// <summary>
        /// After <see cref="For"/>: how many of <see cref="Missing"/> the balance reaches. Null: the pairs are the whole slot, so the balance alone decides.
        /// </summary>
        public int? Covered { get; init; }

        /// <summary>
        /// The part of the decision that belongs to one write: the missing pairs of its prompts (and platforms). The slot still collects for the
        /// whole brand, older prompts first, so the balance may be used up before it reaches them.
        /// </summary>
        internal InstantPlan For(IReadOnlyCollection<Guid> prompts, IReadOnlySet<string>? platforms, decimal available)
        {
            if (Pairs is null) return this;
            bool Own((Guid PromptId, string Platform) pair) => prompts.Contains(pair.PromptId) && platforms?.Contains(pair.Platform) != false;
            return Pairs.Count(Own) is > 0 and var missing
                ? this with { Missing = missing, Covered = Pairs.Take(AppCollectionStore.AffordableChecks(available)).Count(Own) }
                : new(0, AutomaticMonitoringSelection.AlreadyCollectedCode, SkipMessage(AutomaticMonitoringSelection.AlreadyCollectedCode, CycleChannel.Platform));
        }
    }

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

    /// <summary>The message stored with a skipped slot of <paramref name="channel"/> (App by default).</summary>
    internal static string SkipMessage(string code, CycleChannel channel) => channel switch
    {
        CycleChannel.App => SkipMessage(code),
        CycleChannel.Web => WebSkipMessage(code),
        _ => PlatformSkipMessage(code),
    };

    // Shown to customers: never names a channel.
    private static string PlatformSkipMessage(string code) => code switch
    {
        MainPausedCode => "品牌监控已暂停，国内平台时隙未提交，也未预留积分。",
        AutomaticMonitoringSelection.NotDueCode => "本时隙没有按采集频率到期的国内平台，未提交，也未预留积分。",
        TooLargeCode => "品牌启用的提问超过 200 个，国内平台时隙未提交。",
        AutomaticMonitoringSelection.AlreadyCollectedCode => "本时隙的提问与国内平台已在当前周期内排入采集，未重复提交，也未预留积分。",
        PlatformUnavailableCode => "到期的国内平台当前都不可用，本时隙未提交，也未预留积分。",
        _ => "没有可在国内平台采集的提问，本时隙未提交。",
    };

    private static string WebSkipMessage(string code) => code switch
    {
        MainPausedCode => "品牌监控已暂停，网页端时隙未提交，也未预留积分。",
        AutomaticMonitoringSelection.NotDueCode => "本时隙没有按采集频率到期的网页端目标，未提交，也未预留积分。",
        TooLargeCode => "品牌启用的提问超过 200 个，网页端时隙未提交。",
        AutomaticMonitoringSelection.AlreadyCollectedCode => "本时隙的网页端提问与平台已在当前周期内排入采集，未重复提交，也未预留积分。",
        PlatformUnavailableCode => "到期的网页端平台当前都不可用，本时隙未提交，也未预留积分。",
        _ => "没有可在网页端采集的提问与目标，本时隙未提交。",
    };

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
        MonitoringSlotKind kind = MonitoringSlotKind.App, CycleChannel channel = CycleChannel.App)
    {
        if (!open) return (planSelectionJson, NotOpenCode, 0);
        // The pause switch a web slot follows: the main plan's, or the App plan's when the brand has no main plan.
        var main = await LeadPlanAsync(connection, tx, tenant, site, channel, ct);
        var targets = await TargetsAsync(connection, tx, tenant, site, ct, channel);
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct);
        var plan = PlanSlot(true, main?.Enabled, prompts, targets, AutomaticMonitoringSelection.SlotLocalDate(localSlotKey), kind);
        return (JsonSerializer.Serialize(plan.Selected, Json), plan.SkipCode, AutomaticMonitoringSelection.UnmatchedCustomCount(prompts, plan.Selected));
    }

    /// <summary>
    /// The brand's enabled App targets (known platforms only) with their frequency and anchor; empty before 047. A frequency
    /// that cannot be parsed reads as <see cref="AppChannelDefinition.DefaultFrequency"/> (weekly). With <paramref name="channel"/> web:
    /// the enabled web_collector targets, in the same shape; platform: the enabled domestic_platform targets.
    /// </summary>
    internal static async Task<IReadOnlyList<AutomaticMonitoringSelection.Target>> TargetsAsync(MySqlConnection connection,
        MySqlTransaction? tx, Guid tenant, Guid site, CancellationToken ct, CycleChannel channel = CycleChannel.App)
    {
        // App targets carry a frequency and an anchor, which cannot be stored before 047.
        if (!await AnswerModeSchema.IsMigratedAsync(connection, tx, ct)) return [];
        await using var query = Scoped(connection, tx, """
            SELECT BIN_TO_UUID(id), engine, monitoring_enabled_at, frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d')
            FROM site_targets WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND enabled=TRUE AND provider=@provider ORDER BY id;
            """, tenant, site);
        query.Parameters.AddWithValue("@provider", channel.Provider());
        var result = new List<AutomaticMonitoringSelection.Target>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var engine = reader.GetString(1);
            if (!channel.SupportsEngine(engine)) continue;
            result.Add(new(Guid.Parse(reader.GetString(0)),
                AutomaticMonitoringSelection.StoredTarget(channel.Provider(), engine, AppChannelDefinition.Locale,
                    AppChannelDefinition.Country, null),
                reader.IsDBNull(2) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)),
                MonitoringFrequencyRules.TryParse(reader.IsDBNull(3) ? null : reader.GetString(3), out var frequency)
                    ? frequency : AppChannelDefinition.DefaultFrequency,
                reader.IsDBNull(4) ? null : DateOnly.ParseExact(reader.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }
        return result;
    }

    /// <summary>
    /// Reconciles the domestic platform plan of one brand (12-23-domestic-channel-unify), at the moments the main plan is reconciled (after a
    /// save, lazily on prompt-monitoring GET/POST and before main slots) and when monitoring is started.
    /// <list type="bullet">
    /// <item>Missing plan: created when the brand has an enabled domestic platform and either monitoring is being started
    /// (<paramref name="starting"/>) or the brand already monitors (its main plan exists). Created enabled like the main
    /// plan (enabled without one), in the main plan's zone (brand zone without one), first slot at the next main round time.</item>
    /// <item>Existing plan: the snapshot is refreshed, and the version only moves when something changed. With a main plan
    /// the enabled flag and the zone follow it; without one they are left alone. A brand without enabled domestic platforms keeps
    /// its plan and its flag (its slots simply have nothing due).</item>
    /// </list>
    /// Lock order: site → plan row. Does nothing for a brand whose tenant is not active (frozen included): the tenant is read in a subquery of
    /// the site lock statement, so no tenant row lock is taken. Only runs once the stored configuration is converted (094); for the App plan and
    /// the web plan, which it replaced, nothing is read or written at all. <paramref name="appOpen"/> only decides whether its platforms may use
    /// their App channel.
    /// Returns what the reconcile decided about collecting now (<see cref="InstantPlan"/>); null when the plan does not apply to the brand.
    /// </summary>
    internal static async Task<InstantPlan?> ReconcileAsync(MySqlDatabase database, Guid tenant, Guid site, bool starting, CycleChannel channel, CancellationToken ct,
        bool appOpen = true)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        // The App and web plans are retired: converted (094) their platforms belong to the platform plan, and until then domestic platforms are not
        // scheduled at all (design §11.1).
        if (channel != CycleChannel.Platform || !await PlatformRouteSchema.IsConvertedAsync(connection, null, ct)) return null;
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
        if (brandZone is null) return null;
        // Round times before any plan row lock (site → settings → plans): a save of the setting holds its row first and then the
        // plan rows, so a plan inserted here lands either before the save (and is aligned by it) or after it (with the new time).
        var times = await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct, forShare: true);
        var targets = await TargetsAsync(connection, tx, tenant, site, ct, channel);
        var main = await LeadPlanAsync(connection, tx, tenant, site, channel, ct);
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
            query.Parameters.AddWithValue("@name", channel.ScheduleName());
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
        // A brand already monitors when the lead plan exists (App: the main plan; web: the main plan or the App plan).
        if (appId is null && (targets.Count == 0 || !(starting || main is not null))) return null;
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, tenant, site, ct);
        var selection = Snapshot(prompts, targets);
        var json = JsonSerializer.Serialize(selection, Json);
        var now = DateTimeOffset.UtcNow;
        // What a paused plan answers; replaced by the instant decision of an enabled one.
        InstantPlan? instant = new InstantPlan(0, "MONITORING_PAUSED", "品牌监控已暂停，未立即采集。");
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
            insert.Parameters.AddWithValue("@name", channel.ScheduleName());
            insert.Parameters.AddWithValue("@local", MonitoringRoundTimes.Format(times.Main));
            insert.Parameters.AddWithValue("@zone", planZone);
            insert.Parameters.AddWithValue("@selection", json);
            insert.Parameters.AddWithValue("@enabled", start);
            insert.Parameters.AddWithValue("@next", start ? NextSlot(planZone, now, times.Main).UtcDateTime : DBNull.Value);
            insert.Parameters.AddWithValue("@now", now.UtcDateTime);
            await insert.ExecuteNonQueryAsync(ct);
            if (start) instant = await TryInsertInstantSlotAsync(connection, tx, tenant, site, planId, planZone, json, selection, now, ct, channel, appOpen);
            if (channel == CycleChannel.App) await RetireEveningAsync(connection, tx, tenant, site, now, ct);
            await tx.CommitAsync(ct);
            return instant;
        }
        var wanted = MirroredEnabled(main?.Enabled, enabled);
        // The zone only follows a main plan (anchors use the main plan's zone once it exists); without one it stays.
        var newZone = main?.TimeZone ?? zone;
        var zoneChanged = !string.Equals(zone, newZone, StringComparison.Ordinal);
        if (wanted == enabled && !zoneChanged && old is not null
            && CollectionIdentity.SelectionHash(old) == CollectionIdentity.SelectionHash(selection))
        {
            if (wanted) instant = await TryInsertInstantSlotAsync(connection, tx, tenant, site, appId.Value, zone, json, selection, now, ct, channel, appOpen);
            if (channel == CycleChannel.App) await RetireEveningAsync(connection, tx, tenant, site, now, ct);
            await tx.CommitAsync(ct);
            return instant;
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
        if (wanted) instant = await TryInsertInstantSlotAsync(connection, tx, tenant, site, appId.Value, newZone, json, selection, now, ct, channel, appOpen);
        if (channel == CycleChannel.App) await RetireEveningAsync(connection, tx, tenant, site, now, ct);
        await tx.CommitAsync(ct);
        return instant;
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
    /// inserted while the plan's regular slot is due (the Worker takes it; for the web and platform plans already from 30 minutes before it,
    /// <see cref="CycleChannelProfile.WebDeadlineLead"/>), while any slot of the plan is still pending (the
    /// Worker reconciles again after each App slot), after the plan's latest slot was skipped as APP_CHANNEL_NOT_OPEN (the
    /// Worker's tenant list differs from this process's), after a TENANT_FROZEN skip that no later App slot has followed
    /// (<see cref="FrozenSkipSql"/>: a cycle skipped while the tenant was frozen is not collected again after it is restored),
    /// or when every pair is covered or would be skipped; for the platform plan also while the balance does not cover one check, and
    /// never for the pairs of a round skipped for credits. No run, task or reservation is written here. Returns the decision
    /// (<see cref="InstantPlan"/>); null when nothing can be judged yet (schema not migrated).
    /// </summary>
    private static async Task<InstantPlan?> TryInsertInstantSlotAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenant, Guid site,
        Guid planId, string zoneId, string selectionJson, CollectionScheduleSelection selection, DateTimeOffset now, CancellationToken ct,
        CycleChannel channel, bool appOpen)
    {
        if (selection.PromptIds.Count == 0 || selection.Targets.Count == 0)
            return new(0, SelectionEmptyCode, SkipMessage(SelectionEmptyCode, channel));
        if (!await AppChannelSchema.IsMigratedAsync(connection, tx, ct)) return null;
        // Web tasks need the web_node executor value (090).
        if (channel == CycleChannel.Web && !await AppCollectorPoolStore.HasWebNodeAsync(connection, tx, ct)) return null;
        var zone = CollectionScheduleCalendar.ParseTimeZone(zoneId);
        var key = AppCycleRules.InstantSlotKey(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        await using (var state = new MySqlCommand($"""
            SELECT plan.next_slot_at IS NULL OR plan.next_slot_at <= @due,
                   EXISTS (SELECT 1 FROM schedule_slots slot WHERE slot.schedule_id = plan.id
                           AND (slot.status = 'pending' OR slot.local_slot_key = @key))
                   OR COALESCE((SELECT last.skip_code = @closed FROM schedule_slots last WHERE last.schedule_id = plan.id
                                ORDER BY last.created_at DESC, last.id DESC LIMIT 1), FALSE)
                   OR {FrozenSkipSql}
            FROM collection_schedules plan WHERE plan.id = UUID_TO_BIN(@plan);
            """, connection, tx))
        {
            // The regular slot counts as due from the plan's deadline lead before it (web and platform: 30 minutes, App: none, so
            // @due = now). A task of these plans ends that much before the round, so in the last half hour every pair of the ending cycle reads as uncovered;
            // an instant slot inserted then would start the next cycle early, ahead of the round and outside its credit judgement.
            // The round's regular slot collects those pairs instead (the backfill leaves them to it as well).
            state.Parameters.AddWithValue("@due", (now + channel.DeadlineLead()).UtcDateTime);
            state.Parameters.AddWithValue("@key", key);
            // The Worker answered the last slot with "not open": its Collector:AppTenantIds differs from this process's. No more
            // instant slots until a slot of the plan is expanded again, or each reconcile would add one that is skipped.
            state.Parameters.AddWithValue("@closed", NotOpenCode);
            AddFrozenSkipParameters(state);
            state.Parameters.AddWithValue("@plan", planId.ToString());
            await using var reader = await state.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetBoolean(0) || reader.GetBoolean(1))
                return new(0, CollectionCoverageCodes.ScheduledSlotPending, "定时采集即将开始或正在进行，本次未立即采集；完成后会自动采集仍缺的部分。");
        }
        // Same per-platform deadline bound as the expansion of this instant slot, so a pair whose task was queued under a lower
        // frequency (longer deadline) gets an instant slot after the frequency is raised.
        var times = await MonitoringRoundSettingsStore.ReadAsync(connection, tx, ct);
        var cadences = await AppCollectionStore.CadencesAsync(connection, tx, tenant, site, ct, channel);
        var plan = await AppCollectionStore.PlanPairsAsync(connection, tx, tenant, site, selection,
            AppCycleRules.NominalUtc(key, zone), ct, AppCollectionStore.CoverBoundFunc(times, key, zone, cadences, channel), channel: channel,
            platform: channel == CycleChannel.Platform ? AppCollectionStore.PlatformCycle.For(times, key, zone, cadences, appOpen) : null);
        if (plan.Skip is { } nothing) return new(0, nothing.SkipCode, nothing.SkipMessage);
        var missing = new InstantPlan(plan.Pairs.Length)
        {
            Pairs = channel != CycleChannel.Platform ? null
                : AppCollectionStore.InCollectionOrder(plan.Pairs, plan.CreationOrder, plan.Targets).Select(pair => (pair.PromptId, plan.Targets[pair.TargetIndex].Engine)).ToArray(),
        };
        // An instant slot of the platform plan collects as many pairs as the balance covers (AppCollectionStore.CreateCycleRunAsync). With less than
        // one check it is not inserted: it would be skipped, and the reconcile after it would insert the next one. A later reconcile
        // collects what is missing once the balance is back.
        if (channel == CycleChannel.Platform && AppCollectionStore.AffordableChecks(await AvailableCreditsAsync(connection, tx, tenant, ct)) == 0)
            return missing;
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
        return missing;
    }

    // Plain read: the Worker judges the balance again under the account lock.
    private static async Task<decimal> AvailableCreditsAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        await using var query = new MySqlCommand("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", connection, tx);
        query.Parameters.AddWithValue("@tenant", tenant.ToString());
        return await query.ExecuteScalarAsync(ct) is { } value and not DBNull ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : 0m;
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

    private sealed record MainPlan(bool Enabled, string TimeZone);

    /// <summary>
    /// The plan whose pause switch and zone the channel's plan follows: the main plan for the App plan and the platform plan; for the web plan the main
    /// plan, or the App plan when the brand has no main plan (12-21-web-channel-monitoring, review #7). Null when there is none.
    /// </summary>
    private static async Task<MainPlan?> LeadPlanAsync(MySqlConnection connection, MySqlTransaction? tx, Guid tenant, Guid site,
        CycleChannel channel, CancellationToken ct)
        => await MainPlanAsync(connection, tx, tenant, site, ct)
           ?? (channel == CycleChannel.Web ? await MainPlanAsync(connection, tx, tenant, site, ct, PromptMonitoringIdentity.AppScheduleName) : null);

    // Plain read: every caller either holds the site lock (which serializes schedule updates) or only needs the latest
    // committed flag.
    private static async Task<MainPlan?> MainPlanAsync(MySqlConnection connection, MySqlTransaction? tx, Guid tenant, Guid site,
        CancellationToken ct, string name = PromptMonitoringIdentity.ScheduleName)
    {
        await using var plan = Scoped(connection, tx, """
            SELECT enabled, time_zone FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1;
            """, tenant, site);
        plan.Parameters.AddWithValue("@name", name);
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
