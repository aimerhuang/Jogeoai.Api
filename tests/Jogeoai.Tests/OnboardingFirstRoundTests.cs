using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>
/// 引导完成前的首轮采集预估（Trellis 12-25-homepage-lead-check-p1-api，PRD R3.1 / AC7）：接口的角色、错误与 JSON 字段，提问的限制，
/// 计数的纯函数，以及默认平台带上引导确认的频率。不连数据库；与实际首轮一致见 <see cref="OnboardingFrequencySqlTests"/>。
/// </summary>
public sealed class OnboardingFirstRoundTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Site = Guid.NewGuid();
    // The JSON options of the API (Program.cs).
    private static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly string TooLong = new('长', AppPromptRules.MaxLength + 1);

    // ---- The endpoint ----

    // It only reads, so a frozen team may ask, too. The address is documented.
    [Fact]
    public void TheEstimateIsAFreezeExemptReadUnderItsDocumentedAddress()
    {
        var action = typeof(OnboardingController).GetMethod(nameof(OnboardingController.EstimateFirstRound))!;
        Assert.Equal(TenantFreezeExemption.ReadOnly, action.GetCustomAttribute<TenantFreezeExemptAttribute>()?.Reason);
        Assert.Equal("brands/{siteId:guid}/first-round-estimate", Assert.Single(action.GetCustomAttributes<HttpPostAttribute>()).Template);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    [InlineData("member")]
    public async Task EveryWritingRoleGetsTheEstimateOfItsTeam(string role)
    {
        var (controller, monitoring) = Build([(role, Tenant)]);
        var request = JsonSerializer.Deserialize<OnboardingFirstRoundEstimateRequest>("""{"prompts":["哪个记账工具好用？"]}""", Api)!;

        var ok = Assert.IsType<OkObjectResult>((await controller.EstimateFirstRound(Site, request, CancellationToken.None)).Result);

        var call = Assert.Single(monitoring.Calls);
        Assert.Equal((nameof(IPromptMonitoringService.EstimateFirstRoundAsync), Tenant, Site), (call.Method, call.Args[0], call.Args[1]));
        Assert.Equal(["哪个记账工具好用？"], Assert.IsType<OnboardingFirstRoundEstimateRequest>(call.Args[2]).Prompts!);
        Assert.Equal("""
            {"platforms":[{"platformKey":"doubao","displayName":"豆包","group":"domestic","available":true,"checks":1},{"platformKey":"chatgpt","displayName":"ChatGPT","group":"global","available":false,"checks":0}],"promptCount":1,"domesticIneligibleCount":0,"checks":1,"credits":10,"availableCredits":500,"shortfall":0,"roundsCovered":50,"frequencyEditable":false,"frequency":"every_three_days"}
            """, JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(Api) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task AViewerAnOutsiderAndAnAnonymousCallerGetNothing()
    {
        // A viewer of the team, also when the user may write in another one.
        var (controller, monitoring) = Build([("viewer", Tenant), ("owner", Guid.NewGuid())], header: Tenant);
        await RefusedAsync(controller, 403, "CONTENT_FORBIDDEN");
        Assert.Empty(monitoring.Calls);

        (controller, monitoring) = Build([("owner", Tenant)], header: Guid.NewGuid());
        await RefusedAsync(controller, 403, "TENANT_FORBIDDEN");
        Assert.Empty(monitoring.Calls);

        (controller, monitoring) = Build([], header: Tenant);
        await RefusedAsync(controller, 401, "AUTHENTICATION_REQUIRED");
        Assert.Empty(monitoring.Calls);
    }

    [Theory]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    [InlineData("PROMPT_SELECTION_LIMIT", 400)]
    public async Task RefusalsOfTheServiceKeepTheirStatusAndCode(string code, int status)
    {
        var (controller, monitoring) = Build([("owner", Tenant)]);
        monitoring.Handlers[nameof(IPromptMonitoringService.EstimateFirstRoundAsync)] = _ =>
            Task.FromException<OnboardingFirstRoundEstimateView>(new CollectorStoreException(code, "说明", status));
        await RefusedAsync(controller, status, code);
    }

    [Fact]
    public async Task WithoutTheMonitoringServiceTheRoleIsStillCheckedFirst()
    {
        await RefusedAsync(Controller([("viewer", Tenant)], null, null), 403, "CONTENT_FORBIDDEN");
        await RefusedAsync(Controller([("owner", Tenant)], null, null), 503, "MONITORING_PROVIDER_UNAVAILABLE");
    }

    // ---- What may be estimated ----

    [Fact]
    public void ThePromptsHaveTheLimitsOfTheCompletion()
    {
        Assert.Equal(["一", "二"], OnboardingPromptRules.Normalize([" 一 ", "二"]));
        Assert.Equal(5, OnboardingPromptRules.Normalize(["1", "2", "3", "4", new('长', 10000)]).Count);
        foreach (var prompts in new IReadOnlyList<string>?[] { null, [], ["1", "2", "3", "4", "5", "6"] })
            Assert.Equal(("PROMPT_SELECTION_LIMIT", 400, "请选择 1–5 个监控问题。"), Refusal(prompts));
        foreach (var prompt in new[] { "", "  \n", null!, new string('长', 10001) })
            Assert.Equal(("INVALID_PROMPT", 400), (Refusal(["一", prompt]).Code, Refusal(["一", prompt]).Status));

        static (string Code, int Status, string Message) Refusal(IReadOnlyList<string>? prompts)
        {
            var error = Assert.Throws<CollectorStoreException>(() => OnboardingPromptRules.Normalize(prompts));
            return (error.Code, error.StatusCode, error.Message);
        }
    }

    // ---- The figures ----

    // The example of PRD R3: three prompts on the seven domestic platforms of a trial team, 500 credits.
    [Fact]
    public void ThreePromptsOnSevenPlatformsCostTwoHundredAndTenCreditsAndFiveHundredCoverTwoRounds()
    {
        var platforms = ModelCatalog.All.Where(entry => entry.Group == ModelGroup.Domestic).Select(entry => Platform(entry.Engine)).ToArray();
        var estimate = PromptMonitoringService.FirstRound(["一", "二", "三"], platforms, 500m, frequencyEditable: true);
        Assert.Equal(7, estimate.Platforms.Count);
        Assert.All(estimate.Platforms, platform => Assert.Equal((PlatformGroup.Domestic, true, 3), (platform.Group, platform.Available, platform.Checks)));
        Assert.Equal((3, 0, 21, 210m), (estimate.PromptCount, estimate.DomesticIneligibleCount, estimate.Checks, estimate.Credits));
        Assert.Equal((500m, 0m, 2), (estimate.AvailableCredits, estimate.Shortfall, estimate.RoundsCovered));
        Assert.Equal((true, (MonitoringFrequency?)null), (estimate.FrequencyEditable, estimate.Frequency));
        // Exactly one round is one round.
        Assert.Equal((1, 0m), (PromptMonitoringService.FirstRound(["一", "二", "三"], platforms, 210m, true).RoundsCovered!.Value,
            PromptMonitoringService.FirstRound(["一", "二", "三"], platforms, 210m, true).Shortfall));
    }

    [Fact]
    public void DomesticPlatformsLeaveOutThePromptsTheyCannotBeAskedAndAnUnavailablePlatformCountsForNothing()
    {
        // Google AI Mode is on with its desktop and its mobile row; the start leaves 智谱清言 out although it is available by now.
        var estimate = PromptMonitoringService.FirstRound(["哪个记账工具好用？", TooLong, "看看 https://example.test 怎么样"],
            [Platform("doubao"), Platform("zhipu_qingyan", rows: 0), Platform("ernie", available: false), Platform("chatgpt"), Platform("copilot", available: false),
                Platform("google-ai-mode", rows: 2)], 45m, frequencyEditable: false);
        Assert.Equal(["doubao:True:1", "zhipu_qingyan:True:0", "ernie:False:0", "chatgpt:True:3", "copilot:False:0", "google-ai-mode:True:6"],
            estimate.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Available}:{platform.Checks}"));
        Assert.Equal((3, 2, 10, 100m), (estimate.PromptCount, estimate.DomesticIneligibleCount, estimate.Checks, estimate.Credits));
        Assert.Equal((55m, 0), (estimate.Shortfall, estimate.RoundsCovered));
    }

    [Fact]
    public void NothingToCollectHasNoNumberOfRounds()
    {
        foreach (var estimate in new[]
                 {
                     PromptMonitoringService.FirstRound(["一"], [Platform("doubao", available: false), Platform("chatgpt", available: false)], 500m, true),
                     PromptMonitoringService.FirstRound([TooLong], [Platform("doubao")], 500m, true),
                     PromptMonitoringService.FirstRound(["一"], [], 0m, false),
                 })
            Assert.Equal((0, 0m, 0m, (int?)null, (MonitoringFrequency?)null), (estimate.Checks, estimate.Credits, estimate.Shortfall, estimate.RoundsCovered, estimate.Frequency));
    }

    [Fact]
    public void AFixedFrequencyIsReportedOnlyWhenItIsTheSameEverywhere()
    {
        MonitoringFrequency? Reported(bool editable, params MonitoringFrequency[] frequencies)
            => PromptMonitoringService.FirstRound(["一"], frequencies.Select(item => Platform("doubao") with { Frequency = item }).ToArray(), 0m, editable).Frequency;
        Assert.Equal(MonitoringFrequency.Weekly, Reported(false, MonitoringFrequency.Weekly, MonitoringFrequency.Weekly));
        Assert.Null(Reported(false, MonitoringFrequency.Weekly, MonitoringFrequency.Daily));
        Assert.Null(Reported(true, MonitoringFrequency.Weekly));
    }

    // ---- The default platforms ----

    [Fact]
    public void EveryDefaultPlatformTakesTheConfirmedFrequency()
    {
        var catalog = PromptMonitoringTests.MixedCatalog(foreignModels: true);
        var daily = PromptMonitoringDefaults.Targets(catalog, "zh-CN");
        Assert.All(daily, target => Assert.Equal(MonitoringFrequency.Daily, target.Frequency));
        foreach (var frequency in MonitoringFrequencyRules.All)
            // Nothing else about the targets changes.
            Assert.Equal(daily.Select(target => target with { Frequency = frequency }), PromptMonitoringDefaults.Targets(catalog, "zh-CN", frequency));
    }

    private static PromptMonitoringService.FirstRoundPlatform Platform(string key, bool available = true, int rows = 1)
        => new(key, PlatformConfigRules.DisplayName(key), PlatformConfigRules.Group(key), available, rows);

    private static async Task RefusedAsync(OnboardingController controller, int status, string code)
    {
        var result = Assert.IsAssignableFrom<ObjectResult>((await controller.EstimateFirstRound(Site, new(["一"]), CancellationToken.None)).Result);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(result.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private static (OnboardingController Controller, McpStoreProxy Monitoring) Build((string Role, Guid Tenant)[] memberships, Guid? header = null)
    {
        var (service, proxy) = McpStoreProxy.Create<IPromptMonitoringService>();
        proxy.Handlers[nameof(IPromptMonitoringService.EstimateFirstRoundAsync)] = _ => Task.FromResult(new OnboardingFirstRoundEstimateView(
            [new("doubao", "豆包", PlatformGroup.Domestic, true, 1), new("chatgpt", "ChatGPT", PlatformGroup.Global, false, 0)], 1, 0, 1, 10m, 500m, 0m, 50, false,
            MonitoringFrequency.EveryThreeDays));
        return (Controller(memberships, header, service), proxy);
    }

    // The stores have no handler: a call to either would throw.
    private static OnboardingController Controller((string Role, Guid Tenant)[] memberships, Guid? header, IPromptMonitoringService? monitoring)
    {
        var context = new DefaultHttpContext();
        if (memberships.Length > 0)
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(new(Guid.NewGuid(), "user@example.test", null, "active",
                memberships.Select(item => new TenantMembershipView(item.Tenant, "Team", item.Role, "active")).ToArray()), Guid.NewGuid(), "first-round-session");
        if (header is { } tenant) context.Request.Headers["X-Tenant-Id"] = tenant.ToString();
        return new(McpStoreProxy.Create<IManagementStore>().Store, McpStoreProxy.Create<IOnboardingProgressStore>().Store, new TenantContextResolver(new Production()), monitoring)
            { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    private sealed class Production : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
