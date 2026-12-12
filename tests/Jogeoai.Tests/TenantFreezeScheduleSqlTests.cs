using System.Data;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 租户冻结对自动任务的影响（M3 第 2 段，design §6，AC12–AC14），隔离库 jogeoai_admin_tenants_test：
/// 到期计划的物化（冻结留下跳过时隙、计划不停用，恢复后从下一个时隙继续）、已落库的待处理时隙（API 与 App）、
/// 建 Run 与冻结并发、对账在冻结时不改任何东西、恢复后不补建 App 即时时隙（手动 App 补采不受限）、国内网页采集建 Run；
/// 另有一个用例钉住低频 App 目标恢复后采集一次当前周期的行为（AC13，2026-12-11 确认的口径）。
/// 每个用例只用自己新建的租户，结束时删除该租户的全部行。物化是全库范围的：常规时隙用 2000 年的日期，排在库里其他到期计划之前，
/// 断言只看本用例自己的计划。未设置 JOGEOAI_ADMIN_TENANTS_TEST_CONNECTION 时跳过，绝不使用业务库。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class TenantFreezeScheduleSqlTests(ITestOutputHelper output)
{
    private const string MainName = PromptMonitoringIdentity.ScheduleName;
    private const string NightName = PromptMonitoringIdentity.NightScheduleName;
    private const string AppName = PromptMonitoringIdentity.AppScheduleName;
    private const string EveningName = PromptMonitoringIdentity.AppEveningScheduleName;
    private const string CustomName = "tenant-freeze-custom";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly SiteTargetWrite GeminiTwice = new("cloro", "gemini", "scraped", "US", "en-US", true, null, MonitoringFrequency.TwiceDaily);
    private static readonly CloroVisibilityTarget ChatGptTarget = new("cloro", "chatgpt", "en-US", "US");

    /// <summary>一个用例的租户：新建在隔离库里，用例结束时连同它的全部行一起删除。</summary>
    private sealed class Scope
    {
        private readonly List<Guid> tenants = [];

        public AdminTenantsSql F { get; } = new();
        public string Cs => F.Connection;

        public async Task<Guid> TenantAsync(decimal credits = 1000m)
        {
            var tenant = await F.CreateTenantAsync("冻结自动任务测试");
            tenants.Add(tenant);
            await F.ExecAsync("UPDATE credit_accounts SET available_credits = @credits, lifetime_granted = @credits WHERE tenant_id = UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString()), ("@credits", credits));
            return tenant;
        }

        public Task FreezeAsync(Guid tenant) => F.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        public Task RestoreAsync(Guid tenant) => F.SetTenantStatusAsync(tenant, TenantStatuses.Active);

        public async Task CleanupAsync()
        {
            foreach (var tenant in tenants) await AppSiteTargetsSqlTests.DeleteTenantAsync(Cs, tenant);
        }
    }

    private static async Task IsolatedAsync(Func<Scope, Task> body)
    {
        var scope = new Scope();
        try { await body(scope); }
        finally { await scope.CleanupAsync(); }
    }

    private static DateTimeOffset Y2K(int day, int hour, int minute) => new(2000, 1, day, hour, minute, 0, TimeSpan.Zero);

    private sealed record PlanRow(Guid Id, string Enabled, string Version, string? NextSlotAt, string Snapshot);

    private static async Task<Dictionary<string, PlanRow>> PlansAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
                SELECT name, BIN_TO_UUID(id), IF(enabled, 'on', 'off'), version, DATE_FORMAT(next_slot_at, '%Y-%m-%d %H:%i:%s'),
                       CAST(selection_snapshot AS CHAR)
                FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString())))
            .ToDictionary(row => row[0]!, row => new PlanRow(Guid.Parse(row[1]!), row[2]!, row[3]!, row[4], row[5]!), StringComparer.Ordinal);

    // Every column a reconcile or a materialization could move, one line per plan of the brand.
    private static async Task<string[]> PlanFingerprintsAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', name, IF(enabled, 'on', 'off'), version, COALESCE(DATE_FORMAT(next_slot_at, '%Y-%m-%d %H:%i:%s'), '-'),
                       time_zone, missed_slots, DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f'), CAST(selection_snapshot AS CHAR))
                FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY name, id;
                """, ("@site", site.ToString()))).Select(row => row[0]!).ToArray();

    // Every column a reconcile could move, one line per target of the brand.
    private static async Task<string[]> TargetRowsAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', provider, engine, IF(enabled, 'on', 'off'),
                       COALESCE(DATE_FORMAT(monitoring_enabled_at, '%Y-%m-%d %H:%i:%s.%f'), '-'), frequency,
                       COALESCE(DATE_FORMAT(frequency_anchor, '%Y-%m-%d'), '-'), DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f'))
                FROM site_targets WHERE site_id = UUID_TO_BIN(@site) ORDER BY provider, engine, id;
                """, ("@site", site.ToString()))).Select(row => row[0]!).ToArray();

    private sealed record SlotRow(Guid Id, string Key, string Status, string? SkipCode, string? SkipMessage, Guid? RunId);

    // Slots of one plan in the order they were written.
    private static async Task<SlotRow[]> SlotsAsync(string cs, Guid plan)
        => (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(id), local_slot_key, status, skip_code, skip_message, BIN_TO_UUID(run_id)
                FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) ORDER BY created_at, local_slot_key;
                """, ("@plan", plan.ToString())))
            .Select(row => new SlotRow(Guid.Parse(row[0]!), row[1]!, row[2]!, row[3], row[4], row[5] is { } run ? Guid.Parse(run) : null)).ToArray();

    // The year-2000 slots only: starting monitoring at the real clock may have left an instant slot with today's key.
    private static async Task<SlotRow[]> RegularSlotsAsync(string cs, Guid plan)
        => (await SlotsAsync(cs, plan)).Where(slot => slot.Key.StartsWith("2000", StringComparison.Ordinal)).ToArray();

    private static async Task<long> CountAsync(string cs, string sql, Guid tenant)
        => await AppCycleRunSqlTests.CountAsync(cs, sql, ("@tenant", tenant.ToString()));

    // Everything a collection could leave behind for the tenant, with both sides of the credit account.
    private static async Task<string> FootprintAsync(string cs, Guid tenant)
    {
        var account = (await RowsAsync(cs, "SELECT available_credits, reserved_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString())))[0];
        return string.Join("|",
            "runs=" + await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "checks=" + await CountAsync(cs, "SELECT COUNT(*) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "providerTasks=" + await CountAsync(cs, "SELECT COUNT(*) FROM provider_tasks t JOIN visibility_runs r ON r.id = t.run_id WHERE r.tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "collectorTasks=" + await CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "reservations=" + await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "items=" + await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            "ledger=" + await CountAsync(cs, "SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant),
            $"available={account[0]}", $"reserved={account[1]}");
    }

    private static Task ParkSlotsAsync(string cs, Guid site)
        => ExecAsync(cs, """
            UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id SET s.status = 'skipped', s.skip_code = 'TEST_PARKED'
            WHERE p.site_id = UUID_TO_BIN(@site) AND s.status = 'pending';
            """, ("@site", site.ToString()));

    // Parks the brand's pending slots and moves them out of the way: a key and a creation time in the year 2000, so that "a slot
    // with this second's instant key" and "the latest App slot" are decided only by the slots the case writes afterwards.
    private static Task ParkAndBackdateSlotsAsync(string cs, Guid site)
        => ExecAsync(cs, """
            UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
            SET s.status = 'skipped', s.skip_code = 'TEST_PARKED', s.local_slot_key = '20000101T000000', s.created_at = '2000-01-01 00:00:00'
            WHERE p.site_id = UUID_TO_BIN(@site) AND s.status = 'pending';
            """, ("@site", site.ToString()));

    // Saving an App target anchors it to today; whether its current cycle has started would then depend on the time of day.
    private static Task AnchorAppTargetsAsync(string cs, Guid site, DateOnly anchor)
        => ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = @anchor WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';",
            ("@site", site.ToString()), ("@anchor", anchor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    // The cases that reconcile at the real clock must not depend on the time of day: a regular slot that becomes due while
    // the case runs (09:11 or 21:11 in the plan's zone) would stop every instant slot. Moves the brand's next slots one day on.
    private static Task PostponeRegularSlotsAsync(string cs, Guid site)
        => ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = next_slot_at + INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site) AND next_slot_at IS NOT NULL;",
            ("@site", site.ToString()));

    private static Task DueAtAsync(string cs, Guid plan, string utc)
        => ExecAsync(cs, "UPDATE collection_schedules SET enabled = TRUE, next_slot_at = @at WHERE id = UUID_TO_BIN(@id);",
            ("@id", plan.ToString()), ("@at", utc));

    private static Task InsertPendingSlotAsync(string cs, Guid plan, string key, CollectionScheduleSelection selection)
        => ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, status, missed_slots, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), @key, @selection, 'pending', 0, UTC_TIMESTAMP(6));
            """, ("@id", Guid.NewGuid().ToString()), ("@plan", plan.ToString()), ("@key", key), ("@selection", JsonSerializer.Serialize(selection, Web)));

    // A slot of the plan written now, the way materialization writes a skipped slot.
    private static Task InsertSkippedSlotAsync(string cs, Guid plan, string key, string code)
        => ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
            SELECT UUID_TO_BIN(@id), id, @key, selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'skipped', @code, 'fixture'
            FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@id", Guid.NewGuid().ToString()), ("@plan", plan.ToString()), ("@key", key), ("@code", code));

    // The plan's pending slots as the Worker reads them.
    private static async Task<PendingCollectionSlot[]> PendingAsync(CollectionScheduleStore schedules, Guid plan)
        => (await schedules.GetPendingSlotsAsync(100)).Where(slot => slot.ScheduleId == plan).ToArray();

    private sealed record ApiBrand(Guid Site, Guid Prompt, Guid Plan, CollectionScheduleSelection Selection);

    // A brand with an enabled chatgpt target, one prompt and an enabled user-defined daily plan whose next slot is far away.
    private static async Task<ApiBrand> SeedApiBrandAsync(string cs, CollectionScheduleStore schedules, Guid tenant, string name)
    {
        var site = await SeedBrandAsync(cs, tenant, name, follows: false, locale: "zh-CN", created: "2026-06-10");
        await SeedTargetAsync(cs, tenant, site, "cloro", "chatgpt", "US", "en-US", enabled: true);
        var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var selection = new CollectionScheduleSelection([prompt], [ChatGptTarget]);
        var plan = await schedules.CreateAsync(new CreateCollectionScheduleCommand(tenant, site, CustomName, "daily", null, "09:00", "UTC", selection));
        await DueAtAsync(cs, plan.Id, "2099-01-01 09:00:00");
        return new(site, prompt, plan.Id, selection);
    }

    private static void AssertFrozen(CollectorStoreException exception)
        => Assert.Equal((TenantFreeze.Code, 403, TenantFreeze.Message), (exception.Code, exception.StatusCode, exception.Message));

    private sealed record Due(string Name, string FirstDueUtc, string FrozenKey, string NextDueUtc, string NextKey, string AfterNextUtc);

    // The five plans of the brand, each due once on 2000-01-03 and once on 2000-01-04 (brand zone Asia/Shanghai, custom plan UTC).
    private static readonly Due[] Calendar =
    [
        new(NightName, "2000-01-02 16:05:00", "20000103T0005", "2000-01-03 16:05:00", "20000104T0005", "2000-01-04 16:05:00"),
        new(MainName, "2000-01-03 01:01:00", "20000103T0901", "2000-01-04 01:01:00", "20000104T0901", "2000-01-05 01:01:00"),
        new(AppName, "2000-01-03 01:11:00", "20000103T0911", "2000-01-04 01:11:00", "20000104T0911", "2000-01-05 01:11:00"),
        new(CustomName, "2000-01-03 09:00:00", "20000103T0900", "2000-01-04 09:00:00", "20000104T0900", "2000-01-05 09:00:00"),
        new(EveningName, "2000-01-03 13:11:00", "20000103T2111", "2000-01-04 13:11:00", "20000104T2111", "2000-01-05 13:11:00"),
    ];

    /// <summary>
    /// AC12 / AC13：冻结期间到期的 4 个自动计划（主、夜间、App、App 晚间）和 1 个自定义计划各留下一条 skipped + TENANT_FROZEN，
    /// 计划保持启用、快照与版本不变、只推进下一时隙；没有 Run、没有预占、没有待处理时隙，品牌的采集目标也没有被对账改动。
    /// 恢复后下一个到期时隙照常物化并建立 Run，冻结那天的时隙没有被补采。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task DuePlansOfAFrozenTenantEachLeaveOneSkippedSlotStayEnabledAndResumeAfterRestore() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await SeedBrandAsync(cs, tenant, "冻结物化", follows: false, locale: "zh-CN", created: "2026-06-10");
        await rig.PutAsync(site, ChatGpt, GeminiTwice, AppCycleRunSqlTests.App("doubao", MonitoringFrequency.TwiceDaily));
        var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await rig.Service.EnsureAsync(tenant, site);
        await rig.Schedules.CreateAsync(new CreateCollectionScheduleCommand(tenant, site, CustomName, "daily", null, "09:00", "UTC",
            new CollectionScheduleSelection([prompt], [ChatGptTarget])));
        // Starting monitoring at the real clock queued an App instant slot; this case drives the regular slots only.
        await ParkSlotsAsync(cs, site);
        // Every target was enabled long before the year-2000 slots, and the App target's cycle starts on 2000-01-03.
        await ExecAsync(cs, """
            UPDATE site_targets SET monitoring_enabled_at = '1999-01-01 00:00:00' WHERE site_id = UUID_TO_BIN(@site) AND enabled = TRUE;
            UPDATE site_targets SET frequency_anchor = '2000-01-03' WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';
            """, ("@site", site.ToString()));
        var plans = await PlansAsync(cs, site);
        Assert.Equal(Calendar.Select(due => due.Name).Order(StringComparer.Ordinal), plans.Keys.Order(StringComparer.Ordinal));
        foreach (var due in Calendar) await DueAtAsync(cs, plans[due.Name].Id, due.FirstDueUtc);
        var before = await PlansAsync(cs, site);
        Assert.All(before.Values, plan => Assert.Equal("on", plan.Enabled));
        var footprint = await FootprintAsync(cs, tenant);
        var targets = await TargetRowsAsync(cs, site);
        var planIds = before.Values.Select(plan => plan.Id).ToHashSet();

        // Frozen: every due plan leaves one skipped slot and moves on to its next nominal time.
        await scope.FreezeAsync(tenant);
        Assert.True(await rig.Schedules.MaterializeDueSlotsAsync(Y2K(3, 13, 12), 100) >= Calendar.Length);
        var frozen = await PlansAsync(cs, site);
        foreach (var due in Calendar)
        {
            var slot = Assert.Single(await RegularSlotsAsync(cs, before[due.Name].Id));
            Assert.Equal((due.FrozenKey, "skipped", TenantFreeze.Code, TenantFreeze.SlotMessage, (Guid?)null),
                (slot.Key, slot.Status, slot.SkipCode, slot.SkipMessage, slot.RunId));
            // Still enabled, same snapshot and version: only the next slot moved.
            Assert.Equal(before[due.Name] with { NextSlotAt = due.NextDueUtc }, frozen[due.Name]);
        }
        Assert.Equal(footprint, await FootprintAsync(cs, tenant));
        Assert.Equal(targets, await TargetRowsAsync(cs, site));
        Assert.DoesNotContain(await rig.Schedules.GetPendingSlotsAsync(100), slot => planIds.Contains(slot.ScheduleId));
        // Nothing is due any more: a second pass at the same moment writes nothing for these plans.
        await rig.Schedules.MaterializeDueSlotsAsync(Y2K(3, 13, 12), 100);
        foreach (var due in Calendar) Assert.Single(await RegularSlotsAsync(cs, before[due.Name].Id));

        // Restored: the next due slot of every plan is planned as usual and gets its run; the frozen day is not collected again.
        await scope.RestoreAsync(tenant);
        Assert.True(await rig.Schedules.MaterializeDueSlotsAsync(Y2K(4, 13, 12), 100) >= Calendar.Length);
        var resumed = await PlansAsync(cs, site);
        foreach (var due in Calendar)
        {
            var plan = before[due.Name].Id;
            var slots = await RegularSlotsAsync(cs, plan);
            Assert.Equal(new[] { due.FrozenKey, due.NextKey }, slots.Select(slot => slot.Key).ToArray());
            Assert.Equal(("pending", (string?)null, (Guid?)null), (slots[1].Status, slots[1].SkipCode, slots[1].RunId));
            Assert.Equal(("on", due.AfterNextUtc), (resumed[due.Name].Enabled, resumed[due.Name].NextSlotAt));

            var pending = Assert.Single(await PendingAsync(rig.Schedules, plan));
            Assert.Equal(due.NextKey, pending.LocalSlotKey);
            Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
            slots = await RegularSlotsAsync(cs, plan);
            Assert.Equal("completed", slots[1].Status);
            Assert.NotNull(slots[1].RunId);
            Assert.Equal($"schedule:{plan:N}:{due.NextKey}", (await RowsAsync(cs,
                "SELECT idempotency_key FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", slots[1].RunId!.Value.ToString())))[0][0]);
            Assert.Equal(("skipped", TenantFreeze.Code, (Guid?)null), (slots[0].Status, slots[0].SkipCode, slots[0].RunId));
        }
        // Five runs since the restore: three API runs with a reservation each, two App cycle runs with their collector tasks.
        Assert.Equal(5, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key LIKE 'schedule:%';", tenant));
        Assert.Equal(3, await CountAsync(cs, """
            SELECT COUNT(*) FROM monitoring_credit_reservations r JOIN visibility_runs v ON v.tenant_id = r.tenant_id AND v.id = r.run_id
            WHERE v.tenant_id = UUID_TO_BIN(@tenant) AND v.idempotency_key LIKE 'schedule:%';
            """, tenant));
        Assert.Equal(2, await CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);", tenant));
    });

    /// <summary>
    /// 三态里的第三态不变：租户是其他非 active 状态，或者品牌已归档（哪怕租户只是冻结），到期计划仍被永久停用，不写时隙。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task APlanOfADisabledTenantOrAnArchivedBrandIsStillDisabledForGood() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var schedules = new CollectionScheduleStore(scope.F.Database);
        var disabledTenant = await scope.TenantAsync();
        var disabled = await SeedApiBrandAsync(cs, schedules, disabledTenant, "停用的租户");
        var frozenTenant = await scope.TenantAsync();
        var archived = await SeedApiBrandAsync(cs, schedules, frozenTenant, "冻结租户里归档的品牌");
        var versions = new Dictionary<Guid, int>();
        foreach (var brand in new[] { disabled, archived })
        {
            await DueAtAsync(cs, brand.Plan, "2000-01-03 09:00:00");
            versions[brand.Plan] = int.Parse((await PlansAsync(cs, brand.Site))[CustomName].Version, CultureInfo.InvariantCulture);
        }

        await scope.F.SetTenantStatusAsync(disabledTenant, "disabled");
        await scope.FreezeAsync(frozenTenant);
        await ExecAsync(cs, "UPDATE sites SET status = 'archived' WHERE id = UUID_TO_BIN(@site);", ("@site", archived.Site.ToString()));
        await schedules.MaterializeDueSlotsAsync(Y2K(3, 9, 1), 100);

        foreach (var brand in new[] { disabled, archived })
        {
            var plan = (await PlansAsync(cs, brand.Site))[CustomName];
            Assert.Equal(("off", (string?)null, (versions[brand.Plan] + 1).ToString(CultureInfo.InvariantCulture)),
                (plan.Enabled, plan.NextSlotAt, plan.Version));
            Assert.Empty(await SlotsAsync(cs, brand.Plan));
        }
    });

    /// <summary>
    /// AC12 / AC14：已落库的待处理时隙在租户冻结后处理——还没有 Run 的以 skipped + TENANT_FROZEN 结束（不是 SCHEDULE_DISABLED），
    /// 不建 Run、不预占；冻结前 Run 已经提交的属于在途，照常以 completed 关联原 Run。恢复后新的时隙照常建 Run。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task APendingSlotOfAFrozenTenantIsSkippedUnlessItsRunAlreadyExists() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var schedules = new CollectionScheduleStore(scope.F.Database);
        var runs = new CloroVisibilityStore(scope.F.Database);
        var brand = await SeedApiBrandAsync(cs, schedules, tenant, "冻结待处理时隙");
        const string withoutRun = "20990101T0900", withRun = "20990102T0900", afterRestore = "20990103T0900";
        await InsertPendingSlotAsync(cs, brand.Plan, withoutRun, brand.Selection);
        await InsertPendingSlotAsync(cs, brand.Plan, withRun, brand.Selection);
        // The second slot's run was committed before the freeze (a Worker that stopped between the run and the slot update).
        var committed = await runs.CreateRunAsync(CollectionScheduleStore.SlotRunCommand(tenant, brand.Site, brand.Plan, CustomName, withRun, brand.Selection));
        var footprint = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=1|", footprint, StringComparison.Ordinal);
        Assert.Contains("|reservations=1|", footprint, StringComparison.Ordinal);

        await scope.FreezeAsync(tenant);
        var pending = (await PendingAsync(schedules, brand.Plan)).ToDictionary(slot => slot.LocalSlotKey, StringComparer.Ordinal);
        Assert.False(await schedules.ProcessSlotAsync(pending[withoutRun], runs));
        Assert.True(await schedules.ProcessSlotAsync(pending[withRun], runs));
        var slots = (await SlotsAsync(cs, brand.Plan)).ToDictionary(slot => slot.Key, StringComparer.Ordinal);
        Assert.Equal(("skipped", TenantFreeze.Code, TenantFreeze.SlotMessage, (Guid?)null),
            (slots[withoutRun].Status, slots[withoutRun].SkipCode, slots[withoutRun].SkipMessage, slots[withoutRun].RunId));
        Assert.Equal(("completed", (Guid?)committed.RunId), (slots[withRun].Status, slots[withRun].RunId));
        // No second run, no second reservation, the balance did not move; the plan is still enabled.
        Assert.Equal(footprint, await FootprintAsync(cs, tenant));
        Assert.Equal("on", (await PlansAsync(cs, brand.Site))[CustomName].Enabled);
        Assert.Empty(await PendingAsync(schedules, brand.Plan));

        // Restored: the same kind of slot creates its run and its reservation again.
        await scope.RestoreAsync(tenant);
        await InsertPendingSlotAsync(cs, brand.Plan, afterRestore, brand.Selection);
        Assert.True(await schedules.ProcessSlotAsync(Assert.Single(await PendingAsync(schedules, brand.Plan)), runs));
        var resumed = Assert.Single(await SlotsAsync(cs, brand.Plan), slot => slot.Key == afterRestore);
        Assert.Equal("completed", resumed.Status);
        Assert.NotNull(resumed.RunId);
        var after = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=2|", after, StringComparison.Ordinal);
        Assert.Contains("|reservations=2|", after, StringComparison.Ordinal);
    });

    /// <summary>
    /// AC12：建 Run 与冻结事务并发 25 轮。两者都先取租户行的排他锁，所以每一轮只有两种结果：Run 与预占都在，或者 403 TENANT_FROZEN 且两者都不在。
    /// 每 5 轮有一轮是冻结事务先拿到锁、建 Run 在锁上等待（提交后必须读到 frozen）；其余各轮同时起跑，冻结一侧错开 0–9 毫秒。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task CreatingARunWhileTheTenantIsBeingFrozenNeverLeavesARunWithoutItsReservationOrTheReverse() => IsolatedAsync(async scope =>
    {
        const int rounds = 25;
        var (cs, f) = (scope.Cs, scope.F);
        var tenant = await scope.TenantAsync();
        var runs = new CloroVisibilityStore(f.Database);
        var brand = await SeedApiBrandAsync(cs, new CollectionScheduleStore(f.Database), tenant, "冻结并发");
        var arg = ("@tenant", (object?)tenant.ToString());

        async Task<bool> TryCreateAsync(string key)
        {
            try
            {
                await runs.CreateRunAsync(new CreateCloroVisibilityRunCommand(tenant, brand.Site, [brand.Prompt], [ChatGptTarget], key,
                    "user:tenant-freeze-race", RequireEnabledTargets: true, ChargeMonitoringCredits: true));
                return true;
            }
            catch (CollectorStoreException exception) when (exception.Code == TenantFreeze.Code)
            {
                AssertFrozen(exception);
                return false;
            }
        }

        // The freeze as the admin store does it: lock the tenant row, then change the status in the same transaction.
        async Task FreezeAsync(Func<Task>? whileLocked = null)
        {
            await using var connection = await f.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (var lockRow = new MySqlCommand("SELECT status FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", connection, tx))
            {
                lockRow.Parameters.AddWithValue("@tenant", tenant.ToString());
                Assert.Equal(TenantStatuses.Active, (string?)await lockRow.ExecuteScalarAsync());
            }
            if (whileLocked is not null) await whileLocked();
            await using (var update = new MySqlCommand(
                "UPDATE tenants SET status = @status, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", connection, tx))
            {
                update.Parameters.AddWithValue("@status", TenantStatuses.Frozen);
                update.Parameters.AddWithValue("@tenant", tenant.ToString());
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            }
            await tx.CommitAsync();
        }

        async Task<(long Runs, long Reservations)> StateAsync(string key) => (
            await f.ScalarAsync("SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;", arg, ("@key", key)),
            await f.ScalarAsync("""
                SELECT COUNT(*) FROM monitoring_credit_reservations r JOIN visibility_runs v ON v.tenant_id = r.tenant_id AND v.id = r.run_id
                WHERE v.tenant_id = UUID_TO_BIN(@tenant) AND v.idempotency_key = @key;
                """, arg, ("@key", key)));

        // Without a freeze the run and its reservation are both there: the checks below can see either of them.
        var baseline = $"tenant-freeze-race-baseline-{Guid.NewGuid():N}";
        Assert.True(await TryCreateAsync(baseline));
        Assert.Equal((1L, 1L), await StateAsync(baseline));

        var (created, rejected, waited) = (1L, 0L, 0L);
        for (var round = 0; round < rounds; round++)
        {
            var key = $"tenant-freeze-race-{round}-{Guid.NewGuid():N}";
            bool ok;
            if (round % 5 == 0)
            {
                // The freeze holds the tenant row first; the run creation starts, waits for the row and must then read 'frozen'.
                Task<bool>? create = null;
                await FreezeAsync(async () =>
                {
                    create = Task.Run(() => TryCreateAsync(key));
                    await Task.Delay(200);
                    Assert.False(create.IsCompleted);
                });
                ok = await create!;
                Assert.False(ok);
                waited++;
            }
            else
            {
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var delay = round % 4 * 3;
                var create = Task.Run(async () => { await start.Task; return await TryCreateAsync(key); });
                var freeze = Task.Run(async () => { await start.Task; await Task.Delay(delay); await FreezeAsync(); });
                start.SetResult();
                await Task.WhenAll(create, freeze);
                ok = await create;
            }
            Assert.Equal(TenantStatuses.Frozen, await f.TenantStatusAsync(tenant));
            Assert.Equal(ok ? (1L, 1L) : (0L, 0L), await StateAsync(key));
            if (ok) created++; else rejected++;
            await scope.RestoreAsync(tenant);
        }

        output.WriteLine($"runs created {created} (baseline included), refused {rejected}, of which the freeze held the row first {waited}");
        Assert.Equal(rounds + 1, created + rejected);
        Assert.True(rejected >= waited, $"created {created}, rejected {rejected}, waited {waited}");
        // The account agrees with the runs: one reservation and one ledger entry per run, nothing held for a refused one.
        var price = PromptMonitoringPricing.UnitPrice;
        Assert.Equal(created, await f.ScalarAsync("SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);", arg));
        Assert.Equal(created, await f.ScalarAsync("SELECT COUNT(*) FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant);", arg));
        Assert.Equal(created, await f.ScalarAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND entry_type = 'reserve';", arg));
        Assert.Equal($"{1000m - price * created:0.000}|{price * created:0.000}", string.Join("|", (await RowsAsync(cs,
            "SELECT available_credits, reserved_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", arg))[0]));
    });

    /// <summary>
    /// AC12 / AC13（App 渠道）：冻结后处理待处理的 App 时隙，以 skipped + TENANT_FROZEN 结束，不建周期 Run 和采集任务；
    /// 冻结期间的对账什么都不改；恢复后的自动对账确实执行了（快照刷新），但不补建即时时隙；
    /// 下一个常规 App 时隙之后限制自行解除，即时时隙照常展开成周期 Run。手动补采见下一个用例。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task AnAppSlotOfAFrozenTenantIsSkippedAndRestoreDoesNotCollectTheSkippedCycle() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "冻结 App", AppCycleRunSqlTests.App("doubao", MonitoringFrequency.Daily));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = (await rig.Service.EnsureAsync(tenant, site)).AppSchedule!.Id;
        await PostponeRegularSlotsAsync(cs, site);
        // Starting monitoring queued the brand's first cycle as an instant slot; nothing is collected yet.
        var instant = Assert.Single(await PendingAsync(rig.Schedules, plan));
        Assert.True(AppTestSlots.IsAppInstant(instant));
        var nothing = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=0|checks=0|providerTasks=0|collectorTasks=0|", nothing, StringComparison.Ordinal);

        // Frozen: the pending App slot is consumed without a run.
        await scope.FreezeAsync(tenant);
        Assert.False(await rig.Schedules.ProcessSlotAsync(instant, rig.Runs));
        var skipped = Assert.Single(await SlotsAsync(cs, plan));
        Assert.Equal((instant.Id, "skipped", TenantFreeze.Code, TenantFreeze.SlotMessage, (Guid?)null),
            (skipped.Id, skipped.Status, skipped.SkipCode, skipped.SkipMessage, skipped.RunId));
        Assert.Equal(nothing, await FootprintAsync(cs, tenant));

        // Frozen: a new prompt would refresh the plan snapshot and queue an instant slot; no reconcile entry point does either.
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var plansWhileFrozen = await PlanFingerprintsAsync(cs, site);
        await Task.Delay(1100); // instant keys are per second
        await AppMonitoringPlan.ReconcileAsync(rig.Database, tenant, site, true, false, default);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        await rig.Service.GetAsync(tenant, site);
        Assert.Equal(plansWhileFrozen, await PlanFingerprintsAsync(cs, site));
        Assert.Single(await SlotsAsync(cs, plan));

        // Restored: the reconcile runs again (both prompts are in the snapshot now) and still queues nothing, because the
        // plan's latest slot was skipped while the tenant was frozen.
        await scope.RestoreAsync(tenant);
        var versionBefore = (await PlansAsync(cs, site))[AppName].Version;
        await rig.Service.SyncAppPlanAsync(tenant, site);
        var refreshed = (await PlansAsync(cs, site))[AppName];
        Assert.NotEqual(versionBefore, refreshed.Version);
        Assert.Equal(2, JsonSerializer.Deserialize<CollectionScheduleSelection>(refreshed.Snapshot, Web)!.PromptIds.Count);
        Assert.Single(await SlotsAsync(cs, plan));
        Assert.Equal(nothing, await FootprintAsync(cs, tenant));

        // The next regular App slot (here one with nothing due) is newer than the frozen one: the stop is lifted by itself.
        await InsertSkippedSlotAsync(cs, plan, "20000103T0911", AutomaticMonitoringSelection.NotDueCode);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        var queued = Assert.Single(await PendingAsync(rig.Schedules, plan));
        Assert.True(AppTestSlots.IsAppInstant(queued));
        Assert.Equal(3, (await SlotsAsync(cs, plan)).Length);
        // Collection continues: the instant slot expands into a cycle run with one task per prompt.
        Assert.True(await rig.Schedules.ProcessSlotAsync(queued, rig.Runs));
        Assert.StartsWith("runs=1|checks=2|providerTasks=0|collectorTasks=2|", await FootprintAsync(cs, tenant), StringComparison.Ordinal);
    });

    /// <summary>
    /// design §6.4（手动 App 补采不受冻结跳过的限制）：冻结跳过 App 时隙、恢复之后，自动对账仍不补建即时时隙，
    /// 而用户手动发起的 App 补采被接受：插入一条补采时隙（排队时不建 Run、不动积分），由 Worker 展开成周期 Run（积分在领取时逐条预留）。
    /// 补采时隙比冻结跳过的时隙新，自动对账的限制随之解除：补采排入的组合仍算覆盖，对账不会重复排队；之后新增的提问照常得到即时时隙。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task AfterRestoreAManualAppBackfillIsAcceptedWhileTheReconcileStillQueuesNothing() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "冻结后补采", AppCycleRunSqlTests.App("doubao", MonitoringFrequency.Daily));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var plan = (await rig.Service.EnsureAsync(tenant, site)).AppSchedule!.Id;
        await PostponeRegularSlotsAsync(cs, site);
        // A backfill only queues platforms whose current cycle has started; with the anchor of a target saved today that would
        // depend on whether the case runs before or after 09:11.
        await AnchorAppTargetsAsync(cs, site, new DateOnly(2000, 1, 3));
        var nothing = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=0|checks=0|providerTasks=0|collectorTasks=0|reservations=0|items=0|ledger=0|", nothing, StringComparison.Ordinal);

        // Frozen: the brand's pending App slot (its first cycle) is skipped. Restored: the automatic reconcile queues nothing.
        await scope.FreezeAsync(tenant);
        Assert.False(await rig.Schedules.ProcessSlotAsync(Assert.Single(await PendingAsync(rig.Schedules, plan)), rig.Runs));
        Assert.Equal(TenantFreeze.Code, Assert.Single(await SlotsAsync(cs, plan)).SkipCode);
        await scope.RestoreAsync(tenant);
        await Task.Delay(1100); // instant keys are per second
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.Single(await SlotsAsync(cs, plan));

        // The manual backfill is accepted: both missing pairs in one backfill slot. Queueing creates no run and moves no credit.
        var backfill = await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, tenant, site, true,
            CollectionCoverageRules.BackfillKeyDigest(tenant, $"tenant-freeze-{Guid.NewGuid():N}"), default);
        Assert.NotNull(backfill);
        Assert.Equal((CollectionBackfillAppStatus.Queued, (string?)null, 2, false),
            (backfill.Status, backfill.ReasonCode, backfill.PairCount, backfill.Replayed));
        var queued = Assert.Single(await PendingAsync(rig.Schedules, plan));
        Assert.Equal(backfill.SlotId, queued.Id);
        Assert.True(AppTestSlots.IsAppInstant(queued));
        Assert.Equal(2, (await SlotsAsync(cs, plan)).Length);
        Assert.Equal(nothing, await FootprintAsync(cs, tenant));
        // While it is pending the reconcile adds nothing next to it.
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.Equal(2, (await SlotsAsync(cs, plan)).Length);

        // The Worker expands the backfill slot: one cycle run, one task per prompt, nothing reserved before a task is leased.
        Assert.True(await rig.Schedules.ProcessSlotAsync(queued, rig.Runs));
        var collected = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=1|checks=2|providerTasks=0|collectorTasks=2|reservations=0|items=0|ledger=0|", collected, StringComparison.Ordinal);

        // After the backfill slot the latest App slot is no longer the frozen one, so the automatic stop is over. The pairs the
        // backfill queued are covered: neither the Worker's own reconcile after the slot nor this one queues them again.
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.Equal(2, (await SlotsAsync(cs, plan)).Length);
        Assert.Equal(collected, await FootprintAsync(cs, tenant));
        // A prompt added now gets its instant slot as usual, for that prompt only.
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "家庭理财软件推荐？", 3);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        var instant = Assert.Single(await PendingAsync(rig.Schedules, plan));
        Assert.True(AppTestSlots.IsAppInstant(instant));
        Assert.True(await rig.Schedules.ProcessSlotAsync(instant, rig.Runs));
        Assert.StartsWith("runs=2|checks=3|providerTasks=0|collectorTasks=3|", await FootprintAsync(cs, tenant), StringComparison.Ordinal);
    });

    /// <summary>
    /// 补采时隙排队之后、Worker 展开之前团队被冻结：时隙以 skipped + TENANT_FROZEN 结束，不建 Run（D6：没有 Run 的待处理时隙一律跳过）。
    /// 同一幂等键的重放原样返回这条被跳过的时隙，原因码 TENANT_FROZEN（App 补采结果里这个原因码只有这一个来源）；
    /// 恢复后换一个幂等键，补采照常排队，不受那条冻结跳过的时隙影响。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task ABackfillSlotFrozenBeforeItIsExpandedIsSkippedAndOnlyItsReplayReportsTenantFrozen() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "补采后冻结", AppCycleRunSqlTests.App("doubao", MonitoringFrequency.Daily));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = (await rig.Service.EnsureAsync(tenant, site)).AppSchedule!.Id;
        await PostponeRegularSlotsAsync(cs, site);
        await AnchorAppTargetsAsync(cs, site, new DateOnly(2000, 1, 3));
        // The first cycle's instant slot is not part of this case.
        await ParkAndBackdateSlotsAsync(cs, site);
        var nothing = await FootprintAsync(cs, tenant);

        var digest = CollectionCoverageRules.BackfillKeyDigest(tenant, $"tenant-freeze-{Guid.NewGuid():N}");
        var queued = await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, tenant, site, true, digest, default);
        Assert.Equal((CollectionBackfillAppStatus.Queued, 1, false), (queued!.Status, queued.PairCount, queued.Replayed));

        await scope.FreezeAsync(tenant);
        var pending = Assert.Single(await PendingAsync(rig.Schedules, plan));
        Assert.Equal(queued.SlotId, pending.Id);
        Assert.False(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        var skipped = Assert.Single(await SlotsAsync(cs, plan), slot => slot.Id == pending.Id);
        Assert.Equal(("skipped", TenantFreeze.Code, TenantFreeze.SlotMessage, (Guid?)null),
            (skipped.Status, skipped.SkipCode, skipped.SkipMessage, skipped.RunId));
        Assert.Equal(nothing, await FootprintAsync(cs, tenant));

        // Restored: the same key returns the skipped slot as it stands; a new key queues the pair again.
        await scope.RestoreAsync(tenant);
        var replay = await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, tenant, site, true, digest, default);
        Assert.Equal((CollectionBackfillAppStatus.Skipped, TenantFreeze.Code, queued.SlotId, true, TenantFreeze.SlotMessage),
            (replay!.Status, replay.ReasonCode, replay.SlotId, replay.Replayed, replay.Message));
        await Task.Delay(1100); // the skipped backfill slot holds the key of its second
        var again = await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, tenant, site, true,
            CollectionCoverageRules.BackfillKeyDigest(tenant, $"tenant-freeze-{Guid.NewGuid():N}"), default);
        Assert.Equal((CollectionBackfillAppStatus.Queued, (string?)null, 1, false), (again!.Status, again.ReasonCode, again.PairCount, again.Replayed));
        Assert.NotEqual(queued.SlotId, again.SlotId);
        Assert.Equal(again.SlotId, Assert.Single(await PendingAsync(rig.Schedules, plan)).Id);
        Assert.Equal(nothing, await FootprintAsync(cs, tenant));
    });

    /// <summary>
    /// AC13（App 晚间计划）：冻结期间跳过的是 21:11 的晚间时隙时，App 计划自己最近的时隙并不是 TENANT_FROZEN，
    /// 但恢复后的第一次对账同样不能补建即时时隙（2次/天 的组合在 21:11 之后恰好没有覆盖）；下一个常规 App 时隙之后解除。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task AFrozenEveningSlotAlsoKeepsTheFirstReconcileAfterRestoreFromQueueingAnInstantSlot() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "冻结 App 晚间", AppCycleRunSqlTests.App("doubao", MonitoringFrequency.TwiceDaily));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = (await rig.Service.EnsureAsync(tenant, site)).AppSchedule!.Id;
        var evening = (await AppCycleRunSqlTests.EveningPlanAsync(cs, site))!.Value.Id;
        await PostponeRegularSlotsAsync(cs, site);
        // The App plan's own latest slot ends for another reason, so its pair is not covered by any task.
        await ParkSlotsAsync(cs, site);
        // In exactly this state a reconcile queues an instant slot for the uncovered pair (instant keys are per second).
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.True(AppTestSlots.IsAppInstant(Assert.Single(await PendingAsync(rig.Schedules, plan))));
        await ParkSlotsAsync(cs, site);
        Assert.Equal(2, (await SlotsAsync(cs, plan)).Length);

        // The only change: the slot materialization writes for the evening plan while the tenant is frozen (see the first case).
        await InsertSkippedSlotAsync(cs, evening, "20000103T2111", TenantFreeze.Code);
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.Equal(2, (await SlotsAsync(cs, plan)).Length);
        Assert.Empty(await PendingAsync(rig.Schedules, plan));

        // The next regular App slot is newer than the frozen evening slot: the instant slot is queued again.
        await InsertSkippedSlotAsync(cs, plan, "20000104T0911", AutomaticMonitoringSelection.NotDueCode);
        await Task.Delay(1100);
        await rig.Service.SyncAppPlanAsync(tenant, site);
        Assert.True(AppTestSlots.IsAppInstant(Assert.Single(await PendingAsync(rig.Schedules, plan))));
    });

    // One brand on the real calendar of its App plan. "nextDay" is the latest 09:11 slot that has passed, "dueDay" the day before
    // it, a due day of every target; the cycle before that one started on the anchor, periodDays earlier. The anchor day is
    // collected, dueDay is materialized with the tenant frozen or not, the tenant is restored, and nextDay is materialized and
    // processed the way the Worker does. Reports the two slots, the platforms of the instant slot the Worker's own pass left
    // behind and those of the instant slot one more reconcile queues ("-" for none); one check per platform named.
    private static async Task<string> FrozenDueDayAsync(Scope scope, bool freeze, int periodDays, params SiteTargetWrite[] targets)
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "冻结到期日", targets);
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var plan = (await rig.Service.EnsureAsync(tenant, site)).AppSchedule!.Id;
        // The instant slot of starting monitoring is not part of the case: the cycles below are driven by regular slots.
        await ParkAndBackdateSlotsAsync(cs, site);

        // Five minutes of margin: no regular slot becomes due while the case runs.
        var zone = CollectionScheduleCalendar.ParseTimeZone((await RowsAsync(cs,
            "SELECT time_zone FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);", ("@plan", plan.ToString())))[0][0]!);
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(5), zone).DateTime;
        var nextDay = DateOnly.FromDateTime(local).AddDays(TimeOnly.FromDateTime(local) < AppCycleRules.MorningSlotTime ? -1 : 0);
        var dueDay = nextDay.AddDays(-1);
        var anchor = dueDay.AddDays(-periodDays);
        await AnchorAppTargetsAsync(cs, site, anchor);

        // Materializes the plan's 09:11 slot of that day and, when it is left pending, processes it like the Worker.
        async Task<string> RegularSlotAsync(DateOnly day)
        {
            var at = AppCycleCalendar.SlotUtc(day, zone);
            await DueAtAsync(cs, plan, at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            await rig.Schedules.MaterializeDueSlotsAsync(at, 100);
            var key = AppCycleCalendar.SlotKey(day);
            if ((await PendingAsync(rig.Schedules, plan)).SingleOrDefault(slot => slot.LocalSlotKey == key) is { } pending)
                await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
            var slot = Assert.Single(await SlotsAsync(cs, plan), slot => slot.Key == key);
            return slot.Status == "skipped" ? $"skipped:{slot.SkipCode}" : slot.Status;
        }

        // Processes the plan's pending instant slot, if there is one, and names the platform of every check of its run.
        async Task<string> InstantRunAsync()
        {
            var instant = (await PendingAsync(rig.Schedules, plan)).SingleOrDefault(AppTestSlots.IsAppInstant);
            if (instant is null) return "-";
            Assert.True(await rig.Schedules.ProcessSlotAsync(instant, rig.Runs));
            var run = Assert.Single(await SlotsAsync(cs, plan), slot => slot.Id == instant.Id).RunId!.Value;
            return string.Join(",", (await RowsAsync(cs, "SELECT engine FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) ORDER BY engine;",
                ("@run", run.ToString()))).Select(row => row[0]!));
        }

        Assert.Equal("completed", await RegularSlotAsync(anchor));
        if (freeze) await scope.FreezeAsync(tenant);
        var due = await RegularSlotAsync(dueDay);
        if (freeze) await scope.RestoreAsync(tenant);
        var next = await RegularSlotAsync(nextDay);
        var byWorker = await InstantRunAsync();
        if (byWorker != "-") await Task.Delay(1100); // instant keys are per second
        await rig.Service.SyncAppPlanAsync(tenant, site);
        var byReconcile = await InstantRunAsync();
        if (byWorker != "-" || byReconcile != "-")
        {
            // One instant slot is all there is: its tasks cover the pairs until the target's next due slot.
            await Task.Delay(1100);
            await rig.Service.SyncAppPlanAsync(tenant, site);
            Assert.Empty(await PendingAsync(rig.Schedules, plan));
            // Creating the run reserved nothing: App credits are reserved per check when a collector leases its task.
            Assert.Contains("|reservations=0|items=0|ledger=0|", await FootprintAsync(cs, tenant), StringComparison.Ordinal);
        }
        return $"dueDay={due} nextDay={next} instantAfterWorkerPass={byWorker} instantAfterReconcile={byReconcile}";
    }

    /// <summary>
    /// AC13（2026-12-11 确认的口径）：频率低于每天的 App 目标，到期时隙在冻结期被跳过的，恢复后最多采集一次当前周期。
    /// 最初的验收标准写的是「App 计划的对账也不会补建」；第 2 段检查时重现了下面的行为，用户接受后 AC13 按它改写，产品代码未为此改动。
    /// 用例名里的 CurrentBehaviour 是当时留下的，保留不改。
    /// 采集频率低于每天的 App 目标（每2天1次、每3天1次、1次/周）的到期时隙落在冻结期被跳过；恢复后的下一条常规 App 时隙对它是
    /// MONITORING_NOT_DUE，这条较新的时隙使「最近一条 App 时隙是 TENANT_FROZEN 就不插即时时隙」的限制失效，
    /// 之后的第一次对账为它插入即时时隙：被跳过的那个周期晚一天起被采集一次（每个「提问 × 平台」一条检测，积分在领取时预留；只有这一条即时时隙）。
    /// 对照组：同样的低频目标没有冻结时，到期日正常采集，之后的对账不插即时时隙；1次/天 的目标被冻结跳过后，下一条常规时隙到期并正常采集，没有即时时隙。
    /// 同一品牌既有 1次/天 又有 1次/周 的目标时不需要任何人打开页面：Worker 处理完恢复后的第一条常规时隙，紧接着的对账就为 1次/周 的平台插入即时时隙。
    /// 以后如果决定堵上，把下面三行「frozen」低频结果和混合品牌一行里的平台名改成 "-"。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task CurrentBehaviourALowFrequencyAppCycleSkippedWhileFrozenIsCollectedByAnInstantSlotAfterTheNextRegularSlot() => IsolatedAsync(async scope =>
    {
        const string frozen = "skipped:" + TenantFreeze.Code, notDue = "skipped:" + AutomaticMonitoringSelection.NotDueCode;
        static SiteTargetWrite Doubao(MonitoringFrequency frequency) => AppCycleRunSqlTests.App("doubao", frequency);
        var kimiWeekly = AppCycleRunSqlTests.App("kimi", MonitoringFrequency.Weekly);
        var observed = new List<string>();
        async Task ObserveAsync(string label, bool freeze, int periodDays, params SiteTargetWrite[] targets)
            => observed.Add($"{label}: {await FrozenDueDayAsync(scope, freeze, periodDays, targets)}");

        (MonitoringFrequency Frequency, int PeriodDays)[] lowFrequencies =
            [(MonitoringFrequency.EveryOtherDay, 2), (MonitoringFrequency.EveryThreeDays, 3), (MonitoringFrequency.Weekly, 7)];
        foreach (var (frequency, periodDays) in lowFrequencies)
        {
            var name = MonitoringFrequencyRules.ToStorage(frequency);
            await ObserveAsync($"{name} active", false, periodDays, Doubao(frequency));
            await ObserveAsync($"{name} frozen", true, periodDays, Doubao(frequency));
        }
        await ObserveAsync("daily frozen", true, 1, Doubao(MonitoringFrequency.Daily));
        await ObserveAsync("daily+weekly active", false, 7, Doubao(MonitoringFrequency.Daily), kimiWeekly);
        await ObserveAsync("daily+weekly frozen", true, 7, Doubao(MonitoringFrequency.Daily), kimiWeekly);

        Assert.Equal(new[]
        {
            // Never frozen: the due day is collected, the next day has nothing due, no instant slot follows.
            // Frozen on the due day: nothing due the next day either, and the next reconcile collects the skipped cycle after all.
            $"every_other_day active: dueDay=completed nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=-",
            $"every_other_day frozen: dueDay={frozen} nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=doubao",
            $"every_three_days active: dueDay=completed nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=-",
            $"every_three_days frozen: dueDay={frozen} nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=doubao",
            $"weekly active: dueDay=completed nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=-",
            $"weekly frozen: dueDay={frozen} nextDay={notDue} instantAfterWorkerPass=- instantAfterReconcile=doubao",
            // A daily target: the skipped day is never collected; the next day is due and collected by its own slot.
            $"daily frozen: dueDay={frozen} nextDay=completed instantAfterWorkerPass=- instantAfterReconcile=-",
            // Daily and weekly on one brand: the Worker's reconcile after the next day's slot queues the weekly platform itself.
            "daily+weekly active: dueDay=completed nextDay=completed instantAfterWorkerPass=- instantAfterReconcile=-",
            $"daily+weekly frozen: dueDay={frozen} nextDay=completed instantAfterWorkerPass=kimi instantAfterReconcile=-",
        }, observed);
    });

    /// <summary>
    /// D8 / design §6.2：对账在冻结期间不改采集目标的启用边界、计划快照和版本，也不建计划、不插时隙；恢复后的对账照常生效。
    /// 对账读取租户状态不取租户行锁：另一个事务持有租户行的排他锁时，三个对账入口都不等待。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task ReconcileChangesNothingForAFrozenTenantAndNeverWaitsForTheTenantRow() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await SeedBrandAsync(cs, tenant, "冻结对账", follows: false, locale: "zh-CN", created: "2026-06-10");
        await rig.PutAsync(site, ChatGpt, AppCycleRunSqlTests.App("doubao", MonitoringFrequency.Daily));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await rig.Service.EnsureAsync(tenant, site);

        // The tenant row is held exclusively by another transaction (the freeze does this): no reconcile waits for it.
        await using (var holder = await scope.F.OpenAsync())
        await using (var tx = await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await using (var lockRow = new MySqlCommand("SELECT id FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", holder, tx))
            {
                lockRow.Parameters.AddWithValue("@tenant", tenant.ToString());
                Assert.NotNull(await lockRow.ExecuteScalarAsync());
            }
            var limit = TimeSpan.FromSeconds(10);
            await AutomaticMonitoringSelection.ReconcileAsync(rig.Database, tenant, site, default).WaitAsync(limit);
            await AutomaticMonitoringSelection.ReconcileNightScheduleAsync(rig.Database, tenant, site, default).WaitAsync(limit);
            await AppMonitoringPlan.ReconcileAsync(rig.Database, tenant, site, true, false, default).WaitAsync(limit);
            await tx.RollbackAsync();
        }

        // Frozen: a target the plan does not know yet (no activation boundary) and a new prompt are waiting for a reconcile.
        await scope.FreezeAsync(tenant);
        await ExecAsync(cs, """
            INSERT INTO site_targets (id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,monitoring_enabled_at,created_at,updated_at)
            VALUES (UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'cloro','gemini','scraped','US','en-US',@key,TRUE,NULL,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()),
            ("@key", ManagementStore.MonitoringTargetKey("cloro", "gemini", "scraped", "US", "en-US")));
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        var targets = await TargetRowsAsync(cs, site);
        var plans = await PlanFingerprintsAsync(cs, site);
        var slots = await CountAsync(cs, """
            SELECT COUNT(*) FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id WHERE p.tenant_id = UUID_TO_BIN(@tenant);
            """, tenant);
        Assert.Contains(targets, row => row.StartsWith("cloro|gemini|on|-|", StringComparison.Ordinal));

        await AutomaticMonitoringSelection.ReconcileAsync(rig.Database, tenant, site, default);
        await AutomaticMonitoringSelection.ReconcileNightScheduleAsync(rig.Database, tenant, site, default);
        await AppMonitoringPlan.ReconcileAsync(rig.Database, tenant, site, true, false, default);
        await rig.Service.GetAsync(tenant, site);
        Assert.Equal(targets, await TargetRowsAsync(cs, site));
        Assert.Equal(plans, await PlanFingerprintsAsync(cs, site));
        Assert.Equal(slots, await CountAsync(cs, """
            SELECT COUNT(*) FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id WHERE p.tenant_id = UUID_TO_BIN(@tenant);
            """, tenant));

        // Restored: the same read reconciles both plans (new activation boundary, both snapshots refreshed).
        var before = await PlansAsync(cs, site);
        await scope.RestoreAsync(tenant);
        await rig.Service.GetAsync(tenant, site);
        Assert.DoesNotContain(await TargetRowsAsync(cs, site), row => row.StartsWith("cloro|gemini|on|-|", StringComparison.Ordinal));
        var after = await PlansAsync(cs, site);
        Assert.NotEqual(before[MainName].Version, after[MainName].Version);
        Assert.NotEqual(before[AppName].Version, after[AppName].Version);
    });

    /// <summary>
    /// design §5.5：国内网页采集建 Run 在租户行锁内读到 frozen 即 403 TENANT_FROZEN，不留下任何行（同一幂等键的重放也一样）；
    /// 其他状态此处不检查，行为与改动前一致。
    /// </summary>
    [AdminTenantsDatabaseFact]
    public Task TheDomesticCollectorCreatesNoRunForAFrozenTenant() => IsolatedAsync(async scope =>
    {
        var cs = scope.Cs;
        var tenant = await scope.TenantAsync();
        var site = await SeedBrandAsync(cs, tenant, "冻结网页采集", follows: false, locale: "zh-CN", created: "2026-06-10");
        var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var web = new DomesticCollectorStore(scope.F.Database);
        CreateVisibilityRunCommand Command(string key)
            => new(tenant, site, [prompt], [new CollectorPlatformSelection("doubao", "doubao.consumer_web")], key);

        var first = $"tenant-freeze-web-{Guid.NewGuid():N}";
        var created = await web.CreateRunAsync(Command(first));
        var footprint = await FootprintAsync(cs, tenant);
        Assert.StartsWith("runs=1|checks=1|providerTasks=0|collectorTasks=1|", footprint, StringComparison.Ordinal);

        await scope.FreezeAsync(tenant);
        AssertFrozen(await Assert.ThrowsAsync<CollectorStoreException>(() => web.CreateRunAsync(Command($"tenant-freeze-web-{Guid.NewGuid():N}"))));
        // The status is read right after the tenant lock, before the idempotent replay (the same order as the API run store).
        AssertFrozen(await Assert.ThrowsAsync<CollectorStoreException>(() => web.CreateRunAsync(Command(first))));
        Assert.Equal(footprint, await FootprintAsync(cs, tenant));

        // Any other status is not checked by this store, exactly as before the freeze existed.
        await scope.F.SetTenantStatusAsync(tenant, "disabled");
        await web.CreateRunAsync(Command($"tenant-freeze-web-{Guid.NewGuid():N}"));
        Assert.StartsWith("runs=2|checks=2|providerTasks=0|collectorTasks=2|", await FootprintAsync(cs, tenant), StringComparison.Ordinal);

        await scope.RestoreAsync(tenant);
        Assert.Equal(created.RunId, (await web.CreateRunAsync(Command(first))).RunId);
        Assert.StartsWith("runs=2|", await FootprintAsync(cs, tenant), StringComparison.Ordinal);
    });
}
