using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 国内平台的采集完成度（12-23-domestic-channel-unify PRD 3.3 / AC10 / AC13，design §9.4、§9.5）：每个平台一项，任一渠道采到即算已采；
/// 整轮跳过、部分采集、一条都不够且没有时隙三种积分不足都给出 NOT_COLLECTED_CREDIT；等待处理的时隙算未到采集时间；
/// 平台暂不可用时只统计已有的任务；转换当周国内官方接口已采的不重复要求。取代按 App 渠道计算的旧用例。
/// 与 <see cref="PlatformCycleSqlTests"/> 同库同夹具。时隙用 2000 年的日期，“现在”由用例传入；需要即时采集的用例用真实时钟。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectionCoveragePlatformSqlTests
{
    private static DateTimeOffset At(int day, int hour = 0, int minute = 0) => new(2000, 1, day, hour, minute, 0, TimeSpan.Zero);

    private static string Counts(CollectionCoverageView view) => CollectionCoverageSqlTests.Counts(view);

    private static CollectionCoverageService Service(Rig rig, bool open = true)
        => new(rig.Database, open ? AppSiteTargetsSqlTests.OpenFor(rig.Tenant) : null);

    private static Task TaskOfAsync(Rig rig, Guid run, Guid prompt, string set) => ExecAsync(rig.Cs, $"""
        UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET {set}
        WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt);
        """, ("@run", run.ToString()), ("@prompt", prompt.ToString()));

    private static Task CreditsAsync(Rig rig, decimal available) => ExecAsync(rig.Cs,
        "UPDATE credit_accounts SET available_credits = @available WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()), ("@available", available));

    // Runs the plan's regular slot of the day; the plan's next one is far ahead, so that "now" lies before it.
    private static async Task<SlotRow> RoundAsync(Rig rig, Guid plan, int day)
    {
        var slot = await RunSlotAsync(rig, plan, day);
        await ExecAsync(rig.Cs, "UPDATE collection_schedules SET next_slot_at = '2099-01-01' WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        return slot;
    }

    [AppChannelMySqlFact]
    public Task EachPlatformIsCountedOverItsOwnCycleWhateverChannelCollected() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Weekly, 4, "doubao", "qwen");
        // Fails the prompt rule: never expected, counted under its reason on each platform its scope covers.
        await SeedPromptAsync(cs, site, new string('长', AppPromptRules.MaxLength + 1), 9);
        var coverage = Service(rig);

        // Before the first cycle (Monday 2000-01-03 12:01 local): nothing is missing.
        var before = await coverage.GetAsync(rig.Tenant, site, At(3, 4, 0), default);
        Assert.Equal((CollectionCoverageState.Active, new DateOnly(2000, 1, 3), "Asia/Shanghai", (decimal?)0m), (before.State, before.LocalDate, before.TimeZone, before.EstimatedBackfillCredits));
        Assert.Equal("doubao:True:4/0/0/0/0/4 qwen:True:4/0/0/0/0/4", Counts(before));
        Assert.All(before.Platforms, item => Assert.Equal((PlatformGroup.Domestic, (DateTimeOffset?)null, (DateTimeOffset?)null), (item.Group, item.CycleStartsAt, item.CycleEndsAt)));

        // doubao runs on its App account, qwen on its web account. Per prompt, on both platforms: collected; failed once, waiting for its retry; written off; queued.
        var run = (await RoundAsync(rig, plan, 3)).RunId!.Value;
        Assert.Equal(["consumer_app", "consumer_web"], (await RowsAsync(cs, "SELECT DISTINCT channel FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY channel;",
            ("@run", run.ToString()))).Select(row => row[0]!));
        await TaskOfAsync(rig, run, prompts[0], "t.status = 'succeeded', c.status = 'succeeded', c.captured_at = UTC_TIMESTAMP(6)");
        await TaskOfAsync(rig, run, prompts[1], "t.status = 'retryable_failed', t.failure_count = 1, t.last_error_code = 'app_crashed'");
        await TaskOfAsync(rig, run, prompts[2], "t.status = 'terminal_failed', c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_BINDING', c.captured_at = UTC_TIMESTAMP(6)");
        var added = await SeedPromptAsync(cs, site, "第 5 条：家庭理财软件推荐？", 5);
        var during = await coverage.GetAsync(rig.Tenant, site, At(5), default);
        Assert.Equal("doubao:True:5/1/2/1/1/0 qwen:True:5/1/2/1/1/0", Counts(during));
        Assert.Equal(40m, during.EstimatedBackfillCredits);
        Assert.All(during.Platforms, item =>
        {
            Assert.Equal((At(3, 4, 1), At(10, 4, 1)), (item.CycleStartsAt!.Value, item.CycleEndsAt!.Value));
            Assert.Equal([new ExcludedPromptReason("TOO_LONG", 1)], item.ExcludedPrompts);
            Assert.Equal(new[] { new CollectionCoverageMissingPrompt(prompts[2], CollectionCoverageStatus.Failed, PublicReasonCodes.Binding),
                new CollectionCoverageMissingPrompt(added, CollectionCoverageStatus.NotGenerated, null) }.OrderBy(item => item.PromptId), item.Missing);
        });

        // Neither channel of doubao can collect any more: what it has stays, what it does not have is not asked for.
        await PauseAsync(cs, "app", "doubao");
        await PauseAsync(cs, "web", "doubao");
        var paused = await coverage.GetAsync(rig.Tenant, site, At(5), default);
        Assert.Equal("doubao:False:4/1/2/1/0/0 qwen:True:5/1/2/1/1/0", Counts(paused));
        Assert.Equal(20m, paused.EstimatedBackfillCredits);
        await ExecAsync(cs, "DELETE FROM collector_web_platform_states;");
        // With the App channel not open for the tenant, doubao is collected on its web backup and stays available.
        Assert.Equal("doubao:True:5/1/2/1/1/0 qwen:True:5/1/2/1/1/0", Counts(await Service(rig, open: false).GetAsync(rig.Tenant, site, At(5), default)));

        // The next cycle asks for everything again; the plan's pause is the brand's when there is no main plan.
        Assert.NotEqual(run, (await RoundAsync(rig, plan, 10)).RunId!.Value);
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE WHERE id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));
        var after = await coverage.GetAsync(rig.Tenant, site, At(12), default);
        Assert.Equal((CollectionCoverageState.Paused, "doubao:True:5/0/5/0/0/0 qwen:True:5/0/5/0/0/0"), (after.State, Counts(after)));

        // No plan at all: not started, no figures, the excluded prompts still named.
        var idle = await SeedBrandAsync(cs, rig.Tenant, "还没开始", follows: false, locale: "zh-CN", created: "2026-06-21");
        await SeedTargetsAsync(rig, idle, MonitoringFrequency.Daily, "2000-01-03", "kimi");
        await SeedPromptAsync(cs, idle, "看看 https://example.test 怎么样", 1);
        var notStarted = await coverage.GetAsync(rig.Tenant, idle, At(5), default);
        Assert.Equal((CollectionCoverageState.NotStarted, "kimi:True:0/0/0/0/0/0"), (notStarted.State, Counts(notStarted)));
        Assert.Equal([new ExcludedPromptReason("CONTAINS_URL", 1)], notStarted.Platforms[0].ExcludedPrompts);

        // Not converted (or rolled back): domestic platforms are not collected and not listed.
        await ExecAsync(cs, "DELETE FROM platform_conversion_state;");
        Assert.Empty((await coverage.GetAsync(rig.Tenant, site, At(5), default)).Platforms);
    });

    // AC13 / design 9.4: the whole round skipped, a part collected, and not even one check affordable.
    [AppChannelMySqlFact]
    public Task EveryWayOfRunningOutOfCreditsGivesTheSameReason() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var coverage = Service(rig);
        IEnumerable<string?> Reasons(CollectionCoverageView view) => view.Platforms.SelectMany(item => item.Missing).Select(item => item.ReasonCode);

        // The round is skipped as a whole; a prompt added afterwards is no part of it.
        var (skipped, plan, _) = await BrandAsync(rig, MonitoringFrequency.Weekly, 2, "doubao");
        await ExecAsync(cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", skipped.ToString()));
        await CreditsAsync(rig, 15m);
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), (await RoundAsync(rig, plan, 3)) is var slot ? (slot.Status, slot.SkipCode) : default);
        await CreditsAsync(rig, 1000m);
        var view = await coverage.GetAsync(rig.Tenant, skipped, At(5), default);
        Assert.Equal("doubao:True:2/0/0/0/2/0", Counts(view));
        Assert.Equal([PublicReasonCodes.Credit, PublicReasonCodes.Credit], Reasons(view));
        var added = await SeedPromptAsync(cs, skipped, "预算管理应用怎么选？", 9);
        view = await coverage.GetAsync(rig.Tenant, skipped, At(5), default);
        Assert.Null(view.Platforms[0].Missing.Single(item => item.PromptId == added).ReasonCode);

        // An instant slot collects what the balance covers, on the real clock.
        var (partial, instantPlan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 3, "doubao");
        await CreditsAsync(rig, 25m);
        Assert.Equal(("completed", "CREDIT_PARTIAL"), (await InstantAsync(rig, partial, instantPlan)) is { } instant ? (instant.Status, instant.SkipCode) : default);
        view = await coverage.GetAsync(rig.Tenant, partial);
        Assert.Equal("doubao:True:3/0/2/0/1/0", Counts(view));
        Assert.Equal([PublicReasonCodes.Credit], Reasons(view));

        // Five credits left: no slot is made for a new prompt, and that is the reason all the same.
        await CreditsAsync(rig, 5m);
        await SeedPromptAsync(cs, partial, "记账软件推荐", 9);
        Assert.Null(await InstantAsync(rig, partial, instantPlan));
        Assert.Equal([PublicReasonCodes.Credit, PublicReasonCodes.Credit], Reasons(await coverage.GetAsync(rig.Tenant, partial)));

        // Credits again: the slot waiting for the Worker is scheduled work, nothing is missing.
        await CreditsAsync(rig, 1000m);
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(rig.Tenant, partial);
        view = await coverage.GetAsync(rig.Tenant, partial);
        Assert.Equal(("doubao:True:4/0/2/0/0/2", (decimal?)0m), (Counts(view), view.EstimatedBackfillCredits));
        // The round itself is due and has no slot yet.
        await ParkAsync(rig, partial);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", instantPlan.ToString()));
        Assert.Equal("doubao:True:4/0/2/0/0/2", Counts(await coverage.GetAsync(rig.Tenant, partial)));
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2099-01-01' WHERE id = UUID_TO_BIN(@id);", ("@id", instantPlan.ToString()));
    });

    // A written-off pair of a queued backfill waits for the Worker as well.
    [AppChannelMySqlFact]
    public Task ABackfillWaitingForTheWorkerIsScheduledWork() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 2, "doubao");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        await TaskOfAsync(rig, run, prompts[0], "t.status = 'terminal_failed', c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_CITATIONS', c.captured_at = UTC_TIMESTAMP(6)");
        var coverage = Service(rig);
        var view = await coverage.GetAsync(rig.Tenant, site);
        Assert.Equal("doubao:True:2/0/1/1/0/0", Counts(view));
        Assert.Equal([new CollectionCoverageMissingPrompt(prompts[0], CollectionCoverageStatus.Failed, PublicReasonCodes.Citations)], view.Platforms[0].Missing);
        await Task.Delay(1100);
        Assert.Equal((CollectionBackfillStatus.Queued, 1), (await coverage.BackfillAsync(rig.Tenant, site, "coverage-backfill-1")) is var result ? (result.Status, result.QueuedCount) : default);
        Assert.Equal("doubao:True:2/0/1/0/0/1", Counts(await coverage.GetAsync(rig.Tenant, site)));
        await ParkAsync(rig, site);
    });

    // The week of the conversion: what the 国内 API collected before it counts, so nothing is asked for twice (design §7).
    [AppChannelMySqlFact]
    public Task ChecksOfTheOfficialInterfaceCountInThePeriodOfTheConversion() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Weekly, 2, "doubao");
        var run = (await RoundAsync(rig, plan, 3)).RunId!.Value;
        // The first prompt's check becomes one of the official interface: no collector task, made on the 3rd.
        await ExecAsync(cs, """
            UPDATE visibility_checks SET provider = 'doubao_api', capture_mode = 'api', status = 'succeeded', created_at = '2000-01-03 05:00:00'
            WHERE run_id = UUID_TO_BIN(@run) AND prompt_id = UUID_TO_BIN(@prompt);
            DELETE t FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE c.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt);
            UPDATE platform_conversion_state SET converted_at = '2000-01-04';
            """, ("@run", run.ToString()), ("@prompt", prompts[0].ToString()));
        Assert.Equal("doubao:True:2/1/1/0/0/0", Counts(await Service(rig).GetAsync(rig.Tenant, site, At(5), default)));
        // A conversion before the period has nothing to do with it.
        await ExecAsync(cs, "UPDATE platform_conversion_state SET converted_at = '1999-01-01';");
        Assert.Equal("doubao:True:2/0/1/0/1/0", Counts(await Service(rig).GetAsync(rig.Tenant, site, At(5), default)));
    });

    // 12-16-monitoring-round-time-api: a slot made at the former round time and its tasks still belong to the cycle after the change.
    // (Was asserted on the App status endpoint, which is gone: design 9.3.)
    [AppChannelMySqlFact]
    public Task ACycleOfTheFormerRoundTimeIsStillFoundAfterTheChange() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 2, "doubao");
        await RoundAsync(rig, plan, 3);
        try
        {
            await ExecAsync(cs, "UPDATE monitoring_round_settings SET main_local_time = '10:30';");
            var platform = Assert.Single((await Service(rig).GetAsync(rig.Tenant, site, At(3, 15), default)).Platforms);
            Assert.Equal((At(3, 2, 30), At(4, 2, 30), new CollectionCoverageCounts(2, 0, 2, 0, 0, 0)), (platform.CycleStartsAt!.Value, platform.CycleEndsAt!.Value, platform.Counts));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE monitoring_round_settings SET main_local_time = @time;", ("@time", MonitoringRoundTimes.Default.Main.ToString("HH:mm", CultureInfo.InvariantCulture)));
        }
    });
}
