using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 国内平台计划（Trellis 12-23-domestic-channel-unify-api，design §3 / §7）：每个品牌一个计划，逐平台按主备设置选渠道并在任务上记下来；
/// 两个渠道的任务互相覆盖；转换当周国内 API 已采到的组合不重采；人工排除对两个渠道生效；统一提前 30 分钟截止；固定快速回答。
/// 隔离库须已执行 001–093。用例期间把库置为「已转换」、打开 App 与网页采集开关，并为每个平台的两个渠道各放一个已启用的账号，结束时全部还原
/// （<see cref="ConvertedAsync"/>）；其他用例类仍在「未转换」的库上运行，同一集合串行，互不影响。
/// 时隙用 2000 年的日期驱动（同 <see cref="AppCycleRunSqlTests"/>）；切换时刻只在真实日期的时隙上有意义。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class PlatformCycleSqlTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly MonitoringRoundTimes Times = MonitoringRoundTimes.Default;

    // Node of the accounts seeded for one case; everything the fixture writes outside the tenant hangs on it or is restored by name.
    private const string Node = "platform-cycle-test";

    internal static Task ConvertedAsync(Func<string, Func<Task<Guid>>, Task> body) => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var switches = await RowsAsync(cs, "SELECT channel, enabled + 0 FROM collection_channel_switches;");
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM platform_conversion_state;"));
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM collector_app_bindings;"));
        try
        {
            await ExecAsync(cs, """
                INSERT INTO platform_conversion_state (id, status, converted_at) VALUES (1, 'converted', '1999-01-01');
                UPDATE collection_channel_switches SET enabled = TRUE WHERE channel IN ('app', 'web');
                INSERT INTO collector_app_nodes (node_id, token_hash, status, created_at, updated_at)
                  VALUES (@node, REPEAT('b', 64), 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, channel, account_label, app_package, status, approved_at, created_at, updated_at)
                SELECT UUID_TO_BIN(UUID()), @node, CONCAT('device-', ch.channel), p.code, ch.channel, 'a', 'pkg', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM collector_platforms p CROSS JOIN (SELECT 'app' AS channel UNION ALL SELECT 'web') ch;
                """, ("@node", Node));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
            await body(cs, seedTenant);
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM platform_conversion_state;
                DELETE FROM collector_app_bindings WHERE node_id = @node;
                DELETE FROM collector_app_nodes WHERE node_id = @node;
                DELETE FROM collector_web_platform_states;
                DELETE FROM platform_collection_routes WHERE version > 1;
                DELETE FROM platform_collection_settings WHERE version > 1;
                UPDATE collector_app_platform_states SET paused_at = NULL, pause_reason = NULL, answer_mode_control = 0;
                """, ("@node", Node));
            foreach (var row in switches)
                await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = @channel;",
                    ("@enabled", row[1] == "1"), ("@channel", row[0]));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        }
    });

    /// <summary>
    /// 把任意隔离库置为「已转换」、打开 App 与网页采集开关，并为每个平台的两个渠道各放一个已启用的账号；返回恢复原状的回调。
    /// 供其他库上需要国内平台计划的用例使用（库里可能本来就有 094 写入的转换状态与别的账号，都按原样还原）。
    /// </summary>
    internal static async Task<Func<Task>> ConvertAsync(string cs)
    {
        const string node = "platform-convert-test";
        var state = await RowsAsync(cs, "SELECT status, DATE_FORMAT(converted_at, '%Y-%m-%d %H:%i:%s.%f') FROM platform_conversion_state;");
        var switches = await RowsAsync(cs, "SELECT channel, enabled + 0 FROM collection_channel_switches;");
        await ExecAsync(cs, """
            DELETE FROM platform_conversion_state;
            INSERT INTO platform_conversion_state (id, status, converted_at) VALUES (1, 'converted', '1999-01-01');
            INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at) VALUES ('app', TRUE, NULL, UTC_TIMESTAMP(6)), ('web', TRUE, NULL, UTC_TIMESTAMP(6))
              ON DUPLICATE KEY UPDATE enabled = TRUE;
            INSERT INTO collector_app_nodes (node_id, token_hash, status, created_at, updated_at)
              VALUES (@node, REPEAT('c', 64), 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, channel, account_label, app_package, status, approved_at, created_at, updated_at)
            SELECT UUID_TO_BIN(UUID()), @node, CONCAT('device-', ch.channel), p.code, ch.channel, 'a', 'pkg', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collector_platforms p CROSS JOIN (SELECT 'app' AS channel UNION ALL SELECT 'web') ch;
            """, ("@node", node));
        ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        return async () =>
        {
            await ExecAsync(cs, """
                DELETE FROM platform_conversion_state;
                DELETE FROM collector_app_bindings WHERE node_id = @node;
                DELETE FROM collector_app_nodes WHERE node_id = @node;
                """, ("@node", node));
            foreach (var row in state)
                await ExecAsync(cs, "INSERT INTO platform_conversion_state (id, status, converted_at) VALUES (1, @status, @at);", ("@status", row[0]), ("@at", row[1]));
            await ExecAsync(cs, $"DELETE FROM collection_channel_switches WHERE channel NOT IN ({string.Join(", ", switches.Select(row => $"'{row[0]}'").DefaultIfEmpty("''"))});");
            foreach (var row in switches)
                await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = @channel;", ("@enabled", row[1] == "1"), ("@channel", row[0]));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        };
    }

    // ---- Helpers ----

    internal static Task SeedTargetsAsync(Rig rig, Guid site, MonitoringFrequency frequency, string anchor, params string[] engines)
        => SeedTargetsAsync(rig, site, frequency, anchor, DomesticPlatformDefinition.Provider, DomesticPlatformDefinition.CaptureMode, CollectionIdentity.PlatformTargetKey, engines);

    private static async Task SeedTargetsAsync(Rig rig, Guid site, MonitoringFrequency frequency, string anchor, string provider, string capture,
        Func<string, string> key, params string[] engines)
    {
        foreach (var engine in engines)
            await ExecAsync(rig.Cs, """
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled,
                    monitoring_enabled_at, answer_mode, frequency, frequency_anchor, created_at, updated_at)
                VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @provider, @engine, @capture, 'CN', 'zh-CN',
                    @key, TRUE, UTC_TIMESTAMP(6), NULL, @frequency, @anchor, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@provider", provider), ("@engine", engine),
                ("@capture", capture), ("@key", key(engine)), ("@frequency", MonitoringFrequencyRules.ToStorage(frequency)), ("@anchor", anchor));
    }

    // A brand with domestic platforms only, its prompts, and its domestic plan (created by starting monitoring; the instant slot is parked).
    internal static async Task<(Guid Site, Guid Plan, Guid[] Prompts)> BrandAsync(Rig rig, MonitoringFrequency frequency, int prompts, params string[] engines)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, "国内平台", follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedTargetsAsync(rig, site, frequency, "2000-01-03", engines);
        var ids = new Guid[prompts];
        for (var i = 0; i < prompts; i++) ids[i] = await SeedPromptAsync(rig.Cs, site, $"第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        return (site, await PlanAsync(rig, site), ids);
    }

    internal static Task ParkAsync(Rig rig, Guid site) => ExecAsync(rig.Cs, """
        UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id SET s.status = 'skipped', s.skip_code = 'TEST_PARKED'
        WHERE p.site_id = UUID_TO_BIN(@site) AND s.status = 'pending';
        """, ("@site", site.ToString()));

    internal static async Task<Guid> PlanAsync(Rig rig, Guid site, string name = PromptMonitoringIdentity.DomesticScheduleName)
        => Guid.Parse(await RowAsync(rig.Cs, "SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;",
            ("@site", site.ToString()), ("@name", name)));

    // Reconciles the plan at the real clock and expands the instant slot it inserts, if any; returns that slot (null: nothing was inserted).
    // The next regular slot is moved a day away: within 30 minutes of it no instant slot is inserted.
    internal static async Task<SlotRow?> InstantAsync(Rig rig, Guid site, Guid plan)
    {
        await Task.Delay(1100); // instant keys are per second
        await ExecAsync(rig.Cs, "UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 1 DAY WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        var pending = (await rig.Schedules.GetPendingSlotsAsync(100)).SingleOrDefault(slot => slot.ScheduleId == plan);
        if (pending is null) return null;
        Assert.True(AppCycleRules.IsInstantSlotKey(pending.LocalSlotKey));
        await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
        await ParkAsync(rig, site);
        return await SlotAsync(rig, pending.Id);
    }

    private static async Task<SlotRow> SlotAsync(Rig rig, Guid id)
    {
        var row = Assert.Single(await RowsAsync(rig.Cs, "SELECT status, skip_code, skip_message, BIN_TO_UUID(run_id) FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", id.ToString())));
        return new(id, row[0]!, row[1], row[2], row[3] is { } run ? Guid.Parse(run) : null);
    }

    // platform:channel:role:backup:reason per task of the run, by platform then prompt rank.
    internal static async Task<string> RoutesAsync(Rig rig, Guid run)
        => string.Join(' ', (await RowsAsync(rig.Cs, """
            SELECT CONCAT_WS(':', platform_code, IF(channel = 'consumer_app', 'app', 'web'), route_role, COALESCE(route_backup, '-'), COALESCE(route_reason, '-'))
            FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY platform_code, fair_rank;
            """, ("@run", run.ToString()))).Select(row => row[0]));

    internal static Task PauseAsync(string cs, string channel, string platform) => ExecAsync(cs, channel == "app"
        ? "UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = @platform;"
        : "INSERT INTO collector_web_platform_states VALUES (@platform, UTC_TIMESTAMP(6), 'operator', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));",
        ("@platform", platform));

    internal static Task ResumeAppAsync(string cs, string platform)
        => ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = NULL, pause_reason = NULL WHERE platform_code = @platform;", ("@platform", platform));

    internal static Task StopAccountAsync(string cs, string channel, string platform, string reason) => ExecAsync(cs, """
        UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = @reason
        WHERE platform_code = @platform AND channel = @channel;
        """, ("@platform", platform), ("@channel", channel), ("@reason", reason));

    private static async Task<HashSet<(Guid PromptId, string Platform)>> CoveredAsync(Rig rig, Guid site, DateTimeOffset at)
    {
        await using var c = new MySqlConnection(rig.Cs);
        await c.OpenAsync();
        return await AppCollectionStore.CoveredPairsAsync(c, null, rig.Tenant, site, at, default, channel: CycleChannel.Platform);
    }

    // ---- One plan, routed per platform ----

    [AppChannelMySqlFact]
    public Task OnePlanCollectsEachPlatformOnItsPrimaryChannelAndTheTaskKeepsItsRoute() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        // A former App row still stored as deep, and the App answer-mode switch of the platform on: both must not make anything deep.
        var site = await SeedBrandAsync(cs, rig.Tenant, "国内平台", follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao", "qwen", "ernie");
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "app_collector", "app", CollectionIdentity.AppTargetKey, "doubao");
        await ExecAsync(cs, """
            UPDATE site_targets SET enabled = FALSE, answer_mode = 'deep' WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';
            UPDATE collector_app_platform_states SET answer_mode_control = 1 WHERE platform_code = 'doubao';
            """, ("@site", site.ToString()));
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await SeedPromptAsync(cs, site, "记账软件推荐", 2);
        await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        // Only the domestic plan exists: no App plan, no web plan, no main plan.
        Assert.Equal("jogeoai:auto-prompt-monitoring:domestic:v1|daily|12:01|1", await RowAsync(cs, """
            SELECT CONCAT_WS('|', name, cadence, TIME_FORMAT(local_time, '%H:%i'), enabled) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));
        var plan = await PlanAsync(rig, site);

        // The real calendar, so that the switch time (created + 6 hours) lies before the deadline.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).DateTime);
        var slotAt = AppCycleCalendar.SlotUtc(Times, today, Shanghai);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()),
            ("@at", slotAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(slotAt.AddMinutes(1), 1));
        var pending = Assert.Single(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
        Assert.All(pending.Selection.Targets, target => Assert.True(MonitoringProviders.IsDomesticPlatform(target.Provider)));
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        var run = (await SlotAsync(rig, pending.Id)).RunId!.Value;
        var arg = ("@run", (object?)run.ToString());

        // One run target per platform, on the platform; the checks and tasks carry the channel that collects.
        Assert.Equal(new[] { "doubao", "ernie", "qwen" }.Select(engine => $"{engine}|domestic_platform|platform|{CollectionIdentity.PlatformTargetKey(engine)}|{{}}"),
            (await RowsAsync(cs, "SELECT CONCAT_WS('|', engine, provider, capture_mode, target_key, request_options) FROM run_engines WHERE run_id = UUID_TO_BIN(@run) ORDER BY engine;", arg)).Select(row => row[0]));
        Assert.Equal(
            [
                "doubao|consumer_app|-|consumer_app|app_collector|app|fast|fast|10.000",
                "ernie|consumer_web|web_node|consumer_web|web_collector|scraped|fast|-|10.000",
                "qwen|consumer_web|web_node|consumer_web|web_collector|scraped|fast|-|10.000",
            ],
            (await RowsAsync(cs, """
                SELECT DISTINCT CONCAT_WS('|', t.platform_code, t.channel, COALESCE(t.required_web_executor, '-'), e.channel, c.provider, c.capture_mode,
                       c.answer_mode, COALESCE(t.required_answer_mode, '-'), i.amount) line
                FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id JOIN collector_platform_entries e ON e.id = t.platform_entry_id
                JOIN monitoring_credit_items i ON i.check_id = c.id
                WHERE t.run_id = UUID_TO_BIN(@run) ORDER BY line;
                """, arg)).Select(row => row[0]));
        Assert.Equal("6|AI 回答采集预留|-60.000", await RowAsync(cs, """
            SELECT CONCAT_WS('|', (SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run)), l.reason, l.amount)
            FROM credit_ledger l JOIN monitoring_credit_reservations r ON r.id = l.monitoring_reservation_id WHERE r.run_id = UUID_TO_BIN(@run);
            """, arg));

        // Route of each task: the settings it was created under, the switch time only where there is a backup, one deadline for both channels.
        Assert.Equal("doubao:app:primary:web:- doubao:app:primary:web:- ernie:web:primary:-:- ernie:web:primary:-:- qwen:web:primary:app:- qwen:web:primary:app:-",
            await RoutesAsync(rig, run));
        var deadline = AppCycleCalendar.SlotUtc(Times, today.AddDays(1), Shanghai).AddMinutes(-30).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Equal([$"doubao|1|app|1|{deadline}|360", $"ernie|1|web|1|{deadline}|-", $"qwen|1|web|1|{deadline}|360"], (await RowsAsync(cs, """
            SELECT DISTINCT CONCAT_WS('|', platform_code, route_version, route_primary, citation_rule, DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s'),
                   COALESCE(TIMESTAMPDIFF(MINUTE, created_at, switch_at), '-')) line
            FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY line;
            """, arg)).Select(row => row[0]));
    });

    [AppChannelMySqlFact]
    public Task AnUnavailablePrimaryStartsOnTheBackupAndAPlatformWithoutAnyChannelIsLeftOut() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "deepseek", "doubao", "ernie", "kimi", "qwen", "zhipu_qingyan");
        // doubao paused on App; deepseek's App account only offline (comes back by itself → still the primary); zhipu's needs a login;
        // kimi has neither channel; ernie's web account is gone and it has no backup.
        await PauseAsync(cs, "app", "doubao");
        await StopAccountAsync(cs, "app", "deepseek", "device_offline");
        await StopAccountAsync(cs, "app", "zhipu_qingyan", "login_required");
        await PauseAsync(cs, "app", "kimi");
        await PauseAsync(cs, "web", "kimi");
        await StopAccountAsync(cs, "web", "ernie", "challenge_required");
        var slot = await RunSlotAsync(rig, plan, 3);
        Assert.Equal(("completed", "APP_SELECTION_TRIMMED"), (slot.Status, slot.SkipCode));
        Assert.Equal("deepseek:app:primary:web:- doubao:web:backup:web:primary_unavailable qwen:web:primary:app:- zhipu_qingyan:web:backup:web:primary_unavailable",
            await RoutesAsync(rig, slot.RunId!.Value));
        // A platform nobody can collect costs nothing.
        Assert.Equal("40.000", await RowAsync(cs, "SELECT held_credits FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);", ("@run", slot.RunId.Value.ToString())));

        // Both switches off: nothing can be collected, nothing is reserved.
        await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel IN ('app', 'web');");
        ModelVisibilityStore.Invalidate(rig.Database);
        var none = await RunSlotAsync(rig, plan, 4);
        Assert.Equal(("skipped", "APP_PLATFORM_UNAVAILABLE", "到期的国内平台当前都不可用，本时隙未提交，也未预留积分。"), (none.Status, none.SkipCode, none.SkipMessage));

        // The 国内 API switch has no say, and a tenant the App channel is not open for uses the web channel.
        await ExecAsync(cs, """
            UPDATE collection_channel_switches SET enabled = TRUE WHERE channel IN ('app', 'web');
            UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'api';
            """);
        ModelVisibilityStore.Invalidate(rig.Database);
        var closed = Build(cs, rig.Tenant, open: false);
        var web = await RunSlotAsync(closed, plan, 5);
        Assert.Equal("deepseek:web:backup:web:primary_unavailable doubao:web:backup:web:primary_unavailable qwen:web:primary:app:- zhipu_qingyan:web:backup:web:primary_unavailable",
            await RoutesAsync(closed, web.RunId!.Value));
    });

    // The only account is offline when the round starts: the task still waits on the primary channel, the device takes it once it reports ok
    // again, and one answer costs 10 credits once.
    [AppChannelMySqlFact]
    public Task AnOfflineDeviceTakesItsTaskWhenItIsBackAndTheAnswerIsChargedOnce() => AppLeaseSqlTests.PoolAsync(async (pool, seedTenant) =>
    {
        var cs = pool.Cs;
        await ExecAsync(cs, "INSERT INTO platform_conversion_state (id, status, converted_at) VALUES (1, 'converted', '1999-01-01');");
        try
        {
            var rig = Build(cs, await seedTenant());
            var (node, _) = await pool.NodeAsync("mac");
            var binding = await pool.BindAsync(node, "AVD_1", "doubao");
            await StopAccountAsync(cs, "app", "doubao", "device_offline");
            var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
            var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
            Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, run));

            await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'active', stop_reason = NULL, stopped_at = NULL WHERE id = UUID_TO_BIN(@id);", ("@id", binding.ToString()));
            var store = pool.Store(rig.Tenant);
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 60))).Task!;
            // Reserved when the slot ran; the lease reserves nothing more.
            Assert.Equal("990.000|10.000", await RowAsync(cs, "SELECT available_credits, reserved_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(AppCreditSqlTests.Result(node, task) with { DeviceId = "AVD_1" })).Disposition);
            Assert.Equal("990.000|0.000|1|captured", await RowAsync(cs, """
                SELECT available_credits, reserved_credits, (SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id),
                       (SELECT MAX(status) FROM monitoring_credit_items WHERE tenant_id = a.tenant_id)
                FROM credit_accounts a WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, ("@tenant", rig.Tenant.ToString())));
            Assert.Null(await InstantAsync(rig, site, plan));
        }
        finally { await ExecAsync(cs, "DELETE FROM platform_conversion_state;"); }
    });

    [AppChannelMySqlFact]
    public Task AFrozenTenantsSlotIsSkippedAndNothingIsWritten() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
        var pending = await MaterializeAsync(rig, plan, 3);
        await ExecAsync(cs, "UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        Assert.False(await rig.Schedules.ProcessSlotAsync(pending!, rig.Runs));
        Assert.Equal(TenantFreeze.Code, (await SlotAsync(rig, pending!.Id)).SkipCode);
        Assert.Equal("0|1", await RowAsync(cs, "SELECT (SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = p.tenant_id), enabled + 0 FROM collection_schedules p WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString())));
    });

    [AppChannelMySqlFact]
    public Task AChangedRouteTakesEffectWithTheNextRoundAndNeverCollectsAPairAgain() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.EveryThreeDays, 1, "doubao");
        // Changed half a second after the round of January 3rd (12:01 Shanghai = 04:01 UTC).
        await ExecAsync(cs, """
            INSERT INTO platform_collection_routes VALUES ('doubao', 2, 'web', 'app', FALSE, NULL, '2000-01-03 04:01:00.5');
            INSERT INTO platform_collection_settings VALUES (2, 3, NULL, '2000-01-03 04:01:00.5');
            """);
        var first = await RunSlotAsync(rig, plan, 3);
        Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, first.RunId!.Value));
        var second = await RunSlotAsync(rig, plan, 6);
        Assert.Equal("doubao:web:primary:app:-|2", $"{await RoutesAsync(rig, second.RunId!.Value)}|{await RowAsync(cs, "SELECT route_version FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", second.RunId.Value.ToString()))}");

        // At the real clock: a change made just now is not used by an instant slot (the brand's latest round was before it).
        await ExecAsync(cs, """
            UPDATE site_targets SET frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);
            INSERT INTO platform_collection_routes VALUES ('doubao', 3, 'app', 'web', FALSE, NULL, UTC_TIMESTAMP(6));
            """, ("@site", site.ToString()));
        await ExecAsync(cs, "DELETE FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var instant = await InstantAsync(rig, site, plan);
        Assert.Equal("doubao:web:primary:app:-", await RoutesAsync(rig, instant!.RunId!.Value));
        // The pair is collected on the web channel; whichever channel the settings name from now on, it is not queued again this cycle.
        await ExecAsync(cs, "UPDATE platform_collection_routes SET changed_at = '2000-01-04' WHERE version = 3;");
        Assert.Null(await InstantAsync(rig, site, plan));
        await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 9);
        Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, (await InstantAsync(rig, site, plan))!.RunId!.Value));
    });

    // ---- Coverage ----

    [AppChannelMySqlFact]
    public Task TasksOfEitherChannelCoverThePairTestRunsDoNot() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao", "qwen");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        Assert.Equal("doubao:app:primary:web:- qwen:web:primary:app:-", await RoutesAsync(rig, run));
        var now = DateTimeOffset.UtcNow;
        Assert.Equal([(prompts[0], "doubao"), (prompts[0], "qwen")], (await CoveredAsync(rig, site, now)).OrderBy(pair => pair.Platform, StringComparer.Ordinal));

        // The primaries go away: doubao would now use web and qwen App, but both pairs are covered by the other channel's task.
        await PauseAsync(cs, "app", "doubao");
        await PauseAsync(cs, "web", "qwen");
        Assert.Null(await InstantAsync(rig, site, plan));

        // An App task as the former App plan left it (no route, ending at the round itself) covers its pair all the same.
        await ExecAsync(cs, """
            UPDATE collector_tasks SET route_version = NULL, route_role = NULL, route_backup = NULL, deadline_at = deadline_at + INTERVAL 30 MINUTE
            WHERE run_id = UUID_TO_BIN(@run) AND channel = 'consumer_app';
            """, ("@run", run.ToString()));
        Assert.Null(await InstantAsync(rig, site, plan));

        // An administrator's web node test run (domestic_collector) never counts: qwen is collected, on its backup.
        await ExecAsync(cs, """
            UPDATE visibility_checks c JOIN collector_tasks t ON t.check_id = c.id SET c.provider = 'domestic_collector'
            WHERE t.run_id = UUID_TO_BIN(@run) AND t.platform_code = 'qwen';
            """, ("@run", run.ToString()));
        Assert.Equal([(prompts[0], "doubao")], await CoveredAsync(rig, site, now));
        Assert.Equal("qwen:app:backup:app:primary_unavailable", await RoutesAsync(rig, (await InstantAsync(rig, site, plan))!.RunId!.Value));
    });

    [AppChannelMySqlFact]
    public Task WhatTheApiCollectedInTheWeekOfTheConversionIsNotCollectedAgain() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        // Weekly on Monday 2000-01-03; the API collected prompt 1 that Monday, the brand was converted on Wednesday.
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Weekly, 3, "doubao");
        await SeedApiCheckAsync(rig, site, prompts[0], "succeeded", "2000-01-03 04:05:00");
        await SeedApiCheckAsync(rig, site, prompts[1], "failed", "2000-01-03 04:05:00");
        await SeedApiCheckAsync(rig, site, prompts[2], "succeeded", "2000-01-02 04:05:00"); // the week before
        await ExecAsync(cs, "UPDATE platform_conversion_state SET converted_at = '2000-01-05 02:00:00';");

        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        async Task<Guid[]> Planned(string key)
        {
            await using var t = await c.BeginTransactionAsync();
            var selection = AppMonitoringPlan.Snapshot(await AutomaticMonitoringSelection.Prompts(c, t, rig.Tenant, site, default),
                await AppMonitoringPlan.TargetsAsync(c, t, rig.Tenant, site, default, CycleChannel.Platform));
            var cadences = await AppCollectionStore.CadencesAsync(c, t, rig.Tenant, site, default, CycleChannel.Platform);
            var planned = await AppCollectionStore.PlanPairsAsync(c, t, rig.Tenant, site, selection, AppCycleRules.NominalUtc(key, Shanghai), default,
                AppCollectionStore.CoverBoundFunc(Times, key, Shanghai, cadences, CycleChannel.Platform), channel: CycleChannel.Platform,
                platform: AppCollectionStore.PlatformCycle.For(Times, key, Shanghai, cadences, true));
            return planned.Pairs.Select(pair => pair.PromptId).ToArray();
        }
        Assert.Equal(new[] { prompts[1], prompts[2] }.Order(), (await Planned("20000105T150000")).Order());
        // The next weekly round is a new period: all three again.
        Assert.Equal(prompts.Order(), (await Planned("20000110T1201")).Order());
        // Every three days from January 3rd: the period of January 7th started on the 6th, after the conversion.
        await ExecAsync(cs, "UPDATE site_targets SET frequency = 'every_three_days' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        Assert.Equal(new[] { prompts[1], prompts[2] }.Order(), (await Planned("20000105T150000")).Order());
        Assert.Equal(prompts.Order(), (await Planned("20000107T150000")).Order());
        Assert.Equal(plan, await PlanAsync(rig, site));
    });

    internal static Task SeedApiCheckAsync(Rig rig, Guid site, Guid prompt, string status, string createdAt) => ExecAsync(rig.Cs, """
        INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key, requested_by, requested_at, total_checks, created_at, updated_at)
          VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'succeeded', @run, 'test', @at, 1, @at, @at);
        INSERT INTO run_engines (id, run_id, engine, provider, request_options, sort_order, target_key, capture_mode, country, locale, created_at)
          VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@run), 'doubao', 'doubao_api', JSON_OBJECT(), 0, REPEAT('a', 64), 'api', 'CN', 'zh-CN', @at);
        INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider, status, prompt_snapshot, capture_mode, answer_present,
            run_target_id, sample_index, created_at, updated_at)
          VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), UUID_TO_BIN(@prompt), 'doubao', 'doubao_api', @status, 'q', 'api', FALSE,
            UUID_TO_BIN(@run), 1, @at, @at);
        """, ("@run", Guid.NewGuid().ToString()), ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@prompt", prompt.ToString()),
        ("@status", status), ("@at", createdAt));

    [AppChannelMySqlFact]
    public Task AnOperatorExclusionHoldsOnBothChannels() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 2, "doubao", "qwen");
        var actor = Guid.NewGuid();
        await ExecAsync(cs, "SET FOREIGN_KEY_CHECKS = 0; INSERT INTO prompt_app_exclusions (id, tenant_id, site_id, prompt_id, reason, created_by, created_at) VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), '测试', UUID_TO_BIN(@actor), UTC_TIMESTAMP(6)); SET FOREIGN_KEY_CHECKS = 1;",
            ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@prompt", prompts[0].ToString()), ("@actor", actor.ToString()));
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        Assert.Equal([$"doubao|{prompts[1]}", $"qwen|{prompts[1]}"], (await RowsAsync(cs,
            "SELECT CONCAT_WS('|', engine, BIN_TO_UUID(prompt_id)) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) ORDER BY engine;",
            ("@run", run.ToString()))).Select(row => row[0]));
    });

    // The requeue rule is judged per task, by the channel it is on now: on the web a task in its queue, whoever asked it before.
    [AppChannelMySqlFact]
    public Task ATaskMayBeRequeuedInPlaceByTheRuleOfTheChannelItIsOnNow() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao", "qwen");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        var arg = ("@run", (object?)run.ToString());
        async Task<string> States()
        {
            await using var c = new MySqlConnection(cs);
            await c.OpenAsync();
            return string.Join(' ', (await AppCollectionStore.CycleTaskStatesAsync(c, null, rig.Tenant, site, DateTimeOffset.UtcNow, default))
                .OrderBy(task => task.Platform, StringComparer.Ordinal).Select(task => $"{task.Platform}:{(task.LeaseValid ? "leased" : task.Leasable ? "requeue" : "no")}"));
        }
        Assert.Equal("doubao:requeue qwen:requeue", await States());
        // Leases that ran out: the App task can be asked again, the web one may have been sent.
        await ExecAsync(cs, """
            INSERT INTO collector_app_device_attempts (task_id, lease_version, binding_id, node_id, device_id, leased_at, lease_until, sent_at, send_state)
            SELECT t.id, 1, b.id, b.node_id, b.device_id, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 'sent'
            FROM collector_tasks t JOIN collector_app_bindings b ON b.platform_code = t.platform_code AND b.channel = IF(t.channel = 'consumer_app', 'app', 'web')
            WHERE t.run_id = UUID_TO_BIN(@run);
            UPDATE collector_tasks SET status = 'leased', lease_version = 1, lease_owner = @node, lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);
            """, arg, ("@node", Node));
        Assert.Equal("doubao:requeue qwen:no", await States());
        await ExecAsync(cs, "UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE WHERE run_id = UUID_TO_BIN(@run);", arg);
        Assert.Equal("doubao:leased qwen:leased", await States());

        // doubao moves to its web backup after the App attempt sent the question: not asked on the web channel yet.
        await ExecAsync(cs, """
            UPDATE collector_tasks t JOIN visibility_checks c ON c.id = t.check_id SET t.channel = 'consumer_web', t.required_web_executor = 'web_node',
                t.status = 'pending', t.lease_owner = NULL, t.lease_until = NULL, t.lease_version = 2, t.route_role = 'backup', c.provider = 'web_collector'
            WHERE t.run_id = UUID_TO_BIN(@run) AND t.platform_code = 'doubao';
            """, arg);
        Assert.Equal("doubao:requeue qwen:leased", await States());
        await ExecAsync(cs, """
            INSERT INTO collector_task_transfers (task_id, tenant_id, platform_code, from_channel, to_channel, reason, from_lease_version, from_attempt_count, from_failure_count, transferred_at)
            SELECT id, tenant_id, platform_code, 'app', 'web', 'terminal_failure', 1, 1, 0, UTC_TIMESTAMP(6) FROM collector_tasks
            WHERE run_id = UUID_TO_BIN(@run) AND platform_code = 'doubao';
            """, arg);
        Assert.Equal("doubao:requeue qwen:leased", await States());
        // No tenant column to clean the attempts up by.
        await ExecAsync(cs, "DELETE a FROM collector_app_device_attempts a JOIN collector_tasks t ON t.id = a.task_id WHERE t.run_id = UUID_TO_BIN(@run);", arg);
    });

    // PRD 4.1: once a cycle has used a backup channel, the task a backfill creates is not transferred again.
    [AppChannelMySqlFact]
    public Task ABackfillTaskOfACycleThatUsedItsBackupHasNoBackup() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Weekly, 1, "doubao", "tencent_yuanbao");
        await ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = CURRENT_DATE - INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await PauseAsync(cs, "app", "doubao");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        Assert.Equal("doubao:web:backup:web:primary_unavailable tencent_yuanbao:app:primary:web:-", await RoutesAsync(rig, run));
        // Both written off, doubao's App channel is back.
        await ExecAsync(cs, "UPDATE visibility_checks SET status = 'cancelled' WHERE run_id = UUID_TO_BIN(@run); UPDATE collector_tasks SET status = 'terminal_failed' WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
        await ResumeAppAsync(cs, "doubao");
        Assert.Null(await InstantAsync(rig, site, plan));

        Assert.Equal(2, (await AppMonitoringPlan.InsertBackfillSlotAsync(rig.Database, rig.Tenant, site, CollectionBackfillAppSqlTests.Scope(rig), "used-backup", default,
            CollectionBackfillAppSqlTests.LaterClock()))!.QueuedCount);
        var again = (await CollectionBackfillAppSqlTests.ExpandAsync(rig, plan)).RunId!.Value;
        Assert.Equal("doubao:app:primary:-:- tencent_yuanbao:app:primary:web:-", await RoutesAsync(rig, again));
        Assert.Equal("doubao|0,tencent_yuanbao|1", string.Join(',', (await RowsAsync(cs,
            "SELECT CONCAT_WS('|', platform_code, switch_at IS NOT NULL) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY platform_code;", ("@run", again.ToString()))).Select(row => row[0])));
    });

    // ---- The plans it replaces, and the state of the conversion ----

    [AppChannelMySqlFact]
    public Task TheChannelPlansRetireWithTheConversionAndTheDomesticPlanWaitsForIt() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        await ExecAsync(cs, "UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = UTC_TIMESTAMP(6);");
        // Not converted: the former configuration runs on its own plan; domestic targets are not planned.
        var site = await SeedAppBrandAsync(rig, "转换前", "doubao");
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Weekly, "2000-01-03", "doubao");
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var app = await StartAsync(rig, site);
        await ParkAsync(rig, site);
        Assert.Equal("jogeoai:auto-prompt-monitoring:app:v1", await RowAsync(cs, "SELECT GROUP_CONCAT(name) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        var pending = await MaterializeAsync(rig, app, 3);
        Assert.NotNull(pending);

        // Converted: its pending slot is closed without a run, its next one is not made, and only the domestic plan is started.
        await ExecAsync(cs, "UPDATE platform_conversion_state SET status = 'converted', converted_at = '1999-01-01', rolled_back_at = NULL;");
        Assert.False(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        var closed = await SlotAsync(rig, pending.Id);
        Assert.Equal(("skipped", "PLAN_RETIRED", null), (closed.Status, closed.SkipCode, closed.RunId));
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-10 04:01:00' WHERE id = UUID_TO_BIN(@id);", ("@id", app.ToString()));
        Assert.Equal(0, await rig.Schedules.MaterializeDueSlotsAsync(new(2000, 1, 10, 5, 0, 0, TimeSpan.Zero), 1));
        await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        Assert.Equal("jogeoai:auto-prompt-monitoring:app:v1|0,jogeoai:auto-prompt-monitoring:domestic:v1|1", await RowAsync(cs, """
            SELECT GROUP_CONCAT(CONCAT_WS('|', name, enabled) ORDER BY name) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));

        // Pause and resume through the schedule API: only its own flag, and the retired plan cannot be switched on again.
        var domestic = await PlanAsync(rig, site);
        async Task<CollectionScheduleView> Current(Guid id) => (await rig.Schedules.ListAsync(rig.Tenant, site, null, 10)).Items.Single(item => item.Id == id);
        var paused = await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, domestic, (await Current(domestic)).Version, Enabled: false));
        Assert.Equal((false, null), (paused!.Enabled, paused.NextSlotAt));
        Assert.True((await rig.Schedules.UpdateAsync(new UpdateCollectionScheduleCommand(rig.Tenant, site, domestic, paused.Version, Enabled: true)))!.Enabled);
        var version = (await Current(app)).Version;
        Assert.Equal("INVALID_SCHEDULE", (await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Schedules.UpdateAsync(
            new UpdateCollectionScheduleCommand(rig.Tenant, site, app, version, Enabled: true)))).Code);

        // Rolled back again: a domestic slot is not expanded and its plan stops instead of making slots.
        var waiting = await MaterializeAsync(rig, domestic, 3);
        await ExecAsync(cs, "UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = UTC_TIMESTAMP(6);");
        Assert.False(await rig.Schedules.ProcessSlotAsync(waiting!, rig.Runs));
        Assert.Equal("PLAN_RETIRED", (await SlotAsync(rig, waiting!.Id)).SkipCode);
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2000-01-10 04:01:00' WHERE id = UUID_TO_BIN(@id);", ("@id", domestic.ToString()));
        Assert.Equal(0, await rig.Schedules.MaterializeDueSlotsAsync(new(2000, 1, 10, 5, 0, 0, TimeSpan.Zero), 1));
        Assert.False((await Current(domestic)).Enabled);
    });

    [AppChannelMySqlFact]
    public Task MovingTheRoundMovesTheDeadlinesOfBothChannels() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao", "qwen");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        async Task<string> Deadlines() => string.Join(' ', (await RowsAsync(cs, """
            SELECT CONCAT_WS(' ', platform_code, TIME_FORMAT(deadline_at + INTERVAL 8 HOUR, '%H:%i')) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY platform_code;
            """, ("@run", run.ToString()))).Select(row => row[0]));
        Assert.Equal("doubao 11:31 qwen 11:31", await Deadlines());
        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        await using (var t = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            Assert.Equal(2, await MonitoringRoundSettingsStore.MoveAppDeadlinesAsync(c, t, Times, new(new TimeOnly(15, 0)), default));
            Assert.Equal(1, await MonitoringRoundSettingsStore.AlignPlansAsync(c, t, MonitoringRoundTimes.SystemScheduleNames, new(15, 0), DateTimeOffset.UtcNow, default));
            await t.CommitAsync();
        }
        Assert.Equal("doubao 14:30 qwen 14:30", await Deadlines());
        Assert.Equal("15:00", await RowAsync(cs, "SELECT TIME_FORMAT(local_time, '%H:%i') FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString())));
    });

    // In the last half hour before the round its tasks have already ended (30 minutes early). Moving the round to a later moment then has to move them
    // as well: left behind they cover nothing until the new round, and what was collected would be asked and charged again (AC3).
    [AppChannelMySqlFact]
    public Task ALaterRoundSetInTheLastHalfHourMovesTheTasksThatHaveJustEnded() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao", "qwen");
        var run = (await InstantAsync(rig, site, plan))!.RunId!.Value;
        // A zone where both rounds are on the same local day, whenever the case runs.
        var zoneId = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Shanghai).Hour < 12 ? "Asia/Shanghai" : "Etc/GMT+4";
        var zone = CollectionScheduleCalendar.ParseTimeZone(zoneId);
        var soon = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(15), zone).DateTime;
        var (date, round) = (DateOnly.FromDateTime(soon), new TimeOnly(soon.Hour, soon.Minute));
        DateTimeOffset At(TimeOnly time) => CollectionScheduleCalendar.Resolve(date, time, zone);
        Task EndAsync(DateTimeOffset at) => ExecAsync(cs, "UPDATE collector_tasks SET deadline_at = @at WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()), ("@at", at.UtcDateTime));
        async Task<int> MoveAsync(TimeOnly from, TimeOnly to)
        {
            await using var c = new MySqlConnection(cs);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            var moved = await MonitoringRoundSettingsStore.MoveAppDeadlinesAsync(c, t, new(from), new(to), default);
            await t.CommitAsync();
            return moved;
        }
        await ExecAsync(cs, "UPDATE collection_schedules SET time_zone = @zone WHERE id = UUID_TO_BIN(@id); UPDATE visibility_checks SET status = 'succeeded' WHERE run_id = UUID_TO_BIN(@run);",
            ("@zone", zoneId), ("@id", plan.ToString()), ("@run", run.ToString()));

        await EndAsync(At(round).AddMinutes(-30));
        Assert.Equal(2, await MoveAsync(round, round.AddHours(3)));
        Assert.Equal(At(round.AddHours(3)).AddMinutes(-30).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            await RowAsync(cs, "SELECT DISTINCT DATE_FORMAT(deadline_at, '%Y-%m-%d %H:%i:%s') FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));
        Assert.Null(await InstantAsync(rig, site, plan));

        // The tasks of a round that has begun belong to the past and stay as they are.
        var over = round.AddMinutes(-20);
        await EndAsync(At(over).AddMinutes(-30));
        Assert.Equal(0, await MoveAsync(over, round.AddHours(3)));
    });
}
