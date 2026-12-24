using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 国内平台计划的积分口径（PRD D8 / AC13，design §6）：每日轮次国内与国外合并判断，不足则两个时隙都跳过，且不被之后的即时采集绕过；
/// 即时采集按提问创建顺序够几条采几条，一条都不够时不插时隙；写接口把国外与国内合成一个结果。
/// </summary>
public sealed partial class PlatformCycleSqlTests
{
    private static Task SetCreditsAsync(Rig rig, decimal available) => ExecAsync(rig.Cs,
        "UPDATE credit_accounts SET available_credits = @available WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()), ("@available", available));

    private static Task<string> CreditsAsync(Rig rig) => RowAsync(rig.Cs,
        "SELECT available_credits, reserved_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

    private static async Task<PendingCollectionSlot?> PendingAsync(Rig rig, Guid plan)
        => (await rig.Schedules.GetPendingSlotsAsync(100)).SingleOrDefault(slot => slot.ScheduleId == plan);

    private static (InstantCollectionStatus, int, int, decimal, string?, decimal?) Figures(InstantCollectionView? view)
        => (view!.Status, view.CheckCount, view.SkippedForCredits, view.EstimatedCredits, view.ReasonCode, view.Shortfall);

    // A brand with ChatGPT (main plan) and doubao (domestic plan), both daily, two prompts: a round costs 20 + 20.
    private static async Task<(Guid Site, Guid Main, Guid Domestic)> MixedBrandAsync(Rig rig, params string[] engines)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, "国内国外", follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US"));
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", engines);
        await SeedPromptAsync(rig.Cs, site, "哪个记账工具好用？", 1);
        await SeedPromptAsync(rig.Cs, site, "记账软件推荐", 2);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        await ExecAsync(rig.Cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        return (site, await PlanAsync(rig, site, PromptMonitoringIdentity.ScheduleName), await PlanAsync(rig, site));
    }

    // ---- The daily round ----

    // The Worker makes slots in batches, so the other plan's slot of the round may not exist yet when the first one runs.
    [AppChannelMySqlFact]
    public Task ARoundIsJudgedOnForeignAndDomesticTogetherWhicheverRunsFirst() => ConvertedAsync(async (cs, seedTenant) =>
    {
        foreach (var domesticFirst in new[] { true, false })
        foreach (var bothMade in new[] { true, false })
        foreach (var (available, runs) in new[] { (39m, false), (40m, true) })
        {
            // Not open for the App channel: doubao is collected on its web backup and is judged all the same.
            var rig = Build(cs, await seedTenant(), open: false);
            var (_, main, domestic) = await MixedBrandAsync(rig, "doubao");
            await SetCreditsAsync(rig, available);
            var before = await CreditsAsync(rig);
            var (first, second) = domesticFirst ? (domestic, main) : (main, domestic);
            await ExecAsync(cs, """
                UPDATE collection_schedules SET next_slot_at = IF(id = UUID_TO_BIN(@first), '2000-01-03 04:00:59', '2000-01-03 04:01:00') WHERE id IN (UUID_TO_BIN(@first), UUID_TO_BIN(@second));
                """, ("@first", first.ToString()), ("@second", second.ToString()));
            async Task<PendingCollectionSlot> MakeAsync(Guid plan, int count)
            {
                Assert.Equal(count, await rig.Schedules.MaterializeDueSlotsAsync(new(2000, 1, 3, 4, 2, 0, TimeSpan.Zero), count));
                return (await PendingAsync(rig, plan))!;
            }
            var firstSlot = await MakeAsync(first, bothMade ? 2 : 1);
            Assert.Equal(runs, await rig.Schedules.ProcessSlotAsync(firstSlot, rig.Runs));
            var secondSlot = bothMade ? (await PendingAsync(rig, second))! : await MakeAsync(second, 1);
            Assert.Equal(runs, await rig.Schedules.ProcessSlotAsync(secondSlot, rig.Runs));

            var (one, two) = (await SlotAsync(rig, firstSlot.Id), await SlotAsync(rig, secondSlot.Id));
            if (runs)
            {
                Assert.Equal(("completed", "completed", "0.000"), (one.Status, two.Status, (await CreditsAsync(rig)).Split('|')[0]));
                continue;
            }
            Assert.Equal(("skipped", "CREDIT_INSUFFICIENT", null, "skipped", "CREDIT_INSUFFICIENT", null), (one.Status, one.SkipCode, one.RunId, two.Status, two.SkipCode, two.RunId));
            Assert.Equal("本轮（国外平台 + 国内平台）预计需要 40 积分（国外平台 20、国内平台 20），当前可用 39 积分，整轮都不执行，也未预留积分。", one.SkipMessage);
            Assert.Equal(domesticFirst ? "同一轮（12:01）的国内平台因积分不足未执行，国外平台本轮也不执行，未预留积分。" : "同一轮（12:01）的国外平台因积分不足未执行，国内平台本轮也不执行，未预留积分。", two.SkipMessage);
            Assert.Equal(before, await CreditsAsync(rig));
        }
    });

    [AppChannelMySqlFact]
    public Task ASkippedRoundIsNotCollectedPieceByPieceAfterwards() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 3, "doubao");
        var arg = ("@site", (object?)site.ToString());
        await ExecAsync(cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", arg);
        // Today's round on the real calendar, 20 credits for its 30.
        await SetCreditsAsync(rig, 20m);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).DateTime);
        var slotAt = AppCycleCalendar.SlotUtc(Times, today, Shanghai);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()),
            ("@at", slotAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(slotAt.AddMinutes(1), 1));
        var round = (await PendingAsync(rig, plan))!;
        Assert.False(await rig.Schedules.ProcessSlotAsync(round, rig.Runs));
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), ((await SlotAsync(rig, round.Id)).Status, (await SlotAsync(rig, round.Id)).SkipCode));
        // Neither the reconcile after the slot nor a later one, not even once the balance is back.
        Assert.Null(await PendingAsync(rig, plan));
        await SetCreditsAsync(rig, 1000m);
        Assert.Null(await InstantAsync(rig, site, plan));

        // What the round did not contain is collected at once, and only that: a new prompt, then a newly enabled platform for every prompt.
        var added = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 9);
        var instant = await InstantAsync(rig, site, plan);
        Assert.Equal($"doubao|{added}", await RowAsync(cs, "SELECT engine, BIN_TO_UUID(prompt_id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", instant!.RunId!.Value.ToString())));
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "qwen");
        instant = await InstantAsync(rig, site, plan);
        Assert.Equal("qwen|4", await RowAsync(cs, "SELECT MIN(engine), COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", instant!.RunId!.Value.ToString())));
        Assert.Null(await InstantAsync(rig, site, plan));

        // Weekly now: the three pairs of the skipped round stay held through the rest of the week, also after a later round had nothing due. The
        // five queued above were daily tasks: they hold their pairs for the week unless they end without an answer.
        await ExecAsync(cs, """
            UPDATE site_targets SET frequency = 'weekly', frequency_anchor = @today WHERE site_id = UUID_TO_BIN(@site);
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code)
              SELECT UUID_TO_BIN(UUID()), id, @key, selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'skipped', 'MONITORING_NOT_DUE' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, arg, ("@plan", plan.ToString()), ("@today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("@key", $"{today.AddDays(1):yyyyMMdd}T1201"));
        Assert.Equal(0, await PlannedCountAsync(rig, site, $"{today.AddDays(2):yyyyMMdd}T150000"));
        await ExecAsync(cs, "UPDATE visibility_checks SET status = 'cancelled' WHERE site_id = UUID_TO_BIN(@site);", arg);
        Assert.Equal(5, await PlannedCountAsync(rig, site, $"{today.AddDays(2):yyyyMMdd}T150000"));
        // The next due round is a new period and takes everything; so would an instant slot after it.
        Assert.Equal(8, await PlannedCountAsync(rig, site, $"{today.AddDays(7):yyyyMMdd}T1201"));
        Assert.Equal(8, await PlannedCountAsync(rig, site, $"{today.AddDays(7):yyyyMMdd}T150000"));
    });

    // ---- Instant collection ----

    [AppChannelMySqlFact]
    public Task AnInstantSlotCollectsWhatTheBalanceCoversInPromptOrder() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "够几条采几条", follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", [.. DomesticPlatformDefinition.Engines]);
        var prompts = new Guid[10];
        // Seeded in reverse, so neither the ids nor the insertion order give the creation order.
        for (var i = 9; i >= 0; i--) prompts[i] = await SeedPromptAsync(cs, site, $"第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        await SetCreditsAsync(rig, 500m);
        // The first prompts of a brand that only monitors domestic platforms: 10 prompts × 7 platforms, 500 of 700 credits.
        var view = await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, prompts);
        Assert.Equal((InstantCollectionStatus.Started, 50, 20, 500m, null, 200m), Figures(view));
        Assert.Null(view!.RunId);
        Assert.Equal("已开始采集：50 次检测，约 500 积分。其余 20 条积分不足，未采集。", view.Message);
        Assert.Equal("500.000|0.000", await CreditsAsync(rig)); // an estimate: nothing is reserved yet

        var plan = await PlanAsync(rig, site);
        var pending = (await PendingAsync(rig, plan))!;
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        var slot = await SlotAsync(rig, pending.Id);
        Assert.Equal(("completed", "CREDIT_PARTIAL", "已按可用积分采集 50 条，其余 20 条积分不足。"), (slot.Status, slot.SkipCode, slot.SkipMessage));
        Assert.Equal("0.000|500.000", await CreditsAsync(rig));
        // The first seven prompts on every platform and the eighth on the first platform of the catalog.
        Assert.Equal(prompts.Take(7).SelectMany(prompt => DomesticPlatformDefinition.Engines.Select(engine => $"{prompt}|{engine}"))
                .Append($"{prompts[7]}|{DomesticPlatformDefinition.Engines[0]}").Order(StringComparer.Ordinal),
            (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', BIN_TO_UUID(c.prompt_id), t.platform_code) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE t.run_id = UUID_TO_BIN(@run);
                """, ("@run", slot.RunId!.Value.ToString()))).Select(row => row[0]!).Order(StringComparer.Ordinal));
        Assert.Equal("50|500.000|500.000|50", await RowAsync(cs, """
            SELECT r.total_checks, m.estimated_credits, m.held_credits, (SELECT COUNT(*) FROM monitoring_credit_items i WHERE i.run_id = r.id AND i.status = 'held')
            FROM visibility_runs r JOIN monitoring_credit_reservations m ON m.run_id = r.id WHERE r.id = UUID_TO_BIN(@run);
            """, ("@run", slot.RunId.Value.ToString())));

        // Nothing is inserted while the balance does not cover one check; the rest follows once it does.
        Assert.Null(await PendingAsync(rig, plan));
        await SetCreditsAsync(rig, 9.999m);
        Assert.Null(await InstantAsync(rig, site, plan));
        await SetCreditsAsync(rig, 205m);
        var rest = await InstantAsync(rig, site, plan);
        Assert.Equal("completed|20|5.000", $"{rest!.Status}|{await CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", rest.RunId!.Value.ToString()))}|{(await CreditsAsync(rig)).Split('|')[0]}");
        Assert.NotEqual("CREDIT_PARTIAL", rest.SkipCode);
        Assert.Null(await InstantAsync(rig, site, plan));
    });

    [AppChannelMySqlFact]
    public Task WithoutCreditsForOneCheckNoSlotIsInsertedAndTheWriteSaysSo() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao", "qwen");
        Assert.NotNull(await InstantAsync(rig, site, plan));
        var slots = await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));
        await SetCreditsAsync(rig, 5m);
        await Task.Delay(1100);
        var added = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 9);
        for (var i = 0; i < 2; i++)
        {
            var view = await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]);
            Assert.Equal((InstantCollectionStatus.Skipped, 0, 2, 20m, "CREDIT_INSUFFICIENT", 15m), Figures(view));
            Assert.Equal("余额不足，未立即采集：本次需要 20 积分，当前可用 5 积分。", view!.Message);
        }
        Assert.Equal(slots, await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString())));

        // The balance goes away between the insertion and the expansion: skipped, and not inserted again and again.
        await SetCreditsAsync(rig, 20m);
        Assert.Equal((InstantCollectionStatus.Started, 2, 0, 20m, null, null), Figures(await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added])));
        // A second write while that slot is pending: it is taken up after the slot.
        Assert.Equal((InstantCollectionStatus.Skipped, "SCHEDULED_SLOT_PENDING"),
            ((await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!.Status, (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!.ReasonCode));
        await SetCreditsAsync(rig, 9m);
        var pending = (await PendingAsync(rig, plan))!;
        Assert.False(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        Assert.Equal("CREDIT_INSUFFICIENT", (await SlotAsync(rig, pending.Id)).SkipCode);
        Assert.Null(await PendingAsync(rig, plan));

        // An instant slot skipped for credits is no skipped round: the pairs are collected once the balance is back, then reported as collected.
        await SetCreditsAsync(rig, 20m);
        Assert.Equal("completed", (await InstantAsync(rig, site, plan))!.Status);
        await Task.Delay(1100);
        Assert.Equal(InstantCollectionStatus.AlreadyCollected, (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!.Status);

        // No available channel, a paused plan.
        await PauseAsync(cs, "app", "doubao");
        await PauseAsync(cs, "web", "doubao");
        await PauseAsync(cs, "app", "qwen");
        await PauseAsync(cs, "web", "qwen");
        Assert.Equal("PLATFORM_UNAVAILABLE", (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!.ReasonCode);
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL WHERE id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString()));
        Assert.Equal("MONITORING_PAUSED", (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!.ReasonCode);
    });

    [AppChannelMySqlFact]
    public Task AWriteReportsForeignAndDomesticAsOneResultForeignFirst() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, _, plan) = await MixedBrandAsync(rig, "doubao", "qwen");
        Assert.NotNull(await InstantAsync(rig, site, plan)); // the two prompts of the start
        async Task<InstantCollectionView?> AddAsync(string text, int second, decimal available)
        {
            await SetCreditsAsync(rig, available);
            await Task.Delay(1100);
            return await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [await SeedPromptAsync(cs, site, text, second)]);
        }
        // 10 foreign + 20 domestic with 25: ChatGPT and one domestic platform, 5 credits left for the other.
        var view = await AddAsync("预算管理应用怎么选？", 7, 25m);
        Assert.Equal((InstantCollectionStatus.Started, 2, 1, 20m, null, 5m), Figures(view));
        Assert.Equal("chatgpt|10.000", await RowAsync(cs, "SELECT MIN(c.engine), SUM(i.amount) FROM visibility_checks c JOIN monitoring_credit_items i ON i.check_id = c.id WHERE c.run_id = UUID_TO_BIN(@run);", ("@run", view!.RunId!.Value.ToString())));
        var pending = (await PendingAsync(rig, plan))!;
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        Assert.Equal("CREDIT_PARTIAL", (await SlotAsync(rig, pending.Id)).SkipCode);
        Assert.Equal("5.000", (await CreditsAsync(rig)).Split('|')[0]);
        await SetCreditsAsync(rig, 10m);
        Assert.NotNull(await InstantAsync(rig, site, plan));

        // Not enough for anything: one figure for both, nothing started.
        Assert.Equal((InstantCollectionStatus.Skipped, 0, 3, 30m, "CREDIT_INSUFFICIENT", 25m), Figures(await AddAsync("哪款记账软件适合家庭？", 8, 5m)));

        // A platform added to a prompt: only a domestic one → only the domestic result; the foreign one alone never speaks for the domestic side.
        var keys = new[] { CollectionIdentity.PlatformTargetKey("doubao"), CollectionIdentity.PlatformTargetKey("qwen") };
        await SetCreditsAsync(rig, 1000m);
        Assert.NotNull(await InstantAsync(rig, site, plan));
        var prompt = await SeedPromptAsync(cs, site, "学生党用什么记账？", 9);
        await ScopeAsync(cs, rig.Tenant, site, prompt, keys[0]);
        Assert.NotNull(await InstantAsync(rig, site, plan));
        var before = (await rig.Store.GetPromptAsync(rig.Tenant, site, prompt))!;
        await ScopeAsync(cs, rig.Tenant, site, prompt, keys[1]);
        var after = (await rig.Store.GetPromptAsync(rig.Tenant, site, prompt))!;
        await Task.Delay(1100);
        var one = await rig.Service.CollectAddedTargetsAsync(rig.Tenant, site, before, after);
        Assert.Equal((InstantCollectionStatus.Started, 1, 0, 10m, null, null), Figures(one));
        Assert.Null(one!.RunId);
        Assert.Null(await rig.Service.CollectAddedTargetsAsync(rig.Tenant, site, after, before));
        var chatGpt = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US", "{}"));
        await ScopeAsync(cs, rig.Tenant, site, prompt, chatGpt);
        var foreign = await rig.Service.CollectAddedTargetsAsync(rig.Tenant, site, after, (await rig.Store.GetPromptAsync(rig.Tenant, site, prompt))!);
        Assert.Equal((InstantCollectionStatus.Started, 1, 0, 10m, null, null), Figures(foreign));
        Assert.NotNull(foreign!.RunId);
    });

    // ---- Coverage in a regular slot ----

    // The primary channel changed after the pairs were queued: the round of the same cycle queues neither again.
    [AppChannelMySqlFact]
    public Task ARegularSlotLeavesPairsQueuedOnTheOtherChannel() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.EveryThreeDays, 1, "doubao", "qwen");
        Assert.Equal("doubao:app:primary:web:- qwen:web:primary:app:-", await RoutesAsync(rig, (await RunSlotAsync(rig, plan, 3)).RunId!.Value));
        // Queued by an instant slot on the day of the next round, which its cycle takes over.
        await ShapeTaskAsync(rig, "2000-01-06 00:00:03", "2000-01-09 11:31:00");
        await ExecAsync(cs, """
            INSERT INTO platform_collection_routes VALUES ('doubao', 2, 'web', 'app', FALSE, NULL, '2000-01-06 01:00:00'), ('qwen', 2, 'app', 'web', FALSE, NULL, '2000-01-06 01:00:00');
            """);
        var covered = await RunSlotAsync(rig, plan, 6);
        Assert.Equal(("skipped", "MONITORING_ALREADY_COLLECTED"), (covered.Status, covered.SkipCode));
        Assert.Equal("doubao:web:primary:app:- qwen:app:primary:web:-", await RoutesAsync(rig, (await RunSlotAsync(rig, plan, 9)).RunId!.Value));
    });
}
