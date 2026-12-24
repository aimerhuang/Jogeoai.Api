using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Providers.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 管理员网页节点测试运行（12-23-domestic-channel-unify PRD 4.1 / AC14，design §9.2、§9.3）在运行与检测接口、采集完成度里都不存在：
/// 对普通成员按 404 处理，列表不出现，也不算已采集；系统管理员仍可按 id 读取。旧桌面网页的运行照常可读。
/// 报表、回答记录、文章、信源、团队等读取的排除见 <see cref="AppAnalyticsSqlTests"/>.TestRuns。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class TestRunExclusionSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // The real controllers over the real stores, for a signed-in member of the tenant.
    internal static (VisibilityRunsController Runs, VisibilityChecksController Checks) Controllers(Rig rig, bool administrator = false, Guid? tenant = null)
    {
        var user = Guid.NewGuid();
        ControllerContext Context()
        {
            var context = new DefaultHttpContext();
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(user, "member@example.test", null, "active", [new(tenant ?? rig.Tenant, "团队", "member", "active")]), Guid.NewGuid(), "member");
            return new() { HttpContext = context };
        }
        var environment = new ProductionEnvironment();
        var resolver = new TenantContextResolver(environment);
        var admins = StudioFakes.Of<IResearchStore>((method, args) => method == nameof(IResearchStore.IsSystemAdministratorAsync) && Equals(args![0], user)
            ? Task.FromResult(administrator) : throw new InvalidOperationException(method));
        return (new(new DomesticCollectorStore(rig.Database), rig.Runs, StudioFakes.Unused<ICloroSettingsStore>(), StudioFakes.Unused<ICloroKeyPool>(),
                StudioFakes.Unused<IAnswerProviderSettingsStore>(), StudioFakes.Unused<IManagementStore>(), new VisibilityRunQueryStore(rig.Database), resolver, rig.App,
                environment, admins) { ControllerContext = Context() },
            new(rig.Runs, new AnalyticsQueryStore(rig.Database, new AnalysisStore(rig.Database)), resolver) { ControllerContext = Context() });
    }

    internal static async Task<VisibilityRunSummary?> RunAsync(VisibilityRunsController controller, Guid run) => (await controller.Get(run, default)).Result switch
    {
        OkObjectResult { Value: VisibilityRunSummary summary } => summary,
        NotFoundResult => null,
        var other => throw new InvalidOperationException(other?.ToString()),
    };

    internal static async Task<CursorPage<VisibilityRunSummary>> ListAsync(VisibilityRunsController controller, Guid site)
        => Assert.IsType<CursorPage<VisibilityRunSummary>>(Assert.IsType<OkObjectResult>((await controller.ListSiteRuns(site, null, null, null, null)).Result).Value);

    [AppChannelMySqlFact]
    public Task ATestRunDoesNotExistForMembersAndCollectsNothing() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, _, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "qwen");
        var domestic = new DomesticCollectorStore(rig.Database);
        async Task<(Guid Run, Guid Check)> CreateAsync(string platform, string? executor)
        {
            var run = (await domestic.CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, site, prompts,
                [new CollectorPlatformSelection(platform, $"{platform}.consumer_web")], $"run-{Guid.NewGuid():N}", RequiredWebExecutor: executor))).RunId;
            await ExecAsync(cs, """
                UPDATE visibility_checks SET status = 'succeeded', answer = '测试回答', answer_present = TRUE, captured_at = UTC_TIMESTAMP(6) WHERE run_id = UUID_TO_BIN(@run);
                UPDATE collector_tasks SET status = 'succeeded' WHERE run_id = UUID_TO_BIN(@run);
                """, ("@run", run.ToString()));
            return (run, Guid.Parse(await RowAsync(cs, "SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()))));
        }
        var test = await CreateAsync("qwen", "web_node");
        var desktop = await CreateAsync("doubao", null);

        // A member: neither the run, nor its checks, nor the check itself; the list has the old desktop run only.
        var (runs, checks) = Controllers(rig);
        Assert.Null(await RunAsync(runs, test.Run));
        Assert.IsType<NotFoundResult>(await runs.Checks(test.Run, null));
        Assert.Equal(404, Assert.IsAssignableFrom<ObjectResult>(await checks.Get(test.Check, null, default)).StatusCode);
        Assert.Equal([desktop.Run], (await ListAsync(runs, site)).Items.Select(run => run.RunId));

        // The old desktop web run is read as before, by platform.
        var summary = (await RunAsync(runs, desktop.Run))!;
        Assert.Equal((desktop.Run, 1), (summary.RunId, summary.PlatformKeys.Count));
        Assert.Equal(["doubao"], summary.PlatformKeys);
        var page = Assert.IsType<CursorPage<VisibilityCheckView>>(Assert.IsType<OkObjectResult>(await runs.Checks(desktop.Run, null, engine: " Doubao ")).Value);
        Assert.Equal((desktop.Check, "doubao", "测试回答"), (Assert.Single(page.Items).CheckId, page.Items[0].PlatformKey, page.Items[0].Answer));
        Assert.Empty(Assert.IsType<CursorPage<VisibilityCheckView>>(Assert.IsType<OkObjectResult>(await runs.Checks(desktop.Run, null, engine: "qwen")).Value).Items);
        var found = Assert.IsType<ObjectResult>(await checks.Get(desktop.Check, null, default));
        Assert.Equal(200, found.StatusCode);
        var detail = JsonSerializer.Serialize(found.Value, Web);
        Assert.Contains("\"platformKey\":\"doubao\"", detail, StringComparison.Ordinal);
        foreach (var json in new[] { detail, JsonSerializer.Serialize(page, Web), JsonSerializer.Serialize(summary, Web) })
            foreach (var name in new[] { "\"provider\"", "\"captureMode\"", "\"device\"", "\"evidenceClass\"", "\"collectorNodeId\"", "\"requiredWebExecutor\"", "domestic_collector" })
                Assert.DoesNotContain(name, json, StringComparison.Ordinal);

        // The administrator who started it can still read it.
        var (adminRuns, _) = Controllers(rig, administrator: true);
        Assert.Equal(["qwen"], (await RunAsync(adminRuns, test.Run))!.PlatformKeys);
        Assert.Equal(test.Check, Assert.Single(Assert.IsType<CursorPage<VisibilityCheckView>>(Assert.IsType<OkObjectResult>(await adminRuns.Checks(test.Run, null)).Value).Items).CheckId);

        // It is not a collected answer of the brand either: the prompt is still to be collected on qwen.
        Assert.Equal("qwen:True:1/0/0/0/0/1", CollectionCoverageSqlTests.Counts(
            await new CollectionCoverageService(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant)).GetAsync(rig.Tenant, site, new DateTimeOffset(2000, 1, 3, 1, 0, 0, TimeSpan.Zero), default)));
    });
}
