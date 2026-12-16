using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

// 12-02-app-not-sent-retry-and-coverage R1: an attempt that certainly did not send (send_state = not_sent) does not use up the
// device's chance at the task, up to AppPoolRules.MaxNotSentAttemptsPerDevice of them. An attempt that sent, may have sent or
// was never resolved still keeps that device away for good. On 12-02 every attempt of 46 stuck tasks was not_sent on both
// devices, yet no device could lease them again.
public sealed partial class AppLeaseSqlTests
{
    [AppChannelMySqlFact]
    public Task ANotSentFailureLetsTheSameDeviceTakeTheTaskBackUpToTheCap() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "未发重领", 2, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
        Task<AppFailureResult> NotSent(Guid binding, AppLeasedTask task) => store.ReportFailureAsync(new AppFailureCommand(node, binding,
            AppFailureCode.DeviceOffline, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));

        var first = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[0], first.PromptId);
        // Not sent, three times in a row on the same device: each time A gets the same task back, under a new lease version,
        // and the check keeps its one reservation.
        for (var version = 1; version <= AppPoolRules.MaxNotSentAttemptsPerDevice; version++)
        {
            var again = version == 1 ? first : (await Lease(a)).Task!;
            Assert.Equal((first.Id, first.CheckId, version), (again.Id, again.CheckId, again.LeaseVersion));
            Assert.Equal(CollectorTaskDisposition.Requeued, (await NotSent(a, again)).TaskDisposition);
        }
        Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));

        // The cap is reached: A moves on to the next prompt, B (which never tried) takes the first task.
        var next = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[1], next.PromptId);
        await pool.FinishAsync(next.Id);
        var other = (await Lease(b)).Task!;
        Assert.Equal((first.Id, AppPoolRules.MaxNotSentAttemptsPerDevice + 1), (other.Id, other.LeaseVersion));
    });

    [AppChannelMySqlFact]
    public Task ExhaustedDevicesCloseOnlyAfterGraceWithNoOtherCandidate() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "设备耗尽", 1, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        var c = await pool.BindAsync(node, "AVD_C", "doubao");
        var first = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
        async Task AgeAsync()
        {
            await pool.ExecAsync("""
                UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 16 MINUTE WHERE id = UUID_TO_BIN(@id);
                UPDATE collector_app_device_attempts SET failed_at = UTC_TIMESTAMP(6) - INTERVAL 16 MINUTE
                WHERE task_id = UUID_TO_BIN(@id) AND failed_at IS NOT NULL;
                """, ("@id", first.Id.ToString()));
        }
        await store.ReportFailureAsync(new AppFailureCommand(node, a, AppFailureCode.CollectionTimeout,
            CollectorPhase.PostSend, new(first.Id, first.LeaseVersion), "sent", DateTimeOffset.UtcNow));
        for (var i = 0; i < AppPoolRules.MaxNotSentAttemptsPerDevice; i++)
        {
            await AgeAsync();
            Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync());
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, b, 120))).Task!;
            Assert.Equal(first.Id, task.Id);
            await store.ReportFailureAsync(new AppFailureCommand(node, b, AppFailureCode.ContractChanged,
                CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));
        }
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync());
        await AgeAsync();
        await pool.ExecAsync("UPDATE collector_app_bindings SET cooldown_until = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE id = UUID_TO_BIN(@id);", ("@id", c.ToString()));
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync()); // cooling is not exhaustion
        await pool.ExecAsync("""
            UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'challenge_required', stopped_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            """, ("@id", c.ToString()));
        Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync());
        Assert.StartsWith("terminal_failed|", await TaskAsync(pool.Cs, first.Id));
        Assert.StartsWith("released|", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_FAILED", await pool.RowAsync(
            "SELECT status, error_code FROM visibility_checks WHERE id = UUID_TO_BIN(@id);", ("@id", first.CheckId.ToString())));
    });

    [AppChannelMySqlFact]
    public Task ExhaustionUsesTheEffectiveRetryCapButNotTheTemporaryGap() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "未发间隔与上限", 1, "doubao");
        var binding = await pool.BindAsync(node, "AVD_A", "doubao");
        var options = AppSiteTargetsSqlTests.OpenFor(rig.Tenant);
        options.Value.RetryPolicy.Enabled = true;
        options.Value.RetryPolicy.NotSentGapSeconds = 3600;
        var store = new AppCollectorPoolStore(pool.Database, options);
        var app = new AppCollectionStore(pool.Database, options);
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
        await store.ReportFailureAsync(new AppFailureCommand(node, binding, AppFailureCode.AppCrashed,
            CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));
        await AgeNotSentAsync(pool, task.Id, 16 * 60);
        await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 16 MINUTE WHERE id = UUID_TO_BIN(@id);",
            ("@id", task.Id.ToString()));
        Assert.Equal(0, await app.ExpireOverdueTasksAsync()); // still in the gap, not exhausted
        options.Value.RetryPolicy.NotSentPerDevice = 1;
        Assert.Equal(1, await app.ExpireOverdueTasksAsync()); // same history, now at the configured cap
        Assert.StartsWith("released|", await AppCreditSqlTests.ItemAsync(pool, task.CheckId));
    });

    [AppChannelMySqlFact]
    public Task ExhaustionWaitsForGraceAndPreservesAnOfflineDeviceAndALiveLease() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "暂时离线", 1, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var first = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
        await store.ReportFailureAsync(new AppFailureCommand(node, a, AppFailureCode.AppCrashed,
            CollectorPhase.PostSend, new(first.Id, first.LeaseVersion), "unknown"));
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync()); // no device left, still in grace
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        await pool.ExecAsync("""
            UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 16 MINUTE WHERE id = UUID_TO_BIN(@task);
            UPDATE collector_app_device_attempts SET failed_at = UTC_TIMESTAMP(6) - INTERVAL 16 MINUTE WHERE task_id = UUID_TO_BIN(@task);
            UPDATE collector_app_bindings SET status='stopped', stop_reason='device_offline', stopped_at=UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@binding);
            """, ("@task", first.Id.ToString()), ("@binding", b.ToString()));
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync());
        Assert.True(await store.ResumeBindingAsync(b, null));
        var next = (await store.LeaseAsync(new AppLeaseCommand(node, b, 120))).Task!;
        Assert.Equal(first.Id, next.Id);
        Assert.Equal(0, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
    });

    [AppChannelMySqlFact]
    public Task AnAttemptThatMayHaveSentStillKeepsThatDeviceAway() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "可能已发", 2, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));

        var task = (await Lease(a)).Task!;
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(new AppFailureCommand(node, a,
            AppFailureCode.DeviceOffline, CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), "unknown"))).TaskDisposition);
        // An unknown send starts the device cooldown; move it past so that what keeps A away below is its attempt.
        await pool.ExecAsync("""
            UPDATE collector_app_device_attempts SET failed_at = failed_at - INTERVAL 101 SECOND, lease_until = lease_until - INTERVAL 101 SECOND
            WHERE task_id = UUID_TO_BIN(@id);
            """, ("@id", task.Id.ToString()));

        var next = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[1], next.PromptId);
        Assert.NotEqual(task.Id, next.Id);
        var taken = (await Lease(b)).Task!;
        Assert.Equal((task.Id, 2), (taken.Id, taken.LeaseVersion));
    });
}
