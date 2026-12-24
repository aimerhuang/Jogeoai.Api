using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The domestic platforms of the target estimate and its platform-level total (12-23-domestic-channel-unify, design §9.5): one cell per
/// platform, whatever channel collects it. <see cref="Combine"/> is pure; the brand's prompts are read by <see cref="BrandPromptsAsync"/> and
/// the capacity by <see cref="AppCapacityQuery"/>.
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

    /// <summary>A domestic platform the draft enables, with the anchor it will have once saved.</summary>
    internal sealed record PlatformCell(string Engine, MonitoringFrequency Frequency, DateOnly Anchor);

    /// <summary>A foreign platform the draft enables: the target keys of its enabled device rows and the frequency it shows.</summary>
    internal sealed record ForeignPlatform(string Engine, MonitoringFrequency Frequency, IReadOnlyList<string> Keys);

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
    /// Prompts in scope of at least one selected domestic platform that cannot be asked there (prompt rule or operator exclusion), each counted
    /// once, by reason code.
    /// </summary>
    internal static ExcludedPromptsView ExcludedPrompts(IEnumerable<BrandPrompt> prompts, IReadOnlyCollection<string> engines)
    {
        var reasons = prompts.Where(prompt => !prompt.Eligibility.Eligible && engines.Any(engine => InScope(prompt.Scope, engine, CycleChannel.Platform)))
            .GroupBy(prompt => prompt.Eligibility.ReasonCode ?? "", StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ExcludedPromptReason(group.Key, group.Count())).ToArray();
        return new(reasons.Sum(reason => reason.Count), reasons);
    }

    /// <summary>
    /// The platform-level estimate of a draft: the foreign part (<see cref="PromptMonitoringScale.EstimateTargets"/>, available platforms only) plus
    /// one check per eligible prompt, platform and cycle for every available domestic platform. An unavailable platform is listed with zero
    /// figures and counts for nothing. The next slot is the next monitoring round, with the cells due on its date; the capacity only fills
    /// expectedUncollected. MONITORING_TARGETS_REQUIRED is reported only when the draft enables no platform at all.
    /// </summary>
    /// <param name="foreign">The estimate of the available foreign cells; its next round is the brand's.</param>
    /// <param name="foreignPlatforms">The enabled foreign platforms, available or not.</param>
    /// <param name="prompts">The brand's enabled prompts with the domestic prompt check.</param>
    /// <param name="domestic">The enabled domestic platforms, available or not.</param>
    /// <param name="available">Whether a platform is available now.</param>
    /// <param name="scheduled">The weekly checks of the brand the platform's capacity covers, given the brand's weekly demand there.</param>
    /// <param name="zone">The zone of the brand's monitoring round.</param>
    internal static PlatformsEstimateView Combine(MonitoringTargetsEstimateView foreign, IReadOnlyList<ForeignPlatform> foreignPlatforms, BrandPrompts prompts,
        IReadOnlyList<PlatformCell> domestic, Func<string, bool> available, Func<string, long, long> scheduled, TimeZoneInfo zone)
    {
        var slotDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(foreign.NextSlotAt, zone).DateTime);
        var rows = new List<PlatformEstimateView>();
        long nextChecks = foreign.NextSlotChecks;
        foreach (var cell in domestic)
        {
            var usable = available(cell.Engine);
            var demand = usable ? Demand(prompts, cell.Engine, CycleChannel.Platform) : 0;
            var weekly = Round(demand * MonitoringFrequencyRules.WeeklyRuns(cell.Frequency));
            var needed = WeeklyDemand(demand, cell.Frequency);
            rows.Add(new(cell.Engine, PlatformGroup.Domestic, usable, cell.Frequency, (int)demand, weekly, weekly * PromptMonitoringPricing.UnitPrice,
                needed == 0 ? 0 : Math.Max(0, needed - scheduled(cell.Engine, needed))));
            if (MonitoringFrequencyRules.IsDue(cell.Frequency, cell.Anchor, slotDate, MonitoringSlotKind.App)) nextChecks += demand;
        }
        foreach (var platform in foreignPlatforms)
        {
            var usable = available(platform.Engine);
            var cells = usable ? foreign.Cells.Where(cell => platform.Keys.Contains(cell.TargetKey, StringComparer.Ordinal)).ToArray() : [];
            var weekly = Round(cells.Sum(cell => cell.PromptCount * (decimal)Math.Max(0, foreign.SampleCount) * cell.WeeklyRuns));
            rows.Add(new(platform.Engine, PlatformGroup.Global, usable, platform.Frequency,
                cells.Length == 0 ? 0 : prompts.Prompts.Count(prompt => Names(prompt.Scope, platform.Keys)), weekly, weekly * PromptMonitoringPricing.UnitPrice, 0));
        }
        var weeklyChecks = foreign.WeeklyChecks + rows.Where(row => row.Group == PlatformGroup.Domestic).Sum(row => row.WeeklyChecks);
        var nextCredits = PromptMonitoringPricing.Estimate(nextChecks);
        var keys = domestic.Select(cell => (IReadOnlyList<string>)[CollectionIdentity.PlatformTargetKey(cell.Engine)])
            .Concat(foreignPlatforms.Select(platform => platform.Keys)).ToArray();
        return new(foreign.PromptCount, weeklyChecks, weeklyChecks * PromptMonitoringPricing.UnitPrice,
            rows.Any(row => row.Available) ? foreign.NextSlotAt : null, nextChecks, nextCredits, foreign.Balance, Math.Max(0m, nextCredits - foreign.Balance),
            [.. foreign.Blockers.Where(blocker => blocker != "MONITORING_TARGETS_REQUIRED"), .. rows.Count == 0 ? (string[])["MONITORING_TARGETS_REQUIRED"] : []],
            ExcludedPrompts(prompts.Prompts, domestic.Select(cell => cell.Engine).ToArray()),
            prompts.Prompts.Count(prompt => keys.Any(platform => !Names(prompt.Scope, platform))),
            rows.OrderBy(row => PlatformConfigRules.Order(row.PlatformKey)).ToArray());

        static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
        static bool Names(MonitoringPromptScope scope, IReadOnlyList<string> platform)
            => scope.TargetKeys is not { } selected || platform.Any(key => selected.Contains(key, StringComparer.Ordinal));
    }
}
