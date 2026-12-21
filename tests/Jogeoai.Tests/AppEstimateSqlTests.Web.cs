using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 预估的网页端分项（Trellis 12-21-web-channel-monitoring design 7，隔离库须已执行 091）：网页端单元格对全部租户（不看 App 开放名单）
/// 加上 channels.web（通过静态检查的提问 × 每周次数 × 10，App 人工排除不作用于网页端，容量只算网页绑定）；只有网页端单元格的草稿
/// 不报告 MONITORING_TARGETS_REQUIRED；「网页采集」关闭时网页端单元格被忽略（与保存时保留隐藏行一致）；目录校验同保存；团队预估同步；
/// 只启用网页端的品牌开启监控后 prompt-monitoring 视图带 webSchedule。
/// </summary>
public sealed partial class AppEstimateSqlTests
{
    private static SiteTargetWrite WebDraftTarget(string engine, MonitoringFrequency frequency = MonitoringFrequency.Daily, bool enabled = true,
        AnswerMode? mode = null)
        => new("web_collector", engine, "consumer_web", "CN", "zh-CN", enabled, mode, frequency);

    private static async Task<AppPlatformCapacity> WebCapacityAsync(MySqlDatabase database, string platform)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        return AppCapacityQuery.WebCapacities(await AppCapacityQuery.ReadWebAsync(connection, null, default)).Single(c => c.Platform == platform);
    }

    [AppChannelMySqlFact]
    public Task WebCellsAddTheWebPartForEveryTenant() => AppLeaseSqlTests.PoolAsync(async (pool, seedTenant) =>
        await AppSiteTargetsSqlTests.WithWebSwitchAsync(pool.Cs, true, async () =>
        {
            var cs = pool.Cs;
            var database = pool.Database;
            var tenant = await seedTenant();
            // The App channel is open for nobody: the web part does not depend on the App open list.
            var store = new ManagementStore(database);
            var service = Service(database, store);
            var brand = await SeedBrandAsync(cs, tenant, "网页端预估", follows: false, locale: "zh-CN", created: "2026-07-06");
            await SeedPromptAsync(cs, brand, "哪个记账工具好用？", 1);
            await SeedPromptAsync(cs, brand, "预算管理应用怎么选？", 2);
            await SeedPromptAsync(cs, brand, new string('长', AppPromptRules.MaxLength + 1), 3);
            var excluded = await SeedPromptAsync(cs, brand, "被运营排除的提问", 4);
            var ernieOnly = await SeedPromptAsync(cs, brand, "只在文心网页端采集的提问", 5);
            await ScopeAsync(cs, tenant, brand, ernieOnly, CollectionIdentity.WebTargetKey("ernie"));
            // An App operator exclusion: it does not apply to the web channel.
            await new AppCollectionStore(database).ExcludePromptAsync(tenant, brand, excluded, "测试排除", Guid.NewGuid());
            // One web account on deepseek.
            var (node, _) = await pool.NodeAsync("webestimate");
            await AppLeaseSqlTests.WebBindAsync(pool, node, "deepseek-01", "deepseek", $"web-deepseek-{Guid.NewGuid():N}");

            var apiOnly = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([ChatGpt]));
            var estimate = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest(
                [ChatGpt, WebDraftTarget("ernie"), WebDraftTarget("deepseek", MonitoringFrequency.EveryThreeDays)]));

            // API part: the four 'all' prompts on ChatGPT, 28 a week, every API-only member unchanged.
            Assert.Null(apiOnly.Channels);
            Assert.Equal(new ApiChannelEstimate(1, 28m, 280m), estimate.Channels!.Api);
            Assert.Equal(Json(apiOnly with { WeeklyChecks = 0, WeeklyCredits = 0, Cells = [] }, "nextSlotAt"),
                Json(estimate with { WeeklyChecks = 0, WeeklyCredits = 0, Cells = [], Channels = null }, "nextSlotAt"));
            // No App cell: an empty App part.
            Assert.Equal((0, 0m, 0m, 0), (estimate.Channels.App.Targets, estimate.Channels.App.WeeklyChecks, estimate.Channels.App.WeeklyCredits,
                estimate.Channels.App.Platforms.Count));

            // Web part: ernie daily takes the two plain prompts, the operator-excluded one and the ERNIE-only one (4 × 7 = 28); deepseek
            // every three days the three 'all' prompts that pass (3 × 7/3 = 7). The too-long prompt passes neither.
            Assert.Equal([(CollectionChannel.Api, "chatgpt", 4), (CollectionChannel.Web, "deepseek", 3), (CollectionChannel.Web, "ernie", 4)],
                estimate.Cells.Select(cell => (cell.Channel!.Value, cell.Engine, cell.PromptCount)));
            Assert.Equal([CollectionIdentity.WebTargetKey("deepseek"), CollectionIdentity.WebTargetKey("ernie")], estimate.Cells.Skip(1).Select(c => c.TargetKey));
            Assert.All(estimate.Cells.Skip(1), cell => Assert.Equal(AnswerMode.Fast, cell.AnswerMode));
            var web = estimate.Channels.Web;
            Assert.Equal((2, 35m, 350m), (web.Targets, web.WeeklyChecks, web.WeeklyCredits));
            Assert.Equal((63m, 630m), (estimate.WeeklyChecks, estimate.WeeklyCredits));
            // Capacity: the web view only (the deepseek web account); demand includes this brand's draft demand.
            Assert.Equal(["deepseek", "ernie"], web.Platforms.Select(p => p.Engine));
            var deepseek = web.Platforms[0];
            Assert.Equal((await WebCapacityAsync(database, "deepseek")).WeeklyCapacity, deepseek.WeeklyCapacity);
            Assert.True(deepseek.WeeklyCapacity > 0);
            Assert.Equal((7L, 0L), (deepseek.WeeklyDemand, deepseek.ExpectedUncollected));
            var ernie = web.Platforms[1];
            Assert.True(ernie.WeeklyDemand >= 28);
            Assert.Equal(Math.Max(0, ernie.WeeklyDemand - ernie.WeeklyCapacity), ernie.ExpectedUncollected);
            Assert.Equal((await WebCapacityAsync(database, "ernie")).WeeklyCapacity, ernie.WeeklyCapacity);

            // A draft with only web cells is not "without a monitoring platform".
            var webOnly = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([WebDraftTarget("ernie")]));
            Assert.DoesNotContain("MONITORING_TARGETS_REQUIRED", webOnly.Blockers);
            Assert.Equal(new ApiChannelEstimate(0, 0m, 0m), webOnly.Channels!.Api);
            Assert.Equal((1, 28m, 280m, 28m, 280m), (webOnly.Channels.Web.Targets, webOnly.Channels.Web.WeeklyChecks, webOnly.Channels.Web.WeeklyCredits,
                webOnly.WeeklyChecks, webOnly.WeeklyCredits));
            // A disabled web cell counts for nothing.
            var disabled = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([WebDraftTarget("ernie", enabled: false)]));
            Assert.Null(disabled.Channels);
            Assert.Contains("MONITORING_TARGETS_REQUIRED", disabled.Blockers);

            // Read-only: nothing written by the estimates.
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));
        }));

    [AppChannelMySqlFact]
    public Task AClosedWebSwitchIgnoresWebCellsAndTheCatalogRulesMatchTheSave() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var database = new MySqlDatabase(cs);
        var tenant = await seedTenant();
        var store = new ManagementStore(database);
        var service = Service(database, store);
        var brand = await SeedBrandAsync(cs, tenant, "网页端开关", follows: false, locale: "zh-CN", created: "2026-07-07");
        await SeedPromptAsync(cs, brand, "哪个记账工具好用？", 1);

        // Closed: web cells are ignored (the save keeps such rows as stored, the slots do not run them).
        await AppSiteTargetsSqlTests.WithWebSwitchAsync(cs, false, async () =>
        {
            var webOnly = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([WebDraftTarget("ernie")]));
            Assert.Null(webOnly.Channels);
            Assert.Contains("MONITORING_TARGETS_REQUIRED", webOnly.Blockers);
            var api = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([ChatGpt]));
            var mixed = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([ChatGpt, WebDraftTarget("ernie")]));
            Assert.Equal(Json(api, "nextSlotAt"), Json(mixed, "nextSlotAt"));
        });

        await AppSiteTargetsSqlTests.WithWebSwitchAsync(cs, true, async () =>
        {
            // Deep thinking is refused for a web cell, as on save.
            var deep = await Assert.ThrowsAsync<CollectorStoreException>(() => service.EstimateTargetsAsync(tenant, brand,
                new MonitoringTargetsEstimateRequest([WebDraftTarget("ernie", mode: AnswerMode.Deep)])));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), (deep.Code, deep.StatusCode));
            // kimi is saved enabled, then its consumer_web entry is disabled: kept for the brand, refused for a brand without it.
            await store.PutSiteTargetsAsync(tenant, brand, new SiteTargetsWrite((await store.GetSiteTargetsAsync(tenant, brand)).ConfigVersion,
                [WebDraftTarget("kimi")]), markIndividual: true);
            var other = await SeedBrandAsync(cs, tenant, "没有 Kimi 网页端", follows: false, locale: "zh-CN", created: "2026-07-08");
            await SeedPromptAsync(cs, other, "预算管理应用怎么选？", 2);
            try
            {
                await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'kimi' AND channel = 'consumer_web';");
                ModelVisibilityStore.Invalidate(database);
                var kept = await service.EstimateTargetsAsync(tenant, brand, new MonitoringTargetsEstimateRequest([WebDraftTarget("kimi")]));
                Assert.Equal(1, kept.Channels!.Web.Targets);
                Assert.Equal(0, kept.Channels.Web.Platforms[0].WeeklyCapacity);
                var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => service.EstimateTargetsAsync(tenant, other,
                    new MonitoringTargetsEstimateRequest([WebDraftTarget("kimi")])));
                Assert.Equal(("TARGET_NOT_ALLOWED", 400), (refused.Code, refused.StatusCode));
            }
            finally
            {
                await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'kimi' AND channel = 'consumer_web';");
                ModelVisibilityStore.Invalidate(database);
            }
        });
    });

    [AppChannelMySqlFact]
    public Task TheTeamEstimateCarriesTheWebPartOfEachFollowingBrand() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
        await AppSiteTargetsSqlTests.WithWebSwitchAsync(cs, true, async () =>
        {
            var database = new MySqlDatabase(cs);
            var tenant = await seedTenant();
            var store = new ManagementStore(database);
            var service = Service(database, store);
            var follower = await SeedBrandAsync(cs, tenant, "跟随网页端预估", follows: true, locale: "zh-CN", created: "2026-07-09");
            await SeedPromptAsync(cs, follower);
            await SeedPromptAsync(cs, follower);

            var team = await service.EstimateTeamMonitoringAsync(tenant, new TeamMonitoringEstimateRequest(
                [new("cloro", "chatgpt"), new("web_collector", "ernie", null, MonitoringFrequency.Weekly), new("web_collector", "qwen")]));
            var row = Assert.Single(team.Brands);
            // Two prompts: ChatGPT daily 14, ERNIE web weekly 2, Qwen web daily 14.
            Assert.Equal(new ApiChannelEstimate(1, 14m, 140m), row.Channels!.Api);
            Assert.Equal((2, 16m, 160m), (row.Channels.Web.Targets, row.Channels.Web.WeeklyChecks, row.Channels.Web.WeeklyCredits));
            Assert.Equal(["qwen", "ernie"], row.Channels.Web.Platforms.Select(p => p.Engine));
            Assert.Equal((30m, 300m), (row.WeeklyChecks, row.WeeklyCredits));
            Assert.Equal((30m, 300m), (team.WeeklyChecks, team.WeeklyCredits));
            // The brand estimate on the same draft gives the same breakdown.
            var brand = await service.EstimateTargetsAsync(tenant, follower, new MonitoringTargetsEstimateRequest(
                [ChatGpt, WebDraftTarget("ernie", MonitoringFrequency.Weekly), WebDraftTarget("qwen")]));
            Assert.Equal(Json(brand.Channels!), Json(row.Channels));
        }));

    [AppChannelMySqlFact]
    public Task APromptMonitoringViewShowsTheWebPlanOfAWebOnlyBrand() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
        await AppSiteTargetsSqlTests.WithWebSwitchAsync(cs, true, async () =>
        {
            var database = new MySqlDatabase(cs);
            var tenant = await seedTenant();
            var store = new ManagementStore(database);
            var service = Service(database, store);
            var site = await SeedBrandAsync(cs, tenant, "只有文心网页端的视图", follows: false, locale: "zh-CN", created: "2026-07-10");
            await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite((await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion,
                [WebDraftTarget("ernie")], SiteTargetsScope.Monitoring), markIndividual: true);
            await store.CreatePromptAsync(tenant, site, new PromptWrite("文心网页端视图的提问：哪个写作工具好用？", "zh-CN"));

            // Not started yet: no plan of any kind (the save did not create the web plan).
            var idle = await service.GetAsync(tenant, site);
            Assert.Equal((null, null, null, "not_started"), (idle.Schedule, idle.AppSchedule, idle.WebSchedule, idle.Billing!.Status));

            var started = await service.EnsureAsync(tenant, site);
            Assert.Null(started.Schedule);
            Assert.Null(started.AppSchedule);
            var plan = started.WebSchedule!;
            Assert.Equal(PromptMonitoringIdentity.WebScheduleName, plan.Name);
            Assert.True(plan.Enabled);
            Assert.Equal(plan.Id, (await service.GetAsync(tenant, site)).WebSchedule!.Id);
            Assert.Equal(plan.Id, (await service.ReadAsync(tenant, site)).WebSchedule!.Id);
            // Starting again keeps the same plan.
            Assert.Equal(plan.Id, (await service.EnsureAsync(tenant, site)).WebSchedule!.Id);
            // The JSON carries webSchedule next to appSchedule.
            var json = System.Text.Json.JsonSerializer.SerializeToNode(started, Api)!.AsObject();
            Assert.Equal(["promptIds", "schedule", "run", "billing", "appSchedule", "webSchedule"], json.Select(member => member.Key));
            // An instant collection of a web-only brand reports that there is nothing to collect on the API side, like an App-only one.
            var instant = await service.CollectNewPromptsAsync(tenant, site, [Guid.NewGuid()]);
            Assert.True(instant is null || instant.ReasonCode is "MONITORING_TARGETS_REQUIRED");
        }));
}
