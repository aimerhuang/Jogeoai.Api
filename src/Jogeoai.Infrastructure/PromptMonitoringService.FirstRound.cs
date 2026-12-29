using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>引导完成前的首轮采集预估（Trellis 12-25-homepage-lead-check-p1-api，PRD R3.1）：采集哪些平台与首次启动监控用同一个判断，只计数，不写入。</summary>
public sealed partial class PromptMonitoringService
{
    /// <summary>A platform of the first round.</summary>
    /// <param name="ChecksPerPrompt">What one prompt costs there: one check per target row and sample; 0 when the start would not enable the platform.</param>
    /// <param name="Frequency">The frequency its configuration already has; null when it is still the user's choice.</param>
    internal sealed record FirstRoundPlatform(string PlatformKey, string DisplayName, PlatformGroup Group, bool Available, int ChecksPerPrompt,
        MonitoringFrequency? Frequency = null);

    /// <inheritdoc />
    public async Task<OnboardingFirstRoundEstimateView> EstimateFirstRoundAsync(Guid tenantId, Guid siteId, OnboardingFirstRoundEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        var chosen = OnboardingPromptRules.Normalize(request?.Prompts);
        var brand = await RequireBrand(tenantId, siteId, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var converted = await PlatformRouteSchema.IsConvertedAsync(connection, null, cancellationToken);
        var mainPlan = await FindSchedule(tenantId, siteId, cancellationToken);
        var domesticPlan = converted ? await FindSchedule(tenantId, siteId, cancellationToken, PromptMonitoringIdentity.DomesticScheduleName) : null;
        var plan = mainPlan ?? domesticPlan;
        // A plan that starts now collects every enabled prompt of the brand, not only the ones saved with the onboarding. A brand that monitors domestic
        // platforms alone keeps that plan and still gets its main plan with the completion.
        var all = mainPlan is not null ? chosen
            : (await EnabledPromptsAsync(tenantId, siteId, cancellationToken)).Select(prompt => prompt.Content).Union(chosen, StringComparer.Ordinal).ToArray();
        var current = await management.GetSitePlatformsAsync(tenantId, siteId, cancellationToken);
        var available = await AvailableCreditsAsync(connection, null, tenantId, cancellationToken);

        // Same decision as EnsureAsync: a brand with a main plan or with targets of its own keeps them, any other is given the default ones.
        SiteTargetsWrite? defaults = null;
        var keepsOwn = mainPlan is not null;
        if (!keepsOwn)
        {
            try
            {
                (_, _, defaults) = await StartTargetsAsync(connection, tenantId, brand, await management.GetTargetCatalogAsync(cancellationToken, tenantId),
                    converted, domesticPlan is not null, cancellationToken);
                keepsOwn = defaults is null;
            }
            // None of the default platforms is available now and a start would be refused: they are listed, nothing is counted.
            catch (CollectorStoreException exception) when (exception.Code == "MONITORING_PROVIDER_UNAVAILABLE") { }
        }
        // While its monitoring is paused a brand collects nothing.
        if (keepsOwn)
            return FirstRound(plan is null ? all : chosen, current.Platforms.Where(item => item.Enabled).Select(item => new FirstRoundPlatform(item.PlatformKey,
                item.DisplayName, item.Group, item.Available, plan is { Enabled: false } ? 0 : item.ChecksPerPrompt, item.Frequency)).ToArray(), available,
                frequencyEditable: false, foreignPrompts: all.Count, monitors: plan is not null);

        // The rows the start would write for a platform; its new plan takes one sample. A domestic platform that is not available now gets none.
        int Rows(string platform) => defaults?.Targets.Count(target => target.Engine == platform) ?? 0;
        var team = current.FollowsTeamDefault ? await management.GetTeamMonitoringConfigAsync(tenantId, cancellationToken) : null;
        if (team is { DefaultSource: not TeamMonitoringDefaultSource.Baseline })
            return FirstRound(all, team.Platforms.Select(item => new FirstRoundPlatform(item.PlatformKey, item.DisplayName, item.Group, item.Available,
                Rows(item.PlatformKey), item.Frequency)).ToArray(), available, frequencyEditable: false);
        // The baseline: every available platform of the catalog, at the frequency chosen in the onboarding. Before migration 096 only daily is accepted there.
        var editable = await OnboardingFrequencySchema.IsMigratedAsync(connection, null, cancellationToken);
        MonitoringFrequency? frequency = editable ? null : MonitoringFrequency.Daily;
        return FirstRound(all, (await management.GetPlatformCatalogAsync(tenantId, cancellationToken)).Platforms.Select(item => new FirstRoundPlatform(
            item.PlatformKey, item.DisplayName, item.Group, item.Available, Rows(item.PlatformKey), frequency)).ToArray(), available, editable);
    }

    /// <summary>
    /// The first round in figures: every prompt on the foreign platforms, the ones <see cref="AppPromptRules"/> accepts on the domestic ones, nothing on a
    /// platform that is not available now. The onboarding saves its prompts for all platforms, so no prompt scope is involved.
    /// </summary>
    /// <param name="foreignPrompts">The number of prompts on the foreign platforms when it is not the same as on the domestic ones.</param>
    /// <param name="monitors">The brand has a plan: its next rounds hold more than this first one, so no number of rounds is given.</param>
    internal static OnboardingFirstRoundEstimateView FirstRound(IReadOnlyList<string> prompts, IReadOnlyList<FirstRoundPlatform> platforms, decimal available,
        bool frequencyEditable, int? foreignPrompts = null, bool monitors = false)
    {
        var eligible = prompts.Count(prompt => AppPromptRules.Evaluate(prompt).Accepted);
        var rows = platforms.Select(item => new OnboardingFirstRoundPlatformView(item.PlatformKey, item.DisplayName, item.Group, item.Available,
            item.Available ? item.ChecksPerPrompt * (item.Group == PlatformGroup.Domestic ? eligible : foreignPrompts ?? prompts.Count) : 0)).ToArray();
        var checks = rows.Sum(row => row.Checks);
        var credits = PromptMonitoringPricing.Estimate((long)checks);
        var frequencies = platforms.Select(item => item.Frequency).Distinct().ToArray();
        return new(rows, prompts.Count, prompts.Count - eligible, checks, credits, available, Math.Max(0m, credits - available),
            checks == 0 || monitors ? null : (int)Math.Clamp(Math.Floor(available / credits), 0m, int.MaxValue),
            frequencyEditable, !frequencyEditable && frequencies.Length == 1 ? frequencies[0] : null);
    }
}
