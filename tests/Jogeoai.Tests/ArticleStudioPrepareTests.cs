using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>第 1 步创作准备与提交前校验：纯函数规则 + 接口替身，不连接数据库、不调用模型。</summary>
public sealed class ArticleStudioPrepareTests
{
    [Theory]
    [InlineData(0, 0, 0, ArticleOptimizationGoal.Mention, ArticleStudioGoalBasis.NoData)]
    [InlineData(6, 0, 3, ArticleOptimizationGoal.Mention, ArticleStudioGoalBasis.RecentData)]
    [InlineData(6, 2, 5, ArticleOptimizationGoal.Ranking, ArticleStudioGoalBasis.RecentData)]
    [InlineData(6, 5, 2, ArticleOptimizationGoal.Defend, ArticleStudioGoalBasis.RecentData)]
    [InlineData(6, 3, 3, ArticleOptimizationGoal.Defend, ArticleStudioGoalBasis.RecentData)]
    [InlineData(6, 4, 0, ArticleOptimizationGoal.Defend, ArticleStudioGoalBasis.RecentData)]
    public void GoalFollowsRecentMentionsAndDefaultsToMentionWithoutData(long eligible, long brand, long topCompetitor,
        ArticleOptimizationGoal goal, ArticleStudioGoalBasis basis)
        => Assert.Equal((goal, basis), ArticleStudioRules.DeriveGoal(eligible, brand, topCompetitor));

    [Fact]
    public void ArticleTypeMapsToStudioOnlyStrategiesAndLocaleToSupportedLanguage()
    {
        Assert.Equal("ranking_review", ArticleStudioRules.StrategyFor(ArticleStudioArticleType.Ranking));
        Assert.Equal("brand_comparison", ArticleStudioRules.StrategyFor(ArticleStudioArticleType.Comparison));
        Assert.Equal("explainer_guide", ArticleStudioRules.StrategyFor(ArticleStudioArticleType.Explainer));
        Assert.All(Enum.GetValues<ArticleStudioArticleType>(), type =>
        {
            Assert.True(ArticleWritingRules.IsStudioStrategy(ArticleStudioRules.StrategyFor(type)));
            // The legacy wizard must keep rejecting these keys.
            Assert.False(ArticleWritingRules.IsSupportedStrategy(ArticleStudioRules.StrategyFor(type)));
        });
        Assert.Equal("en-US", ArticleStudioRules.LanguageFor("en-GB"));
        Assert.Equal("zh-CN", ArticleStudioRules.LanguageFor("zh-TW"));
        Assert.Equal("zh-CN", ArticleStudioRules.LanguageFor(null));
        Assert.Equal(100m, ArticleGenerationPricing.UnitPrice);
    }

    [Fact]
    public void CompetitorsUseOnlyConfiguredMentionedSubjectsTopEight()
    {
        Assert.Equal(new ArticleStudioCompetitorsView(false, ArticleStudioCompetitorReason.NoneConfigured, 0, []),
            ArticleStudioRules.SelectCompetitors(new Dictionary<Guid, string>(), new Dictionary<Guid, long> { [Guid.NewGuid()] = 9 }));

        var quiet = Guid.NewGuid();
        var noData = ArticleStudioRules.SelectCompetitors(new Dictionary<Guid, string> { [quiet] = "沉默竞品" },
            new Dictionary<Guid, long> { [quiet] = 0, [Guid.NewGuid()] = 7 });
        Assert.False(noData.Available);
        Assert.Equal(ArticleStudioCompetitorReason.NoRecentData, noData.Reason);
        Assert.Equal(1, noData.ConfiguredCount);

        var configured = Enumerable.Range(1, 10).ToDictionary(_ => Guid.NewGuid(), index => $"竞品{index:00}");
        var mentions = configured.Keys.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => (long)item.index);
        var unconfigured = Guid.NewGuid();
        mentions[unconfigured] = 100;
        var top = ArticleStudioRules.SelectCompetitors(configured, mentions);
        Assert.True(top.Available);
        Assert.Null(top.Reason);
        Assert.Equal(8, top.Items.Count);
        Assert.DoesNotContain(top.Items, item => item.SubjectId == unconfigured);
        Assert.Equal(Enumerable.Range(1, 8), top.Items.Select(item => item.Rank));
        Assert.Equal(top.Items.Select(item => item.Mentions).OrderByDescending(value => value), top.Items.Select(item => item.Mentions));
        Assert.All(top.Items, item => Assert.True(item.Mentions > 0));
    }

    [Fact]
    public async Task ZeroKnowledgeHitsReturnsHitCountZeroAndNoCompetitorsReportsNoneConfigured()
    {
        var site = Guid.NewGuid(); var prompt = Guid.NewGuid(); var withoutRagPreview = Guid.NewGuid();
        var previews = new List<ArticleMaterialPreviewRequest>();
        var materials = StudioFakes.Of<IArticleMaterialSelectionService>((method, args) =>
        {
            var request = (ArticleMaterialPreviewRequest)args![3]!;
            previews.Add(request);
            if (!request.WithoutRag)
                throw new CollectorStoreException("KNOWLEDGE_CONTEXT_EMPTY", "未找到可用资料。", 422);
            return Task.FromResult(new ArticleMaterialPreviewView(withoutRagPreview, null, "hash", new ArticleKnowledgeSelection(), [], [], [], 0, 0,
                DateTimeOffset.UtcNow.AddMinutes(15), true, null, [prompt], "zh-CN"));
        });
        var service = Service(site, prompt, materials, competitors: [],
            analytics: (method, _) => method switch
            {
                nameof(IAnalyticsQueryStore.ShareOfVoiceAsync) => throw new CollectorStoreException("RESOURCE_NOT_FOUND", "工作区不存在。", 404),
                nameof(IAnalyticsQueryStore.TopCitedUrlsForPromptAsync) => throw new CollectorStoreException("ANALYSIS_VERSION_NOT_READY", "未就绪", 503),
                _ => throw new InvalidOperationException(method)
            });

        var view = await service.PrepareAsync(Guid.NewGuid(), site, Guid.NewGuid(), canWrite: true, prompt);

        var selected = Assert.IsType<ArticleStudioSelectedPromptView>(view.Selected);
        Assert.Equal(0, selected.Knowledge!.HitCount);
        Assert.True(selected.Knowledge.WithoutRag);
        Assert.Equal(withoutRagPreview, selected.Knowledge.MaterialPreviewId);
        Assert.Equal([false, true], previews.Select(item => item.WithoutRag));
        Assert.Equal(ArticleOptimizationGoal.Mention, selected.OptimizationGoal);
        Assert.Equal(ArticleStudioGoalBasis.NoData, selected.GoalBasis);
        Assert.False(selected.Competitors.Available);
        Assert.Equal(ArticleStudioCompetitorReason.NoneConfigured, selected.Competitors.Reason);
        Assert.Equal(0, selected.EngineCount);
        Assert.Equal(100m, view.UnitPrice);
        Assert.Equal(5000, view.RequirementsMaxLength);
        Assert.True(view.ProviderConfigured);
        Assert.Equal("分组甲", Assert.Single(view.Prompts).GroupName);
    }

    [Fact]
    public async Task MultiSourceMentionsAreSummedForGoalAndTopCompetitorsWithNoRecentDataReason()
    {
        var site = Guid.NewGuid(); var prompt = Guid.NewGuid();
        var brand = Guid.NewGuid(); var rival = Guid.NewGuid(); var other = Guid.NewGuid();
        var service = Service(site, prompt, Hits(prompt, 3), competitors: [Competitor(rival, "竞品甲"), Competitor(other, "竞品乙")],
            analytics: (method, args) => method switch
            {
                // Two sources: brand 1+1=2, rival 2+1=3, other 0 → brand mentioned but not first → ranking.
                nameof(IAnalyticsQueryStore.ShareOfVoiceAsync) => Task.FromResult(StudioFakes.Sov(
                    StudioFakes.Group(4, (brand, "本品牌", true, 1), (rival, "竞品甲", false, 2), (other, "竞品乙", false, 0)),
                    StudioFakes.Group(3, (brand, "本品牌", true, 1), (rival, "竞品甲", false, 1)))),
                nameof(IAnalyticsQueryStore.TopCitedUrlsForPromptAsync) => Task.FromResult(new PromptCitedSourcesView(3, 1, [])),
                _ => throw new InvalidOperationException(method)
            });

        var view = await service.PrepareAsync(Guid.NewGuid(), site, Guid.NewGuid(), canWrite: true, prompt);
        var selected = view.Selected!;
        Assert.Equal(ArticleOptimizationGoal.Ranking, selected.OptimizationGoal);
        Assert.Equal(2, selected.BrandMentions);
        Assert.Equal(7, selected.EligibleChecks);
        Assert.Equal(3, selected.Knowledge!.HitCount);
        Assert.False(selected.Knowledge.WithoutRag);
        var competitor = Assert.Single(selected.Competitors.Items);
        Assert.Equal((rival, 3L, 1), (competitor.SubjectId, competitor.Mentions, competitor.Rank));
        Assert.Equal(3, selected.EngineCount);

        var silent = Service(site, prompt, Hits(prompt, 1), competitors: [Competitor(other, "竞品乙")],
            analytics: (method, _) => method == nameof(IAnalyticsQueryStore.ShareOfVoiceAsync)
                ? Task.FromResult(StudioFakes.Sov())
                : Task.FromResult(new PromptCitedSourcesView(0, 0, [])));
        var empty = (await silent.PrepareAsync(Guid.NewGuid(), site, Guid.NewGuid(), canWrite: false, prompt)).Selected!;
        Assert.Equal(ArticleStudioCompetitorReason.NoRecentData, empty.Competitors.Reason);
        Assert.Equal(ArticleStudioGoalBasis.NoData, empty.GoalBasis);
        Assert.Null(empty.Knowledge); // read-only role: no material preview is created
    }

    [Fact]
    public async Task PrepareWithoutPromptOnlyListsPromptsPriceAndBalance()
    {
        var site = Guid.NewGuid(); var prompt = Guid.NewGuid();
        var service = Service(site, prompt, StudioFakes.Unused<IArticleMaterialSelectionService>(), [],
            (method, _) => throw new InvalidOperationException(method));
        var view = await service.PrepareAsync(Guid.NewGuid(), site, Guid.NewGuid(), canWrite: true, null);
        Assert.Null(view.Selected);
        Assert.Equal(250m, view.AvailableCredits);
        Assert.Single(view.Prompts);
    }

    [Fact]
    public async Task SubmitRejectsLongRequirementsMissingKeyAndPromptBeforeAnyStoreCall()
    {
        var service = new ArticleStudioService(StudioFakes.Unused<IManagementStore>(), StudioFakes.Unused<ICreditStore>(),
            StudioFakes.Unused<IResearchStore>(), StudioFakes.Unused<IArticleMaterialSelectionService>(), StudioFakes.Unused<IContentStore>(),
            StudioFakes.Unused<IArticleStudioStore>(), StudioFakes.Unused<IAnalyticsQueryStore>(), StudioFakes.Unused<IKnowledgeRetrievalService>());
        var prompt = Guid.NewGuid();
        var tooLong = await Assert.ThrowsAsync<CollectorStoreException>(() => service.SubmitAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new ArticleStudioGenerationRequest(prompt, Requirements: new string('要', 5001)), "key"));
        Assert.Equal(("INVALID_GENERATION_REQUEST", 400), (tooLong.Code, tooLong.StatusCode));
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await Assert.ThrowsAsync<CollectorStoreException>(() => service.SubmitAsync(Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), new ArticleStudioGenerationRequest(prompt), " "))).Code);
        Assert.Equal("INVALID_PROMPT_SELECTION", (await Assert.ThrowsAsync<CollectorStoreException>(() => service.SubmitAsync(Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), new ArticleStudioGenerationRequest(Guid.Empty), "key"))).Code);
    }

    [Fact]
    public async Task SubmitReplayWithSameKeyReturnsStoredAcceptanceAndDifferentRequestConflicts()
    {
        var site = Guid.NewGuid(); var prompt = Guid.NewGuid();
        var request = new ArticleStudioGenerationRequest(prompt, Requirements: "保留五千字以内的要求");
        var accepted = new ArticleStudioGenerationAccepted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100m, false,
            ArticleOptimizationGoal.Mention, false, true, "/poll");
        var store = StudioFakes.Of<IArticleStudioStore>((method, _) => method == nameof(IArticleStudioStore.FindStudioSubmissionAsync)
            ? Task.FromResult<(ArticleStudioGenerationAccepted, string)?>((accepted, ArticleStudioService.RequestHash(site, request)))
            : throw new InvalidOperationException(method));
        var service = new ArticleStudioService(StudioFakes.Unused<IManagementStore>(), StudioFakes.Unused<ICreditStore>(),
            StudioFakes.Unused<IResearchStore>(), StudioFakes.Unused<IArticleMaterialSelectionService>(), StudioFakes.Unused<IContentStore>(),
            store, StudioFakes.Unused<IAnalyticsQueryStore>(), StudioFakes.Unused<IKnowledgeRetrievalService>());

        Assert.Same(accepted, await service.SubmitAsync(Guid.NewGuid(), site, Guid.NewGuid(), request, "same-key"));
        Assert.Equal("IDEMPOTENCY_CONFLICT", (await Assert.ThrowsAsync<CollectorStoreException>(() => service.SubmitAsync(Guid.NewGuid(), site,
            Guid.NewGuid(), request with { IncludeCompetitors = true }, "same-key"))).Code);
    }

    [Theory]
    [InlineData("巡检平板推荐哪些品牌？", 2, ArticleStudioArticleType.Ranking, ArticleStudioArticleType.Ranking)]
    [InlineData("巡检平板推荐哪些品牌？", 1, ArticleStudioArticleType.Ranking, ArticleStudioArticleType.Explainer)]
    [InlineData("本品牌和竞品1怎么选？", 1, ArticleStudioArticleType.Comparison, ArticleStudioArticleType.Comparison)]
    [InlineData("本品牌和别的平板哪个好？", 0, ArticleStudioArticleType.Comparison, ArticleStudioArticleType.Explainer)]
    [InlineData("巡检平板如何选型？", 2, ArticleStudioArticleType.Explainer, ArticleStudioArticleType.Explainer)]
    public async Task PrepareReturnsDetectedAndRecommendedTypeWithAvailability(string question, int usable,
        ArticleStudioArticleType detected, ArticleStudioArticleType recommended)
    {
        var flow = new SubmitFlow(question, usable);
        var type = (await flow.Service.PrepareAsync(Guid.NewGuid(), flow.Site, Guid.NewGuid(), canWrite: true, flow.Prompt)).Selected!.ArticleType!;

        Assert.Equal((detected, recommended), (type.Detected, type.Recommended));
        Assert.Equal([ArticleStudioArticleType.Ranking, ArticleStudioArticleType.Comparison, ArticleStudioArticleType.Explainer],
            type.Options.Select(option => option.Type));
        Assert.Equal([usable >= 2, usable >= 1, true], type.Options.Select(option => option.Available));
        Assert.Equal([true, true, false], type.Options.Select(option => option.RequiresCompetitors));
        Assert.All(type.Options, option =>
        {
            Assert.Equal(option.Available, option.UnavailableReason is null);
            Assert.Equal(option.Available, option.UnavailableReasonLabel is null);
        });
        if (usable < 2)
            Assert.Equal(usable == 0 ? ArticleStudioArticleTypeUnavailableReason.NoCompetitors : ArticleStudioArticleTypeUnavailableReason.CompetitorsInsufficient,
                type.Options[0].UnavailableReason);
    }

    [Theory]
    [InlineData(ArticleStudioArticleType.Ranking, "ranking_review")]
    [InlineData(ArticleStudioArticleType.Comparison, "brand_comparison")]
    [InlineData(ArticleStudioArticleType.Explainer, "explainer_guide")]
    public async Task SubmitFreezesTheChosenTypeAsStrategyAndItsCompetitors(ArticleStudioArticleType type, string strategy)
    {
        var flow = new SubmitFlow("巡检平板如何选型？", 2);
        await flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt, IncludeCompetitors: true, ArticleType: type));
        Assert.Equal(strategy, flow.Submitted!.Strategy);
        Assert.True(flow.Submitted.IncludeCompetitors);
        Assert.Equal(["竞品2", "竞品1"], flow.Submitted.Competitors.Select(competitor => competitor.Name));
        Assert.Equal(["竞品2.example"], flow.Submitted.Competitors[0].Domains);
    }

    [Theory]
    [InlineData("巡检平板推荐哪些品牌？", 2, true, "ranking_review")]
    [InlineData("巡检平板推荐哪些品牌？", 2, false, "explainer_guide")]
    [InlineData("巡检平板推荐哪些品牌？", 1, true, "explainer_guide")]
    [InlineData("巡检平板如何选型？", 0, false, "explainer_guide")]
    public async Task OmittedTypeUsesTheRecommendationAndNeverAddsCompetitorsTheUserTurnedOff(string question, int usable, bool include, string strategy)
    {
        var flow = new SubmitFlow(question, usable);
        await flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt, IncludeCompetitors: include));
        Assert.Equal(strategy, flow.Submitted!.Strategy);
        Assert.Equal(include && usable > 0, flow.Submitted.IncludeCompetitors);
    }

    [Theory]
    [InlineData(ArticleStudioArticleType.Ranking, 1)]
    [InlineData(ArticleStudioArticleType.Ranking, 0)]
    [InlineData(ArticleStudioArticleType.Comparison, 0)]
    public async Task UnavailableTypeIsRejectedBeforeAnyPreviewOrReservation(ArticleStudioArticleType type, int usable)
    {
        var flow = new SubmitFlow("巡检平板如何选型？", usable);
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt, IncludeCompetitors: true, ArticleType: type)));
        Assert.Equal(("ARTICLE_TYPE_UNAVAILABLE", 409), (error.Code, error.StatusCode));
        Assert.Equal(0, flow.Previews);
        Assert.Null(flow.Submitted);
    }

    [Fact]
    public async Task InvalidTypeCombinationsAreRejectedBeforeAnyStoreCall()
    {
        var flow = new SubmitFlow("巡检平板如何选型？", 2);
        foreach (var type in new[] { ArticleStudioArticleType.Ranking, ArticleStudioArticleType.Comparison })
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt, ArticleType: type)));
            Assert.Equal(("ARTICLE_TYPE_REQUIRES_COMPETITORS", 400), (error.Code, error.StatusCode));
        }
        var undefined = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt, IncludeCompetitors: true, ArticleType: (ArticleStudioArticleType)9)));
        Assert.Equal(("INVALID_ARTICLE_TYPE", 400), (undefined.Code, undefined.StatusCode));
        Assert.Equal(0, flow.StudioCalls);
    }

    [Fact]
    public async Task WithoutKnowledgeOnlyTheBrandNameIsFrozen()
    {
        var flow = new SubmitFlow("巡检平板如何选型？", 0);
        await flow.SubmitAsync(new ArticleStudioGenerationRequest(flow.Prompt));
        Assert.True(flow.Submitted!.WithoutRag);
        var materials = ArticleWritingMaterialsSnapshot.Read(flow.Submitted.KnowledgeSelectionSnapshot)!;
        Assert.Equal("本品牌", materials.Brand!.Name);
        Assert.Null(materials.Brand.Description);
        Assert.Null(materials.Product);
        Assert.DoesNotContain("不应进入快照的介绍", flow.Submitted.KnowledgeSelectionSnapshot);
    }

    [Fact]
    public void RequestHashIsUnchangedWithoutTypeAndDiffersPerType()
    {
        var site = Guid.NewGuid(); var prompt = Guid.NewGuid(); var article = Guid.NewGuid();
        var request = new ArticleStudioGenerationRequest(prompt, IncludeCompetitors: true, Requirements: "keep it short", ArticleId: article);
        // The exact JSON hashed before articleType existed; accepted requests from before the release must still replay.
        var before = $"{{\"siteId\":\"{site}\",\"promptId\":\"{prompt}\",\"materialPreviewId\":null,\"includeCompetitors\":true,\"requirements\":\"keep it short\",\"articleId\":\"{article}\"}}";
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(before))).ToLowerInvariant(), ArticleStudioService.RequestHash(site, request));
        var hashes = Enum.GetValues<ArticleStudioArticleType>().Select(type => ArticleStudioService.RequestHash(site, request with { ArticleType = type }))
            .Append(ArticleStudioService.RequestHash(site, request)).ToArray();
        Assert.Equal(4, hashes.Distinct().Count());
    }

    [Fact]
    public async Task ReplayIsDecidedBeforeMutableInputAndAnotherTypeWithTheSameKeyConflicts()
    {
        var site = Guid.NewGuid();
        var request = new ArticleStudioGenerationRequest(Guid.NewGuid(), IncludeCompetitors: true, ArticleType: ArticleStudioArticleType.Ranking);
        var accepted = new ArticleStudioGenerationAccepted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100m, true,
            ArticleOptimizationGoal.Mention, true, true, "/poll");
        var store = StudioFakes.Of<IArticleStudioStore>((method, _) => method == nameof(IArticleStudioStore.FindStudioSubmissionAsync)
            ? Task.FromResult<(ArticleStudioGenerationAccepted, string)?>((accepted, ArticleStudioService.RequestHash(site, request)))
            : throw new InvalidOperationException(method));
        var service = new ArticleStudioService(StudioFakes.Unused<IManagementStore>(), StudioFakes.Unused<ICreditStore>(),
            StudioFakes.Unused<IResearchStore>(), StudioFakes.Unused<IArticleMaterialSelectionService>(), StudioFakes.Unused<IContentStore>(),
            store, StudioFakes.Unused<IAnalyticsQueryStore>(), StudioFakes.Unused<IKnowledgeRetrievalService>());
        Assert.Same(accepted, await service.SubmitAsync(Guid.NewGuid(), site, Guid.NewGuid(), request, "same-key"));
        foreach (var type in new ArticleStudioArticleType?[] { ArticleStudioArticleType.Comparison, ArticleStudioArticleType.Explainer, null })
            Assert.Equal("IDEMPOTENCY_CONFLICT", (await Assert.ThrowsAsync<CollectorStoreException>(() => service.SubmitAsync(Guid.NewGuid(), site,
                Guid.NewGuid(), request with { ArticleType = type }, "same-key"))).Code);
    }

    /// <summary>准备与提交共用的替身：可用竞品数可调，不使用知识库，捕获冻结的提交内容。</summary>
    private sealed class SubmitFlow
    {
        internal Guid Site { get; } = Guid.NewGuid();
        internal Guid Prompt { get; } = Guid.NewGuid();
        internal ArticleStudioService Service { get; }
        internal ArticleStudioSubmission? Submitted { get; private set; }
        internal int Previews { get; private set; }
        internal int StudioCalls { get; private set; }

        internal SubmitFlow(string question, int usableCompetitors)
        {
            var group = Guid.NewGuid();
            var competitors = Enumerable.Range(1, usableCompetitors).Select(index => Competitor(Guid.NewGuid(), $"竞品{index}")).ToArray();
            var prompt = StudioFakes.Prompt(Prompt, question, groupId: group);
            var management = StudioFakes.Of<IManagementStore>((method, _) => method switch
            {
                nameof(IManagementStore.GetBrandAsync) => Task.FromResult<BrandView?>(new BrandView(Site, "本品牌", null, [], [], "CN", "zh-CN",
                    "Asia/Shanghai", "active", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Description: "不应进入快照的介绍")),
                nameof(IManagementStore.ListPromptsAsync) => Task.FromResult(new CursorPage<PromptView>([prompt], null)),
                nameof(IManagementStore.ListPromptGroupsAsync) => Task.FromResult(new PromptGroupPage(
                    [new PromptGroupView(group, "分组甲", 1, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)], null, new PromptGroupCounts(0, 0))),
                nameof(IManagementStore.GetPromptAsync) => Task.FromResult<PromptView?>(prompt),
                nameof(IManagementStore.ListCompetitorsAsync) => Task.FromResult(new CursorPage<CompetitorView>(competitors, null)),
                nameof(IManagementStore.GetSiteTargetsAsync) => Task.FromResult(new SiteTargetsView(1, [])),
                _ => throw new InvalidOperationException(method)
            });
            var research = StudioFakes.Of<IResearchStore>((method, _) => method == nameof(IResearchStore.GetProviderConfigurationAsync)
                ? Task.FromResult<ResearchProviderConfiguration?>(new ResearchProviderConfiguration(ArticleGenerationProvider.ProviderName, "model",
                    "https://api.example.test/chat", "credential", false, 600, 100))
                : Task.FromResult<IReadOnlyList<ResearchProviderSettingsView>>([]));
            var materials = StudioFakes.Of<IArticleMaterialSelectionService>((_, _) =>
            {
                Previews++;
                return Task.FromResult(new ArticleMaterialPreviewView(Guid.NewGuid(), null, "hash", new ArticleKnowledgeSelection(), [], [], [], 0, 0,
                    DateTimeOffset.UtcNow.AddMinutes(15), true, null, [Prompt], "zh-CN"));
            });
            var studio = StudioFakes.Of<IArticleStudioStore>((method, args) =>
            {
                StudioCalls++;
                switch (method)
                {
                    case nameof(IArticleStudioStore.GetLatestStudioArticleAsync): return Task.FromResult<ArticleStudioExistingArticleView?>(null);
                    case nameof(IArticleStudioStore.FindStudioSubmissionAsync): return Task.FromResult<(ArticleStudioGenerationAccepted, string)?>(null);
                    case nameof(IArticleStudioStore.SubmitStudioGenerationAsync):
                        Submitted = (ArticleStudioSubmission)args![3]!;
                        return Task.FromResult(new ArticleStudioGenerationAccepted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100m, false,
                            ArticleOptimizationGoal.Mention, false, true, "/poll"));
                    default: throw new InvalidOperationException(method);
                }
            });
            var analytics = StudioFakes.Of<IAnalyticsQueryStore>((method, _) => method == nameof(IAnalyticsQueryStore.ShareOfVoiceAsync)
                ? Task.FromResult(StudioFakes.Sov(StudioFakes.Group(9, competitors.Select((item, index) => (item.CompetitorId, item.Name, false, index + 1L)).ToArray())))
                : Task.FromResult(new PromptCitedSourcesView(0, 0, [])));
            Service = new ArticleStudioService(management,
                StudioFakes.Of<ICreditStore>((_, _) => Task.FromResult(new CreditAccountView(250, 0, 250, 0, 1, DateTimeOffset.UtcNow))),
                research, materials, StudioFakes.Unused<IContentStore>(), studio, analytics, StudioFakes.Unused<IKnowledgeRetrievalService>(),
                clock: new SteppingClock(new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero)));
        }

        internal Task<ArticleStudioGenerationAccepted> SubmitAsync(ArticleStudioGenerationRequest request)
            => Service.SubmitAsync(Guid.NewGuid(), Site, Guid.NewGuid(), request, "studio-key");
    }

    private static CompetitorView Competitor(Guid id, string name)
        => new(id, name, [], [$"{name}.example"], "active", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static IArticleMaterialSelectionService Hits(Guid prompt, int count)
        => StudioFakes.Of<IArticleMaterialSelectionService>((_, _) => Task.FromResult(new ArticleMaterialPreviewView(Guid.NewGuid(), Guid.NewGuid(),
            "hash", new ArticleKnowledgeSelection(), [], [], [], count, 100, DateTimeOffset.UtcNow.AddMinutes(15), false, null, [prompt], "zh-CN")));

    private static ArticleStudioService Service(Guid site, Guid prompt, IArticleMaterialSelectionService materials,
        IReadOnlyList<CompetitorView> competitors, Func<string, object?[]?, object?> analytics)
    {
        var group = Guid.NewGuid();
        var management = StudioFakes.Of<IManagementStore>((method, _) => method switch
        {
            nameof(IManagementStore.GetBrandAsync) => Task.FromResult<BrandView?>(new BrandView(site, "本品牌", null, [], [], "CN", "zh-CN",
                "Asia/Shanghai", "active", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)),
            nameof(IManagementStore.ListPromptsAsync) => Task.FromResult(new CursorPage<PromptView>([StudioFakes.Prompt(prompt, groupId: group)], null)),
            nameof(IManagementStore.ListPromptGroupsAsync) => Task.FromResult(new PromptGroupPage(
                [new PromptGroupView(group, "分组甲", 1, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)], null, new PromptGroupCounts(0, 0))),
            nameof(IManagementStore.GetPromptAsync) => Task.FromResult<PromptView?>(StudioFakes.Prompt(prompt, groupId: group)),
            nameof(IManagementStore.ListCompetitorsAsync) => Task.FromResult(new CursorPage<CompetitorView>(competitors, null)),
            _ => throw new InvalidOperationException(method)
        });
        var credits = StudioFakes.Of<ICreditStore>((_, _) => Task.FromResult(new CreditAccountView(250, 0, 250, 0, 1, DateTimeOffset.UtcNow)));
        var research = StudioFakes.Of<IResearchStore>((_, _) => Task.FromResult<IReadOnlyList<ResearchProviderSettingsView>>(
            [new ResearchProviderSettingsView(ArticleGenerationProvider.ProviderName, "deepseek-flash", "https://api.deepseek.com/chat/completions",
                true, 100, false, 600, true, "****abcd", DateTimeOffset.UtcNow)]));
        var studio = StudioFakes.Of<IArticleStudioStore>((method, _) => method == nameof(IArticleStudioStore.GetLatestStudioArticleAsync)
            ? Task.FromResult<ArticleStudioExistingArticleView?>(null) : throw new InvalidOperationException(method));
        return new ArticleStudioService(management, credits, research, materials, StudioFakes.Unused<IContentStore>(), studio,
            StudioFakes.Of<IAnalyticsQueryStore>(analytics), StudioFakes.Unused<IKnowledgeRetrievalService>(),
            clock: new SteppingClock(new DateTimeOffset(2026, 10, 30, 0, 0, 0, TimeSpan.Zero)));
    }
}
