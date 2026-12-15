using Jogeoai.Api;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 任务透视（monitoring/task-status）的 SQL 口径，覆盖 PRD AC1–AC6。只在已执行 001–065 全部迁移的独立测试库上运行
/// （JOGEOAI_DASHBOARD_TEST_CONNECTION，未设置时跳过），不能使用业务库 jogeoai。每个用例自建新团队并在结束时按团队 / 品牌清理。
/// </summary>
public sealed class MonitoringTaskStatusSqlTests
{
    private static readonly AnalyticsFilterRequest All = new(CollectionScope: "all");

    /// <summary>AC1 / AC2：各状态检测归入正确分类；同一检测同时缺规则解析与口碑判定时 analyzing 只计 1。</summary>
    [DashboardMySqlFact]
    public async Task EveryCollectionStateLandsInItsBucketAndAnalysisIsCountedOncePerCheck()
    {
        var cs = ConnectionString();
        var (analytics, fixture) = await CreateFixtureAsync(cs);
        try
        {
            var before = DateTimeOffset.UtcNow.AddMinutes(-1);
            var view = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, All);
            // 排队：API pending、App 任务待领取；执行：API running、App 采集中、国内网页已领取。已结束轮次里的 pending 不计入。
            Assert.Equal(new MonitoringTaskStatusLive(Queued: 2, Running: 3, Analyzing: 3, AnalyzingMentions: 2, AnalyzingReputation: 2),
                view.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(Completed: 4, Failed: 1, NotCollected: 1), view.Window);
            Assert.True(view.Active);
            Assert.InRange(view.AsOf, before, DateTimeOffset.UtcNow.AddMinutes(1));
        }
        finally { await CleanupAsync(cs, fixture.Tenant, fixture.Site); }
    }

    /// <summary>AC3：engine、collectionScope 同时作用于实时与区间计数；from / to 只影响区间计数。</summary>
    [DashboardMySqlFact]
    public async Task EngineAndScopeFilterEverythingWhileTheWindowOnlyMovesWindowCounts()
    {
        var cs = ConnectionString();
        var (analytics, fixture) = await CreateFixtureAsync(cs);
        try
        {
            var qwen = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site,
                new AnalyticsFilterRequest(Engines: ["qwen"], CollectionScope: "all"));
            Assert.Equal(new MonitoringTaskStatusLive(1, 1, 0, 0, 0), qwen.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 1), qwen.Window);

            var app = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(CollectionScope: "app"));
            Assert.Equal(qwen.Live, app.Live);
            Assert.Equal(qwen.Window, app.Window);

            var api = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(CollectionScope: "api"));
            Assert.Equal(new MonitoringTaskStatusLive(1, 1, 3, 2, 2), api.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(4, 1, 0), api.Window);

            var web = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(CollectionScope: "web"));
            Assert.Equal(new MonitoringTaskStatusLive(0, 1, 0, 0, 0), web.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 0), web.Window);

            var now = DateTimeOffset.UtcNow;
            var past = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site,
                new AnalyticsFilterRequest(From: now.AddDays(-20), To: now.AddDays(-19), CollectionScope: "all"));
            var full = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, All);
            Assert.Equal(full.Live, past.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 0), past.Window);
            Assert.True(past.Active);
            var today = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site,
                new AnalyticsFilterRequest(From: now.AddDays(-1), To: now.AddMinutes(5), CollectionScope: "all"));
            Assert.Equal(full.Window, today.Window);

            Assert.Equal("INVALID_TIME_RANGE", (await Assert.ThrowsAsync<CollectorStoreException>(() =>
                analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site,
                    new AnalyticsFilterRequest(From: now, To: now.AddDays(-1), CollectionScope: "all")))).Code);
        }
        finally { await CleanupAsync(cs, fixture.Tenant, fixture.Site); }
    }

    /// <summary>AC4：其他团队与同团队其他品牌的检测不计入；跨团队读取返回 RESOURCE_NOT_FOUND。</summary>
    [DashboardMySqlFact]
    public async Task OtherTeamsAndOtherBrandsAreNotCounted()
    {
        var cs = ConnectionString();
        var (analytics, fixture) = await CreateFixtureAsync(cs);
        var management = new ManagementStore(new MySqlDatabase(cs));
        var otherTenant = await CreateTenantAsync(cs);
        Guid otherTeamSite = Guid.Empty, siblingSite = Guid.Empty;
        try
        {
            otherTeamSite = await SeedSmallBrandAsync(cs, management, otherTenant, "Other Team", "other-team.test");
            // 免费体验版只允许 1 个品牌；同团队第二个品牌需要 pro 套餐（清理见 CleanupAsync 的 tenant_subscriptions）。
            await ExecuteAsync(cs, """
                INSERT INTO tenant_subscriptions (id,tenant_id,plan_code,source,started_at,expires_at,created_at,updated_at)
                VALUES (UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),'pro','admin',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)+INTERVAL 1 MONTH,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@id", Guid.NewGuid().ToString()), ("@tenant", fixture.Tenant.ToString()));
            siblingSite =await SeedSmallBrandAsync(cs, management, fixture.Tenant, "Sibling", "sibling.test");

            var view = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, All);
            Assert.Equal(new MonitoringTaskStatusLive(2, 3, 3, 2, 2), view.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(4, 1, 1), view.Window);

            var sibling = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, siblingSite, All);
            Assert.Equal(new MonitoringTaskStatusLive(1, 0, 0, 0, 0), sibling.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 1, 0), sibling.Window);

            Assert.Equal("RESOURCE_NOT_FOUND", (await Assert.ThrowsAsync<CollectorStoreException>(() =>
                analytics.MonitoringTaskStatusAsync(otherTenant, fixture.Site, All))).Code);
            Assert.Equal("RESOURCE_NOT_FOUND", (await Assert.ThrowsAsync<CollectorStoreException>(() =>
                analytics.MonitoringTaskStatusAsync(fixture.Tenant, otherTeamSite, All))).Code);
        }
        finally
        {
            if (siblingSite != Guid.Empty) await CleanupAsync(cs, fixture.Tenant, siblingSite, removeTenant: false);
            await CleanupAsync(cs, fixture.Tenant, fixture.Site);
            if (otherTeamSite != Guid.Empty) await CleanupAsync(cs, otherTenant, otherTeamSite);
            else await ExecuteAsync(cs, "DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", otherTenant.ToString()));
        }
    }

    /// <summary>AC5：未传 collectionScope 时不计入停用的模型（057）与关闭的渠道（060）；显式 collectionScope 时照常计入。</summary>
    [DashboardMySqlFact]
    public async Task DisabledModelsAndClosedChannelsAreExcludedOnlyWithoutCollectionScope()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var (analytics, fixture) = await CreateFixtureAsync(cs);
        var models = new ModelVisibilityStore(database, TestAudit.Writer);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var actor = Guid.NewGuid();
        // What the controller sends without collectionScope (AnalyticsController.AllSourcesFilter): every non-App source.
        var defaults = new AnalyticsFilterRequest(Providers: AnalyticsSourceDefaults.Providers,
            CaptureModes: AnalyticsSourceDefaults.CaptureModes, EvidenceClasses: AnalyticsSourceDefaults.EvidenceClasses);
        var appOnly = new AnalyticsFilterRequest(Providers: [AppChannelDefinition.Provider], CaptureModes: [AppChannelDefinition.CaptureMode]);
        // The switches are global rows of the shared test database: keep their exact state (including a missing row) and put it
        // back afterwards instead of forcing them on.
        var savedModel = await SwitchRowAsync(cs, "model_visibility", "engine", "deepseek");
        var savedApi = await SwitchRowAsync(cs, "collection_channel_switches", "channel", "api");
        var savedApp = await SwitchRowAsync(cs, "collection_channel_switches", "channel", "app");
        try
        {
            var open = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, defaults);
            Assert.Equal(new MonitoringTaskStatusLive(1, 2, 3, 2, 2), open.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(4, 1, 0), open.Window);
            var appOpen = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, appOnly);
            Assert.Equal(new MonitoringTaskStatusLive(1, 1, 0, 0, 0), appOpen.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 1), appOpen.Window);

            // 057: the web check's model is hidden system-wide.
            await models.SetAsync("deepseek", false, null, TestAudit.Actor(actor), null);
            var hidden = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, defaults);
            Assert.Equal(new MonitoringTaskStatusLive(1, 1, 3, 2, 2), hidden.Live);
            Assert.Equal(open.Window, hidden.Window);

            // 060: the domestic API channel (doubao_api) and the App channel are closed.
            await channels.SetAsync("api", false, null, TestAudit.Actor(actor), null);
            await channels.SetAsync("app", false, null, TestAudit.Actor(actor), null);
            var closed = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, defaults);
            Assert.Equal(new MonitoringTaskStatusLive(0, 0, 0, 0, 0), closed.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 0), closed.Window);
            Assert.False(closed.Active);
            var appClosed = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, appOnly);
            Assert.Equal(new MonitoringTaskStatusLive(0, 0, 0, 0, 0), appClosed.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(0, 0, 0), appClosed.Window);

            // An explicit collectionScope keeps the records-list rule: nothing is excluded.
            var scoped = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, All);
            Assert.Equal(new MonitoringTaskStatusLive(2, 3, 3, 2, 2), scoped.Live);
            Assert.Equal(new MonitoringTaskStatusWindow(4, 1, 1), scoped.Window);
        }
        finally
        {
            await RestoreSwitchRowAsync(cs, "model_visibility", "engine", "deepseek", savedModel);
            await RestoreSwitchRowAsync(cs, "collection_channel_switches", "channel", "api", savedApi);
            await RestoreSwitchRowAsync(cs, "collection_channel_switches", "channel", "app", savedApp);
            ModelVisibilityStore.Invalidate(database);
            await CleanupAsync(cs, fixture.Tenant, fixture.Site);
        }
    }

    private sealed record SwitchRow(bool Enabled, string? UpdatedBy, DateTime UpdatedAt);

    // table / keyColumn are fixed identifiers from this class, never user input.
    private static async Task<SwitchRow?> SwitchRowAsync(string cs, string table, string keyColumn, string key)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            $"SELECT enabled, BIN_TO_UUID(updated_by), updated_at FROM {table} WHERE {keyColumn} = @key;", connection);
        command.Parameters.AddWithValue("@key", key);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new SwitchRow(reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetDateTime(2));
    }

    private static Task RestoreSwitchRowAsync(string cs, string table, string keyColumn, string key, SwitchRow? row)
        => row is null
            ? ExecuteAsync(cs, $"DELETE FROM {table} WHERE {keyColumn} = @key;", ("@key", key))
            : ExecuteAsync(cs, $"""
                UPDATE {table} SET enabled = @enabled, updated_by = UUID_TO_BIN(@by), updated_at = @at WHERE {keyColumn} = @key;
                """, ("@enabled", row.Enabled), ("@by", (object?)row.UpdatedBy ?? DBNull.Value), ("@at", row.UpdatedAt), ("@key", key));

    /// <summary>AC6：历史补算批次（064）的分析版本不是已发布版本，它的待解析工作不计入 analyzing。</summary>
    [DashboardMySqlFact]
    public async Task HistoryRepairReleaseWorkIsNotAnalyzing()
    {
        var cs = ConnectionString();
        var (analytics, fixture) = await CreateFixtureAsync(cs);
        try
        {
            var repair = Guid.NewGuid();
            await ExecuteAsync(cs, """
                INSERT INTO analysis_releases (id, tenant_id, site_id, version, subject_config_version, subject_snapshot,
                    extractor_version, metric_version, detail_version, url_normalization_version, status, created_at)
                SELECT UUID_TO_BIN(@repair), r.tenant_id, r.site_id,
                       (SELECT MAX(r2.version) + 1 FROM analysis_releases r2 WHERE r2.site_id = r.site_id),
                       r.subject_config_version, r.subject_snapshot, r.extractor_version, r.metric_version,
                       r.detail_version, r.url_normalization_version, 'building', UTC_TIMESTAMP(6)
                FROM analysis_releases r WHERE r.id = UUID_TO_BIN(@published);
                INSERT INTO analysis_check_work (release_id, check_id, tenant_id, site_id, status, created_at, updated_at)
                SELECT UUID_TO_BIN(@repair), c.id, c.tenant_id, c.site_id, 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM visibility_checks c
                WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status = 'succeeded';
                """, ("@repair", repair.ToString()), ("@published", fixture.Release.ToString()),
                ("@tenant", fixture.Tenant.ToString()), ("@site", fixture.Site.ToString()));
            Assert.Equal(4, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@repair) AND status = 'pending';",
                ("@repair", repair.ToString())));

            var view = await analytics.MonitoringTaskStatusAsync(fixture.Tenant, fixture.Site, All);
            Assert.Equal(new MonitoringTaskStatusLive(2, 3, 3, 2, 2), view.Live);
        }
        finally { await CleanupAsync(cs, fixture.Tenant, fixture.Site); }
    }

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("JOGEOAI_DASHBOARD_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_DASHBOARD_TEST_CONNECTION。");
        var builder = new MySqlConnectionStringBuilder(value!);
        Assert.NotEqual("jogeoai", builder.Database);
        return TestCollectionChannels.WithApiOpen(value!);
    }

    private sealed record Fixture(Guid Tenant, Guid Site, Guid Release);

    /// <summary>
    /// One brand with an active run (status running) and a finished run (status partial_failed):
    /// <list type="bullet">
    /// <item>active run — API pending, API running, App pending + task pending, App pending + task collecting,
    /// domestic web pending + task leased;</item>
    /// <item>finished run — four succeeded API answers (S1 mention done / reputation retry, S2 both unfinished, S3 mention
    /// unfinished, S4 both done), one failed API check, one cancelled App check and a leftover pending API check.</item>
    /// </list>
    /// Unfinished analysis work is held as processing under a long lease, so a concurrent analysis worker cannot complete it.
    /// </summary>
    private static async Task<(AnalyticsQueryStore Analytics, Fixture Fixture)> CreateFixtureAsync(string cs)
    {
        var database = new MySqlDatabase(cs);
        var management = new ManagementStore(database);
        var analyzer = new AnalysisStore(database);
        var analytics = new AnalyticsQueryStore(database, analyzer);
        var tenant = await CreateTenantAsync(cs);
        var brand = await management.CreateBrandAsync(tenant, new BrandWrite("Acme", "acme.test", TimeZone: "UTC",
            Description: "测试品牌提供设备与服务。"));
        var site = brand.SiteId;
        var prompt = (await management.CreatePromptAsync(tenant, site, new PromptWrite("best tools"))).PromptId;
        var now = DateTimeOffset.UtcNow;
        var (activeRun, activeTarget) = await SeedRunAsync(cs, tenant, site, "running", now.AddMinutes(-30));
        var (doneRun, doneTarget) = await SeedRunAsync(cs, tenant, site, "partial_failed", now.AddHours(-2));

        var s1 = await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 1, Api, "succeeded", "Acme is great", now.AddHours(-1));
        var s2 = await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 2, Api, "succeeded", "Acme is fine", now.AddHours(-1));
        var s3 = await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 3, Api, "succeeded", "Acme again", now.AddHours(-1));
        var s4 = await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 4, Api, "succeeded", "Acme done", now.AddHours(-1));
        for (var attempt = 0; attempt < 5; attempt++) await analyzer.ProcessPendingAsync("task-status-test", 100);
        var release = Guid.Parse((string)(await ScalarAsync(cs,
            "SELECT BIN_TO_UUID(published_release_id) FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.ToString())))!);
        Assert.Equal(4, await CountAsync(cs, """
            SELECT COUNT(*) FROM analysis_check_work w JOIN check_analysis a ON a.release_id = w.release_id AND a.check_id = w.check_id
            WHERE w.release_id = UUID_TO_BIN(@release) AND w.site_id = UUID_TO_BIN(@site) AND w.status = 'completed';
            """, ("@release", release.ToString()), ("@site", site.ToString())));
        // Reputation: S1 retry, S2 pending, S4 completed. Then S2 / S3 mention work back to an unfinished state (leased).
        await ExecuteAsync(cs, """
            INSERT INTO reputation_check_work (release_id, check_id, tenant_id, site_id, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@s1), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'retry', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)),
                   (UUID_TO_BIN(@release), UUID_TO_BIN(@s2), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)),
                   (UUID_TO_BIN(@release), UUID_TO_BIN(@s4), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'completed', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            UPDATE analysis_check_work SET status = 'processing', lease_owner = 'task-status-test',
                lease_until = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL 1 HOUR), updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND check_id IN (UUID_TO_BIN(@s2), UUID_TO_BIN(@s3));
            """, ("@release", release.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()),
            ("@s1", s1.ToString()), ("@s2", s2.ToString()), ("@s3", s3.ToString()), ("@s4", s4.ToString()));

        await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 5, Api, "failed", null, now.AddHours(-1));
        await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 6, App, "cancelled", null, now.AddMinutes(-50));
        // A pending check left behind by a finished run is not live (PRD Risks: only queued / running runs are scanned).
        await SeedCheckAsync(cs, tenant, site, doneRun, doneTarget, prompt, 7, Api, "pending", null, null, queue: false);

        await SeedCheckAsync(cs, tenant, site, activeRun, activeTarget, prompt, 1, Api, "pending", null, null, queue: false);
        await SeedCheckAsync(cs, tenant, site, activeRun, activeTarget, prompt, 2, Api, "running", null, null, queue: false);
        var appQueued = await SeedCheckAsync(cs, tenant, site, activeRun, activeTarget, prompt, 3, App, "pending", null, null, queue: false);
        await SeedCollectorTaskAsync(cs, tenant, activeRun, appQueued, "qwen", "consumer_app", "pending");
        var appCollecting = await SeedCheckAsync(cs, tenant, site, activeRun, activeTarget, prompt, 4, App, "pending", null, null, queue: false);
        await SeedCollectorTaskAsync(cs, tenant, activeRun, appCollecting, "qwen", "consumer_app", "collecting");
        var webLeased = await SeedCheckAsync(cs, tenant, site, activeRun, activeTarget, prompt, 5, Web, "pending", null, null, queue: false);
        await SeedCollectorTaskAsync(cs, tenant, activeRun, webLeased, "deepseek", "consumer_web", "leased");
        return (analytics, new Fixture(tenant, site, release));
    }

    private sealed record Source(string Provider, string Engine, string CaptureMode, string EvidenceClass);
    private static readonly Source Api = new("doubao_api", "doubao", "api", "api_response");
    private static readonly Source App = new(AppChannelDefinition.Provider, "qwen", AppChannelDefinition.CaptureMode, "observed_surface");
    private static readonly Source Web = new("domestic_collector", "deepseek", "scraped", "observed_surface");

    /// <summary>A second brand with one live pending API check and one failed API check (AC4).</summary>
    private static async Task<Guid> SeedSmallBrandAsync(string cs, ManagementStore management, Guid tenant, string name, string domain)
    {
        var brand = await management.CreateBrandAsync(tenant, new BrandWrite(name, domain, TimeZone: "UTC",
            Description: "测试品牌提供设备与服务。"));
        var prompt = (await management.CreatePromptAsync(tenant, brand.SiteId, new PromptWrite("other tools"))).PromptId;
        var now = DateTimeOffset.UtcNow;
        var (run, target) = await SeedRunAsync(cs, tenant, brand.SiteId, "running", now.AddMinutes(-10));
        await SeedCheckAsync(cs, tenant, brand.SiteId, run, target, prompt, 1, Api, "pending", null, null, queue: false);
        await SeedCheckAsync(cs, tenant, brand.SiteId, run, target, prompt, 2, Api, "failed", null, now.AddMinutes(-5));
        return brand.SiteId;
    }

    private static async Task<Guid> CreateTenantAsync(string cs)
    {
        var tenant = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), 'task status fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()));
        return tenant;
    }

    private static async Task<(Guid Run, Guid Target)> SeedRunAsync(string cs, Guid tenant, Guid site, string status, DateTimeOffset createdAt)
    {
        var run = Guid.NewGuid();
        var target = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key,
                requested_at, total_checks, succeeded_checks, created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @status, @key,
                @created, 0, 0, @created, @created);
            INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode,
                country, locale, created_at)
            VALUES (UUID_TO_BIN(@target), UUID_TO_BIN(@run), 'doubao', 'doubao_api', @targetKey,
                'api', 'CN', 'zh-CN', @created);
            """, ("@run", run.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()),
            ("@status", status), ("@key", Guid.NewGuid().ToString()), ("@created", createdAt.UtcDateTime),
            ("@target", target.ToString()), ("@targetKey", Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '0')));
        return (run, target);
    }

    private static async Task<Guid> SeedCheckAsync(string cs, Guid tenant, Guid site, Guid run, Guid target, Guid prompt,
        int sample, Source source, string status, string? answer, DateTimeOffset? captured, bool queue = true)
    {
        var check = Guid.NewGuid();
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new MySqlCommand("""
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider,
                status, prompt_snapshot, answer, answer_present, captured_at, capture_mode, evidence_class,
                country, locale, run_target_id, sample_index, prompt_version_id, prompt_tags_snapshot,
                branded_status_snapshot, subject_config_version, model_version, created_at, updated_at)
            SELECT UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), p.id,
                @engine, @provider, @status, p.content, @answer, @present, @captured,
                @mode, @evidence, 'CN', 'zh-CN', UUID_TO_BIN(@target), @sample,
                p.current_version_id, JSON_ARRAY(), 'unbranded', b.subject_config_version, NULL,
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM prompts p JOIN site_brand_settings b ON b.site_id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@check", check.ToString());
            insert.Parameters.AddWithValue("@tenant", tenant.ToString());
            insert.Parameters.AddWithValue("@site", site.ToString());
            insert.Parameters.AddWithValue("@run", run.ToString());
            insert.Parameters.AddWithValue("@prompt", prompt.ToString());
            insert.Parameters.AddWithValue("@target", target.ToString());
            insert.Parameters.AddWithValue("@sample", sample);
            insert.Parameters.AddWithValue("@engine", source.Engine);
            insert.Parameters.AddWithValue("@provider", source.Provider);
            insert.Parameters.AddWithValue("@mode", source.CaptureMode);
            insert.Parameters.AddWithValue("@evidence", source.EvidenceClass);
            insert.Parameters.AddWithValue("@status", status);
            insert.Parameters.AddWithValue("@answer", answer ?? (object)DBNull.Value);
            insert.Parameters.AddWithValue("@present", !string.IsNullOrWhiteSpace(answer));
            insert.Parameters.AddWithValue("@captured", captured?.UtcDateTime ?? (object)DBNull.Value);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        if (queue) await AnalysisEnqueue.QueueAsync(connection, transaction, check, CancellationToken.None);
        await transaction.CommitAsync();
        return check;
    }

    private static async Task SeedCollectorTaskAsync(string cs, Guid tenant, Guid run, Guid check, string platform, string channel,
        string status)
    {
        var leased = status is "leased" or "collecting";
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("""
            INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language, channel,
                question_snapshot, status, lease_owner, lease_until, next_attempt_at, created_at, updated_at)
            SELECT UUID_TO_BIN(@task), UUID_TO_BIN(@tenant), UUID_TO_BIN(@run), UUID_TO_BIN(@check), e.id, @platform, 'cn', 'zh-CN',
                @channel, 'best tools', @status, @owner, @until, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collector_platform_entries e
            WHERE e.platform_code = @platform AND e.channel = @channel
            ORDER BY e.version DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("@task", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("@tenant", tenant.ToString());
        command.Parameters.AddWithValue("@run", run.ToString());
        command.Parameters.AddWithValue("@check", check.ToString());
        command.Parameters.AddWithValue("@platform", platform);
        command.Parameters.AddWithValue("@channel", channel);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@owner", leased ? "task-status-test" : DBNull.Value);
        command.Parameters.AddWithValue("@until", leased ? DateTime.UtcNow.AddHours(1) : DBNull.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task ExecuteAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private static async Task<long> CountAsync(string cs, string sql, params (string Name, object Value)[] parameters)
        => Convert.ToInt64(await ScalarAsync(cs, sql, parameters));

    /// <summary>
    /// Deletes one brand of a fixture tenant in dependency order; every predicate is scoped to that tenant / brand (never a broad
    /// truncate). <paramref name="removeTenant"/> = false keeps the tenant for its other brands.
    /// </summary>
    private static async Task CleanupAsync(string cs, Guid tenant, Guid site, bool removeTenant = true)
    {
        var statements = new List<string>
        {
            "DELETE FROM analytics_snapshot_projections WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analytics_snapshots WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analysis_jobs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM reputation_check_work WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE q FROM query_term_facts q JOIN check_query_events e ON e.release_id = q.release_id AND e.check_id = q.check_id AND e.query_hash = q.query_hash JOIN check_analysis a ON a.release_id = e.release_id AND a.check_id = e.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE c FROM citation_classifications c JOIN check_analysis a ON a.release_id = c.release_id AND a.check_id = c.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE g FROM google_internal_events g JOIN check_analysis a ON a.release_id = g.release_id AND a.check_id = g.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE c FROM citation_events c JOIN check_analysis a ON a.release_id = c.release_id AND a.check_id = c.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE q FROM check_query_events q JOIN check_analysis a ON a.release_id = q.release_id AND a.check_id = q.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE m FROM mention_evidence m JOIN check_analysis a ON a.release_id = m.release_id AND a.check_id = m.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE p FROM check_subject_presence p JOIN check_analysis a ON a.release_id = p.release_id AND a.check_id = p.check_id WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site);",
            "DELETE FROM check_detailed_completions WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "UPDATE check_analysis SET completed_event_id = NULL WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM check_analysis WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE e FROM analysis_events e JOIN analysis_check_work w ON w.release_id = e.release_id AND w.check_id = e.check_id WHERE w.tenant_id = UUID_TO_BIN(@tenant) AND w.site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analysis_check_work WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM site_analysis_state WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analysis_releases WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analytics_check_arrivals WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE t FROM collector_tasks t JOIN visibility_runs r ON r.id = t.run_id WHERE t.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site);",
            "DELETE FROM provider_tasks WHERE run_id IN (SELECT id FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site));",
            "DELETE FROM citations WHERE check_id IN (SELECT id FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site));",
            "DELETE FROM mentions WHERE check_id IN (SELECT id FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site));",
            "DELETE FROM schedule_slots WHERE schedule_id IN (SELECT id FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site));",
            "DELETE FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM collection_previews WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompt_imports WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM run_engines WHERE run_id IN (SELECT id FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site));",
            "DELETE FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "UPDATE prompts SET current_version_id = NULL WHERE site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompt_version_tags WHERE prompt_version_id IN (SELECT id FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site));",
            "DELETE FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompts WHERE site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompt_groups WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM subject_config_revisions WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM subject_terms WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM competitors WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM tags WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM site_brand_settings WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM onboarding_progress WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM brand_research_jobs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);",
        };
        if (removeTenant)
            statements.AddRange(
            [
                "DELETE FROM usage_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);",
                "DELETE FROM outbox_events WHERE tenant_id = UUID_TO_BIN(@tenant);",
                "DELETE FROM tenant_subscriptions WHERE tenant_id = UUID_TO_BIN(@tenant);",
                "DELETE FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant);",
                "DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant);",
            ]);

        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            foreach (var sql in statements)
            {
                await using var command = new MySqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("@tenant", tenant.ToString());
                command.Parameters.AddWithValue("@site", site.ToString());
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }
}
