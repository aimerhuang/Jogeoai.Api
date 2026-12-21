using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页端计划（Trellis 12-21-web-channel-monitoring，design §4 / §5）：常规时隙生成 consumer_web + web_node 任务（web_collector 检测，
/// 截止为下一轮前 30 分钟），在展开时整批预留，单独判断余额并让位于同轮主计划与 App；同一平台上 App 与网页的覆盖互不影响；
/// 网页覆盖按「本周期内已有任务」判断，提高频率当天不重新排队。隔离库须已执行 001–091，网页采集开关只在用例期间打开（<see cref="OpenWebChannelAsync"/>）。
/// 网页目标由 SQL 直接写入（保存路径属于另一个工作流），网页计划由 <see cref="WebMonitoringPlan.ReconcileAsync"/> 建立。
/// </summary>
public sealed partial class AppCycleRunSqlTests
{
    internal static string WebKey(string engine) => CollectionIdentity.WebTargetKey(engine);

    /// <summary>
    /// 打开隔离库的「网页采集」开关，返回恢复原状的回调（缺行时删掉插入的行）。只在用例运行期间打开：其他用例（例如引导的系统基线）
    /// 按开关关闭时的目录核对结果。随后让本进程的排除缓存失效。
    /// </summary>
    internal static async Task<Func<Task>> OpenWebChannelAsync(string cs)
    {
        var before = await RowsAsync(cs, "SELECT enabled + 0 FROM collection_channel_switches WHERE channel = 'web';");
        await ExecAsync(cs, """
            INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at) VALUES ('web', TRUE, NULL, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE enabled = TRUE;
            """);
        ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        return async () =>
        {
            if (before.Count == 0) await ExecAsync(cs, "DELETE FROM collection_channel_switches WHERE channel = 'web';");
            else await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = 'web';", ("@enabled", before[0][0] == "1"));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        };
    }

    /// <summary><see cref="AppSiteTargetsSqlTests.IsolatedAsync"/>，用例期间网页采集开关打开。</summary>
    internal static Task WebIsolatedAsync(Func<string, Func<Task<Guid>>, Task> body) => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var restore = await OpenWebChannelAsync(cs);
        try { await body(cs, seedTenant); }
        finally { await restore(); }
    });

    /// <summary>为品牌写入启用的网页端目标（锚点 2000-01-03 周一）。</summary>
    internal static async Task SeedWebTargetsAsync(string cs, Guid tenant, Guid site, MonitoringFrequency frequency, params string[] engines)
    {
        foreach (var engine in engines)
            await ExecAsync(cs, """
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled,
                    monitoring_enabled_at, answer_mode, frequency, frequency_anchor, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'web_collector', @engine, 'consumer_web', 'CN', 'zh-CN',
                    @key, TRUE, UTC_TIMESTAMP(6), NULL, @frequency, '2000-01-03', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@engine", engine),
                ("@key", WebKey(engine)), ("@frequency", MonitoringFrequencyRules.ToStorage(frequency)));
    }

    /// <summary>开启品牌的网页端监控（starting = true）并返回网页端计划。</summary>
    internal static async Task<Guid> StartWebAsync(Rig rig, Guid site)
    {
        await WebMonitoringPlan.ReconcileAsync(rig.Database, rig.Tenant, site, true, default);
        return Guid.Parse(await RowAsync(rig.Cs, "SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;",
            ("@site", site.ToString()), ("@name", PromptMonitoringIdentity.WebScheduleName)));
    }

    /// <summary>一个只有网页端目标的品牌：建品牌、写目标、写提问、开启网页端监控；返回品牌、网页端计划与提问。</summary>
    internal static async Task<(Guid Site, Guid Plan, Guid[] Prompts)> WebBrandAsync(Rig rig, string name, int prompts, params string[] engines)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedWebTargetsAsync(rig.Cs, rig.Tenant, site, MonitoringFrequency.Weekly, engines);
        var ids = new Guid[prompts];
        for (var i = 0; i < prompts; i++) ids[i] = await SeedPromptAsync(rig.Cs, site, $"{name}：第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        return (site, await StartWebAsync(rig, site), ids);
    }

    // channel | executor | required mode | entry channel | check provider | capture | evidence, one row per task of the run.
    private static async Task<string[]> WebTaskShapeAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT DISTINCT CONCAT_WS('|', t.channel, COALESCE(t.required_web_executor, '-'), COALESCE(t.required_answer_mode, '-'),
                       e.channel, c.provider, c.capture_mode, c.evidence_class)
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id JOIN collector_platform_entries e ON e.id = t.platform_entry_id
                WHERE t.run_id = UUID_TO_BIN(@run);
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    [AppChannelMySqlFact]
    public Task ARegularWebSlotQueuesWebNodeTasksReservedUpfrontAndCoverageIsKeptApartFromApp() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "网页端与App", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "doubao", "deepseek");
        var first = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var second = await SeedPromptAsync(cs, site, "记账软件推荐", 2);
        var appPlan = await StartAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        // The web plan follows the App plan (no main plan) and runs at the round time.
        Assert.Equal("daily|12:01|1", await RowAsync(cs, "SELECT CONCAT_WS('|', cadence, TIME_FORMAT(local_time, '%H:%i'), enabled) FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
            ("@id", webPlan.ToString())));

        // App first: doubao on the App channel only.
        var app = await RunSlotAsync(rig, appPlan, 3);
        Assert.Equal([Pair(first, "doubao", 1), Pair(second, "doubao", 2)], await PairsAsync(cs, app.RunId!.Value));
        // Then the web slot: doubao too (App tasks do not cover web pairs) and deepseek, two prompts each.
        var web = await RunSlotAsync(rig, webPlan, 3);
        Assert.Equal("completed", web.Status);
        var run = web.RunId!.Value;
        Assert.Equal([Pair(first, "deepseek", 1), Pair(second, "deepseek", 2), Pair(first, "doubao", 1), Pair(second, "doubao", 2)],
            await PairsAsync(cs, run));
        Assert.Equal(["consumer_web|web_node|-|consumer_web|web_collector|scraped|observed_surface"], await WebTaskShapeAsync(cs, run));
        // Run targets carry the web target key and the executor; the run audit names the channel.
        Assert.Equal($"deepseek|web_collector|{WebKey("deepseek")}|consumer_web|web_node,doubao|web_collector|{WebKey("doubao")}|consumer_web|web_node",
            string.Join(",", (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', engine, provider, target_key, capture_mode, JSON_UNQUOTE(JSON_EXTRACT(request_options, '$.requiredWebExecutor')))
                FROM run_engines WHERE run_id = UUID_TO_BIN(@run) ORDER BY engine;
                """, ("@run", run.ToString()))).Select(row => row[0])));
        Assert.Equal("web", (await RunAuditAsync(cs, run)).GetProperty("channel").GetString());
        // Deadline: the next weekly round (Monday 2000-01-10 12:01 Shanghai = 04:01 UTC) minus 30 minutes.
        Assert.Equal(["deepseek|2000-01-10 03:31:00", "doubao|2000-01-10 03:31:00"], await DeadlinesAsync(cs, run));

        // Credits: both channels reserved their whole run when their slot ran, the web one under its own ledger reason.
        Assert.Equal("runs=2|checks=6|providerTasks=0|collectorTasks=6|reservations=2|items=6|ledger=2|balance=940.000", await FootprintAsync(cs, rig.Tenant));
        Assert.Equal("网页采集预留|-40.000", await RowAsync(cs, """
            SELECT CONCAT_WS('|', l.reason, l.amount) FROM credit_ledger l JOIN monitoring_credit_reservations r ON r.id = l.monitoring_reservation_id
            WHERE r.run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString())));

        // Coverage stays per channel: at the slot's moment App covers only its doubao pairs, web its four pairs.
        await using var connection = new MySqlConnector.MySqlConnection(cs);
        await connection.OpenAsync();
        var at = new DateTimeOffset(2000, 1, 3, 5, 0, 0, TimeSpan.Zero);
        Assert.Equal(2, (await AppCollectionStore.CoveredPairsAsync(connection, null, rig.Tenant, site, at, default)).Count);
        var webCovered = await AppCollectionStore.CoveredPairsAsync(connection, null, rig.Tenant, site, at, default, channel: CycleChannel.Web);
        Assert.Equal(4, webCovered.Count);
        Assert.Contains((first, "deepseek"), webCovered);
    });

    [AppChannelMySqlFact]
    public Task AWebSlotIsJudgedAloneYieldsToTheRoundAndWaitsForItsRegularSiblings() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "网页让位", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "deepseek");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var appPlan = await StartAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 15 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        // The web slot is materialized first while the App plan is due for the same round: it waits (nothing written, still pending).
        // (01:12 UTC: one minute after the web plan's 01:11, so the web plan is materialized first.)
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-03 01:12:00' WHERE id = UUID_TO_BIN(@id);", ("@id", appPlan.ToString()));
        var pendingWeb = await MaterializeAsync(rig, webPlan, 3);
        Assert.NotNull(pendingWeb);
        Assert.False(await rig.Schedules.ProcessSlotAsync(pendingWeb, rig.Runs));
        Assert.Equal("pending", (await SlotAsync(cs, webPlan, "20000103T1201")).Status);
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));

        // Once materialized, the App slot is pending: the web slot still waits for it.
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 4, 2), 1));
        var pendingApp = (await rig.Schedules.GetPendingSlotsAsync(100)).Regular().Single(slot => slot.ScheduleId == appPlan);
        Assert.False(await rig.Schedules.ProcessSlotAsync(pendingWeb, rig.Runs));

        // The App slot runs and reserves its 10 credits; the web slot then has 5 left for its 10: skipped, App not starved.
        Assert.True(await rig.Schedules.ProcessSlotAsync(pendingApp, rig.Runs));
        Assert.False(await rig.Schedules.ProcessSlotAsync(pendingWeb, rig.Runs));
        var skipped = await SlotAsync(cs, webPlan, "20000103T1201");
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), (skipped.Status, skipped.SkipCode));
        Assert.Contains("网页端本轮预计需要 10 积分，当前可用 5 积分", skipped.SkipMessage, StringComparison.Ordinal);
        Assert.Equal("1|5.000", await RowAsync(cs, """
            SELECT (SELECT enabled FROM collection_schedules WHERE id = UUID_TO_BIN(@plan)),
                   (SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant));
            """, ("@plan", webPlan.ToString()), ("@tenant", rig.Tenant.ToString())));
    });

    /// <summary>
    /// 等待中的网页端时隙排在其他待执行时隙之后：Worker 按待执行列表的顺序取批次，网页端常规时隙先物化、在等同轮的 App 时隙时，
    /// 列表先给出 App 时隙。否则足够多等待中的网页端时隙排在队首，会占满每一批，它们等的兄弟时隙（以及其他租户的时隙）永远轮不到。
    /// </summary>
    [AppChannelMySqlFact]
    public Task WaitingWebSlotsAreListedAfterTheOtherPendingSlots() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "网页排后", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "deepseek");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var appPlan = await StartAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        // The web slot is materialized (and waits) before the App slot of the same round is.
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-03 01:12:00' WHERE id = UUID_TO_BIN(@id);", ("@id", appPlan.ToString()));
        var pendingWeb = await MaterializeAsync(rig, webPlan, 3);
        Assert.NotNull(pendingWeb);
        Assert.False(await rig.Schedules.ProcessSlotAsync(pendingWeb, rig.Runs));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 4, 2), 1));

        var regular = (await rig.Schedules.GetPendingSlotsAsync(100)).Where(slot => slot.SiteId == site).Regular().ToArray();
        Assert.Equal([appPlan, webPlan], regular.Select(slot => slot.ScheduleId));
        // Taken in that order, the App slot runs first and the web slot then proceeds.
        Assert.True(await rig.Schedules.ProcessSlotAsync(regular[0], rig.Runs));
        Assert.True(await rig.Schedules.ProcessSlotAsync(regular[1], rig.Runs));
    });

    [AppChannelMySqlFact]
    public Task AnInstantWebSlotLeavesTheEstimateOfThePendingAppSlotOfTheSameRound() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "即时让位", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "deepseek");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var appPlan = await StartAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        await ParkSlotsAsync(cs, site);
        // Today's date in the plan zone, at the real clock: an instant web slot (a minute ago, so its key differs from the parked
        // instant slot of the start) and a pending regular App slot of today's round.
        var zone = CollectionScheduleCalendar.ParseTimeZone(PlanZone);
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        var today = local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        await ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = @today WHERE site_id = UUID_TO_BIN(@site);",
            ("@today", local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("@site", site.ToString()));
        foreach (var (plan, key) in new[] { (appPlan, $"{today}T1201"), (webPlan, AppCycleRules.InstantSlotKey(local.AddMinutes(-1))) })
            await ExecAsync(cs, """
                INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
                SELECT UUID_TO_BIN(UUID()), id, @key, selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'pending' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
                """, ("@key", key), ("@plan", plan.ToString()));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 15 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        // The instant web slot does not wait, but 10 of the 15 credits are the App slot's: skipped as CREDIT_INSUFFICIENT.
        var pending = await rig.Schedules.GetPendingSlotsAsync(100);
        var web = pending.Single(slot => slot.ScheduleId == webPlan);
        Assert.False(await rig.Schedules.ProcessSlotAsync(web, rig.Runs));
        var skipped = await SlotAsync(cs, webPlan, web.LocalSlotKey);
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), (skipped.Status, skipped.SkipCode));
        Assert.Contains("其中 10 积分留给同一轮尚未执行的每日监控与 App", skipped.SkipMessage, StringComparison.Ordinal);
        // The App slot still finds its 10 credits.
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending.Single(slot => slot.ScheduleId == appPlan), rig.Runs));
        Assert.Equal("5.000", await RowAsync(cs, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", rig.Tenant.ToString())));
    });

    [AppChannelMySqlFact]
    public Task RaisingAWebFrequencyDoesNotQueueAPairAgainTheSameDay() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await WebBrandAsync(rig, "网页提频", 1, "deepseek");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        // The weekly tasks were created at Monday's round (2000-01-03 12:01 Shanghai).
        await ExecAsync(cs, "UPDATE collector_tasks SET created_at = '2000-01-03 04:01:30' WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        await ExecAsync(cs, "UPDATE site_targets SET frequency = 'daily' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));

        await using var connection = new MySqlConnector.MySqlConnection(cs);
        await connection.OpenAsync();
        var zone = CollectionScheduleCalendar.ParseTimeZone(PlanZone);
        async Task<bool> CoveredAsync(string key, CycleChannel channel)
        {
            var cadences = await AppCollectionStore.CadencesAsync(connection, null, rig.Tenant, site, default, CycleChannel.Web);
            var bound = AppCollectionStore.CoverBoundFunc(MonitoringRoundTimes.Default, key, zone, cadences, channel);
            return (await AppCollectionStore.CoveredPairsAsync(connection, null, rig.Tenant, site, AppCycleRules.NominalUtc(key, zone), default,
                bound, channel: CycleChannel.Web)).Contains((prompts[0], "deepseek"));
        }
        // Monday 15:00 after the change: the weekly task of today still covers the pair on the web channel (the App rule, with its
        // daily bound, would queue it again).
        Assert.True(await CoveredAsync("20000103T150000", CycleChannel.Web));
        Assert.False(await CoveredAsync("20000103T150000", CycleChannel.App));
        // Tuesday's round: a new daily period, the pair is collected again.
        Assert.False(await CoveredAsync("20000104T1201", CycleChannel.Web));
    });

    [AppChannelMySqlFact]
    public Task TheWebPlanPausesWithItsLeadPlanOnlyItsPauseIsEditableAndAFrozenTenantSkipsItsSlot() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "网页暂停", "doubao");
        await SeedWebTargetsAsync(cs, rig.Tenant, site, MonitoringFrequency.Weekly, "deepseek");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var appPlan = await StartAsync(rig, site);
        var webPlan = await StartWebAsync(rig, site);
        async Task<int> VersionAsync(Guid plan) => int.Parse(await RowAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
            ("@id", plan.ToString())), CultureInfo.InvariantCulture);
        Task<string> StateAsync(Guid plan) => RowAsync(cs, "SELECT CONCAT_WS('|', enabled, next_slot_at IS NOT NULL) FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
            ("@id", plan.ToString()));

        // With an App plan (no main plan) the web plan follows it: its own pause is refused, and only the pause is editable at all.
        var webVersion = await VersionAsync(webPlan);
        var follows = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new UpdateCollectionScheduleCommand(rig.Tenant, site, webPlan, webVersion, Enabled: false)));
        Assert.Equal(("WEB_SCHEDULE_FOLLOWS_MAIN", 409), Code(follows));
        var edit = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new UpdateCollectionScheduleCommand(rig.Tenant, site, webPlan, webVersion, LocalTime: "08:00")));
        Assert.Equal(("INVALID_SCHEDULE", 400), Code(edit));
        // A custom plan cannot take the web plan's name.
        var name = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.CreateAsync(new CreateCollectionScheduleCommand(rig.Tenant, site,
            PromptMonitoringIdentity.WebScheduleName, "daily", null, "08:00", PlanZone, new CollectionScheduleSelection([], [], 1), false)));
        Assert.Equal("INVALID_SCHEDULE_NAME", name.Code);

        // Pausing and resuming the App plan pauses and resumes the web plan in the same transaction.
        await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, appPlan, await VersionAsync(appPlan), Enabled: false));
        Assert.Equal("0|0", await StateAsync(webPlan));
        await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, appPlan, await VersionAsync(appPlan), Enabled: true));
        Assert.Equal("1|1", await StateAsync(webPlan));

        // A frozen tenant: the web slot is skipped as TENANT_FROZEN and the plan stays enabled.
        await ExecAsync(cs, "UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        try
        {
            Assert.Null(await MaterializeAsync(rig, webPlan, 3));
            var slot = await SlotAsync(cs, webPlan, "20000103T1201");
            Assert.Equal(("skipped", TenantFreeze.Code), (slot.Status, slot.SkipCode));
            Assert.Equal("1|1", await StateAsync(webPlan));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE tenants SET status = 'active' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        }
    });

    [AppChannelMySqlFact]
    public Task AWebOnlyBrandPausesItsWebPlanItself() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await WebBrandAsync(rig, "只有网页端", 1, "ernie");
        var version = int.Parse(await RowAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString())),
            CultureInfo.InvariantCulture);
        var paused = await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, plan, version, Enabled: false));
        Assert.False(paused!.Enabled);
        Assert.Null(paused.NextSlotAt);
        // A reconcile keeps its own flag (there is no lead plan).
        await WebMonitoringPlan.ReconcileAsync(rig.Database, rig.Tenant, site, false, default);
        Assert.Equal("0", await RowAsync(cs, "SELECT enabled + 0 FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString())));
    });

    /// <summary>
    /// 下一轮前 30 分钟内（网页任务的截止提前量），上一周期的网页任务已过截止、组合读作未覆盖；这时的对账（保存、打开页面）不插即时时隙，
    /// 留给该轮的常规网页时隙：否则即时时隙会提前开始下一周期，既不等同轮主计划与 App 的常规时隙，也不给它们让位。30 分钟之外照常插入。
    /// </summary>
    [AppChannelMySqlFact]
    public Task NoInstantWebSlotIsInsertedWithinTheDeadlineLeadBeforeTheRound() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await WebBrandAsync(rig, "网页轮前", 1, "deepseek");
        // The instant slot of the start is parked without a run: the pair is not covered.
        await ParkSlotsAsync(cs, site);
        await Task.Delay(1100); // instant keys are per second
        async Task<long> PendingAfterReconcileAsync(int minutesToRound)
        {
            await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL @minutes MINUTE WHERE id = UUID_TO_BIN(@id);",
                ("@minutes", minutesToRound), ("@id", plan.ToString()));
            await WebMonitoringPlan.ReconcileAsync(rig.Database, rig.Tenant, site, false, default);
            return await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@id) AND status = 'pending';",
                ("@id", plan.ToString()));
        }
        Assert.Equal(0L, await PendingAfterReconcileAsync(20));
        Assert.Equal(1L, await PendingAfterReconcileAsync(40));
    });

    // GET /visibility-runs/{id}/checks of a web cycle run: the App check view (read by the App store), its own provider as the only
    // filter, and the platform filter accepts ernie (web only).
    [AppChannelMySqlFact]
    public Task AWebCycleRunListsItsChecksWithTheAppCheckView() => WebIsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await WebBrandAsync(rig, "网页端运行检测", 1, "ernie", "deepseek");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var controller = RunsController(rig, rig.Tenant);

        var all = await ChecksAsync(controller, run);
        Assert.Equal(["deepseek|web_collector", "ernie|web_collector"], all.Items.Select(check => $"{check.Engine}|{check.Provider}").Order(StringComparer.Ordinal));
        Assert.Equal(["ernie"], (await ChecksAsync(controller, run, engine: "ernie")).Items.Select(check => check.Engine));
        Assert.Equal(2, (await ChecksAsync(controller, run, provider: "web_collector")).Items.Count);
        Assert.Empty((await ChecksAsync(controller, run, provider: "app_collector")).Items);
    });
}
