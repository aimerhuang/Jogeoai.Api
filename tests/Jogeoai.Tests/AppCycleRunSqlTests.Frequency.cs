using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 手机 App 的全部五档频率（11-30-monitoring-unified-frequency）：1天1次 每天 09:11 到期、截止 1 天；1天2次 另有 21:11 的 App 晚间计划、
/// 两个 12 小时周期；3天1次 自锚点起每 3 天；由 1周1次 改为更高频率后旧的长截止任务不再挡住新频率。时隙用 2000 年的日期，锚点为 2000-01-03（周一）。
/// </summary>
public sealed partial class AppCycleRunSqlTests
{
    internal static SiteTargetWrite App(string engine, MonitoringFrequency frequency) => App(engine) with { Frequency = frequency };

    internal static async Task<Guid> SeedAppBrandAsync(Rig rig, string name, params SiteTargetWrite[] targets)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, targets);
        return site;
    }

    // platform | deadline (UTC) of every App task of a run.
    private static async Task<string[]> DeadlinesAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT DISTINCT CONCAT_WS('|', platform_code, DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s'))
                FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY 1;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    internal static async Task<(Guid Id, string Row)?> EveningPlanAsync(string cs, Guid site)
    {
        var rows = await RowsAsync(cs, """
            SELECT BIN_TO_UUID(id), CONCAT_WS('|', cadence, TIME_FORMAT(local_time, '%H:%i'), time_zone, enabled, next_slot_at IS NOT NULL)
            FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;
            """, ("@site", site.ToString()), ("@name", PromptMonitoringIdentity.AppEveningScheduleName));
        return rows.Count == 0 ? null : (Guid.Parse(Assert.Single(rows)[0]!), rows[0][1]!);
    }

    // Materializes and processes the evening plan's 21:11 slot of 2000-01-{day} (13:11 UTC in Asia/Shanghai).
    internal static async Task<SlotRow> RunEveningSlotAsync(Rig rig, Guid evening, int day)
    {
        await ExecAsync(rig.Cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);",
            ("@id", evening.ToString()), ("@at", $"2000-01-{day:00} 13:11:00"));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(day, 13, 12), 1));
        var pending = Assert.Single((await rig.Schedules.GetPendingSlotsAsync(100)).Regular(), slot => slot.ScheduleId == evening);
        Assert.Equal($"200001{day:00}T2111", pending.LocalSlotKey);
        await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
        return await SlotAsync(rig.Cs, evening, pending.LocalSlotKey);
    }

    // A slot skipped at materialization (nothing due): no pending slot is left.
    private static async Task<(string Status, string? SkipCode)> NotDueAsync(Rig rig, Guid plan, int day)
    {
        Assert.Null(await MaterializeAsync(rig, plan, day));
        var slot = await SlotAsync(rig.Cs, plan, $"200001{day:00}T0911");
        return (slot.Status, slot.SkipCode);
    }

    [AppChannelMySqlFact]
    public Task ADailyAppTargetIsDueEveryDayAndItsTasksEndAtTheNextMorningSlot() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "每天", App("doubao", MonitoringFrequency.Daily), App("kimi"));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        // No twice_daily target: no evening plan.
        Assert.Null(await EveningPlanAsync(cs, site));

        // Monday: both due; doubao ends at Tuesday 09:11, kimi (weekly) at next Monday 09:11 as before.
        var monday = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-04 01:11:00", "kimi|2000-01-10 01:11:00"], await DeadlinesAsync(cs, monday.RunId!.Value));
        Assert.Equal($"schedule:{plan:N}:20000103T0911", await RowAsync(cs,
            "SELECT idempotency_key FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", monday.RunId.Value.ToString())));
        // The run audit keeps the latest deadline.
        Assert.Equal(new DateTimeOffset(2000, 1, 10, 1, 11, 0, TimeSpan.Zero), (await RunAuditAsync(cs, monday.RunId.Value)).GetProperty("deadlineAt").GetDateTimeOffset());

        // Tuesday and Wednesday: only doubao, each with a one-day cycle (the previous one ended exactly at this slot).
        var tuesday = await RunSlotAsync(rig, plan, 4);
        Assert.Equal(["doubao|2000-01-05 01:11:00"], await DeadlinesAsync(cs, tuesday.RunId!.Value));
        var wednesday = await RunSlotAsync(rig, plan, 5);
        Assert.Equal(["doubao|2000-01-06 01:11:00"], await DeadlinesAsync(cs, wednesday.RunId!.Value));
        Assert.Equal(Footprint(3, 4), await FootprintAsync(cs, rig.Tenant));
    });

    [AppChannelMySqlFact]
    public Task ATwiceDailyAppTargetGetsTheEveningPlanAndTwoTwelveHourCycles() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "每天两次", App("doubao", MonitoringFrequency.TwiceDaily), App("kimi", MonitoringFrequency.Daily));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var zone = await RowAsync(cs, "SELECT time_zone FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));

        // Starting monitoring created the App evening plan next to the App plan: daily at 21:11, same zone, enabled.
        var evening = await EveningPlanAsync(cs, site);
        Assert.NotNull(evening);
        Assert.Equal($"daily|21:11|{zone}|1|1", evening.Value.Row);
        // Its snapshot only holds the twice_daily target.
        Assert.Equal("doubao|1", await RowAsync(cs, """
            SELECT JSON_UNQUOTE(JSON_EXTRACT(selection_snapshot, '$.targets[0].engine')), JSON_LENGTH(selection_snapshot, '$.targets')
            FROM collection_schedules WHERE id = UUID_TO_BIN(@id);
            """, ("@id", evening.Value.Id.ToString())));

        // Monday 09:11: doubao ends at 21:11 the same day, kimi (daily) the next morning.
        var morning = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-03 13:11:00", "kimi|2000-01-04 01:11:00"], await DeadlinesAsync(cs, morning.RunId!.Value));
        // Monday 21:11: only doubao, until Tuesday 09:11; the run belongs to the evening plan.
        var night = await RunEveningSlotAsync(rig, evening.Value.Id, 3);
        Assert.Equal("completed", night.Status);
        Assert.Equal(["doubao|2000-01-04 01:11:00"], await DeadlinesAsync(cs, night.RunId!.Value));
        Assert.Equal($"schedule:{evening.Value.Id:N}|schedule:{evening.Value.Id:N}:20000103T2111", await RowAsync(cs,
            "SELECT requested_by, idempotency_key FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", night.RunId.Value.ToString())));
        // Tuesday 09:11: both again (the evening cycle ended exactly at this slot).
        var tuesday = await RunSlotAsync(rig, plan, 4);
        Assert.Equal(["doubao|2000-01-04 13:11:00", "kimi|2000-01-05 01:11:00"], await DeadlinesAsync(cs, tuesday.RunId!.Value));

        // Lowering doubao to daily disables the evening plan (kept, not deleted); raising it again re-enables it.
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily), App("kimi", MonitoringFrequency.Daily));
        Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.TwiceDaily), App("kimi", MonitoringFrequency.Daily));
        Assert.Equal($"daily|21:11|{zone}|1|1", (await EveningPlanAsync(cs, site))!.Value.Row);
        Assert.Equal(evening.Value.Id, (await EveningPlanAsync(cs, site))!.Value.Id);
        // The evening plan is not editable through the schedules API: its switch follows the App plan, other fields are fixed.
        var version = int.Parse(await RowAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
            ("@id", evening.Value.Id.ToString())), System.Globalization.CultureInfo.InvariantCulture);
        var follows = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new UpdateCollectionScheduleCommand(rig.Tenant, site, evening.Value.Id, version, Enabled: false)));
        Assert.Equal(("APP_SCHEDULE_FOLLOWS_MAIN", 409), Code(follows));
        var fixedTime = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new UpdateCollectionScheduleCommand(rig.Tenant, site, evening.Value.Id, version, LocalTime: "20:00")));
        Assert.Equal(("INVALID_SCHEDULE", 400), Code(fixedTime));
        Assert.Equal($"daily|21:11|{zone}|1|1", (await EveningPlanAsync(cs, site))!.Value.Row);
        // Pausing the App plan (main plan paused) pauses the evening plan with it.
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL WHERE site_id = UUID_TO_BIN(@site) AND name = @name;",
            ("@site", site.ToString()), ("@name", PromptMonitoringIdentity.AppScheduleName));
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
    });

    // An instant slot of a twice_daily target before 09:11 covers that day's 09:11 slot and runs to that day's 21:11, which
    // collects as usual (not to the next morning, which would collect the 09:11 slot again and skip the evening). The status
    // query puts the instant run into the 09:11 cycle. Driven on tomorrow's date: an instant slot never queues tasks that are
    // already past their deadline.
    [AppChannelMySqlFact]
    public Task AnEarlyTwiceDailyInstantSlotCoversTheMorningSlotAndLeavesTheEveningSlot() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "早间即时", App("doubao", MonitoringFrequency.TwiceDaily), App("kimi", MonitoringFrequency.Daily));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var evening = (await EveningPlanAsync(cs, site))!.Value.Id;
        var day = PlanToday().AddDays(1);
        DateTimeOffset Local(DateOnly date, TimeOnly time) => AppCycleRules.LocalToUtc(date.ToDateTime(time), Shanghai);
        var eveningAt = Local(day, AppCycleRules.EveningSlotTime);
        // Keep the evening plan out of the morning materialization below.
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);",
            ("@id", evening.ToString()), ("@at", Sql(eveningAt)));

        // The pending instant slot of starting monitoring, moved to 08:00 local tomorrow.
        var instantKey = AppCycleRules.InstantSlotKey(day.ToDateTime(new TimeOnly(8, 0)));
        await ExecAsync(cs, "UPDATE schedule_slots SET local_slot_key = @key WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';",
            ("@key", instantKey), ("@plan", plan.ToString()));
        var instantRun = await ProcessInstantAsync(rig, plan);
        // The slot is simulated tomorrow at 08:00 but processed now: give its tasks the creation time they would have had, since
        // coverage only counts tasks created in the current cycle (12-02-app-not-sent-retry-and-coverage R3).
        await ExecAsync(cs, "UPDATE collector_tasks SET created_at = @at WHERE run_id = UUID_TO_BIN(@run);",
            ("@at", Sql(Local(day, new TimeOnly(8, 0)))), ("@run", instantRun.ToString()));
        // doubao (twice_daily) ends at 21:11 the same day; kimi (daily) the next morning, as before.
        Assert.Equal([$"doubao|{Sql(eveningAt)}", $"kimi|{Sql(Local(day.AddDays(1), AppCycleRules.MorningSlotTime))}"],
            await DeadlinesAsync(cs, instantRun));
        // A follow-up instant slot the reconcile may add at the real current time is not part of this case.
        await ParkSlotsAsync(cs, site);

        // At 08:30 local the instant run is the current cycle of both targets: from 08:00 to the target's deadline.
        var status = new AppCollectionStatusQuery(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant));
        var early = await status.GetAsync(rig.Tenant, site, Local(day, new TimeOnly(8, 30)), default);
        var (doubao, kimi) = (early.Targets[0], early.Targets[1]);
        Assert.Equal((Local(day, new TimeOnly(8, 0)), eveningAt, true, 1),
            (doubao.CurrentCycle!.StartsAt, doubao.CurrentCycle.EndsAt, doubao.CurrentCycle.RunCreated, doubao.CurrentCycle.Planned));
        Assert.Equal((Local(day, new TimeOnly(8, 0)), Local(day.AddDays(1), AppCycleRules.MorningSlotTime), true, 1),
            (kimi.CurrentCycle!.StartsAt, kimi.CurrentCycle.EndsAt, kimi.CurrentCycle.RunCreated, kimi.CurrentCycle.Planned));

        // 09:11: both pairs are covered by the instant run.
        Assert.Equal($"{AppCycleCalendar.SlotKey(day)}|skipped|{AutomaticMonitoringSelection.AlreadyCollectedCode}|-",
            await RegularSlotAsync(rig, plan, day));
        // 21:11: the instant cycle ended exactly there, so doubao collects again, until the next morning.
        await ParkSlotsAsync(cs, site);
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(eveningAt.AddMinutes(1), 1));
        var pending = Assert.Single((await rig.Schedules.GetPendingSlotsAsync(100)).Regular(), slot => slot.ScheduleId == evening);
        Assert.Equal(AppCycleCalendar.SlotKey(day)[..9] + "2111", pending.LocalSlotKey);
        await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
        var night = await SlotAsync(cs, evening, pending.LocalSlotKey);
        Assert.Equal("completed", night.Status);
        Assert.Equal([$"doubao|{Sql(Local(day.AddDays(1), AppCycleRules.MorningSlotTime))}"], await DeadlinesAsync(cs, night.RunId!.Value));
    });

    // An App-only brand pauses through the App plan's own flag (schedules PATCH). Nothing reconciles such a brand soon, so the
    // pause reaches the App evening plan in the same transaction: no 21:11 slot keeps collecting while the brand is paused.
    [AppChannelMySqlFact]
    public Task PausingAnAppOnlyBrandsAppPlanPausesItsEveningPlan() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "暂停晚间", App("doubao", MonitoringFrequency.TwiceDaily));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var zone = await RowAsync(cs, "SELECT time_zone FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        var evening = (await EveningPlanAsync(cs, site))!.Value;
        Assert.Equal($"daily|21:11|{zone}|1|1", evening.Row);
        int Version(string value) => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        async Task<int> VersionOfAsync(Guid id) => Version(await RowAsync(cs,
            "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", id.ToString())));

        await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, plan, await VersionOfAsync(plan), Enabled: false));
        Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
        // A reconcile keeps it paused; resuming the App plan and the next reconcile bring it back.
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
        await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, plan, await VersionOfAsync(plan), Enabled: true));
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        Assert.Equal($"daily|21:11|{zone}|1|1", (await EveningPlanAsync(cs, site))!.Value.Row);
        Assert.Equal(evening.Id, (await EveningPlanAsync(cs, site))!.Value.Id);
    });

    [AppChannelMySqlFact]
    public Task AnEveryThreeDaysAppTargetIsDueEveryThirdDayFromItsAnchor() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "三天一次", App("doubao", MonitoringFrequency.EveryThreeDays));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);

        var first = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-06 01:11:00"], await DeadlinesAsync(cs, first.RunId!.Value));
        foreach (var day in new[] { 4, 5 })
        {
            Assert.Equal(("skipped", AutomaticMonitoringSelection.NotDueCode), await NotDueAsync(rig, plan, day));
        }
        var second = await RunSlotAsync(rig, plan, 6);
        Assert.Equal(["doubao|2000-01-09 01:11:00"], await DeadlinesAsync(cs, second.RunId!.Value));
        Assert.Equal(Footprint(2, 2), await FootprintAsync(cs, rig.Tenant));
    });

    // Q3: raising weekly → daily applies at once. The task queued under weekly ends a week later; the daily slot the next day
    // does not count it as covering the pair (it ends after the daily deadline), so the pair is queued again.
    [AppChannelMySqlFact]
    public Task RaisingWeeklyToDailyIsNotHeldBackByTheWeeklyTask() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "调高频率", App("doubao"));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var weekly = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-10 01:11:00"], await DeadlinesAsync(cs, weekly.RunId!.Value));
        // Before the change Tuesday is simply not due.
        Assert.Equal(("skipped", AutomaticMonitoringSelection.NotDueCode), await NotDueAsync(rig, plan, 4));

        // daily is not an anchored frequency: the anchor stays 2000-01-03.
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        Assert.Equal("2000-01-03", await RowAsync(cs,
            "SELECT DATE_FORMAT(frequency_anchor, '%Y-%m-%d') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';",
            ("@site", site.ToString())));
        var daily = await RunSlotAsync(rig, plan, 5);
        Assert.Equal("completed", daily.Status);
        Assert.Equal(["doubao|2000-01-06 01:11:00"], await DeadlinesAsync(cs, daily.RunId!.Value));

        // Lowering back to weekly re-anchors to today (the real date): the year-2000 slots are before it and never due again.
        await rig.PutAsync(site, App("doubao"));
        Assert.Equal(("skipped", AutomaticMonitoringSelection.NotDueCode), await NotDueAsync(rig, plan, 10));
    });

    // 12-02-app-not-sent-retry-and-coverage R3, the 12-02 case: the weekly task queued Monday ends next Monday 09:11, which is
    // exactly the deadline the daily slot of Sunday gives. It was still counted as covering Sunday (deadline after the slot and
    // not after the bound), so the whole day was skipped as MONITORING_ALREADY_COLLECTED. A task created before the current
    // cycle (two daily periods before the bound) no longer counts.
    [AppChannelMySqlFact]
    public Task AnOldWeeklyTaskEndingExactlyAtTheDailyBoundDoesNotCoverTheDay() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "旧周任务", App("doubao"));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var weekly = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-10 01:11:00"], await DeadlinesAsync(cs, weekly.RunId!.Value));
        // The weekly task was queued at its own slot (the test runs at the real date, so give it the slot's time).
        await ExecAsync(cs, "UPDATE collector_tasks SET created_at = '2000-01-03 01:11:00' WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", weekly.RunId.Value.ToString()));

        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        // Sunday 2000-01-09 09:11: its daily deadline is Monday 2000-01-10 09:11, the weekly task's deadline.
        var sunday = await RunSlotAsync(rig, plan, 9);
        Assert.Equal("completed", sunday.Status);
        Assert.Equal(["doubao|2000-01-10 01:11:00"], await DeadlinesAsync(cs, sunday.RunId!.Value));
    });
}
