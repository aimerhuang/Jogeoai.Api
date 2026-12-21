using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The App and web parts of the target estimate (implement 8.1, contract.md section 10; 12-21-web-channel-monitoring design 7): the
/// App and web cells, the per-channel breakdown, the excluded prompts, the platforms' capacity and the expected first result. <see cref="Combine"/> is pure; the brand's prompts
/// are read by <see cref="BrandPromptsAsync"/> and the capacity by <see cref="AppCapacityQuery.ReadAsync"/>. A draft without an
/// enabled App or web cell gets the API estimate back unchanged (the same instance), so its response is byte-identical.
/// </summary>
internal static class AppMonitoringEstimate
{
    /// <summary>One enabled prompt of the brand with its platform scope and its App check result (operator exclusion first).</summary>
    internal sealed record BrandPrompt(MonitoringPromptScope Scope, AppPromptEligibility Eligibility);

    /// <summary>
    /// The brand's enabled prompts as the App plan reads them (<see cref="AutomaticMonitoringSelection.Prompts"/>, at most 201).
    /// <see cref="TooLarge"/>: more than 200 enabled prompts, so every App slot of the brand is skipped (MONITORING_TOO_LARGE).
    /// </summary>
    internal sealed record BrandPrompts(IReadOnlyList<BrandPrompt> Prompts, bool TooLarge);

    /// <summary>
    /// A draft App cell: its platform, the anchor it will have once saved (kept when already enabled with the same or an
    /// unanchored frequency, else today) and its frequency (weekly when omitted).
    /// <see cref="Instant"/>: the cell is newly enabled by the draft (or no current cycle covers it), so its first cycle starts
    /// at once through an instant slot of the App plan (11-27-app-first-cycle-now) and its first result is expected now rather
    /// than at its next due App slot.
    /// <see cref="Mode"/>: the cell's answer mode (deep when the draft switches deep thinking on, 12-12-app-answer-mode-deep); a deep
    /// cell's checks are priced at <see cref="AppChannelPricing.UnitPrice(AnswerMode)"/> (15 instead of 10).
    /// </summary>
    internal sealed record AppCell(string Engine, DateOnly Anchor, bool Instant = false,
        MonitoringFrequency Frequency = MonitoringFrequency.Weekly, AnswerMode Mode = AnswerMode.Fast);

    /// <summary>
    /// A draft web cell (12-21-web-channel-monitoring design 7): its platform and its frequency. Web cells are fast only
    /// (<see cref="PromptMonitoringPricing.UnitPrice"/> per check).
    /// </summary>
    internal sealed record WebCell(string Engine, MonitoringFrequency Frequency = MonitoringFrequency.Daily);

    /// <summary>
    /// The web part of a draft: the brand's prompts read for the web channel (<see cref="BrandPromptsAsync"/> without the App
    /// operator exclusions), its enabled web cells and the brand's capacity share on a web platform
    /// (<see cref="AppCapacityQuery.ReadWebAsync"/> + <see cref="AppCapacityQuery.Snapshot.ForBrand"/>).
    /// </summary>
    internal sealed record WebDraft(BrandPrompts Prompts, IReadOnlyList<WebCell> Cells, Func<string, long, AppBrandCapacityShare> Share);

    /// <summary>
    /// Reads the brand's enabled prompts, their scopes, their text and the active operator exclusions. With
    /// <paramref name="operatorExclusions"/> false (the web channel) only the static <see cref="AppPromptRules"/> check applies:
    /// operator exclusions are an App decision (same rule as the web demand of <see cref="AppCapacityQuery.ReadWebAsync"/>).
    /// </summary>
    internal static async Task<BrandPrompts> BrandPromptsAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId,
        CancellationToken ct, bool operatorExclusions = true)
    {
        var scopes = await AutomaticMonitoringSelection.Prompts(c, t, tenantId, siteId, ct);
        var contents = (await QueryRowsAsync(c, t, """
                SELECT BIN_TO_UUID(p.id), p.content FROM prompts p JOIN sites s ON s.id = p.site_id
                WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND p.site_id = UUID_TO_BIN(@site) AND p.enabled = TRUE AND p.archived_at IS NULL;
                """, ct, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())))
            .ToDictionary(row => Guid.Parse(row[0]), row => row[1]);
        IReadOnlySet<Guid> excluded = operatorExclusions
            ? await AppCollectionStore.ActiveExclusionsAsync(c, t, tenantId, siteId, ct) : new HashSet<Guid>();
        // Same check as the cycle run (AppCollectionStore.CreateCycleRunAsync): the operator exclusion wins, then the rule.
        return new(scopes.Select(scope => new BrandPrompt(scope, contents.TryGetValue(scope.PromptId, out var content)
                ? AppPromptRules.Eligibility(content, excluded.Contains(scope.PromptId))
                : new AppPromptEligibility(false, AppCollectionStore.PromptUnavailableReason))).ToArray(),
            scopes.Count > MonitoringMatrix.MaxPrompts);
    }

    /// <summary>Whether a prompt is collected on the platform's App target (web target with <paramref name="channel"/> web): an 'all'
    /// prompt always, a custom one when its scope names the key.</summary>
    internal static bool InScope(MonitoringPromptScope scope, string engine, CycleChannel channel = CycleChannel.App)
        => scope.TargetKeys is not { } keys || keys.Contains(channel.TargetKey(engine), StringComparer.Ordinal);

    /// <summary>Enabled prompts that pass the App check and are in scope of the platform (0 for a brand whose App slots are skipped as too large).
    /// One check per prompt per cycle; <see cref="WeeklyDemand"/> turns it into checks per week.</summary>
    internal static long Demand(BrandPrompts prompts, string engine, CycleChannel channel = CycleChannel.App)
        => prompts.TooLarge ? 0 : prompts.Prompts.Count(prompt => prompt.Eligibility.Eligible && InScope(prompt.Scope, engine, channel));

    /// <summary>
    /// The weekly demand of one App target: <see cref="Demand"/> × <see cref="MonitoringFrequencyRules.WeeklyRuns"/> of its frequency,
    /// rounded up (every_three_days runs 7/3 times a week). Weekly: exactly <see cref="Demand"/>, as before.
    /// </summary>
    internal static long WeeklyDemand(long promptDemand, MonitoringFrequency frequency)
        => (long)Math.Ceiling(promptDemand * MonitoringFrequencyRules.WeeklyRuns(frequency));

    /// <summary>
    /// Prompts in scope of at least one of the platforms that do not enter the App channel, counted by reason code, ordered by
    /// reason code.
    /// </summary>
    internal static IReadOnlyList<AppReasonCount> Excluded(IEnumerable<BrandPrompt> prompts, IReadOnlyCollection<string> engines)
        => prompts.Where(prompt => !prompt.Eligibility.Eligible && engines.Any(engine => InScope(prompt.Scope, engine)))
            .GroupBy(prompt => prompt.Eligibility.ReasonCode ?? "", StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new AppReasonCount(group.Key, group.Count())).ToArray();

    /// <summary>
    /// Adds the App and web parts to the API estimate (contract.md section 10; 12-21-web-channel-monitoring design 7):
    /// <list type="bullet">
    /// <item>every cell gets its channel; the App cells follow the API cells in catalog order (the cell's answer mode, fast or
    /// deep; the cell's frequency, weekly runs of that frequency, prompt count = prompts in scope that pass the App check), then the
    /// web cells in catalog order (fast; prompt count = prompts in scope of the web target key that pass the static check);</item>
    /// <item>the App credits price every check at its cell's mode (10 fast, 15 deep); without a deep cell the figure is
    /// exactly the former checks × 10; web checks are always 10;</item>
    /// <item><c>channels.api</c> is the API estimate's own weekly figures; <c>channels.app.weeklyChecks</c> /
    /// <c>channels.web.weeklyChecks</c> count every prompt that passes the check × weekly runs, whether or not it fits the
    /// platform capacity; the capacity (fed with the weekly demand of <see cref="WeeklyDemand"/>) only fills <c>platforms</c>
    /// (expectedUncollected) and, for App, <c>firstResultAt</c>;</item>
    /// <item>the top-level weekly figures are the sum of the three; next slot, shortfall and blockers stay the API figures;</item>
    /// <item><c>firstResultAt</c> is the earliest next due App slot (the main round of <paramref name="times"/> in <paramref name="zone"/>)
    /// of a cell that gets at least one check, now for an instant cell, null when no cell does;</item>
    /// <item>a channel without draft cells is returned with zero figures and empty lists (all three parts are present whenever
    /// <c>channels</c> is).</item>
    /// </list>
    /// Without App and web cells the API estimate is returned as it is.
    /// </summary>
    /// <param name="api">The API estimate (<see cref="PromptMonitoringScale.EstimateTargets"/>).</param>
    /// <param name="prompts">The brand's prompts (App check); only read when there are App cells.</param>
    /// <param name="appCells">The draft's enabled App cells.</param>
    /// <param name="share">The capacity share of the brand on an App platform, given the brand's demand there.</param>
    /// <param name="nowUtc">Now.</param>
    /// <param name="zone">The zone of the App plan's slots.</param>
    /// <param name="times">The current round times (cached read); null reads as the defaults.</param>
    /// <param name="web">The draft's web part; null or without cells when the draft has no enabled web cell.</param>
    internal static MonitoringTargetsEstimateView Combine(MonitoringTargetsEstimateView api, BrandPrompts? prompts, IReadOnlyList<AppCell> appCells,
        Func<string, long, AppBrandCapacityShare>? share, DateTimeOffset nowUtc, TimeZoneInfo zone, MonitoringRoundTimes? times = null,
        WebDraft? web = null)
    {
        // The service always passes the current round times; pure tests may leave them at the defaults.
        times ??= MonitoringRoundTimes.Default;
        var webCells = web?.Cells ?? [];
        if (appCells.Count == 0 && webCells.Count == 0) return api;
        if (appCells.Count > 0 && (prompts is null || share is null))
            throw new ArgumentException("App cells need the brand's prompts and the App capacity.", nameof(prompts));
        var ordered = appCells.DistinctBy(cell => cell.Engine, StringComparer.Ordinal)
            .OrderBy(cell => Position(cell.Engine)).ThenBy(cell => cell.Engine, StringComparer.Ordinal).ToArray();
        var cells = new List<MonitoringTargetCellEstimate>(api.Cells.Select(cell => cell with { Channel = CollectionChannel.Api }));
        var platforms = new List<AppPlatformEstimate>();
        decimal appChecks = 0, deepChecks = 0;
        DateTimeOffset? firstResult = null;
        foreach (var cell in ordered)
        {
            var eligible = prompts!.Prompts.Count(prompt => prompt.Eligibility.Eligible && InScope(prompt.Scope, cell.Engine));
            var runs = MonitoringFrequencyRules.WeeklyRuns(cell.Frequency);
            var demand = Demand(prompts, cell.Engine);
            var platform = share!(cell.Engine, WeeklyDemand(demand, cell.Frequency));
            cells.Add(new MonitoringTargetCellEstimate(CollectionIdentity.AppTargetKey(cell.Engine), cell.Engine, cell.Mode,
                cell.Frequency, runs, eligible, CollectionChannel.App));
            if (cell.Mode == AnswerMode.Deep) deepChecks += demand * runs;
            platforms.Add(new AppPlatformEstimate(cell.Engine, platform.Capacity.WeeklyCapacity, platform.Capacity.WeeklyDemand,
                platform.Capacity.ExpectedUncollected));
            // One sample per check: the App cycle run always uses a sample count of 1. The cost is the full demand (12-02: the
            // configured cost, not capped by the capacity); a check that is not collected is released, so the shortfall shows
            // only in the platform's expectedUncollected.
            appChecks += demand * runs;
            if (platform.Scheduled > 0 && (cell.Instant ? nowUtc
                    : AppCycleCalendar.NextCycleStart(times, cell.Frequency, cell.Anchor, nowUtc, zone) is { } next ? AppCycleRules.LocalToUtc(next, zone)
                    : (DateTimeOffset?)null) is { } slot)
                if (firstResult is null || slot < firstResult) firstResult = slot;
        }
        // Same rounding as the API figures (PromptMonitoringScale.EstimateTargets): every_three_days runs 7/3 times a week, so
        // keep two decimals instead of 28; every other frequency yields multiples of 0.5 and is unchanged by the rounding.
        appChecks = Math.Round(appChecks, 2, MidpointRounding.AwayFromZero);
        var appCredits = appChecks * PromptMonitoringPricing.UnitPrice;
        // Deep cells add their surcharge on top of the base price (10 + 5 = 15 per deep check); rounded the same way.
        if (deepChecks > 0)
            appCredits += Math.Round(deepChecks, 2, MidpointRounding.AwayFromZero)
                * (AppChannelPricing.UnitPrice(AnswerMode.Deep) - AppChannelPricing.UnitPrice(AnswerMode.Fast));
        var webPart = WebPart(web, cells);
        var channels = new MonitoringEstimateChannels(
            new ApiChannelEstimate(api.Cells.Count, api.WeeklyChecks, api.WeeklyCredits),
            new AppChannelEstimate(ordered.Length, appChecks, appCredits,
                ordered.Length == 0 ? [] : Excluded(prompts!.Prompts, ordered.Select(cell => cell.Engine).ToArray()), platforms, firstResult),
            webPart);
        return api with
        {
            WeeklyChecks = api.WeeklyChecks + appChecks + webPart.WeeklyChecks,
            WeeklyCredits = api.WeeklyCredits + appCredits + webPart.WeeklyCredits,
            Cells = cells,
            Channels = channels,
        };
    }

    // The web part (design 7): one fast check per prompt that passes the static check and is in scope of the web target key, per
    // cycle; weekly checks × 10. The capacity only fills platforms[].expectedUncollected. Appends the web cells to cells.
    private static WebChannelEstimate WebPart(WebDraft? web, List<MonitoringTargetCellEstimate> cells)
    {
        if (web is null || web.Cells.Count == 0) return new WebChannelEstimate(0, 0, 0, []);
        var ordered = web.Cells.DistinctBy(cell => cell.Engine, StringComparer.Ordinal)
            .OrderBy(cell => Position(cell.Engine)).ThenBy(cell => cell.Engine, StringComparer.Ordinal).ToArray();
        var platforms = new List<WebPlatformEstimate>(ordered.Length);
        decimal checks = 0;
        foreach (var cell in ordered)
        {
            var eligible = web.Prompts.Prompts.Count(prompt => prompt.Eligibility.Eligible && InScope(prompt.Scope, cell.Engine, CycleChannel.Web));
            var runs = MonitoringFrequencyRules.WeeklyRuns(cell.Frequency);
            var demand = Demand(web.Prompts, cell.Engine, CycleChannel.Web);
            var platform = web.Share(cell.Engine, WeeklyDemand(demand, cell.Frequency));
            cells.Add(new MonitoringTargetCellEstimate(CollectionIdentity.WebTargetKey(cell.Engine), cell.Engine, AnswerMode.Fast,
                cell.Frequency, runs, eligible, CollectionChannel.Web));
            platforms.Add(new WebPlatformEstimate(cell.Engine, platform.Capacity.WeeklyCapacity, platform.Capacity.WeeklyDemand,
                platform.Capacity.ExpectedUncollected));
            checks += demand * runs;
        }
        checks = Math.Round(checks, 2, MidpointRounding.AwayFromZero);
        return new WebChannelEstimate(ordered.Length, checks, checks * PromptMonitoringPricing.UnitPrice, platforms);
    }

    private static int Position(string engine)
    {
        for (var i = 0; i < AppChannelDefinition.Engines.Count; i++)
            if (string.Equals(AppChannelDefinition.Engines[i], engine, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }
}
