using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;
using Cycle = Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 每日监控时刻（迁移 087，Trellis 12-16-monitoring-round-time-api；12-16-monitoring-three-rounds 起只有一个时刻）在隔离库上的行为：
/// 保存的校验、乐观并发与审计；主计划与 App 计划按「保留下一个时隙的本地日期、换成新时刻」对齐，停用计划只改时刻，已退役的凌晨 / App 晚间计划
/// 不动，之后新建的计划用新时刻；租户 PATCH 主计划时刻 400；Worker 物化每个计划每个本地日期只有一个常规时隙；App 在途截止随轮次移动
/// （改早不丢轮、改晚随之推后），截止为旧晚间轮时刻与不属于计划时隙的任务不动；同轮合并积分在新时刻下
/// 仍生效；旧时刻的常规时隙仍按常规时隙处理（截止、整轮预留、App 采集状态）；表不存在时按默认值运行、后台读写 503。
/// 设置是全库一行：每个用例结束时把时刻改回默认值（同样对齐计划与截止），并删除本类写下的审计行。与其他 App 渠道 SQL 用例同一个集合（不并行），
/// 需要单独运行本类（它会改全库的时刻，其他集合的用例如果同时运行会读到非默认时刻）。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class MonitoringRoundSettingsSqlTests
{
    private const string MainName = PromptMonitoringIdentity.ScheduleName;
    private const string NightName = PromptMonitoringIdentity.NightScheduleName;
    private const string DomesticName = PromptMonitoringIdentity.DomesticScheduleName;
    private const string EveningName = PromptMonitoringIdentity.AppEveningScheduleName;
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly SiteTargetWrite GeminiDaily = new("cloro", "gemini", "scraped", "US", "en-US", true, null, MonitoringFrequency.Daily);
    private static readonly AdminActor Actor = new(Guid.Parse("10000000-0000-0000-0000-0000000e0087"), null, null);

    private static SiteTargetWrite App(string engine, MonitoringFrequency frequency)
        => new("app_collector", engine, "app", "CN", "zh-CN", true, null, frequency);

    private static MonitoringRoundTimes Times(int mainHour, int mainMinute) => new(new TimeOnly(mainHour, mainMinute));

    // A retired system plan row (night / App evening) as the old code left it.
    private static async Task<Guid> InsertRetiredPlanAsync(string cs, Guid tenant, Guid site, string name, string localTime, string? next)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', NULL, @local, 'Asia/Shanghai',
                '{"promptIds":[],"targets":[],"sampleCount":1}', @next IS NOT NULL, @next, 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", id.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", name), ("@local", localTime), ("@next", next));
        return id;
    }

    private static MonitoringRoundSettingsStore Store(string cs) => new(new MySqlDatabase(cs), new AdminAuditWriter(NullLogger<AdminAuditWriter>.Instance));

    // Every case: an isolated tenant (rows deleted and table counts compared by IsolatedAsync), the defaults restored through the
    // store (so plans and deadlines are aligned back) and this class's audit rows removed before the counts are compared.
    private static Task RoundTimesAsync(Func<string, Func<Task<Guid>>, MonitoringRoundSettingsStore, Task> body)
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
        {
            var store = Store(cs);
            try { await body(cs, seedTenant, store); }
            finally
            {
                await store.SaveAsync(MonitoringRoundTimes.Default, null, Actor, null);
                await ExecAsync(cs, "DELETE FROM admin_audit_events WHERE target_id = @target;", ("@target", MonitoringRoundSettingsStore.AuditTargetId));
            }
        });

    // The same with the configuration converted (094): the live plans of a brand are then its main plan and its domestic platform plan, which took
    // the App plan's place (12-23-domestic-channel-unify design §7).
    private static Task ConvertedRoundTimesAsync(Func<string, Func<Task<Guid>>, MonitoringRoundSettingsStore, Task> body)
        => RoundTimesAsync(async (cs, seedTenant, store) =>
        {
            var restore = await PlatformCycleSqlTests.ConvertAsync(cs);
            try { await body(cs, seedTenant, store); }
            finally { await restore(); }
        });

    private static async Task<long> AuditCountAsync(string cs)
        => long.Parse((await RowsAsync(cs, "SELECT COUNT(*) FROM admin_audit_events WHERE target_id = @target;",
            ("@target", MonitoringRoundSettingsStore.AuditTargetId)))[0][0]!, CultureInfo.InvariantCulture);

    private sealed record Plan(Guid Id, string LocalTime, bool Enabled, string? Next, int Version, string Zone);

    private static async Task<Dictionary<string, Plan>> PlansAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
                SELECT name, BIN_TO_UUID(id), TIME_FORMAT(local_time, '%H:%i'), enabled, DATE_FORMAT(next_slot_at, '%Y-%m-%d %H:%i:%s'), version, time_zone
                FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString())))
            .ToDictionary(row => row[0]!, row => new Plan(Guid.Parse(row[1]!), row[2]!, row[3] is "1" or "True", row[4],
                int.Parse(row[5]!, CultureInfo.InvariantCulture), row[6]!));

    private static Task SetNextAsync(string cs, Guid plan, string? next, bool enabled = true)
        => ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @next, enabled = @enabled WHERE id = UUID_TO_BIN(@id);",
            ("@id", plan.ToString()), ("@next", next), ("@enabled", enabled));

    private static async Task<string[]> RegularKeysAsync(string cs, Guid plan)
        => (await RowsAsync(cs, """
                SELECT local_slot_key FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND CHAR_LENGTH(local_slot_key) = 13 ORDER BY local_slot_key;
                """, ("@plan", plan.ToString()))).Select(row => row[0]!).ToArray();

    private static string Sql(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTimeOffset Utc(int day, int hour, int minute) => new(2000, 1, day, hour, minute, 0, TimeSpan.Zero);

    [AppChannelMySqlFact]
    public Task SavingValidatesConflictsAndAuditsOnlyAChange() => RoundTimesAsync(async (cs, _, store) =>
    {
        var view = await store.GetViewAsync();
        Assert.Equal(MonitoringRoundTimes.Default, view.Times);
        var audits = await AuditCountAsync(cs);

        var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() => store.SaveAsync(new MonitoringRoundTimes(new TimeOnly(10, 30, 15)),
            view.UpdatedAt, Actor, null));
        Assert.Equal((MonitoringRoundTimes.InvalidCode, 400, "时刻须为整分钟（HH:mm）。"), (invalid.Code, invalid.StatusCode, invalid.Message));
        var stale = await Assert.ThrowsAsync<CollectorStoreException>(() => store.SaveAsync(Times(10, 30),
            view.UpdatedAt!.Value.AddSeconds(-1), Actor, null));
        Assert.Equal((MonitoringRoundTimes.ConflictCode, 409), (stale.Code, stale.StatusCode));

        // Re-sending the current values writes nothing: no new stamp, no audit, nothing aligned.
        var same = await store.SaveAsync(MonitoringRoundTimes.Default, view.UpdatedAt, Actor, "无变化");
        Assert.Equal((0, 0, view.UpdatedAt, audits), (same.AlignedPlanCount, same.AdjustedTaskCount, same.View.UpdatedAt, await AuditCountAsync(cs)));

        var changed = Times(10, 30);
        var saved = await store.SaveAsync(changed, view.UpdatedAt, Actor, "错峰采集");
        Assert.Equal((changed, Actor.UserId), (saved.View.Times, saved.View.UpdatedBy));
        Assert.NotEqual(view.UpdatedAt, saved.View.UpdatedAt);
        Assert.Equal(changed, (await store.GetViewAsync()).Times);
        // The process cache was invalidated by the save.
        Assert.Equal(changed, await store.GetAsync());
        Assert.Equal(audits + 1, await AuditCountAsync(cs));
        // Only the one time is audited (no night / App evening fields any more).
        Assert.Equal("monitoring_round_times.update|feature_flag|错峰采集|12:01|10:30|0|0",
            await Cycle.RowAsync(cs, """
                SELECT action, target_type, reason, JSON_UNQUOTE(JSON_EXTRACT(before_json, '$.mainLocalTime')),
                       JSON_UNQUOTE(JSON_EXTRACT(after_json, '$.mainLocalTime')),
                       JSON_CONTAINS_PATH(after_json, 'one', '$.nightLocalTime', '$.appEveningLocalTime'),
                       JSON_CONTAINS_PATH(before_json, 'one', '$.nightLocalTime', '$.appEveningLocalTime')
                FROM admin_audit_events WHERE target_id = @target ORDER BY seq DESC LIMIT 1;
                """, ("@target", MonitoringRoundSettingsStore.AuditTargetId)));
        // The old stamp is now stale.
        Assert.Equal(MonitoringRoundTimes.ConflictCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => store.SaveAsync(MonitoringRoundTimes.Default, view.UpdatedAt, Actor, null))).Code);
    });

    // Daily round 12:01 → 10:30. The main plan had not run on 2000-01-03 (today at the new time, already past: the Worker runs it at
    // once with today's key), the domestic plan had (tomorrow at the new time). The retired night and App evening plan rows are left alone
    // (time, next slot and version). A brand created afterwards gets the new time; a tenant cannot move the main plan's time but can
    // still change its zone, and cannot touch a retired plan at all.
    [AppChannelMySqlFact]
    public Task SavingAlignsTheMainAndDomesticPlansFromTheirNextSlotAndNewPlansTakeTheNewTime() => ConvertedRoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次对齐", follows: false, locale: "zh-CN", created: "2026-06-11");
        await rig.PutAsync(site, ChatGpt, GeminiDaily);
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        await SeedPromptAsync(cs, site);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        var before = await PlansAsync(cs, site);
        Assert.Equal(new[] { DomesticName, MainName }.Order(), before.Keys.Order());
        Assert.Equal(("12:01", "12:01"), (before[MainName].LocalTime, before[DomesticName].LocalTime));
        await SetNextAsync(cs, before[MainName].Id, "2000-01-03 04:01:00");
        await SetNextAsync(cs, before[DomesticName].Id, "2000-01-04 04:01:00");
        await InsertRetiredPlanAsync(cs, rig.Tenant, site, NightName, "00:05", null);
        await InsertRetiredPlanAsync(cs, rig.Tenant, site, EveningName, "21:11", "2099-01-01 00:00:00");
        before = await PlansAsync(cs, site);

        var saved = await store.SaveAsync(Times(10, 30), (await store.GetViewAsync()).UpdatedAt, Actor, null);
        Assert.True(saved.AlignedPlanCount >= 2, $"aligned {saved.AlignedPlanCount}");
        var after = await PlansAsync(cs, site);
        Assert.Equal(("10:30", "2000-01-03 02:30:00"), (after[MainName].LocalTime, after[MainName].Next));
        Assert.Equal(("10:30", "2000-01-04 02:30:00"), (after[DomesticName].LocalTime, after[DomesticName].Next));
        Assert.Equal((before[MainName].Version + 1, before[DomesticName].Version + 1), (after[MainName].Version, after[DomesticName].Version));
        // Retired plans: not aligned.
        Assert.Equal(before[NightName], after[NightName]);
        Assert.Equal(before[EveningName], after[EveningName]);

        // A brand that starts monitoring now takes the new time for both plans, and gets no retired plan.
        var later = await SeedBrandAsync(cs, rig.Tenant, "轮次对齐之后", follows: false, locale: "zh-CN", created: "2026-06-11");
        await rig.PutAsync(later, ChatGpt, GeminiDaily);
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, later, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        await SeedPromptAsync(cs, later);
        await rig.Service.EnsureAsync(rig.Tenant, later);
        var created = await PlansAsync(cs, later);
        Assert.Equal(new[] { DomesticName, MainName }.Order(), created.Keys.Order());
        Assert.Equal(("10:30", "10:30"), (created[MainName].LocalTime, created[DomesticName].LocalTime));
        var next = DateTime.SpecifyKind(DateTime.ParseExact(created[MainName].Next!, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        Assert.Equal(new TimeOnly(10, 30), TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(next, Shanghai)));

        // D6: the main plan's time is the system's; re-sending the current time with another zone is fine.
        var main = after[MainName];
        var locked = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new(rig.Tenant, site, main.Id, main.Version, LocalTime: "09:00")));
        Assert.Equal((MonitoringRoundTimes.ScheduleTimeLockedCode, 400), (locked.Code, locked.StatusCode));
        // A retired plan cannot be patched at all.
        var night = after[NightName];
        Assert.Equal(("INVALID_SCHEDULE", 400), Code(await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new(rig.Tenant, site, night.Id, night.Version, LocalTime: "02:00")))));
        var moved = await rig.Schedules.UpdateAsync(new(rig.Tenant, site, main.Id, main.Version, LocalTime: "10:30", TimeZone: "Asia/Tokyo"));
        Assert.Equal(("10:30", "Asia/Tokyo"), (moved!.LocalTime, moved.TimeZone));
        Assert.Equal(("10:30", "Asia/Tokyo"), ((await PlansAsync(cs, site))[MainName].LocalTime, (await PlansAsync(cs, site))[MainName].Zone));
    });

    // Moving the main round later after today's slot ran, then earlier before the next one: the Worker makes one regular slot per local
    // date, never a second one with the new time on a day that already ran (and never a key collision that would block the Worker).
    [AppChannelMySqlFact]
    public Task TheWorkerMakesOneRegularSlotPerLocalDayAcrossChanges() => ConvertedRoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次物化", follows: false, locale: "zh-CN", created: "2026-06-20");
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        await Cycle.SeedPromptAsync(cs, site, "物化用提问", 1);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        var plan = await PlatformCycleSqlTests.PlanAsync(rig, site);
        await PlatformCycleSqlTests.ParkAsync(rig, site);

        await SetNextAsync(cs, plan, "2000-01-03 04:01:00");
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 4, 2), 10));
        Assert.Equal("2000-01-04 04:01:00", (await PlansAsync(cs, site))[DomesticName].Next);

        // Later (12:01 → 18:00) after today's slot: nothing more today, tomorrow at 18:00.
        await store.SaveAsync(Times(18, 0), null, Actor, null);
        Assert.Equal("2000-01-04 10:00:00", (await PlansAsync(cs, site))[DomesticName].Next);
        Assert.Equal(0, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 11, 0), 10));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(4, 10, 1), 10));

        // Earlier (18:00 → 10:30) before the next slot: the 5th runs at 10:30, once.
        await store.SaveAsync(Times(10, 30), null, Actor, null);
        Assert.Equal("2000-01-05 02:30:00", (await PlansAsync(cs, site))[DomesticName].Next);
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(5, 3, 0), 10));
        Assert.Equal(0, await rig.Schedules.MaterializeDueSlotsAsync(Utc(5, 11, 0), 10));
        Assert.Equal(["20000103T1201", "20000104T1800", "20000105T1030"], await RegularKeysAsync(cs, plan));
    });

    // D4. In-flight App tasks of a plan slot whose deadline is the former round move to the same date's new round: earlier (no round is
    // lost: the task no longer covers the new slot) and later again (the deadline follows). Next attempts parked at the deadline move
    // with it. A deadline at another moment (including the former App evening round 21:11, which ends on its own deadline), and the
    // tasks of a run that is not a plan slot's (a free check, modelled by detaching the run from its slot), stay.
    [AppChannelMySqlFact]
    public Task InFlightAppDeadlinesMoveWithTheRound() => RoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次截止", follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        for (var i = 1; i <= 3; i++) await Cycle.SeedPromptAsync(cs, site, $"截止用提问 {i}", i);
        var plan = await Cycle.StartAsync(rig, site);
        var run = (await Cycle.RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var detached = (await Cycle.RunSlotAsync(rig, plan, 4)).RunId!.Value;
        await ExecAsync(cs, "UPDATE schedule_slots SET run_id = NULL WHERE run_id = UUID_TO_BIN(@run);", ("@run", detached.ToString()));

        // Deadlines on a date a few days ahead (still in the future when the store looks for in-flight tasks).
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).DateTime).AddDays(3);
        DateTimeOffset At(int hour, int minute) => CollectionScheduleCalendar.Resolve(day, new TimeOnly(hour, minute), Shanghai);
        var tasks = (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(t.id), BIN_TO_UUID(c.prompt_id) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
                WHERE t.run_id = UUID_TO_BIN(@run) ORDER BY t.fair_rank, t.id;
                """, ("@run", run.ToString()))).Select(row => (Id: row[0]!, Prompt: Guid.Parse(row[1]!))).ToArray();
        Assert.Equal(3, tasks.Length);
        Task Deadline(string task, DateTimeOffset at, bool park = false) => ExecAsync(cs, $"""
            UPDATE collector_tasks SET deadline_at = @at{(park ? ", next_attempt_at = @at" : "")} WHERE id = UUID_TO_BIN(@id);
            """, ("@id", task), ("@at", Sql(at)));
        await Deadline(tasks[0].Id, At(12, 1), park: true);
        await Deadline(tasks[1].Id, At(21, 11));
        await Deadline(tasks[2].Id, At(15, 42));
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = @at WHERE run_id = UUID_TO_BIN(@run);", ("@run", detached.ToString()),
            ("@at", Sql(At(12, 1))));
        async Task<string> DeadlinesAsync(Guid of) => string.Join(",", (await RowsAsync(cs, """
                SELECT DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s'), DATE_FORMAT(next_attempt_at, '%Y-%m-%d %H:%i:%s')
                FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY fair_rank, id;
                """, ("@run", of.ToString()))).Select(row => $"{row[0]}/{row[1]}"));
        var detachedBefore = await DeadlinesAsync(detached);
        var parkedAttempt = Sql(At(12, 1));

        // Earlier round (10:30).
        var first = await store.SaveAsync(Times(10, 30), null, Actor, null);
        Assert.Equal(1, first.AdjustedTaskCount);
        var rows = (await DeadlinesAsync(run)).Split(',');
        Assert.Equal($"{Sql(At(10, 30))}/{Sql(At(10, 30))}", rows[0]);
        Assert.StartsWith(Sql(At(21, 11)) + "/", rows[1], StringComparison.Ordinal);
        Assert.StartsWith(Sql(At(15, 42)) + "/", rows[2], StringComparison.Ordinal);
        Assert.Equal(detachedBefore, await DeadlinesAsync(detached));
        Assert.NotEqual(parkedAttempt, rows[0].Split('/')[1]);

        // The run's task no longer covers the new 10:30 slot of that day (it did with the former 12:01 deadline): the round is not lost.
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = '2000-01-01 00:00:00' WHERE run_id = UUID_TO_BIN(@run);", ("@run", detached.ToString()));
        async Task<bool> CoveredAsync(DateTimeOffset at)
        {
            await using var connection = new MySqlConnection(cs);
            await connection.OpenAsync();
            return (await AppCollectionStore.CoveredPairsAsync(connection, null, rig.Tenant, site, at, default)).Contains((tasks[0].Prompt, "doubao"));
        }
        Assert.False(await CoveredAsync(At(10, 30)));
        Assert.True(await CoveredAsync(At(10, 29)));

        // Later round again (13:00): the deadline follows; the 21:11 task still stays.
        var second = await store.SaveAsync(Times(13, 0), null, Actor, null);
        Assert.Equal(1, second.AdjustedTaskCount);
        rows = (await DeadlinesAsync(run)).Split(',');
        Assert.Equal($"{Sql(At(13, 0))}/{Sql(At(13, 0))}", rows[0]);
        Assert.StartsWith(Sql(At(21, 11)) + "/", rows[1], StringComparison.Ordinal);
        Assert.False(await CoveredAsync(At(13, 0)));
    });

    // The web plan (12-21-web-channel-monitoring) runs at the round time too, and its in-flight tasks, which end 30 minutes before the
    // round, keep that lead when the round moves; a deadline that is not "round − 30 minutes" stays.
    [AppChannelMySqlFact]
    public Task TheWebPlanAndItsInFlightDeadlinesFollowTheRound() => RoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var restore = await Cycle.OpenWebChannelAsync(cs);
        try { await WebDeadlinesFollowAsync(cs, seedTenant, store); }
        finally { await restore(); }
    });

    private static async Task WebDeadlinesFollowAsync(string cs, Func<Task<Guid>> seedTenant, MonitoringRoundSettingsStore store)
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var (site, plan, _) = await Cycle.WebBrandAsync(rig, "网页轮次", 2, "deepseek");
        var run = (await Cycle.RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).DateTime).AddDays(3);
        DateTimeOffset At(int hour, int minute) => CollectionScheduleCalendar.Resolve(day, new TimeOnly(hour, minute), Shanghai);
        var tasks = (await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY fair_rank, id;",
            ("@run", run.ToString()))).Select(row => row[0]!).ToArray();
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", tasks[0]), ("@at", Sql(At(11, 31))));
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", tasks[1]), ("@at", Sql(At(15, 42))));

        var saved = await store.SaveAsync(Times(10, 30), null, Actor, null);
        Assert.Equal(1, saved.AdjustedTaskCount);
        Assert.Equal("10:30", (await PlansAsync(cs, site))[PromptMonitoringIdentity.WebScheduleName].LocalTime);
        Assert.Equal($"{Sql(At(10, 0))},{Sql(At(15, 42))}", string.Join(",", (await RowsAsync(cs, """
            SELECT DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s') FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY fair_rank, id;
            """, ("@run", run.ToString()))).Select(row => row[0])));
    }

    // A save waits for a slot transaction of the retired App evening plan (which holds its plan row FOR SHARE from before it reads the
    // round time until it commits): a leftover evening slot expanded on the release day links tasks whose deadline is the former round,
    // and they are moved, never left behind with a stale deadline. The slot transaction is modelled by linking a detached run to an
    // evening slot uncommitted, which the save's task scan cannot see until it commits. (The unindexed name scan of AlignPlansAsync may
    // already wait on the locked row; the explicit evening plan lock in SaveOnceAsync keeps this true if collection_schedules.name gets an index.)
    [AppChannelMySqlFact]
    public Task ASaveWaitsForASlotTransactionOfTheRetiredEveningPlan() => RoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次等待", follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        await Cycle.SeedPromptAsync(cs, site, "等待用提问", 1);
        var plan = await Cycle.StartAsync(rig, site);
        var run = (await Cycle.RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var evening = await InsertRetiredPlanAsync(cs, rig.Tenant, site, EveningName, "21:11", null);
        var slot = Guid.NewGuid().ToString();
        await ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), '20000102T2111', '{}', NULL, 0, UTC_TIMESTAMP(6), 'completed');
            UPDATE schedule_slots SET run_id = NULL WHERE run_id = UUID_TO_BIN(@run);
            """, ("@id", slot), ("@plan", evening.ToString()), ("@run", run.ToString()));
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).DateTime).AddDays(3);
        DateTimeOffset At(int hour, int minute) => CollectionScheduleCalendar.Resolve(day, new TimeOnly(hour, minute), Shanghai);
        await ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = @at WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()),
            ("@at", Sql(At(12, 1))));

        Task<MonitoringRoundTimesSaveResult> save;
        await using (var worker = new MySqlConnection(cs))
        {
            await worker.OpenAsync();
            await using var tx = await worker.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            await using (var share = new MySqlCommand("SELECT id FROM collection_schedules WHERE id = UUID_TO_BIN(@plan) FOR SHARE;", worker, tx))
            {
                share.Parameters.AddWithValue("@plan", evening.ToString());
                await share.ExecuteScalarAsync();
            }
            await using (var link = new MySqlCommand("UPDATE schedule_slots SET run_id = UUID_TO_BIN(@run) WHERE id = UUID_TO_BIN(@slot);", worker, tx))
            {
                link.Parameters.AddWithValue("@run", run.ToString());
                link.Parameters.AddWithValue("@slot", slot);
                await link.ExecuteNonQueryAsync();
            }
            save = store.SaveAsync(Times(10, 30), null, Actor, null);
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.False(save.IsCompleted);
            await tx.CommitAsync();
        }
        Assert.Equal(1, (await save).AdjustedTaskCount);
        Assert.Equal(Sql(At(10, 30)), (await RowsAsync(cs, "SELECT DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s') FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", run.ToString())))[0][0]);
    });

    // The credit check of a main round still joins the main plan and the domestic plan at a changed time: with 30 of 40 credits neither runs,
    // and the skip message names the round's own time.
    [AppChannelMySqlFact]
    public Task TheRoundCreditCheckJoinsForeignAndDomesticAtTheChangedTime() => ConvertedRoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次合并积分", follows: false, locale: "zh-CN", created: "2026-06-11");
        await rig.PutAsync(site, ChatGpt);
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, site, MonitoringFrequency.Weekly, "2000-01-03", "doubao");
        await SeedPromptAsync(cs, site);
        await SeedPromptAsync(cs, site);
        var started = await rig.Service.EnsureAsync(rig.Tenant, site);
        var (main, app) = (started.Schedule!.Id, await PlatformCycleSqlTests.PlanAsync(rig, site));
        await PlatformCycleSqlTests.ParkAsync(rig, site);
        await ExecAsync(cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));

        await store.SaveAsync(Times(10, 30), null, Actor, null);
        await SetNextAsync(cs, main, "2000-01-03 02:30:00");
        await SetNextAsync(cs, app, "2000-01-03 02:30:00");
        Assert.Equal(2, await rig.Schedules.MaterializeDueSlotsAsync(Utc(3, 2, 31), 10));
        var pending = (await rig.Schedules.GetPendingSlotsAsync(100)).Regular();
        var (mainSlot, appSlot) = (pending.Single(slot => slot.ScheduleId == main), pending.Single(slot => slot.ScheduleId == app));
        Assert.Equal(("20000103T1030", "20000103T1030"), (mainSlot.LocalSlotKey, appSlot.LocalSlotKey));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 30 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));

        Assert.False(await rig.Schedules.ProcessSlotAsync(appSlot, rig.Runs));
        Assert.False(await rig.Schedules.ProcessSlotAsync(mainSlot, rig.Runs));
        var slots = await RowsAsync(cs, """
            SELECT p.name, s.status, s.skip_code, s.skip_message FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
            WHERE p.site_id = UUID_TO_BIN(@site) AND s.local_slot_key = '20000103T1030';
            """, ("@site", site.ToString()));
        var byName = slots.ToDictionary(row => row[0]!, row => (Status: row[1]!, Code: row[2], Message: row[3]!));
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), (byName[DomesticName].Status, byName[DomesticName].Code));
        Assert.Contains("预计需要 40 积分", byName[DomesticName].Message, StringComparison.Ordinal);
        Assert.Equal(("skipped", "CREDIT_INSUFFICIENT"), (byName[MainName].Status, byName[MainName].Code));
        Assert.Contains("同一轮（10:30）的国内平台因积分不足未执行", byName[MainName].Message, StringComparison.Ordinal);
    });

    // A regular App slot made at 12:01 and still pending when the main round moves to 10:30 stays a regular slot: it reserves its whole
    // cycle, its tasks end at the next due slot of the new times, and the App collection status finds its run by date.
    [AppChannelMySqlFact]
    public Task ARegularSlotOfTheFormerTimeStaysRegularAfterTheChange() => RoundTimesAsync(async (cs, seedTenant, store) =>
    {
        var rig = Cycle.Build(cs, await seedTenant());
        var site = await SeedBrandAsync(cs, rig.Tenant, "轮次旧时隙", follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, App("doubao", MonitoringFrequency.Daily));
        await Cycle.SeedPromptAsync(cs, site, "旧时隙提问 1", 1);
        await Cycle.SeedPromptAsync(cs, site, "旧时隙提问 2", 2);
        var plan = await Cycle.StartAsync(rig, site);
        var pending = await Cycle.MaterializeAsync(rig, plan, 3);
        Assert.Equal("20000103T1201", pending!.LocalSlotKey);

        await store.SaveAsync(Times(10, 30), null, Actor, null);
        Assert.True(await Cycle.ProcessAsync(rig, pending));
        var run = Guid.Parse((await RowsAsync(cs, """
            SELECT BIN_TO_UUID(run_id) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND local_slot_key = '20000103T1201';
            """, ("@plan", plan.ToString())))[0][0]!);
        Assert.Equal("2000-01-04 02:30:00|2", await Cycle.RowAsync(cs, """
            SELECT DATE_FORMAT(MAX(deadline_at), '%Y-%m-%d %H:%i:%s'), COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString())));
        Assert.Equal(1L, await Cycle.CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", run.ToString())));
    });

    // Without the table (the 087 rollback after a positive probe): every read is the defaults, the admin read and save answer 503.
    [AppChannelMySqlFact]
    public Task WithoutTheTableEveryReadIsTheDefaultAndTheAdminEndpointsAnswer503() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, _) =>
    {
        var store = Store(cs);
        await store.GetViewAsync();
        await ExecAsync(cs, "DROP TABLE monitoring_round_settings;");
        try
        {
            MonitoringRoundSettingsStore.Invalidate(new MySqlDatabase(cs));
            Assert.Equal(MonitoringRoundTimes.Default, await store.GetAsync());
            await using (var connection = new MySqlConnection(cs))
            {
                await connection.OpenAsync();
                Assert.Equal(MonitoringRoundTimes.Default, await MonitoringRoundSettingsStore.ReadAsync(connection, null, default, forShare: true));
            }
            Assert.Equal((MonitoringRoundTimes.SchemaNotMigratedCode, 503), Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.GetViewAsync())));
            Assert.Equal((MonitoringRoundTimes.SchemaNotMigratedCode, 503), Code(await Assert.ThrowsAsync<CollectorStoreException>(
                () => store.SaveAsync(Times(10, 30), null, Actor, null))));
        }
        finally
        {
            // Same table and seed as 087.
            await ExecAsync(cs, """
                CREATE TABLE IF NOT EXISTS monitoring_round_settings (
                    id TINYINT UNSIGNED NOT NULL, main_local_time TIME NOT NULL,
                    updated_at DATETIME(6) NOT NULL, updated_by BINARY(16) NULL, PRIMARY KEY (id),
                    CONSTRAINT ck_monitoring_round_settings_single CHECK (id = 1),
                    CONSTRAINT ck_monitoring_round_settings_minutes CHECK (SECOND(main_local_time) = 0)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
                INSERT IGNORE INTO monitoring_round_settings VALUES (1, '12:01:00', UTC_TIMESTAMP(6), NULL);
                """);
            MonitoringRoundSettingsStore.Invalidate(new MySqlDatabase(cs));
        }
        Assert.Equal(MonitoringRoundTimes.Default, (await store.GetViewAsync()).Times);
    });

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);
}
