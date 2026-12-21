using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页端目标（web_collector，Trellis 12-21-web-channel-monitoring-api，隔离库须已执行 091）：目录对全部租户的网页端段、保存与回显、
/// 「网页采集」开关关闭时的保留、未开启监控的品牌保存不建计划也不预留、只有网页端（只有文心）的品牌可以开启监控、提问平台范围、
/// 团队默认与系统基线。每个用例自己打开或关闭开关，结束时恢复原状（种子为关闭）。
/// </summary>
public sealed partial class AppSiteTargetsSqlTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static SiteTargetWrite WebTarget(string engine, bool enabled = true, MonitoringFrequency frequency = MonitoringFrequency.Daily,
        AnswerMode? mode = null)
        => new("web_collector", engine, "consumer_web", "CN", "zh-CN", enabled, mode, frequency);

    // Cloro targets in several regions: 20 distinct API targets.
    private static SiteTargetWrite[] CloroTargets(int count)
        => (from region in new[] { ("US", "en-US"), ("GB", "en-GB"), ("DE", "de-DE"), ("JP", "ja-JP"), ("FR", "fr-FR"), ("CA", "en-CA") }
            from engine in AnswerProviderDefinition.Cloro.Engines
            select new SiteTargetWrite("cloro", engine, "scraped", region.Item1, region.Item2)).Take(count).ToArray();

    // Runs the body with the web switch set to the given state and restores the stored state (or its absence) afterwards.
    internal static async Task WithWebSwitchAsync(string cs, bool enabled, Func<Task> body)
    {
        var migrated = await RowsAsync(cs, """
            SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
              AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%';
            """);
        Assert.True(migrated[0][0] == "1", "网页端用例需要已执行迁移 091 的隔离库。");
        var before = await RowsAsync(cs, "SELECT enabled FROM collection_channel_switches WHERE channel = 'web';");
        await ExecAsync(cs, """
            INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at) VALUES ('web', @enabled, NULL, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE enabled = VALUES(enabled);
            """, ("@enabled", enabled));
        ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        try { await body(); }
        finally
        {
            if (before.Count == 0) await ExecAsync(cs, "DELETE FROM collection_channel_switches WHERE channel = 'web';");
            else await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = 'web';",
                ("@enabled", before[0][0] is "1" or "True"));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        }
    }

    private static async Task<long> CountAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => long.Parse((await RowsAsync(cs, sql, args))[0][0]!, System.Globalization.CultureInfo.InvariantCulture);

    [AppChannelMySqlFact]
    public Task CatalogListsFastOnlyWebRowsForEveryTenantWhileTheWebSwitchIsOpen() => IsolatedAsync(async (cs, _) =>
    {
        var tenant = Guid.NewGuid();
        // A store whose App channel is open for nobody: web rows do not depend on the App open list.
        var store = new ManagementStore(new MySqlDatabase(cs));
        await WithWebSwitchAsync(cs, false, async () =>
            Assert.DoesNotContain(await store.GetTargetCatalogAsync(tenantId: tenant), c => c.Provider == "web_collector"));
        await WithWebSwitchAsync(cs, true, async () =>
        {
            var catalog = await store.GetTargetCatalogAsync(tenantId: tenant);
            var web = catalog.Where(c => c.Provider == "web_collector").ToArray();
            Assert.Equal(WebChannelDefinition.Engines, web.Select(c => c.Engine));
            Assert.Equal(web, catalog.Skip(catalog.Count - web.Length));
            Assert.DoesNotContain(catalog, c => c.Provider == "app_collector");
            foreach (var row in web)
                Assert.Equal(ManagementStore.WebCatalogRow(row.Engine, new ManagementStore.AppEntryState(true, null)), row);
            Assert.All(web, row => Assert.Equal(((decimal?)null, CollectionChannel.Web, true),
                (row.DeepThinkingExtraCredits, row.Channel!.Value, row.MonitoringEligible)));
            Assert.All(web, row => Assert.Equal([AnswerMode.Fast], row.SupportedAnswerModes!));
            Assert.Equal("文心一言", web.Single(c => c.Engine == "ernie").DisplayName);
            // The legacy desktop rows stay as they were (not monitoring-eligible).
            Assert.All(catalog.Where(c => c.Provider == "domestic_collector"), c => Assert.False(c.MonitoringEligible));
            // An App-open tenant: App rows, then web rows.
            var open = await OpenStore(cs, tenant).GetTargetCatalogAsync(tenantId: tenant);
            Assert.Equal(web, open.Skip(open.Count - web.Length));
            Assert.Equal("app_collector", open[open.Count - web.Length - 1].Provider);
            // Availability follows the consumer_web entry only.
            try
            {
                await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'kimi' AND channel = 'consumer_web';");
                var kimi = (await store.GetTargetCatalogAsync(tenantId: tenant)).Single(c => c.Provider == "web_collector" && c.Engine == "kimi");
                Assert.Equal((false, "unavailable"), (kimi.Enabled, kimi.Availability));
            }
            finally { await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'kimi' AND channel = 'consumer_web';"); }
        });
    });

    // Review #1 / #15: the echoed rows are saved back unchanged; review #3: a brand that does not monitor yet gets no plan, no run and
    // no reservation from a save.
    [AppChannelMySqlFact]
    public Task WebTargetsSaveReadAndResaveUnchangedWithoutStartingMonitoring() => IsolatedAsync(async (cs, seedTenant) =>
        await WithWebSwitchAsync(cs, true, async () =>
        {
            var tenant = await seedTenant();
            var site = await SeedBrandAsync(cs, tenant, "网页端", follows: false, locale: "en-GB", created: "2026-05-01");
            var store = new ManagementStore(new MySqlDatabase(cs));
            var today = Day(Today());
            var version = (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion;
            // 20 API targets plus web targets: the web targets take none of the 20.
            SiteTargetWrite[] targets = [.. CloroTargets(MonitoringMatrix.MaxTargets), WebTarget("deepseek"),
                WebTarget("ernie", frequency: MonitoringFrequency.Weekly), WebTarget("kimi", enabled: false)];
            var view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(version, targets, SiteTargetsScope.Monitoring), markIndividual: true);
            var rows = await TargetRowsAsync(cs, site);
            var deepseek = rows[CollectionIdentity.WebTargetKey("deepseek")];
            Assert.Equal(new TargetRow("web_collector", "deepseek", "consumer_web", "CN", "zh-CN", true, null, "daily", today, true, deepseek.UpdatedAt), deepseek);
            var ernie = rows[CollectionIdentity.WebTargetKey("ernie")];
            Assert.Equal(("weekly", today, (string?)null), (ernie.Frequency, ernie.Anchor, ernie.Mode));
            Assert.False(rows[CollectionIdentity.WebTargetKey("kimi")].Enabled);

            // The response lists web rows last, as monitoring rows with the model catalog names and fast only.
            var web = view.Items.Where(i => i.Provider == "web_collector").ToArray();
            Assert.Equal(["deepseek", "ernie", "kimi"], web.Select(i => i.Engine));
            Assert.Equal(web, view.Items.Skip(view.Items.Count - 3));
            var item = web[0];
            Assert.Equal((CollectionChannel.Web, true, "DeepSeek", "available", AnswerMode.Fast, CollectionIdentity.WebTargetKey("deepseek")),
                (item.Channel!.Value, item.MonitoringEligible, item.DisplayName, item.Availability, item.AnswerMode!.Value, item.TargetKey));
            Assert.Equal([AnswerMode.Fast], item.SupportedAnswerModes);
            Assert.Null(item.DeepThinkingExtraCredits);
            Assert.Equal("文心一言", web[1].DisplayName);

            // Save what was read (what a page does) and read again: nothing changes but the version.
            var echo = view.Items.Select(i => new SiteTargetWrite(i.Provider, i.Engine, i.CaptureMode, i.Country, i.Locale, i.Enabled,
                i.AnswerMode, i.Frequency!.Value, i.Device)).ToArray();
            var again = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, echo, SiteTargetsScope.Monitoring), markIndividual: true);
            Assert.Equal(view.ConfigVersion + 1, again.ConfigVersion);
            Assert.Equal(JsonSerializer.Serialize(view.Items, WebJson), JsonSerializer.Serialize(again.Items, WebJson));
            var reread = await TargetRowsAsync(cs, site);
            Assert.Equal(rows.ToDictionary(r => r.Key, r => r.Value with { UpdatedAt = "" }), reread.ToDictionary(r => r.Key, r => r.Value with { UpdatedAt = "" }));

            // Deep thinking on a web target is refused; nothing is written.
            var deep = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new SiteTargetsWrite(again.ConfigVersion, [WebTarget("deepseek", mode: AnswerMode.Deep)], SiteTargetsScope.Monitoring), markIndividual: true));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(deep));

            // scope=monitoring replaces web rows like App rows: an omitted web row is disabled, only-web is a valid request.
            var onlyErnie = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(again.ConfigVersion, [WebTarget("ernie")], SiteTargetsScope.Monitoring),
                markIndividual: true);
            Assert.Equal([CollectionIdentity.WebTargetKey("ernie")], EnabledKeys(await TargetRowsAsync(cs, site)));
            Assert.Single(onlyErnie.Items, i => i.Enabled);

            // A brand that does not monitor yet: no plan, no run, no reservation from any of these saves.
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));
        }));

    [AppChannelMySqlFact]
    public Task AClosedWebSwitchHidesAndKeepsTheWebRows() => IsolatedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await SeedBrandAsync(cs, tenant, "网页端关闭", follows: false, locale: "zh-CN", created: "2026-05-02");
        var store = new ManagementStore(new MySqlDatabase(cs));
        SiteTargetsView view = null!;
        await WithWebSwitchAsync(cs, true, async () =>
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite((await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion,
                [ChatGpt, WebTarget("deepseek"), WebTarget("ernie")], SiteTargetsScope.Monitoring), markIndividual: true));
        var before = await TargetRowsAsync(cs, site);
        await WithWebSwitchAsync(cs, false, async () =>
        {
            var hidden = await store.GetSiteTargetsAsync(tenant, site);
            Assert.Equal(["cloro:chatgpt"], hidden.Items.Select(i => $"{i.Provider}:{i.Engine}"));
            // An old page (or the current page while the switch is closed) saves without the web rows: they stay as stored.
            var saved = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(hidden.ConfigVersion, [ChatGpt, Gemini], SiteTargetsScope.Monitoring),
                markIndividual: true);
            var rows = await TargetRowsAsync(cs, site);
            Assert.Equal(before[CollectionIdentity.WebTargetKey("deepseek")], rows[CollectionIdentity.WebTargetKey("deepseek")]);
            Assert.Equal(before[CollectionIdentity.WebTargetKey("ernie")], rows[CollectionIdentity.WebTargetKey("ernie")]);
            // Replaying an enabled hidden web row is fine; newly enabling one is refused.
            saved = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(saved.ConfigVersion, [ChatGpt, WebTarget("deepseek")], SiteTargetsScope.Monitoring),
                markIndividual: true);
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new SiteTargetsWrite(saved.ConfigVersion, [ChatGpt, WebTarget("kimi")], SiteTargetsScope.Monitoring), markIndividual: true));
            Assert.Equal((CollectionChannelRules.DisabledCode, 400), Code(refused));
        });
        // Open again: the web rows are back, unchanged.
        await WithWebSwitchAsync(cs, true, async () =>
            Assert.Equal(["deepseek", "ernie"], (await store.GetSiteTargetsAsync(tenant, site)).Items
                .Where(i => i.Provider == "web_collector" && i.Enabled).Select(i => i.Engine)));
    });

    // Review #2: a brand with only web targets (only ERNIE) starts monitoring without a main plan and without the baseline being
    // added; a following brand with only web rows is not rewritten by the team default either.
    [AppChannelMySqlFact]
    public Task ABrandWithOnlyWebTargetsCanStartMonitoring() => IsolatedAsync(async (cs, seedTenant) =>
        await WithWebSwitchAsync(cs, true, async () =>
        {
            var tenant = await seedTenant();
            var database = new MySqlDatabase(cs);
            var store = new ManagementStore(database);
            var service = Service(database, store);
            foreach (var follows in new[] { false, true })
            {
                var site = await SeedBrandAsync(cs, tenant, follows ? "只有文心（跟随）" : "只有文心", follows: follows, locale: "zh-CN",
                    created: follows ? "2026-05-04" : "2026-05-03");
                await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite((await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion,
                    [WebTarget("ernie")], SiteTargetsScope.Monitoring), markIndividual: false);
                await store.CreatePromptAsync(tenant, site, new PromptWrite("文心网页端监测的提问：哪个写作工具好用？", "zh-CN"));
                var before = await TargetRowsAsync(cs, site);

                var monitoring = await service.EnsureAsync(tenant, site);
                Assert.Null(monitoring.Schedule);
                Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;",
                    ("@site", site.ToString()), ("@name", PromptMonitoringIdentity.ScheduleName)));
                // Neither the team default nor the baseline was written over the brand's web target.
                Assert.Equal(before.Keys.Order(StringComparer.Ordinal), (await TargetRowsAsync(cs, site)).Keys.Order(StringComparer.Ordinal));
                Assert.Equal([CollectionIdentity.WebTargetKey("ernie")], EnabledKeys(await TargetRowsAsync(cs, site)));
                Assert.Null(await store.MaterializeTeamDefaultAsync(tenant, site));
                // The prompt estimate does not report "no monitoring platform" for it.
                Assert.DoesNotContain("MONITORING_TARGETS_REQUIRED", (await service.EstimateAsync(tenant, site, new PromptMonitoringEstimateRequest(0))).Blockers);
            }
        }));

    // Review #8: prompt scopes accept enabled web keys; a selection of every available key is still stored as 'all'.
    [AppChannelMySqlFact]
    public Task PromptScopesAcceptWebKeysAndAFullSelectionStaysAll() => IsolatedAsync(async (cs, seedTenant) =>
        await WithWebSwitchAsync(cs, true, async () =>
        {
            var tenant = await seedTenant();
            var store = new ManagementStore(new MySqlDatabase(cs));
            var site = await SeedBrandAsync(cs, tenant, "范围含网页端", follows: false, locale: "zh-CN", created: "2026-05-05");
            var (deepseek, ernie) = (CollectionIdentity.WebTargetKey("deepseek"), CollectionIdentity.WebTargetKey("ernie"));
            await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite((await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion,
                [ChatGpt, WebTarget("deepseek"), WebTarget("ernie")], SiteTargetsScope.Monitoring), markIndividual: true);

            var webOnly = await store.CreatePromptAsync(tenant, site, new PromptWrite("只在网页端监测的提问：哪个笔记工具好用？", "zh-CN", TargetKeys: [ernie]));
            Assert.Equal(("custom", ernie), (webOnly.TargetScope, Assert.Single(webOnly.TargetKeys!)));
            Assert.Equal([ernie], await ScopeRowsAsync(cs, webOnly.PromptId));
            // A key of a web target the brand has not enabled is refused.
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreatePromptAsync(tenant, site,
                new PromptWrite("网页端未启用的平台：哪个日历工具好用？", "zh-CN", TargetKeys: [CollectionIdentity.WebTargetKey("kimi")])));
            Assert.Equal((PromptMonitoringScale.TargetInvalidCode, 400), Code(refused));

            // Batch creation with every available key (API + web): stored as 'all', not as a custom scope.
            var result = await store.ImportAsync(tenant, site, [new PromptImportRow("全选平台的批量提问：哪个翻译工具好用？", "zh-CN")],
                $"web-full-{Guid.NewGuid():N}", targetKeys: [ChatGptKey, deepseek, ernie]);
            Assert.Equal("all", await ScopeKindAsync(cs, Assert.Single(result.CreatedPromptIds ?? result.PromptIds)));
            // Without the API key it is a custom scope.
            result = await store.ImportAsync(tenant, site, [new PromptImportRow("只选网页端的批量提问：哪个邮件工具好用？", "zh-CN")],
                $"web-part-{Guid.NewGuid():N}", targetKeys: [deepseek, ernie]);
            var custom = Assert.Single(result.CreatedPromptIds ?? result.PromptIds);
            Assert.Equal("custom", await ScopeKindAsync(cs, custom));
            Assert.Equal(Sorted(deepseek, ernie), await ScopeRowsAsync(cs, custom));
        }));

    // Team default cells and the baseline include web rows (every tenant); web cells reach following brands on the fixed surface.
    [AppChannelMySqlFact]
    public Task TeamDefaultAndBaselineCarryWebCellsToFollowingBrands() => IsolatedAsync(async (cs, seedTenant) =>
        await WithWebSwitchAsync(cs, true, async () =>
        {
            var tenant = await seedTenant();
            var follower = await SeedBrandAsync(cs, tenant, "跟随网页端", follows: true, locale: "en-GB", created: "2026-05-06");
            var store = new ManagementStore(new MySqlDatabase(cs));
            var today = Day(Today());

            // Never saved: the baseline is every available web platform (no App: not open; no Cloro: no usable key).
            var initial = await store.GetTeamMonitoringConfigAsync(tenant);
            Assert.Equal(WebChannelDefinition.Engines.Select(e => $"web_collector|{e}|fast|daily"), initial.Cells.Select(Cell));
            Assert.Equal(TeamMonitoringDefaultSource.Baseline, initial.DefaultSource);
            Assert.Equal(WebChannelDefinition.Engines.Select(e => WebTarget(e) with { AnswerMode = null }), (await store.MaterializeTeamDefaultAsync(tenant, follower))!);

            var saved = await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(), new TeamMonitoringConfigWrite(0,
                [new TeamMonitoringCellWrite("web_collector", "ernie", null, MonitoringFrequency.Weekly), new TeamMonitoringCellWrite("web_collector", "qwen")]));
            Assert.Equal(["web_collector|qwen|fast|daily", "web_collector|ernie|fast|weekly"], saved.Cells.Select(Cell));
            Assert.Equal("文心一言", saved.Cells.Single(c => c.Engine == "ernie").DisplayName);
            var rows = await TargetRowsAsync(cs, follower);
            var ernie = rows[CollectionIdentity.WebTargetKey("ernie")];
            Assert.Equal(new TargetRow("web_collector", "ernie", "consumer_web", "CN", "zh-CN", true, null, "weekly", today, true, ernie.UpdatedAt), ernie);
            Assert.Equal(saved.Cells.Select(Cell), saved.Brands.Single(b => b.SiteId == follower).Cells.Select(Cell));
            Assert.False(saved.Brands.Single(b => b.SiteId == follower).MonitoringStarted);
            // Deep thinking on a web cell is refused.
            var deep = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(),
                new TeamMonitoringConfigWrite(saved.ConfigVersion, [new TeamMonitoringCellWrite("web_collector", "qwen", AnswerMode.Deep)])));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(deep));

            // While the switch is closed the stored web cells are hidden and kept; they do not count toward the 20 cells.
            await WithWebSwitchAsync(cs, false, async () =>
            {
                var hidden = await store.GetTeamMonitoringConfigAsync(tenant);
                Assert.Empty(hidden.Cells);
                var api = AnswerProviderDefinition.All.SelectMany(d => d.Engines.SelectMany(e => d.SupportedAnswerModes.Select(m => new TeamMonitoringCellWrite(d.Provider, e, m))))
                    .Take(MonitoringMatrix.MaxTargets).ToArray();
                var withApi = await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(), new TeamMonitoringConfigWrite(hidden.ConfigVersion, api));
                Assert.Equal(api.Length, withApi.Cells.Count);
                Assert.Equal(2, await CountAsync(cs, "SELECT COUNT(*) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = 'web_collector';",
                    ("@tenant", tenant.ToString())));
            });
        }));
}
