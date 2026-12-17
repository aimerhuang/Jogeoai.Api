using Jogeoai.Domain;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

// 2026-12-15 (replaces 12-02-app-not-sent-retry-and-coverage R1): a device that tried a task — whether it certainly did not send,
// may have sent, or sent — may take the same task again AppPoolRules.SameTaskRetrySeconds (5 minutes) after its last attempt
// could have sent the question, with no cap. Before, a sending attempt kept the device away for good and not_sent attempts were
// capped at three, so a task could stay queued once every usable device had tried it, and a one-click backfill would not
// recreate it because it was still queued.
public sealed partial class AppLeaseSqlTests
{
    [AppChannelMySqlFact]
    public Task ANotSentFailureLetsTheSameDeviceTakeTheTaskBackAfterFiveMinutesWithNoCap() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "未发重领", 2, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
        Task<AppFailureResult> NotSent(Guid binding, AppLeasedTask task) => store.ReportFailureAsync(new AppFailureCommand(node, binding,
            AppFailureCode.DeviceOffline, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));

        var first = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[0], first.PromptId);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await NotSent(a, first)).TaskDisposition);
        // Within five minutes A does not get it back: it takes the next prompt, and then nothing.
        var next = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[1], next.PromptId);
        await pool.FinishAsync(next.Id);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await Lease(a)).Reason);
        await pool.AgeTaskAttemptsAsync(first.Id, AppPoolRules.SameTaskRetrySeconds - 10);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await Lease(a)).Reason);

        // Once the device and task delays have both elapsed, A takes it again (more than the old cap of three);
        // the check keeps its one reservation.
        for (var version = 2; version <= 5; version++)
        {
            await pool.AgeTaskAttemptsAsync(first.Id);
            if (version >= 5) await pool.EndTaskBackoffAsync(first.Id);
            var again = (await Lease(a)).Task!;
            Assert.Equal((first.Id, first.CheckId, version), (again.Id, again.CheckId, again.LeaseVersion));
            Assert.Equal(CollectorTaskDisposition.Requeued, (await NotSent(a, again)).TaskDisposition);
        }
        Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
    });

    [AppChannelMySqlFact]
    public Task AnAttemptThatMayHaveSentKeepsThatDeviceAwayForFiveMinutesOnly() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "可能已发", 2, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
        Task<AppFailureResult> Unknown(Guid binding, AppLeasedTask task) => store.ReportFailureAsync(new AppFailureCommand(node, binding,
            AppFailureCode.DeviceOffline, CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), "unknown"));

        var task = (await Lease(a)).Task!;
        Assert.Equal(CollectorTaskDisposition.Requeued, (await Unknown(a, task)).TaskDisposition);
        // An unknown send starts the device cooldown; move it past so that what keeps A away below is its attempt.
        await pool.AgeTaskAttemptsAsync(task.Id, AppPoolRules.DeviceCooldownSeconds + 1);

        var next = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[1], next.PromptId);
        Assert.NotEqual(task.Id, next.Id);
        await pool.FinishAsync(next.Id);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await Lease(a)).Reason);

        // Another device may take it at once; it may have sent too, so after five minutes both have tried it and A asks again.
        var taken = (await Lease(b)).Task!;
        Assert.Equal((task.Id, 2), (taken.Id, taken.LeaseVersion));
        Assert.Equal(CollectorTaskDisposition.Requeued, (await Unknown(b, taken)).TaskDisposition);
        await pool.AgeTaskAttemptsAsync(task.Id);
        var again = (await Lease(a)).Task!;
        Assert.Equal((task.Id, 3), (again.Id, again.LeaseVersion));
    });
}
