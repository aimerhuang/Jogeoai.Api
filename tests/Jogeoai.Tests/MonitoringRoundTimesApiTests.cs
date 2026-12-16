using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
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
/// 监控轮次时刻（迁移 087）的接口层，不连接数据库：后台接口的系统管理员校验先于任何存储调用、响应形状、格式与规则的 400、
/// 存储错误码（409 / 503）原样返回；租户只读接口只返回每日监控时刻（12-16-monitoring-three-rounds 起每天一轮）；Swagger 中文说明。
/// </summary>
public sealed class MonitoringRoundTimesApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-16T01:02:03.456789Z", CultureInfo.InvariantCulture);
    private static readonly MonitoringRoundTimes Changed = new(new TimeOnly(10, 30));

    private static MonitoringRoundTimesUpdateRequest Body(string json) => JsonSerializer.Deserialize<MonitoringRoundTimesUpdateRequest>(json, Json)!;

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task BothAdminEndpointsRequireASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.Get(default)).Result!, status, code);
        AssertError((await f.Controller.Update(new("10:30"), default)).Result!, status, code);
        // An invalid or missing body does not change the answer: the caller is checked first.
        AssertError((await f.Controller.Update(new("x"), default)).Result!, status, code);
        AssertError((await f.Controller.Update(null, default)).Result!, status, code);
        Assert.Empty(f.Store.Calls);
    }

    [Fact]
    public async Task AdministratorReadsTheTimeWithItsDefaultAndSavesAsThemselves()
    {
        var f = new Fixture();
        var modifier = Guid.NewGuid();
        f.Store.View = new(Changed, At, modifier, "运维");
        var read = Assert.IsType<OkObjectResult>((await f.Controller.Get(default)).Result);
        var json = JsonSerializer.SerializeToNode(Assert.IsType<MonitoringRoundTimesSettingsResponse>(read.Value), Json)!.AsObject();
        // One time only: no night / App evening time and no constraints object any more.
        Assert.Equal(["mainLocalTime", "updatedAt", "updatedBy", "updatedByName", "defaults"], json.Select(member => member.Key));
        Assert.Equal("10:30", (string)json["mainLocalTime"]!);
        Assert.Equal("""{"mainLocalTime":"12:01"}""", json["defaults"]!.ToJsonString());
        Assert.Equal((At, modifier, "运维"), (json["updatedAt"]!.GetValue<DateTimeOffset>(), json["updatedBy"]!.GetValue<Guid>(), (string)json["updatedByName"]!));

        var saved = Assert.IsType<OkObjectResult>((await f.Controller.Update(Body(
            """{"mainLocalTime":"11:00","expectedUpdatedAt":"2026-12-16T01:02:03.456789Z","reason":"错峰"}"""),
            default)).Result);
        Assert.Equal((new MonitoringRoundTimes(new TimeOnly(11, 0)), At, f.UserId, "错峰"), f.Store.LastSave);
        var body = JsonSerializer.SerializeToNode(Assert.IsType<MonitoringRoundTimesSaveResponse>(saved.Value), Json)!.AsObject();
        Assert.Equal(["settings", "alignedPlanCount", "adjustedTaskCount"], body.Select(member => member.Key));
        Assert.Equal((7, 3), ((int)body["alignedPlanCount"]!, (int)body["adjustedTaskCount"]!));
        Assert.Equal("11:00", (string)body["settings"]!["mainLocalTime"]!);
        // expectedUpdatedAt and reason are optional; the retired fields an old page may still send are ignored.
        Assert.IsType<OkObjectResult>((await f.Controller.Update(Body("""{"mainLocalTime":"12:01","nightLocalTime":"00:05","appEveningLocalTime":"21:11"}"""),
            default)).Result);
        Assert.Equal((MonitoringRoundTimes.Default, (DateTimeOffset?)null, f.UserId, (string?)null), f.Store.LastSave);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"nightLocalTime":"00:05","appEveningLocalTime":"21:11"}""")]
    [InlineData("""{"mainLocalTime":"9:30"}""")]
    [InlineData("""{"mainLocalTime":"12:01:00"}""")]
    [InlineData("""{"mainLocalTime":"24:00"}""")]
    public async Task AMalformedTimeIsRefusedBeforeTheStore(string body)
    {
        var f = new Fixture();
        AssertError((await f.Controller.Update(Body(body), default)).Result!, 400, MonitoringRoundTimes.InvalidCode);
        Assert.Empty(f.Store.Calls);
    }

    [Theory]
    [InlineData("00:00")]
    [InlineData("00:05")]
    [InlineData("21:11")]
    [InlineData("23:59")]
    public async Task AnyWholeMinuteIsAccepted(string time)
    {
        // The former ordering, gap and latest-evening rules are gone with the night and App evening rounds.
        var f = new Fixture();
        Assert.IsType<OkObjectResult>((await f.Controller.Update(new(time), default)).Result);
        Assert.Equal(MonitoringRoundTimes.Format(f.Store.LastSave!.Value.Times.Main), time);
    }

    [Theory]
    [InlineData(MonitoringRoundTimes.SchemaNotMigratedCode, 503)]
    [InlineData(MonitoringRoundTimes.ConflictCode, 409)]
    [InlineData("INVALID_REASON", 400)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "failure", status);
        if (status == 503) AssertError((await f.Controller.Get(default)).Result!, status, code);
        AssertError((await f.Controller.Update(new("10:30", At), default)).Result!, status, code);
    }

    [Fact]
    public async Task AnySignedInUserReadsTheDailyTime()
    {
        var store = new FakeStore { Current = Changed };
        var controller = new MonitoringRoundTimesController(store) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var ok = Assert.IsType<OkObjectResult>((await controller.Get(default)).Result);
        Assert.Equal("""{"mainLocalTime":"10:30"}""", JsonSerializer.Serialize(ok.Value, Json));
        Assert.Equal([nameof(IMonitoringRoundSettingsStore.GetAsync)], store.Calls);
        // The read is registered for the administrator's read-only view and is not anonymous (the default session policy applies).
        var method = typeof(MonitoringRoundTimesController).GetMethod(nameof(MonitoringRoundTimesController.Get))!;
        Assert.Equal(AdminViewArea.Configuration, method.GetCustomAttribute<AdminViewReadableAttribute>()!.Area);
        Assert.Null(method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>());
        Assert.Null(typeof(MonitoringRoundTimesController).GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>());
    }

    [Fact]
    public async Task RoutesAndSchemasAreDocumentedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminMonitoringRoundTimesController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminMonitoringRoundTimesController).Assembly)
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
            var admin = paths.GetProperty("/api/v1/admin/system-settings/monitoring-round-times");
            Assert.Equal(["get", "put"], admin.EnumerateObject().Select(operation => operation.Name).Order());
            foreach (var method in new[] { "get", "put" })
            {
                var operation = admin.GetProperty(method);
                Assert.True(HasChinese(operation.GetProperty("summary").GetString()), $"{method} 缺少中文说明");
                foreach (var status in method == "get" ? new[] { "200", "401", "403", "503" } : ["200", "400", "401", "403", "409", "503"])
                    Assert.True(operation.GetProperty("responses").TryGetProperty(status, out _), $"{method} 缺少 {status}");
            }
            var read = paths.GetProperty("/api/v1/monitoring/round-times");
            Assert.Equal(["get"], read.EnumerateObject().Select(operation => operation.Name));
            Assert.True(HasChinese(read.GetProperty("get").GetProperty("summary").GetString()));

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var (schema, property) in new[]
            {
                ("MonitoringRoundTimesSettingsResponse", "mainLocalTime"), ("MonitoringRoundTimesSettingsResponse", "updatedAt"),
                ("MonitoringRoundTimesSettingsResponse", "defaults"),
                ("MonitoringRoundTimesSaveResponse", "settings"), ("MonitoringRoundTimesSaveResponse", "alignedPlanCount"),
                ("MonitoringRoundTimesSaveResponse", "adjustedTaskCount"),
                ("MonitoringRoundTimesUpdateRequest", "mainLocalTime"), ("MonitoringRoundTimesUpdateRequest", "expectedUpdatedAt"),
                ("MonitoringRoundTimesUpdateRequest", "reason"),
                ("MonitoringRoundTimesPublicView", "mainLocalTime"),
            })
            {
                Assert.True(schemas.TryGetProperty(schema, out var definition), $"{schema} 缺失");
                Assert.True(definition.GetProperty("properties").TryGetProperty(property, out var description), $"{schema}.{property} 缺失");
                Assert.True(HasChinese(FindDescription(description)), $"{schema}.{property} 缺少中文说明");
            }
            // The retired fields are gone from the contract.
            foreach (var schema in new[] { "MonitoringRoundTimesSettingsResponse", "MonitoringRoundTimesUpdateRequest", "MonitoringRoundTimesPublicView" })
                foreach (var property in new[] { "nightLocalTime", "appEveningLocalTime", "constraints" })
                    Assert.False(schemas.GetProperty(schema).GetProperty("properties").TryGetProperty(property, out _), $"{schema}.{property} 应已删除");
            Assert.False(schemas.TryGetProperty("MonitoringRoundTimesConstraints", out _));
            // The frequency enum offers the three values only; the next-slot kind only main / app.
            Assert.Equal(["daily", "every_three_days", "weekly"],
                schemas.GetProperty("MonitoringFrequency").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
            // The public descriptions no longer name a fixed round time without saying it is the default.
            var text = swagger.RootElement.GetRawText();
            foreach (var fixedTime in new[] { "每天中午 12:01 一轮", "本地 21:11，只包含", "凌晨 00:05 和中午 12:01 各一轮" })
                Assert.DoesNotContain(fixedTime, text, StringComparison.Ordinal);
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
        internal FakeStore Store { get; } = new();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal AdminMonitoringRoundTimesController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
            ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
            Controller = new AdminMonitoringRoundTimesController(Store, research) { ControllerContext = new() { HttpContext = context } };
        }
    }

    /// <summary>与真实存储相同的顺序：先按规则校验（400），再保存并返回视图。</summary>
    private sealed class FakeStore : IMonitoringRoundSettingsStore
    {
        internal List<string> Calls { get; } = [];
        internal Exception? Failure { get; set; }
        internal MonitoringRoundTimes Current { get; set; } = MonitoringRoundTimes.Default;
        internal MonitoringRoundTimesView View { get; set; } = new(MonitoringRoundTimes.Default, At, null, null);
        internal (MonitoringRoundTimes Times, DateTimeOffset? Expected, Guid Actor, string? Reason)? LastSave { get; private set; }

        public Task<MonitoringRoundTimes> GetAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(GetAsync));
            return Task.FromResult(Current);
        }

        public Task<MonitoringRoundTimesView> GetViewAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(GetViewAsync));
            if (Failure is not null) throw Failure;
            return Task.FromResult(View);
        }

        public Task<MonitoringRoundTimesSaveResult> SaveAsync(MonitoringRoundTimes times, DateTimeOffset? expectedUpdatedAt, AdminActor actor, string? reason,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(SaveAsync));
            if (times.Validate() is { } invalid) throw new CollectorStoreException(MonitoringRoundTimes.InvalidCode, invalid, 400);
            if (Failure is not null) throw Failure;
            LastSave = (times, expectedUpdatedAt, actor.UserId, reason);
            View = new(times, At.AddMinutes(1), actor.UserId, "Admin");
            return Task.FromResult(new MonitoringRoundTimesSaveResult(View, 7, 3));
        }
    }
}
