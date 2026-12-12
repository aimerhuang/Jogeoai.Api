using System.Text.Json;
using System.Text.Json.Nodes;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>App 目标的深度思考（12-12-app-answer-mode-deep，无库）：规范化、目录行、平台开关校验、团队单元格与任务要求的模式。</summary>
public sealed partial class AppSiteTargetsTests
{
    // The App segment with the answer-mode switch on for the given platforms (every App entry usable).
    private static IReadOnlyList<CollectionTargetView> DeepCatalog(params string[] offered)
        => AppChannelDefinition.Platforms.Select(platform => ManagementStore.AppCatalogRow(platform,
            new ManagementStore.AppEntryState(true, null), offered.Contains(platform.Code))).ToArray();

    private static CollectorStoreException RejectsDeep(IEnumerable<(string Engine, bool Enabled)> deep, IReadOnlyList<CollectionTargetView> catalog,
        bool migrated = true, IReadOnlySet<string>? already = null)
        => Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureAppDeepAllowed(deep, catalog, migrated, already));

    [Fact]
    public void ADeepAppTargetIsTheSameTargetWithTheModeStored()
    {
        var fast = ManagementStore.NormalizeTarget(App("doubao"));
        var deep = ManagementStore.NormalizeTarget(App(" DouBao ", mode: AnswerMode.Deep));
        Assert.Equal(new SiteTargetWrite("app_collector", "doubao", "app", "CN", "zh-CN", true, AnswerMode.Deep, MonitoringFrequency.Weekly), deep.Write);
        Assert.Equal("deep", deep.StoredMode);
        // One target per platform: the key has no mode segment, so deep and fast are the same row.
        Assert.Equal(fast.Key, deep.Key);
        Assert.Equal(CollectionIdentity.AppTargetKey("doubao"), deep.Key);
        Assert.True(deep.App);
        Assert.False(deep.Eligible);
        // An explicit fast is still nothing stored, exactly as before.
        var explicitFast = ManagementStore.NormalizeTarget(App("doubao", mode: AnswerMode.Fast));
        Assert.Equal((fast.Write, (string?)null), (explicitFast.Write, explicitFast.StoredMode));
        Assert.Null(fast.Write.AnswerMode);
        // Fast and deep of one platform in one request are a duplicate, not two targets.
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(RejectsWrite([App("doubao"), App("doubao", mode: AnswerMode.Deep)])));
        // The deep App targets of a request, as the catalog check takes them (API deep targets are not App targets).
        var normalized = ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(1, [App("doubao", mode: AnswerMode.Deep), App("kimi"),
            App("qwen", enabled: false, mode: AnswerMode.Deep), new SiteTargetWrite("deepseek_api", "deepseek", "api", "CN", "zh-CN", true, AnswerMode.Deep)]));
        Assert.Equal([("doubao", true), ("qwen", false)], ManagementStore.DeepAppTargets(normalized));
        Assert.Empty(ManagementStore.DeepAppTargets(ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(1, AvailableApps))));
    }

    [Fact]
    public void CatalogRowsOfferDeepThinkingOnlyWhereThePlatformSwitchIsOn()
    {
        var entry = new ManagementStore.AppEntryState(true, null);
        var doubao = AppChannelDefinition.TryGetPlatform("doubao")!;
        // Switch off (the default, and the only state before 075): the row is the row it always was.
        var off = ManagementStore.AppCatalogRow(doubao, entry);
        Assert.Equal(off, ManagementStore.AppCatalogRow(doubao, entry, false));
        Assert.Equal([AnswerMode.Fast], off.SupportedAnswerModes);
        Assert.Null(off.DeepThinkingExtraCredits);
        var offJson = JsonSerializer.SerializeToNode(off, Api)!.AsObject();
        Assert.False(offJson.ContainsKey("deepThinkingExtraCredits"));
        Assert.Equal("""["fast"]""", offJson["supportedAnswerModes"]!.ToJsonString());

        var on = ManagementStore.AppCatalogRow(doubao, entry, true);
        Assert.Equal(on, ManagementStore.AppCatalogRow(doubao, entry, true));
        Assert.Equal([AnswerMode.Fast, AnswerMode.Deep], on.SupportedAnswerModes);
        Assert.Equal(5m, on.DeepThinkingExtraCredits);
        Assert.Equal(AnswerMode.Fast, on.DefaultAnswerMode);
        var onJson = JsonSerializer.SerializeToNode(on, Api)!.AsObject();
        Assert.Equal(5m, onJson["deepThinkingExtraCredits"]!.GetValue<decimal>());
        Assert.Equal("""["fast","deep"]""", onJson["supportedAnswerModes"]!.ToJsonString());
        // Nothing else differs between the two rows.
        Assert.Equal(off, on with { SupportedAnswerModes = off.SupportedAnswerModes, DeepThinkingExtraCredits = null });
        // An unavailable platform keeps its reason whatever the switch says.
        var blocked = ManagementStore.AppCatalogRow(doubao, new ManagementStore.AppEntryState(false, AppUnavailableReasons.ContentUnreadable), true);
        Assert.Equal(("unavailable", "APP_CONTENT_UNREADABLE", 5m), (blocked.Availability, blocked.UnavailableReason?.Code, blocked.DeepThinkingExtraCredits));
        // Rows of other channels never carry the field.
        Assert.Null(ManagementStore.ApiProviderCatalogRow(AnswerProviderDefinition.TryGet("deepseek_api")!, "deepseek", "available").DeepThinkingExtraCredits);
    }

    [Fact]
    public void SiteTargetAppRowsFollowThePlatformSwitchAndKeepTheirOwnMode()
    {
        CollectionTargetView Stored(string engine, AnswerMode mode)
            => new(Guid.NewGuid(), "app_collector", engine, engine, "app", "observed_surface", "CN", "zh-CN", true, "available",
                "supported", "conditional", "unknown", CollectionIdentity.AppTargetKey(engine), false, [AnswerMode.Fast], AnswerMode.Fast, mode,
                MonitoringFrequency.Daily, null);
        var entries = new Dictionary<string, ManagementStore.AppEntryState> { ["doubao"] = new(true, null), ["kimi"] = new(true, null) };
        var offered = new HashSet<string>(["doubao"]);
        var doubao = Stored("doubao", AnswerMode.Deep);
        var kimi = Stored("kimi", AnswerMode.Deep);
        // No switch data, or a set without the platform: exactly the row as it was read before deep thinking existed.
        Assert.Equal(ManagementStore.WithChannel(kimi, entries), ManagementStore.WithChannel(kimi, entries, offered));
        Assert.Equal(ManagementStore.WithChannel(doubao, entries), ManagementStore.WithChannel(doubao, entries, new HashSet<string>()));
        var closed = ManagementStore.WithChannel(kimi, entries, offered);
        // A target that is already deep on a platform that no longer offers it still reads as deep.
        Assert.Equal((AnswerMode.Deep, (decimal?)null), (closed.AnswerMode!.Value, closed.DeepThinkingExtraCredits));
        Assert.Equal([AnswerMode.Fast], closed.SupportedAnswerModes);
        var open = ManagementStore.WithChannel(doubao, entries, offered);
        Assert.Equal([AnswerMode.Fast, AnswerMode.Deep], open.SupportedAnswerModes);
        Assert.Equal((AnswerMode.Deep, (decimal?)5m), (open.AnswerMode!.Value, open.DeepThinkingExtraCredits));
        // Rows of other channels ignore the set.
        var api = new CollectionTargetView(Guid.NewGuid(), "cloro", "chatgpt", "chatgpt", "scraped", "observed_surface", "US", "en-US", true, "available",
            "supported", "conditional", "conditional");
        Assert.Equal(ManagementStore.WithChannel(api), ManagementStore.WithChannel(api, entries, new HashSet<string>(["chatgpt"])));
    }

    [Fact]
    public void NewDeepThinkingNeedsThePlatformSwitchAndMigration075()
    {
        var catalog = DeepCatalog("doubao");
        // No deep App target: nothing is checked at all, migrated or not.
        ManagementStore.EnsureAppDeepAllowed([], catalog, schemaMigrated: false);
        ManagementStore.EnsureAppDeepAllowed([], []);
        // The platform offers it.
        ManagementStore.EnsureAppDeepAllowed([("doubao", true), ("doubao", false)], catalog);
        Assert.Empty(ManagementStore.DeepUnofferedAppEngines([("doubao", true)], catalog));
        // Newly switching it on where the switch is off: 400 with the platform's name.
        var refused = RejectsDeep([("doubao", true), ("kimi", true)], catalog);
        Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(refused));
        Assert.Equal("Kimi 的 App 采集当前未开放深度思考，不能新开启。", refused.Message);
        Assert.Equal(["kimi", "qwen"], ManagementStore.DeepUnofferedAppEngines([("kimi", true), ("doubao", true), ("qwen", true), ("deepseek", false)], catalog));
        // A deep target that is not enabled is stored as it is; it does not need the switch.
        ManagementStore.EnsureAppDeepAllowed([("kimi", false)], catalog);
        // A target that was already deep (and enabled) before this save is kept; another platform's is not a pass.
        ManagementStore.EnsureAppDeepAllowed([("kimi", true)], catalog, alreadyDeep: new HashSet<string>(["kimi"]));
        Assert.Equal((AnswerModeRules.AnswerModeUnsupported, 400), Code(RejectsDeep([("kimi", true)], catalog, already: new HashSet<string>(["qwen"]))));
        // A platform the catalog does not have is not this check's business (EnsureAppTargetsAllowed refuses it first).
        ManagementStore.EnsureAppDeepAllowed([("kimi", true)], catalog.Where(c => c.Engine != "kimi").ToArray());
        // Before 075 any deep App target is 503, ahead of the 400 and whether it is enabled or not, offered or not, kept or not.
        foreach (var draft in new (string, bool)[][] { [("kimi", true)], [("kimi", false)], [("doubao", true)] })
        {
            var missing = RejectsDeep(draft, catalog, migrated: false, already: new HashSet<string>(["kimi", "doubao"]));
            Assert.Equal(("ANSWER_MODE_SCHEMA_NOT_MIGRATED", 503), Code(missing));
            Assert.Contains("075", missing.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TeamCellsKeepTheAppModeAndStayOneCellPerPlatform()
    {
        var cells = ManagementStore.ValidateTeamCells([
            new("app_collector", "doubao", AnswerMode.Deep, MonitoringFrequency.Weekly), new("app_collector", "kimi", AnswerMode.Fast, MonitoringFrequency.Weekly),
            new("app_collector", "qwen", null, MonitoringFrequency.Daily)]);
        Assert.Equal([("doubao", "deep", AnswerMode.Deep), ("kimi", null, AnswerMode.Fast), ("qwen", null, AnswerMode.Fast)],
            cells.Select(c => (c.Engine, c.StoredMode, c.Mode)));
        Assert.Equal(["app_collector|doubao|deep|weekly", "app_collector|kimi||weekly", "app_collector|qwen||daily"], cells.Select(c => c.Signature));
        // Fast and deep of one platform are the same cell.
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(Assert.Throws<CollectorStoreException>(() => ManagementStore.ValidateTeamCells(
            [new("app_collector", "doubao", AnswerMode.Deep, MonitoringFrequency.Weekly), new("app_collector", "doubao", null, MonitoringFrequency.Weekly)]))));
        // API cells are unchanged: the two modes of one model are still two cells.
        Assert.Equal(2, ManagementStore.ValidateTeamCells([new("deepseek_api", "deepseek", AnswerMode.Fast), new("deepseek_api", "deepseek", AnswerMode.Deep)]).Length);

        // Materialized with the mode. Without a catalog nothing is known about the switches and the cell is handed over as it is.
        SiteTargetWrite Target(string engine, AnswerMode mode, MonitoringFrequency frequency = MonitoringFrequency.Weekly)
            => new("app_collector", engine, "app", "CN", "zh-CN", true, mode, frequency);
        SiteTargetWrite[] asSaved = [Target("doubao", AnswerMode.Deep), Target("kimi", AnswerMode.Fast), Target("qwen", AnswerMode.Fast, MonitoringFrequency.Daily)];
        Assert.Equal(asSaved, ManagementStore.MaterializeCells(cells, [], "zh-CN", null));
        Assert.Equal(asSaved, ManagementStore.MaterializeCells(cells, [], "zh-CN", DeepCatalog("doubao")));
        Assert.Equal("deep", ManagementStore.NormalizeTarget(asSaved[0]).StoredMode);
        // The platform no longer offers deep thinking: a brand that is not deep yet gets it as fast, one that is keeps deep.
        SiteTargetWrite[] downgraded = [Target("doubao", AnswerMode.Fast), asSaved[1], asSaved[2]];
        Assert.Equal(downgraded, ManagementStore.MaterializeCells(cells, [], "zh-CN", DeepCatalog()));
        Assert.Equal(downgraded, ManagementStore.MaterializeCells(cells, [], "zh-CN", DeepCatalog("kimi"), new HashSet<string>(["doubao"]), new HashSet<string>(["kimi"])));
        Assert.Equal(asSaved, ManagementStore.MaterializeCells(cells, [], "zh-CN", DeepCatalog(), null, new HashSet<string>(["doubao"])));

        // Stored rows read back with their mode (team cells store '' for fast, site targets NULL).
        var main = ManagementStore.MainBrandCells([("app_collector", "doubao", "deep", "weekly", null), ("app_collector", "kimi", null, "weekly", null),
            ("app_collector", "qwen", "", "daily", null)], appOpen: true);
        // MainBrandCells returns catalog order (doubao, qwen, kimi); the cells above are in request order.
        Assert.Equal(cells.Select(c => c.Signature).Order(StringComparer.Ordinal), main.Select(c => c.Signature).Order(StringComparer.Ordinal));
        Assert.Equal([("doubao", AnswerMode.Deep), ("qwen", AnswerMode.Fast), ("kimi", AnswerMode.Fast)], main.Select(c => (c.Engine, c.Mode)));
    }

    [Fact]
    public void TheRequiredModeOfATaskFollowsTheTargetAndThePlatformSwitch()
    {
        // design 2.4: deep whatever the switch says (never downgraded); fast only when the platform controls the mode; else none.
        Assert.Equal("deep", AppAnswerModeControl.RequiredMode(AnswerMode.Deep, platformControl: true));
        Assert.Equal("deep", AppAnswerModeControl.RequiredMode(AnswerMode.Deep, platformControl: false));
        Assert.Equal("fast", AppAnswerModeControl.RequiredMode(AnswerMode.Fast, platformControl: true));
        Assert.Null(AppAnswerModeControl.RequiredMode(AnswerMode.Fast, platformControl: false));

        var modes = new AppAnswerModeControl.TaskModes(new HashSet<string>(["doubao", "kimi"]), new HashSet<string>(["doubao", "qwen"]), true);
        Assert.Equal([(AnswerMode.Deep, "deep"), (AnswerMode.Deep, "deep"), (AnswerMode.Fast, "fast"), (AnswerMode.Fast, null)],
            new[] { "doubao", "kimi", "qwen", "deepseek" }.Select(engine => (modes.CheckMode(engine), modes.RequiredMode(engine))));
        // Before 075: fast, no required mode and no new column, for every platform.
        var unmigrated = AppAnswerModeControl.TaskModes.Unmigrated;
        Assert.False(unmigrated.Migrated);
        Assert.All(AppChannelDefinition.Engines, engine => Assert.Equal((AnswerMode.Fast, (string?)null), (unmigrated.CheckMode(engine), unmigrated.RequiredMode(engine))));
    }
}
