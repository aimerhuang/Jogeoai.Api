using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

// 12-12-app-collector-wait-api §4: the failure retry budget (AppChannel:RetryPolicy, from migration 079). Every case builds a new
// store for each call where it matters, so that what is counted comes from the database and survives a restart. The switch-off
// variants show the rules before this task; the older cases in this class run with the switch off and are unchanged.
public sealed partial class AppLeaseSqlTests
{
    internal static AppCollectorPoolStore PolicyStore(Pool pool, Guid tenant, bool retryPolicy = true, ILogger<AppCollectorPoolStore>? logger = null)
    {
        var options = AppSiteTargetsSqlTests.OpenFor(tenant);
        options.Value.AutoApproveBindings = false;
        options.Value.RetryPolicy.Enabled = retryPolicy;
        return new AppCollectorPoolStore(pool.Database, options, logger: logger);
    }

    private static Task AgeNotSentAsync(Pool pool, Guid task, int seconds = 61)
        => pool.ExecAsync("UPDATE collector_app_device_attempts SET failed_at = failed_at - INTERVAL @s SECOND WHERE task_id = UUID_TO_BIN(@id);",
            ("@s", seconds), ("@id", task.ToString()));

    private static Task<long> EventCountAsync(Pool pool, string kind, Guid binding)
        => pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE event_kind = @kind AND binding_id = UUID_TO_BIN(@id);",
            ("@kind", kind), ("@id", binding.ToString()));

    [AppChannelMySqlFact]
    public Task WithTheRetryPolicyANotSentTaskComesBackToTheSameDeviceOnlyAfterFiveMinutesWithNoCap() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "未发预算", 2, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var b = await pool.BindAsync(node, "AVD_B", "doubao");
        Task<AppLeaseResult> Lease(Guid binding) => PolicyStore(pool, rig.Tenant).LeaseAsync(new AppLeaseCommand(node, binding, 120));
        Task<AppFailureResult> NotSent(Guid binding, AppLeasedTask task) => PolicyStore(pool, rig.Tenant).ReportFailureAsync(new AppFailureCommand(node, binding,
            AppFailureCode.AppCrashed, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));

        var first = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[0], first.PromptId);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await NotSent(a, first)).TaskDisposition);
        // Within five minutes A does not get it back (the 60-second policy gap is inside it): it takes the next prompt, and then nothing.
        var second = (await Lease(a)).Task!;
        Assert.Equal(cycle.Prompts[1], second.PromptId);
        await pool.FinishAsync(second.Id);
        AssertEmpty(await Lease(a), AppLeaseEmptyReason.NoTask, 60, 60);
        await AgeNotSentAsync(pool, first.Id);
        AssertEmpty(await Lease(a), AppLeaseEmptyReason.NoTask, 60, 60);
        // After five minutes A tries again, and again: the old cap of two is gone.
        for (var version = 2; version <= 3; version++)
        {
            await pool.AgeTaskAttemptsAsync(first.Id);
            var again = (await Lease(a)).Task!;
            Assert.Equal((first.Id, version), (again.Id, again.LeaseVersion));
            Assert.Equal(CollectorTaskDisposition.Requeued, (await NotSent(a, again)).TaskDisposition);
        }
        AssertEmpty(await Lease(a), AppLeaseEmptyReason.NoTask, 60, 60);
        // Another device takes it at once; the check keeps its one reservation.
        var other = (await Lease(b)).Task!;
        Assert.Equal((first.Id, 4), (other.Id, other.LeaseVersion));
        Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
    });

    // Three pre-send contract changes in a row on one binding pause it for 15 minutes; the one trial after the pause fails again
    // and the binding stops for a review, which an ok report does not lift and an operator does. A repeated receipt is stale and
    // counts nothing; every call uses a new store (a restart) and the count is still there.
    [AppChannelMySqlFact]
    public Task WithTheRetryPolicyContractChangesPauseThenStopTheBindingUntilAnOperatorResumesIt() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "契约连续", 6, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        async Task<AppLeasedTask> Lease() => (await PolicyStore(pool, rig.Tenant).LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
        Task<AppFailureResult> Contract(AppLeasedTask task) => PolicyStore(pool, rig.Tenant).ReportFailureAsync(new AppFailureCommand(node, a,
            AppFailureCode.ContractChanged, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent", Detail: AppFailureDetail.RequiredViewMissing));

        var t1 = await Lease();
        Assert.Equal(Result(null, CollectorTaskDisposition.Requeued), await Contract(t1));
        Assert.Equal(Result(null, CollectorTaskDisposition.Stale), await Contract(t1));
        Assert.Equal(Result(null, CollectorTaskDisposition.Requeued), await Contract(await Lease()));
        Assert.Equal("active|-|0|0", await pool.BindingAsync(a));
        Assert.Equal(0, await EventCountAsync(pool, "contract_paused", a));

        var third = await Contract(await Lease());
        Assert.Equal((AppBindingStatus.Active, (AppBindingStopReason?)null, CollectorTaskDisposition.Requeued),
            (third.BindingStatus, third.StopReason, third.TaskDisposition));
        Assert.InRange(third.CooldownUntil!.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.Equal(1, await EventCountAsync(pool, "contract_paused", a));
        Assert.Equal(AppLeaseEmptyReason.BindingCooldown, (await PolicyStore(pool, rig.Tenant).LeaseAsync(new AppLeaseCommand(node, a, 120))).Reason);

        // The pause ends; the one trial fails again: stopped for a review.
        await pool.ExecAsync("UPDATE collector_app_bindings SET cooldown_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);",
            ("@id", a.ToString()));
        var stopped = await Contract(await Lease());
        Assert.Equal((AppBindingStatus.Stopped, AppBindingStopReason.ContractChanged), (stopped.BindingStatus, stopped.StopReason));
        Assert.StartsWith("stopped|contract_changed|1|", await pool.BindingAsync(a));
        Assert.Equal(1, await EventCountAsync(pool, "contract_review_required", a));
        // The failure detail is kept on each attempt.
        Assert.Equal(4, await pool.CountAsync("""
            SELECT COUNT(*) FROM collector_app_device_attempts
            WHERE binding_id = UUID_TO_BIN(@id) AND failure_phase = 'pre_send' AND failure_detail = 'required_view_missing';
            """, ("@id", a.ToString())));

        // An ok report does not lift it while the policy is on; a stricter reason still replaces it.
        var label = await pool.RowAsync("SELECT account_label FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);", ("@id", a.ToString()));
        AppBindingReport Health(string health) => new("AVD_A", "doubao", label, "pkg.doubao", "1.0", "1.0", "15", health);
        foreach (var health in new[] { "ok", "device_offline", "ok" })
        {
            var reported = Assert.Single((await PolicyStore(pool, rig.Tenant).ReportBindingsAsync(new AppBindingReportCommand(node, "rev", [Health(health)]))).Bindings);
            Assert.Equal((AppBindingStatus.Stopped, AppBindingStopReason.ContractChanged), (reported.Status, reported.StopReason));
        }

        // The operator resumes it: the streak starts over, so the next contract change does not stop it at once.
        Assert.True(await PolicyStore(pool, rig.Tenant).ResumeBindingAsync(a, Guid.NewGuid()));
        Assert.Equal(Result(null, CollectorTaskDisposition.Requeued), await Contract(await Lease()));
        Assert.Equal("active|-|0|0", await pool.BindingAsync(a));
    });

    // A longer cooldown already running (for example a rate limit to the end of the day) is not shortened by the pause.
    [AppChannelMySqlFact]
    public Task WithTheRetryPolicyAPauseNeverShortensALongerCooldown() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "冷却不缩短", 3, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var store = PolicyStore(pool, rig.Tenant);
        async Task<AppFailureResult> LeaseAndFail()
        {
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
            return await store.ReportFailureAsync(new AppFailureCommand(node, a, AppFailureCode.ContractChanged, CollectorPhase.PreSend,
                new(task.Id, task.LeaseVersion), "not_sent"));
        }
        await LeaseAndFail();
        await LeaseAndFail();
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
        await pool.ExecAsync("UPDATE collector_app_bindings SET cooldown_until = UTC_TIMESTAMP(6) + INTERVAL 5 HOUR WHERE id = UUID_TO_BIN(@id);",
            ("@id", a.ToString()));
        var result = await store.ReportFailureAsync(new AppFailureCommand(node, a, AppFailureCode.ContractChanged, CollectorPhase.PreSend,
            new(task.Id, task.LeaseVersion), "not_sent"));
        Assert.True(result.CooldownUntil > DateTimeOffset.UtcNow.AddHours(4));
        Assert.Equal(1, await EventCountAsync(pool, "contract_paused", a));
    });

    // The fourth pre-send contract change of one task, on four devices, parks the task until its deadline; the deadline pass
    // closes it as "tried but failed" and gives the reserved credits back. Several devices of one platform log one warning.
    [AppChannelMySqlFact]
    public Task WithTheRetryPolicyATaskStopsAfterFourContractChangesAndClosesAtItsDeadline() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "任务预算", 1, "deepseek");
        var log = new ListLogger<AppCollectorPoolStore>();
        Guid? taskId = null;
        AppLeasedTask? leased = null;
        for (var i = 1; i <= 4; i++)
        {
            var binding = await pool.BindAsync(node, $"AVD_{i}", "deepseek");
            var store = PolicyStore(pool, rig.Tenant, logger: log);
            leased = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            taskId ??= leased.Id;
            Assert.Equal((taskId.Value, i), (leased.Id, leased.LeaseVersion));
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(new AppFailureCommand(node, binding, AppFailureCode.ContractChanged,
                CollectorPhase.PreSend, new(leased.Id, leased.LeaseVersion), "not_sent"))).TaskDisposition);
            Assert.Equal(i == 4 ? "contract_retry_paused" : "-", (await TaskAsync(pool.Cs, taskId.Value)).Split('|')[^1]);
        }
        Assert.Equal("retryable_failed|4|-|4|4|contract_changed|contract_retry_paused", await TaskAsync(pool.Cs, taskId!.Value));
        Assert.Equal("1", await pool.RowAsync("SELECT next_attempt_at = deadline_at FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", taskId.Value.ToString())));
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE event_kind = 'task_contract_retry_paused' AND task_id = UUID_TO_BIN(@id);",
            ("@id", taskId.Value.ToString())));
        Assert.Single(log.Warnings, message => message.Contains("deepseek", StringComparison.Ordinal));

        // A fifth device finds nothing; a lease on another platform does not clear the parked reason.
        var fifth = await pool.BindAsync(node, "AVD_5", "deepseek");
        AssertEmpty(await PolicyStore(pool, rig.Tenant).LeaseAsync(new AppLeaseCommand(node, fifth, 120)), AppLeaseEmptyReason.NoTask, 60, 60);
        Assert.EndsWith("|contract_retry_paused", await TaskAsync(pool.Cs, taskId.Value));

        // The deadline comes: not collected as failed, the reservation released.
        await pool.ExecAsync("""
            UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND
            WHERE id = UUID_TO_BIN(@id);
            """, ("@id", taskId.Value.ToString()));
        Assert.True(await new AppCollectionStore(pool.Database).ExpireOverdueTasksAsync() >= 1);
        Assert.Equal("cancelled|APP_NOT_COLLECTED_FAILED", await pool.RowAsync("SELECT status, error_code FROM visibility_checks WHERE id = UUID_TO_BIN(@id);",
            ("@id", leased!.CheckId.ToString())));
        Assert.Equal("released|10.000|0|1", await AppCreditSqlTests.ItemAsync(pool, leased.CheckId));
    });

    // Switch off (079 applied): the rules before this task. Contract changes never pause or stop a binding, a task is never parked,
    // and a not_sent task comes back after the device and cross-device delays, with no cap.
    [AppChannelMySqlFact]
    public Task WithoutTheRetryPolicyContractChangesNeitherPauseTheBindingNorParkTheTask() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "开关关闭", 1, "doubao");
        var a = await pool.BindAsync(node, "AVD_A", "doubao");
        var store = PolicyStore(pool, rig.Tenant, retryPolicy: false);
        Guid? taskId = null;
        for (var version = 1; version <= 3; version++)
        {
            if (taskId is { } aged) await pool.AgeTaskAttemptsAsync(aged);
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
            taskId ??= task.Id;
            Assert.Equal((taskId.Value, version), (task.Id, task.LeaseVersion));
            Assert.Equal(Result(null, CollectorTaskDisposition.Requeued), await store.ReportFailureAsync(new AppFailureCommand(node, a,
                AppFailureCode.ContractChanged, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent")));
        }
        Assert.Equal("active|-|0|0", await pool.BindingAsync(a));
        for (var i = 2; i <= 3; i++)
        {
            if (i == 3) await pool.EndTaskBackoffAsync(taskId!.Value);
            var binding = await pool.BindAsync(node, $"AVD_{i}", "doubao");
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            await store.ReportFailureAsync(new AppFailureCommand(node, binding, AppFailureCode.ContractChanged, CollectorPhase.PreSend,
                new(task.Id, task.LeaseVersion), "not_sent"));
        }
        Assert.Equal("retryable_failed|5|-|5|5|contract_changed|-", await TaskAsync(pool.Cs, taskId!.Value));
        Assert.Equal(0, await pool.CountAsync("""
            SELECT COUNT(*) FROM collector_app_events WHERE event_kind IN ('contract_paused', 'contract_review_required', 'task_contract_retry_paused')
              AND node_id = @node;
            """, ("@node", node)));
        var sixth = await pool.BindAsync(node, "AVD_6", "doubao");
        await pool.EndTaskBackoffAsync(taskId.Value);
        var sixthTask = (await store.LeaseAsync(new AppLeaseCommand(node, sixth, 120))).Task!;
        Assert.Equal((taskId.Value, 6), (sixthTask.Id, sixthTask.LeaseVersion));
    });

    // failure-detail-v1: the two new codes are handled like collection_timeout and kept as they are; the detail is stored on the
    // attempt and read back by the operator's attempt view. (A task created before 093: with a citation rule, citation_incomplete is final.)
    [AppChannelMySqlFact]
    public Task NewFailureCodesAreHandledLikeATimeoutAndTheDetailIsStoredAndReadable() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await AppCreditSqlTests.WithoutCitationRuleAsync(pool, (await CycleAsync(rig, "失败细因", 1, "doubao")).Run);
        var store = pool.Store(rig.Tenant);
        Guid? taskId = null;
        var version = 0;
        foreach (var (code, detail) in new[] { (AppFailureCode.CitationIncomplete, AppFailureDetail.CitationListPartial), (AppFailureCode.RecordingFailed, AppFailureDetail.Other) })
        {
            var binding = await pool.BindAsync(node, $"AVD_{++version}", "doubao");
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            taskId ??= task.Id;
            Assert.Equal(Result(null, CollectorTaskDisposition.Requeued), await store.ReportFailureAsync(new AppFailureCommand(node, binding, code,
                CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), "sent", DateTimeOffset.UtcNow, detail)));
            Assert.Equal($"retryable_failed|{version}|-|{version}|{version}|{AppContractNames.ToStorage(code)}|-", await TaskAsync(pool.Cs, task.Id));
            Assert.Equal(AppContractNames.ToStorage(code), await pool.RowAsync("""
                SELECT error_code FROM collector_attempts WHERE collector_task_id = UUID_TO_BIN(@id) AND lease_version = @v AND event_kind = 'failed';
                """, ("@id", task.Id.ToString()), ("@v", task.LeaseVersion)));
        }
        var view = await store.GetTaskAttemptsAsync(taskId!.Value);
        Assert.Equal([("citation_incomplete", "citation_list_partial"), ("recording_failed", "other")],
            view.Attempts.Select(attempt => (attempt.FailureCode!, attempt.FailureDetail!)));
    });

    internal sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) lock (Warnings) Warnings.Add(formatter(state, exception));
        }
    }
}
