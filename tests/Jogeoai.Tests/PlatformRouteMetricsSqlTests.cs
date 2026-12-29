using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppResultIntakeSqlTests;
using static Jogeoai.Tests.PlatformTransferSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 观察指标与告警（12-23-domestic-channel-unify-api design §10，PRD 5.2 / 6）：分渠道的数字按每次尝试计算，转备用后主渠道那次仍计在主渠道；
/// 不含管理员测试运行；引用合格率过低进入告警；网页端的停止、待批准、未采集与租约过期都进入告警。隔离库须已执行 001–093。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformRouteMetricsSqlTests
{
    private static async Task<PlatformRoutePlatformMetrics> MetricsAsync(Pool pool, Guid tenant, string platform)
        => (await new PlatformRouteMetricsQuery(pool.Database, AppSiteTargetsSqlTests.OpenFor(tenant)).GetAsync()).Platforms.Single(item => item.PlatformKey == platform);

    // An administrator's web test run of the brand: two prompts at most, collected by web accounts.
    internal static async Task<Guid> TestRunAsync(Pool pool, Guid tenant, Guid site, string platform)
    {
        var prompts = (await RowsAsync(pool.Cs, "SELECT BIN_TO_UUID(id) FROM prompts WHERE site_id = UUID_TO_BIN(@site) LIMIT 1;", ("@site", site.ToString()))).Select(row => Guid.Parse(row[0]!)).ToArray();
        return (await new DomesticCollectorStore(pool.Database).CreateRunAsync(new CreateVisibilityRunCommand(tenant, site, prompts,
            [new CollectorPlatformSelection(platform, $"{platform}.consumer_web")], $"metrics-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"))).RunId;
    }

    [AppChannelMySqlFact]
    public Task AttemptsAreCountedOnTheChannelThatMadeThemWithoutTestRuns() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("metrics");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var (rig, site, _, _) = await PlatformTransferSqlTests.RunAsync(pool, tenant, 4, "doubao");
        var store = pool.Store(tenant);
        var empty = await MetricsAsync(pool, tenant, "qwen");
        Assert.Equal((0L, 0L, (double?)null, 0L), (empty.Backup.Tasks, empty.Backup.Total, empty.Backup.Share, empty.MaxRoundTasks));
        Assert.All(empty.Channels, row => Assert.Equal((0L, (double?)null, (double?)null, false), (row.Attempts, row.SuccessRate, row.CitationRate, row.LowCitationAlert)));

        // 1: the App has 7 of 10 sources, the web has 8 of 10. One sent question on each channel: no repeated send.
        var first = await PlatformTransferSqlTests.LeaseAsync(store, node, doubao.App);
        await store.SubmitResultAsync(Result(node, first, "key-metrics-1", citations: Links(7)) with { DeviceId = "AVD-doubao", CitationsDisplayed = 10 });
        var moved = await PlatformTransferSqlTests.LeaseAsync(store, node, doubao.Web);
        Assert.Equal(first.Id, moved.Id);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-doubao", moved, Links(8)) with { CitationsDisplayed = 10 })).Disposition);
        // 2: an old collector that only says it handed over part of its sources.
        var partial = await PlatformTransferSqlTests.LeaseAsync(store, node, await pool.BindAsync(node, "AVD-2", "doubao"));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, partial, "key-metrics-2", citations: Links(3)) with { DeviceId = "AVD-2", CitationsPartial = true })).Disposition);
        // 3: sent on one device, lost, sent again by another one: the App asked the same question twice. Its first lease is concluded, the second is not yet.
        var lost = await PlatformTransferSqlTests.LeaseAsync(store, node, await pool.BindAsync(node, "AVD-3", "doubao"));
        await store.ReportFailureAsync(new(node, await BindingOfAsync(lost), AppFailureCode.AppCrashed, CollectorPhase.PostSend, new(lost.Id, lost.LeaseVersion), "sent", DateTimeOffset.UtcNow));
        await pool.EndTaskBackoffAsync(lost.Id);
        await pool.ExecAsync("UPDATE collector_tasks SET fair_rank = 0 WHERE id = UUID_TO_BIN(@id);", ("@id", lost.Id.ToString()));
        var again = await PlatformTransferSqlTests.LeaseAsync(store, node, await pool.BindAsync(node, "AVD-4", "doubao"));
        if (again.Id != lost.Id) again = await PlatformTransferSqlTests.LeaseAsync(store, node, await pool.BindAsync(node, "AVD-5", "doubao"));
        Assert.Equal(lost.Id, again.Id);
        Assert.Equal("accepted", await store.ReportSentAsync(new AppSentCommand(node, await BindingOfAsync(again), again.Id, again.LeaseVersion, DateTimeOffset.UtcNow)));

        // An administrator's test run without sources, by a web account that has not asked its question yet: not in the metrics.
        await TestRunAsync(pool, tenant, site, "doubao");
        var test = await PlatformTransferSqlTests.LeaseAsync(store, node, await WebBindAsync(pool, node, "web-doubao-2", "doubao", $"web-doubao-{Guid.NewGuid():N}"));
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(WebResult(node, "web-doubao-2", test) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason);

        var metrics = await MetricsAsync(pool, tenant, "doubao");
        var (app, web) = (metrics.Channels[0], metrics.Channels[1]);
        Assert.Equal((PlatformRouteChannel.App, 3L, 1L, 2L, 0.5, 0L, 1L, 1L, 1L), (app.Channel, app.Attempts, app.Succeeded, app.CitationJudged, app.CitationRate!.Value, app.NoCitations, app.BelowMinimum,
            app.TotalsNotReported, app.DuplicateSends));
        Assert.Equal(1d / 3, app.SuccessRate!.Value, 10);
        Assert.Equal((PlatformRouteChannel.Web, 1L, 1L, 1L, 1.0, 0L, 0L, 0L, 0L), (web.Channel, web.Attempts, web.Succeeded, web.CitationJudged, web.CitationRate!.Value, web.NoCitations, web.BelowMinimum,
            web.TotalsNotReported, web.DuplicateSends));
        // One of the four tasks went to the backup; the brand can create four tasks a round; a paused brand none.
        Assert.Equal((1L, 4L, 0.25, 4L), (metrics.Backup.Tasks, metrics.Backup.Total, metrics.Backup.Share!.Value, metrics.MaxRoundTasks));
        Assert.Equal([new PlatformBackupReason("citation_unqualified", 1)], metrics.Backup.Reasons);
        Assert.True(metrics.CapacityBeforeSwitch > 0);
        await pool.ExecAsync("UPDATE collection_schedules SET enabled = FALSE WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        Assert.Equal(0L, (await MetricsAsync(pool, tenant, "doubao")).MaxRoundTasks);
        // A refusal of an old collector that says neither how many sources there were nor why: counted as not reported, not as below 80%.
        await pool.ExecAsync("""
            UPDATE collector_app_device_attempts SET citations_displayed = NULL, citations_usable = NULL, citation_basis = 'collector' WHERE node_id = @node AND citation_verdict = 'below_minimum';
            """, ("@node", node));
        var uncounted = (await MetricsAsync(pool, tenant, "doubao")).Channels[0];
        Assert.Equal((2L, 0.5, 0L, 0L, 2L), (uncounted.CitationJudged, uncounted.CitationRate!.Value, uncounted.NoCitations, uncounted.BelowMinimum, uncounted.TotalsNotReported));
        // Attempts older than the window are out.
        await pool.ExecAsync("UPDATE collector_app_device_attempts SET leased_at = leased_at - INTERVAL 7 DAY WHERE node_id = @node;", ("@node", node));
        Assert.All((await MetricsAsync(pool, tenant, "doubao")).Channels, row => Assert.Equal((0L, 0L), (row.Attempts, row.DuplicateSends)));

        async Task<Guid> BindingOfAsync(AppLeasedTask task)
            => Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(lease_app_binding_id) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", task.Id.ToString())));
    });

    // The operator sees the web channel as he sees the App: stopped and waiting accounts, tasks not collected, leases nobody answered, sources missing.
    [AppChannelMySqlFact]
    public Task TheAlertsCoverTheWebChannelAndLowCitationRates() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var ops = AppDailyReportSqlTests.BuildOps(pool, tenant);
        var (node, _) = await pool.NodeAsync("alerts");
        var web = await WebBindAsync(pool, node, "web-qwen", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        var stopped = await WebBindAsync(pool, node, "web-kimi", "kimi", $"web-kimi-{Guid.NewGuid():N}");
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'login_required', stopped_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);", ("@id", stopped.ToString()));
        await pool.Store().ReportBindingsAsync(new AppBindingReportCommand(node, "web-rev", [new AppBindingReport("web-doubao", "doubao", $"web-doubao-{Guid.NewGuid():N}", "camoufox", "1", "1", "macOS", "ok", Channel: "web")]));
        var (rig, site, _, run) = await PlatformTransferSqlTests.RunAsync(pool, tenant, 12, "qwen");
        var store = pool.Store(tenant);
        // Ten answers of which six have no source (no App account: each is final), then one the account never came back from.
        for (var i = 0; i < 10; i++)
        {
            var task = await PlatformTransferSqlTests.LeaseAsync(store, node, web);
            var result = i < 6 ? WebResult(node, "web-qwen", task) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent } : WebResult(node, "web-qwen", task);
            Assert.Equal(i < 6 ? CollectorResultDisposition.Stale : CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(result)).Disposition);
        }
        var silent = await PlatformTransferSqlTests.LeaseAsync(store, node, web);
        await PlatformTransferSqlTests.ExpireLeaseAsync(pool, silent.Id);
        // A test run that failed is not a monitoring task that was not collected.
        await TestRunAsync(pool, tenant, site, "qwen");
        await pool.ExecAsync("UPDATE collector_tasks SET fair_rank = 0 WHERE run_id IN (SELECT id FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site)) AND run_id <> UUID_TO_BIN(@run);", ("@site", site.ToString()), ("@run", run.ToString()));
        // Its question was asked by the first account already.
        var other = await WebBindAsync(pool, node, "web-qwen-2", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        var test = await PlatformTransferSqlTests.LeaseAsync(store, node, other);
        Assert.NotEqual(run, test.RunId);
        await store.SubmitResultAsync(WebResult(node, "web-qwen-2", test) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent });

        var view = await ops.Alerts.GetAlertsAsync();
        Assert.True(view.HasAlerts);
        Assert.Equal((stopped, "web", AppBindingStopReason.LoginRequired), Assert.Single(view.StoppedBindings) is var one ? (one.BindingId, one.Channel, one.StopReason) : default);
        Assert.Equal(("doubao", "web"), Assert.Single(view.PendingApprovalBindings) is var waiting ? (waiting.PlatformCode, waiting.Channel) : default);
        Assert.Equal([new AppNotCollectedCount("qwen", AppNotCollectedCodes.Citations, 6) { Channel = "web" }], view.NotCollectedLast24Hours);
        var activity = view.ActivityLast24Hours.Single(item => item is { PlatformCode: "qwen", Channel: "web" });
        Assert.Equal((12L, 4L, 1L), (activity.Leases, activity.Successes, activity.LeaseExpirations));
        Assert.Equal(new AppPlatformActivity("qwen", 0, 0, 0, 0), view.ActivityLast24Hours.Single(item => item is { PlatformCode: "qwen", Channel: "app" }));
        Assert.Equal(new AppLowCitationAlert("qwen", "web", 10, 0.4, 6, 0), Assert.Single(view.LowCitationRates));
        Assert.Equal(12L, view.Capacity.Single(item => item is { Capacity.Platform: "qwen", Channel: "web" }).Capacity.WeeklyDemand / 7);
        Assert.True((await MetricsAsync(pool, tenant, "qwen")).Channels[1].LowCitationAlert);
        var body = AppDailyReportRules.Render(new DateOnly(2090, 1, 1), view);
        Assert.Contains("千问（qwen） 网页端：合格率 40%（判定 10 次，无引用 6，不足 80% 0）", body);
        Assert.Contains("Kimi（kimi） 网页端 ", body);
    });
}
