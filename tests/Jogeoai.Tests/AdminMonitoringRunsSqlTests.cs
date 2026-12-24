using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 全平台轮次列表（Trellis 12-12-admin-monitoring-overview，第 3 波）在隔离库上的行为：每个筛选参数、默认时间范围（D1）、互斥参数（D5）、
/// 系统租户、游标翻页、行内容与参数校验。「现在」由手动时钟给出，每个用例开始时库里只有系统租户的迁移种子。
/// </summary>
[Collection(AdminMonitoringSqlCollection.Name)]
public sealed class AdminMonitoringRunsSqlTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 20, 4, 0, 0, TimeSpan.Zero);
    private static readonly AdminMonitoringScope.Source DeepseekApi = new("deepseek_api", "deepseek", "api", "api_response");

    // state 三个取值、status 多值与交集、交集为空；默认时间范围：active 不限时间，finished / all 最近 24 小时；只传一端；跨度上限。
    [AdminMonitoringDatabaseFact]
    public async Task StateStatusAndTheDefaultTimeRange()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("状态");
        var site = await s.BrandAsync(tenant, "状态品牌");
        async Task<Guid> Run(string status, TimeSpan age) => (await s.RunAsync(tenant, site, status, Now - age, [AdminMonitoringScope.Api])).Run;
        var queuedOld = await Run("queued", TimeSpan.FromDays(3));
        var runningNew = await Run("running", TimeSpan.FromHours(1));
        var succeeded = await Run("succeeded", TimeSpan.FromHours(2));
        var partial = await Run("partial_failed", TimeSpan.FromHours(3));
        var cancelled = await Run("cancelled", TimeSpan.FromHours(4));
        var failedOld = await Run("failed", TimeSpan.FromHours(30));
        var store = s.Store(Now);
        async Task<Guid[]> Ids(AdminMonitoringRunsQuery query) => (await store.ListRunsAsync(query)).Items.Select(item => item.RunId).ToArray();

        // 验收标准 5：state=active 不传时间范围时，能列出创建于 24 小时以前的进行中轮次。
        Assert.Equal([runningNew, queuedOld], await Ids(new()));
        Assert.Equal([runningNew, queuedOld], await Ids(new(State: " Active ")));
        // finished 与 all 默认只含最近 24 小时。
        Assert.Equal([succeeded, partial, cancelled], await Ids(new(State: "finished")));
        Assert.Equal([runningNew, succeeded, partial, cancelled], await Ids(new(State: "all")));
        // status 可多值，与 state 取交集；交集为空时返回空页。
        Assert.Equal([partial], await Ids(new(State: "all", Status: ["failed", "partial_failed"])));
        Assert.Equal([partial, failedOld], await Ids(new(State: "all", Status: ["failed", "partial_failed"], From: Now.AddDays(-2), To: Now)));
        // 只传 from 时 to = from + 24 小时：[现在 − 2 天, 现在 − 1 天) 里只有 30 小时前的那个。
        Assert.Equal([failedOld], await Ids(new(State: "all", Status: ["failed", "partial_failed"], From: Now.AddDays(-2))));
        Assert.Equal([runningNew, queuedOld], await Ids(new(Status: ["queued", "running", "succeeded"])));
        var empty = await store.ListRunsAsync(new(State: "active", Status: ["succeeded"]));
        Assert.Equal((0, (string?)null), (empty.Items.Count, empty.NextCursor));
        // 只传 to：from = to − 24 小时；只传 from：to = min(from + 24 小时, 现在)。区间左闭右开。
        Assert.Equal([succeeded, partial, cancelled], await Ids(new(State: "all", To: Now.AddHours(-1))));
        Assert.Equal([failedOld], await Ids(new(State: "all", From: Now.AddHours(-31))));
        Assert.Equal([runningNew, succeeded, partial, cancelled], await Ids(new(State: "all", From: Now.AddHours(-12))));
        // active 也可以显式限定时间范围。
        Assert.Equal([runningNew], await Ids(new(From: Now.AddHours(-2), To: Now)));
        Assert.Equal([queuedOld], await Ids(new(From: Now.AddDays(-4), To: Now.AddDays(-2))));

        // 跨度刚好 7 天可以，超过 7 天、from 不早于 to、未知的 state / status 都是 INVALID_QUERY。
        Assert.Equal([runningNew, queuedOld], await Ids(new(From: Now.AddDays(-7), To: Now)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(From: Now.AddDays(-7).AddTicks(-10), To: Now)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "all", From: Now, To: Now)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "done")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(Status: ["running", "stuck"])));
    }

    // tenantId、siteId、provider（多 Provider 的轮次按其中任意一个都能命中）；系统租户默认排除，显式传系统租户的 tenantId 时以它为准（D5）；
    // 已删除租户的轮次永远不出现。
    [AdminMonitoringDatabaseFact]
    public async Task TenantSiteProviderAndSystemTenants()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var a = await s.TenantAsync("甲");
        var b = await s.TenantAsync("乙");
        var gone = await s.TenantAsync("已删除");
        var a1 = await s.BrandAsync(a, "甲一");
        var a2 = await s.BrandAsync(a, "甲二");
        var b1 = await s.BrandAsync(b, "乙一");
        var system = await s.BrandAsync(PublicRankingDefinition.TenantId, "榜单");
        var multi = (await s.RunAsync(a, a1, "running", Now.AddMinutes(-10), [AdminMonitoringScope.Api, DeepseekApi])).Run;
        var app = (await s.RunAsync(a, a2, "running", Now.AddMinutes(-20), [AdminMonitoringScope.App])).Run;
        var web = (await s.RunAsync(b, b1, "queued", Now.AddMinutes(-30), [AdminMonitoringScope.Web])).Run;
        var sys = (await s.RunAsync(PublicRankingDefinition.TenantId, system, "running", Now.AddMinutes(-40), [AdminMonitoringScope.Cloro])).Run;
        await s.RunAsync(gone, await s.BrandAsync(gone, "已删除品牌"), "running", Now.AddMinutes(-5), [AdminMonitoringScope.Api]);
        await s.DeleteTenantAsync(gone);
        var store = s.Store(Now);
        async Task<Guid[]> Ids(AdminMonitoringRunsQuery query) => (await store.ListRunsAsync(query)).Items.Select(item => item.RunId).ToArray();

        Assert.Equal([multi, app, web], await Ids(new()));
        Assert.Equal([multi, app, web, sys], await Ids(new(IncludeSystemTenants: true)));
        Assert.Equal([multi, app], await Ids(new(TenantId: a)));
        Assert.Equal([app], await Ids(new(SiteId: a2)));
        Assert.Empty(await Ids(new(TenantId: a, SiteId: b1)));
        Assert.Empty(await Ids(new(TenantId: gone)));
        Assert.Empty(await Ids(new(TenantId: Guid.NewGuid())));
        // 验收标准 6 的后半：含多个 Provider 的轮次按其中任意一个都能命中。
        Assert.Equal([multi], await Ids(new(Provider: "doubao_api")));
        Assert.Equal([multi], await Ids(new(Provider: " DeepSeek_API ")));
        Assert.Equal([app], await Ids(new(Provider: "app_collector")));
        Assert.Equal([web], await Ids(new(Provider: "domestic_collector")));
        Assert.Empty(await Ids(new(Provider: "cloro")));
        Assert.Equal([sys], await Ids(new(Provider: "cloro", IncludeSystemTenants: true)));
        Assert.Empty(await Ids(new(Provider: "packy_kimi")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(Provider: "openai")));
        // 验收标准 7：显式传系统租户的 tenantId 且未开系统租户开关时，照常返回该租户的数据。
        Assert.Equal([sys], await Ids(new(TenantId: PublicRankingDefinition.TenantId)));
        Assert.Equal([sys], await Ids(new(SiteId: system, TenantId: PublicRankingDefinition.TenantId)));
        // 只传系统租户的品牌、不传租户时，开关照常生效。
        Assert.Empty(await Ids(new(SiteId: system)));
        var row = (await store.ListRunsAsync(new(TenantId: PublicRankingDefinition.TenantId))).Items.Single();
        Assert.True(row.Tenant.IsSystemTenant);
        Assert.False((await store.ListRunsAsync(new(TenantId: a))).Items[0].Tenant.IsSystemTenant);
    }

    // 12-23-domestic-channel-unify design 9.5：平台、渠道、备用补采的筛选与行内容。国内平台轮次的目标只到平台，渠道与 Provider 以检测为准；
    // 几个条件同时给出时必须由同一平台满足。
    [AdminMonitoringDatabaseFact]
    public async Task PlatformChannelAndBackupFiltersReadTheChecksOfDomesticRuns()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("平台筛选");
        var site = await s.BrandAsync(tenant, "平台筛选品牌");
        var prompt = await s.PromptAsync(site);
        async Task<Guid> Domestic(int age, params (string Platform, bool App, bool Backup)[] items)
        {
            var (run, targets) = await s.RunAsync(tenant, site, "running", Now.AddMinutes(-age), [.. items.Select(item => AdminMonitoringScope.Platform(item.Platform))]);
            foreach (var (item, target) in items.Zip(targets))
            {
                var check = await s.CheckAsync(tenant, site, run, target, prompt, new(item.App ? "app_collector" : "web_collector", item.Platform, item.App ? "app" : "scraped",
                    "observed_surface"), "pending", Now.AddMinutes(-age), null);
                await s.CollectorTaskAsync(tenant, run, check, item.Platform, item.App ? "consumer_app" : "consumer_web", "pending", Now.AddMinutes(-age),
                    routeRole: item.Backup ? "backup" : "primary");
            }
            return run;
        }
        // doubao 由 App 采、qwen 转到了 App 备用；doubao 转到网页备用；全部主渠道。
        var mixed = await Domestic(10, ("doubao", true, false), ("qwen", true, true));
        var moved = await Domestic(20, ("doubao", false, true), ("deepseek", true, false));
        var plain = await Domestic(30, ("qwen", false, false), ("deepseek", true, false));
        var foreign = (await s.RunAsync(tenant, site, "running", Now.AddMinutes(-40), [AdminMonitoringScope.Cloro, DeepseekApi])).Run;
        var legacy = (await s.RunAsync(tenant, site, "running", Now.AddMinutes(-50), [AdminMonitoringScope.App])).Run;
        var desktop = (await s.RunAsync(tenant, site, "running", Now.AddMinutes(-60), [AdminMonitoringScope.Web])).Run;
        var store = s.Store(Now);
        async Task<Guid[]> Ids(AdminMonitoringRunsQuery query) => (await store.ListRunsAsync(query)).Items.Select(item => item.RunId).ToArray();

        Assert.Equal([mixed, moved, plain, foreign, legacy, desktop], await Ids(new()));
        Assert.Equal([mixed, moved], await Ids(new(Platform: " DouBao ")));
        Assert.Equal([moved, plain, foreign, desktop], await Ids(new(Platform: "deepseek")));
        Assert.Equal([mixed, moved, plain, legacy], await Ids(new(Channel: "app")));
        Assert.Equal([moved, plain, desktop], await Ids(new(Channel: "WEB")));
        Assert.Equal([foreign], await Ids(new(Channel: "api")));
        Assert.Equal([mixed, legacy], await Ids(new(Platform: "qwen", Channel: "app")));
        Assert.Equal([moved], await Ids(new(Platform: "doubao", Channel: "web")));
        Assert.Empty(await Ids(new(Platform: "doubao", Channel: "api")));
        // Provider 改查检测：国内平台轮次按实际渠道命中，不再按目标上的 domestic_platform。
        Assert.Equal([mixed, moved, plain, legacy], await Ids(new(Provider: "app_collector")));
        Assert.Equal([moved, plain], await Ids(new(Provider: "web_collector")));
        Assert.Empty(await Ids(new(Provider: "web_collector", Channel: "app")));
        Assert.Equal([mixed, moved], await Ids(new(BackupOnly: true)));
        Assert.Equal([mixed], await Ids(new(BackupOnly: true, Platform: "qwen")));
        Assert.Equal([moved], await Ids(new(BackupOnly: true, Channel: "web")));
        Assert.Empty(await Ids(new(BackupOnly: true, Platform: "doubao", Channel: "app")));
        // 备用补采与 Provider 同时筛选时看补采的那条检测：mixed 的备用在 App、moved 的备用在网页端，moved 里由 App 采集的 deepseek 不算。
        Assert.Equal([mixed], await Ids(new(BackupOnly: true, Provider: "app_collector")));
        Assert.Equal([moved], await Ids(new(BackupOnly: true, Provider: "web_collector")));
        Assert.Empty(await Ids(new(BackupOnly: true, Channel: "api")));
        foreach (var invalid in new AdminMonitoringRunsQuery[] { new(Platform: "豆包"), new(Channel: "platform"), new(Provider: "domestic_platform") })
            await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(invalid));

        var rows = (await store.ListRunsAsync(new())).Items.ToDictionary(item => item.RunId);
        Assert.Equal(("app", "app_collector", 1L), (string.Join(",", rows[mixed].Channels), string.Join(",", rows[mixed].Providers), rows[mixed].BackupTasks));
        Assert.Equal(("app,web", "app_collector,web_collector", 1L), (string.Join(",", rows[moved].Channels), string.Join(",", rows[moved].Providers), rows[moved].BackupTasks));
        Assert.Equal(("app,web", 0L), (string.Join(",", rows[plain].Channels), rows[plain].BackupTasks));
        Assert.Equal(("api", "cloro,deepseek_api", 0L), (string.Join(",", rows[foreign].Channels), string.Join(",", rows[foreign].Providers), rows[foreign].BackupTasks));
    }

    // minFailureRate：只看已结束且总数大于 0 的轮次，边界相等时命中，未采集计入失败率；与 state=active 同传报错。
    // stuckMinutes：只看创建时间足够早的进行中轮次；与 state=finished 同传报错。
    [AdminMonitoringDatabaseFact]
    public async Task MinFailureRateAndStuckMinutes()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("失败率");
        var site = await s.BrandAsync(tenant, "失败率品牌");
        var prompt = await s.PromptAsync(site);
        async Task<Guid> Finished(string status, int total, int succeeded, int failed, TimeSpan age, AdminMonitoringScope.Source? source = null)
            => (await s.RunAsync(tenant, site, status, Now - age, [source ?? AdminMonitoringScope.Api], total: total, succeeded: succeeded,
                failed: failed, completedAt: Now - age + TimeSpan.FromMinutes(5))).Run;
        var half = await Finished("partial_failed", 4, 2, 2, TimeSpan.FromHours(1));
        var quarter = await Finished("partial_failed", 4, 3, 1, TimeSpan.FromHours(2));
        var nothing = await Finished("failed", 0, 0, 0, TimeSpan.FromHours(3));
        var perfect = await Finished("succeeded", 2, 2, 0, TimeSpan.FromHours(4));
        // App 轮次：4 条里成功 2、未采集 2，失败列为 0，失败率仍是 0.5（未采集计入）。
        var (appRun, appTargets) = await s.RunAsync(tenant, site, "partial_failed", Now.AddHours(-5), [AdminMonitoringScope.App], total: 4,
            succeeded: 2, failed: 0, completedAt: Now.AddHours(-4));
        foreach (var _ in Enumerable.Range(0, 2))
            await s.CheckAsync(tenant, site, appRun, appTargets[0], prompt, AdminMonitoringScope.App, "cancelled", Now.AddHours(-5), Now.AddHours(-4), "APP_DEADLINE");
        var fresh = (await s.RunAsync(tenant, site, "running", Now.AddMinutes(-10), [AdminMonitoringScope.Api], total: 3)).Run;
        var ninety = (await s.RunAsync(tenant, site, "queued", Now.AddMinutes(-90), [AdminMonitoringScope.Api], total: 3)).Run;
        var old = (await s.RunAsync(tenant, site, "running", Now.AddDays(-3), [AdminMonitoringScope.App], total: 3)).Run;
        var store = s.Store(Now);
        async Task<Guid[]> Ids(AdminMonitoringRunsQuery query) => (await store.ListRunsAsync(query)).Items.Select(item => item.RunId).ToArray();

        Assert.Equal([half, appRun], await Ids(new(State: "finished", MinFailureRate: 0.5m)));
        Assert.Equal([half, quarter, appRun], await Ids(new(State: "finished", MinFailureRate: 0.25m)));
        Assert.Equal([half, quarter, perfect, appRun], await Ids(new(State: "finished", MinFailureRate: 0m)));
        Assert.Empty(await Ids(new(State: "finished", MinFailureRate: 0.51m)));
        // state=all 时结果只含已结束的轮次。
        Assert.Equal([half, appRun], await Ids(new(State: "all", MinFailureRate: 0.5m)));
        // 每行的失败率：只有已结束且总数大于 0 时有值。
        var rows = (await store.ListRunsAsync(new(State: "all"))).Items.ToDictionary(item => item.RunId);
        Assert.Equal((0.5, 0.25, 0.0, 0.5), (rows[half].FailureRate!.Value, rows[quarter].FailureRate!.Value, rows[perfect].FailureRate!.Value,
            rows[appRun].FailureRate!.Value));
        Assert.Null(rows[nothing].FailureRate);
        Assert.Null(rows[fresh].FailureRate);
        Assert.Equal(new AdminMonitoringRunChecks(4, 2, 0, 2, 0), rows[appRun].Checks);
        Assert.Equal("APP_DEADLINE", rows[appRun].TopErrorCode);

        // stuckMinutes：边界相等时命中；默认 state=active 不限时间，所以 3 天前的也在；state=all 默认只看 24 小时。
        Assert.Equal([ninety, old], await Ids(new(StuckMinutes: 60)));
        Assert.Equal([ninety, old], await Ids(new(StuckMinutes: 90)));
        Assert.Equal([old], await Ids(new(StuckMinutes: 91)));
        Assert.Equal([fresh, ninety, old], await Ids(new(StuckMinutes: 1)));
        Assert.Equal([ninety], await Ids(new(State: "all", StuckMinutes: 60)));

        // 互斥与取值范围（验收标准 6 的前半）。
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(MinFailureRate: 0.5m)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "active", MinFailureRate: 0.5m)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "finished", StuckMinutes: 30)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "all", MinFailureRate: 0.5m, StuckMinutes: 30)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "finished", MinFailureRate: 1.01m)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(State: "finished", MinFailureRate: -0.01m)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(StuckMinutes: 0)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListRunsAsync(new(StuckMinutes: 14401)));
    }

    // 游标翻页：创建时间相同的多个轮次按标识倒序，不丢不重；最后一页没有游标；恰好取完时也没有游标。limit 与游标的错误码。
    [AdminMonitoringDatabaseFact]
    public async Task CursorPagingIsStableAndLimitAndCursorAreValidated()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("翻页");
        var site = await s.BrandAsync(tenant, "翻页品牌");
        var runs = new List<(Guid Id, DateTimeOffset Created)>();
        foreach (var minutes in new[] { 50, 40, 40, 40, 30 })
            runs.Add(((await s.RunAsync(tenant, site, "running", Now.AddMinutes(-minutes), [AdminMonitoringScope.Api])).Run, Now.AddMinutes(-minutes)));
        var expected = runs.OrderByDescending(run => run.Created).ThenByDescending(run => run.Id.ToString("N"), StringComparer.Ordinal)
            .Select(run => run.Id).ToArray();
        var store = s.Store(Now);

        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await store.ListRunsAsync(new(Limit: 2, Cursor: cursor));
            seen.AddRange(page.Items.Select(item => item.RunId));
            cursor = page.NextCursor;
            pages++;
            Assert.True(cursor is null || page.Items.Count == 2);
        } while (cursor is not null);
        Assert.Equal(expected, seen);
        Assert.Equal(3, pages);
        var whole = await store.ListRunsAsync(new(Limit: 5));
        Assert.Equal(expected, whole.Items.Select(item => item.RunId));
        Assert.Null(whole.NextCursor);
        Assert.Equal(expected, (await store.ListRunsAsync(new())).Items.Select(item => item.RunId));

        await AdminUsersSql.AssertCodeAsync("INVALID_LIMIT", 400, () => store.ListRunsAsync(new(Limit: 0)));
        await AdminUsersSql.AssertCodeAsync("INVALID_LIMIT", 400, () => store.ListRunsAsync(new(Limit: 101)));
        await AdminUsersSql.AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListRunsAsync(new(Cursor: "not-a-cursor")));
        Assert.Equal(5, (await store.ListRunsAsync(new(Limit: 100))).Items.Count);
    }

    // 行内容：providers 顺序与去重、channel、fromSchedule、检测五个数（API、App、桌面网页各一例）、耗时、出现最多的错误码（桌面网页取采集任务的错误码）。
    [AdminMonitoringDatabaseFact]
    public async Task RowsCarryProvidersChecksDurationAndTheTopErrorCode()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("行内容", TenantStatuses.Frozen);
        var site = await s.BrandAsync(tenant, "行内容品牌");
        var prompt = await s.PromptAsync(site);
        var schedule = Guid.NewGuid();

        // API：计划轮次，三个目标两个 Provider；已结束，耗时 = 结束 − 创建。
        var doubaoAgain = new AdminMonitoringScope.Source("doubao_api", "doubao", "api", "api_response");
        var (api, apiTargets) = await s.RunAsync(tenant, site, "partial_failed", Now.AddHours(-2), [AdminMonitoringScope.Api, DeepseekApi, doubaoAgain],
            requestedBy: $"schedule:{schedule:N}", total: 5, succeeded: 2, failed: 2, startedAt: Now.AddHours(-2).AddMinutes(1),
            completedAt: Now.AddHours(-1));
        await s.CheckAsync(tenant, site, api, apiTargets[0], prompt, AdminMonitoringScope.Api, "failed", Now.AddHours(-2), Now.AddHours(-1), "E_A");
        await s.CheckAsync(tenant, site, api, apiTargets[1], prompt, DeepseekApi, "failed", Now.AddHours(-2), Now.AddHours(-1), "E_B");
        await s.CheckAsync(tenant, site, api, apiTargets[1], prompt, DeepseekApi, "failed", Now.AddHours(-2), Now.AddHours(-1), "E_B");

        // App：进行中，耗时 = 现在 − 创建；未采集 2 条（APP_DEADLINE）、失败 1 条（APP_ERR）。
        var (app, appTargets) = await s.RunAsync(tenant, site, "running", Now.AddMinutes(-30), [AdminMonitoringScope.App], requestedBy: "user:someone",
            total: 4, succeeded: 1, failed: 1, startedAt: Now.AddMinutes(-29));
        await s.CheckAsync(tenant, site, app, appTargets[0], prompt, AdminMonitoringScope.App, "cancelled", Now.AddMinutes(-30), Now.AddMinutes(-5), "APP_DEADLINE");
        await s.CheckAsync(tenant, site, app, appTargets[0], prompt, AdminMonitoringScope.App, "cancelled", Now.AddMinutes(-30), Now.AddMinutes(-5), "APP_DEADLINE");
        await s.CheckAsync(tenant, site, app, appTargets[0], prompt, AdminMonitoringScope.App, "failed", Now.AddMinutes(-30), Now.AddMinutes(-5), "APP_ERR");

        // 桌面网页：失败不回写检测，错误码取采集任务（终态与可重试都算）；App 渠道的任务不算。
        var (web, webTargets) = await s.RunAsync(tenant, site, "running", Now.AddMinutes(-40), [AdminMonitoringScope.Web], total: 3, failed: 3);
        async Task WebTaskAsync(string status, string code)
        {
            var check = await s.CheckAsync(tenant, site, web, webTargets[0], prompt, AdminMonitoringScope.Web, "pending", Now.AddMinutes(-40), null);
            await s.CollectorTaskAsync(tenant, web, check, "deepseek", "consumer_web", status, Now.AddMinutes(-20), code);
        }
        await WebTaskAsync("terminal_failed", "LOGIN_REQUIRED");
        await WebTaskAsync("retryable_failed", "CAPTCHA");
        await WebTaskAsync("retryable_failed", "CAPTCHA");

        // 并列时取字典序最小；空码记为 UNKNOWN；没有失败时为空。
        var (tie, tieTargets) = await s.RunAsync(tenant, site, "failed", Now.AddMinutes(-50), [AdminMonitoringScope.Api], total: 3, failed: 3,
            completedAt: Now.AddMinutes(-49));
        foreach (var code in new[] { "Z_LAST", "A_FIRST", null })
            await s.CheckAsync(tenant, site, tie, tieTargets[0], prompt, AdminMonitoringScope.Api, "failed", Now.AddMinutes(-50), Now.AddMinutes(-49), code);
        var (unknown, unknownTargets) = await s.RunAsync(tenant, site, "failed", Now.AddMinutes(-55), [AdminMonitoringScope.Api], total: 1, failed: 1,
            completedAt: Now.AddMinutes(-54));
        await s.CheckAsync(tenant, site, unknown, unknownTargets[0], prompt, AdminMonitoringScope.Api, "failed", Now.AddMinutes(-55), Now.AddMinutes(-54));
        var (clean, _) = await s.RunAsync(tenant, site, "succeeded", Now.AddMinutes(-58), [AdminMonitoringScope.Cloro], total: 1, succeeded: 1,
            completedAt: Now.AddMinutes(-57).AddSeconds(0.5));

        var rows = (await s.Store(Now).ListRunsAsync(new(State: "all"))).Items.ToDictionary(item => item.RunId);
        Assert.Equal(6, rows.Count);
        var apiRow = rows[api];
        Assert.Equal(["doubao_api", "deepseek_api"], apiRow.Providers);
        Assert.Equal(("api", true, "partial_failed"), (Assert.Single(apiRow.Channels), apiRow.FromSchedule, apiRow.Status));
        Assert.Equal(new AdminMonitoringRunChecks(5, 2, 2, 0, 1), apiRow.Checks);
        Assert.Equal((Now.AddHours(-2), Now.AddHours(-2).AddMinutes(1), Now.AddHours(-1), 3600L, 0.6, "E_B"),
            (apiRow.CreatedAt, apiRow.StartedAt!.Value, apiRow.CompletedAt!.Value, apiRow.DurationSeconds, apiRow.FailureRate!.Value, apiRow.TopErrorCode));
        Assert.Equal((tenant, "AM 行内容", TenantStatuses.Frozen, false, site, "AM 行内容品牌"),
            (apiRow.Tenant.TenantId, apiRow.Tenant.Name, apiRow.Tenant.Status, apiRow.Tenant.IsSystemTenant, apiRow.Site.SiteId, apiRow.Site.Name));

        var appRow = rows[app];
        Assert.Equal(["app_collector"], appRow.Providers);
        Assert.Equal(("app", false, 1800L, (double?)null, (DateTimeOffset?)null, "APP_DEADLINE"),
            (Assert.Single(appRow.Channels), appRow.FromSchedule, appRow.DurationSeconds, appRow.FailureRate, appRow.CompletedAt, appRow.TopErrorCode));
        Assert.Equal(new AdminMonitoringRunChecks(4, 1, 1, 2, 0), appRow.Checks);

        var webRow = rows[web];
        Assert.Equal(["domestic_collector"], webRow.Providers);
        Assert.Equal(("web", false, 2400L, "CAPTCHA", (DateTimeOffset?)null),
            (Assert.Single(webRow.Channels), webRow.FromSchedule, webRow.DurationSeconds, webRow.TopErrorCode, webRow.StartedAt));
        Assert.Equal(new AdminMonitoringRunChecks(3, 0, 3, 0, 0), webRow.Checks);

        Assert.Equal("A_FIRST", rows[tie].TopErrorCode);
        Assert.Equal("UNKNOWN", rows[unknown].TopErrorCode);
        Assert.Equal(("api", (string?)null, 60L), (Assert.Single(rows[clean].Channels), rows[clean].TopErrorCode, rows[clean].DurationSeconds));
    }
}
