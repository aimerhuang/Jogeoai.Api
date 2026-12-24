using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 平台级监控配置的真实读写（Trellis 12-23-domestic-channel-unify-api 第 6 步，design §2.2 / §9.5）：保存 → 读取 → 再保存不变、暂不可用平台的保存规则、
/// 旧格式在任何写入之前返回 409、未转换的库只能改国外平台、提问范围、团队默认配置与首次开启监控、预估与实际排程一致、保存附带的立即采集结果。
/// 与 <see cref="PlatformCycleSqlTests"/> 同一隔离库与集合；国外平台可用需要一个 Cloro key，用例期间写入，结束时删除。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformConfigSqlTests
{
    private const string WebOnly = "ernie"; // main channel web, no backup

    // A converted database on which the foreign platforms are available too.
    private static Task PlatformsAsync(Func<string, Func<Task<Guid>>, Task> body) => ConvertedAsync((cs, seedTenant) => WithCloroAsync(cs, () => body(cs, seedTenant)));

    private static async Task WithCloroAsync(string cs, Func<Task> body)
    {
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM cloro_provider_settings;"));
        await ExecAsync(cs, """
            INSERT INTO cloro_provider_settings (id, api_url, enabled, created_at, updated_at) VALUES (1, 'https://cloro.example.test', TRUE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO cloro_api_keys (id, account_label, api_key, api_key_sha256, key_hint, priority, enabled, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), 'platform-config-test', 'fixture', REPEAT('d', 64), '****', 100, TRUE, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """);
        try { await body(); }
        finally { await ExecAsync(cs, "DELETE FROM cloro_api_keys WHERE account_label = 'platform-config-test'; DELETE FROM cloro_provider_settings WHERE id = 1;"); }
    }

    private static async Task<Guid> SiteAsync(Rig rig, string name = "平台配置", bool? follows = false, string created = "2026-06-20")
        => await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows, locale: "zh-CN", created: created);

    private static async Task<SitePlatformsView> SaveAsync(Rig rig, Guid site, params SitePlatformWrite[] platforms)
        => await rig.Store.PutSitePlatformsAsync(rig.Tenant, site, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion, platforms));

    private static string On(IEnumerable<SitePlatformView> platforms)
        => string.Join(' ', platforms.Where(platform => platform.Enabled).Select(platform => $"{platform.PlatformKey}:{MonitoringFrequencyRules.ToStorage(platform.Frequency!.Value)}"));

    // provider:engine:enabled:frequency:device of every stored row, what a save may touch included its time stamp.
    private static async Task<string[]> StoredAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
            SELECT CONCAT_WS(':', provider, engine, IF(enabled, 'on', 'off'), frequency, COALESCE(device, '-'), updated_at) FROM site_targets
            WHERE site_id = UUID_TO_BIN(@site) ORDER BY provider, engine, device;
            """, ("@site", site.ToString()))).Select(row => row[0]!).ToArray();

    private static async Task<(string, int)> CodeAsync(Func<Task> action)
        => await Assert.ThrowsAsync<CollectorStoreException>(action) is var error ? (error.Code, error.StatusCode) : default;

    // A brand's rows from before the conversion, off as 094 leaves them (or on, for a database that is not converted).
    private static Task LegacyAsync(Rig rig, Guid site, bool enabled) => ExecAsync(rig.Cs, """
        INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, frequency, frequency_anchor, created_at, updated_at)
        VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'app_collector', 'doubao', 'app', 'CN', 'zh-CN', @app, @on, 'weekly', '2000-01-03', '2026-06-20', '2026-06-20'),
               (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'web_collector', 'kimi', 'consumer_web', 'CN', 'zh-CN', @web, @on, 'daily', '2000-01-03', '2026-06-20', '2026-06-20'),
               (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'doubao_api', 'doubao', 'api', 'CN', 'zh-CN', @api, @on, 'daily', '2000-01-03', '2026-06-20', '2026-06-20');
        """, ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@on", enabled), ("@app", CollectionIdentity.AppTargetKey("doubao")),
        ("@web", CollectionIdentity.WebTargetKey("kimi")), ("@api", CollectionIdentity.TargetKey("doubao_api", "doubao", "api", "CN", "zh-CN")));

    [AppChannelMySqlFact]
    public Task SavingReadingAndSavingAgainChangesNothingAndLeavesTheFormerRowsAlone() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig, follows: true);
        await LegacyAsync(rig, site, enabled: false);
        var before = await rig.Store.GetSitePlatformsAsync(rig.Tenant, site);
        Assert.True(before.FollowsTeamDefault);
        Assert.Equal(ModelCatalog.All.Select(entry => entry.Engine), before.Platforms.Select(platform => platform.PlatformKey));
        Assert.All(before.Platforms, platform => Assert.Equal((false, true, (MonitoringFrequency?)null), (platform.Enabled, platform.Available, platform.Frequency)));
        var history = (await StoredAsync(cs, site)).Order(StringComparer.Ordinal).ToArray();

        var saved = await SaveAsync(rig, site, new("doubao"), new("kimi", true, MonitoringFrequency.EveryThreeDays), new("chatgpt", true, MonitoringFrequency.Weekly), new("gemini", false));
        Assert.Equal("doubao:daily kimi:every_three_days chatgpt:weekly", On(saved.Platforms));
        Assert.Equal((before.ConfigVersion + 1, false), (saved.ConfigVersion, saved.FollowsTeamDefault));
        // Not monitoring yet: nothing to report, no plan.
        Assert.Null(saved.InstantCollection);
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        var today = ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow);
        Assert.Equal(today, saved.Platforms.Single(platform => platform.PlatformKey == "kimi").FrequencyAnchor);

        // Read → save as it was read: the same platforms, frequencies and anchors; the former rows are not even touched.
        await ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = '2026-06-01' WHERE site_id = UUID_TO_BIN(@site) AND enabled;", ("@site", site.ToString()));
        var read = await rig.Store.GetSitePlatformsAsync(rig.Tenant, site);
        var again = await SaveAsync(rig, site, read.Platforms.Select(platform => new SitePlatformWrite(platform.PlatformKey, platform.Enabled, platform.Frequency ?? MonitoringFrequency.Daily)).ToArray());
        Assert.Equal(read.Platforms, again.Platforms);
        var stored = await StoredAsync(cs, site);
        Assert.Equal(["cloro:chatgpt:on:weekly:-", "domestic_platform:doubao:on:daily:-", "domestic_platform:kimi:on:every_three_days:-"],
            stored.Except(history).Select(row => string.Join(':', row.Split(':')[..5])));
        Assert.Empty(history.Except(stored));

        // A stale version, a platform nobody knows, another tenant.
        Assert.Equal(("CONFIG_VERSION_CONFLICT", 409), await CodeAsync(() => rig.Store.PutSitePlatformsAsync(rig.Tenant, site, new(read.ConfigVersion, [new("doubao")]))));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), await CodeAsync(() => SaveAsync(rig, site, new SitePlatformWrite("app_collector"))));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), await CodeAsync(() => rig.Store.PutSitePlatformsAsync(Guid.NewGuid(), site, new(1, []))));
    });

    [AppChannelMySqlFact]
    public Task AnUnavailablePlatformIsKeptAcrossOtherChangesAndOnlyTurnedOffExplicitly() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await SaveAsync(rig, site, new("doubao"), new(WebOnly), new("chatgpt"));
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        var ernie = (await rig.Store.GetPlatformCatalogAsync(rig.Tenant)).Platforms.Single(platform => platform.PlatformKey == WebOnly);
        Assert.Equal((false, "该平台暂不可用"), (ernie.Available, ernie.UnavailableMessage));

        Assert.Equal("doubao:weekly ernie:daily chatgpt:daily", On((await SaveAsync(rig, site, new("doubao", true, MonitoringFrequency.Weekly), new("chatgpt"))).Platforms));
        Assert.Equal("doubao:weekly ernie:every_three_days chatgpt:daily",
            On((await SaveAsync(rig, site, new("doubao", true, MonitoringFrequency.Weekly), new(WebOnly, true, MonitoringFrequency.EveryThreeDays), new("chatgpt"))).Platforms));
        // It costs nothing while it is not available, and is no blocker on its own.
        var estimate = await rig.Service.EstimateTargetsAsync(rig.Tenant, site, new([new("doubao"), new(WebOnly)]));
        Assert.Equal(["doubao:True:1", "ernie:False:0"], estimate.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Available}:{platform.PromptCount}"));
        Assert.Equal((7m, 1L), (estimate.WeeklyChecks, estimate.NextSlotChecks));
        Assert.Empty((await rig.Service.EstimateTargetsAsync(rig.Tenant, site, new([new(WebOnly)]))).Blockers);

        Assert.Equal("doubao:daily", On((await SaveAsync(rig, site, new("doubao"), new(WebOnly, false))).Platforms));
        var version = (await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion;
        Assert.Equal(("PLATFORM_UNAVAILABLE", 400), await CodeAsync(() => SaveAsync(rig, site, new("doubao"), new(WebOnly))));
        Assert.Equal(version, (await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion);
        // The estimate takes the same draft without an error.
        Assert.Equal(7m, (await rig.Service.EstimateTargetsAsync(rig.Tenant, site, new([new("doubao"), new(WebOnly)]))).WeeklyChecks);
    });

    // The save that would have turned every platform off: a page from before the conversion replaces its per-channel rows.
    [AppChannelMySqlFact]
    public Task TheFormerFormatIsRefusedBeforeAnythingIsWritten() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await LegacyAsync(rig, site, enabled: false);
        var saved = await SaveAsync(rig, site, new("doubao"), new("chatgpt"));
        var stored = await StoredAsync(cs, site);
        foreach (var target in new SiteTargetWrite[] { App("doubao", MonitoringFrequency.Daily), new("web_collector", "kimi", "consumer_web", "CN", "zh-CN"),
                     new("doubao_api", "doubao", "api", "CN", "zh-CN"), new("domestic_collector", "doubao", "consumer_web", "CN", "zh-CN") })
            foreach (var scope in new[] { SiteTargetsScope.All, SiteTargetsScope.Monitoring }.Take(target.Provider == "domestic_collector" ? 1 : 2))
                Assert.Equal(("CONFIG_FORMAT_CHANGED", 409), await CodeAsync(() => rig.Store.PutSiteTargetsAsync(rig.Tenant, site, new(saved.ConfigVersion, [target], scope))));
        Assert.Equal(("CONFIG_FORMAT_CHANGED", 409), await CodeAsync(() => rig.Store.PutTeamMonitoringConfigAsync(rig.Tenant, Guid.NewGuid(),
            new(0, [new("doubao_api", "doubao")]))));
        Assert.Equal(stored, await StoredAsync(cs, site));
        Assert.Equal(saved.ConfigVersion, (await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).ConfigVersion);
        // An internal save of foreign rows alone does not turn the domestic platforms off either.
        await rig.Store.PutSiteTargetsAsync(rig.Tenant, site, new(saved.ConfigVersion, [new("cloro", "gemini", "scraped", "US", "zh-CN")]));
        Assert.Equal("doubao:daily gemini:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).Platforms));
    });

    // Design §11.1: until 094 has run, domestic platforms are not scheduled and cannot be saved; foreign ones go on as usual.
    [AppChannelMySqlFact]
    public Task BeforeTheConversionOnlyForeignPlatformsAreSavedAndScheduled() => AppSiteTargetsSqlTests.IsolatedAsync((cs, seedTenant) => WithCloroAsync(cs, async () =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await LegacyAsync(rig, site, enabled: true);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var history = await StoredAsync(cs, site);
        Assert.DoesNotContain((await rig.Store.GetPlatformCatalogAsync(rig.Tenant)).Platforms, platform => platform is { Group: PlatformGroup.Domestic, Available: true });

        // Domestic channels only: monitoring cannot start, and the brand is not given default platforms it never chose.
        Assert.Equal(("MONITORING_TARGETS_REQUIRED", 409), await CodeAsync(() => rig.Service.EnsureAsync(rig.Tenant, site)));
        Assert.Equal(("PLATFORM_CONVERSION_PENDING", 503), await CodeAsync(() => SaveAsync(rig, site, new("doubao"), new("chatgpt"))));
        Assert.Equal(("PLATFORM_CONVERSION_PENDING", 503), await CodeAsync(() => rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("chatgpt")]))));
        Assert.Equal(("PLATFORM_CONVERSION_PENDING", 503), await CodeAsync(() => rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, site, new(1))));
        Assert.Equal(history, await StoredAsync(cs, site));

        // The page sends every platform; the domestic ones are off. The former rows stay as they are, for the conversion to read.
        var saved = await SaveAsync(rig, site, new("doubao", false), new("chatgpt"));
        Assert.Equal("chatgpt:daily", On(saved.Platforms));
        Assert.Null(saved.InstantCollection);
        Assert.Empty(history.Except(await StoredAsync(cs, site)));
        var started = await rig.Service.EnsureAsync(rig.Tenant, site);
        Assert.Equal(["chatgpt"], started.Schedule!.Selection.PlatformKeys);
        Assert.Equal([PromptMonitoringIdentity.ScheduleName], (await RowsAsync(cs, "SELECT name FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.ToString()))).Select(row => row[0]!));
        // A slot the App plan left behind is closed without a run.
        var plan = await InsertPlanAsync(rig, site, CycleChannel.App);
        var slot = (await MaterializeAsync(rig, plan, 3))!;
        Assert.False(await rig.Schedules.ProcessSlotAsync(slot, rig.Runs));
        Assert.Equal("skipped|PLAN_RETIRED", await RowAsync(cs, "SELECT status, skip_code FROM schedule_slots WHERE id = UUID_TO_BIN(@id);", ("@id", slot.Id.ToString())));
        await ParkAsync(rig, site);
    }));

    [AppChannelMySqlFact]
    public Task ASaveReportsWhatTheDomesticPlatformsCollectNow() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        for (var i = 1; i <= 7; i++) await SeedPromptAsync(cs, site, $"第 {i} 条提问，哪个记账工具好用？", i);
        await SaveAsync(rig, site, new SitePlatformWrite("doubao"));
        await rig.Service.EnsureAsync(rig.Tenant, site);
        var plan = await PlanAsync(rig, site);
        await PostponeAsync(cs, plan);
        await ExpandAsync(rig, site, plan);

        // Balance 50, seven new pairs (PRD D8 / AC13): five start, two are short of credits.
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 50 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString()));
        var partial = (await SaveAsync(rig, site, new("doubao"), new("deepseek"))).InstantCollection!;
        Assert.Equal((InstantCollectionStatus.Started, 5, 50m, 2, 20m, (string?)null),
            (partial.Status, partial.CheckCount, partial.EstimatedCredits, partial.SkippedForCredits, partial.Shortfall!.Value, partial.ReasonCode));
        await ExpandAsync(rig, site, plan);

        // Nothing left to pay with: everything is refused, nothing is queued.
        var refused = (await SaveAsync(rig, site, new("doubao"), new("deepseek"), new("kimi"))).InstantCollection!;
        Assert.Equal((InstantCollectionStatus.Skipped, "CREDIT_INSUFFICIENT", 0, 9), (refused.Status, refused.ReasonCode, refused.CheckCount, refused.SkippedForCredits));
        // Only the frequency changes and every pair is covered: collected already. Without a domestic platform there is nothing to report.
        Assert.Equal(InstantCollectionStatus.AlreadyCollected, (await SaveAsync(rig, site, new SitePlatformWrite("doubao", true, MonitoringFrequency.Weekly))).InstantCollection!.Status);
        Assert.Null((await SaveAsync(rig, site, new SitePlatformWrite("chatgpt"))).InstantCollection);
        await ParkAsync(rig, site);
    });

    [AppChannelMySqlFact]
    public Task TheEstimateIsWhatTheNextRoundReserves() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var scoped = await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        await SeedPromptAsync(cs, site, new string('长', AppPromptRules.MaxLength + 1), 3);
        var excluded = await SeedPromptAsync(cs, site, "家庭理财软件推荐？", 4);
        await rig.App.ExcludePromptAsync(rig.Tenant, site, excluded, "人工排除", Guid.NewGuid());
        await SaveAsync(rig, site, new("doubao"), new("kimi"), new("chatgpt"));
        await ScopeAsync(cs, rig.Tenant, site, scoped, CollectionIdentity.PlatformTargetKey("doubao"));

        SitePlatformWrite[] draft = [new("doubao"), new("kimi"), new("chatgpt", true, MonitoringFrequency.Weekly)];
        var estimate = await rig.Service.EstimateTargetsAsync(rig.Tenant, site, new(draft));
        // 豆包: prompts 1 and 2; Kimi: prompt 1; ChatGPT: all but the scoped one.
        Assert.Equal(["doubao:2:14:140", "kimi:1:7:70", "chatgpt:3:3:30"], estimate.Platforms.Select(row => $"{row.PlatformKey}:{row.PromptCount}:{row.WeeklyChecks:0}:{row.WeeklyCredits:0}"));
        // The weekly ChatGPT is anchored to today: due in the next round when that is still today's.
        var today = ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow);
        var next = 3L + (ManagementStore.BrandLocalDate("Asia/Shanghai", estimate.NextSlotAt!.Value) == today ? 3 : 0);
        Assert.Equal((4, 24m, 240m, next, next * 10m, 1), (estimate.PromptCount, estimate.WeeklyChecks, estimate.WeeklyCredits, estimate.NextSlotChecks, estimate.NextSlotCredits, estimate.ScopeLimitedPrompts));
        Assert.Equal((2, "EXCLUDED_BY_OPERATOR:1 TOO_LONG:1"), (estimate.ExcludedPrompts.Total, string.Join(' ', estimate.ExcludedPrompts.ByReason.Select(reason => $"{reason.ReasonCode}:{reason.Count}"))));

        // What the domestic round then creates and reserves.
        await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        var plan = await PlanAsync(rig, site);
        await ExecAsync(cs, "UPDATE site_targets SET frequency_anchor = '2000-01-03' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = '2099-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        Assert.Equal("doubao:2 kimi:1", string.Join(' ', (await RowsAsync(cs, """
            SELECT CONCAT(platform_code, ':', COUNT(*)) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) GROUP BY platform_code ORDER BY platform_code;
            """, ("@run", run.ToString()))).Select(row => row[0])));
        Assert.Equal("30.000", await RowAsync(cs, "SELECT held_credits FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));

        // The estimate for new prompts counts every platform (PRD 3.2): currently 3 + 3 a round; 5 new ones, 2 of them foreign only.
        var prompts = await rig.Service.EstimateAsync(rig.Tenant, site, new(5, null, 2));
        Assert.Equal((6L, 5L + 3 * 2, 2), (prompts.CurrentChecksPerRound, prompts.AddedChecksPerRound, prompts.DomesticIneligibleCount));
        Assert.Equal(3L, (await rig.Service.EstimateAsync(rig.Tenant, site, new(5, ["doubao"], 2))).AddedChecksPerRound);
        Assert.Equal(["MONITORING_TARGETS_REQUIRED"], (await rig.Service.EstimateAsync(rig.Tenant, site, new(1, []))).Blockers);
    });

    [AppChannelMySqlFact]
    public Task PromptScopesTakePlatformsAndTheWholeSetIsAll() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await SaveAsync(rig, site, new("doubao"), new(WebOnly), new("google-ai-mode"));
        // The platform is enabled on its mobile row only, as a brand from the time of the device switch may have it.
        await ExecAsync(cs, """
            INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, monitoring_enabled_at, frequency, frequency_anchor, device, created_at, updated_at)
            SELECT UUID_TO_BIN(UUID()), tenant_id, site_id, provider, engine, capture_mode, country, locale, @key, TRUE, UTC_TIMESTAMP(6), frequency, frequency_anchor, 'android', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND engine = 'google-ai-mode';
            """, ("@site", site.ToString()), ("@key", CollectionIdentity.TargetKey("cloro", "google-ai-mode", "scraped", "US", "zh-CN", null, "android")));
        await ExecAsync(cs, "UPDATE site_targets SET enabled = FALSE WHERE site_id = UUID_TO_BIN(@site) AND engine = 'google-ai-mode' AND device IS NULL;", ("@site", site.ToString()));
        await StopAccountAsync(cs, "web", WebOnly, "login_required");

        // Every enabled platform, the one not available now included, is "all": platforms added later belong to it.
        var all = await rig.Store.CreatePromptAsync(rig.Tenant, site, new("全部平台", "zh-CN", PlatformKeys: ["google-ai-mode", "doubao", WebOnly]));
        Assert.Equal(("all", (IReadOnlyList<string>?)null), (all.TargetScope, all.PlatformKeys));
        var custom = await rig.Store.CreatePromptAsync(rig.Tenant, site, new("只选两个平台", "zh-CN", PlatformKeys: ["google-ai-mode", WebOnly]));
        Assert.Equal("custom", custom.TargetScope);
        Assert.Equal([WebOnly, "google-ai-mode"], custom.PlatformKeys);
        Assert.Equal(("PROMPT_TARGET_INVALID", 400), await CodeAsync(() => rig.Store.CreatePromptAsync(rig.Tenant, site, new("未启用", "zh-CN", PlatformKeys: ["kimi"]))));

        // Off and on again: Google comes back on its desktop row, and the prompt scoped to its mobile row is still collected there (AC8).
        await SaveAsync(rig, site, new("doubao"), new("google-ai-mode", false));
        await SaveAsync(rig, site, new("doubao"), new("google-ai-mode"));
        var desktop = CollectionIdentity.TargetKey("cloro", "google-ai-mode", "scraped", "US", "zh-CN");
        var kept = (await rig.Store.GetPromptAsync(rig.Tenant, site, custom.PromptId, includeDomesticEligibility: true))!;
        Assert.Contains(desktop, kept.TargetKeys!);
        Assert.Equal([WebOnly, "google-ai-mode"], kept.PlatformKeys);
        Assert.Equal(new DomesticPromptEligibility(true), kept.DomesticEligibility);

        // A platform turned off since stays in the scope when it is saved again; leaving it out removes it.
        await SaveAsync(rig, site, new("doubao"), new(WebOnly, false), new("google-ai-mode"));
        kept = await rig.Store.UpdatePromptAsync(rig.Tenant, site, custom.PromptId, new(ExpectedVersion: (int)kept.ConfigVersion, PlatformKeys: [WebOnly, "doubao"]));
        Assert.Equal(["doubao", WebOnly], kept.PlatformKeys);
        kept = await rig.Store.UpdatePromptAsync(rig.Tenant, site, custom.PromptId, new(ExpectedVersion: (int)kept.ConfigVersion, PlatformKeys: ["doubao"]));
        Assert.Equal(("custom", "doubao"), (kept.TargetScope, Assert.Single(kept.PlatformKeys!)));
    });

    [AppChannelMySqlFact]
    public Task TheTeamDefaultIsSavedByPlatformAndHandedToFollowingBrands() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var first = await SiteAsync(rig, "主品牌", follows: true, created: "2026-06-01");
        var follower = await SiteAsync(rig, "跟随品牌", follows: true, created: "2026-06-02");
        var single = await SiteAsync(rig, "单独配置", created: "2026-06-03");
        await SaveAsync(rig, single, new SitePlatformWrite("deepseek"));
        foreach (var site in new[] { first, follower }) await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);

        // Never saved, no main brand configuration: every available platform once.
        var baseline = await rig.Store.GetTeamMonitoringConfigAsync(rig.Tenant);
        Assert.Equal((0u, TeamMonitoringDefaultSource.Baseline), (baseline.ConfigVersion, baseline.DefaultSource));
        Assert.Equal(ModelCatalog.All.Select(entry => entry.Engine), baseline.Platforms.Select(platform => platform.PlatformKey));
        Assert.Equal(["deepseek"], baseline.Brands.Single(brand => brand.SiteId == single).Platforms.Select(platform => platform.PlatformKey));

        var saved = await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao"), new(WebOnly, true, MonitoringFrequency.Weekly), new("chatgpt")]));
        Assert.Equal((1u, TeamMonitoringDefaultSource.Saved), (saved.ConfigVersion, saved.DefaultSource));
        Assert.Equal(["doubao:Daily:True", "ernie:Weekly:True", "chatgpt:Daily:True"], saved.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Frequency}:{platform.Available}"));
        Assert.Equal("doubao:daily ernie:weekly chatgpt:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, follower)).Platforms));
        Assert.Equal("deepseek:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, single)).Platforms));
        Assert.Equal(["cloro:chatgpt::daily", "domestic_platform:doubao::daily", "domestic_platform:ernie::weekly"], (await RowsAsync(cs, """
            SELECT CONCAT_WS(':', provider, engine, answer_mode, frequency) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) ORDER BY 1;
            """, ("@tenant", rig.Tenant.ToString()))).Select(row => row[0]!));

        // 文心 not available: the default keeps it, a brand that has it keeps it, a brand that comes to follow does not get it.
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        saved = await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(1, [new("doubao", true, MonitoringFrequency.EveryThreeDays), new("gemini")]));
        Assert.Equal(["doubao", WebOnly, "gemini"], saved.Platforms.Select(platform => platform.PlatformKey));
        Assert.Equal("doubao:every_three_days ernie:weekly gemini:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, follower)).Platforms));
        var joined = await rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, single, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, single)).ConfigVersion));
        Assert.Equal((true, "doubao:every_three_days gemini:daily"), (joined.FollowsTeamDefault, On(joined.Platforms)));

        // The estimate of a draft is each brand's own estimate; saving nothing enabled is refused.
        SitePlatformWrite[] draft = [new("doubao"), new(WebOnly, false), new("chatgpt")];
        var estimate = await rig.Service.EstimateTeamMonitoringAsync(rig.Tenant, new(draft));
        Assert.Equal([first, follower, single], estimate.Brands.Select(brand => brand.SiteId));
        var own = await rig.Service.EstimateTargetsAsync(rig.Tenant, follower, new(draft));
        Assert.Equal((14m, 14m, 0), (own.WeeklyChecks, estimate.Brands[1].WeeklyChecks, estimate.Brands[1].Blockers.Count));
        Assert.Equal(28m, estimate.WeeklyChecks);
        Assert.Equal(("MONITORING_TARGETS_REQUIRED", 400), await CodeAsync(() => rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(2, [new("doubao", false), new(WebOnly, false)]))));
        Assert.Equal(("CONFIG_VERSION_CONFLICT", 409), await CodeAsync(() => rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(1, draft))));
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(2, draft));
        Assert.Equal("doubao:daily chatgpt:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, follower)).Platforms));
    });

    // Models disabled system-wide are listed as "enabled, not available" (design §9.5), so a team default edits them like any other platform.
    private static async Task DisabledModelsAsync(Rig rig, string[] engines, Func<Task> body)
    {
        var list = string.Join(", ", engines.Select(engine => $"'{engine}'"));
        Assert.Equal(engines.Length, await CountAsync(rig.Cs, $"SELECT COUNT(*) FROM model_visibility WHERE enabled AND engine IN ({list});"));
        try
        {
            await ExecAsync(rig.Cs, $"UPDATE model_visibility SET enabled = FALSE WHERE engine IN ({list});");
            ModelVisibilityStore.Invalidate(rig.Database);
            await body();
        }
        finally
        {
            await ExecAsync(rig.Cs, $"UPDATE model_visibility SET enabled = TRUE WHERE engine IN ({list});");
            ModelVisibilityStore.Invalidate(rig.Database);
        }
    }

    [AppChannelMySqlFact]
    public Task ATeamDefaultEditsAndStopsAPlatformDisabledSystemWideOnItsBrandsToo() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var main = await SiteAsync(rig, "主品牌", follows: true, created: "2026-06-01");
        var follower = await SiteAsync(rig, "跟随品牌", follows: true, created: "2026-06-02");
        var late = await SiteAsync(rig, "后来跟随", created: "2026-06-03");
        async Task<string> OnAsync(Guid site) => On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).Platforms);
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao"), new("kimi"), new("gemini"), new("chatgpt")]));
        await SaveAsync(rig, late, new SitePlatformWrite("doubao"));
        await DisabledModelsAsync(rig, ["kimi", "gemini"], async () =>
        {
            // Omitted: kept, everywhere. The new frequency of one reaches the brands that have it.
            var saved = await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(1, [new("doubao"), new("kimi", true, MonitoringFrequency.Weekly), new("chatgpt")]));
            Assert.Equal(["doubao:Daily:True", "kimi:Weekly:False", "chatgpt:Daily:True", "gemini:Daily:False"],
                saved.Platforms.OrderBy(platform => PlatformConfigRules.Order(platform.PlatformKey)).Select(platform => $"{platform.PlatformKey}:{platform.Frequency}:{platform.Available}"));
            foreach (var site in new[] { main, follower })
                Assert.Equal(["chatgpt:daily", "doubao:daily", "gemini:daily", "kimi:weekly"], (await OnAsync(site)).Split(' ').Order(StringComparer.Ordinal));
            // A brand without them is not given them.
            var joined = await rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, late, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, late)).ConfigVersion));
            Assert.Equal("doubao:daily chatgpt:daily", On(joined.Platforms));
            // Turned off: off on the brands too, or they would be collected again once the model is back.
            await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(2, [new("doubao"), new("kimi", false), new("gemini", false), new("chatgpt")]));
        });
        foreach (var site in new[] { main, follower, late }) Assert.Equal("doubao:daily chatgpt:daily", await OnAsync(site));

        // Every platform left is unavailable: still a default that can be saved, and no blocker (contract §9.5).
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(3, [new("kimi")]));
        await DisabledModelsAsync(rig, ["kimi"], async () =>
        {
            Assert.All((await rig.Service.EstimateTeamMonitoringAsync(rig.Tenant, new([new("kimi", true, MonitoringFrequency.Weekly)]))).Brands,
                brand => Assert.Equal((0m, 0), (brand.WeeklyChecks, brand.Blockers.Count)));
            await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(4, [new("kimi", true, MonitoringFrequency.Weekly)]));
        });
        Assert.Equal("kimi:weekly", await OnAsync(follower));
    });

    [AppChannelMySqlFact]
    public Task TheFirstTeamSaveKeepsWhatTheMainBrandHasOfADisabledModel() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var main = await SiteAsync(rig, "主品牌", follows: true, created: "2026-06-01");
        await SaveAsync(rig, main, new("doubao"), new("kimi"));
        await rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, main, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, main)).ConfigVersion));
        await DisabledModelsAsync(rig, ["kimi"], async () =>
        {
            Assert.Equal(TeamMonitoringDefaultSource.MainBrand, (await rig.Store.GetTeamMonitoringConfigAsync(rig.Tenant)).DefaultSource);
            await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao", true, MonitoringFrequency.Weekly)]));
        });
        Assert.Equal("doubao:weekly kimi:daily", On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, main)).Platforms));
        Assert.Equal(["doubao", "kimi"], (await rig.Store.GetTeamMonitoringConfigAsync(rig.Tenant)).Platforms.Select(platform => platform.PlatformKey));
    });

    [AppChannelMySqlFact]
    public Task ATeamDefaultStopsTheHiddenMobileRowAndKeepsScopesThatNameIt() => PlatformsAsync(async (cs, seedTenant) =>
    {
        const string google = "google-ai-mode";
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig, follows: true);
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao"), new(google)]));
        var (desktop, mobile) = (CollectionIdentity.TargetKey("cloro", google, "scraped", "US", "zh-CN"), CollectionIdentity.TargetKey("cloro", google, "scraped", "US", "zh-CN", null, "android"));
        // Enabled on its mobile row only, in the default and on the brand, and a prompt scoped to that row.
        await ExecAsync(cs, """
            UPDATE tenant_monitoring_default_cells SET device = 'android' WHERE tenant_id = UUID_TO_BIN(@tenant) AND engine = @engine;
            UPDATE site_targets SET device = 'android', target_key = @key WHERE site_id = UUID_TO_BIN(@site) AND engine = @engine;
            """, ("@tenant", rig.Tenant.ToString()), ("@site", site.ToString()), ("@engine", google), ("@key", mobile));
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await ScopeAsync(cs, rig.Tenant, site, prompt, mobile);
        Task<string> RowsOnAsync() => RowAsync(cs, """
            SELECT COALESCE(GROUP_CONCAT(COALESCE(device, 'desktop') ORDER BY device), '-') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND engine = @engine AND enabled;
            """, ("@site", site.ToString()), ("@engine", google));

        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(1, [new("doubao"), new(google, false)]));
        Assert.Equal("-", await RowsOnAsync());
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(2, [new("doubao"), new(google)]));
        Assert.Equal("desktop", await RowsOnAsync());
        Assert.Contains(desktop, (await rig.Store.GetPromptAsync(rig.Tenant, site, prompt))!.TargetKeys!);

        // Both rows on, then the mobile switch closed: stopping the platform stops the hidden row as well.
        await ExecAsync(cs, "UPDATE site_targets SET enabled = TRUE WHERE site_id = UUID_TO_BIN(@site) AND engine = @engine;", ("@site", site.ToString()), ("@engine", google));
        await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'cloro_android';");
        ModelVisibilityStore.Invalidate(rig.Database);
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(3, [new("doubao", true, MonitoringFrequency.Weekly), new(google)]));
        Assert.Equal("desktop,android", await RowsOnAsync());
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(4, [new("doubao"), new(google, false)]));
        Assert.Equal("-", await RowsOnAsync());
    });

    // design §9.5「补充约定二」: a real change of frequency also reaches the mobile row hidden by the closed Google mobile switch, on the brand, in the
    // team default and on the brands that follow it; whether the row is on never changes, and an unrelated save leaves it alone.
    [AppChannelMySqlFact]
    public Task AFrequencyChangeReachesTheHiddenMobileRowOfTheBrandAndTheTeam() => PlatformsAsync(async (cs, seedTenant) =>
    {
        const string google = "google-ai-mode";
        var rig = Build(cs, await seedTenant());
        var follower = await SiteAsync(rig, "跟随品牌", follows: true, created: "2026-06-01");
        var own = await SiteAsync(rig, "单独配置", created: "2026-06-02");
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao"), new(google)]));
        await SaveAsync(rig, own, new("doubao"), new(google));
        // The mobile row beside the desktop one, everywhere; then the switch closes.
        await ExecAsync(cs, """
            INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, monitoring_enabled_at, frequency, frequency_anchor, device, created_at, updated_at)
            SELECT UUID_TO_BIN(UUID()), tenant_id, site_id, provider, engine, capture_mode, country, locale, @key, TRUE, UTC_TIMESTAMP(6), 'daily', '2026-06-01', 'android', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND engine = @engine;
            INSERT INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency, device)
            SELECT tenant_id, provider, engine, answer_mode, 'daily', 'android' FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND engine = @engine;
            UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'cloro_android';
            """, ("@tenant", rig.Tenant.ToString()), ("@engine", google), ("@key", CollectionIdentity.TargetKey("cloro", google, "scraped", "US", "zh-CN", null, "android")));
        ModelVisibilityStore.Invalidate(rig.Database);
        Task<string> MobileAsync(Guid site) => RowAsync(cs, """
            SELECT CONCAT_WS(':', IF(enabled, 'on', 'off'), frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d')) FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND engine = @engine AND device = 'android';
            """, ("@site", site.ToString()), ("@engine", google));
        Task<string> CellsAsync() => RowAsync(cs, """
            SELECT GROUP_CONCAT(CONCAT_WS(':', IF(device = '', 'desktop', device), frequency) ORDER BY device) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND engine = @engine;
            """, ("@tenant", rig.Tenant.ToString()), ("@engine", google));
        var today = ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        await SaveAsync(rig, own, new("doubao", true, MonitoringFrequency.Weekly), new(google));
        Assert.Equal("on:daily:2026-06-01", await MobileAsync(own));
        var saved = await SaveAsync(rig, own, new("doubao"), new(google, true, MonitoringFrequency.Weekly));
        Assert.Equal($"on:weekly:{today}", await MobileAsync(own));
        // It stays hidden: neither shown nor counted.
        Assert.Equal(1, saved.Platforms.Single(platform => platform.PlatformKey == google).ChecksPerPrompt);
        // A mobile row that is off keeps its frequency as well.
        await ExecAsync(cs, "UPDATE site_targets SET enabled = FALSE WHERE site_id = UUID_TO_BIN(@site) AND device = 'android';", ("@site", own.ToString()));
        await SaveAsync(rig, own, new("doubao"), new(google));
        Assert.Equal($"off:weekly:{today}", await MobileAsync(own));

        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(1, [new("doubao", true, MonitoringFrequency.Weekly), new(google)]));
        Assert.Equal(("on:daily:2026-06-01", "desktop:daily,android:daily"), (await MobileAsync(follower), await CellsAsync()));
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(2, [new("doubao"), new(google, true, MonitoringFrequency.EveryThreeDays)]));
        Assert.Equal(($"on:every_three_days:{today}", "desktop:every_three_days,android:every_three_days"), (await MobileAsync(follower), await CellsAsync()));

        // Following the default again changes the brand's frequency too.
        await ExecAsync(cs, "UPDATE site_targets SET enabled = TRUE, frequency = 'daily' WHERE site_id = UUID_TO_BIN(@site) AND device = 'android';", ("@site", own.ToString()));
        await rig.Store.FollowTeamDefaultPlatformsAsync(rig.Tenant, own, new((await rig.Store.GetSitePlatformsAsync(rig.Tenant, own)).ConfigVersion));
        Assert.Equal($"on:every_three_days:{today}", await MobileAsync(own));
    });

    // The team chose one platform and it is not available: the brand waits, it is not started on all the others.
    [AppChannelMySqlFact]
    public Task AFirstStartNeverReplacesAnUnavailableTeamDefaultByEveryPlatform() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new(WebOnly)]));
        var site = await SiteAsync(rig, follows: true);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        Assert.Equal(("MONITORING_PROVIDER_UNAVAILABLE", 503), await CodeAsync(() => rig.Service.EnsureAsync(rig.Tenant, site)));
        Assert.Empty(await StoredAsync(cs, site));
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
    });

    // A new brand (PRD 3.1): every available platform is on, each collected once; its domestic plan starts at once and follows the main plan's pause.
    [AppChannelMySqlFact]
    public Task TheFirstStartEnablesEveryAvailablePlatformOnceAndTheDomesticPlanFollowsThePause() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig, follows: true);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        var started = await rig.Service.EnsureAsync(rig.Tenant, site);
        var view = await rig.Store.GetSitePlatformsAsync(rig.Tenant, site);
        Assert.Equal(ModelCatalog.All.Select(entry => entry.Engine).Where(engine => engine != WebOnly), view.Platforms.Where(platform => platform.Enabled).Select(platform => platform.PlatformKey));
        Assert.All(view.Platforms, platform => Assert.Equal(1, platform.ChecksPerPrompt));
        Assert.True(view.FollowsTeamDefault);
        // One plan to the customer: the platforms of both plans, under the main plan's identity (design 9.3).
        Assert.Equal(view.Platforms.Where(platform => platform.Enabled).Select(platform => platform.PlatformKey), started.Schedule!.Selection.PlatformKeys);
        Assert.Equal(("每日监控", await PlanAsync(rig, site, PromptMonitoringIdentity.ScheduleName)), (started.Schedule.Name, started.Schedule.Id));
        var plan = await PlanAsync(rig, site);
        await PostponeAsync(cs, plan);
        await ExpandAsync(rig, site, plan);
        Assert.Equal(6, await CountAsync(cs, "SELECT COUNT(DISTINCT platform_code) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", rig.Tenant.ToString())));
        // Starting again, or adding a prompt, changes nothing that is configured; the plan's snapshot follows the prompts and scopes.
        await SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        await ScopeAsync(cs, rig.Tenant, site, prompt, CollectionIdentity.PlatformTargetKey("doubao"));
        await rig.Service.EnsureAsync(rig.Tenant, site);
        Assert.Equal(On(view.Platforms), On((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).Platforms));
        var snapshot = JsonSerializer.Deserialize<CollectionScheduleSelection>(await RowAsync(cs, "SELECT selection_snapshot FROM collection_schedules WHERE id = UUID_TO_BIN(@id);",
            ("@id", plan.ToString())), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(2, snapshot.PromptIds.Count);
        Assert.Equal([CollectionIdentity.PlatformTargetKey("doubao")], snapshot.PromptTargets!.Single(item => item.PromptId == prompt).TargetKeys);

        // Pause and resume are the main plan's: the domestic plan follows at the next look, and cannot be switched on its own.
        Task<string> EnabledAsync() => RowAsync(cs, "SELECT enabled + 0 FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        var version = (int)await CountAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        Assert.Equal(("SCHEDULE_FOLLOWS_MAIN", 409), await CodeAsync(() => rig.Schedules.UpdateAsync(new(rig.Tenant, site, plan, version, Enabled: false))));
        var main = (await rig.Service.ReadAsync(rig.Tenant, site)).Schedule!;
        await rig.Schedules.UpdateAsync(new(rig.Tenant, site, main.Id, main.Version, Enabled: false));
        await rig.Service.GetAsync(rig.Tenant, site);
        Assert.Equal("0", await EnabledAsync());
        Assert.Equal((InstantCollectionStatus.Skipped, "MONITORING_PAUSED"), (await SaveAsync(rig, site, new("doubao"), new("chatgpt"))).InstantCollection is { } instant
            ? (instant.Status, instant.ReasonCode) : default);
        // The page reads the plan (and refreshes its snapshot after the save) before it resumes it.
        await rig.Schedules.UpdateAsync(new(rig.Tenant, site, main.Id, (await rig.Service.GetAsync(rig.Tenant, site)).Schedule!.Version, Enabled: true));
        await rig.Service.GetAsync(rig.Tenant, site);
        Assert.Equal("1", await EnabledAsync());
        await ParkAsync(rig, site);
    });

    // A brand on domestic platforms only has no main plan: its own plan is the switch, and it counts as started.
    [AppChannelMySqlFact]
    public Task ADomesticOnlyBrandStartsAndPausesOnItsOwnPlan() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 1, "doubao");
        async Task<bool> StartedAsync() => (await rig.Store.GetTeamMonitoringConfigAsync(rig.Tenant)).Brands.Single(brand => brand.SiteId == site).MonitoringStarted;
        Assert.True(await StartedAsync());
        Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        var version = (int)await CountAsync(cs, "SELECT version FROM collection_schedules WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));
        await rig.Schedules.UpdateAsync(new(rig.Tenant, site, plan, version, Enabled: false));
        await rig.Service.GetAsync(rig.Tenant, site);
        Assert.False(await StartedAsync());
        // A foreign platform added while the brand is paused starts paused too: no run, no charge.
        await SaveAsync(rig, site, new("doubao"), new("chatgpt"));
        var added = await rig.Service.EnsureAsync(rig.Tenant, site);
        Assert.False(added.Schedule!.Enabled);
        Assert.Null(added.Run);
        await ParkAsync(rig, site);
    });

    // The audit of stored scopes (PromptScopeRepairStore) reads domestic platforms like the App targets they replaced.
    [AppChannelMySqlFact]
    public Task TheScopeAuditCountsDomesticPlatforms() => PlatformsAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var site = await SiteAsync(rig);
        await SaveAsync(rig, site, new("doubao"), new(WebOnly), new("chatgpt"));
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        var chat = CollectionIdentity.TargetKey("cloro", "chatgpt", "scraped", "US", "zh-CN");
        var prompt = await rig.Store.ImportAsync(rig.Tenant, site, [new("只选 ChatGPT", "zh-CN", Source: "manual")], $"audit-{Guid.NewGuid():N}", default, ["chatgpt"]);
        var rows = new List<PromptScopeRepairRow>();
        await foreach (var row in new PromptScopeRepairStore(rig.Database, new AppChannelOptions { AppTenantIds = [rig.Tenant.ToString()] }).AuditAsync(rig.Tenant, site)) rows.Add(row);
        var audited = Assert.Single(rows);
        Assert.Equal(prompt.PromptIds[0], audited.PromptId);
        Assert.Equal([chat], audited.ScopeKeys);
        // What "all" would add now: 豆包; 文心 is not available.
        Assert.Equal([CollectionIdentity.PlatformTargetKey("doubao")], audited.AddedTargetKeys);
        Assert.Equal(1, audited.AddedChecks);
        Assert.Equal(PromptScopeRepairStore.Review, audited.Classification);
    });

    // Moves the plan's regular slot a day away: within 30 minutes of it no instant slot is inserted.
    private static Task PostponeAsync(string cs, Guid plan)
        => ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = UTC_TIMESTAMP(6) + INTERVAL 1 DAY WHERE id = UUID_TO_BIN(@id);", ("@id", plan.ToString()));

    // Expands the plan's pending instant slot, or the one its reconcile inserts now that the regular slot is far away.
    private static async Task ExpandAsync(Rig rig, Guid site, Guid plan)
    {
        await Task.Delay(1100); // instant keys are per second
        await rig.Service.SyncAppPlanAsync(rig.Tenant, site);
        var pending = Assert.Single(await rig.Schedules.GetPendingSlotsAsync(100), slot => slot.ScheduleId == plan);
        Assert.True(await rig.Schedules.ProcessSlotAsync(pending, rig.Runs));
        await ParkAsync(rig, site);
        await PostponeAsync(rig.Cs, plan);
        await Task.Delay(1100);
    }
}
