using System.Net;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Configuration;

namespace Jogeoai.Tests;

public sealed class AppActivationApiTests
{
    private const string Route = "/internal/collector/app/activate";
    private const string Body = """{"code":"01234-56789-ABCDE","installationId":"installation-a-001"}""";

    [Fact]
    public async Task OnlyActivationAcceptsAnUnauthenticatedCollectorAndItsBodyIsBounded()
    {
        await using var host = await CollectorPreauthTestHost.StartAsync();
        host.AppPool.Handlers[nameof(IAppCollectorPoolStore.ActivateNodeAsync)] = _ =>
            Task.FromResult(new AppActivationResult("n", "终端", "new-token", 4, "2026-11-28T00:00:00.000Z"));
        using var ok = await host.PostAsync(Route, Body);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(ok.Headers.CacheControl?.NoStore);
        Assert.Contains("new-token", await ok.Content.ReadAsStringAsync());
        using var invalid = await host.PostAsync(Route, "{}");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("INVALID_REQUEST", await invalid.Content.ReadAsStringAsync());
        using var large = await host.PostAsync(Route, CollectorPreauthTestHost.Pad(Body, 4097));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        Assert.Empty(await large.Content.ReadAsByteArrayAsync());
        using var lease = await host.PostAsync("/internal/collector/app/leases", "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, lease.StatusCode);
        Assert.Equal(1, host.AppPool.Count(nameof(IAppCollectorPoolStore.ActivateNodeAsync)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestsAreAlwaysLimitedAndKnownAddressesHaveIndependentBuckets(bool known)
    {
        List<(string Key, string? Value)> settings = [(CollectorRateLimit.ActivationPermitKey, "1")];
        if (known) settings.Add(("ForwardedHeaders:KnownProxies:0", "127.0.0.1"));
        await using var host = await CollectorPreauthTestHost.StartAsync(settings.ToArray());
        using var initial = await host.PostAsync(Route, "{}", forwardedFor: "203.0.113.1");
        Assert.Equal(HttpStatusCode.BadRequest, initial.StatusCode);
        using var limited = await host.PostAsync(Route, "{}", forwardedFor: "203.0.113.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Contains("RATE_LIMITED", await limited.Content.ReadAsStringAsync());
        Assert.NotNull(limited.Headers.RetryAfter);
        using var other = await host.PostAsync(Route, "{}", forwardedFor: "203.0.113.2");
        Assert.Equal(known ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests, other.StatusCode);
    }

    [Fact]
    public async Task LimitDefaultsToTenAndInvalidLimitPreventsStartup()
    {
        Assert.Equal(10, CollectorRateLimit.ParseActivationPermitPerMinute(new ConfigurationBuilder().Build()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectorPreauthTestHost.StartAsync((CollectorRateLimit.ActivationPermitKey, "0")));
    }
}
