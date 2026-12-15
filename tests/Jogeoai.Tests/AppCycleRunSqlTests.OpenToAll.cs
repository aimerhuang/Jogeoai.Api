using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 新用户引导完成即启动监控（Trellis 12-15-new-user-monitoring-autostart，AC-1 / AC-3 / AC-6）：AppChannel:OpenToAllTenants 开启时，
/// 不在 Collector:AppTenantIds 名单里的新租户完成引导后，品牌立即写入默认目标（隔离库没有可用的 Cloro key，所以与体验版一样只有可用的
/// App 国内平台）、建立 App 计划和一个即时时隙，不建主计划；Worker 同样开启时把即时时隙展开成采集任务，而不是 APP_CHANNEL_NOT_OPEN 跳过。
/// 重复提交引导不再产生时隙；没有可用模型时引导仍然成功、不写任何目标或计划。
/// </summary>
public sealed partial class AppCycleRunSqlTests
{
    private static IOptions<AppChannelOptions> OpenToAll() => Options.Create(new AppChannelOptions { OpenToAllTenants = true });

    // A rig whose stores and services all see the App channel open to every tenant (no tenant listed).
    private static Rig BuildOpenToAll(string cs, Guid tenant)
    {
        var database = new MySqlDatabase(cs);
        var options = OpenToAll();
        var store = new ManagementStore(database, appChannel: options);
        var runs = new CloroVisibilityStore(database);
        var schedules = new CollectionScheduleStore(database, appChannel: options);
        return new(cs, database, tenant, true, store, new PromptMonitoringService(database, store, schedules, runs, appChannel: options),
            schedules, runs, new AppCollectionStore(database));
    }

    private static OnboardingCompletionRequest TwoPrompts()
        => new([], [new PromptWrite("哪个记账工具好用？", "zh-CN"), new PromptWrite("预算管理应用怎么选？", "zh-CN"),
            new PromptWrite("暂不监控的问题", "zh-CN", Enabled: false)]);

    [AppChannelMySqlFact]
    public Task CompletingOnboardingStartsAppMonitoringAtOnceForAnUnlistedTenantWhenTheChannelIsOpenToAll()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = BuildOpenToAll(cs, await seedTenant());
        var site = (await rig.Store.CreateBrandAsync(rig.Tenant, new BrandWrite("全开放品牌", DefaultCountry: "CN", DefaultLocale: "zh-CN",
            TimeZone: PlanZone, Description: "提供记账与预算管理工具。"))).SiteId;
        var controller = OnboardingMonitoringStartTests.ControllerFor(rig.Tenant, rig.Store, rig.Service);

        var completed = Assert.IsType<OkObjectResult>((await controller.Complete(site, TwoPrompts(), CancellationToken.None)).Result);
        var view = Assert.IsType<OnboardingCompletionView>(completed.Value);
        Assert.Equal((3, 2), (view.PromptsCreated, view.CreatedPromptIds!.Count));

        // Default targets: every available App platform (ernie's App entry is unavailable), fast, daily, CN / zh-CN / app; no
        // domestic API or web row, no Cloro row (no usable key in the isolated database).
        var targets = await rig.Store.GetSiteTargetsAsync(rig.Tenant, site);
        var expected = AppChannelDefinition.Engines.Where(engine => engine != "ernie").ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), targets.Items.Where(t => t.Enabled).Select(t => t.Engine).Order(StringComparer.Ordinal));
        Assert.All(targets.Items, t => Assert.Equal(("app_collector", "app", "CN", "zh-CN", AnswerMode.Fast, MonitoringFrequency.Daily, true),
            (t.Provider, t.CaptureMode, t.Country, t.Locale, t.AnswerMode!.Value, t.Frequency!.Value, t.Enabled)));
        Assert.True(targets.FollowsTeamDefault);
        // The team view reads the written cells back (this brand is now the main brand with enabled cells).
        var team = await rig.Store.GetTeamMonitoringConfigAsync(rig.Tenant);
        Assert.Equal(TeamMonitoringDefaultSource.MainBrand, team.DefaultSource);
        Assert.Equal(expected.Select(engine => $"app_collector|{engine}"), team.Cells.Select(c => $"{c.Provider}|{c.Engine}"));

        // The App plan and one instant slot exist at once; there is no main plan.
        var plans = await RowsAsync(cs, "SELECT name, enabled, BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY name;",
            ("@site", site.ToString()));
        var plan = Guid.Parse(Assert.Single(plans, row => row[0] == PromptMonitoringIdentity.AppScheduleName)[2]!);
        Assert.DoesNotContain(plans, row => row[0] == PromptMonitoringIdentity.ScheduleName);
        Assert.Single(await PlanSlotsAsync(cs, plan));

        // A replay of the completed onboarding creates nothing and queues nothing more.
        var replay = Assert.IsType<OnboardingCompletionView>(Assert.IsType<OkObjectResult>(
            (await controller.Complete(site, TwoPrompts(), CancellationToken.None)).Result).Value);
        Assert.Equal(0, replay.PromptsCreated);
        Assert.Single(await PlanSlotsAsync(cs, plan));

        // The Worker (same switch) expands the instant slot into App tasks for both enabled prompts on every platform; it is not
        // skipped as APP_CHANNEL_NOT_OPEN.
        var run = await ProcessInstantAsync(rig, plan);
        Assert.DoesNotContain(await PlanSlotsAsync(cs, plan), slot => slot.Contains(AppMonitoringPlan.NotOpenCode, StringComparison.Ordinal));
        Assert.Equal(2 * expected.Length, (await TaskDeadlinesAsync(cs, run)).Length);
        Assert.Equal(view.CreatedPromptIds.Order(), (await TaskDeadlinesAsync(cs, run)).Select(row => Guid.Parse(row.Split('|')[0])).Distinct().Order());
    });

    // AC-3: no model the tenant can use (App channel closed for it, no usable Cloro key): the onboarding still completes, and no
    // target, plan or slot is written.
    [AppChannelMySqlFact]
    public Task CompletingOnboardingWithoutAnyAvailableModelStillSucceedsAndWritesNothing()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var database = new MySqlDatabase(cs);
        var store = new ManagementStore(database);
        var service = new PromptMonitoringService(database, store, new CollectionScheduleStore(database), new CloroVisibilityStore(database));
        var site = (await store.CreateBrandAsync(tenant, new BrandWrite("无可用模型", DefaultCountry: "CN", DefaultLocale: "zh-CN", TimeZone: PlanZone,
            Description: "提供记账与预算管理工具。"))).SiteId;

        var result = await OnboardingMonitoringStartTests.ControllerFor(tenant, store, service).Complete(site, TwoPrompts(), CancellationToken.None);
        Assert.Equal(3, Assert.IsType<OnboardingCompletionView>(Assert.IsType<OkObjectResult>(result.Result).Value).PromptsCreated);
        Assert.Empty((await store.GetSiteTargetsAsync(tenant, site)).Items);
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
    });
}
