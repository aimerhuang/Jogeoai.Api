using System.Globalization;
using Jogeoai.Domain;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>国内平台计划积分的反例：并发判断同一轮、重放同一时隙、部分采集后未采到的全额退回、即时与常规时隙同时待处理、同一团队的两个品牌、不能在国内平台采集的新提问。</summary>
public sealed partial class PlatformCycleSqlTests
{
    private static Task<string> LedgerAsync(Rig rig) => RowAsync(rig.Cs, """
        SELECT CONCAT_WS('|', (SELECT COALESCE(SUM(amount), 0) FROM credit_ledger WHERE tenant_id = a.tenant_id AND entry_type = 'reserve'),
               (SELECT COALESCE(SUM(amount), 0) FROM credit_ledger WHERE tenant_id = a.tenant_id AND entry_type = 'release'),
               (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id AND status = 'held'))
        FROM credit_accounts a WHERE a.tenant_id = UUID_TO_BIN(@tenant);
        """, ("@tenant", rig.Tenant.ToString()));

    [AppChannelMySqlFact]
    public Task TwoWorkersOnBothSlotsOfARoundRunBothOrNeither() => ConvertedAsync(async (cs, seedTenant) =>
    {
        for (var i = 0; i < 6; i++)
        {
            var (available, runs) = i % 2 == 0 ? (40m, true) : (39m, false);
            var rig = Build(cs, await seedTenant());
            var (_, main, domestic) = await MixedBrandAsync(rig, "doubao");
            await SetCreditsAsync(rig, available);
            await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-03 04:01:00' WHERE id IN (UUID_TO_BIN(@a), UUID_TO_BIN(@b));",
                ("@a", main.ToString()), ("@b", domestic.ToString()));
            Assert.Equal(2, await rig.Schedules.MaterializeDueSlotsAsync(new(2000, 1, 3, 4, 2, 0, TimeSpan.Zero), 2));
            var slots = new[] { (await PendingAsync(rig, main))!, (await PendingAsync(rig, domestic))! };
            // Each slot is offered twice: a second Worker with the same stale list must not run it again.
            await Task.WhenAll(slots.Concat(slots).Select(slot => Task.Run(() => rig.Schedules.ProcessSlotAsync(slot, rig.Runs))));
            foreach (var slot in slots) Assert.False(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
            var expected = runs ? "completed" : "skipped";
            Assert.Equal((expected, expected), ((await SlotAsync(rig, slots[0].Id)).Status, (await SlotAsync(rig, slots[1].Id)).Status));
            // On top of the 20 held by the first foreign run of the start.
            Assert.Equal(runs ? "0.000|60.000" : "39.000|20.000", await CreditsAsync(rig));
            Assert.Equal(runs ? "-60.000|0.000|6" : "-20.000|0.000|2", await LedgerAsync(rig));
        }
    });

    [AppChannelMySqlFact]
    public Task APartialInstantSlotAheadOfAShortRoundGivesEverythingBack() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 5, "doubao", "qwen");
        await SetCreditsAsync(rig, 75m);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        // An instant slot and the regular slot of the same day are both waiting: 7 of 10 first, then the round with 5 credits left for its 3.
        await ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
            SELECT UUID_TO_BIN(UUID()), id, @instant, selection_snapshot, NULL, 0, '2000-01-01', 'pending' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
            SELECT UUID_TO_BIN(UUID()), id, @round, selection_snapshot, NULL, 0, '2000-01-02', 'pending' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@plan", plan.ToString()), ("@instant", today + "T000001"), ("@round", today + "T1201"));
        var waiting = (await rig.Schedules.GetPendingSlotsAsync(100)).Where(slot => slot.ScheduleId == plan).ToArray();
        Assert.Equal([today + "T000001", today + "T1201"], waiting.Select(slot => slot.LocalSlotKey));
        Assert.True(await rig.Schedules.ProcessSlotAsync(waiting[0], rig.Runs));
        var instant = await SlotAsync(rig, waiting[0].Id);
        Assert.Equal(("CREDIT_PARTIAL", "已按可用积分采集 7 条，其余 3 条积分不足。"), (instant.SkipCode, instant.SkipMessage));
        Assert.False(await rig.Schedules.ProcessSlotAsync(waiting[1], rig.Runs));
        var round = await SlotAsync(rig, waiting[1].Id);
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT", "国内平台本次预计需要 30 积分，当前可用 5 积分，本时隙未提交，也未预留积分。"), (round.Status, round.SkipCode, round.SkipMessage));
        Assert.Equal("5.000|70.000", await CreditsAsync(rig));

        // None of the seven is collected: every credit comes back, once.
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);", ("@run", instant.RunId!.Value.ToString()));
        await rig.App.ExpireOverdueTasksAsync();
        await rig.App.ExpireOverdueTasksAsync();
        Assert.Equal("75.000|0.000", await CreditsAsync(rig));
        Assert.Equal("-70.000|70.000|0", await LedgerAsync(rig));
        Assert.Equal("released|0.000|70.000", await RowAsync(cs, "SELECT status, held_credits, released_credits FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", instant.RunId.Value.ToString())));
    });

    // Two brands of one team, a round of 40 each, 60 credits: the second brand's round is skipped as a whole.
    [AppChannelMySqlFact]
    public Task TheRoundsOfTwoBrandsAreNotInterleaved() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (a, b) = (await MixedBrandAsync(rig, "doubao"), await MixedBrandAsync(rig, "doubao"));
        await SetCreditsAsync(rig, 60m);
        var made = new[] { a.Main, b.Main, a.Domestic, b.Domestic };
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-03 04:01:00' WHERE id IN (UUID_TO_BIN(@a), UUID_TO_BIN(@b), UUID_TO_BIN(@c), UUID_TO_BIN(@d));",
            ("@a", a.Main.ToString()), ("@b", b.Main.ToString()), ("@c", a.Domestic.ToString()), ("@d", b.Domestic.ToString()));
        Assert.Equal(4, await rig.Schedules.MaterializeDueSlotsAsync(new(2000, 1, 3, 4, 2, 0, TimeSpan.Zero), 4));
        // One pass gives every slot the same creation time, so their order is random; the worst one here.
        for (var i = 0; i < made.Length; i++)
            await ExecAsync(cs, "UPDATE schedule_slots SET created_at = created_at + INTERVAL @i MICROSECOND WHERE schedule_id = UUID_TO_BIN(@id) AND status = 'pending';", ("@id", made[i].ToString()), ("@i", i));
        var slots = (await rig.Schedules.GetPendingSlotsAsync(100)).Where(slot => made.Contains(slot.ScheduleId)).ToArray();
        Assert.Equal([a.Main, a.Domestic, b.Main, b.Domestic], slots.Select(slot => slot.ScheduleId));
        foreach (var slot in slots) await rig.Schedules.ProcessSlotAsync(slot, rig.Runs);
        var states = new List<string>();
        foreach (var slot in slots) states.Add((await SlotAsync(rig, slot.Id)).Status);
        Assert.Equal(["completed", "completed", "skipped", "skipped"], states);
        Assert.Equal("20.000", (await CreditsAsync(rig)).Split('|')[0]);
    });

    // PRD 3.2: a new prompt the domestic platforms cannot take is not reported as collected because the brand's other prompts are.
    [AppChannelMySqlFact]
    public Task ANewPromptTheDomesticPlatformsCannotTakeIsReportedAsSuch() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
        Assert.NotNull(await InstantAsync(rig, site, plan));
        await Task.Delay(1100);
        var added = await SeedPromptAsync(cs, site, new string('长', AppPromptRules.MaxLength + 1), 8);
        var view = (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]))!;
        Assert.Equal((InstantCollectionStatus.Skipped, "MONITORING_SELECTION_EMPTY", "提问不符合国内平台的采集规则，未在国内平台采集。"), (view.Status, view.ReasonCode, view.Message));
        Assert.Equal(InstantCollectionStatus.AlreadyCollected, (await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added, prompts[0]]))!.Status);
    });

    // The slot collects for the whole brand, oldest prompts first; the result of a write only speaks of its own prompts.
    [AppChannelMySqlFact]
    public Task TheResultOfAWriteCountsItsOwnPromptsOnly() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "此前未采到", follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao", "qwen");
        for (var i = 1; i <= 3; i++) await SeedPromptAsync(cs, site, $"第 {i} 条提问，哪个记账工具好用？", i);
        // The start itself says what it collects and what the balance does not cover (PRD D8, AC13); a start with nothing to collect says nothing.
        await SetCreditsAsync(rig, 25m);
        Assert.Equal((InstantCollectionStatus.Started, 2, 4, 20m, null, 35m), Figures((await rig.Service.EnsureAsync(rig.Tenant, site)).InstantCollection));
        Assert.Null((await rig.Service.GetAsync(rig.Tenant, site)).InstantCollection);
        var plan = await PlanAsync(rig, site);
        Assert.True(await rig.Schedules.ProcessSlotAsync((await PendingAsync(rig, plan))!, rig.Runs));

        // Four pairs of the older prompts are missing. The new prompt has two: with 5 credits it is 15 short of them.
        await Task.Delay(1100);
        await SetCreditsAsync(rig, 5m);
        var added = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 9);
        Assert.Equal((InstantCollectionStatus.Skipped, 0, 2, 20m, "CREDIT_INSUFFICIENT", 15m), Figures(await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added])));
        // 30 credits go to three of the older pairs, none is left for the new prompt.
        await SetCreditsAsync(rig, 30m);
        var behind = await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added]);
        Assert.Equal((InstantCollectionStatus.Skipped, 0, 2, 20m, "CREDIT_INSUFFICIENT", 20m), Figures(behind));
        Assert.Equal("余额不足，未立即采集：可用积分先用于此前未采到的提问，本次还需要 20 积分。", behind!.Message);
        await ParkAsync(rig, site);
        // 55: the four older pairs and one of the two.
        await Task.Delay(1100);
        await SetCreditsAsync(rig, 55m);
        Assert.Equal((InstantCollectionStatus.Started, 1, 1, 10m, null, 5m), Figures(await rig.Service.CollectNewPromptsAsync(rig.Tenant, site, [added])));
        Assert.True(await rig.Schedules.ProcessSlotAsync((await PendingAsync(rig, plan))!, rig.Runs));
        await SetCreditsAsync(rig, 5m);
        await Task.Delay(1100);
        Assert.Null((await rig.Service.GetAsync(rig.Tenant, site)).InstantCollection);
        Assert.Equal((InstantCollectionStatus.Skipped, 0, 1, 10m, "CREDIT_INSUFFICIENT", 5m), Figures((await rig.Service.EnsureAsync(rig.Tenant, site)).InstantCollection));
        await SetCreditsAsync(rig, 10m);
        Assert.Equal("completed", (await InstantAsync(rig, site, plan))!.Status);
        Assert.Null((await rig.Service.EnsureAsync(rig.Tenant, site)).InstantCollection);
    });
}
