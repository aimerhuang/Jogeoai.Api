using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 绑定按渠道过滤（Trellis 12-21-web-channel-monitoring design 8）：090 之后网页账号（channel='web'）与 App 绑定在同一张表里，
/// 它们不算进 App 的容量、候选、验证熔断、「全部绑定都被拒」与告警；网页产能（<see cref="AppCapacityQuery.ReadWebAsync"/>）只算网页绑定。
/// 隔离库须已执行 001–090。
/// </summary>
public sealed partial class AppLeaseSqlTests
{
    private static async Task<AppPlatformCapacity> WebCapacityAsync(Pool pool, string platform)
    {
        await using var connection = pool.Database.CreateConnection();
        await connection.OpenAsync();
        return AppCapacityQuery.WebCapacities(await AppCapacityQuery.ReadWebAsync(connection, null, default))
            .Single(item => item.Platform == platform);
    }

    [AppChannelMySqlFact]
    public Task WebBindingsAreNeitherAppCapacityNorAppCandidatesAndTheirAlertsNameTheirChannel() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var cycle = await CycleAsync(rig, "网页不占 App", 2, "deepseek");
        var (node, _) = await pool.NodeAsync("channel");
        var appBefore = await CapacityBindingsAsync(pool, "deepseek");
        var webBefore = (await WebCapacityAsync(pool, "deepseek")).ActiveBindings;

        var app = await pool.BindAsync(node, "AI_Apps_4KB", "deepseek");
        var web = await WebBindAsync(pool, node, "deepseek-01", "deepseek", $"web-deepseek-{Guid.NewGuid():N}");

        // Capacity: the App view counts the App binding only, the web view the web binding only.
        Assert.Equal(appBefore + 1, await CapacityBindingsAsync(pool, "deepseek"));
        Assert.Equal(webBefore + 1, (await WebCapacityAsync(pool, "deepseek")).ActiveBindings);

        // Candidates: the waiting node's App binding is a lease candidate for the App tasks, its web account is not.
        var snapshot = await new AppCandidateQuery(pool.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant)).ProbeAsync([node]);
        Assert.NotNull(snapshot);
        Assert.Contains(snapshot.Candidates, candidate => candidate.BindingId == app);
        Assert.DoesNotContain(snapshot.Candidates, candidate => candidate.BindingId == web);

        // Alerts: a stopped web account and a pending one are reported as the web channel's, the App binding as the App's (they were left out until
        // 12-23-domestic-channel-unify, PRD 6: three platforms are now collected on the web first).
        var pending = await pool.Store().ReportBindingsAsync(new AppBindingReportCommand(node, "web-rev",
            [new AppBindingReport("deepseek-02", "deepseek", $"web-pending-{Guid.NewGuid():N}", "camoufox", "152.0.4", "152.0.4", "macOS", "ok", Channel: "web")]));
        var pendingWeb = Assert.Single(pending.Bindings).BindingId;
        Assert.True(await pool.Store().DisableBindingAsync(web, null));
        Assert.True(await pool.Store().DisableBindingAsync(app, null));
        var alerts = await new AppAlertQuery(pool.Database, new AppCapacityQuery(pool.Database)).GetAlertsAsync();
        Assert.Equal("app", alerts.StoppedBindings.Single(alert => alert.BindingId == app).Channel);
        Assert.Equal("web", alerts.StoppedBindings.Single(alert => alert.BindingId == web).Channel);
        Assert.Equal("web", alerts.PendingApprovalBindings.Single(alert => alert.BindingId == pendingWeb).Channel);

        // The operator's binding list keeps both channels and says which is which.
        var listed = await pool.Store().ListBindingsAsync(node, null, null);
        Assert.Equal("app", listed.Single(binding => binding.Id == app).Channel);
        Assert.Equal("web", listed.Single(binding => binding.Id == web).Channel);
        Assert.Equal("web", (await pool.Store().GetBindingAsync(pendingWeb)).Channel);
        _ = cycle;
    });

    [AppChannelMySqlFact]
    public Task AWebAccountsVerificationScreenNeitherTripsNorCountsTowardsTheAppBreaker() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (first, _) = await pool.NodeAsync("web-breaker");
        var (second, _) = await pool.NodeAsync("web-breaker");
        var webA = await WebBindAsync(pool, first, "qwen-01", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        var webB = await WebBindAsync(pool, second, "qwen-02", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        Task<string> PausedAsync() => pool.RowAsync("SELECT paused_at IS NOT NULL FROM collector_app_platform_states WHERE platform_code = 'qwen';");

        // Two web accounts of qwen hit a challenge within the window: the App platform stays open.
        Assert.False((await store.ReportFailureAsync(new AppFailureCommand(first, webA, AppFailureCode.ChallengeRequired, CollectorPhase.Probe, null))).PlatformPaused);
        Assert.False((await store.ReportFailureAsync(new AppFailureCommand(second, webB, AppFailureCode.LoginRequired, CollectorPhase.Probe, null))).PlatformPaused);
        Assert.Equal("0", await PausedAsync());

        // One App binding's challenge is not joined by the web accounts' events either.
        var appA = await pool.BindAsync(first, "AI_Apps_4KB", "qwen");
        Assert.False((await store.ReportFailureAsync(new AppFailureCommand(first, appA, AppFailureCode.ChallengeRequired, CollectorPhase.Probe, null))).PlatformPaused);
        Assert.Equal("0", await PausedAsync());

        // The web side resumed within the window (093 pauses it on its own): the App's count goes on.
        if (await pool.RowAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_web_platform_states';") == "1")
        {
            Assert.True((await store.PausePlatformAsync("qwen", null, default, CycleChannel.Web)));
            Assert.True(await store.ResumePlatformAsync("qwen", null, default, CycleChannel.Web));
            await pool.ExecAsync("DELETE FROM collector_web_platform_states WHERE platform_code = 'qwen';");
        }

        // A second App binding trips it, as before.
        var appB = await pool.BindAsync(second, "AI_Apps_4KB", "qwen");
        Assert.True((await store.ReportFailureAsync(new AppFailureCommand(second, appB, AppFailureCode.ChallengeRequired, CollectorPhase.Probe, null))).PlatformPaused);
        Assert.Equal("1", await PausedAsync());
    });

    [AppChannelMySqlFact]
    public Task AWebAccountRejectedByThePageDoesNotDisableTheAppEntryAndDoesNotKeepItAlive() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("web-reject");
        Task<string> EntryAsync() => pool.RowAsync(
            "SELECT MAX(enabled) FROM collector_platform_entries WHERE platform_code = 'kimi' AND channel = 'consumer_app' AND region = 'cn';");
        var web = await WebBindAsync(pool, node, "kimi-01", "kimi", $"web-kimi-{Guid.NewGuid():N}");
        var app = await pool.BindAsync(node, "AI_Apps_4KB", "kimi");

        // The web account's verdict is not the App's: the entry stays enabled.
        Assert.False((await store.ReportFailureAsync(new AppFailureCommand(node, web, AppFailureCode.EmulatorRejected, CollectorPhase.Probe, null))).PlatformUnavailable);
        Assert.Equal("1", await EntryAsync());

        // The only App binding is rejected: the entry goes, although an active web account of kimi exists.
        var stillActiveWeb = await WebBindAsync(pool, node, "kimi-02", "kimi", $"web-kimi-{Guid.NewGuid():N}");
        Assert.Equal("active", (await pool.BindingAsync(stillActiveWeb)).Split('|')[0]);
        Assert.True((await store.ReportFailureAsync(new AppFailureCommand(node, app, AppFailureCode.EmulatorRejected, CollectorPhase.Probe, null))).PlatformUnavailable);
        Assert.Equal("0", await EntryAsync());
    });

    [AppChannelMySqlFact]
    public Task TheWebCapacityDemandCountsWebTargetsOfEveryTenant() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "网页需求", "doubao");
        for (var i = 0; i < 3; i++) await SeedPromptAsync(rig.Cs, site, $"网页需求：第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        var before = (await WebCapacityAsync(pool, "doubao")).WeeklyDemand;
        // A web target of the brand (written directly: the save path is another workstream's), weekly.
        await pool.ExecAsync("""
            INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled,
                                      created_at, updated_at, monitoring_enabled_at, answer_mode, frequency, frequency_anchor, device)
            SELECT UUID_TO_BIN(UUID()), tenant_id, site_id, @provider, engine, @capture, 'CN', 'zh-CN', @key, TRUE,
                   created_at, updated_at, monitoring_enabled_at, NULL, 'weekly', frequency_anchor, NULL
            FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND provider = @app AND engine = 'doubao';
            """, ("@provider", WebChannelDefinition.Provider), ("@capture", WebChannelDefinition.CaptureMode),
            ("@key", CollectionIdentity.WebTargetKey("doubao")), ("@site", site.ToString()), ("@app", AppChannelDefinition.Provider));
        // No open-tenant list for the web channel: the three prompts count, the App capacity's demand (tenant not open) does not move.
        Assert.Equal(before + 3, (await WebCapacityAsync(pool, "doubao")).WeeklyDemand);
        Assert.Equal(0L, (await new AppCapacityQuery(pool.Database).GetPlatformCapacitiesAsync()).Single(item => item.Platform == "doubao").WeeklyDemand);
        // Every web platform is listed, ernie included.
        await using var connection = pool.Database.CreateConnection();
        await connection.OpenAsync();
        Assert.Equal(WebChannelDefinition.Engines,
            AppCapacityQuery.WebCapacities(await AppCapacityQuery.ReadWebAsync(connection, null, default)).Select(item => item.Platform));
    });

    // The run readers (design 9, review #11): a web-channel cycle run (web_collector) can be filtered by its provider and reports its
    // checks that were not collected, as an App cycle run does.
    [AppChannelMySqlFact]
    public Task AWebChannelCycleRunReportsItsNotCollectedChecks() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var cycle = await CycleAsync(rig, "网页周期", 2, "doubao");
        // The App cycle run stands in for a web one: its target and checks are rewritten to the web channel, one check not collected.
        await pool.ExecAsync("""
            UPDATE run_engines SET provider = @web WHERE run_id = UUID_TO_BIN(@run);
            UPDATE visibility_checks SET provider = @web WHERE run_id = UUID_TO_BIN(@run);
            UPDATE visibility_checks SET status = 'cancelled', error_code = 'DEADLINE_REACHED' WHERE run_id = UUID_TO_BIN(@run) AND prompt_id = UUID_TO_BIN(@prompt);
            """, ("@web", WebChannelDefinition.Provider), ("@run", cycle.Run.ToString()), ("@prompt", cycle.Prompts[0].ToString()));
        var runs = new VisibilityRunQueryStore(pool.Database);
        // One count for both channels, and no provider filter any more (12-23-domestic-channel-unify design 9.3).
        Assert.Equal(1, (await rig.App.CountNotCollectedAsync(rig.Tenant, [cycle.Run, Guid.NewGuid()]))[cycle.Run]);
        Assert.Empty(await rig.App.CountNotCollectedAsync(Guid.NewGuid(), [cycle.Run]));
        var listed = Assert.Single((await runs.ListSiteRunsAsync(rig.Tenant, cycle.Site, null, null, null, null, 10)).Items);
        Assert.Equal(["doubao"], listed.PlatformKeys);
        Assert.Equal((cycle.Run, WebChannelDefinition.Provider, 1), (listed.RunId, listed.Provider, listed.CancelledChecks));
    });
}
