using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

public sealed class FreeCheckApiTests : IAsyncLifetime
{
    private const string Route = "/api/v1/public/visibility-checks";
    private readonly string token = FreeCheckDefinition.NewToken();
    private readonly Guid user = Guid.NewGuid();
    private WebApplication app = null!;
    private HttpClient client = null!;
    private McpStoreProxy store = null!, reports = null!;
    private static readonly FreeCheckInput Input = new("小禾", "书桌", "松林");

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var (orders, spy) = McpStoreProxy.Create<IFreeCheckStore>();
        var (service, reportSpy) = McpStoreProxy.Create<IFreeCheckReportService>();
        (store, reports) = (spy, reportSpy);
        var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
        identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult((string?)args[0] == "test-session"
            ? new AuthenticatedRequestContext(new(user, "a@example.test", null, "active", []), Guid.NewGuid(), "test-session") : null);
        builder.Services.AddSingleton(orders);
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton(identityStore);
        builder.Services.AddControllers().AddApplicationPart(typeof(FreeCheckController).Assembly);
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddJogeoaiForwardedHeaders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1" }).Build());
        builder.Services.AddRateLimiter(options => { options.OnRejected = RateLimitRejection.WriteAsync; options.AddFreeCheckPolicies(); });
        app = builder.Build();
        app.Use((ctx, next) =>
        {
            if (ctx.Request.Headers.ContainsKey("Test-Direct")) ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.100");
            return next(ctx);
        });
        app.UseJogeoaiForwardedHeaders();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }

    [Fact]
    public async Task AvailabilityAndInvalidInput()
    {
        store.Handlers[nameof(IFreeCheckStore.AvailabilityAsync)] = _ => Task.FromResult(new FreeCheckAvailability(false, "FREE_CHECK_DISABLED", [], 3, 0));
        var gate = await client.GetFromJsonAsync<FreeCheckAvailability>(Route + "/availability");
        Assert.False(gate!.Available);
        Assert.Equal("FREE_CHECK_DISABLED", gate.ReasonCode);
        using var response = await client.PostAsJsonAsync(Route, Input with { Category = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("INVALID_FREE_CHECK_REQUEST", error.GetProperty("code").GetString());
        Assert.Equal("category", error.GetProperty("details").GetProperty("field").GetString());
        Assert.Equal(0, store.Count(nameof(IFreeCheckStore.CreateAsync)));
    }

    [Fact]
    public async Task ClaimRequiresRealSessionEvenWithDevelopmentHeader()
    {
        var url = $"{Route}/{token}/claim";
        store.Handlers[nameof(IFreeCheckStore.ClaimAsync)] = _ => Task.CompletedTask;
        client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString());
        using var guest = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-session");
        using var member = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.NoContent, member.StatusCode);
        Assert.Equal(user, Assert.Single(store.Calls).Args[1]);
    }

    [Theory]
    [InlineData("FREE_CHECK_DISABLED", 503)]
    [InlineData("FREE_CHECK_SCHEMA_NOT_MIGRATED", 503)]
    [InlineData("FREE_CHECK_UNAVAILABLE", 503)]
    [InlineData("FREE_CHECK_IP_LIMIT", 429)]
    [InlineData("FREE_CHECK_DAILY_LIMIT", 429)]
    public async Task CreatePropagatesCodeAndRetryAfter(string code, int status)
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => throw (status == 429
            ? new FreeCheckLimitException(code, "名额已满", 123) : new CollectorStoreException(code, "暂不可用", status));
        using var response = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        if (status == 429) Assert.Equal(TimeSpan.FromSeconds(123), response.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task ReportUsesServerSideIdentityAndProtectsInvalidAndExpiredLinks()
    {
        var report = new FreeCheckReportView(new(0, 0, 1), [new(0, "kimi", "Kimi", "done", false, null, false, 1,
            "公开摘要", "锁定全文", [new("https://example.test/private", "example.test", null, 1)], [])], null, [], false, 0, 0);
        var ready = false;
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = args =>
        {
            var unlocked = (bool)args[1]!;
            return Task.FromResult(new FreeCheckResult(ready ? "ready" : "generating", "小禾", "书桌", "松林", ["问题"], 1, 3,
                unlocked, !ready ? null : unlocked ? report : report.ForGuest()));
        };
        using var bad = await client.GetAsync(Route + "/bad");
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Empty(reports.Calls);
        var path = Route + "/" + token;
        var pending = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("report").ValueKind);
        ready = true;
        var guest = (await client.GetFromJsonAsync<FreeCheckResult>(path))!;
        Assert.False(guest.Unlocked);
        Assert.Null(guest.Report!.Matrix.Single().Citations);
        Assert.Null(guest.Report.Matrix.Single().Answer);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-session");
        var member = (await client.GetFromJsonAsync<FreeCheckResult>(path))!;
        Assert.True(member.Unlocked);
        Assert.Equal("锁定全文", member.Report!.Matrix.Single().Answer);
        Assert.Equal("https://example.test/private", member.Report.Matrix.Single().Citations!.Single().Url);
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = _ => throw new CollectorStoreException("FREE_CHECK_EXPIRED", "报告已过期", 410);
        using var expired = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
    }

    [Fact]
    public async Task OnlyForwardedClientsHaveMinuteQuotaAndNormalizedIp()
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => Task.FromResult(new FreeCheckCreated(token, 3, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)));
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "::ffff:192.0.2.9");
        for (var i = 0; i < 5; i++)
        {
            using var accepted = await client.PostAsJsonAsync(Route, Input);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
        Assert.All(store.Calls, call => Assert.Equal("192.0.2.9", call.Args[1]));
        using var limited = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        client.DefaultRequestHeaders.Add("Test-Direct", "1");
        using var direct = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.Created, direct.StatusCode);
        Assert.Null(store.Calls.Last().Args[1]);
    }

    [Fact]
    public async Task SourcesWithoutATrustedAddressShareOneWiderMinuteQuota()
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => Task.FromResult(new FreeCheckCreated(token, 3, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)));
        // Not sent by a trusted proxy: the address is unknown, so a spoofed header must not open a bucket of its own.
        client.DefaultRequestHeaders.Add("Test-Direct", "1");
        for (var i = 0; i < FreeCheckRateLimit.CreateShared; i++)
        {
            client.DefaultRequestHeaders.Remove("X-Forwarded-For");
            client.DefaultRequestHeaders.Add("X-Forwarded-For", $"198.51.100.{i + 1}");
            using var accepted = await client.PostAsJsonAsync(Route, Input);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
        Assert.All(store.Calls, call => Assert.Null(call.Args[1]));
        using var limited = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        // Reads are counted separately from creation.
        using var availability = await client.GetAsync($"{Route}/availability");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, availability.StatusCode);
    }
}
