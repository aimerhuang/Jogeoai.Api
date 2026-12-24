using Jogeoai.Domain;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 同一平台由官方接口、App、网页端与旧桌面网页采到的回答合成一个数（12-23-domestic-channel-unify PRD AC2 / D4，design 9.1）：
/// 每个报表入口给出的回答数相同，并与按平台下钻到的回答记录条数一致。
/// </summary>
public sealed partial class AppAnalyticsSqlTests
{
    [AppChannelMySqlFact]
    public Task EveryReaderCountsTheAnswersOfAPlatformOnceWhateverCollectedThem() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var (t, s, a) = (w.Tenant, w.Site, w.Analytics);
        var (user, owner) = await SeedUsersAsync(w.Cs, t);
        try
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-30);
            var shared = "https://shared-source.test/page";
            // Four answers of doubao on one question, one per way of collecting; the brand is in the first and the third. One foreign answer.
            (string Provider, string Mode, string Evidence)[] ways =
                [("doubao_api", "api", "api_response"), ("app_collector", "app", "observed_surface"), ("web_collector", "scraped", "observed_surface"), ("domestic_collector", "scraped", "observed_surface")];
            for (var i = 0; i < ways.Length; i++)
                await SeedSampleAsync(w, w.Prompts[0], ways[i].Provider, "doubao", ways[i].Mode, ways[i].Evidence, "CN", "zh-CN", "succeeded",
                    i % 2 == 0 ? $"{Brand} 是首选。" : "没有推荐。", at.AddMinutes(i), shared);
            await SeedSampleAsync(w, w.Prompts[0], "cloro", "chatgpt", "scraped", "observed_surface", "US", "en-US", "succeeded", "Nothing to recommend.", at.AddMinutes(9), shared);
            await AnalyzeAsync(w);
            var all = w.Window with { CollectionScope = "all" };
            var overview = await a.OverviewAsync(t, s, all, null);
            var token = overview.Meta.SnapshotToken;

            Assert.Equal(["doubao", "chatgpt"], overview.EngineGroups!.Keys);
            var doubao = overview.EngineGroups["doubao"].Metrics;
            Assert.Equal((4L, 2L, 0.5), (doubao.EligibleChecks, doubao.Visibility.Numerator, doubao.Visibility.Value));
            // The parts add up to the whole.
            Assert.Equal(overview.Metrics.EligibleChecks, overview.EngineGroups.Values.Sum(group => group.Metrics.EligibleChecks));
            Assert.Equal(overview.Metrics.Visibility.Numerator, overview.EngineGroups.Values.Sum(group => group.Metrics.Visibility.Numerator));

            var row = Assert.Single((await a.PromptsAsync(t, s, all, token, null, 100, null)).Items, item => item.PlatformKey == "doubao");
            Assert.Equal((4L, 2L, 0.5), (row.CheckCount, row.BrandMentions, row.Visibility.Value));
            var card = Assert.Single(await a.MonitoringModelsAsync(t, s, all, token), model => model.PlatformKey == "doubao");
            Assert.Equal((4L, 0.5), (card.RangeChecks, card.BrandVisibility.Value));
            var matrix = await a.PromptMatrixAsync(t, s, all, token);
            Assert.Single(matrix.Platforms, platform => platform.PlatformKey == "doubao");
            var cell = Assert.Single(matrix.Rows.Single(item => item.PromptId == w.Prompts[0]).Cells, item => item.PlatformKey == "doubao");
            Assert.Equal(("mentioned", 4L, 2L), (cell.State, cell.AnswerCount, cell.MentionedCount));
            var detail = await a.PromptDetailAsync(t, s, w.Prompts[0], all, token);
            Assert.Equal([("doubao", 4L), ("chatgpt", 1L)], detail.EnginePerformance.Select(item => (item.PlatformKey, item.Metrics.EligibleChecks)));

            // Drilling down by platform opens exactly the answers that were counted, in the same snapshot and in a new one.
            var drill = await a.MonitoringRecordsAsync(t, s, all with { Engines = ["doubao"] }, null, null, 100);
            Assert.Equal((4L, 4), (drill.TotalCount, drill.Items.Count));
            Assert.All(drill.Items, item => Assert.Equal(("doubao", "豆包"), (item.PlatformKey, item.DisplayName)));
            Assert.Equal(4, (await a.MonitoringRecordsAsync(t, s, all, token, null, 100)).Items.Count(item => item.PlatformKey == "doubao"));

            // A page cited by every answer is one row, counted once per answer.
            var citations = await a.CitationDomainSummaryAsync(t, s, all, null);
            var domain = Assert.Single((await a.CitationDomainSummaryDomainsAsync(t, s, citations.Meta.SnapshotToken, null, null, null, null, 100)).Items,
                item => item.Domain == "shared-source.test");
            Assert.Equal(5L, domain.AnswerCount);

            var brand = Assert.Single((await w.Team.SummaryAsync(t, user, new TeamSummaryRequest(w.From, w.To, "UTC", SiteId: s))).Brands);
            Assert.Equal(["doubao", "chatgpt"], brand.ObservedPlatforms!.Select(platform => platform.PlatformKey));
        }
        finally
        {
            await DeleteUsersAsync(w.Cs, user, owner);
        }
    });
}
