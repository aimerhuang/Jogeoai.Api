using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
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
/// 后台用户管理（Trellis 12-10-admin-user-management）不连数据库的契约：7 个接口的 401 / 403 先于任何存储调用（AC1）、
/// 稳定错误码透传、操作人 / 当前会话 / 请求体的传递、解锁与触发重置不带请求体可调用、Swagger 中文说明（AC21）、
/// 存储在打开连接之前完成的校验（原因、取值、自我保护、分页参数），以及游标在 DATETIME(6) 精度下的往返。
/// </summary>
public sealed class AdminUsersApiTests
{
    private const string ClientIp = "198.51.100.4";
    private const string UserAgent = "AdminUsersTest/1.0";
    private const string NeverConnected = "Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody;Connection Timeout=1";

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryActionRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        var user = Guid.NewGuid();
        AssertError((await f.Controller.List(null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.List("q", "bogus", true, "???", 0)).Result!, status, code);
        AssertError((await f.Controller.Get(user, default)).Result!, status, code);
        AssertError((await f.Controller.SetStatus(user, new("disabled", "原因"), default)).Result!, status, code);
        AssertError((await f.Controller.RevokeSessions(user, new("all"), default)).Result!, status, code);
        AssertError((await f.Controller.UnlockLogin(user, null, default)).Result!, status, code);
        AssertError((await f.Controller.SendPasswordReset(user, new("原因"), default)).Result!, status, code);
        AssertError((await f.Controller.SetSystemAdmin(user, new(true, "原因"), default)).Result!, status, code);
        Assert.Empty(f.Users.Calls);
        Assert.Empty(f.Resets.Calls);
    }

    [Theory]
    [InlineData("USER_NOT_FOUND", 404)]
    [InlineData("INVALID_CURSOR", 400)]
    [InlineData("LAST_SYSTEM_ADMIN", 409)]
    [InlineData("PASSWORD_RESET_SUPERSEDED", 409)]
    [InlineData("PASSWORD_RESET_RATE_LIMITED", 429)]
    [InlineData("PASSWORD_RESET_SCHEMA_NOT_MIGRATED", 503)]
    [InlineData("AUTH_THROTTLE_SCHEMA_NOT_MIGRATED", 503)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        object Fail(object?[] _) => throw new CollectorStoreException(code, "failure", status);
        foreach (var method in new[]
                 {
                     nameof(IAdminUserStore.ListAsync), nameof(IAdminUserStore.GetAsync), nameof(IAdminUserStore.SetStatusAsync),
                     nameof(IAdminUserStore.RevokeSessionsAsync), nameof(IAdminUserStore.UnlockLoginAsync), nameof(IAdminUserStore.SetSystemAdminAsync),
                 })
            f.Users.Handlers[method] = Fail;
        f.Resets.Handlers[nameof(IPasswordResetStore.RequestAsync)] = Fail;

        var user = Guid.NewGuid();
        AssertError((await f.Controller.List(null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.Get(user, default)).Result!, status, code);
        AssertError((await f.Controller.SetStatus(user, new("disabled", "原因"), default)).Result!, status, code);
        AssertError((await f.Controller.RevokeSessions(user, new("all"), default)).Result!, status, code);
        AssertError((await f.Controller.UnlockLogin(user, null, default)).Result!, status, code);
        AssertError((await f.Controller.SendPasswordReset(user, null, default)).Result!, status, code);
        AssertError((await f.Controller.SetSystemAdmin(user, new(false, "原因"), default)).Result!, status, code);
    }

    [Fact]
    public async Task AdministratorCallsPassTheActorTheCurrentSessionAndTheRequestToTheStores()
    {
        var f = new Fixture();
        var user = Guid.NewGuid();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
        f.Users.Handlers[nameof(IAdminUserStore.ListAsync)] = _ => Task.FromResult(new AdminUserPage([], null));
        f.Users.Handlers[nameof(IAdminUserStore.GetAsync)] = args => Task.FromResult(Detail((Guid)args[0]!));
        f.Users.Handlers[nameof(IAdminUserStore.SetStatusAsync)] = args => Task.FromResult(new AdminUserStatusResult((Guid)args[0]!, "disabled", true, 2, 1));
        f.Users.Handlers[nameof(IAdminUserStore.RevokeSessionsAsync)] = _ => Task.FromResult(new AdminUserSessionsRevokeResult(3));
        f.Users.Handlers[nameof(IAdminUserStore.UnlockLoginAsync)] = _ => Task.FromResult(new AdminUserUnlockResult(true));
        f.Users.Handlers[nameof(IAdminUserStore.SetSystemAdminAsync)] = args => Task.FromResult(new AdminUserSystemAdminResult((Guid)args[0]!, true, true));
        f.Resets.Handlers[nameof(IPasswordResetStore.RequestAsync)] = _ => Task.FromResult(new AdminUserPasswordResetResult(expiresAt));

        Assert.IsType<OkObjectResult>((await f.Controller.List("  Ab ", "active", true, "cursor", 20)).Result);
        Assert.Equal(new AdminUserListQuery("  Ab ", "active", true, "cursor", 20), Args(f.Users, nameof(IAdminUserStore.ListAsync))[0]);

        Assert.IsType<OkObjectResult>((await f.Controller.Get(user, default)).Result);
        Assert.Equal(user, (Guid)Args(f.Users, nameof(IAdminUserStore.GetAsync))[0]!);
        Assert.Equal(f.SessionId, (Guid?)Args(f.Users, nameof(IAdminUserStore.GetAsync))[1]);

        var actor = new AdminActor(f.AdminId, ClientIp, UserAgent);
        // A missing body reaches the store as an empty request, so the store answers with its own error codes.
        Assert.IsType<OkObjectResult>((await f.Controller.SetStatus(user, null!, default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.SetStatusAsync), user, new AdminUserStatusRequest(null, null), actor);
        Assert.IsType<OkObjectResult>((await f.Controller.SetStatus(user, new("disabled", " 封停 "), default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.SetStatusAsync), user, new AdminUserStatusRequest("disabled", " 封停 "), actor);

        Assert.IsType<OkObjectResult>((await f.Controller.RevokeSessions(user, null!, default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.RevokeSessionsAsync), user, new AdminUserSessionsRevokeRequest(null), actor);
        var session = Guid.NewGuid();
        Assert.IsType<OkObjectResult>((await f.Controller.RevokeSessions(user, new("session", session, "换设备"), default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.RevokeSessionsAsync), user, new AdminUserSessionsRevokeRequest("session", session, "换设备"), actor);

        Assert.IsType<OkObjectResult>((await f.Controller.UnlockLogin(user, null, default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.UnlockLoginAsync), user, (string?)null, actor);
        Assert.IsType<OkObjectResult>((await f.Controller.UnlockLogin(user, new("  工单 "), default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.UnlockLoginAsync), user, "  工单 ", actor);

        var sent = Assert.IsType<OkObjectResult>((await f.Controller.SendPasswordReset(user, null, default)).Result);
        Assert.Equal(new AdminUserPasswordResetResult(expiresAt), sent.Value);
        AssertCall(f.Resets, nameof(IPasswordResetStore.RequestAsync), user, (string?)null, actor);

        Assert.IsType<OkObjectResult>((await f.Controller.SetSystemAdmin(user, null!, default)).Result);
        AssertCall(f.Users, nameof(IAdminUserStore.SetSystemAdminAsync), user, new AdminUserSystemAdminRequest(null, null), actor);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task ListRejectsLimitOutsideOneToHundredWithoutConnecting(int limit)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => OfflineUsers().ListAsync(new AdminUserListQuery(Limit: limit)));
        Assert.Equal(("INVALID_LIMIT", 400), (error.Code, error.StatusCode));
    }

    [Theory]
    [InlineData("bogus", null, null, "INVALID_STATUS")]
    [InlineData("Active", null, null, "INVALID_STATUS")]
    [InlineData(null, "x201", null, "INVALID_QUERY")]
    [InlineData(null, null, "%%%", "INVALID_CURSOR")]
    [InlineData(null, null, "djE6MTox", "INVALID_CURSOR")] // v1:1:1
    public async Task ListRejectsInvalidFiltersWithoutConnecting(string? status, string? q, string? cursor, string code)
    {
        var query = new AdminUserListQuery(q == "x201" ? new string('x', 201) : q, status, null, cursor);
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => OfflineUsers().ListAsync(query));
        Assert.Equal((code, 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public async Task WriteValidationAndSelfProtectionHappenBeforeConnecting()
    {
        var store = OfflineUsers();
        var self = Guid.NewGuid();
        var actor = new AdminActor(self, ClientIp, UserAgent);
        var other = Guid.NewGuid();
        var tooLong = new string('因', 501);

        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(other, new(null, "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(other, new("pending", "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(other, new("DISABLED", "原因"), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(other, new("disabled", null), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(other, new("disabled", "   "), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(other, new("active", tooLong), actor));
        await AssertCodeAsync("CANNOT_MODIFY_SELF", 409, () => store.SetStatusAsync(self, new("disabled", "原因"), actor));

        await AssertCodeAsync("INVALID_SCOPE", 400, () => store.RevokeSessionsAsync(other, new(null), actor));
        await AssertCodeAsync("INVALID_SCOPE", 400, () => store.RevokeSessionsAsync(other, new("everything"), actor));
        await AssertCodeAsync("INVALID_SCOPE", 400, () => store.RevokeSessionsAsync(other, new("all", Guid.NewGuid()), actor));
        await AssertCodeAsync("SESSION_ID_REQUIRED", 400, () => store.RevokeSessionsAsync(other, new("session"), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.RevokeSessionsAsync(other, new("all", null, tooLong), actor));

        await AssertCodeAsync("INVALID_REASON", 400, () => store.UnlockLoginAsync(other, tooLong, actor));

        await AssertCodeAsync("IS_SYSTEM_ADMIN_REQUIRED", 400, () => store.SetSystemAdminAsync(other, new(null, "原因"), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetSystemAdminAsync(other, new(true, ""), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetSystemAdminAsync(other, new(false, tooLong), actor));
        await AssertCodeAsync("CANNOT_MODIFY_SELF", 409, () => store.SetSystemAdminAsync(self, new(false, "原因"), actor));
    }

    [Fact]
    public void SearchTermIsTrimmedNormalizedEscapedAndLimited()
    {
        Assert.Null(AdminUserStore.NormalizeSearch(null));
        Assert.Null(AdminUserStore.NormalizeSearch(" \t "));
        Assert.Equal(("%alice%", "%Alice%"), AdminUserStore.NormalizeSearch("  Alice "));
        // LIKE wildcards and the escape character itself are matched literally.
        Assert.Equal(("%50!%!_off!!%", "%50!%!_OFF!!%"), AdminUserStore.NormalizeSearch("50%_OFF!"));
        // NFKC folds full-width letters before matching.
        Assert.Equal(("%abc%", "%ABC%"), AdminUserStore.NormalizeSearch("ＡＢＣ"));
        Assert.NotNull(AdminUserStore.NormalizeSearch(new string('q', 200)));
        var error = Assert.Throws<CollectorStoreException>(() => AdminUserStore.NormalizeSearch(new string('q', 201)));
        Assert.Equal(("INVALID_QUERY", 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public void CursorRoundTripsMicrosecondTimestampsAndRejectsGarbage()
    {
        var at = new DateTime(2026, 12, 10, 1, 2, 3, DateTimeKind.Utc).AddTicks(1_234_560); // .123456
        foreach (var (createdAt, id) in new[]
                 {
                     (at, Guid.NewGuid()), (at.AddTicks(10), Guid.Empty), (new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(10), Guid.NewGuid()),
                     (new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_990), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")),
                 })
        {
            var cursor = AdminUserStore.EncodeCursor(createdAt, id);
            Assert.DoesNotContain('=', cursor);
            Assert.DoesNotContain('+', cursor);
            Assert.DoesNotContain('/', cursor);
            Assert.True(cursor.Length <= 128);
            var decoded = AdminUserStore.DecodeCursor(cursor)!.Value;
            Assert.Equal((createdAt, id), decoded);
            Assert.Equal(createdAt.Ticks, decoded.CreatedAt.Ticks);
            Assert.Equal(DateTimeKind.Utc, decoded.CreatedAt.Kind);
        }
        Assert.Null(AdminUserStore.DecodeCursor(null));
        Assert.Null(AdminUserStore.DecodeCursor("  "));

        var n = Guid.NewGuid().ToString("N");
        foreach (var garbage in new[]
                 {
                     "not base64 !", Encode($"v2:1:{n}"), Encode($"v1:0:{n}"), Encode($"v1:-5:{n}"), Encode($"v1:abc:{n}"),
                     Encode($"v1:1:{Guid.NewGuid():D}"), Encode($"v1:1:{n}:extra"), Encode($"v1:{long.MaxValue}:{n}"), Encode("{\"seq\":1}"),
                     new string('A', 129),
                 })
        {
            var error = Assert.Throws<CollectorStoreException>(() => AdminUserStore.DecodeCursor(garbage));
            Assert.Equal(("INVALID_CURSOR", 400), (error.Code, error.StatusCode));
        }

        static string Encode(string text)
            => Convert.ToBase64String(Encoding.ASCII.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public async Task UnlockAndPasswordResetWorkWithoutABodyAndSwaggerDocumentsTheNewContractInChinese()
    {
        var (users, userCalls) = McpStoreProxy.Create<IAdminUserStore>();
        var (resets, resetCalls) = McpStoreProxy.Create<IPasswordResetStore>();
        var expiresAt = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
        userCalls.Handlers[nameof(IAdminUserStore.UnlockLoginAsync)] = _ => Task.FromResult(new AdminUserUnlockResult(true));
        resetCalls.Handlers[nameof(IPasswordResetStore.RequestAsync)] = _ => Task.FromResult(new AdminUserPasswordResetResult(expiresAt));
        var admin = Guid.NewGuid();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminUsersController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminUsersController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(resets);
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
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AdminUsersHost/2.0");
            var target = Guid.NewGuid();
            var actor = new AdminActor(admin, "127.0.0.1", "AdminUsersHost/2.0");

            // No body at all: both optional-reason actions still succeed with a null reason.
            using (var response = await client.PostAsync($"/api/v1/admin/users/{target}/unlock-login", null))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertCall(userCalls, nameof(IAdminUserStore.UnlockLoginAsync), target, (string?)null, actor);
            using (var response = await client.PostAsync($"/api/v1/admin/users/{target}/unlock-login",
                       new StringContent("{\"reason\":\"客服工单\"}", Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertCall(userCalls, nameof(IAdminUserStore.UnlockLoginAsync), target, "客服工单", actor);

            using (var response = await client.PostAsync($"/api/v1/admin/users/{target}/password-reset", null))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                // The response carries the expiry only: no link, no token.
                Assert.Equal(["expiresAt"], body.RootElement.EnumerateObject().Select(p => p.Name));
                Assert.Equal(expiresAt, body.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
            }
            AssertCall(resetCalls, nameof(IPasswordResetStore.RequestAsync), target, (string?)null, actor);
            using (var response = await client.PostAsync($"/api/v1/admin/users/{target}/password-reset",
                       new StringContent("{}", Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // Malformed route / query values are rejected by model binding before any store call.
            var callsBefore = userCalls.Calls.Count + resetCalls.Calls.Count;
            foreach (var path in new[]
                     {
                         "/api/v1/admin/users/not-a-guid", "/api/v1/admin/users?isSystemAdmin=maybe", "/api/v1/admin/users?limit=ten",
                     })
                using (var response = await client.GetAsync(path))
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using (var response = await client.PostAsync("/api/v1/admin/users/not-a-guid/unlock-login", null))
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(callsBefore, userCalls.Calls.Count + resetCalls.Calls.Count);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var operations = new (string Path, string Method, string[] Parameters, int[] Responses)[]
            {
                ("/api/v1/admin/users", "get", ["q", "status", "isSystemAdmin", "cursor", "limit"], [200, 400, 401, 403, 503]),
                ("/api/v1/admin/users/{userId}", "get", ["userId"], [200, 400, 401, 403, 404, 503]),
                ("/api/v1/admin/users/{userId}/status", "put", ["userId"], [200, 400, 401, 403, 404, 409]),
                ("/api/v1/admin/users/{userId}/sessions/revoke", "post", ["userId"], [200, 400, 401, 403, 404]),
                ("/api/v1/admin/users/{userId}/unlock-login", "post", ["userId"], [200, 400, 401, 403, 404, 503]),
                ("/api/v1/admin/users/{userId}/password-reset", "post", ["userId"], [200, 400, 401, 403, 404, 409, 429, 503]),
                ("/api/v1/admin/users/{userId}/system-admin", "put", ["userId"], [200, 400, 401, 403, 404, 409]),
                ("/api/v1/auth/password-reset/confirm", "post", [], [204, 400, 429, 503]),
                ("/api/v1/auth/password-reset/request", "post", [], [202, 400, 429, 503]),
                ("/api/v1/auth/password/change", "post", [], [204, 400, 401, 409, 429, 503]),
            };
            foreach (var (path, method, parameters, responses) in operations)
            {
                var operation = paths.GetProperty(path).GetProperty(method);
                Assert.True(HasChinese(operation.GetProperty("summary").GetString()), $"{method} {path} 缺少中文摘要");
                foreach (var name in parameters)
                    Assert.True(HasChinese(operation.GetProperty("parameters").EnumerateArray()
                        .Single(p => p.GetProperty("name").GetString() == name).GetProperty("description").GetString()),
                        $"{method} {path} 参数 {name} 缺少中文说明");
                var documented = operation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).ToHashSet();
                foreach (var code in responses) Assert.True(documented.Contains(code), $"{method} {path} 未声明 {code}");
                if (operation.TryGetProperty("requestBody", out var body))
                    Assert.True(HasChinese(body.GetProperty("description").GetString()), $"{method} {path} 请求体缺少中文说明");
            }
            // The two optional-reason bodies are not required in the contract.
            foreach (var path in new[] { "/api/v1/admin/users/{userId}/unlock-login", "/api/v1/admin/users/{userId}/password-reset" })
            {
                var body = paths.GetProperty(path).GetProperty("post").GetProperty("requestBody");
                Assert.False(body.TryGetProperty("required", out var required) && required.GetBoolean(), $"{path} 的请求体不应为必填");
            }

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            var dtos = new[]
            {
                nameof(AdminUserPage), nameof(AdminUserListItem), nameof(AdminUserDetailView), nameof(AdminUserMembershipView),
                nameof(AdminUserSessionView), nameof(AdminUserLoginThrottleView), nameof(AdminUserPasswordResetView),
                nameof(AdminUserStatusRequest), nameof(AdminUserSessionsRevokeRequest), nameof(AdminUserReasonRequest),
                nameof(AdminUserSystemAdminRequest), nameof(PasswordResetConfirmRequest), nameof(AdminUserStatusResult),
                nameof(AdminUserSessionsRevokeResult), nameof(AdminUserUnlockResult), nameof(AdminUserPasswordResetResult),
                nameof(AdminUserSystemAdminResult), nameof(PasswordResetSelfRequest), nameof(PasswordResetRequestAccepted),
                nameof(PasswordChangeRequest),
            };
            foreach (var dto in dtos)
            {
                Assert.True(schemas.TryGetProperty(dto, out var schema), $"Swagger 缺少 {dto}");
                Assert.True(HasChinese(schema.GetProperty("description").GetString()), $"{dto} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                // Every positional member of the record is in the schema, and each one is described in Chinese.
                var expected = typeof(AdminUserPage).Assembly.GetType($"Jogeoai.Domain.{dto}")!.GetProperties()
                    .Where(p => p.Name != "EqualityContract").Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
                Assert.Equal(expected, properties.Select(p => p.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(HasChinese(FindDescription(property.Value)), $"{dto}.{property.Name} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public void PasswordResetViewCarriesTheOriginAndNullBefore084()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var at = new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);
        var self = JsonSerializer.SerializeToElement(new AdminUserPasswordResetView(at, at.AddMinutes(30), PasswordResetRules.Pending,
            PasswordResetRules.OriginSelf), options);
        Assert.Equal(["expiresAt", "origin", "requestedAt", "status"], self.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal("self", self.GetProperty("origin").GetString());
        // 084 not applied: the field is present and null.
        var legacy = JsonSerializer.SerializeToElement(new AdminUserPasswordResetView(at, at.AddMinutes(30), PasswordResetRules.Used), options);
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("origin").ValueKind);
    }

    private static AdminUserStore OfflineUsers()
        => new(new MySqlDatabase(NeverConnected), TestAudit.Writer, TimeProvider.System);

    private static AdminUserDetailView Detail(Guid user)
        => new(user, "u@example.test", null, "active", false, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], [], 0,
            new(0, null, false), 0, null);

    private static object?[] Args(McpStoreProxy proxy, string method) => proxy.Calls.Last(call => call.Method == method).Args;

    private static void AssertCall(McpStoreProxy proxy, string method, Guid user, object? requestOrReason, AdminActor actor)
    {
        var args = Args(proxy, method);
        Assert.Equal(user, (Guid)args[0]!);
        Assert.Equal(requestOrReason, args[1]);
        Assert.Equal(actor, (AdminActor)args[2]!);
    }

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

    internal static string? FindDescription(JsonElement property)
    {
        if (property.TryGetProperty("description", out var description)) return description.GetString();
        if (property.TryGetProperty("allOf", out var allOf))
            foreach (var item in allOf.EnumerateArray())
                if (item.TryGetProperty("description", out var nested)) return nested.GetString();
        return null;
    }

    internal static bool HasChinese(string? value) => value?.Any(character => character is >= '一' and <= '鿿') == true;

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
                    new(AdminId, "admin@example.test", "Admin", "active", []), SessionId, "session");
                context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:" + ClientIp);
                context.Request.Headers.UserAgent = UserAgent;
            }
            var (users, userProxy) = McpStoreProxy.Create<IAdminUserStore>();
            var (resets, resetProxy) = McpStoreProxy.Create<IPasswordResetStore>();
            Users = userProxy;
            Resets = resetProxy;
            Controller = new AdminUsersController(users, resets, AdminResearch(admin)) { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid AdminId { get; } = Guid.NewGuid();
        internal Guid SessionId { get; } = Guid.NewGuid();
        internal McpStoreProxy Users { get; }
        internal McpStoreProxy Resets { get; }
        internal AdminUsersController Controller { get; }
    }
}
