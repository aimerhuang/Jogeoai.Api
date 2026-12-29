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

/// <summary>
/// 转备用与切换扫描（Trellis 12-23-domestic-channel-unify-api，design §4，PRD 4.2 / 4.3）：每种触发情形、积分只扣一次或全额退回、迟到的上报、
/// 转换后的领取与补采。隔离库须已执行 001–093。用例期间把库置为「已转换」并打开 App 与网页采集开关，结束时还原（<see cref="RoutedAsync"/>）；
/// 账号由用例自己登记。任务由 2000 年的时隙生成，再把截止与切换时刻改到需要的位置（<see cref="ScheduleAsync"/>），所以与运行时的钟点无关。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class PlatformTransferSqlTests
{
    internal static Task RoutedAsync(Func<Pool, Func<Task<Guid>>, Task> body) => PoolAsync(async (pool, seedTenant) =>
    {
        var switches = await RowsAsync(pool.Cs, "SELECT channel, enabled + 0 FROM collection_channel_switches;");
        var modes = await RowsAsync(pool.Cs, "SELECT platform_code, answer_mode_control + 0 FROM collector_app_platform_states;");
        Assert.Empty(await RowsAsync(pool.Cs, "SELECT 1 FROM platform_conversion_state UNION ALL SELECT 1 FROM collector_web_platform_states;"));
        try
        {
            await pool.ExecAsync("""
                INSERT INTO platform_conversion_state (id, status, converted_at) VALUES (1, 'converted', '1999-01-01');
                UPDATE collection_channel_switches SET enabled = TRUE WHERE channel IN ('app', 'web');
                """);
            ModelVisibilityStore.Invalidate(pool.Database);
            await body(pool, seedTenant);
        }
        finally
        {
            await pool.ExecAsync("DELETE FROM platform_conversion_state; DELETE FROM collector_web_platform_states;");
            foreach (var row in switches)
                await pool.ExecAsync("UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = @channel;", ("@enabled", row[1] == "1"), ("@channel", row[0]));
            foreach (var row in modes)
                await pool.ExecAsync("UPDATE collector_app_platform_states SET answer_mode_control = @mode WHERE platform_code = @platform;", ("@mode", row[1]), ("@platform", row[0]));
            ModelVisibilityStore.Invalidate(pool.Database);
        }
    });

    internal static AppCollectionStore Sweeper(Pool pool, params Guid[] openTenants) => new(pool.Database, AppSiteTargetsSqlTests.OpenFor(openTenants));

    // Deadline 20 hours from now; the switch in switchInSeconds (negative: due already; null: only a clear failure transfers).
    internal static Task ScheduleAsync(Pool pool, Guid run, int? switchInSeconds) => pool.ExecAsync("""
        UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 20 HOUR, switch_at = UTC_TIMESTAMP(6) + INTERVAL @seconds SECOND
        WHERE run_id = UUID_TO_BIN(@run) AND route_role = 'primary' AND (route_backup IS NOT NULL OR @seconds IS NULL);
        UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 20 HOUR WHERE run_id = UUID_TO_BIN(@run);
        """, ("@run", run.ToString()), ("@seconds", switchInSeconds));

    internal static Task DueAsync(Pool pool, Guid task)
        => pool.ExecAsync("UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));

    internal static Task ExpireLeaseAsync(Pool pool, Guid task) => pool.ExecAsync("""
        UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);
        UPDATE collector_app_device_attempts SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE task_id = UUID_TO_BIN(@id) AND failed_at IS NULL;
        """, ("@id", task.ToString()));

    // One brand, one run of the platform plan: deadline and switch time as ScheduleAsync puts them.
    internal static async Task<(Rig Rig, Guid Site, Guid Plan, Guid Run)> RunAsync(Pool pool, Guid tenant, int prompts, params string[] platforms)
    {
        var rig = Build(pool.Cs, tenant);
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, prompts, platforms);
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        await ScheduleAsync(pool, run, 6 * 3600);
        return (rig, site, plan, run);
    }

    // Both accounts of a platform on one node: the App device and the web account carry the platform in their names.
    internal static async Task<(Guid App, Guid Web)> AccountsAsync(Pool pool, string node, string platform, string suffix = "")
        => (await pool.BindAsync(node, $"AVD-{platform}{suffix}", platform),
            await WebBindAsync(pool, node, $"web-{platform}{suffix}", platform, $"web-{platform}-{Guid.NewGuid():N}"));

    internal static async Task<AppLeasedTask> LeaseAsync(AppCollectorPoolStore store, string node, Guid binding)
        => (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task ?? throw new InvalidOperationException("没有领到任务。");

    internal static AppFailureCommand Failure(string node, Guid binding, AppLeasedTask task, AppFailureCode code, string state)
        => new(node, binding, code, state == "not_sent" ? CollectorPhase.PreSend : CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), state,
            state == "sent" ? DateTimeOffset.UtcNow : null);

    // The question leaves the web for good once three accounts have asked it (12-29-web-account-pool-rotation): the missing ones ask and fail.
    // Returns what the last report was told.
    internal static async Task<CollectorTaskDisposition?> UseUpWebAccountsAsync(Pool pool, AppCollectorPoolStore store, string node, string platform, Guid task, int missing = 2)
    {
        CollectorTaskDisposition? last = null;
        for (var i = 1; i <= missing; i++)
        {
            var binding = await WebBindAsync(pool, node, $"web-{platform}-more-{i}", platform, $"web-{platform}-{Guid.NewGuid():N}");
            var leased = await LeaseAsync(store, node, binding);
            Assert.Equal(task, leased.Id);
            last = (await store.ReportFailureAsync(Failure(node, binding, leased, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition;
        }
        return last;
    }

    // channel | executor | role | route reason | status | attempts | failures | last error | block reason | lease version | switch set | required mode | binding.
    internal static Task<string> TaskOfAsync(Pool pool, Guid task) => pool.RowAsync("""
        SELECT channel, required_web_executor, route_role, route_reason, status, attempt_count, failure_count, last_error_code, last_block_reason,
               lease_version, switch_at IS NOT NULL, required_answer_mode, BIN_TO_UUID(lease_app_binding_id)
        FROM collector_tasks WHERE id = UUID_TO_BIN(@id);
        """, ("@id", task.ToString()));

    // provider | capture | evidence class | status | credit item | items | mode.
    private static Task<string> CheckAsync(Pool pool, Guid check) => pool.RowAsync("""
        SELECT provider, capture_mode, evidence_class, status, (SELECT status FROM monitoring_credit_items WHERE check_id = c.id),
               (SELECT COUNT(*) FROM monitoring_credit_items WHERE check_id = c.id), answer_mode
        FROM visibility_checks c WHERE id = UUID_TO_BIN(@id);
        """, ("@id", check.ToString()));

    // from | to | reason | lease version | attempts | failures | error of the task's transfer; "-" when there is none.
    internal static async Task<string> TransferOfAsync(Pool pool, Guid task) => (await RowsAsync(pool.Cs, """
        SELECT CONCAT_WS('|', from_channel, to_channel, reason, from_lease_version, from_attempt_count, from_failure_count, COALESCE(from_error_code, '-'))
        FROM collector_task_transfers WHERE task_id = UUID_TO_BIN(@id);
        """, ("@id", task.ToString()))).SingleOrDefault()?[0] ?? "-";

    private const string WebCheck = "web_collector|scraped|observed_surface|pending|held|1|fast";
    private const string AppCheck = "app_collector|app|observed_surface|pending|held|1|fast";

    // ---- PRD 4.2, row by row ----

    // Row 1: a task that starts on the backup has nowhere else to go, however it fails.
    [AppChannelMySqlFact]
    public Task ATaskCreatedOnTheBackupIsNeverTransferred() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("start");
        var (_, web) = await AccountsAsync(pool, node, "doubao");
        await PauseAsync(pool.Cs, "app", "doubao");
        var (rig, _, _, run) = await RunAsync(pool, tenant, 1, "doubao");
        Assert.Equal("doubao:web:backup:web:primary_unavailable", await RoutesAsync(rig, run));
        await ResumeAppAsync(pool.Cs, "doubao");
        var store = pool.Store(tenant);
        var task = await LeaseAsync(store, node, web);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, web, task, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "doubao", task.Id));
        Assert.Equal("-", await TransferOfAsync(pool, task.Id));
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
    });

    // Row 2: every failure that ends the task on its primary channel, on the App and on the web; the lease has not reached its switch time.
    [AppChannelMySqlFact]
    public Task AClearFailureOfThePrimaryMovesTheTaskToTheBackupAtOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("clear");
        (string Platform, AppFailureCode Code, string State, bool Web)[] cases =
        [
            ("doubao", AppFailureCode.ChallengeRequired, "not_sent", false), ("deepseek", AppFailureCode.RateLimited, "sent", false),
            ("tencent_yuanbao", AppFailureCode.EmulatorRejected, "not_sent", false),
            ("qwen", AppFailureCode.CollectionTimeout, "sent", true), ("kimi", AppFailureCode.CollectionTimeout, "unknown", true),
        ];
        var accounts = new Dictionary<string, (Guid App, Guid Web)>();
        foreach (var item in cases) accounts[item.Platform] = await AccountsAsync(pool, node, item.Platform);
        var (rig, _, _, run) = await RunAsync(pool, tenant, 1, [.. cases.Select(item => item.Platform)]);
        var store = pool.Store(tenant);
        var before = await AccountAsync(pool, tenant);
        Assert.Equal("950.000|50.000|0.000", before);
        foreach (var (platform, code, state, web) in cases)
        {
            var binding = web ? accounts[platform].Web : accounts[platform].App;
            var task = await LeaseAsync(store, node, binding);
            const string kept = "SELECT CONCAT_WS('|', deadline_at, created_at, fair_rank, BIN_TO_UUID(check_id)) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);";
            var fixedPart = await pool.RowAsync(kept, ("@id", task.Id.ToString()));
            var reported = await store.ReportFailureAsync(Failure(node, binding, task, code, state));
            // In the queue again, for the other channel.
            Assert.Equal(CollectorTaskDisposition.Requeued, reported.TaskDisposition);
            Assert.Equal(web ? "consumer_app|∅|backup|terminal_failure|pending|0|0|∅|∅|2|0|∅|∅"
                : "consumer_web|web_node|backup|terminal_failure|pending|0|0|∅|∅|2|0|∅|∅", await TaskOfAsync(pool, task.Id));
            Assert.Equal(web ? AppCheck : WebCheck, await CheckAsync(pool, task.CheckId));
            Assert.Equal($"{(web ? "web|app" : "app|web")}|terminal_failure|1|1|1|{AppContractNames.ToStorage(code)}", await TransferOfAsync(pool, task.Id));
            Assert.Equal(fixedPart, await pool.RowAsync(kept, ("@id", task.Id.ToString())));
            Assert.Equal(web ? "consumer_app" : "consumer_web", await pool.RowAsync("""
                SELECT e.channel FROM collector_tasks t JOIN collector_platform_entries e ON e.id = t.platform_entry_id AND e.platform_code = t.platform_code
                WHERE t.id = UUID_TO_BIN(@id);
                """, ("@id", task.Id.ToString())));
            var audit = await pool.LastEventAsync("task_transferred", binding);
            Assert.Equal((web ? "web" : "app", web ? "app" : "web", "terminal_failure", 1), (audit.GetProperty("from").GetString(), audit.GetProperty("to").GetString(),
                audit.GetProperty("reason").GetString(), audit.GetProperty("leaseVersion").GetInt32()));
        }
        // Nothing was released or charged; the run is still open.
        Assert.Equal(before, await AccountAsync(pool, tenant));
        Assert.Equal("running", await pool.RowAsync("SELECT status FROM visibility_runs WHERE id = UUID_TO_BIN(@id);", ("@id", run.ToString())));
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));

        // The backup answers: one check, one charge each.
        var doubao = await LeaseAsync(store, node, accounts["doubao"].Web);
        Assert.Equal((3, "consumer_web"), (doubao.LeaseVersion, doubao.Channel));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-doubao", doubao))).Disposition);
        Assert.Equal("web_collector|scraped|observed_surface|succeeded|captured|1|fast", await CheckAsync(pool, doubao.CheckId));
        var qwen = await LeaseAsync(store, node, accounts["qwen"].App);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, qwen) with { DeviceId = "AVD-qwen" })).Disposition);
        Assert.Equal("app_collector|app|observed_surface|succeeded|captured|1|fast", await CheckAsync(pool, qwen.CheckId));
        Assert.Equal("950.000|30.000|20.000", await AccountAsync(pool, tenant));

        // The backup fails for good: everything is given back, once, and there is no way back to the primary.
        var kimi = await LeaseAsync(store, node, accounts["kimi"].App);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, accounts["kimi"].App, kimi, AppFailureCode.ChallengeRequired, "not_sent"))).TaskDisposition);
        Assert.Equal("app_collector|app|observed_surface|cancelled|released|1|fast", await CheckAsync(pool, kimi.CheckId));
        Assert.Equal("web|app|terminal_failure|1|1|1|collection_timeout", await TransferOfAsync(pool, kimi.Id));
        Assert.Equal("960.000|20.000|20.000", await AccountAsync(pool, tenant));
        Assert.Equal(5, await pool.CountAsync("SELECT COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));
    });

    // Rows 3 and 4: an answer without enough sources is a failure of the channel, whoever judged it; on the backup it is the end.
    [AppChannelMySqlFact]
    public Task UnqualifiedCitationsMoveTheTaskOnceAndEndItOnTheBackup() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("cite");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var yuanbao = await AccountsAsync(pool, node, "tencent_yuanbao");
        await RunAsync(pool, tenant, 1, "doubao", "qwen", "tencent_yuanbao");
        var store = pool.Store(tenant);

        // App: 7 of 10. The collector is told it is refused; the task waits on the web channel, the primary does not ask again.
        var app = await LeaseAsync(store, node, doubao.App);
        var refused = await store.SubmitResultAsync(Result(node, app, "key-app-1", citations: Links(7)) with { DeviceId = "AVD-doubao", CitationsDisplayed = 10 });
        Assert.Equal((CollectorResultDisposition.Stale, null, "citation_unqualified", new AppCitationCounts(10, 7, 80)), (refused.Disposition, refused.CheckId, refused.Reason, refused.Citations));
        Assert.Equal("app|web|citation_unqualified|1|1|1|citation_incomplete", await TransferOfAsync(pool, app.Id));
        Assert.Equal("consumer_web|web_node|backup|citation_unqualified|pending|0|0|∅|∅|2|0|∅|∅", await TaskOfAsync(pool, app.Id));
        Assert.Equal(WebCheck, await CheckAsync(pool, app.CheckId));
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, await pool.BindAsync(node, "AVD-other", "doubao"), 60))).Reason);
        // 8 of 10 on the backup counts, and only its answer and its sources are there.
        var web = await LeaseAsync(store, node, doubao.Web);
        Assert.Equal(app.Id, web.Id);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-doubao", web, Links(8)) with { CitationsDisplayed = 10 })).Disposition);
        Assert.Equal("succeeded|∅|1|8|captured", await OutcomeAsync(pool, app));

        // Web: none at all, then the App has none either: not collected, everything back, the reason is the sources.
        var first = await LeaseAsync(store, node, qwen.Web);
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(WebResult(node, "web-qwen", first) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason);
        Assert.Equal(AppCheck, await CheckAsync(pool, first.CheckId));
        var second = await LeaseAsync(store, node, qwen.App);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(Result(node, second, "key-app-2") with { DeviceId = "AVD-qwen", Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason);
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, first));
        Assert.Equal("web|app|citation_unqualified|1|1|1|citation_incomplete", await TransferOfAsync(pool, first.Id));

        // The collector judged it itself (PRD 4.4, both ends run the same check).
        var own = await LeaseAsync(store, node, yuanbao.App);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, yuanbao.App, own, AppFailureCode.CitationIncomplete, "sent")
            with { Detail = AppFailureDetail.NoCitations, CitationsDisplayed = 0, CitationsUsable = 0 })).TaskDisposition);
        Assert.Equal("app|web|citation_unqualified|1|1|1|citation_incomplete", await TransferOfAsync(pool, own.Id));
        var last = await LeaseAsync(store, node, yuanbao.Web);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, yuanbao.Web, last, AppFailureCode.CitationIncomplete, "sent"))).TaskDisposition);
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, last));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    // The primary had an answer without enough sources, the backup none at all for another reason: the customer is told about the sources (design §9.4),
    // whether a failure or the deadline ends the task. A transfer for any other reason keeps what went wrong on the backup.
    [AppChannelMySqlFact]
    public Task TheSourcesStayTheReasonWhenTheBackupFailsForAnother() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("why");
        var (app, web) = await AccountsAsync(pool, node, "doubao");
        var other = await AccountsAsync(pool, node, "deepseek");
        await RunAsync(pool, tenant, 1, "doubao", "deepseek");
        var store = pool.Store(tenant);
        var first = await LeaseAsync(store, node, app);
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(Result(node, first, "key-why-1") with { DeviceId = "AVD-doubao", Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason);
        var second = await LeaseAsync(store, node, web);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, web, second, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "doubao", second.Id));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, first));
        Assert.Equal("未采集：未获取到足够的引用来源。", await pool.RowAsync("SELECT reason FROM credit_ledger WHERE monitoring_check_id = UUID_TO_BIN(@check) AND entry_type = 'release';", ("@check", first.CheckId.ToString())));

        var plain = await LeaseAsync(store, node, other.App);
        await store.ReportFailureAsync(Failure(node, other.App, plain, AppFailureCode.RateLimited, "sent"));
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", plain.Id.ToString()));
        Assert.Equal(1, await Sweeper(pool, tenant).ExpireOverdueTasksAsync());
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CAPACITY|0|0|released", await OutcomeAsync(pool, plain));
    });

    // Row 5: an ordinary failure is retried on the primary until the switch time; the first one after it moves the task.
    [AppChannelMySqlFact]
    public Task AnOrdinaryFailureStaysOnThePrimaryUntilTheSwitchTime() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("ordinary");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        await RunAsync(pool, tenant, 1, "doubao", "qwen");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        var app = await LeaseAsync(store, node, doubao.App);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, doubao.App, app, AppFailureCode.AppCrashed, "sent"))).TaskDisposition);
        var web = await LeaseAsync(store, node, qwen.Web);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, qwen.Web, web, AppFailureCode.AppCrashed, "not_sent"))).TaskDisposition);
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.StartsWith("consumer_app|∅|primary|∅|retryable_failed|1|1|app_crashed|", await TaskOfAsync(pool, app.Id));
        Assert.StartsWith("consumer_web|web_node|primary|∅|retryable_failed|1|1|app_crashed|", await TaskOfAsync(pool, web.Id));

        // Leased again in time, the switch comes while it is being collected: the sweep leaves it alone, the failure moves it.
        var again = await LeaseAsync(store, node, await pool.BindAsync(node, "AVD-second", "doubao"));
        Assert.Equal(app.Id, again.Id);
        await DueAsync(pool, app.Id);
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        var binding = Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(lease_app_binding_id) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", app.Id.ToString())));
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, binding, again, AppFailureCode.AppCrashed, "not_sent"))).TaskDisposition);
        Assert.Equal("app|web|switch_due|2|2|2|app_crashed", await TransferOfAsync(pool, app.Id));
        // The other one still waits for its retry when its switch comes: the sweep moves it.
        await DueAsync(pool, web.Id);
        Assert.Equal(1, await sweeper.TransferDueTasksAsync());
        Assert.Equal("web|app|switch_due|1|1|1|app_crashed", await TransferOfAsync(pool, web.Id));
        Assert.Equal("consumer_app|∅|backup|switch_due|pending|0|0|∅|∅|2|0|∅|∅", await TaskOfAsync(pool, web.Id));
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal("980.000|20.000|0.000", await AccountAsync(pool, tenant));
    });

    // Rows 6 and 7: at the switch time a queued task and one whose lease ran out move; one being collected is left, and stays when it succeeds.
    [AppChannelMySqlFact]
    public Task AtTheSwitchTimeWaitingTasksMoveAndTheOneBeingCollectedFinishes() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("switch");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var (_, _, _, run) = await RunAsync(pool, tenant, 3, "doubao");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        var collecting = await LeaseAsync(store, node, doubao.App);
        var lost = await LeaseAsync(store, node, await pool.BindAsync(node, "AVD-lost", "doubao"));
        await ExpireLeaseAsync(pool, lost.Id);
        // Before the switch an expired App lease is only waiting for the next device.
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        await pool.ExecAsync("UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        Assert.Equal(2, await sweeper.TransferDueTasksAsync());
        Assert.Equal("app|web|switch_due|1|1|0|lease_expired", await TransferOfAsync(pool, lost.Id));
        Assert.Equal("app|web|switch_due|0|0|0|-", (await RowsAsync(pool.Cs, """
            SELECT CONCAT_WS('|', from_channel, to_channel, reason, from_lease_version, from_attempt_count, from_failure_count, COALESCE(from_error_code, '-'))
            FROM collector_task_transfers WHERE tenant_id = UUID_TO_BIN(@tenant) AND from_attempt_count = 0;
            """, ("@tenant", tenant.ToString()))).Single()[0]);
        Assert.Equal("worker|∅|∅", await pool.RowAsync("SELECT actor, node_id, binding_id FROM collector_app_events WHERE event_kind = 'task_transferred' AND task_id = UUID_TO_BIN(@id);",
            ("@id", lost.Id.ToString())));
        Assert.Equal("-", await TransferOfAsync(pool, collecting.Id));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, collecting) with { DeviceId = "AVD-doubao" })).Disposition);
        // Collected on the primary: its switch time is gone and the backup has no task for it.
        Assert.StartsWith("consumer_app|∅|primary|∅|succeeded|1|0|∅|∅|1|0|", await TaskOfAsync(pool, collecting.Id));
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal("970.000|20.000|10.000", await AccountAsync(pool, tenant));
    });

    // Row 8: without a usable backup the primary goes on by its own rules; the switch time stays, so a backup that comes back is still used.
    [AppChannelMySqlFact]
    public Task WithoutAUsableBackupThePrimaryGoesOnToTheDeadline() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("nobackup");
        foreach (var platform in new[] { "doubao", "qwen", "ernie" }) await AccountsAsync(pool, node, platform);
        var ernieWeb = Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(id) FROM collector_app_bindings WHERE node_id = @node AND platform_code = 'ernie' AND channel = 'web';", ("@node", node)));
        var (rig, _, _, run) = await RunAsync(pool, tenant, 1, "doubao", "qwen", "ernie");
        Assert.Equal("doubao:app:primary:web:- ernie:web:primary:-:- qwen:web:primary:app:-", await RoutesAsync(rig, run));
        await pool.ExecAsync("UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        var store = pool.Store(tenant);

        // The web channel is paused for doubao; the App is not open for this tenant (qwen); ernie has no backup at all.
        await PauseAsync(pool.Cs, "web", "doubao");
        Assert.Equal(0, await Sweeper(pool).TransferDueTasksAsync());
        Assert.Equal(0, await new AppCollectionStore(pool.Database).TransferDueTasksAsync());
        Assert.Equal("doubao:app:primary:web:- ernie:web:primary:-:- qwen:web:primary:app:-", await RoutesAsync(rig, run));
        Assert.Equal(3, await pool.CountAsync("SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) AND switch_at IS NOT NULL;", ("@run", run.ToString())));
        // Each way a channel can be unavailable.
        foreach (var (off, on) in new[]
                 {
                     ("UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'app';", "UPDATE collection_channel_switches SET enabled = TRUE WHERE channel = 'app';"),
                     ("UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'qwen' AND channel = 'consumer_app';", "UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'qwen' AND channel = 'consumer_app';"),
                     ("UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = 'qwen';", "UPDATE collector_app_platform_states SET paused_at = NULL, pause_reason = NULL WHERE platform_code = 'qwen';"),
                     ("UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = 'login_required' WHERE platform_code = 'qwen' AND channel = 'app';", "UPDATE collector_app_bindings SET status = 'active', stopped_at = NULL, stop_reason = NULL WHERE platform_code = 'qwen' AND channel = 'app';"),
                 })
        {
            await pool.ExecAsync(off);
            Assert.Equal(0, await Sweeper(pool, tenant).TransferDueTasksAsync());
            await pool.ExecAsync(on);
        }
        // Back (an account that is only offline counts): transferred now.
        await StopAccountAsync(pool.Cs, "app", "qwen", "device_offline");
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal("doubao:app:primary:web:- ernie:web:primary:-:- qwen:app:backup:app:switch_due", await RoutesAsync(rig, run));

        // Without a backup the task waits for another web account; the third one that fails ends it and gives the credits back.
        var ernie = await LeaseAsync(store, node, ernieWeb);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, ernieWeb, ernie, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        Assert.Equal(CollectorTaskDisposition.Failed, await UseUpWebAccountsAsync(pool, store, node, "ernie", ernie.Id));
        Assert.StartsWith("consumer_web|web_node|primary|∅|terminal_failed|3|3|collection_timeout|∅|3|0|", await TaskOfAsync(pool, ernie.Id));
        Assert.Equal("980.000|20.000|0.000", await AccountAsync(pool, tenant));

        // The deadline comes with doubao still waiting: past it nothing is transferred, however available the backup is.
        await pool.ExecAsync("DELETE FROM collector_web_platform_states; UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        Assert.Equal(0, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal(2, await Sweeper(pool, tenant).ExpireOverdueTasksAsync());
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, tenant));
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) AND switch_at IS NOT NULL;", ("@run", run.ToString())));
        Assert.Equal("cancelled", await pool.RowAsync("SELECT status FROM visibility_runs WHERE id = UUID_TO_BIN(@id);", ("@id", run.ToString())));
    });

    // A web lease that ran out without a report, with no other web account to ask: it moves without waiting for the switch time.
    [AppChannelMySqlFact]
    public Task AWebLeaseThatRanOutWithoutAReportMovesAtOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("lost");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var ernie = await AccountsAsync(pool, node, "ernie");
        await RunAsync(pool, tenant, 1, "qwen", "ernie");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        var (first, alone) = (await LeaseAsync(store, node, qwen.Web), await LeaseAsync(store, node, ernie.Web));
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        await ExpireLeaseAsync(pool, first.Id);
        await ExpireLeaseAsync(pool, alone.Id);
        // Also when it is too late in the cycle for a switch by time.
        await pool.ExecAsync("UPDATE collector_tasks SET switch_at = NULL WHERE id = UUID_TO_BIN(@id);", ("@id", first.Id.ToString()));
        Assert.Equal(1, await sweeper.TransferDueTasksAsync());
        Assert.Equal("web|app|lease_lost|1|1|0|lease_expired", await TransferOfAsync(pool, first.Id));
        Assert.Equal("-", await TransferOfAsync(pool, alone.Id));
        // On the backup the App's own rule holds: an expired lease goes to the next device, never back to the web.
        var app = await LeaseAsync(store, node, qwen.App);
        Assert.Equal((first.Id, 3), (app.Id, app.LeaseVersion));
        await ExpireLeaseAsync(pool, first.Id);
        Assert.Equal(0, await sweeper.TransferDueTasksAsync());
        Assert.Equal((first.Id, 4), (await LeaseAsync(store, node, await pool.BindAsync(node, "AVD-next", "qwen"))) is var next ? (next.Id, next.LeaseVersion) : default);
    });

    // The retry budget is used up: no more retries on this channel, so the backup is used at once. Its own budget starts from zero.
    [AppChannelMySqlFact]
    public Task AUsedUpRetryBudgetMovesTheTask() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("budget");
        await AccountsAsync(pool, node, "doubao");
        var qwen = await AccountsAsync(pool, node, "qwen");
        await RunAsync(pool, tenant, 1, "doubao", "qwen");
        var budget = new AppRetryPolicyOptions { Enabled = true }.ToPolicy().TaskContractBudget;
        async Task<(AppLeasedTask Task, CollectorTaskDisposition? Disposition)> ContractAsync(string platform, int i)
        {
            var binding = await pool.BindAsync(node, $"AVD-{platform}-{i}", platform);
            await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) WHERE tenant_id = UUID_TO_BIN(@tenant) AND status = 'retryable_failed' AND last_block_reason IS NULL;",
                ("@tenant", tenant.ToString()));
            var task = (await PolicyStore(pool, tenant).LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            return (task, (await PolicyStore(pool, tenant).ReportFailureAsync(Failure(node, binding, task, AppFailureCode.ContractChanged, "not_sent"))).TaskDisposition);
        }
        AppLeasedTask? last = null;
        for (var i = 1; i <= budget; i++)
        {
            if (last is not null) Assert.Equal("-", await TransferOfAsync(pool, last.Id));
            (last, var disposition) = await ContractAsync("doubao", i);
            Assert.Equal(CollectorTaskDisposition.Requeued, disposition);
        }
        Assert.Equal($"app|web|retry_paused|{budget}|{budget}|{budget}|contract_changed", await TransferOfAsync(pool, last!.Id));
        Assert.Equal($"consumer_web|web_node|backup|retry_paused|pending|0|0|∅|∅|{budget + 1}|0|∅|∅", await TaskOfAsync(pool, last.Id));
        Assert.Equal("1", await pool.RowAsync("SELECT next_attempt_at <= UTC_TIMESTAMP(6) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", last.Id.ToString())));

        // qwen fails before sending on the web as often, then moves by time: the first failure on the App does not use up a budget.
        for (var i = 0; i < budget; i++)
        {
            await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) WHERE tenant_id = UUID_TO_BIN(@tenant) AND platform_code = 'qwen';", ("@tenant", tenant.ToString()));
            var task = await LeaseAsync(PolicyStore(pool, tenant), node, qwen.Web);
            await PolicyStore(pool, tenant).ReportFailureAsync(Failure(node, qwen.Web, task, AppFailureCode.ContractChanged, "not_sent"));
            await pool.AgeTaskAttemptsAsync(task.Id);
            await DueAsync(pool, task.Id);
            await pool.ExecAsync("UPDATE collector_tasks SET switch_at = IF(@last, switch_at, UTC_TIMESTAMP(6) + INTERVAL 1 HOUR) WHERE id = UUID_TO_BIN(@id);", ("@last", i == budget - 1), ("@id", task.Id.ToString()));
        }
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        var (moved, _) = await ContractAsync("qwen", 1);
        Assert.StartsWith("consumer_app|∅|backup|switch_due|retryable_failed|1|1|contract_changed|∅|", await TaskOfAsync(pool, moved.Id));
    });

    // ---- Cycles longer than a day ----

    // Created yesterday at 23:00 Shanghai time on a platform collected every three days, or weekly: the transfer keeps the cycle's deadline, the
    // pair is still covered (no second task), and the backup's answer is the cycle's only one.
    [AppChannelMySqlFact]
    public Task ATransferAcrossMidnightStaysInItsThreeDayCycle() => AcrossMidnightAsync(MonitoringFrequency.EveryThreeDays);

    [AppChannelMySqlFact]
    public Task ATransferAcrossMidnightStaysInItsWeeklyCycle() => AcrossMidnightAsync(MonitoringFrequency.Weekly);

    private static Task AcrossMidnightAsync(MonitoringFrequency frequency) => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("cycle");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var rig = Build(pool.Cs, tenant);
        var (site, plan, _) = await BrandAsync(rig, frequency, 1, "doubao");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime);
        await pool.ExecAsync("UPDATE site_targets SET frequency_anchor = @anchor WHERE site_id = UUID_TO_BIN(@site);", ("@anchor", today.AddDays(-1).ToString("yyyy-MM-dd")), ("@site", site.ToString()));
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        var task = await pool.RowAsync("SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        // The next round of the platform is days away: 6 hours after the creation is well before the deadline.
        var days = frequency == MonitoringFrequency.Weekly ? 6 : 2;
        var deadline = $"{today.AddDays(days):yyyy-MM-dd} 11:31";
        const string times = "SELECT CONCAT_WS('|', DATE_FORMAT(deadline_at + INTERVAL 8 HOUR, '%Y-%m-%d %H:%i'), TIMESTAMPDIFF(MINUTE, created_at, switch_at)) FROM collector_tasks WHERE id = UUID_TO_BIN(@id);";
        Assert.Equal($"{deadline}|360", await pool.RowAsync(times, ("@id", task)));
        await pool.ExecAsync("""
            UPDATE collector_tasks SET created_at = @created, switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);
            UPDATE visibility_checks SET created_at = @created WHERE run_id = UUID_TO_BIN(@run);
            """, ("@created", $"{today.AddDays(-1):yyyy-MM-dd} 15:00:00"), ("@id", task), ("@run", run.ToString()));
        Assert.Null(await InstantAsync(rig, site, plan));
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal($"{deadline}|{today.AddDays(-1):yyyy-MM-dd} 23:00", await pool.RowAsync("""
            SELECT CONCAT_WS('|', DATE_FORMAT(deadline_at + INTERVAL 8 HOUR, '%Y-%m-%d %H:%i'), DATE_FORMAT(created_at + INTERVAL 8 HOUR, '%Y-%m-%d %H:%i'))
            FROM collector_tasks WHERE id = UUID_TO_BIN(@id);
            """, ("@id", task)));
        Assert.Null(await InstantAsync(rig, site, plan));

        var store = pool.Store(tenant);
        var web = await LeaseAsync(store, node, doubao.Web);
        Assert.Equal(task, web.Id.ToString());
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-doubao", web))).Disposition);
        Assert.Null(await InstantAsync(rig, site, plan));
        Assert.Equal("1|1|1", await pool.RowAsync("""
            SELECT (SELECT COUNT(*) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant)), (SELECT COUNT(*) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant)),
                   (SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND entry_type = 'capture');
            """, ("@tenant", tenant.ToString())));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    // ---- Late reports, the order of the queue, backfill ----

    // PRD 4.2: what the primary still sends after the transfer is audited and nothing else, before and after the backup has answered.
    [AppChannelMySqlFact]
    public Task WhateverThePrimaryStillReportsAfterTheTransferIsStale() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("late");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var foreign = await pool.BindAsync(node, "AVD-foreign", "doubao");
        await RunAsync(pool, tenant, 1, "doubao");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        var old = await LeaseAsync(store, node, doubao.App);
        await ExpireLeaseAsync(pool, old.Id);
        await DueAsync(pool, old.Id);
        Assert.Equal(1, await sweeper.TransferDueTasksAsync());

        async Task LateAsync(string key)
        {
            var task = await TaskOfAsync(pool, old.Id);
            var check = await CheckAsync(pool, old.CheckId);
            var late = Result(node, old, key) with { DeviceId = "AVD-doubao" };
            Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(late));
            Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Duplicate, null), await store.SubmitResultAsync(late));
            Assert.Equal("stale|consumer_app|∅|∅", await SubmissionAsync(pool, old, key));
            // 200 stale, not a 403 (an App node backs off for ten minutes on that); the binding is not stopped by it either.
            var failure = await store.ReportFailureAsync(Failure(node, doubao.App, old, AppFailureCode.LoginRequired, "unknown"));
            Assert.Equal((CollectorTaskDisposition.Stale, AppBindingStatus.Active), (failure.TaskDisposition, failure.BindingStatus));
            Assert.Equal("stale", await store.ReportSentAsync(new AppSentCommand(node, doubao.App, old.Id, old.LeaseVersion, DateTimeOffset.UtcNow)));
            Assert.Equal(("STALE_LEASE", 409), await CodeAsync(() => store.HeartbeatAsync(new AppHeartbeatCommand(node, old.Id, old.LeaseVersion, 60))));
            Assert.Equal((AppScreenshotRules.ResultNotFoundCode, 404), await CodeAsync(() => store.StoreScreenshotAsync(new AppScreenshotUploadCommand(node, old.Id, old.LeaseVersion,
                new string('a', 64), "image/png", 10, 10, new byte[] { 1, 2, 3 }), System.Reflection.DispatchProxy.Create<IObjectStorage, UnusedStorage>())));
            // A binding that never held the lease is still refused, and so is a version it did not hold.
            Assert.Equal(("APP_BINDING_FORBIDDEN", 403), await CodeAsync(() => store.ReportFailureAsync(Failure(node, foreign, old, AppFailureCode.AppCrashed, "not_sent"))));
            Assert.Equal(("APP_BINDING_FORBIDDEN", 403), await CodeAsync(() => store.ReportFailureAsync(
                Failure(node, doubao.App, old, AppFailureCode.AppCrashed, "not_sent") with { Task = new(old.Id, old.LeaseVersion + 1) })));
            Assert.Equal((task, check), (await TaskOfAsync(pool, old.Id), await CheckAsync(pool, old.CheckId)));
        }
        await LateAsync("key-late-1");
        Assert.Equal("990.000|10.000|0.000", await AccountAsync(pool, tenant));
        var web = await LeaseAsync(store, node, doubao.Web);
        await LateAsync("key-late-2");
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "web-doubao", web))).Disposition);
        await LateAsync("key-late-3");
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    private static async Task<(string, int)> CodeAsync(Func<Task> call)
    {
        var exception = await Assert.ThrowsAsync<CollectorStoreException>(call);
        return (exception.Code, exception.StatusCode);
    }

    /// <summary>No case gets as far as writing a screenshot.</summary>
    public class UnusedStorage : System.Reflection.DispatchProxy
    {
        /// <inheritdoc />
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("不应写入存储。");
    }

    // design 4.1 / 5.4: qwen fails its citations on the web and moves to an App whose answer mode is controlled.
    [AppChannelMySqlFact]
    public Task ATaskMovedToAnAppWithAnswerModesAsksForFastAndTheWebResultsStayReadable() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("mode");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var (_, site, _, _) = await RunAsync(pool, tenant, 1, "qwen");
        // The switch of the platform is on, and a former App row of the brand is still stored as deep.
        await pool.ExecAsync("""
            UPDATE collector_app_platform_states SET answer_mode_control = 1 WHERE platform_code = 'qwen';
            INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, answer_mode, frequency, created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'app_collector', 'qwen', 'app', 'CN', 'zh-CN', @key, FALSE, 'deep', 'daily', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@key", CollectionIdentity.AppTargetKey("qwen")));
        var store = pool.Store(tenant);
        var web = await LeaseAsync(store, node, qwen.Web);
        var refused = WebResult(node, "web-qwen", web) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent };
        Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(refused)).Reason);
        Assert.Equal("consumer_app|∅|backup|citation_unqualified|pending|0|0|∅|∅|2|0|fast|∅", await TaskOfAsync(pool, web.Id));
        Assert.Equal(AppCheck, await CheckAsync(pool, web.CheckId));

        // The web node knows no answer mode: neither the replay nor another late result is a 400.
        var replay = await store.SubmitResultAsync(refused);
        Assert.Equal((CollectorResultDisposition.Duplicate, "citation_unqualified"), (replay.Disposition, replay.Reason));
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(WebResult(node, "web-qwen", web) with { IdempotencyKey = "web-late" }));
        Assert.Equal("stale|consumer_web|web_node|∅", await SubmissionAsync(pool, web, "web-late"));

        // Only a device that declared the mode switch takes it, and the answer costs 10.
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, qwen.App, 60))).Reason);
        await pool.ExecAsync("UPDATE collector_app_bindings SET answer_mode_control = 1 WHERE id = UUID_TO_BIN(@id);", ("@id", qwen.App.ToString()));
        var app = await LeaseAsync(store, node, qwen.App);
        Assert.Equal((web.Id, AnswerMode.Fast), (app.Id, app.AnswerMode));
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, app) with { DeviceId = "AVD-qwen", ConfirmedAnswerMode = AnswerMode.Fast })).Disposition);
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, tenant));
    });

    // The App lease takes tasks that were never tried first: a task from the web counts as one, whatever happened to it there.
    [AppChannelMySqlFact]
    public Task ATaskFromTheWebQueuesWithTheAppsFirstAttempts() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("queue");
        var qwen = await AccountsAsync(pool, node, "qwen");
        var (_, _, _, run) = await RunAsync(pool, tenant, 2, "qwen");
        var store = pool.Store(tenant);
        // Rank 2 waits on the App for its second attempt; rank 1 failed on the web twice.
        await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE run_id = UUID_TO_BIN(@run) AND fair_rank = 2;", ("@run", run.ToString()));
        var first = await LeaseAsync(store, node, qwen.Web);
        await store.ReportFailureAsync(Failure(node, qwen.Web, first, AppFailureCode.AppCrashed, "not_sent"));
        await pool.AgeTaskAttemptsAsync(first.Id);
        var retried = await LeaseAsync(store, node, qwen.Web);
        Assert.Equal((first.Id, 2), (retried.Id, retried.LeaseVersion));
        await store.ReportFailureAsync(Failure(node, qwen.Web, retried, AppFailureCode.CollectionTimeout, "sent"));
        await pool.ExecAsync("""
            UPDATE collector_tasks SET channel = 'consumer_app', required_web_executor = NULL, route_role = 'backup', switch_at = NULL, attempt_count = 1,
                next_attempt_at = UTC_TIMESTAMP(6), created_at = created_at - INTERVAL 1 HOUR, fair_rank = 1
            WHERE run_id = UUID_TO_BIN(@run) AND id <> UUID_TO_BIN(@id);
            UPDATE collector_tasks SET fair_rank = 2 WHERE id = UUID_TO_BIN(@id);
            """, ("@run", run.ToString()), ("@id", first.Id.ToString()));
        Assert.Equal(first.Id, (await LeaseAsync(store, node, qwen.App)).Id);
    });

    // A task that moved from the App to the web is requeued in place while it waits there; not while an account holds it, nor behind a lease that ran out.
    [AppChannelMySqlFact]
    public Task ABackfillResetsAMovedTaskTheWebHasNotAskedYet() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("backfill");
        var doubao = await AccountsAsync(pool, node, "doubao");
        await RunAsync(pool, tenant, 1, "doubao");
        var store = pool.Store(tenant);
        var app = await LeaseAsync(store, node, doubao.App);
        await store.ReportFailureAsync(Failure(node, doubao.App, app, AppFailureCode.RateLimited, "sent"));
        async Task<int> ResetAsync()
        {
            await using var c = new MySqlConnection(pool.Cs);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            var reset = await AppMonitoringPlan.RequeueOpenTasksAsync(c, t, [app.Id], default);
            await t.CommitAsync();
            return reset.Count;
        }
        Assert.Equal(1, await ResetAsync());
        var web = await LeaseAsync(store, node, doubao.Web);
        Assert.Equal(0, await ResetAsync());
        await store.ReportFailureAsync(Failure(node, doubao.Web, web, AppFailureCode.AppCrashed, "not_sent"));
        await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE id = UUID_TO_BIN(@id);", ("@id", app.Id.ToString()));
        Assert.Equal(1, await ResetAsync());
        await pool.AgeTaskAttemptsAsync(app.Id);
        var again = await LeaseAsync(store, node, doubao.Web);
        await ExpireLeaseAsync(pool, again.Id);
        Assert.Equal(0, await ResetAsync());
        Assert.Equal("990.000|10.000|0.000", await AccountAsync(pool, tenant));
    });

    // ---- What the sweep must not touch, and its batches ----

    // Tasks that are not routed (created before 093, free checks, test runs), or whose credits are not held, are never moved.
    [AppChannelMySqlFact]
    public Task OnlyRoutedTasksWithTheirCreditsHeldAreMoved() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("only");
        var doubao = await AccountsAsync(pool, node, "doubao");
        var (_, site, _, run) = await RunAsync(pool, tenant, 3, "doubao");
        var test = (await new DomesticCollectorStore(pool.Database).CreateRunAsync(new CreateVisibilityRunCommand(tenant, site,
            [Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(prompt_id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;", ("@run", run.ToString())))],
            [new CollectorPlatformSelection("doubao", "doubao.consumer_web")], $"web-test-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"))).RunId;
        await pool.ExecAsync("""
            UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE tenant_id = UUID_TO_BIN(@tenant);
            UPDATE collector_tasks SET route_version = NULL, route_primary = NULL, route_backup = NULL, route_role = NULL WHERE run_id = UUID_TO_BIN(@run) AND fair_rank = 1;
            UPDATE monitoring_credit_items i JOIN collector_tasks t ON t.check_id = i.check_id SET i.status = 'released' WHERE t.run_id = UUID_TO_BIN(@run) AND t.fair_rank = 2;
            """, ("@tenant", tenant.ToString()), ("@run", run.ToString()));
        var store = pool.Store(tenant);
        var unrouted = await LeaseAsync(store, node, doubao.App);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, doubao.App, unrouted, AppFailureCode.ChallengeRequired, "not_sent"))).TaskDisposition);
        Assert.Equal(1, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal("3|backup", await pool.RowAsync("""
            SELECT t.fair_rank, t.route_role FROM collector_task_transfers x JOIN collector_tasks t ON t.id = x.task_id WHERE x.tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant.ToString())));
        Assert.Equal("consumer_web|pending", await pool.RowAsync("SELECT channel, status FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", test.ToString())));
    });

    // More than a batch of tasks whose backup is not available stand in front: the others are moved all the same, over several batches.
    [AppChannelMySqlFact]
    public Task TasksThatCannotMoveDoNotHoldUpTheRest() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("batches");
        await AccountsAsync(pool, node, "doubao");
        await AccountsAsync(pool, node, "deepseek");
        var prompts = PlatformTaskTransfer.SweepBatchSize + 5;
        await pool.ExecAsync("UPDATE credit_accounts SET available_credits = 5000 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
        var (_, _, _, run) = await RunAsync(pool, tenant, prompts, "doubao", "deepseek");
        await PauseAsync(pool.Cs, "web", "doubao");
        await pool.ExecAsync("""
            UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) - INTERVAL IF(platform_code = 'doubao', 60, 1) SECOND WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));
        Assert.Equal(prompts, await Sweeper(pool, tenant).TransferDueTasksAsync());
        Assert.Equal($"{prompts}|0", await pool.RowAsync("""
            SELECT SUM(platform_code = 'deepseek'), SUM(platform_code = 'doubao') FROM collector_task_transfers WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant.ToString())));
    });

    // The deadline pass tells the reason of a task under the citation rule as the failure report does, and clears the switch time.
    [AppChannelMySqlFact]
    public Task TheDeadlinePassKeepsTheCitationReasonOnlyUnderTheRule() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("reason");
        await AccountsAsync(pool, node, "doubao");
        var (_, _, _, run) = await RunAsync(pool, tenant, 2, "doubao");
        await pool.ExecAsync("""
            UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, failure_count = 1, last_error_code = 'citation_incomplete',
                citation_rule = IF(fair_rank = 1, 1, NULL) WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));
        Assert.Equal(2, await Sweeper(pool, tenant).ExpireOverdueTasksAsync());
        Assert.Equal("APP_NOT_COLLECTED_CITATIONS,APP_NOT_COLLECTED_FAILED|0", await pool.RowAsync("""
            SELECT GROUP_CONCAT(c.error_code ORDER BY t.fair_rank), SUM(t.switch_at IS NOT NULL) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            WHERE t.run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString())));
    });

    // design §13: the switch query reads its own index in order; every other table is looked up by a unique key. What the accounts have asked
    // (12-29-web-account-pool-rotation) is worked out once and not once per task.
    [AppChannelMySqlFact]
    public Task TheSweepReadsItsIndexesInOrder() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("plan");
        await AccountsAsync(pool, node, "doubao");
        await RunAsync(pool, tenant, 5, "doubao");
        (string, CycleChannel)[] backups = [("doubao", CycleChannel.Web), ("qwen", CycleChannel.App)];
        var (exhausted, values) = PlatformTaskTransfer.SweepQuery(0, backups, AppTenantScope.AllTenants);
        await using (var c = new MySqlConnection(pool.Cs))
        {
            await c.OpenAsync();
            var plan = await DomesticCollectorStore.QueryRowsAsync(c, null, "EXPLAIN " + exhausted, default, values);
            Assert.Equal("ix_collector_tasks_app_claim", plan.Single(row => row[2] == "task")[6]);
            Assert.DoesNotContain(plan, row => row[1].StartsWith("DEPENDENT", StringComparison.Ordinal));
        }
        foreach (var (index, key) in new[] { (1, "ix_collector_tasks_switch") })
            foreach (var scope in new[] { AppTenantScope.AllTenants, AppTenantScope.Closed, new AppTenantScope(false, [tenant]) })
            {
                var (sql, parameters) = PlatformTaskTransfer.SweepQuery(index, backups, scope);
                await using var c = new MySqlConnection(pool.Cs);
                await c.OpenAsync();
                var plan = await DomesticCollectorStore.QueryRowsAsync(c, null, "EXPLAIN " + sql, default, parameters);
                // id, select_type, table, partitions, type, possible_keys, key, key_len, ref, rows, filtered, Extra
                if (scope == AppTenantScope.Closed && plan.Count == 1) continue;
                var task = plan[0];
                Assert.Equal(("task", "range", key), (task[2], task[4], task[6]));
                Assert.All(plan, row => Assert.DoesNotContain("filesort", row[11]));
                Assert.All(plan.Skip(1), row => Assert.Contains(row[4], new[] { "eq_ref", "const", "ref" }));
            }
    });
}
