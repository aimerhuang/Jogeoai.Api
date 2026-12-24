using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 与现有路径的隔离（implement 4.3a / 4.7）：网页采集器的两种领取、预检和过期回收都看不到 App 任务；App 的截止处理不碰网页任务；
/// 同一轮里主计划的 API Run 与没有 App 的品牌完全相同。
/// </summary>
public sealed partial class AppCycleRunSqlTests
{
    // status | attempt_count | lease_version | lease_owner of the run's tasks, ordered by prompt creation.
    private static async Task<string[]> TaskStatesAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', t.status, t.attempt_count, t.lease_version, COALESCE(t.lease_owner, '-'))
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id JOIN prompts p ON p.id = c.prompt_id
                WHERE t.run_id = UUID_TO_BIN(@run) ORDER BY p.created_at, p.id;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    // 4.3a: a web collector can never lease, count or recover an App task — with the legacy lease, with the account-pool
    // lease and its eligibility probe, and in the expired-lease recovery — and still gets its web tasks. The App deadline
    // pass never touches a web task.
    [AppChannelMySqlFact]
    public Task WebLeasesEligibilityAndRecoveryNeverSeeAnAppTaskAndStillServeWebTasks() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "渠道隔离", "doubao");
        var first = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var second = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var appRun = (await RunSlotAsync(rig, await StartAsync(rig, site), 3)).RunId!.Value;
        string[] untouched = ["pending|0|0|-", "pending|0|0|-"];
        Assert.Equal(untouched, await TaskStatesAsync(cs, appRun));

        var web = new DomesticCollectorStore(rig.Database);
        var pool = new CollectorSessionPoolStore(rig.Database);
        CollectorLeaseCommand Lease(Guid? profile = null) => new(rig.Tenant, "web-node", CollectorRegion.Cn, ["doubao"], profile is null ? 5 : 1, 60, profile);

        // Legacy lease (no account registered): only App tasks exist for the platform, so there is nothing to lease.
        Assert.Empty(await web.LeaseAsync(Lease()));
        Assert.Equal(untouched, await TaskStatesAsync(cs, appRun));

        // With web tasks next to them the legacy lease returns exactly the web tasks.
        var webRun = (await web.CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, site, [first, second],
            [new CollectorPlatformSelection("doubao", "doubao.consumer_web")], $"web-isolation-{Guid.NewGuid():N}"))).RunId;
        var leased = await web.LeaseAsync(Lease());
        Assert.Equal(2, leased.Count);
        Assert.All(leased, task => Assert.Equal((webRun, "consumer_web", "doubao.consumer_web"), (task.RunId, task.Channel, task.PlatformEntryCode)));
        Assert.Empty(await web.LeaseAsync(Lease()));
        Assert.Equal(untouched, await TaskStatesAsync(cs, appRun));

        // Account-pool lease. The profile is inserted directly: registering it would write a health event, and that table
        // is append-only (it could not be cleaned up afterwards).
        var profile = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO collector_session_profiles (id, tenant_id, platform_code, region, label, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), 'doubao', 'cn', 'web-a', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", profile.ToString()), ("@tenant", rig.Tenant.ToString()));
        // Both web tasks are under a live lease; the two App tasks are pending and due. The profile is not blocked, yet it
        // has nothing to lease, and the retry hint is the web leases' expiry (about 60 s) — a pending App task would make
        // it the 30 s minimum.
        Assert.Empty(await web.LeaseAsync(Lease(profile)));
        var waiting = await pool.CheckEligibilityAsync(new CollectorEligibilityCommand(rig.Tenant, "web-node", CollectorRegion.Cn, profile, "doubao"));
        Assert.False(waiting.Eligible);
        Assert.Null(waiting.StopReason);
        Assert.InRange(waiting.RetryAfterSeconds, 50, 60);
        Assert.Equal(untouched, await TaskStatesAsync(cs, appRun));

        // Expired leases: the web tasks, and one App task made to look like an expired App lease (what phase 5 will
        // produce). The web recovery takes the two web tasks only and aggregates the web run only.
        await ExecAsync(cs, "UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE WHERE run_id = UUID_TO_BIN(@run);", ("@run", webRun.ToString()));
        await TaskOfAsync(cs, appRun, first, """
            t.status = 'leased', t.lease_owner = 'app-node', t.lease_version = 1, t.attempt_count = 1,
            t.lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE
            """);
        Assert.Equal(2, await web.RecoverExpiredTasksAsync());
        Assert.Equal(["retryable_failed|1|1|-", "retryable_failed|1|1|-"], await TaskStatesAsync(cs, webRun));
        Assert.Equal(["leased|1|1|app-node", "pending|0|0|-"], await TaskStatesAsync(cs, appRun));
        Assert.Equal("∅|∅", await RowAsync(cs, """
            SELECT t.last_error_code, t.last_error_message FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt);
            """, ("@run", appRun.ToString()), ("@prompt", first.ToString())));
        // The web run was aggregated from its tasks as before; the App run was not touched (still queued, no counters).
        Assert.Equal("failed|2|0|2|1|1", await RunAsync(cs, webRun));
        Assert.Equal("queued|2|0|0|0|0", await RunAsync(cs, appRun));
        Assert.Equal(0, await web.RecoverExpiredTasksAsync());

        // Now a web task is leasable again: the probe says so and the account-pool lease returns it, not an App task.
        Assert.True((await pool.CheckEligibilityAsync(new CollectorEligibilityCommand(rig.Tenant, "web-node", CollectorRegion.Cn, profile, "doubao"))).Eligible);
        var pooled = Assert.Single(await web.LeaseAsync(Lease(profile)));
        Assert.Equal((webRun, "consumer_web", (Guid?)profile), (pooled.RunId, pooled.Channel, pooled.SessionProfileId));
        Assert.Equal(["leased|1|1|app-node", "pending|0|0|-"], await TaskStatesAsync(cs, appRun));

        // The App deadline pass: the web tasks get a past deadline to prove the channel is what protects them. It takes
        // the two App tasks (one never leased, one with an expired lease) and leaves every web row as it is.
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = '2000-01-01 00:00:00' WHERE run_id = UUID_TO_BIN(@run);", ("@run", webRun.ToString()));
        var webTasks = await TaskStatesAsync(cs, webRun);
        var webChecks = await RowAsync(cs, "SELECT GROUP_CONCAT(status ORDER BY id), GROUP_CONCAT(COALESCE(error_code, '-') ORDER BY id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", webRun.ToString()));
        Assert.Equal(2, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal(webTasks, await TaskStatesAsync(cs, webRun));
        Assert.Equal("pending,pending|-,-", webChecks);
        Assert.Equal(webChecks, await RowAsync(cs, "SELECT GROUP_CONCAT(status ORDER BY id), GROUP_CONCAT(COALESCE(error_code, '-') ORDER BY id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", webRun.ToString())));
        Assert.Equal("failed|2|0|2|1|1", await RunAsync(cs, webRun));
        Assert.Equal("cancelled|2|0|0|1|1", await RunAsync(cs, appRun));
        Assert.Equal(2, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) AND status = 'cancelled' AND error_code = 'APP_NOT_COLLECTED_CAPACITY';",
            ("@run", appRun.ToString())));
        // No health event was written for the tenant (the append-only table must stay clean for the row-count check).
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));
    });
}
