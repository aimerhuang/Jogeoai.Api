using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>094 的计划处理、重放、回滚与再次执行，以及转换后的数据由新版代码真实展开一轮（PRD 第 8 节第 6 条，AC8、AC12）。</summary>
public sealed partial class PlatformConversionSqlTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");

    private static string Selection(IEnumerable<Guid> prompts, params (string Channel, string Engine)[] targets) => System.Text.Json.JsonSerializer.Serialize(
        new CollectionScheduleSelection(prompts.ToArray(), targets.Select(t => new CloroVisibilityTarget(Provider(t.Channel, t.Engine), t.Engine,
            t.Channel == "cloro" ? "en-US" : "zh-CN", t.Channel == "cloro" ? "US" : "CN", "{}")).ToArray()),
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    [AppChannelMySqlFact]
    public Task PlansFollowTheLeadPlanThroughRunReplayRollbackAndRunAgain() => PreparedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        async Task<Guid> Brand(string name, params string[] apps)
        {
            var site = await BrandAsync(cs, tenant, name);
            foreach (var engine in apps) await TargetAsync(cs, tenant, site, "app", engine);
            return site;
        }
        // Main plan first, then the App plan, then the web plan.
        var full = await Brand("主计划", "doubao", "deepseek");
        await PlanAsync(cs, tenant, full, Main, next: "2099-01-01 04:01:00");
        var fullApp = await PlanAsync(cs, tenant, full, AppPlan, next: "2099-02-02 05:01:00", time: "13:01");
        await PlanAsync(cs, tenant, full, WebPlan, next: "2099-03-03 06:01:00");
        var fullSlot = await SlotAsync(cs, fullApp, "20260620T1201");
        var paused = await Brand("已暂停", "doubao");
        await PlanAsync(cs, tenant, paused, Main, enabled: false);
        await PlanAsync(cs, tenant, paused, AppPlan, enabled: false);
        var appOnly = await Brand("只有 App 计划", "doubao");
        await PlanAsync(cs, tenant, appOnly, AppPlan, next: "2099-04-04 07:30:00", zone: "Asia/Tokyo", time: "16:30");
        // No platform left on, but monitoring is running: without a main plan only the domestic plan can ever collect again.
        var idle = await Brand("没有启用的平台");
        await TargetAsync(cs, tenant, idle, "app", "doubao", enabled: false);
        await PlanAsync(cs, tenant, idle, AppPlan, next: "2099-05-05 04:01:00");
        var foreign = await Brand("只有国外平台");
        await TargetAsync(cs, tenant, foreign, "cloro", "chatgpt");
        await PlanAsync(cs, tenant, foreign, Main);
        var foreignBefore = await RowAsync(cs, "SELECT target_config_version, (SELECT GROUP_CONCAT(id, version) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site)) FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);", ("@site", foreign.ToString()));

        await RunFileAsync(cs, Migration);
        Assert.Equal(["app:v1|0|13:01|Asia/Shanghai|-", "domestic:v1|1|12:01|Asia/Shanghai|2099-01-01 04:01", "v1|1|12:01|Asia/Shanghai|2099-01-01 04:01", "web:v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, full));
        Assert.Equal(["app:v1|0|12:01|Asia/Shanghai|-", "domestic:v1|0|12:01|Asia/Shanghai|-", "v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, paused));
        Assert.Equal(["app:v1|0|16:30|Asia/Tokyo|-", "domestic:v1|1|16:30|Asia/Tokyo|2099-04-04 07:30"], await PlansAsync(cs, appOnly));
        Assert.Equal(["app:v1|0|12:01|Asia/Shanghai|-", "domestic:v1|1|12:01|Asia/Shanghai|2099-05-05 04:01"], await PlansAsync(cs, idle));
        Assert.Equal(["v1|1|12:01|Asia/Shanghai|2099-01-01 04:01"], await PlansAsync(cs, foreign));
        Assert.Equal(foreignBefore, await RowAsync(cs, "SELECT target_config_version, (SELECT GROUP_CONCAT(id, version) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site)) FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);", ("@site", foreign.ToString())));
        Assert.Equal($"skipped|{PlatformRouteRules.PlanRetiredCode}", await RowAsync(cs, "SELECT status, skip_code FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", fullSlot.ToString())));

        // Replay: nothing moves, not even with new configuration of the old kind lying around.
        await TargetAsync(cs, tenant, foreign, "api", "doubao");
        var converted = await DumpAsync(cs);
        await RunFileAsync(cs, Migration);
        Assert.Equal(converted, await DumpAsync(cs));
        await ExecAsync(cs, "DELETE FROM site_targets WHERE provider = 'doubao_api';");

        // The customer goes on: one platform off, another less often, monitoring of a brand paused, a new brand made by the new version.
        await ExecAsync(cs, """
            UPDATE site_targets SET enabled = FALSE WHERE site_id = UUID_TO_BIN(@full) AND provider = 'domestic_platform' AND engine = 'doubao';
            UPDATE site_targets SET frequency = 'weekly', frequency_anchor = '2026-07-01' WHERE site_id = UUID_TO_BIN(@full) AND provider = 'domestic_platform' AND engine = 'deepseek';
            UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL WHERE site_id = UUID_TO_BIN(@only);
            """, ("@full", full.ToString()), ("@only", appOnly.ToString()));
        var created = await Brand("新品牌");
        await ExecAsync(cs, """
            INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, frequency, frequency_anchor, created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'domestic_platform', 'kimi', 'platform', 'CN', 'zh-CN', @key, TRUE, 'daily', '2026-07-02', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", created.ToString()), ("@key", Key("platform", "kimi")));
        await PlanAsync(cs, tenant, created, DomesticPlan, next: "2099-06-06 04:01:00");
        var domesticSlot = await SlotAsync(cs, Guid.Parse(await RowAsync(cs, "SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;", ("@site", idle.ToString()), ("@name", DomesticPlan))), "20260701T1201");

        await RunFileAsync(cs, Rollback);
        Assert.False(await ConvertedAsync(cs));
        Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM site_targets WHERE provider = 'domestic_platform';"));
        // Turned off after the release: stays off. The frequency is the current one, not the one before the conversion.
        Assert.Equal(["app_collector:deepseek"], await EnabledAsync(cs, full));
        Assert.Equal("weekly|2026-07-01", await RowAsync(cs, "SELECT frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND enabled;", ("@site", full.ToString())));
        Assert.Equal(["app:v1|1|12:01|Asia/Shanghai|2099-01-01 04:01", "domestic:v1|0|12:01|Asia/Shanghai|-", "v1|1|12:01|Asia/Shanghai|2099-01-01 04:01", "web:v1|1|12:01|Asia/Shanghai|2099-01-01 04:01"], await PlansAsync(cs, full));
        Assert.Equal(["app:v1|0|12:01|Asia/Shanghai|-", "domestic:v1|0|12:01|Asia/Shanghai|-", "v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, paused));
        Assert.Equal(["app:v1|0|16:30|Asia/Tokyo|-", "domestic:v1|0|16:30|Asia/Tokyo|-"], await PlansAsync(cs, appOnly));
        Assert.Equal(["app:v1|1|12:01|Asia/Shanghai|2099-05-05 04:01", "domestic:v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, idle));
        // kimi's primary is the closed web channel, so its backup is written; without a main plan the App plan leads.
        Assert.Equal(["app_collector:kimi"], await EnabledAsync(cs, created));
        Assert.Equal(["app:v1|1|12:01|Asia/Shanghai|2099-06-06 04:01", "domestic:v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, created));
        Assert.Equal(["v1|1|12:01|Asia/Shanghai|2099-01-01 04:01"], await PlansAsync(cs, foreign));
        Assert.Equal("skipped|SCHEDULE_DISABLED", await RowAsync(cs, "SELECT status, skip_code FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", domesticSlot.ToString())));
        var rolledBack = await DumpAsync(cs);
        await RunFileAsync(cs, Rollback);
        Assert.Equal(rolledBack, await DumpAsync(cs));

        // Run again: the kept domestic plans are aligned with the plans of today, including a round time changed in between.
        await ExecAsync(cs, "UPDATE collection_schedules SET local_time = '13:05', next_slot_at = IF(enabled, '2099-07-07 05:05:00', NULL) WHERE name <> @domestic;", ("@domestic", DomesticPlan));
        await RunFileAsync(cs, Migration);
        Assert.True(await ConvertedAsync(cs));
        Assert.Equal(["deepseek:1:weekly:2026-07-01", "doubao:0:daily:-"], await PlatformsAsync(cs, full));
        foreach (var site in new[] { full, idle, created })
            Assert.Contains("domestic:v1|1|13:05|Asia/Shanghai|2099-07-07 05:05", await PlansAsync(cs, site));
        Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM (SELECT site_id, name FROM collection_schedules GROUP BY site_id, name HAVING COUNT(*) > 1) d;"));
        Assert.Equal("", string.Join(',', await EnabledAsync(cs, full)));
    });

    [AppChannelMySqlFact]
    public Task PendingMainAndCustomSlotsStopTheConversionUntilTheyAreDone() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: true, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await TargetAsync(cs, tenant, site, "api", "doubao");
        await TargetAsync(cs, tenant, site, "cloro", "chatgpt");
        // Frozen selections of the official API and a foreign platform.
        var mixed = Selection([prompt], ("cloro", "chatgpt"), ("api", "doubao"));
        var main = await PlanAsync(cs, tenant, site, Main, selection: mixed);
        var custom = await PlanAsync(cs, tenant, site, "每周对比", selection: mixed);
        var web = await PlanAsync(cs, tenant, site, WebPlan);
        var slots = new[] { await SlotAsync(cs, main, "20260620T1201"), await SlotAsync(cs, custom, "20260620T1201") };
        var webSlot = await SlotAsync(cs, web, "20260620T1201");
        foreach (var slot in slots)
        {
            var before = await DumpAsync(cs);
            Assert.Contains("pending slots of main or custom schedules", await RefusedAsync(cs), StringComparison.Ordinal);
            Assert.Equal(before, await DumpAsync(cs));
            await ExecAsync(cs, "UPDATE schedule_slots SET status = 'completed' WHERE id = UUID_TO_BIN(@id);", ("@id", slot.ToString()));
        }
        // The web plan's own pending slot does not hold it up.
        await RunFileAsync(cs, Migration);
        Assert.Equal("PLAN_RETIRED", await RowAsync(cs, "SELECT skip_code FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", webSlot.ToString())));
        Assert.Equal("2", await RowAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE status = 'completed';"));
    });

    [AppChannelMySqlFact]
    public Task CustomPlansKeepTheirForeignTargetsAndStopWhenNothingIsLeft() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: true, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        foreach (var engine in new[] { "doubao", "kimi" }) await TargetAsync(cs, tenant, site, "api", engine);
        await TargetAsync(cs, tenant, site, "cloro", "chatgpt");
        await TargetAsync(cs, tenant, site, "cloro", "perplexity");
        var mixed = await PlanAsync(cs, tenant, site, "混选", selection: Selection([prompt], ("api", "doubao"), ("cloro", "chatgpt"), ("api", "kimi"), ("cloro", "perplexity")));
        var emptied = await PlanAsync(cs, tenant, site, "只有国内", selection: Selection([prompt], ("api", "doubao"), ("api", "kimi")));
        var stopped = await PlanAsync(cs, tenant, site, "早已停用", enabled: false, selection: Selection([prompt], ("api", "doubao")));
        var foreign = await PlanAsync(cs, tenant, site, "只有国外", selection: Selection([prompt], ("cloro", "chatgpt")));
        const string Row = "SELECT enabled, version, COALESCE(next_slot_at, '-'), selection_snapshot FROM collection_schedules WHERE id = UUID_TO_BIN(@id);";
        var (stoppedBefore, foreignBefore, emptiedBefore) = (await RowAsync(cs, Row, ("@id", stopped.ToString())), await RowAsync(cs, Row, ("@id", foreign.ToString())), await RowAsync(cs, Row, ("@id", emptied.ToString())));

        Assert.Equal(("无需确认", "4 停采", "无需确认"), ((await ItemAsync(cs, mixed))["分组"][2..], (await ItemAsync(cs, emptied))["分组"], (await ItemAsync(cs, stopped))["分组"][2..]));
        Assert.DoesNotContain(await PreviewAsync(cs), item => item["对象标识"] == foreign.ToString());
        Assert.Contains("1 items", await RefusedAsync(cs), StringComparison.Ordinal);
        await ConfirmAsync(cs, await ItemAsync(cs, emptied), "keep_disabled");
        await RunFileAsync(cs, Migration);

        async Task<CollectionScheduleView> View(Guid id) => (await new CollectionScheduleStore(new MySqlDatabase(cs)).ListAsync(tenant, site, null, 50)).Items.Single(plan => plan.Id == id);
        var trimmed = await View(mixed);
        Assert.Equal((true, 6, "cloro:chatgpt cloro:perplexity", 1, prompt), (trimmed.Enabled, trimmed.Version,
            string.Join(' ', trimmed.Selection.Targets.Select(t => $"{t.Provider}:{t.Engine}")), trimmed.Selection.SampleCount, Assert.Single(trimmed.Selection.PromptIds)));
        Assert.Equal("2099-01-01 04:01:00", trimmed.NextSlotAt!.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Assert.Equal(emptiedBefore.Replace("True|5|2099-01-01 04:01:00.000000", "False|6|-", StringComparison.Ordinal), await RowAsync(cs, Row, ("@id", emptied.ToString())));
        Assert.Equal(stoppedBefore, await RowAsync(cs, Row, ("@id", stopped.ToString())));
        Assert.Equal(foreignBefore, await RowAsync(cs, Row, ("@id", foreign.ToString())));

        // The new version runs the mixed plan's next slot with its foreign targets.
        var rig = Build(cs, tenant);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2099-01-01 04:01:00' WHERE id = UUID_TO_BIN(@id);", ("@id", mixed.ToString()));
        var slot = await MaterializedAsync(rig, mixed);
        await rig.Schedules.ProcessSlotAsync(slot, rig.Runs);
        Assert.Equal("completed", await RowAsync(cs, "SELECT status FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", slot.Id.ToString())));

        // Rollback leaves them alone: the old version runs a plan only when every target is enabled, and the official API never is after it.
        var plans = await LinesAsync(cs, "SELECT CONCAT_WS('|', name, enabled, version, selection_snapshot) FROM collection_schedules WHERE name NOT LIKE 'jogeoai:%' ORDER BY name;");
        await RunFileAsync(cs, Rollback);
        Assert.Equal(plans, await LinesAsync(cs, "SELECT CONCAT_WS('|', name, enabled, version, selection_snapshot) FROM collection_schedules WHERE name NOT LIKE 'jogeoai:%' ORDER BY name;"));
        // The original selections stay available to the operator.
        Assert.Equal(["2", "4"], await LinesAsync(cs, "SELECT JSON_LENGTH(selection_snapshot, '$.targets') FROM platform_conversion_schedules ORDER BY 1;"));
    });

    private static async Task<PendingCollectionSlot> MaterializedAsync(Rig rig, Guid plan)
    {
        await rig.Schedules.MaterializeDueSlotsAsync(new DateTimeOffset(2099, 1, 1, 4, 2, 0, TimeSpan.Zero), 20);
        return Assert.Single(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
    }

    [AppChannelMySqlFact]
    public Task SystemTenantsAreLeftAlone() => PreparedAsync(async (cs, _) =>
    {
        // The public ranking keeps asking the official API.
        var tenant = PublicRankingDefinition.TenantId;
        var site = Guid.Parse(await RowAsync(cs, "SELECT BIN_TO_UUID(id) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) LIMIT 1;", ("@tenant", tenant.ToString())));
        var before = "";
        try
        {
            await TargetAsync(cs, tenant, site, "api", "doubao");
            var plan = await PlanAsync(cs, tenant, site, "榜单", selection: Selection([Guid.NewGuid()], ("api", "doubao")));
            await SlotAsync(cs, plan, "20260620T1201");
            before = await DumpAsync(cs, withState: false);
            Assert.Empty(await PreviewAsync(cs));
            await RunFileAsync(cs, Migration);
            Assert.True(await ConvertedAsync(cs));
            Assert.Equal(before, await DumpAsync(cs, withState: false));
            await RunFileAsync(cs, Rollback);
            Assert.Equal(before, await DumpAsync(cs, withState: false));
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE s FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id WHERE p.tenant_id = UUID_TO_BIN(@tenant);
                DELETE FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant);
                DELETE FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, ("@tenant", tenant.ToString()));
        }
    });

    [AppChannelMySqlFact]
    public Task TheNewVersionCollectsTheConvertedBrandOnceAndTheRollbackKeepsTheChannelThatCollected() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var rig = Build(cs, tenant);
        var site = await BrandAsync(cs, tenant);
        var today = ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow);
        var prompts = new[] { await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1), await SeedPromptAsync(cs, site, "记账软件推荐", 2) };
        await ScopeAsync(cs, tenant, site, prompts[1], Key("app", "qwen"), Key("web", "qwen"), Key("app", "doubao"));
        // Both channels of three platforms, deep on App; a foreign platform and a closed official API row in the main plan's snapshot.
        foreach (var engine in new[] { "doubao", "qwen", "kimi" })
            foreach (var channel in new[] { "app", "web" })
                await TargetAsync(cs, tenant, site, channel, engine, anchor: today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), mode: channel == "app" ? "deep" : null);
        await TargetAsync(cs, tenant, site, "api", "doubao");
        await TargetAsync(cs, tenant, site, "cloro", "chatgpt");
        var main = await PlanAsync(cs, tenant, site, Main, selection: Selection(prompts, ("cloro", "chatgpt"), ("api", "doubao")));
        await PlanAsync(cs, tenant, site, AppPlan);
        await PlanAsync(cs, tenant, site, WebPlan);
        await RunFileAsync(cs, Migration);

        // The round of today, on the plans the migration wrote.
        var slotAt = AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, today, Shanghai);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE site_id = UUID_TO_BIN(@site) AND enabled;", ("@site", site.ToString()), ("@at", slotAt.UtcDateTime));
        await rig.Schedules.MaterializeDueSlotsAsync(slotAt.AddMinutes(1), 10);
        var slots = await rig.Schedules.GetPendingSlotsAsync(100);
        var domestic = Assert.Single(slots, slot => slot.ScheduleId != main && !AppCycleRules.IsInstantSlotKey(slot.LocalSlotKey));
        // The main plan's slot has no domestic target left.
        Assert.Equal(["cloro"], Assert.Single(slots, slot => slot.ScheduleId == main).Selection.Targets.Select(target => target.Provider));
        foreach (var slot in slots.OrderBy(slot => slot.Id != domestic.Id)) await rig.Schedules.ProcessSlotAsync(slot, rig.Runs);
        // One task per prompt and platform, on the primary channel, fast, 10 credits: nobody is charged 15 any more.
        Assert.Equal(["doubao|consumer_app|2|fast|10.000", "kimi|consumer_web|1|fast|10.000", "qwen|consumer_web|2|fast|10.000"], await LinesAsync(cs, """
            SELECT CONCAT_WS('|', t.platform_code, t.channel, COUNT(*), MAX(c.answer_mode), MAX(i.amount)) line
            FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id JOIN monitoring_credit_items i ON i.check_id = c.id
            WHERE c.site_id = UUID_TO_BIN(@site) GROUP BY t.platform_code, t.channel ORDER BY line;
            """, ("@site", site.ToString())));

        // qwen was answered by its backup, doubao by both channels (App once, web once); kimi has no answer yet, its earlier App answer belongs to a past period.
        await ExecAsync(cs, """
            UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 1 DAY WHERE tenant_id = UUID_TO_BIN(@tenant);
            UPDATE visibility_checks c JOIN collector_tasks t ON t.check_id = c.id SET c.status = 'succeeded', t.status = 'succeeded',
                t.channel = IF(t.platform_code = 'qwen' OR t.fair_rank = 1, 'consumer_app', 'consumer_web')
              WHERE t.tenant_id = UUID_TO_BIN(@tenant) AND t.platform_code IN ('doubao', 'qwen');
            UPDATE visibility_checks c JOIN collector_tasks t ON t.check_id = c.id SET c.status = 'succeeded', t.status = 'succeeded', t.channel = 'consumer_app',
                t.deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE
              WHERE t.tenant_id = UUID_TO_BIN(@tenant) AND t.platform_code = 'kimi';
            """, ("@tenant", tenant.ToString()));
        var history = await RowAsync(cs, "SELECT COUNT(*), SUM(amount) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
        await RunFileAsync(cs, Rollback);
        Assert.Equal(["app_collector:doubao", "app_collector:qwen", "cloro:chatgpt", "web_collector:kimi"], await EnabledAsync(cs, site));
        Assert.Equal(Keys(Key("app", "qwen"), Key("app", "doubao")), await ScopeOfAsync(cs, prompts[1]));
        Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM site_targets WHERE enabled AND answer_mode IS NOT NULL;"));
        Assert.Equal(history, await RowAsync(cs, "SELECT COUNT(*), SUM(amount) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));

        // Converted again, more answers from the web channel than from App: the web channel is the one written back.
        await RunFileAsync(cs, Migration);
        await ExecAsync(cs, """
            UPDATE collector_tasks SET channel = 'consumer_web' WHERE tenant_id = UUID_TO_BIN(@tenant) AND platform_code = 'doubao';
            """, ("@tenant", tenant.ToString()));
        await RunFileAsync(cs, Rollback);
        Assert.Equal(["app_collector:qwen", "cloro:chatgpt", "web_collector:doubao", "web_collector:kimi"], await EnabledAsync(cs, site));
        // A closed channel is never written while the other one is open.
        await RunFileAsync(cs, Migration);
        await SwitchAsync(cs, api: false, app: true, web: false);
        await RunFileAsync(cs, Rollback);
        Assert.Equal(["app_collector:doubao", "app_collector:kimi", "app_collector:qwen", "cloro:chatgpt"], await EnabledAsync(cs, site));
    });

    [AppChannelMySqlFact]
    public Task AnEmptyDatabaseIsConvertedAtOnceAnd093CanBeRolledBackOnlyAfter094() => PreparedAsync(async (cs, _) =>
    {
        Assert.Empty(await PreviewAsync(cs));
        await RunFileAsync(cs, Migration);
        Assert.True(await ConvertedAsync(cs));
        const string Rollback093 = "db/migrations/rollback/093_platform_collection_routes_rollback.sql";
        Assert.Contains("run the 094 rollback first", await RefusedAsync(cs, Rollback093), StringComparison.Ordinal);
        await ExecAsync(cs, "DROP PROCEDURE IF EXISTS jogeoai_093_platform_collection_routes_rollback;");
        // A rollback without a conversion does nothing.
        await RunFileAsync(cs, Rollback);
        var state = await RowAsync(cs, "SELECT status, rolled_back_at FROM platform_conversion_state;");
        await RunFileAsync(cs, Rollback);
        Assert.Equal(state, await RowAsync(cs, "SELECT status, rolled_back_at FROM platform_conversion_state;"));
        // Neither script leaves a procedure behind, and neither needs root: this connection is the application account.
        Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = DATABASE();"));
        Assert.DoesNotContain("root@", await RowAsync(cs, "SELECT CURRENT_USER();"), StringComparison.Ordinal);
    });
}
