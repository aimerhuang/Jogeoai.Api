using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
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
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 安卓网页全局管理接口（Trellis 12-09-zero-touch-web-onboarding 第 8 步）的接口层，不连接数据库：
/// 阶段与空格子原因的推导顺序；全部接口先校验系统管理员（401 / 403）再访问存储；缺请求体 400；Swagger 中文说明与路由清单。
/// </summary>
public sealed class AndroidWebAdminApiTests
{
    private static AndroidWebStageInput Ready => new(Approved: true, Enabled: true, PlatformPaused: false, Declared: true, DeviceOnline: true,
        SessionState: "ready", ContractReviewed: true, BindingCoolingDown: false, ProbeFresh: true, AccountStatus: "active",
        AccountCooldownDue: false, Qualified: true);

    [Fact]
    public void StagesFollowTheDesignOrder()
    {
        Assert.Equal("ready", AndroidWebBindingStages.Derive(Ready));
        // 每一项单独不成立时的阶段，以及与后面各项同时不成立时仍取最前面的那个。
        var cases = new (AndroidWebStageInput Input, string Stage)[]
        {
            (Ready with { Approved = false, Enabled = false, PlatformPaused = true }, "pending_approval"),
            (Ready with { Enabled = false, PlatformPaused = true }, "paused"),
            (Ready with { PlatformPaused = true, Declared = false }, "platform_paused"),
            (Ready with { Declared = false, DeviceOnline = false }, "not_declared"),
            (Ready with { DeviceOnline = false, SessionState = "identity_mismatch" }, "device_offline"),
            (Ready with { SessionState = "device_offline" }, "device_offline"),
            (Ready with { SessionState = "identity_mismatch", ProbeFresh = false }, "identity_mismatch"),
            (Ready with { SessionState = "login_required", ProbeFresh = false }, "login_required"),
            (Ready with { SessionState = "challenge_required" }, "challenge_required"),
            (Ready with { SessionState = "rate_limited" }, "rate_limited"),
            (Ready with { SessionState = "page_unreadable" }, "page_unreadable"),
            (Ready with { SessionState = "contract_invalid" }, "contract_invalid"),
            (Ready with { BindingCoolingDown = true, ContractReviewed = false }, "rate_limited"),
            (Ready with { ContractReviewed = false, ProbeFresh = false }, "contract_invalid"),
            (Ready with { ProbeFresh = false, AccountStatus = "disabled" }, "probe_expired"),
            (Ready with { SessionState = "unverified" }, "probe_expired"),
            (Ready with { AccountStatus = "needs_verification", Qualified = false }, "account_unavailable"),
            (Ready with { AccountStatus = "cooling" }, "account_unavailable"),
            (Ready with { AccountStatus = "cooling", AccountCooldownDue = true, Qualified = false }, "verifying"),
            (Ready with { Qualified = false }, "verifying"),
        };
        foreach (var (input, stage) in cases) Assert.Equal(stage, AndroidWebBindingStages.Derive(input));
    }

    [Theory]
    [InlineData(false, 2, "device_over_quota", "terminal_offline")]
    [InlineData(true, null, "device_over_quota", "collector_outdated")]
    [InlineData(true, 1, null, "collector_outdated")]
    [InlineData(true, 2, "device_over_quota", "device_over_quota")]
    [InlineData(true, 2, "platform_unsupported", "platform_unsupported")]
    [InlineData(true, 2, "invalid_site", "site_not_declared")]
    [InlineData(true, 3, null, "site_not_declared")]
    public void EmptyCellReasonsFollowTheDesignOrder(bool online, int? protocol, string? ignored, string reason)
        => Assert.Equal(reason, AndroidWebBindingStages.EmptyReason(online, protocol, ignored));

    private static AndroidWebGlobalAdminController Controller(bool authenticated, bool admin)
    {
        var context = new DefaultHttpContext();
        if (authenticated)
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(Guid.NewGuid(), "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        // 连接串指向不存在的服务器：任何存储访问都会失败，用例据此证明校验先于存储。
        var store = new AndroidWebAdminStore(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=none;Connection Timeout=1"),
            Options.Create(new AndroidWebQueueOptions()));
        return new AndroidWebGlobalAdminController(store, research) { ControllerContext = new() { HttpContext = context } };
    }

    private static IEnumerable<Func<AndroidWebGlobalAdminController, Task<IActionResult>>> Actions()
    {
        static async Task<IActionResult> Result<T>(Task<ActionResult<T>> task) => (IActionResult?)(await task).Result ?? new OkResult();
        yield return c => Result(c.Bindings(default));
        yield return c => Result(c.SetEnabled(Guid.NewGuid(), new(true), default));
        // 缺请求体也先过身份校验：未登录 401、非系统管理员 403，不是 400。
        yield return c => Result(c.SetEnabled(Guid.NewGuid(), null, default));
        yield return c => Result(c.Reverify(Guid.NewGuid(), null, default));
        yield return c => Result(c.Accounts(default));
        yield return c => Result(c.UpdateAccount(Guid.NewGuid(), new(HourlyQuota: 2), default));
        yield return c => Result(c.Metrics(default));
    }

    [Theory]
    [InlineData(false, false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, false, 403, "ADMIN_REQUIRED")]
    public async Task EveryGlobalEndpointRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, bool admin, int status, string code)
    {
        foreach (var action in Actions())
        {
            var result = Assert.IsAssignableFrom<ObjectResult>(await action(Controller(authenticated, admin)));
            Assert.Equal(status, result.StatusCode);
            Assert.Equal(code, JsonSerializer.SerializeToElement(result.Value).GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task MissingBodyIsRefusedBeforeTheStore()
    {
        var result = Assert.IsAssignableFrom<ObjectResult>((await Controller(true, true).SetEnabled(Guid.NewGuid(), null, default)).Result);
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("INVALID_REQUEST", JsonSerializer.SerializeToElement(result.Value).GetProperty("error").GetProperty("code").GetString());
        // 账号修改的空请求在存储里先于数据库访问被拒绝。
        var empty = Assert.IsAssignableFrom<ObjectResult>((await Controller(true, true).UpdateAccount(Guid.NewGuid(), new(), default)).Result);
        Assert.Equal(400, empty.StatusCode);
        Assert.Equal("INVALID_WEB_ANDROID_ACCOUNT", JsonSerializer.SerializeToElement(empty.Value).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task RoutesAndSchemasAreDocumentedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AndroidWebGlobalAdminController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        // 临时端口（0），不占用 5260。
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AndroidWebGlobalAdminController).Assembly)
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
            foreach (var (path, method, statuses) in new[]
            {
                ("/api/v1/admin/web-collection/bindings", "get", new[] { "200", "401", "403", "503" }),
                ("/api/v1/admin/web-collection/bindings/{bindingId}/enabled", "put", ["200", "400", "401", "403", "404", "503"]),
                ("/api/v1/admin/web-collection/bindings/{bindingId}/reverify", "post", ["200", "400", "401", "403", "404", "409", "503"]),
                ("/api/v1/admin/web-collection/accounts", "get", ["200", "400", "401", "403", "503"]),
                ("/api/v1/admin/web-collection/accounts/{accountId}", "put", ["200", "400", "401", "403", "404", "503"]),
                ("/api/v1/admin/web-collection/metrics", "get", ["200", "401", "403", "503"]),
                ("/api/v1/sites/{siteId}/web-collection/bindings/{platform}", "put", ["200", "410"]),
                ("/api/v1/sites/{siteId}/web-collection/bindings/{bindingId}/qualify", "post", ["200", "410"]),
                ("/api/v1/sites/{siteId}/web-collection/bindings/{bindingId}/enabled", "put", ["200", "410"]),
            })
            {
                Assert.True(paths.TryGetProperty(path, out var item), $"{path} 缺失");
                var operation = item.GetProperty(method);
                Assert.True(HasChinese(operation.GetProperty("summary").GetString()), $"{method} {path} 缺少中文说明");
                foreach (var status in statuses)
                    Assert.True(operation.GetProperty("responses").TryGetProperty(status, out _), $"{method} {path} 缺少 {status}");
            }
            // 契约不按时间过期（D13），没有契约复核接口。
            Assert.DoesNotContain(paths.EnumerateObject(), p => p.Name.StartsWith("/api/v1/admin/web-collection/contracts", StringComparison.Ordinal));
            Assert.True(HasChinese(paths.GetProperty("/api/v1/sites/{siteId}/web-collection/routes/{platform}").GetProperty("put")
                .GetProperty("summary").GetString()));

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var type in new[] { typeof(AndroidWebMatrix), typeof(AndroidWebTerminalRow), typeof(AndroidWebDeviceRow), typeof(AndroidWebMatrixCell),
                typeof(AndroidWebGlobalBinding), typeof(AndroidWebVerifyProgress), typeof(AndroidWebBindingChange), typeof(AndroidWebReverifyRequest),
                typeof(AndroidWebAccountView), typeof(AndroidWebAccountUpdate), typeof(AndroidWebDeviceMetrics), typeof(AndroidWebIgnoredSiteView) })
            {
                Assert.True(schemas.TryGetProperty(type.Name, out var schema), $"{type.Name} 缺失");
                Assert.True(HasChinese(schema.GetProperty("description").GetString()), $"{type.Name} 缺少中文说明");
                foreach (var property in schema.GetProperty("properties").EnumerateObject())
                    Assert.True(HasChinese(FindDescription(property.Value)), $"{type.Name}.{property.Name} 缺少中文说明");
            }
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
}
