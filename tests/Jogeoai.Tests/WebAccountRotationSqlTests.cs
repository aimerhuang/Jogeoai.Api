using System.Collections.Concurrent;
using System.Diagnostics;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.PlatformTransferSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页号池（Trellis 12-29-web-account-pool-rotation）：账号不占模拟器配额、上报批量刷新、同题优先换没问过的账号、没有别的账号时原账号可再问、失败换号、
/// 并发领取与账号不足告警。隔离库须已执行 001–093。夹具与 <see cref="PlatformTransferSqlTests"/> 相同；日期靠改写时间戳推进。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class WebAccountRotationSqlTests
{
    private const string WindowStart = "(TIMESTAMP(DATE(UTC_TIMESTAMP(6) + INTERVAL 8 HOUR)) - INTERVAL 8 HOUR - INTERVAL 2 DAY)";

    private static AppBindingReport Web(string device, string platform, string label) => new(device, platform, label, "camoufox", "1", "1", "macOS", "ok", Channel: "web");

    private static Task<Guid> AccountAsync(Pool pool, string node, string platform, int number)
        => WebBindAsync(pool, node, $"{platform}-{number:00}", platform, $"{platform}-{number:00}-{Guid.NewGuid():N}");

    private static async Task<AppLeaseEmptyReason?> NothingAsync(AppCollectorPoolStore store, string node, Guid binding)
        => (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))) is { Task: null } empty ? empty.Reason : null;

    // Puts the moment the account asked at a time of the database clock.
    private static Task AskedAtAsync(Pool pool, Guid task, string at) => pool.ExecAsync($"""
        UPDATE collector_app_device_attempts SET leased_at = {at} - INTERVAL 1 MINUTE, sent_at = {at}, lease_until = {at} + INTERVAL 1 MINUTE WHERE task_id = UUID_TO_BIN(@id);
        """, ("@id", task.ToString()));

    [AppChannelMySqlFact]
    public Task WebAccountsTakeNoPlaceOfTheEmulators() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("quota", defaultDeviceCap: true);
        var suffix = Guid.NewGuid().ToString("N");
        string[] platforms = ["doubao", "deepseek", "qwen", "kimi", "tencent_yuanbao", "ernie", "zhipu_qingyan"];
        var web = platforms.SelectMany(platform => Enumerable.Range(1, 3).Select(i => Web($"{platform}-0{i}", platform, $"{platform}-0{i}-{suffix}"))).ToArray();
        var first = await store.ReportBindingsAsync(new(node, "rev", web));
        Assert.Equal((21, 0), (first.Bindings.Count, first.Rejected.Count));

        // The four emulators of the default quota still fit, the fifth does not.
        for (var i = 1; i <= AppPoolRules.DefaultMaxDevicesPerNode; i++) await pool.BindAsync(node, $"AVD-{i}", "doubao");
        var fifth = await store.ReportBindingsAsync(new(node, "rev", [new AppBindingReport("AVD-5", "doubao", $"avd-5-{suffix}", "pkg", "1", "1", "15", "ok")]));
        Assert.Equal(AppPoolRules.DeviceLimitExceededCode, Assert.Single(fifth.Rejected).Code);
        await store.ResumeBindingAsync(first.Bindings[0].BindingId, null);
        var view = await store.GetNodeAsync(node);
        Assert.Equal((4, 4), (view.Devices, view.MaxDevices));
        Assert.Equal(platforms.Length, view.WebAccounts.Count);
        Assert.Equal(new WebAccountCount("doubao", 3, 1), view.WebAccounts.Single(item => item.PlatformCode == "doubao"));
        // Lowering the quota to the emulators alone is allowed.
        Assert.False(await store.SetNodeMaxDevicesAsync(node, 4, null));
        Assert.Equal("APP_NODE_MAX_DEVICES_BELOW_REGISTERED", (await Assert.ThrowsAsync<CollectorStoreException>(() => store.SetNodeMaxDevicesAsync(node, 3, null))).Code);
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id = @node AND event_kind = 'binding_registered' AND JSON_EXTRACT(detail, '$.approvalPending') = TRUE AND JSON_VALUE(detail, '$.deviceId') = 'qwen-02';", ("@node", node)));
    });

    // R1.2 / R1.3: a full terminal reports in as many statements as a small one; one account more is refused.
    [AppChannelMySqlFact]
    public Task AReportWithoutChangesCostsTheSameHoweverManyAccounts() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        async Task<(int Statements, double Seconds, AppBindingReportResult Result)> ReportAsync(string node, AppBindingReport[] bindings)
        {
            var count = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "MySqlConnector", Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity => { if (activity.OperationName == "Execute") Interlocked.Increment(ref count); },
            };
            ActivitySource.AddActivityListener(listener);
            var clock = Stopwatch.StartNew();
            var result = await store.ReportBindingsAsync(new(node, "rev", bindings));
            return (count, clock.Elapsed.TotalSeconds, result);
        }
        async Task<(string Node, AppBindingReport[] Bindings)> SeedAsync(int accounts)
        {
            var (node, _) = await pool.NodeAsync($"bulk{accounts}", defaultDeviceCap: true);
            var tag = Guid.NewGuid().ToString("N");
            await pool.ExecAsync("""
                SET SESSION cte_max_recursion_depth = 2000;
                INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, channel, account_label, app_package, reviewed_app_version, installed_app_version,
                    android_version, status, approved_at, last_seen_at, created_at, updated_at)
                WITH RECURSIVE seq AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM seq WHERE n < @n)
                SELECT UUID_TO_BIN(UUID()), @node, CONCAT('qwen-', n), 'qwen', 'web', CONCAT(@tag, '-', n), 'camoufox', '1', '1', 'macOS', 'active', UTC_TIMESTAMP(6),
                       UTC_TIMESTAMP(6) - INTERVAL 1 HOUR, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) FROM seq;
                """, ("@n", accounts), ("@node", node), ("@tag", tag));
            return (node, [.. Enumerable.Range(1, accounts).Select(n => Web($"qwen-{n}", "qwen", $"{tag}-{n}"))]);
        }
        var small = await SeedAsync(7);
        var full = await SeedAsync(WebAccountRotationRules.MaxAccountsPerNode);
        // The first report writes the device rows, one by one; from then on nothing changes.
        await store.ReportBindingsAsync(new(small.Node, "rev", small.Bindings));
        await store.ReportBindingsAsync(new(full.Node, "rev", full.Bindings));
        await pool.ExecAsync("UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE node_id = @node;", ("@node", full.Node));
        var few = await ReportAsync(small.Node, small.Bindings);
        var many = await ReportAsync(full.Node, full.Bindings);
        Assert.Equal((WebAccountRotationRules.MaxAccountsPerNode, 0), (many.Result.Bindings.Count, many.Result.Rejected.Count));
        Assert.True(few.Statements > 0);
        Assert.Equal(few.Statements, many.Statements);
        Assert.True(many.Seconds < 1, $"{many.Seconds:F2} s");
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_bindings WHERE node_id = @node AND last_seen_at < UTC_TIMESTAMP(6) - INTERVAL 5 MINUTE;", ("@node", full.Node)));
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_devices WHERE node_id = @node AND last_reported_at < UTC_TIMESTAMP(6) - INTERVAL 5 MINUTE;", ("@node", full.Node)));

        var one = await store.ReportBindingsAsync(new(full.Node, "rev", [Web("qwen-extra", "qwen", $"extra-{Guid.NewGuid():N}")]));
        Assert.Equal(WebAccountRotationRules.AccountLimitExceededCode, Assert.Single(one.Rejected).Code);
        // A change is still written, together with accounts that did not change.
        var stopped = await store.ReportBindingsAsync(new(small.Node, "rev", [small.Bindings[0] with { Health = "login_required" }, .. small.Bindings[1..]]));
        Assert.Equal((AppBindingStatus.Stopped, 6), (stopped.Bindings[0].Status, stopped.Bindings.Count(item => item.Status == AppBindingStatus.Active)));
        Assert.Equal("login_required", await pool.RowAsync("SELECT stop_reason FROM collector_app_bindings WHERE node_id = @node AND device_id = 'qwen-1';", ("@node", small.Node)));
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id = @node AND event_kind = 'binding_stopped';", ("@node", small.Node)));
        // It stays stopped, and quiet, on an ok report.
        Assert.Equal(AppBindingStopReason.LoginRequired, (await store.ReportBindingsAsync(new(small.Node, "rev", small.Bindings))).Bindings[0].StopReason);
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id = @node AND event_kind = 'binding_stopped';", ("@node", small.Node)));
    });

    // R2: two brands ask the same words. While another account could ask, the account takes the later question instead; from the fourth calendar day
    // the question counts as new to it.
    [AppChannelMySqlFact]
    public Task AQuestionIsKeptForAnotherAccountForThreeCalendarDaysWhicheverBrandAsks() => RoutedAsync(async (pool, seedTenant) =>
    {
        var (mine, theirs) = (await seedTenant(), await seedTenant());
        var (node, _) = await pool.NodeAsync("days");
        var account = await AccountAsync(pool, node, "ernie", 1);
        await AccountAsync(pool, node, "ernie", 2);
        var (_, _, _, first) = await RunAsync(pool, mine, 1, "ernie");
        var store = pool.Store(mine, theirs);
        var asked = await LeaseAsync(store, node, account);
        Assert.Equal(first, asked.RunId);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "ernie-01", asked))).Disposition);

        var (_, _, _, second) = await RunAsync(pool, theirs, 2, "ernie");
        var other = await LeaseAsync(store, node, account);
        Assert.Equal((second, 2), (other.RunId, int.Parse(await pool.RowAsync("SELECT fair_rank FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", other.Id.ToString())))));
        await pool.FinishAsync(other.Id);
        // The last instant that still counts as the day before yesterday, and the one before it.
        await AskedAtAsync(pool, asked.Id, WindowStart);
        Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
        await AskedAtAsync(pool, asked.Id, $"({WindowStart} - INTERVAL 1 MICROSECOND)");
        Assert.Equal(second, (await LeaseAsync(store, node, account)).RunId);
    });

    // R3: A asks and fails, B answers: one answer, one charge; what A sends later is only audited.
    [AppChannelMySqlFact]
    public Task AFailedQuestionGoesToAnotherAccountAndIsChargedOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("rotate");
        var (a, b) = (await AccountAsync(pool, node, "qwen", 1), await AccountAsync(pool, node, "qwen", 2));
        await pool.BindAsync(node, "AVD-qwen", "qwen");
        await RunAsync(pool, tenant, 1, "qwen");
        var store = pool.Store(tenant);
        var first = await LeaseAsync(store, node, a);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, a, first, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
        // With another account to ask, the backup is not used yet.
        Assert.Equal("-", await TransferOfAsync(pool, first.Id));
        Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, a));
        var second = await LeaseAsync(store, node, b);
        Assert.Equal((first.Id, first.CheckId, first.LeaseVersion + 1), (second.Id, second.CheckId, second.LeaseVersion));
        Assert.Equal(CollectorResultDisposition.Stale, (await store.SubmitResultAsync(WebResult(node, "qwen-01", first) with { IdempotencyKey = "late-0001" })).Disposition);
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "qwen-02", second))).Disposition);
        Assert.Equal(CollectorResultDisposition.Stale, (await store.SubmitResultAsync(WebResult(node, "qwen-01", first) with { IdempotencyKey = "late-0002" })).Disposition);
        Assert.Equal("990.000|0.000|10.000", await CreditsAsync(pool, tenant));
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@t) AND entry_type = 'capture';", ("@t", tenant.ToString())));
    });

    // R3.1 / R3.2 / R3.3: a captcha stops the account and not the task; the third account that fails hands the task to the App.
    [AppChannelMySqlFact]
    public Task AnAccountThatCannotGoOnPassesTheTaskOnAndThreeAccountsUseTheWebUp() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("three");
        var accounts = new List<Guid>();
        for (var i = 1; i <= 5; i++) accounts.Add(await AccountAsync(pool, node, "qwen", i));
        var app = await pool.BindAsync(node, "AVD-qwen", "qwen");
        await RunAsync(pool, tenant, 1, "qwen");
        var store = pool.Store(tenant);
        // Not sent: the account is stopped, the question does not count as asked by it.
        var task = await LeaseAsync(store, node, accounts[0]);
        Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, accounts[0], task, AppFailureCode.ChallengeRequired, "not_sent"))).TaskDisposition);
        Assert.Equal("stopped|challenge_required|1|0", await pool.BindingAsync(accounts[0]));
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_platform_states WHERE platform_code = 'qwen' AND paused_at IS NOT NULL;"));
        foreach (var (code, state, i) in new[] { (AppFailureCode.RateLimited, "sent", 1), (AppFailureCode.AppCrashed, "unknown", 2) })
        {
            var leased = await LeaseAsync(store, node, accounts[i]);
            Assert.Equal(task.Id, leased.Id);
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, accounts[i], leased, code, state))).TaskDisposition);
            Assert.Equal("-", await TransferOfAsync(pool, task.Id));
        }
        // The fifth account is free, but three have asked by now.
        var last = await LeaseAsync(store, node, accounts[3]);
        await store.ReportFailureAsync(Failure(node, accounts[3], last, AppFailureCode.CollectionTimeout, "sent"));
        Assert.Equal("web|app|terminal_failure|4|4|4|collection_timeout", await TransferOfAsync(pool, task.Id));
        Assert.Equal(task.Id, (await LeaseAsync(store, node, app)).Id);
        Assert.Equal("990.000|10.000|0.000", await CreditsAsync(pool, tenant));
    });

    // R3.1: a lease nobody reported on. The Worker's pass puts the task back for another account; after the third it ends and is refunded.
    [AppChannelMySqlFact]
    public Task ALeaseThatRanOutGoesToAnotherAccountAndEndsAfterTheThird() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("silent");
        var accounts = new List<Guid>();
        for (var i = 1; i <= 4; i++) accounts.Add(await AccountAsync(pool, node, "ernie", i));
        await RunAsync(pool, tenant, 1, "ernie");
        var (store, sweeper) = (pool.Store(tenant), Sweeper(pool, tenant));
        Guid? task = null;
        for (var i = 0; i < 3; i++)
        {
            var leased = await LeaseAsync(store, node, accounts[i]);
            Assert.Equal(task ??= leased.Id, leased.Id);
            Assert.Equal(0, await sweeper.TransferDueTasksAsync());
            await ExpireLeaseAsync(pool, leased.Id);
            Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, accounts[3]));
            Assert.Equal(0, await sweeper.TransferDueTasksAsync());
            Assert.StartsWith($"{(i < 2 ? "retryable_failed" : "terminal_failed")}|{i + 1}|-|{i + 1}|{i + 1}|lease_expired|", await TaskAsync(pool.Cs, leased.Id));
        }
        Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, accounts[3]));
        Assert.Equal("1000.000|0.000|0.000", await CreditsAsync(pool, tenant));
        Assert.Equal("worker|web|3", await pool.RowAsync("SELECT MIN(actor), MIN(JSON_VALUE(detail, '$.channel')), COUNT(*) FROM collector_app_events WHERE event_kind = 'lease_expired' AND task_id = UUID_TO_BIN(@id);", ("@id", task.ToString())));
        // Counted once, as leases of the web.
        var view = await AppDailyReportSqlTests.BuildOps(pool, tenant).Alerts.GetAlertsAsync();
        Assert.Equal([0L, 3L], view.ActivityLast24Hours.Where(item => item.PlatformCode == "ernie").OrderBy(item => item.Channel, StringComparer.Ordinal).Select(item => item.LeaseExpirations));
    });

    // 2026-12-30: keeping an account away is only a preference. Alone, it answers the same words again five minutes later, on a platform with a backup
    // too, and the task never leaves the web for it.
    [AppChannelMySqlFact]
    public Task AnAccountWithoutAnotherAsksTheSameQuestionAgain() => RoutedAsync(async (pool, seedTenant) =>
    {
        var (before, tenant) = (await seedTenant(), await seedTenant());
        var (node, _) = await pool.NodeAsync("alone");
        await pool.BindAsync(node, "AVD-qwen", "qwen");
        var (store, sweeper) = (pool.Store(before, tenant), Sweeper(pool, before, tenant));
        foreach (var platform in new[] { "qwen", "ernie" })
        {
            var account = await AccountAsync(pool, node, platform, 1);
            await RunAsync(pool, before, 1, platform);
            var asked = await LeaseAsync(store, node, account);
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, $"{platform}-01", asked))).Disposition);
            var (_, _, _, run) = await RunAsync(pool, tenant, 1, platform);
            Assert.Equal(0, await sweeper.TransferDueTasksAsync());
            Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
            await AskedAtAsync(pool, asked.Id, "(UTC_TIMESTAMP(6) - INTERVAL 299 SECOND)");
            Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
            await AskedAtAsync(pool, asked.Id, "(UTC_TIMESTAMP(6) - INTERVAL 301 SECOND)");
            var again = await LeaseAsync(store, node, account);
            Assert.Equal((run, asked.QuestionText), (again.RunId, again.QuestionText));
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, $"{platform}-01", again))).Disposition);
        }
    });

    // The stuck case of 2026-12-30: one account, no backup, answers that cannot be read. The third failure ends the task and refunds it.
    [AppChannelMySqlFact]
    public Task ALoneAccountAsksATaskThreeTimesAtMost() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("stuck");
        var account = await AccountAsync(pool, node, "ernie", 1);
        await RunAsync(pool, tenant, 1, "ernie");
        var store = pool.Store(tenant);
        Guid? task = null;
        for (var i = 1; i <= 3; i++)
        {
            var leased = await LeaseAsync(store, node, account);
            Assert.Equal((task ??= leased.Id, i), (leased.Id, leased.LeaseVersion));
            Assert.Equal(i < 3 ? CollectorTaskDisposition.Requeued : CollectorTaskDisposition.Failed,
                (await store.ReportFailureAsync(Failure(node, account, leased, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
            Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
            await AskedAtAsync(pool, leased.Id, "(UTC_TIMESTAMP(6) - INTERVAL 6 MINUTE)");
        }
        Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
        Assert.Equal("1000.000|0.000|0.000", await CreditsAsync(pool, tenant));
    });

    // The question waits for another account only while that one is online and could take it, and never longer than half an hour.
    [AppChannelMySqlFact]
    public Task AQuestionIsNotHeldForAnAccountThatDoesNotCome() => RoutedAsync(async (pool, seedTenant) =>
    {
        foreach (var release in new[]
                 {
                     "UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE device_id = 'ernie-02';",
                     "UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'device_offline', stopped_at = UTC_TIMESTAMP(6) WHERE device_id = 'ernie-02';",
                     "UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'login_required', stopped_at = UTC_TIMESTAMP(6) WHERE device_id = 'ernie-02';",
                     "UPDATE collector_app_bindings SET cooldown_until = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE device_id = 'ernie-02';",
                     "UPDATE collector_tasks SET created_at = UTC_TIMESTAMP(6) - INTERVAL 31 MINUTE WHERE status = 'retryable_failed';",
                 })
        {
            var tenant = await seedTenant();
            var (node, _) = await pool.NodeAsync("absent");
            var account = await AccountAsync(pool, node, "ernie", 1);
            await AccountAsync(pool, node, "ernie", 2);
            await RunAsync(pool, tenant, 1, "ernie");
            var store = pool.Store(tenant);
            var task = await LeaseAsync(store, node, account);
            await store.ReportFailureAsync(Failure(node, account, task, AppFailureCode.CollectionTimeout, "sent"));
            await AskedAtAsync(pool, task.Id, "(UTC_TIMESTAMP(6) - INTERVAL 6 MINUTE)");
            Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, account));
            await pool.ExecAsync(release);
            Assert.Equal(task.Id, (await LeaseAsync(store, node, account)).Id);
            // Out of the way of the next round, whose question is the same.
            await pool.FinishAsync(task.Id);
            await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'disabled_by_operator', stopped_at = UTC_TIMESTAMP(6) WHERE node_id = @node;", ("@node", node));
        }
    });

    // The other account cannot take it: the web is paused, its entry is off, or the account is offline and the task has no switch time to wait for.
    [AppChannelMySqlFact]
    public Task AWebNobodyCanLeaseFromHandsTheTaskOver() => RoutedAsync(async (pool, seedTenant) =>
    {
        foreach (var (block, undo, moves) in new[]
                 {
                     ("INSERT INTO collector_web_platform_states (platform_code, paused_at, pause_reason, created_at, updated_at) VALUES ('qwen', UTC_TIMESTAMP(6), 'operator', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));", "DELETE FROM collector_web_platform_states;", true),
                     ("UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'qwen' AND channel = 'consumer_web';", "UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'qwen' AND channel = 'consumer_web';", true),
                     ("UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE device_id = 'qwen-02';", "DO 0;", false),
                     ("UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE device_id = 'qwen-02'; UPDATE collector_tasks SET switch_at = NULL WHERE platform_code = 'qwen' AND status = 'leased';", "DO 0;", true),
                 })
        {
            var tenant = await seedTenant();
            var (node, _) = await pool.NodeAsync("blocked");
            var a = await AccountAsync(pool, node, "qwen", 1);
            await AccountAsync(pool, node, "qwen", 2);
            await pool.BindAsync(node, "AVD-qwen", "qwen");
            await RunAsync(pool, tenant, 1, "qwen");
            var store = pool.Store(tenant);
            var task = await LeaseAsync(store, node, a);
            await pool.ExecAsync(block);
            try
            {
                Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, a, task, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
                Assert.Equal(moves ? "web|app|terminal_failure|1|1|1|collection_timeout" : "-", await TransferOfAsync(pool, task.Id));
            }
            finally { await pool.ExecAsync(undo); }
            // Out of the way of the next round, whose question is the same.
            await pool.FinishAsync(task.Id);
            await pool.FreeDevicesAsync(node);
        }
    });

    // R3.4: an answer without enough sources is not asked of another account, also on a task from before the citation rule.
    [AppChannelMySqlFact]
    public Task MissingSourcesNeverRotate() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("sources");
        var a = await AccountAsync(pool, node, "ernie", 1);
        await AccountAsync(pool, node, "ernie", 2);
        var (_, _, _, run) = await RunAsync(pool, tenant, 1, "ernie");
        await pool.ExecAsync("UPDATE collector_tasks SET citation_rule = NULL WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        var store = pool.Store(tenant);
        var task = await LeaseAsync(store, node, a);
        Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, a, task, AppFailureCode.CitationIncomplete, "sent"))).TaskDisposition);
        Assert.Equal("1000.000|0.000|0.000", await CreditsAsync(pool, tenant));
    });

    // A backfill between the third lease running out and the Worker's pass: the task is not opened for a fourth account.
    [AppChannelMySqlFact]
    public Task ABackfillNeverOpensATaskForAFourthAccount() => RoutedAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("fourth");
        var accounts = new List<Guid>();
        for (var i = 1; i <= 4; i++) accounts.Add(await AccountAsync(pool, node, "ernie", i));
        var (site, _, _, _) = await CollectionBackfillAppSqlTests.StartedAsync(rig, 1, "ernie");
        var store = pool.Store(rig.Tenant);
        AppLeasedTask? task = null;
        for (var i = 0; i < 3; i++)
        {
            task = await LeaseAsync(store, node, accounts[i]);
            if (i < 2) await store.ReportFailureAsync(Failure(node, accounts[i], task, AppFailureCode.CollectionTimeout, "sent"));
        }
        await ExpireLeaseAsync(pool, task!.Id);
        Assert.Equal("ernie:0:0:1:0:-", CollectionBackfillAppSqlTests.Platforms(await CollectionBackfillAppSqlTests.BackfillAsync(rig, site, "fourth-backfill-0001")));
        Assert.Equal(AppLeaseEmptyReason.NoTask, await NothingAsync(store, node, accounts[3]));
        Assert.Equal(0, await Sweeper(pool, rig.Tenant).TransferDueTasksAsync());
        Assert.StartsWith("terminal_failed|", await TaskAsync(pool.Cs, task.Id));
        Assert.Equal("1000.000|0.000|0.000", await CreditsAsync(pool, rig.Tenant));
    });

    // The database tells devices apart without looking at the case: what the first entry changed, the second one is judged on.
    [AppChannelMySqlFact]
    public Task TheSameDeviceInTwoSpellingsIsJudgedOnWhatIsStored() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var (node, _) = await pool.NodeAsync("spelling");
        var label = $"qwen-{Guid.NewGuid():N}";
        var binding = await WebBindAsync(pool, node, "qwen-01", "qwen", label);
        var report = new AppBindingReport("qwen-01", "qwen", label, "camoufox", "152.0.4", "152.0.4", "macOS", "ok", Channel: "web");
        var both = await store.ReportBindingsAsync(new(node, "rev", [report with { DeviceId = "QWEN-01", Health = "device_offline" }, report]));
        Assert.Equal([AppBindingStatus.Stopped, AppBindingStatus.Active], both.Bindings.Select(item => item.Status));
        Assert.Equal("active|-|0|0", await pool.BindingAsync(binding));
    });

    // AC10: twelve accounts empty a queue in which every question is asked by three brands.
    [AppChannelMySqlFact]
    public Task AccountsLeasingAtTheSameTimeNeverShareATaskNorRepeatAQuestion() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenants = new[] { await seedTenant(), await seedTenant(), await seedTenant() };
        var (node, _) = await pool.NodeAsync("crowd");
        var accounts = new List<Guid>();
        for (var i = 1; i <= 12; i++) accounts.Add(await AccountAsync(pool, node, "ernie", i));
        foreach (var tenant in tenants) await RunAsync(pool, tenant, 10, "ernie");
        var leased = new ConcurrentBag<(Guid Account, Guid Task, string Question)>();
        await Task.WhenAll(accounts.Select(async (account, index) =>
        {
            var store = pool.Store(tenants);
            while ((await store.LeaseAsync(new AppLeaseCommand(node, account, 120))).Task is { } task)
            {
                leased.Add((account, task.Id, task.QuestionText));
                Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, $"ernie-{index + 1:00}", task))).Disposition);
            }
        }));
        Assert.Equal((30, 30), (leased.Count, leased.Select(item => item.Task).Distinct().Count()));
        Assert.Equal(30, leased.Select(item => (item.Account, item.Question)).Distinct().Count());
    });

    [AppChannelMySqlFact]
    public Task APlatformWithTooFewWebAccountsIsReported() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("few");
        for (var i = 1; i <= 3; i++) await AccountAsync(pool, node, "qwen", i);
        for (var i = 1; i <= 3; i++) await AccountAsync(pool, node, "kimi", i);
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'login_required', stopped_at = UTC_TIMESTAMP(6) WHERE node_id = @node AND device_id = 'kimi-02';", ("@node", node));
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'device_offline', stopped_at = UTC_TIMESTAMP(6) WHERE node_id = @node AND device_id = 'qwen-02';", ("@node", node));
        var ops = AppDailyReportSqlTests.BuildOps(pool, tenant);
        var short0 = (await ops.Alerts.GetAlertsAsync()).WebAccountShortages;
        Assert.DoesNotContain(short0, item => item.PlatformCode == "qwen");
        Assert.Contains(new AppWebAccountShortageAlert("kimi", 2, 3), short0);
        Assert.Contains(new AppWebAccountShortageAlert("ernie", 0, 3), short0);
        // Nothing is collected on the web: nothing is short.
        await pool.ExecAsync("UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';");
        ModelVisibilityStore.Invalidate(pool.Database);
        Assert.Empty((await ops.Alerts.GetAlertsAsync()).WebAccountShortages);
    });

    private static Task<string> CreditsAsync(Pool pool, Guid tenant)
        => pool.RowAsync("SELECT available_credits, reserved_credits, lifetime_captured FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
}

/// <summary>R1–R3 在没有执行 093 的库上（AC11）：换号照常，没有备用渠道，也不读 093 的列。隔离库须只执行到 092。</summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class WebAccountRotationLegacySqlTests
{
    [AppChannelMySqlFact]
    public Task RotationWorksWithoutTheMainAndBackupChannels() => PoolAsync(async (pool, seedTenant) =>
    {
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_task_transfers';"));
        var restore = await OpenWebChannelAsync(pool.Cs);
        try
        {
            var rig = Build(pool.Cs, await seedTenant());
            var store = pool.Store(rig.Tenant);
            var (node, _) = await pool.NodeAsync("legacy", defaultDeviceCap: true);
            var accounts = new List<Guid>();
            for (var i = 1; i <= 5; i++) accounts.Add(await WebBindAsync(pool, node, $"kimi-0{i}", "kimi", $"kimi-{i}-{Guid.NewGuid():N}"));
            var (_, plan, _) = await WebBrandAsync(rig, "网页换号", 1, "kimi");
            var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 6 DAY WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
            var first = await LeaseAsync(store, node, accounts[0]);
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(Failure(node, accounts[0], first, AppFailureCode.CollectionTimeout, "sent"))).TaskDisposition);
            Assert.Null((await store.LeaseAsync(new AppLeaseCommand(node, accounts[0], 120))).Task);
            var second = await LeaseAsync(store, node, accounts[1]);
            await ExpireLeaseAsync(pool, second.Id);
            Assert.Equal(0, await rig.App.TransferDueTasksAsync());
            var third = await LeaseAsync(store, node, accounts[2]);
            Assert.Equal((first.Id, 3), (third.Id, third.LeaseVersion));
            Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(Failure(node, accounts[2], third, AppFailureCode.CollectionTimeout, "unknown"))).TaskDisposition);
            Assert.Null((await store.LeaseAsync(new AppLeaseCommand(node, accounts[3], 120))).Task);
            Assert.Equal("cancelled|released", await pool.RowAsync("SELECT c.status, i.status FROM visibility_checks c JOIN monitoring_credit_items i ON i.check_id = c.id WHERE c.run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));
            Assert.NotEmpty((await AppDailyReportSqlTests.BuildOps(pool, rig.Tenant).Alerts.GetAlertsAsync()).ActivityLast24Hours);
        }
        finally { await restore(); }
    });
}
