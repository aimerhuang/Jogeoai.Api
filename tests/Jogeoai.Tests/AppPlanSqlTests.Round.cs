using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 12:01 轮次（Trellis 12-14-monitoring-round-1201）：每日监控主计划与 App 计划在 12:01 同时到期，两个渠道这一轮的积分合并判断。
/// 余额够两个渠道：两个时隙都完成，App 运行在时隙执行时就整轮预留（每条检测一个 held 计费项、一条 reserve 流水）；
/// 余额只够一个渠道：两个时隙都 skipped / CREDIT_INSUFFICIENT，余额与预留不变，与执行顺序无关。
/// 未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// </summary>
public sealed partial class AppPlanSqlTests
{
    // A brand with ChatGPT (main plan) and doubao (App plan), two prompts: the 2000-01-03 12:01 round costs 20 + 20 credits.
    // Monitoring starts with the main plan's first run (20 credits). Returns the two pending slots of the round.
    private static async Task<(Rig Rig, Guid Main, Guid App, PendingCollectionSlot MainSlot, PendingCollectionSlot AppSlot)> RoundAsync(
        string cs, Guid tenant, string name)
    {
        var rig = Build(cs, tenant);
        var site = await SeedBrandAsync(cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-11");
        await rig.PutAsync(site, ChatGpt, App("doubao"));
        await SeedPromptsAsync(cs, site, 2);
        var started = await rig.Service.EnsureAsync(rig.Tenant, site);
        var (main, app) = (started.Schedule!.Id, started.AppSchedule!.Id);
        Assert.Equal(("12:01", "12:01"), (started.Schedule.LocalTime, (await PlansAsync(cs, site))[AppName].LocalTime));
        await ExecAsync(cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await AnchorAsync(cs, site, "doubao", "2000-01-03");
        await DueAtAsync(cs, main, "2000-01-03 04:01:00");
        await DueAtAsync(cs, app, "2000-01-03 04:01:00");
        Assert.Equal(2, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 4, 2), 10));
        var pending = (await rig.Schedules.GetPendingSlotsAsync(100)).Regular();
        return (rig, main, app, pending.Single(slot => slot.ScheduleId == main), pending.Single(slot => slot.ScheduleId == app));
    }

    private static Task SetAvailableAsync(string cs, Guid tenant, decimal available)
        => ExecAsync(cs, "UPDATE credit_accounts SET available_credits = @available WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString()), ("@available", available));

    // Enough for both channels: both slots complete. The App cycle is reserved as a whole when its slot runs, shaped like the
    // API reservation (one reservation, one reserve ledger entry monitoring:reserve:<run>), with one held item per check.
    [AppChannelMySqlFact]
    public Task ARoundTheBalanceCoversRunsBothChannelsAndReservesTheAppCycleUpfront() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var (rig, main, app, mainSlot, appSlot) = await RoundAsync(cs, await seedTenant(), "12:01 余额充足");
        Assert.Equal("runs=1|checks=2|providerTasks=2|collectorTasks=0|reservations=1|ledger=1|balance=980.000", await CollectionFootprintAsync(cs, rig.Tenant));
        await SetAvailableAsync(cs, rig.Tenant, 40m);

        Assert.True(await rig.Schedules.ProcessSlotAsync(appSlot, rig.Runs));
        Assert.True(await rig.Schedules.ProcessSlotAsync(mainSlot, rig.Runs));
        var (appRow, mainRow) = (await SlotAsync(cs, app, "20000103T1201"), await SlotAsync(cs, main, "20000103T1201"));
        Assert.Equal(("completed", "completed"), (appRow.Status, mainRow.Status));

        // The App run: 20 credits held at once, two items of 10, one reserve entry referencing the run; nothing left available.
        Assert.Equal($"20.000|20.000|held|2|20.000|monitoring:reserve:{appRow.RunId}|-20.000|App 采集预留", await AppCycleRunSqlTests.RowAsync(cs, """
            SELECT r.estimated_credits, r.held_credits, r.status,
                   (SELECT COUNT(*) FROM monitoring_credit_items i WHERE i.reservation_id = r.id AND i.status = 'held'),
                   (SELECT SUM(i.amount) FROM monitoring_credit_items i WHERE i.reservation_id = r.id),
                   l.external_reference, l.amount, l.reason
            FROM monitoring_credit_reservations r JOIN credit_ledger l ON l.monitoring_reservation_id = r.id AND l.entry_type = 'reserve'
            WHERE r.run_id = UUID_TO_BIN(@run);
            """, ("@run", appRow.RunId!)));
        Assert.Equal("runs=3|checks=6|providerTasks=4|collectorTasks=2|reservations=3|ledger=3|balance=0.000", await CollectionFootprintAsync(cs, rig.Tenant));

        // A lease finds the item held and reserves nothing more.
        var check = Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;",
            ("@run", appRow.RunId!)))[0][0]!);
        await using (var connection = new MySqlConnector.MySqlConnection(cs))
        {
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            Assert.Equal(AppCreditReservations.Outcome.AlreadyHeld,
                await AppCreditReservations.ReserveAsync(connection, tx, rig.Tenant, Guid.Parse(appRow.RunId!), check, default));
            await tx.CommitAsync();
        }
        Assert.Equal("runs=3|checks=6|providerTasks=4|collectorTasks=2|reservations=3|ledger=3|balance=0.000", await CollectionFootprintAsync(cs, rig.Tenant));
    });

    // Enough for one channel only (30 of 40): neither runs, whichever slot the worker takes first. The first one is skipped on
    // the sum of both; the second one sees it skipped for credits and is skipped as well. Nothing is reserved.
    [AppChannelMySqlFact]
    public Task ARoundTheBalanceDoesNotCoverRunsNeitherChannelWhenTheAppSlotRunsFirst() => ShortRoundAsync(appFirst: true);

    [AppChannelMySqlFact]
    public Task ARoundTheBalanceDoesNotCoverRunsNeitherChannelWhenTheMainSlotRunsFirst() => ShortRoundAsync(appFirst: false);

    private static Task ShortRoundAsync(bool appFirst) => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var (rig, main, app, mainSlot, appSlot) = await RoundAsync(cs, await seedTenant(), appFirst ? "12:01 余额不足 App 先" : "12:01 余额不足 主计划先");
        await SetAvailableAsync(cs, rig.Tenant, 30m);
        var before = await CollectionFootprintAsync(cs, rig.Tenant);

        var (first, second) = appFirst ? (appSlot, mainSlot) : (mainSlot, appSlot);
        Assert.False(await rig.Schedules.ProcessSlotAsync(first, rig.Runs));
        Assert.False(await rig.Schedules.ProcessSlotAsync(second, rig.Runs));

        var (appRow, mainRow) = (await SlotAsync(cs, app, "20000103T1201"), await SlotAsync(cs, main, "20000103T1201"));
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT", (string?)null, "skipped", "CREDIT_INSUFFICIENT", (string?)null),
            (appRow.Status, appRow.SkipCode, appRow.RunId, mainRow.Status, mainRow.SkipCode, mainRow.RunId));
        var (firstRow, secondRow) = appFirst ? (appRow, mainRow) : (mainRow, appRow);
        Assert.Contains("预计需要 40 积分", firstRow.SkipMessage, StringComparison.Ordinal);
        Assert.Contains("当前可用 30 积分，两个渠道本轮都不执行", firstRow.SkipMessage, StringComparison.Ordinal);
        Assert.Contains("因积分不足未执行", secondRow.SkipMessage, StringComparison.Ordinal);
        Assert.Equal(before, await CollectionFootprintAsync(cs, rig.Tenant));
        Assert.EndsWith("balance=30.000", before, StringComparison.Ordinal);
    });

    // An App-only round (no main plan): only the App cycle's own price counts; short of it the slot is skipped without a run.
    [AppChannelMySqlFact]
    public Task AnAppOnlyRoundChecksOnlyTheAppCycle() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "12:01 只有 App", follows: false, locale: "zh-CN", created: "2026-06-11");
        await rig.PutAsync(site, App("doubao"));
        await SeedPromptsAsync(cs, site, 2);
        var app = (await rig.Service.EnsureAsync(rig.Tenant, site)).AppSchedule!.Id;
        await ParkSlotsAsync(cs, site);
        await AnchorAsync(cs, site, "doubao", "2000-01-03");
        await SetAvailableAsync(cs, rig.Tenant, 19m);
        await DueAtAsync(cs, app, "2000-01-03 04:01:00");
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 4, 2), 10));
        var slot = ((await rig.Schedules.GetPendingSlotsAsync(100)).Regular()).Single(pending => pending.ScheduleId == app);
        Assert.False(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        var row = await SlotAsync(cs, app, "20000103T1201");
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT", (string?)null), (row.Status, row.SkipCode, row.RunId));
        Assert.Equal("App 本轮预计需要 20 积分，当前可用 19 积分，本时隙未提交，也未预留积分。", row.SkipMessage);
    });
}
