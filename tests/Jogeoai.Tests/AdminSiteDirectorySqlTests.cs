using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 后台全局品牌目录（Trellis 12-11-admin-tenant-brand-directory，AC22–AC23）在隔离库上的行为：真实 Store + 真实 SQL。
/// 「现在」由手动时钟给出，检测的创建与完成时间全部显式写入，所以北京时间 0 点与 24 小时这两条边界可以精确到微秒。
/// 隔离库里有其他用例留下的品牌：每个用例只按自己的租户或带本用例独有片段的名称筛选，结束时删除自己造的数据。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class AdminSiteDirectorySqlTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 20, 3, 0, 0, TimeSpan.Zero);

    // AC22：5 个参数单独与组合；q 对品牌名和主域名都匹配且不区分大小写；没有主域名的品牌可以被名称搜到；已删除租户的品牌不出现。
    [AdminTenantsDatabaseFact]
    public async Task EveryFilterWorksAloneAndCombinedAndBrandsOfDeletedTenantsNeverAppear()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Sites(Clock(Now));
        var main = await s.TenantAsync("目录-主租户");
        var frozen = await s.TenantAsync("目录-冻结租户", TenantStatuses.Frozen);
        var gone = await s.TenantAsync("目录-已删除租户");
        var hostKey = "hostonly" + Guid.NewGuid().ToString("N")[..10];

        // 创建时间依次递减，列表按创建时间倒序就是下面的书写顺序。
        var lost = await s.BrandAsync(gone, $"{s.Token} 已删除租户的品牌", created: "2026-06-01 00:00:05");
        var acme = await s.BrandAsync(main, $"{s.Token} Acme 旗舰", host: $"{s.Token}-acme.example.test", created: "2026-06-01 00:00:04");
        var beta = await s.BrandAsync(main, $"{s.Token} Beta 无域名", host: null, status: "archived", created: "2026-06-01 00:00:03");
        var gamma = await s.BrandAsync(frozen, $"{s.Token} Gamma", host: $"{hostKey}.example.test", created: "2026-06-01 00:00:02");
        var delta = await s.BrandAsync(main, $"{s.Token} Delta", created: "2026-06-01 00:00:01");
        await s.Sql.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", gone.ToString()));

        // 监控：acme 开启，beta 已暂停，gamma、delta 从未建立。失败：acme 在 24 小时内，delta 在 25 小时前。
        await s.ScheduleAsync(main, acme, PromptMonitoringIdentity.ScheduleName, enabled: true);
        await s.ScheduleAsync(main, beta, PromptMonitoringIdentity.ScheduleName, enabled: false);
        await s.ScheduleAsync(gone, lost, PromptMonitoringIdentity.ScheduleName, enabled: true);
        await FailAsync(s, main, acme, Now.AddHours(-2));
        await FailAsync(s, main, delta, Now.AddHours(-25));
        await FailAsync(s, gone, lost, Now.AddHours(-2));

        async Task<Guid[]> IdsAsync(AdminSiteListQuery query)
            => (await store.ListAsync(query with { Q = query.Q ?? s.Token })).Items.Select(item => item.SiteId).ToArray();

        // 不带其他条件：已删除租户的品牌不出现，冻结租户的品牌照常出现。
        Assert.Equal([acme, beta, gamma, delta], await IdsAsync(new()));

        // q：品牌名包含匹配、不区分大小写；通配符按字面匹配。
        Assert.Equal([acme, beta, gamma, delta], await IdsAsync(new(Q: s.Token.ToUpperInvariant())));
        Assert.Equal([acme], await IdsAsync(new(Q: $"{s.Token} ACME")));
        Assert.Empty(await IdsAsync(new(Q: $"{s.Token}%")));
        Assert.Empty(await IdsAsync(new(Q: $"{s.Token}_Acme")));
        // q：主域名也匹配、不区分大小写（下面两个词都只出现在主域名里，名称里没有）。
        Assert.Equal([gamma], await IdsAsync(new(Q: hostKey.ToUpperInvariant())));
        Assert.Equal([acme], await IdsAsync(new(Q: $"{s.Token}-ACME.Example")));
        // 没有主域名的品牌可以被名称搜到。
        var hostless = Assert.Single((await store.ListAsync(new(Q: $"{s.Token} beta"))).Items);
        Assert.Equal((beta, (string?)null, "archived"), (hostless.SiteId, hostless.Host, hostless.Status));

        // tenantId。
        Assert.Equal([acme, beta, delta], await IdsAsync(new(TenantId: main)));
        Assert.Equal([gamma], await IdsAsync(new(TenantId: frozen)));
        Assert.Empty(await IdsAsync(new(TenantId: gone)));
        Assert.Empty((await store.ListAsync(new(TenantId: gone))).Items);

        // status。
        Assert.Equal([acme, gamma, delta], await IdsAsync(new(Status: "active")));
        Assert.Equal([beta], await IdsAsync(new(Status: " archived ")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new(Status: "deleted")));

        // monitoringEnabled：false 同时包含已暂停和从未建立。
        Assert.Equal([acme], await IdsAsync(new(MonitoringEnabled: true)));
        Assert.Equal([beta, gamma, delta], await IdsAsync(new(MonitoringEnabled: false)));

        // hasFailure24h：25 小时前的失败不算。
        Assert.Equal([acme], await IdsAsync(new(HasFailure24h: true)));
        Assert.Equal([beta, gamma, delta], await IdsAsync(new(HasFailure24h: false)));

        // 组合。
        Assert.Equal([acme], await IdsAsync(new(TenantId: main, Status: "active", MonitoringEnabled: true, HasFailure24h: true)));
        Assert.Equal([delta], await IdsAsync(new(TenantId: main, Status: "active", MonitoringEnabled: false, HasFailure24h: false)));
        Assert.Equal([beta], await IdsAsync(new(TenantId: main, Status: "archived", MonitoringEnabled: false)));
        Assert.Empty(await IdsAsync(new(Status: "archived", HasFailure24h: true)));
        Assert.Empty(await IdsAsync(new(TenantId: frozen, MonitoringEnabled: true)));
        Assert.Equal([gamma], await IdsAsync(new(Q: hostKey, TenantId: frozen, Status: "active", MonitoringEnabled: false, HasFailure24h: false)));

        // 每行带所属租户；筛出来的行显示的状态与筛选条件一致。
        var rows = (await store.ListAsync(new(Q: s.Token))).Items.ToDictionary(item => item.SiteId);
        Assert.Equal((frozen, $"{s.Token} 目录-冻结租户", TenantStatuses.Frozen), (rows[gamma].TenantId, rows[gamma].TenantName, rows[gamma].TenantStatus));
        Assert.Equal((main, $"{s.Token} 目录-主租户", TenantStatuses.Active), (rows[acme].TenantId, rows[acme].TenantName, rows[acme].TenantStatus));
        Assert.Equal(($"{s.Token} Acme 旗舰", $"{s.Token}-acme.example.test", "active", new DateTimeOffset(2026, 6, 1, 0, 0, 4, TimeSpan.Zero)),
            (rows[acme].Name, rows[acme].Host, rows[acme].Status, rows[acme].CreatedAt));
        Assert.Equal(("enabled", "paused", "none", "none"),
            (rows[acme].MonitoringState, rows[beta].MonitoringState, rows[gamma].MonitoringState, rows[delta].MonitoringState));
        Assert.Equal((true, false, false, false),
            (rows[acme].HasFailure24h, rows[beta].HasFailure24h, rows[gamma].HasFailure24h, rows[delta].HasFailure24h));
    }

    // F3.4：按创建时间倒序、同一时间按标识倒序；翻页途中新建的品牌不进入后续页。
    [AdminTenantsDatabaseFact]
    public async Task PagingIsStableWhileBrandsAreCreated()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Sites(Clock(Now));
        var tenant = await s.TenantAsync("目录-翻页");
        var brands = new List<(Guid Id, string Created)>();
        // 第 2、3 个品牌的创建时间相同，顺序只能靠标识决定。
        foreach (var created in new[] { "2026-06-01 00:00:00", "2026-06-01 00:00:01", "2026-06-01 00:00:01", "2026-06-01 00:00:02", "2026-06-01 00:00:03" })
            brands.Add((await s.BrandAsync(tenant, $"翻页品牌 {brands.Count}", created: created), created));
        var expected = brands.OrderByDescending(brand => brand.Created, StringComparer.Ordinal)
            .ThenByDescending(brand => brand.Id.ToString("N"), StringComparer.Ordinal).Select(brand => brand.Id).ToArray();

        var first = await store.ListAsync(new(TenantId: tenant, Limit: 2));
        Assert.Equal(expected[..2], first.Items.Select(item => item.SiteId));
        Assert.NotNull(first.NextCursor);

        var late = await s.BrandAsync(tenant, "翻页品牌 新建", created: "2026-06-02 00:00:00");
        var second = await store.ListAsync(new(TenantId: tenant, Limit: 2, Cursor: first.NextCursor));
        Assert.Equal(expected[2..4], second.Items.Select(item => item.SiteId));
        var third = await store.ListAsync(new(TenantId: tenant, Limit: 2, Cursor: second.NextCursor));
        Assert.Equal(expected[4..], third.Items.Select(item => item.SiteId));
        Assert.Null(third.NextCursor);

        // 从头再查：新品牌在最前面；恰好取完时没有下一页。
        var fresh = await store.ListAsync(new(TenantId: tenant, Limit: 6));
        Assert.Equal(expected.Prepend(late), fresh.Items.Select(item => item.SiteId));
        Assert.Null(fresh.NextCursor);
        // 无法解析的游标是 400。
        await AdminUsersSql.AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new(TenantId: tenant, Cursor: "not-a-cursor")));
    }

    // AC23：活跃提问数、启用目标数、每日监控三种状态、最近采集时间与数据库一致。
    [AdminTenantsDatabaseFact]
    public async Task PromptsTargetsMonitoringStateAndLastCollectionMatchTheDatabase()
    {
        await using var s = new AdminTenantsScope();
        var tenant = await s.TenantAsync("目录-取值");
        const string mainPlan = PromptMonitoringIdentity.ScheduleName;
        const string appPlan = PromptMonitoringIdentity.AppScheduleName;

        // 计数：3 个活跃提问（另有停用、归档各 1 个），2 个启用的平台（另有 1 个停用；豆包有平台目标与旧渠道目标各一行，只计一次，
        // 12-23-domestic-channel-unify PRD 6）。品牌归档不影响这两个数字。
        var counted = await s.BrandAsync(tenant, "取值-计数", status: "archived");
        for (var index = 0; index < 3; index++) await s.PromptAsync(counted);
        await s.PromptAsync(counted, enabled: false);
        await s.PromptAsync(counted, archived: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, counted, "cloro", "chatgpt", "US", "en-US", enabled: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, counted, "doubao_api", "doubao", "CN", "zh-CN", enabled: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, counted, DomesticPlatformDefinition.Provider, "doubao", "CN", "zh-CN", enabled: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, counted, "cloro", "perplexity", "US", "en-US", enabled: false);

        // 每日监控状态的各种组合。
        var mainOn = await s.BrandAsync(tenant, "取值-主计划开启");
        var mainOff = await s.BrandAsync(tenant, "取值-主计划暂停");
        var nothing = await s.BrandAsync(tenant, "取值-没有计划");
        var nightOnly = await s.BrandAsync(tenant, "取值-只有凌晨计划");
        var appOn = await s.BrandAsync(tenant, "取值-只有 App 计划");
        var appOff = await s.BrandAsync(tenant, "取值-App 计划暂停");
        var mainWins = await s.BrandAsync(tenant, "取值-主计划暂停且 App 开启");
        var duplicated = await s.BrandAsync(tenant, "取值-两条主计划");
        var eveningOnly = await s.BrandAsync(tenant, "取值-只有 App 晚间计划");
        // 只选国内平台的品牌没有主计划：按国内平台计划算，它取代的 App 计划已停用，不影响状态（12-23-domestic-channel-unify design 11.1）。
        var domesticOn = await s.BrandAsync(tenant, "取值-只有国内平台计划");
        var domesticOff = await s.BrandAsync(tenant, "取值-国内平台计划暂停");
        await s.ScheduleAsync(tenant, domesticOn, PromptMonitoringIdentity.DomesticScheduleName, enabled: true);
        await s.ScheduleAsync(tenant, domesticOn, appPlan, enabled: false);
        await s.ScheduleAsync(tenant, domesticOff, PromptMonitoringIdentity.DomesticScheduleName, enabled: false);
        await s.ScheduleAsync(tenant, mainOn, mainPlan, enabled: true);
        await s.ScheduleAsync(tenant, mainOn, PromptMonitoringIdentity.NightScheduleName, enabled: false);
        await s.ScheduleAsync(tenant, mainOff, mainPlan, enabled: false);
        await s.ScheduleAsync(tenant, nightOnly, PromptMonitoringIdentity.NightScheduleName, enabled: true);
        await s.ScheduleAsync(tenant, appOn, appPlan, enabled: true);
        await s.ScheduleAsync(tenant, appOff, appPlan, enabled: false);
        await s.ScheduleAsync(tenant, mainWins, mainPlan, enabled: false);
        await s.ScheduleAsync(tenant, mainWins, appPlan, enabled: true);
        // 同名计划取最早的一条：早的那条已暂停，晚的那条开启，结果是已暂停。
        await s.ScheduleAsync(tenant, duplicated, mainPlan, enabled: false, created: "2026-06-01 00:00:00");
        await s.ScheduleAsync(tenant, duplicated, mainPlan, enabled: true, created: "2026-06-02 00:00:00");
        await s.ScheduleAsync(tenant, eveningOnly, PromptMonitoringIdentity.AppEveningScheduleName, enabled: true);

        var closed = await RowsAsync(s.Sites(Clock(Now)));
        var open = await RowsAsync(s.Sites(Clock(Now), [Guid.NewGuid(), tenant]));
        Assert.Equal((3, 2, "archived", "none"), (closed[counted].ActivePrompts, closed[counted].EnabledTargets, closed[counted].Status, closed[counted].MonitoringState));
        Assert.Equal((0, 0), (closed[nothing].ActivePrompts, closed[nothing].EnabledTargets));

        var whenClosed = new Dictionary<Guid, string>
        {
            [mainOn] = "enabled", [mainOff] = "paused", [nothing] = "none", [nightOnly] = "none", [appOn] = "none", [appOff] = "none",
            [mainWins] = "paused", [duplicated] = "paused", [eveningOnly] = "none", [counted] = "none",
            [domesticOn] = "enabled", [domesticOff] = "paused",
        };
        // 租户在 App 开放名单里时，没有主计划的品牌按 App 计划算；有主计划的仍按主计划。
        var whenOpen = new Dictionary<Guid, string>(whenClosed) { [appOn] = "enabled", [appOff] = "paused" };
        Assert.Equal(whenClosed.OrderBy(pair => pair.Key), closed.ToDictionary(pair => pair.Key, pair => pair.Value.MonitoringState).OrderBy(pair => pair.Key));
        Assert.Equal(whenOpen.OrderBy(pair => pair.Key), open.ToDictionary(pair => pair.Key, pair => pair.Value.MonitoringState).OrderBy(pair => pair.Key));

        // 筛选用的是同一个表达式：筛出来的正是显示为 enabled 的那些行。
        foreach (var (store, states) in new[] { (s.Sites(Clock(Now)), whenClosed), (s.Sites(Clock(Now), [tenant]), whenOpen) })
        {
            var enabled = (await store.ListAsync(new(TenantId: tenant, MonitoringEnabled: true))).Items.Select(item => item.SiteId);
            var others = (await store.ListAsync(new(TenantId: tenant, MonitoringEnabled: false))).Items.Select(item => item.SiteId);
            Assert.Equal(states.Where(pair => pair.Value == "enabled").Select(pair => pair.Key).Order(), enabled.Order());
            Assert.Equal(states.Where(pair => pair.Value != "enabled").Select(pair => pair.Key).Order(), others.Order());
        }
        // 租户详情里的品牌列表用同一个表达式，状态与目录逐个相同。
        foreach (var (tenants, states) in new[] { (s.Tenants(), whenClosed), (s.Tenants(open: [tenant]), whenOpen) })
        {
            var brands = (await tenants.GetAsync(tenant)).Brands.Items;
            Assert.Equal(states.OrderBy(pair => pair.Key), brands.ToDictionary(brand => brand.SiteId, brand => brand.MonitoringState).OrderBy(pair => pair.Key));
            var detail = brands.Single(brand => brand.SiteId == counted);
            Assert.Equal((3, 2), (detail.ActivePrompts, detail.EnabledTargets));
        }

        // 最近采集时间：最近一条成功检测的完成时间；之后的失败与未采集不算；没有成功检测时为空。
        var prompt = await s.PromptAsync(mainOn);
        var (run, target) = await s.RunAsync(tenant, mainOn, "partial_failed", Now.AddDays(-4));
        var latest = Now.AddDays(-1).AddTicks(1_234_560);
        await s.CheckAsync(tenant, mainOn, run, target, prompt, AdminTenantsScope.Api, "succeeded", Now.AddDays(-3), Now.AddDays(-3));
        await s.CheckAsync(tenant, mainOn, run, target, prompt, AdminTenantsScope.App, "succeeded", Now.AddDays(-2), latest);
        await s.CheckAsync(tenant, mainOn, run, target, prompt, AdminTenantsScope.App, "cancelled", Now.AddHours(-3), Now.AddHours(-2));
        await s.CheckAsync(tenant, mainOn, run, target, prompt, AdminTenantsScope.Api, "failed", Now.AddHours(-2), Now.AddHours(-1));
        // 没有完成时间的失败（到达记录的 captured_at 为空）创建得再晚也不参与。
        await s.CheckAsync(tenant, mainOn, run, target, prompt, AdminTenantsScope.Api, "failed", Now.AddMinutes(-30), null);
        var failedPrompt = await s.PromptAsync(mainOff);
        var (failedRun, failedTarget) = await s.RunAsync(tenant, mainOff, "partial_failed", Now.AddDays(-1));
        await s.CheckAsync(tenant, mainOff, failedRun, failedTarget, failedPrompt, AdminTenantsScope.Api, "failed", Now.AddHours(-5), Now.AddHours(-5));

        var collected = await RowsAsync(s.Sites(Clock(Now)));
        Assert.Equal(latest, collected[mainOn].LastCollectedAt);
        Assert.Null(collected[mainOff].LastCollectedAt);
        Assert.Null(collected[nothing].LastCollectedAt);
        Assert.Equal(latest.UtcDateTime, await s.Sql.ValueAsync(
            "SELECT MAX(captured_at) FROM visibility_checks WHERE site_id = UUID_TO_BIN(@site) AND status = 'succeeded';", ("@site", mainOn.ToString())));

        async Task<Dictionary<Guid, AdminSiteListItem>> RowsAsync(AdminSiteDirectoryStore store)
            => (await store.ListAsync(new(TenantId: tenant))).Items.ToDictionary(item => item.SiteId);
    }

    // AC23：今日 5 个数字以北京时间 0 点为界；cancelled 计入未采集；与租户侧任务透视（不套用模型显示开关）逐项相等。
    [AdminTenantsDatabaseFact]
    public async Task TodayNumbersSplitAtBeijingMidnightAndEqualTheTenantTaskStatus()
    {
        await using var s = new AdminTenantsScope();
        // 北京时间 2026-08-20 00:00:00。
        var midnight = new DateTimeOffset(2026, 8, 19, 16, 0, 0, TimeSpan.Zero);
        var tenant = await s.TenantAsync("目录-今日");
        var site = await s.BrandAsync(tenant, "今日-有检测");
        var quiet = await s.BrandAsync(tenant, "今日-无检测");
        var prompt = await s.PromptAsync(site);
        var (active, activeTarget) = await s.RunAsync(tenant, site, "running", midnight.AddHours(-3));
        var (done, doneTarget) = await s.RunAsync(tenant, site, "partial_failed", midnight.AddDays(-2));
        var api = AdminTenantsScope.Api;
        var app = AdminTenantsScope.App;
        var web = AdminTenantsScope.Web;

        // 成功：按完成时间归日。0 点前一秒属于前一天，0 点整与 0 点后一秒属于当天。
        await DoneAsync(api, "succeeded", midnight.AddHours(-5), midnight.AddSeconds(-1));
        await DoneAsync(api, "succeeded", midnight.AddHours(-5), midnight);
        await DoneAsync(app, "succeeded", midnight.AddHours(-5), midnight.AddSeconds(1));
        // 失败：有完成时间按完成时间，没有的按创建时间。
        await DoneAsync(api, "failed", midnight.AddHours(-2), midnight.AddMinutes(10));
        await DoneAsync(api, "failed", midnight.AddSeconds(-1), null);
        await DoneAsync(web, "failed", midnight.AddMinutes(5), null);
        // 未采集（cancelled）。
        await DoneAsync(app, "cancelled", midnight.AddHours(1), midnight.AddHours(1));
        await DoneAsync(app, "cancelled", midnight.AddMinutes(-30), null);
        // 已结束的 Run 里遗留的 pending 检测不是实时任务。
        await DoneAsync(api, "pending", midnight.AddHours(-1), null);

        // 排队中 2（API pending、App 任务待领取），执行中 3（API running、App 采集中、网页已领取）；不分哪天创建。
        await LiveAsync(api, "pending");
        await LiveAsync(api, "running");
        await s.CollectorTaskAsync(tenant, active, await LiveAsync(app, "pending"), "qwen", "consumer_app", "pending");
        await s.CollectorTaskAsync(tenant, active, await LiveAsync(app, "pending"), "qwen", "consumer_app", "collecting");
        await s.CollectorTaskAsync(tenant, active, await LiveAsync(web, "pending"), "deepseek", "consumer_web", "leased");

        // 0 点前一秒：今日是 19 日（北京时间）。
        var before = await RowsAsync(midnight.AddSeconds(-1));
        Assert.Equal(new AdminSiteTodayChecksView(Completed: 1, Queued: 2, Running: 3, Failed: 1, NotCollected: 1), before[site].Today);
        // 0 点后一秒起：今日是 20 日。
        foreach (var now in new[] { midnight.AddSeconds(1), midnight.AddHours(2), midnight.AddHours(24).AddTicks(-10) })
        {
            var after = await RowsAsync(now);
            Assert.Equal(new AdminSiteTodayChecksView(Completed: 2, Queued: 2, Running: 3, Failed: 2, NotCollected: 1), after[site].Today);
            Assert.Equal(new AdminSiteTodayChecksView(0, 0, 0, 0, 0), after[quiet].Today);
            Assert.Equal((false, (DateTimeOffset?)null), (after[quiet].HasFailure24h, after[quiet].LastCollectedAt));
        }
        // 再过一天：今日的三个区间数字归零，实时的两个数字不变。
        var nextDay = await RowsAsync(midnight.AddHours(24));
        Assert.Equal(new AdminSiteTodayChecksView(Completed: 0, Queued: 2, Running: 3, Failed: 0, NotCollected: 0), nextDay[site].Today);
        Assert.Equal(midnight.AddSeconds(1), nextDay[site].LastCollectedAt);

        // 与租户侧任务透视同口径：同一个北京时间自然日、不排除任何模型（collectionScope=all）时，5 个数字逐项相等。
        var analytics = new AnalyticsQueryStore(s.Sql.Database, new AnalysisStore(s.Sql.Database));
        foreach (var now in new[] { midnight.AddSeconds(-1), midnight.AddHours(2) })
        {
            var (from, to) = AdminSiteRules.BeijingDay(now);
            var mine = await analytics.MonitoringTaskStatusAsync(tenant, site, new AnalyticsFilterRequest(From: from, To: to, CollectionScope: "all"));
            var row = (await RowsAsync(now))[site];
            Assert.Equal(new AdminSiteTodayChecksView(mine.Window.Completed, mine.Live.Queued, mine.Live.Running, mine.Window.Failed, mine.Window.NotCollected),
                row.Today);
            // 不是在比较一堆零。
            Assert.True(row.Today is { Completed: > 0, Queued: > 0, Running: > 0, Failed: > 0, NotCollected: > 0 });
        }

        Task<Guid> DoneAsync(AdminTenantsScope.Source source, string status, DateTimeOffset created, DateTimeOffset? captured)
            => s.CheckAsync(tenant, site, done, doneTarget, prompt, source, status, created, captured);

        Task<Guid> LiveAsync(AdminTenantsScope.Source source, string status)
            => s.CheckAsync(tenant, site, active, activeTarget, prompt, source, status, midnight.AddHours(-3), null);

        async Task<Dictionary<Guid, AdminSiteListItem>> RowsAsync(DateTimeOffset now)
            => (await s.Sites(Clock(now)).ListAsync(new(TenantId: tenant))).Items.ToDictionary(item => item.SiteId);
    }

    // AC23：近 24 小时失败标记恰好覆盖最近 24 小时；failed 与 cancelled 都算；之后补采成功不会让它变回否。
    [AdminTenantsDatabaseFact]
    public async Task TheFailureFlagCoversExactlyTheLastTwentyFourHoursAndCountsCancelled()
    {
        await using var s = new AdminTenantsScope();
        var at = new DateTimeOffset(2026, 8, 18, 5, 0, 0, TimeSpan.Zero);
        var tenant = await s.TenantAsync("目录-失败标记");
        var failedOnly = await s.BrandAsync(tenant, "标记-失败");
        var cancelledOnly = await s.BrandAsync(tenant, "标记-未采集");
        var succeededOnly = await s.BrandAsync(tenant, "标记-只有成功");
        var recovered = await s.BrandAsync(tenant, "标记-失败后补采成功");
        var untouched = await s.BrandAsync(tenant, "标记-没有检测");

        // failed 没有完成时间，按创建时间落位；cancelled 有完成时间，按完成时间落位（创建时间更早）。
        await FailAsync(s, tenant, failedOnly, at);
        await FailAsync(s, tenant, cancelledOnly, at.AddHours(-6), "cancelled", capturedAt: at);
        await FailAsync(s, tenant, succeededOnly, at, "succeeded", capturedAt: at);
        await FailAsync(s, tenant, recovered, at);
        await FailAsync(s, tenant, recovered, at.AddMinutes(30), "succeeded", capturedAt: at.AddHours(1));

        // 失败后一小时。
        Assert.Equal([failedOnly, cancelledOnly, recovered], await FlaggedAsync(at.AddHours(1)));
        // 恰好 24 小时后：窗口是 [at, at + 24h)，仍然算。
        Assert.Equal([failedOnly, cancelledOnly, recovered], await FlaggedAsync(at.AddHours(24)));
        // 再过一微秒就不算了。
        Assert.Empty(await FlaggedAsync(at.AddHours(24).AddTicks(10)));
        // 失败发生之前当然也没有。
        Assert.Empty(await FlaggedAsync(at.AddSeconds(-1)));

        async Task<Guid[]> FlaggedAsync(DateTimeOffset now)
        {
            var store = s.Sites(Clock(now));
            var rows = (await store.ListAsync(new(TenantId: tenant))).Items;
            Assert.Equal(5, rows.Count);
            var flagged = rows.Where(row => row.HasFailure24h).Select(row => row.SiteId).ToArray();
            // 筛选与每行的标记是同一个表达式。
            Assert.Equal(flagged.Order(), (await store.ListAsync(new(TenantId: tenant, HasFailure24h: true))).Items.Select(row => row.SiteId).Order());
            Assert.Equal(rows.Select(row => row.SiteId).Except(flagged).Order(),
                (await store.ListAsync(new(TenantId: tenant, HasFailure24h: false))).Items.Select(row => row.SiteId).Order());
            Assert.False(rows.Single(row => row.SiteId == untouched).HasFailure24h);
            // 按建品牌的先后（failedOnly、cancelledOnly、succeededOnly、recovered）返回，便于和期望值直接比较。
            return new[] { failedOnly, cancelledOnly, succeededOnly, recovered }.Where(site => flagged.Any(id => id == site)).ToArray();
        }
    }

    /// <summary>给品牌造一条指定状态的检测（默认 failed、没有完成时间），所在 Run 在检测创建前 5 分钟建立且已结束。</summary>
    private static async Task FailAsync(AdminTenantsScope s, Guid tenant, Guid site, DateTimeOffset createdAt, string status = "failed",
        DateTimeOffset? capturedAt = null)
    {
        var prompt = await s.PromptAsync(site);
        var (run, target) = await s.RunAsync(tenant, site, "partial_failed", createdAt.AddMinutes(-5));
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Api, status, createdAt, capturedAt);
    }

    private static AuthLoginThrottleTests.ManualTimeProvider Clock(DateTimeOffset now) => new(now);
}
