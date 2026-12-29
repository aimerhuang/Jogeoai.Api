using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppResultIntakeSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

// The business rules around a transfer that the row-by-row cases do not reach: no usable backup for an unqualified answer, a route changed or a
// balance spent while the task is on its way, what each channel does after the transfer, the backfill after both failed, and the next day.
public sealed partial class PlatformTransferSqlTests
{
    // PRD 4.2 last row: an unqualified answer is not asked again; without a usable backup it ends at once, and a backup that comes back changes nothing.
    [AppChannelMySqlFact]
    public Task UnqualifiedCitationsWithoutAUsableBackupEndTheTaskAtOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("noback");
        var accounts = new Dictionary<string, (Guid App, Guid Web)>();
        foreach (var platform in new[] { "doubao", "qwen", "ernie", "tencent_yuanbao" }) accounts[platform] = await AccountsAsync(pool, node, platform);
        await RunAsync(pool, tenant, 1, [.. accounts.Keys]);
        // doubao, yuanbao: the web is paused / has no account left; qwen: the App is not open for the tenant; ernie: no backup at all.
        await PauseAsync(pool.Cs, "web", "doubao");
        await StopAccountAsync(pool.Cs, "web", "tencent_yuanbao", "challenge_required");
        var (store, closed) = (pool.Store(tenant), pool.Store());
        var none = (AppResultCommand command) => command with { Citations = [], CitationsStatus = AppCitationsStatus.Absent };

        var doubao = await LeaseAsync(store, node, accounts["doubao"].App);
        var refused = none(Result(node, doubao) with { DeviceId = "AVD-doubao" });
        Assert.Equal((CollectorResultDisposition.Stale, "citation_unqualified"), (await store.SubmitResultAsync(refused)) is var first ? (first.Disposition, first.Reason) : default);
        var qwen = await LeaseAsync(store, node, accounts["qwen"].Web);
        Assert.Equal("citation_unqualified", (await closed.SubmitResultAsync(none(WebResult(node, "web-qwen", qwen)))).Reason);
        var ernie = await LeaseAsync(store, node, accounts["ernie"].Web);
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(none(WebResult(node, "web-ernie", ernie)))).Reason);
        var yuanbao = await LeaseAsync(store, node, accounts["tencent_yuanbao"].App);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(
            Failure(node, accounts["tencent_yuanbao"].App, yuanbao, AppFailureCode.CitationIncomplete, "sent"))).TaskDisposition);

        foreach (var task in new[] { doubao, qwen, ernie, yuanbao })
        {
            Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, task));
            Assert.Equal("-", await TransferOfAsync(pool, task.Id));
            Assert.Contains("|primary|∅|terminal_failed|1|1|citation_incomplete|∅|1|0|", await TaskOfAsync(pool, task.Id));
        }
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));

        // The backups are back: nothing is left to move, to lease or to release, and a replay hears the first verdict.
        await pool.ExecAsync("DELETE FROM collector_web_platform_states; UPDATE collector_app_bindings SET status = 'active', stopped_at = NULL, stop_reason = NULL;");
        Assert.Equal(0, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal((CollectorResultDisposition.Duplicate, "citation_unqualified"), (await store.SubmitResultAsync(refused)) is var again ? (again.Disposition, again.Reason) : default);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, await pool.BindAsync(node, "AVD-second", "doubao"), 60))).Reason);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, accounts["doubao"].Web, 60))).Reason);
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
    });

    // Row 8 by a report: past the switch time with the backup down, the primary keeps retrying, may still succeed, and moves on the first
    // failure after the backup is back.
    [AppChannelMySqlFact]
    public Task PastTheSwitchTimeThePrimaryRetriesWhileTheBackupIsDown() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("down");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var (_, _, _, run) = await RunAsync(pool, tenant, 2, "doubao");
        await PauseAsync(pool.Cs, "web", "doubao");
        await pool.ExecAsync("UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        var store = pool.Store(tenant);
        var second = await pool.BindAsync(node, "AVD-second", "doubao");
        var (a, b) = (await LeaseAsync(store, node, doubao.App), await LeaseAsync(store, node, second));
        foreach (var (binding, task) in new[] { (doubao.App, a), (second, b) })
        {
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, binding, task, AppFailureCode.AppCrashed, "sent"))).TaskDisposition);
            Assert.Contains("consumer_app|∅|primary|∅|retryable_failed|1|1|app_crashed|∅|1|1|", await TaskOfAsync(pool, task.Id));
        }
        var third = await pool.BindAsync(node, "AVD-third", "doubao");
        var won = await LeaseAsync(store, node, third);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, won, "key-third") with { DeviceId = "AVD-third" })).Disposition);
        var fourth = await pool.BindAsync(node, "AVD-fourth", "doubao");
        var last = await LeaseAsync(store, node, fourth);
        await pool.ExecAsync("DELETE FROM collector_web_platform_states;");
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, fourth, last, AppFailureCode.LoginRequired, "not_sent"))).TaskDisposition);
        Assert.Equal("-", await TransferOfAsync(pool, won.Id));
        Assert.Equal("app|web|switch_due|2|2|2|login_required", await TransferOfAsync(pool, last.Id));
        // The report that moved the task still stops the account that needs a login.
        Assert.Equal("stopped|login_required", await pool.RowAsync("SELECT status, stop_reason FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);", ("@id", fourth.ToString())));
        Assert.Equal("980.000|10.000|10.000", await AccountAsync(pool, tenant));
    });

    // PRD 4.2: too close to the deadline for a switch by time, only a clear failure moves the task; past the deadline nothing does.
    [AppChannelMySqlFact]
    public Task WithoutASwitchTimeOnlyAClearFailureMovesTheTask() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("late");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var (_, _, _, run) = await RunAsync(pool, tenant, 1, "doubao", "qwen");
        await pool.ExecAsync("UPDATE collector_tasks SET switch_at = NULL, deadline_at = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        var store = pool.Store(tenant);
        var first = await LeaseAsync(store, node, doubao.App);
        await store.ReportFailureAsync(Failure(node, doubao.App, first, AppFailureCode.CollectionTimeout, "sent"));
        Assert.Equal(0, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal("-", await TransferOfAsync(pool, first.Id));
        var second = await pool.BindAsync(node, "AVD-second", "doubao");
        var retry = await LeaseAsync(store, node, second);
        await store.ReportFailureAsync(Failure(node, second, retry, AppFailureCode.ChallengeRequired, "not_sent"));
        Assert.Equal("app|web|terminal_failure|2|2|2|challenge_required", await TransferOfAsync(pool, first.Id));

        // qwen's deadline passes while it is being collected: its failure closes it and gives the credits back.
        var web = await LeaseAsync(store, node, qwen.Web);
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", web.Id.ToString()));
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, qwen.Web, web, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        Assert.Equal("-", await TransferOfAsync(pool, web.Id));
        Assert.Equal("990.000|10.000|0.000", await AccountAsync(pool, tenant));
    });

    // PRD 4.2 / 4.3, AC7: the task goes by the route it was created under and by the credits it already holds, whatever the settings and the
    // balance are now. The channel is looked at live.
    [AppChannelMySqlFact]
    public Task ATaskOnItsWayKeepsItsRouteAndItsCredits() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("route");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var ernie = await AccountsAsync(pool, node, "ernie");
        await RunAsync(pool, tenant, 1, "qwen", "ernie");
        try
        {
            // qwen: App only from now on; ernie: gets a backup from now on. The balance is spent elsewhere.
            await pool.ExecAsync("""
                INSERT INTO platform_collection_routes (platform_code, version, primary_channel, backup_channel, trial, changed_at)
                VALUES ('qwen', 2, 'app', NULL, FALSE, UTC_TIMESTAMP(6)), ('ernie', 2, 'web', 'app', FALSE, UTC_TIMESTAMP(6));
                """);
            await SetBalanceAsync(pool, tenant, 0);
            var store = pool.Store(tenant);
            var alone = await LeaseAsync(store, node, ernie.Web);
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, ernie.Web, alone, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
            Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "ernie", alone.Id));
            await SetBalanceAsync(pool, tenant, 0);
            var web = await LeaseAsync(store, node, qwen.Web);
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, qwen.Web, web, AppFailureCode.RateLimited, "not_sent"))).TaskDisposition);
            Assert.Equal("web|app|terminal_failure|1|1|1|rate_limited", await TransferOfAsync(pool, web.Id));
            var app = await LeaseAsync(store, node, qwen.App);
            Assert.Equal((web.Id, web.CheckId, web.DeadlineAt), (app.Id, app.CheckId, app.DeadlineAt));
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, app) with { DeviceId = "AVD-qwen" })).Disposition);
            Assert.Equal("0.000|0.000|10.000", await AccountAsync(pool, tenant));
        }
        finally
        {
            await pool.ExecAsync("DELETE FROM platform_collection_routes WHERE version > 1;");
        }
    });

    // PRD 4.2: after the transfer the backup follows its own rules and the task never goes back. App: retried on Apps, also behind the primary's
    // clear failure; web: a not-sent failure is retried, one that may have been sent is another account's, and after three of them it is the end.
    [AppChannelMySqlFact]
    public Task TheBackupRetriesByItsOwnRulesAndNeverGoesBack() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("own");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        await RunAsync(pool, tenant, 1, "doubao", "qwen");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));

        var web = await LeaseAsync(store, node, qwen.Web);
        await store.ReportFailureAsync(Failure(node, qwen.Web, web, AppFailureCode.CollectionTimeout, "sent"));
        var app = await LeaseAsync(store, node, qwen.App);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, qwen.App, app, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        await DueAsync(pool, web.Id);
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, qwen.Web, 60))).Reason);
        var next = await pool.BindAsync(node, "AVD-next", "qwen");
        var retry = await LeaseAsync(store, node, next);
        Assert.Equal((web.Id, 4), (retry.Id, retry.LeaseVersion));
        // An answer of the web's old lease while the App is collecting: audited, the App's lease goes on and its answer counts.
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(WebResult(node, "web-qwen", web)));
        // So is an unqualified one: it is not judged, and the task is not closed.
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(
            WebResult(node, "web-qwen", web) with { IdempotencyKey = "web-late-2", Citations = [], CitationsStatus = AppCitationsStatus.Absent }));
        // An old collector reports without a send state.
        Assert.Equal(CollectorTaskDisposition.Stale, (await store.ReportFailureAsync(new AppFailureCommand(node, qwen.Web, AppFailureCode.ChallengeRequired,
            CollectorPhase.PostSend, new(web.Id, web.LeaseVersion)))).TaskDisposition);
        await store.HeartbeatAsync(new AppHeartbeatCommand(node, retry.Id, retry.LeaseVersion, 60));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, retry, "key-next") with { DeviceId = "AVD-next" })).Disposition);
        Assert.Equal("succeeded|∅|1|1|captured", await OutcomeAsync(pool, web));

        var first = await LeaseAsync(store, node, doubao.App);
        await store.ReportFailureAsync(Failure(node, doubao.App, first, AppFailureCode.ChallengeRequired, "not_sent"));
        var onWeb = await LeaseAsync(store, node, doubao.Web);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, doubao.Web, onWeb, AppFailureCode.AppCrashed, "not_sent"))).TaskDisposition);
        Assert.StartsWith("consumer_web|web_node|backup|terminal_failure|retryable_failed|1|1|app_crashed|", await TaskOfAsync(pool, first.Id));
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, await pool.BindAsync(node, "AVD-back", "doubao"), 60))).Reason);
        await pool.AgeTaskAttemptsAsync(first.Id);
        var sent = await LeaseAsync(store, node, doubao.Web);
        Assert.Equal((first.Id, 4), (sent.Id, sent.LeaseVersion));
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, doubao.Web, sent, AppFailureCode.CollectionTimeout, "unknown"))).TaskDisposition);
        Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "doubao", first.Id));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_FAILED|0|0|released", await OutcomeAsync(pool, first));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    // Row 7 on the web: the switch comes while the web is collecting and keeps its lease alive; an answer stays, a not-sent failure moves by
    // time, and so does one that may have been sent, although another account could still ask it.
    [AppChannelMySqlFact]
    public Task TheWebFinishesWhatItIsCollectingAtTheSwitchTime() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("websw");
        foreach (var suffix in new[] { "", "-2", "-3" }) await AccountsAsync(pool, node, "qwen", suffix);
        var bindings = (await RowsAsync(pool.Cs, "SELECT BIN_TO_UUID(id), device_id FROM collector_app_bindings WHERE node_id = @node AND channel = 'web' ORDER BY device_id;", ("@node", node)))
            .Select(row => (Id: Guid.Parse(row[0]!), Device: row[1]!)).ToArray();
        await RunAsync(pool, tenant, 3, "qwen");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        var tasks = new List<AppLeasedTask>();
        foreach (var binding in bindings)
        {
            var task = await LeaseAsync(store, node, binding.Id);
            await DueAsync(pool, task.Id);
            await store.HeartbeatAsync(new AppHeartbeatCommand(node, task.Id, task.LeaseVersion, 90));
            tasks.Add(task);
        }
        Assert.Equal(3, tasks.Select(task => task.Id).Distinct().Count());
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, bindings[0].Device, tasks[0]))).Disposition);
        await store.ReportFailureAsync(Failure(node, bindings[1].Id, tasks[1], AppFailureCode.AppCrashed, "not_sent"));
        await store.ReportFailureAsync(Failure(node, bindings[2].Id, tasks[2], AppFailureCode.AppCrashed, "unknown"));
        Assert.Equal(["-", "web|app|switch_due|1|1|1|app_crashed", "web|app|switch_due|1|1|1|app_crashed"],
            [await TransferOfAsync(pool, tasks[0].Id), await TransferOfAsync(pool, tasks[1].Id), await TransferOfAsync(pool, tasks[2].Id)]);
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal("970.000|20.000|10.000", await AccountAsync(pool, tenant));
    });

    // The retry budget is used up while the backup is down: the task waits, and the switch time still moves it, ready to be leased at once.
    [AppChannelMySqlFact]
    public Task ATaskPausedByItsRetryBudgetStillMovesAtTheSwitchTime() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("paused");
        var doubao = await AccountsAsync(pool, node, "doubao");
        await RunAsync(pool, tenant, 1, "doubao");
        await PauseAsync(pool.Cs, "web", "doubao");
        var budget = new AppRetryPolicyOptions { Enabled = true }.ToPolicy().TaskContractBudget;
        AppLeasedTask? task = null;
        for (var i = 1; i <= budget; i++)
        {
            var binding = await pool.BindAsync(node, $"AVD-budget-{i}", "doubao");
            await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            task = (await PolicyStore(pool, tenant).LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            Assert.Equal(CollectorTaskDisposition.Requeued, (await PolicyStore(pool, tenant).ReportFailureAsync(Failure(node, binding, task, AppFailureCode.ContractChanged, "not_sent"))).TaskDisposition);
        }
        Assert.Contains("|primary|∅|retryable_failed|", await TaskOfAsync(pool, task!.Id));
        Assert.Contains("|contract_changed|contract_retry_paused|", await TaskOfAsync(pool, task.Id));
        await pool.ExecAsync("DELETE FROM collector_web_platform_states;");
        await DueAsync(pool, task.Id);
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal(task.Id, (await LeaseAsync(pool.Store(tenant), node, doubao.Web)).Id);
    });

    // PRD 4.1: both channels failed after a transfer; a backfill reserves again and asks on the primary once more, without a second transfer. A pair
    // the backup collected is left alone. The ordinary instant slot asks neither again.
    [AppChannelMySqlFact]
    public Task ABackfillAfterBothChannelsFailedStartsOnceMoreWithoutABackup() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("again");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var rig = Build(pool.Cs, tenant);
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Weekly, 1, "doubao", "qwen");
        await pool.ExecAsync("UPDATE site_targets SET frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        Assert.NotNull(await InstantAsync(rig, site, plan));
        var store = pool.Store(tenant);
        var app = await LeaseAsync(store, node, doubao.App);
        await store.ReportFailureAsync(Failure(node, doubao.App, app, AppFailureCode.ChallengeRequired, "not_sent"));
        await store.ReportFailureAsync(Failure(node, doubao.Web, await LeaseAsync(store, node, doubao.Web), AppFailureCode.CollectionTimeout, "sent"));
        Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "doubao", app.Id));
        var web = await LeaseAsync(store, node, qwen.Web);
        await store.ReportFailureAsync(Failure(node, qwen.Web, web, AppFailureCode.CollectionTimeout, "sent"));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, await LeaseAsync(store, node, qwen.App)) with { DeviceId = "AVD-qwen" })).Disposition);
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
        Assert.Null(await InstantAsync(rig, site, plan));

        // The App account that needed a verification is back.
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'active', stopped_at = NULL, stop_reason = NULL;");
        // qwen was collected: only doubao is asked again.
        Assert.Equal("doubao:1:0:0:0:-", CollectionBackfillAppSqlTests.Platforms(await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, tenant, site,
            CollectionBackfillAppSqlTests.Scope(rig), "after-transfer", default, CollectionBackfillAppSqlTests.LaterClock())));
        var run = (await CollectionBackfillAppSqlTests.ExpandAsync(rig, plan)).RunId!.Value;
        Assert.Equal("doubao:app:primary:-:-", await RoutesAsync(rig, run));
        Assert.Equal("980.000|10.000|10.000", await AccountAsync(pool, tenant));
        var second = await pool.BindAsync(node, "AVD-second", "doubao");
        var again = await LeaseAsync(store, node, second);
        Assert.NotEqual(app.Id, again.Id);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, second, again, AppFailureCode.ChallengeRequired, "not_sent"))).TaskDisposition);
        Assert.Equal("-", await TransferOfAsync(pool, again.Id));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    // Daily, across midnight: the task of the round of the 3rd moves in the early hours of the 4th. It covers its pair until its own deadline
    // and no longer: the round of the 4th asks again, on the primary.
    [AppChannelMySqlFact]
    public Task ADailyTaskMovedAfterMidnightCoversItsOwnDayOnly() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("daily");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var rig = Build(pool.Cs, tenant);
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var task = Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));
        const string deadline = "SELECT CAST(deadline_at AS CHAR) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);";
        Assert.StartsWith("2000-01-04 03:31:00", await pool.RowAsync(deadline, ("@id", task.ToString())));
        // The transfer needs a deadline ahead of the real clock; the cycle is looked at with its own.
        await ScheduleAsync(pool, run, -1);
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        await pool.ExecAsync("UPDATE collector_tasks SET created_at = '2000-01-03 15:00:00', deadline_at = '2000-01-04 03:31:00' WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));
        async Task<int> CoveredAsync(DateTimeOffset at)
        {
            await using var c = new MySqlConnection(pool.Cs);
            await c.OpenAsync();
            return (await AppCollectionStore.CoveredPairsAsync(c, null, tenant, site, at, default, channel: CycleChannel.Platform)).Count;
        }
        Assert.Equal(1, await CoveredAsync(new(2000, 1, 3, 21, 30, 0, TimeSpan.Zero)));
        Assert.Equal(0, await CoveredAsync(new(2000, 1, 4, 4, 1, 0, TimeSpan.Zero)));

        // Its deadline is long past: the credits come back before the next round reserves its own.
        Assert.Equal(1, await Sweeper(pool, tenant).ExpireOverdueTasksAsync());
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
        var next = (await RunSlotAsync(rig, plan, 4)).RunId!.Value;
        Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, next));
        Assert.Equal("990.000|10.000|0.000", await AccountAsync(pool, tenant));
        await ScheduleAsync(pool, next, 3600);
        Assert.NotEqual(task, (await LeaseAsync(pool.Store(tenant), node, doubao.App)).Id);
    });
}
