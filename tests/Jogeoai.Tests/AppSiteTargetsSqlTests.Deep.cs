using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// App 目标的深度思考（12-12-app-answer-mode-deep，隔离库须已执行 075）：平台开关决定目录是否提供深度、品牌与团队默认配置的保存规则、
/// 同步到跟随品牌。平台开关是全库的（不属于某个租户），每个用例结束时都把它们恢复为 0。
/// </summary>
public sealed partial class AppSiteTargetsSqlTests
{
    internal static Task SwitchAnswerModeControlAsync(string cs, bool on, params string[] platforms)
        => ExecAsync(cs, $"UPDATE collector_app_platform_states SET answer_mode_control = {(on ? 1 : 0)} WHERE platform_code IN ({string.Join(", ", platforms.Select(platform => $"'{platform}'"))});");

    internal static Task ResetAnswerModeControlAsync(string cs)
        => ExecAsync(cs, "UPDATE collector_app_platform_states SET answer_mode_control = 0 WHERE answer_mode_control <> 0;");

    private static SiteTargetWrite Deep(string engine, bool enabled = true, MonitoringFrequency frequency = MonitoringFrequency.Weekly)
        => App(engine, enabled, frequency) with { AnswerMode = AnswerMode.Deep };

    private static bool IsApp(CollectionTargetView row, string engine) => row.Provider == "app_collector" && row.Engine == engine;

    [AppChannelMySqlFact]
    public Task DeepThinkingIsAnAttributeOfTheAppTargetAndNeedsThePlatformSwitch() => IsolatedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await SeedBrandAsync(cs, tenant, "深度思考", follows: false, locale: "zh-CN", created: "2026-05-06");
        var store = OpenStore(cs, tenant);
        var estimates = AppCycleRunSqlTests.Build(cs, tenant).Service;
        var (doubao, kimi) = (CollectionIdentity.AppTargetKey("doubao"), CollectionIdentity.AppTargetKey("kimi"));
        Task<SiteTargetsView> PutAsync(uint version, params SiteTargetWrite[] targets)
            => store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(version, targets), markIndividual: true);
        async Task<CollectorStoreException> RefusedAsync(uint version, params SiteTargetWrite[] targets)
            => await Assert.ThrowsAsync<CollectorStoreException>(() => PutAsync(version, targets));
        async Task<CollectorStoreException> EstimateRefusedAsync(params SiteTargetWrite[] targets)
            => await Assert.ThrowsAsync<CollectorStoreException>(() => estimates.EstimateTargetsAsync(tenant, site, new MonitoringTargetsEstimateRequest(targets)));
        try
        {
            // Every switch off, as migration 075 leaves them: the catalog offers fast only and carries no surcharge.
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_app_platform_states WHERE answer_mode_control <> 0;"));
            var closedCatalog = await store.GetTargetCatalogAsync(tenantId: tenant);
            Assert.All(closedCatalog.Where(c => c.Provider == "app_collector"), row =>
            {
                Assert.Equal([AnswerMode.Fast], row.SupportedAnswerModes);
                Assert.Null(row.DeepThinkingExtraCredits);
            });
            var view = await PutAsync((await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion, App("doubao"), App("kimi"));
            var fastRows = await TargetRowsAsync(cs, site);
            Assert.All(fastRows.Values, row => Assert.Null(row.Mode));
            Assert.All(view.Items, item =>
            {
                Assert.Equal([AnswerMode.Fast], item.SupportedAnswerModes);
                Assert.Equal((AnswerMode.Fast, (decimal?)null), (item.AnswerMode!.Value, item.DeepThinkingExtraCredits));
            });

            // Newly switching deep thinking on where the platform does not offer it: 400, nothing written (save and estimate).
            var refused = await RefusedAsync(view.ConfigVersion, Deep("doubao"), App("kimi"));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(refused));
            Assert.Equal("豆包 的 App 采集当前未开放深度思考，不能新开启。", refused.Message);
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(await EstimateRefusedAsync(Deep("doubao"), App("kimi"))));
            Assert.Equal(fastRows, await TargetRowsAsync(cs, site));
            Assert.Equal(view.ConfigVersion, (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion);

            // The switch of one platform: only that catalog row changes.
            await SwitchAnswerModeControlAsync(cs, true, "doubao");
            var openCatalog = await store.GetTargetCatalogAsync(tenantId: tenant);
            var offered = openCatalog.Single(c => IsApp(c, "doubao"));
            Assert.Equal([AnswerMode.Fast, AnswerMode.Deep], offered.SupportedAnswerModes);
            Assert.Equal(5m, offered.DeepThinkingExtraCredits);
            Assert.Equal(closedCatalog.Single(c => IsApp(c, "doubao")), offered with { SupportedAnswerModes = AppChannelDefinition.FastOnlyAnswerModes, DeepThinkingExtraCredits = null });
            Assert.Equal(closedCatalog.Where(c => !IsApp(c, "doubao")), openCatalog.Where(c => !IsApp(c, "doubao")));
            var read = await store.GetSiteTargetsAsync(tenant, site);
            var readDoubao = read.Items.Single(i => IsApp(i, "doubao"));
            Assert.Equal([AnswerMode.Fast, AnswerMode.Deep], readDoubao.SupportedAnswerModes);
            Assert.Equal((AnswerMode.Fast, (decimal?)5m), (readDoubao.AnswerMode!.Value, readDoubao.DeepThinkingExtraCredits));
            Assert.Equal(view.Items.Single(i => IsApp(i, "kimi")), read.Items.Single(i => IsApp(i, "kimi")));
            await estimates.EstimateTargetsAsync(tenant, site, new MonitoringTargetsEstimateRequest([Deep("doubao"), App("kimi")]));

            // Deep thinking lands on the same row: same id and key, same anchor and activation, only the mode differs. A save
            // that only changes the mode still bumps the target config version.
            var deepView = await PutAsync(view.ConfigVersion, Deep("doubao"), App("kimi"));
            Assert.Equal(view.ConfigVersion + 1, deepView.ConfigVersion);
            var deepRows = await TargetRowsAsync(cs, site);
            Assert.Equal(2, deepRows.Count);
            Assert.Equal(fastRows[doubao] with { Mode = "deep", UpdatedAt = deepRows[doubao].UpdatedAt }, deepRows[doubao]);
            Assert.Equal(fastRows[kimi] with { UpdatedAt = deepRows[kimi].UpdatedAt }, deepRows[kimi]);
            var deepItem = deepView.Items.Single(i => IsApp(i, "doubao"));
            Assert.Equal((view.Items.Single(i => IsApp(i, "doubao")).TargetId, doubao, AnswerMode.Deep), (deepItem.TargetId, deepItem.TargetKey, deepItem.AnswerMode!.Value));
            // Another platform's switch is still off; fast and deep of one platform are one target.
            var kimiRefused = await RefusedAsync(deepView.ConfigVersion, Deep("doubao"), Deep("kimi"));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(kimiRefused));
            Assert.StartsWith("Kimi ", kimiRefused.Message, StringComparison.Ordinal);
            Assert.Equal(("DUPLICATE_TARGET", 400), Code(await RefusedAsync(deepView.ConfigVersion, Deep("doubao"), App("doubao"))));
            Assert.Equal(deepRows, await TargetRowsAsync(cs, site));

            // The switch goes off again: the catalog is exactly what it was, the target still reads as deep and is kept by
            // later saves (other changes of the brand are not blocked), in the save and in the estimate.
            await ResetAnswerModeControlAsync(cs);
            Assert.Equal(closedCatalog, await store.GetTargetCatalogAsync(tenantId: tenant));
            var kept = (await store.GetSiteTargetsAsync(tenant, site)).Items.Single(i => IsApp(i, "doubao"));
            Assert.Equal([AnswerMode.Fast], kept.SupportedAnswerModes);
            Assert.Equal((AnswerMode.Deep, (decimal?)null), (kept.AnswerMode!.Value, kept.DeepThinkingExtraCredits));
            await estimates.EstimateTargetsAsync(tenant, site, new MonitoringTargetsEstimateRequest([Deep("doubao"), App("kimi")]));
            var resaved = await PutAsync(deepView.ConfigVersion, Deep("doubao"), App("kimi", frequency: MonitoringFrequency.Daily));
            Assert.Equal(deepView.ConfigVersion + 1, resaved.ConfigVersion);
            Assert.Equal(("deep", "daily"), ((await TargetRowsAsync(cs, site))[doubao].Mode, (await TargetRowsAsync(cs, site))[kimi].Frequency));

            // Unchecking it is always possible and gives the fast row back; checking it again is a new switch-on and is refused.
            var cleared = await PutAsync(resaved.ConfigVersion, App("doubao"), App("kimi", frequency: MonitoringFrequency.Daily));
            Assert.Equal(resaved.ConfigVersion + 1, cleared.ConfigVersion);
            var clearedRows = await TargetRowsAsync(cs, site);
            Assert.Equal(fastRows[doubao] with { UpdatedAt = clearedRows[doubao].UpdatedAt }, clearedRows[doubao]);
            Assert.Equal(AnswerMode.Fast, cleared.Items.Single(i => IsApp(i, "doubao")).AnswerMode);
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(await RefusedAsync(cleared.ConfigVersion, Deep("doubao"))));

            // A deep target that is not enabled is stored as it is, but it cannot be enabled as deep while the switch is off;
            // enabling it as fast clears the mode.
            var parked = await PutAsync(cleared.ConfigVersion, Deep("doubao", enabled: false), App("kimi"));
            Assert.Equal((false, "deep"), ((await TargetRowsAsync(cs, site))[doubao].Enabled, (await TargetRowsAsync(cs, site))[doubao].Mode));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(await RefusedAsync(parked.ConfigVersion, Deep("doubao"), App("kimi"))));
            await PutAsync(parked.ConfigVersion, App("doubao"), App("kimi"));
            Assert.Equal((true, null), ((await TargetRowsAsync(cs, site))[doubao].Enabled, (await TargetRowsAsync(cs, site))[doubao].Mode));
        }
        finally { await ResetAnswerModeControlAsync(cs); }
    });

    [AppChannelMySqlFact]
    public Task TeamDefaultKeepsTheAppModeAndHandsItToFollowersWhereThePlatformOffersIt() => IsolatedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var follower = await SeedBrandAsync(cs, tenant, "跟随", follows: true, locale: "zh-CN", created: "2026-05-07");
        var store = OpenStore(cs, tenant);
        var user = Guid.NewGuid();
        var doubao = CollectionIdentity.AppTargetKey("doubao");
        static TeamMonitoringCellWrite[] Cells(AnswerMode? doubaoMode, AnswerMode? kimiMode = null)
            => [new("cloro", "chatgpt"), new("app_collector", "doubao", doubaoMode, MonitoringFrequency.Weekly), new("app_collector", "kimi", kimiMode, MonitoringFrequency.Weekly)];
        Task<TeamMonitoringConfigView> SaveAsync(uint version, params TeamMonitoringCellWrite[] cells)
            => store.PutTeamMonitoringConfigAsync(tenant, user, new TeamMonitoringConfigWrite(version, cells));
        async Task<(string, int)> RefusedAsync(uint version, params TeamMonitoringCellWrite[] cells)
            => Code(await Assert.ThrowsAsync<CollectorStoreException>(() => SaveAsync(version, cells)));
        async Task<string[]> StoredAsync() => (await RowsAsync(cs, """
            SELECT CONCAT(engine, '=', answer_mode) FROM tenant_monitoring_default_cells
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = 'app_collector' ORDER BY engine;
            """, ("@tenant", tenant.ToString()))).Select(row => row[0]!).ToArray();
        async Task<string?> ModeAsync(Guid site) => (await TargetRowsAsync(cs, site))[doubao].Mode;
        uint Version(TeamMonitoringConfigView config, Guid site) => config.Brands.Single(b => b.SiteId == site).TargetConfigVersion;
        try
        {
            // Switch off: a new deep cell is refused and nothing is saved.
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), await RefusedAsync(0, Cells(AnswerMode.Deep)));
            Assert.Equal(0u, (await store.GetTeamMonitoringConfigAsync(tenant)).ConfigVersion);
            Assert.Empty(await StoredAsync());

            // Switch on: the cell is stored with its mode, read back, and handed to the following brand.
            await SwitchAnswerModeControlAsync(cs, true, "doubao");
            var saved = await SaveAsync(0, Cells(AnswerMode.Deep));
            Assert.Equal(["cloro|chatgpt|fast|daily", "app_collector|doubao|deep|weekly", "app_collector|kimi|fast|weekly"], saved.Cells.Select(Cell));
            Assert.Equal(["doubao=deep", "kimi="], await StoredAsync());
            var rows = await TargetRowsAsync(cs, follower);
            Assert.Equal(("deep", null, true), (rows[doubao].Mode, rows[CollectionIdentity.AppTargetKey("kimi")].Mode, rows[doubao].Enabled));
            Assert.Equal(saved.Cells.Select(Cell), saved.Brands.Single(b => b.SiteId == follower).Cells.Select(Cell));
            Assert.Equal(saved.Cells.Select(Cell), (await store.GetTeamMonitoringConfigAsync(tenant)).Cells.Select(Cell));
            var followerVersion = Version(saved, follower);
            // Still one App cell per platform, and kimi's switch is off.
            Assert.Equal(("DUPLICATE_TARGET", 400), await RefusedAsync(1,
                [.. Cells(AnswerMode.Deep), new("app_collector", "doubao", AnswerMode.Fast, MonitoringFrequency.Weekly)]));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), await RefusedAsync(1, Cells(AnswerMode.Deep, AnswerMode.Deep)));
            Assert.Equal(["doubao=deep", "kimi="], await StoredAsync());

            // The switch goes off after the default was saved. A brand that is not deep yet gets the platform as fast (first
            // monitoring, estimate and propagation alike); the brand that is already deep keeps it.
            await ResetAnswerModeControlAsync(cs);
            var late = await SeedBrandAsync(cs, tenant, "后来的品牌", follows: true, locale: "zh-CN", created: "2026-05-08");
            var first = await store.MaterializeTeamDefaultAsync(tenant, late);
            Assert.Equal([("doubao", AnswerMode.Fast), ("kimi", AnswerMode.Fast)],
                first!.Where(t => t.Provider == "app_collector").Select(t => (t.Engine, t.AnswerMode!.Value)));
            var drafts = await store.MaterializeTeamCellsForFollowersAsync(tenant, Cells(AnswerMode.Deep));
            AnswerMode DraftMode(Guid site) => drafts.Single(b => b.SiteId == site).Targets.Single(t => t.Provider == "app_collector" && t.Engine == "doubao").AnswerMode!.Value;
            Assert.Equal((AnswerMode.Deep, AnswerMode.Fast), (DraftMode(follower), DraftMode(late)));
            // The deep cell already in the saved default is kept by later saves of the default.
            saved = await SaveAsync(1, Cells(AnswerMode.Deep));
            Assert.Equal(2u, saved.ConfigVersion);
            Assert.Equal(["doubao=deep", "kimi="], await StoredAsync());
            Assert.Equal(("deep", null), (await ModeAsync(follower), await ModeAsync(late)));
            Assert.True((await TargetRowsAsync(cs, late))[doubao].Enabled);
            Assert.Equal(followerVersion + 1, Version(saved, follower));

            // Unchecking it in the default clears it on the followers; it cannot be checked again while the switch is off.
            saved = await SaveAsync(2, Cells(null));
            Assert.Equal(["doubao=", "kimi="], await StoredAsync());
            Assert.Null(await ModeAsync(follower));
            Assert.Equal(followerVersion + 2, Version(saved, follower));
            Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), await RefusedAsync(3, Cells(AnswerMode.Deep)));

            // Switch on again: the next save reaches every follower, and so does restoring the default on another brand.
            await SwitchAnswerModeControlAsync(cs, true, "doubao");
            saved = await SaveAsync(3, Cells(AnswerMode.Deep));
            Assert.Equal(("deep", "deep"), (await ModeAsync(follower), await ModeAsync(late)));
            var individual = await SeedBrandAsync(cs, tenant, "单独", follows: false, locale: "zh-CN", created: "2026-05-09");
            var restored = await store.FollowTeamDefaultAsync(tenant, individual,
                new FollowTeamDefaultRequest((await store.GetSiteTargetsAsync(tenant, individual)).ConfigVersion));
            var restoredDoubao = restored.Items.Single(i => IsApp(i, "doubao"));
            Assert.Equal((AnswerMode.Deep, (decimal?)5m, true), (restoredDoubao.AnswerMode!.Value, restoredDoubao.DeepThinkingExtraCredits, restoredDoubao.Enabled));
            Assert.Equal("deep", await ModeAsync(individual));
        }
        finally { await ResetAnswerModeControlAsync(cs); }
    });
}
