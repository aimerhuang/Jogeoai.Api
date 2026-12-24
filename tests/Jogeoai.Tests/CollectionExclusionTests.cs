using System.Reflection;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 采集渠道全局开关（060）叠加 057 模型开关的纯函数规则：渠道归属（Cloro 与国内网页永不按渠道排除）、叠加判定、无命中返回同一实例、
/// 时隙剔除说明与跳过、模型停用优先报告、分析快照冻结与指标排除（空值时 JSON 逐字节不变）。
/// </summary>
public sealed class CollectionExclusionTests
{
    private static readonly CloroVisibilityTarget ChatGpt = new("cloro", "chatgpt", "zh-CN", "US", "{}");
    private static readonly CloroVisibilityTarget DoubaoApi = new("doubao_api", "doubao", "zh-CN", "CN", "{}");
    private static readonly CloroVisibilityTarget DeepSeekApi = new("deepseek_api", "deepseek", "zh-CN", "CN", "{}");
    private static readonly CloroVisibilityTarget DoubaoApp = new(AppChannelDefinition.Provider, "doubao", "zh-CN", "CN", null);
    private static readonly CollectionExclusion ApiClosed = CollectionExclusion.Create(null, [CollectionChannelSwitch.Api]);
    private static readonly CollectionExclusion AppClosed = CollectionExclusion.Create(null, [CollectionChannelSwitch.App]);
    private static string Key(CloroVisibilityTarget target) => CollectionIdentity.TargetKey(target);
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");

    [Fact]
    public void MissingRowsCloseOnlyTheDomesticApiChannel()
    {
        // 2026-12-15 (D5): with the 060 table present, a missing api row reads as closed; app and Cloro Android stay open.
        Assert.False(CollectionChannelRules.EnabledWhenMissing(CollectionChannelSwitch.Api));
        Assert.True(CollectionChannelRules.EnabledWhenMissing(CollectionChannelSwitch.App));
        Assert.True(CollectionChannelRules.EnabledWhenMissing(CollectionChannelSwitch.CloroAndroid));
        // 2026-12-21: the web channel (091) also reads as closed without its row, so a database before 091 never shows web rows.
        Assert.False(CollectionChannelRules.EnabledWhenMissing(CollectionChannelSwitch.Web));
        Assert.Equal([CollectionChannelSwitch.Api, CollectionChannelSwitch.Web],
            CollectionChannelRules.Switchable.Where(c => !CollectionChannelRules.EnabledWhenMissing(c)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollectionChannelRules.EnabledWhenMissing((CollectionChannelSwitch)999));
    }

    [Fact]
    public void ChannelSwitchesCoverDomesticApiProvidersAndTheAppChannelOnly()
    {
        // Every domestic official API provider is under the API switch; Cloro, the domestic web collector and unknown ones never are.
        foreach (var definition in AnswerProviderDefinition.All.Where(d => d != AnswerProviderDefinition.Cloro))
            Assert.Equal(CollectionChannelSwitch.Api, CollectionChannelRules.SwitchChannel(definition.Provider));
        Assert.Null(CollectionChannelRules.SwitchChannel("cloro"));
        Assert.Null(CollectionChannelRules.SwitchChannel(" CLORO "));
        Assert.Null(CollectionChannelRules.SwitchChannel(MonitoringProviders.DomesticWebProvider));
        Assert.Null(CollectionChannelRules.SwitchChannel("unknown"));
        Assert.Null(CollectionChannelRules.SwitchChannel(null));
        Assert.Equal(CollectionChannelSwitch.App, CollectionChannelRules.SwitchChannel(" App_Collector "));
        Assert.Equal(CollectionChannelSwitch.Web, CollectionChannelRules.SwitchChannel(" Web_Collector "));
        Assert.Equal(CollectionChannelSwitch.Web, CollectionChannelRules.SwitchChannel(WebChannelDefinition.Provider, "android"));
        Assert.Equal([WebChannelDefinition.Provider], CollectionChannelRules.ProvidersOf(CollectionChannelSwitch.Web));
        Assert.Equal("网页采集", CollectionChannelRules.DisplayName(CollectionChannelSwitch.Web));
        Assert.Contains("网页", CollectionChannelRules.Description(CollectionChannelSwitch.Web));
        Assert.Equal(["doubao_api", "deepseek_api", "packy_qwen", "packy_glm", "packy_kimi", "packy_yuanbao"],
            CollectionChannelRules.ProvidersOf(CollectionChannelSwitch.Api));
        Assert.Equal([AppChannelDefinition.Provider], CollectionChannelRules.ProvidersOf(CollectionChannelSwitch.App));
        Assert.Empty(CollectionChannelRules.ProvidersOf((CollectionChannelSwitch)999));
        Assert.Equal(("国内 API 提问", "App 采集"),
            (CollectionChannelRules.DisplayName(CollectionChannelSwitch.Api), CollectionChannelRules.DisplayName(CollectionChannelSwitch.App)));
    }

    [Fact]
    public void RegisteredSwitchCodesParseAndUnknownOnesDoNot()
    {
        Assert.True(CollectionChannelRules.TryParseSwitchable(" API ", out var api));
        Assert.Equal(CollectionChannelSwitch.Api, api);
        Assert.True(CollectionChannelRules.TryParseSwitchable("app", out var app));
        Assert.Equal(CollectionChannelSwitch.App, app);
        Assert.True(CollectionChannelRules.TryParseSwitchable(" WEB ", out var web));
        Assert.Equal(CollectionChannelSwitch.Web, web);
        Assert.False(CollectionChannelRules.TryParseSwitchable("domestic_collector", out _));
        Assert.False(CollectionChannelRules.TryParseSwitchable("", out _));
        Assert.False(CollectionChannelRules.TryParseSwitchable(null, out _));
        Assert.Equal(["api", "app", "cloro_android", "web"], CollectionChannelRules.Switchable.Select(CollectionChannelRules.Code));
    }

    [Fact]
    public void NothingDisabledIsTheSharedNoneInstanceAndUnknownSwitchesAreIgnored()
    {
        Assert.Same(CollectionExclusion.None, CollectionExclusion.Create(null, null));
        Assert.Same(CollectionExclusion.None, CollectionExclusion.Create(ModelVisibilityRules.NoneDisabled, []));
        Assert.Same(CollectionExclusion.None, CollectionExclusion.Create(null, [(CollectionChannelSwitch)999]));
        Assert.Same(CollectionExclusion.None, CollectionExclusion.FromEngines(ModelVisibilityRules.NoneDisabled));
        Assert.True(CollectionExclusion.None.IsEmpty);
        Assert.Empty(CollectionExclusion.None.DisabledProviders);
        Assert.False(CollectionExclusion.None.IsExcluded("doubao", "doubao_api", null));
    }

    [Fact]
    public void ModelAndChannelSwitchesStack()
    {
        // API closed: domestic official API targets only; Cloro, web and App targets stay.
        Assert.True(ApiClosed.IsExcluded(DoubaoApi));
        Assert.True(ApiClosed.IsExcluded(DeepSeekApi));
        Assert.True(ApiClosed.IsExcluded("qwen", "packy_qwen"));
        Assert.False(ApiClosed.IsExcluded(ChatGpt));
        Assert.False(ApiClosed.IsExcluded("doubao", MonitoringProviders.DomesticWebProvider));
        Assert.False(ApiClosed.IsExcluded(DoubaoApp));
        Assert.False(ApiClosed.IsModelDisabled("doubao"));
        // App closed: the App channel only.
        Assert.True(AppClosed.IsExcluded(DoubaoApp));
        Assert.False(AppClosed.IsExcluded(DoubaoApi));
        Assert.False(AppClosed.IsExcluded(ChatGpt));
        Assert.Equal([AppChannelDefinition.Provider], AppClosed.DisabledProviders);
        Assert.False(AppClosed.IsExcluded("doubao", WebChannelDefinition.Provider));
        Assert.False(ApiClosed.IsExcluded("ernie", WebChannelDefinition.Provider));
        // Web closed: the web channel (web_collector) only; App, API, Cloro and the admin web_node test runs (domestic_collector) stay.
        var webClosed = CollectionExclusion.Create(null, [CollectionChannelSwitch.Web]);
        Assert.True(webClosed.IsExcluded("doubao", WebChannelDefinition.Provider));
        Assert.True(webClosed.IsChannelDisabled(" WEB_COLLECTOR "));
        Assert.False(webClosed.IsExcluded(DoubaoApp));
        Assert.False(webClosed.IsExcluded(DoubaoApi));
        Assert.False(webClosed.IsExcluded(ChatGpt));
        Assert.False(webClosed.IsExcluded("doubao", MonitoringProviders.DomesticWebProvider));
        Assert.False(webClosed.CloroAndroidDisabled);
        Assert.Equal([WebChannelDefinition.Provider], webClosed.DisabledProviders);
        // A disabled model is excluded on every channel; both switches together.
        var both = CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["chatgpt"]), [CollectionChannelSwitch.Api, (CollectionChannelSwitch)999]);
        Assert.True(both.IsExcluded(ChatGpt));
        Assert.True(both.IsExcluded(DoubaoApi));
        Assert.False(both.IsExcluded(DoubaoApp));
        Assert.Equal([CollectionChannelSwitch.Api], both.DisabledChannels);
        Assert.Same(both.DisabledEngines, both.ModelsOnly.DisabledEngines);
        Assert.Empty(both.ModelsOnly.DisabledChannels);
        Assert.Same(ApiClosed.DisabledEngines, ModelVisibilityRules.NoneDisabled);
    }

    [Fact]
    public void ExclusionWithoutAHitReturnsTheSameInstances()
    {
        IReadOnlyList<CloroVisibilityTarget> targets = [ChatGpt, DoubaoApp];
        Assert.Same(targets, CollectionChannelRules.Visible(targets, t => t.Engine, t => t.Provider, ApiClosed));
        Assert.Same(targets, CollectionChannelRules.Visible(targets, t => t.Engine, t => t.Provider, null));
        Assert.Equal([ChatGpt], CollectionChannelRules.Visible(targets, t => t.Engine, t => t.Provider, AppClosed));

        var selection = MonitoringMatrix.BuildSelection([new(Id(1)), new(Id(2), [Key(ChatGpt)])], [ChatGpt, DoubaoApp], 1);
        var hash = CollectionIdentity.SelectionHash(selection);
        Assert.Same(selection, CollectionChannelRules.WithoutExcluded(selection, null));
        Assert.Same(selection, CollectionChannelRules.WithoutExcluded(selection, CollectionExclusion.None));
        Assert.Same(selection, CollectionChannelRules.WithoutExcluded(selection, ApiClosed));
        var trim = CollectionChannelRules.Trim(selection, ApiClosed);
        Assert.Same(selection, trim.Selection);
        Assert.True(trim.SkipCode is null && trim.NoteCode is null && trim.NoteMessage is null);
        Assert.Equal(hash, CollectionIdentity.SelectionHash(trim.Selection));
    }

    [Fact]
    public void ApiClosedSlotKeepsCloroAndNotesTheSkippedChannel()
    {
        MonitoringPromptScope[] prompts = [new(Id(1)), new(Id(2), [Key(DoubaoApi)]), new(Id(3), [Key(DoubaoApi), Key(ChatGpt)])];
        var selection = MonitoringMatrix.BuildSelection(prompts, [ChatGpt, DoubaoApi], 1);
        var trim = CollectionChannelRules.Trim(selection, ApiClosed);
        Assert.Null(trim.SkipCode);
        Assert.Equal(CollectionChannelRules.TargetsSkippedCode, trim.NoteCode);
        Assert.Contains("国内 API 提问", trim.NoteMessage);
        Assert.Equal([ChatGpt], trim.Selection.Targets);
        Assert.Equal([Id(1), Id(3)], trim.Selection.PromptIds);

        // Everything in the closed channel: skipped as MONITORING_SELECTION_EMPTY, nothing reserved.
        var only = new CollectionScheduleSelection([Id(1)], [DoubaoApi, DeepSeekApi], 1);
        var skip = CollectionChannelRules.Trim(only, ApiClosed, "本次");
        Assert.Equal(ModelVisibilityRules.SelectionEmptyCode, skip.SkipCode);
        Assert.Contains("本次", skip.SkipMessage);
        Assert.Contains("国内 API 提问", skip.SkipMessage);
        Assert.Null(skip.NoteCode);
    }

    [Fact]
    public void ModelOnlyTrimIsExactlyThe057TrimAndBothTrimsMergeTheirMessages()
    {
        var disabled = ModelVisibilityRules.DisabledSet(["chatgpt"]);
        var selection = new CollectionScheduleSelection([Id(1)], [ChatGpt, DoubaoApi, DoubaoApp], 1);
        var modelOnly = CollectionChannelRules.Trim(selection, CollectionExclusion.FromEngines(disabled));
        var legacy = ModelVisibilityRules.Trim(selection, disabled);
        Assert.Equal((legacy.SkipCode, legacy.NoteCode, legacy.NoteMessage), (modelOnly.SkipCode, modelOnly.NoteCode, modelOnly.NoteMessage));
        Assert.Equal(legacy.Selection.Targets, modelOnly.Selection.Targets);

        var both = CollectionChannelRules.Trim(selection, CollectionExclusion.Create(disabled, [CollectionChannelSwitch.Api]));
        Assert.Equal(CollectionChannelRules.TargetsSkippedCode, both.NoteCode);
        Assert.StartsWith(legacy.NoteMessage!, both.NoteMessage);
        Assert.Contains("国内 API 提问", both.NoteMessage);
        Assert.Equal([DoubaoApp], both.Selection.Targets);

        // With the Cloro pool trim too, the slot keeps the Cloro code and both messages (existing merge rule).
        (string Code, string Message)? cloro = (CollectionScheduleStore.CloroTargetsSkippedCode, "cloro");
        Assert.Equal(((string Code, string Message)?)(CollectionScheduleStore.CloroTargetsSkippedCode, both.NoteMessage + "cloro"),
            CollectionScheduleStore.SlotNote(both, cloro));
        Assert.Equal(((string Code, string Message)?)(CollectionChannelRules.TargetsSkippedCode, both.NoteMessage!),
            CollectionScheduleStore.SlotNote(both, null));

        var allGone = CollectionChannelRules.Trim(new CollectionScheduleSelection([Id(1)], [ChatGpt, DoubaoApi], 1),
            CollectionExclusion.Create(disabled, [CollectionChannelSwitch.Api]));
        Assert.Equal(ModelVisibilityRules.SelectionEmptyCode, allGone.SkipCode);
        Assert.Contains("ChatGPT", allGone.SkipMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("国内 API 提问", allGone.SkipMessage);
    }

    [Fact]
    public void NewlyEnablingReportsADisabledModelBeforeAClosedChannel()
    {
        var both = CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["deepseek"]), [CollectionChannelSwitch.Api]);
        Assert.Null(CollectionChannelRules.NewlyEnabledError([], both));
        var channel = CollectionChannelRules.NewlyEnabledError([("doubao", "doubao_api", null)], both)!;
        // Was CHANNEL_DISABLED naming the channel; customers are told the platform is not available (12-23-domestic-channel-unify design 9.4).
        Assert.Equal((PlatformConfigRules.UnavailableCode, 400), (channel.Code, channel.StatusCode));
        Assert.Equal("平台（豆包）暂不可用，不能新启用。", channel.Message);
        var model = CollectionChannelRules.NewlyEnabledError([("doubao", "doubao_api", null), ("deepseek", "deepseek_api", null)], both)!;
        Assert.Equal((ModelVisibilityRules.DisabledCode, 400), (model.Code, model.StatusCode));
        Assert.Contains("DeepSeek", model.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(model.Message, ManagementStore.ModelDisabled(["deepseek"]).Message);
        Assert.Equal(PlatformConfigRules.UnavailableCode,
            CollectionChannelRules.NewlyEnabledError([("doubao", AppChannelDefinition.Provider, null)], AppClosed)!.Code);
    }

    [Fact]
    public async Task SlotCrashRetryFindsARunCreatedFromTheChannelTrimmedRequest()
    {
        var selection = new CollectionScheduleSelection([Id(1)], [ChatGpt, DoubaoApi], 1);
        var (tenant, site, schedule) = (Id(10), Id(11), Id(12));
        var trimmed = CollectionChannelRules.WithoutExcluded(selection, ApiClosed);
        var runId = Guid.NewGuid();
        var runs = DispatchProxy.Create<ICloroVisibilityStore, ModelVisibilityRulesTests.RunLookupProxy>();
        var proxy = (ModelVisibilityRulesTests.RunLookupProxy)(object)runs;
        proxy.Committed = CollectionScheduleStore.SlotRunCommand(tenant, site, schedule, PromptMonitoringIdentity.ScheduleName, "20261202-0901", trimmed);
        proxy.RunId = runId;
        var full = CollectionScheduleStore.SlotRunCommand(tenant, site, schedule, PromptMonitoringIdentity.ScheduleName, "20261202-0901", selection);
        var keys = trimmed.Targets.Select(CollectionIdentity.TargetKey).ToHashSet();
        var recovered = await CollectionScheduleStore.FindSlotRunAsync(runs, full, selection, () => Task.FromResult(keys), default);
        Assert.Equal(runId, recovered?.RunId);
        // Missing run-engine evidence cannot validate a different request hash.
        await Assert.ThrowsAsync<CollectorStoreException>(() => CollectionScheduleStore.FindSlotRunAsync(runs, full, selection,
            () => Task.FromResult(new HashSet<string>()), default));
    }

    [Fact]
    public void SnapshotFilterOmitsExcludedChannelsWhenNothingIsClosed()
    {
        var filter = AnalyticsQueryStore.NormalizeFilter(new AnalyticsFilterRequest(), "Asia/Shanghai",
            new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        var before = JsonSerializer.Serialize(filter);
        Assert.Same(filter, AnalyticsQueryStore.WithExclusion(filter, CollectionExclusion.None));
        Assert.Same(filter, AnalyticsQueryStore.WithExcludedChannels(filter, []));
        var json = JsonSerializer.Serialize(AnalyticsQueryStore.WithExclusion(filter, CollectionExclusion.None));
        Assert.Equal(before, json);
        Assert.DoesNotContain("ExcludedChannels", json);
        Assert.Null(JsonSerializer.Deserialize<AnalyticsFilter>(json)!.ExcludedChannels);

        var frozen = AnalyticsQueryStore.WithExclusion(filter,
            CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["ernie"]), [CollectionChannelSwitch.App, CollectionChannelSwitch.Api]));
        Assert.Equal(["ernie"], frozen.ExcludedEngines);
        Assert.Equal(["api", "app"], frozen.ExcludedChannels);
        Assert.Equal(["api", "app"], JsonSerializer.Deserialize<AnalyticsFilter>(JsonSerializer.Serialize(frozen))!.ExcludedChannels);
        // Only the channel: the engine list stays out of the JSON.
        Assert.DoesNotContain("ExcludedEngines", JsonSerializer.Serialize(AnalyticsQueryStore.WithExclusion(filter, ApiClosed)));
    }

    [Fact]
    public void MetricFactsDropTheClosedChannelButNeverCloroOrWeb()
    {
        var filter = AnalyticsQueryStore.NormalizeFilter(new AnalyticsFilterRequest(), "Asia/Shanghai",
            new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        IReadOnlyList<AnalyticsCheckFact> facts =
            [Fact("cloro", "chatgpt"), Fact("doubao_api", "doubao"), Fact("domestic_collector", "doubao"), Fact(AppChannelDefinition.Provider, "doubao")];
        Assert.Same(facts, AnalyticsQueryStore.Exclude(facts, filter));
        var api = AnalyticsQueryStore.WithExclusion(filter, ApiClosed);
        Assert.Equal(["cloro", "domestic_collector", AppChannelDefinition.Provider], AnalyticsQueryStore.Exclude(facts, api).Select(f => f.Provider));
        Assert.True(AnalyticsQueryStore.IsExcluded(facts[1], api));
        Assert.False(AnalyticsQueryStore.IsExcluded(facts[0], api));
        Assert.False(AnalyticsQueryStore.IsExcluded(facts[1], filter));
        var app = AnalyticsQueryStore.WithExclusion(filter, AppClosed);
        Assert.Equal(["cloro", "doubao_api", "domestic_collector"], AnalyticsQueryStore.Exclude(facts, app).Select(f => f.Provider));
        // Nothing of the closed channel in the population: the same list instance.
        IReadOnlyList<AnalyticsCheckFact> cloroOnly = [facts[0]];
        Assert.Same(cloroOnly, AnalyticsQueryStore.Exclude(cloroOnly, api));
    }

    // 审计 m5：文章监控的分子（引用到本品牌文章的回答）与分母（快照的 EligibleChecks，走 AnalyticsQueryStore 的指标事实）
    // 对停用模型（057）和关闭渠道（060，含 cloro_android）使用同一口径：被排除的回答同时离开分子与分母。
    [Fact]
    public void ArticleMonitoringNumeratorDropsTheSameAnswersAsTheDenominator()
    {
        // The article monitoring snapshot request (ArticleMonitoringQuery.PrepareSnapshotAsync): every source.
        var filter = AnalyticsQueryStore.NormalizeFilter(new AnalyticsFilterRequest(Providers: [], CaptureModes: [],
            EvidenceClasses: [], AggregationMode: "observed"), "Asia/Shanghai", new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        IReadOnlyList<AnalyticsCheckFact> facts =
        [
            Fact("cloro", "google-ai-mode"), Fact("cloro", "google-ai-mode") with { Device = "android" },
            Fact("deepseek_api", "deepseek"), Fact("doubao_api", "doubao"), Fact("domestic_collector", "doubao"),
            Fact(AppChannelDefinition.Provider, "doubao"),
        ];
        var cases = new (AnalyticsFilter Filter, string[] Dropped)[]
        {
            (filter, []),
            (AnalyticsQueryStore.WithExclusion(filter, CollectionExclusion.Create(ModelVisibilityRules.DisabledSet(["deepseek"]), [])),
                ["deepseek_api|deepseek|"]),
            (AnalyticsQueryStore.WithExclusion(filter, ApiClosed), ["deepseek_api|deepseek|", "doubao_api|doubao|"]),
            (AnalyticsQueryStore.WithExclusion(filter, AppClosed), [$"{AppChannelDefinition.Provider}|doubao|"]),
            (AnalyticsQueryStore.WithExclusion(filter, CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid])),
                ["cloro|google-ai-mode|android"]),
            // A device-filtered snapshot combined with the closed Android channel leaves nothing in either population.
            (AnalyticsQueryStore.WithExclusion(filter with { Devices = ["android"] },
                CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid])),
                facts.Select(f => $"{f.Provider}|{f.Engine}|{f.Device}").ToArray()),
        };
        foreach (var (frozen, dropped) in cases)
        {
            var denominator = AnalyticsQueryStore.Exclude(facts, frozen).Where(f => AnalyticsQueryStore.MatchesFilter(f, frozen)).ToArray();
            var numerator = facts.Where(f => ArticleMonitoringQuery.CountsTowardMetrics(f.Provider, f.Engine, f.Device, frozen)).ToArray();
            Assert.Equal(denominator, numerator);
            Assert.Equal(dropped, facts.Except(numerator).Select(f => $"{f.Provider}|{f.Engine}|{f.Device}").ToArray());
        }
    }

    private static AnalyticsCheckFact Fact(string provider, string engine) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, 1,
        DateTimeOffset.UtcNow, "succeeded", true, "completed", false, false, false, [], provider, engine, "CN", "zh-CN",
        "api", "api_response", [], null, "prompt");
}
