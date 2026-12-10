using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 采集参数（迁移 068）的接口层，不连接数据库：管理接口的系统管理员校验先于任何存储调用、响应形状、取值校验与稳定错误码；
/// 网页终端在线心跳与网页绑定列表的控制器行为；激活、App 绑定上报、心跳的请求与响应 JSON；Swagger 中文说明。
/// </summary>
public sealed class CollectorRuntimeSettingsApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-09T01:02:03.456789Z", CultureInfo.InvariantCulture);
    private const string RuntimeJson = """{"heartbeatIntervalSeconds":30,"webProbeIntervalSeconds":90}""";

    private static CollectorRuntimeSettingsUpdateRequest Body(string json)
        => JsonSerializer.Deserialize<CollectorRuntimeSettingsUpdateRequest>(json, Json)!;

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task BothEndpointsRequireASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.Get(default)).Result!, status, code);
        AssertError((await f.Controller.Update(new(30, 120), default)).Result!, status, code);
        // An invalid body does not change the answer: the caller is checked first.
        AssertError((await f.Controller.Update(new(0, 0), default)).Result!, status, code);
        AssertError((await f.Controller.Update(null!, default)).Result!, status, code);
        Assert.Empty(f.Store.Calls);
    }

    [Fact]
    public async Task AdministratorReadsTheSettingsWithTheirRangesAndSavesAsThemselves()
    {
        var f = new Fixture();
        var modifier = Guid.NewGuid();
        f.Store.View = new(new(45, 150), At, modifier, "运维");
        var read = Assert.IsType<OkObjectResult>((await f.Controller.Get(default)).Result);
        var json = JsonSerializer.SerializeToNode(Assert.IsType<CollectorRuntimeSettingsResponse>(read.Value), Json)!.AsObject();
        // The contract the admin page reads: the two values, both ranges with their defaults, the last modification.
        Assert.Equal(["heartbeatIntervalSeconds", "webProbeIntervalSeconds", "heartbeatIntervalRange", "webProbeIntervalRange",
            "updatedAt", "updatedBy", "updatedByName"], json.Select(member => member.Key));
        Assert.Equal((45, 150), ((int)json["heartbeatIntervalSeconds"]!, (int)json["webProbeIntervalSeconds"]!));
        Assert.Equal("""{"min":15,"max":300,"default":60}""", json["heartbeatIntervalRange"]!.ToJsonString());
        Assert.Equal("""{"min":60,"max":300,"default":120}""", json["webProbeIntervalRange"]!.ToJsonString());
        Assert.Equal((At, modifier, "运维"), (json["updatedAt"]!.GetValue<DateTimeOffset>(), json["updatedBy"]!.GetValue<Guid>(),
            (string)json["updatedByName"]!));

        // The seed row of the migration has no modifier; the fields are present and null.
        f.Store.View = new(CollectorRuntimeSettings.Default, At, null, null);
        var seed = JsonSerializer.SerializeToNode(Assert.IsType<OkObjectResult>((await f.Controller.Get(default)).Result).Value, Json)!.AsObject();
        Assert.Equal((60, 120), ((int)seed["heartbeatIntervalSeconds"]!, (int)seed["webProbeIntervalSeconds"]!));
        Assert.True(seed.ContainsKey("updatedBy") && seed["updatedBy"] is null && seed.ContainsKey("updatedByName") && seed["updatedByName"] is null);

        // Saving passes both values, the expected version and the session user; the response is the store's new view.
        var saved = Assert.IsType<OkObjectResult>((await f.Controller.Update(Body(
            """{"heartbeatIntervalSeconds":30,"webProbeIntervalSeconds":90,"expectedUpdatedAt":"2026-12-09T01:02:03.456789Z"}"""), default)).Result);
        Assert.Equal((30, 90, At, f.UserId), f.Store.LastSave);
        var response = Assert.IsType<CollectorRuntimeSettingsResponse>(saved.Value);
        Assert.Equal((30, 90, f.UserId), (response.HeartbeatIntervalSeconds, response.WebProbeIntervalSeconds, response.UpdatedBy));
        // expectedUpdatedAt is optional.
        Assert.IsType<OkObjectResult>((await f.Controller.Update(Body("""{"heartbeatIntervalSeconds":15,"webProbeIntervalSeconds":300}"""), default)).Result);
        Assert.Equal((15, 300, null, f.UserId), f.Store.LastSave);
        Assert.Equal([nameof(ICollectorRuntimeSettings.GetViewAsync), nameof(ICollectorRuntimeSettings.GetViewAsync),
            nameof(ICollectorRuntimeSettings.SaveAsync), nameof(ICollectorRuntimeSettings.SaveAsync)], f.Store.Calls);
    }

    [Theory]
    [InlineData("""{}""", 0, 0)]
    [InlineData("""{"heartbeatIntervalSeconds":30}""", 30, 0)]
    [InlineData("""{"webProbeIntervalSeconds":120}""", 0, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":null,"webProbeIntervalSeconds":120}""", 0, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":30.5,"webProbeIntervalSeconds":120}""", 0, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":60,"webProbeIntervalSeconds":1e400}""", 60, 0)]
    [InlineData("""{"heartbeatIntervalSeconds":99999999999,"webProbeIntervalSeconds":120}""", 0, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":-60,"webProbeIntervalSeconds":120}""", 0, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":14,"webProbeIntervalSeconds":120}""", 14, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":301,"webProbeIntervalSeconds":120}""", 301, 120)]
    [InlineData("""{"heartbeatIntervalSeconds":60,"webProbeIntervalSeconds":59}""", 60, 59)]
    [InlineData("""{"heartbeatIntervalSeconds":60,"webProbeIntervalSeconds":301}""", 60, 301)]
    public async Task MissingFractionalOrOutOfRangeValuesAreRefusedWithTheStableCode(string body, int heartbeat, int probe)
    {
        var f = new Fixture();
        AssertError((await f.Controller.Update(Body(body), default)).Result!, 400, CollectorRuntimeSettings.InvalidCode);
        // The store saw the value (0 stands for missing or not an integer) and refused it; nothing was saved.
        Assert.Equal((heartbeat, probe), f.Store.LastAttempt);
        Assert.Null(f.Store.LastSave);
    }

    [Fact]
    public async Task AnEmptyBodyIsRefusedWithoutAStoreCallAndANonNumberNeverReachesTheAction()
    {
        var f = new Fixture();
        AssertError((await f.Controller.Update(null!, default)).Result!, 400, "INVALID_REQUEST");
        Assert.Empty(f.Store.Calls);
        // A string where a number is expected fails model binding (the framework's 400), like the other duration fields.
        foreach (var body in new[] { """{"heartbeatIntervalSeconds":"30","webProbeIntervalSeconds":120}""", """{"heartbeatIntervalSeconds":true,"webProbeIntervalSeconds":120}""" })
            Assert.Throws<JsonException>(() => Body(body));
    }

    [Theory]
    [InlineData(CollectorRuntimeSettings.SchemaNotMigratedCode, 503)]
    [InlineData(CollectorRuntimeSettings.VersionConflictCode, 409)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "failure", status);
        AssertError((await f.Controller.Get(default)).Result!, status, code);
        AssertError((await f.Controller.Update(new(30, 120, At), default)).Result!, status, code);
    }

    [Fact]
    public async Task WebHeartbeatAndBindingListAnswerOnlyAnAuthenticatedNodeAndCarryTheRuntime()
    {
        var store = DispatchProxy.Create<IAndroidWebNodeStore, WebStoreProxy>();
        var proxy = (WebStoreProxy)(object)store;
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.68");
        var controller = new AndroidWebNodeController(store) { ControllerContext = new() { HttpContext = context } };
        var request = JsonSerializer.Deserialize<AndroidWebHeartbeat>("""
            {"collectorBuildRevision":"web-rev","terminal":{"runId":"run-0123456789abcdef","uptimeSeconds":7,"heartbeatIntervalSeconds":30,"webProbeIntervalSeconds":90},
             "devices":[{"deviceId":"emulator-5554","online":true,"state":"ready","observedAgeSeconds":2,"androidVersion":"15"},{"deviceId":"emulator-5556","online":false}]}
            """, Json)!;
        Assert.Equal(("web-rev", 30L, 90L, 2), (request.CollectorBuildRevision, request.Terminal!.HeartbeatIntervalSeconds,
            request.Terminal.WebProbeIntervalSeconds, request.Devices!.Count));
        Assert.Equal(new AndroidWebHeartbeatDevice("emulator-5554", true, "ready", 2, "15"), request.Devices[0]);
        Assert.Equal(new AndroidWebHeartbeatDevice("emulator-5556", false), request.Devices[1]);
        // The smallest body a terminal may send.
        var minimal = JsonSerializer.Deserialize<AndroidWebHeartbeat>("""{"collectorBuildRevision":"web-rev"}""", Json)!;
        Assert.Equal((null, null), (minimal.Terminal, minimal.Devices));

        // Without the node identity the filter would have set, nothing reaches the store.
        Assert.IsType<UnauthorizedResult>(await controller.NodeHeartbeat(request, default));
        Assert.IsType<UnauthorizedResult>(await controller.Bindings(default));
        Assert.Empty(proxy.Calls);

        context.Items[AppNodeAuthenticationFilter.NodeItemKey] = new AppNodeIdentity("mac-1", AppNodeStatus.Active);
        proxy.Runtime = new(30, 90);
        proxy.Heartbeat = new("2026-12-09T01:02:03.456Z", new(30, 90), [new("emulator-5558", AppPoolRules.DeviceLimitExceededCode)]);
        var beat = Assert.IsType<OkObjectResult>(await controller.NodeHeartbeat(request, default));
        Assert.Equal(("mac-1", request, "192.0.2.68"), proxy.LastHeartbeat);
        Assert.Equal("""{"serverTime":"2026-12-09T01:02:03.456Z","runtime":""" + RuntimeJson
            + ""","ignoredDevices":[{"deviceId":"emulator-5558","code":"device_limit_exceeded"}],"webProtocol":1,"ignoredSites":[]}""",
            JsonSerializer.Serialize(beat.Value, Json));
        var list = Assert.IsType<OkObjectResult>(await controller.Bindings(default));
        Assert.Equal("""{"bindings":[],"runtime":""" + RuntimeJson + "}", JsonSerializer.Serialize(list.Value, Json));

        // Store errors keep their status and code.
        foreach (var (code, status) in new[] { ("INVALID_ANDROID_WEB_REQUEST", 400), ("APP_NODE_NOT_FOUND", 404), ("APP_CHANNEL_SCHEMA_NOT_MIGRATED", 503) })
        {
            proxy.Failure = new CollectorStoreException(code, "failure", status);
            AssertError(await controller.NodeHeartbeat(request, default), status, code);
        }

        // Same authentication, rate limit and body limit as the other node actions of the controller.
        var action = typeof(AndroidWebNodeController).GetMethod(nameof(AndroidWebNodeController.NodeHeartbeat))!;
        Assert.Equal("heartbeat", action.GetCustomAttribute<HttpPostAttribute>()!.Template);
        // 网站声明（迁移 070）让心跳最多带 64 台 × 16 个网站，上限是 256 KiB。
        Assert.Equal(CollectorRequestLimits.WebHeartbeat,
            ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)Assert.Single(action.GetCustomAttributes<RequestSizeLimitAttribute>())).MaxRequestBodySize);
        // The token filter and the rate limit are declared on the controller, so the action cannot opt out of either;
        // [AllowAnonymous] there only exempts it from the user-session policy.
        Assert.NotNull(typeof(AndroidWebNodeController).GetCustomAttribute<AppNodeAuthenticationFilter>());
        Assert.Empty(action.GetCustomAttributes<DisableRateLimitingAttribute>());
        Assert.Equal(CollectorRateLimit.Policy, typeof(AndroidWebNodeController).GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
    }

    [Fact]
    public void RuntimeIsAppendedToTheExistingResponsesAndOldRequestsStillParse()
    {
        // Activation and the web bindings list: every former member is unchanged, runtime comes last and is never null.
        Assert.Equal("""{"nodeId":"n","name":"terminal","token":"t","maxDevices":4,"serverTime":"2026-12-09T01:02:03.456Z","runtime":"""
            + RuntimeJson + "}", JsonSerializer.Serialize(new AppActivationResult("n", "terminal", "t", 4, "2026-12-09T01:02:03.456Z")
            {
                Runtime = new(30, 90),
            }, Json));
        Assert.EndsWith(""","runtime":{"heartbeatIntervalSeconds":60,"webProbeIntervalSeconds":120}}""",
            JsonSerializer.Serialize(new AppActivationResult("n", "terminal", "t", 4, "2026-12-09T01:02:03.456Z"), Json));
        Assert.Equal("""{"bindings":[],"runtime":{"heartbeatIntervalSeconds":60,"webProbeIntervalSeconds":120}}""",
            JsonSerializer.Serialize(new AndroidWebNodeBindingList([]), Json));
        Assert.Equal(new CollectorRuntimeIntervals(60, 120), CollectorRuntimeIntervals.Default);
        Assert.Equal(new CollectorRuntimeIntervals(15, 300), new CollectorRuntimeSettings(15, 300).ToRuntime());
        // The settings record itself gained no serialized member.
        Assert.Equal("""{"heartbeatIntervalSeconds":15,"webProbeIntervalSeconds":300}""",
            JsonSerializer.Serialize(new CollectorRuntimeSettings(15, 300).ToRuntime(), Json));

        // An old collector's terminal block has no interval; a new one may send either; a fraction is read as invalid.
        var legacy = JsonSerializer.Deserialize<AppTerminalReport>("""{"runId":"run-0123456789abcdef","uptimeSeconds":7}""", Json)!;
        Assert.Equal((null, null), (legacy.HeartbeatIntervalSeconds, legacy.WebProbeIntervalSeconds));
        var current = JsonSerializer.Deserialize<AppTerminalReport>(
            """{"runId":"run-0123456789abcdef","uptimeSeconds":7,"heartbeatIntervalSeconds":30,"webProbeIntervalSeconds":90}""", Json)!;
        Assert.Equal((30L, 90L, 7L), (current.HeartbeatIntervalSeconds, current.WebProbeIntervalSeconds, current.UptimeSeconds));
        var fraction = JsonSerializer.Deserialize<AppTerminalReport>("""{"runId":"r","uptimeSeconds":7,"heartbeatIntervalSeconds":30.5}""", Json)!;
        Assert.Null(CollectorRuntimeSettings.ReportedInterval(fraction.HeartbeatIntervalSeconds));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(-1L, null)]
    [InlineData(0L, null)]
    [InlineData(1L, 1)]
    [InlineData(15L, 15)]
    [InlineData(301L, 301)]
    [InlineData(86_400L, 86_400)]
    [InlineData(86_401L, null)]
    [InlineData(long.MaxValue, null)]
    public void ASelfReportedIntervalIsKeptBetweenOneSecondAndOneDay(long? reported, int? stored)
        => Assert.Equal(stored, CollectorRuntimeSettings.ReportedInterval(reported));

    [Fact]
    public async Task RoutesAndSchemasAreDocumentedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(CollectorRuntimeSettingsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(CollectorRuntimeSettingsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.OperationFilter<AnalyticsOpenApiOperationFilter>();
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application", "Jogeoai.Providers.Abstractions" })
                options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"),
                    includeControllerXmlComments: assembly == "Jogeoai.Api");
        });
        await using var app = builder.Build();
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var settings = paths.GetProperty("/api/v1/admin/collector-runtime-settings");
            Assert.Equal(["get", "put"], settings.EnumerateObject().Select(operation => operation.Name).Order());
            foreach (var method in new[] { "get", "put" })
            {
                var operation = settings.GetProperty(method);
                Assert.True(HasChinese(operation.GetProperty("summary").GetString()), $"{method} 缺少中文说明");
                foreach (var status in method == "get" ? new[] { "200", "401", "403", "503" } : ["200", "400", "401", "403", "409", "503"])
                    Assert.True(operation.GetProperty("responses").TryGetProperty(status, out _), $"{method} 缺少 {status}");
            }
            Assert.True(HasChinese(settings.GetProperty("put").GetProperty("requestBody").GetProperty("description").GetString()));
            var heartbeat = paths.GetProperty("/internal/collector/android-web/heartbeat").GetProperty("post");
            Assert.True(HasChinese(heartbeat.GetProperty("summary").GetString()));
            // The lease heartbeat of a task keeps its own route.
            Assert.True(paths.TryGetProperty("/internal/collector/android-web/tasks/{taskId}/heartbeat", out _));

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var (schema, property) in new[]
            {
                ("CollectorRuntimeSettingsResponse", "heartbeatIntervalSeconds"), ("CollectorRuntimeSettingsResponse", "webProbeIntervalSeconds"),
                ("CollectorRuntimeSettingsResponse", "heartbeatIntervalRange"), ("CollectorRuntimeSettingsResponse", "webProbeIntervalRange"),
                ("CollectorRuntimeSettingsResponse", "updatedAt"), ("CollectorRuntimeSettingsResponse", "updatedBy"),
                ("CollectorRuntimeSettingsResponse", "updatedByName"),
                ("CollectorRuntimeIntervalRange", "min"), ("CollectorRuntimeIntervalRange", "max"), ("CollectorRuntimeIntervalRange", "default"),
                ("CollectorRuntimeSettingsUpdateRequest", "heartbeatIntervalSeconds"), ("CollectorRuntimeSettingsUpdateRequest", "webProbeIntervalSeconds"),
                ("CollectorRuntimeSettingsUpdateRequest", "expectedUpdatedAt"),
                ("CollectorRuntimeIntervals", "heartbeatIntervalSeconds"), ("CollectorRuntimeIntervals", "webProbeIntervalSeconds"),
                ("AppActivationResult", "runtime"), ("AppBindingReportResponse", "runtime"), ("AndroidWebNodeBindingList", "runtime"),
                ("AppTerminalReport", "heartbeatIntervalSeconds"), ("AppTerminalReport", "webProbeIntervalSeconds"),
                ("AndroidWebHeartbeat", "collectorBuildRevision"), ("AndroidWebHeartbeat", "terminal"), ("AndroidWebHeartbeat", "devices"),
                ("AndroidWebHeartbeatDevice", "deviceId"), ("AndroidWebHeartbeatDevice", "online"), ("AndroidWebHeartbeatDevice", "state"),
                ("AndroidWebHeartbeatDevice", "observedAgeSeconds"), ("AndroidWebHeartbeatDevice", "androidVersion"),
                ("AndroidWebHeartbeatResult", "serverTime"), ("AndroidWebHeartbeatResult", "runtime"), ("AndroidWebHeartbeatResult", "ignoredDevices"),
                ("AndroidWebHeartbeat", "webProtocol"), ("AndroidWebHeartbeatDevice", "sites"),
                ("AndroidWebHeartbeatResult", "webProtocol"), ("AndroidWebHeartbeatResult", "ignoredSites"),
                ("AndroidWebSiteDeclaration", "platformCode"), ("AndroidWebSiteDeclaration", "accountLabel"),
                ("AndroidWebSiteDeclaration", "browserPackage"), ("AndroidWebSiteDeclaration", "browserVersion"),
                ("AndroidWebSiteDeclaration", "contractVersion"), ("AndroidWebSiteDeclaration", "contractReviewedAt"),
                ("AndroidWebIgnoredSite", "deviceId"), ("AndroidWebIgnoredSite", "platformCode"), ("AndroidWebIgnoredSite", "reason"),
                ("AppNodeView", "reportedHeartbeatSeconds"), ("AppNodeView", "reportedWebProbeSeconds"),
            })
            {
                Assert.True(schemas.TryGetProperty(schema, out var definition), $"{schema} 缺失");
                Assert.True(definition.GetProperty("properties").TryGetProperty(property, out var description), $"{schema}.{property} 缺失");
                Assert.True(HasChinese(FindDescription(description)), $"{schema}.{property} 缺少中文说明");
            }
            foreach (var schema in new[] { "CollectorRuntimeSettingsResponse", "CollectorRuntimeIntervalRange", "CollectorRuntimeSettingsUpdateRequest",
                "CollectorRuntimeIntervals", "AndroidWebHeartbeat", "AndroidWebHeartbeatDevice", "AndroidWebHeartbeatResult",
                "AndroidWebSiteDeclaration", "AndroidWebIgnoredSite" })
                Assert.True(HasChinese(schemas.GetProperty(schema).GetProperty("description").GetString()), $"{schema} 缺少中文说明");
        }
        finally { await app.StopAsync(); }
    }

    private static string? FindDescription(JsonElement property)
    {
        if (property.TryGetProperty("description", out var description)) return description.GetString();
        if (property.TryGetProperty("allOf", out var allOf))
            foreach (var item in allOf.EnumerateArray())
                if (item.TryGetProperty("description", out var nested)) return nested.GetString();
        return null;
    }

    private static bool HasChinese(string? value) => value?.Any(character => character is >= '一' and <= '鿿') == true;

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal FakeSettings Store { get; } = new();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal CollectorRuntimeSettingsController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
            ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
            Controller = new CollectorRuntimeSettingsController(Store, research) { ControllerContext = new() { HttpContext = context } };
        }
    }

    /// <summary>与真实存储相同的顺序：先校验范围（400），再返回视图。</summary>
    private sealed class FakeSettings : ICollectorRuntimeSettings
    {
        internal List<string> Calls { get; } = [];
        internal Exception? Failure { get; set; }
        internal CollectorRuntimeSettingsView View { get; set; } = new(CollectorRuntimeSettings.Default, At, null, null);
        internal (int Heartbeat, int Probe)? LastAttempt { get; private set; }
        internal (int Heartbeat, int Probe, DateTimeOffset? Expected, Guid Actor)? LastSave { get; private set; }

        public Task<CollectorRuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(GetAsync));
            return Task.FromResult(View.Settings);
        }

        public Task<CollectorRuntimeSettingsView> GetViewAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(GetViewAsync));
            if (Failure is not null) throw Failure;
            return Task.FromResult(View);
        }

        public Task<CollectorRuntimeSettingsView> SaveAsync(int heartbeatIntervalSeconds, int webProbeIntervalSeconds, DateTimeOffset? expectedUpdatedAt,
            Guid actor, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(SaveAsync));
            LastAttempt = (heartbeatIntervalSeconds, webProbeIntervalSeconds);
            if (!CollectorRuntimeSettings.InRange(heartbeatIntervalSeconds, webProbeIntervalSeconds))
                throw new CollectorStoreException(CollectorRuntimeSettings.InvalidCode, "out of range", 400);
            if (Failure is not null) throw Failure;
            LastSave = (heartbeatIntervalSeconds, webProbeIntervalSeconds, expectedUpdatedAt, actor);
            View = new(new(heartbeatIntervalSeconds, webProbeIntervalSeconds), At.AddMinutes(1), actor, "Admin");
            return Task.FromResult(View);
        }
    }

    public class WebStoreProxy : DispatchProxy
    {
        public List<string> Calls { get; } = [];
        public Exception? Failure { get; set; }
        public CollectorRuntimeIntervals Runtime { get; set; } = CollectorRuntimeIntervals.Default;
        public AndroidWebHeartbeatResult? Heartbeat { get; set; }
        public (string Node, AndroidWebHeartbeat Request, string? Ip)? LastHeartbeat { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            if (Failure is not null) throw Failure;
            switch (targetMethod.Name)
            {
                case nameof(IAndroidWebNodeStore.RuntimeAsync):
                    return Task.FromResult(Runtime);
                case nameof(IAndroidWebNodeStore.BindingsAsync):
                    return Task.FromResult<IReadOnlyList<AndroidWebNodeBinding>>([]);
                case nameof(IAndroidWebNodeStore.HeartbeatAsync):
                    LastHeartbeat = ((string)args![0]!, (AndroidWebHeartbeat)args[1]!, (string?)args[2]);
                    return Task.FromResult(Heartbeat!);
                default:
                    throw new InvalidOperationException($"Unexpected web node store call: {targetMethod.Name}");
            }
        }
    }
}
