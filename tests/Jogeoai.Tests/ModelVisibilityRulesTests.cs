using System.Reflection;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>模型可见性（057）的纯函数规则：目录、剔除（无命中返回同一实例）、隐藏条目并回、时隙说明与分析快照的冻结口径。</summary>
public sealed class ModelVisibilityRulesTests
{
    private static readonly CloroVisibilityTarget ChatGpt = new("cloro", "chatgpt", "zh-CN", "US", "{}");
    private static readonly CloroVisibilityTarget Gemini = new("cloro", "gemini", "zh-CN", "US", "{}");
    private static readonly CloroVisibilityTarget Doubao = new("doubao_api", "doubao", "zh-CN", "CN", "{}");
    private static readonly IReadOnlySet<string> DoubaoDisabled = ModelVisibilityRules.DisabledSet(["doubao"]);
    private static string Key(CloroVisibilityTarget target) => CollectionIdentity.TargetKey(target);
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");

    [Fact]
    public void CatalogListsSevenDomesticAndSixInternationalModelsCoveringEveryCollectionEngine()
    {
        Assert.Equal(13, ModelCatalog.All.Count);
        Assert.Equal(["doubao", "deepseek", "qwen", "zhipu_qingyan", "kimi", "tencent_yuanbao", "ernie"],
            ModelCatalog.All.Where(m => m.Group == ModelGroup.Domestic).Select(m => m.Engine));
        Assert.Equal(AnswerProviderDefinition.Cloro.Engines, ModelCatalog.All.Where(m => m.Group == ModelGroup.International).Select(m => m.Engine));
        Assert.Equal(Enumerable.Range(1, 13), ModelCatalog.All.Select(m => m.Order));
        Assert.Equal(13, ModelCatalog.All.Select(m => m.Engine).Distinct(StringComparer.Ordinal).Count());
        // One switch per model across API, web and App: every engine of every channel is in the catalog.
        foreach (var engine in AnswerProviderDefinition.All.SelectMany(d => d.Engines).Concat(AppChannelDefinition.Engines))
            Assert.NotNull(ModelCatalog.TryGet(engine));
        Assert.Equal("文心一言", ModelCatalog.TryGet(" ERNIE ")!.DisplayName);
        Assert.Null(ModelCatalog.TryGet("unknown"));
        Assert.Null(ModelCatalog.TryGet(null));
        Assert.Equal("\"international\"", JsonSerializer.Serialize(ModelGroup.International,
            new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
    }

    [Fact]
    public void MissingRowsAndUnknownEnginesAreEnabled()
    {
        Assert.False(ModelVisibilityRules.IsDisabled(null, "doubao"));
        Assert.False(ModelVisibilityRules.IsDisabled(ModelVisibilityRules.NoneDisabled, "doubao"));
        Assert.False(ModelVisibilityRules.IsDisabled(DoubaoDisabled, "chatgpt"));
        Assert.True(ModelVisibilityRules.IsDisabled(DoubaoDisabled, " Doubao "));
        Assert.Same(ModelVisibilityRules.NoneDisabled, ModelVisibilityRules.DisabledSet([null, " "]));
    }

    [Fact]
    public void VisibleReturnsTheSameListWhenNothingIsDisabled()
    {
        IReadOnlyList<CloroVisibilityTarget> targets = [ChatGpt, Doubao];
        Assert.Same(targets, ModelVisibilityRules.Visible(targets, t => t.Engine, ModelVisibilityRules.NoneDisabled));
        Assert.Same(targets, ModelVisibilityRules.Visible(targets, t => t.Engine, ModelVisibilityRules.DisabledSet(["ernie"])));
        Assert.Equal([ChatGpt], ModelVisibilityRules.Visible(targets, t => t.Engine, DoubaoDisabled));
        Assert.Empty(ModelVisibilityRules.Visible(targets, t => t.Engine, ModelVisibilityRules.DisabledSet(["doubao", "chatgpt"])));
    }

    [Fact]
    public void ExclusionWithoutAHitKeepsTheSelectionInstanceAndItsHash()
    {
        var selection = MonitoringMatrix.BuildSelection([new(Id(1)), new(Id(2), [Key(ChatGpt)])], [ChatGpt, Gemini], 1);
        var hash = CollectionIdentity.SelectionHash(selection);
        Assert.Same(selection, ModelVisibilityRules.WithoutDisabled(selection, null));
        Assert.Same(selection, ModelVisibilityRules.WithoutDisabled(selection, ModelVisibilityRules.NoneDisabled));
        Assert.Same(selection, ModelVisibilityRules.WithoutDisabled(selection, DoubaoDisabled));
        var trim = ModelVisibilityRules.Trim(selection, DoubaoDisabled);
        Assert.Same(selection, trim.Selection);
        Assert.True(trim.SkipCode is null && trim.SkipMessage is null && trim.NoteCode is null && trim.NoteMessage is null);
        Assert.Equal(hash, CollectionIdentity.SelectionHash(trim.Selection));
    }

    [Fact]
    public void PartialExclusionDropsTheModelFromTargetsAndCustomScopesAndLeavesANote()
    {
        MonitoringPromptScope[] prompts = [new(Id(1)), new(Id(2), [Key(Doubao)]), new(Id(3), [Key(Doubao), Key(ChatGpt)])];
        var selection = MonitoringMatrix.BuildSelection(prompts, [ChatGpt, Doubao], 2);
        var trim = ModelVisibilityRules.Trim(selection, DoubaoDisabled);
        Assert.Null(trim.SkipCode);
        Assert.Equal(ModelVisibilityRules.TargetsSkippedCode, trim.NoteCode);
        Assert.Contains("豆包", trim.NoteMessage);
        Assert.Equal([ChatGpt], trim.Selection.Targets);
        // The prompt scoped to the disabled model only is dropped; the mixed prompt keeps ChatGPT; 'all' stays all.
        Assert.Equal([Id(1), Id(3)], trim.Selection.PromptIds);
        Assert.Equal(2L * 2, MonitoringMatrix.CountChecks(trim.Selection));

        var all = MonitoringMatrix.BuildSelection([new(Id(1)), new(Id(2))], [ChatGpt, Doubao], 1);
        var allTrim = ModelVisibilityRules.Trim(all, DoubaoDisabled);
        Assert.Equal([ChatGpt], allTrim.Selection.Targets);
        Assert.Null(allTrim.Selection.PromptTargets);
        Assert.Equal(CollectionIdentity.SelectionHash(new CollectionScheduleSelection([Id(1), Id(2)], [ChatGpt], 1)),
            CollectionIdentity.SelectionHash(allTrim.Selection));
    }

    [Fact]
    public void ExcludingEveryModelSkipsAsSelectionEmpty()
    {
        var selection = new CollectionScheduleSelection([Id(1)], [Doubao], 1);
        var trim = ModelVisibilityRules.Trim(selection, DoubaoDisabled, "本次");
        Assert.Equal(ModelVisibilityRules.SelectionEmptyCode, trim.SkipCode);
        Assert.Contains("本次", trim.SkipMessage);
        Assert.Null(trim.NoteCode);
        // A custom prompt scoped to the disabled model only leaves nothing either, even though ChatGPT is a target.
        var scoped = MonitoringMatrix.BuildSelection([new(Id(1), [Key(Doubao)])], [ChatGpt, Doubao], 1);
        Assert.Equal(ModelVisibilityRules.SelectionEmptyCode, ModelVisibilityRules.Trim(scoped, DoubaoDisabled).SkipCode);
    }

    [Fact]
    public void HiddenKeysAreRefusedOnlyWhenNewAndMergedBackOnReplace()
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal) { "h1", "h2" };
        // Replaying an already stored hidden key is not "newly enabling" it; a hidden key that is not stored is.
        Assert.Empty(ModelVisibilityRules.NewlyEnabledHidden(["v1", "h1"], ["h1", "v2"], hidden));
        Assert.Equal(["h2"], ModelVisibilityRules.NewlyEnabledHidden(["h2", "v1"], ["h1"], hidden));
        Assert.Equal(["h1"], ModelVisibilityRules.NewlyEnabledHidden(["h1"], null, hidden));
        Assert.Empty(ModelVisibilityRules.NewlyEnabledHidden(["h1"], null, new HashSet<string>()));
        // The stored hidden keys come back whether or not the request carried them; stored visible keys follow the request.
        Assert.Equal(["h1", "v3"], ModelVisibilityRules.MergeHidden(["v3"], ["h1", "v2"], hidden));
        Assert.Equal(["h1", "v1"], ModelVisibilityRules.MergeHidden(["v1", "h1"], ["h1"], hidden));
        // A hidden key that is not stored is never added (it is refused before by NewlyEnabledHidden).
        Assert.Equal(["v1"], ModelVisibilityRules.MergeHidden(["v1", "h2"], null, hidden));
    }

    [Fact]
    public void SlotNoteKeepsTheCloroCodeWhenBothTrimsApply()
    {
        var none = new ModelSelectionTrim(new([Id(1)], [ChatGpt], 1), null, null, null, null);
        var model = none with { NoteCode = ModelVisibilityRules.TargetsSkippedCode, NoteMessage = "model;" };
        (string Code, string Message)? cloro = (CollectionScheduleStore.CloroTargetsSkippedCode, "cloro");
        Assert.Null(CollectionScheduleStore.SlotNote(none, null));
        Assert.Equal(cloro, CollectionScheduleStore.SlotNote(none, cloro));
        Assert.Equal(((string Code, string Message)?)(ModelVisibilityRules.TargetsSkippedCode, "model;"), CollectionScheduleStore.SlotNote(model, null));
        Assert.Equal(((string Code, string Message)?)(CollectionScheduleStore.CloroTargetsSkippedCode, "model;cloro"),
            CollectionScheduleStore.SlotNote(model, cloro));
    }

    [Fact]
    public async Task SlotCrashRetryFindsARunCreatedFromTheModelTrimmedRequest()
    {
        var selection = new CollectionScheduleSelection([Id(1)], [ChatGpt, Doubao], 1);
        var (tenant, site, schedule) = (Id(10), Id(11), Id(12));
        var trimmed = ModelVisibilityRules.WithoutDisabled(selection, DoubaoDisabled);
        var runId = Guid.NewGuid();
        var runs = DispatchProxy.Create<ICloroVisibilityStore, RunLookupProxy>();
        var proxy = (RunLookupProxy)(object)runs;
        proxy.Committed = CollectionScheduleStore.SlotRunCommand(tenant, site, schedule, PromptMonitoringIdentity.ScheduleName, "20261201-0901", trimmed);
        proxy.RunId = runId;
        var full = CollectionScheduleStore.SlotRunCommand(tenant, site, schedule, PromptMonitoringIdentity.ScheduleName, "20261201-0901", selection);
        Assert.Equal(runId, await CollectionScheduleStore.FindSlotRunAsync(runs, full, tenant, site, schedule,
            PromptMonitoringIdentity.ScheduleName, "20261201-0901", selection, default, CollectionExclusion.FromEngines(DoubaoDisabled)));
        // Without the disabled set (visibility changed since), the conflict is reported instead of guessing.
        await Assert.ThrowsAsync<CollectorStoreException>(() => CollectionScheduleStore.FindSlotRunAsync(runs, full, tenant, site, schedule,
            PromptMonitoringIdentity.ScheduleName, "20261201-0901", selection, default));
    }

    [Fact]
    public void SnapshotFilterOmitsExcludedEnginesWhenNothingIsDisabled()
    {
        var filter = AnalyticsQueryStore.NormalizeFilter(new AnalyticsFilterRequest(), "Asia/Shanghai",
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Same(filter, AnalyticsQueryStore.WithExcludedEngines(filter, ModelVisibilityRules.NoneDisabled));
        var json = JsonSerializer.Serialize(filter);
        Assert.DoesNotContain("ExcludedEngines", json);
        // An old snapshot (no field) reads back without exclusions.
        Assert.Null(JsonSerializer.Deserialize<AnalyticsFilter>(json)!.ExcludedEngines);

        var frozen = AnalyticsQueryStore.WithExcludedEngines(filter, ModelVisibilityRules.DisabledSet(["ernie", "doubao"]));
        Assert.Equal(["doubao", "ernie"], frozen.ExcludedEngines);
        Assert.Equal(["doubao", "ernie"], JsonSerializer.Deserialize<AnalyticsFilter>(JsonSerializer.Serialize(frozen))!.ExcludedEngines);
    }

    [Fact]
    public void MetricFactsDropFrozenEnginesAndKeepTheListOtherwise()
    {
        var filter = AnalyticsQueryStore.NormalizeFilter(new AnalyticsFilterRequest(), "Asia/Shanghai",
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        IReadOnlyList<AnalyticsCheckFact> facts = [Fact("chatgpt"), Fact("ernie")];
        Assert.Same(facts, AnalyticsQueryStore.ExcludeEngines(facts, filter));
        var frozen = AnalyticsQueryStore.WithExcludedEngines(filter, ModelVisibilityRules.DisabledSet(["ernie"]));
        Assert.Equal(["chatgpt"], AnalyticsQueryStore.ExcludeEngines(facts, frozen).Select(f => f.Engine));
        Assert.True(AnalyticsQueryStore.IsExcludedEngine(facts[1], frozen));
        Assert.False(AnalyticsQueryStore.IsExcludedEngine(facts[1], filter));
        // An explicit engines filter naming only the disabled model yields an empty metric population (no 400).
        var explicitErnie = frozen with { Engines = ["ernie"] };
        Assert.Empty(AnalyticsQueryStore.ExcludeEngines([facts[1]], explicitErnie));
        var none = AnalyticsQueryStore.WithExcludedEngines(filter, ModelVisibilityRules.DisabledSet(["doubao"]));
        Assert.Same(facts, AnalyticsQueryStore.ExcludeEngines(facts, none));
    }

    private static AnalyticsCheckFact Fact(string engine) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, 1,
        DateTimeOffset.UtcNow, "succeeded", true, "completed", false, false, false, [], "cloro", engine, "US", "en-US",
        "scraped", "observed_surface", [], null, "prompt");

    public class RunLookupProxy : DispatchProxy
    {
        public CreateCloroVisibilityRunCommand? Committed { get; set; }
        public Guid RunId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ICloroVisibilityStore.GetExistingRunByKeyAsync))
                throw new InvalidOperationException($"Unexpected run store call: {targetMethod?.Name}");
            var command = (CreateCloroVisibilityRunCommand)args![0]!;
            if (command.IdempotencyKey != Committed!.IdempotencyKey) return Task.FromResult<Guid?>(null);
            // Same comparison as the real store: the request (targets, prompts, scopes) must match the committed one.
            return command.Targets.SequenceEqual(Committed.Targets) && command.PromptIds.SequenceEqual(Committed.PromptIds)
                ? Task.FromResult<Guid?>(RunId)
                : Task.FromException<Guid?>(new CollectorStoreException("RUN_IDEMPOTENCY_CONFLICT", "conflict", 409));
        }
    }
}
