using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 套餐包含的采集模型（2026-12-14）：体验版只含国内大模型。纯函数规则：套餐 → 排除集合、叠加到全系统判定、
/// 全系统停用优先、错误码与说明文案区分「不在当前套餐内」与「已在全系统停用」。
/// </summary>
public sealed class PlanModelRulesTests
{
    private static readonly CloroVisibilityTarget ChatGpt = new("cloro", "chatgpt", "zh-CN", "US", "{}");
    private static readonly CloroVisibilityTarget Gemini = new("cloro", "gemini", "zh-CN", "US", "{}");
    private static readonly CloroVisibilityTarget DoubaoApi = new("doubao_api", "doubao", "zh-CN", "CN", "{}");
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");

    [Fact]
    public void FreeTrialExcludesExactlyTheSixForeignModelsAndPaidPlansExcludeNothing()
    {
        Assert.Equal(["chatgpt", "copilot", "gemini", "google-ai-mode", "google-ai-overview", "perplexity"],
            PlanModelRules.ExcludedEngines("free_trial").Order(StringComparer.Ordinal));
        foreach (var paid in new[] { "basic", "pro", "starter", "standard" })
            Assert.Empty(PlanModelRules.ExcludedEngines(paid));
        Assert.Empty(PlanModelRules.ExcludedEngines(null));
        Assert.Empty(PlanModelRules.ExcludedEngines("FREE_TRIAL"));
    }

    [Fact]
    public void ForPlanFoldsForeignModelsIntoTheExclusionAndReturnsTheSameInstanceOtherwise()
    {
        var none = CollectionExclusion.None;
        Assert.Same(none, none.ForPlan("pro"));
        Assert.Same(none, none.ForPlan(null));

        var free = none.ForPlan("free_trial");
        Assert.False(free.IsEmpty);
        Assert.True(free.IsModelDisabled("ChatGPT"));
        Assert.True(free.IsPlanExcluded(" gemini "));
        Assert.False(free.IsModelDisabled("doubao"));
        Assert.True(free.IsExcluded(ChatGpt));
        Assert.False(free.IsExcluded(DoubaoApi));

        // A model already disabled system-wide stays reported as disabled, not as "not in the plan".
        var global = CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["chatgpt", "kimi"]), [CollectionChannelSwitch.App]);
        var merged = global.ForPlan("free_trial");
        Assert.True(merged.IsModelDisabled("kimi"));
        Assert.True(merged.IsModelDisabled("gemini"));
        Assert.False(merged.IsPlanExcluded("chatgpt"));
        Assert.True(merged.IsPlanExcluded("gemini"));
        Assert.Equal(global.DisabledChannels, merged.DisabledChannels);
        // ModelsOnly keeps the plan part (domestic web collection and similar entries).
        Assert.True(merged.ModelsOnly.IsPlanExcluded("gemini"));
        Assert.Empty(merged.ModelsOnly.DisabledChannels);
    }

    [Fact]
    public void ErrorCodeAndReasonSayNotInPlanOnlyWhenEveryExcludedModelIsPlanOnly()
    {
        var free = CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["chatgpt"]), null).ForPlan("free_trial");
        Assert.Equal(PlanModelRules.NotIncludedCode, free.ModelErrorCode(["gemini", "doubao"]));
        Assert.Equal(PlanModelRules.NotIncludedReason, free.ModelReason(["gemini"]));
        Assert.Equal(ModelVisibilityRules.DisabledCode, free.ModelErrorCode(["gemini", "chatgpt"]));
        Assert.Equal(ModelVisibilityRules.DisabledReason, free.ModelReason(["chatgpt"]));
        // Without a plan restriction the 057 wording is unchanged.
        Assert.Equal(ModelVisibilityRules.DisabledCode, CollectionExclusion.FromEngines(ModelVisibilityRules.DisabledSet(["gemini"])).ModelErrorCode(["gemini"]));

        var refused = CollectionChannelRules.NewlyEnabledError([("gemini", "cloro", null)], free)!;
        Assert.Equal((400, PlanModelRules.NotIncludedCode), (refused.StatusCode, refused.Code));
        Assert.Contains("Gemini", refused.Message);
        Assert.Contains("不在当前套餐内", refused.Message);

        // The platform-level saves say the same (README「体验版只能采集国内大模型」): a platform outside the plan is not "temporarily unavailable".
        foreach (var outside in new[]
                 {
                     Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureAvailable([new("gemini"), new("doubao")], [], [], free)),
                     Assert.Throws<CollectorStoreException>(() => PromptMonitoringScale.PlatformScope(["gemini"], new(new Dictionary<string, string[]>(), new Dictionary<string, string>()), exclusion: free)),
                 })
        {
            Assert.Equal((400, PlanModelRules.NotIncludedCode), (outside.StatusCode, outside.Code));
            Assert.Contains("（Gemini）不在当前套餐内", outside.Message);
        }
        Assert.Equal(PlatformConfigRules.UnavailableCode, Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureAvailable([new("chatgpt")], [], [], free)).Code);

        var store = ManagementStore.ModelDisabled(["gemini"], free);
        Assert.Equal(PlanModelRules.NotIncludedCode, store.Code);
        Assert.Equal(ModelVisibilityRules.DisabledCode, ManagementStore.ModelDisabled(["gemini"]).Code);
    }

    [Fact]
    public void SlotTrimDropsForeignTargetsOfAFreeTrialTenantWithThePlanWording()
    {
        var free = CollectionExclusion.None.ForPlan("free_trial");
        var mixed = CollectionChannelRules.Trim(new CollectionScheduleSelection([Id(1)], [ChatGpt, Gemini, DoubaoApi], 1), free);
        Assert.Equal([DoubaoApi], mixed.Selection.Targets);
        Assert.Null(mixed.SkipCode);
        Assert.Equal(ModelVisibilityRules.TargetsSkippedCode, mixed.NoteCode);
        Assert.Contains("不在当前套餐内", mixed.NoteMessage);
        Assert.DoesNotContain("全系统停用", mixed.NoteMessage);

        var foreignOnly = CollectionChannelRules.Trim(new CollectionScheduleSelection([Id(1)], [ChatGpt], 1), free);
        Assert.Equal(ModelVisibilityRules.SelectionEmptyCode, foreignOnly.SkipCode);
        Assert.Contains("不在当前套餐内", foreignOnly.SkipMessage);

        // A paid tenant keeps every target: same selection instance, no note.
        var paid = CollectionExclusion.None.ForPlan("basic");
        var selection = new CollectionScheduleSelection([Id(1)], [ChatGpt, DoubaoApi], 1);
        Assert.Same(selection, CollectionChannelRules.Trim(selection, paid).Selection);

        // Preview refusal uses the plan code too.
        var preview = ManagementStore.PreviewExcludedError([new SiteTargetWrite("cloro", "gemini")], free)!;
        Assert.Equal(PlanModelRules.NotIncludedCode, preview.Code);
    }
}
