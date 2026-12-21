using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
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
/// 全平台任务大盘与计划时隙监控（Trellis 12-12-admin-monitoring-overview）不连数据库的接口契约：四个接口的 401 / 403 先于任何存储调用
/// （验收标准第 9 条）、参数原样传到存储（含默认值与多值参数）、存储错误码与状态码原样返回、只读且不豁免冻结、进程内 Swagger 的中文说明。
/// 「全局补采」（12-17-backfill-today-regardless-collector）：401 / 403 / 缺少或长度不符的幂等键 400 都不调用服务，200 原样传入操作人、键与原因，
/// 只有它豁免冻结（系统管理员）。
/// </summary>
public sealed class AdminMonitoringApiTests
{
    private static readonly string[] StoreMethods =
    [
        nameof(IAdminMonitoringStore.GetOverviewAsync), nameof(IAdminMonitoringStore.ListRunsAsync),
        nameof(IAdminMonitoringStore.ListScheduleSlotsAsync), nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync),
    ];

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryActionRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        AssertError((await f.Controller.Overview(null)).Result!, status, code);
        AssertError((await f.Controller.Overview("bogus", true, "nope")).Result!, status, code);
        AssertError((await f.Controller.Runs(null, null, null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.Runs("bogus", ["x"], tenant, site, "nope", 5m, -1, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(-30), true, "???", 0)).Result!, status, code);
        AssertError((await f.Controller.ScheduleSlots(null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.ScheduleSlots("1999-01-01", "bogus", ["x"], new string('x', 65), true, tenant, site, true,
            "???", 0)).Result!, status, code);
        AssertError((await f.Controller.OverdueSchedules(null, null, null)).Result!, status, code);
        AssertError((await f.Controller.OverdueSchedules("bogus", tenant, site, true, "???", 101)).Result!, status, code);
        AssertError((await f.Controller.BackfillToday("global-backfill-0001", null, default)).Result!, status, code);
        AssertError((await f.Controller.BackfillToday(null, new GlobalBackfillTodayRequest("原因"), default)).Result!, status, code);
        Assert.Empty(f.Calls.Calls);
        foreach (var method in StoreMethods) Assert.Equal(0, f.Calls.Count(method));
        Assert.Empty(f.Backfill.Calls);
    }

    [Theory]
    [InlineData(null, "IDEMPOTENCY_KEY_REQUIRED")]
    [InlineData("", "IDEMPOTENCY_KEY_REQUIRED")]
    [InlineData("short", "INVALID_IDEMPOTENCY_KEY")]
    public async Task GlobalBackfillRefusesAMissingOrMalformedKeyWithoutAServiceCall(string? key, string code)
    {
        var f = new Fixture();
        AssertError((await f.Controller.BackfillToday(key, null, default)).Result!, 400, code);
        AssertError((await f.Controller.BackfillToday(new string('k', 192), null, default)).Result!, 400, "INVALID_IDEMPOTENCY_KEY");
        Assert.Empty(f.Backfill.Calls);
    }

    [Fact]
    public async Task GlobalBackfillPassesTheActorKeyAndReasonAndKeepsServiceErrors()
    {
        var f = new Fixture();
        var ok = Assert.IsType<OkObjectResult>((await f.Controller.BackfillToday("global-backfill-0001", new GlobalBackfillTodayRequest(" 采集端异常 "),
            default)).Result);
        var view = Assert.IsType<GlobalBackfillTodayView>(ok.Value);
        Assert.Equal((f.UserId, "global-backfill-0001", " 采集端异常 "), Assert.Single(f.Backfill.Calls));
        // No body: no reason.
        Assert.IsType<OkObjectResult>((await f.Controller.BackfillToday("global-backfill-0002", null, default)).Result);
        Assert.Equal((f.UserId, "global-backfill-0002", (string?)null), f.Backfill.Calls[1]);
        // The JSON contract the admin page reads.
        var json = JsonSerializer.Serialize(view, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
        foreach (var member in new[] { "\"brandCount\":1", "\"apiStarted\":1", "\"appQueued\":0", "\"appRequeued\":2", "\"leased\":1",
                     "\"creditInsufficient\":0", "\"skipped\":0", "\"replayed\":0", "\"requeuedCount\":2", "\"leasedCount\":1",
                     "\"pausedPlatforms\":[\"kimi\"]", "\"status\":\"queued\"", "\"status\":\"started\"", "\"webQueued\":1", "\"webRequeued\":1",
                     "\"web\":{" })
            Assert.Contains(member, json, StringComparison.Ordinal);

        f.Backfill.Failure = new CollectorStoreException("INVALID_REASON", "failure", 400);
        AssertError((await f.Controller.BackfillToday("global-backfill-0003", null, default)).Result!, 400, "INVALID_REASON");
    }

    [Theory]
    [InlineData("INVALID_QUERY", 400)]
    [InlineData("INVALID_LIMIT", 400)]
    [InlineData("INVALID_CURSOR", 400)]
    [InlineData("SOMETHING_UNAVAILABLE", 503)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        foreach (var method in StoreMethods)
            f.Calls.Handlers[method] = _ => throw new CollectorStoreException(code, "failure", status);

        AssertError((await f.Controller.Overview(null)).Result!, status, code);
        AssertError((await f.Controller.Runs(null, null, null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.ScheduleSlots(null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.OverdueSchedules(null, null, null)).Result!, status, code);
        foreach (var method in StoreMethods) Assert.Equal(1, f.Calls.Count(method));
    }

    [Fact]
    public async Task AdministratorCallsPassTheQueryToTheStoreUnchanged()
    {
        var f = new Fixture();
        Answer(f.Calls);
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var from = new DateTimeOffset(2026, 12, 11, 1, 2, 3, TimeSpan.Zero);
        var to = from.AddHours(5);

        // Defaults: nothing given, the system tenant switch is off.
        Assert.IsType<OkObjectResult>((await f.Controller.Overview(null)).Result);
        Assert.Equal(new AdminMonitoringOverviewQuery(), Args(f.Calls, nameof(IAdminMonitoringStore.GetOverviewAsync)));
        Assert.False(Args<AdminMonitoringOverviewQuery>(f.Calls, nameof(IAdminMonitoringStore.GetOverviewAsync)).IncludeSystemTenants);
        Assert.IsType<OkObjectResult>((await f.Controller.Runs(null, null, null, null, null, null, null, null, null)).Result);
        Assert.Equal(new AdminMonitoringRunsQuery(), Args(f.Calls, nameof(IAdminMonitoringStore.ListRunsAsync)));
        Assert.IsType<OkObjectResult>((await f.Controller.ScheduleSlots(null, null, null, null)).Result);
        Assert.Equal(new AdminMonitoringSlotsQuery(), Args(f.Calls, nameof(IAdminMonitoringStore.ListScheduleSlotsAsync)));
        Assert.IsType<OkObjectResult>((await f.Controller.OverdueSchedules(null, null, null)).Result);
        Assert.Equal(new AdminMonitoringOverdueQuery(), Args(f.Calls, nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync)));

        // Every value reaches the store as given: no trimming, no case folding, no validation in the controller.
        Assert.IsType<OkObjectResult>((await f.Controller.Overview(" 7D ", true, "Live")).Result);
        Assert.Equal(new AdminMonitoringOverviewQuery(" 7D ", true, "Live"), Args(f.Calls, nameof(IAdminMonitoringStore.GetOverviewAsync)));

        string[] statuses = ["failed", "Partial_Failed", "bogus"];
        Assert.IsType<OkObjectResult>((await f.Controller.Runs("finished", statuses, tenant, site, " Doubao_API ", 0.3m, null, from, to,
            true, "cursor", 20)).Result);
        var runs = Args<AdminMonitoringRunsQuery>(f.Calls, nameof(IAdminMonitoringStore.ListRunsAsync));
        Assert.Same(statuses, runs.Status);
        Assert.Equal(new AdminMonitoringRunsQuery("finished", statuses, tenant, site, " Doubao_API ", 0.3m, null, from, to, true, "cursor", 20), runs);
        Assert.IsType<OkObjectResult>((await f.Controller.Runs("all", null, null, null, null, null, 30, null, null)).Result);
        Assert.Equal(new AdminMonitoringRunsQuery("all", StuckMinutes: 30), Args(f.Calls, nameof(IAdminMonitoringStore.ListRunsAsync)));

        string[] outcomes = ["overdue", "failed"];
        Assert.IsType<OkObjectResult>((await f.Controller.ScheduleSlots("2026-12-01", "app", outcomes, "CREDIT_INSUFFICIENT", true, tenant,
            site, true, "cursor", 7)).Result);
        var slots = Args<AdminMonitoringSlotsQuery>(f.Calls, nameof(IAdminMonitoringStore.ListScheduleSlotsAsync));
        Assert.Same(outcomes, slots.Outcome);
        Assert.Equal(new AdminMonitoringSlotsQuery("2026-12-01", "app", outcomes, "CREDIT_INSUFFICIENT", true, tenant, site, true, "cursor", 7),
            slots);

        Assert.IsType<OkObjectResult>((await f.Controller.OverdueSchedules("custom", tenant, site, true, "cursor", 100)).Result);
        Assert.Equal(new AdminMonitoringOverdueQuery("custom", tenant, site, true, "cursor", 100),
            Args(f.Calls, nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync)));
    }

    [Fact]
    public void TheQueriesAreReadOnlyAndOnlyTheGlobalBackfillIsExemptFromTheFreezeGate()
    {
        var actions = typeof(AdminMonitoringController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(5, actions.Length);
        var queries = actions.Where(action => action.Name != nameof(AdminMonitoringController.BackfillToday)).ToArray();
        Assert.Equal(4, queries.Length);
        Assert.All(queries, action => Assert.NotNull(action.GetCustomAttribute<HttpGetAttribute>()));
        Assert.Null(typeof(AdminMonitoringController).GetCustomAttribute<TenantFreezeExemptAttribute>());
        Assert.All(queries, action => Assert.Null(action.GetCustomAttribute<TenantFreezeExemptAttribute>()));
        var backfill = typeof(AdminMonitoringController).GetMethod(nameof(AdminMonitoringController.BackfillToday))!;
        Assert.Equal("backfill-today", backfill.GetCustomAttribute<HttpPostAttribute>()?.Template);
        Assert.Equal(TenantFreezeExemption.SystemAdministrator, backfill.GetCustomAttribute<TenantFreezeExemptAttribute>()?.Reason);
    }

    [Fact]
    public async Task SwaggerDocumentsTheContractInChineseAndTheQueryStringReachesTheStore()
    {
        var (store, calls) = McpStoreProxy.Create<IAdminMonitoringStore>();
        Answer(calls);
        var admin = Guid.NewGuid();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminMonitoringController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminMonitoringController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IGlobalBackfillTodayService>(new FakeGlobalBackfill());
        builder.Services.AddSingleton(AdminResearch(admin: true));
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
        app.Use(async (context, next) =>
        {
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(admin, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            await next();
        });
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var tenant = Guid.NewGuid();
            var site = Guid.NewGuid();
            const string prefix = "/api/v1/admin/monitoring";

            // Omitted values: includeSystemTenants defaults to false; omitted multi-value parameters bind to an empty list.
            foreach (var path in new[] { "overview", "runs", "schedule-slots", "overdue-schedules" })
                using (var response = await client.GetAsync($"{prefix}/{path}"))
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new AdminMonitoringOverviewQuery(), Args(calls, nameof(IAdminMonitoringStore.GetOverviewAsync)));
            var defaultRuns = Args<AdminMonitoringRunsQuery>(calls, nameof(IAdminMonitoringStore.ListRunsAsync));
            Assert.Empty(defaultRuns.Status ?? []);
            Assert.Equal(new AdminMonitoringRunsQuery(Status: defaultRuns.Status), defaultRuns);
            var defaultSlots = Args<AdminMonitoringSlotsQuery>(calls, nameof(IAdminMonitoringStore.ListScheduleSlotsAsync));
            Assert.Empty(defaultSlots.Outcome ?? []);
            Assert.Equal(new AdminMonitoringSlotsQuery(Outcome: defaultSlots.Outcome), defaultSlots);
            Assert.Equal(new AdminMonitoringOverdueQuery(), Args(calls, nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync)));

            // Given values, including repeated parameters, reach the store in order.
            using (var response = await client.GetAsync($"{prefix}/overview?window=24h&includeSystemTenants=true&part=live"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new AdminMonitoringOverviewQuery("24h", true, "live"), Args(calls, nameof(IAdminMonitoringStore.GetOverviewAsync)));

            using (var response = await client.GetAsync($"{prefix}/runs?state=all&status=failed&status=partial_failed&tenantId={tenant}" +
                       $"&siteId={site}&provider=cloro&minFailureRate=0.25&from=2026-12-10T00:00:00Z&to=2026-12-11T00:00:00Z" +
                       "&includeSystemTenants=true&cursor=abc&limit=10"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var runs = Args<AdminMonitoringRunsQuery>(calls, nameof(IAdminMonitoringStore.ListRunsAsync));
            Assert.Equal(new[] { "failed", "partial_failed" }, runs.Status!.ToArray());
            Assert.Equal(new AdminMonitoringRunsQuery("all", runs.Status, tenant, site, "cloro", 0.25m, null,
                new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero), true,
                "abc", 10), runs);
            using (var response = await client.GetAsync($"{prefix}/runs?stuckMinutes=45"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(45, Args<AdminMonitoringRunsQuery>(calls, nameof(IAdminMonitoringStore.ListRunsAsync)).StuckMinutes);

            using (var response = await client.GetAsync($"{prefix}/schedule-slots?date=2026-12-01&kind=daily&outcome=overdue&outcome=skipped" +
                       $"&skipCode=CREDIT_INSUFFICIENT&problemOnly=true&tenantId={tenant}&siteId={site}&includeSystemTenants=true&cursor=abc&limit=5"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var slots = Args<AdminMonitoringSlotsQuery>(calls, nameof(IAdminMonitoringStore.ListScheduleSlotsAsync));
            Assert.Equal(new[] { "overdue", "skipped" }, slots.Outcome!.ToArray());
            Assert.Equal(new AdminMonitoringSlotsQuery("2026-12-01", "daily", slots.Outcome, "CREDIT_INSUFFICIENT", true, tenant, site, true,
                "abc", 5), slots);

            using (var response = await client.GetAsync($"{prefix}/overdue-schedules?kind=app&tenantId={tenant}&siteId={site}" +
                       "&includeSystemTenants=true&cursor=abc&limit=3"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new AdminMonitoringOverdueQuery("app", tenant, site, true, "abc", 3),
                Args(calls, nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync)));

            // Malformed values are rejected by binding with the framework's 400, before any store call.
            var callsBefore = calls.Calls.Count;
            foreach (var path in new[]
                     {
                         "overview?includeSystemTenants=maybe", "runs?tenantId=not-a-guid", "runs?siteId=not-a-guid",
                         "runs?minFailureRate=high", "runs?stuckMinutes=ten", "runs?from=yesterday", "runs?limit=ten",
                         "schedule-slots?problemOnly=2", "schedule-slots?tenantId=not-a-guid", "schedule-slots?limit=ten",
                         "overdue-schedules?siteId=not-a-guid", "overdue-schedules?includeSystemTenants=yes",
                     })
                using (var response = await client.GetAsync($"{prefix}/{path}"))
                    Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{path} 应返回 400，实际 {(int)response.StatusCode}");
            Assert.Equal(callsBefore, calls.Calls.Count);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var operations = new (string Path, string[] Parameters)[]
            {
                ($"{prefix}/overview", ["window", "includeSystemTenants", "part"]),
                ($"{prefix}/runs", ["state", "status", "tenantId", "siteId", "provider", "minFailureRate", "stuckMinutes", "from", "to",
                    "includeSystemTenants", "cursor", "limit"]),
                ($"{prefix}/schedule-slots", ["date", "kind", "outcome", "skipCode", "problemOnly", "tenantId", "siteId",
                    "includeSystemTenants", "cursor", "limit"]),
                ($"{prefix}/overdue-schedules", ["kind", "tenantId", "siteId", "includeSystemTenants", "cursor", "limit"]),
            };
            // The global backfill: POST only, the Idempotency-Key header and an optional body, documented in Chinese.
            var post = paths.GetProperty($"{prefix}/backfill-today");
            Assert.Equal(new[] { "post" }, post.EnumerateObject().Select(p => p.Name).ToArray());
            var backfillOperation = post.GetProperty("post");
            Assert.True(AdminUsersApiTests.HasChinese(backfillOperation.GetProperty("summary").GetString()), "backfill-today 缺少中文摘要");
            var header = Assert.Single(backfillOperation.GetProperty("parameters").EnumerateArray());
            Assert.Equal(("Idempotency-Key", "header"), (header.GetProperty("name").GetString(), header.GetProperty("in").GetString()));
            Assert.True(AdminUsersApiTests.HasChinese(header.GetProperty("description").GetString()));
            Assert.True(backfillOperation.TryGetProperty("requestBody", out _));
            Assert.Equal(new[] { 200, 400, 401, 403 },
                backfillOperation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).Order().ToArray());

            foreach (var (path, parameters) in operations)
            {
                Assert.True(paths.TryGetProperty(path, out var item), $"Swagger 缺少 {path}");
                Assert.Equal(new[] { "get" }, item.EnumerateObject().Select(p => p.Name).ToArray());
                var operation = item.GetProperty("get");
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), $"{path} 缺少中文摘要");
                var documentedParameters = operation.GetProperty("parameters").EnumerateArray().ToArray();
                Assert.Equal(parameters.Order(), documentedParameters.Select(p => p.GetProperty("name").GetString()!).Order());
                foreach (var parameter in documentedParameters)
                {
                    Assert.Equal("query", parameter.GetProperty("in").GetString());
                    Assert.True(AdminUsersApiTests.HasChinese(parameter.GetProperty("description").GetString()),
                        $"{path} 参数 {parameter.GetProperty("name").GetString()} 缺少中文说明");
                }
                var documented = operation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).Order().ToArray();
                Assert.Equal(new[] { 200, 400, 401, 403 }, documented);
                Assert.False(operation.TryGetProperty("requestBody", out _), $"{path} 不应有请求体");
            }
            // Repeated parameters are documented as arrays.
            foreach (var (path, name) in new[] { ($"{prefix}/runs", "status"), ($"{prefix}/schedule-slots", "outcome") })
            {
                var parameter = paths.GetProperty(path).GetProperty("get").GetProperty("parameters").EnumerateArray()
                    .Single(p => p.GetProperty("name").GetString() == name);
                Assert.Equal("array", parameter.GetProperty("schema").GetProperty("type").GetString());
            }

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            var dtos = new[]
            {
                nameof(AdminMonitoringOverview), nameof(AdminMonitoringLive), nameof(AdminMonitoringLiveGroup),
                nameof(AdminMonitoringWindowSummary), nameof(AdminMonitoringWindowGroup), nameof(AdminMonitoringFailureReason),
                nameof(AdminMonitoringRunPage), nameof(AdminMonitoringRunItem), nameof(AdminMonitoringRunChecks),
                nameof(AdminMonitoringTenantRef), nameof(AdminMonitoringSiteRef), nameof(AdminMonitoringSlotPage),
                nameof(AdminMonitoringSlotSummary), nameof(AdminMonitoringSlotKindSummary), nameof(AdminMonitoringSlotOutcomeCounts),
                nameof(AdminMonitoringSkipReason), nameof(AdminMonitoringProblemTenant), nameof(AdminMonitoringSlotItem),
                nameof(AdminMonitoringScheduleRef), nameof(AdminMonitoringSlotRun), nameof(AdminMonitoringSlotRunChecks),
                nameof(AdminMonitoringOverduePage), nameof(AdminMonitoringOverdueSchedule),
                nameof(GlobalBackfillTodayView), nameof(GlobalBackfillTodayRequest), nameof(ModelBackfillTodayItem), nameof(ModelBackfillChannelResult),
            };
            foreach (var dto in dtos)
            {
                Assert.True(schemas.TryGetProperty(dto, out var schema), $"Swagger 缺少 {dto}");
                Assert.True(AdminUsersApiTests.HasChinese(schema.GetProperty("description").GetString()), $"{dto} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                // Every positional member of the record is in the schema, and each one is described in Chinese.
                var expected = typeof(AdminMonitoringOverview).Assembly.GetType($"Jogeoai.Domain.{dto}")!.GetProperties()
                    .Where(p => p.Name != "EqualityContract").Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
                Assert.Equal(expected, properties.Select(p => p.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(AdminUsersApiTests.HasChinese(AdminUsersApiTests.FindDescription(property.Value)), $"{dto}.{property.Name} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    // Store 只在 API 进程注册（Worker 不使用）；Program.cs 是顶层语句，按源码断言注册语句在 builder.Build() 之前且只有一处。
    [Fact]
    public void TheStoreIsRegisteredInTheApiProcessOnly()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var api = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Api", "Program.cs"));
        var worker = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Worker", "Program.cs"));
        var build = api.IndexOf("var app = builder.Build();", StringComparison.Ordinal);
        Assert.True(build > 0, "Program.cs 里找不到 builder.Build()");
        const string registration = "builder.Services.AddSingleton<IAdminMonitoringStore, AdminMonitoringStore>();";
        var at = api.IndexOf(registration, StringComparison.Ordinal);
        Assert.True(at > 0 && at < build, $"{registration} 必须在 builder.Build() 之前");
        Assert.Equal(at, api.LastIndexOf(registration, StringComparison.Ordinal));
        Assert.DoesNotContain("AdminMonitoringStore", worker, StringComparison.Ordinal);
    }

    private static void Answer(McpStoreProxy calls)
    {
        var now = DateTimeOffset.UtcNow;
        calls.Handlers[nameof(IAdminMonitoringStore.GetOverviewAsync)] = _ => Task.FromResult(
            new AdminMonitoringOverview(now, false, new AdminMonitoringLive(now, 0, 0, 0, 0, 0, 0, null, []), null));
        calls.Handlers[nameof(IAdminMonitoringStore.ListRunsAsync)] = _ => Task.FromResult(new AdminMonitoringRunPage([], null));
        calls.Handlers[nameof(IAdminMonitoringStore.ListScheduleSlotsAsync)] = _ => Task.FromResult(
            new AdminMonitoringSlotPage("2026-12-12", new AdminMonitoringSlotSummary([], [], [], 0, 0), [], null));
        calls.Handlers[nameof(IAdminMonitoringStore.ListOverdueSchedulesAsync)] = _ => Task.FromResult(new AdminMonitoringOverduePage([], null));
    }

    private static object? Args(McpStoreProxy proxy, string method) => proxy.Calls.Last(call => call.Method == method).Args[0];

    private static T Args<T>(McpStoreProxy proxy, string method) => Assert.IsType<T>(Args(proxy, method));

    private static IResearchStore AdminResearch(bool admin)
    {
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return research;
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var (store, proxy) = McpStoreProxy.Create<IAdminMonitoringStore>();
            Calls = proxy;
            Controller = new AdminMonitoringController(store, AdminResearch(admin), Backfill) { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid UserId { get; } = Guid.NewGuid();
        internal McpStoreProxy Calls { get; }
        internal FakeGlobalBackfill Backfill { get; } = new();
        internal AdminMonitoringController Controller { get; }
    }

    private sealed class FakeGlobalBackfill : IGlobalBackfillTodayService
    {
        internal List<(Guid Actor, string? Key, string? Reason)> Calls { get; } = [];
        internal Exception? Failure { get; set; }

        public Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((actor.UserId, idempotencyKey, reason));
            if (Failure is not null) throw Failure;
            var api = new ModelBackfillChannelResult(ModelBackfillChannelStatus.Started, null, "已提交补采", 2, 20m, false);
            var app = new ModelBackfillChannelResult(ModelBackfillChannelStatus.Queued, null, "已重新下发", 0, 0m, false)
            {
                RequeuedCount = 2, LeasedCount = 1, PausedPlatforms = ["kimi"],
            };
            var web = new ModelBackfillChannelResult(ModelBackfillChannelStatus.Queued, null, "已排入网页端补采", 1, 10m, false) { RequeuedCount = 1 };
            return Task.FromResult(new GlobalBackfillTodayView(1, 1, 0, 2, 1, 0, 0, 0,
                [new ModelBackfillTodayItem(Guid.NewGuid(), "团队", Guid.NewGuid(), "品牌", api, app, web)]) { WebQueued = 1, WebRequeued = 1 });
        }
    }
}
