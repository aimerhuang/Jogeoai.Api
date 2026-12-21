using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–065、库名含 _test）上的 App 渠道一键补采（task 12-07-collection-completeness-coverage 步骤 5，
/// 12-17-backfill-today-regardless-collector 改为不受采集端状态影响）：周期内已记为未采集的组合与没有任务的组合被补采时隙重新排队，
/// 新检测只为它们；本周期还开着的任务（排队、等重试、重试预算暂停、租约过期）原地重新下发、不新建任务、不动积分；设备持有有效租约的跳过；
/// 暂停的平台照常下发并提示；同一幂等键不插第二个时隙，另一个键在补采时隙未处理时为定时采集进行中；余额不足不插入也不重新下发；
/// 没有 App 计划时为监控未开始；去掉标记的快照（旧 Worker 的读法）按原覆盖规则处理：未采集的组合仍算覆盖，时隙跳过、不建运行。
/// 时刻按今天的真实日期驱动（即时时隙的晚展开会丢弃截止已过的组合）。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class CollectionBackfillAppSqlTests
{
    private static CollectionCoverageService Coverage(Rig rig) => new(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));

    // A slot key is the local second: the instant slot that starting monitoring queued, and an earlier backfill slot, may hold this
    // second's key in a fast test. Each call runs on its own later second.
    private static int calls;
    private static Task<CollectionBackfillView> BackfillAsync(CollectionCoverageService coverage, Guid tenant, Guid site, string key)
        => coverage.BackfillAsync(tenant, site, key, DateTimeOffset.UtcNow.AddSeconds(5 + 2 * Interlocked.Increment(ref calls)), default);

    internal static Task TaskOfAsync(string cs, Guid run, Guid prompt, string engine, string set)
        => ExecAsync(cs, $"""
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET {set}
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine));

    internal const string WrittenOff = """
        t.status = 'terminal_failed', t.failure_count = 1, t.last_error_code = 'challenge_required',
        c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_FAILED', c.captured_at = UTC_TIMESTAMP(6)
        """;

    // Starts monitoring (which queues an instant slot for every pair) and lets the Worker expand it; returns plan and run.
    internal static async Task<(Guid Plan, Guid Run)> StartAndExpandAsync(Rig rig, Guid site)
    {
        var plan = (await rig.Service.EnsureAsync(rig.Tenant, site)).AppSchedule!.Id;
        var slot = await PendingSlotAsync(rig, plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        return (plan, await SlotRunAsync(rig.Cs, slot.Id));
    }

    internal static async Task<PendingCollectionSlot> PendingSlotAsync(Rig rig, Guid plan)
    {
        var row = Assert.Single(await RowsAsync(rig.Cs, """
            SELECT BIN_TO_UUID(s.id), s.local_slot_key, CAST(s.selection_snapshot AS CHAR), BIN_TO_UUID(p.site_id) FROM schedule_slots s
            JOIN collection_schedules p ON p.id = s.schedule_id WHERE s.schedule_id = UUID_TO_BIN(@plan) AND s.status = 'pending';
            """, ("@plan", plan.ToString())));
        return new PendingCollectionSlot(Guid.Parse(row[0]!), plan, rig.Tenant, Guid.Parse(row[3]!), row[1]!,
            JsonSerializer.Deserialize<CollectionScheduleSelection>(row[2]!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!, 0);
    }

    internal static async Task<Guid> SlotRunAsync(string cs, Guid slot)
        => Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(run_id) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", slot.ToString())))[0][0]!);

    // prompt | platform of every check of a run, sorted.
    internal static async Task<string[]> RunPairsAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', BIN_TO_UUID(prompt_id), engine) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run)
                ORDER BY BIN_TO_UUID(prompt_id), engine;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    internal static string[] Pairs(params (Guid Prompt, string Engine)[] pairs)
        => pairs.Select(pair => $"{pair.Prompt}|{pair.Engine}").Order(StringComparer.Ordinal).ToArray();

    internal static Task<long> SlotCountAsync(string cs, Guid plan)
        => CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));

    // One App task of a pair as the test reads it: status, failure count, block reason, leasable now (no backoff), lease owner,
    // lease end, deadline and attempt count.
    internal static async Task<string> TaskStateAsync(string cs, Guid site, Guid prompt, string engine)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', t.status, t.failure_count, COALESCE(t.last_block_reason, '-'), t.next_attempt_at <= UTC_TIMESTAMP(6),
                    COALESCE(t.lease_owner, '-'), COALESCE(DATE_FORMAT(t.lease_until, '%Y-%m-%d %H:%i:%s.%f'), '-'),
                    DATE_FORMAT(t.deadline_at, '%Y-%m-%d %H:%i:%s.%f'), t.attempt_count, c.status)
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
                WHERE c.site_id = UUID_TO_BIN(@site) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine
                ORDER BY t.created_at, t.id;
                """, ("@site", site.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine))).Single()[0]!;

    internal static Task<long> TaskCountAsync(string cs, Guid site)
        => CountAsync(cs, """
            SELECT COUNT(*) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE c.site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString()));

    // Every credit row of the tenant (account, reservations, items, ledger), so a requeue can be shown to leave them all alone.
    internal static async Task<string> CreditStateAsync(string cs, Guid tenant)
    {
        var parts = new List<string>();
        foreach (var sql in new[]
                 {
                     "SELECT CONCAT_WS('|', available_credits, reserved_credits) FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
                     "SELECT CONCAT_WS('|', BIN_TO_UUID(check_id), amount, status) FROM monitoring_credit_items WHERE tenant_id = UUID_TO_BIN(@tenant) ORDER BY 1;",
                     "SELECT COUNT(*) FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant);",
                     "SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);",
                 })
            parts.AddRange((await RowsAsync(cs, sql, ("@tenant", tenant.ToString()))).Select(row => row[0] ?? "-"));
        return string.Join(";", parts);
    }

    // A lease that took the check's reservation earlier (a held item, as the first lease of an instant / backfill task writes).
    internal static async Task HoldAsync(string cs, Guid tenant, Guid run, Guid site, Guid prompt, string engine)
    {
        var check = Guid.Parse((await RowsAsync(cs, """
            SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) AND site_id = UUID_TO_BIN(@site)
              AND prompt_id = UUID_TO_BIN(@prompt) AND engine = @engine;
            """, ("@run", run.ToString()), ("@site", site.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine))).Single()[0]!);
        await using var connection = new MySqlConnector.MySqlConnection(cs);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        Assert.Equal(AppCreditReservations.Outcome.Reserved, await AppCreditReservations.ReserveAsync(connection, tx, tenant, run, check, default));
        await tx.CommitAsync();
    }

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

    // 12-17-backfill-today-regardless-collector: whatever the collectors did, a pair of the cycle without a result is dispatched again.
    [AppChannelMySqlFact]
    public Task OpenTasksAreRequeuedInPlaceWrittenOffAndMissingPairsAreQueuedLiveLeasesAreLeftAloneAndPausedPlatformsAreQueued()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);
        var site = await SeedAppBrandAsync(rig, "App 补采", "doubao", "kimi");
        var p = new Guid[4];
        for (var i = 0; i < p.Length; i++) p[i] = await SeedPromptAsync(cs, site, $"第 {i + 1} 条：哪个记账工具好用？", i + 1);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        Assert.Equal(8, (await RunPairsAsync(cs, run)).Length);

        // doubao: 1 collected; 2 an ordinary failure waiting out a backoff (its check holds a reservation from that lease); 3 written off;
        // 4 queued, never leased (attempt 0).
        await TaskOfAsync(cs, run, p[0], "doubao", "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await HoldAsync(cs, rig.Tenant, run, site, p[1], "doubao");
        await TaskOfAsync(cs, run, p[1], "doubao", """
            t.status = 'retryable_failed', t.failure_count = 2, t.attempt_count = 2, t.last_error_code = 'app_crashed',
            t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE, t.last_block_reason = 'credit_insufficient'
            """);
        await TaskOfAsync(cs, run, p[2], "doubao", WrittenOff);
        // kimi: 1 written off; 2 a device holds it under a live lease; 3 stopped by the retry budget until the deadline;
        // 4 leased, the lease ran out without a report.
        await TaskOfAsync(cs, run, p[0], "kimi", WrittenOff);
        await TaskOfAsync(cs, run, p[1], "kimi", """
            t.status = 'leased', t.lease_owner = 'node-live', t.lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """);
        await TaskOfAsync(cs, run, p[2], "kimi", """
            t.status = 'retryable_failed', t.failure_count = 3, t.attempt_count = 3, t.next_attempt_at = t.deadline_at,
            t.last_block_reason = 'contract_retry_paused'
            """);
        await TaskOfAsync(cs, run, p[3], "kimi", """
            t.status = 'collecting', t.lease_owner = 'node-gone', t.lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """);
        // 5: added after the expansion, with no task on either platform.
        var added = await SeedPromptAsync(cs, site, "第 5 条：家庭理财软件推荐？", 5);
        var paused = (await RowsAsync(cs, "SELECT DATE_FORMAT(paused_at, '%Y-%m-%d %H:%i:%s.%f'), pause_reason FROM collector_app_platform_states WHERE platform_code = 'kimi';"))[0];
        await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = 'kimi';");
        try
        {
            var live = await TaskStateAsync(cs, site, p[1], "kimi");
            var credits = await CreditStateAsync(cs, rig.Tenant);
            var deadlines = new Dictionary<(Guid, string), string>();
            foreach (var (prompt, engine) in new[] { (p[1], "doubao"), (p[3], "doubao"), (p[2], "kimi"), (p[3], "kimi") })
                deadlines[(prompt, engine)] = (await TaskStateAsync(cs, site, prompt, engine)).Split('|')[6];
            var tasks = await TaskCountAsync(cs, site);

            const string key = "app-backfill-key-0001";
            var first = (await BackfillAsync(coverage, rig.Tenant, site, key))!;
            Assert.Null(first.Api);
            var app = first.App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, 4, 40m, (string?)null, false, 4, 1),
                (app.Status, app.PairCount, app.EstimatedCredits, app.ReasonCode, app.Replayed, app.RequeuedCount, app.LeasedCount));
            // The paused platform is queued and requeued like the others and only reported.
            Assert.Equal(["kimi"], app.PausedPlatforms);
            Assert.Empty(app.SkippedPlatforms);
            Assert.NotNull(app.SlotId);
            Assert.NotNull(app.DeadlineAt);
            Assert.Contains("暂停中", app.Message, StringComparison.Ordinal);
            Assert.Contains("1 个组合正在采集中", app.Message, StringComparison.Ordinal);

            // Requeued in place: leasable now, block reason and failure count cleared; status, lease columns, deadline and attempt count
            // kept; no new task, and the credit rows (the held item included) untouched.
            Assert.Equal($"retryable_failed|0|-|1|-|-|{deadlines[(p[1], "doubao")]}|2|pending", await TaskStateAsync(cs, site, p[1], "doubao"));
            Assert.Equal($"pending|0|-|1|-|-|{deadlines[(p[3], "doubao")]}|0|pending", await TaskStateAsync(cs, site, p[3], "doubao"));
            Assert.Equal($"retryable_failed|0|-|1|-|-|{deadlines[(p[2], "kimi")]}|3|pending", await TaskStateAsync(cs, site, p[2], "kimi"));
            var expired = (await TaskStateAsync(cs, site, p[3], "kimi")).Split('|');
            Assert.Equal(("collecting", "0", "-", "1", "node-gone", deadlines[(p[3], "kimi")], "1", "running"),
                (expired[0], expired[1], expired[2], expired[3], expired[4], expired[6], expired[7], expired[8]));
            // The live lease is not touched.
            Assert.Equal(live, await TaskStateAsync(cs, site, p[1], "kimi"));
            Assert.Equal(tasks, await TaskCountAsync(cs, site));
            Assert.Equal(credits, await CreditStateAsync(cs, rig.Tenant));

            // Same key: the same slot, nothing requeued again; another key while it is pending: the scheduled collection is in progress.
            var slots = await SlotCountAsync(cs, plan);
            var replay = (await BackfillAsync(coverage, rig.Tenant, site, key)).App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, app.SlotId, 4, true, 0), (replay.Status, replay.SlotId, replay.PairCount, replay.Replayed, replay.RequeuedCount));
            var other = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-key-0002")).App!;
            Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (other.Status, other.ReasonCode));
            Assert.Equal(slots, await SlotCountAsync(cs, plan));

            // The Worker expands it, the paused platform included: new checks for exactly the four written-off or missing pairs.
            var pending = await PendingSlotAsync(rig, plan);
            Assert.Equal(app.SlotId, pending.Id);
            Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
            var backfillRun = await SlotRunAsync(cs, pending.Id);
            Assert.Equal(Pairs((p[2], "doubao"), (added, "doubao"), (p[0], "kimi"), (added, "kimi")), await RunPairsAsync(cs, backfillRun));
            Assert.Equal(tasks + 4, await TaskCountAsync(cs, site));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_items WHERE run_id = UUID_TO_BIN(@run);", ("@run", backfillRun.ToString())));

            // Afterwards nothing on either platform is missing; a second backfill only requeues what is still open, queues nothing and
            // still leaves the live lease alone.
            foreach (var platform in (await coverage.GetAsync(rig.Tenant, site)).App!.Platforms)
                Assert.Empty(platform.Missing);
            var again = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-key-0003")).App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, (Guid?)null, 0, 0m, 8, 1),
                (again.Status, again.SlotId, again.PairCount, again.EstimatedCredits, again.RequeuedCount, again.LeasedCount));
            // No second slot (the baseline already counts the first backfill slot).
            Assert.Equal(slots, await SlotCountAsync(cs, plan));
            Assert.Equal(tasks + 4, await TaskCountAsync(cs, site));
            Assert.Equal(live, await TaskStateAsync(cs, site, p[1], "kimi"));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = @at, pause_reason = @reason WHERE platform_code = 'kimi';",
                ("@at", paused[0]), ("@reason", paused[1]));
        }
    });

    // R3: only live leases (and a later call) → nothing to backfill, counted as in progress; R1: a three-day platform collected in its
    // cycle is not backfilled while its written-off pair is.
    [AppChannelMySqlFact]
    public Task LiveLeasesAloneAreNothingToBackfillAndAThreeDayPlatformCollectedInItsCycleIsNotBackfilled()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);
        var site = await SeedAppBrandAsync(rig, "三天一次", App("doubao", MonitoringFrequency.EveryThreeDays), App("kimi", MonitoringFrequency.EveryThreeDays));
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var p2 = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        const string lease = """
            t.status = 'leased', t.lease_owner = 'node-live', t.lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """;
        // doubao: both collected this cycle. kimi: both held by devices right now.
        await TaskOfAsync(cs, run, p1, "doubao", "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(cs, run, p2, "doubao", "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(cs, run, p1, "kimi", lease);
        await TaskOfAsync(cs, run, p2, "kimi", lease);
        var slots = await SlotCountAsync(cs, plan);

        var busy = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-busy-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, 0, 0, 2),
            (busy.Status, busy.ReasonCode, busy.PairCount, busy.RequeuedCount, busy.LeasedCount));
        Assert.Contains("2 个组合正在采集中", busy.Message, StringComparison.Ordinal);
        Assert.Equal(slots, await SlotCountAsync(cs, plan));

        // A kimi lease ends in a verification screen (written off): only that pair is queued; the collected three-day doubao pairs are not.
        await TaskOfAsync(cs, run, p2, "kimi", WrittenOff + ", t.lease_owner = NULL, t.lease_until = NULL");
        var queued = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-busy-02")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1, 0, 1), (queued.Status, queued.PairCount, queued.RequeuedCount, queued.LeasedCount));
        Assert.True(await rig.Schedules.ProcessSlotAsync(await PendingSlotAsync(rig, plan), rig.Runs));
        Assert.Equal(Pairs((p2, "kimi")), await RunPairsAsync(cs, await SlotRunAsync(cs, queued.SlotId!.Value)));
    });

    // A requeue that inserts no slot can be retried with the same key: it looks again, resets what is still open and never creates a task.
    [AppChannelMySqlFact]
    public Task ARequeueOnlyBackfillInsertsNoSlotAndARetryWithTheSameKeyCreatesNoTask()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Coverage(rig);
        var site = await SeedAppBrandAsync(rig, "只重新下发", "doubao");
        var p1 = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var (plan, run) = await StartAndExpandAsync(rig, site);
        // The DeepSeek case of 2026-12-17: queued every day, never leased (attempt 0), plus a block reason from an empty lease.
        await TaskOfAsync(cs, run, p1, "doubao", "t.last_block_reason = 'binding_stopped', t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE");
        var slots = await SlotCountAsync(cs, plan);
        var tasks = await TaskCountAsync(cs, site);

        foreach (var attempt in new[] { 1, 2 })
        {
            var result = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-requeue-01")).App!;
            Assert.Equal((CollectionBackfillAppStatus.Queued, (Guid?)null, 0, 1, 0, false),
                (result.Status, result.SlotId, result.PairCount, result.RequeuedCount, result.LeasedCount, result.Replayed));
            Assert.StartsWith("pending|0|-|1|-|-|", await TaskStateAsync(cs, site, p1, "doubao"));
            Assert.Equal(slots, await SlotCountAsync(cs, plan));
            Assert.Equal(tasks, await TaskCountAsync(cs, site));
            await TaskOfAsync(cs, run, p1, "doubao", $"t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL {attempt} MINUTE");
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
        // p2 waits out a backoff after an ordinary failure.
        await TaskOfAsync(cs, run, p2, "doubao", "t.status = 'retryable_failed', t.failure_count = 1, t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE");
        var waiting = await TaskStateAsync(cs, site, p2, "doubao");
        var slots = await SlotCountAsync(cs, plan);

        // Not even one check can be paid for: refused, no slot, and the open task is not requeued either.
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 5 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var poor = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-poor-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, "CREDIT_INSUFFICIENT", (Guid?)null, 1, 0), (poor.Status, poor.ReasonCode, poor.SlotId, poor.PairCount, poor.RequeuedCount));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        Assert.Equal(waiting, await TaskStateAsync(cs, site, p2, "doubao"));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 1000 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        var queued = (await BackfillAsync(coverage, rig.Tenant, site, "app-backfill-old-01")).App!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1, 1), (queued.Status, queued.PairCount, queued.RequeuedCount));
        Assert.StartsWith("retryable_failed|0|-|1|", await TaskStateAsync(cs, site, p2, "doubao"));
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

    internal static DateTimeOffset LaterClock() => DateTimeOffset.UtcNow.AddSeconds(5 + 2 * Interlocked.Increment(ref calls));

    internal static async Task DropAuditAsync(string cs, Guid actor)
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
            ModelBackfillTodayRules.KeyDigest(ModelBackfillTodayRules.RunKey(site, engine, ModelBackfillTodayRules.CallDigest("model-backfill-key-01"))), default, LaterClock(),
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
        // Same brand × model × call key: the same slot.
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
            var first = await service.BackfillTodayAsync("doubao", TestAudit.Actor(actor), null, "model-backfill-key-01", [rig.Tenant], LaterClock(), default);
            Assert.Equal((1, 0, 1, 0, 0), (first.BrandCount, first.ApiStarted, first.AppQueued, first.Skipped, first.Replayed));
            var item = Assert.Single(first.Items);
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, item.Api.Status);
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1, 10m, false), (item.App.Status, item.App.PairCount, item.App.EstimatedCredits, item.App.Replayed));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
            var snapshot = JsonDocument.Parse(Assert.Single(await RowsAsync(cs, """
                SELECT CAST(selection_snapshot AS CHAR) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';
                """, ("@plan", plan.ToString())))[0]!).RootElement;
            Assert.Equal(["doubao"], snapshot.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("engine").GetString()));

            // The same call retried (same key): the same slot, nothing new.
            var second = await service.BackfillTodayAsync("doubao", TestAudit.Actor(actor), null, "model-backfill-key-01", [rig.Tenant], LaterClock(), default);
            Assert.Equal((0, 1), (second.AppQueued, second.Replayed));
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1, true), (Assert.Single(second.Items).App.Status, second.Items[0].App.PairCount, second.Items[0].App.Replayed));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));

            // A second click the same day (no key: a new call) once the Worker has expanded the slot: the pair's new task is still
            // queued, so it is requeued in place; no slot, no task, nothing replayed. No daily limit any more (R8).
            Assert.True(await rig.Schedules.ProcessSlotAsync(await PendingSlotAsync(rig, plan), rig.Runs));
            var tasks = await TaskCountAsync(cs, site);
            var third = await service.BackfillTodayAsync("doubao", TestAudit.Actor(actor), null, null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((0, 1, 0), (third.AppQueued, third.AppRequeued, third.Replayed));
            Assert.Equal((ModelBackfillChannelStatus.Queued, 0, 1), (Assert.Single(third.Items).App.Status, third.Items[0].App.PairCount, third.Items[0].App.RequeuedCount));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
            Assert.Equal(tasks, await TaskCountAsync(cs, site));

            // A process without the tenant on its App list: not applicable, nothing read or written.
            var closed = await new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer)
                .BackfillTodayAsync("kimi", TestAudit.Actor(actor), null, null, [rig.Tenant], LaterClock(), default);
            var app = Assert.Single(closed.Items).App;
            Assert.Equal((ModelBackfillChannelStatus.NotApplicable, AppMonitoringPlan.NotOpenCode), (app.Status, app.ReasonCode));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
        }
        finally { await DropAuditAsync(cs, actor); }
    });
}
