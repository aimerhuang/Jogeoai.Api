using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–065、库名含 _test）上的 App 渠道采集完成度复核（task 12-07-collection-completeness-coverage 步骤 3）：
/// 成功、普通失败待重领（进行中）、周期内已记为未采集（失败）、本周期没有任务（未生成）四种组合的分类；被 App 提问规则排除的提问不算应采；
/// 第一个周期开始之前为未到采集时间；上一周期的未采集只作参考数字，不进入缺失清单；未开放的团队没有 App 部分。
/// 未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。时隙用 2000 年的日期，“现在”由用例传入。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectionCoverageAppSqlTests
{
    private static DateTimeOffset At(int day, int hour = 0, int minute = 0) => new(2000, 1, day, hour, minute, 0, TimeSpan.Zero);

    private static Task TaskOfAsync(string cs, Guid run, Guid prompt, string set)
        => ExecAsync(cs, $"""
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET {set}
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt);
            """, ("@run", run.ToString()), ("@prompt", prompt.ToString()));

    [AppChannelMySqlFact]
    public Task FourPairStatesAreClassifiedAndThePreviousCycleOnlyCountsAsAReference()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = new CollectionCoverageService(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var site = await SeedAppBrandAsync(rig, "完成度复核", "doubao");
        var prompts = new Guid[4];
        for (var i = 0; i < prompts.Length; i++) prompts[i] = await SeedPromptAsync(cs, site, $"第 {i + 1} 条：哪个记账工具好用？", i + 1);
        // Fails the App prompt rule: never expected, counted under its reason.
        await SeedPromptAsync(cs, site, new string('长', AppPromptRules.MaxLength + 1), 9);
        var plan = await StartAsync(rig, site);

        // Before the first cycle (Monday 2000-01-03 09:11 local): nothing is missing, every pair is not yet scheduled.
        var before = Assert.Single((await coverage.GetAsync(rig.Tenant, site, At(3, 1, 10), default)).App!.Platforms);
        Assert.Equal(("doubao", (DateTimeOffset?)null, new CollectionCoverageCounts(4, 0, 0, 0, 0, 4)), (before.Engine, before.CycleStartsAt, before.Counts));
        Assert.Empty(before.Missing);

        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        // 1: collected. 2: an ordinary failure, waiting to be leased again. 3: written off in the cycle. 4: queued. 5: added after the slot.
        await TaskOfAsync(cs, run, prompts[0], "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(cs, run, prompts[1], "t.status = 'retryable_failed', t.failure_count = 1, t.last_error_code = 'app_crashed'");
        await TaskOfAsync(cs, run, prompts[2], """
            t.status = 'terminal_failed', t.failure_count = 1, t.last_error_code = 'challenge_required',
            c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_FAILED', c.captured_at = UTC_TIMESTAMP(6)
            """);
        var added = await SeedPromptAsync(cs, site, "第 5 条：家庭理财软件推荐？", 5);

        var during = await coverage.GetAsync(rig.Tenant, site, At(5), default);
        Assert.Null(during.Api);
        var doubao = Assert.Single(during.App!.Platforms);
        Assert.Equal((At(3, 1, 11), At(10, 1, 11)), (doubao.CycleStartsAt!.Value, doubao.CycleEndsAt!.Value));
        Assert.Equal(new CollectionCoverageCounts(5, 1, 2, 1, 1, 0), doubao.Counts);
        var expectedMissing = new[]
        {
            (prompts[2], CollectionCoverageStatus.Failed, "APP_NOT_COLLECTED_FAILED"),
            (added, CollectionCoverageStatus.NotGenerated, CollectionCoverageCodes.NotInCycle),
        }.OrderBy(item => item.Item1);
        Assert.Equal(expectedMissing, doubao.Missing.Select(item => (item.PromptId, item.Status, item.ReasonCode!)));
        Assert.Equal([new AppReasonCount("TOO_LONG", 1)], doubao.ExcludedPrompts);
        Assert.Equal(0, doubao.LastCycleNotCollected);
        Assert.Equal(20m, during.App.EstimatedBackfillCredits);

        // The next cycle: every pair queued again. The written-off pair of the previous cycle is only a reference number.
        var next = (await RunSlotAsync(rig, plan, 10)).RunId!.Value;
        Assert.NotEqual(run, next);
        var after = Assert.Single((await coverage.GetAsync(rig.Tenant, site, At(12), default)).App!.Platforms);
        Assert.Equal((At(10, 1, 11), new CollectionCoverageCounts(5, 0, 5, 0, 0, 0), 1),
            (after.CycleStartsAt!.Value, after.Counts, after.LastCycleNotCollected));
        Assert.Empty(after.Missing);

        // A tenant the App channel is not open for has no App part.
        Assert.Null((await new CollectionCoverageService(rig.Database).GetAsync(rig.Tenant, site, At(12), default)).App);
    });
}
