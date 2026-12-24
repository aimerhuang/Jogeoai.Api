using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 采集渠道的周期 Run（design 4.2 / 4.3）：按 App 计划的时隙（每日监控时刻，见 MonitoringRoundTimes）展开「提问 × 按频率到期的 App 目标」，
/// 每个检测配一条 consumer_app 采集任务；
/// 截止时把未成功的检测置为未采集；提问的人工排除；App Run 的读取。
/// 这里不领取任务、不接收结果（见 <see cref="AppCollectorPoolStore"/>）；创建周期 Run 时不写任何积分记录，
/// 检测记为未采集时释放它在领取时预留的积分。不创建 provider_tasks，所以 API Worker 不会处理这些检测。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">
/// App 渠道的开放范围与候选等待开关（AppChannel:CandidateWait:Enabled）：开启时截止处理先为仍没有阻塞原因的任务补齐原因
/// （等待模式下不再有空领取替它们写下原因）。不提供时与之前相同。
/// </param>
public sealed partial class AppCollectionStore(MySqlDatabase database, Microsoft.Extensions.Options.IOptions<AppChannelOptions>? appChannel = null)
    : IAppCollectionStore
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Audit reason of a frozen prompt that is no longer enabled (or was archived) when its cycle run is created.</summary>
    internal const string PromptUnavailableReason = "PROMPT_UNAVAILABLE";

    /// <summary>
    /// The due App slot being processed: its plan, its local slot key and the selection frozen at materialization.
    /// <see cref="RequeueCancelled"/> is the backfill marker of the slot snapshot (<c>$.backfill.requeueCancelled</c>, written by
    /// <see cref="AppMonitoringPlan.InsertBackfillSlotAsync"/>); false for every other slot. <see cref="RequireFullCredits"/>
    /// (<c>$.backfill.requireFullCredits</c>) marks an administrator's backfill: collected as a whole or not at all.
    /// <see cref="SiblingCredits"/> is the estimated credits of the main plan's slot of the same main round that has not run yet
    /// (12-14-monitoring-round-1201): the regular morning slot only runs when the balance covers both channels. 0 otherwise.
    /// <see cref="Channel"/> is the slot's channel (12-21-web-channel-monitoring): the App plan's slots are <see cref="CycleChannel.App"/>,
    /// the web plan's <see cref="CycleChannel.Web"/> (always judged alone).
    /// A slot of the platform plan is <see cref="CycleChannel.Platform"/> (12-23-domestic-channel-unify), judged with the main plan's slot of the
    /// round like an App slot; <see cref="AppOpen"/> is only read for it: whether the App channel is open for the tenant, one condition of routing a platform to its App channel.
    /// </summary>
    internal sealed record CycleSlot(Guid TenantId, Guid SiteId, Guid ScheduleId, string LocalSlotKey, string TimeZone,
        CollectionScheduleSelection Selection, bool RequeueCancelled = false, decimal SiblingCredits = 0,
        CycleChannel Channel = CycleChannel.App, bool AppOpen = true, bool RequireFullCredits = false);

    /// <summary>How the slot ends: completed with <see cref="RunId"/>, or skipped with a code and a message.</summary>
    internal sealed record CycleOutcome(Guid? RunId, string? SkipCode, string? SkipMessage, SlotRemovalCounts Removed = default);

    /// <summary>The tenant-scoped idempotency key of a slot's cycle run; same form as every other schedule run.</summary>
    internal static string CycleRunKey(Guid scheduleId, string localSlotKey) => $"schedule:{scheduleId:N}:{localSlotKey}";

    /// <summary>
    /// Creates the cycle run of one due App slot (App plan or App evening plan) inside the caller's slot transaction (the
    /// slot row is locked, so one slot is never expanded twice concurrently). In order:
    /// <list type="number">
    /// <item>A run with the slot's idempotency key already exists → it is returned (linked), whatever happened since.</item>
    /// <item>Tenant not open → APP_CHANNEL_NOT_OPEN; plan or brand not active → SCHEDULE_DISABLED.</item>
    /// <item>Frozen prompts × frozen due App targets are expanded with the frozen custom scopes (never widened). Prompts
    /// that fail <see cref="AppPromptRules"/> on their current text, carry an active operator exclusion, or are no longer
    /// enabled produce no check. Nothing left → MONITORING_SELECTION_EMPTY.</item>
    /// <item>Platforms without an enabled consumer_app entry produce no check. Nothing left → APP_PLATFORM_UNAVAILABLE.</item>
    /// <item>One run, one run target per collected platform, one pending check and one pending consumer_app task per pair.
    /// Each task's deadline is its platform's next due App slot under the platform target's current frequency and anchor
    /// (<see cref="AppCycleRules.SlotDeadlineUtc"/>; weekly: slot + 7 days, unchanged); the run audit keeps the latest one.
    /// Each check's answer mode is its platform target's current mode (fast, or deep when the target has deep thinking
    /// switched on) and each task's required mode follows <see cref="AppAnswerModeControl.RequiredMode"/>; both are read
    /// live here, like the frequency, and never rewritten on tasks that already exist.</item>
    /// <item>Regular slots (main and evening round, 12-14-monitoring-round-1201) reserve the whole cycle when the slot runs: the
    /// tenant's account is locked, a balance below the cycle's price plus <see cref="CycleSlot.SiblingCredits"/> skips the slot
    /// as CREDIT_INSUFFICIENT (nothing written), otherwise one reservation, one held credit item per check and one reserve
    /// ledger entry are written with the run (<see cref="AppCreditReservations.ReserveRunAsync"/>), so a lease finds the item
    /// held and reserves nothing. Instant and backfill slots reserve nothing here: their checks still reserve on first lease.</item>
    /// </list>
    /// No provider task is written. The excluded prompts and their reasons are stored in the run's <c>selection_snapshot</c>
    /// under <c>$.app</c>.
    /// <para>A web slot (<see cref="CycleSlot.Channel"/> = web, 12-21-web-channel-monitoring) takes the same steps with the web
    /// channel's rows: web_collector checks, consumer_web + web_node tasks on the consumer_web entry, no required answer mode (fast only)
    /// and deadlines 30 minutes before the next round. <paramref name="open"/> is always true for it (the web channel is open to every
    /// tenant). Every web slot — regular, instant and backfill — reserves its whole run here (checks × 10).
    /// The run audit carries <c>$.app.channel = "web"</c>.</para>
    /// <para>A slot of the platform plan (<see cref="CycleChannel.Platform"/>, 12-23-domestic-channel-unify): one domestic_platform run target
    /// per platform; its checks and tasks take the values of the channel the platform was routed to in this slot, and each task records
    /// the settings it was created under (route_*, switch_at). Always fast answers at 10 credits, deadlines 30 minutes before the next
    /// round, the whole run reserved here like a web slot. <paramref name="open"/> is true for it: a tenant the App channel is not
    /// open for (<see cref="CycleSlot.AppOpen"/>) is collected on the web channel. An instant slot the balance does not cover collects as many
    /// pairs as it does, by prompt creation order and platform catalog order (completed with <see cref="CreditPartialCode"/>; none →
    /// CREDIT_INSUFFICIENT), and so does a brand's own backfill slot; a regular slot and an administrator's backfill slot are all or nothing. The run audit carries <c>$.app.channel = "platform"</c>.</para>
    /// </summary>
    internal static async Task<CycleOutcome> CreateCycleRunAsync(MySqlConnection c, MySqlTransaction t, CycleSlot slot,
        bool open, bool active, CancellationToken ct)
    {
        var (tenant, site) = (slot.TenantId.ToString(), slot.SiteId.ToString());
        var key = CycleRunKey(slot.ScheduleId, slot.LocalSlotKey);
        var existing = await QuerySingleAsync(c, t,
            "SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;",
            ct, ("@tenant", tenant), ("@key", key));
        if (existing is not null) return new(Guid.Parse(existing[0]), null, null);
        var channel = slot.Channel;
        if (!open) return Skip(AppMonitoringPlan.NotOpenCode, channel);
        if (!active) return Skip(AppMonitoringPlan.MainPausedCode, channel);
        await AppChannelSchema.RequireAsync(c, t, ct);
        // Before 090 no web_node task can be written (its executor CHECK): nothing can be collected on the web channel.
        if (channel == CycleChannel.Web && !await AppCollectorPoolStore.HasWebNodeAsync(c, t, ct)) return Skip(AppMonitoringPlan.PlatformUnavailableCode, channel);

        var cycle = await PlanCycleAsync(c, t, slot, true, ct);
        if (cycle.Skip is { } skipped) return skipped;
        var (selection, instant, deadlineOf, plan, pairs) = (slot.Selection, cycle.Instant, cycle.DeadlineOf, cycle.Plan!, cycle.Pairs);
        DateTimeOffset DeadlineOf(string engine) => deadlineOf(engine);
        var (targets, creationOrder, excluded, unavailable, brand) =
            (plan.Targets, plan.CreationOrder, plan.Excluded, plan.Unavailable, plan.Brand!);
        // The mode of each platform's target and the platform switches as they are now (design 2.4): with every switch off
        // and no deep target this is "fast, no required mode", exactly what was written before migration 075.
        var modes = await ModesAsync(c, t, slot, ct);
        // Regular slot: the whole cycle is reserved now. The balance is checked under the account lock before anything is written.
        var upfront = ReservesUpfront(slot);
        var price = CyclePrice(pairs, targets, modes);
        var removed = new SlotRemovalCounts(selection.Targets.Count - pairs.Select(p => p.TargetKey).Distinct().Count(),
            selection.PromptIds.Count - pairs.Select(p => p.PromptId).Distinct().Count(), MonitoringMatrix.CountChecks(selection) - pairs.Length);
        var unaffordable = 0;
        if (upfront && await AppCreditReservations.LockAvailableAsync(c, t, slot.TenantId, ct) is var available
            && available < price + slot.SiblingCredits)
        {
            // Every platform check costs the same, so the count the balance covers does not depend on which pairs are taken.
            var affordable = channel == CycleChannel.Platform && instant && !slot.RequireFullCredits ? AffordableChecks(available) : 0;
            if (affordable == 0)
                return new(null, CreditInsufficientCode, channel switch
                {
                    CycleChannel.App => CreditInsufficientMessage(price, slot.SiblingCredits, available),
                    CycleChannel.Web => WebCreditInsufficientMessage(price, available),
                    _ => PlatformCreditInsufficientMessage(price, slot.SiblingCredits, available),
                });
            unaffordable = pairs.Length - affordable;
            pairs = InCollectionOrder(pairs, creationOrder, targets).Take(affordable).ToArray();
            price = CyclePrice(pairs, targets, modes);
        }
        var now = DateTime.UtcNow;
        var deadline = pairs.Select(pair => DeadlineOf(targets[pair.TargetIndex].Engine)).Max();
        var configVersion = int.Parse(brand[0], CultureInfo.InvariantCulture);
        var ranks = AppCycleRules.FairRanks(creationOrder, pairs.Select(pair => (pair.PromptId, targets[pair.TargetIndex].Engine)).ToArray());
        var audit = JsonSerializer.Serialize(new
        {
            selection.PromptIds,
            selection.Targets,
            selection.SampleCount,
            SubjectConfigVersion = configVersion,
            selection.PromptTargets,
            App = new
            {
                SlotKey = slot.LocalSlotKey,
                DeadlineAt = deadline,
                Instant = instant,
                PromptRuleVersion = AppPromptRules.RuleVersion,
                Checks = pairs.Length,
                ExcludedPromptCount = excluded.Count,
                ExcludedByReason = excluded.GroupBy(item => item.Reason, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count()),
                ExcludedPrompts = excluded.Select(item => new { item.PromptId, ReasonCode = item.Reason }).ToArray(),
                UnavailablePlatforms = unavailable,
            },
        }, Web);
        // Backfill runs carry $.app.backfill = true, web runs $.app.channel = "web" and platform runs "platform"; every other run's audit
        // stays byte-identical.
        if (slot.RequeueCancelled || channel != CycleChannel.App)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(audit)!;
            if (slot.RequeueCancelled) node["app"]!["backfill"] = true;
            if (channel != CycleChannel.App) node["app"]!["channel"] = channel == CycleChannel.Web ? "web" : "platform";
            audit = node.ToJsonString(Web);
        }
        var run = new AppRunWrite(tenant, site, key, $"schedule:{slot.ScheduleId:N}", now, audit);
        var runId = await InsertAppRunAsync(c, t, run, selection, plan with { Pairs = pairs }, ranks, DeadlineOf, modes, ct, channel);
        if (upfront) await AppCreditReservations.ReserveRunAsync(c, t, slot.TenantId, runId, price, ct);
        if (unaffordable > 0)
            return new(runId, CreditPartialCode, $"已按可用积分采集 {pairs.Length} 条，其余 {unaffordable} 条积分不足。", removed);
        return removed == default ? new(runId, null, null)
            : new(runId, "APP_SELECTION_TRIMMED", $"按本周期可采集的提问与平台生成{channel switch { CycleChannel.App => " App ", CycleChannel.Web => "网页端", _ => "国内平台" }}任务。", removed);
    }

    // The web channel has fast answers only (no deep target, no platform switch, no required mode column written), so every web check
    // is priced at 10 and its task carries no required answer mode.
    private static readonly AppAnswerModeControl.TaskModes WebModes = new(new HashSet<string>(), new HashSet<string>(), false);

    private static async Task<AppAnswerModeControl.TaskModes> ModesAsync(MySqlConnection c, MySqlTransaction t, CycleSlot slot, CancellationToken ct)
        => slot.Channel switch
        {
            CycleChannel.Web => WebModes,
            // Domestic platforms have fast answers only. No brand is passed: a former App row still stored as deep must not be read.
            CycleChannel.Platform => await AppAnswerModeControl.TaskModesAsync(c, t, slot.TenantId, null, ct),
            _ => await AppAnswerModeControl.TaskModesAsync(c, t, slot.TenantId, slot.SiteId, ct),
        };

    private sealed record AppRunWrite(string Tenant, string Site, string Key, string RequestedBy, DateTime CreatedAt, string Audit);

    /// <summary>Skip code of a regular App slot whose round the balance does not cover (same code as the API slots).</summary>
    internal const string CreditInsufficientCode = "CREDIT_INSUFFICIENT";

    /// <summary>Note code of a completed instant slot of the platform plan that collected only the pairs the balance covered.</summary>
    internal const string CreditPartialCode = "CREDIT_PARTIAL";

    /// <summary>How many checks of the platform plan <paramref name="available"/> credits pay for.</summary>
    internal static int AffordableChecks(decimal available)
        => (int)Math.Clamp(Math.Floor(available / AppChannelPricing.UnitPrice(AnswerMode.Fast)), 0m, int.MaxValue);

    /// <summary>
    /// The planned pairs of one App slot (<see cref="PlanCycleAsync"/>): either <see cref="Skip"/>, or the plan with the pairs left
    /// after an instant slot's late-deadline filter.
    /// </summary>
    private sealed record CyclePlan(CycleOutcome? Skip, bool Instant, Func<string, DateTimeOffset> DeadlineOf, PairPlan? Plan,
        MonitoringCheckPair[] Pairs);

    // Shared by the cycle run and by its round credit estimate (CycleCreditsAsync), so both see the same pairs.
    private static async Task<CyclePlan> PlanCycleAsync(MySqlConnection c, MySqlTransaction t, CycleSlot slot, bool lockRows,
        CancellationToken ct)
    {
        var zone = CollectionScheduleCalendar.ParseTimeZone(slot.TimeZone);
        // Every platform's cycle ends at its next due App slot under its target's frequency (11-30-monitoring-unified-frequency):
        // a regular slot's cycle runs to the platform's next regular slot (weekly: slot + 7 days, as before); an instant slot
        // (design: 11-27-app-first-cycle-now) covers each platform up to its next regular slot on a later date, so the rhythm of
        // its anchor continues unchanged. Read live, like the instant path always did; a platform whose target is no longer
        // enabled reads as weekly without an anchor (slot + 7 days).
        var instant = AppCycleRules.IsInstantSlotKey(slot.LocalSlotKey);
        var channel = slot.Channel;
        var cadences = await CadencesAsync(c, t, slot.TenantId, slot.SiteId, ct, channel);
        // The current round times, read in the slot transaction (never the process cache): deadlines and coverage bounds follow
        // the times the plans were last aligned to.
        var times = await MonitoringRoundSettingsStore.ReadAsync(c, t, ct);
        // A backfill slot's tasks end with the current cycle (the platform's next due slot), never past a regular slot later the
        // same day; its coverage bound stays the instant slot's, so a pair still queued by an earlier instant slot is not queued twice.
        var deadlineOf = DeadlineFunc(times, slot.LocalSlotKey, zone, cadences, slot.RequeueCancelled, channel);
        // A backfill slot also queues pairs whose check in this cycle was written off as not collected (its credit is released).
        var plan = await PlanPairsAsync(c, t, slot.TenantId, slot.SiteId, slot.Selection, AppCycleRules.NominalUtc(slot.LocalSlotKey, zone), ct,
            CoverBoundFunc(times, slot.LocalSlotKey, zone, cadences, channel), slot.RequeueCancelled, lockRows, channel,
            channel == CycleChannel.Platform ? PlatformCycle.For(times, slot.LocalSlotKey, zone, cadences, slot.AppOpen) : null);
        if (plan.Skip is { } skipped) return new(skipped, instant, deadlineOf, null, []);
        var pairs = plan.Pairs;
        // An instant slot expanded late (the Worker was down) never queues tasks that are already past their deadline: the
        // platform's regular slot, due by then, collects those pairs.
        if (instant)
        {
            var now = DateTime.UtcNow;
            pairs = pairs.Where(pair => deadlineOf(plan.Targets[pair.TargetIndex].Engine) > now).ToArray();
            if (pairs.Length == 0) return new(Skip(AutomaticMonitoringSelection.AlreadyCollectedCode, channel), instant, deadlineOf, null, []);
        }
        return new(null, instant, deadlineOf, plan, pairs);
    }

    /// <summary>
    /// Whether a slot's cycle is reserved as a whole when the slot runs (12-14-monitoring-round-1201): the regular App slots
    /// (13-character keys, whatever round time they were made at). Instant and backfill App slots keep reserving per check on first lease.
    /// Every slot of the web plan and of the platform plan (regular, instant and backfill) reserves its whole run when it runs
    /// (12-21-web-channel-monitoring, C1): the web lease never reserves, and a task may move from one channel to the other.
    /// </summary>
    internal static bool ReservesUpfront(CycleSlot slot)
        => slot.Channel != CycleChannel.App || !slot.RequeueCancelled && !AppCycleRules.IsInstantSlotKey(slot.LocalSlotKey);

    // Each check's own price (fast 10, deep 15), the same one the lease reservation would take (AppCreditReservations.ReserveAsync).
    private static decimal CyclePrice(IReadOnlyList<MonitoringCheckPair> pairs, IReadOnlyList<CloroVisibilityTarget> targets,
        AppAnswerModeControl.TaskModes modes)
        => pairs.Sum(pair => AppChannelPricing.UnitPrice(modes.CheckMode(targets[pair.TargetIndex].Engine)));

    /// <summary>
    /// The credits the cycle of a pending regular slot of the App plan or the platform plan would reserve if it ran now (12-14-monitoring-round-1201): the main plan's
    /// slot of the same main round uses it to check that the balance covers both channels. Same planning as
    /// <see cref="CreateCycleRunAsync"/> but with plain reads (no row lock) and nothing written. 0 when the slot would be skipped,
    /// when its run already exists (already reserved) or when it is not a regular slot.
    /// </summary>
    internal static async Task<decimal> CycleCreditsAsync(MySqlConnection c, MySqlTransaction t, CycleSlot slot, CancellationToken ct)
    {
        if (!ReservesUpfront(slot) || !await AppChannelSchema.IsMigratedAsync(c, t, ct)) return 0;
        var existing = await QuerySingleAsync(c, t,
            "SELECT 1 FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;",
            ct, ("@tenant", slot.TenantId.ToString()), ("@key", CycleRunKey(slot.ScheduleId, slot.LocalSlotKey)));
        if (existing is not null) return 0;
        var cycle = await PlanCycleAsync(c, t, slot, false, ct);
        if (cycle.Skip is not null) return 0;
        var modes = await ModesAsync(c, t, slot, ct);
        return CyclePrice(cycle.Pairs, cycle.Plan!.Targets, modes);
    }

    /// <summary>The message of a web slot skipped as <see cref="CreditInsufficientCode"/> (judged alone).</summary>
    internal static string WebCreditInsufficientMessage(decimal own, decimal available) => string.Create(CultureInfo.InvariantCulture,
        $"网页端本轮预计需要 {own:0.###} 积分，当前可用 {available:0.###} 积分，本时隙未提交，也未预留积分。");

    /// <summary>The message of a platform plan slot skipped as <see cref="CreditInsufficientCode"/>; <paramref name="sibling"/> is the part of
    /// the round's main plan slot. Also the main slot's message when the platform plan's slot of the round is outstanding.</summary>
    internal static string PlatformCreditInsufficientMessage(decimal own, decimal sibling, decimal available)
        => sibling > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"本轮（国外平台 + 国内平台）预计需要 {own + sibling:0.###} 积分（国外平台 {sibling:0.###}、国内平台 {own:0.###}），当前可用 {available:0.###} 积分，整轮都不执行，也未预留积分。")
            : string.Create(CultureInfo.InvariantCulture,
                $"国内平台本次预计需要 {own:0.###} 积分，当前可用 {available:0.###} 积分，本时隙未提交，也未预留积分。");

    /// <summary>The message of a regular App slot skipped as <see cref="CreditInsufficientCode"/>.</summary>
    internal static string CreditInsufficientMessage(decimal own, decimal sibling, decimal available)
        => sibling > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"本轮（每日监控 + App）预计需要 {own + sibling:0.###} 积分（App {own:0.###}、每日监控 {sibling:0.###}），当前可用 {available:0.###} 积分，两个渠道本轮都不执行，也未预留积分。")
            : string.Create(CultureInfo.InvariantCulture,
                $"App 本轮预计需要 {own:0.###} 积分，当前可用 {available:0.###} 积分，本时隙未提交，也未预留积分。");

    // Both scheduled and free checks must write the same snapshots, targets and collector task fields. This is the only place
    // that inserts App checks and consumer_app collector tasks (regular, evening, instant and backfill slots, and the free
    // check), so the answer mode of the check and the required mode of the task are decided here for all of them.
    // The web channel (12-21-web-channel-monitoring) writes the same rows with its own values: web_collector run targets and checks
    // (target key WebTargetKey, capture consumer_web / scraped), consumer_web tasks on the consumer_web entry with
    // required_web_executor = 'web_node' and no required answer mode.
    // The platform plan (12-23-domestic-channel-unify) writes one domestic_platform run target per platform and, per check, the values of
    // the channel its platform was routed to; the task keeps the route it was created under.
    private static async Task<Guid> InsertAppRunAsync(MySqlConnection c, MySqlTransaction t, AppRunWrite run,
        CollectionScheduleSelection selection, PairPlan plan, IReadOnlyList<int> ranks, Func<string, DateTimeOffset> deadlineOf,
        AppAnswerModeControl.TaskModes modes, CancellationToken ct, CycleChannel channel = CycleChannel.App)
    {
        var runId = Guid.NewGuid();
        var (tenant, site, key, requestedBy, now, audit) = run;
        var (targets, pairs, prompts, entries, brand) = (plan.Targets, plan.Pairs, plan.Prompts, plan.Entries, plan.Brand!);
        var configVersion = int.Parse(brand[0], CultureInfo.InvariantCulture);
        await ExecuteAsync(c, t, """
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key, requested_by, requested_at,
                total_checks, request_hash, subject_config_version, target_config_version, selection_snapshot, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'queued', @key, @by, @now, @total, @hash,
                @version, @target_version, @selection, @now, @now);
            """, ct, ("@id", runId.ToString()), ("@tenant", tenant), ("@site", site), ("@key", key),
            ("@by", requestedBy), ("@now", now), ("@total", pairs.Length),
            ("@hash", CollectionIdentity.SelectionHash(selection)), ("@version", configVersion),
            ("@target_version", int.Parse(brand[1], CultureInfo.InvariantCulture)), ("@selection", audit));

        // One run target per platform that is actually collected, in the frozen target order.
        var runTargets = new Dictionary<int, Guid>();
        foreach (var index in pairs.Select(pair => pair.TargetIndex).Distinct().Order())
        {
            var targetId = Guid.NewGuid();
            await ExecuteAsync(c, t, $"""
                INSERT INTO run_engines (id, run_id, engine, provider, request_options, sort_order, target_key,
                    capture_mode, country, locale, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@run), @engine, @provider,
                    {(channel == CycleChannel.Web ? "JSON_OBJECT('requiredWebExecutor', 'web_node')" : "JSON_OBJECT()")}, @sort, @target_key,
                    @capture, @country, @locale, @now);
                """, ct, ("@id", targetId.ToString()), ("@run", runId.ToString()), ("@engine", targets[index].Engine),
                ("@provider", channel.Provider()), ("@sort", runTargets.Count),
                ("@target_key", channel.TargetKey(targets[index].Engine)), ("@capture", channel.RunCaptureMode()),
                ("@country", AppChannelDefinition.Country), ("@locale", AppChannelDefinition.Locale), ("@now", now));
            runTargets[index] = targetId;
        }

        // From 093 every new domestic task (free checks included) needs enough citations to count; before it the statement is the one it always was.
        var citationRule = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
        for (var i = 0; i < pairs.Length; i++)
        {
            var engine = targets[pairs[i].TargetIndex].Engine;
            var collects = plan.ChannelOf(engine, channel);
            var web = collects == CycleChannel.Web;
            var prompt = prompts[pairs[i].PromptId];
            var checkId = Guid.NewGuid();
            await ExecuteAsync(c, t, """
                INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider, status, prompt_snapshot,
                    capture_mode, evidence_class, locale, country, answer_present, run_target_id, sample_index,
                    prompt_version_id, prompt_tags_snapshot, branded_status_snapshot, branded_source_snapshot, subject_config_version,
                    snapshot_missing, answer_mode, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), UUID_TO_BIN(@prompt),
                    @engine, @provider, 'pending', @snapshot, @capture, @evidence, @locale, @country, FALSE,
                    UUID_TO_BIN(@target), 1, UUID_TO_BIN(@version_id), @tags, @branded, @source, @config_version,
                    FALSE, @answer_mode, @now, @now);
                """, ct, ("@id", checkId.ToString()), ("@tenant", tenant), ("@site", site), ("@run", runId.ToString()),
                ("@prompt", prompt[0]), ("@engine", engine), ("@provider", collects.Provider()), ("@snapshot", prompt[1]),
                ("@capture", collects.CheckCaptureMode()), ("@evidence", collects.EvidenceClass()),
                ("@locale", AppChannelDefinition.Locale), ("@country", AppChannelDefinition.Country),
                ("@target", runTargets[pairs[i].TargetIndex].ToString()), ("@version_id", prompt[2].Length == 0 ? null : prompt[2]),
                ("@tags", prompt[5]), ("@branded", prompt[3]), ("@source", prompt[4]), ("@config_version", configVersion),
                ("@answer_mode", AnswerModeRules.ToStorage(modes.CheckMode(engine))), ("@now", now));
            // The question is the prompt text as it is: no prefix, no rewrite, no trimming.
            // required_answer_mode exists from migration 075 on; before it the statement is the one it always was.
            object[] task = [("@id", Guid.NewGuid().ToString()), ("@tenant", tenant), ("@run", runId.ToString()), ("@check", checkId.ToString()),
                ("@entry", entries[engine].ToString()), ("@platform", engine), ("@language", AppChannelDefinition.Locale),
                ("@channel", collects.TaskChannel()), ("@question", prompt[1]), ("@now", now),
                ("@deadline", deadlineOf(engine).UtcDateTime), ("@rank", ranks[i]), ("@rule", AppPromptRules.RuleVersion)];
            // Columns only some tasks write; the others keep their NULL default. The web task names its executor and has no required mode
            // (the web channel answers fast only).
            List<(string Column, object? Value)> extra = [];
            if (modes.Migrated) extra.Add(("required_answer_mode", web ? null : modes.RequiredMode(engine)));
            if (web) extra.Add(("required_web_executor", WebChannelDefinition.Executor));
            if (citationRule) extra.Add(("citation_rule", CitationQualityRules.Version));
            if (plan.Routes is { } routes)
                extra.AddRange(RouteColumns(routes, engine, plan.BackupUsed.Contains((pairs[i].PromptId, engine)), now, deadlineOf(engine)));
            await ExecuteAsync(c, t, $"""
                INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language,
                    channel, question_snapshot, status, next_attempt_at, deadline_at, fair_rank, prompt_rule_version{string.Concat(extra.Select(item => $", {item.Column}"))}, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@run), UUID_TO_BIN(@check), UUID_TO_BIN(@entry),
                    @platform, 'cn', @language, @channel, @question, 'pending', @now, @deadline, @rank, @rule{string.Concat(extra.Select(item => $", @{item.Column}"))}, @now, @now);
                """, ct, [.. task, .. extra.Select(item => (object)($"@{item.Column}", item.Value))]);
        }
        return runId;
    }

    // The route a task of the platform plan was created under (design §3): what a later transfer to the backup channel goes by, whatever
    // the settings are then. backupUsed: this cycle already used a backup channel, so the task may not be transferred again.
    private static IEnumerable<(string Column, object? Value)> RouteColumns(PlatformRoutePlan routes, string engine, bool backupUsed, DateTime createdAt,
        DateTimeOffset deadlineAt)
    {
        var (route, _, role, reason) = routes.Platforms[engine];
        var backup = backupUsed ? null : route.Backup;
        return
        [
            ("route_version", route.Version),
            ("route_primary", PlatformRouteRules.ChannelCode(route.Primary)),
            ("route_backup", backup is { } channel ? PlatformRouteRules.ChannelCode(channel) : null),
            ("route_role", role == PlatformRouteRole.Backup ? "backup" : "primary"),
            ("route_reason", reason),
            // Only a task on its primary channel switches by time.
            ("switch_at", role == PlatformRouteRole.Primary
                ? PlatformRouteRules.SwitchAt(new(createdAt, TimeSpan.Zero), routes.Settings.SwitchAfterHours, backup, deadlineAt)?.UtcDateTime : null),
        ];
    }

    /// <summary>
    /// Recomputes an App cycle run from its checks (design 4.3, <see cref="AppCycleRules.RunStatus"/>). The run row is locked
    /// first and the counts are read by a later statement, so under READ COMMITTED two transactions finishing checks of
    /// the same run cannot both store a stale status. <c>failed_checks</c> counts failed checks only, never cancelled ones.
    /// </summary>
    internal static async Task UpdateRunStatusAsync(MySqlConnection c, MySqlTransaction t, Guid runId, CancellationToken ct)
    {
        if (await QuerySingleAsync(c, t, "SELECT 1 FROM visibility_runs WHERE id = UUID_TO_BIN(@run) FOR UPDATE;", ct,
                ("@run", runId.ToString())) is null) return;
        var counts = await QuerySingleAsync(c, t, """
            SELECT COUNT(*), COALESCE(SUM(status = 'pending'), 0), COALESCE(SUM(status = 'running'), 0),
                   COALESCE(SUM(status = 'succeeded'), 0), COALESCE(SUM(status = 'failed'), 0), COALESCE(SUM(status = 'cancelled'), 0)
            FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);
            """, ct, ("@run", runId.ToString()));
        int Count(int index) => int.Parse(counts![index], CultureInfo.InvariantCulture);
        var total = Count(0);
        if (total == 0) return;
        var open = Count(1) + Count(2);
        await ExecuteAsync(c, t, """
            UPDATE visibility_runs
            SET status = @status, succeeded_checks = @succeeded, failed_checks = @failed,
                started_at = CASE WHEN @touched THEN COALESCE(started_at, UTC_TIMESTAMP(6)) ELSE started_at END,
                completed_at = CASE WHEN @open = 0 THEN COALESCE(completed_at, UTC_TIMESTAMP(6)) ELSE NULL END,
                updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@run);
            """, ct, ("@status", AppCycleRules.RunStatus(total, open, Count(3), Count(4), Count(5))), ("@succeeded", Count(3)),
            ("@failed", Count(4)), ("@touched", Count(1) < total), ("@open", open), ("@run", runId.ToString()));
    }

    /// <summary>Prompts of the brand with an active (not revoked) operator exclusion (from the App plan and the platform plan).</summary>
    internal static async Task<HashSet<Guid>> ActiveExclusionsAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId,
        CancellationToken ct)
        => (await QueryRowsAsync(c, t, """
                SELECT BIN_TO_UUID(prompt_id) FROM prompt_app_exclusions
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND revoked_at IS NULL;
                """, ct, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())))
            .Select(row => Guid.Parse(row[0])).ToHashSet();

    // The enabled consumer_app entry (web channel: consumer_web entry) of each platform (highest enabled version).
    // collector_platforms.enabled is the old desktop web switch and is not read.
    internal static async Task<Dictionary<string, Guid>> EnabledEntriesAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct,
        CycleChannel channel = CycleChannel.App)
    {
        var entries = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var row in await QueryRowsAsync(c, t, """
            SELECT platform_code, BIN_TO_UUID(id) FROM collector_platform_entries
            WHERE channel = @channel AND region = 'cn' AND enabled = TRUE ORDER BY platform_code, version DESC;
            """, ct, ("@channel", channel.TaskChannel())))
            entries.TryAdd(row[0], Guid.Parse(row[1]));
        return entries;
    }

    /// <summary>The order in which a balance that does not cover every pair is spent: prompt creation order, then platform catalog order.</summary>
    internal static IEnumerable<MonitoringCheckPair> InCollectionOrder(IEnumerable<MonitoringCheckPair> pairs, IEnumerable<Guid> creationOrder,
        IReadOnlyList<CloroVisibilityTarget> targets)
    {
        var (prompts, engines) = (Positions(creationOrder), Positions(AppChannelDefinition.Engines));
        return pairs.OrderBy(pair => prompts[pair.PromptId]).ThenBy(pair => engines[targets[pair.TargetIndex].Engine]);
    }

    private static Dictionary<T, int> Positions<T>(IEnumerable<T> items) where T : notnull
        => items.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);

    private static CycleOutcome Skip(string code, CycleChannel channel = CycleChannel.App) => new(null, code, AppMonitoringPlan.SkipMessage(code, channel));

    private static string ReasonSummary(IEnumerable<(Guid PromptId, string Reason)> excluded)
        => string.Join("，", excluded.GroupBy(item => item.Reason, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key} × {group.Count()}"));
}
