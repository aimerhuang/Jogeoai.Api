using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.PlatformTransferSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 国内平台的补采（12-23-domestic-channel-unify design §8，PRD 4.1 / AC5）：以「提问 × 平台 × 周期」为单位，任一渠道采到不动，正在采集的跳过，
/// 还没结束的只处理那个任务（重新下发、转备用或放回排队），都已结束且未采到的新建一次；主备都不可用时不新建；品牌侧按余额截取，管理员须足额；
/// 下一轮前 30 分钟内不新建；同一幂等键返回已提交的补采。隔离库须已执行 001–093；每个用例把库置为「已转换」，结束时还原。
/// 用例按今天的真实日期驱动：平台为 1周1次、锚点为昨天，所以本周期已开始且截止在几天之后，与运行时的钟点无关。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectionBackfillAppSqlTests
{
    // A slot key is the local second: each call runs on its own later second.
    private static int calls;

    internal static DateTimeOffset LaterClock() => DateTimeOffset.UtcNow.AddSeconds(5 + 2 * Interlocked.Increment(ref calls));

    internal static AppTenantScope Scope(Rig rig) => AppSiteTargetsSqlTests.OpenFor(rig.Tenant).Value.Scope();

    internal static Task<CollectionBackfillView?> BackfillAsync(Rig rig, Guid site, string key, string? engine = null, bool full = false, DateTimeOffset? now = null)
        => AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, rig.Tenant, site, Scope(rig), ModelBackfillTodayRules.KeyDigest(key), default, now ?? LaterClock(), engine, full);

    // platform:queued:requeued:leased:skipped for credits:reason of every platform listed.
    internal static string Platforms(CollectionBackfillView? view) => string.Join(' ', view!.Platforms.Select(row =>
        $"{row.PlatformKey}:{row.QueuedCount}:{row.RequeuedCount}:{row.LeasedCount}:{row.SkippedForCredits}:{row.ReasonCode ?? "-"}"));

    private static (CollectionBackfillStatus, string?) Outcome(CollectionBackfillView? view) => (view!.Status, view.ReasonCode);

    // A brand on weekly domestic platforms (this week's round was yesterday) whose first cycle is queued: one task per pair.
    internal static async Task<(Guid Site, Guid Plan, Guid[] Prompts, Guid Run)> StartedAsync(Rig rig, int prompts, params string[] engines)
    {
        var (site, plan, ids) = await BrandAsync(rig, MonitoringFrequency.Weekly, prompts, engines);
        await ExecAsync(rig.Cs, "UPDATE site_targets SET frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        // Due by the clock of this machine: the database, a few milliseconds behind, would not lease the task yet.
        await ExecAsync(rig.Cs, "UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        return (site, plan, ids, run);
    }

    internal static Task TaskOfAsync(string cs, Guid run, Guid prompt, string engine, string set)
        => ExecAsync(cs, $"""
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET {set}
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine));

    internal const string LiveLease = """
        t.status = 'leased', t.lease_owner = 'node-live', t.lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, t.lease_version = 1, t.attempt_count = 1,
        c.status = 'running'
        """;
    private const string LostLease = """
        t.status = 'collecting', t.lease_owner = 'node-gone', t.lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE, t.lease_version = 1, t.attempt_count = 1,
        c.status = 'running'
        """;
    internal const string Waiting = """
        t.status = 'retryable_failed', t.failure_count = 2, t.lease_version = 1, t.attempt_count = 1, t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE,
        t.last_block_reason = 'contract_retry_paused'
        """;
    private const string Collected = "t.status = 'succeeded', t.switch_at = NULL, c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)";

    // Not collected, the way a final failure or the deadline ends a task: its credits are given back.
    internal static async Task WriteOffAsync(Rig rig, Guid run, Guid prompt, string engine)
    {
        var ids = Assert.Single(await RowsAsync(rig.Cs, """
            SELECT BIN_TO_UUID(t.id), BIN_TO_UUID(c.id) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine)));
        await using var c = new MySqlConnection(rig.Cs);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        Assert.True(await AppCollectionStore.MarkNotCollectedAsync(c, t, Guid.Parse(ids[0]!), rig.Tenant, Guid.Parse(ids[1]!), "APP_NOT_COLLECTED_FAILED", default));
        await AppCollectionStore.UpdateRunStatusAsync(c, t, run, default);
        await t.CommitAsync();
    }

    // One attempt of the pair's current lease, long over: failed with a send state, or never reported.
    private static Task AttemptAsync(string cs, string node, Guid run, Guid prompt, string engine, string? sendState, bool failed)
        => ExecAsync(cs, """
            INSERT INTO collector_app_device_attempts (task_id, lease_version, binding_id, node_id, device_id, leased_at, lease_until, failure_code, send_state, failed_at)
            SELECT t.id, 1, UUID_TO_BIN(UUID()), @node, 'account-1', UTC_TIMESTAMP(6) - INTERVAL 30 MINUTE, UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE,
                   IF(@failed, 'collection_timeout', NULL), @state, IF(@failed, UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE, NULL)
            FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@node", node), ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine), ("@state", sendState), ("@failed", failed));

    // channel | role | route reason | status | failures | block reason | leasable now | lease owner | lease version | check | provider | credit item,
    // of the pair's task in the run.
    internal static Task<string> TaskStateAsync(string cs, Guid run, Guid prompt, string engine) => RowAsync(cs, """
        SELECT IF(t.channel = 'consumer_app', 'app', 'web'), t.route_role, t.route_reason, t.status, t.failure_count, t.last_block_reason,
               t.next_attempt_at <= UTC_TIMESTAMP(6), t.lease_owner, t.lease_version, c.status, c.provider, i.status
        FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id LEFT JOIN monitoring_credit_items i ON i.check_id = c.id
        WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
        """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine));

    internal static Task<long> TaskCountAsync(string cs, Guid site) => CountAsync(cs,
        "SELECT COUNT(*) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE c.site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));

    internal static Task<long> SlotCountAsync(string cs, Guid plan)
        => CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));

    private static Task<string> CreditsAsync(Rig rig) => RowAsync(rig.Cs,
        "SELECT available_credits, reserved_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

    private static Task SetCreditsAsync(Rig rig, decimal available) => ExecAsync(rig.Cs,
        "UPDATE credit_accounts SET available_credits = @available WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()), ("@available", available));

    // The Worker expands the pending backfill slot; returns it as it ended.
    internal static async Task<SlotRow> ExpandAsync(Rig rig, Guid plan)
    {
        var pending = Assert.Single(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
        await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
        var row = Assert.Single(await RowsAsync(rig.Cs, "SELECT status, skip_code, skip_message, BIN_TO_UUID(run_id) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", pending.Id.ToString())));
        return new(pending.Id, row[0]!, row[1], row[2], row[3] is { } run ? Guid.Parse(run) : null);
    }

    // prompt position:platform of every check of a run.
    internal static async Task<string> PairsAsync(string cs, Guid run, params Guid[] prompts)
        => string.Join(' ', (await RowsAsync(cs, "SELECT BIN_TO_UUID(prompt_id), engine FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())))
            .Select(row => $"{row[1]}:{Array.IndexOf(prompts, Guid.Parse(row[0]!))}").Order(StringComparer.Ordinal));

    internal static async Task DropAuditAsync(string cs, Guid actor)
        => await ExecAsync(cs, "DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);", ("@actor", actor.ToString()));

    // ---- design §8, row by row ----

    [AppChannelMySqlFact]
    public Task EachPairIsHandledByTheStateOfItsOneTaskWhicheverChannelItIsOn() => RoutedAsync(async (pool, seedTenant) =>
    {
        var cs = pool.Cs;
        var rig = Build(cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("rows");
        foreach (var platform in new[] { "doubao", "qwen" }) await pool.BindAsync(node, $"AVD-{platform}", platform);
        foreach (var platform in new[] { "doubao", "qwen", "ernie" }) await WebBindAsync(pool, node, $"web-{platform}", platform, $"web-{Guid.NewGuid():N}");
        var (site, plan, p, run) = await StartedAsync(rig, 5, "doubao", "qwen", "ernie");
        Assert.Equal("850.000|150.000", await CreditsAsync(rig));

        // doubao (App first): collected on its web backup; waiting out a retry budget; written off; a live lease; an App lease that ran out.
        await TaskOfAsync(cs, run, p[0], "doubao", Collected + ", t.channel = 'consumer_web', t.required_web_executor = 'web_node', t.route_role = 'backup', c.provider = 'web_collector'");
        await TaskOfAsync(cs, run, p[1], "doubao", Waiting);
        await WriteOffAsync(rig, run, p[2], "doubao");
        await TaskOfAsync(cs, run, p[3], "doubao", LiveLease);
        await TaskOfAsync(cs, run, p[4], "doubao", LostLease);
        // qwen (web first): a lease that ran out without a report; a failure before sending; written off; collected; sent or not is unknown.
        await TaskOfAsync(cs, run, p[0], "qwen", LostLease);
        await AttemptAsync(cs, node, run, p[0], "qwen", null, failed: false);
        await TaskOfAsync(cs, run, p[1], "qwen", Waiting);
        await AttemptAsync(cs, node, run, p[1], "qwen", "not_sent", failed: true);
        await WriteOffAsync(rig, run, p[2], "qwen");
        await TaskOfAsync(cs, run, p[3], "qwen", Collected);
        await TaskOfAsync(cs, run, p[4], "qwen", Waiting);
        await AttemptAsync(cs, node, run, p[4], "qwen", "unknown", failed: true);
        // ernie (web, no backup): a lease that ran out; queued; written off; a live lease; collected.
        await TaskOfAsync(cs, run, p[0], "ernie", LostLease);
        await AttemptAsync(cs, node, run, p[0], "ernie", null, failed: false);
        await WriteOffAsync(rig, run, p[2], "ernie");
        await TaskOfAsync(cs, run, p[3], "ernie", LiveLease);
        await TaskOfAsync(cs, run, p[4], "ernie", Collected);
        // A prompt without any task yet.
        var added = await SeedPromptAsync(cs, site, "第 6 条：家庭理财软件推荐？", 9);
        var untouched = new[] { (p[0], "doubao"), (p[3], "doubao"), (p[3], "qwen"), (p[3], "ernie"), (p[4], "ernie") };
        var before = new List<string>();
        foreach (var (prompt, engine) in untouched) before.Add(await TaskStateAsync(cs, run, prompt, engine));
        Assert.Equal("880.000|120.000", await CreditsAsync(rig));

        const string key = "platform-backfill-0001";
        var first = (await BackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillStatus.Queued, 6, 7, 2, 0, 60m, (string?)null, false), (first.Status, first.QueuedCount, first.RequeuedCount, first.LeasedCount,
            first.SkippedForCredits, first.EstimatedCredits, first.ReasonCode, first.Replayed));
        Assert.Equal("doubao:2:2:1:0:- qwen:2:3:0:0:- ernie:2:2:1:0:-", Platforms(first));
        Assert.NotNull(first.DeadlineAt);

        // Requeued on the channel they are on: an expired App lease stays leasable as it is.
        Assert.Equal("app|primary|∅|retryable_failed|0|∅|1|∅|1|pending|app_collector|held", await TaskStateAsync(cs, run, p[1], "doubao"));
        Assert.Equal("app|primary|∅|collecting|0|∅|1|node-gone|1|running|app_collector|held", await TaskStateAsync(cs, run, p[4], "doubao"));
        Assert.Equal("web|primary|∅|retryable_failed|0|∅|1|∅|1|pending|web_collector|held", await TaskStateAsync(cs, run, p[1], "qwen"));
        Assert.Equal("web|primary|∅|pending|0|∅|1|∅|0|pending|web_collector|held", await TaskStateAsync(cs, run, p[1], "ernie"));
        // Possibly sent by an account: the same task and check go on in the web queue, for an account that has not asked it.
        Assert.Equal("web|primary|∅|pending|0|∅|1|∅|1|pending|web_collector|held", await TaskStateAsync(cs, run, p[0], "qwen"));
        Assert.Equal("web|primary|∅|retryable_failed|0|∅|1|∅|1|pending|web_collector|held", await TaskStateAsync(cs, run, p[4], "qwen"));
        Assert.Equal("web|primary|∅|pending|0|∅|1|∅|1|pending|web_collector|held", await TaskStateAsync(cs, run, p[0], "ernie"));
        for (var i = 0; i < untouched.Length; i++) Assert.Equal(before[i], await TaskStateAsync(cs, run, untouched[i].Item1, untouched[i].Item2));
        // Nothing was written off to make room for a new task; nothing is reserved before the slot runs.
        Assert.Equal("880.000|120.000", await CreditsAsync(rig));
        Assert.Equal((15, 0), (await TaskCountAsync(cs, site), await CountAsync(cs, "SELECT COUNT(*) FROM collector_task_transfers WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()))));

        // The same key answers from the slot; another key has to wait for it.
        var slots = await SlotCountAsync(cs, plan);
        var replay = (await BackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillStatus.Queued, 6, 0, 60m, first.DeadlineAt, true), (replay.Status, replay.QueuedCount, replay.RequeuedCount, replay.EstimatedCredits, replay.DeadlineAt, replay.Replayed));
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), Outcome(await BackfillAsync(rig, site, "platform-backfill-0002")));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));

        // The Worker makes exactly the six new checks, reserved, each on the channel its platform is routed to.
        var expanded = await ExpandAsync(rig, plan);
        Assert.Equal("doubao:2 doubao:5 ernie:2 ernie:5 qwen:2 qwen:5", await PairsAsync(cs, expanded.RunId!.Value, [.. p, added]));
        Assert.Equal("doubao:app:primary:web:- doubao:app:primary:web:- ernie:web:primary:-:- ernie:web:primary:-:- qwen:web:primary:app:- qwen:web:primary:app:-", await RoutesAsync(rig, expanded.RunId.Value));
        Assert.Equal("820.000|180.000", await CreditsAsync(rig));
        Assert.Equal((true, 6), await BackfillAsync(rig, site, key) is { } done ? (done.Replayed, done.QueuedCount) : default);

        // From here on there is one open or collected task per pair: a further backfill never makes another one.
        var again = (await BackfillAsync(rig, site, "platform-backfill-0003"))!;
        Assert.Equal((CollectionBackfillStatus.Queued, 0, 13, 2, 0m, (DateTimeOffset?)null), (again.Status, again.QueuedCount, again.RequeuedCount, again.LeasedCount, again.EstimatedCredits, again.DeadlineAt));
        Assert.Equal((slots, 21L), (await SlotCountAsync(cs, plan), await TaskCountAsync(cs, site)));
    });

    // The question may have been sent, nothing came back and there is no backup: the same task is asked again, the old answer no longer counts.
    [AppChannelMySqlFact]
    public Task ALostTaskWithoutABackupIsAskedAgainAndChargedOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("lost");
        var binding = await WebBindAsync(pool, node, "web-ernie", "ernie", $"web-{Guid.NewGuid():N}");
        var (site, _, _, run) = await StartedAsync(rig, 1, "ernie");
        var store = pool.Store(rig.Tenant);
        var old = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
        Assert.Equal("ernie:0:0:1:0:-", Platforms(await BackfillAsync(rig, site, "lost-backfill-0001")));
        await pool.ExecAsync("UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", old.Id.ToString()));
        Assert.Null((await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task);

        Assert.Equal("ernie:0:1:0:0:-", Platforms(await BackfillAsync(rig, site, "lost-backfill-0002")));
        Assert.Equal("pending|running", await pool.RowAsync("SELECT c.status, r.status FROM visibility_checks c JOIN visibility_runs r ON r.id = c.run_id WHERE r.id = UUID_TO_BIN(@id);", ("@id", run.ToString())));
        Assert.Equal(CollectorResultDisposition.Stale, (await store.SubmitResultAsync(WebResult(node, "web-ernie", old))).Disposition);
        // Not by the account that may have asked it; by another one.
        Assert.Null((await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task);
        var other = await WebBindAsync(pool, node, "web-ernie-2", "ernie", $"web-{Guid.NewGuid():N}");
        var again = (await store.LeaseAsync(new AppLeaseCommand(node, other, 120))).Task!;
        Assert.Equal((old.Id, old.CheckId, old.LeaseVersion + 1), (again.Id, again.CheckId, again.LeaseVersion));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-ernie-2", again) with { IdempotencyKey = "lost-again-0001" })).Disposition);
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
        Assert.Equal((CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill), Outcome(await BackfillAsync(rig, site, "lost-backfill-0003")));
    });

    // The same on the backup channel: a cycle uses its backup once, so the task stays there, is asked again and is not moved a second time.
    [AppChannelMySqlFact]
    public Task ATaskLostOnItsBackupStaysThereAndIsAskedAgain() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var rig = Build(pool.Cs, tenant);
        var (node, _) = await pool.NodeAsync("lost2");
        var app = await pool.BindAsync(node, "AVD-1", "doubao");
        var web = await WebBindAsync(pool, node, "web-1", "doubao", $"web-{Guid.NewGuid():N}");
        var (site, _, _, _) = await StartedAsync(rig, 1, "doubao");
        var store = pool.Store(tenant);
        var first = (await store.LeaseAsync(new AppLeaseCommand(node, app, 120))).Task!;
        await store.ReportFailureAsync(new(node, app, AppFailureCode.RateLimited, CollectorPhase.PostSend, new(first.Id, first.LeaseVersion), "sent", DateTimeOffset.UtcNow));
        var lost = (await store.LeaseAsync(new AppLeaseCommand(node, web, 120))).Task!;
        Assert.Equal(first.Id, lost.Id);
        await pool.ExecAsync("UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", lost.Id.ToString()));

        Assert.Equal("doubao:0:1:0:0:-", Platforms(await BackfillAsync(rig, site, "lost2-backfill-0001")));
        Assert.Equal(1, await TaskCountAsync(pool.Cs, site));
        // Late reports of the lost lease change nothing, neither before nor after the task is leased again.
        Assert.Equal(CollectorResultDisposition.Stale, (await store.SubmitResultAsync(WebResult(node, "web-1", lost))).Disposition);
        Assert.Equal(CollectorTaskDisposition.Stale, (await store.ReportFailureAsync(new(node, web, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend,
            new(lost.Id, lost.LeaseVersion), "sent", DateTimeOffset.UtcNow))).TaskDisposition);
        var second = await WebBindAsync(pool, node, "web-2", "doubao", $"web-{Guid.NewGuid():N}");
        var again = (await store.LeaseAsync(new AppLeaseCommand(node, second, 120))).Task!;
        Assert.Equal((lost.Id, lost.LeaseVersion + 1), (again.Id, again.LeaseVersion));
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(new(node, second, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend,
            new(again.Id, again.LeaseVersion), "sent", DateTimeOffset.UtcNow))).TaskDisposition);
        Assert.Equal(CollectorTaskDisposition.Failed, await PlatformTransferSqlTests.UseUpWebAccountsAsync(pool, store, node, "doubao", first.Id, missing: 1));
        Assert.Equal(1, await CountAsync(pool.Cs, "SELECT COUNT(*) FROM collector_task_transfers WHERE task_id = UUID_TO_BIN(@id);", ("@id", first.Id.ToString())));
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
    });

    // PRD 4.1: a cycle uses a backup once. After that a backfill still tries the primary, and that is the end.
    [AppChannelMySqlFact]
    public Task AfterTheBackupWasUsedTheNewTaskIsNeverTransferred() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var rig = Build(pool.Cs, tenant);
        var (node, _) = await pool.NodeAsync("used");
        var app = await pool.BindAsync(node, "AVD-1", "doubao");
        var web = await WebBindAsync(pool, node, "web-1", "doubao", $"web-{Guid.NewGuid():N}");
        var (site, plan, _, _) = await StartedAsync(rig, 1, "doubao");
        var store = pool.Store(tenant);
        AppFailureCommand Failure(Guid binding, AppLeasedTask task, AppFailureCode code) => new(node, binding, code, CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), "sent", DateTimeOffset.UtcNow);
        await store.ReportFailureAsync(Failure(app, (await store.LeaseAsync(new AppLeaseCommand(node, app, 120))).Task!, AppFailureCode.RateLimited));
        var onWeb = (await store.LeaseAsync(new AppLeaseCommand(node, web, 120))).Task!;
        await store.ReportFailureAsync(Failure(web, onWeb, AppFailureCode.CollectionTimeout));
        Assert.Equal(CollectorTaskDisposition.Failed, await PlatformTransferSqlTests.UseUpWebAccountsAsync(pool, store, node, "doubao", onWeb.Id));
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));

        Assert.Equal("doubao:1:0:0:0:-", Platforms(await BackfillAsync(rig, site, "used-backfill-0001")));
        Assert.Equal("doubao:app:primary:-:-", await RoutesAsync(rig, (await ExpandAsync(rig, plan)).RunId!.Value));
        var second = await pool.BindAsync(node, "AVD-2", "doubao");
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, second, 120))).Task!;
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(second, task, AppFailureCode.RateLimited))).TaskDisposition);
        Assert.Equal("-", await TransferOfAsync(pool, task.Id));
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
        // Not a limit on asking: the next backfill makes one more task, again without a backup.
        Assert.Equal("doubao:1:0:0:0:-", Platforms(await BackfillAsync(rig, site, "used-backfill-0002")));
    });

    [AppChannelMySqlFact]
    public Task ANewTaskTakesWhicheverChannelIsAvailableAndNoneIsMadeWithoutOne() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await StartedAsync(rig, 2, "doubao", "kimi", "qwen");
        foreach (var engine in new[] { "doubao", "kimi" }) await WriteOffAsync(rig, run, p[0], engine);
        await TaskOfAsync(cs, run, p[1], "kimi", Waiting);
        await TaskOfAsync(cs, run, p[1], "doubao", Collected);
        foreach (var prompt in p) await TaskOfAsync(cs, run, prompt, "qwen", Collected);
        await PauseAsync(cs, "app", "doubao");
        await PauseAsync(cs, "app", "kimi");
        await PauseAsync(cs, "web", "kimi");

        // kimi has no channel left: its missing pair waits, its open task is still dispatched for when the channel is back.
        var view = (await BackfillAsync(rig, site, "route-backfill-0001"))!;
        Assert.Equal("doubao:1:0:0:0:- kimi:0:1:0:0:PLATFORM_UNAVAILABLE", Platforms(view));
        Assert.Contains("Kimi暂不可用", view.Message, StringComparison.Ordinal);
        Assert.Equal("web|primary|∅|retryable_failed|0|∅|1|∅|1|pending|web_collector|held", await TaskStateAsync(cs, run, p[1], "kimi"));
        Assert.Equal("doubao:web:backup:web:primary_unavailable", await RoutesAsync(rig, (await ExpandAsync(rig, plan)).RunId!.Value));

        // Only kimi is missing by now, and nothing else is: the reason is still the platform.
        await TaskOfAsync(cs, run, p[1], "kimi", Collected);
        await ExecAsync(cs, "UPDATE visibility_checks SET status = 'succeeded' WHERE site_id = UUID_TO_BIN(@site) AND engine = 'doubao' AND status = 'pending';", ("@site", site.ToString()));
        var slots = await SlotCountAsync(cs, plan);
        var none = (await BackfillAsync(rig, site, "route-backfill-0002"))!;
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionBackfillRules.PlatformUnavailableCode, "kimi:0:0:0:0:PLATFORM_UNAVAILABLE"), (none.Status, none.ReasonCode, Platforms(none)));
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionBackfillRules.PlatformUnavailableCode), Outcome(await BackfillAsync(rig, site, "route-backfill-0003", "kimi", full: true)));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
    });

    // ---- Credits ----

    // Eight prompts, seven of them not collected and one waiting for a retry.
    private static async Task<(Guid Site, Guid Plan, Guid[] Prompts, Guid Run)> SevenMissingAsync(Rig rig)
    {
        var (site, plan, p, run) = await StartedAsync(rig, 8, "doubao");
        foreach (var prompt in p[..7]) await WriteOffAsync(rig, run, prompt, "doubao");
        await TaskOfAsync(rig.Cs, run, p[7], "doubao", Waiting);
        return (site, plan, p, run);
    }

    [AppChannelMySqlFact]
    public Task TheBrandBackfillTakesWhatTheBalanceCoversAndTheAdministratorsIsAllOrNothing() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await SevenMissingAsync(rig);
        await SetCreditsAsync(rig, 50m);
        var waiting = await TaskStateAsync(cs, run, p[7], "doubao");
        var slots = await SlotCountAsync(cs, plan);

        // Administrator: 70 credits needed, 50 there: the whole part is left alone, the open task too.
        var admin = (await BackfillAsync(rig, site, "credit-backfill-0001", full: true))!;
        Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 0, 0, 7, 70m), (admin.Status, admin.ReasonCode, admin.QueuedCount, admin.RequeuedCount, admin.SkippedForCredits, admin.EstimatedCredits));
        Assert.Equal((slots, waiting), (await SlotCountAsync(cs, plan), await TaskStateAsync(cs, run, p[7], "doubao")));

        // The brand's own: the first five prompts.
        const string key = "credit-backfill-0002";
        var brand = (await BackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillStatus.Queued, 50m, "doubao:5:1:0:2:CREDIT_INSUFFICIENT"), (brand.Status, brand.EstimatedCredits, Platforms(brand)));
        Assert.Equal("doubao:5:0:0:2:CREDIT_INSUFFICIENT", Platforms(await BackfillAsync(rig, site, key)));
        var slot = await ExpandAsync(rig, plan);
        Assert.Equal("doubao:0 doubao:1 doubao:2 doubao:3 doubao:4", await PairsAsync(cs, slot.RunId!.Value, p));
        Assert.StartsWith("0.000|", await CreditsAsync(rig));
        // Not a single one: nothing new, but the open tasks cost nothing and are dispatched again.
        Assert.Equal("doubao:0:6:0:2:CREDIT_INSUFFICIENT", Platforms(await BackfillAsync(rig, site, "credit-backfill-0003")));
    });

    // The balance dropped between the request and the slot.
    [AppChannelMySqlFact]
    public Task ABalanceSpentBeforeTheSlotRunsCutsTheBrandsAndDropsTheAdministrators() => ConvertedAsync(async (cs, seedTenant) =>
    {
        foreach (var full in new[] { false, true })
        {
            var rig = Build(cs, await seedTenant());
            var (site, plan, p, _) = await SevenMissingAsync(rig);
            const string key = "spent-backfill-0001";
            Assert.Equal("doubao:7:1:0:0:-", Platforms(await BackfillAsync(rig, site, key, full: full)));
            await SetCreditsAsync(rig, 30m);
            var slot = await ExpandAsync(rig, plan);
            var replay = (await BackfillAsync(rig, site, key, full: full))!;
            Assert.True(replay.Replayed);
            if (full)
            {
                Assert.Equal(("skipped", "CREDIT_INSUFFICIENT", (Guid?)null), (slot.Status, slot.SkipCode, slot.RunId));
                Assert.StartsWith("30.000|", await CreditsAsync(rig));
                Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 70m, "doubao:0:0:0:7:CREDIT_INSUFFICIENT"), (replay.Status, replay.ReasonCode, replay.EstimatedCredits, Platforms(replay)));
            }
            else
            {
                Assert.Equal(("completed", "CREDIT_PARTIAL"), (slot.Status, slot.SkipCode));
                Assert.Equal("doubao:0 doubao:1 doubao:2", await PairsAsync(cs, slot.RunId!.Value, p));
                Assert.Equal((CollectionBackfillStatus.Queued, 30m, "doubao:3:0:0:4:CREDIT_INSUFFICIENT"), (replay.Status, replay.EstimatedCredits, Platforms(replay)));
            }
        }
    });

    // Cut by the balance when it was asked for, and not a single credit left when the slot ran: the retry names every pair that is still missing.
    [AppChannelMySqlFact]
    public Task ARetryOfABackfillThatEndedWithoutCreditsNamesEveryMissingPair() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _, _) = await SevenMissingAsync(rig);
        await SetCreditsAsync(rig, 50m);
        const string key = "broke-backfill-0001";
        Assert.Equal("doubao:5:1:0:2:CREDIT_INSUFFICIENT", Platforms(await BackfillAsync(rig, site, key)));
        await SetCreditsAsync(rig, 0m);
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), await ExpandAsync(rig, plan) is var slot ? (slot.Status, slot.SkipCode) : default);
        var replay = (await BackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", true, 70m, "doubao:0:0:0:7:CREDIT_INSUFFICIENT"),
            (replay.Status, replay.ReasonCode, replay.Replayed, replay.EstimatedCredits, Platforms(replay)));
    });

    // ---- What holds a backfill back ----

    [AppChannelMySqlFact]
    public Task NothingNewIsQueuedInTheHalfHourBeforeTheRound() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await StartedAsync(rig, 2, "doubao");
        await WriteOffAsync(rig, run, p[0], "doubao");
        await TaskOfAsync(cs, run, p[1], "doubao", Waiting);
        var now = LaterClock();
        Task NextAsync(int minutes) => ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()),
            ("@at", now.AddMinutes(minutes).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)));
        await NextAsync(30);
        var slots = await SlotCountAsync(cs, plan);
        // The open task is dispatched again all the same.
        Assert.Equal((CollectionBackfillStatus.Queued, "doubao:0:1:0:0:SCHEDULED_SLOT_PENDING"), await BackfillAsync(rig, site, "round-backfill-0001", now: now) is { } near ? (near.Status, Platforms(near)) : default);
        await TaskOfAsync(cs, run, p[1], "doubao", Collected);
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), Outcome(await BackfillAsync(rig, site, "round-backfill-0002", now: now)));
        // Due and not made yet.
        await NextAsync(0);
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), Outcome(await BackfillAsync(rig, site, "round-backfill-0003", now: now)));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        await NextAsync(31);
        Assert.Equal("doubao:1:0:0:0:-", Platforms(await BackfillAsync(rig, site, "round-backfill-0004", now: now)));
    });

    [AppChannelMySqlFact]
    public Task ABrandWithoutMonitoringPausedOrNotDueYetIsNotBackfilled() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var idle = await SeedBrandAsync(cs, rig.Tenant, "未开启", follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedPromptAsync(cs, idle, "哪个记账工具好用？", 1);
        Assert.Null(await BackfillAsync(rig, idle, "held-backfill-0001"));
        await SeedTargetsAsync(rig, idle, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.MonitoringNotStarted), Outcome(await BackfillAsync(rig, idle, "held-backfill-0002")));
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", idle.ToString())));

        var (site, plan, p, run) = await StartedAsync(rig, 1, "doubao");
        await WriteOffAsync(rig, run, p[0], "doubao");
        Assert.Null(await BackfillAsync(rig, site, "held-backfill-0003", "qwen"));
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        Assert.Equal((CollectionBackfillStatus.Skipped, "MONITORING_PAUSED"), Outcome(await BackfillAsync(rig, site, "held-backfill-0004")));
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = TRUE WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));

        // A platform whose first round is still ahead: never collected before it.
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Weekly, DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "deepseek");
        Assert.Equal((CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill), Outcome(await BackfillAsync(rig, site, "held-backfill-0005", "deepseek")));
        Assert.Equal("doubao:1:0:0:0:-", Platforms(await BackfillAsync(rig, site, "held-backfill-0006")));

        var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => BackfillAsync(rig, Guid.NewGuid(), "held-backfill-0007"));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), (missing.Code, missing.StatusCode));
        // Not converted (094 rolled back): the domestic platforms are not scheduled, nothing applies.
        await ExecAsync(cs, "UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = UTC_TIMESTAMP(6);");
        Assert.Null(await BackfillAsync(rig, site, "held-backfill-0008"));
    });

    // What the 国内 API collected in the week of the conversion counts for a backfill too.
    [AppChannelMySqlFact]
    public Task AnAnswerOfTheFormerApiIsNotBackfilled() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await StartedAsync(rig, 2, "doubao");
        foreach (var prompt in p) await WriteOffAsync(rig, run, prompt, "doubao");
        await SeedApiCheckAsync(rig, site, p[0], "succeeded", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        await ExecAsync(cs, "UPDATE platform_conversion_state SET converted_at = UTC_TIMESTAMP(6);");
        // Also when neither channel is available: only the other pair is waiting for one.
        await PauseAsync(cs, "app", "doubao");
        await PauseAsync(cs, "web", "doubao");
        Assert.Equal((CollectionBackfillStatus.Skipped, CollectionBackfillRules.PlatformUnavailableCode), Outcome(await BackfillAsync(rig, site, "api-backfill-0001")));
        await ResumeAppAsync(cs, "doubao");
        Assert.Equal("doubao:1:0:0:0:-", Platforms(await BackfillAsync(rig, site, "api-backfill-0002")));
        Assert.Equal("doubao:1", await PairsAsync(cs, (await ExpandAsync(rig, plan)).RunId!.Value, p));
    });

    // A frozen tenant's cycle that was skipped is not collected again by itself after the restore, but it may be backfilled. A backfill slot the
    // freeze overtook is skipped, its key says so, another key queues again.
    [AppChannelMySqlFact]
    public Task AfterAFreezeABackfillIsAcceptedAndAFrozenBackfillSlotIsReportedByItsKey() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        Task StatusAsync(string status) => ExecAsync(cs, "UPDATE tenants SET status = @status WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()), ("@status", status));
        var (site, plan, p) = await BrandAsync(rig, MonitoringFrequency.Weekly, 2, "doubao");
        await ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await ExecAsync(cs, "UPDATE schedule_slots SET skip_code = @code WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()), ("@code", TenantFreeze.Code));
        Assert.Null(await InstantAsync(rig, site, plan));

        const string key = "freeze-backfill-0001";
        Assert.Equal("doubao:2:0:0:0:-", Platforms(await BackfillAsync(rig, site, key)));
        await StatusAsync("frozen");
        Assert.Equal(("skipped", TenantFreeze.Code), await ExpandAsync(rig, plan) is var frozen ? (frozen.Status, frozen.SkipCode) : default);
        await StatusAsync("active");
        var replay = (await BackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillStatus.Skipped, TenantFreeze.Code, true, TenantFreeze.SlotMessage), (replay.Status, replay.ReasonCode, replay.Replayed, replay.Message));
        Assert.Equal("1000.000|0.000", await CreditsAsync(rig));
        Assert.Equal("doubao:2:0:0:0:-", Platforms(await BackfillAsync(rig, site, "freeze-backfill-0002")));
        Assert.Equal("doubao:0 doubao:1", await PairsAsync(cs, (await ExpandAsync(rig, plan)).RunId!.Value, p));
    });

    // ---- The entries ----

    // Foreign and domestic are one result: foreign first, all or nothing, then the domestic part with what is left.
    [AppChannelMySqlFact]
    public Task ForeignAndDomesticShareTheBalanceAndTheAdministratorSeesAPartialResult() => ConvertedAsync(async (cs, seedTenant) =>
    {
        foreach (var admin in new[] { false, true })
        {
            var rig = Build(cs, await seedTenant());
            var site = await SeedBrandAsync(cs, rig.Tenant, "国内国外", follows: false, locale: "zh-CN", created: "2026-06-20");
            await rig.PutAsync(site, new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US"));
            await SeedTargetsAsync(rig, site, MonitoringFrequency.Weekly, DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "doubao", "qwen");
            for (var i = 1; i <= 2; i++) await SeedPromptAsync(cs, site, $"第 {i} 条：哪个记账工具好用？", i);
            // Starting creates today's initial foreign run; its checks failed. The domestic instant slot never ran.
            await rig.Service.EnsureAsync(rig.Tenant, site);
            await ParkAsync(rig, site);
            await ExecAsync(cs, """
                UPDATE visibility_checks SET status = 'failed', error_code = 'CLORO_TASK_FAILED' WHERE site_id = UUID_TO_BIN(@site);
                UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);
                UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 2 DAY WHERE site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString()));
            await SetCreditsAsync(rig, 50m);
            var actor = Guid.NewGuid();
            try
            {
                const string key = "mixed-backfill-0001";
                var coverage = new CollectionCoverageService(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant), rig.Service);
                var global = new GlobalBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
                async Task<CollectionBackfillView> CallAsync() => admin
                    ? Assert.Single((await global.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [rig.Tenant], LaterClock(), default)).Items).Result
                    : await coverage.BackfillAsync(rig.Tenant, site, key, LaterClock(), default);
                // 20 of the 50 credits go to ChatGPT; the four domestic pairs would need 40.
                var view = await CallAsync();
                Assert.Equal(admin ? (CollectionBackfillStatus.Partial, "CREDIT_INSUFFICIENT", 2, 4, 20m) : (CollectionBackfillStatus.Queued, null, 5, 1, 50m),
                    (view.Status, view.ReasonCode, view.QueuedCount, view.SkippedForCredits, view.EstimatedCredits));
                Assert.Equal(admin ? "doubao:0:0:0:2:CREDIT_INSUFFICIENT qwen:0:0:0:2:CREDIT_INSUFFICIENT chatgpt:2:0:0:0:-"
                    : "doubao:2:0:0:0:- qwen:1:0:0:1:CREDIT_INSUFFICIENT chatgpt:2:0:0:0:-", Platforms(view));
                Assert.StartsWith("30.000|", await CreditsAsync(rig));
                var retry = await CallAsync();
                Assert.Equal((true, view.QueuedCount), (retry.Replayed, retry.QueuedCount));
                Assert.StartsWith("30.000|", await CreditsAsync(rig));

                // Topped up, the same key: the part refused before is queued now, so this is no replay.
                if (!admin) continue;
                await SetCreditsAsync(rig, 1000m);
                var topped = await CallAsync();
                Assert.Equal((CollectionBackfillStatus.Queued, false, "doubao:2:0:0:0:- qwen:2:0:0:0:- chatgpt:2:0:0:0:-"), (topped.Status, topped.Replayed, Platforms(topped)));
                // The audit counts what each call really dispatched: 2, nothing (no row), 4.
                Assert.Equal(["2", "4"], (await RowsAsync(cs, "SELECT JSON_EXTRACT(after_json, '$.queuedCount') FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;",
                    ("@actor", actor.ToString()))).Select(row => row[0]));
            }
            finally { await DropAuditAsync(cs, actor); }
        }
    });

    // The foreign plan of the brand has no say in the backfill of a domestic model, and the other way round.
    [AppChannelMySqlFact]
    public Task TheModelBackfillOfOneSideIgnoresTheStateOfTheOther() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await StartedAsync(rig, 1, "doubao");
        await WriteOffAsync(rig, run, p[0], "doubao");
        await rig.PutAsync(site, new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US"));
        await ExecAsync(cs, """
            UPDATE site_targets SET enabled = TRUE, frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site) AND engine = 'doubao';
            UPDATE collection_schedules SET enabled = TRUE, next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 2 DAY WHERE id = UUID_TO_BIN(@plan);
            """, ("@site", site.ToString()), ("@plan", plan.ToString()));
        var service = new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var actor = Guid.NewGuid();
        async Task<CollectionBackfillView> CallAsync(string engine)
            => Assert.Single((await service.BackfillTodayAsync(engine, TestAudit.Actor(actor), null, null, [rig.Tenant], LaterClock(), default)).Items).Result;
        try
        {
            // No main plan: ChatGPT says so, doubao does not.
            await ExecAsync(cs, "UPDATE collection_schedules SET name = CONCAT(name, ':parked') WHERE site_id = UUID_TO_BIN(@site) AND id <> UUID_TO_BIN(@plan);", ("@site", site.ToString()), ("@plan", plan.ToString()));
            Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.MonitoringNotStarted), Outcome(await CallAsync("chatgpt")));
            var view = await CallAsync("doubao");
            Assert.Equal((CollectionBackfillStatus.Queued, (string?)null, "doubao:1:0:0:0:-"), (view.Status, view.ReasonCode, Platforms(view)));
            Assert.DoesNotContain("国外", view.Message, StringComparison.Ordinal);
        }
        finally { await DropAuditAsync(cs, actor); }
    });

    [AppChannelMySqlFact]
    public Task TheModelBackfillTakesOnlyThatPlatformAndRetriesByItsKey() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await StartedAsync(rig, 2, "doubao", "ernie");
        await WriteOffAsync(rig, run, p[0], "doubao");
        await WriteOffAsync(rig, run, p[0], "ernie");
        var service = new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var actor = Guid.NewGuid();
        async Task<CollectionBackfillView> CallAsync(string engine, string? key)
        {
            var view = await service.BackfillTodayAsync(engine, TestAudit.Actor(actor), null, key, [rig.Tenant], LaterClock(), default);
            Assert.Equal(engine, view.Engine);
            return Assert.Single(view.Items).Result;
        }
        try
        {
            var first = await CallAsync("ernie", "model-backfill-0001");
            Assert.Equal((CollectionBackfillStatus.Queued, "ernie:1:1:0:0:-"), (first.Status, Platforms(first)));
            var snapshot = JsonDocument.Parse(await RowAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';",
                ("@plan", plan.ToString()))).RootElement;
            Assert.Equal(["ernie"], snapshot.GetProperty("targets").EnumerateArray().Select(target => target.GetProperty("engine").GetString()));
            Assert.True(snapshot.GetProperty("backfill").GetProperty("requireFullCredits").GetBoolean());
            Assert.Equal((true, 1), await CallAsync("ernie", "model-backfill-0001") is var retry ? (retry.Replayed, retry.QueuedCount) : default);
            Assert.Equal("ernie:0", await PairsAsync(cs, (await ExpandAsync(rig, plan)).RunId!.Value, p));
            // Another click the same day, without a key: only what is still open.
            Assert.Equal("ernie:0:2:0:0:-", Platforms(await CallAsync("ernie", null)));

            // The web switch closed: ernie has no other channel. doubao is untouched by all of it and goes out on its own call.
            await ExecAsync(cs, "UPDATE visibility_checks SET status = 'cancelled' WHERE site_id = UUID_TO_BIN(@site) AND engine = 'ernie'; UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';",
                ("@site", site.ToString()));
            ModelVisibilityStore.Invalidate(rig.Database);
            Assert.Equal((CollectionBackfillStatus.Skipped, CollectionBackfillRules.PlatformUnavailableCode), Outcome(await CallAsync("ernie", null)));
            Assert.Equal("doubao:1:1:0:0:-", Platforms(await CallAsync("doubao", null)));
        }
        finally { await DropAuditAsync(cs, actor); }
    });
}
