using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–065、库名含 _test）上的 App 渠道一键补采（task 12-07-collection-completeness-coverage 步骤 5）：
/// 周期内已记为未采集的组合与没有任务的组合被补采时隙重新排队，新检测只为它们；仍在排队（含普通失败待重领）的不重复排队；
/// 暂停的平台被剔除并给出原因；同一幂等键不插第二个时隙，另一个键在补采时隙未处理时为定时采集进行中；余额不足不插入；
/// 没有 App 计划时为监控未开始；去掉标记的快照（旧 Worker 的读法）按原覆盖规则处理：未采集的组合仍算覆盖，时隙跳过、不建运行。
/// 时刻按今天的真实日期驱动（即时时隙的晚展开会丢弃截止已过的组合）。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectionBackfillAppSqlTests
{
    private static CollectionCoverageService Coverage(Rig rig) => new(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));

    // A slot key is the local second: the instant slot that starting monitoring queued, and an earlier backfill slot, may hold this
    // second's key in a fast test. Each call runs on its own later second.
    private static int calls;
    private static Task<CollectionBackfillView> BackfillAsync(CollectionCoverageService coverage, Guid tenant, Guid site, string key)
        => coverage.BackfillAsync(tenant, site, key, DateTimeOffset.UtcNow.AddSeconds(5 + 2 * Interlocked.Increment(ref calls)), default);

    private static Task TaskOfAsync(string cs, Guid run, Guid prompt, string engine, string set)
        => ExecAsync(cs, $"""
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET {set}
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine));

    private const string WrittenOff = """
        t.status = 'terminal_failed', t.failure_count = 1, t.last_error_code = 'challenge_required',
        c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_FAILED', c.captured_at = UTC_TIMESTAMP(6)
        """;

    // Starts monitoring (which queues an instant slot for every pair) and lets the Worker expand it; returns plan and run.
    private static async Task<(Guid Plan, Guid Run)> StartAndExpandAsync(Rig rig, Guid site)
    {
        var plan = (await rig.Service.EnsureAsync(rig.Tenant, site)).AppSchedule!.Id;
        var slot = await PendingSlotAsync(rig, plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        return (plan, await SlotRunAsync(rig.Cs, slot.Id));
    }

    private static async Task<PendingCollectionSlot> PendingSlotAsync(Rig rig, Guid plan)
    {
        var row = Assert.Single(await RowsAsync(rig.Cs, """
            SELECT BIN_TO_UUID(s.id), s.local_slot_key, CAST(s.selection_snapshot AS CHAR), BIN_TO_UUID(p.site_id) FROM schedule_slots s
            JOIN collection_schedules p ON p.id = s.schedule_id WHERE s.schedule_id = UUID_TO_BIN(@plan) AND s.status = 'pending';
            """, ("@plan", plan.ToString())));
        return new PendingCollectionSlot(Guid.Parse(row[0]!), plan, rig.Tenant, Guid.Parse(row[3]!), row[1]!,
            JsonSerializer.Deserialize<CollectionScheduleSelection>(row[2]!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!, 0);
    }

    private static async Task<Guid> SlotRunAsync(string cs, Guid slot)
        => Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(run_id) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", slot.ToString())))[0][0]!);

    // prompt | platform of every check of a run, sorted.
    private static async Task<string[]> RunPairsAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', BIN_TO_UUID(prompt_id), engine) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run)
                ORDER BY BIN_TO_UUID(prompt_id), engine;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    private static string[] Pairs(params (Guid Prompt, string Engine)[] pairs)
        => pairs.Select(pair => $"{pair.Prompt}|{pair.Engine}").Order(StringComparer.Ordinal).ToArray();

    private static Task<long> SlotCountAsync(string cs, Guid plan)
        => CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));

    [AppChannelMySqlFact]
    public Task ABackfillLeasesANewTaskAndReplacesItsWrittenOffCheckInCycleProgress()
        => AppLeaseSqlTests.PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "补采首领", "doubao");
        var prompt = await SeedPromptAsync(pool.Cs, site, "哪个记账工具好用？", 1);
        // Yesterday's weekly anchor keeps both instant slots in one cycle even before the main round.
        await pool.ExecAsync("""
            UPDATE site_targets SET frequency_anchor = DATE(UTC_TIMESTAMP() + INTERVAL 8 HOUR) - INTERVAL 1 DAY
            WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';
            """, ("@site", site.ToString()));
        var (plan, run) = await StartAndExpandAsync(rig, site);
        var oldTask = await AppLeaseSqlTests.TaskOfAsync(pool.Cs, run, prompt, "doubao");
        await TaskOfAsync(pool.Cs, run, prompt, "doubao", WrittenOff);
        var original = await AppLeaseSqlTests.TaskAsync(pool.Cs, oldTask);
        var response = await BackfillAsync(Coverage(rig), rig.Tenant, site, "app-new-task-001");
        Assert.Equal(CollectionBackfillAppStatus.Queued, response.App!.Status);
        var slot = await PendingSlotAsync(rig, plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        var replacement = await SlotRunAsync(pool.Cs, slot.Id);
        var query = new AppCollectionStatusQuery(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var view = await query.GetAsync(rig.Tenant, site, DateTimeOffset.UtcNow.AddMinutes(5), default);
        var cycle = Assert.Single(view.Targets).CurrentCycle!;
        Assert.Equal((1, 1, 0), (cycle.Planned, cycle.InProgress, cycle.NotCollected));
        Assert.Empty(cycle.NotCollectedByReason);

        var (node, _) = await pool.NodeAsync("backfill");
        var binding = await pool.BindAsync(node, "AVD_A", "doubao");
        var task = Assert.IsType<AppLeasedTask>((await pool.Store(rig.Tenant).LeaseAsync(new(node, binding, 120))).Task);
        Assert.Equal((replacement, prompt, true, 1), (task.RunId, task.PromptId, task.Backfill, task.LeaseVersion));
        Assert.NotEqual(oldTask, task.Id);
        Assert.Equal(original, await AppLeaseSqlTests.TaskAsync(pool.Cs, oldTask));
        Assert.Equal($"leased|1|{node}|1|0|-|-", await AppLeaseSqlTests.TaskAsync(pool.Cs, task.Id));
    });

    [AppChannelMySqlFact]
    public Task WrittenOffAndMissingPairsAreQueuedAgainWhileQueuedPairsAndPausedPlatformsAreLeftAlone()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);
        var site = await SeedAppBrandAsync(rig, "App 补采", "doubao", "kimi");
        var p = new Guid[4];
        for (var i = 0; i < p.Length; i++) p[i] = await SeedPromptAsync(cs, site, $"第 {i + 1} 条：哪个记账工具好用？", i + 1);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        Assert.Equal(8, (await RunPairsAsync(cs, run)).Length);

        // doubao: 1 collected, 2 an ordinary failure waiting to be leased again, 3 written off, 4 queued. kimi: 1 written off.
        await TaskOfAsync(cs, run, p[0], "doubao", "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(cs, run, p[1], "doubao", "t.status = 'retryable_failed', t.failure_count = 1, t.last_error_code = 'app_crashed'");
        await TaskOfAsync(cs, run, p[2], "doubao", WrittenOff);
        await TaskOfAsync(cs, run, p[0], "kimi", WrittenOff);
        // 5: added after the expansion, with no task on either platform.
        var added = await SeedPromptAsync(cs, site, "第 5 条：家庭理财软件推荐？", 5);
        var paused = (await RowsAsync(cs, "SELECT DATE_FORMAT(paused_at, '%Y-%m-%d %H:%i:%s.%f'), pause_reason FROM collector_app_platform_states WHERE platform_code = 'kimi';"))[0];
        await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = 'kimi';");
        try
        {
            const string key = "app-backfill-key-0001";
            var first = (await BackfillAsync(coverage, rig.Tenant, site, key))!;
            Assert.Null(first.Api);
            var app = first.App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, 2, 20m, (string?)null, false),
                (app.Status, app.PairCount, app.EstimatedCredits, app.ReasonCode, app.Replayed));
            Assert.Equal([new CollectionBackfillPlatformSkip("kimi", CollectionCoverageCodes.AppPlatformPaused)], app.SkippedPlatforms);
            Assert.NotNull(app.DeadlineAt);
            // The frozen snapshot keeps the two pairs only and carries the marker with the key digest, never the key.
            var snapshot = JsonDocument.Parse((await RowsAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);",
                ("@id", app.SlotId!.Value.ToString())))[0][0]!).RootElement;
            Assert.Equal(CollectionCoverageRules.BackfillKeyDigest(rig.Tenant, key), snapshot.GetProperty("backfill").GetProperty("keyHash").GetString());
            Assert.True(snapshot.GetProperty("backfill").GetProperty("requeueCancelled").GetBoolean());
            Assert.Equal(new[] { p[2], added }.Order(), snapshot.GetProperty("promptIds").EnumerateArray().Select(id => id.GetGuid()));
            Assert.Equal(["doubao"], snapshot.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("engine").GetString()));
            Assert.DoesNotContain(key, snapshot.GetRawText(), StringComparison.Ordinal);

            // Same key: the same slot; another key while it is pending: the scheduled collection is in progress. One slot more in all.
            var slots = await SlotCountAsync(cs, plan);
            var replay = (await BackfillAsync(coverage, rig.Tenant, site, key)).App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, app.SlotId, 2, true), (replay.Status, replay.SlotId, replay.PairCount, replay.Replayed));
            var other = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-key-0002")).App!;
            Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (other.Status, other.ReasonCode));
            Assert.Equal(slots, await SlotCountAsync(cs, plan));

            // The Worker expands it: new checks for exactly the two pairs, a backfill run, no credit row at creation.
            var pending = await PendingSlotAsync(rig, plan);
            Assert.Equal(app.SlotId, pending.Id);
            Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
            var backfillRun = await SlotRunAsync(cs, pending.Id);
            Assert.Equal(Pairs((p[2], "doubao"), (added, "doubao")), await RunPairsAsync(cs, backfillRun));
            var audit = JsonDocument.Parse((await RowsAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM visibility_runs WHERE id = UUID_TO_BIN(@run);",
                ("@run", backfillRun.ToString())))[0][0]!).RootElement.GetProperty("app");
            Assert.True(audit.GetProperty("backfill").GetBoolean());
            Assert.True(audit.GetProperty("instant").GetBoolean());
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_items WHERE run_id = UUID_TO_BIN(@run);", ("@run", backfillRun.ToString())));
            // The first instant run's audit has no backfill member.
            Assert.False(JsonDocument.Parse((await RowsAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM visibility_runs WHERE id = UUID_TO_BIN(@run);",
                ("@run", run.ToString())))[0][0]!).RootElement.GetProperty("app").TryGetProperty("backfill", out _));

            // Afterwards nothing on doubao is missing: the written-off pair is in progress again, the waiting one was never queued twice.
            var doubao = (await coverage.GetAsync(rig.Tenant, site)).App!.Platforms.Single(platform => platform.Engine == "doubao");
            Assert.Equal(new CollectionCoverageCounts(5, 1, 4, 0, 0, 0), doubao.Counts);
            Assert.Equal(1, await CountAsync(cs, """
                SELECT COUNT(*) FROM visibility_checks WHERE site_id = UUID_TO_BIN(@site) AND prompt_id = UUID_TO_BIN(@prompt) AND engine = 'doubao';
                """, ("@site", site.ToString()), ("@prompt", p[1].ToString())));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = @at, pause_reason = @reason WHERE platform_code = 'kimi';",
                ("@at", paused[0]), ("@reason", paused[1]));
        }
    });

    [AppChannelMySqlFact]
    public Task WithoutTheMarkerAWrittenOffPairStaysCoveredAndTheBackfillRefusesWithoutCreditOrPlan()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);

        // App targets saved, monitoring never started: no App plan, nothing inserted.
        var idle = await SeedAppBrandAsync(rig, "未开启", "doubao");
        await SeedPromptAsync(cs, idle, "哪个记账工具好用？", 1);
        var notStarted = (await BackfillAsync(coverage, rig.Tenant, idle, "app-backfill-idle-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.MonitoringNotStarted), (notStarted.Status, notStarted.ReasonCode));

        var site = await SeedAppBrandAsync(rig, "旧 Worker", "doubao");
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var p2 = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        await TaskOfAsync(cs, run, p1, "doubao", WrittenOff);
        var slots = await SlotCountAsync(cs, plan);

        // Not even one check can be paid for: refused, no slot.
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 5 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var poor = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-poor-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, "CREDIT_INSUFFICIENT", (Guid?)null, 1), (poor.Status, poor.ReasonCode, poor.SlotId, poor.PairCount));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 1000 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        var queued = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-old-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1), (queued.Status, queued.PairCount));
        // An older Worker ignores the marker: drop it and the slot is an ordinary instant slot.
        await ExecAsync(cs, "UPDATE schedule_slots SET selection_snapshot = JSON_REMOVE(selection_snapshot, '$.backfill') WHERE id = UUID_TO_BIN(@id);",
            ("@id", queued.SlotId!.Value.ToString()));
        var runs = await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        Assert.False(await rig.Schedules.ProcessSlotAsync(await PendingSlotAsync(rig, plan), rig.Runs));
        var slotRow = Assert.Single(await RowsAsync(cs, "SELECT status, skip_code FROM schedule_slots WHERE id = UUID_TO_BIN(@id);",
            ("@id", queued.SlotId!.Value.ToString())));
        Assert.Equal(("skipped", AutomaticMonitoringSelection.AlreadyCollectedCode), (slotRow[0]!, slotRow[1]!));
        Assert.Equal(runs, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));
        // p2 was queued all along and is never part of a backfill.
        Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_checks WHERE prompt_id = UUID_TO_BIN(@prompt);", ("@prompt", p2.ToString())));
        // The skipped slot is the latest App slot; a new key may queue again (the written-off pair is still missing).
        var again = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-old-02")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1), (again.Status, again.PairCount));
    });

    // The App evening plan's 21:11 slot is a regular slot: while it is due or pending the backfill waits, so it never queues that
    // evening cycle ahead of it (trellis-check 2026-12-07). The plan is retired (12-16-monitoring-three-rounds) but stays a read-only
    // source of this check: on the release day an evening slot made by the old Worker may still be pending.
    [AppChannelMySqlFact]
    public Task ADueOrPendingSlotOfTheRetiredEveningPlanIsAScheduledCollectionInProgress()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);
        var site = await SeedAppBrandAsync(rig, "旧晚间计划补采", App("doubao", MonitoringFrequency.Daily));
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        await TaskOfAsync(cs, run, p1, "doubao", WrittenOff);
        // An App evening plan row left by the old code (never created any more), not yet retired.
        var evening = Guid.NewGuid().ToString();
        await ExecAsync(cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
            SELECT UUID_TO_BIN(@id), tenant_id, site_id, @name, 'daily', NULL, '21:11', time_zone, selection_snapshot, TRUE,
                '2099-01-01', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@id", evening), ("@name", PromptMonitoringIdentity.AppEveningScheduleName), ("@plan", plan.ToString()));
        var slots = await SlotCountAsync(cs, plan);
        var next = "2099-01-01 00:00:00.000000";

        // 21:11 due, not materialized yet.
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE WHERE id = UUID_TO_BIN(@id);", ("@id", evening));
        var due = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-evening-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (due.Status, due.ReasonCode));

        // 21:11 materialized, not processed yet.
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @next WHERE id = UUID_TO_BIN(@id);", ("@id", evening), ("@next", next));
        await ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@id), '20000103T2111', '{}', NULL, 0, UTC_TIMESTAMP(6), 'pending');
            """, ("@id", evening));
        try
        {
            var pending = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-evening-02")).App!;
            Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (pending.Status, pending.ReasonCode));
            Assert.Equal(slots, await SlotCountAsync(cs, plan));
        }
        finally
        {
            await ExecAsync(cs, "DELETE FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@id) AND status = 'pending';", ("@id", evening));
        }

        // Neither: the written-off pair is queued again.
        var queued = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-evening-03")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1), (queued.Status, queued.PairCount));
    });

    private static DateTimeOffset LaterClock() => DateTimeOffset.UtcNow.AddSeconds(5 + 2 * Interlocked.Increment(ref calls));

    private static async Task DropAuditAsync(string cs, Guid actor)
    {
        if (await CountAsync(cs, "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_audit_events';") == 1)
            await ExecAsync(cs, "DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);", ("@actor", actor.ToString()));
    }

    // Admin「补采今日」(12-15-model-reenable-admin-backfill): onlyEngine keeps that platform's pairs only; requireFullCredits refuses when
    // the balance does not cover the batch (the brand-side default only needs one check, see the case above).
    [AppChannelMySqlFact]
    public Task AnEngineFilteredBackfillQueuesOnlyThatPlatformAndTheFullCreditCheckRefusesWithoutASlot()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "按模型补采", "doubao", "kimi");
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var p2 = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        await TaskOfAsync(cs, run, p1, "doubao", WrittenOff);
        await TaskOfAsync(cs, run, p2, "doubao", WrittenOff);
        await TaskOfAsync(cs, run, p1, "kimi", WrittenOff);
        var slots = await SlotCountAsync(cs, plan);
        Task<CollectionBackfillAppResult?> Insert(string engine) => AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, rig.Tenant, site, true,
            ModelBackfillTodayRules.KeyDigest(ModelBackfillTodayRules.RunKey(site, engine, new DateOnly(2026, 12, 15))), default, LaterClock(),
            onlyEngine: engine, requireFullCredits: true);

        // 15 credits pay for one check but not for the two doubao pairs: refused, no slot.
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 15 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var poor = (await Insert("doubao"))!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, "CREDIT_INSUFFICIENT", (Guid?)null, 2, 20m),
            (poor.Status, poor.ReasonCode, poor.SlotId, poor.PairCount, poor.EstimatedCredits));
        Assert.Contains("本次需要 20", poor.Message, StringComparison.Ordinal);
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        // A model without an App target of the brand: not applicable.
        Assert.Null(await Insert("qwen"));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 1000 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        var queued = (await Insert("doubao"))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 2, 20m, false), (queued.Status, queued.PairCount, queued.EstimatedCredits, queued.Replayed));
        var snapshot = JsonDocument.Parse((await RowsAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);",
            ("@id", queued.SlotId!.Value.ToString())))[0][0]!).RootElement;
        Assert.Equal(["doubao"], snapshot.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("engine").GetString()));
        Assert.Equal(new[] { p1, p2 }.Order(), snapshot.GetProperty("promptIds").EnumerateArray().Select(id => id.GetGuid()).Order());
        // Same brand × model × day: the same slot.
        var replay = (await Insert("doubao"))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, queued.SlotId, true), (replay.Status, replay.SlotId, replay.Replayed));
        Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));

        // The Worker expands it: the two doubao pairs, not the written-off kimi pair.
        var pending = await PendingSlotAsync(rig, plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        Assert.Equal(Pairs((p1, "doubao"), (p2, "doubao")), await RunPairsAsync(cs, await SlotRunAsync(cs, pending.Id)));
    });

    [AppChannelMySqlFact]
    public Task TheAdminBackfillTodayQueuesTheModelsAppPairsOnceAndSkipsATenantTheChannelIsNotOpenFor()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "补采今日", "doubao", "kimi");
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        await TaskOfAsync(cs, run, p1, "doubao", WrittenOff);
        await TaskOfAsync(cs, run, p1, "kimi", WrittenOff);
        var slots = await SlotCountAsync(cs, plan);
        var actor = Guid.NewGuid();
        var service = new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        try
        {
            var first = await service.BackfillTodayAsync("doubao", TestAudit.Actor(actor), null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((1, 0, 1, 0, 0), (first.BrandCount, first.ApiStarted, first.AppQueued, first.Skipped, first.Replayed));
            var item = Assert.Single(first.Items);
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, item.Api.Status);
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1, 10m, false), (item.App.Status, item.App.PairCount, item.App.EstimatedCredits, item.App.Replayed));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
            var snapshot = JsonDocument.Parse(Assert.Single(await RowsAsync(cs, """
                SELECT CAST(selection_snapshot AS CHAR) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';
                """, ("@plan", plan.ToString())))[0]!).RootElement;
            Assert.Equal(["doubao"], snapshot.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("engine").GetString()));

            // A second click the same day: the same slot, nothing new.
            var second = await service.BackfillTodayAsync("doubao", TestAudit.Actor(actor), null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((0, 1), (second.AppQueued, second.Replayed));
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1, true), (Assert.Single(second.Items).App.Status, second.Items[0].App.PairCount, second.Items[0].App.Replayed));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));

            // A process without the tenant on its App list: not applicable, nothing read or written.
            var closed = await new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer)
                .BackfillTodayAsync("kimi", TestAudit.Actor(actor), null, [rig.Tenant], LaterClock(), default);
            var app = Assert.Single(closed.Items).App;
            Assert.Equal((ModelBackfillChannelStatus.NotApplicable, AppMonitoringPlan.NotOpenCode), (app.Status, app.ReasonCode));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
        }
        finally { await DropAuditAsync(cs, actor); }
    });
}
