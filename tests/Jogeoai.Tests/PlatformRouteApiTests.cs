using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 后台主备设置接口（/api/v1/admin/platform-routes，12-23-domestic-channel-unify-api design §9.5 / §10）不连数据库的部分：未登录 401、非系统管理员 403
/// 先于任何读写；参数原样交给 Store；响应的字段、枚举与前端契约一致（design §14.4）；Swagger 的中文说明。
/// </summary>
public sealed class PlatformRouteApiTests
{
    private const string Prefix = "/api/v1/admin/platform-routes";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryRouteRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        var c = f.Controller;
        IActionResult[] results =
        [
            (await c.List(default)).Result!, (await c.Update("doubao", null!, default)).Result!, (await c.UpdateSettings(null!, default)).Result!,
            (await c.Metrics(default)).Result!, (await c.CitationChecks(null, "bad", null, null, null, null, 0, default)).Result!,
        ];
        Assert.All(results, result => AssertError(result, status, code));
        Assert.Empty(f.Calls());
        Assert.Null(typeof(PlatformRoutesController).GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>());
    }

    [Fact]
    public async Task RequestsReachTheStoresWithTheAdministratorAndErrorsKeepTheirShape()
    {
        var f = new Fixture();
        var update = new PlatformRouteUpdateRequest(3, PlatformRouteChannel.Web, null, false);
        await f.Controller.Update("doubao", update, default);
        var call = Assert.Single(f.Routes.Calls);
        Assert.Equal(("doubao", update, f.UserId), ((string)call.Args[0]!, (PlatformRouteUpdateRequest)call.Args[1]!, ((AdminActor)call.Args[2]!).UserId));
        await f.Controller.UpdateSettings(new(1, 4), default);
        Assert.Equal(f.UserId, ((AdminActor)f.Routes.Calls.Last().Args[1]!).UserId);
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        await f.Controller.CitationChecks("qwen", "web", "none", from, null, "abc", 20, default);
        Assert.Equal(new CitationCheckQueryOptions("qwen", "web", "none", from, null, "abc", 20), f.Citations.Calls.Single().Args[0]);
        foreach (var (code, status) in new[] { ("PLATFORM_ROUTE_CONFLICT", 409), ("ROUTE_CHANNEL_SWITCH_OFF", 400), ("PLATFORM_NOT_FOUND", 404), ("PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED", 503) })
        {
            f.Routes.Handlers[nameof(IPlatformRouteStore.UpdateAsync)] = _ => throw new CollectorStoreException(code, "x", status);
            AssertError((await f.Controller.Update("doubao", update, default)).Result!, status, code);
        }
    }

    // The members and values the administrators' page reads (src/api/platformRoutes.ts), as they are on the wire.
    [Fact]
    public void ResponsesHaveTheAgreedMembersAndValues()
    {
        var at = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        var editor = new PlatformRouteEditor(Guid.NewGuid(), "管理员");
        Members(new PlatformRouteListView(new(1, 6, at, null), [new("ernie", "文心一言", 1, false, PlatformRouteChannel.Web, null, at, editor,
            [new(PlatformRouteChannel.App, false, PlatformChannelUnavailableReason.EntryDisabled, "APP_CONTENT_UNREADABLE", 0)])]),
            """
            {"settings":["version","switchAfterHours","changedAt","changedBy"],
             "platforms":["platformKey","displayName","version","trial","primaryChannel","backupChannel","changedAt","changedBy","channels"],
             "platforms.changedBy":["userId","name"],"platforms.channels":["channel","available","unavailableReason","unavailableDetail","accounts"]}
            """);
        Members(new PlatformRouteMetricsView(7, [new("doubao", 1, 2, new(1, 2, 0.5, [new("switch_due", 1)]), [new(PlatformRouteChannel.App, 1, 1, 1, 1, 1, 0, 0, 0, false, 0)])]),
            """
            {"platforms":["platformKey","capacityBeforeSwitch","maxRoundTasks","backup","channels"],"platforms.backup":["tasks","total","share","reasons"],
             "platforms.backup.reasons":["reason","count"],
             "platforms.channels":["channel","attempts","succeeded","successRate","citationJudged","citationRate","noCitations","belowMinimum","totalsNotReported","lowCitationAlert","duplicateSends"]}
            """);
        Members(new CitationCheckPage([new(Guid.NewGuid(), Guid.NewGuid(), new(Guid.NewGuid(), "t"), new(Guid.NewGuid(), "s"), Guid.NewGuid(), "q", "doubao", PlatformRouteChannel.App, at, 10, 7,
            CitationVerdict.BelowMinimum, CitationBasis.SubmittedPartial, true, "succeeded")], null),
            """
            {"items":["taskId","checkId","tenant","site","promptId","promptText","platformKey","channel","leasedAt","citationsDisplayed","citationsUsable","verdict","basis","transferredToBackup","checkStatus"],
             "items.tenant":["id","name"],"items.site":["id","name"]}
            """);
        // The monitoring overview (src/api/adminMonitoring.types.ts): platform first, one row per channel below it.
        Members(new AdminMonitoringLive(at, 1, 0, 0, 0, 1, 1, at, [new("doubao", [new(AdminMonitoringChannel.App, 1, 0, at)])]),
            """{"platforms":["platformKey","channels"],"platforms.channels":["channel","queued","running","oldestQueuedAt"]}""");
        Members(new AdminMonitoringWindowSummary("today", at, at, at, 1, 0, 0, 1, 0, [new("doubao", [new(AdminMonitoringChannel.Web, 1, 0, 0, 1, 0, 1)])], []),
            """{"platforms":["platformKey","channels"],"platforms.channels":["channel","completed","failed","notCollected","successRate","collectorFailedTasks","backupTasks"]}""");
        Assert.Equal(["app", "web"], Enum.GetValues<PlatformRouteChannel>().Select(Wire));
        Assert.Equal(["entry_disabled", "switch_off", "paused", "no_account"], Enum.GetValues<PlatformChannelUnavailableReason>().Select(Wire));
        Assert.Equal(["qualified", "none", "below_minimum"], Enum.GetValues<CitationVerdict>().Select(Wire));
        Assert.Equal(["reported", "submitted", "submitted_partial", "collector"], Enum.GetValues<CitationBasis>().Select(Wire));

        static string Wire<T>(T value) => JsonSerializer.SerializeToElement(value, Json).GetString()!;

        static void Members(object value, string expected)
        {
            var root = JsonSerializer.SerializeToElement(value, Json);
            foreach (var part in JsonDocument.Parse(expected).RootElement.EnumerateObject())
            {
                var element = root;
                foreach (var name in part.Name.Split('.')) element = element.GetProperty(name) is { ValueKind: JsonValueKind.Array } array ? array[0] : element.GetProperty(name);
                Assert.Equal(part.Value.EnumerateArray().Select(item => item.GetString()), element.EnumerateObject().Select(member => member.Name));
            }
        }
    }

    [Theory]
    [InlineData(9, 0, false)]
    [InlineData(10, 4, true)]
    [InlineData(10, 5, false)]
    [InlineData(100, 49, true)]
    [InlineData(0, 0, false)]
    public void ALowCitationRateNeedsTenJudgedAnswersAndLessThanHalf(long judged, long qualified, bool alert)
        => Assert.Equal(alert, PlatformRouteRules.IsLowCitationRate(qualified, judged));

    [Theory]
    [InlineData(6048, 6, 216)]
    [InlineData(6048, 12, 432)]
    [InlineData(27, 6, 0)]
    [InlineData(28, 6, 1)]
    public void TheCapacityBeforeTheSwitchIsTheWeeklyCapacityScaledToItsHours(long weekly, int hours, long expected)
        => Assert.Equal(expected, PlatformRouteRules.CapacityBeforeSwitch(weekly, hours));

    // Binding over HTTP ("settings" is not a platform, an unknown channel is a 400) and the document, with every description in Chinese.
    [Fact]
    public async Task RoutesBindOverHttpAndAreDocumentedInChinese()
    {
        var f = new Fixture();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(PlatformRoutesController).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(PlatformRoutesController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(f.RouteStore).AddSingleton(f.MetricsQuery).AddSingleton(f.CitationQuery).AddSingleton(f.Research);
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.OperationFilter<AnalyticsOpenApiOperationFilter>();
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application", "Jogeoai.Providers.Abstractions" })
                options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"), includeControllerXmlComments: assembly == "Jogeoai.Api");
        });
        await using var app = builder.Build();
        app.Use((context, next) => { context.Items[SessionAuthenticationMiddleware.ContextItemKey] = f.Session; return next(); });
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using (var response = await client.PutAsJsonAsync($"{Prefix}/settings", new { expectedVersion = 1, switchAfterHours = 4 })) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new PlatformRouteSettingsUpdateRequest(1, 4), f.Routes.Calls.Last().Args[0]);
            using (var response = await client.PutAsJsonAsync($"{Prefix}/kimi", new { expectedVersion = 2, primaryChannel = "app", backupChannel = "web", trial = true })) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new PlatformRouteUpdateRequest(2, PlatformRouteChannel.App, PlatformRouteChannel.Web, true), f.Routes.Calls.Last().Args[1]);
            var calls = f.Routes.Calls.Count;
            // An unknown channel, and any field that is missing or null: refused before the store. Only backupChannel may be null, and it has to be said.
            foreach (var body in new[]
                     {
                         """{"expectedVersion":2,"primaryChannel":"api","backupChannel":null,"trial":true}""", """{"primaryChannel":"app","backupChannel":null,"trial":true}""",
                         """{"expectedVersion":2,"primaryChannel":null,"backupChannel":null,"trial":true}""", """{"expectedVersion":2,"primaryChannel":"app","trial":true}""",
                         """{"expectedVersion":2,"primaryChannel":"app","backupChannel":null,"trial":null}""",
                     })
                using (var response = await client.PutAsync($"{Prefix}/kimi", new StringContent(body, System.Text.Encoding.UTF8, "application/json")))
                    Assert.Equal((body, HttpStatusCode.BadRequest), (body, response.StatusCode));
            foreach (var body in new[] { """{"switchAfterHours":4}""", """{"expectedVersion":1,"switchAfterHours":null}""", """{"expectedVersion":1,"switchAfterHours":4.5}""" })
                using (var response = await client.PutAsync($"{Prefix}/settings", new StringContent(body, System.Text.Encoding.UTF8, "application/json")))
                    Assert.Equal((body, HttpStatusCode.BadRequest), (body, response.StatusCode));
            Assert.Equal(calls, f.Routes.Calls.Count);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            foreach (var (path, method, statuses) in new (string, string, int[])[]
                     {
                         ("", "get", [200, 401, 403, 503]), ("/{platformKey}", "put", [200, 400, 401, 403, 404, 409, 503]), ("/settings", "put", [200, 400, 401, 403, 409, 503]),
                         ("/metrics", "get", [200, 401, 403, 503]), ("/citation-checks", "get", [200, 400, 401, 403, 404, 503]),
                     })
            {
                var operation = paths.GetProperty(Prefix + path).GetProperty(method);
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), path);
                if (operation.TryGetProperty("parameters", out var parameters))
                    Assert.All(parameters.EnumerateArray(), parameter => Assert.True(AdminUsersApiTests.HasChinese(parameter.GetProperty("description").GetString()), $"{path} {parameter.GetProperty("name")}"));
                Assert.Equal(statuses, operation.GetProperty("responses").EnumerateObject().Select(item => int.Parse(item.Name)).Order());
            }
            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var type in new[]
                     {
                         typeof(PlatformRouteListView), typeof(PlatformRouteView), typeof(PlatformRouteChannelView), typeof(PlatformRouteEditor), typeof(PlatformRouteSettingsView), typeof(PlatformRouteUpdateRequest),
                         typeof(PlatformRouteSettingsUpdateRequest), typeof(PlatformRouteMetricsView), typeof(PlatformRoutePlatformMetrics), typeof(PlatformBackupMetrics), typeof(PlatformBackupReason),
                         typeof(PlatformRouteChannelMetrics), typeof(CitationCheckPage), typeof(CitationCheckItem), typeof(CitationCheckOwner),
                     })
                foreach (var member in schemas.GetProperty(type.Name).GetProperty("properties").EnumerateObject())
                    Assert.True(member.Value.TryGetProperty("description", out var text) && AdminUsersApiTests.HasChinese(text.GetString()), $"{type.Name}.{member.Name}");
        }
        finally { await app.StopAsync(); }
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var response = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(response.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal McpStoreProxy Routes { get; }
        internal McpStoreProxy Metrics { get; }
        internal McpStoreProxy Citations { get; }
        internal IPlatformRouteStore RouteStore { get; }
        internal IPlatformRouteMetricsQuery MetricsQuery { get; }
        internal ICitationCheckQuery CitationQuery { get; }
        internal IResearchStore Research { get; } = DispatchProxy.Create<IResearchStore, CloroKeysApiTests.ResearchProxy>();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal AuthenticatedRequestContext Session => new(new(UserId, "ops@example.test", "Ops", "active", []), Guid.NewGuid(), "session");
        internal PlatformRoutesController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            ((CloroKeysApiTests.ResearchProxy)(object)Research).Admin = admin;
            (RouteStore, Routes) = McpStoreProxy.Create<IPlatformRouteStore>();
            (MetricsQuery, Metrics) = McpStoreProxy.Create<IPlatformRouteMetricsQuery>();
            (CitationQuery, Citations) = McpStoreProxy.Create<ICitationCheckQuery>();
            var at = DateTimeOffset.UnixEpoch;
            Routes.Handlers[nameof(IPlatformRouteStore.UpdateAsync)] = _ => Task.FromResult(new PlatformRouteView("doubao", "豆包", 4, false, PlatformRouteChannel.Web, null, at, null, []));
            Routes.Handlers[nameof(IPlatformRouteStore.UpdateSettingsAsync)] = _ => Task.FromResult(new PlatformRouteSettingsView(2, 4, at, null));
            Citations.Handlers[nameof(ICitationCheckQuery.ListAsync)] = _ => Task.FromResult(new CitationCheckPage([], null));
            var context = new DefaultHttpContext();
            if (authenticated) context.Items[SessionAuthenticationMiddleware.ContextItemKey] = Session;
            Controller = new(RouteStore, MetricsQuery, CitationQuery, Research) { ControllerContext = new() { HttpContext = context } };
        }

        internal IEnumerable<string> Calls() => new[] { Routes, Metrics, Citations }.SelectMany(proxy => proxy.Calls.Select(call => call.Method));
    }
}
