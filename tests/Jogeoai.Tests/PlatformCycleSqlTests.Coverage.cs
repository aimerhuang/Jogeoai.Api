using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>国内平台计划的覆盖边界：3天1次、1周1次、跨午夜的即时时隙、并发展开，以及国外计划在转换后不受影响（PRD 4.1、AC3、AC7）。</summary>
public sealed partial class PlatformCycleSqlTests
{
    // The prompts a slot with this key would collect, planned exactly as the instant decision and the expansion plan them.
    private static async Task<int> PlannedCountAsync(Rig rig, Guid site, string key)
    {
        await using var c = new MySqlConnection(rig.Cs);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        var selection = AppMonitoringPlan.Snapshot(await AutomaticMonitoringSelection.Prompts(c, t, rig.Tenant, site, default),
            await AppMonitoringPlan.TargetsAsync(c, t, rig.Tenant, site, default, CycleChannel.Platform));
        var cadences = await AppCollectionStore.CadencesAsync(c, t, rig.Tenant, site, default, CycleChannel.Platform);
        var plan = await AppCollectionStore.PlanPairsAsync(c, t, rig.Tenant, site, selection, AppCycleRules.NominalUtc(key, Shanghai), default,
            AppCollectionStore.CoverBoundFunc(Times, key, Shanghai, cadences, CycleChannel.Platform), channel: CycleChannel.Platform,
            platform: AppCollectionStore.PlatformCycle.For(Times, key, Shanghai, cadences, true));
        return plan.Pairs.Length;
    }

    // Moves the brand's only task to a creation moment and a deadline, both Shanghai local time.
    private static Task ShapeTaskAsync(Rig rig, string created, string deadline) => ExecAsync(rig.Cs, """
        UPDATE collector_tasks SET created_at = CAST(@created AS DATETIME(6)) - INTERVAL 8 HOUR, deadline_at = CAST(@deadline AS DATETIME(6)) - INTERVAL 8 HOUR
        WHERE tenant_id = UUID_TO_BIN(@tenant);
        """, ("@tenant", rig.Tenant.ToString()), ("@created", created), ("@deadline", deadline));

    private static Task SetTaskChannelAsync(Rig rig, string channel) => ExecAsync(rig.Cs, """
        UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
        SET t.channel = IF(@channel = 'app', 'consumer_app', 'consumer_web'), t.required_web_executor = IF(@channel = 'app', NULL, 'web_node'),
            c.provider = IF(@channel = 'app', 'app_collector', 'web_collector')
        WHERE t.tenant_id = UUID_TO_BIN(@tenant);
        """, ("@tenant", rig.Tenant.ToString()), ("@channel", channel));

    [AppChannelMySqlFact]
    public Task ATaskHoldsItsPairToTheEndOfItsPeriodOnEitherChannelAcrossMidnightToo() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        // Anchored on Monday 2000-01-03: rounds on the 3rd, 6th, 9th.
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.EveryThreeDays, 1, "doubao");
        await RunSlotAsync(rig, plan, 3);
        foreach (var channel in new[] { "app", "web" })
        {
            await SetTaskChannelAsync(rig, channel);
            await ShapeTaskAsync(rig, "2000-01-03 12:01:05", "2000-01-06 11:31:00");
            foreach (var key in new[] { "20000103T120110", "20000104T000001", "20000105T235959", "20000106T000001", "20000106T113059" })
                Assert.Equal((channel, key, 0), (channel, key, await PlannedCountAsync(rig, site, key)));
            Assert.Equal(1, await PlannedCountAsync(rig, site, "20000106T1201"));

            // The former App plan's deadline, at the round itself: it still ends with that round.
            await ShapeTaskAsync(rig, "2000-01-03 12:01:05", "2000-01-06 12:01:00");
            Assert.Equal(0, await PlannedCountAsync(rig, site, "20000105T235959"));
            Assert.Equal(1, await PlannedCountAsync(rig, site, "20000106T1201"));

            // An instant slot keyed one second before the midnight of the due day, expanded after it: its task ends before that round.
            await ShapeTaskAsync(rig, "2000-01-06 00:00:03", "2000-01-06 11:31:00");
            Assert.Equal(0, await PlannedCountAsync(rig, site, "20000106T000010"));
            Assert.Equal(1, await PlannedCountAsync(rig, site, "20000106T1201"));
            // Keyed one second after it, the instant slot takes the round of that day over.
            await ShapeTaskAsync(rig, "2000-01-06 00:00:03", "2000-01-09 11:31:00");
            Assert.Equal(0, await PlannedCountAsync(rig, site, "20000106T1201"));
            Assert.Equal(1, await PlannedCountAsync(rig, site, "20000109T1201"));
        }

        // Weekly: the whole week, then again.
        await ExecAsync(cs, "UPDATE site_targets SET frequency = 'weekly' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await ShapeTaskAsync(rig, "2000-01-03 12:01:05", "2000-01-10 11:31:00");
        foreach (var key in new[] { "20000104T000001", "20000109T235959", "20000110T000001" }) Assert.Equal(0, await PlannedCountAsync(rig, site, key));
        Assert.Equal(1, await PlannedCountAsync(rig, site, "20000110T1201"));
        // Raised to daily in the middle of the week: collected at the new frequency at once, once a day.
        await ExecAsync(cs, "UPDATE site_targets SET frequency = 'daily' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        Assert.Equal(1, await PlannedCountAsync(rig, site, "20000105T150000"));
        await ShapeTaskAsync(rig, "2000-01-05 15:00:05", "2000-01-06 11:31:00");
        Assert.Equal(0, await PlannedCountAsync(rig, site, "20000106T000001"));
        Assert.Equal(1, await PlannedCountAsync(rig, site, "20000106T1201"));
    });

    // PRD 4.1 / AC3: a pair collected in the current period stays collected after its frequency is lowered or its platform is turned off and on
    // again, although the task ended under the former cadence. Only what was collected or is still open counts; a pair that was not collected is asked again.
    [AppChannelMySqlFact]
    public Task ACollectedPairIsNotAskedAgainInItsPeriodAfterTheCadenceChanged() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
        await RunSlotAsync(rig, plan, 4);
        Task CadenceAsync(string frequency, string anchor) => ExecAsync(cs, "UPDATE site_targets SET frequency = @frequency, frequency_anchor = @anchor WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.ToString()), ("@frequency", frequency), ("@anchor", anchor));
        Task StatusAsync(string status) => ExecAsync(cs, "UPDATE visibility_checks SET status = @status WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.ToString()), ("@status", status));
        async Task CollectedAsync(int expected, params string[] keys)
        {
            foreach (var key in keys) Assert.Equal((key, expected), (key, await PlannedCountAsync(rig, site, key)));
        }

        foreach (var channel in new[] { "app", "web" })
        {
            await SetTaskChannelAsync(rig, channel);
            // Daily, collected on Tuesday the 4th until 11:31 on the 5th; lowered on Tuesday afternoon.
            await ShapeTaskAsync(rig, "2000-01-04 12:01:05", "2000-01-05 11:31:00");
            await StatusAsync("succeeded");
            await CadenceAsync("weekly", "2000-01-04");
            await CollectedAsync(0, "20000104T150000", "20000105T120105", "20000108T090000", "20000110T235959");
            await CollectedAsync(1, "20000111T1201");
            await CadenceAsync("every_three_days", "2000-01-04");
            await CollectedAsync(0, "20000105T120105", "20000107T113059");
            await CollectedAsync(1, "20000107T1201");
            // Collected at once in the morning of that day: its task took the round of the 4th over.
            await ShapeTaskAsync(rig, "2000-01-04 09:00:00", "2000-01-05 11:31:00");
            await CollectedAsync(0, "20000105T120105");
            // A backfill of the day before, ending with that round: the round still asks.
            await ShapeTaskAsync(rig, "2000-01-04 08:00:00", "2000-01-04 11:31:00");
            await CollectedAsync(1, "20000104T1201", "20000105T120105");

            // Every three days, collected on the 3rd until the 6th; off and on again on the 4th: rounds on the 7th, 10th. (An instant slot on the
            // 7th itself takes that day's round over, as on any due day.)
            await ShapeTaskAsync(rig, "2000-01-03 12:01:05", "2000-01-06 11:31:00");
            await CollectedAsync(0, "20000104T150000", "20000106T120105", "20000106T235959");
            await CollectedAsync(1, "20000107T1201");

            // Not collected: asked again as soon as its task ended. Still open: not asked twice.
            await ShapeTaskAsync(rig, "2000-01-04 12:01:05", "2000-01-05 11:31:00");
            await StatusAsync("cancelled");
            await CollectedAsync(0, "20000105T110000");
            await CollectedAsync(1, "20000105T120105");
            await StatusAsync("running");
            await CollectedAsync(0, "20000105T120105");
            // The other way round the higher frequency applies at once, whatever the longer task still says.
            await StatusAsync("succeeded");
            await ShapeTaskAsync(rig, "2000-01-03 12:01:05", "2000-01-10 11:31:00");
            await CadenceAsync("daily", "2000-01-05");
            await CollectedAsync(1, "20000105T150000");
        }
    });

    // The same through the real saves and the slot that is skipped as not due, which looks for missing pairs right after: a lower frequency saved on
    // the brand, handed out by the team default, and a platform turned off and on again. One question, one charge.
    [AppChannelMySqlFact]
    public Task LoweringTheFrequencyOrReenablingAPlatformNeverChargesTheSamePeriodTwice() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var userId = Guid.NewGuid();
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, userId, new(0, [new("doubao")]));
        foreach (var change in new[] { "lower", "team", "reenable" })
        {
            var site = await SeedBrandAsync(cs, rig.Tenant, change, follows: change == "team", locale: "zh-CN", created: "2026-06-20");
            async Task SaveAsync(bool enabled, MonitoringFrequency frequency) => await rig.Store.PutSitePlatformsAsync(rig.Tenant, site,
                new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion, [new("doubao", enabled, frequency)]));
            var before = change == "reenable" ? MonitoringFrequency.EveryThreeDays : MonitoringFrequency.Daily;
            if (change == "team")
                await rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, site, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion));
            else await SaveAsync(true, before);
            await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
            await rig.Service.EnsureAsync(rig.Tenant, site);
            await ParkAsync(rig, site);
            var plan = await PlanAsync(rig, site);
            Assert.NotNull(await InstantAsync(rig, site, plan));
            await ExecAsync(cs, "UPDATE visibility_checks SET status = 'succeeded' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));

            if (change == "lower") await SaveAsync(true, MonitoringFrequency.Weekly);
            else if (change == "team") await rig.Store.PutTeamPlatformsAsync(rig.Tenant, userId, new(1, [new("doubao", true, MonitoringFrequency.Weekly)]));
            else { await SaveAsync(false, before); await SaveAsync(true, before); }
            await ParkAsync(rig, site);

            // A day later: the platform is anchored to yesterday, its task ended half an hour before a round of one hour ago that it is not due in.
            await Task.Delay(1100); // instant keys are per second
            var round = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddHours(-1), Shanghai);
            var anchor = round.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await ExecAsync(cs, """
                UPDATE site_targets SET frequency_anchor = @anchor WHERE site_id = UUID_TO_BIN(@site);
                UPDATE collection_schedules SET local_time = @time, next_slot_at = @at WHERE id = UUID_TO_BIN(@plan);
                UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
                SET t.created_at = CAST(@created AS DATETIME(6)) - INTERVAL 8 HOUR, t.deadline_at = CAST(@at AS DATETIME(6)) - INTERVAL 30 MINUTE WHERE c.site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString()), ("@plan", plan.ToString()), ("@anchor", anchor),
                ("@created", $"{anchor} {(change == "reenable" ? "00:00:05" : "12:01:05")}"), ("@time", round.ToString("HH:mm", CultureInfo.InvariantCulture)),
                ("@at", round.UtcDateTime.ToString("yyyy-MM-dd HH:mm:00", CultureInfo.InvariantCulture)));
            Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(DateTimeOffset.UtcNow, 1));
            Assert.Equal((change, "MONITORING_NOT_DUE"), (change, await RowAsync(cs, "SELECT skip_code FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND LENGTH(local_slot_key) = 13;", ("@plan", plan.ToString()))));
            await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
            Assert.DoesNotContain(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
            Assert.Equal((change, "1|1"), (change, await RowAsync(cs, """
                SELECT COUNT(*), (SELECT ABS(SUM(l.amount)) = 10 FROM credit_ledger l JOIN monitoring_credit_reservations r ON r.id = l.monitoring_reservation_id
                                  JOIN visibility_runs v ON v.id = r.run_id WHERE v.site_id = UUID_TO_BIN(@site) AND l.entry_type = 'reserve')
                FROM visibility_checks c WHERE c.site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString()))));
        }
    });

    [AppChannelMySqlFact]
    public Task SlotsExpandedAtTheSameTimeQueueEachPairOnce() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 3, "doubao", "qwen");
        // Well before the parked instant slot of the seed, whose key is a second of just now.
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddSeconds(-30), Shanghai).DateTime;
        for (var i = 1; i <= 4; i++)
            await ExecAsync(cs, """
                INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
                SELECT UUID_TO_BIN(UUID()), id, @key, selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'pending' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
                """, ("@plan", plan.ToString()), ("@key", AppCycleRules.InstantSlotKey(local.AddSeconds(-i))));
        // A Worker that finds the brand locked leaves its slot pending and takes it again on its next pass.
        for (var pass = 0; pass < 6; pass++)
            await Task.WhenAll((await rig.Schedules.GetPendingSlotsAsync(100)).Where(slot => slot.ScheduleId == plan)
                .Select(slot => rig.Schedules.ProcessSlotAsync(slot, rig.Runs)));
        Assert.Equal("6|6|1", await RowAsync(cs, """
            SELECT COUNT(*), COUNT(DISTINCT c.prompt_id, c.engine), COUNT(DISTINCT t.run_id)
            FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE c.site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));
        Assert.Equal("completed|1,skipped|3", await RowAsync(cs, """
            SELECT GROUP_CONCAT(CONCAT_WS('|', status, n) ORDER BY status) FROM (SELECT status, COUNT(*) n FROM schedule_slots
              WHERE schedule_id = UUID_TO_BIN(@plan) AND COALESCE(skip_code, '') <> 'TEST_PARKED' GROUP BY status) s;
            """, ("@plan", plan.ToString())));
    });

    // A prompt added within half an hour before a round gets no instant slot; when no platform is due in that round, the slot is skipped
    // while it is made, and the pair must not wait for the platform's next due round.
    [AppChannelMySqlFact]
    public Task APromptAddedJustBeforeARoundWithNothingDueIsCollectedAfterIt() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Weekly, 1, "doubao");
        await Task.Delay(1100); // instant keys are per second
        // A round one hour ago on the plan's own clock, the day after the platform's weekly round.
        var round = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddHours(-1), Shanghai);
        await ExecAsync(cs, """
            UPDATE site_targets SET frequency_anchor = @anchor WHERE site_id = UUID_TO_BIN(@site);
            UPDATE collection_schedules SET local_time = @time, next_slot_at = @at WHERE id = UUID_TO_BIN(@plan);
            """, ("@site", site.ToString()), ("@plan", plan.ToString()), ("@anchor", round.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("@time", round.ToString("HH:mm", CultureInfo.InvariantCulture)),
            ("@at", round.UtcDateTime.ToString("yyyy-MM-dd HH:mm:00", CultureInfo.InvariantCulture)));
        // The regular slot is due: nothing is inserted for the new prompt.
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        Assert.DoesNotContain(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);

        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(DateTimeOffset.UtcNow, 1));
        Assert.Equal("MONITORING_NOT_DUE", await RowAsync(cs, "SELECT skip_code FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND LENGTH(local_slot_key) = 13;", ("@plan", plan.ToString())));
        var pending = Assert.Single(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
        Assert.True(AppCycleRules.IsInstantSlotKey(pending.LocalSlotKey));
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, (await SlotAsync(rig, pending.Id)).RunId!.Value));
    });

    // The main plan never sees a domestic platform target, and the domestic plan never sees a Cloro target.
    [AppChannelMySqlFact]
    public Task AfterTheConversionTheMainPlanCollectsForeignTargetsOnly() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "混选", follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US"));
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        Assert.Equal("jogeoai:auto-prompt-monitoring:domestic:v1|domestic_platform,jogeoai:auto-prompt-monitoring:v1|cloro", await RowAsync(cs, """
            SELECT GROUP_CONCAT(CONCAT_WS('|', name, JSON_UNQUOTE(JSON_EXTRACT(selection_snapshot, '$.targets[0].provider')), IF(JSON_LENGTH(selection_snapshot, '$.targets') = 1, NULL, 'more')) ORDER BY name)
            FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));
        Assert.Equal("chatgpt|cloro", await RowAsync(cs, """
            SELECT GROUP_CONCAT(CONCAT_WS('|', c.engine, c.provider)) FROM visibility_checks c WHERE c.site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));
    });
}
