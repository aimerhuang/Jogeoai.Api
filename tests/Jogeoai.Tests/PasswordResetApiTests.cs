using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Threading.RateLimiting;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 免登录的确认重置接口（<c>POST /api/v1/auth/password-reset/confirm</c>）不连数据库的契约（AC20）：在默认会话策略下免登录可达、
/// 按客户端 IP 走 <c>password-reset-confirm</c> 限流、响应带 <c>Cache-Control: no-store</c>、成功 204 且不写 Cookie、拒绝时只记
/// 原因与地址（日志里没有令牌、密码），以及 <see cref="PasswordResetStore"/> 在打开连接之前完成的校验。
/// </summary>
public sealed class PasswordResetApiTests
{
    private const string Path = "/api/v1/auth/password-reset/confirm";
    private const string GoodToken = "good-token-AbCdEf0123456789_-";
    private const string BadToken = "bad-token-ZyXwVu9876543210_-";
    private const string GoodPassword = "N3w-Pa55word!";
    private const string NeverConnected = "Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody;Connection Timeout=1";

    [Fact]
    public void ConfirmEndpointIsAnonymousRateLimitedAndNotCached()
    {
        var method = typeof(PasswordResetController).GetMethod(nameof(PasswordResetController.Confirm))!;
        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal("password-reset-confirm", method.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
        Assert.Equal("password-reset-confirm", PasswordResetController.RateLimitPolicy);
        var cache = typeof(PasswordResetController).GetCustomAttribute<ResponseCacheAttribute>()!;
        Assert.True(cache.NoStore);
        Assert.Equal(ResponseCacheLocation.None, cache.Location);
        // The admin controller must never be anonymous.
        Assert.Null(typeof(AdminUsersController).GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.All(typeof(AdminUsersController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            action => Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>()));

        // Program.cs registers the policy per client IP: 20 requests per 10 minutes.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var program = File.ReadAllText(System.IO.Path.Combine(directory.FullName, "src", "Jogeoai.Api", "Program.cs"));
        Assert.Contains("options.AddPolicy(\"password-reset-confirm\", context => PerClientIp(context, 20, TimeSpan.FromMinutes(10)));", program);
    }

    [Fact]
    public async Task ConfirmIsReachableWithoutASessionAndAnswers204WithoutACookieOrCache()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.ConfirmAsync(GoodToken, GoodPassword))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"), "确认重置不应写 Cookie（不自动登录）。");
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        var request = Assert.IsType<PasswordResetConfirmRequest>(Assert.Single(host.Store.Calls).Args[0]);
        Assert.Equal(new PasswordResetConfirmRequest(GoodToken, GoodPassword), request);

        // A stale or forged session cookie does not block the anonymous endpoint either.
        using (var response = await host.ConfirmAsync(GoodToken, GoodPassword, cookie: $"{AuthController.CookieName}=forged-session-token"))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }
    }

    [Fact]
    public async Task RejectionsKeepTheirCodeAreNotCachedAndLogNoSecret()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.ConfirmAsync(BadToken, GoodPassword, ip: "203.0.113.50"))
        {
            await AssertErrorAsync(response, HttpStatusCode.BadRequest, PasswordResetRules.TokenInvalidCode);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }
        using (var response = await host.ConfirmAsync(GoodToken, "short"))
            await AssertErrorAsync(response, HttpStatusCode.BadRequest, "INVALID_PASSWORD");
        using (var response = await host.ConfirmAsync("schema-missing", GoodPassword))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, PasswordResetRules.SchemaNotMigratedCode);
        using (var response = await host.ConfirmAsync("throttle-missing", GoodPassword))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, LoginThrottleRules.SchemaNotMigratedCode);

        // Exactly one rejection event (the invalid token), with the reason and the client address only.
        var rejected = Assert.Single(host.Logs.Entries, entry => entry.EventName == "PasswordResetRejected");
        Assert.Contains("reason=token_invalid", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("203.0.113.50", rejected.Message, StringComparison.Ordinal);
        foreach (var entry in host.Logs.Entries)
            foreach (var secret in new[] { BadToken, GoodToken, GoodPassword, "short", IdentityStore.TokenHash(BadToken), IdentityStore.TokenHash(GoodToken) })
                Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmIsRateLimitedPerClientIp()
    {
        await using var host = await Host.StartAsync();
        for (var i = 0; i < 20; i++)
            using (var response = await host.ConfirmAsync(BadToken, GoodPassword, ip: "198.51.100.77"))
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await host.ConfirmAsync(GoodToken, GoodPassword, ip: "198.51.100.77"))
        {
            await AssertErrorAsync(response, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
            Assert.True(int.Parse(response.Headers.GetValues("Retry-After").Single()) >= 1);
        }
        // Another client is not affected; the rejected request never reached the store.
        using (var response = await host.ConfirmAsync(GoodToken, GoodPassword, ip: "198.51.100.78"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(21, host.Store.Count(nameof(IPasswordResetStore.ConfirmAsync)));
    }

    [Fact]
    public async Task StoreRejectsBadInputBeforeConnectingAndWithoutSendingMail()
    {
        var mail = new RecordingMail();
        var store = new PasswordResetStore(new MySqlDatabase(NeverConnected), mail,
            Options.Create(new PasswordResetOptions { SiteUrl = "http://localhost:3000" }), TestAudit.Writer, TimeProvider.System);
        var actor = new AdminActor(Guid.NewGuid(), null, null);

        // Token checks first (no lookup happens), then the password rule; the token is never consumed by these.
        foreach (var token in new string?[] { null, "", new string('t', 129) })
            await AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => store.ConfirmAsync(new(token, GoodPassword)));
        foreach (var password in new string?[] { null, "", "1234567", new string('p', 129) })
            await AssertCodeAsync("INVALID_PASSWORD", 400, () => store.ConfirmAsync(new(new string('t', 128), password)));

        await AssertCodeAsync("INVALID_REASON", 400, () => store.RequestAsync(Guid.NewGuid(), new string('因', 501), actor));
        foreach (var siteUrl in new[] { null, "", "/reset", "https://example.test?x=1" })
        {
            var unconfigured = new PasswordResetStore(new MySqlDatabase(NeverConnected), mail,
                Options.Create(new PasswordResetOptions { SiteUrl = siteUrl }), TestAudit.Writer, TimeProvider.System);
            await AssertCodeAsync(PasswordResetRules.NotConfiguredCode, 503, () => unconfigured.RequestAsync(Guid.NewGuid(), null, actor));
        }
        Assert.Empty(mail.Sent);
    }

    private static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"期望 {(int)status}，实际 {(int)response.StatusCode}：{text}");
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class RecordingMail : IPasswordResetEmailSender
    {
        public List<string> Sent { get; } = [];

        public Task SendLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        {
            Sent.Add(link);
            return Task.CompletedTask;
        }
    }

    /// <summary>进程内宿主：真实会话中间件 + 默认会话策略 + 与 Program.cs 相同的限流策略；身份与重置存储为桩。</summary>
    private sealed class Host : IAsyncDisposable
    {
        private const string TestIpHeader = "X-Test-Remote-Ip";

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

        internal static async Task<Host> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(PasswordResetController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var logs = new AuthLoginThrottleTests.CapturingLoggerProvider();
            builder.Logging.AddProvider(logs);

            var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = _ => Task.FromResult<AuthenticatedRequestContext?>(null);
            var (resetStore, reset) = McpStoreProxy.Create<IPasswordResetStore>();
            reset.Handlers[nameof(IPasswordResetStore.ConfirmAsync)] = args =>
            {
                var request = (PasswordResetConfirmRequest)args[0]!;
                if (request.NewPassword is not { Length: >= 8 })
                    throw new CollectorStoreException("INVALID_PASSWORD", "密码长度必须为 8–128 个字符。", 400);
                return request.Token switch
                {
                    GoodToken => Task.CompletedTask,
                    "schema-missing" => throw new CollectorStoreException(PasswordResetRules.SchemaNotMigratedCode, "073", 503),
                    "throttle-missing" => throw new CollectorStoreException(LoginThrottleRules.SchemaNotMigratedCode, "045", 503),
                    _ => throw new CollectorStoreException(PasswordResetRules.TokenInvalidCode, "重置链接无效或已过期。", 400),
                };
            };

            builder.Services.AddSingleton(identityStore);
            builder.Services.AddSingleton(resetStore);
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddRateLimiter(options =>
            {
                options.OnRejected = RateLimitRejection.WriteAsync;
                // Same partition and numbers as Program.cs (asserted textually in ConfirmEndpointIsAnonymousRateLimitedAndNotCached).
                options.AddPolicy(PasswordResetController.RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
            });
            builder.Services.AddControllers().AddApplicationPart(typeof(PasswordResetController).Assembly);

            var app = builder.Build();
            app.Use((context, next) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[TestIpHeader].FirstOrDefault(), out var ip))
                    context.Connection.RemoteIpAddress = ip;
                return next(context);
            });
            app.UseMiddleware<SessionAuthenticationMiddleware>();
            app.UseRateLimiter();
            app.UseAuthorization();
            app.MapControllers().RequireJogeoaiSession();
            await app.StartAsync();
            return new Host(app, reset, logs);
        }

        internal async Task<HttpResponseMessage> ConfirmAsync(string token, string password, string? ip = null, string? cookie = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(new { token, newPassword = password }) };
            if (ip is not null) request.Headers.Add(TestIpHeader, ip);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
