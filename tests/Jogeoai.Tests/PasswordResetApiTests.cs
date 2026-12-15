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
/// 免登录的申请重置邮件接口（<c>POST /api/v1/auth/password-reset/request</c>，084）不连数据库的契约：匿名可达、按 IP 走
/// <c>password-reset-request</c> 限流、已注册与未注册邮箱的状态码 / 响应体 / 响应头逐字节一致、只做与账号无关的检查（400 / 503）、
/// 队列已满仍 202、后台服务逐条调用 Store；以及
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

    private const string RequestPath = "/api/v1/auth/password-reset/request";

    [Fact]
    public void RequestEndpointIsAnonymousRateLimitedAndNotCached()
    {
        var method = typeof(PasswordResetController).GetMethod(nameof(PasswordResetController.RequestSelfService))!;
        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal("password-reset-request", method.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
        Assert.Equal("password-reset-request", PasswordResetController.RequestRateLimitPolicy);

        // Program.cs: per client IP, 10 requests per 10 minutes; the queue and its consumer are API-only.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var program = File.ReadAllText(System.IO.Path.Combine(directory.FullName, "src", "Jogeoai.Api", "Program.cs"));
        Assert.Contains("options.AddPolicy(\"password-reset-request\", context => PerClientIp(context, 10, TimeSpan.FromMinutes(10)));", program);
        Assert.Contains("builder.Services.AddHostedService<PasswordResetSelfRequestService>();", program);
        var worker = File.ReadAllText(System.IO.Path.Combine(directory.FullName, "src", "Jogeoai.Worker", "Program.cs"));
        Assert.DoesNotContain("PasswordResetSelfRequest", worker, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnownAndUnknownEmailsGetByteIdenticalResponsesAndOnlyEnqueueTheNormalizedEmail()
    {
        await using var host = await Host.StartAsync();
        var bodies = new List<string>();
        var headers = new List<string>();
        foreach (var email in new[] { "Known.User@Example.test", "nobody-here@example.test", "disabled@example.test" })
        {
            using var response = await host.RequestResetAsync(JsonSerializer.Serialize(new { email }));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            bodies.Add(await response.Content.ReadAsStringAsync());
            headers.Add(string.Join("\n", response.Headers.Concat(response.Content.Headers)
                .Where(header => header.Key != "Date")
                .OrderBy(header => header.Key, StringComparer.Ordinal)
                .Select(header => $"{header.Key}: {string.Join(",", header.Value)}")));
        }
        Assert.Equal("{\"resendAfterSeconds\":60}", bodies[0]);
        Assert.All(bodies, body => Assert.Equal(bodies[0], body));
        Assert.All(headers, header => Assert.Equal(headers[0], header));

        // The request never touches the store; the background consumer receives the normalized address.
        Assert.Empty(host.Store.Calls);
        Assert.Equal(["known.user@example.test", "nobody-here@example.test", "disabled@example.test"],
            host.Drain().Select(item => item.NormalizedEmail));
        foreach (var entry in host.Logs.Entries)
            foreach (var secret in new[] { "known.user", "nobody-here", "disabled@" })
                Assert.DoesNotContain(secret, entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AccountIndependentChecksAnswer400Or503AndEnqueueNothing()
    {
        await using var host = await Host.StartAsync();
        foreach (var body in new[] { "{}", "{\"email\":\"\"}", "{\"email\":\"not-an-email\"}", "{\"email\":\"a@b\"}" })
            using (var response = await host.RequestResetAsync(body))
                await AssertErrorAsync(response, HttpStatusCode.BadRequest, "INVALID_EMAIL");

        host.ResetOptions.SiteUrl = null;
        using (var response = await host.RequestResetAsync("{\"email\":\"user@example.test\"}"))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, PasswordResetRules.NotConfiguredCode);
        host.ResetOptions.SiteUrl = "http://localhost:3000";

        host.Mail.Configured = false;
        using (var response = await host.RequestResetAsync("{\"email\":\"user@example.test\"}"))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, "EMAIL_NOT_CONFIGURED");
        host.Mail.Configured = true;

        host.Schema.Migrated = false;
        using (var response = await host.RequestResetAsync("{\"email\":\"user@example.test\"}"))
        {
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, PasswordResetRules.SelfServiceSchemaNotMigratedCode);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        }
        host.Schema.Migrated = true;

        Assert.Empty(host.Drain());
        Assert.Empty(host.Store.Calls);
        using (var response = await host.RequestResetAsync("{\"email\":\"user@example.test\"}"))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single(host.Drain());
    }

    [Fact]
    public async Task RequestIsRateLimitedPerClientIpAndAFullQueueStillAnswers202()
    {
        await using var host = await Host.StartAsync();
        for (var i = 0; i < 10; i++)
            using (var response = await host.RequestResetAsync($"{{\"email\":\"user{i}@example.test\"}}", ip: "198.51.100.90"))
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using (var response = await host.RequestResetAsync("{\"email\":\"user@example.test\"}", ip: "198.51.100.90"))
        {
            await AssertErrorAsync(response, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
            Assert.True(int.Parse(response.Headers.GetValues("Retry-After").Single()) >= 1);
        }
        Assert.Equal(10, host.Drain().Count);

        // Fill the queue (no consumer runs in this host): the next request still gets the same 202 and a warning without the email.
        for (var i = 0; i < PasswordResetSelfRequestQueue.Capacity; i++)
            Assert.True(host.Queue.TryEnqueue(new PasswordResetSelfRequestItem($"filler{i}@example.test", DateTimeOffset.UtcNow)));
        using (var response = await host.RequestResetAsync("{\"email\":\"overflow-user@example.test\"}", ip: "198.51.100.91"))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal("{\"resendAfterSeconds\":60}", await response.Content.ReadAsStringAsync());
        }
        var dropped = Assert.Single(host.Logs.Entries, entry => entry.EventName == "PasswordResetSelfRequest");
        Assert.Contains("outcome=Dropped", dropped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow-user", dropped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Drain(), item => item.NormalizedEmail == "overflow-user@example.test");
    }

    [Fact]
    public async Task BackgroundServiceHandsEveryRequestToTheStoreInOrderAndSurvivesFailures()
    {
        var queue = new PasswordResetSelfRequestQueue();
        var (store, proxy) = McpStoreProxy.Create<IPasswordResetStore>();
        var handled = new System.Collections.Concurrent.ConcurrentQueue<string>();
        proxy.Handlers[nameof(IPasswordResetStore.RequestSelfServiceAsync)] = args =>
        {
            var email = (string)args[0]!;
            handled.Enqueue(email);
            if (email.StartsWith("boom", StringComparison.Ordinal)) throw new InvalidOperationException("store failure");
            return Task.FromResult(PasswordResetSelfRequestOutcome.Sent);
        };
        var logs = new AuthLoginThrottleTests.CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var service = new PasswordResetSelfRequestService(queue, store, factory.CreateLogger<PasswordResetSelfRequestService>());
        await service.StartAsync(CancellationToken.None);
        foreach (var email in new[] { "first@example.test", "boom-secret@example.test", "third@example.test" })
            Assert.True(queue.TryEnqueue(new PasswordResetSelfRequestItem(email, DateTimeOffset.UtcNow)));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (handled.Count < 3 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(["first@example.test", "boom-secret@example.test", "third@example.test"], handled);
        var failure = Assert.Single(logs.Entries, entry => entry.EventName == "PasswordResetSelfRequest");
        Assert.Contains("InvalidOperationException", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("boom-secret", failure.Message, StringComparison.Ordinal);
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

        public void EnsureConfigured() { }

        public Task SendSelfServiceLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => SendLinkAsync(email, link, expiresAt, cancellationToken);

        public Task SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default)
        {
            Sent.Add("changed");
            return Task.CompletedTask;
        }
    }

    /// <summary>发信配置检查可切换的邮件替身（申请接口只调用 <see cref="IPasswordResetEmailSender.EnsureConfigured"/>）。</summary>
    private sealed class SwitchableMail : IPasswordResetEmailSender
    {
        public bool Configured { get; set; } = true;

        public void EnsureConfigured()
        {
            if (!Configured) throw new CollectorStoreException("EMAIL_NOT_CONFIGURED", "邮件服务尚未配置。", 503);
        }

        public Task SendLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("申请接口不应同步发信。");

        public Task SendSelfServiceLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("申请接口不应同步发信。");

        public Task SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("申请接口不应同步发信。");
    }

    /// <summary>迁移 084 探测替身。</summary>
    internal sealed class SwitchableSchema : IPasswordSelfServiceSchema
    {
        public bool Migrated { get; set; } = true;

        public int Probes;

        public Task<bool> IsMigratedAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Probes);
            return Task.FromResult(Migrated);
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
        internal PasswordResetOptions ResetOptions => App.Services.GetRequiredService<IOptions<PasswordResetOptions>>().Value;
        internal SwitchableMail Mail => (SwitchableMail)App.Services.GetRequiredService<IPasswordResetEmailSender>();
        internal SwitchableSchema Schema => (SwitchableSchema)App.Services.GetRequiredService<IPasswordSelfServiceSchema>();
        internal PasswordResetSelfRequestQueue Queue => App.Services.GetRequiredService<PasswordResetSelfRequestQueue>();

        /// <summary>取出（并清空）队列里的全部申请；测试宿主不注册后台服务，申请只会留在队列里。</summary>
        internal List<PasswordResetSelfRequestItem> Drain()
        {
            var items = new List<PasswordResetSelfRequestItem>();
            var reader = typeof(PasswordResetSelfRequestQueue).GetProperty("Reader", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Queue) as System.Threading.Channels.ChannelReader<PasswordResetSelfRequestItem>;
            while (reader!.TryRead(out var item)) items.Add(item);
            return items;
        }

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
            builder.Services.AddSingleton(Options.Create(new PasswordResetOptions { SiteUrl = "http://localhost:3000" }));
            builder.Services.AddSingleton<IPasswordResetEmailSender>(new SwitchableMail());
            builder.Services.AddSingleton<IPasswordSelfServiceSchema>(new SwitchableSchema());
            builder.Services.AddSingleton<PasswordResetSelfRequestQueue>();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddRateLimiter(options =>
            {
                options.OnRejected = RateLimitRejection.WriteAsync;
                // Same partition and numbers as Program.cs (asserted textually in ConfirmEndpointIsAnonymousRateLimitedAndNotCached).
                options.AddPolicy(PasswordResetController.RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
                options.AddPolicy(PasswordResetController.RequestRateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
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

        internal async Task<HttpResponseMessage> RequestResetAsync(string? body, string? ip = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RequestPath);
            if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            if (ip is not null) request.Headers.Add(TestIpHeader, ip);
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
