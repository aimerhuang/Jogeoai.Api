using System.Net;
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
/// 系统管理员只读视角的两个后台接口（Trellis 12-12-admin-view-backend 波次 2）不连数据库的契约：401 / 403 先于任何存储调用、
/// 稳定错误码透传、操作人与请求体的传递、Store 在打开连接之前完成的校验（原因、租户标识）、冻结豁免、只在 API 注册，以及 Swagger 中文说明。
/// </summary>
public sealed class AdminViewSessionsApiTests
{
    private const string ClientIp = "198.51.100.9";
    private const string UserAgent = "AdminViewSessionsTest/1.0";
    private const string NeverConnected = "Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody;Connection Timeout=1";

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task BothActionsRequireASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.Start(new(Guid.NewGuid(), null, "原因"), default)).Result!, status, code);
        AssertError((await f.Controller.Start(null!, default)).Result!, status, code);
        AssertError((await f.Controller.End(Guid.NewGuid(), default)).Result!, status, code);
        Assert.Empty(f.Calls.Calls);
    }

    [Theory]
    [InlineData("TENANT_NOT_FOUND", 404)]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    [InlineData("INVALID_REASON", 400)]
    [InlineData("INVALID_ADMIN_VIEW_TENANT", 400)]
    [InlineData("ADMIN_VIEW_SESSION_NOT_FOUND", 404)]
    [InlineData("ADMIN_VIEW_SCHEMA_NOT_MIGRATED", 503)]
    [InlineData("ADMIN_REQUIRED", 403)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        object Fail(object?[] _) => throw new CollectorStoreException(code, "failure", status);
        f.Calls.Handlers[nameof(IAdminViewSessionStore.StartAsync)] = Fail;
        f.Calls.Handlers[nameof(IAdminViewSessionStore.EndAsync)] = Fail;

        AssertError((await f.Controller.Start(new(Guid.NewGuid(), null, "原因"), default)).Result!, status, code);
        AssertError((await f.Controller.End(Guid.NewGuid(), default)).Result!, status, code);
    }

    [Fact]
    public async Task AdministratorCallsPassTheActorAndTheRequestToTheStore()
    {
        var f = new Fixture();
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var session = Guid.NewGuid();
        var expires = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        var view = new AdminViewSessionView(session, new(tenant, "租户", "frozen", false), site, expires);
        f.Calls.Handlers[nameof(IAdminViewSessionStore.StartAsync)] = _ => Task.FromResult(view);
        f.Calls.Handlers[nameof(IAdminViewSessionStore.EndAsync)] =
            args => Task.FromResult(new AdminViewSessionEndResult((Guid)args[0]!, true, expires));
        var actor = new AdminActor(f.AdminId, ClientIp, UserAgent);

        var started = Assert.IsType<OkObjectResult>((await f.Controller.Start(new(tenant, site, " 排查问题 "), default)).Result);
        Assert.Equal(view, started.Value);
        var start = Args(f.Calls, nameof(IAdminViewSessionStore.StartAsync));
        Assert.Equal((new AdminViewSessionCreateRequest(tenant, site, " 排查问题 "), actor), ((AdminViewSessionCreateRequest)start[0]!, (AdminActor)start[1]!));

        // A missing body reaches the store as an empty request, so the store answers with its own error codes.
        Assert.IsType<OkObjectResult>((await f.Controller.Start(null!, default)).Result);
        Assert.Equal(new AdminViewSessionCreateRequest(null, null, null), Args(f.Calls, nameof(IAdminViewSessionStore.StartAsync))[0]);

        var ended = Assert.IsType<OkObjectResult>((await f.Controller.End(session, default)).Result);
        Assert.Equal(new AdminViewSessionEndResult(session, true, expires), ended.Value);
        var end = Args(f.Calls, nameof(IAdminViewSessionStore.EndAsync));
        Assert.Equal((session, actor), ((Guid)end[0]!, (AdminActor)end[1]!));
    }

    [Fact]
    public async Task ReasonAndTenantAreValidatedBeforeConnecting()
    {
        var store = Offline();
        var actor = new AdminActor(Guid.NewGuid(), ClientIp, UserAgent);
        var tenant = Guid.NewGuid();

        await AssertCodeAsync("INVALID_REASON", 400, () => store.StartAsync(new(tenant, null, null), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.StartAsync(new(tenant, null, ""), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.StartAsync(new(tenant, null, " \t\n "), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.StartAsync(new(tenant, null, new string('因', 501)), actor));
        await AssertCodeAsync("INVALID_ADMIN_VIEW_TENANT", 400, () => store.StartAsync(new(null, null, "原因"), actor));
        await AssertCodeAsync("INVALID_ADMIN_VIEW_TENANT", 400, () => store.StartAsync(new(Guid.Empty, null, "原因"), actor));
        await AssertCodeAsync("INVALID_ADMIN_VIEW_TENANT", 400, () => store.StartAsync(new(Guid.Empty, Guid.NewGuid(), "原因"), actor));
        // A valid request does try to connect: the store reaches the (unreachable) server only after the checks above.
        await Assert.ThrowsAnyAsync<Exception>(() => store.StartAsync(new(tenant, null, new string('因', 500)), actor));
    }

    [Fact]
    public void RulesTableCoversEveryCodeWithItsStatus()
    {
        var expected = new Dictionary<string, int>
        {
            ["AUTHENTICATION_REQUIRED"] = 401, ["ADMIN_REQUIRED"] = 403, ["TENANT_HEADER_CONFLICT"] = 400, ["INVALID_ADMIN_VIEW_TENANT"] = 400,
            ["ADMIN_VIEW_SCHEMA_NOT_MIGRATED"] = 503, ["TENANT_NOT_FOUND"] = 404, ["RESOURCE_NOT_FOUND"] = 404,
            ["ADMIN_VIEW_SESSION_REQUIRED"] = 403, ["ADMIN_VIEW_SESSION_NOT_FOUND"] = 404, ["ADMIN_VIEW_READ_ONLY"] = 403,
            ["ADMIN_VIEW_NOT_AVAILABLE"] = 403,
        };
        Assert.Equal(expected.OrderBy(p => p.Key), AdminViewSessionRules.Errors.Select(p => KeyValuePair.Create(p.Key, p.Value.Status)).OrderBy(p => p.Key));
        foreach (var (code, (status, message)) in AdminViewSessionRules.Errors)
        {
            var error = AdminViewSessionRules.Error(code);
            Assert.Equal((code, status, message), (error.Code, error.StatusCode, error.Message));
            Assert.True(AdminUsersApiTests.HasChinese(message), $"{code} 的文案不是中文");
        }
        Assert.Equal(TimeSpan.FromMinutes(60), AdminViewSessionRules.Lifetime);
        Assert.Contains("077", AdminViewSessionRules.Errors["ADMIN_VIEW_SCHEMA_NOT_MIGRATED"].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BothActionsAreExemptFromTheFreezeGateAndAuditUnderTheImpersonationTarget()
    {
        // An administrator whose own tenant is frozen must still be able to enter and leave the read-only view.
        Assert.Equal(TenantFreezeExemption.SystemAdministrator,
            typeof(AdminViewSessionsController).GetCustomAttribute<TenantFreezeExemptAttribute>()?.Reason);
        var actions = typeof(AdminViewSessionsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(new[] { "End", "Start" }, actions.Select(a => a.Name).Order());
        Assert.All(actions, action => Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>()));
        Assert.Equal("impersonation.view_start", AdminAuditActions.ImpersonationViewStart);
        Assert.Equal("impersonation.view_end", AdminAuditActions.ImpersonationViewEnd);
        Assert.True(AdminAuditTargetTypes.IsKnown(AdminAuditTargetTypes.Impersonation));
    }

    [Fact]
    public void AuditSummariesOmitRenewedFromOnAFirstEntryAndUseCamelCase()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var tenant = Guid.NewGuid();
        var expires = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        var first = JsonSerializer.SerializeToElement(new ImpersonationViewStartAuditSummary(tenant, null, expires, null), options);
        Assert.Equal(new[] { "expiresAt", "siteId", "tenantId" }, first.EnumerateObject().Select(p => p.Name).Order());
        var renewed = Guid.NewGuid();
        var second = JsonSerializer.SerializeToElement(new ImpersonationViewStartAuditSummary(tenant, Guid.NewGuid(), expires, renewed), options);
        Assert.Equal(renewed, second.GetProperty("renewedFrom").GetGuid());
        var end = JsonSerializer.SerializeToElement(new ImpersonationViewEndAuditSummary(expires), options);
        Assert.Equal(new[] { "endedAt" }, end.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task SwaggerDocumentsBothEndpointsInChineseAndTheRealPipelineBindsTheBody()
    {
        var (store, calls) = McpStoreProxy.Create<IAdminViewSessionStore>();
        var tenant = Guid.NewGuid();
        calls.Handlers[nameof(IAdminViewSessionStore.StartAsync)] =
            _ => Task.FromResult(new AdminViewSessionView(Guid.NewGuid(), new(tenant, "租户", "active", false), null, DateTimeOffset.UtcNow));
        calls.Handlers[nameof(IAdminViewSessionStore.EndAsync)] =
            args => Task.FromResult(new AdminViewSessionEndResult((Guid)args[0]!, false, DateTimeOffset.UtcNow));
        var admin = Guid.NewGuid();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminViewSessionsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminViewSessionsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(store);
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
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AdminViewHost/1.0");
            var site = Guid.NewGuid();

            using (var response = await client.PostAsync("/api/v1/admin/view-sessions",
                       new StringContent($"{{\"tenantId\":\"{tenant}\",\"siteId\":\"{site}\",\"reason\":\"排查\"}}", System.Text.Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var start = calls.Calls.Last(call => call.Method == nameof(IAdminViewSessionStore.StartAsync)).Args;
            Assert.Equal((new AdminViewSessionCreateRequest(tenant, site, "排查"), new AdminActor(admin, "127.0.0.1", "AdminViewHost/1.0")),
                ((AdminViewSessionCreateRequest)start[0]!, (AdminActor)start[1]!));
            var session = Guid.NewGuid();
            using (var response = await client.PostAsync($"/api/v1/admin/view-sessions/{session}/end", null))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(session, (Guid)calls.Calls.Last(call => call.Method == nameof(IAdminViewSessionStore.EndAsync)).Args[0]!);

            // Malformed values never reach the store: the route constraint answers 404, JSON binding answers 400.
            var before = calls.Calls.Count;
            using (var response = await client.PostAsync("/api/v1/admin/view-sessions/not-a-guid/end", null))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await client.PostAsync("/api/v1/admin/view-sessions",
                       new StringContent("{\"tenantId\":\"not-a-guid\",\"reason\":\"排查\"}", System.Text.Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(before, calls.Calls.Count);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var operations = new (string Path, string[] Parameters, int[] Responses, bool Body)[]
            {
                ("/api/v1/admin/view-sessions", [], [200, 400, 401, 403, 404, 503], true),
                ("/api/v1/admin/view-sessions/{viewSessionId}/end", ["viewSessionId"], [200, 401, 403, 404, 503], false),
            };
            foreach (var (path, parameters, responses, hasBody) in operations)
            {
                var operation = paths.GetProperty(path).GetProperty("post");
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), $"{path} 缺少中文摘要");
                var documentedParameters = operation.TryGetProperty("parameters", out var p) ? p.EnumerateArray().ToArray() : [];
                Assert.Equal(parameters.Order(), documentedParameters.Select(x => x.GetProperty("name").GetString()!).Order());
                foreach (var parameter in documentedParameters)
                    Assert.True(AdminUsersApiTests.HasChinese(parameter.GetProperty("description").GetString()),
                        $"{path} 参数 {parameter.GetProperty("name").GetString()} 缺少中文说明");
                Assert.Equal(responses, operation.GetProperty("responses").EnumerateObject().Select(r => int.Parse(r.Name)).Order().ToArray());
                Assert.Equal(hasBody, operation.TryGetProperty("requestBody", out var body));
                if (hasBody) Assert.True(AdminUsersApiTests.HasChinese(body.GetProperty("description").GetString()), $"{path} 请求体缺少中文说明");
            }

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var dto in new[]
                     {
                         nameof(AdminViewSessionCreateRequest), nameof(AdminViewSessionView), nameof(AdminViewSessionTenantView),
                         nameof(AdminViewSessionEndResult),
                     })
            {
                Assert.True(schemas.TryGetProperty(dto, out var schema), $"Swagger 缺少 {dto}");
                Assert.True(AdminUsersApiTests.HasChinese(schema.GetProperty("description").GetString()), $"{dto} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                var expected = typeof(AdminViewSessionView).Assembly.GetType($"Jogeoai.Domain.{dto}")!.GetProperties()
                    .Where(property => property.Name != "EqualityContract").Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
                    .Order().ToArray();
                Assert.Equal(expected, properties.Select(property => property.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(AdminUsersApiTests.HasChinese(AdminUsersApiTests.FindDescription(property.Value)), $"{dto}.{property.Name} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    // The store is registered in the API process only (the Worker never reads or writes the table). Program.cs is top-level code: assert the
    // registration and its dependencies come before builder.Build(), then build a container with the same registrations.
    [Fact]
    public void StoreIsRegisteredInTheApiProcessOnlyAndResolvesWithItsDependencies()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var api = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Api", "Program.cs"));
        var worker = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Worker", "Program.cs"));
        var build = api.IndexOf("var app = builder.Build();", StringComparison.Ordinal);
        Assert.True(build > 0, "Program.cs 里找不到 builder.Build()");
        const string registration = "builder.Services.AddSingleton<IAdminViewSessionStore, AdminViewSessionStore>();";
        var at = api.IndexOf(registration, StringComparison.Ordinal);
        Assert.True(at > 0 && at < build, $"{registration} 必须在 builder.Build() 之前");
        Assert.Equal(at, api.LastIndexOf(registration, StringComparison.Ordinal));
        Assert.DoesNotContain("AdminViewSessionStore", worker, StringComparison.Ordinal);
        foreach (var dependency in new[]
                 {
                     "builder.Services.AddSingleton(database);", "builder.Services.AddSingleton<AdminAuditWriter>();",
                     "builder.Services.TryAddSingleton(TimeProvider.System);",
                 })
        {
            var position = api.IndexOf(dependency, StringComparison.Ordinal);
            Assert.True(position > 0 && position < build, $"{dependency} 必须在 builder.Build() 之前");
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new MySqlDatabase(NeverConnected));
        services.AddSingleton<AdminAuditWriter>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAdminViewSessionStore, AdminViewSessionStore>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.IsType<AdminViewSessionStore>(provider.GetRequiredService<IAdminViewSessionStore>());
    }

    private static AdminViewSessionStore Offline() => new(new MySqlDatabase(NeverConnected), TestAudit.Writer, TimeProvider.System);

    private static object?[] Args(McpStoreProxy proxy, string method) => proxy.Calls.Last(call => call.Method == method).Args;

    private static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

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
            {
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(AdminId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
                context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:" + ClientIp);
                context.Request.Headers.UserAgent = UserAgent;
            }
            var (store, proxy) = McpStoreProxy.Create<IAdminViewSessionStore>();
            Calls = proxy;
            Controller = new AdminViewSessionsController(store, AdminResearch(admin)) { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid AdminId { get; } = Guid.NewGuid();
        internal McpStoreProxy Calls { get; }
        internal AdminViewSessionsController Controller { get; }
    }
}
