using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–060、库名 jogeoai_collection_channel_*）上的采集渠道开关写路径：关闭「国内 API 提问」期间保存品牌目标时
/// 隐藏的 API 行原样保留、Cloro 目标照常可见、新启用 API 目标被拒（400 CHANNEL_DISABLED），重新开启后原配置恢复；管理接口的 404 / 409；
/// 缺 api 行按关闭（运行侧排除、管理视图、写入审计的当前有效值，2026-12-15 D5）；091 的「网页采集」开关与迁移本身见 WebMigration 分部。
/// collection_channel_switches 是全局表：本类的用例顺序执行，每个用例结束时把渠道恢复为开启。新建隔离库执行 060 后 api 为关闭，
/// 需要国内 API 目标的用例在准备阶段显式打开 api。每个用例使用新的租户与品牌，
/// 不触碰共享 jogeoai 业务库；未配置 JOGEOAI_COLLECTION_CHANNEL_TEST_CONNECTION 时跳过。用例保留其测试行。
/// </summary>
public sealed partial class CollectionChannelSqlTests
{
    private const string Zone = "Asia/Shanghai";
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly SiteTargetWrite DeepSeekFast = new("deepseek_api", "deepseek", "api", "CN", "zh-CN");
    private static readonly SiteTargetWrite DeepSeekDeep = DeepSeekFast with { AnswerMode = AnswerMode.Deep };
    private static readonly string DeepSeekKey = CollectionIdentity.TargetKey("deepseek_api", "deepseek", "api", "CN", "zh-CN");

    private static string ConnectionString(string variable = "JOGEOAI_COLLECTION_CHANNEL_TEST_CONNECTION")
    {
        var connectionString = Environment.GetEnvironmentVariable(variable)!;
        var database = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.True(database == "jogeoai_cloro_device_test" || database.StartsWith("jogeoai_collection_channel_", StringComparison.Ordinal));
        return connectionString;
    }

    [CollectionChannelMySqlFact]
    public async Task SavingTargetsWhileApiIsClosedKeepsHiddenApiRowsAndRefusesNewlyEnablingThem()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var visibility = new ModelVisibilityStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site) = await SeedAsync(cs);
        await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null);
        try
        {
            var view = await store.GetSiteTargetsAsync(tenant, site);
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [DeepSeekFast, ChatGpt], SiteTargetsScope.Monitoring));
            Assert.Contains(view.Items, i => i.Engine == "deepseek");

            var closed = await channels.SetAsync("api", false, null, TestAudit.Actor(Guid.NewGuid()), null);
            Assert.False(closed.Enabled);
            Assert.True(closed.AffectedBrands >= 1);
            Assert.Contains(CollectionChannelSwitch.Api, (await visibility.GetExclusionAsync()).DisabledChannels);
            // The domestic API row is hidden from the brand view and the catalog; Cloro (ChatGPT) stays visible.
            view = await store.GetSiteTargetsAsync(tenant, site);
            Assert.DoesNotContain(view.Items, i => i.Provider == "deepseek_api");
            Assert.Contains(view.Items, i => i.Provider == "cloro");
            var catalog = await store.GetTargetCatalogAsync(default, tenant);
            Assert.DoesNotContain(catalog, c => c.Provider == "deepseek_api" || c.Provider == "doubao_api");
            Assert.Contains(catalog, c => c.Provider == "cloro");

            // A save that omits the hidden row keeps it enabled; replaying it is not an error.
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [ChatGpt], SiteTargetsScope.Monitoring));
            Assert.True((await EnabledAsync(cs, site))[DeepSeekKey]);
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [ChatGpt, DeepSeekFast], SiteTargetsScope.Monitoring));
            Assert.True((await EnabledAsync(cs, site))[DeepSeekKey]);
            // Newly enabling an API target (another mode = another target) is refused with PLATFORM_UNAVAILABLE (was CHANNEL_DISABLED: 12-23-domestic-channel-unify design 9.4); nothing is written.
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new SiteTargetsWrite(view.ConfigVersion, [ChatGpt, DeepSeekDeep], SiteTargetsScope.Monitoring)));
            Assert.Equal((PlatformConfigRules.UnavailableCode, 400), (refused.Code, refused.StatusCode));
            Assert.Equal(view.ConfigVersion, (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion);

            await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null);
            var restored = Assert.Single((await store.GetSiteTargetsAsync(tenant, site)).Items, i => i.Engine == "deepseek");
            Assert.True(restored.Enabled);
        }
        finally { await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null); }
    }

    [CollectionChannelMySqlFact(requiresDevice: true)]
    public async Task AndroidSwitchKeepsBrandAndTeamCellsAndOnlyHidesMobileGoogle()
    {
        var cs = ConnectionString("JOGEOAI_CLORO_DEVICE_TEST_CONNECTION");
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site) = await SeedAsync(cs);
        var desktop = new SiteTargetWrite("cloro", "google-ai-overview");
        var android = desktop with { Device = "android", Frequency = MonitoringFrequency.Weekly };
        var defaultDesktop = new TeamMonitoringCellWrite("cloro", desktop.Engine);
        var defaultAndroid = defaultDesktop with { Device = "android", Frequency = MonitoringFrequency.Weekly };
        var actor = Guid.NewGuid();
        var version = (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion;
        await store.PutSiteTargetsAsync(tenant, site, new(version, [desktop, android]));
        var team = await store.PutTeamMonitoringConfigAsync(tenant, actor, new(0, [defaultDesktop, defaultAndroid]));
        Assert.Equal(["desktop", "android"], team.Cells.Select(c => c.Device));
        try
        {
            var closed = await channels.SetAsync("cloro_android", false, null, TestAudit.Actor(actor), null);
            Assert.True(closed.AffectedBrands > 0);
            var siteView = await store.GetSiteTargetsAsync(tenant, site);
            Assert.Equal("desktop", Assert.Single(siteView.Items, c => c.Enabled).Device);
            Assert.DoesNotContain(await store.GetTargetCatalogAsync(default, tenant), c => c.Device == "android");
            var kept = await store.PutSiteTargetsAsync(tenant, site, new(siteView.ConfigVersion, [desktop]));
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new(kept.ConfigVersion, [desktop, android with { Engine = "google-ai-mode" }])));
            Assert.Equal(("PLATFORM_UNAVAILABLE", 400), (error.Code, error.StatusCode));
            var saved = await store.PutTeamMonitoringConfigAsync(tenant, actor, new(team.ConfigVersion, [defaultDesktop]));
            Assert.Equal("desktop", Assert.Single(saved.Cells).Device);
            var teamError = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutTeamMonitoringConfigAsync(tenant, actor,
                new(saved.ConfigVersion, [defaultAndroid with { Engine = "google-ai-mode" }])));
            Assert.Equal(("PLATFORM_UNAVAILABLE", 400), (teamError.Code, teamError.StatusCode));
        }
        finally { await channels.SetAsync("cloro_android", true, null, TestAudit.Actor(actor), null); }
        var restored = (await store.GetSiteTargetsAsync(tenant, site)).Items.Where(t => t.Enabled).ToArray();
        Assert.Equal(2, restored.Length);
        Assert.Equal(2, restored.Select(t => t.TargetKey).Distinct().Count());
        Assert.Equal(MonitoringFrequency.Weekly, Assert.Single(restored, t => t.Device == "android").Frequency);
        Assert.Equal(["desktop", "android"], (await store.GetTeamMonitoringConfigAsync(tenant)).Cells.Select(c => c.Device));
    }

    [CollectionChannelMySqlFact(requiresDevice: true)]
    public async Task CustomSchedulesRefuseNewAndroidSelectionsAndResumeWhileClosed()
    {
        // m2: a paused plan whose Android target was already selected resumes while the switch is closed (as plans with
        // closed api / app targets do); its slot trims Android at run time. Only Android targets new to a plan are refused.
        var cs = ConnectionString("JOGEOAI_CLORO_DEVICE_TEST_CONNECTION");
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var schedules = new CollectionScheduleStore(database);
        var management = new ManagementStore(database);
        var (tenant, site) = await SeedAsync(cs);
        var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("device test"));
        var desktop = new SiteTargetWrite("cloro", "google-ai-mode");
        var version = (await management.GetSiteTargetsAsync(tenant, site)).ConfigVersion;
        await management.PutSiteTargetsAsync(tenant, site, new(version, [desktop, desktop with { Device = "android" }]));
        var web = new CloroVisibilityTarget("cloro", desktop.Engine, "en-US", "US");
        var webOnly = new CollectionScheduleSelection([prompt.PromptId], [web]);
        var both = webOnly with { Targets = [web, web with { Device = "android" }] };
        var existing = await schedules.CreateAsync(new(tenant, site, "existing", "daily", null, "09:00", "UTC", both, true));
        var actor = Guid.NewGuid();
        try
        {
            await channels.SetAsync("cloro_android", false, null, TestAudit.Actor(actor), null);
            var create = await Assert.ThrowsAsync<CollectorStoreException>(() => schedules.CreateAsync(
                new(tenant, site, "refused", "daily", null, "09:00", "UTC", both)));
            Assert.Equal(("PLATFORM_UNAVAILABLE", 400), (create.Code, create.StatusCode));

            var other = await schedules.CreateAsync(new(tenant, site, "web-only", "daily", null, "09:00", "UTC", webOnly, true));
            var add = await Assert.ThrowsAsync<CollectorStoreException>(() => schedules.UpdateAsync(
                new(tenant, site, other.Id, other.Version, Selection: both)));
            Assert.Equal(("PLATFORM_UNAVAILABLE", 400), (add.Code, add.StatusCode));

            var edit = await schedules.UpdateAsync(new(tenant, site, existing.Id, existing.Version, LocalTime: "10:00", Selection: both));
            Assert.True(edit!.Enabled);
            var paused = await schedules.UpdateAsync(new(tenant, site, edit.Id, edit.Version, Enabled: false));
            Assert.False(paused!.Enabled);
            var resumed = await schedules.UpdateAsync(new(tenant, site, paused.Id, paused.Version, Enabled: true));
            Assert.True(resumed!.Enabled);
            Assert.Contains(resumed.Selection.Targets, t => t.Device == "android");

            // Resuming a desktop-only plan together with a newly selected Android target is still refused.
            var otherPaused = await schedules.UpdateAsync(new(tenant, site, other.Id, other.Version, Enabled: false));
            var resumeWithNew = await Assert.ThrowsAsync<CollectorStoreException>(() => schedules.UpdateAsync(
                new(tenant, site, otherPaused!.Id, otherPaused.Version, Selection: both, Enabled: true)));
            Assert.Equal(("PLATFORM_UNAVAILABLE", 400), (resumeWithNew.Code, resumeWithNew.StatusCode));
            await schedules.UpdateAsync(new(tenant, site, otherPaused.Id, otherPaused.Version, Enabled: true));

            // The resumed plan's slot runs the desktop target and trims Android. The nominal date predates the other fixtures.
            await ExecAsync(cs, """
                UPDATE collection_schedules SET next_slot_at='1987-01-15 10:00' WHERE id=UUID_TO_BIN(@schedule);
                INSERT INTO credit_accounts (tenant_id,available_credits,lifetime_granted,updated_at)
                VALUES (UUID_TO_BIN(@tenant),1000,1000,UTC_TIMESTAMP(6));
                """, ("@tenant", tenant.ToString()), ("@schedule", resumed.Id.ToString()));
            Assert.Equal(1, await schedules.MaterializeDueSlotsAsync(new(1987, 1, 15, 10, 1, 0, TimeSpan.Zero), 1));
            var slot = Assert.Single(await schedules.GetPendingSlotsAsync(100), s => s.ScheduleId == resumed.Id);
            Assert.True(await schedules.ProcessSlotAsync(slot, new CloroVisibilityStore(database)));
            await using var connection = new MySqlConnection(cs);
            await connection.OpenAsync();
            await using var query = new MySqlCommand("""
                SELECT s.status,s.skip_code,JSON_LENGTH(s.selection_snapshot,'$.targets'),r.total_checks,
                       (SELECT COUNT(*) FROM visibility_checks c WHERE c.run_id=r.id AND c.device='android')
                FROM schedule_slots s JOIN visibility_runs r ON r.id=s.run_id WHERE s.id=UUID_TO_BIN(@id);
                """, connection);
            query.Parameters.AddWithValue("@id", slot.Id.ToString());
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("completed", CollectionChannelRules.TargetsSkippedCode, 2, 1, 0),
                (reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }
        finally
        {
            await channels.SetAsync("cloro_android", true, null, TestAudit.Actor(actor), null);
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE,next_slot_at=NULL WHERE site_id=UUID_TO_BIN(@site);",
                ("@site", site.ToString()));
        }
    }

    [CollectionChannelMySqlFact(requiresDevice: true)]
    public async Task TwentyDesktopTargetsStillRunWhenTheBackfilledAndroidTargetIsClosed()
    {
        var cs = ConnectionString("JOGEOAI_CLORO_DEVICE_TEST_CONNECTION");
        var database = new MySqlDatabase(cs);
        var management = new ManagementStore(database);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var schedules = new CollectionScheduleStore(database);
        var (tenant, site) = await SeedAsync(cs);
        var actor = Guid.NewGuid();
        var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("device slot capacity"));
        var web = new SiteTargetWrite("cloro", "google-ai-mode", Country: "US", Locale: "en-US");
        var countries = "US GB CA DE FR JP KR CN TW HK SG AU NZ IT ES AT CH BE IE NL".Split(' ');
        var desktop = countries.Select(country => web with { Country = country }).ToArray();
        var version = (await management.GetSiteTargetsAsync(tenant, site)).ConfigVersion;
        await management.PutSiteTargetsAsync(tenant, site, new(version, [.. desktop, web with { Enabled = false, Device = "android" }]));
        var main = await schedules.CreateAutomaticPlanAsync(new(tenant, site, PromptMonitoringIdentity.ScheduleName,
            "daily", null, "12:01", "UTC",
            new([prompt.PromptId], [new("cloro", web.Engine, web.Locale, web.Country)]), true));
        // Reproduce a twenty-cell brand after 063. The nominal date predates the other fixtures in this isolated database.
        await ExecAsync(cs, """
            UPDATE site_targets SET enabled=TRUE, monitoring_enabled_at='1990-01-01' WHERE site_id=UUID_TO_BIN(@site);
            UPDATE collection_schedules SET next_slot_at='1991-01-15 09:01' WHERE id=UUID_TO_BIN(@schedule);
            INSERT INTO credit_accounts (tenant_id,available_credits,lifetime_granted,updated_at)
            VALUES (UUID_TO_BIN(@tenant),1000,1000,UTC_TIMESTAMP(6));
            """, ("@site", site.ToString()), ("@tenant", tenant.ToString()), ("@schedule", main.Id.ToString()));
        try
        {
            await channels.SetAsync("cloro_android", false, null, TestAudit.Actor(actor), null);
            Assert.Equal(1, await schedules.MaterializeDueSlotsAsync(new(1991, 1, 15, 9, 2, 0, TimeSpan.Zero), 1));
            var slot = Assert.Single(await schedules.GetPendingSlotsAsync(100), s => s.ScheduleId == main.Id);
            Assert.True(await schedules.ProcessSlotAsync(slot, new CloroVisibilityStore(database)));
            await using var connection = database.CreateConnection();
            await connection.OpenAsync();
            await using (var tx = await connection.BeginTransactionAsync())
            {
                var snapshot = await PromptMonitoringScale.ReadAsync(connection, tx, tenant, site, default);
                Assert.False(PromptMonitoringScale.TooLarge(snapshot, 1, null));
                await tx.CommitAsync();
            }
            await using var query = new MySqlCommand("""
                SELECT s.status,s.skip_code,JSON_LENGTH(p.selection_snapshot,'$.targets'),
                       JSON_LENGTH(s.selection_snapshot,'$.targets'),r.total_checks,b.held_credits,
                       (SELECT COUNT(*) FROM visibility_checks c WHERE c.run_id=r.id AND c.device='android')
                FROM schedule_slots s JOIN collection_schedules p ON p.id=s.schedule_id
                JOIN visibility_runs r ON r.id=s.run_id JOIN monitoring_credit_reservations b ON b.run_id=r.id
                WHERE s.id=UUID_TO_BIN(@id);
                """, connection);
            query.Parameters.AddWithValue("@id", slot.Id.ToString());
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("completed", CollectionChannelRules.TargetsSkippedCode, 21, 20, 20, 200m, 0),
                (reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                    reader.GetDecimal(5), reader.GetInt32(6)));
        }
        finally
        {
            await channels.SetAsync("cloro_android", true, null, TestAudit.Actor(actor), null);
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE,next_slot_at=NULL WHERE id=UUID_TO_BIN(@id);",
                ("@id", main.Id.ToString()));
        }
    }

    [CollectionChannelMySqlFact(requiresDevice: true)]
    public async Task OpenAndroidPushingTwentyDesktopTargetsOverTheLimitIsDroppedFromTheSlot()
    {
        var cs = ConnectionString("JOGEOAI_CLORO_DEVICE_TEST_CONNECTION");
        var database = new MySqlDatabase(cs);
        var management = new ManagementStore(database);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var schedules = new CollectionScheduleStore(database);
        var (tenant, site) = await SeedAsync(cs);
        var actor = Guid.NewGuid();
        await channels.SetAsync("cloro_android", true, null, TestAudit.Actor(actor), null);
        var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("device slot over limit"));
        var web = new SiteTargetWrite("cloro", "google-ai-mode", Country: "US", Locale: "en-US");
        var countries = "US GB CA DE FR JP KR CN TW HK SG AU NZ IT ES AT CH BE IE NL".Split(' ');
        var desktop = countries.Select(country => web with { Country = country }).ToArray();
        var version = (await management.GetSiteTargetsAsync(tenant, site)).ConfigVersion;
        await management.PutSiteTargetsAsync(tenant, site, new(version, [.. desktop, web with { Enabled = false, Device = "android" }]));
        var main = await schedules.CreateAutomaticPlanAsync(new(tenant, site, PromptMonitoringIdentity.ScheduleName,
            "daily", null, "12:01", "UTC",
            new([prompt.PromptId], [new("cloro", web.Engine, web.Locale, web.Country)]), true));
        // Twenty desktop cells plus the open Android cell 063 adds: 21 targets. The nominal date predates the other fixtures.
        await ExecAsync(cs, """
            UPDATE site_targets SET enabled=TRUE, monitoring_enabled_at='1989-01-01' WHERE site_id=UUID_TO_BIN(@site);
            UPDATE collection_schedules SET next_slot_at='1990-01-15 09:01' WHERE id=UUID_TO_BIN(@schedule);
            INSERT INTO credit_accounts (tenant_id,available_credits,lifetime_granted,updated_at)
            VALUES (UUID_TO_BIN(@tenant),1000,1000,UTC_TIMESTAMP(6));
            """, ("@site", site.ToString()), ("@tenant", tenant.ToString()), ("@schedule", main.Id.ToString()));
        try
        {
            Assert.Equal(1, await schedules.MaterializeDueSlotsAsync(new(1990, 1, 15, 9, 2, 0, TimeSpan.Zero), 1));
            await using var connection = database.CreateConnection();
            await connection.OpenAsync();
            await using (var pending = new MySqlCommand("""
                SELECT s.status,s.skip_code,s.skip_message,JSON_LENGTH(p.selection_snapshot,'$.targets'),
                       JSON_LENGTH(s.selection_snapshot,'$.targets'),JSON_SEARCH(s.selection_snapshot,'one','android')
                FROM schedule_slots s JOIN collection_schedules p ON p.id=s.schedule_id
                WHERE s.schedule_id=UUID_TO_BIN(@schedule);
                """, connection))
            {
                pending.Parameters.AddWithValue("@schedule", main.Id.ToString());
                await using var reader = await pending.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(("pending", true, AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, 21, 20, true),
                    (reader.GetString(0), reader.IsDBNull(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt32(4), reader.IsDBNull(5)));
                Assert.False(await reader.ReadAsync());
            }
            var slot = Assert.Single(await schedules.GetPendingSlotsAsync(100), s => s.ScheduleId == main.Id);
            Assert.True(await schedules.ProcessSlotAsync(slot, new CloroVisibilityStore(database)));
            await using var query = new MySqlCommand("""
                SELECT s.status,s.skip_code,s.skip_message,r.total_checks,b.held_credits,
                       (SELECT COUNT(*) FROM visibility_checks c WHERE c.run_id=r.id AND c.device='android')
                FROM schedule_slots s JOIN visibility_runs r ON r.id=s.run_id JOIN monitoring_credit_reservations b ON b.run_id=r.id
                WHERE s.id=UUID_TO_BIN(@id);
                """, connection);
            query.Parameters.AddWithValue("@id", slot.Id.ToString());
            await using var done = await query.ExecuteReaderAsync();
            Assert.True(await done.ReadAsync());
            Assert.Equal(("completed", CollectionChannelRules.TargetsSkippedCode, AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, 20, 200m, 0),
                (done.GetString(0), done.GetString(1), done.GetString(2), done.GetInt32(3), done.GetDecimal(4), done.GetInt32(5)));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE,next_slot_at=NULL WHERE id=UUID_TO_BIN(@id);",
                ("@id", main.Id.ToString()));
        }
    }

    [CollectionChannelMySqlFact(requiresDevice: true)]
    public async Task BackfilledScopeWithoutAnAndroidSiteTargetIsHiddenAndPreservedOnEdit()
    {
        var cs = ConnectionString("JOGEOAI_CLORO_DEVICE_TEST_CONNECTION");
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site) = await SeedAsync(cs);
        var google = new SiteTargetWrite("cloro", "google-ai-mode", Country: "DE", Locale: "de-DE", Enabled: false);
        await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null);
        var targets = await store.GetSiteTargetsAsync(tenant, site);
        targets = await store.PutSiteTargetsAsync(tenant, site, new(targets.ConfigVersion, [google, ChatGpt, ChatGpt with { Engine = "gemini" }, DeepSeekFast]));
        // One of two foreign platforms: a scope that covers every enabled platform would be stored as "all" (12-23-domestic-channel-unify design §9.5).
        var chatKey = targets.Items.Single(t => t.Engine == "chatgpt").TargetKey!;
        var geminiKey = targets.Items.Single(t => t.Engine == "gemini").TargetKey!;
        var androidKey = ManagementStore.NormalizeTarget(google with { Device = "android" }).Key;
        var prompt = await store.CreatePromptAsync(tenant, site, new PromptWrite("Cloro 范围回填验证", PlatformKeys: ["chatgpt"]));
        // 063 can restore this custom scope without creating a brand target for a disabled Google desktop row.
        await ExecAsync(cs, """
            INSERT INTO prompt_target_scopes (tenant_id,site_id,prompt_id,target_key,created_at)
            VALUES (UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),UUID_TO_BIN(@prompt),@key,UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@prompt", prompt.PromptId.ToString()), ("@key", androidKey));
        var actor = Guid.NewGuid();
        try
        {
            await channels.SetAsync("cloro_android", false, null, TestAudit.Actor(actor), null);
            var current = await store.GetPromptAsync(tenant, site, prompt.PromptId);
            Assert.Equal([chatKey], current!.TargetKeys);
            var page = await store.ListPromptsAsync(tenant, site, null, null, null, 10);
            Assert.Equal(current.TargetKeys, Assert.Single(page.Items).TargetKeys);
            var changed = await store.UpdatePromptAsync(tenant, site, prompt.PromptId,
                new(ExpectedVersion: checked((int)current.ConfigVersion), PlatformKeys: ["gemini"]));
            Assert.Equal([geminiKey], changed.TargetKeys);
        }
        finally { await channels.SetAsync("cloro_android", true, null, TestAudit.Actor(actor), null); }
        var restored = await store.GetPromptAsync(tenant, site, prompt.PromptId);
        Assert.Equal(new[] { androidKey, geminiKey }.Order(StringComparer.Ordinal), restored!.TargetKeys);
        Assert.DoesNotContain(androidKey, (await EnabledAsync(cs, site)).Keys);
    }

    [CollectionChannelMySqlFact]
    public async Task MissingApiRowReadsAsClosedAndOnlyOpeningItIsAudited()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var visibility = new ModelVisibilityStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site) = await SeedAsync(cs);
        await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null);
        var view = await store.GetSiteTargetsAsync(tenant, site);
        await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [DeepSeekFast, ChatGpt], SiteTargetsScope.Monitoring));
        try
        {
            await ExecAsync(cs, "DELETE FROM collection_channel_switches WHERE channel = 'api';");
            ModelVisibilityStore.Invalidate(database);
            // Runtime exclusion (direct read and the process cache) drops the domestic API channel only.
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync();
                // The web channel (091) is closed by its seed row and is not part of this case.
                Assert.Equal([CollectionChannelSwitch.Api], (await CollectionChannelStore.ReadDisabledChannelsAsync(connection, null, default))
                    .Where(c => c != CollectionChannelSwitch.Web));
                var direct = await ModelVisibilityStore.ReadExclusionAsync(connection, null, default);
                Assert.True(direct.IsTargetChannelDisabled("deepseek_api", "deepseek", null));
                Assert.False(direct.IsTargetChannelDisabled("cloro", "chatgpt", null));
            }
            Assert.Equal(CollectionChannelSwitch.Api, Assert.Single((await visibility.GetExclusionAsync()).DisabledChannels.Where(c => c != CollectionChannelSwitch.Web)));
            view = await store.GetSiteTargetsAsync(tenant, site);
            Assert.DoesNotContain(view.Items, i => i.Provider == "deepseek_api");
            Assert.Contains(view.Items, i => i.Provider == "cloro");
            Assert.True((await EnabledAsync(cs, site))[DeepSeekKey]);
            // The admin view shows the missing api row as closed (never modified); app stays open.
            var list = await channels.ListAsync();
            var api = list.Items.Single(i => i.Channel == CollectionChannelSwitch.Api);
            Assert.Equal((false, (DateTimeOffset?)null, (Guid?)null), (api.Enabled, api.UpdatedAt, api.UpdatedBy));
            Assert.True(list.Items.Single(i => i.Channel == CollectionChannelSwitch.App).Enabled);

            // Closing a missing api row is not a change: no audit, but the row is written so the state is recorded.
            var closer = Guid.NewGuid();
            var closed = await channels.SetAsync("api", false, null, TestAudit.Actor(closer), null);
            Assert.Equal((false, closer), (closed.Enabled, closed.UpdatedBy));
            Assert.NotNull(closed.UpdatedAt);
            Assert.Equal(0L, await AuditCountAsync(cs, closer));

            // Opening a missing api row is a change from the effective "closed": one audit.
            await ExecAsync(cs, "DELETE FROM collection_channel_switches WHERE channel = 'api';");
            var opener = Guid.NewGuid();
            var opened = await channels.SetAsync("api", true, null, TestAudit.Actor(opener), null);
            Assert.True(opened.Enabled);
            Assert.Equal(1L, await AuditCountAsync(cs, opener));
            Assert.DoesNotContain(CollectionChannelSwitch.Api, (await visibility.GetExclusionAsync()).DisabledChannels);
            Assert.Contains((await store.GetSiteTargetsAsync(tenant, site)).Items, i => i.Provider == "deepseek_api" && i.Enabled);
        }
        finally { await channels.SetAsync("api", true, null, TestAudit.Actor(Guid.NewGuid()), null); }
    }

    [CollectionChannelMySqlFact]
    public async Task AdminWritesRefuseUnknownChannelsAndStaleVersions()
    {
        var channels = new CollectionChannelStore(new MySqlDatabase(ConnectionString()), TestAudit.Writer);
        var notFound = await Assert.ThrowsAsync<CollectorStoreException>(() => channels.SetAsync("domestic_collector", false, null, TestAudit.Actor(Guid.NewGuid()), null));
        Assert.Equal((CollectionChannelRules.ChannelNotFoundCode, 404), (notFound.Code, notFound.StatusCode));
        var list = await channels.ListAsync();
        Assert.Equal([CollectionChannelSwitch.Api, CollectionChannelSwitch.App], list.Items.Take(2).Select(i => i.Channel));
        var app = list.Items.Single(i => i.Channel == CollectionChannelSwitch.App);
        var stale = (app.UpdatedAt ?? DateTimeOffset.UtcNow).AddSeconds(-1);
        var conflict = await Assert.ThrowsAsync<CollectorStoreException>(() => channels.SetAsync("app", app.Enabled, stale, TestAudit.Actor(Guid.NewGuid()), null));
        Assert.Equal((CollectionChannelRules.VersionConflictCode, 409), (conflict.Code, conflict.StatusCode));
        // Re-sending the current state with the current version changes nothing (no new audit stamp).
        var same = await channels.SetAsync("app", app.Enabled, app.UpdatedAt, TestAudit.Actor(Guid.NewGuid()), null);
        Assert.Equal(app.UpdatedAt, same.UpdatedAt);
    }

    private static async Task<(Guid Tenant, Guid Site)> SeedAsync(string cs)
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO tenants (id,name,status,created_at,updated_at) VALUES (UUID_TO_BIN(@tenant),'collection-channel-test','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@host,'Seed','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id,tenant_id,time_zone,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@zone,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@host", $"collection-channel-{site:N}.test"), ("@zone", Zone));
        return (tenant, site);
    }

    private static async Task<Dictionary<string, bool>> EnabledAsync(string cs, Guid site)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("SELECT target_key, enabled FROM site_targets WHERE site_id=UUID_TO_BIN(@site);", connection);
        command.Parameters.AddWithValue("@site", site.ToString());
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result[reader.GetString(0)] = reader.GetBoolean(1);
        return result;
    }

    private static async Task<long> AuditCountAsync(string cs, Guid actor)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM admin_audit_events
            WHERE actor_user_id = UUID_TO_BIN(@actor) AND action = @action AND target_id = 'api';
            """, connection);
        command.Parameters.AddWithValue("@actor", actor.ToString());
        command.Parameters.AddWithValue("@action", AdminAuditActions.CollectionChannelSet);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
}

public sealed class CollectionChannelMySqlFactAttribute : FactAttribute
{
    public CollectionChannelMySqlFactAttribute(bool requiresDevice = false)
    {
        var variable = requiresDevice ? "JOGEOAI_CLORO_DEVICE_TEST_CONNECTION" : "JOGEOAI_COLLECTION_CHANNEL_TEST_CONNECTION";
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = $"需要独立测试库 {variable}，已执行至迁移 {(requiresDevice ? "062" : "060")}。";
    }
}
