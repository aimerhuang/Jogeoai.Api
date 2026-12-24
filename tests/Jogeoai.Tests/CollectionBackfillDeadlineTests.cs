using System.Globalization;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// App 补采任务的截止 = 本周期结束（该平台按当前频率与锚点、严格晚于补采时刻的下一个到期 App 时隙），不套用即时时隙「同一天的到期时隙
/// 再往后推一个」的规则；普通即时时隙与常规时隙的截止不变。不连库。
/// </summary>
public sealed class CollectionBackfillDeadlineTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly DateOnly Anchor = new(2000, 1, 3);

    private static DateTimeOffset Local(int day, int hour, int minute) => AppCycleRules.LocalToUtc(new DateTime(2000, 1, day, hour, minute, 0), Shanghai);

    // One App slot a day at 12:01.
    private static int SlotMinute(int hour) => 1;

    private static Func<string, DateTimeOffset> Deadline(MonitoringFrequency frequency, string key, bool backfill)
        => AppCollectionStore.DeadlineFunc(MonitoringRoundTimes.Default, key, Shanghai, new Dictionary<string, AppCollectionStore.Cadence>(StringComparer.Ordinal)
        {
            ["doubao"] = new(frequency, Anchor),
        }, backfill);

    [Theory]
    // every_three_days anchored on Monday 2000-01-03: both end on Thursday 2000-01-06 at 12:01.
    [InlineData(MonitoringFrequency.EveryThreeDays, "20000105T140000", 6, 12, 6, 12)]
    // daily before 12:01 (the previous cycle's gaps): the backfill ends at today's 12:01, the instant slot tomorrow.
    [InlineData(MonitoringFrequency.Daily, "20000105T080000", 5, 12, 6, 12)]
    // daily in the day: both end tomorrow at 12:01.
    [InlineData(MonitoringFrequency.Daily, "20000105T140000", 6, 12, 6, 12)]
    // weekly: both end at the next Monday 12:01.
    [InlineData(MonitoringFrequency.Weekly, "20000105T140000", 10, 12, 10, 12)]
    public void ABackfillEndsAtTheNextDueSlotAndAnInstantSlotKeepsItsRule(MonitoringFrequency frequency, string key,
        int backfillDay, int backfillHour, int instantDay, int instantHour)
    {
        Assert.Equal(Local(backfillDay, backfillHour, SlotMinute(backfillHour)), Deadline(frequency, key, backfill: true)("doubao"));
        Assert.Equal(Local(instantDay, instantHour, SlotMinute(instantHour)), Deadline(frequency, key, backfill: false)("doubao"));
        Assert.Equal(AppCycleRules.SlotDeadlineUtc(MonitoringRoundTimes.Default, key, frequency, Anchor, Shanghai), Deadline(frequency, key, backfill: false)("doubao"));
    }

    // The tasks of the domestic plan end 30 minutes before the round, a backfill's included.
    [Fact]
    public void ABackfillOfTheDomesticPlanEndsHalfAnHourBeforeTheNextDueRound()
    {
        var cadences = new Dictionary<string, AppCollectionStore.Cadence>(StringComparer.Ordinal) { ["doubao"] = new(MonitoringFrequency.Daily, Anchor) };
        foreach (var (key, day) in new[] { ("20000105T080000", 5), ("20000105T140000", 6) })
            Assert.Equal(Local(day, 11, 31), AppCollectionStore.DeadlineFunc(MonitoringRoundTimes.Default, key, Shanghai, cadences, backfill: true, CycleChannel.Platform)("doubao"));
    }

    [Fact]
    public void ARegularSlotHasTheSameDeadlineEitherWay()
    {
        foreach (var frequency in MonitoringFrequencyRules.All)
            Assert.Equal(Deadline(frequency, "20000105T1201", false)("doubao"), Deadline(frequency, "20000105T1201", true)("doubao"));
    }
}

/// <summary>
/// 隔离库上的补采截止：daily 平台 12:01 之前补采的任务在当天 11:31 截止（国内平台统一提前 30 分钟），当天 12:01 的常规时隙仍采这些组合。即时时隙的晚展开会丢弃截止已过的组合，所以「补采时刻」取明天的当地时刻
/// （App 部分的时钟），常规时隙按明天的日期物化。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CollectionBackfillDeadlineSqlTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");

    private static DateOnly Tomorrow() => ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow).AddDays(1);

    private static DateTimeOffset LocalUtc(DateOnly date, int hour, int minute) => AppCycleRules.LocalToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Shanghai);

    private static string Sql(DateTimeOffset utc) => utc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static async Task<PendingCollectionSlot> PendingAsync(Rig rig, Guid plan, string? key = null)
    {
        var row = Assert.Single(await RowsAsync(rig.Cs, $"""
            SELECT BIN_TO_UUID(s.id), s.local_slot_key, CAST(s.selection_snapshot AS CHAR), BIN_TO_UUID(p.site_id) FROM schedule_slots s
            JOIN collection_schedules p ON p.id = s.schedule_id WHERE s.schedule_id = UUID_TO_BIN(@plan) AND s.status = 'pending'
            {(key is null ? "" : "AND s.local_slot_key = @key")};
            """, ("@plan", plan.ToString()), ("@key", key)));
        return new PendingCollectionSlot(Guid.Parse(row[0]!), plan, rig.Tenant, Guid.Parse(row[3]!), row[1]!,
            JsonSerializer.Deserialize<CollectionScheduleSelection>(row[2]!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!, 0);
    }

    private static async Task<Guid> ProcessAsync(Rig rig, PendingCollectionSlot slot)
    {
        Assert.True(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        return Guid.Parse((await RowsAsync(rig.Cs, "SELECT BIN_TO_UUID(run_id) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);",
            ("@id", slot.Id.ToString())))[0][0]!);
    }

    // prompt | deadline (UTC) of every task of a run.
    private static async Task<string[]> TaskDeadlinesAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', BIN_TO_UUID(c.prompt_id), DATE_FORMAT(t.deadline_at, '%Y-%m-%d %H:%i:%s'))
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id WHERE t.run_id = UUID_TO_BIN(@run)
                ORDER BY BIN_TO_UUID(c.prompt_id);
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    private static async Task<HashSet<Guid>> RunPromptsAsync(string cs, Guid run)
        => (await RowsAsync(cs, "SELECT BIN_TO_UUID(prompt_id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())))
            .Select(row => Guid.Parse(row[0]!)).ToHashSet();

    // Starts monitoring (its instant slot is expanded at once) and writes one pair off; the plans' next slots move out of the way.
    private static async Task<(Guid Plan, Guid[] Prompts)> PrepareAsync(Rig rig, Guid site)
    {
        var prompts = new[] { await SeedPromptAsync(rig.Cs, site, "哪个记账工具好用？", 1), await SeedPromptAsync(rig.Cs, site, "预算管理应用怎么选？", 2) };
        await rig.Service.EnsureAsync(rig.Tenant, site);
        var plan = Guid.Parse(await RowAsync(rig.Cs, "SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        var first = await ProcessAsync(rig, await PendingAsync(rig, plan));
        await ExecAsync(rig.Cs, """
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
            SET t.status = 'terminal_failed', t.failure_count = 1, c.status = 'cancelled', c.error_code = 'APP_NOT_COLLECTED_FAILED',
                c.captured_at = UTC_TIMESTAMP(6)
            WHERE t.run_id = UUID_TO_BIN(@run) AND c.prompt_id = UUID_TO_BIN(@prompt);
            """, ("@run", first.ToString()), ("@prompt", prompts[0].ToString()));
        await ExecAsync(rig.Cs, "UPDATE collection_schedules SET next_slot_at = '2099-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        return (plan, prompts);
    }

    [AppChannelMySqlFact]
    public Task ADailyBackfillBefore1201EndsAt1131AndThatSlotStillCollectsTheWrittenOffPair()
        => PlatformCycleSqlTests.ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "daily 补采", follows: false, locale: "zh-CN", created: "2026-06-20");
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        var (plan, prompts) = await PrepareAsync(rig, site);
        var day = Tomorrow();

        // Tomorrow 08:00 local: the written-off pair (still in the cycle of that 12:01) ends at 11:31.
        var round = LocalUtc(day, 12, 1);
        var deadline = LocalUtc(day, 11, 31);
        var result = await new CollectionCoverageService(rig.Database, AppSiteTargetsSqlTests.OpenFor(rig.Tenant))
            .BackfillAsync(rig.Tenant, site, "daily-backfill-01", LocalUtc(day, 8, 0), default);
        Assert.Equal((CollectionBackfillStatus.Queued, 1, (DateTimeOffset?)deadline), (result.Status, result.QueuedCount, result.DeadlineAt));
        var backfill = await ProcessAsync(rig, await PendingAsync(rig, plan));
        Assert.Equal([$"{prompts[0]}|{Sql(deadline)}"], await TaskDeadlinesAsync(cs, backfill));

        // The regular 12:01 slot of that day: the backfill task ended before it, so the slot collects the pair again.
        var key = AppCycleCalendar.SlotKey(MonitoringRoundTimes.Default, day);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()), ("@at", Sql(round)));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(round.AddMinutes(1), 1));
        var regular = await ProcessAsync(rig, await PendingAsync(rig, plan, key));
        Assert.Equal(prompts.ToHashSet(), await RunPromptsAsync(cs, regular));
    });
}
