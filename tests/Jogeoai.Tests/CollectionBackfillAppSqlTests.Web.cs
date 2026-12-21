using System.Data;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页端补采（Trellis 12-21-web-channel-monitoring，design §6）：按模型「补采今日」与全局补采覆盖网页端。已成功的不动；网页节点持有有效租约的跳过并计入
/// 「正在采集中」；从未发出的任务（从未被领取、每次失败都是未发送）原地重新下发；可能已发出的（租约过期未提交、发送状态未知 / 已发送）绝不原地重置，
/// 先在品牌锁之前单独的事务里按未采集收尾、退回积分，再由补采时隙新建任务重问；没有任务的组合新排；新组合需要「组合数 × 10」，不足时只跳过网页端部分；
/// 同一幂等键按渠道重放；只有网页端目标的文心按模型补采时 API / App 部分不适用；补采主事务不锁积分账户（与时隙展开不死锁）。
/// 隔离库须已执行 001–091；网页采集开关只在用例期间打开。时刻按今天的真实日期驱动（同 App 补采用例）。
/// </summary>
public sealed partial class CollectionBackfillAppSqlTests
{
    // A web case on its own tenants with the web switch open; the device attempt rows (keyed by task only) are removed before the
    // tenant cleanup counts every table.
    private static Task WebCaseAsync(Func<string, Func<Task<Guid>>, Task> body) => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var tenants = new List<Guid>();
        try
        {
            await body(cs, async () =>
            {
                var tenant = await seedTenant();
                tenants.Add(tenant);
                return tenant;
            });
        }
        finally
        {
            foreach (var tenant in tenants)
                await ExecAsync(cs, """
                    DELETE a FROM collector_app_device_attempts a JOIN collector_tasks t ON t.id = a.task_id WHERE t.tenant_id = UUID_TO_BIN(@tenant);
                    """, ("@tenant", tenant.ToString()));
        }
    });

    private static Task<CollectionBackfillAppResult?> WebBackfillAsync(Rig rig, Guid site, string key, string? engine = null)
        => AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, rig.Tenant, site, true, ModelBackfillTodayRules.KeyDigest(key), default,
            LaterClock(), onlyEngine: engine, requireFullCredits: true, channel: CycleChannel.Web);

    // A web brand with monitoring started and its first instant slot expanded; returns the brand, the web plan, the prompts and the run.
    private static async Task<(Guid Site, Guid Plan, Guid[] Prompts, Guid Run)> WebStartedAsync(Rig rig, string name, int prompts, params string[] engines)
    {
        var (site, plan, ids) = await WebBrandAsync(rig, name, prompts, engines);
        var slot = await PendingSlotAsync(rig, plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        return (site, plan, ids, await SlotRunAsync(rig.Cs, slot.Id));
    }

    // One device attempt of the pair's task (lease version 1, the lease long over): failed with the send state, or never reported.
    private static Task AttemptAsync(string cs, Guid run, Guid prompt, string engine, string? sendState, bool failed)
        => ExecAsync(cs, """
            INSERT INTO collector_app_device_attempts (task_id, lease_version, binding_id, node_id, device_id, leased_at, lease_until, sent_at,
                failure_code, send_state, failed_at)
            SELECT t.id, 1, UUID_TO_BIN(UUID()), 'web-node-1', 'web-account-1', UTC_TIMESTAMP(6) - INTERVAL 30 MINUTE,
                   UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE, IF(@state = 'sent', UTC_TIMESTAMP(6) - INTERVAL 25 MINUTE, NULL),
                   IF(@failed, 'collection_timeout', NULL), @state, IF(@failed, UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE, NULL)
            FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine), ("@state", sendState), ("@failed", failed));

    private static Task<string> CheckOfAsync(string cs, Guid run, Guid prompt, string engine)
        => RowAsync(cs, """
            SELECT CONCAT_WS('|', t.status, c.status, COALESCE(i.status, '-')) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            LEFT JOIN monitoring_credit_items i ON i.check_id = c.id
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt) AND t.platform_code = @engine;
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@engine", engine));

    private static async Task<decimal> AvailableAsync(string cs, Guid tenant)
        => decimal.Parse(await RowAsync(cs, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString())), System.Globalization.CultureInfo.InvariantCulture);

    private const string LiveLease = """
        t.status = 'leased', t.lease_owner = 'web-node-live', t.lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, t.attempt_count = 1,
        c.status = 'running'
        """;

    [AppChannelMySqlFact]
    public Task WebPairsAreRequeuedOnlyWhenNeverSentAndAPossiblySentPairIsClosedThenAskedAgainUnderANewTask() => WebCaseAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await WebStartedAsync(rig, "网页补采", 4, "doubao", "deepseek");
        Assert.Equal(8, (await RunPairsAsync(cs, run)).Length);
        // doubao: 1 collected; 2 a not-sent failure waiting out a backoff; 3 queued, never leased, with a block reason; 4 a live lease.
        await TaskOfAsync(cs, run, p[0], "doubao", "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(cs, run, p[1], "doubao", """
            t.status = 'retryable_failed', t.failure_count = 1, t.attempt_count = 1, t.last_error_code = 'collection_timeout',
            t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE
            """);
        await AttemptAsync(cs, run, p[1], "doubao", "not_sent", failed: true);
        await TaskOfAsync(cs, run, p[2], "doubao", "t.last_block_reason = 'binding_stopped', t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE");
        await TaskOfAsync(cs, run, p[3], "doubao", LiveLease);
        // deepseek: 1 a lease that ran out without a report (may have been sent); 2 waiting for a retry after an unknown send state;
        // 3 written off; 4 queued, never leased.
        await TaskOfAsync(cs, run, p[0], "deepseek", """
            t.status = 'collecting', t.lease_owner = 'web-node-gone', t.lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """);
        await AttemptAsync(cs, run, p[0], "deepseek", null, failed: false);
        await TaskOfAsync(cs, run, p[1], "deepseek", "t.status = 'retryable_failed', t.failure_count = 1, t.attempt_count = 1");
        await AttemptAsync(cs, run, p[1], "deepseek", "unknown", failed: true);
        await TaskOfAsync(cs, run, p[2], "deepseek", WrittenOff);
        // 5: added after the expansion, no task on either platform.
        var added = await SeedPromptAsync(cs, site, "第 5 条：家庭理财软件推荐？", 5);
        var live = await TaskStateAsync(cs, site, p[3], "doubao");
        var tasks = await TaskCountAsync(cs, site);
        var balance = await AvailableAsync(cs, rig.Tenant);
        Assert.Equal("collecting|running|held", await CheckOfAsync(cs, run, p[0], "deepseek"));

        const string key = "web-backfill-key-0001";
        var first = (await WebBackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 5, 50m, (string?)null, false, 3, 1),
            (first.Status, first.PairCount, first.EstimatedCredits, first.ReasonCode, first.Replayed, first.RequeuedCount, first.LeasedCount));
        Assert.Empty(first.PausedPlatforms);
        Assert.NotNull(first.SlotId);
        Assert.Contains("已排入网页端补采：5 个组合", first.Message, StringComparison.Ordinal);
        Assert.Contains("其中 2 个组合上次可能已发出但没有采到", first.Message, StringComparison.Ordinal);
        Assert.Contains("1 个组合正在采集中", first.Message, StringComparison.Ordinal);

        // Never sent: requeued in place (leasable now, block reason and failure count cleared, status and attempts kept).
        Assert.StartsWith("retryable_failed|0|-|1|-|-|", await TaskStateAsync(cs, site, p[1], "doubao"));
        Assert.StartsWith("pending|0|-|1|-|-|", await TaskStateAsync(cs, site, p[2], "doubao"));
        Assert.StartsWith("pending|0|-|1|-|-|", await TaskStateAsync(cs, site, p[3], "deepseek"));
        // The live lease is untouched; the collected pair too.
        Assert.Equal(live, await TaskStateAsync(cs, site, p[3], "doubao"));
        Assert.Equal("succeeded|succeeded|held", await CheckOfAsync(cs, run, p[0], "doubao"));
        // Possibly sent: never reset, closed as not collected, the reservation of each released (20 credits back), no task created yet.
        Assert.Equal("terminal_failed|cancelled|released", await CheckOfAsync(cs, run, p[0], "deepseek"));
        Assert.Equal("terminal_failed|cancelled|released", await CheckOfAsync(cs, run, p[1], "deepseek"));
        Assert.Equal(balance + 20m, await AvailableAsync(cs, rig.Tenant));
        Assert.Equal(tasks, await TaskCountAsync(cs, site));

        // Same key: the same web slot, nothing requeued or closed again; another key while it is pending: the scheduled collection is in progress.
        var slots = await SlotCountAsync(cs, plan);
        var replay = (await WebBackfillAsync(rig, site, key))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, first.SlotId, 5, 50m, true, 0), (replay.Status, replay.SlotId, replay.PairCount,
            replay.EstimatedCredits, replay.Replayed, replay.RequeuedCount));
        var other = (await WebBackfillAsync(rig, site, "web-backfill-key-0002"))!;
        Assert.Equal((CollectionBackfillAppStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (other.Status, other.ReasonCode));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));

        // The Worker expands it: new web node checks for the two closed pairs, the written-off one and the new prompt, reserved upfront.
        var pending = await PendingSlotAsync(rig, plan);
        Assert.Equal(first.SlotId, pending.Id);
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        var backfillRun = await SlotRunAsync(cs, pending.Id);
        Assert.Equal(Pairs((p[0], "deepseek"), (p[1], "deepseek"), (p[2], "deepseek"), (added, "doubao"), (added, "deepseek")),
            await RunPairsAsync(cs, backfillRun));
        Assert.Equal(["consumer_web|web_node|web_collector"], (await RowsAsync(cs, """
            SELECT DISTINCT CONCAT_WS('|', t.channel, t.required_web_executor, c.provider) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run);
            """, ("@run", backfillRun.ToString()))).Select(row => row[0]));
        Assert.Equal(tasks + 5, await TaskCountAsync(cs, site));
        Assert.Equal(balance + 20m - 50m, await AvailableAsync(cs, rig.Tenant));

        // A second backfill only requeues what is still open and never sent (the five new tasks among them); no slot, no task.
        var again = (await WebBackfillAsync(rig, site, "web-backfill-key-0003"))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, (Guid?)null, 0, 8, 1), (again.Status, again.SlotId, again.PairCount, again.RequeuedCount, again.LeasedCount));
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        Assert.Equal(tasks + 5, await TaskCountAsync(cs, site));
    });

    // Live leases alone: nothing to backfill, counted as in progress; a model filter keeps that platform only.
    [AppChannelMySqlFact]
    public Task WebLiveLeasesAloneAreNothingToBackfillAndTheEngineFilterKeepsThatPlatform() => WebCaseAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await WebStartedAsync(rig, "网页正在采", 1, "doubao", "deepseek");
        await TaskOfAsync(cs, run, p[0], "doubao", LiveLease);
        await TaskOfAsync(cs, run, p[0], "deepseek", WrittenOff);
        var slots = await SlotCountAsync(cs, plan);

        var busy = (await WebBackfillAsync(rig, site, "web-backfill-busy-01", "doubao"))!;
        Assert.Equal((CollectionBackfillAppStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, 0, 0, 1),
            (busy.Status, busy.ReasonCode, busy.PairCount, busy.RequeuedCount, busy.LeasedCount));
        Assert.Contains("当前周期没有缺失的网页端组合，1 个组合正在采集中", busy.Message, StringComparison.Ordinal);
        Assert.Equal(slots, await SlotCountAsync(cs, plan));
        // No web target of the model: not applicable.
        Assert.Null(await WebBackfillAsync(rig, site, "web-backfill-busy-02", "kimi"));

        var queued = (await WebBackfillAsync(rig, site, "web-backfill-busy-03", "deepseek"))!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1, 10m), (queued.Status, queued.PairCount, queued.EstimatedCredits));
        Assert.True(await rig.Schedules.ProcessSlotAsync(await PendingSlotAsync(rig, plan), rig.Runs));
        Assert.Equal(Pairs((p[0], "deepseek")), await RunPairsAsync(cs, await SlotRunAsync(cs, queued.SlotId!.Value)));
    });

    // The web balance is judged on its own: not enough for the web batch skips the brand's web part only (the open web task is not requeued
    // either); the App part is queued. The same call key replays per channel: after a top-up the web part is queued under the same key.
    [AppChannelMySqlFact]
    public Task TheGlobalBackfillSkipsOnlyTheWebPartWithoutCreditsAndReplaysEachChannelOnItsOwn() => WebCaseAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "App 与网页端补采", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "deepseek");
        var p = new[] { await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1), await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2),
            await SeedPromptAsync(cs, site, "家庭理财软件推荐？", 3) };
        var (appPlan, appRun) = await StartAndExpandAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        var webSlot = await PendingSlotAsync(rig, webPlan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(webSlot, rig.Runs));
        var webRun = await SlotRunAsync(cs, webSlot.Id);
        // App: one pair written off. Web: two written off, one queued and never leased (waiting out a backoff).
        await TaskOfAsync(cs, appRun, p[0], "doubao", WrittenOff);
        await TaskOfAsync(cs, webRun, p[0], "deepseek", WrittenOff);
        await TaskOfAsync(cs, webRun, p[1], "deepseek", WrittenOff);
        await TaskOfAsync(cs, webRun, p[2], "deepseek", "t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE");
        var waiting = await TaskStateAsync(cs, site, p[2], "deepseek");
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 15 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var (appSlots, webSlots) = (await SlotCountAsync(cs, appPlan), await SlotCountAsync(cs, webPlan));
        var service = new GlobalBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var actor = Guid.NewGuid();
        try
        {
            const string key = "global-web-backfill-0001";
            var first = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((1, 1, 0, 0, 1, 0), (first.BrandCount, first.AppQueued, first.WebQueued, first.WebRequeued, first.CreditInsufficient, first.Replayed));
            var item = Assert.Single(first.Items);
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, item.Api.Status);
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1), (item.App.Status, item.App.PairCount));
            Assert.Equal((ModelBackfillChannelStatus.Skipped, "CREDIT_INSUFFICIENT", 2, 20m, 0),
                (item.Web.Status, item.Web.ReasonCode, item.Web.PairCount, item.Web.EstimatedCredits, item.Web.RequeuedCount));
            Assert.Contains("本次需要 20 积分", item.Web.Message, StringComparison.Ordinal);
            Assert.Equal((appSlots + 1, webSlots), (await SlotCountAsync(cs, appPlan), await SlotCountAsync(cs, webPlan)));
            Assert.Equal(waiting, await TaskStateAsync(cs, site, p[2], "deepseek"));

            // Topped up, the same call key: the App slot is replayed, the web part (no slot of that key yet) is queued now.
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 1000 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
            var second = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((0, 1, 1, 1, 0), (second.AppQueued, second.WebQueued, second.WebRequeued, second.Replayed, second.CreditInsufficient));
            var web = Assert.Single(second.Items).Web;
            Assert.Equal((ModelBackfillChannelStatus.Queued, 2, 20m, 1, false), (web.Status, web.PairCount, web.EstimatedCredits, web.RequeuedCount, web.Replayed));
            Assert.StartsWith("pending|0|-|1|", await TaskStateAsync(cs, site, p[2], "deepseek"));
            Assert.Equal(webSlots + 1, await SlotCountAsync(cs, webPlan));

            // The same key once more: both channels replay their own slot, nothing new.
            var third = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [rig.Tenant], LaterClock(), default);
            Assert.Equal((0, 0, 0, 2), (third.AppQueued, third.WebQueued, third.WebRequeued, third.Replayed));
            Assert.True(Assert.Single(third.Items).Web.Replayed);
            Assert.Equal((appSlots + 1, webSlots + 1), (await SlotCountAsync(cs, appPlan), await SlotCountAsync(cs, webPlan)));

            // Audit: one row per call that dispatched something, the web counts included.
            var audit = await RowsAsync(cs, "SELECT CAST(after_json AS CHAR) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;",
                ("@actor", actor.ToString()));
            Assert.Equal(2, audit.Count);
            var after = System.Text.Json.JsonDocument.Parse(audit[1][0]!).RootElement;
            Assert.Equal((1, 1), (after.GetProperty("webQueued").GetInt32(), after.GetProperty("webRequeued").GetInt32()));
        }
        finally { await DropAuditAsync(cs, actor); }
    });

    // 文心 has a web target only: the per-model backfill leaves API and App not applicable and queues the web pair; with the web switch
    // closed the web part is not applicable either.
    [AppChannelMySqlFact]
    public Task AWebOnlyErnieBrandIsBackfilledPerModelOnTheWebChannelOnly() => WebCaseAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, p, run) = await WebStartedAsync(rig, "只有文心网页端", 1, "ernie");
        await TaskOfAsync(cs, run, p[0], "ernie", WrittenOff);
        var slots = await SlotCountAsync(cs, plan);
        var service = new ModelBackfillTodayService(rig.Database, rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var actor = Guid.NewGuid();
        try
        {
            await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';");
            ModelVisibilityStore.Invalidate(rig.Database);
            var closed = await service.BackfillTodayAsync("ernie", TestAudit.Actor(actor), null, null, [rig.Tenant], LaterClock(), default);
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, Assert.Single(closed.Items).Web.Status);
            Assert.Equal(slots, await SlotCountAsync(cs, plan));
            await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = TRUE WHERE channel = 'web';");
            ModelVisibilityStore.Invalidate(rig.Database);

            var view = await service.BackfillTodayAsync("ernie", TestAudit.Actor(actor), null, "ernie-backfill-0001", [rig.Tenant], LaterClock(), default);
            Assert.Equal(("ernie", 1, 0, 0, 1, 0), (view.Engine, view.BrandCount, view.ApiStarted, view.AppQueued, view.WebQueued, view.Skipped));
            var item = Assert.Single(view.Items);
            Assert.Equal((ModelBackfillChannelStatus.NotApplicable, ModelBackfillChannelStatus.NotApplicable), (item.Api.Status, item.App.Status));
            Assert.Equal((ModelBackfillChannelStatus.Queued, 1, 10m, false), (item.Web.Status, item.Web.PairCount, item.Web.EstimatedCredits, item.Web.Replayed));
            Assert.Equal(slots + 1, await SlotCountAsync(cs, plan));
            var replay = Assert.Single((await service.BackfillTodayAsync("ernie", TestAudit.Actor(actor), null, "ernie-backfill-0001", [rig.Tenant],
                LaterClock(), default)).Items).Web;
            Assert.Equal((ModelBackfillChannelStatus.Queued, true), (replay.Status, replay.Replayed));
            var pending = await PendingSlotAsync(rig, plan);
            Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
            Assert.Equal(Pairs((p[0], "ernie")), await RunPairsAsync(cs, await SlotRunAsync(cs, pending.Id)));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = TRUE WHERE channel = 'web';");
            ModelVisibilityStore.Invalidate(rig.Database);
            await DropAuditAsync(cs, actor);
        }
    });

    // Review #5: closing a possibly-sent web task takes the credit account in its own transaction before the site lock, and the backfill's
    // main transaction never takes the account. While another transaction (as a slot expansion does) holds the account and then asks for the
    // brand's site row, the backfill waits for the account without holding the site: no deadlock, both finish.
    [AppChannelMySqlFact]
    public Task AWebBackfillWaitingForTheCreditAccountDoesNotHoldTheSiteLock() => WebCaseAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, _, p, run) = await WebStartedAsync(rig, "网页补采加锁顺序", 1, "deepseek");
        await TaskOfAsync(cs, run, p[0], "deepseek", """
            t.status = 'leased', t.lease_owner = 'web-node-gone', t.lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """);
        await AttemptAsync(cs, run, p[0], "deepseek", null, failed: false);

        await using var other = new MySqlConnection(cs);
        await other.OpenAsync();
        await using (var timeout = new MySqlCommand("SET SESSION innodb_lock_wait_timeout = 10;", other)) await timeout.ExecuteNonQueryAsync();
        await using var tx = await other.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (var account = new MySqlCommand("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;", other, tx))
        {
            account.Parameters.AddWithValue("@tenant", rig.Tenant.ToString());
            await account.ExecuteScalarAsync();
        }
        var backfill = Task.Run(() => WebBackfillAsync(rig, site, "web-backfill-lock-01"));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.False(backfill.IsCompleted);
        // The site row is free: the backfill is waiting for the account in its closing transaction.
        await using (var siteLock = new MySqlCommand("SELECT id FROM sites WHERE id = UUID_TO_BIN(@site) FOR UPDATE;", other, tx))
        {
            siteLock.Parameters.AddWithValue("@site", site.ToString());
            Assert.NotNull(await siteLock.ExecuteScalarAsync());
        }
        await tx.CommitAsync();

        var result = (await backfill)!;
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1, 0), (result.Status, result.PairCount, result.RequeuedCount));
        Assert.Equal("terminal_failed|cancelled|released", await CheckOfAsync(cs, run, p[0], "deepseek"));
    });
}
