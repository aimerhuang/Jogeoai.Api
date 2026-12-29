using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

/// <summary>
/// 引导完成即启动监控（Trellis 12-15-new-user-monitoring-autostart，REQ-1）：首次完成且新建了启用提问时，提交后按新建提问同样的路径
/// 立即采集并同步 App 计划；重复提交不再触发；监控失败只记日志，响应仍为 200 且 JSON 不变（内部的新提问标识不出现在响应中）。
/// 直接构造 Controller，Store 为 DispatchProxy，监控服务为记录调用的桩；不连数据库。
/// </summary>
public sealed class OnboardingMonitoringStartTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Site = Guid.NewGuid();
    // The JSON options of the API (Program.cs).
    private static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task TheFirstCompletionCollectsTheNewEnabledPromptsAndSyncsTheAppPlan()
    {
        var created = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var (controller, monitoring, _, _) = Build(Completion(2, created));

        var result = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(200, ok.StatusCode ?? 200);
        Assert.Equal([("CollectNewPromptsAsync", Tenant, Site), ("SyncAppPlanAsync", Tenant, Site)],
            monitoring.Calls.Select(call => (call.Method, call.Tenant, call.Site)));
        Assert.Equal(created, monitoring.Calls[0].PromptIds);
        // The public JSON is unchanged: the internal prompt ids are never serialized.
        var json = JsonSerializer.SerializeToElement(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(["brand", "competitorsCreated", "promptsCreated", "progress"], json.EnumerateObject().Select(member => member.Name));
    }

    // PRD R3.2 / R3.3: the frequency is stored with the completion, not handed to the start; an old client that sends none keeps the daily default.
    [Theory]
    [InlineData("""{"competitors":[],"prompts":[],"frequency":"every_three_days"}""", MonitoringFrequency.EveryThreeDays)]
    [InlineData("""{"competitors":[],"prompts":[],"frequency":"weekly"}""", MonitoringFrequency.Weekly)]
    [InlineData("""{"competitors":[],"prompts":[],"frequency":null}""", null)]
    [InlineData("""{"competitors":[],"prompts":[]}""", null)]
    public async Task TheConfirmedFrequencyReachesTheStoreWithTheCompletion(string body, MonitoringFrequency? expected)
    {
        var (controller, monitoring, _, store) = Build(Completion(1, [Guid.NewGuid()]));

        var result = await controller.Complete(Site, JsonSerializer.Deserialize<OnboardingCompletionRequest>(body, Api)!, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
        var call = Assert.Single(store.Calls);
        Assert.Equal((nameof(IManagementStore.CompleteOnboardingAsync), Tenant, Site), (call.Method, call.Args[0], call.Args[1]));
        Assert.Equal(expected, Assert.IsType<OnboardingCompletionRequest>(call.Args[2]).Frequency);
        Assert.Equal(["CollectNewPromptsAsync", "SyncAppPlanAsync"], monitoring.Calls.Select(item => item.Method));
    }

    [Fact]
    public async Task AFrequencyThatCannotBeKeptRefusesTheCompletionAndStartsNothing()
    {
        var (controller, monitoring, _, store) = Build(Completion(1, [Guid.NewGuid()]));
        store.Handlers[nameof(IManagementStore.CompleteOnboardingAsync)] = _ =>
            Task.FromException<OnboardingCompletionView>(new CollectorStoreException("ONBOARDING_FREQUENCY_SCHEMA_NOT_MIGRATED", "暂时只能选择「1天1次」。", 503));

        var refused = await controller.Complete(Site, new OnboardingCompletionRequest([], [], MonitoringFrequency.Weekly), CancellationToken.None);

        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(refused.Result).StatusCode);
        Assert.Empty(monitoring.Calls);
        // An unknown value never reaches the action: it fails while the body is read (400).
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OnboardingCompletionRequest>("""{"frequency":"twice_daily"}""", Api));
    }

    [Fact]
    public async Task AReplayOfACompletedOnboardingDoesNotStartMonitoringAgain()
    {
        // A completed onboarding creates nothing: the store returns no prompt ids (null from older stores, or an empty list).
        foreach (var ids in new IReadOnlyList<Guid>?[] { null, [] })
        {
            var (controller, monitoring, _, _) = Build(Completion(0, ids));
            var result = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);
            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Empty(monitoring.Calls);
        }
    }

    [Fact]
    public async Task AMonitoringFailureIsOnlyLoggedAndTheCompletionStillSucceeds()
    {
        // A thrown failure of the instant collection: logged as a warning, the App plan is still synchronized.
        var (controller, monitoring, logger, _) = Build(Completion(1, [Guid.NewGuid()]));
        monitoring.CollectFailure = new InvalidOperationException("boom");
        var result = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);
        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["CollectNewPromptsAsync", "SyncAppPlanAsync"], monitoring.Calls.Select(call => call.Method));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("InstantCollectionFailed", StringComparison.Ordinal));

        // A business refusal (no available model) comes back as a skipped result: a warning with the reason code.
        (controller, monitoring, logger, _) = Build(Completion(1, [Guid.NewGuid()]));
        monitoring.Instant = new InstantCollectionView(InstantCollectionStatus.Skipped, null, 0, 0m, "MONITORING_PROVIDER_UNAVAILABLE", "监控服务尚未配置或不可用，请联系管理员。");
        monitoring.SyncFailure = new InvalidOperationException("sync");
        result = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);
        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("MONITORING_PROVIDER_UNAVAILABLE", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("AppPlanSyncFailed", StringComparison.Ordinal));

        // A brand that only monitors through the App plan has no main plan to collect instantly: information, not a warning.
        (controller, monitoring, logger, _) = Build(Completion(1, [Guid.NewGuid()]));
        monitoring.Instant = new InstantCollectionView(InstantCollectionStatus.Skipped, null, 0, 0m, "MONITORING_TARGETS_REQUIRED", "请启用至少一个可用于每日监控的采集目标。");
        result = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);
        Assert.IsType<OkObjectResult>(result.Result);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task WithoutTheMonitoringServiceTheCompletionIsUnchangedAndStoreErrorsStillMapToTheirStatus()
    {
        var (managementStore, proxy) = McpStoreProxy.Create<IManagementStore>();
        proxy.Handlers[nameof(IManagementStore.CompleteOnboardingAsync)] = _ => Task.FromResult(Completion(1, [Guid.NewGuid()]));
        var (progressStore, _) = McpStoreProxy.Create<IOnboardingProgressStore>();
        var bare = new OnboardingController(managementStore, progressStore, new TenantContextResolver(new TestEnvironment()))
            { ControllerContext = new ControllerContext { HttpContext = Context() } };
        Assert.IsType<OkObjectResult>((await bare.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None)).Result);

        // A refused completion (validation) never reaches the monitoring service.
        var (controller, monitoring, _, store) = Build(Completion(1, [Guid.NewGuid()]));
        store.Handlers[nameof(IManagementStore.CompleteOnboardingAsync)] = _ =>
            Task.FromException<OnboardingCompletionView>(new CollectorStoreException("PROMPT_SELECTION_LIMIT", "请选择 1–5 个监控问题。", 400));
        var refused = await controller.Complete(Site, new OnboardingCompletionRequest([], []), CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(refused.Result).StatusCode);
        Assert.Empty(monitoring.Calls);
    }

    private static OnboardingCompletionView Completion(int created, IReadOnlyList<Guid>? ids)
        => new(new BrandView(Site, "品牌", null, [], [], "CN", "zh-CN", "Asia/Shanghai", "active", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            0, created, new OnboardingProgressView(Site, "complete", true, 5, DateTimeOffset.UtcNow), ids);

    private static (OnboardingController Controller, StubMonitoring Monitoring, ListLogger Logger, McpStoreProxy Store) Build(OnboardingCompletionView completion)
    {
        var (managementStore, proxy) = McpStoreProxy.Create<IManagementStore>();
        proxy.Handlers[nameof(IManagementStore.CompleteOnboardingAsync)] = _ => Task.FromResult(completion);
        var (progressStore, _) = McpStoreProxy.Create<IOnboardingProgressStore>();
        var monitoring = new StubMonitoring();
        var logger = new ListLogger();
        var controller = new OnboardingController(managementStore, progressStore, new TenantContextResolver(new TestEnvironment()), monitoring, logger)
            { ControllerContext = new ControllerContext { HttpContext = Context() } };
        return (controller, monitoring, logger, proxy);
    }

    private static DefaultHttpContext Context() => Context(Tenant);

    private static DefaultHttpContext Context(Guid tenant)
    {
        var context = new DefaultHttpContext();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new(Guid.NewGuid(), "owner@example.test", "Owner", "active", [new TenantMembershipView(tenant, "Team", "owner", "active")]),
            Guid.NewGuid(), "onboarding-session");
        return context;
    }

    /// <summary>引导控制器（团队所有者会话）；隔离库用例用真实 Store 与监控服务走完引导完成接口。</summary>
    internal static OnboardingController ControllerFor(Guid tenant, IManagementStore management, IPromptMonitoringService? monitoring)
        => new(management, McpStoreProxy.Create<IOnboardingProgressStore>().Store, new TenantContextResolver(new TestEnvironment()), monitoring)
            { ControllerContext = new ControllerContext { HttpContext = Context(tenant) } };

    private sealed class ListLogger : ILogger<OnboardingController>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubMonitoring : IPromptMonitoringService
    {
        public List<(string Method, Guid Tenant, Guid Site, Guid[] PromptIds)> Calls { get; } = [];
        public InstantCollectionView? Instant = new(InstantCollectionStatus.Started, Guid.NewGuid(), 2, 20m);
        public Exception? CollectFailure;
        public Exception? SyncFailure;

        public Task<InstantCollectionView?> CollectNewPromptsAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((nameof(CollectNewPromptsAsync), tenantId, siteId, promptIds.ToArray()));
            return CollectFailure is not null ? Task.FromException<InstantCollectionView?>(CollectFailure) : Task.FromResult(Instant);
        }

        public Task SyncAppPlanAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        {
            Calls.Add((nameof(SyncAppPlanAsync), tenantId, siteId, []));
            return SyncFailure is not null ? Task.FromException(SyncFailure) : Task.CompletedTask;
        }

        public Task<PromptMonitoringView> EnsureAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PromptMonitoringView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PromptMonitoringView> ReadAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PromptMonitoringEstimateView> EstimateAsync(Guid tenantId, Guid siteId, PromptMonitoringEstimateRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PlatformsEstimateView> EstimateTargetsAsync(Guid tenantId, Guid siteId, PlatformsEstimateRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TeamMonitoringEstimateView> EstimateTeamMonitoringAsync(Guid tenantId, TeamMonitoringEstimateRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<InstantCollectionView?> CollectAddedTargetsAsync(Guid tenantId, Guid siteId, PromptView before, PromptView after,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
