using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–049、库名含 _test）上的 App 周期 Run（implement 4.3–4.7）：到期时隙展开成 Run、检测和 consumer_app 采集任务；
/// 幂等；提问范围与提问检查；平台不可用；截止后的未采集；与网页渠道的隔离；人工排除与 appEligibility；App Run 的读取。
/// 未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。每个用例只用自己新建的租户，结束时删除该租户的全部行，
/// 并核对整库每张表的行数与用例开始前相同。与迁移用例同一个集合：它们会执行 DDL，不能并行。
/// 时隙用 2000 年的日期：排在库里其他到期计划之前，而且截止时点（时隙 + 7 天）早已过去，截止处理可以直接验证。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class AppCycleRunSqlTests
{
    private const string PlanZone = "Asia/Shanghai";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly string ChatGptKey = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US", "{}"));

    private static SiteTargetWrite App(string engine) => new("app_collector", engine, "app", "CN", "zh-CN", true, null, MonitoringFrequency.Weekly);

    private static string AppKey(string engine) => CollectionIdentity.AppTargetKey(engine);

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    private static DateTimeOffset Utc(int day, int hour, int minute) => new(2000, 1, day, hour, minute, 0, TimeSpan.Zero);

    /// <summary>一个租户上的一组服务（AppLeaseSqlTests 也用它造周期 Run）；<paramref name="Open"/> 为 false 时所有 Store 都拿不到 Collector:AppTenantIds。</summary>
    internal sealed record Rig(string Cs, MySqlDatabase Database, Guid Tenant, bool Open, ManagementStore Store, PromptMonitoringService Service,
        CollectionScheduleStore Schedules, CloroVisibilityStore Runs, AppCollectionStore App)
    {
        // The configuration no longer writes per-channel domestic targets (12-23-domestic-channel-unify design §9.3): App targets are written by SQL as
        // the rows of a brand from before the conversion, the others through the store.
        public async Task<SiteTargetsView> PutAsync(Guid site, params SiteTargetWrite[] targets)
        {
            await PutAppTargetsAsync(Cs, Tenant, site, targets.Where(target => MonitoringProviders.IsApp(target.Provider)).ToArray());
            return await Store.PutSiteTargetsAsync(Tenant, site, new SiteTargetsWrite((await Store.GetSiteTargetsAsync(Tenant, site)).ConfigVersion,
                targets.Where(target => !MonitoringProviders.IsApp(target.Provider)).ToArray()), markIndividual: true);
        }
    }

    // The isolated database has no Cloro key: the proxy only marks catalog rows available so that an API first run can start.
    internal static Rig Build(string cs, Guid tenant, bool open = true)
    {
        var database = new MySqlDatabase(cs);
        var options = open ? AppSiteTargetsSqlTests.OpenFor(tenant) : null;
        var store = new ManagementStore(database, appChannel: options);
        var management = System.Reflection.DispatchProxy.Create<IManagementStore, AvailableCatalogProxy>();
        ((AvailableCatalogProxy)(object)management).Inner = store;
        var runs = new CloroVisibilityStore(database);
        var service = new PromptMonitoringService(database, management, new CollectionScheduleStore(database, appChannel: options), runs,
            appChannel: options);
        return new(cs, database, tenant, open, store, service, new CollectionScheduleStore(database, appChannel: options), runs,
            new AppCollectionStore(database));
    }

    internal static async Task<long> CountAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => long.Parse((await RowsAsync(cs, sql, args))[0][0]!, CultureInfo.InvariantCulture);

    internal static async Task<string> RowAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => string.Join("|", Assert.Single(await RowsAsync(cs, sql, args)).Select(value => value ?? "∅"));

    // Everything a collection could leave behind for the tenant, including the per-check credit items.
    private static async Task<string> FootprintAsync(string cs, Guid tenant)
    {
        var arg = ("@tenant", (object?)tenant.ToString());
        return string.Join("|",
            "runs=" + await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "checks=" + await CountAsync(cs, "SELECT COUNT(*) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "providerTasks=" + await CountAsync(cs, "SELECT COUNT(*) FROM provider_tasks t JOIN visibility_runs r ON r.id = t.run_id WHERE r.tenant_id = UUID_TO_BIN(@tenant);", arg),
            "collectorTasks=" + await CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "reservations=" + await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "items=" + await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_items WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "ledger=" + await CountAsync(cs, "SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);", arg),
            "balance=" + (await RowsAsync(cs, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", arg))[0][0]);
    }

    // Seeds one enabled 'all' prompt with the given text; the creation time is explicit so that the creation order is known.
    internal static async Task<Guid> SeedPromptAsync(string cs, Guid site, string content, int second)
    {
        var (prompt, version) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecAsync(cs, """
            INSERT INTO prompts (id,site_id,content,locale,enabled,created_at,updated_at)
              VALUES (UUID_TO_BIN(@prompt),UUID_TO_BIN(@site),@content,'zh-CN',TRUE,@created,@created);
            INSERT INTO prompt_versions (id,site_id,prompt_id,version,content,locale,branded_status,branded_source,created_at)
              VALUES (UUID_TO_BIN(@version),UUID_TO_BIN(@site),UUID_TO_BIN(@prompt),1,@content,'zh-CN','unbranded','system',@created);
            UPDATE prompts SET current_version_id=UUID_TO_BIN(@version) WHERE id=UUID_TO_BIN(@prompt);
            """, ("@prompt", prompt.ToString()), ("@site", site.ToString()), ("@version", version.ToString()), ("@content", content),
            ("@created", $"2026-01-01 00:00:{second:00}"));
        return prompt;
    }

    internal static Task ScopeAsync(string cs, Guid tenant, Guid site, Guid prompt, params string[] keys)
        => ExecAsync(cs, "UPDATE prompts SET target_scope = 'custom' WHERE id = UUID_TO_BIN(@prompt);"
            + string.Concat(keys.Select((_, i) => $"""
                 INSERT INTO prompt_target_scopes (tenant_id, site_id, prompt_id, target_key, created_at)
                 VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), @key{i}, UTC_TIMESTAMP(6));
                """)),
            [("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@prompt", prompt.ToString()),
                .. keys.Select((key, i) => ($"@key{i}", (object?)key))]);

    // Every App target of the brand starts its weekly cycle on Monday 2000-01-03.
    private static Task AnchorAppTargetsAsync(string cs, Guid site)
        => ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = '2000-01-03' WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';",
            ("@site", site.ToString()));

    internal sealed record SlotRow(Guid Id, string Status, string? SkipCode, string? SkipMessage, Guid? RunId);

    private static async Task<SlotRow> SlotAsync(string cs, Guid schedule, string key)
    {
        var row = Assert.Single(await RowsAsync(cs, """
            SELECT BIN_TO_UUID(id), status, skip_code, skip_message, BIN_TO_UUID(run_id) FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@schedule) AND local_slot_key = @key;
            """, ("@schedule", schedule.ToString()), ("@key", key)));
        return new(Guid.Parse(row[0]!), row[1]!, row[2], row[3], row[4] is { } runId ? Guid.Parse(runId) : null);
    }

    // Replaces the brand's App targets, in the shape the former configuration stored them (newly enabled → anchored to today).
    private static async Task PutAppTargetsAsync(string cs, Guid tenant, Guid site, SiteTargetWrite[] targets)
    {
        await ExecAsync(cs, "UPDATE site_targets SET enabled = FALSE WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector'"
            + string.Concat(targets.Select(target => $" AND engine <> '{target.Engine}'")) + ";", ("@site", site.ToString()));
        foreach (var target in targets)
            await ExecAsync(cs, """
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled,
                    monitoring_enabled_at, answer_mode, frequency, frequency_anchor, created_at, updated_at)
                VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'app_collector', @engine, 'app', 'CN', 'zh-CN',
                    @key, @enabled, UTC_TIMESTAMP(6), @mode, @frequency, @today, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE frequency_anchor = IF(enabled, frequency_anchor, VALUES(frequency_anchor)), enabled = VALUES(enabled),
                    answer_mode = VALUES(answer_mode), frequency = VALUES(frequency);
                """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@engine", target.Engine), ("@key", AppKey(target.Engine)),
                ("@enabled", target.Enabled), ("@mode", target.AnswerMode == AnswerMode.Deep ? "deep" : null),
                ("@frequency", MonitoringFrequencyRules.ToStorage(target.Frequency)),
                ("@today", ManagementStore.BrandLocalDate(PlanZone, DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }

    // The App and web plans are retired: nothing in the product creates, materializes or expands their slots any more (design §7 / §11.1). Their tasks
    // still run to their end, and the shared expansion is what the domestic plan uses, so the cases below drive it directly: the plan row and its
    // slots are written here, and ProcessAsync expands a slot the way the slot transaction does.
    internal static async Task<Guid> InsertPlanAsync(Rig rig, Guid site, CycleChannel channel)
    {
        var plan = Guid.NewGuid();
        await ExecAsync(rig.Cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone, selection_snapshot, enabled,
                next_slot_at, missed_slots, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', NULL, '12:01', @zone, @selection, TRUE,
                UTC_TIMESTAMP(6) + INTERVAL 1 DAY, 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", plan.ToString()), ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@name", channel.ScheduleName()),
            ("@zone", PlanZone), ("@selection", JsonSerializer.Serialize(new CollectionScheduleSelection([], [], 1), Web)));
        return plan;
    }

    // The domestic platform plan goes through the schedule store like any live plan; only the two retired ones are driven here.
    private static async Task<CycleChannel> ChannelAsync(Rig rig, Guid schedule)
        => await RowAsync(rig.Cs, "SELECT name FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", schedule.ToString())) switch
        {
            PromptMonitoringIdentity.WebScheduleName => CycleChannel.Web,
            PromptMonitoringIdentity.DomesticScheduleName => CycleChannel.Platform,
            _ => CycleChannel.App,
        };

    /// <summary>写入计划 2000 年 1 月 <paramref name="day"/> 日的常规时隙（国内平台计划经真实的物化）；返回仍待处理的时隙，按规则跳过时为空。</summary>
    internal static async Task<PendingCollectionSlot?> MaterializeAsync(Rig rig, Guid schedule, int day)
    {
        var (key, channel, slot) = ($"200001{day:00}T1201", await ChannelAsync(rig, schedule), Guid.NewGuid());
        if (channel == CycleChannel.Platform)
        {
            await ExecAsync(rig.Cs, "UPDATE collection_schedules SET next_slot_at = @at WHERE id = UUID_TO_BIN(@id);",
                ("@id", schedule.ToString()), ("@at", $"2000-01-{day:00} 01:11:00"));
            Assert.Equal(1, await rig.Schedules.MaterializeDueSlotsAsync(Utc(day, 4, 2), 1));
            return (await rig.Schedules.GetPendingSlotsAsync(100)).Regular().SingleOrDefault(item => item.ScheduleId == schedule);
        }
        var site = Guid.Parse(await RowAsync(rig.Cs, "SELECT BIN_TO_UUID(site_id) FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", schedule.ToString())));
        await using var connection = new MySqlConnection(rig.Cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var (json, skip, _) = await AppMonitoringPlan.PlanSlotAsync(connection, transaction, rig.Tenant, site, channel == CycleChannel.Web || rig.Open,
            JsonSerializer.Serialize(new CollectionScheduleSelection([], [], 1), Web), key, default, MonitoringSlotKind.App, channel);
        await transaction.CommitAsync();
        await ExecAsync(rig.Cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@plan), @key, @selection, NULL, 0, UTC_TIMESTAMP(6), @status, @code, @message);
            """, ("@id", slot.ToString()), ("@plan", schedule.ToString()), ("@key", key), ("@selection", json),
            ("@status", skip is null ? "pending" : "skipped"), ("@code", skip), ("@message", skip is null ? null : AppMonitoringPlan.SkipMessage(skip, channel)));
        return skip is null ? new(slot, schedule, rig.Tenant, site, key, JsonSerializer.Deserialize<CollectionScheduleSelection>(json, Web)!, 0) : null;
    }

    /// <summary>展开一个待处理的 App / 网页端时隙（与时隙事务相同：建运行与任务，并在同一事务里结束时隙）；返回是否建了运行。</summary>
    internal static async Task<bool> ProcessAsync(Rig rig, PendingCollectionSlot pending)
    {
        var channel = await ChannelAsync(rig, pending.ScheduleId);
        if (channel == CycleChannel.Platform) return await rig.Schedules.ProcessSlotAsync(pending, rig.Runs);
        await using var connection = new MySqlConnection(rig.Cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await using (var state = new MySqlCommand("SELECT status FROM schedule_slots WHERE id = UUID_TO_BIN(@id) FOR UPDATE;", connection, transaction))
        {
            state.Parameters.AddWithValue("@id", pending.Id.ToString());
            if (await state.ExecuteScalarAsync() as string != "pending") return false;
        }
        bool enabled;
        await using (var plan = new MySqlCommand("""
            SELECT p.enabled AND s.status = 'active' FROM collection_schedules p JOIN sites s ON s.id = p.site_id WHERE p.id = UUID_TO_BIN(@id);
            """, connection, transaction))
        {
            plan.Parameters.AddWithValue("@id", pending.ScheduleId.ToString());
            enabled = Convert.ToInt32(await plan.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 1;
        }
        var cycle = await AppCollectionStore.CreateCycleRunAsync(connection, transaction, new AppCollectionStore.CycleSlot(rig.Tenant, pending.SiteId,
            pending.ScheduleId, pending.LocalSlotKey, PlanZone, pending.Selection, Channel: channel), channel == CycleChannel.Web || rig.Open, enabled, default);
        await using (var finish = new MySqlCommand("""
            UPDATE schedule_slots SET status = @status, run_id = UUID_TO_BIN(@run), skip_code = @code, skip_message = @message WHERE id = UUID_TO_BIN(@id);
            """, connection, transaction))
        {
            finish.Parameters.AddWithValue("@status", cycle.RunId is null ? "skipped" : "completed");
            finish.Parameters.AddWithValue("@run", cycle.RunId?.ToString());
            finish.Parameters.AddWithValue("@code", cycle.SkipCode);
            finish.Parameters.AddWithValue("@message", cycle.SkipCode is null ? null : cycle.Removed.AppendTo(cycle.SkipMessage));
            finish.Parameters.AddWithValue("@id", pending.Id.ToString());
            await finish.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return cycle.RunId is not null;
    }

    internal static SiteTargetWrite App(string engine, MonitoringFrequency frequency) => App(engine) with { Frequency = frequency };

    internal static async Task<Guid> SeedAppBrandAsync(Rig rig, string name, params SiteTargetWrite[] targets)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, targets);
        return site;
    }

    internal static string WebKey(string engine) => CollectionIdentity.WebTargetKey(engine);

    /// <summary>
    /// 打开隔离库的「网页采集」开关，返回恢复原状的回调（缺行时删掉插入的行）。只在用例运行期间打开：其他用例（例如引导的系统基线）
    /// 按开关关闭时的目录核对结果。随后让本进程的排除缓存失效。
    /// </summary>
    internal static async Task<Func<Task>> OpenWebChannelAsync(string cs)
    {
        var before = await RowsAsync(cs, "SELECT enabled + 0 FROM collection_channel_switches WHERE channel = 'web';");
        await ExecAsync(cs, """
            INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at) VALUES ('web', TRUE, NULL, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE enabled = TRUE;
            """);
        ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        return async () =>
        {
            if (before.Count == 0) await ExecAsync(cs, "DELETE FROM collection_channel_switches WHERE channel = 'web';");
            else await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = 'web';", ("@enabled", before[0][0] == "1"));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        };
    }

    /// <summary><see cref="AppSiteTargetsSqlTests.IsolatedAsync"/>，用例期间网页采集开关打开。</summary>
    internal static Task WebIsolatedAsync(Func<string, Func<Task<Guid>>, Task> body) => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var restore = await OpenWebChannelAsync(cs);
        try { await body(cs, seedTenant); }
        finally { await restore(); }
    });

    /// <summary>为品牌写入启用的网页端目标（锚点 2000-01-03 周一）。</summary>
    internal static async Task SeedWebTargetsAsync(string cs, Guid tenant, Guid site, MonitoringFrequency frequency, params string[] engines)
    {
        foreach (var engine in engines)
            await ExecAsync(cs, """
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled,
                    monitoring_enabled_at, answer_mode, frequency, frequency_anchor, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'web_collector', @engine, 'consumer_web', 'CN', 'zh-CN',
                    @key, TRUE, UTC_TIMESTAMP(6), NULL, @frequency, '2000-01-03', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@engine", engine),
                ("@key", WebKey(engine)), ("@frequency", MonitoringFrequencyRules.ToStorage(frequency)));
    }

    /// <summary>为品牌写入网页端计划并返回它。</summary>
    internal static Task<Guid> StartWebAsync(Rig rig, Guid site) => InsertPlanAsync(rig, site, CycleChannel.Web);

    /// <summary>一个只有网页端目标的品牌：建品牌、写目标、写提问、开启网页端监控；返回品牌、网页端计划与提问。</summary>
    internal static async Task<(Guid Site, Guid Plan, Guid[] Prompts)> WebBrandAsync(Rig rig, string name, int prompts, params string[] engines)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");
        await SeedWebTargetsAsync(rig.Cs, rig.Tenant, site, MonitoringFrequency.Weekly, engines);
        var ids = new Guid[prompts];
        for (var i = 0; i < prompts; i++) ids[i] = await SeedPromptAsync(rig.Cs, site, $"{name}：第 {i + 1} 条提问，哪个记账工具好用？", i + 1);
        return (site, await StartWebAsync(rig, site), ids);
    }

    /// <summary>
    /// 撤回一个常规时隙运行的整轮预留（12-14-monitoring-round-1201）：可用积分加回、预留中的积分减去，删除这个运行的预留、计费项和预留流水。
    /// 之后这个运行像即时时隙的运行一样，每条检测在第一次领取时才预留。领取、结算与释放的测试用它继续覆盖领取时逐条预留的路径
    /// （即时时隙、补采时隙仍按这条路径计费）。只在还没有领取、结算或释放之前调用。
    /// </summary>
    internal static Task ReleaseUpfrontAsync(string cs, Guid run)
        => ExecAsync(cs, """
            UPDATE credit_accounts a JOIN monitoring_credit_reservations r ON r.tenant_id = a.tenant_id
            SET a.available_credits = a.available_credits + r.held_credits, a.reserved_credits = a.reserved_credits - r.held_credits
            WHERE r.run_id = UUID_TO_BIN(@run);
            DELETE l FROM credit_ledger l JOIN monitoring_credit_reservations r ON r.id = l.monitoring_reservation_id
            WHERE r.run_id = UUID_TO_BIN(@run);
            DELETE FROM monitoring_credit_items WHERE run_id = UUID_TO_BIN(@run);
            DELETE FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));

    /// <summary>物化并处理一个到期时隙；返回处理后的时隙行。</summary>
    internal static async Task<SlotRow> RunSlotAsync(Rig rig, Guid schedule, int day)
    {
        var pending = await MaterializeAsync(rig, schedule, day);
        Assert.NotNull(pending);
        var created = await ProcessAsync(rig, pending);
        var slot = await SlotAsync(rig.Cs, schedule, $"200001{day:00}T1201");
        Assert.Equal(slot.RunId is not null, created);
        return slot;
    }

    private static Task ParkSlotsAsync(string cs, Guid site)
        => ExecAsync(cs, """
            UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id SET s.status = 'skipped', s.skip_code = 'TEST_PARKED'
            WHERE p.site_id = UUID_TO_BIN(@site) AND s.status = 'pending';
            """, ("@site", site.ToString()));

    // prompt | engine | check status | error code | task status | fair_rank, ordered by engine then rank.
    private static async Task<string[]> PairsAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', BIN_TO_UUID(c.prompt_id), c.engine, c.status, COALESCE(c.error_code, '-'), t.status, t.fair_rank)
                FROM visibility_checks c JOIN collector_tasks t ON t.check_id = c.id
                WHERE c.run_id = UUID_TO_BIN(@run) ORDER BY c.engine, t.fair_rank, c.id;
                """, ("@run", run.ToString()))).Select(row => row[0]!).ToArray();

    private static string Pair(Guid prompt, string engine, int rank, string status = "pending", string error = "-", string task = "pending")
        => $"{prompt}|{engine}|{status}|{error}|{task}|{rank}";

    internal static Task<string> RunAsync(string cs, Guid run)
        => RowAsync(cs, """
            SELECT status, total_checks, succeeded_checks, failed_checks, started_at IS NOT NULL, completed_at IS NOT NULL
            FROM visibility_runs WHERE id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));

    private static async Task<JsonElement> RunAuditAsync(string cs, Guid run)
        => JsonSerializer.Deserialize<JsonElement>((await RowsAsync(cs,
            "SELECT CAST(selection_snapshot AS CHAR) FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", run.ToString())))[0][0]!)
            .GetProperty("app");

    // A brand with the given App targets and no API target (no prompt yet).
    internal static async Task<Guid> SeedAppBrandAsync(Rig rig, string name, params string[] engines)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");
        await rig.PutAsync(site, engines.Select(App).ToArray());
        return site;
    }

    // Gives the brand its App plan and makes every App target due on Monday 2000-01-03; returns the plan.
    internal static async Task<Guid> StartAsync(Rig rig, Guid site)
    {
        await AnchorAppTargetsAsync(rig.Cs, site);
        return await InsertPlanAsync(rig, site, CycleChannel.App);
    }
}
