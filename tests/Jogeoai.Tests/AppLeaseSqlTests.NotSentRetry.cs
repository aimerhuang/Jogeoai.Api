using Jogeoai.Domain;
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
