using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// App 采集的回答模式：派单、失败、结果、积分与运营开关（12-12-app-answer-mode-deep，design 2.5 / 2.6 / 2.7；隔离库须已执行 075）。
/// 平台开关是全局行：每个用例在 finally 里把全部开关复位为 0。开关全关、没有深度目标时的行为由本类与 AppCreditSqlTests 的其余用例覆盖
/// （它们在同一个已执行 075 的库上断言与引入本功能之前相同的金额、预留与原因）。
/// </summary>
public sealed partial class AppLeaseSqlTests
{
    private static SiteTargetWrite Fast(string engine) => new("app_collector", engine, "app", "CN", "zh-CN", true, null, MonitoringFrequency.Weekly);

    private static SiteTargetWrite Deep(string engine) => Fast(engine) with { AnswerMode = AnswerMode.Deep };

    /// <summary>
    /// 一个品牌的一轮周期 Run：先打开 <paramref name="switchedOn"/> 的平台开关（保存深度目标需要），再保存目标、生成任务，截止时点改到 6 天之后。
    /// 任务要求的模式由真实的生成路径写入（AppCycleRunSqlTests.AnswerMode 覆盖了三种情况）。
    /// </summary>
    private static async Task<(Guid Site, Guid Run, Guid[] Prompts)> ModeCycleAsync(Rig rig, string name, int prompts, string[] switchedOn,
        params SiteTargetWrite[] targets)
    {
        if (switchedOn.Length > 0) await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(rig.Cs, true, switchedOn);
        var site = await SeedAppBrandAsync(rig, name, targets);
        var ids = new Guid[prompts];
        for (var i = 0; i < prompts; i++) ids[i] = await SeedPromptAsync(rig.Cs, site, $"{name}：第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        var run = (await RunSlotAsync(rig, await StartAsync(rig, site), 3)).RunId!.Value;
        // Lease-time reservation (instant and backfill slots): the regular slot's upfront reservation is taken back first.
        await ReleaseUpfrontAsync(rig.Cs, run);
        await ExecAsync(rig.Cs, "UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 6 DAY WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", run.ToString()));
        return (site, run, ids);
    }

    /// <summary>上报一条健康的绑定（可声明回答模式切换），并由运营批准；账号代号按节点、设备、平台固定，重复上报是同一个绑定。</summary>
    private static async Task<Guid> BindModesAsync(Pool pool, string node, string device, string platform, bool capable)
    {
        var store = pool.Store();
        var binding = Assert.Single((await ReportModesAsync(store, node, device, platform, capable ? true : null)).Bindings).BindingId;
        if (await pool.CountAsync("SELECT COUNT(*) FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id) AND approved_at IS NULL;",
                ("@id", binding.ToString())) == 1)
            Assert.True(await store.ResumeBindingAsync(binding, null));
        return binding;
    }

    private static Task<AppBindingReportResult> ReportModesAsync(AppCollectorPoolStore store, string node, string device, string platform, bool? capable)
        => store.ReportBindingsAsync(new AppBindingReportCommand(node, "test-rev",
            [new AppBindingReport(device, platform, $"{platform}-{node}-{device}", $"pkg.{platform}", "1.0", "1.0", "15", "ok", capable)]));

    // Active bindings the capacity view counts on a platform.
    private static async Task<int> CapacityBindingsAsync(Pool pool, string platform)
        => (await new AppCapacityQuery(pool.Database).GetPlatformCapacitiesAsync()).Single(item => item.Platform == platform).ActiveBindings;

    // Rows collector_attempts holds for the task, by event kind: "leased:2,failed:1".
    private static Task<string> AttemptKindsAsync(Pool pool, Guid task)
        => pool.RowAsync("""
            SELECT COALESCE(GROUP_CONCAT(CONCAT(event_kind, ':', n) ORDER BY event_kind SEPARATOR ','), '-')
            FROM (SELECT event_kind, COUNT(*) n FROM collector_attempts WHERE collector_task_id = UUID_TO_BIN(@id) GROUP BY event_kind) k;
            """, ("@id", task.ToString()));

    [AppChannelMySqlFact]
    public Task TheBindingReportRecordsTheAnswerModeCapabilityOnEveryReport() => PoolAsync(async (pool, _) =>
    {
        var (node, _) = await pool.NodeAsync("mac");
        var store = pool.Store();
        Task<string> Capability() => pool.RowAsync("SELECT CAST(answer_mode_control AS SIGNED) FROM collector_app_bindings WHERE node_id = @node;", ("@node", node));

        // A new binding that declares it; then each report sets it again: absent and false both put it back to 0.
        var binding = Assert.Single((await ReportModesAsync(store, node, "AVD_A", "doubao", true)).Bindings);
        Assert.Equal("1", await Capability());
        foreach (var (capable, stored) in new (bool?, string)[] { (null, "0"), (true, "1"), (false, "0"), (true, "1"), (null, "0") })
        {
            var again = Assert.Single((await ReportModesAsync(store, node, "AVD_A", "doubao", capable)).Bindings);
            Assert.Equal(binding.BindingId, again.BindingId);
            Assert.Equal(stored, await Capability());
        }
        // A binding of an older collector never declares it.
        Assert.Single((await store.ReportBindingsAsync(new AppBindingReportCommand(node, "test-rev",
            [new AppBindingReport("AVD_B", "kimi", $"kimi-{node}", "pkg.kimi", "1.0", "1.0", "15", "ok")]))).Bindings);
        Assert.Equal("0", await pool.RowAsync(
            "SELECT CAST(answer_mode_control AS SIGNED) FROM collector_app_bindings WHERE node_id = @node AND platform_code = 'kimi';", ("@node", node)));
    });

    // design 2.5 / AC8: a task with a required mode is a candidate only for a binding that declared the mode switch on a platform
    // whose switch is on. An incapable binding gets nothing from that platform (and, while no usable binding can take the task,
    // the task carries binding_stopped), but it leases as before on a platform whose switch is off.
    [AppChannelMySqlFact]
    public Task ATaskWithARequiredModeGoesOnlyToACapableBindingOnASwitchedOnPlatform() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            var (doubaoBefore, kimiBefore) = (await CapacityBindingsAsync(pool, "doubao"), await CapacityBindingsAsync(pool, "kimi"));
            var cycle = await ModeCycleAsync(rig, "深度派单", 1, ["doubao"], Deep("doubao"), Fast("kimi"));
            Assert.Equal(["doubao|deep|deep", "kimi|fast|-"], await ModesAsync(pool.Cs, cycle.Run));
            var doubaoTask = await TaskOfAsync(pool.Cs, cycle.Run, cycle.Prompts[0], "doubao");
            var (node, _) = await pool.NodeAsync("mac");
            var plainDoubao = await BindModesAsync(pool, node, "AVD_A", "doubao", capable: false);
            var plainKimi = await BindModesAsync(pool, node, "AVD_B", "kimi", capable: false);
            Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));

            // Capacity on a switched-on platform counts only the capable bindings; on kimi every binding counts.
            Assert.Equal((doubaoBefore, kimiBefore + 1), (await CapacityBindingsAsync(pool, "doubao"), await CapacityBindingsAsync(pool, "kimi")));

            // The incapable doubao binding: nothing, and no credit is touched; no usable binding could take the task.
            var none = await Lease(plainDoubao);
            Assert.Equal((null, AppLeaseEmptyReason.NoTask), (none.Task, none.Reason));
            Assert.Equal($"pending|0|-|0|0|-|{AppTaskBlockReasons.BindingStopped}", await TaskAsync(pool.Cs, doubaoTask));
            Assert.Equal("1000.000|0.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            // The same kind of binding leases as before on the platform whose switch is off: the task carries no mode.
            var kimi = (await Lease(plainKimi)).Task!;
            Assert.Equal(("kimi", (AnswerMode?)null), (kimi.PlatformCode, kimi.AnswerMode));
            Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, kimi.CheckId));

            // A capable binding on doubao takes the deep task; the response says deep, the block reason is gone.
            var capable = await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            Assert.Equal(doubaoBefore + 1, await CapacityBindingsAsync(pool, "doubao"));
            var deep = (await Lease(capable)).Task!;
            Assert.Equal((doubaoTask, (AnswerMode?)AnswerMode.Deep), (deep.Id, deep.AnswerMode));
            Assert.Equal($"leased|1|{node}|1|0|-|-", await TaskAsync(pool.Cs, doubaoTask));
            Assert.Equal("held|15.000|0|0", await AppCreditSqlTests.ItemAsync(pool, deep.CheckId));
            Assert.Equal("975.000|25.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));

            // The capable binding reports again without the capability (an older collector after a downgrade): it counts no more.
            await ReportModesAsync(pool.Store(), node, "AVD_C", "doubao", null);
            Assert.Equal(doubaoBefore, await CapacityBindingsAsync(pool, "doubao"));
            // With the switch off every doubao binding counts again.
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(pool.Cs, false, "doubao");
            Assert.Equal(doubaoBefore + 2, await CapacityBindingsAsync(pool, "doubao"));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.5: a deep task that no binding can take (here the platform switch went off after it was generated: deep is never
    // downgraded) ends at its deadline through the existing pass, as APP_NOT_COLLECTED_BINDING, and nothing was reserved.
    [AppChannelMySqlFact]
    public Task ADeepTaskNoBindingCanTakeEndsAsNotCollectedBinding() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            var cycle = await ModeCycleAsync(rig, "深度不可领", 1, ["doubao"], Deep("doubao"));
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(pool.Cs, false, "doubao");
            var task = await TaskOfAsync(pool.Cs, cycle.Run, cycle.Prompts[0], "doubao");
            var (node, _) = await pool.NodeAsync("mac");
            // Even a binding that declared the mode switch gets nothing while the platform switch is off.
            var binding = await BindModesAsync(pool, node, "AVD_A", "doubao", capable: true);
            var none = await store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
            Assert.Equal((null, AppLeaseEmptyReason.NoTask), (none.Task, none.Reason));
            Assert.Equal($"pending|0|-|0|0|-|{AppTaskBlockReasons.BindingStopped}", await TaskAsync(pool.Cs, task));
            // A second request leaves the reason as it is (it is not cleared and written back on every lease).
            var stamped = await pool.RowAsync("SELECT DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f') FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));
            await store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
            Assert.Equal(stamped, await pool.RowAsync("SELECT DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f') FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString())));

            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));
            Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
            Assert.Equal($"cancelled|{AppNotCollectedCodes.Binding}|deep", await pool.RowAsync("""
                SELECT c.status, c.error_code, c.answer_mode FROM visibility_checks c JOIN collector_tasks t ON t.check_id = c.id WHERE t.id = UUID_TO_BIN(@id);
                """, ("@id", task.ToString())));
            Assert.Equal("0|0|0", await AppCreditSqlTests.CreditRowsAsync(pool, rig.Tenant));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.5 / AC5: answer_mode_unconfirmed only before the send; the binding stays as it is, the task is requeued, nothing is
    // captured, and it counts as a not-sent attempt of that device (the same device takes it again five minutes later; another
    // device may take it at once).
    [AppChannelMySqlFact]
    public Task AnUnconfirmedAnswerModeRequeuesWithoutChargingAndCountsAsANotSentAttempt() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            var cycle = await ModeCycleAsync(rig, "未确认模式", 1, ["doubao"], Deep("doubao"));
            var (node, _) = await pool.NodeAsync("mac");
            var c = await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            var d = await BindModesAsync(pool, node, "AVD_D", "doubao", capable: true);
            // The 24h activity of the alerts and the daily report (failure reports are counted from collector_attempts).
            var alerts = new AppAlertQuery(pool.Database, new AppCapacityQuery(pool.Database));
            async Task<long> FailuresAsync() => (await alerts.GetAlertsAsync()).ActivityLast24Hours.Single(item => item is { PlatformCode: "doubao", Channel: "app" }).Failures;
            var failuresBefore = await FailuresAsync();
            Task<AppLeaseResult> Lease(Guid binding) => store.LeaseAsync(new AppLeaseCommand(node, binding, 120));
            Task<AppFailureResult> Unconfirmed(Guid binding, AppLeasedTask task, CollectorPhase phase = CollectorPhase.PreSend, string? sendState = null)
                => store.ReportFailureAsync(new AppFailureCommand(node, binding, AppFailureCode.AnswerModeUnconfirmed, phase,
                    new CollectorReportedTask(task.Id, task.LeaseVersion), sendState));

            var first = (await Lease(c)).Task!;
            Assert.Equal(AnswerMode.Deep, first.AnswerMode);
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            // After the send it is not this failure: refused, nothing changes.
            foreach (var (phase, state) in new[] { (CollectorPhase.PostSend, (string?)"unknown"), (CollectorPhase.PostSend, null) })
            {
                var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => Unconfirmed(c, first, phase, state));
                Assert.Equal(("INVALID_FAILURE", 400), Code(refused));
            }
            Assert.Equal($"leased|1|{node}|1|0|-|-", await TaskAsync(pool.Cs, first.Id));

            for (var version = 1; version <= 3; version++)
            {
                if (version > 1) await pool.AgeTaskAttemptsAsync(first.Id);
                var again = version == 1 ? first : (await Lease(c)).Task!;
                Assert.Equal((first.Id, version, (AnswerMode?)AnswerMode.Deep), (again.Id, again.LeaseVersion, again.AnswerMode));
                // The collector sends not_sent; an absent send state of this code is recorded as not sent as well.
                var result = await Unconfirmed(c, again, sendState: version == 2 ? null : "not_sent");
                Assert.Equal((AppBindingStatus.Active, (AppBindingStopReason?)null, (CollectorTaskDisposition?)CollectorTaskDisposition.Requeued,
                    (DateTimeOffset?)null), (result.BindingStatus, result.StopReason, result.TaskDisposition, result.CooldownUntil));
                Assert.Equal($"retryable_failed|{version}|-|{version}|{version}|answer_mode_unconfirmed|-", await TaskAsync(pool.Cs, first.Id));
            }
            Assert.Equal("active|-|0|0", await pool.BindingAsync(c));
            Assert.Equal("not_sent|answer_mode_unconfirmed|3", await pool.RowAsync("""
                SELECT MIN(send_state), MIN(failure_code), COUNT(*) FROM collector_app_device_attempts
                WHERE task_id = UUID_TO_BIN(@id) AND failure_code IS NOT NULL;
                """, ("@id", first.Id.ToString())));
            // Each report wrote its collector_attempts failure row (075 widened the CHECK), so the 24h failure figure of the alerts
            // and the daily report counts them like any other failure.
            Assert.Equal("failed:3,leased:3", await AttemptKindsAsync(pool, first.Id));
            Assert.Equal("answer_mode_unconfirmed|3", await pool.RowAsync("""
                SELECT MIN(error_code), COUNT(*) FROM collector_attempts
                WHERE collector_task_id = UUID_TO_BIN(@id) AND event_kind = 'failed' AND app_binding_id = UUID_TO_BIN(@binding);
                """, ("@id", first.Id.ToString()), ("@binding", c.ToString())));
            Assert.Equal(failuresBefore + 3, await FailuresAsync());
            var reported = await pool.LastEventAsync("failure_reported", c);
            Assert.Equal("answer_mode_unconfirmed|pre_send|requeued", string.Join("|", new[] { "failureCode", "phase", "taskDisposition" }
                .Select(member => reported.GetProperty(member).GetString())));
            // Nothing captured: the one reservation of 15 is still held.
            Assert.Equal("held|15.000|0|0", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));

            // Within five minutes of its last try C does not get it back; D (which never tried) takes the task.
            Assert.Equal(AppLeaseEmptyReason.NoTask, (await Lease(c)).Reason);
            var other = (await Lease(d)).Task!;
            Assert.Equal((first.Id, 4, (AnswerMode?)AnswerMode.Deep), (other.Id, other.LeaseVersion, other.AnswerMode));
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.5 / 2.6: a result for a task with a required mode is taken only with that confirmed mode. A missing or different one
    // is refused like an echo (nothing written, nothing settled); the matching one settles the check's own 15, and the run's
    // reservation reads captured although its items do not cost the base unit price. A task without a mode ignores the field.
    [AppChannelMySqlFact]
    public Task AResultIsTakenOnlyWithTheTasksConfirmedModeAndADeepOneSettlesFifteen() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            var cycle = await ModeCycleAsync(rig, "确认模式", 1, ["doubao"], Deep("doubao"), Fast("kimi"));
            var (node, _) = await pool.NodeAsync("mac");
            var c = await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            var k = await BindModesAsync(pool, node, "AVD_K", "kimi", capable: false);
            var deep = (await store.LeaseAsync(new AppLeaseCommand(node, c, 120))).Task!;
            Assert.Equal(AnswerMode.Deep, deep.AnswerMode);
            // The run's estimate is the sum of its checks' prices: doubao deep 15 + kimi fast 10; unit_price stays 10.
            Assert.Equal("25.000|15.000|0.000|0.000|held|10.000|0|0", await AppCreditSqlTests.ReservationAsync(pool, cycle.Run));

            var result = AppCreditSqlTests.Result(node, deep) with { DeviceId = "AVD_C" };
            foreach (var confirmed in new AnswerMode?[] { null, AnswerMode.Fast })
            {
                var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.SubmitResultAsync(result with { ConfirmedAnswerMode = confirmed }));
                Assert.Equal((AppResultRules.AnswerModeMismatchCode, 400), Code(refused));
            }
            Assert.Equal($"leased|1|{node}|1|0|-|-", await TaskAsync(pool.Cs, deep.Id));
            // Nothing was written: the check is still open, no submission, no answer, no attempt row for a result.
            Assert.Equal("1|0|0|leased:1", await pool.RowAsync("""
                SELECT c.status IN ('pending', 'running'), c.answer IS NOT NULL,
                       (SELECT COUNT(*) FROM collector_result_submissions s WHERE s.collector_task_id = UUID_TO_BIN(@task))
                FROM visibility_checks c WHERE c.id = UUID_TO_BIN(@check);
                """, ("@task", deep.Id.ToString()), ("@check", deep.CheckId.ToString())) + "|" + await AttemptKindsAsync(pool, deep.Id));
            Assert.Equal("held|15.000|0|0", await AppCreditSqlTests.ItemAsync(pool, deep.CheckId));
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));

            Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Accepted, deep.CheckId),
                await store.SubmitResultAsync(result with { ConfirmedAnswerMode = AnswerMode.Deep }));
            Assert.Equal("captured|15.000|1|0", await AppCreditSqlTests.ItemAsync(pool, deep.CheckId));
            Assert.Equal("985.000|0.000|15.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            Assert.Equal("succeeded|deep", await pool.RowAsync("SELECT status, answer_mode FROM visibility_checks WHERE id = UUID_TO_BIN(@id);",
                ("@id", deep.CheckId.ToString())));

            // kimi's task carries no mode: the confirmed mode is ignored, the check settles the base 10.
            var fast = (await store.LeaseAsync(new AppLeaseCommand(node, k, 120))).Task!;
            Assert.Null(fast.AnswerMode);
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(AppCreditSqlTests.Result(node, fast, "result-key-0002")
                with { DeviceId = "AVD_K", ConfirmedAnswerMode = AnswerMode.Deep })).Disposition);
            Assert.Equal("captured|10.000|1|0", await AppCreditSqlTests.ItemAsync(pool, fast.CheckId));
            Assert.Equal("975.000|0.000|25.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            // Every item captured: the reservation is captured (15 + 10 is not 2 × the unit price, the count decides).
            Assert.Equal("25.000|0.000|25.000|0.000|captured|10.000|1|1", await AppCreditSqlTests.ReservationAsync(pool, cycle.Run));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.6 / AC6: a deep check reserves 15 and gives back 15 when its task ends without a result, by a terminal failure or
    // at the deadline.
    [AppChannelMySqlFact]
    public Task ADeepCheckReservesFifteenAndReleasesFifteen() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            var cycle = await ModeCycleAsync(rig, "深度释放", 2, ["doubao"], Deep("doubao"));
            var (node, _) = await pool.NodeAsync("mac");
            var c = await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            var d = await BindModesAsync(pool, node, "AVD_D", "doubao", capable: true);

            var first = (await store.LeaseAsync(new AppLeaseCommand(node, c, 120))).Task!;
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            Assert.Equal([$"reserve|-15.000|985.000|{AppCreditReservations.ReserveReason}|{AppCreditReservations.ReserveReferencePrefix}{first.CheckId}|1"],
                await AppCreditSqlTests.LedgerAsync(pool, first.CheckId));
            // Two deep checks in the run: 2 × 15.
            Assert.Equal("30.000|15.000|0.000|0.000|held|10.000|0|0", await AppCreditSqlTests.ReservationAsync(pool, cycle.Run));
            // A rate limit closes the task: the 15 come back.
            Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(new AppFailureCommand(node, c, AppFailureCode.RateLimited,
                CollectorPhase.PreSend, new CollectorReportedTask(first.Id, first.LeaseVersion), "not_sent"))).TaskDisposition);
            Assert.Equal("released|15.000|0|1", await AppCreditSqlTests.ItemAsync(pool, first.CheckId));
            Assert.Equal("1000.000|0.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));

            // The second check is leased, its lease runs out and so does its deadline: the 15 come back too.
            var second = (await store.LeaseAsync(new AppLeaseCommand(node, d, 120))).Task!;
            Assert.Equal((cycle.Prompts[1], (AnswerMode?)AnswerMode.Deep), (second.PromptId, second.AnswerMode));
            Assert.Equal("985.000|15.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            await AppCreditSqlTests.ExpireLeaseAsync(pool, second.Id);
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", second.Id.ToString()));
            Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
            Assert.Equal("released|15.000|0|1", await AppCreditSqlTests.ItemAsync(pool, second.CheckId));
            Assert.Equal("1000.000|0.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            Assert.Equal("30.000|0.000|0.000|30.000|released|10.000|1|1", await AppCreditSqlTests.ReservationAsync(pool, cycle.Run));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.6 / AC6: the credit threshold is the task's own price. A tenant with 12 available gets the fast task of a
    // switched-on platform (10) but not the deep one (15), which waits as credit_insufficient.
    [AppChannelMySqlFact]
    public Task ATenantWithTwelveCreditsLeasesFastButNotDeep() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        try
        {
            // Two brands on doubao (switch on): the first is deep and queued first, the second is fast (required "fast").
            var deepCycle = await ModeCycleAsync(rig, "余额深度", 1, ["doubao"], Deep("doubao"));
            var fastCycle = await ModeCycleAsync(rig, "余额快速", 1, ["doubao"], Fast("doubao"));
            Assert.Equal(["doubao|fast|fast"], await ModesAsync(pool.Cs, fastCycle.Run));
            var deepTask = await TaskOfAsync(pool.Cs, deepCycle.Run, deepCycle.Prompts[0], "doubao");
            await AppCreditSqlTests.SetBalanceAsync(pool, rig.Tenant, 12m);
            var (node, _) = await pool.NodeAsync("mac");
            var c = await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            var d = await BindModesAsync(pool, node, "AVD_D", "doubao", capable: true);

            var leased = (await store.LeaseAsync(new AppLeaseCommand(node, c, 120))).Task!;
            Assert.Equal((fastCycle.Run, (AnswerMode?)AnswerMode.Fast), (leased.RunId, leased.AnswerMode));
            Assert.Equal("held|10.000|0|0", await AppCreditSqlTests.ItemAsync(pool, leased.CheckId));
            Assert.Equal("2.000|10.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
            Assert.Equal($"pending|0|-|0|0|-|{AppTaskBlockReasons.CreditInsufficient}", await TaskAsync(pool.Cs, deepTask));
            // Nothing else this tenant can pay for: the next binding hears credit_insufficient.
            var empty = await store.LeaseAsync(new AppLeaseCommand(node, d, 120));
            Assert.Equal((null, AppLeaseEmptyReason.CreditInsufficient), (empty.Task, empty.Reason));

            // 15 available: the deep task goes.
            await AppCreditSqlTests.SetBalanceAsync(pool, rig.Tenant, 15m);
            var deep = (await store.LeaseAsync(new AppLeaseCommand(node, d, 120))).Task!;
            Assert.Equal((deepTask, (AnswerMode?)AnswerMode.Deep), (deep.Id, deep.AnswerMode));
            Assert.Equal("0.000|25.000|0.000", await AppCreditSqlTests.AccountAsync(pool, rig.Tenant));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs); }
    });

    // design 2.7: the operator switch. A change writes the App event and the admin audit row (072) in its transaction; the same
    // value again changes nothing. The platform list shows the switch and the usable bindings that declared the mode switch.
    [AppChannelMySqlFact]
    public Task TheOperatorSwitchTogglesThePlatformAndIsAudited() => PoolAsync(async (pool, _) =>
    {
        var admin = new AppCollectorPoolStore(pool.Database, AppSiteTargetsSqlTests.OpenFor(), new AdminAuditWriter(NullLogger<AdminAuditWriter>.Instance));
        var actor = new AdminActor(Guid.NewGuid(), "127.0.0.1", "answer-mode-test");
        async Task<AppPlatformStateView> DoubaoAsync() => (await admin.ListPlatformsAsync()).Single(p => p.PlatformCode == "doubao");
        try
        {
            var before = await DoubaoAsync();
            Assert.False(before.AnswerModeControl);
            var (node, _) = await pool.NodeAsync("mac");
            await BindModesAsync(pool, node, "AVD_C", "doubao", capable: true);
            await BindModesAsync(pool, node, "AVD_D", "doubao", capable: false);
            Assert.Equal(before.AnswerModeCapableBindings + 1, (await DoubaoAsync()).AnswerModeCapableBindings);

            Assert.True(await admin.SetPlatformAnswerModeControlAsync("doubao", true, actor));
            Assert.False(await admin.SetPlatformAnswerModeControlAsync(" DOUBAO ", true, actor));
            var on = await DoubaoAsync();
            Assert.True(on.AnswerModeControl);
            Assert.Equal(before with { AnswerModeControl = true, AnswerModeCapableBindings = on.AnswerModeCapableBindings }, on);
            Assert.False((await admin.ListPlatformsAsync()).Single(p => p.PlatformCode == "kimi").AnswerModeControl);
            Assert.True(await admin.SetPlatformAnswerModeControlAsync("doubao", false, actor));
            Assert.False((await DoubaoAsync()).AnswerModeControl);

            // Two changes, two App events and two audit rows; the repeat wrote neither.
            Assert.Equal(["false|true", "true|false"], (await RowsAsync(pool.Cs, """
                SELECT CONCAT_WS('|', JSON_EXTRACT(detail, '$.from'), JSON_EXTRACT(detail, '$.to')) FROM collector_app_events
                WHERE event_kind = 'answer_mode_control_changed' AND platform_code = 'doubao' AND actor = @actor ORDER BY occurred_at, id;
                """, ("@actor", $"operator:{actor.UserId:N}"))).Select(row => row[0]!));
            Assert.Equal(["feature_flag.app_answer_mode_control.set|feature_flag|doubao|127.0.0.1|answer-mode-test|false|true",
                    "feature_flag.app_answer_mode_control.set|feature_flag|doubao|127.0.0.1|answer-mode-test|true|false"],
                (await RowsAsync(pool.Cs, """
                    SELECT CONCAT_WS('|', action, target_type, target_id, client_ip, user_agent,
                                     JSON_EXTRACT(before_json, '$.enabled'), JSON_EXTRACT(after_json, '$.enabled'))
                    FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;
                    """, ("@actor", actor.UserId.ToString()))).Select(row => row[0]!));
            var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() => admin.SetPlatformAnswerModeControlAsync("chatgpt", true, actor));
            Assert.Equal(("INVALID_PLATFORM", 400), Code(invalid));
        }
        finally
        {
            await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(pool.Cs);
            // The audit table is append-only in the application; the test removes its own rows so the database is as it was.
            await pool.ExecAsync("DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);", ("@actor", actor.UserId.ToString()));
        }
    });
}
