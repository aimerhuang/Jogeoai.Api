using Jogeoai.Domain;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 周期 Run 的回答模式（12-12-app-answer-mode-deep，design 2.4；隔离库须已执行 075）：检测的回答模式取目标的模式，
/// 任务要求的模式按目标与平台开关的三种情况决定。平台开关全关且没有深度目标时，检测与任务和引入本功能之前相同。
/// </summary>
public sealed partial class AppCycleRunSqlTests
{
    // engine | visibility_checks.answer_mode | collector_tasks.required_answer_mode ('-' = NULL), ordered by engine.
    internal static async Task<string[]> ModesAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', c.engine, c.answer_mode, COALESCE(t.required_answer_mode, '-'))
                FROM visibility_checks c JOIN collector_tasks t ON t.check_id = c.id
                WHERE c.run_id = UUID_TO_BIN(@run) ORDER BY c.engine, t.fair_rank;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    private static Task<string> PlanSnapshotAsync(string cs, Guid plan)
        => RowAsync(cs, "SELECT CAST(selection_snapshot AS CHAR) FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));

    [AppChannelMySqlFact]
    public Task ChecksAndTasksFollowTheTargetModeAndThePlatformSwitch() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "回答模式", "doubao", "kimi", "qwen");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        static SiteTargetWrite Deep(string engine) => App(engine) with { AnswerMode = AnswerMode.Deep };
        try
        {
            // The invariant: every switch off and no deep target. Checks are fast and no task carries a required mode,
            // exactly what was written before migration 075.
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collector_app_platform_states WHERE answer_mode_control <> 0;"));
            var first = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
            string[] untouched = ["doubao|fast|-", "kimi|fast|-", "qwen|fast|-"];
            Assert.Equal(untouched, await ModesAsync(cs, first));
            var snapshot = await PlanSnapshotAsync(cs, plan);

            // doubao becomes deep while its switch is on, then the switch goes off again; kimi's switch is on and its target fast.
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "doubao");
            await rig.PutAsync(site, Deep("doubao"), App("kimi"), App("qwen"));
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, false, "doubao");
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "kimi");
            // The mode is not part of the plan: its snapshot (and with it the selection hash) is unchanged.
            Assert.Equal(snapshot, await PlanSnapshotAsync(cs, plan));
            var second = (await RunSlotAsync(rig, plan, 10)).RunId!.Value;
            // Deep is never downgraded (deep whatever the switch says); a fast target on a controlled platform must be confirmed
            // as fast; a fast target on an uncontrolled platform is not controlled at all.
            Assert.Equal(["doubao|deep|deep", "kimi|fast|fast", "qwen|fast|-"], await ModesAsync(cs, second));
            // Tasks that already exist are never rewritten.
            Assert.Equal(untouched, await ModesAsync(cs, first));
            Assert.Equal("queued|3|0|0|0|0", await RunAsync(cs, second));

            // The next cycle follows the configuration as it is then: doubao unchecked on a controlled platform, kimi deep.
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "doubao");
            await rig.PutAsync(site, App("doubao"), Deep("kimi"), App("qwen"));
            Assert.Equal(snapshot, await PlanSnapshotAsync(cs, plan));
            var third = (await RunSlotAsync(rig, plan, 17)).RunId!.Value;
            Assert.Equal(["doubao|fast|fast", "kimi|deep|deep", "qwen|fast|-"], await ModesAsync(cs, third));
            Assert.Equal(["doubao|deep|deep", "kimi|fast|fast", "qwen|fast|-"], await ModesAsync(cs, second));
            // The column only takes the two modes.
            var invalid = await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() => ExecAsync(cs,
                "UPDATE collector_tasks SET required_answer_mode = 'slow' WHERE run_id = UUID_TO_BIN(@run);", ("@run", third.ToString())));
            Assert.Contains("ck_collector_tasks_required_answer_mode", invalid.Message, StringComparison.Ordinal);
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(cs); }
    });
}
