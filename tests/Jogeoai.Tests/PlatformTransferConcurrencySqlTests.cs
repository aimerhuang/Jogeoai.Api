using System.Collections.Concurrent;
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
/// 切换扫描的并发（design §13，PRD AC5）：两个 Worker 同时扫描，扫描与失败上报、结果提交、截止处理、补采同时发生。每个任务最多转一次，
/// 每条检测只有一个计费项，结算或释放恰好一次，流水与余额一致。最后一条让两个租户的全部写路径同时发生。隔离库须已执行 001–093。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformTransferConcurrencySqlTests
{
    private const int Rounds = 6;

    // Held in full, or released / captured exactly once: the account, the items, the reservation and the ledger say the same. Returns
    // held | captured | released as counts of checks.
    private static async Task<string> SettledAsync(Pool pool, Guid tenant)
    {
        var row = await pool.RowAsync("""
            SELECT SUM(i.status = 'held'), SUM(i.status = 'captured'), SUM(i.status = 'released') FROM monitoring_credit_items i WHERE i.tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant.ToString()));
        Assert.Equal("1|1|1|1|0|0|0", await pool.RowAsync("""
            SELECT a.reserved_credits = 10 * (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id AND status = 'held'),
                   a.lifetime_captured = 10 * (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id AND status = 'captured'),
                   (SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = a.tenant_id AND entry_type = 'release')
                     = (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id AND status = 'released'),
                   (SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = a.tenant_id AND entry_type = 'capture')
                     = (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id AND status = 'captured'),
                   (SELECT COUNT(*) FROM monitoring_credit_items i JOIN visibility_checks c ON c.id = i.check_id WHERE i.tenant_id = a.tenant_id
                      AND (i.status = 'held') <> (c.status IN ('pending', 'running'))),
                   (SELECT COUNT(*) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE t.tenant_id = a.tenant_id
                      AND ((t.route_role = 'backup') <> EXISTS (SELECT 1 FROM collector_task_transfers x WHERE x.task_id = t.id)
                           OR (t.channel = 'consumer_web') <> (c.provider = 'web_collector')
                           OR (t.route_role = 'backup' OR t.status IN ('succeeded', 'terminal_failed')) AND t.switch_at IS NOT NULL)),
                   (SELECT COUNT(*) FROM collector_task_transfers x WHERE x.tenant_id = a.tenant_id
                      AND (SELECT COUNT(*) FROM collector_app_events e WHERE e.task_id = x.task_id AND e.event_kind = 'task_transferred') <> 1)
            FROM credit_accounts a WHERE a.tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant.ToString())));
        return row;
    }

    // A brand of `prompts` prompts on doubao (App → web) and qwen (web → App); two accounts per channel, so that both are available as backups.
    private static async Task<(Guid Tenant, string Node, Guid DoubaoApp, Guid QwenWeb, Rig Rig, Guid Site, Guid Plan, Guid Run)> SeedAsync(Pool pool,
        Func<Task<Guid>> seedTenant, int prompts)
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("race");
        var doubao = await pool.BindAsync(node, "AVD-doubao", "doubao");
        await WebBindAsync(pool, node, "web-doubao", "doubao", $"web-doubao-{Guid.NewGuid():N}");
        await pool.BindAsync(node, "AVD-qwen", "qwen");
        var qwen = await WebBindAsync(pool, node, "web-qwen", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        var rig = Build(pool.Cs, tenant);
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, prompts, "doubao", "qwen");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        return (tenant, node, doubao, qwen, rig, site, plan, run);
    }

    [AppChannelMySqlFact]
    public Task WorkersSweepingAtTheSameTimeMoveEachTaskOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        // More tasks than one batch, in one run: the batches of the two Workers meet on the run row as well.
        var seed = await SeedAsync(pool, seedTenant, 40);
        await ScheduleAsync(pool, seed.Run, -1);
        var moved = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Sweeper(pool, seed.Tenant).TransferDueTasksAsync())));
        // A batch another Worker holds is skipped; what is left over (nothing, usually) is for the next pass.
        var rest = await Sweeper(pool, seed.Tenant).TransferDueTasksAsync();
        Assert.Equal(80, moved.Sum() + rest);
        Assert.Equal("80|0|0", await SettledAsync(pool, seed.Tenant));
        Assert.Equal("80|80|1", await pool.RowAsync("""
            SELECT COUNT(*), SUM(lease_version = 1 AND status = 'pending' AND route_role = 'backup'), COUNT(DISTINCT run_id) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", seed.Tenant.ToString())));
    });

    // The lease runs out just as its failure is reported: the report moves the task (or is late), the sweep moves it (or finds it moved).
    [AppChannelMySqlFact]
    public Task ASweepAndAFailureReportMoveTheTaskOnce() => RoutedAsync(async (pool, seedTenant) =>
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < Rounds; i++)
        {
            var seed = await SeedAsync(pool, seedTenant, 1);
            await ScheduleAsync(pool, seed.Run, 6 * 3600);
            var store = pool.Store(seed.Tenant);
            foreach (var (binding, code) in new[] { (seed.DoubaoApp, AppFailureCode.CollectionTimeout), (seed.QwenWeb, AppFailureCode.CollectionTimeout) })
            {
                var task = (await store.LeaseAsync(new AppLeaseCommand(seed.Node, binding, 120))).Task!;
                await DueAsync(pool, task.Id);
                await EndLeaseSoonAsync(pool, task.Id, i);
                var report = Task.Run(() => store.ReportFailureAsync(new AppFailureCommand(seed.Node, binding, code, CollectorPhase.PostSend,
                    new(task.Id, task.LeaseVersion), "sent", DateTimeOffset.UtcNow)));
                var sweeps = Task.WhenAll(Enumerable.Range(0, 2).Select(_ => SweepForAsync(pool, seed.Tenant)));
                var disposition = (await report).TaskDisposition;
                await sweeps;
                await Sweeper(pool, seed.Tenant).TransferDueTasksAsync();
                Assert.Contains(disposition, new CollectorTaskDisposition?[] { CollectorTaskDisposition.Requeued, CollectorTaskDisposition.Stale });
                seen.Add($"{disposition}");
                Assert.Contains("|backup|", await TaskOfAsync(pool, task.Id));
                Assert.Contains("|2|0|", await TaskOfAsync(pool, task.Id));
            }
            Assert.Equal("2|0|0", await SettledAsync(pool, seed.Tenant));
            await pool.FreeDevicesAsync(seed.Node);
        }
        Assert.Equal(["Requeued", "Stale"], seen.Order());
    });

    // Accepted and settled on the primary, or moved and the answer only audited: never both.
    [AppChannelMySqlFact]
    public Task ASweepAndAResultNeverBothCount() => RoutedAsync(async (pool, seedTenant) =>
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < Rounds; i++)
        {
            var seed = await SeedAsync(pool, seedTenant, 1);
            await ScheduleAsync(pool, seed.Run, 6 * 3600);
            var store = pool.Store(seed.Tenant);
            var (accepted, moved) = (0, 0);
            foreach (var (binding, web) in new[] { (seed.DoubaoApp, false), (seed.QwenWeb, true) })
            {
                var task = (await store.LeaseAsync(new AppLeaseCommand(seed.Node, binding, 120))).Task!;
                var result = web ? WebResult(seed.Node, "web-qwen", task) : Result(seed.Node, task) with { DeviceId = "AVD-doubao" };
                await DueAsync(pool, task.Id);
                await EndLeaseSoonAsync(pool, task.Id, i);
                // The same result twice: a collector that got no answer sends it again.
                var results = Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => store.SubmitResultAsync(result))));
                await SweepForAsync(pool, seed.Tenant);
                var dispositions = (await results).Select(response => response.Disposition).ToArray();
                await Sweeper(pool, seed.Tenant).TransferDueTasksAsync();
                Assert.True(dispositions.Count(item => item == CollectorResultDisposition.Accepted) <= 1);
                var counted = dispositions.Contains(CollectorResultDisposition.Accepted);
                seen.Add(counted ? "accepted" : "stale");
                Assert.Equal(counted, await TransferOfAsync(pool, task.Id) == "-");
                Assert.Equal(counted ? "1|succeeded" : "0|pending", await pool.RowAsync("SELECT answer IS NOT NULL, status FROM visibility_checks WHERE id = UUID_TO_BIN(@id);", ("@id", task.CheckId.ToString())));
                if (counted) accepted++; else moved++;
            }
            Assert.Equal($"{moved}|{accepted}|0", await SettledAsync(pool, seed.Tenant));
            await pool.FreeDevicesAsync(seed.Node);
        }
        Assert.Equal(["accepted", "stale"], seen.Order());
    });

    // The switch and the deadline fall together: a task is moved or written off, and one written off gives its credits back once. Neither pass
    // may deadlock with the other: the deadline pass has no retry, a lost one would only come back 30 seconds later.
    [AppChannelMySqlFact]
    public Task ASweepAndTheDeadlinePassNeverBothCloseATask() => RoutedAsync(async (pool, seedTenant) =>
    {
        for (var i = 0; i < Rounds; i++)
        {
            var seed = await SeedAsync(pool, seedTenant, 10);
            await ScheduleAsync(pool, seed.Run, -1);
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL (@ms * 1000 * fair_rank) MICROSECOND WHERE run_id = UUID_TO_BIN(@run);",
                ("@ms", 4 + 4 * i), ("@run", seed.Run.ToString()));
            var stop = DateTime.UtcNow.AddMilliseconds(400);
            async Task LoopAsync(Func<AppCollectionStore, Task<int>> pass)
            {
                while (DateTime.UtcNow < stop) await pass(Sweeper(pool, seed.Tenant));
            }
            await Task.WhenAll(Task.Run(() => LoopAsync(store => store.TransferDueTasksAsync())), Task.Run(() => LoopAsync(store => store.ExpireOverdueTasksAsync())),
                Task.Run(() => LoopAsync(store => store.TransferDueTasksAsync())), Task.Run(() => LoopAsync(store => store.ExpireOverdueTasksAsync())));
            // Every deadline has passed by now: all written off, moved or not, each released once.
            await Sweeper(pool, seed.Tenant).ExpireOverdueTasksAsync();
            Assert.Equal("0|0|20", await SettledAsync(pool, seed.Tenant));
            Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, seed.Tenant));
            Assert.Equal("cancelled", await pool.RowAsync("SELECT status FROM visibility_runs WHERE id = UUID_TO_BIN(@id);", ("@id", seed.Run.ToString())));
        }
    });

    // A lease may outlive the deadline: its result is still settled while the deadline pass goes through the other tasks of the tenant. The pass
    // must not wait for that task in any way: the result holds the credit account the pass needs next.
    [AppChannelMySqlFact]
    public Task ReportsOfLeasesPastTheDeadlineNeverDeadlockWithTheDeadlinePass() => RoutedAsync(async (pool, seedTenant) =>
    {
        for (var i = 0; i < 4; i++)
        {
            var tenant = await seedTenant();
            var (node, _) = await pool.NodeAsync("overdue");
            var accounts = new (Guid Id, string Device)[24];
            for (var n = 0; n < accounts.Length; n++)
                accounts[n] = (await WebBindAsync(pool, node, $"web-{n}", "qwen", $"web-qwen-{Guid.NewGuid():N}"), $"web-{n}");
            await pool.BindAsync(node, "AVD-qwen", "qwen");
            var rig = Build(pool.Cs, tenant);
            var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 40, "qwen");
            var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
            await ScheduleAsync(pool, run, 6 * 3600);
            var store = pool.Store(tenant);
            var leases = new List<AppLeasedTask>();
            foreach (var account in accounts) leases.Add((await store.LeaseAsync(new AppLeaseCommand(node, account.Id, 60))).Task!);
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL (fair_rank * 2000) MICROSECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
            using var stop = new CancellationTokenSource();
            var passes = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested) await Sweeper(pool, tenant).ExpireOverdueTasksAsync();
            })).ToArray();
            try
            {
                await Task.WhenAll(leases.Select((task, n) => Task.Run(async () =>
                {
                    await Task.Delay(n * 4);
                    var result = WebResult(node, accounts[n].Device, task);
                    if (n % 3 == 0) Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(result)).Disposition);
                    // Past the deadline nothing moves to the backup any more.
                    else if (n % 3 == 1) Assert.Equal("citation_unqualified", (await store.SubmitResultAsync(result with { Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason);
                    else await store.ReportFailureAsync(new AppFailureCommand(node, accounts[n].Id, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend, new(task.Id, task.LeaseVersion), "unknown", null));
                })));
            }
            finally { stop.Cancel(); }
            await Task.WhenAll(passes); // throws the deadlock of a pass
            await Sweeper(pool, tenant).ExpireOverdueTasksAsync();
            // A report that came before its task's deadline may have moved it; either way it is written off by now.
            Assert.Equal("0|8|32", await SettledAsync(pool, tenant));
            Assert.Equal("920.000|0.000|80.000", await AccountAsync(pool, tenant));
        }
    });

    // Every writer at once, for two tenants: leases on both channels, accepted / repeated / refused answers, failures of each kind, leases that run
    // out before their report, two Workers sweeping and closing overdue tasks, and the in-place reset of a backfill. No call fails, and in the
    // end every check is either charged once or given back once.
    [AppChannelMySqlFact]
    public Task EveryWriterAtOnceKeepsTheBooks() => RoutedAsync(async (pool, seedTenant) =>
    {
        var seen = new ConcurrentDictionary<string, bool>();
        for (var round = 0; round < 2; round++)
        {
            var tenants = new[] { await seedTenant(), await seedTenant() };
            var (node, _) = await pool.NodeAsync("storm");
            var bindings = new List<(Guid Id, string Device, bool Web)>();
            foreach (var platform in new[] { "doubao", "qwen" })
            {
                // An App device cools down after a question, a web account does not.
                for (var n = 0; n < 10; n++) bindings.Add((await pool.BindAsync(node, $"AVD-{platform}-{n}", platform), $"AVD-{platform}-{n}", false));
                for (var n = 0; n < 4; n++) bindings.Add((await WebBindAsync(pool, node, $"web-{platform}-{n}", platform, $"web-{Guid.NewGuid():N}"), $"web-{platform}-{n}", true));
            }
            foreach (var tenant in tenants)
            {
                var rig = Build(pool.Cs, tenant);
                var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 20, "doubao", "qwen");
                await RunSlotAsync(rig, plan, 3);
            }
            const string both = "tenant_id IN (UUID_TO_BIN(@a), UUID_TO_BIN(@b))";
            (string, object?)[] of = [("@a", tenants[0].ToString()), ("@b", tenants[1].ToString())];
            await pool.ExecAsync($"""
                UPDATE collector_tasks SET switch_at = UTC_TIMESTAMP(6) + INTERVAL FLOOR(RAND() * 1500000) MICROSECOND,
                    deadline_at = UTC_TIMESTAMP(6) + INTERVAL (1000000 + FLOOR(RAND() * 2500000)) MICROSECOND WHERE {both};
                """, of);
            var store = pool.Store(tenants);
            var end = DateTime.UtcNow.AddMilliseconds(3700);
            async Task CollectAsync((Guid Id, string Device, bool Web) binding, Random random)
            {
                while (DateTime.UtcNow < end)
                {
                    if ((await store.LeaseAsync(new AppLeaseCommand(node, binding.Id, 60))).Task is not { } task)
                    {
                        await Task.Delay(random.Next(5, 40));
                        continue;
                    }
                    // One key per lease, as the collectors do.
                    var answer = (binding.Web ? WebResult(node, binding.Device, task) : Result(node, task) with { DeviceId = binding.Device })
                        with { IdempotencyKey = $"storm-{task.Id:N}-{task.LeaseVersion}" };
                    async Task FailAsync(AppFailureCode code, string state)
                        => seen[$"{state} {(await store.ReportFailureAsync(new AppFailureCommand(node, binding.Id, code, state == "not_sent" ? CollectorPhase.PreSend : CollectorPhase.PostSend,
                            new(task.Id, task.LeaseVersion), state, state == "sent" ? DateTimeOffset.UtcNow : null))).TaskDisposition}"] = true;
                    var kind = random.Next(7);
                    await Task.Delay(random.Next(0, 25));
                    if (kind >= 5) await EndLeaseSoonAsync(pool, task.Id, random.Next(0, 3));
                    if (kind is 0 or 5)
                        foreach (var response in await Task.WhenAll(store.SubmitResultAsync(answer), store.SubmitResultAsync(answer))) seen[$"{response.Disposition}"] = true;
                    else if (kind == 1) seen[$"{(await store.SubmitResultAsync(answer with { Citations = [], CitationsStatus = AppCitationsStatus.Absent })).Reason}"] = true;
                    else if (kind == 2) await FailAsync(AppFailureCode.CitationIncomplete, "sent");
                    else if (kind == 3) await FailAsync(AppFailureCode.AppCrashed, "not_sent");
                    else await FailAsync(AppFailureCode.CollectionTimeout, "unknown");
                }
            }
            async Task LoopAsync(Func<Task> pass) { while (DateTime.UtcNow < end) await pass(); }
            async Task ResetAsync()
            {
                var ids = (await RowsAsync(pool.Cs, $"SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE {both} AND status = 'retryable_failed';", of)).Select(row => Guid.Parse(row[0]!)).ToArray();
                await using var c = new MySqlConnection(pool.Cs);
                await c.OpenAsync();
                await using var t = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                await AppMonitoringPlan.RequeueOpenTasksAsync(c, t, ids, default);
                await t.CommitAsync();
                await Task.Delay(20);
            }
            await Task.WhenAll([.. bindings.Select((binding, n) => Task.Run(() => CollectAsync(binding, new Random(round * 100 + n)))),
                .. Enumerable.Range(0, 2).SelectMany(_ => new[]
                {
                    Task.Run(() => LoopAsync(() => Sweeper(pool, tenants).TransferDueTasksAsync())),
                    Task.Run(() => LoopAsync(() => Sweeper(pool, tenants).ExpireOverdueTasksAsync())),
                }), Task.Run(() => LoopAsync(ResetAsync))]);
            // Every deadline has passed; the leases still running end now.
            await pool.ExecAsync($"UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) WHERE {both} AND lease_until IS NOT NULL;", of);
            await Sweeper(pool, tenants).ExpireOverdueTasksAsync();
            foreach (var tenant in tenants)
            {
                Assert.StartsWith("0|", await SettledAsync(pool, tenant));
                // Charged exactly for the answers that count, one accepted submission each; no credit made or lost; the run agrees with its checks.
                Assert.Equal("0|0|1|0", await pool.RowAsync("""
                    SELECT (SELECT COUNT(*) FROM visibility_checks c JOIN monitoring_credit_items i ON i.check_id = c.id
                            WHERE c.tenant_id = a.tenant_id AND (c.status = 'succeeded') <> (i.status = 'captured')),
                           (SELECT COUNT(*) FROM collector_tasks t WHERE t.tenant_id = a.tenant_id AND (t.status = 'succeeded')
                              <> (SELECT COUNT(*) FROM collector_result_submissions s WHERE s.collector_task_id = t.id AND s.disposition = 'accepted')),
                           a.available_credits + a.reserved_credits + a.lifetime_captured = 1000,
                           (SELECT COUNT(*) FROM visibility_runs r WHERE r.tenant_id = a.tenant_id AND (r.completed_at IS NULL
                              OR r.succeeded_checks <> (SELECT COUNT(*) FROM visibility_checks c WHERE c.run_id = r.id AND c.status = 'succeeded')))
                    FROM credit_accounts a WHERE a.tenant_id = UUID_TO_BIN(@tenant);
                    """, ("@tenant", tenant.ToString())));
            }
            await pool.FreeDevicesAsync(node);
        }
        // The case is only worth something when the collisions happened.
        Assert.Superset(new HashSet<string> { "Accepted", "Duplicate", "Stale", "citation_unqualified", "sent Requeued", "not_sent Requeued", "unknown Requeued", "unknown Stale" },
            seen.Keys.ToHashSet());
    });

    // Backfills through their real entry (the brand's and an administrator's, one key twice) while the sweep moves the open tasks: whoever is first,
    // there is one open task per pair, on the backup or requeued, and one new task per pair written off before.
    [AppChannelMySqlFact]
    public Task ASweepAndBackfillsKeepOneTaskPerPair() => RoutedAsync(async (pool, seedTenant) =>
    {
        for (var i = 0; i < Rounds; i++)
        {
            var seed = await SeedAsync(pool, seedTenant, 10);
            await ScheduleAsync(pool, seed.Run, -1);
            // Tasks of the current cycle by the real clock. The first four prompts were given up on both platforms; the next three may have been sent
            // (the lease ran out), the rest wait for a retry.
            await pool.ExecAsync("""
                UPDATE site_targets SET frequency = 'weekly', frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);
                UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 1 DAY WHERE id = UUID_TO_BIN(@plan);
                UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET t.status = IF(t.fair_rank <= 7, 'collecting', 'retryable_failed'),
                    t.lease_owner = IF(t.fair_rank <= 7, 'gone', NULL), t.lease_until = IF(t.fair_rank <= 7, UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, NULL),
                    t.failure_count = 3, t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE t.run_id = UUID_TO_BIN(@run) AND t.fair_rank > 4;
                """, ("@site", seed.Site.ToString()), ("@plan", seed.Plan.ToString()), ("@run", seed.Run.ToString()));
            foreach (var row in await RowsAsync(pool.Cs, """
                SELECT BIN_TO_UUID(c.prompt_id), t.platform_code FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
                WHERE t.run_id = UUID_TO_BIN(@run) AND t.fair_rank <= 4;
                """, ("@run", seed.Run.ToString())))
                await CollectionBackfillAppSqlTests.WriteOffAsync(seed.Rig, seed.Run, Guid.Parse(row[0]!), row[1]!);
            Assert.Equal("12|0|8", await SettledAsync(pool, seed.Tenant));

            Task<CollectionBackfillView?> BackfillAsync(string key, bool full) => Task.Run(() => AppMonitoringPlan.InsertBackfillSlotAsync(pool.Database, seed.Tenant, seed.Site,
                CollectionBackfillAppSqlTests.Scope(seed.Rig), key, default, CollectionBackfillAppSqlTests.LaterClock(), requireFullCredits: full));
            var backfills = Task.WhenAll(BackfillAsync("one", false), BackfillAsync("one", false), BackfillAsync("two", true));
            await Task.WhenAll(backfills, Task.Run(() => Sweeper(pool, seed.Tenant).TransferDueTasksAsync()), Task.Run(() => Sweeper(pool, seed.Tenant).TransferDueTasksAsync()));
            // Whoever came first made the slot; the others found it pending, or their own.
            var views = await backfills;
            Assert.All(views, view => Assert.Contains((view!.Status, view.QueuedCount), new[] { (CollectionBackfillStatus.Queued, 8), (CollectionBackfillStatus.Skipped, 0) }));
            Assert.Equal(1, views.Count(view => view is { QueuedCount: 8, Replayed: false }));
            Assert.NotNull((await CollectionBackfillAppSqlTests.ExpandAsync(seed.Rig, seed.Plan)).RunId);
            await Sweeper(pool, seed.Tenant).TransferDueTasksAsync();
            // Twelve open tasks of the run, all on the backup and leasable; eight new ones on the primary.
            Assert.Equal("28|20|20|12|8", await pool.RowAsync("""
                SELECT COUNT(*), SUM(c.status = 'pending'), COUNT(DISTINCT IF(c.status = 'pending', CONCAT(HEX(c.prompt_id), t.platform_code), NULL)),
                       SUM(t.route_role = 'backup' AND t.status = 'pending' AND t.next_attempt_at <= UTC_TIMESTAMP(6)), SUM(t.run_id <> UUID_TO_BIN(@run) AND t.route_role = 'primary')
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE t.tenant_id = UUID_TO_BIN(@tenant);
                """, ("@tenant", seed.Tenant.ToString()), ("@run", seed.Run.ToString())));
            Assert.Equal("20|0|8", await SettledAsync(pool, seed.Tenant));
            await pool.FreeDevicesAsync(seed.Node);
        }
    });

    // Backfills through their real entry while collectors lease, answer, fail and lose leases, the Worker expands the slots and sweeps: a pair never has
    // two open tasks or two answers, nothing deadlocks, and the books are right. Then the deadline passes under the backfills.
    [AppChannelMySqlFact]
    public Task BackfillsAmongEveryOtherWriterKeepOneTaskPerPair() => RoutedAsync(async (pool, seedTenant) =>
    {
        var seen = new ConcurrentDictionary<string, bool>();
        for (var round = 0; round < 2; round++)
        {
            var seed = await SeedAsync(pool, seedTenant, 12);
            var bindings = new List<(Guid Id, string Device, bool Web)>();
            foreach (var platform in new[] { "doubao", "qwen" })
                for (var n = 0; n < 6; n++)
                {
                    bindings.Add((await pool.BindAsync(seed.Node, $"AVD-{platform}-{n}", platform), $"AVD-{platform}-{n}", false));
                    bindings.Add((await WebBindAsync(pool, seed.Node, $"web-{platform}-{n}", platform, $"web-{Guid.NewGuid():N}"), $"web-{platform}-{n}", true));
                }
            await pool.ExecAsync("""
                UPDATE site_targets SET frequency = 'weekly', frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);
                UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 1 DAY WHERE id = UUID_TO_BIN(@plan);
                UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 5 DAY, switch_at = UTC_TIMESTAMP(6) + INTERVAL FLOOR(RAND() * 4000000) MICROSECOND
                WHERE run_id = UUID_TO_BIN(@run);
                """, ("@site", seed.Site.ToString()), ("@plan", seed.Plan.ToString()), ("@run", seed.Run.ToString()));
            var store = pool.Store(seed.Tenant);
            var end = DateTime.UtcNow.AddMilliseconds(5000);
            async Task CollectAsync((Guid Id, string Device, bool Web) binding, Random random)
            {
                while (DateTime.UtcNow < end)
                {
                    if ((await store.LeaseAsync(new AppLeaseCommand(seed.Node, binding.Id, 60))).Task is not { } task) { await Task.Delay(random.Next(5, 40)); continue; }
                    var kind = random.Next(10);
                    await Task.Delay(random.Next(0, 25));
                    if (kind < 6) await EndLeaseSoonAsync(pool, task.Id, random.Next(0, 3)); // lost, or reported at the very end
                    if (kind < 4) continue;
                    var answer = binding.Web ? WebResult(seed.Node, binding.Device, task) : Result(seed.Node, task) with { DeviceId = binding.Device };
                    if (kind is 4 or 9) seen[$"{(await store.SubmitResultAsync(answer with { IdempotencyKey = $"mix-{task.Id:N}-{task.LeaseVersion}" })).Disposition}"] = true;
                    else seen[$"{(await store.ReportFailureAsync(new AppFailureCommand(seed.Node, binding.Id, AppFailureCode.CitationIncomplete, CollectorPhase.PostSend,
                        new(task.Id, task.LeaseVersion), "sent", DateTimeOffset.UtcNow))).TaskDisposition}"] = true;
                }
            }
            var calls = 0;
            async Task BackfillAsync(bool full)
            {
                var view = (await AppMonitoringPlan.InsertBackfillSlotAsync(pool.Database, seed.Tenant, seed.Site, CollectionBackfillAppSqlTests.Scope(seed.Rig),
                    $"mix-{round}-{Interlocked.Increment(ref calls)}", default, requireFullCredits: full))!;
                if (view.QueuedCount > 0) seen["queued"] = true;
                if (view.RequeuedCount > 0) seen["requeued"] = true;
                await Task.Delay(15);
            }
            async Task ExpandAsync()
            {
                foreach (var slot in (await seed.Rig.Schedules.GetPendingSlotsAsync(100)).Where(slot => slot.ScheduleId == seed.Plan))
                    await seed.Rig.Schedules.ProcessSlotAsync(slot, seed.Rig.Runs);
                await Task.Delay(30);
            }
            async Task LoopAsync(Func<Task> pass) { while (DateTime.UtcNow < end) await pass(); }
            Task<string> DoubledAsync() => pool.RowAsync("""
                SELECT COUNT(*) FROM (SELECT 1 FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('pending', 'running', 'succeeded')
                                      GROUP BY prompt_id, engine HAVING COUNT(*) > 1) doubled;
                """, ("@tenant", seed.Tenant.ToString()));
            Task[] Others() => [Task.Run(() => LoopAsync(() => BackfillAsync(false))), Task.Run(() => LoopAsync(() => BackfillAsync(true))), Task.Run(() => LoopAsync(ExpandAsync)),
                Task.Run(() => LoopAsync(() => Sweeper(pool, seed.Tenant).TransferDueTasksAsync())), Task.Run(() => LoopAsync(() => Sweeper(pool, seed.Tenant).ExpireOverdueTasksAsync()))];
            await Task.WhenAll([.. bindings.Select((binding, n) => Task.Run(() => CollectAsync(binding, new Random(round * 100 + n)))), .. Others()]);
            Assert.Equal("0", await DoubledAsync());
            await SettledAsync(pool, seed.Tenant);

            // The tasks still open end within the next moments; the round is half an hour after them.
            await ExpandAsync();
            await pool.ExecAsync("""
                UPDATE collector_tasks SET lease_until = IF(lease_until IS NULL, NULL, UTC_TIMESTAMP(6)), deadline_at = UTC_TIMESTAMP(6) + INTERVAL 700000 MICROSECOND
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('pending', 'retryable_failed', 'leased', 'collecting');
                UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 1800 SECOND WHERE id = UUID_TO_BIN(@plan);
                """, ("@tenant", seed.Tenant.ToString()), ("@plan", seed.Plan.ToString()));
            end = DateTime.UtcNow.AddMilliseconds(1500);
            await Task.WhenAll(Others());
            await Sweeper(pool, seed.Tenant).ExpireOverdueTasksAsync();
            Assert.Equal("0", await DoubledAsync());
            Assert.StartsWith("0|", await SettledAsync(pool, seed.Tenant));
            await pool.FreeDevicesAsync(seed.Node);
        }
        Assert.Superset(new HashSet<string> { "Accepted", "Stale", "Failed", "Requeued", "queued", "requeued" }, seen.Keys.ToHashSet());
    });

    // The lease ends within the next milliseconds, a little later every round.
    private static Task EndLeaseSoonAsync(Pool pool, Guid task, int round)
        => pool.ExecAsync("UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) + INTERVAL (@ms * 1000) MICROSECOND WHERE id = UUID_TO_BIN(@id);",
            ("@ms", round * 4), ("@id", task.ToString()));

    private static async Task SweepForAsync(Pool pool, Guid tenant)
    {
        var stop = DateTime.UtcNow.AddMilliseconds(120);
        while (DateTime.UtcNow < stop) await Task.Run(() => Sweeper(pool, tenant).TransferDueTasksAsync());
    }
}
