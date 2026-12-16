using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 手机 App 的三档频率（11-30-monitoring-unified-frequency；12-16-monitoring-three-rounds 起每天只有一轮）：1天1次 每天到期、截止 1 天；
/// 3天1次 自锚点起每 3 天；由 1周1次 改为更高频率后旧的长截止任务不再挡住新频率。旧的 1天2次 存量与 App 晚间计划：对账与 Worker 领取时停用，
/// 停用前已物化的晚间时隙按 App 路径收尾。时隙用 2000 年的日期，锚点为 2000-01-03（周一）。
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

    // A slot skipped at materialization (nothing due): no pending slot is left.
    private static async Task<(string Status, string? SkipCode)> NotDueAsync(Rig rig, Guid plan, int day)
    {
        Assert.Null(await MaterializeAsync(rig, plan, day));
        var slot = await SlotAsync(rig.Cs, plan, $"200001{day:00}T1201");
        return (slot.Status, slot.SkipCode);
    }

    [AppChannelMySqlFact]
    public Task ADailyAppTargetIsDueEveryDayAndItsTasksEndAtTheNextMorningSlot() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "每天", App("doubao", MonitoringFrequency.Daily), App("kimi"));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        // The retired App evening plan is never created.
        Assert.Null(await EveningPlanAsync(cs, site));

        // Monday: both due; doubao ends at Tuesday 09:11, kimi (weekly) at next Monday 09:11 as before.
        var monday = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-04 04:01:00", "kimi|2000-01-10 04:01:00"], await DeadlinesAsync(cs, monday.RunId!.Value));
        Assert.Equal($"schedule:{plan:N}:20000103T1201", await RowAsync(cs,
            "SELECT idempotency_key FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", monday.RunId.Value.ToString())));
        // The run audit keeps the latest deadline.
        Assert.Equal(new DateTimeOffset(2000, 1, 10, 4, 1, 0, TimeSpan.Zero), (await RunAuditAsync(cs, monday.RunId.Value)).GetProperty("deadlineAt").GetDateTimeOffset());

        // Tuesday and Wednesday: only doubao, each with a one-day cycle (the previous one ended exactly at this slot).
        var tuesday = await RunSlotAsync(rig, plan, 4);
        Assert.Equal(["doubao|2000-01-05 04:01:00"], await DeadlinesAsync(cs, tuesday.RunId!.Value));
        var wednesday = await RunSlotAsync(rig, plan, 5);
        Assert.Equal(["doubao|2000-01-06 04:01:00"], await DeadlinesAsync(cs, wednesday.RunId!.Value));
        Assert.Equal(Footprint(3, 4), await FootprintAsync(cs, rig.Tenant));
    });

    // 12-16-monitoring-three-rounds on a database before 088 (simulated by the 088 rollback): a twice_daily App target reads as
    // daily (one App slot a day, tasks ending at the next day's round); an enabled App evening plan is disabled by the App
    // reconcile and by the Worker claim, never re-enabled, and cannot be edited. An evening slot materialized before the retirement
    // still ends on the App path while its plan row is enabled; once disabled, a leftover slot is skipped as SCHEDULE_DISABLED.
    [AppChannelMySqlFact]
    public Task LegacyTwiceDailyAppStockReadsAsDailyAndTheEveningPlanIsRetired() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "旧 1天2次", App("doubao", MonitoringFrequency.Daily), App("kimi", MonitoringFrequency.Daily));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);
        var zone = await RowAsync(cs, "SELECT time_zone FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        Assert.Null(await EveningPlanAsync(cs, site));
        await ParkSlotsAsync(cs, site);
        await MonitoringFrequencyMigrationSqlTests.RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback088);
        try
        {
            await ExecAsync(cs, "UPDATE site_targets SET frequency = 'twice_daily' WHERE site_id = UUID_TO_BIN(@site) AND engine = 'doubao';",
                ("@site", site.ToString()));
            // An evening plan as the old code made it, enabled and due on Monday 21:11.
            var evening = Guid.NewGuid();
            await ExecAsync(cs, """
                INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                    selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
                SELECT UUID_TO_BIN(@id), tenant_id, site_id, @name, 'daily', NULL, '21:11', time_zone, selection_snapshot, TRUE,
                    '2000-01-03 13:11:00', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
                """, ("@id", evening.ToString()), ("@name", PromptMonitoringIdentity.AppEveningScheduleName), ("@plan", plan.ToString()));

            // The App reconcile retires it.
            await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
            Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);

            // Still enabled and due when the Worker claims it: disabled, no slot.
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled = TRUE, next_slot_at = '2000-01-03 13:11:00' WHERE id = UUID_TO_BIN(@id);",
                ("@id", evening.ToString()));
            Assert.Equal(0, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 13, 12), 1));
            Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
            Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@id);", ("@id", evening.ToString())));
            // Not editable through the schedules API.
            var version = int.Parse(await RowAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
                ("@id", evening.ToString())), System.Globalization.CultureInfo.InvariantCulture);
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
                new UpdateCollectionScheduleCommand(rig.Tenant, site, evening, version, Enabled: true)));
            Assert.Equal(("INVALID_SCHEDULE", 400), Code(refused));

            // Monday: the twice_daily target is due once, as daily; both tasks end at Tuesday's round.
            var monday = await RunSlotAsync(rig, plan, 3);
            Assert.Equal(["doubao|2000-01-04 04:01:00", "kimi|2000-01-04 04:01:00"], await DeadlinesAsync(cs, monday.RunId!.Value));

            // A leftover evening slot (Tuesday 21:11) made by the old Worker while the row was still enabled: the App path, no API run.
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled = TRUE, next_slot_at = '2099-01-01' WHERE id = UUID_TO_BIN(@id);",
                ("@id", evening.ToString()));
            var leftover = await InsertLeftoverSlotAsync(cs, evening, plan, "20000104T2111");
            await rig.Schedules.ProcessSlotAsync(Assert.Single((await rig.Schedules.GetPendingSlotsAsync(100)).Regular(), slot => slot.Id == leftover), rig.Runs);
            var processed = await SlotAsync(cs, evening, "20000104T2111");
            Assert.Equal("completed", processed.Status);
            // Its tasks end at the next due round of each target (daily: Wednesday's round), on the App channel.
            Assert.Equal(["doubao|2000-01-05 04:01:00", "kimi|2000-01-05 04:01:00"], await DeadlinesAsync(cs, processed.RunId!.Value));
            // The reconcile after the App slot retired the evening plan again; a further leftover slot is skipped as SCHEDULE_DISABLED.
            Assert.Equal($"daily|21:11|{zone}|0|0", (await EveningPlanAsync(cs, site))!.Value.Row);
            var skippedId = await InsertLeftoverSlotAsync(cs, evening, plan, "20000105T2111");
            await rig.Schedules.ProcessSlotAsync(Assert.Single((await rig.Schedules.GetPendingSlotsAsync(100)).Regular(), slot => slot.Id == skippedId), rig.Runs);
            var skipped = await SlotAsync(cs, evening, "20000105T2111");
            Assert.Equal(("skipped", "SCHEDULE_DISABLED", (Guid?)null), (skipped.Status, skipped.SkipCode, skipped.RunId));
        }
        finally
        {
            await ParkSlotsAsync(cs, site);
            await MonitoringFrequencyMigrationSqlTests.RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
        }
        Assert.Equal("daily", await RowAsync(cs, "SELECT frequency FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND engine = 'doubao';",
            ("@site", site.ToString())));
    });

    // A pending regular slot of the evening plan with the App plan's snapshot, as the old Worker would have left it.
    private static async Task<Guid> InsertLeftoverSlotAsync(string cs, Guid evening, Guid plan, string key)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
            SELECT UUID_TO_BIN(@id), UUID_TO_BIN(@evening), @key, selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'pending'
            FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@id", id.ToString()), ("@evening", evening.ToString()), ("@key", key), ("@plan", plan.ToString()));
        return id;
    }

    [AppChannelMySqlFact]
    public Task AnEveryThreeDaysAppTargetIsDueEveryThirdDayFromItsAnchor() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, "三天一次", App("doubao", MonitoringFrequency.EveryThreeDays));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = await StartAsync(rig, site);

        var first = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(["doubao|2000-01-06 04:01:00"], await DeadlinesAsync(cs, first.RunId!.Value));
        foreach (var day in new[] { 4, 5 })
        {
            Assert.Equal(("skipped", AutomaticMonitoringSelection.NotDueCode), await NotDueAsync(rig, plan, day));
        }
        var second = await RunSlotAsync(rig, plan, 6);
        Assert.Equal(["doubao|2000-01-09 04:01:00"], await DeadlinesAsync(cs, second.RunId!.Value));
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
        Assert.Equal(["doubao|2000-01-10 04:01:00"], await DeadlinesAsync(cs, weekly.RunId!.Value));
        // Before the change Tuesday is simply not due.
        Assert.Equal(("skipped", AutomaticMonitoringSelection.NotDueCode), await NotDueAsync(rig, plan, 4));

        // daily is not an anchored frequency: the anchor stays 2000-01-03.
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        Assert.Equal("2000-01-03", await RowAsync(cs,
            "SELECT DATE_FORMAT(frequency_anchor, '%Y-%m-%d') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';",
            ("@site", site.ToString())));
        var daily = await RunSlotAsync(rig, plan, 5);
        Assert.Equal("completed", daily.Status);
        Assert.Equal(["doubao|2000-01-06 04:01:00"], await DeadlinesAsync(cs, daily.RunId!.Value));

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
        Assert.Equal(["doubao|2000-01-10 04:01:00"], await DeadlinesAsync(cs, weekly.RunId!.Value));
        // The weekly task was queued at its own slot (the test runs at the real date, so give it the slot's time).
        await ExecAsync(cs, "UPDATE collector_tasks SET created_at = '2000-01-03 04:01:00' WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", weekly.RunId.Value.ToString()));

        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        // Sunday 2000-01-09 09:11: its daily deadline is Monday 2000-01-10 09:11, the weekly task's deadline.
        var sunday = await RunSlotAsync(rig, plan, 9);
        Assert.Equal("completed", sunday.Status);
        Assert.Equal(["doubao|2000-01-10 04:01:00"], await DeadlinesAsync(cs, sunday.RunId!.Value));
    });
}
