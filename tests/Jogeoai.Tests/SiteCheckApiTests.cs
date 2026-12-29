using System.Net;
using System.Net.Http.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

public sealed class SiteCheckApiTests : IAsyncLifetime, ISiteCheckService
{
    private WebApplication app = null!;
    private HttpClient client = null!;
    private CollectorStoreException? failure;

    private readonly SiteCheckView view = new(Guid.NewGuid(), "reading", 0, 0, 0, null, null);
    private string? client1;

    public Task<SiteCheckView> StartAsync(string? url, string? visitor, CancellationToken cancellationToken)
    {
        client1 = visitor;
        return failure is null ? Task.FromResult(view) : Task.FromException<SiteCheckView>(failure);
    }

    public Task<SiteCheckView?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(id == view.Id ? view with { Stage = "done" } : null);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ISiteCheckService>(this);
        builder.Services.AddControllers().AddApplicationPart(typeof(SiteCheckController).Assembly);
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddJogeoaiForwardedHeaders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1" }).Build());
        builder.Services.AddRateLimiter(options => { options.OnRejected = RateLimitRejection.WriteAsync; options.AddFreeCheckPolicies(); options.AddSiteCheckPolicy(); });
        app = builder.Build();
        app.UseJogeoaiForwardedHeaders();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }

    [Fact]
    public async Task VisitorsNeedNoSessionAndAnswersAreNotCached()
    {
        using var response = await Post("example.com", "203.0.113.1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(view.Id, (await response.Content.ReadFromJsonAsync<SiteCheckView>())!.Id);
        Assert.Equal("203.0.113.1", client1);
        using var progress = await client.GetAsync($"/api/v1/public/site-checks/{view.Id}");
        Assert.True(progress.Headers.CacheControl!.NoStore);
        Assert.Equal("done", (await progress.Content.ReadFromJsonAsync<SiteCheckView>())!.Stage);
        using var missing = await client.GetAsync($"/api/v1/public/site-checks/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("SITE_CHECK_NOT_FOUND", await missing.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("SITE_CHECK_DISABLED", 404)]
    [InlineData("INVALID_SITE_URL", 400)]
    [InlineData("SITE_CHECK_BUSY", 429)]
    public async Task FailuresKeepTheirCode(string code, int status)
    {
        failure = new CollectorStoreException(code, "提示", status);
        using var response = await Post("example.com", "203.0.113.2");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
        Assert.Equal(status == 429, response.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task EachVisitorHasALimit()
    {
        for (var index = 0; index < SiteCheckRateLimit.PerClient; index++)
            using (var allowed = await Post("example.com", "203.0.113.3")) Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var refused = await Post("example.com", "203.0.113.3");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        using var other = await Post("example.com", "203.0.113.4");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    private async Task<HttpResponseMessage> Post(string url, string ip)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/public/site-checks") { Content = JsonContent.Create(new { url }) };
        request.Headers.Add("X-Forwarded-For", ip);
        return await client.SendAsync(request);
    }
}
