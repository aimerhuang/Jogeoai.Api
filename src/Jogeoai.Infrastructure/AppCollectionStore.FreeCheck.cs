using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AppCollectionStore
{
    internal static async Task<FreeCheckPlatform[]> FreeCheckPlatformsAsync(MySqlConnection c, MySqlTransaction? t,
        CancellationToken ct)
    {
        // 057 / 060: a model disabled system-wide, or the whole App channel when it is closed, leaves no platform (an empty list
        // takes the existing "temporarily unavailable" branch).
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(c, t, ct);
        var enabled = (await QueryRowsAsync(c, t, """
            SELECT DISTINCT e.platform_code FROM collector_platform_entries e
            LEFT JOIN collector_app_platform_states s ON s.platform_code = e.platform_code
            WHERE e.channel = 'consumer_app' AND e.region = 'cn' AND e.enabled = TRUE AND s.paused_at IS NULL;
            """, ct)).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        return AppChannelDefinition.Platforms
            .Where(p => FreeCheckDefinition.EligibleEngines.Contains(p.Code) && enabled.Contains(p.Code) && !exclusion.IsExcluded(p.Code, AppChannelDefinition.Provider))
            .Select(p => new FreeCheckPlatform(p.Code, p.DisplayName)).ToArray();
    }

    internal static async Task<(Guid RunId, FreeCheckPlatform[] Platforms)> CreateFreeCheckRunAsync(MySqlConnection c,
        MySqlTransaction t, Guid checkId, Guid site, IReadOnlyList<Guid> promptIds, FreeCheckPlatform[] available,
        DateTimeOffset now, DateTimeOffset deadline, CancellationToken ct)
    {
        var targets = available.Select(p => AutomaticMonitoringSelection.StoredTarget(AppChannelDefinition.Provider,
            p.Engine, AppChannelDefinition.Locale, AppChannelDefinition.Country, null)).ToArray();
        var selection = new CollectionScheduleSelection(promptIds, targets);
        var plan = await PlanPairsAsync(c, t, FreeCheckDefinition.TenantId, site, selection, now, ct);
        if (plan.Skip is not null) throw FreeCheckStore.Unavailable();
        // Platform switches can change during a READ COMMITTED order. Freeze exactly the targets we actually enqueue.
        var engines = plan.Pairs.Select(pair => plan.Targets[pair.TargetIndex].Engine).ToHashSet(StringComparer.Ordinal);
        var platforms = available.Where(p => engines.Contains(p.Engine)).ToArray();
        if (plan.Pairs.Length != promptIds.Count * platforms.Length) throw FreeCheckStore.Unavailable();
        selection = selection with { Targets = targets.Where(target => engines.Contains(target.Engine)).ToArray() };
        var audit = JsonSerializer.Serialize(new
        {
            selection.PromptIds, selection.Targets, selection.SampleCount,
            SubjectConfigVersion = int.Parse(plan.Brand![0], System.Globalization.CultureInfo.InvariantCulture),
            App = new { DeadlineAt = deadline, PromptRuleVersion = AppPromptRules.RuleVersion, Checks = plan.Pairs.Length },
        }, Web);
        var run = new AppRunWrite(FreeCheckDefinition.TenantId.ToString(), site.ToString(), $"free-check:{checkId:N}",
            "free-check", now.UtcDateTime, audit);
        // The free check never offers deep thinking (no site is passed, so no target reads as deep): its checks stay fast, and a
        // task only carries the required mode "fast" on a platform whose answer-mode switch is on.
        var modes = await AppAnswerModeControl.TaskModesAsync(c, t, FreeCheckDefinition.TenantId, null, ct);
        // The same queue rank rule as a brand's cycle: the first question is rank 1, so a check waits its turn with every brand's first
        // prompt (by creation time) and still goes before anyone's second one. It no longer jumps ahead of paying customers.
        var ranks = AppCycleRules.FairRanks(promptIds, plan.Pairs.Select(pair => (pair.PromptId, plan.Targets[pair.TargetIndex].Engine)).ToArray());
        var runId = await InsertAppRunAsync(c, t, run, selection, plan, ranks, _ => deadline, modes, ct);
        return (runId, platforms);
    }
}
