using System.Data;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// GET /sites/{siteId}/app-collection/status (implement 8.2): per enabled App target, the cycle that contains now and the one
/// before it — bounded by the target's due App slots under its current frequency and the current round time (one round a day:
/// daily / every_three_days / weekly are 1 / 3 / 7 days at the main round) — with the counts of the checks of the cycle run (planned, collected, in progress, not collected by reason code)
/// and the prompts that did not enter the App channel. A cycle that has a run reads its excluded prompts from the run's
/// <c>selection_snapshot</c> (<c>$.app</c>); a cycle without one (slot skipped, not materialized yet, or the target was not in
/// the run) computes them from the current prompts. One REPEATABLE READ snapshot, no lock, no write.
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时不对任何租户开放。</param>
public sealed class AppCollectionStatusQuery(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null) : IAppCollectionStatusQuery
{
    private const string Timestamp = "%Y-%m-%d %H:%i:%s.%f";

    /// <inheritdoc />
    public Task<AppCollectionStatusView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        => GetAsync(tenantId, siteId, DateTimeOffset.UtcNow, cancellationToken);

    /// <summary>The status as of <paramref name="nowUtc"/> (tests pass their own clock).</summary>
    internal async Task<AppCollectionStatusView> GetAsync(Guid tenantId, Guid siteId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        (string, object?) tenant = ("@tenant", tenantId.ToString()), site = ("@site", siteId.ToString());
        // Same 404 as the other brand reads: a brand of another tenant, a missing brand and an archived brand look the same.
        var brand = await QuerySingleAsync(c, t, """
            SELECT COALESCE(b.time_zone, '') FROM sites s
            LEFT JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site) AND s.status = 'active';
            """, ct, tenant, site) ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        // design 6.1 / 11: like the catalog and the site targets, a tenant the App channel is not open for and a database
        // without 049 have no App rows to report.
        if (appChannel?.Value.IsOpen(tenantId) != true || !await AppChannelSchema.IsMigratedAsync(c, t, ct))
            return new AppCollectionStatusView(false, []);

        // 057 / 060: platforms of models disabled system-wide, and every platform while the App channel is closed, are hidden here
        // like everywhere on the user side (cached read).
        var exclusion = await ModelVisibilityStore.ExclusionAsync(database, ct);
        var targets = (await AppMonitoringPlan.TargetsAsync(c, t, tenantId, siteId, ct))
            .Where(target => !exclusion.IsExcluded(target.Value))
            .OrderBy(target => Position(target.Value.Engine)).ToArray();
        var plan = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(id), enabled, time_zone FROM collection_schedules
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND name = @name ORDER BY created_at, id LIMIT 1;
            """, ct, tenant, site, ("@name", PromptMonitoringIdentity.AppScheduleName));
        var planActive = plan is not null && plan[1] is "1" or "True";
        if (targets.Length == 0) return new AppCollectionStatusView(planActive, []);
        // The App plan's zone; before the plan exists, the zone it will be created in (the main plan's, else the brand's).
        var zone = Zone(plan?[2] ?? await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(c, t, tenantId, siteId, ct) ?? brand[0]);
        var available = (await QueryRowsAsync(c, t, """
                SELECT DISTINCT platform_code FROM collector_platform_entries WHERE channel = 'consumer_app' AND region = 'cn' AND enabled = TRUE;
                """, ct)).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);

        // The two cycles of each target, as local start slots of its frequency under the current round times.
        // Without an App plan (monitoring never started) there is no cycle yet, whatever the anchor says.
        var times = await MonitoringRoundSettingsStore.ReadAsync(c, t, ct);
        var cycles = targets.Select(target =>
        {
            var current = plan is null ? null : AppCycleCalendar.CurrentCycleStart(times, target.Frequency, target.Anchor, nowUtc, zone);
            var last = current is { } start ? AppCycleRules.PreviousDueLocal(times, target.Frequency, target.Anchor, start.AddTicks(-1)) : null;
            return (Target: target, Current: current, Last: last);
        }).ToArray();
        Guid? appPlan = plan is null ? null : Guid.Parse(plan[0]);
        // Every cycle start belongs to the App plan (one App round a day since the App evening plan was retired,
        // 12-16-monitoring-three-rounds; a historical evening cycle is no longer shown on its own). Its regular slot is found by plan
        // and local date (a plan has at most one regular slot per local date), so a cycle that started under an earlier round time
        // still finds the slot and run made at that time.
        var starts = appPlan is null ? [] : cycles.SelectMany(cycle => new[] { cycle.Current, cycle.Last }).OfType<DateTime>().Distinct().ToArray();
        // Instant slots (11-27-app-first-cycle-now, App plan only) of the last cycles: their runs belong to the cycle that ends at
        // their per-platform deadline, i.e. the cycle starting one period of the target's frequency before it. Instant keys are the
        // 15-character keys (AppCycleRules.IsInstantSlotKey); every regular key has 13.
        var instantKeys = plan is null ? [] : (await QueryRowsAsync(c, t, """
                SELECT local_slot_key FROM schedule_slots
                WHERE schedule_id = UUID_TO_BIN(@schedule) AND created_at >= @since AND CHAR_LENGTH(local_slot_key) = 15
                ORDER BY local_slot_key;
                """, ct, ("@schedule", plan[0]), ("@since", nowUtc.UtcDateTime.AddDays(-3 * AppCycleRules.CycleDays))))
            .Select(row => row[0]).Where(AppCycleRules.IsInstantSlotKey).ToArray();

        // Slots and runs by (plan, key). regularKey: a cycle start → the key of its plan's regular slot on that date (the key the
        // current round times would give when no slot exists yet).
        var slots = new Dictionary<(Guid Plan, string Key), (string Status, string? SkipCode)>();
        var runs = new Dictionary<(Guid Plan, string Key), RunRecord>();
        var regularKey = new Dictionary<DateTime, string>();
        foreach (var start in starts) regularKey[start] = AppCycleCalendar.SlotKey(start);
        if (starts.Length > 0)
        {
            object[] slotArgs = [.. starts.Select((start, i) => (object)($"@prefix{i}", start.ToString("yyyyMMdd'T%'", CultureInfo.InvariantCulture))),
                .. starts.Select((start, i) => (object)($"@plan{i}", appPlan!.Value.ToString()))];
            foreach (var row in await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(schedule_id), local_slot_key, status, skip_code FROM schedule_slots
                WHERE CHAR_LENGTH(local_slot_key) = 13
                  AND ({string.Join(" OR ", starts.Select((_, i) => $"(schedule_id = UUID_TO_BIN(@plan{i}) AND local_slot_key LIKE @prefix{i})"))});
                """, ct, slotArgs))
            {
                var slotPlan = Guid.Parse(row[0]);
                slots[(slotPlan, row[1])] = (row[2], row[3].Length == 0 ? null : row[3]);
                foreach (var start in starts.Where(start => appPlan == slotPlan
                             && row[1].StartsWith(start.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal)))
                    regularKey[start] = row[1];
            }
        }
        var planned = starts.Select(start => (Plan: appPlan!.Value, Key: regularKey[start]))
            .Concat(instantKeys.Select(key => (Plan: appPlan!.Value, Key: key))).Distinct().ToArray();
        if (planned.Length > 0)
        {
            foreach (var row in instantKeys.Length == 0 ? [] : await QueryRowsAsync(c, t, $"""
                SELECT local_slot_key, status, skip_code FROM schedule_slots
                WHERE schedule_id = UUID_TO_BIN(@schedule) AND local_slot_key IN ({string.Join(",", instantKeys.Select((_, i) => $"@key{i}"))});
                """, ct, [("@schedule", plan![0]), .. instantKeys.Select((key, i) => (object)($"@key{i}", key))]))
                slots[(appPlan!.Value, row[0])] = (row[1], row[2].Length == 0 ? null : row[2]);
            // The cycle run of a slot has the slot's idempotency key (AppCollectionStore.CycleRunKey) with the slot's plan.
            var runKeys = planned.ToDictionary(item => AppCollectionStore.CycleRunKey(item.Plan, item.Key), item => item, StringComparer.Ordinal);
            object[] runArgs = [tenant, site, .. runKeys.Keys.Select((key, i) => (object)($"@run{i}", key))];
            foreach (var row in await QueryRowsAsync(c, t, $"""
                SELECT idempotency_key, BIN_TO_UUID(id), CAST(selection_snapshot AS CHAR) FROM visibility_runs
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
                  AND idempotency_key IN ({string.Join(",", runKeys.Keys.Select((_, i) => $"@run{i}"))});
                """, ct, runArgs))
                if (runKeys.TryGetValue(row[0], out var item)) runs[item] = RunRecord.Parse(Guid.Parse(row[1]), row[2]);
        }

        // Only a backfill can replace an earlier cancelled check. Keep the small grouped result
        // for normal cycles; with backfills retain prompt identity until we know each platform's cycle.
        var counts = new Dictionary<(Guid Run, string Engine), List<CycleCheck>>();
        if (runs.Count > 0)
        {
            var backfills = runs.Values.Where(run => run.Backfill).Select(run => run.Id).ToHashSet();
            var ids = runs.Values.Select(run => run.Id).Distinct().ToArray();
            object[] countArgs = [tenant, ("@provider", AppChannelDefinition.Provider), .. ids.Select((id, i) => (object)($"@id{i}", id.ToString()))];
            foreach (var row in await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(run_id), engine, status, COALESCE(error_code, ''), COUNT(*),
                       {(backfills.Count == 0 ? "NULL" : "BIN_TO_UUID(prompt_id)")}
                FROM visibility_checks
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider
                  AND run_id IN ({string.Join(",", ids.Select((_, i) => $"UUID_TO_BIN(@id{i})"))})
                GROUP BY run_id, engine, status, error_code{(backfills.Count == 0 ? "" : ", prompt_id")};
                """, ct, countArgs))
            {
                var key = (Run: Guid.Parse(row[0]), Engine: row[1]);
                if (!counts.TryGetValue(key, out var list)) counts[key] = list = [];
                list.Add(new(row[5], row[2], row[3], int.Parse(row[4], CultureInfo.InvariantCulture), backfills.Contains(key.Run)));
            }
        }

        // The latest collected answer per platform, to tell whether a target already has its first result.
        var latestResult = (await QueryRowsAsync(c, t, $"""
                SELECT engine, DATE_FORMAT(MAX(captured_at), '{Timestamp}') FROM visibility_checks
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND provider = @provider
                  AND status = 'succeeded' AND captured_at IS NOT NULL
                GROUP BY engine;
                """, ct, tenant, site, ("@provider", AppChannelDefinition.Provider)))
            .ToDictionary(row => row[0], row => Utc(row[1]), StringComparer.Ordinal);

        // Prompts are only read when some cycle has no run for its target.
        AppMonitoringEstimate.BrandPrompts? prompts = null;
        async Task<IReadOnlyList<AppReasonCount>> LiveExcludedAsync(string engine)
        {
            prompts ??= await AppMonitoringEstimate.BrandPromptsAsync(c, t, tenantId, siteId, ct);
            return AppMonitoringEstimate.Excluded(prompts.Prompts, [engine]);
        }

        // Instant cycle start of an instant run for one target: one period of its frequency before its deadline (the instant
        // slot's per-platform deadline, AppCycleRules.InstantDeadlineLocal; weekly: 7 days). An instant run freezes every App
        // target of the plan but only has checks for its uncovered pairs: it counts for a target only when it has checks on that
        // platform.
        DateTime? InstantStart(string key, AutomaticMonitoringSelection.Target target)
        {
            if (appPlan is not { } app || !runs.TryGetValue((app, key), out var run) || !counts.ContainsKey((run.Id, target.Value.Engine))) return null;
            return InstantCycleStart(times, target.Frequency, target.Anchor, AppCycleRules.SlotLocal(key), run.Backfill);
        }
        // An instant run that has started makes its cycle the current one (it may start before that cycle's regular slot).
        cycles = cycles.Select(cycle =>
        {
            var started = instantKeys.Where(key => AppCycleRules.NominalUtc(key, zone) <= nowUtc)
                .Select(key => InstantStart(key, cycle.Target)).OfType<DateTime>().DefaultIfEmpty().Max();
            if (started == default || cycle.Current is { } current && current >= started) return cycle;
            return (Target: cycle.Target, Current: (DateTime?)started, Last: cycle.Current ?? cycle.Last);
        }).ToArray();

        async Task<AppCollectionCycleStatus> CycleAsync(DateTime start, AutomaticMonitoringSelection.Target target)
        {
            var engine = target.Value.Engine;
            var key = (appPlan ?? Guid.Empty, regularKey.GetValueOrDefault(start) ?? AppCycleCalendar.SlotKey(start));
            var skip = slots.TryGetValue(key, out var slot) && slot.Status == "skipped" ? slot.SkipCode : null;
            var (startsAt, endsAt) = (AppCycleRules.LocalToUtc(start, zone),
                AppCycleRules.LocalToUtc(AppCycleRules.NextDueLocal(times, target.Frequency, target.Anchor ?? DateOnly.FromDateTime(start), start), zone));
            var cycleRuns = new List<RunRecord>();
            var hasRegular = runs.TryGetValue(key, out var regular) && regular.Engines.Contains(engine);
            if (hasRegular) cycleRuns.Add(regular!);
            // Without a regular run the cycle starts at its first instant run (an instant cycle can be shorter than one period
            // when the platform's next regular slot is close, e.g. an anchor in the future).
            DateTimeOffset? firstInstant = null;
            foreach (var instantKey in instantKeys.Where(candidate => InstantStart(candidate, target) == start))
            {
                cycleRuns.Add(runs[(appPlan!.Value, instantKey)]);
                var instantAt = AppCycleRules.NominalUtc(instantKey, zone);
                if (firstInstant is null || instantAt < firstInstant) firstInstant = instantAt;
            }
            if (firstInstant is { } at && (!hasRegular || at < startsAt)) startsAt = at;
            if (cycleRuns.Count == 0)
                return new AppCollectionCycleStatus(startsAt, endsAt, false, skip, 0, 0, 0, 0, [], await LiveExcludedAsync(engine));
            // The regular run's skip code does not describe a cycle that an instant run collected.
            if (!hasRegular) skip = null;
            var run = cycleRuns[0];
            // The regular run comes first, followed by instant runs in slot-key order.
            var rows = EffectiveChecks(cycleRuns.SelectMany(item => counts.GetValueOrDefault((item.Id, engine), []))).ToList();
            int Sum(Func<CycleCheck, bool> predicate) => rows.Where(predicate).Sum(row => row.Count);
            var notCollected = rows.Where(row => row.Status == "cancelled")
                .GroupBy(row => row.ErrorCode, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new AppReasonCount(group.Key, group.Sum(row => row.Count))).ToArray();
            return new AppCollectionCycleStatus(startsAt, endsAt, true, skip, Sum(_ => true), Sum(row => row.Status == "succeeded"),
                Sum(row => row.Status is "pending" or "running"), Sum(row => row.Status == "cancelled"), notCollected, run.Excluded(engine));
        }

        var result = new List<AppTargetCollectionStatus>(cycles.Length);
        foreach (var (target, currentStart, lastStart) in cycles)
        {
            var engine = target.Value.Engine;
            var current = currentStart is { } a ? await CycleAsync(a, target) : null;
            var last = lastStart is { } b ? await CycleAsync(b, target) : null;
            // First result: none yet since the target was (last) enabled, and the plan is running.
            var hasResult = latestResult.TryGetValue(engine, out var latest)
                && (target.EnabledAt is not { } enabledAt || latest >= enabledAt);
            DateTimeOffset? expected = null;
            if (planActive && !hasResult)
                expected = current is { InProgress: > 0 } ? current.StartsAt
                    : AppCycleCalendar.NextCycleStart(times, target.Frequency, target.Anchor, nowUtc, zone) is { } next
                        ? AppCycleRules.LocalToUtc(next, zone) : null;
            result.Add(new AppTargetCollectionStatus(target.Id, engine, AppChannelDefinition.TryGetPlatform(engine)?.DisplayName ?? engine,
                CollectionIdentity.AppTargetKey(engine), available.Contains(engine) ? "available" : "unavailable", target.Anchor,
                current, last, expected));
        }
        await t.CommitAsync(ct);
        return new AppCollectionStatusView(planActive, result);
    }

    internal static DateTime InstantCycleStart(MonitoringRoundTimes times, MonitoringFrequency frequency, DateOnly? anchor,
        DateTime local, bool backfill)
    {
        // Match AppCollectionStore.DeadlineFunc: a morning backfill ends at today's round, not tomorrow's.
        var deadline = backfill ? AppCycleRules.NextDueLocal(times, frequency, anchor, local)
            : AppCycleRules.InstantDeadlineLocal(times, frequency, anchor, local);
        return AppCycleRules.PreviousPatternLocal(times, frequency, deadline);
    }

    internal sealed record CycleCheck(string PromptId, string Status, string ErrorCode, int Count, bool Backfill);

    // One platform in one cycle, in slot order. A subsequent backfill supersedes only a written-off
    // check for the same prompt. A failed backfill can itself be replaced; keep the latest reason.
    internal static IEnumerable<CycleCheck> EffectiveChecks(IEnumerable<CycleCheck> checks)
    {
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var check in checks.Reverse())
        {
            if (check.Status == "cancelled" && replaced.Contains(check.PromptId)) continue;
            if (check.Backfill && check.PromptId.Length > 0) replaced.Add(check.PromptId);
            yield return check;
        }
    }

    /// <summary>
    /// What the status needs from a cycle run's <c>selection_snapshot</c>: the App targets it was expanded for, the custom
    /// scopes it froze and the prompts it excluded (<c>$.app.excludedPrompts</c>, written by AppCollectionStore.CreateCycleRunAsync).
    /// </summary>
    private sealed record RunRecord(Guid Id, IReadOnlySet<string> Engines, IReadOnlyDictionary<Guid, IReadOnlyList<string>> Scopes,
        IReadOnlyList<(Guid PromptId, string ReasonCode)> ExcludedPrompts, bool Backfill)
    {
        public IReadOnlyList<AppReasonCount> Excluded(string engine)
            => AppMonitoringEstimate.Excluded(ExcludedPrompts.Select(item => new AppMonitoringEstimate.BrandPrompt(
                new MonitoringPromptScope(item.PromptId, Scopes.GetValueOrDefault(item.PromptId)), new AppPromptEligibility(false, item.ReasonCode))), [engine]);

        public static RunRecord Parse(Guid id, string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var engines = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array)
                foreach (var target in targets.EnumerateArray())
                    if (Text(target, "provider") is { } provider && MonitoringProviders.IsApp(provider) && Text(target, "engine") is { } engine)
                        engines.Add(engine);
            var scopes = new Dictionary<Guid, IReadOnlyList<string>>();
            if (root.TryGetProperty("promptTargets", out var promptTargets) && promptTargets.ValueKind == JsonValueKind.Array)
                foreach (var item in promptTargets.EnumerateArray())
                    if (Text(item, "promptId") is { } prompt && Guid.TryParse(prompt, out var promptId)
                        && item.TryGetProperty("targetKeys", out var keys) && keys.ValueKind == JsonValueKind.Array)
                        scopes[promptId] = keys.EnumerateArray().Select(key => key.GetString() ?? "").ToArray();
            var excluded = new List<(Guid, string)>();
            if (root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                && app.TryGetProperty("excludedPrompts", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                    if (Text(item, "promptId") is { } prompt && Guid.TryParse(prompt, out var promptId))
                        excluded.Add((promptId, Text(item, "reasonCode") ?? ""));
            var backfill = app.ValueKind == JsonValueKind.Object && app.TryGetProperty("backfill", out var marker)
                && marker.ValueKind == JsonValueKind.True;
            return new RunRecord(id, engines, scopes, excluded, backfill);
        }

        private static string? Text(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }

    private static int Position(string engine)
    {
        for (var i = 0; i < AppChannelDefinition.Engines.Count; i++)
            if (string.Equals(AppChannelDefinition.Engines[i], engine, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }

    // Same fallback as the frequency anchors: an invalid stored zone reads as Asia/Shanghai.
    private static TimeZoneInfo Zone(string? name)
    {
        try { return CollectionScheduleCalendar.ParseTimeZone(name ?? ""); }
        catch (CollectorStoreException) { return CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai"); }
    }

    private static DateTimeOffset Utc(string value)
        => new(DateTime.SpecifyKind(DateTime.ParseExact(value, "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture), DateTimeKind.Utc));
}
