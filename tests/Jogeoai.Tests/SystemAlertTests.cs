using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Tests;

/// <summary>系统告警（095）不连数据库的部分：判定规则、经真实管道的记录、缓冲合并与写入服务、管理接口的权限。SQL 部分见 <c>SystemAlertSqlTests</c>。</summary>
public sealed class SystemAlertTests
{
    private const string Dashboard = "/api/v1/sites/11111111-1111-1111-1111-111111111111/analytics/brand-dashboard";
    private const string Session = "system-alert-session";

    // ---- 经真实 HTTP 管道 ----

    [Fact]
    public async Task RejectedReportRequestsAreRecordedOnceWithTheTemplateAndWithoutRequestValues()
    {
        await using var host = await Host.StartAsync();
        using var response = await host.GetAsync($"{Dashboard}?compareWindow=previous&tag=secret-tag-value&from=someone%40example.test");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_FILTER", await CodeAsync(response));

        var signal = Assert.Single(host.Signals);
        Assert.Equal((SystemAlertValues.SourceApi, SystemAlertValues.SeverityWarning, "INVALID_FILTER", "GET", 400),
            (signal.Source, signal.Severity, signal.Code, signal.HttpMethod, signal.HttpStatus));
        Assert.Equal("api/v1/sites/{siteId:guid}/analytics/brand-dashboard", signal.Route);
        Assert.Equal(Host.Tenant, signal.TenantId);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), signal.SiteId);
        var text = JsonSerializer.Serialize(signal);
        Assert.DoesNotContain("secret-tag-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("example.test", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreFailuresAndUnhandledExceptionsAreErrorsAndTheResponseIsUnchanged()
    {
        await using var host = await Host.StartAsync();
        host.Analytics.Handlers[nameof(IAnalyticsQueryStore.BrandDashboardAsync)] = _ =>
            throw new CollectorStoreException("REPORT_STORE_DOWN", "报表暂时不可用。", 503);
        using (var response = await host.GetAsync(Dashboard))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("REPORT_STORE_DOWN", await CodeAsync(response));
        }
        host.Analytics.Handlers[nameof(IAnalyticsQueryStore.BrandDashboardAsync)] = _ =>
            throw new InvalidOperationException("password=hunter2 for someone@example.test");
        using (var response = await host.GetAsync(Dashboard)) Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var signals = host.Signals.ToArray();
        Assert.Equal(["REPORT_STORE_DOWN", SystemAlertRules.UnhandledCode], signals.Select(item => item.Code));
        Assert.All(signals, item => Assert.Equal(SystemAlertValues.SeverityError, item.Severity));
        Assert.Equal(("报表暂时不可用。", (string?)null), (signals[0].Message, signals[0].ExceptionType));
        Assert.Equal((null, nameof(InvalidOperationException)), (signals[1].Message, signals[1].ExceptionType));
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(signals), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SNAPSHOT_EXPIRED", 409)]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    [InlineData("TENANT_FORBIDDEN", 403)]
    [InlineData("INVALID_CURSOR", 400)]
    [InlineData("TENANT_REQUIRED", 400)]
    public async Task OrdinaryReportOutcomesAreNotAlerts(string code, int status)
    {
        await using var host = await Host.StartAsync();
        host.Analytics.Handlers[nameof(IAnalyticsQueryStore.BrandDashboardAsync)] = _ => throw new CollectorStoreException(code, "说明", status);
        using var response = await host.GetAsync(Dashboard);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(host.Signals);
    }

    [Fact]
    public async Task SignedOutRequestsFormErrorsAndTheAlertEndpointsThemselvesAreNotAlerts()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.GetAsync(Dashboard, session: false)) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using (var response = await host.SendAsync("PATCH", $"/api/v1/admin/system-alerts/{Guid.NewGuid()}", "null"))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        host.Alerts.Handlers[nameof(ISystemAlertStore.SummaryAsync)] = _ => throw new CollectorStoreException("SYSTEM_ALERT_SCHEMA_NOT_MIGRATED", "未迁移", 503);
        using (var response = await host.GetAsync("/api/v1/admin/system-alerts/summary"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(host.Signals);
    }

    [Fact]
    public async Task AFailingRecorderNeverChangesTheResponse()
    {
        await using var host = await Host.StartAsync();
        host.RecorderFails = true;
        using var response = await host.GetAsync($"{Dashboard}?compareWindow=previous");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_FILTER", await CodeAsync(response));
    }

    [Fact]
    public async Task TheAdministrationEndpointsRequireASystemAdministrator()
    {
        var id = Guid.NewGuid();
        (string Method, string Path, string? Body)[] requests =
        [
            ("GET", "/api/v1/admin/system-alerts", null), ("GET", "/api/v1/admin/system-alerts/summary", null),
            ("PATCH", $"/api/v1/admin/system-alerts/{id}", """{"status":"resolved"}"""),
        ];
        await using (var host = await Host.StartAsync(admin: false))
        {
            foreach (var (method, path, body) in requests)
            {
                using var signedOut = await host.SendAsync(method, path, body, session: false);
                Assert.Equal((HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED"), (signedOut.StatusCode, await CodeAsync(signedOut)));
                using var member = await host.SendAsync(method, path, body);
                Assert.Equal((HttpStatusCode.Forbidden, "ADMIN_REQUIRED"), (member.StatusCode, await CodeAsync(member)));
            }
            Assert.Empty(host.Alerts.Calls);
        }
        await using (var host = await Host.StartAsync())
        {
            host.Alerts.Handlers[nameof(ISystemAlertStore.SummaryAsync)] = _ => Task.FromResult(new SystemAlertSummary(3, 2));
            using var response = await host.GetAsync("/api/v1/admin/system-alerts/summary");
            Assert.Equal("""{"openCount":3,"openErrorCount":2}""", await response.Content.ReadAsStringAsync());
        }
        var type = typeof(AdminSystemAlertsController);
        Assert.Equal(TenantFreezeExemption.SystemAdministrator, type.GetCustomAttribute<TenantFreezeExemptAttribute>()!.Reason);
        Assert.All(type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly),
            method => Assert.Null(method.GetCustomAttribute<AdminViewReadableAttribute>()));
    }

    // ---- 缓冲与写入服务 ----

    [Fact]
    public void TheBufferMergesTheSameKindAndDropsNewKindsWhenFull()
    {
        var buffer = new SystemAlertBuffer();
        Parallel.For(0, 1000, index => buffer.Record(Signal("SAME") with { TenantId = Guid.NewGuid(), Message = $"m{index}" }));
        Assert.Equal(1000, Assert.Single(buffer.Drain()).Occurrences);
        Assert.Empty(buffer.Drain());

        for (var index = 0; index < SystemAlertBuffer.Capacity + 5; index++) buffer.Record(Signal($"CODE_{index}"));
        buffer.Record(Signal("CODE_0"));
        Assert.Equal((5L, 0L), (buffer.TakeDropped(), buffer.TakeDropped()));
        var items = buffer.Drain();
        Assert.Equal(SystemAlertBuffer.Capacity, items.Count);
        Assert.Equal(2, items.Single(item => item.Signal.Code == "CODE_0").Occurrences);
    }

    [Fact]
    public void TheFingerprintIgnoresWhoWasAffectedButNotWhatFailed()
    {
        var signal = Signal("A");
        Assert.Equal(signal.Fingerprint(), (signal with { TenantId = Guid.NewGuid(), SiteId = Guid.NewGuid(), Message = "x", ExceptionType = "E" }).Fingerprint());
        SystemAlertSignal[] others = [signal with { Code = "B" }, signal with { Route = "r2" }, signal with { HttpMethod = "POST" },
            signal with { HttpStatus = 502 }, signal with { Source = SystemAlertValues.SourceAnalysis }];
        Assert.Equal(6, others.Append(signal).Select(item => item.Fingerprint()).Distinct().Count());
    }

    [Fact]
    public async Task AFailedWriteIsKeptForTheNextRoundAndAMissingTableIsDropped()
    {
        var buffer = new SystemAlertBuffer();
        var (store, proxy) = Jogeoai.Tests.Mcp.McpStoreProxy.Create<ISystemAlertStore>();
        using var service = new SystemAlertWriterService(buffer, store, NullLogger<SystemAlertWriterService>.Instance);
        proxy.Handlers[nameof(ISystemAlertStore.RecordAsync)] = _ => throw new InvalidOperationException("database down");
        buffer.Record(Signal("A"));
        buffer.Record(Signal("B"));
        await service.FlushAsync(CancellationToken.None);
        buffer.Record(Signal("A"));

        var written = new List<SystemAlertBatchItem>();
        proxy.Handlers[nameof(ISystemAlertStore.RecordAsync)] = args => { written.Add((SystemAlertBatchItem)args[0]!); return Task.FromResult(true); };
        await service.StopAsync(CancellationToken.None); // the last flush runs on shutdown
        Assert.Equal([("A", 2L), ("B", 1L)], written.Select(item => (item.Signal.Code, item.Occurrences)).Order());

        proxy.Handlers[nameof(ISystemAlertStore.RecordAsync)] = _ => Task.FromResult(false);
        buffer.Record(Signal("C"));
        await service.FlushAsync(CancellationToken.None);
        Assert.Empty(buffer.Drain());
    }

    [Theory]
    [InlineData("邮箱 a@b.test 不可用", "邮箱 [已隐藏] 不可用")]
    [InlineData("固定文案", "固定文案")]
    [InlineData(null, null)]
    public void EmailsAreHiddenFromMessages(string? message, string? expected) => Assert.Equal(expected, SystemAlertRules.HideEmails(message));

    private static SystemAlertSignal Signal(string code)
        => new(SystemAlertValues.SourceApi, SystemAlertValues.SeverityError, code, "m", "GET", "api/v1/x", 500);

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private sealed class Recorder(Host owner) : ISystemAlertRecorder
    {
        public void Record(SystemAlertSignal signal)
        {
            if (owner.RecorderFails) throw new InvalidOperationException("recorder failed");
            owner.Signals.Enqueue(signal);
        }
    }

    // 与 Program.cs 相同的顺序：告警中间件 → 会话 → 授权 → Controller（全局告警过滤器）。
    private sealed class Host : IAsyncDisposable
    {
        internal static readonly Guid Tenant = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private WebApplication app = null!;
        private HttpClient client = null!;

        internal ConcurrentQueue<SystemAlertSignal> Signals { get; } = new();
        internal bool RecorderFails { get; set; }
        internal Jogeoai.Tests.Mcp.McpStoreProxy Analytics { get; private set; } = null!;
        internal Jogeoai.Tests.Mcp.McpStoreProxy Alerts { get; private set; } = null!;

        internal static async Task<Host> StartAsync(bool admin = true)
        {
            var host = new Host();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(AnalyticsController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var (identityStore, identity) = Jogeoai.Tests.Mcp.McpStoreProxy.Create<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult((string)args[0]! == Session
                ? new AuthenticatedRequestContext(new AuthUserView(Guid.NewGuid(), "owner@example.test", null, "active",
                    [new(Tenant, "Team", "owner", "active")]), Guid.NewGuid(), Session)
                : null);
            var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
            ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
            var (analytics, analyticsProxy) = Jogeoai.Tests.Mcp.McpStoreProxy.Create<IAnalyticsQueryStore>();
            var (alerts, alertsProxy) = Jogeoai.Tests.Mcp.McpStoreProxy.Create<ISystemAlertStore>();
            (host.Analytics, host.Alerts) = (analyticsProxy, alertsProxy);
            builder.Services.AddSingleton(identityStore);
            builder.Services.AddSingleton(research);
            builder.Services.AddSingleton(analytics);
            builder.Services.AddSingleton(alerts);
            foreach (var parameter in typeof(AnalyticsController).GetConstructors().Single().GetParameters())
                if (parameter.ParameterType.IsInterface && builder.Services.All(item => item.ServiceType != parameter.ParameterType))
                    builder.Services.AddSingleton(parameter.ParameterType, typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, [])!
                        .MakeGenericMethod(parameter.ParameterType, typeof(Jogeoai.Tests.Mcp.McpStoreProxy)).Invoke(null, null)!);
            builder.Services.AddSingleton<ISystemAlertRecorder>(new Recorder(host));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<TenantContextResolver>();
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddControllers(options => options.Filters.Add<SystemAlertResultFilter>())
                .AddApplicationPart(typeof(AnalyticsController).Assembly);
            host.app = builder.Build();
            host.app.UseMiddleware<SystemAlertMiddleware>();
            host.app.UseMiddleware<SessionAuthenticationMiddleware>();
            host.app.UseAuthorization();
            host.app.MapControllers().RequireJogeoaiSession();
            await host.app.StartAsync();
            host.client = new HttpClient { BaseAddress = new Uri(host.app.Urls.Single()) };
            return host;
        }

        internal Task<HttpResponseMessage> GetAsync(string path, bool session = true) => SendAsync("GET", path, null, session);

        internal async Task<HttpResponseMessage> SendAsync(string method, string path, string? body, bool session = true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (session) request.Headers.Authorization = new("Bearer", Session);
            return await client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }
}
