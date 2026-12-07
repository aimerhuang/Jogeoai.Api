using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

public sealed class AndroidWebForecastTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FourPhysicalDevicesTakeSevenChecksInTwoWaves()
    {
        var (forecast, site) = Pool(4);
        var planned = AndroidWebRouting.Plan(forecast, site, AndroidWebRouting.Codes, 1, new()).Values.SelectMany(x => x).ToArray();
        Assert.Equal(7, planned.Length);
        Assert.Equal(4, planned.Count(p => p.EstimatedStartUtc == Now));
        Assert.Equal(3, planned.Count(p => p.EstimatedStartUtc == Now.AddSeconds(280)));
        Assert.All(planned, p => Assert.Equal(p.EstimatedStartUtc.AddMinutes(30), p.QueueDeadlineUtc));
    }

    [Fact]
    public void SingleDeviceQualificationSerializesTwoQuestionsOnSevenSites()
    {
        var (forecast, site) = Pool(4);
        foreach (var p in AndroidWebRouting.Codes)
            forecast.Routes[(site, p)] = new("qualification", "[\"vm0\"]", new HashSet<string> { "vm0" });
        var plans = AndroidWebRouting.Plan(forecast, site, AndroidWebRouting.Codes, 2, new()).Values.SelectMany(x => x).OrderBy(x => x.EstimatedStartUtc).ToArray();
        Assert.Equal(14, plans.Length);
        for (var i = 0; i < 14; i++)
        {
            Assert.Equal(Now.AddSeconds(i * 280), plans[i].EstimatedStartUtc);
            Assert.Equal("[\"vm0\"]", plans[i].CandidateDevicesJson);
        }
    }

    [Fact]
    public void SharedAccountAndRollingQuotaOutliveDeviceAvailability()
    {
        var (f, s) = Pool(2);
        var account = f.Slots.First(b => b.Platform == "kimi").Account;
        f.Accounts[account] = new(600, 1, 20, false);
        f.Accounts[account].AddHistory(Now.AddMinutes(-10));
        var plans = AndroidWebRouting.Plan(f, s, ["kimi"], 2, new())["kimi"];
        Assert.Equal(Now.AddMinutes(50), plans[0].EstimatedStartUtc);
        Assert.Equal(Now.AddMinutes(110), plans[1].EstimatedStartUtc);
    }

    [Fact]
    public void DisconnectedPoolStillQueuesWithAFiniteDeadlineAndClosedRouteRejectsWholeRun()
    {
        var (f, s) = Pool(0);
        var plan = Assert.Single(AndroidWebRouting.Plan(f, s, ["ernie"], 1, new())["ernie"]);
        Assert.Equal(Now.AddMinutes(30), plan.QueueDeadlineUtc);
        f.Routes.Remove((s, "kimi"));
        Assert.Equal("WEB_ANDROID_ROUTE_UNAVAILABLE", Assert.Throws<CollectorStoreException>(() =>
            AndroidWebRouting.Plan(f, s, ["ernie", "kimi"], 1, new())).Code);
        Assert.Equal("WEB_ANDROID_RUN_LIMIT", Assert.Throws<CollectorStoreException>(() =>
            AndroidWebRouting.Plan(f, s, ["ernie"], 101, new())).Code);
    }

    [Fact]
    public void ShanghaiPlatformCapResetsAtSixteenUtcAndLongForecastRejects()
    {
        var (f, s) = Pool(1);
        f.Gates["ernie"] = new(0, int.MaxValue, 1, true);
        f.Gates["ernie"].AddHistory(Now.AddHours(-1));
        Assert.Equal(Now.Date.AddHours(16), f.Gates["ernie"].Next(Now));
        Assert.Equal("WEB_ANDROID_FORECAST_LIMIT", Assert.Throws<CollectorStoreException>(() =>
            AndroidWebRouting.Plan(f, s, ["ernie"], 1, new())).Code);
    }

    private static (AndroidWebForecast, Guid) Pool(int n)
    {
        var site = Guid.NewGuid();
        var f = new AndroidWebForecast(Now, new());
        foreach (var platform in AndroidWebRouting.Codes)
        {
            var account = Guid.NewGuid();
            f.Routes[(site, platform)] = new("pilot", null, null);
            f.Accounts[account] = new(0, 100, 100, false);
            f.Gates[platform] = new(0, int.MaxValue, 100, true);
            for (var i = 0; i < n; i++)
            {
                var device = $"vm{i}";
                f.Devices[("node", device)] = Now;
                f.Slots.Add(new(site, platform, "node", device, account, true, true, "ready"));
            }
        }
        return (f, site);
    }
}
