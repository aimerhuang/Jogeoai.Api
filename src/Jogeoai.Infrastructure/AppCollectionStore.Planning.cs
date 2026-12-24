using System.Globalization;
using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AppCollectionStore
{
    /// <summary>
    /// The prompt × platform pairs one App slot would collect, and the rows needed to write them. <see cref="Skip"/> is set
    /// when nothing is left; the other members are then incomplete.
    /// </summary>
    internal sealed record PairPlan(CloroVisibilityTarget[] Targets, MonitoringCheckPair[] Pairs, Dictionary<Guid, string[]> Prompts,
        Guid[] CreationOrder, List<(Guid PromptId, string Reason)> Excluded, string[] Unavailable, Dictionary<string, Guid> Entries,
        string[]? Brand, CycleOutcome? Skip)
    {
        /// <summary>The platform plan only (12-23-domestic-channel-unify): how each platform is collected in this slot.</summary>
        internal PlatformRoutePlan? Routes { get; init; }

        /// <summary>
        /// The platform plan's backfill slots only: the pairs whose current cycle already used a backup channel. Their new task is never
        /// transferred again (route_backup is not written).
        /// </summary>
        internal IReadOnlySet<(Guid PromptId, string Platform)> BackupUsed { get; init; } = new HashSet<(Guid, string)>();

        /// <summary>The channel that collects a platform of this plan: the plan's own channel, or the routed one of the platform plan.</summary>
        internal CycleChannel ChannelOf(string engine, CycleChannel channel)
            => channel == CycleChannel.Platform ? Routes!.Platforms[engine].Channel!.Value : channel;
    }

    /// <summary>
    /// What the platform plan needs besides the parameters every channel has (12-23-domestic-channel-unify, design §3 / §7).
    /// </summary>
    /// <param name="RouteAsOf">The moment whose main / backup settings apply: a regular slot's nominal time; for an instant or backfill
    /// slot the brand's latest round, so an administrator's change takes effect with the next round.</param>
    /// <param name="AppOpen">Whether the App channel is open for the tenant.</param>
    /// <param name="PeriodStart">The start of a platform's current period, for the 国内 API checks collected before the conversion and for the
    /// rounds skipped for credits.</param>
    /// <param name="Instant">Whether the slot is an instant (or backfill) slot.</param>
    /// <param name="Zone">The plan's zone.</param>
    internal sealed record PlatformCycle(DateTimeOffset RouteAsOf, bool AppOpen, Func<string, DateTimeOffset> PeriodStart, bool Instant, TimeZoneInfo Zone)
    {
        internal static PlatformCycle For(MonitoringRoundTimes times, string localSlotKey, TimeZoneInfo zone,
            IReadOnlyDictionary<string, Cadence> cadences, bool appOpen)
        {
            var nominal = AppCycleRules.NominalUtc(localSlotKey, zone);
            var slotLocal = AppCycleRules.SlotLocal(localSlotKey);
            var instant = AppCycleRules.IsInstantSlotKey(localSlotKey);
            return new(instant ? PlatformRouteRules.LatestRoundAt(nominal, times.Main, zone) : nominal, appOpen,
                engine =>
                {
                    var (frequency, anchor) = CadenceOf(cadences, engine);
                    // Local midnight of the last due round, weekly platforms included; before the first one, one period back.
                    return AppCycleRules.LocalToUtc(AppCycleRules.PreviousDueLocal(times, frequency, anchor, slotLocal)?.Date
                        ?? AppCycleRules.PreviousPatternLocal(times, frequency, slotLocal), zone);
                }, instant, zone);
        }
    }

    /// <summary>
    /// Plans the pairs of a frozen App selection; shared by the cycle run (<see cref="CreateCycleRunAsync"/>) and by the
    /// instant-slot decision (<see cref="AppMonitoringPlan"/>), so a pair that one of them drops is dropped by the other too
    /// and an instant slot is never inserted for pairs that its expansion would skip. In order:
    /// <list type="number">
    /// <item>more than 200 prompts → MONITORING_TOO_LARGE; no prompt or no known App platform → MONITORING_SELECTION_EMPTY;
    /// no brand settings → RESOURCE_NOT_FOUND;</item>
    /// <item>prompts no longer enabled, failing <see cref="AppPromptRules"/> on their current text, or carrying an active
    /// operator exclusion produce no pair; nothing left → MONITORING_SELECTION_EMPTY;</item>
    /// <item>platforms without an enabled consumer_app entry produce no pair; nothing left → APP_PLATFORM_UNAVAILABLE;</item>
    /// <item>pairs already covered at <paramref name="coveredAtUtc"/> (<see cref="CoveredPairsAsync"/>, bounded per platform by
    /// <paramref name="coverBound"/>) produce no pair; nothing left → MONITORING_ALREADY_COLLECTED. With
    /// <paramref name="requeueCancelled"/> (backfill slots only) a task whose check is already cancelled (not collected) does not
    /// cover its pair, so the pair is queued again under a new check.</item>
    /// </list>
    /// <paramref name="lockRows"/> false (the round credit estimate made from the main plan's slot,
    /// <see cref="CycleCreditsAsync"/>) reads the brand settings and prompt rows without <c>FOR SHARE</c>.
    /// <paramref name="channel"/> (12-21-web-channel-monitoring): the web channel plans web_collector targets on platforms with an
    /// enabled consumer_web entry, against web tasks only; the App and the web cycle of a platform never cover each other.
    /// The platform plan (12-23-domestic-channel-unify, <paramref name="platform"/> required): domestic_platform targets, each platform on
    /// the channel <see cref="PlatformRouteResolver"/> gives it (neither channel available → no pair), covered by a task of either
    /// channel and by the 国内 API checks of the period the configuration was converted in. An instant slot leaves the pairs of a round
    /// skipped for credits to the next round (<see cref="SkippedRoundPairsAsync"/>); nothing left → CREDIT_INSUFFICIENT.
    /// </summary>
    internal static async Task<PairPlan> PlanPairsAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid siteId,
        CollectionScheduleSelection selection, DateTimeOffset coveredAtUtc, CancellationToken ct,
        Func<string, CoverWindow?>? coverBound = null, bool requeueCancelled = false, bool lockRows = true,
        CycleChannel channel = CycleChannel.App, PlatformCycle? platform = null)
    {
        if (channel == CycleChannel.Platform) ArgumentNullException.ThrowIfNull(platform);
        PairPlan Stop(CycleOutcome outcome) => new([], [], [], [], [], [], [], null, outcome);
        var inputs = await ReadPlanInputsAsync(c, t, tenantId, siteId, selection, ct, lockRows, channel);
        if (inputs.Skip is { } stopped) return Stop(stopped);
        var (targets, prompts, creationOrder, excluded, brand) = (inputs.Targets, inputs.Prompts, inputs.CreationOrder, inputs.Excluded, inputs.Brand);
        var pairs = ExpandEligible(selection, inputs);
        if (pairs.Length == 0)
            return Stop(new(null, AppMonitoringPlan.SelectionEmptyCode, AppMonitoringPlan.SkipMessage(AppMonitoringPlan.SelectionEmptyCode, channel)
                + (excluded.Count == 0 ? "" : $"其中 {excluded.Count} 条提问不进入{channel switch { CycleChannel.App => " App 渠道", CycleChannel.Web => "网页端渠道", _ => "国内平台采集" }}（{ReasonSummary(excluded)}）。")));

        var routes = channel == CycleChannel.Platform ? await PlatformRouteResolver.ResolveAsync(c, t, platform!.RouteAsOf, platform.AppOpen, ct) : null;
        var entries = routes is null ? await EnabledEntriesAsync(c, t, ct, channel) : await RoutedEntriesAsync(c, t, routes, ct);
        var unavailable = pairs.Select(pair => targets[pair.TargetIndex].Engine).Distinct(StringComparer.Ordinal)
            .Where(engine => !entries.ContainsKey(engine)).ToArray();
        pairs = pairs.Where(pair => entries.ContainsKey(targets[pair.TargetIndex].Engine)).ToArray();
        // The unavailable platforms go with the skip: the backfill reports them and still looks at their open tasks.
        if (pairs.Length == 0) return Stop(Skip(AppMonitoringPlan.PlatformUnavailableCode, channel)) with { Unavailable = unavailable };

        var covered = await CoveredPairsAsync(c, t, tenantId, siteId, coveredAtUtc, ct, coverBound, requeueCancelled, channel);
        if (channel == CycleChannel.Platform)
            covered.UnionWith(await ApiCoveredPairsAsync(c, t, tenantId, siteId, platform!.PeriodStart, ct));
        if (covered.Count > 0)
        {
            pairs = pairs.Where(pair => !covered.Contains((pair.PromptId, targets[pair.TargetIndex].Engine))).ToArray();
            if (pairs.Length == 0) return Stop(Skip(AutomaticMonitoringSelection.AlreadyCollectedCode, channel)) with { Unavailable = unavailable };
        }
        // A backfill is an explicit request and is not held back.
        if (channel == CycleChannel.Platform && platform!.Instant && !requeueCancelled
            && await SkippedRoundPairsAsync(c, t, tenantId, siteId, platform, ct) is { Count: > 0 } skippedRound)
        {
            pairs = pairs.Where(pair => !skippedRound.Contains((pair.PromptId, targets[pair.TargetIndex].Engine))).ToArray();
            if (pairs.Length == 0) return Stop(new(null, CreditInsufficientCode, "本轮因积分不足已整轮跳过，这些提问与国内平台将在下一次到期的轮次采集。"));
        }
        var plan = new PairPlan(targets, pairs, prompts, creationOrder, excluded, unavailable, entries, brand, null) { Routes = routes };
        return channel == CycleChannel.Platform && requeueCancelled
            ? plan with { BackupUsed = await BackupUsedPairsAsync(c, t, tenantId, siteId, coveredAtUtc, ct, coverBound) } : plan;
    }

    // The entry of the channel each platform was routed to; a platform without a channel (or whose entry was switched off since the
    // resolver read it) has none and is unavailable.
    private static async Task<Dictionary<string, Guid>> RoutedEntriesAsync(MySqlConnection c, MySqlTransaction t, PlatformRoutePlan routes, CancellationToken ct)
    {
        var app = await EnabledEntriesAsync(c, t, ct, CycleChannel.App);
        var web = await EnabledEntriesAsync(c, t, ct, CycleChannel.Web);
        var entries = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (engine, decision) in routes.Platforms)
            if (decision.Channel is { } channel && (channel == CycleChannel.Web ? web : app).TryGetValue(engine, out var entry)) entries[engine] = entry;
        return entries;
    }

    /// <summary>
    /// The pairs of the platform plan's regular slots that were skipped as CREDIT_INSUFFICIENT in the current period of their platform. A round
    /// the balance does not cover is skipped as a whole (PRD D8): an instant slot after it must not collect the same pairs piece by piece.
    /// Judged by the slot's frozen selection, so what the round did not contain — a prompt added or enabled since, a platform added to
    /// a prompt — is free, and so is a platform enabled again after the slot. The next due round of the platform starts a new period.
    /// </summary>
    internal static async Task<HashSet<(Guid PromptId, string Platform)>> SkippedRoundPairsAsync(MySqlConnection c, MySqlTransaction t,
        Guid tenantId, Guid siteId, PlatformCycle platform, CancellationToken ct)
    {
        var first = TimeZoneInfo.ConvertTime(AppChannelDefinition.Engines.Min(platform.PeriodStart), platform.Zone);
        var slots = await QueryRowsAsync(c, t, """
            SELECT slot.local_slot_key, CAST(slot.created_at AS CHAR), CAST(slot.selection_snapshot AS CHAR)
            FROM collection_schedules plan JOIN schedule_slots slot ON slot.schedule_id = plan.id
            WHERE plan.tenant_id = UUID_TO_BIN(@tenant) AND plan.site_id = UUID_TO_BIN(@site) AND plan.name = @name
              AND slot.local_slot_key >= @first AND CHAR_LENGTH(slot.local_slot_key) = 13
              AND slot.status = 'skipped' AND slot.skip_code = @code;
            """, ct, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@name", CycleChannel.Platform.ScheduleName()),
            ("@first", first.ToString("yyyyMMdd", CultureInfo.InvariantCulture)), ("@code", CreditInsufficientCode));
        var pairs = new HashSet<(Guid, string)>();
        if (slots.Count == 0) return pairs;
        var enabledAt = (await AppMonitoringPlan.TargetsAsync(c, t, tenantId, siteId, ct, CycleChannel.Platform))
            .ToDictionary(target => target.Value.Engine, target => target.EnabledAt, StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            var (at, createdAt) = (AppCycleRules.NominalUtc(slot[0], platform.Zone), AppAdminSql.ParseIso(slot[1]));
            if (JsonSerializer.Deserialize<CollectionScheduleSelection>(slot[2], Web) is not { } selection) continue;
            pairs.UnionWith(MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
                .Select(pair => (pair.PromptId, selection.Targets[pair.TargetIndex].Engine))
                .Where(pair => at >= platform.PeriodStart(pair.Engine)
                    && !(enabledAt.GetValueOrDefault(pair.Engine) is { } enabled && enabled > createdAt)));
        }
        return pairs;
    }

    // Prompt × platform pairs with a task of the current cycle that ran on (or was transferred to) a backup channel.
    private static async Task<HashSet<(Guid PromptId, string Platform)>> BackupUsedPairsAsync(MySqlConnection c, MySqlTransaction t,
        Guid tenantId, Guid siteId, DateTimeOffset atUtc, CancellationToken ct, Func<string, CoverWindow?>? coverBound)
    {
        var (filter, parameters) = CycleTaskFilter(tenantId, siteId, atUtc, coverBound, CycleChannel.Platform);
        return (await QueryRowsAsync(c, t, $"""
                SELECT DISTINCT BIN_TO_UUID(chk.prompt_id), task.platform_code
                FROM collector_tasks task JOIN visibility_checks chk ON chk.id = task.check_id
                WHERE {filter} AND task.route_role = 'backup';
                """, ct, parameters))
            .Select(row => (Guid.Parse(row[0]), row[1])).ToHashSet();
    }

    /// <summary>
    /// The prompt × platform pairs the 国内 API already collected in the period the brand's configuration was converted (094): pending,
    /// running and succeeded checks created since <paramref name="periodStart"/> of their platform. Such a check has no collector task and
    /// no deadline, so <see cref="CoveredPairsAsync"/> cannot see it and the pair would be asked and charged again. Nothing is read
    /// once every platform's current period started after the conversion.
    /// </summary>
    internal static async Task<HashSet<(Guid PromptId, string Platform)>> ApiCoveredPairsAsync(MySqlConnection c, MySqlTransaction? t,
        Guid tenantId, Guid siteId, Func<string, DateTimeOffset> periodStart, CancellationToken ct)
        => (await ApiCoverChecksAsync(c, t, tenantId, siteId, periodStart, ct)).Select(check => (check.PromptId, check.Platform)).ToHashSet();

    /// <summary>The checks behind <see cref="ApiCoveredPairsAsync"/>, for the coverage view.</summary>
    internal static async Task<IReadOnlyList<(Guid PromptId, string Platform, string Status, DateTimeOffset CreatedAt)>> ApiCoverChecksAsync(
        MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, Func<string, DateTimeOffset> periodStart, CancellationToken ct)
    {
        if (await PlatformRouteSchema.ReadConversionAsync(c, t, ct) is not { } conversion) return [];
        var periods = AppChannelDefinition.Engines.Select(engine => (Engine: engine, From: periodStart(engine)))
            .Where(item => conversion.ConvertedAt >= item.From).ToArray();
        if (periods.Length == 0) return [];
        var providers = CollectionChannelRules.ProvidersOf(CollectionChannelSwitch.Api);
        List<object> parameters = [("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@first", periods.Min(item => item.From).UtcDateTime)];
        parameters.AddRange(providers.Select((provider, i) => (object)($"@api{i}", provider)));
        for (var i = 0; i < periods.Length; i++)
        {
            parameters.Add(($"@p{i}", periods[i].Engine));
            parameters.Add(($"@f{i}", periods[i].From.UtcDateTime));
        }
        return (await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(chk.prompt_id), LOWER(chk.engine), chk.status, CAST(chk.created_at AS CHAR)
                FROM visibility_checks chk
                WHERE chk.tenant_id = UUID_TO_BIN(@tenant) AND chk.site_id = UUID_TO_BIN(@site) AND chk.created_at >= @first
                  AND chk.provider IN ({string.Join(", ", providers.Select((_, i) => $"@api{i}"))})
                  AND chk.status IN ('pending', 'running', 'succeeded') AND chk.prompt_id IS NOT NULL
                  AND ({string.Join(" OR ", periods.Select((_, i) => $"(chk.engine = @p{i} AND chk.created_at >= @f{i})"))});
                """, ct, parameters.ToArray()))
            .Select(row => (Guid.Parse(row[0]), row[1], row[2], AppAdminSql.ParseIso(row[3]))).ToArray();
    }

    /// <summary>
    /// The inputs <see cref="PlanPairsAsync"/> reads before expanding pairs: the frozen selection's known App platforms minus the
    /// 057 / 060 exclusion, the brand settings row, the current rows of the frozen prompts (creation order) and the prompts that
    /// do not enter the App channel with their reason. <see cref="Skip"/> is set for the early stops (more than 200 prompts,
    /// nothing left to plan, no brand settings); the other members are then empty.
    /// </summary>
    internal sealed record PlanInputs(CloroVisibilityTarget[] Targets, Dictionary<Guid, string[]> Prompts, Guid[] CreationOrder,
        List<(Guid PromptId, string Reason)> Excluded, string[]? Brand, CycleOutcome? Skip);

    /// <summary>
    /// Reads <see cref="PlanInputs"/> exactly as <see cref="PlanPairsAsync"/> does. With <paramref name="lockRows"/> (the planning
    /// paths) the brand settings row and the prompt rows are read <c>FOR SHARE</c>; the read-only coverage passes false and reads
    /// the same rows from its snapshot without a lock. <paramref name="channel"/>: the web channel keeps web_collector targets only
    /// and applies the automatic prompt rule (<see cref="AppPromptRules"/>) but not the App operator exclusions. The platform plan keeps
    /// domestic_platform targets and applies both: an operator exclusion holds for the platforms, whichever channel collects them.
    /// </summary>
    internal static async Task<PlanInputs> ReadPlanInputsAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId,
        CollectionScheduleSelection selection, CancellationToken ct, bool lockRows = true, CycleChannel channel = CycleChannel.App)
    {
        var (tenant, site) = (tenantId.ToString(), siteId.ToString());
        PlanInputs Stop(CycleOutcome outcome) => new([], [], [], [], null, outcome);
        var share = lockRows ? " FOR SHARE" : "";
        if (selection.PromptIds.Count > MonitoringMatrix.MaxPrompts) return Stop(Skip(AppMonitoringPlan.TooLargeCode, channel));
        // Only the channel's targets of known platforms; anything else in a frozen snapshot is ignored, never sent to an API run.
        var targets = selection.Targets
            .Where(target => target is not null && channel.IsProvider(target.Provider) && channel.SupportsEngine(target.Engine))
            .Select(target => AppChannelDefinition.TryGetPlatform(target.Engine)!.Code).Distinct(StringComparer.Ordinal)
            .Select(engine => AutomaticMonitoringSelection.StoredTarget(channel.Provider(), engine,
                AppChannelDefinition.Locale, AppChannelDefinition.Country, null))
            .ToArray();
        // 057 / 060: platforms of models disabled system-wide produce no pair, and a closed App channel produces none at all (read
        // in the caller's transaction, uncached). The cycle run and the instant-slot decision share this function, so neither
        // queues nor plans an excluded platform; nothing left skips as MONITORING_SELECTION_EMPTY. Tasks already queued for it
        // are not cancelled.
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(c, t, ct);
        if (!exclusion.IsEmpty) targets = targets.Where(target => !exclusion.IsExcluded(target)).ToArray();
        if (selection.PromptIds.Count == 0 || targets.Length == 0) return Stop(Skip(AppMonitoringPlan.SelectionEmptyCode, channel));

        var brand = await QuerySingleAsync(c, t, $"""
            SELECT subject_config_version, target_config_version FROM site_brand_settings
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site){share};
            """, ct, ("@tenant", tenant), ("@site", site));
        if (brand is null) return Stop(new(null, "RESOURCE_NOT_FOUND", channel switch
        {
            CycleChannel.App => "品牌配置不存在，App 时隙未提交。",
            CycleChannel.Web => "品牌配置不存在，网页端时隙未提交。",
            _ => "品牌配置不存在，国内平台时隙未提交。",
        }));

        // Current rows of the frozen prompts, in creation order (the order fair_rank follows). Same snapshot columns as an API check.
        var parameters = new List<object> { ("@tenant", tenant), ("@site", site) };
        parameters.AddRange(selection.PromptIds.Select((id, i) => (object)($"@p{i}", id.ToString())));
        var rows = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(p.id), p.content, BIN_TO_UUID(p.current_version_id),
                   COALESCE(v.branded_status, 'unbranded'), COALESCE(v.branded_source, 'system'),
                   COALESCE((SELECT JSON_ARRAYAGG(pvt.tag_name_snapshot) FROM prompt_version_tags pvt
                             WHERE pvt.prompt_version_id = p.current_version_id), JSON_ARRAY())
            FROM prompts p JOIN sites s ON s.id = p.site_id
            LEFT JOIN prompt_versions v ON v.id = p.current_version_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site)
              AND p.archived_at IS NULL AND p.enabled = TRUE
              AND p.id IN ({string.Join(',', selection.PromptIds.Select((_, i) => $"UUID_TO_BIN(@p{i})"))})
            ORDER BY p.created_at, p.id{share};
            """, ct, parameters.ToArray());
        var prompts = rows.ToDictionary(row => Guid.Parse(row[0]));
        var creationOrder = rows.Select(row => Guid.Parse(row[0])).ToArray();

        // Prompt check (design 5): the operator exclusion wins, then the rule on the prompt's current text. The operator exclusion
        // (prompt_app_exclusions) holds for the App plan and the platform plan; the web plan only applies the rule.
        var operatorExcluded = channel != CycleChannel.Web ? await ActiveExclusionsAsync(c, t, tenantId, siteId, ct) : [];
        var excluded = new List<(Guid PromptId, string Reason)>();
        foreach (var id in selection.PromptIds)
        {
            if (!prompts.TryGetValue(id, out var row)) { excluded.Add((id, PromptUnavailableReason)); continue; }
            var eligibility = AppPromptRules.Eligibility(row[1], operatorExcluded.Contains(id));
            if (!eligibility.Eligible) excluded.Add((id, eligibility.ReasonCode!));
        }
        return new(targets, prompts, creationOrder, excluded, brand, null);
    }

    /// <summary>
    /// The frozen selection's prompt × platform pairs over <see cref="PlanInputs.Targets"/> (custom scopes never widened), without
    /// the prompts in <see cref="PlanInputs.Excluded"/>; order: prompt input order × platform order.
    /// </summary>
    internal static MonitoringCheckPair[] ExpandEligible(CollectionScheduleSelection selection, PlanInputs inputs)
    {
        var rejected = inputs.Excluded.Select(item => item.PromptId).ToHashSet();
        return MonitoringMatrix.Expand(selection.PromptIds, inputs.Targets, selection.PromptTargets)
            .Where(pair => !rejected.Contains(pair.PromptId)).ToArray();
    }

    /// <summary>
    /// Prompt × platform pairs of the brand that the current App cycle already covers at <paramref name="atUtc"/>: a consumer_app
    /// collector task of a check of this site whose deadline is later than that moment, in any status (queued, leased, done,
    /// failed or not collected). A regular cycle ends exactly at the next regular slot, so in steady state a regular slot finds
    /// nothing covered; only pairs queued by an instant slot (or a regular slot of the same cycle) are.
    /// With <paramref name="coverBound"/> (<see cref="CoverBoundFunc"/>: the deadline this slot would give each platform under
    /// its target's current frequency, null for weekly), a task counts only when its deadline is not later than that bound:
    /// after a frequency is raised (weekly → daily) the long deadline of a task queued under the old frequency no longer holds
    /// the pair back, and the new frequency applies at once (11-30-monitoring-unified-frequency, Q3; the pair may be collected
    /// once more during the change). Weekly platforms have no bound, so their coverage is exactly the rule before.
    /// A bounded platform's task also has to be created at or after <see cref="CoverWindow.CreatedFrom"/>
    /// (<see cref="AppCycleRules.CoverCreatedFromUtc"/>): a task left by an earlier cycle under the old frequency does not count
    /// even when its deadline happens to equal the bound (12-02: a weekly task queued 11-26 ending 12-03 12:01, the bound of a
    /// daily slot on 12-02, skipped that whole day as MONITORING_ALREADY_COLLECTED).
    /// Only a backfill slot passes <paramref name="requeueCancelled"/> = true: a task whose check is cancelled (written off as not
    /// collected, its credit item released) then no longer covers the pair. Every other caller leaves it false and gets exactly
    /// the query above, status-blind.
    /// For the platform plan a task of either channel covers its pair (<see cref="PlatformTaskSql"/>).
    /// </summary>
    internal static async Task<HashSet<(Guid PromptId, string Platform)>> CoveredPairsAsync(MySqlConnection c, MySqlTransaction? t,
        Guid tenantId, Guid siteId, DateTimeOffset atUtc, CancellationToken ct, Func<string, CoverWindow?>? coverBound = null,
        bool requeueCancelled = false, CycleChannel channel = CycleChannel.App)
    {
        var (filter, parameters) = CycleTaskFilter(tenantId, siteId, atUtc, coverBound, channel);
        var open = requeueCancelled ? " AND chk.status <> 'cancelled'" : "";
        return (await QueryRowsAsync(c, t, $"""
                SELECT DISTINCT BIN_TO_UUID(chk.prompt_id), task.platform_code
                FROM collector_tasks task JOIN visibility_checks chk ON chk.id = task.check_id
                WHERE {filter}{open};
                """, ct, parameters))
            .Select(row => (Guid.Parse(row[0]), row[1])).ToHashSet();
    }

    /// <summary>One task of the current App cycle (<see cref="CycleTasksAsync"/>) with its check's state.</summary>
    internal sealed record CycleTask(Guid PromptId, string Platform, string CheckStatus, string? ErrorCode, int FailureCount,
        DateTimeOffset CreatedAt, DateTimeOffset DeadlineAt);

    /// <summary>
    /// The tasks <see cref="CoveredPairsAsync"/> counts as covering at <paramref name="atUtc"/> (same filter, same bound), one row per
    /// task with its check status and error code, the task's failure count, creation time and deadline. Plain read, no lock.
    /// </summary>
    internal static async Task<IReadOnlyList<CycleTask>> CycleTasksAsync(MySqlConnection c, MySqlTransaction? t,
        Guid tenantId, Guid siteId, DateTimeOffset atUtc, CancellationToken ct, Func<string, CoverWindow?>? coverBound = null,
        CycleChannel channel = CycleChannel.App)
    {
        var (filter, parameters) = CycleTaskFilter(tenantId, siteId, atUtc, coverBound, channel);
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(chk.prompt_id), task.platform_code, chk.status, chk.error_code, task.failure_count, task.created_at, task.deadline_at
            FROM collector_tasks task JOIN visibility_checks chk ON chk.id = task.check_id
            WHERE {filter};
            """, c, t);
        foreach (System.Runtime.CompilerServices.ITuple parameter in parameters)
            command.Parameters.AddWithValue((string)parameter[0]!, parameter[1] ?? DBNull.Value);
        var tasks = new List<CycleTask>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            tasks.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc))));
        return tasks;
    }

    /// <summary>
    /// The prompt × platform pairs <see cref="PlanPairsAsync"/> starts from for the platform plan: the frozen selection's eligible pairs
    /// (<see cref="ReadPlanInputsAsync"/>, <see cref="ExpandEligible"/>), before any look at the channels of a platform and at what is
    /// covered. Empty when planning would stop there. Used by the backfill to judge the covered pairs and the pairs of an unavailable
    /// platform: a task already queued is judged whatever its platform's channels are now.
    /// </summary>
    internal static async Task<HashSet<(Guid PromptId, string Platform)>> EligiblePairsAsync(MySqlConnection c, MySqlTransaction t,
        Guid tenantId, Guid siteId, CollectionScheduleSelection selection, CancellationToken ct)
    {
        var inputs = await ReadPlanInputsAsync(c, t, tenantId, siteId, selection, ct, channel: CycleChannel.Platform);
        return inputs.Skip is not null ? []
            : ExpandEligible(selection, inputs).Select(pair => (pair.PromptId, inputs.Targets[pair.TargetIndex].Engine)).ToHashSet();
    }

    /// <summary>One task of the current cycle with what the backfill needs to judge it (<see cref="CycleTaskStatesAsync"/>).</summary>
    /// <param name="TaskId">The collector task.</param>
    /// <param name="PromptId">The prompt of its check.</param>
    /// <param name="Platform">The platform.</param>
    /// <param name="CheckStatus">The check status (pending, running, succeeded, failed or cancelled).</param>
    /// <param name="LeaseValid">The task is leased or collecting and its lease has not run out (a device is working on it).</param>
    /// <param name="Leasable">The task may be requeued in place (<see cref="LeasableSql"/>).</param>
    internal sealed record CycleTaskState(Guid TaskId, Guid PromptId, string Platform, string CheckStatus, bool LeaseValid, bool Leasable);

    // A web node task never possibly sent (12-21-web-channel-monitoring): queued or waiting for a retry, and every device attempt of it ended in a
    // not-sent failure. Only the attempts since it was transferred to the web channel count: the App attempts before that may well have
    // sent the question; asking once more on the backup channel is what the transfer is for. Any other open web task may have reached the
    // platform: a lease that ran out without a report, or an attempt reported sent / unknown.
    private static readonly string WebNeverSentSql = $"""
        (task.status IN ('pending', 'retryable_failed')
         AND NOT EXISTS (SELECT 1 FROM collector_app_device_attempts sent WHERE sent.task_id = task.id
                         AND NOT (sent.failed_at IS NOT NULL AND sent.sent_at IS NULL AND COALESCE(sent.send_state, '') = 'not_sent')
                         AND {PlatformTaskTransfer.SinceTransferSql("sent")}))
        """;

    private static readonly string AppLeasableSql = AppDispatchSql.LeasableStatus.Replace("status", "task.status", StringComparison.Ordinal)
        .Replace("lease_until", "task.lease_until", StringComparison.Ordinal);

    /// <summary>
    /// Whether an open task of the platform plan may be requeued in place by a backfill, a boolean SQL expression over the task aliased
    /// <c>task</c>, by the channel the task is on now: an App task in <see cref="AppDispatchSql.LeasableStatus"/> (queued, waiting for a
    /// retry, or behind an expired lease), a web node task never possibly sent.
    /// </summary>
    internal static readonly string LeasableSql = $"IF(task.channel = '{WebChannelDefinition.CollectorChannel}', {WebNeverSentSql}, {AppLeasableSql})";

    /// <summary>
    /// The tasks of the platform plan's coverage, a boolean SQL expression over <c>task</c> and its check <c>chk</c>: every App task, and
    /// the web node tasks of monitoring (web_collector). The administrator's web_node test runs (domestic_collector) and the old
    /// desktop web tasks never count.
    /// </summary>
    internal const string PlatformTaskSql = $"""
        (task.channel = '{AppChannelDefinition.CollectorChannel}'
         OR (task.channel = '{WebChannelDefinition.CollectorChannel}' AND task.required_web_executor = '{WebChannelDefinition.Executor}'
             AND chk.provider = '{WebChannelDefinition.Provider}'))
        """;

    /// <summary>
    /// The tasks <see cref="CoveredPairsAsync"/> counts as covering for the platform plan at <paramref name="atUtc"/> (same filter, same bound),
    /// with the task identity, the check status and the lease state against the database clock. Plain read, no lock: the backfill locks the
    /// tasks it touches afterwards with <c>FOR UPDATE SKIP LOCKED</c> and re-checks their state there.
    /// </summary>
    internal static async Task<IReadOnlyList<CycleTaskState>> CycleTaskStatesAsync(MySqlConnection c, MySqlTransaction? t,
        Guid tenantId, Guid siteId, DateTimeOffset atUtc, CancellationToken ct, Func<string, CoverWindow?>? coverBound = null)
    {
        var (filter, parameters) = CycleTaskFilter(tenantId, siteId, atUtc, coverBound, CycleChannel.Platform);
        return (await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(task.id), BIN_TO_UUID(chk.prompt_id), task.platform_code, chk.status,
                       task.status IN ('leased', 'collecting') AND task.lease_until > UTC_TIMESTAMP(6), {LeasableSql}
                FROM collector_tasks task JOIN visibility_checks chk ON chk.id = task.check_id
                WHERE {filter};
                """, ct, parameters))
            .Select(row => new CycleTaskState(Guid.Parse(row[0]), Guid.Parse(row[1]), row[2], row[3], Flag(row[4]), Flag(row[5]))).ToArray();
    }

    // The filter over a task and its check (aliases task / chk) shared by every query of the current cycle: the parameters @tenant,
    // @site, @at, @from and, for each platform with a window, @p{i} and the parts it has: @d{i} / @c{i} / @f{i} / @r{i}. App and web
    // plans take the tasks of their own channel (@channel); the web channel (12-21-web-channel-monitoring) also requires the web_node
    // executor and a web_collector check (@executor / @provider): the administrator's web_node test runs (domestic_collector) never
    // count. The platform plan takes both channels (PlatformTaskSql).
    private static (string Filter, object[] Parameters) CycleTaskFilter(Guid tenantId, Guid siteId, DateTimeOffset atUtc,
        Func<string, CoverWindow?>? coverBound, CycleChannel channel = CycleChannel.App)
    {
        List<object> parameters = [("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@at", atUtc.UtcDateTime)];
        var bounds = coverBound is null ? []
            : AppChannelDefinition.Engines.Select(engine => (Engine: engine, Window: coverBound(engine))).Where(item => item.Window is not null).ToArray();
        // The earliest deadline any platform below takes, for the index on (tenant, deadline).
        parameters.Add(("@from", bounds.Select(item => item.Window!.Round ?? atUtc).Append(atUtc).Min().UtcDateTime));
        var filter = "task.tenant_id = UUID_TO_BIN(@tenant) AND task.deadline_at > @from "
            + "AND chk.tenant_id = UUID_TO_BIN(@tenant) AND chk.site_id = UUID_TO_BIN(@site) AND chk.prompt_id IS NOT NULL ";
        if (channel == CycleChannel.Platform) filter += $"AND {PlatformTaskSql} ";
        else
        {
            filter += "AND task.channel = @channel ";
            parameters.Add(("@channel", channel.TaskChannel()));
        }
        if (channel == CycleChannel.Web)
        {
            filter += "AND task.required_web_executor = @executor AND chk.provider = @provider ";
            parameters.Add(("@executor", WebChannelDefinition.Executor));
            parameters.Add(("@provider", WebChannelDefinition.Provider));
        }
        if (bounds.Length > 0)
        {
            // A bounded platform's task counts only up to its bound and only from this cycle; every other platform is unbounded.
            // A web or platform window also counts any task of the platform created in the current period (CoverWindow.PeriodFrom).
            filter += $"AND ((task.deadline_at > @at AND task.platform_code NOT IN ({string.Join(", ", bounds.Select((_, i) => $"@p{i}"))})) OR "
                + string.Join(" OR ", bounds.Select((item, i) => $"(task.platform_code = @p{i} AND {Alive(item.Window!, i)}{Bound(item.Window!, i)})")) + ") ";
            for (var i = 0; i < bounds.Length; i++)
            {
                var window = bounds[i].Window!;
                parameters.Add(($"@p{i}", bounds[i].Engine));
                if (window.DeadlineBound is { } bound) parameters.Add(($"@d{i}", bound.UtcDateTime));
                if (window.CreatedFrom is { } created) parameters.Add(($"@c{i}", created.UtcDateTime));
                if (window.PeriodFrom is { } from) parameters.Add(($"@f{i}", from.UtcDateTime));
                if (window.Round is { } round) parameters.Add(($"@r{i}", round.UtcDateTime));
            }
        }
        return (filter, parameters.ToArray());

        // Whether the task still holds its pair (CoverWindow.Round), and the bounds of the current frequency; a weekly platform has none.
        static string Alive(CoverWindow window, int i) => window.Round is null ? "task.deadline_at > @at"
            : $"(task.deadline_at > @at OR (task.deadline_at > @r{i} AND chk.status IN ('pending', 'running', 'succeeded')))";
        static string Bound(CoverWindow window, int i) => window.DeadlineBound is null ? ""
            : window.PeriodFrom is null ? $" AND task.deadline_at <= @d{i} AND task.created_at >= @c{i}"
            : $" AND ((task.deadline_at <= @d{i} AND task.created_at >= @c{i}) OR task.created_at >= @f{i})";
    }

    /// <summary>The frequency and anchor of one platform's App target.</summary>
    internal sealed record Cadence(MonitoringFrequency Frequency, DateOnly? Anchor);

    /// <summary>
    /// The frequency and anchor of each enabled target of the channel (App by default) of the brand, by platform
    /// (<see cref="AppMonitoringPlan.TargetsAsync"/>).
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, Cadence>> CadencesAsync(MySqlConnection c, MySqlTransaction? t,
        Guid tenantId, Guid siteId, CancellationToken ct, CycleChannel channel = CycleChannel.App)
    {
        var cadences = new Dictionary<string, Cadence>(StringComparer.Ordinal);
        foreach (var target in await AppMonitoringPlan.TargetsAsync(c, t, tenantId, siteId, ct, channel))
            cadences.TryAdd(target.Value.Engine, new(target.Frequency, target.Anchor));
        return cadences;
    }

    /// <summary>
    /// The deadline each platform's tasks get in the slot <paramref name="localSlotKey"/> (<see cref="AppCycleRules.SlotDeadlineUtc"/>):
    /// by the platform target's frequency and anchor; a platform without an enabled target reads as weekly without an anchor
    /// (slot + 7 days, the deadline every App task had before 11-30-monitoring-unified-frequency).
    /// With <paramref name="backfill"/> (a backfill slot, task 12-07-collection-completeness-coverage) the deadline is the end of the
    /// current cycle: the platform's next due App slot strictly after the slot's moment (<see cref="AppCycleRules.NextDueUtc"/>),
    /// never the instant rule that also absorbs a due slot later the same day. The backfill's tasks therefore never cover that
    /// regular slot (daily before the main round: today's main slot), which still collects its pairs.
    /// Every other slot keeps <see cref="AppCycleRules.SlotDeadlineUtc"/>. <paramref name="times"/> are the current round times
    /// (<see cref="MonitoringRoundSettingsStore.ReadAsync"/>, read in the caller's transaction).
    /// The tasks of the web plan and of the platform plan end <see cref="CycleChannelProfile.WebDeadlineLead"/> (30 minutes) earlier than
    /// that, every slot kind (12-21-web-channel-monitoring, review #4a; 12-23-domestic-channel-unify, PRD 4.2): what was not collected gives its credits back before the next round judges the balance.
    /// </summary>
    internal static Func<string, DateTimeOffset> DeadlineFunc(MonitoringRoundTimes times, string localSlotKey, TimeZoneInfo zone,
        IReadOnlyDictionary<string, Cadence> cadences, bool backfill = false, CycleChannel channel = CycleChannel.App)
        => engine =>
        {
            var (frequency, anchor) = CadenceOf(cadences, engine);
            return (backfill
                ? AppCycleRules.NextDueUtc(times, frequency, anchor, AppCycleRules.SlotLocal(localSlotKey), zone)
                : AppCycleRules.SlotDeadlineUtc(times, localSlotKey, frequency, anchor, zone)) - channel.DeadlineLead();
        };

    // A platform without an enabled target reads as weekly without an anchor.
    private static Cadence CadenceOf(IReadOnlyDictionary<string, Cadence> cadences, string engine)
        => cadences.TryGetValue(engine, out var cadence) ? cadence : new(AppChannelDefinition.DefaultFrequency, null);

    /// <summary>
    /// The coverage bound of each platform in the slot <paramref name="localSlotKey"/> (<see cref="CoveredPairsAsync"/>): the
    /// platform's deadline in this slot (<see cref="DeadlineFunc"/>) when its target is not weekly; null (unbounded, the rule
    /// before 11-30-monitoring-unified-frequency) for a weekly target or a platform without an enabled target.
    /// <para>The web channel (12-21-web-channel-monitoring, review #13): the bound is the web deadline (30 minutes earlier), and a web
    /// task created in the current period of the platform (<see cref="CoverWindow.PeriodFrom"/>: from the local date of its last due
    /// round at or before the slot) covers its pair as well, so raising the frequency never queues a pair again on the same day. The
    /// platform plan has the same window for both channels, so tasks of the former App plan (which end at the round itself) cover too.</para>
    /// <para>The platform plan, weekly platforms included, also gives the last due round (<see cref="CoverWindow.Round"/>): what was collected in the
    /// current period is not asked again after the frequency was lowered or the platform turned off and on.</para>
    /// </summary>
    internal static Func<string, CoverWindow?> CoverBoundFunc(MonitoringRoundTimes times, string localSlotKey, TimeZoneInfo zone,
        IReadOnlyDictionary<string, Cadence> cadences, CycleChannel channel = CycleChannel.App)
        => engine =>
        {
            if (!cadences.TryGetValue(engine, out var cadence)) return null;
            var slotLocal = AppCycleRules.SlotLocal(localSlotKey);
            var due = AppCycleRules.PreviousDueLocal(times, cadence.Frequency, cadence.Anchor, slotLocal);
            DateTimeOffset? round = channel == CycleChannel.Platform && due is { } local ? AppCycleRules.LocalToUtc(local, zone) : null;
            if (cadence.Frequency == MonitoringFrequency.Weekly) return round is null ? null : new(null, null, Round: round);
            var window = CoverWindow.For(times, cadence.Frequency,
                AppCycleRules.SlotDeadlineUtc(times, localSlotKey, cadence.Frequency, cadence.Anchor, zone) - channel.DeadlineLead(), zone);
            if (channel == CycleChannel.App) return window;
            return window with { PeriodFrom = AppCycleRules.LocalToUtc((due ?? slotLocal).Date, zone), Round = round };
        };
}

/// <summary>
/// The coverage window of one bounded platform (<see cref="AppCollectionStore.CoveredPairsAsync"/>): a task counts when its
/// deadline is not later than <paramref name="DeadlineBound"/> and it was created at or after <paramref name="CreatedFrom"/> (both null for a
/// weekly platform, which has no such bounds).
/// </summary>
/// <param name="DeadlineBound">The deadline the slot gives the platform under its current frequency.</param>
/// <param name="CreatedFrom">The earliest creation time of a task of the current cycle (<see cref="AppCycleRules.CoverCreatedFromUtc"/>).</param>
/// <param name="PeriodFrom">Web plan and platform plan: a task created at or after this moment (the start of the local date of the platform's
/// current period) covers its pair whatever its deadline; null for the App plan.</param>
/// <param name="Round">The platform's last due round at or before the slot. A task that reached past it took that round over, so once collected
/// (or while still open) it covers its pair until the next due round, also when its own deadline has passed: the task may have been made under a higher
/// frequency or before the platform was turned off and on again (PRD 4.1: one answer and one charge per period). A pair that was not collected
/// is only held back until its task's deadline. Null: the deadline alone decides.</param>
internal sealed record CoverWindow(DateTimeOffset? DeadlineBound, DateTimeOffset? CreatedFrom, DateTimeOffset? PeriodFrom = null, DateTimeOffset? Round = null)
{
    /// <summary>The window of a platform with <paramref name="frequency"/> whose slot deadline is <paramref name="deadlineBound"/>.</summary>
    internal static CoverWindow For(MonitoringRoundTimes times, MonitoringFrequency frequency, DateTimeOffset deadlineBound, TimeZoneInfo zone)
        => new(deadlineBound, AppCycleRules.CoverCreatedFromUtc(times, frequency, deadlineBound, zone));
}
