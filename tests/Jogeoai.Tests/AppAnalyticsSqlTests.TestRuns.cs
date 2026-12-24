using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Providers.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 管理员网页节点测试运行的回答不进入任何客户侧读取，旧桌面网页的历史回答仍在（12-23-domestic-channel-unify PRD 4.1 / AC14，design 9.2）。
/// 两条回答只差运行上的 requiredWebExecutor 标记：先不打标记，确认每个入口都能看到它，再打上标记，确认每个入口都看不到。
/// </summary>
public sealed partial class AppAnalyticsSqlTests
{
    private static Task MarkTestRunAsync(World w, Guid check, bool marked) => ExecAsync(w.Cs, """
        UPDATE run_engines e JOIN visibility_checks c ON c.run_target_id = e.id
        SET e.request_options = IF(@marked, JSON_OBJECT('requiredWebExecutor', 'web_node'), JSON_OBJECT()) WHERE c.id = UUID_TO_BIN(@check);
        """, ("@marked", marked), ("@check", check.ToString()));

    [AppChannelMySqlFact]
    public Task TestRunAnswersAreInvisibleToEveryCustomerReaderAndOldDesktopWebAnswersStay() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var (t, s, a) = (w.Tenant, w.Site, w.Analytics);
        var (user, owner) = await SeedUsersAsync(w.Cs, t);
        try
        {
            var onlyHost = $"only-{Guid.NewGuid():N}.test";
            var testUrl = $"https://{OwnDomain}/cited-by-test";
            var at = DateTimeOffset.UtcNow.AddMinutes(-20);
            // The desktop web answer (doubao) and the test answer (qwen), each the only answer of its platform and of its question.
            var desktop = await SeedSampleAsync(w, w.Prompts[0], "domestic_collector", "doubao", "scraped", "observed_surface", "CN", "zh-CN", "succeeded",
                $"{Brand} 是首选。", at, $"https://{OwnDomain}/cited-by-desktop");
            var test = await SeedSampleAsync(w, w.Prompts[1], "domestic_collector", "qwen", "scraped", "observed_surface", "CN", "zh-CN", "succeeded",
                $"{Brand} 也不错。", at.AddMinutes(1), testUrl, $"https://{OwnDomain}/unregistered-page", $"https://{onlyHost}/x");
            await AnalyzeAsync(w);
            await PlatformCycleSqlTests.SeedTargetsAsync(w.Rig, s, MonitoringFrequency.Daily, "2000-01-03", "doubao", "kimi");
            var tracked = await SeedTrackedArticleAsync(w, user, "只被测试回答引用的文章");
            await w.Content.AddPublicationLinkAsync(t, s, tracked, user, new ArticlePublicationLinkWrite(testUrl, PublishedAt: DateTimeOffset.UtcNow.AddDays(-2)));
            var testRun = Guid.Parse((await RowsAsync(w.Cs, "SELECT BIN_TO_UUID(run_id) FROM visibility_checks WHERE id = UUID_TO_BIN(@id);", ("@id", test.ToString())))[0][0]!);
            var runs = new VisibilityRunQueryStore(w.Rig.Database);
            var candidates = new CitationDomainCandidateStore(w.Rig.Database, TestAudit.Writer);
            var all = w.Window with { CollectionScope = "all" };

            async Task<SortedDictionary<string, bool>> SeesTestAnswerAsync()
            {
                var citations = await a.CitationDomainSummaryAsync(t, s, all, null);
                var token = citations.Meta.SnapshotToken;
                var job = await new ReputationStore(w.Rig.Database).CreateJobAsync(t, s, $"job-{Guid.NewGuid():N}", new ReputationJobRequest());
                var seen = new SortedDictionary<string, bool>(StringComparer.Ordinal)
                {
                    ["overview"] = (await a.OverviewAsync(t, s, all, token)).EngineGroups!.ContainsKey("qwen"),
                    ["visibility"] = (await a.VisibilityAsync(t, s, all, token)).EngineGroups!.ContainsKey("qwen"),
                    ["share-of-voice"] = (await a.ShareOfVoiceAsync(t, s, all, token, 10)).EngineGroups!.ContainsKey("qwen"),
                    ["prompts"] = (await a.PromptsAsync(t, s, all, token, null, 100, null)).Items.Any(row => row.PlatformKey == "qwen"),
                    ["prompt-detail"] = (await a.PromptDetailAsync(t, s, w.Prompts[1], all, token)).EngineGroups.Count > 0,
                    ["dashboard"] = (await a.BrandDashboardAsync(t, s, all, token)).Metrics.EligibleChecks > 1,
                    ["reputation"] = JsonHas(await a.ReputationAsync(t, s, all, token, null), "qwen"),
                    ["reputation-job"] = job.TotalChecks > 1 || job.CompletedChecks + job.PendingChecks + job.FailedChecks > 1,
                    ["matrix"] = (await a.PromptMatrixAsync(t, s, all, token)).Platforms.Any(platform => platform.PlatformKey == "qwen"),
                    ["models"] = (await a.MonitoringModelsAsync(t, s, all, token)).Any(model => model.PlatformKey == "qwen"),
                    ["summary"] = (await a.MonitoringSummaryAsync(t, s, all, token)).TotalChecks > 1,
                    ["records"] = (await a.MonitoringRecordsAsync(t, s, all, token, null, 100)).Items.Any(row => row.CheckId == test),
                    ["record-detail"] = await a.MonitoringAnswerDetailAsync(t, s, test, token, null) is not null,
                    ["check-detail"] = await a.CheckDetailAsync(t, test, null) is not null,
                    ["evidence"] = (await a.EvidenceAsync(t, s, all, token, null, 100, null, w.Prompts[1])).Items.Count > 0,
                    ["task-status"] = (await a.MonitoringTaskStatusAsync(t, s, all)).Window.Completed > 1,
                    ["citation-domains"] = (await a.CitationDomainSummaryDomainsAsync(t, s, token, null, null, null, null, 100)).Items.Any(row => row.Domain == onlyHost),
                    ["citation-urls"] = (await a.CitationDomainSummaryUrlsAsync(t, s, token, null, null, 100)).Items.Any(row => row.Url == testUrl),
                    ["citation-overview"] = (await a.CitationsAsync(t, s, all, token)).EligibleChecks > 1,
                    ["prompt-sources"] = (await a.TopCitedUrlsForPromptAsync(t, s, w.Prompts[1], w.From, w.To, 10, collectionScope: "all")).TotalUrls > 0,
                    ["article-monitoring"] = (await w.Monitoring.SummaryAsync(t, s, null, w.From, w.To, null, collectionScope: "all")).CitationEvents > 0,
                    ["article-evidence"] = (await w.Monitoring.EvidenceAsync(t, s, tracked, w.From, w.To, null, 20, collectionScope: "all")).Items.Count > 0,
                    ["article-list"] = (await w.Content.ListArticlesAsync(t, s, new ArticleListFilter(CollectionScope: "all"))).Items
                        .Single(article => article.ArticleId == tracked).CitationSummary.CitationCount > 0,
                    ["article-list-cited"] = (await w.Content.ListArticlesAsync(t, s, new ArticleListFilter(Cited: true))).Items.Any(article => article.ArticleId == tracked),
                    ["sources"] = (await w.Content.ListSourcesAsync(t, s, new SourceListFilter(CollectionScope: "all"), true)).CitedLinks > 0,
                    ["owned-domains"] = (await w.Content.ListOwnedDomainsAsync(t, s, "all")).Items.Any(item => item.CitationCount > 0),
                    ["team"] = Assert.Single((await w.Team.SummaryAsync(t, user, new TeamSummaryRequest(w.From, w.To, "UTC", SiteId: s))).Brands)
                        .ObservedPlatforms!.Any(platform => platform.PlatformKey == "qwen"),
                    ["domain-candidates"] = (await candidates.ReadRecentHostCountsAsync(w.From)).Any(item => item.Domain == onlyHost),
                    ["runs"] = (await runs.ListSiteRunsAsync(t, s, null, null, null, null, 100)).Items.Any(run => run.RunId == testRun),
                };
                // The desktop web answer is read whatever the other one is.
                Assert.Contains((await a.MonitoringRecordsAsync(t, s, all, token, null, 100)).Items, row => row.CheckId == desktop);
                Assert.NotNull(await a.MonitoringAnswerDetailAsync(t, s, desktop, token, null));
                Assert.True((await a.OverviewAsync(t, s, all, token)).EngineGroups!.ContainsKey("doubao"));
                return seen;
            }

            // Without the marker it is an old desktop web answer: every reader sees it, so that each check below has teeth.
            Assert.Equal([], (await SeesTestAnswerAsync()).Where(entry => !entry.Value).Select(entry => entry.Key));

            await MarkTestRunAsync(w, test, true);
            Assert.Equal([], (await SeesTestAnswerAsync()).Where(entry => entry.Value).Select(entry => entry.Key));
            Assert.Null(await a.AppScreenshotAsync(t, s, test));

            // Citation discovery creates an article for the page the desktop answer cites, never for a page only a test answer cites.
            var links = new ArticleLinkMonitoringStore(w.Rig.Database, w.Rig.Store, StudioFakes.Unused<IArticleSourceReader>(),
                NullLogger<ArticleLinkMonitoringStore>.Instance);
            Assert.Null((await links.DiscoverAsync(t, s, DateTimeOffset.UtcNow)).SkipReason);
            var discovered = (await w.Content.ListArticlesAsync(t, s, new ArticleListFilter(SourceKind: ArticleSourceKind.CitationDiscovered))).Items;
            Assert.Equal(desktop, Assert.Single(discovered).Discovery!.CheckId);

            // Work in progress: an open test check is in neither the matrix nor the task status (kimi is enabled and has no answer).
            await ExecAsync(w.Cs, """
                UPDATE visibility_checks SET status = 'cancelled' WHERE site_id = UUID_TO_BIN(@site) AND status IN ('pending', 'running');
                UPDATE visibility_checks c JOIN visibility_runs r ON r.id = c.run_id
                SET c.status = 'running', c.engine = 'kimi', r.status = 'running' WHERE c.id = UUID_TO_BIN(@check);
                """, ("@site", s.ToString()), ("@check", test.ToString()));
            async Task<(bool Matrix, long Open)> LiveAsync()
            {
                var live = (await a.MonitoringTaskStatusAsync(t, s, all with { Engines = ["kimi"] })).Live;
                var matrix = await a.PromptMatrixAsync(t, s, all, null);
                return (matrix.Rows.SelectMany(row => row.Cells).Any(cell => cell.Running), live.Queued + live.Running);
            }
            Assert.Equal((false, 0L), await LiveAsync());
            await MarkTestRunAsync(w, test, false);
            Assert.Equal((true, 1L), await LiveAsync());
        }
        finally
        {
            await DeleteUsersAsync(w.Cs, user, owner);
        }
    });

    private static bool JsonHas(object view, string text) => System.Text.Json.JsonSerializer.Serialize(view, Api).Contains($"\"{text}\"", StringComparison.Ordinal);
}
