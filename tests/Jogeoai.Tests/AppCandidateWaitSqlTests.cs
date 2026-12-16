using System.Diagnostics;
using Jogeoai.Api;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–079、库名含 _test）上的等待模式（12-12-app-collector-wait-api）：候选探测的过滤与零写入、后台探测在一个周期内发现
/// 新建的任务、终端轻心跳与 resync、截止前补齐阻塞原因。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class AppCandidateWaitSqlTests
{
    // Everything a wait must not change: attempts, device attempts, events, and the last-seen times of the nodes and their bindings.
    private static Task<string> FootprintAsync(Pool pool, params string[] nodes)
        => pool.RowAsync($"""
            SELECT (SELECT COUNT(*) FROM collector_attempts), (SELECT COUNT(*) FROM collector_app_device_attempts),
                   (SELECT COUNT(*) FROM collector_app_events), (SELECT COUNT(*) FROM collector_tasks WHERE last_block_reason IS NOT NULL),
                   (SELECT GROUP_CONCAT(CONCAT(id, COALESCE(DATE_FORMAT(last_seen_at, '%Y%m%d%H%i%s%f'), '-'), COALESCE(DATE_FORMAT(cooldown_until, '%f'), '-'))
                           ORDER BY id) FROM collector_app_bindings WHERE node_id IN ({string.Join(", ", nodes.Select((_, i) => $"@n{i}"))})),
                   (SELECT GROUP_CONCAT(COALESCE(DATE_FORMAT(last_seen_at, '%Y%m%d%H%i%s%f'), '-') ORDER BY node_id) FROM collector_app_nodes
                    WHERE node_id IN ({string.Join(", ", nodes.Select((_, i) => $"@n{i}"))}));
            """, [.. nodes.Select((node, i) => ($"@n{i}", (object?)node))]);

    private static AppCandidateQuery Query(Pool pool, Guid tenant, AppRetryPolicy? policy = null)
    {
        var options = AppSiteTargetsSqlTests.OpenFor(tenant);
        options.Value.RetryPolicy.Enabled = policy?.Enabled == true;
        if (policy is not null) options.Value.RetryPolicy.NotSentGapSeconds = policy.NotSentGapSeconds;
        return new AppCandidateQuery(pool.Database, options);
    }

    // A3 / A4 on the query itself: only the waiting node's approved bindings that could lease now, a device_offline stop as recheck,
    // nothing for a busy device, a device in its send cooldown, a cooling binding, a paused platform, a manual stop, an unapproved
    // binding or another node; and the per-platform task counts. No row anywhere changes.
    [AppChannelMySqlFact]
    public Task TheProbeReturnsOnlyBindingsThatCouldLeaseOrBeRecheckedAndWritesNothing() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var query = Query(pool, rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var (other, _) = await pool.NodeAsync("mac");
        var a = await pool.BindAsync(node, "A", "doubao");
        var b = await pool.BindAsync(node, "B", "doubao");
        var c = await pool.BindAsync(node, "C", "doubao");
        var d = await pool.BindAsync(node, "D", "qwen");
        var e = await pool.BindAsync(node, "E", "doubao");
        var f = await pool.BindAsync(node, "F", "doubao");
        var g = await pool.BindAsync(node, "G", "kimi");
        var h = await pool.BindAsync(node, "H", "doubao", approve: false);
        var o = await pool.BindAsync(other, "A", "doubao");

        // An empty queue: the pre-check finds nothing and there is no candidate query at all.
        var before = await FootprintAsync(pool, node, other);
        Assert.Null(await query.ProbeAsync([node, other]));

        await CycleAsync(rig, "候选", 3, "doubao", "qwen", "kimi");
        // B holds a lease; D sent and failed (its device cools down for 100 s); C cools down; E is device_offline (recheck);
        // F needs a login (manual); kimi is paused.
        Assert.NotNull((await store.LeaseAsync(new AppLeaseCommand(node, b, 120))).Task);
        var qwen = (await store.LeaseAsync(new AppLeaseCommand(node, d, 120))).Task!;
        await store.ReportFailureAsync(new AppFailureCommand(node, d, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend,
            new(qwen.Id, qwen.LeaseVersion), "sent", DateTimeOffset.UtcNow));
        await pool.ExecAsync("UPDATE collector_app_bindings SET cooldown_until = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR WHERE id = UUID_TO_BIN(@id);", ("@id", c.ToString()));
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'device_offline', stopped_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);",
            ("@id", e.ToString()));
        await pool.ExecAsync("UPDATE collector_app_bindings SET status = 'stopped', stop_reason = 'login_required', stopped_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);",
            ("@id", f.ToString()));
        await pool.ExecAsync("UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'test' WHERE platform_code = 'kimi';");

        before = await FootprintAsync(pool, node, other);
        var snapshot = (await query.ProbeAsync([node]))!;
        Assert.Equal([(a, "A", "doubao", AppCandidateKind.Lease), (e, "E", "doubao", AppCandidateKind.Recheck)],
            snapshot.Candidates.Select(x => (x.BindingId, x.DeviceId, x.PlatformCode, x.Kind)));
        Assert.All(snapshot.Candidates, x => Assert.Equal(node, x.NodeId));
        Assert.Equal(2, snapshot.PlatformTaskCounts["doubao"]);
        Assert.Equal(3, snapshot.PlatformTaskCounts["qwen"]);
        // Both nodes: the other node's binding appears for the other node only.
        var both = (await query.ProbeAsync([node, other]))!;
        Assert.Contains(both.Candidates, x => x.NodeId == other && x.BindingId == o);
        Assert.DoesNotContain(both.Candidates, x => x.BindingId == b || x.BindingId == c || x.BindingId == d || x.BindingId == f || x.BindingId == g || x.BindingId == h);
        Assert.Equal(before, await FootprintAsync(pool, node, other));

        // A disabled node gets nothing; a closed tenant has no tasks to offer.
        await pool.ExecAsync("UPDATE collector_app_nodes SET status = 'disabled' WHERE node_id = @n;", ("@n", other));
        Assert.DoesNotContain((await query.ProbeAsync([node, other]))!.Candidates, x => x.NodeId == other);
        Assert.Null(await new AppCandidateQuery(pool.Database, AppSiteTargetsSqlTests.OpenFor()).ProbeAsync([node]));
        Assert.Null(await new AppCandidateQuery(pool.Database, AppSiteTargetsSqlTests.OpenFor(Guid.NewGuid())).ProbeAsync([node]));
        await pool.ExecAsync("UPDATE collector_app_nodes SET status = 'active' WHERE node_id = @n;", ("@n", other));
    });

    // The probe uses the lease's rules for the same task on the same device: five minutes after the last try (2026-12-15), with or
    // without the retry policy; a NotSentGapSeconds longer than that still applies with the policy on.
    [AppChannelMySqlFact]
    public Task TheProbeAppliesTheSameTaskRetryGapAndTheNotSentGapOfTheRetryPolicy() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "间隔", 1, "doubao");
        var a = await pool.BindAsync(node, "A", "doubao");
        var store = PolicyStore(pool, rig.Tenant);
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, a, 120))).Task!;
        await store.ReportFailureAsync(new AppFailureCommand(node, a, AppFailureCode.AppCrashed, CollectorPhase.PreSend, new(task.Id, task.LeaseVersion), "not_sent"));
        var longGap = new AppRetryPolicy(true, NotSentGapSeconds: 600);
        Assert.Empty((await Query(pool, rig.Tenant, new AppRetryPolicy(true)).ProbeAsync([node]))!.Candidates);
        Assert.Empty((await Query(pool, rig.Tenant).ProbeAsync([node]))!.Candidates);
        // AppCrashed is a counted failure: move its backoff out of the way so that only the device rules are left.
        await pool.ExecAsync("UPDATE collector_tasks SET next_attempt_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);", ("@id", task.Id.ToString()));
        await pool.AgeTaskAttemptsAsync(task.Id);
        Assert.Single((await Query(pool, rig.Tenant, new AppRetryPolicy(true)).ProbeAsync([node]))!.Candidates);
        Assert.Single((await Query(pool, rig.Tenant).ProbeAsync([node]))!.Candidates);
        Assert.Empty((await Query(pool, rig.Tenant, longGap).ProbeAsync([node]))!.Candidates);
    });

    // A2 / A3 end to end without HTTP: the real background probe on a 500 ms interval. While the queue is empty a wait stays open and
    // nothing is written; a task created by another process (no in-process signal) is found within one interval plus margin, and only
    // the waiting node's free device is offered, once.
    [AppChannelMySqlFact]
    public Task TheBackgroundProbeFindsANewTaskWithinOneIntervalAndKeepsAnEmptyQueueSilent() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        var a = await pool.BindAsync(node, "A", "doubao");
        await pool.BindAsync(node, "B", "doubao");
        var options = AppSiteTargetsSqlTests.OpenFor(rig.Tenant);
        options.Value.CandidateWait.Enabled = true;
        options.Value.CandidateWait.ProbeIntervalMs = 500;
        var registry = new AppCandidateWaitRegistry();
        var probe = new AppCandidateProbe(registry, new AppCandidateQuery(pool.Database, options), options, NullLogger<AppCandidateProbe>.Instance);
        await probe.StartAsync(default);
        try
        {
            var before = await FootprintAsync(pool, node);
            var waiter = registry.Register(node, 3, [new AppCandidateUnavailable("B", null)]);
            await Task.Delay(1500);
            Assert.False(waiter.Completion.IsCompleted);
            Assert.Equal(before, await FootprintAsync(pool, node));

            // The task is committed inside CycleAsync; from its return the probe needs at most one interval (500 ms) plus margin.
            await CycleAsync(rig, "新任务", 1, "doubao");
            var clock = Stopwatch.StartNew();
            var hints = await waiter.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Stop();
            Assert.InRange(clock.ElapsedMilliseconds, 0, 1500);
            Assert.Equal([(a, AppCandidateKind.Lease)], hints.Select(x => (x.BindingId, x.Kind)));
            Assert.Equal(0, registry.Count);
        }
        finally
        {
            await probe.StopAsync(default);
        }
        Assert.True(registry.Stopping);
    });

    // A5: the light heartbeat keeps the terminal and its approved bindings alive without touching health or stop reasons; resync
    // when the terminal never reported, its run changed or its inventory differs; the runtime comes back. The bindings report records
    // the inventory revision and the capabilities.
    [AppChannelMySqlFact]
    public Task TheTerminalHeartbeatRefreshesLivenessAndAsksForAResyncWhenNeeded() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        const string run = "run-0000000000000001";
        Task<AppTerminalHeartbeatResult> Beat(string runId, string? inventory) => store.TerminalHeartbeatAsync(new(node, runId, "rev-2", 30, 180, inventory, "10.0.0.9"));

        Assert.True((await Beat(run, null)).Resync);
        AppBindingReport[] bindings =
        [
            new("A", "doubao", $"doubao-{Guid.NewGuid():N}", "pkg.doubao", "1.0", "1.0", "15", "ok"),
            new("B", "kimi", $"kimi-{Guid.NewGuid():N}", "pkg.kimi", "2.0", "2.0", "15", "ok"),
        ];
        var report = await store.ReportBindingsAsync(new AppBindingReportCommand(node, "rev-1", bindings, Terminal: new AppTerminalReport(run, 5)));
        Assert.Equal(["failure-detail-v1"], report.Capabilities!);
        var a = report.Bindings.Single(x => x.DeviceId == "A").BindingId;
        var b = report.Bindings.Single(x => x.DeviceId == "B").BindingId;
        Assert.True(await store.ResumeBindingAsync(a, null)); // B stays pending (not approved)
        var revision = AppInventoryRevision.Compute(bindings);
        Assert.Equal(revision, await pool.RowAsync("SELECT inventory_revision FROM collector_app_nodes WHERE node_id = @n;", ("@n", node)));
        // Switch on: both new capabilities as well.
        var on = AppSiteTargetsSqlTests.OpenFor(rig.Tenant);
        on.Value.AutoApproveBindings = false;
        on.Value.CandidateWait.Enabled = true;
        Assert.Equal(["candidate-wait-v1", "terminal-heartbeat-v1", "failure-detail-v1"],
            (await new AppCollectorPoolStore(pool.Database, on).ReportBindingsAsync(new AppBindingReportCommand(node, "rev-1", bindings, Terminal: new AppTerminalReport(run, 6)))).Capabilities!);

        await pool.ExecAsync("""
            UPDATE collector_app_bindings SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE WHERE node_id = @n;
            UPDATE collector_app_nodes SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 20 MINUTE WHERE node_id = @n;
            """, ("@n", node));
        var states = await pool.RowAsync("SELECT GROUP_CONCAT(CONCAT_WS('/', status, COALESCE(stop_reason, '-'), approved_at IS NOT NULL) ORDER BY device_id) FROM collector_app_bindings WHERE node_id = @n;",
            ("@n", node));
        var beat = await Beat(run, revision);
        Assert.False(beat.Resync);
        Assert.Equal(report.Runtime, beat.Runtime);
        Assert.Equal("1|1|0|180|10.0.0.9", await pool.RowAsync($"""
            SELECT n.last_seen_at > UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE,
                   (SELECT last_seen_at > UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE FROM collector_app_bindings WHERE id = UUID_TO_BIN(@a)),
                   (SELECT last_seen_at > UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE FROM collector_app_bindings WHERE id = UUID_TO_BIN(@b)),
                   n.reported_heartbeat_seconds, n.last_seen_ip
            FROM collector_app_nodes n WHERE n.node_id = @n;
            """, ("@n", node), ("@a", a.ToString()), ("@b", b.ToString())));
        Assert.Equal(states, await pool.RowAsync("SELECT GROUP_CONCAT(CONCAT_WS('/', status, COALESCE(stop_reason, '-'), approved_at IS NOT NULL) ORDER BY device_id) FROM collector_app_bindings WHERE node_id = @n;",
            ("@n", node)));

        // Another inventory or another run: resync. The run is not taken over by the heartbeat, so it stays a resync until a report.
        Assert.True((await Beat(run, "0123456789abcdef")).Resync);
        Assert.True((await Beat(run, null)).Resync);
        Assert.True((await Beat("run-0000000000000002", revision)).Resync);
        Assert.True((await Beat("run-0000000000000002", revision)).Resync);
        Assert.False((await Beat(run, revision)).Resync);

        foreach (var bad in new AppTerminalHeartbeatCommand[]
        {
            new(node, "short", null, null, null, null), new(node, run, null, -1, null, null), new(node, run, null, null, null, "ABCDEF0123456789"),
            new(node, run, "  ", null, null, null),
        })
            Assert.Equal("INVALID_HEARTBEAT", (await Assert.ThrowsAsync<CollectorStoreException>(() => store.TerminalHeartbeatAsync(bad))).Code);
    });

    // FR-02 / design §6: in wait mode nothing leases empty, so the deadline pass fills in the missing block reason first; with the
    // switch off it leaves them as they are (capacity).
    [AppChannelMySqlFact]
    public Task TheDeadlinePassFillsInMissingBlockReasonsOnlyInWaitMode() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "截止补齐", 1, "doubao", "kimi", "qwen", "deepseek");
        await pool.BindAsync(node, "Q", "qwen");
        await pool.BindAsync(node, "S", "deepseek");
        await pool.ExecAsync("UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'test' WHERE platform_code = 'kimi';");
        await AppCreditSqlTests.SetBalanceAsync(pool, rig.Tenant, 0m);
        // deepseek: a usable binding and a check that already holds its reservation, so nothing blocks it (capacity).
        var deepseek = await TaskOfAsync(pool.Cs, cycle.Run, cycle.Prompts[0], "deepseek");
        await AppCreditSqlTests.SetBalanceAsync(pool, rig.Tenant, 100m);
        var held = (await pool.Store(rig.Tenant).LeaseAsync(new AppLeaseCommand(node,
            Guid.Parse(await pool.RowAsync("SELECT BIN_TO_UUID(id) FROM collector_app_bindings WHERE node_id = @n AND device_id = 'S';", ("@n", node))), 120))).Task!;
        Assert.Equal(deepseek, held.Id);
        await pool.ExecAsync("UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, last_block_reason = NULL WHERE id = UUID_TO_BIN(@id);",
            ("@id", deepseek.ToString()));
        await AppCreditSqlTests.SetBalanceAsync(pool, rig.Tenant, 0m);
        await pool.ExecAsync("UPDATE collector_tasks SET last_block_reason = NULL, deadline_at = UTC_TIMESTAMP(6) + INTERVAL 30 SECOND WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", cycle.Run.ToString()));

        Task<string> Reasons() => pool.RowAsync("SELECT GROUP_CONCAT(CONCAT(platform_code, '=', COALESCE(last_block_reason, '-')) ORDER BY platform_code) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", cycle.Run.ToString()));
        var off = AppSiteTargetsSqlTests.OpenFor(rig.Tenant);
        Assert.Equal(0, await new AppCollectionStore(pool.Database, off).ExpireOverdueTasksAsync());
        Assert.Equal("deepseek=-,doubao=-,kimi=-,qwen=-", await Reasons());

        var on = AppSiteTargetsSqlTests.OpenFor(rig.Tenant);
        on.Value.CandidateWait.Enabled = true;
        var app = new AppCollectionStore(pool.Database, on);
        Assert.Equal(0, await app.ExpireOverdueTasksAsync());
        Assert.Equal("deepseek=-,doubao=binding_stopped,kimi=platform_paused,qwen=credit_insufficient", await Reasons());

        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", cycle.Run.ToString()));
        Assert.True(await app.ExpireOverdueTasksAsync() >= 4);
        Assert.Equal("deepseek=APP_NOT_COLLECTED_CAPACITY,doubao=APP_NOT_COLLECTED_BINDING,kimi=APP_NOT_COLLECTED_PLATFORM,qwen=APP_NOT_COLLECTED_CREDIT",
            await pool.RowAsync("""
                SELECT GROUP_CONCAT(CONCAT(t.platform_code, '=', c.error_code) ORDER BY t.platform_code)
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE t.run_id = UUID_TO_BIN(@run);
                """, ("@run", cycle.Run.ToString())));
    });
}
