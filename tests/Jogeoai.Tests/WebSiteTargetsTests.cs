using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 网页端目标（web_collector，Trellis 12-21-web-channel-monitoring-api）的纯函数部分（不访问数据库）：保存校验与规范化、只有快速回答、
/// 不占 20 个目标名额、目录行与站点目标回显、团队单元格与系统基线、提问平台范围上限、后台品牌目录的监控状态表达式。
/// </summary>
public sealed class WebSiteTargetsTests
{
    private static SiteTargetWrite Web(string engine = "deepseek", bool enabled = true, AnswerMode? mode = null,
        MonitoringFrequency frequency = MonitoringFrequency.Daily, string capture = "consumer_web", string country = "CN", string locale = "zh-CN")
        => new("web_collector", engine, capture, country, locale, enabled, mode, frequency);

    private static SiteTargetWrite App(string engine) => new("app_collector", engine, "app", "CN", "zh-CN", true, null, MonitoringFrequency.Daily);

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    // 20 distinct enabled API targets (Cloro engines in several regions).
    private static SiteTargetWrite[] ApiTargets(int count)
        => (from region in new[] { ("US", "en-US"), ("GB", "en-GB"), ("DE", "de-DE"), ("JP", "ja-JP"), ("FR", "fr-FR"), ("CA", "en-CA") }
            from engine in AnswerProviderDefinition.Cloro.Engines
            select new SiteTargetWrite("cloro", engine, "scraped", region.Item1, region.Item2)).Take(count).ToArray();

    // Every distinct API team cell (provider × engine × supported mode × device).
    private static TeamMonitoringCellWrite[] ApiCells()
        => AnswerProviderDefinition.All.SelectMany(d => d.Engines.SelectMany(e => d.SupportedAnswerModes.SelectMany(m =>
                CloroDeviceRules.SupportsAndroid(d.Provider, e) ? new[] { new TeamMonitoringCellWrite(d.Provider, e, m), new TeamMonitoringCellWrite(d.Provider, e, m, Device: "android") }
                    : [new TeamMonitoringCellWrite(d.Provider, e, m)])))
            .Take(MonitoringMatrix.MaxTargets).ToArray();

    private static ManagementStore.NormalizedTeamCell ApiCell(string engine = "chatgpt") => new("cloro", engine, null, AnswerMode.Fast, MonitoringFrequency.Daily);

    private static IReadOnlyList<CollectionTargetView> WebCatalog(params string[] unavailable)
        => WebChannelDefinition.Engines.Select(engine => ManagementStore.WebCatalogRow(engine,
            new ManagementStore.AppEntryState(!unavailable.Contains(engine), unavailable.Contains(engine) ? "WEB_LOGIN_LOST" : null))).ToArray();

    [Fact]
    public void AWebTargetIsNormalizedToItsFixedSurfaceAndKeyAndTakesNoneOfTheTwentyTargets()
    {
        foreach (var engine in WebChannelDefinition.Engines)
        {
            var normalized = ManagementStore.NormalizeTarget(Web(engine));
            Assert.Equal(new SiteTargetWrite("web_collector", engine, "consumer_web", "CN", "zh-CN", true, null, MonitoringFrequency.Daily), normalized.Write);
            Assert.Null(normalized.StoredMode);
            Assert.Equal(CollectionIdentity.WebTargetKey(engine), normalized.Key);
            Assert.Equal(ManagementStore.MonitoringTargetKey("web_collector", engine, "consumer_web", "CN", "zh-CN"), normalized.Key);
            Assert.Equal((true, false, false, true), (normalized.Web, normalized.App, normalized.Eligible, normalized.PlatformChannel));
        }
        Assert.Contains("ernie", WebChannelDefinition.Engines);
        // Loose casing and an explicit fast fold to the canonical form; the key differs from App, legacy web and API keys.
        var loose = ManagementStore.NormalizeTarget(new SiteTargetWrite(" Web_Collector ", " DeepSeek ", " CONSUMER_WEB ", "cn", "zh-cn", false,
            AnswerMode.Fast, MonitoringFrequency.Weekly));
        Assert.Equal(new SiteTargetWrite("web_collector", "deepseek", "consumer_web", "CN", "zh-CN", false, null, MonitoringFrequency.Weekly), loose.Write);
        Assert.NotEqual(CollectionIdentity.AppTargetKey("deepseek"), loose.Key);
        Assert.NotEqual(ManagementStore.NormalizeTarget(new SiteTargetWrite("domestic_collector", "deepseek", "consumer_web", "CN", "zh-CN")).Key, loose.Key);
        Assert.NotEqual(ManagementStore.NormalizeTarget(new SiteTargetWrite("deepseek_api", "deepseek", "api", "CN", "zh-CN")).Key, loose.Key);
        // The key matches the monitoring identity of the same target (plans, run expansion and prompt scopes).
        Assert.Equal(CollectionIdentity.TargetKey(new CloroVisibilityTarget("web_collector", "deepseek", "en-US", "US", "{}", "deep")), loose.Key);
    }

    [Fact]
    public void AWebTargetRefusesDeepThinkingAndAnyOtherSurface()
    {
        Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400),
            Code(Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(Web(mode: AnswerMode.Deep)))));
        Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400),
            Code(Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(Web("ernie", enabled: false, mode: AnswerMode.Deep)))));
        foreach (var bad in new[] { Web("chatgpt"), Web(capture: "scraped"), Web(country: "US"), Web(locale: "en-US") })
            Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(bad))));
        Assert.Equal((MonitoringFrequencyRules.FrequencyInvalid, 400),
            Code(Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(Web(frequency: (MonitoringFrequency)99)))));
    }

    [Fact]
    public void ARequestCarriesWebTargetsOnTopOfTheTwentyTargetsAndScopeMonitoringAcceptsThem()
    {
        var api = ApiTargets(MonitoringMatrix.MaxTargets);
        Assert.Equal(MonitoringMatrix.MaxTargets, api.Length);
        var webs = WebChannelDefinition.Engines.Select(engine => Web(engine)).ToArray();
        var apps = AppChannelDefinition.Engines.Select(App).ToArray();
        var normalized = ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, [.. api, .. apps, .. webs], SiteTargetsScope.Monitoring));
        Assert.Equal(WebChannelDefinition.Engines.Count, normalized.Count(t => t.Web));
        // Only web targets: valid for both scopes.
        Assert.All(ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, [Web("ernie")], SiteTargetsScope.Monitoring)), t => Assert.True(t.Web));
        // One web target per platform: an omitted and an explicit fast are the same target.
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, [Web("qwen"), Web("qwen", mode: AnswerMode.Fast)])))));
        // More web targets than platforms is refused like App.
        Assert.Equal(("INVALID_TARGETS", 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, [.. webs, Web("deepseek", enabled: false)])))));
        // The legacy desktop web collector is still refused by scope=monitoring.
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, [new SiteTargetWrite("domestic_collector", "doubao", "consumer_web", "CN", "zh-CN")],
                SiteTargetsScope.Monitoring)))));
    }

    [Fact]
    public void WebCatalogRowsAreFastOnlyAndFollowTheWebEntry()
    {
        var catalog = WebCatalog("kimi");
        var deepseek = catalog.Single(c => c.Engine == "deepseek");
        Assert.Equal(("web_collector", "DeepSeek", "consumer_web", "CN", "zh-CN", true, "available", true, CollectionChannel.Web),
            (deepseek.Provider, deepseek.DisplayName, deepseek.CaptureMode, deepseek.Country, deepseek.Locale, deepseek.Enabled,
                deepseek.Availability, deepseek.MonitoringEligible, deepseek.Channel!.Value));
        Assert.Equal([AnswerMode.Fast], deepseek.SupportedAnswerModes);
        Assert.Equal(AnswerMode.Fast, deepseek.DefaultAnswerMode);
        Assert.Null(deepseek.DeepThinkingExtraCredits);
        Assert.Null(deepseek.FixedFrequency);
        Assert.Equal(CollectionIdentity.WebTargetKey("deepseek"), deepseek.TargetKey);
        // Display names come from the model catalog (ERNIE included), never from collector_platforms.
        Assert.Equal("文心一言", catalog.Single(c => c.Engine == "ernie").DisplayName);
        Assert.Equal(ModelCatalog.TryGet("qwen")!.DisplayName, catalog.Single(c => c.Engine == "qwen").DisplayName);
        var kimi = catalog.Single(c => c.Engine == "kimi");
        Assert.Equal((false, "unavailable", "WEB_LOGIN_LOST"), (kimi.Enabled, kimi.Availability, kimi.UnavailableReason?.Code));
        // WithChannel on a catalog row keeps it.
        Assert.Equal(deepseek, ManagementStore.WithChannel(deepseek));
    }

    [Fact]
    public void StoredWebRowsEchoTheWebEntryAndAreMonitoringEligible()
    {
        static CollectionTargetView Stored(string engine, bool enabled) => new(Guid.NewGuid(), "web_collector", engine, engine, "consumer_web",
            "observed_surface", "CN", "zh-CN", enabled, enabled ? "available" : "disabled", "supported", "conditional", "unknown",
            CollectionIdentity.WebTargetKey(engine), false, [AnswerMode.Fast], AnswerMode.Fast, AnswerMode.Fast, MonitoringFrequency.Daily);
        var entries = new Dictionary<string, ManagementStore.AppEntryState>
        {
            ["deepseek"] = new(true, null),
            ["ernie"] = new(false, "WEB_LOGIN_LOST"),
        };
        var usable = ManagementStore.WithChannel(Stored("deepseek", true), webEntries: entries);
        Assert.Equal(("DeepSeek", "available", true, CollectionChannel.Web, "conditional"),
            (usable.DisplayName, usable.Availability, usable.MonitoringEligible, usable.Channel!.Value, usable.SearchQueryCapability));
        Assert.Null(usable.UnavailableReason);
        Assert.Equal([AnswerMode.Fast], usable.SupportedAnswerModes);
        var blocked = ManagementStore.WithChannel(Stored("ernie", true), webEntries: entries);
        Assert.Equal(("文心一言", "unavailable", "WEB_LOGIN_LOST"), (blocked.DisplayName, blocked.Availability, blocked.UnavailableReason?.Code));
        // A disabled row keeps "disabled"; an unknown entry state (no entries read) is unavailable without a reason.
        Assert.Equal("disabled", ManagementStore.WithChannel(Stored("ernie", false), webEntries: entries).Availability);
        var unknown = ManagementStore.WithChannel(Stored("kimi", true));
        Assert.Equal(("unavailable", true), (unknown.Availability, unknown.MonitoringEligible));
        Assert.Null(unknown.UnavailableReason);
    }

    [Fact]
    public void OnlyNewlyEnablingAnUnavailableWebPlatformIsRefused()
    {
        var catalog = WebCatalog("ernie");
        ManagementStore.EnsureWebTargetsAllowed([("deepseek", true), ("ernie", false)], catalog);
        var refused = Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureWebTargetsAllowed([("ernie", true)], catalog));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(refused));
        Assert.Contains("文心一言", refused.Message, StringComparison.Ordinal);
        // Enabled before this save: kept.
        ManagementStore.EnsureWebTargetsAllowed([("ernie", true)], catalog, new HashSet<string>(["ernie"]));
        Assert.Equal(["ernie"], ManagementStore.UnavailableWebEngines([("ernie", true), ("deepseek", true), ("kimi", false)], catalog));
        // Not in the catalog (web switch closed or 091 missing): refused like any other target outside the catalog.
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.EnsureWebTargetsAllowed([("deepseek", true)], []))));
        // No web target: nothing happens, whatever the catalog.
        ManagementStore.EnsureWebTargetsAllowed([], []);
    }

    [Fact]
    public void TeamWebCellsAreFastOnlyOnePerPlatformAndTakeNoneOfTheTwentyCells()
    {
        var api = ApiCells();
        var webs = WebChannelDefinition.Engines.Select(engine => new TeamMonitoringCellWrite("web_collector", engine, null, MonitoringFrequency.Weekly)).ToArray();
        // Meaningful only when the web cells alone take the request over the limit.
        Assert.True(api.Length + webs.Length > MonitoringMatrix.MaxTargets);
        var cells = ManagementStore.ValidateTeamCells([.. api, .. webs]);
        var web = cells.Where(c => c.Provider == "web_collector").ToArray();
        Assert.Equal(WebChannelDefinition.Engines, web.Select(c => c.Engine));
        Assert.All(web, c => Assert.Equal((null, AnswerMode.Fast, MonitoringFrequency.Weekly), (c.StoredMode, c.Mode, c.Frequency)));
        // Only web cells (only ERNIE) are a valid team default.
        Assert.Single(ManagementStore.ValidateTeamCells([new TeamMonitoringCellWrite("web_collector", "ernie")]));
        Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.ValidateTeamCells([new TeamMonitoringCellWrite("web_collector", "kimi", AnswerMode.Deep)]))));
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(Assert.Throws<CollectorStoreException>(() =>
            ManagementStore.ValidateTeamCells([new TeamMonitoringCellWrite("web_collector", "kimi"), new TeamMonitoringCellWrite("web_collector", "kimi", AnswerMode.Fast)]))));
        // The App and the web cell of one platform are two cells.
        Assert.Equal(2, ManagementStore.ValidateTeamCells([new TeamMonitoringCellWrite("web_collector", "kimi"), new TeamMonitoringCellWrite("app_collector", "kimi")]).Length);
    }

    [Fact]
    public void HiddenWebCellsDoNotCountTowardTheTwentyCells()
    {
        var visible = Enumerable.Range(0, MonitoringMatrix.MaxTargets).Select(_ => ApiCell()).ToArray();
        var hiddenWeb = ManagementStore.ValidateTeamCells(WebChannelDefinition.Engines.Select(e => new TeamMonitoringCellWrite("web_collector", e)).ToArray());
        Assert.Null(ManagementStore.TeamHiddenLimitError(visible, hiddenWeb));
        Assert.Null(ManagementStore.TeamHiddenLimitError([.. visible, .. hiddenWeb], hiddenWeb));
        // A hidden API cell still counts.
        Assert.NotNull(ManagementStore.TeamHiddenLimitError(visible, [.. hiddenWeb, ApiCell("gemini")]));
    }

    [Fact]
    public void WebCellsMaterializeOnTheFixedSurfaceAndSkipUnavailablePlatformsTheBrandDoesNotHave()
    {
        var cells = ManagementStore.ValidateTeamCells([new TeamMonitoringCellWrite("web_collector", "deepseek", null, MonitoringFrequency.EveryThreeDays),
            new TeamMonitoringCellWrite("web_collector", "ernie")]);
        var all = ManagementStore.MaterializeCells(cells, [], "en-GB", null);
        Assert.Equal([new SiteTargetWrite("web_collector", "deepseek", "consumer_web", "CN", "zh-CN", true, null, MonitoringFrequency.EveryThreeDays),
            new SiteTargetWrite("web_collector", "ernie", "consumer_web", "CN", "zh-CN", true, null, MonitoringFrequency.Daily)], all);
        Assert.All(all.Select(ManagementStore.NormalizeTarget), t => Assert.True(t.Web));
        var catalog = WebCatalog("ernie");
        Assert.Equal(all[..1], ManagementStore.MaterializeCells(cells, [], "en-GB", catalog));
        Assert.Equal(all, ManagementStore.MaterializeCells(cells, [], "en-GB", catalog, enabledWebEngines: new HashSet<string>(["ernie"])));
        // The App list does not keep a web platform (or the other way round).
        Assert.Equal(all[..1], ManagementStore.MaterializeCells(cells, [], "en-GB", catalog, new HashSet<string>(["ernie"])));
    }

    [Fact]
    public void TheBaselineAddsEveryAvailableWebPlatformAfterTheAppPlatforms()
    {
        var cloro = AnswerProviderDefinition.Cloro;
        CollectionTargetView[] catalog =
        [
            .. WebCatalog("kimi"),
            new(null, "cloro", "chatgpt", "chatgpt", "scraped", "observed_surface", "US", "en-US", true, "available", "supported", "conditional",
                "conditional", CollectionIdentity.TargetKey("cloro", "chatgpt", "scraped", "US", "en-US"), true, cloro.SupportedAnswerModes, cloro.DefaultAnswerMode),
            ManagementStore.AppCatalogRow(AppChannelDefinition.Platforms[0], new ManagementStore.AppEntryState(true, null)),
            new(null, "domestic_collector", "doubao", "豆包", "consumer_web", "observed_surface", "CN", "zh-CN", true, "available", "supported",
                "conditional", "unknown", null, false, [AnswerMode.Fast], AnswerMode.Fast),
        ];
        var cells = TeamMonitoringRules.BaselineCells(catalog);
        var expectedWeb = WebChannelDefinition.Engines.Where(e => e != "kimi").Select(e => $"web_collector:{e}");
        Assert.Equal(["cloro:chatgpt", $"app_collector:{AppChannelDefinition.Platforms[0].Code}", .. expectedWeb],
            cells.Select(c => $"{c.Provider}:{c.Engine}"));
        Assert.All(cells, c => Assert.Equal((null, MonitoringFrequency.Daily, (string?)null), (c.AnswerMode, c.Frequency, c.Device)));
        // Only web rows available: the baseline is not empty (a web-only brand can start monitoring).
        Assert.Equal(6, TeamMonitoringRules.BaselineCells(WebCatalog("kimi")).Count);
        // The first-start targets write the fixed web surface.
        var targets = PromptMonitoringDefaults.Targets(catalog, "en-GB");
        Assert.Contains(new SiteTargetWrite("web_collector", "ernie", "consumer_web", "CN", "zh-CN", true, null, MonitoringFrequency.Daily), targets);
        Assert.All(targets.Where(t => t.Provider == "web_collector").Select(ManagementStore.NormalizeTarget), t => Assert.True(t.Web));
        // Catalog order: API providers, then App, then web.
        Assert.True(TeamMonitoringRules.CatalogOrder("app_collector", "ernie", AnswerMode.Fast).CompareTo(
            TeamMonitoringRules.CatalogOrder("web_collector", "doubao", AnswerMode.Fast)) < 0);
        Assert.True(TeamMonitoringRules.CatalogOrder("web_collector", "doubao", AnswerMode.Fast).CompareTo(
            TeamMonitoringRules.CatalogOrder("web_collector", "deepseek", AnswerMode.Fast)) < 0);
    }

    [Fact]
    public void APromptScopeMayAlsoNameOneWebTargetPerPlatform()
    {
        Assert.Equal(MonitoringMatrix.MaxTargets + AppChannelDefinition.Platforms.Count + WebChannelDefinition.Engines.Count,
            PromptMonitoringScale.MaxScopeTargetKeys);
        var web = CollectionIdentity.WebTargetKey("ernie");
        Assert.Equal([web], PromptMonitoringScale.ValidateTargetKeys([web], new HashSet<string>([web])));
        // A web key whose entry is unavailable is optional for the full scope.
        Assert.True(PromptMonitoringScale.IsFullScope(["a", web], new HashSet<string>(["a"]), new HashSet<string>([web])));
    }

    [Fact]
    public void TheBrandDirectoryCountsAWebOnlyBrandAsMonitoring()
    {
        foreach (var scope in new[] { AppTenantScope.Closed, AppTenantScope.AllTenants })
        {
            var sql = AdminSiteDirectoryStore.MonitoringStateSql(scope);
            Assert.Contains("@mon_web", sql, StringComparison.Ordinal);
            // The web plan is the last fallback, after the main plan and the App plan.
            Assert.True(sql.IndexOf("@mon_app", StringComparison.Ordinal) < sql.IndexOf("@mon_web", StringComparison.Ordinal));
        }
        var parameters = new List<(string Name, object? Value)>();
        AdminSiteDirectoryStore.AddMonitoringStateParameters(parameters, AppTenantScope.Closed);
        Assert.Contains(("@mon_web", (object?)PromptMonitoringIdentity.WebScheduleName), parameters);
    }
}
