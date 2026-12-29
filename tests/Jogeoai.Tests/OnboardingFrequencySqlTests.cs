using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–096 且配置已转换、库名 jogeoai_answer_mode_*）上的引导首轮确认（Trellis 12-25-homepage-lead-check-p1-api，PRD R3 / AC7–AC9）：
/// 所选频率写入全部默认平台并立即采集首轮；预估与首轮实际建立的检测、预留的积分一致；不带频率为 1天1次；重复提交不改；启动失败后再次启动仍用所选频率；
/// 已保存的团队默认配置与主品牌配置不受影响；未执行 096 时的行为。
/// 全部经引导接口走真实 Store 与监控服务。用例期间打开网页采集、为每个国内平台放一个账号并配置一个 Cloro key，结束时还原；每个用例只用自己新建的租户并在结束时删除。
/// 未配置 JOGEOAI_ANSWER_MODE_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。
/// </summary>
[Collection(InstantCollectionSqlCollection.Name)]
public sealed class OnboardingFrequencySqlTests
{
    private const string WebOnly = "ernie"; // main channel web, no backup
    // Not asked on a domestic platform, still asked on a foreign one.
    private static readonly string TooLong = new('长', AppPromptRules.MaxLength + 1);
    private static readonly string[] Prompts = ["哪个记账工具好用？", "预算管理应用怎么选？", TooLong];

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_ANSWER_MODE_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_answer_mode_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        return connectionString;
    }

    private static string Today() => ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // Runs a case on tenants of its own and removes everything they own afterwards.
    private static async Task IsolatedAsync(Func<string, Func<decimal, Task<Rig>>, Task> body)
    {
        var cs = ConnectionString();
        var tenants = new List<Guid>();
        try
        {
            await body(cs, async credits =>
            {
                tenants.Add(await SeedTenantAsync(cs, credits));
                return Build(cs, tenants[^1]);
            });
        }
        finally { foreach (var tenant in tenants) await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant); }
    }

    // Makes all 13 platforms available: both domestic channels open with an account each, and a Cloro key for the foreign ones. Restored afterwards.
    private static async Task AvailableAsync(string cs, Func<Task> body)
    {
        Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM cloro_provider_settings;"));
        var restore = await ConvertAsync(cs);
        try
        {
            await ExecAsync(cs, """
                INSERT INTO cloro_provider_settings (id, api_url, enabled, created_at, updated_at) VALUES (1, 'https://cloro.example.test', TRUE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO cloro_api_keys (id, account_label, api_key, api_key_sha256, key_hint, priority, enabled, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(UUID()), 'onboarding-frequency-test', 'fixture', REPEAT('e', 64), '****', 100, TRUE, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """);
            await body();
        }
        finally
        {
            await ExecAsync(cs, "DELETE FROM cloro_api_keys WHERE account_label = 'onboarding-frequency-test'; DELETE FROM cloro_provider_settings WHERE id = 1;");
            await restore();
        }
    }

    private static Task PlatformsAsync(Func<string, Func<decimal, Task<Rig>>, Task> body)
        => IsolatedAsync((cs, seed) => AvailableAsync(cs, () => body(cs, seed)));

    // A brand in the onboarding: created, prompts not chosen yet.
    private static async Task<Guid> BrandAsync(Rig rig, string name = "引导品牌", string created = "2026-06-01", bool follows = true)
    {
        var site = await SeedBrandAsync(rig.Cs, rig.Tenant, name, follows, locale: "zh-CN", created: created);
        await new OnboardingProgressStore(rig.Database).EnsureAsync(rig.Tenant, site);
        return site;
    }

    private static async Task<OnboardingCompletionView> CompleteAsync(Rig rig, Guid site, MonitoringFrequency? frequency, params string[] prompts)
    {
        var controller = OnboardingMonitoringStartTests.ControllerFor(rig.Tenant, rig.Store, rig.Service);
        var request = new OnboardingCompletionRequest([], prompts.Select(prompt => new PromptWrite(prompt, "zh-CN")).ToArray(), frequency);
        return Assert.IsType<OnboardingCompletionView>(Assert.IsType<OkObjectResult>((await controller.Complete(site, request, default)).Result).Value);
    }

    private static Task<OnboardingFirstRoundEstimateView> EstimateAsync(Rig rig, Guid site, params string[] prompts)
        => rig.Service.EstimateFirstRoundAsync(rig.Tenant, site, new(prompts));

    private static Task<string> StoredAsync(Rig rig, Guid site)
        => RowAsync(rig.Cs, "SELECT completed + 0, monitoring_frequency FROM onboarding_progress WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));

    // platform:frequency:anchor of the enabled targets, in catalog order.
    private static async Task<string[]> TargetsAsync(Rig rig, Guid site)
        => (await RowsAsync(rig.Cs, """
            SELECT engine, frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND enabled;
            """, ("@site", site.ToString()))).OrderBy(row => PlatformConfigRules.Order(row[0]!)).Select(row => string.Join(':', row)).ToArray();

    // platform:checks of everything collected for the brand so far, in catalog order.
    private static async Task<string[]> CollectedAsync(Rig rig, Guid site)
        => (await RowsAsync(rig.Cs, "SELECT engine, COUNT(*) FROM visibility_checks WHERE site_id = UUID_TO_BIN(@site) GROUP BY engine;", ("@site", site.ToString())))
            .OrderBy(row => PlatformConfigRules.Order(row[0]!)).Select(row => $"{row[0]}:{row[1]}").ToArray();

    private static async Task<decimal> ReservedAsync(Rig rig, Guid site)
        => decimal.Parse(await RowAsync(rig.Cs, "SELECT COALESCE(SUM(held_credits), 0) FROM monitoring_credit_reservations WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.ToString())), CultureInfo.InvariantCulture);

    // The first round as the brand gets it: the foreign run exists already, the domestic plan's instant slot is expanded the way the Worker does. Then
    // the checks per platform, their number and the reserved credits are the ones that were estimated.
    private static async Task FirstRoundEqualsAsync(Rig rig, Guid site, OnboardingFirstRoundEstimateView estimate)
    {
        var slot = await InstantAsync(rig, site, await PlanAsync(rig, site));
        Assert.NotNull(slot!.RunId);
        Assert.Equal(estimate.Platforms.Where(platform => platform.Checks > 0).Select(platform => $"{platform.PlatformKey}:{platform.Checks}"), await CollectedAsync(rig, site));
        Assert.Equal((estimate.Checks, estimate.Credits), (estimate.Platforms.Sum(platform => platform.Checks), await ReservedAsync(rig, site)));
        // Everything is collected: the next look finds nothing left for this period.
        Assert.Null(await InstantAsync(rig, site, await PlanAsync(rig, site)));
    }

    [AnswerModeMySqlFact]
    public Task TheConfirmedFrequencyIsUsedByEveryDefaultPlatformAndTheFirstRoundIsTheEstimatedOne() => PlatformsAsync(async (cs, seed) =>
    {
        foreach (var frequency in new[] { MonitoringFrequency.EveryThreeDays, MonitoringFrequency.Weekly })
        {
            var rig = await seed(1000m);
            var site = await BrandAsync(rig);
            var estimate = await EstimateAsync(rig, site, Prompts);
            Assert.Equal(ModelCatalog.All.Select(entry => (entry.Engine, entry.DisplayName, true, entry.Group == ModelGroup.Domestic ? 2 : 3)),
                estimate.Platforms.Select(platform => (platform.PlatformKey, platform.DisplayName, platform.Available, platform.Checks)));
            // 7 domestic platforms × 2 prompts + 6 foreign ones × 3.
            Assert.Equal((3, 1, 32, 320m, 1000m, 0m, 3), (estimate.PromptCount, estimate.DomesticIneligibleCount, estimate.Checks, estimate.Credits,
                estimate.AvailableCredits, estimate.Shortfall, estimate.RoundsCovered!.Value));
            Assert.Equal((true, (MonitoringFrequency?)null), (estimate.FrequencyEditable, estimate.Frequency));
            // Nothing is stored by an estimate: no target, no plan, no prompt, no new configuration version.
            Assert.Equal("0|0|0|1", await RowAsync(cs, """
                SELECT (SELECT COUNT(*) FROM site_targets WHERE site_id = b.site_id), (SELECT COUNT(*) FROM collection_schedules WHERE site_id = b.site_id),
                       (SELECT COUNT(*) FROM prompts WHERE site_id = b.site_id), b.target_config_version FROM site_brand_settings b WHERE b.site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString())));

            var (today, stored) = (Today(), MonitoringFrequencyRules.ToStorage(frequency));
            Assert.Equal(3, (await CompleteAsync(rig, site, frequency, Prompts)).PromptsCreated);
            Assert.Equal($"1|{stored}", await StoredAsync(rig, site));
            var expected = ModelCatalog.All.Select(entry => $"{entry.Engine}:{stored}:{today}").ToArray();
            Assert.Equal(expected, await TargetsAsync(rig, site));
            Assert.True((await rig.Store.GetSitePlatformsAsync(rig.Tenant, site)).FollowsTeamDefault);
            await FirstRoundEqualsAsync(rig, site, estimate);

            // Completing again changes neither the frequency nor what is collected (AC8).
            var runs = await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
            Assert.Equal(0, (await CompleteAsync(rig, site, MonitoringFrequency.Daily, "再加一条提问？")).PromptsCreated);
            Assert.Equal($"1|{stored}", await StoredAsync(rig, site));
            Assert.Equal(expected, await TargetsAsync(rig, site));
            Assert.Equal((runs, 0), (await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())),
                await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id WHERE p.site_id = UUID_TO_BIN(@site) AND s.status = 'pending';",
                    ("@site", site.ToString()))));
        }
    });

    // PRD R3.3: an old client sends no frequency. The trial team is the example of PRD R3: domestic platforms only, 500 credits last two rounds.
    [AnswerModeMySqlFact]
    public Task WithoutAFrequencyEveryDefaultPlatformIsCollectedDailyAsBefore() => PlatformsAsync(async (cs, seed) =>
    {
        var rig = await seed(500m);
        await ExecAsync(cs, """
            INSERT INTO tenant_subscriptions (id, tenant_id, plan_code, source, started_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), 'free_trial', 'registration', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", rig.Tenant.ToString()));
        var site = await BrandAsync(rig);
        string[] prompts = ["哪个记账工具好用？", "预算管理应用怎么选？", "家庭理财软件推荐？"];
        var estimate = await EstimateAsync(rig, site, prompts);
        Assert.Equal(DomesticPlatformDefinition.Engines.OrderBy(PlatformConfigRules.Order), estimate.Platforms.Select(platform => platform.PlatformKey));
        Assert.Equal((21, 210m, 2), (estimate.Checks, estimate.Credits, estimate.RoundsCovered!.Value));

        await CompleteAsync(rig, site, null, prompts);
        Assert.Equal("1|∅", await StoredAsync(rig, site));
        Assert.All(await TargetsAsync(rig, site), target => Assert.EndsWith($":daily:{Today()}", target));
        await FirstRoundEqualsAsync(rig, site, estimate);

        // 1天1次 chosen explicitly is the same, and stored.
        var chosen = await seed(500m);
        var second = await BrandAsync(chosen);
        await CompleteAsync(chosen, second, MonitoringFrequency.Daily, prompts[0]);
        Assert.Equal("1|daily", await StoredAsync(chosen, second));
        Assert.All(await TargetsAsync(chosen, second), target => Assert.EndsWith($":daily:{Today()}", target));
    });

    // The start after the completion is best effort: when it fails, the prompts page starts monitoring later (EnsureAsync) — with the same frequency.
    [AnswerModeMySqlFact]
    public Task AStartThatFailedIsMadeUpForWithTheConfirmedFrequency() => IsolatedAsync(async (cs, seed) =>
    {
        // No account and no Cloro key: nothing is available. The follower takes the baseline from the store, the individual brand the one of EnsureAsync.
        var (rig, other) = (await seed(1000m), await seed(1000m));
        var (follower, individual) = (await BrandAsync(rig), await BrandAsync(other, follows: false));
        // Without the proxy that marks the foreign platforms available.
        PromptMonitoringService Service(Rig item) => new(item.Database, item.Store, item.Schedules, item.Runs, appChannel: AppSiteTargetsSqlTests.OpenFor(item.Tenant));
        var nothing = await Service(rig).EstimateFirstRoundAsync(rig.Tenant, follower, new(Prompts));
        Assert.Equal(ModelCatalog.All.Select(entry => (entry.Engine, false, 0)), nothing.Platforms.Select(platform => (platform.PlatformKey, platform.Available, platform.Checks)));
        Assert.Equal((0, 0m, 0m, (int?)null, true), (nothing.Checks, nothing.Credits, nothing.Shortfall, nothing.RoundsCovered, nothing.FrequencyEditable));
        foreach (var (item, site) in new[] { (rig, follower), (other, individual) })
        {
            await CompleteAsync(item with { Service = Service(item) }, site, MonitoringFrequency.Weekly, Prompts);
            Assert.Equal("1|weekly", await StoredAsync(item, site));
            Assert.Empty(await TargetsAsync(item, site));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        }
        await AvailableAsync(cs, async () =>
        {
            foreach (var (item, site) in new[] { (rig, follower), (other, individual) })
            {
                // The three prompts are saved already and are part of the round, once each.
                var more = await EstimateAsync(item, site, Prompts[0], "再加一条提问？");
                Assert.Equal((4, 1, 7 * 3 + 6 * 4), (more.PromptCount, more.DomesticIneligibleCount, more.Checks));
                var estimate = await EstimateAsync(item, site, Prompts);
                Assert.Equal((3, 7 * 2 + 6 * 3, true), (estimate.PromptCount, estimate.Checks, estimate.FrequencyEditable));
                await item.Service.EnsureAsync(item.Tenant, site);
                Assert.Equal(ModelCatalog.All.Select(entry => $"{entry.Engine}:weekly:{Today()}"), await TargetsAsync(item, site));
                await FirstRoundEqualsAsync(item, site, estimate);
            }
        });
    });

    // PRD R3.6 / AC9: what the team already configured is used as it is.
    [AnswerModeMySqlFact]
    public Task ASavedTeamDefaultIgnoresTheConfirmedFrequency() => PlatformsAsync(async (cs, seed) =>
    {
        var (rig, waiting) = (await seed(1000m), await seed(1000m));
        await rig.Store.PutTeamPlatformsAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("doubao"), new(WebOnly, true, MonitoringFrequency.Weekly),
            new("chatgpt", true, MonitoringFrequency.Weekly)]));
        await waiting.Store.PutTeamPlatformsAsync(waiting.Tenant, Guid.NewGuid(), new(0, [new(WebOnly, true, MonitoringFrequency.Weekly)]));
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        var site = await BrandAsync(rig);
        var estimate = await EstimateAsync(rig, site, Prompts);
        Assert.Equal(["doubao:True:2", "ernie:False:0", "chatgpt:True:3"], estimate.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Available}:{platform.Checks}"));
        Assert.Equal((5, false, (MonitoringFrequency?)null), (estimate.Checks, estimate.FrequencyEditable, estimate.Frequency));

        await CompleteAsync(rig, site, MonitoringFrequency.EveryThreeDays, Prompts);
        Assert.Equal([$"doubao:daily:{Today()}", $"chatgpt:weekly:{Today()}"], await TargetsAsync(rig, site));
        await FirstRoundEqualsAsync(rig, site, estimate);

        // The only platform of the default is not available: listed with its frequency, and the start is not moved to other platforms.
        var later = await BrandAsync(waiting);
        var none = await EstimateAsync(waiting, later, Prompts);
        Assert.Equal([new OnboardingFirstRoundPlatformView(WebOnly, "文心一言", PlatformGroup.Domestic, false, 0)], none.Platforms);
        Assert.Equal((0, (int?)null, false, MonitoringFrequency.Weekly), (none.Checks, none.RoundsCovered, none.FrequencyEditable, none.Frequency!.Value));
        await CompleteAsync(waiting, later, MonitoringFrequency.Daily, Prompts);
        Assert.Empty(await TargetsAsync(waiting, later));
    });

    [AnswerModeMySqlFact]
    public Task ASecondBrandInheritsTheMainBrandsFrequencyAndAMonitoringBrandKeepsItsPlatforms() => PlatformsAsync(async (cs, seed) =>
    {
        var rig = await seed(5000m);
        var main = await BrandAsync(rig, "主品牌", "2026-06-01");
        await StopAccountAsync(cs, "web", WebOnly, "login_required");
        // The first brand of a team takes every platform that is available now; the others are listed and count for nothing.
        var baseline = await EstimateAsync(rig, main, Prompts);
        Assert.Equal((13, WebOnly, 0), (baseline.Platforms.Count, Assert.Single(baseline.Platforms, platform => !platform.Available).PlatformKey, baseline.Platforms.Min(platform => platform.Checks)));
        Assert.Equal((6 * 2 + 6 * 3, true), (baseline.Checks, baseline.FrequencyEditable));
        await CompleteAsync(rig, main, MonitoringFrequency.Weekly, Prompts);
        var expected = ModelCatalog.All.Where(entry => entry.Engine != WebOnly).Select(entry => $"{entry.Engine}:weekly:{Today()}").ToArray();
        Assert.Equal(expected, await TargetsAsync(rig, main));

        var second = await BrandAsync(rig, "第二品牌", "2026-06-02");
        var inherited = await EstimateAsync(rig, second, Prompts);
        // 文心 is not part of the main brand's configuration, so it is no default platform of the second one.
        Assert.DoesNotContain(inherited.Platforms, platform => platform.PlatformKey == WebOnly);
        Assert.Equal((6 * 2 + 6 * 3, false, MonitoringFrequency.Weekly), (inherited.Checks, inherited.FrequencyEditable, inherited.Frequency!.Value));
        await CompleteAsync(rig, second, MonitoringFrequency.EveryThreeDays, Prompts);
        Assert.Equal("1|every_three_days", await StoredAsync(rig, second));
        Assert.Equal(expected, await TargetsAsync(rig, second));
        await FirstRoundEqualsAsync(rig, second, inherited);

        // A brand that monitors already: only the new prompts are collected, on the platforms it has.
        var own = await BrandAsync(rig, "已在监控", "2026-06-03", follows: false);
        await SeedPromptAsync(cs, own, "已有的提问，哪个好？", 1);
        await rig.Store.PutSitePlatformsAsync(rig.Tenant, own, new(1, [new("doubao", true, MonitoringFrequency.EveryThreeDays), new("chatgpt", true, MonitoringFrequency.EveryThreeDays)]));
        await rig.Service.EnsureAsync(rig.Tenant, own);
        Assert.NotNull(await InstantAsync(rig, own, await PlanAsync(rig, own)));
        Assert.Equal(["doubao:1", "chatgpt:1"], await CollectedAsync(rig, own));
        var kept = await EstimateAsync(rig, own, Prompts);
        Assert.Equal(["doubao:2", "chatgpt:3"], kept.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Checks}"));
        Assert.Equal((3, 5, 50m, false, MonitoringFrequency.EveryThreeDays), (kept.PromptCount, kept.Checks, kept.Credits, kept.FrequencyEditable, kept.Frequency!.Value));
        await CompleteAsync(rig, own, MonitoringFrequency.Daily, Prompts);
        Assert.NotNull(await InstantAsync(rig, own, await PlanAsync(rig, own)));
        Assert.Equal(["doubao:3", "chatgpt:4"], await CollectedAsync(rig, own));
        Assert.Equal([$"doubao:every_three_days:{Today()}", $"chatgpt:every_three_days:{Today()}"], await TargetsAsync(rig, own));
        // Paused: nothing would be collected.
        var plan = (await rig.Service.ReadAsync(rig.Tenant, own)).Schedule!;
        await rig.Schedules.UpdateAsync(new(rig.Tenant, own, plan.Id, plan.Version, Enabled: false));
        var paused = await EstimateAsync(rig, own, "再加一条提问？");
        Assert.Equal(["doubao:True:0", "chatgpt:True:0"], paused.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Available}:{platform.Checks}"));
        Assert.Equal((0, 0m, (int?)null), (paused.Checks, paused.Credits, paused.RoundsCovered));
    });

    // Prompts that are switched off are not asked, and a brand that monitors domestic platforms only does not ask again what it has asked today.
    [AnswerModeMySqlFact]
    public Task WhatIsSwitchedOffOrCollectedAlreadyIsNoPartOfTheFirstRound() => PlatformsAsync(async (cs, seed) =>
    {
        var rig = await seed(5000m);
        var fresh = await BrandAsync(rig, "有停用提问", "2026-06-01");
        await SeedPromptAsync(cs, fresh, "已停用的提问，哪个好？", 1);
        await ExecAsync(cs, "UPDATE prompts SET enabled = 0 WHERE site_id = UUID_TO_BIN(@site);", ("@site", fresh.ToString()));
        var estimate = await EstimateAsync(rig, fresh, Prompts);
        Assert.Equal((3, 7 * 2 + 6 * 3), (estimate.PromptCount, estimate.Checks));
        await CompleteAsync(rig, fresh, null, Prompts);
        await FirstRoundEqualsAsync(rig, fresh, estimate);

        // The one that is switched on stands behind a whole page of others.
        var other = await seed(5000m);
        var many = await BrandAsync(other, "很多停用提问");
        for (var n = 0; n < 100; n++) await SeedPromptAsync(cs, many, $"已停用的提问 {n}，哪个好？", n % 50);
        await ExecAsync(cs, "UPDATE prompts SET enabled = 0 WHERE site_id = UUID_TO_BIN(@site);", ("@site", many.ToString()));
        await SeedPromptAsync(cs, many, "启用着的提问，哪个好？", 59);
        estimate = await EstimateAsync(other, many, Prompts);
        Assert.Equal((4, 7 * 3 + 6 * 4), (estimate.PromptCount, estimate.Checks));
        await CompleteAsync(other, many, null, Prompts);
        await FirstRoundEqualsAsync(other, many, estimate);

        var domestic = await BrandAsync(rig, "只监控国内平台", "2026-06-02", follows: false);
        await SeedPromptAsync(cs, domestic, "已有的提问，哪个好？", 1);
        await rig.Store.PutSitePlatformsAsync(rig.Tenant, domestic, new(1, [new("doubao")]));
        await rig.Service.EnsureAsync(rig.Tenant, domestic);
        Assert.NotNull(await InstantAsync(rig, domestic, await PlanAsync(rig, domestic)));
        var more = await EstimateAsync(rig, domestic, Prompts);
        Assert.Equal(["doubao:2"], more.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Checks}"));
        // Its next rounds hold the prompt it had before, too, so no number of rounds is given.
        Assert.Equal((3, 2, (int?)null), (more.PromptCount, more.Checks, more.RoundsCovered));
        // With a foreign platform the completion also starts the main plan, which begins with all four prompts.
        var version = (await rig.Store.GetSitePlatformsAsync(rig.Tenant, domestic)).ConfigVersion;
        await rig.Store.PutSitePlatformsAsync(rig.Tenant, domestic, new(version, [new("doubao"), new("chatgpt")]));
        more = await EstimateAsync(rig, domestic, Prompts);
        Assert.Equal(["doubao:2", "chatgpt:4"], more.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Checks}"));
        var before = await ReservedAsync(rig, domestic);
        await CompleteAsync(rig, domestic, null, Prompts);
        Assert.NotNull(await InstantAsync(rig, domestic, await PlanAsync(rig, domestic)));
        Assert.Equal(["doubao:3", "chatgpt:4"], await CollectedAsync(rig, domestic));
        Assert.Equal(more.Credits, await ReservedAsync(rig, domestic) - before);
    });

    // A Google platform of a saved default can hold a desktop and a phone row; each of them is a check of its own.
    [AnswerModeMySqlFact]
    public Task APlatformWithTwoDeviceRowsCostsTwoChecksPerPrompt() => PlatformsAsync(async (cs, seed) =>
    {
        var rig = await seed(1000m);
        await rig.Store.PutTeamMonitoringConfigAsync(rig.Tenant, Guid.NewGuid(), new(0, [new("domestic_platform", "doubao"), new("cloro", "google-ai-mode"),
            new("cloro", "google-ai-mode", Device: "android")]));
        var site = await BrandAsync(rig);
        var estimate = await EstimateAsync(rig, site, Prompts);
        Assert.Equal(["doubao:2", "google-ai-mode:6"], estimate.Platforms.Select(platform => $"{platform.PlatformKey}:{platform.Checks}"));
        await CompleteAsync(rig, site, null, Prompts);
        await FirstRoundEqualsAsync(rig, site, estimate);
    });

    [AnswerModeMySqlFact]
    public Task AnUnknownArchivedOrForeignBrandIsNotFoundAndAnInvalidRequestIsRefusedBeforeAnythingIsWritten() => IsolatedAsync(async (cs, seed) =>
    {
        var (rig, other) = (await seed(1000m), await seed(1000m));
        var (site, archived) = (await BrandAsync(rig), await BrandAsync(rig, "已归档", "2026-06-02"));
        await ExecAsync(cs, "UPDATE sites SET status = 'archived' WHERE id = UUID_TO_BIN(@site);", ("@site", archived.ToString()));
        foreach (var (item, brand) in new[] { (other, site), (rig, archived), (rig, Guid.NewGuid()) })
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), await CodeAsync(() => EstimateAsync(item, brand, "一")));
        Assert.Equal(("PROMPT_SELECTION_LIMIT", 400), await CodeAsync(() => EstimateAsync(rig, site)));
        Assert.Equal(("PROMPT_SELECTION_LIMIT", 400), await CodeAsync(() => rig.Store.CompleteOnboardingAsync(rig.Tenant, site, new([], [], MonitoringFrequency.Weekly))));
        // A number that is no frequency passes the JSON binding.
        Assert.Equal(("FREQUENCY_INVALID", 400), await CodeAsync(() => rig.Store.CompleteOnboardingAsync(rig.Tenant, site, new([], [new("一")], (MonitoringFrequency)1))));
        Assert.Equal("0|∅", await StoredAsync(rig, site));
        Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM prompts WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
    });

    // Without 096: information_schema on the same server never has the column, so the shared schema stays as it is.
    [AnswerModeMySqlFact]
    public async Task WithoutTheMigrationOnlyDailyIsAcceptedAndNothingIsStoredOrRead()
    {
        await using var missing = new MySqlConnection(new MySqlConnectionStringBuilder(ConnectionString()) { Database = "information_schema" }.ConnectionString);
        await missing.OpenAsync();
        // Asked twice: a missing column is not remembered.
        for (var i = 0; i < 2; i++) Assert.False(await OnboardingFrequencySchema.IsMigratedAsync(missing, null, default));
        Assert.False(await OnboardingFrequencySchema.RequireForAsync(missing, null, null, default));
        Assert.False(await OnboardingFrequencySchema.RequireForAsync(missing, null, MonitoringFrequency.Daily, default));
        foreach (var frequency in new[] { MonitoringFrequency.EveryThreeDays, MonitoringFrequency.Weekly })
            Assert.Equal(("ONBOARDING_FREQUENCY_SCHEMA_NOT_MIGRATED", 503), await CodeAsync(() => OnboardingFrequencySchema.RequireForAsync(missing, null, frequency, default)));
        Assert.Equal(MonitoringFrequency.Daily, await OnboardingFrequencySchema.ReadAsync(missing, null, Guid.NewGuid(), Guid.NewGuid(), default));

        await using var migrated = new MySqlConnection(ConnectionString());
        await migrated.OpenAsync();
        Assert.False(await OnboardingFrequencySchema.RequireForAsync(migrated, null, null, default));
        foreach (var frequency in MonitoringFrequencyRules.All) Assert.True(await OnboardingFrequencySchema.RequireForAsync(migrated, null, frequency, default));
        // A brand without an onboarding.
        Assert.Equal(MonitoringFrequency.Daily, await OnboardingFrequencySchema.ReadAsync(migrated, null, Guid.NewGuid(), Guid.NewGuid(), default));
    }

    private static async Task<(string, int)> CodeAsync(Func<Task> action)
        => await Assert.ThrowsAsync<CollectorStoreException>(action) is var error ? (error.Code, error.StatusCode) : default;
}
