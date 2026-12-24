using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

public sealed partial class AppAnalyticsSqlTests
{
    [AppChannelMySqlFact]
    public Task CollectionScopePoolsAnswersAndRetainsFrozenEvidenceDuringDrilldown() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var tenant = w.Tenant;
        var site = w.Site;
        var a = w.Analytics;
        await SeedApiSamplesAsync(w);
        var (node, _) = await pool.NodeAsync("mac");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao", $"a-{Guid.NewGuid():N}");
        var app = await CollectAsync(pool, pool.Store(tenant), node, binding, $"{Brand} 是首选。",
            new AppResultCitation("无链接来源", "新闻", null, "cited"));
        await AnalyzeAsync(w);

        var all = w.Window with { CollectionScope = "all" };
        var summary = await a.CitationDomainSummaryAsync(tenant, site, all, null);
        var token = summary.Meta.SnapshotToken;
        Assert.Equal(4L, summary.Metrics.EligibleAnswers);
        Assert.Equal(4L, summary.Metrics.AnswersWithSources);
        Assert.Equal(1L, summary.Metrics.AnswersWithOnlyUnlinkedSources);
        var overview = await a.OverviewAsync(tenant, site, all, token);
        Assert.Equal(MetricRatio.Of(3, 4), overview.Metrics.Visibility);
        // doubao was answered by the App, the API and the old desktop web: one group (12-23-domestic-channel-unify design 9.1, 9.3).
        Assert.Equal([("doubao", 3L), ("chatgpt", 1L)], overview.EngineGroups!.Select(group => (group.Key, group.Value.Metrics.EligibleChecks)));
        var publicFilter = System.Text.Json.JsonSerializer.SerializeToNode(overview.Meta, Api)!["filters"]!.AsObject();
        foreach (var gone in new[] { "providers", "captureModes", "devices", "collectionScope", "collectionScopeVersion", "excludedChannels", "evidenceClasses" })
            Assert.False(publicFilter.ContainsKey(gone), gone);
        Assert.StartsWith("v3.", token);
        Assert.NotEmpty(overview.Trend);
        Assert.Equal(4L, (await a.ReputationAsync(tenant, site, all, token, null)).Metrics.EligibleAnswers);
        Assert.Equal(3, (await a.CitationDomainSummaryDomainsAsync(tenant, site, token, null, null, null,
            null, 20, null, collectionScope: "all")).Items.Count);

        var tokenOnly = await a.CitationDomainSummaryDomainsAsync(tenant, site, token, null, null, null, null, 20);
        Assert.Equal(3, tokenOnly.Items.Count);
        Assert.Equal("all", tokenOnly.Meta.Filters.CollectionScope);

        var childRequest = new AnalyticsFilterRequest(CollectionScope: "all", ParentSnapshotToken: token,
            Providers: [AppChannelDefinition.Provider], CaptureModes: ["app"]);
        var child = await a.MonitoringRecordsAsync(tenant, site, childRequest, null, null, 10);
        Assert.Equal(app.CheckId, Assert.Single(child.Items).CheckId);
        Assert.Equal(overview.Meta.AsOf, child.Meta.AsOf);
        Assert.Equal(overview.Meta.AnalysisWatermark, child.Meta.AnalysisWatermark);
        Assert.Equal(overview.Meta.ArrivalWatermark, child.Meta.ArrivalWatermark);
        Assert.NotEqual(token, child.Meta.SnapshotToken);
        await Assert.ThrowsAsync<CollectorStoreException>(() => a.MonitoringRecordsAsync(tenant, site,
            childRequest with { Providers = ["cloro"], ParentSnapshotToken = child.Meta.SnapshotToken }, null, null, 10));
        await Assert.ThrowsAsync<CollectorStoreException>(() => a.CitationDomainSummaryDomainsAsync(tenant, site, token,
            null, null, null, null, 20, null, collectionScope: "web"));

        foreach (var (scope, count) in new[] { ("app", 1), ("api", 1), ("web", 2) })
        {
            var view = await a.BrandDashboardAsync(tenant, site, all with { CollectionScope = scope }, null);
            Assert.Equal((long)count, view.Metrics.EligibleChecks);
        }
        var previous = await a.BrandDashboardAsync(tenant, site,
            new AnalyticsFilterRequest(CollectionScope: "all", ParentSnapshotToken: token, PreviousWindow: true), null);
        Assert.Equal(overview.Meta.Filters.From, previous.Meta.Filters.To);
        Assert.Equal(overview.Meta.AsOf, previous.Meta.AsOf);
    });

    [AppChannelMySqlFact]
    public Task EmptyHistoricalBodyIsNotAnAnswerEvenWithPersistedFactsAndPositiveFlag() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var (t, s) = (w.Tenant, w.Site);
        var (user, owner) = await SeedUsersAsync(w.Cs, t);
        try
        {
            var tracked = await SeedTrackedArticleAsync(w, user, "旧记录正文为空");
            var url = $"https://{OwnDomain}/empty-body";
            await w.Content.AddPublicationLinkAsync(t, s, tracked, user, new(url, PublishedAt: w.From));
            var at = DateTimeOffset.UtcNow.AddMinutes(-20);
            var id = await SeedSampleAsync(w, w.Prompts[0], "cloro", "chatgpt", "scraped", "observed_surface", "US",
                "en-US", "succeeded", $"{Brand} 推荐。", at, url);
            await SeedSampleAsync(w, w.Prompts[1], "cloro", "chatgpt", "scraped", "observed_surface", "US",
                "en-US", "succeeded", $"{Brand} 可用。", at);
            await AnalyzeAsync(w);
            await ExecAsync(w.Cs, "UPDATE visibility_checks SET answer=@body WHERE id=UUID_TO_BIN(@id) AND answer_present=TRUE;",
                ("@body", " \n\t"), ("@id", id.ToString()));
            var all = w.Window with { CollectionScope = "all" };
            var sources = await w.Analytics.CitationDomainSummaryAsync(t, s, all, null);
            Assert.Equal((1L, 0L), (sources.Metrics.EligibleAnswers, sources.Metrics.CitationEvents));
            var token = sources.Meta.SnapshotToken;
            var overview = await w.Analytics.OverviewAsync(t, s, all, token);
            Assert.Equal(MetricRatio.Of(1, 1), overview.Metrics.Visibility);
            Assert.Equal(1L, Assert.Single(overview.EngineGroups!).Value.Metrics.EligibleChecks);
            var records = await w.Analytics.MonitoringRecordsAsync(t, s, all, token, null, 10);
            var record = Assert.Single(records.Items, r => r.CheckId == id);
            Assert.False(record.AnswerPresent);
            Assert.False(record.BrandMentioned);
            var detail = await w.Analytics.MonitoringAnswerDetailAsync(t, s, id, token, null);
            Assert.False(detail!.AnswerPresent);
            Assert.Null(detail.Answer);
            var monitored = await w.Monitoring.SummaryAsync(t, s, tracked, w.From, w.To, null, collectionScope: "all");
            Assert.Equal(0L, monitored.CitationEvents);
            var article = Assert.Single((await w.Content.ListArticlesAsync(t, s, new ArticleListFilter(CollectionScope: "all"))).Items);
            Assert.Null(article.CitationSummary.CitationCount);
            Assert.Empty((await w.Content.ListArticlesAsync(t, s, new ArticleListFilter(CollectionScope: "all", Cited: true))).Items);
            var legacy = await w.Analytics.OverviewAsync(t, s, w.Window, null);
            Assert.Equal(MetricRatio.Of(2, 2), legacy.Metrics.Visibility);
        }
        finally { await DeleteUsersAsync(w.Cs, user, owner); }
    });

    [AppChannelMySqlFact]
    public Task UnequalChannelSamplesShareOneDenominatorAndHonorHistoricalSwitches() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
        var midnight = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date.AddDays(-1);
        var at = new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).AddMinutes(-2);
        var all = w.Window with { CollectionScope = "all", TimeZone = zone.Id };
        var scopes = new[] { (AppProvider, "app"), (AppProvider, "app"), (AppProvider, "app"), ("doubao_api", "api"), ("cloro", "scraped") };
        var ids = new List<Guid>();
        foreach (var (provider, mode) in scopes)
        {
            var web = provider == "cloro";
            var id = await SeedSampleAsync(w, w.Prompts[0], provider, web ? "chatgpt" : "doubao", mode,
                mode == "api" ? "api_response" : "observed_surface", "CN", "zh-CN", "succeeded",
                web ? "另有选择。" : $"{Brand} 记账工具。", at.AddMinutes(ids.Count));
            ids.Add(id);
        }
        await AnalyzeAsync(w);
        await ExecAsync(w.Cs, "UPDATE visibility_checks SET device='android' WHERE id=UUID_TO_BIN(@id);", ("@id", ids[4].ToString()));
        // Inject already classified judgments to exercise the read side without invoking an external model.
        foreach (var id in ids.Take(4))
            await ExecAsync(w.Cs, """
                INSERT INTO reputation_check_work (release_id, check_id, tenant_id, site_id, status, created_at, updated_at)
                SELECT release_id, check_id, tenant_id, site_id, 'completed', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM check_analysis WHERE check_id=UUID_TO_BIN(@id)
                ON DUPLICATE KEY UPDATE status='completed';
                INSERT INTO reputation_check_sentiments
                    (release_id, check_id, brand_subject_id, tenant_id, site_id, state, rationale_code, classifier_version, input_hash, classified_at)
                SELECT w.release_id, w.check_id, b.subject_id, w.tenant_id, w.site_id, @label, 'FIXTURE', @version, SHA2(@label,256), UTC_TIMESTAMP(6)
                FROM reputation_check_work w JOIN check_subject_presence b ON b.release_id=w.release_id AND b.check_id=w.check_id
                WHERE w.check_id=UUID_TO_BIN(@id) AND b.subject_type='brand';
                """, ("@id", id.ToString()), ("@label", id == ids[0] ? "positive" : "negative"), ("@version", ReputationRules.ClassifierVersion));

        var original = await w.Analytics.OverviewAsync(w.Tenant, w.Site, all, null);
        Assert.Equal(MetricRatio.Of(4, 5), original.Metrics.Visibility);
        Assert.Equal(2L, original.Trend.Single(p => p.Date == DateOnly.FromDateTime(midnight).AddDays(-1)).EligibleChecks);
        Assert.Equal(3L, original.Trend.Single(p => p.Date == DateOnly.FromDateTime(midnight)).EligibleChecks);
        foreach (var (scope, count) in new[] { ("all", 1), ("web", 1), ("api", 0), ("app", 0) })
        {
            var android = all with { CollectionScope = scope, Devices = ["android"] };
            var view = await w.Analytics.BrandDashboardAsync(w.Tenant, w.Site, android, null);
            Assert.Equal((long)count, view.Metrics.EligibleChecks);
        }
        var allSentiment = await w.Analytics.ReputationAsync(w.Tenant, w.Site, all, original.Meta.SnapshotToken, null);
        Assert.Equal(4L, allSentiment.Metrics.Score.Classified);
        Assert.Equal(25d, allSentiment.Metrics.Score.Health);
        var app = all with { CollectionScope = "app" };
        var appSentiment = await w.Analytics.ReputationAsync(w.Tenant, w.Site, app, null, null);
        Assert.Equal(3L, appSentiment.Metrics.Score.Classified);
        Assert.Equal(100d / 3d, appSentiment.Metrics.Score.Health!.Value, 8);

        // Save the exact seeded states and audit stamps of these three switches in the isolated fixture.
        var channels = await RowsAsync(w.Cs, """
            SELECT channel, enabled, BIN_TO_UUID(updated_by), DATE_FORMAT(updated_at,'%Y-%m-%d %H:%i:%s.%f')
            FROM collection_channel_switches WHERE channel IN ('app','api');
            """);
        var model = Assert.Single(await RowsAsync(w.Cs, """
            SELECT engine, enabled, BIN_TO_UUID(updated_by), DATE_FORMAT(updated_at,'%Y-%m-%d %H:%i:%s.%f')
            FROM model_visibility WHERE engine='doubao';
            """));
        Assert.Equal(2, channels.Count);
        var actor = Guid.NewGuid();
        try
        {
            foreach (var channel in channels)
                await new CollectionChannelStore(w.Rig.Database, TestAudit.Writer).SetAsync(channel[0]!, false, null, TestAudit.Actor(actor), null);
            await new ModelVisibilityStore(w.Rig.Database, TestAudit.Writer).SetAsync("doubao", false, null, TestAudit.Actor(actor), null);
            var historical = await w.Analytics.OverviewAsync(w.Tenant, w.Site, all, null);
            Assert.Equal(original.Metrics.Visibility, historical.Metrics.Visibility);
            var old = await w.Analytics.OverviewAsync(w.Tenant, w.Site, w.All, null);
            Assert.Equal(MetricRatio.Of(0, 1), old.Metrics.Visibility);
            var models = await w.Analytics.MonitoringModelsAsync(w.Tenant, w.Site, all, historical.Meta.SnapshotToken);
            Assert.True(models.Single(m => m.PlatformKey == "doubao").RangeChecks >= 3);
            var narrowed = new AnalyticsFilterRequest(CollectionScope: "all", ParentSnapshotToken: historical.Meta.SnapshotToken,
                Engines: ["doubao"], Providers: [AppProvider]);
            var records = await w.Analytics.MonitoringRecordsAsync(w.Tenant, w.Site, narrowed, null, null, 20);
            Assert.Equal(ids.Take(3).Order(), records.Items.Select(r => r.CheckId).Order());
            var reopened = await w.Analytics.ReputationAsync(w.Tenant, w.Site, all, historical.Meta.SnapshotToken, null);
            Assert.Equal(allSentiment.Metrics, reopened.Metrics);
            foreach (var channel in channels)
                await new CollectionChannelStore(w.Rig.Database, TestAudit.Writer).SetAsync(channel[0]!, true, null, TestAudit.Actor(actor), null);
            await new ModelVisibilityStore(w.Rig.Database, TestAudit.Writer).SetAsync("doubao", true, null, TestAudit.Actor(actor), null);
            Assert.Equal(old.Metrics, (await w.Analytics.OverviewAsync(w.Tenant, w.Site, w.All, old.Meta.SnapshotToken)).Metrics);
            var legacyAfterEnable = await w.Analytics.OverviewAsync(w.Tenant, w.Site, w.All, null);
            Assert.Equal(2L, legacyAfterEnable.EngineGroups!.Values.Sum(v => v.Metrics.EligibleChecks));
        }
        finally
        {
            foreach (var c in channels)
                await ExecAsync(w.Cs, """
                    UPDATE collection_channel_switches SET enabled=@on, updated_by=UUID_TO_BIN(@actor), updated_at=@stamp WHERE channel=@key;
                    """, ("@on", c[1] is "True" or "1"), ("@actor", c[2]), ("@stamp", c[3]), ("@key", c[0]));
            await ExecAsync(w.Cs, """
                UPDATE model_visibility SET enabled=@on, updated_by=UUID_TO_BIN(@actor), updated_at=@stamp WHERE engine=@key;
                """, ("@on", model[1] is "True" or "1"), ("@actor", model[2]), ("@stamp", model[3]), ("@key", model[0]));
            // The switches write their audit without a tenant, so the clean-up of the case does not reach it.
            await ExecAsync(w.Cs, "DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);", ("@actor", actor.ToString()));
            ModelVisibilityStore.Invalidate(w.Rig.Database);
        }
    });
}
