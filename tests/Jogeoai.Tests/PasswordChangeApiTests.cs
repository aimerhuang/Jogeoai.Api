using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

/// <summary>
/// 修改密码接口（<c>POST /api/v1/auth/password/change</c>，084）不连数据库的契约：需要服务端会话（Cookie 或 Bearer，未登录 401 且不调用 Store）、
/// 把当前会话的用户与会话标识交给 Store、成功 204 不写 Cookie、锁定期 429 附 Retry-After、各错误码原样返回、响应 no-store、
/// 冻结豁免为 UserScoped 且不在只读视角放行清单里（只读视角的拒绝由 <c>AdminViewEndpointTests</c> 对全部写路由黑盒覆盖，
/// 冻结租户成员可调用由 <c>TenantFreezeEndpointTests</c> 的豁免清单覆盖）。
/// </summary>
public sealed class PasswordChangeApiTests
{
    private const string Path = "/api/v1/auth/password/change";
    private const string SessionToken = "password-change-session-token";
    private const string CurrentPassword = "Current-passw0rd";
    private const string NewPassword = "Brand-new-passw0rd";

    [Fact]
    public void ChangePasswordIsSessionOnlyFreezeExemptAsUserScopedAndNotReadableInTheAdminView()
    {
        var method = typeof(AuthController).GetMethod(nameof(AuthController.ChangePassword))!;
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal(TenantFreezeExemption.UserScoped, method.GetCustomAttribute<TenantFreezeExemptAttribute>()!.Reason);
        Assert.Null(method.GetCustomAttribute<AdminViewReadableAttribute>());
        Assert.Equal("password/change", method.GetCustomAttribute<HttpPostAttribute>()!.Template);
    }

    [Fact]
    public async Task WithoutASessionAnswers401AndNeverCallsTheStore()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.ChangeAsync(CurrentPassword, NewPassword))
            await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        using (var response = await host.ChangeAsync(CurrentPassword, NewPassword, cookie: $"{AuthController.CookieName}=forged"))
            await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        using (var response = await host.ChangeAsync(CurrentPassword, NewPassword, bearer: "forged"))
            await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        Assert.Empty(host.Store.Calls);
    }

    [Fact]
    public async Task CookieAndBearerSessionsBothChangeThePasswordKeepingTheSessionAndSettingNoCookie()
    {
        await using var host = await Host.StartAsync();
        host.Store.Handlers[nameof(IAccountPasswordStore.ChangeAsync)] = _ => Task.FromResult(PasswordChangeResult.Success);

        using (var response = await host.ChangeAsync(CurrentPassword, NewPassword, cookie: $"{AuthController.CookieName}={SessionToken}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        using (var response = await host.ChangeAsync(CurrentPassword, NewPassword, bearer: SessionToken))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Equal(2, host.Store.Count(nameof(IAccountPasswordStore.ChangeAsync)));
        foreach (var (_, args) in host.Store.Calls)
        {
            Assert.Equal(Host.UserId, (Guid)args[0]!);
            Assert.Equal(Host.SessionId, (Guid)args[1]!);
            Assert.Equal(new PasswordChangeRequest(CurrentPassword, NewPassword), args[2]);
        }
        // The session is neither re-issued nor rewritten (the sliding renewal stub returns no new expiry).
        Assert.DoesNotContain(host.Responses, response => response.Contains("Set-Cookie", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LockedAnswers429WithRetryAfterAndStoreErrorsKeepTheirCodes()
    {
        await using var host = await Host.StartAsync();
        host.Store.Handlers[nameof(IAccountPasswordStore.ChangeAsync)] = args => ((PasswordChangeRequest)args[2]!).CurrentPassword switch
        {
            "locked" => Task.FromResult(PasswordChangeResult.Locked(1234)),
            "wrong" => throw new CollectorStoreException(PasswordChangeRules.InvalidCurrentPasswordCode, "当前密码不正确。", 400),
            "same" => throw new CollectorStoreException(PasswordChangeRules.PasswordUnchangedCode, "新密码不能与当前密码相同。", 400),
            "short" => throw new CollectorStoreException("INVALID_PASSWORD", "密码长度必须为 8–128 个字符。", 400),
            "race" => throw new CollectorStoreException(PasswordChangeRules.ChangedConcurrentlyCode, "密码刚刚已被修改。", 409),
            "inactive" => throw new CollectorStoreException("AUTHENTICATION_REQUIRED", "请先登录。", 401),
            "schema" => throw new CollectorStoreException(PasswordResetRules.SelfServiceSchemaNotMigratedCode, "084", 503),
            _ => throw new InvalidOperationException("unexpected"),
        };
        using (var response = await host.ChangeAsync("locked", NewPassword, bearer: SessionToken))
        {
            await AssertErrorAsync(response, HttpStatusCode.TooManyRequests, PasswordChangeRules.RateLimitedCode);
            Assert.Equal("1234", response.Headers.GetValues("Retry-After").Single());
        }
        foreach (var (current, status, code) in new (string, HttpStatusCode, string)[]
                 {
                     ("wrong", HttpStatusCode.BadRequest, PasswordChangeRules.InvalidCurrentPasswordCode),
                     ("same", HttpStatusCode.BadRequest, PasswordChangeRules.PasswordUnchangedCode),
                     ("short", HttpStatusCode.BadRequest, "INVALID_PASSWORD"),
                     ("race", HttpStatusCode.Conflict, PasswordChangeRules.ChangedConcurrentlyCode),
                     ("inactive", HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED"),
                     ("schema", HttpStatusCode.ServiceUnavailable, PasswordResetRules.SelfServiceSchemaNotMigratedCode),
                 })
            using (var response = await host.ChangeAsync(current, NewPassword, bearer: SessionToken))
            {
                await AssertErrorAsync(response, status, code);
                Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            }
        // Neither password reaches the logs.
        foreach (var entry in host.Logs.Entries)
            Assert.DoesNotContain(NewPassword, entry.Message, StringComparison.Ordinal);
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"期望 {(int)status}，实际 {(int)response.StatusCode}：{text}");
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>进程内宿主：真实会话中间件 + 默认会话策略；身份存储与修改密码存储为桩。</summary>
    private sealed class Host : IAsyncDisposable
    {
        internal static readonly Guid UserId = Guid.NewGuid();
        internal static readonly Guid SessionId = Guid.NewGuid();

        private Host(WebApplication app, McpStoreProxy store, AuthLoginThrottleTests.CapturingLoggerProvider logs)
        {
            App = app;
            Store = store;
            Logs = logs;
            Client = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        }

        internal WebApplication App { get; }
        internal HttpClient Client { get; }
        internal McpStoreProxy Store { get; }
        internal AuthLoginThrottleTests.CapturingLoggerProvider Logs { get; }
        internal List<string> Responses { get; } = [];

        internal static async Task<Host> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(AuthController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var logs = new AuthLoginThrottleTests.CapturingLoggerProvider();
            builder.Logging.AddProvider(logs);

            var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult(
                (string)args[0]! == SessionToken
                    ? new AuthenticatedRequestContext(new AuthUserView(UserId, "owner@example.test", null, "active",
                        [new(Guid.NewGuid(), "Team", "owner", "active")]), SessionId, SessionToken)
                    : null);
            var (passwordStore, proxy) = McpStoreProxy.Create<IAccountPasswordStore>();

            builder.Services.AddSingleton(identityStore);
            builder.Services.AddSingleton(passwordStore);
            builder.Services.AddSingleton<ILoginThrottleStore>(new AuthLoginThrottleTests.InMemoryLoginThrottleStore(new LoginThrottleOptions()));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);

            var app = builder.Build();
            app.UseMiddleware<SessionAuthenticationMiddleware>();
            app.UseAuthorization();
            app.MapControllers().RequireJogeoaiSession();
            await app.StartAsync();
            return new Host(app, proxy, logs);
        }

        internal async Task<HttpResponseMessage> ChangeAsync(string currentPassword, string newPassword, string? cookie = null,
            string? bearer = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path)
            {
                Content = JsonContent.Create(new { currentPassword, newPassword }),
            };
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
            var response = await Client.SendAsync(request);
            Responses.Add(response.Headers.ToString());
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
