using System.Net;
using System.Net.Http.Headers;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

/// <summary>会话滑动续期：使用中的会话顺延过期时间，Cookie 会话同步刷新浏览器 Cookie。</summary>
public sealed class SessionRenewalTests
{
    private const string Token = "session-renewal-test-token";

    [Fact]
    public void RenewedExpiry_OnlyAfterAtLeastOneRenewalInterval()
    {
        var now = new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);
        var full = now.Add(IdentityStore.DefaultSessionLifetime);

        // 刚登录或一天内已续期：不改写。
        Assert.Null(IdentityStore.RenewedExpiry(full, now));
        Assert.Null(IdentityStore.RenewedExpiry(full - TimeSpan.FromHours(23), now));
        // 满一天：顺延到当前时间加完整有效期。
        Assert.Equal(full, IdentityStore.RenewedExpiry(full - IdentityStore.SessionRenewalInterval, now));
        // 临近过期（登录 29 天后仍在使用）：同样顺延，不会在操作中途失效。
        Assert.Equal(full, IdentityStore.RenewedExpiry(now.AddHours(2), now));
    }

    [Fact]
    public void ShouldTouch_WritesLastSeenAtAtMostOncePerInterval()
    {
        // 是否已满间隔由读取会话的 SQL 用数据库时钟判定（touchDue）；间隔为 60 秒。
        Assert.Equal(TimeSpan.FromSeconds(60), IdentityStore.SessionTouchInterval);
        Assert.True(IdentityStore.ShouldTouch(touchDue: true, renewing: false));
        // 间隔内的重复请求：不写。
        Assert.False(IdentityStore.ShouldTouch(touchDue: false, renewing: false));
        // 需要续期时总是写入，过期时间不会因节流丢失。
        Assert.True(IdentityStore.ShouldTouch(touchDue: false, renewing: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CookieSession_RefreshesCookieOnlyWhenRenewed(bool renewed)
    {
        var expires = new DateTimeOffset(2027, 1, 6, 2, 0, 0, TimeSpan.Zero);
        await using var app = await StartAsync(renewed ? expires : null);
        using var client = Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Add("Cookie", $"{AuthController.CookieName}={Token}");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        if (!renewed)
        {
            Assert.Empty(cookies);
            return;
        }
        var cookie = Assert.Single(cookies);
        Assert.StartsWith($"{AuthController.CookieName}={Token};", cookie);
        Assert.Contains("expires=Wed, 06 Jan 2027 02:00:00 GMT", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BearerSession_DoesNotWriteCookie()
    {
        await using var app = await StartAsync(DateTimeOffset.UtcNow.AddDays(30));
        using var client = Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    private static HttpClient Client(WebApplication app)
        => new(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };

    private static async Task<WebApplication> StartAsync(DateTimeOffset? renewedExpiresAt)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HealthController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var user = new AuthUserView(Guid.NewGuid(), "owner@example.test", null, "active",
            [new(Guid.NewGuid(), "Team", "owner", "active")]);
        var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
        identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult(
            (string)args[0]! == Token
                ? new AuthenticatedRequestContext(user, Guid.NewGuid(), Token, renewedExpiresAt)
                : null);

        builder.Services.AddSingleton(identityStore);
        builder.Services.AddSingleton<ILoginThrottleStore>(new AuthLoginThrottleTests.InMemoryLoginThrottleStore(new LoginThrottleOptions()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(HealthController).Assembly);

        var app = builder.Build();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseAuthorization();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        return app;
    }
}
