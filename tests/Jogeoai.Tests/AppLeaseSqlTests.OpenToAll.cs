using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// AppChannel:OpenToAllTenants（Trellis 12-15-new-user-monitoring-autostart，AC-6）：开关开启时，不在 Collector:AppTenantIds 名单里的租户的
/// App 任务能被领取、候选探测能看到、计入平台周需求；开关关闭时与名单模式完全相同（名单为空时什么都领不到）。
/// </summary>
public sealed partial class AppLeaseSqlTests
{
    private static IOptions<AppChannelOptions> AllTenants(bool open = true)
        => Options.Create(new AppChannelOptions { OpenToAllTenants = open, AutoApproveBindings = false });

    [AppChannelMySqlFact]
    public Task OpenToAllTenantsLeasesProbesAndCountsTheTasksOfATenantThatIsNotListed() => PoolAsync(async (pool, seedTenant) =>
    {
        // The cycle is created while the tenant is listed (the rig's own options); the pool stores below never list it.
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        var theirs = await CycleAsync(rig, "全开放", 1, "doubao");

        // Switch off, empty list: nothing to lease, nothing to probe, no demand — exactly the list mode.
        var closed = new AppCollectorPoolStore(pool.Database, AllTenants(open: false));
        AssertEmpty(await closed.LeaseAsync(new AppLeaseCommand(node, binding, 60)), AppLeaseEmptyReason.NoTask, 60, 60);
        Assert.Null(await new AppCandidateQuery(pool.Database, AllTenants(open: false)).ProbeAsync([node]));
        var closedDemand = (await new AppCapacityQuery(pool.Database, AllTenants(open: false)).GetPlatformCapacitiesAsync())
            .Single(capacity => capacity.Platform == "doubao").WeeklyDemand;

        // Switch on: the probe sees the task, the weekly demand counts the brand, the lease returns the task.
        var snapshot = await new AppCandidateQuery(pool.Database, AllTenants()).ProbeAsync([node]);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.PlatformTaskCounts["doubao"] >= 1);
        Assert.Contains(snapshot.Candidates, candidate => candidate.BindingId == binding);
        var openDemand = (await new AppCapacityQuery(pool.Database, AllTenants()).GetPlatformCapacitiesAsync())
            .Single(capacity => capacity.Platform == "doubao").WeeklyDemand;
        Assert.True(openDemand > closedDemand, $"{openDemand} > {closedDemand}");

        var leased = (await new AppCollectorPoolStore(pool.Database, AllTenants()).LeaseAsync(new AppLeaseCommand(node, binding, 60))).Task!;
        Assert.Equal((rig.Tenant, theirs.Run), (leased.TenantId, leased.RunId));
        await pool.FinishAsync(leased.Id);
    });
}
