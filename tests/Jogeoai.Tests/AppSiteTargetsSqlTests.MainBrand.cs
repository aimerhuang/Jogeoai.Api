using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 团队从未保存默认配置时的有效默认配置（Trellis 11-30-monitoring-unified-frequency，design §2）：主品牌（最早创建的启用品牌）
/// 当前启用的监控单元格，主品牌没有时为系统基线；同一口径用于团队视图、恢复跟随与首次开启监控的物化（隔离库）。
/// </summary>
public sealed partial class AppSiteTargetsSqlTests
{
    private static string EnabledCell(CollectionTargetView item)
        => $"{item.Provider}|{item.Engine}|{AnswerModeRules.ToStorage(item.AnswerMode!.Value)}|{MonitoringFrequencyRules.ToStorage(item.Frequency!.Value)}";

    private static string[] EnabledMonitoringCells(SiteTargetsView view)
        => view.Items.Where(i => i.Enabled && i.MonitoringEligible).Select(EnabledCell).Order(StringComparer.Ordinal).ToArray();

    [AppChannelMySqlFact]
    public Task UnsavedTeamDefaultIsTheMainBrandsEnabledCellsForTheViewFollowDefaultAndFirstMonitoring() => IsolatedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        // An older archived brand is not the main brand.
        var archived = await SeedBrandAsync(cs, tenant, "归档", follows: true, locale: "zh-CN", created: "2026-04-01", status: "archived");
        await SeedTargetAsync(cs, tenant, archived, "cloro", "gemini", "US", "en-US", enabled: true);
        var main = await SeedBrandAsync(cs, tenant, "主品牌", follows: false, locale: "zh-CN", created: "2026-04-02");
        var second = await SeedBrandAsync(cs, tenant, "第二品牌", follows: true, locale: "en-GB", created: "2026-04-03");
        await SeedTargetAsync(cs, tenant, second, "cloro", "copilot", "US", "en-US", enabled: true);
        var store = OpenStore(cs, tenant);
        var targets = await store.GetSiteTargetsAsync(tenant, main);
        // Doubao fast + deep daily, ChatGPT in two regions (weekly and daily), a disabled Gemini, an App target and a web row.
        await store.PutSiteTargetsAsync(tenant, main, new SiteTargetsWrite(targets.ConfigVersion,
        [
            new("doubao_api", "doubao", "api", "CN", "zh-CN", true, AnswerMode.Fast), new("doubao_api", "doubao", "api", "CN", "zh-CN", true, AnswerMode.Deep),
            ChatGpt with { Frequency = MonitoringFrequency.Weekly }, ChatGpt with { Country = "JP", Locale = "ja-JP" }, Gemini with { Enabled = false },
            App("doubao"),
        ], SiteTargetsScope.Monitoring), markIndividual: true);
        await SeedTargetAsync(cs, tenant, main, "domestic_collector", "doubao", "CN", "zh-CN", enabled: true);
        string[] expected = ["cloro|chatgpt|fast|daily", "doubao_api|doubao|fast|daily", "doubao_api|doubao|deep|daily", "app_collector|doubao|fast|weekly"];

        // The view: version 0, source main_brand with the brand's id and name, its enabled cells (one frequency per model and mode).
        var config = await store.GetTeamMonitoringConfigAsync(tenant);
        Assert.Equal((0u, TeamMonitoringDefaultSource.MainBrand, (Guid?)main, "主品牌"),
            (config.ConfigVersion, config.DefaultSource, config.MainBrandSiteId, config.MainBrandDisplayName));
        Assert.Equal(expected, config.Cells.Select(Cell));
        Assert.Equal([main, second], config.Brands.Select(b => b.SiteId));
        Assert.DoesNotContain(config.Cells, c => c.Engine == "gemini" || c.Provider == "domestic_collector");
        // A tenant the App channel is not open for gets the same cells without the App cell.
        var closed = new ManagementStore(new MySqlDatabase(cs));
        Assert.Equal(expected[..3], (await closed.GetTeamMonitoringConfigAsync(tenant)).Cells.Select(Cell));

        // First monitoring of a new following brand: the main brand's cells on the new brand's surface (Cloro: catalog country +
        // brand locale; pinned and App surfaces fixed).
        var fresh = await SeedBrandAsync(cs, tenant, "新品牌", follows: true, locale: "en-GB", created: "2026-04-04");
        Assert.Equal(new SiteTargetWrite[]
        {
            new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-GB", true, AnswerMode.Fast, MonitoringFrequency.Daily),
            new SiteTargetWrite("doubao_api", "doubao", "api", "CN", "zh-CN", true, AnswerMode.Fast, MonitoringFrequency.Daily),
            new SiteTargetWrite("doubao_api", "doubao", "api", "CN", "zh-CN", true, AnswerMode.Deep, MonitoringFrequency.Daily),
            new SiteTargetWrite("app_collector", "doubao", "app", "CN", "zh-CN", true, AnswerMode.Fast, MonitoringFrequency.Weekly),
        }, await store.MaterializeTeamDefaultAsync(tenant, fresh));
        Assert.Null(await store.MaterializeTeamDefaultAsync(tenant, main)); // has enabled targets: not a first start

        // Follow-default hands the brand exactly what the team view shows; the copilot cell is disabled.
        targets = await store.GetSiteTargetsAsync(tenant, second);
        targets = await store.FollowTeamDefaultAsync(tenant, second, new FollowTeamDefaultRequest(targets.ConfigVersion));
        Assert.True(targets.FollowsTeamDefault);
        Assert.Equal(expected.Order(StringComparer.Ordinal), EnabledMonitoringCells(targets));
        Assert.Equal(("US", "en-GB"), targets.Items.Where(i => i.Enabled && i.Engine == "chatgpt").Select(i => (i.Country, i.Locale)).Single());
        Assert.False(targets.Items.Single(i => i.Engine == "copilot").Enabled);
        config = await store.GetTeamMonitoringConfigAsync(tenant);
        Assert.Equal(config.Cells.Select(Cell), config.Brands.Single(b => b.SiteId == second).Cells.Select(Cell));
        Assert.Equal(0u, config.ConfigVersion);
        // Follow-default of the main brand itself keeps its cells (the region duplicate collapses to the daily one).
        targets = await store.GetSiteTargetsAsync(tenant, main);
        targets = await store.FollowTeamDefaultAsync(tenant, main, new FollowTeamDefaultRequest(targets.ConfigVersion));
        Assert.Equal(expected.Order(StringComparer.Ordinal), EnabledMonitoringCells(targets));
        Assert.True(targets.Items.Single(i => i.TargetKey == WebKey).Enabled);

        // Once the team saves, the saved default wins.
        var saved = await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(), new TeamMonitoringConfigWrite(0, [new("cloro", "gemini")]));
        Assert.Equal((1u, TeamMonitoringDefaultSource.Saved, (Guid?)null, (string?)null),
            (saved.ConfigVersion, saved.DefaultSource, saved.MainBrandSiteId, saved.MainBrandDisplayName));
        Assert.Equal(["cloro|gemini|fast|daily"], saved.Cells.Select(Cell));
    });

    // The baseline is generated from the tenant catalog (every available App platform and Cloro model). In the isolated database
    // Cloro has no usable key, so an App-open tenant's baseline is the six available App platforms (fast, daily) and a closed
    // tenant's baseline is empty.
    private static readonly string AppBaseline = string.Join(";", AvailableApps.Select(a => $"app_collector|{a.Engine}|fast|daily"));

    [AppChannelMySqlFact]
    public Task MainBrandWithoutEnabledMonitoringCellsFallsBackToTheBaseline() => IsolatedAsync(async (cs, seedTenant) =>
    {
        // A tenant without any brand: baseline.
        var empty = await seedTenant();
        var none = await OpenStore(cs, empty).GetTeamMonitoringConfigAsync(empty);
        Assert.Equal((0u, TeamMonitoringDefaultSource.Baseline, AppBaseline),
            (none.ConfigVersion, none.DefaultSource, string.Join(";", none.Cells.Select(Cell))));

        var tenant = await seedTenant();
        var main = await SeedBrandAsync(cs, tenant, "主品牌", follows: true, locale: "zh-CN", created: "2026-04-05");
        await SeedTargetAsync(cs, tenant, main, "cloro", "gemini", "US", "en-US", enabled: false);
        await SeedTargetAsync(cs, tenant, main, "domestic_collector", "doubao", "CN", "zh-CN", enabled: true);
        var other = await SeedBrandAsync(cs, tenant, "其他", follows: false, locale: "zh-CN", created: "2026-04-06");
        await SeedTargetAsync(cs, tenant, other, "cloro", "copilot", "US", "en-US", enabled: true);
        var store = OpenStore(cs, tenant);

        // Only disabled and web rows on the main brand: the baseline, even though another brand has cells.
        var config = await store.GetTeamMonitoringConfigAsync(tenant);
        Assert.Equal((0u, TeamMonitoringDefaultSource.Baseline, (Guid?)null, (string?)null, AppBaseline),
            (config.ConfigVersion, config.DefaultSource, config.MainBrandSiteId, config.MainBrandDisplayName, string.Join(";", config.Cells.Select(Cell))));
        // First monitoring materializes exactly the baseline the view shows (App surface CN / zh-CN / app); follow-default writes it.
        var first = await store.MaterializeTeamDefaultAsync(tenant, main);
        Assert.Equal(AvailableApps.Select(a => a with { Frequency = MonitoringFrequency.Daily, AnswerMode = AnswerMode.Fast }), first!);
        var targets = await store.GetSiteTargetsAsync(tenant, other);
        targets = await store.FollowTeamDefaultAsync(tenant, other, new FollowTeamDefaultRequest(targets.ConfigVersion));
        Assert.Equal(AppBaseline.Split(';').Order(StringComparer.Ordinal), EnabledMonitoringCells(targets));

        // A main brand with App targets only: main_brand for a tenant the App channel is open for, the baseline for a closed one.
        targets = await store.GetSiteTargetsAsync(tenant, main);
        await store.PutSiteTargetsAsync(tenant, main, new SiteTargetsWrite(targets.ConfigVersion, [App("kimi")], SiteTargetsScope.Monitoring));
        config = await store.GetTeamMonitoringConfigAsync(tenant);
        Assert.Equal((TeamMonitoringDefaultSource.MainBrand, "app_collector|kimi|fast|weekly"),
            (config.DefaultSource, string.Join(";", config.Cells.Select(Cell))));
        var closed = new ManagementStore(new MySqlDatabase(cs));
        config = await closed.GetTeamMonitoringConfigAsync(tenant);
        Assert.Equal((TeamMonitoringDefaultSource.Baseline, ""), (config.DefaultSource, string.Join(";", config.Cells.Select(Cell))));
        // other follows now and (for a closed tenant) has no enabled API target: the empty baseline is all there is to materialize.
        Assert.Empty((await closed.MaterializeTeamDefaultAsync(tenant, other))!);
    });
}
