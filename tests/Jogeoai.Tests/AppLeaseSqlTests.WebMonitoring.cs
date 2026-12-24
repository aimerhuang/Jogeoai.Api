using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页端监控任务的领取、结算与截止（Trellis 12-21-web-channel-monitoring，design §4 / §5）：只有网页绑定领得到，按排队序号领取，
/// 领取时不再预留（时隙展开时已整批预留）；结果被接受时按网页流水说明结算；过了截止、不在有效租约中的按未采集收尾并释放积分，
/// 从不重派；有效租约等到期后再收尾。管理员发起的网页节点测试运行到期同样收尾，不产生积分记录。隔离库须已执行 001–091。
/// </summary>
public sealed partial class AppLeaseSqlTests
{
    private static Task<string> AccountAsync(Pool pool, Guid tenant)
        => pool.RowAsync("SELECT available_credits, reserved_credits, lifetime_captured FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString()));

    // check status | credit item status, by prompt order.
    private static async Task<string> WebChecksAsync(Pool pool, Guid run)
        => string.Join(",", (await TeamMonitoringConfigSqlTests.RowsAsync(pool.Cs, """
                SELECT CONCAT_WS('|', c.status, COALESCE(i.status, '-')) FROM visibility_checks c
                JOIN collector_tasks t ON t.check_id = c.id
                LEFT JOIN monitoring_credit_items i ON i.check_id = c.id
                WHERE c.run_id = UUID_TO_BIN(@run) ORDER BY t.fair_rank;
                """, ("@run", run.ToString()))).Select(row => row[0]));

    [AppChannelMySqlFact]
    public Task WebMonitoringTasksAreLeasedByWebBindingsSettledOnResultAndWrittenOffAtTheDeadline() => PoolAsync(async (pool, seedTenant) =>
    {
        var restore = await OpenWebChannelAsync(pool.Cs);
        try { await LeaseSettleAndDeadlineAsync(pool, seedTenant); }
        finally { await restore(); }
    });

    private static async Task LeaseSettleAndDeadlineAsync(Pool pool, Func<Task<Guid>> seedTenant)
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("webmon");
        var (site, plan, prompts) = await WebBrandAsync(rig, "网页监控", 3, "deepseek");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 6 DAY WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", run.ToString()));
        Assert.Equal("970.000|30.000|0.000", await AccountAsync(pool, rig.Tenant));
        var appBinding = await pool.BindAsync(node, "AI_Apps_4KB", "deepseek");
        var webBinding = await WebBindAsync(pool, node, "deepseek-01", "deepseek", $"web-deepseek-{Guid.NewGuid():N}");

        // An App binding of the platform never gets a web task.
        AssertEmpty(await store.LeaseAsync(new AppLeaseCommand(node, appBinding, 60)), AppLeaseEmptyReason.NoTask, 60, 60);

        // The web binding takes the first prompt (fair rank 1); nothing more is reserved at lease.
        var first = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal((run, "consumer_web"), (first.RunId, first.Channel));
        Assert.Equal(await TaskOfAsync(pool.Cs, run, prompts[0], "deepseek"), first.Id);
        Assert.Equal("970.000|30.000|0.000", await AccountAsync(pool, rig.Tenant));
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));

        // Accepted: settled under the web ledger reason.
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(WebResult(node, "deepseek-01", first))).Disposition);
        Assert.Equal("970.000|20.000|10.000", await AccountAsync(pool, rig.Tenant));
        Assert.Equal("AI 回答采集", await pool.RowAsync("""
            SELECT reason FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND entry_type = 'capture' AND monitoring_check_id = UUID_TO_BIN(@check);
            """, ("@tenant", rig.Tenant.ToString()), ("@check", first.CheckId.ToString())));

        // The second prompt is leased; then every remaining task is past its deadline. The queued one is written off at once (credit
        // released); the one under a live lease waits until its lease runs out.
        var second = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal(await TaskOfAsync(pool.Cs, run, prompts[1], "deepseek"), second.Id);
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run) AND status <> 'succeeded';",
            ("@run", run.ToString()));
        Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal("succeeded|captured,pending|held,cancelled|released", await WebChecksAsync(pool, run));
        Assert.Equal("980.000|10.000|10.000", await AccountAsync(pool, rig.Tenant));

        // The lease runs out: written off as well, and never dispatched again.
        await pool.ExecAsync("UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", second.Id.ToString()));
        Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal("succeeded|captured,cancelled|released,cancelled|released", await WebChecksAsync(pool, run));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
        Assert.StartsWith("terminal_failed|", await TaskAsync(pool.Cs, second.Id));
        AssertEmpty(await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120)), AppLeaseEmptyReason.NoTask, 1, 600);

        // An administrator's web node test run (domestic_collector) past its deadline is written off too, with no credit row.
        var test = (await new DomesticCollectorStore(pool.Database).CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, site, [prompts[2]],
            [new CollectorPlatformSelection("deepseek", "deepseek.consumer_web")], $"web-test-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"))).RunId;
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", test.ToString()));
        Assert.Equal(1, await rig.App.ExpireOverdueTasksAsync());
        Assert.Equal("cancelled|-", await WebChecksAsync(pool, test));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
    }

    [AppChannelMySqlFact]
    public Task AWebLeaseNeedsAnEnabledWebEntry() => PoolAsync(async (pool, seedTenant) =>
    {
        var restoreSwitch = await OpenWebChannelAsync(pool.Cs);
        try { await EntryGateAsync(pool, seedTenant); }
        finally { await restoreSwitch(); }
    });

    private static async Task EntryGateAsync(Pool pool, Func<Task<Guid>> seedTenant)
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("webentry");
        var (_, plan, _) = await WebBrandAsync(rig, "网页入口", 1, "kimi");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 6 DAY WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        var webBinding = await WebBindAsync(pool, node, "kimi-01", "kimi", $"web-kimi-{Guid.NewGuid():N}");
        var entry = await pool.RowAsync("SELECT BIN_TO_UUID(id) FROM collector_platform_entries WHERE platform_code = 'kimi' AND channel = 'consumer_web' AND enabled = TRUE;");
        await pool.ExecAsync("UPDATE collector_platform_entries SET enabled = FALSE WHERE id = UUID_TO_BIN(@id);", ("@id", entry));
        try
        {
            Assert.Equal(AppLeaseEmptyReason.PlatformUnavailable, (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Reason);
        }
        finally
        {
            await pool.ExecAsync("UPDATE collector_platform_entries SET enabled = TRUE WHERE id = UUID_TO_BIN(@id);", ("@id", entry));
        }
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal(run, task.RunId);
        await pool.FinishAsync(task.Id);
    }
}
