using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>团队默认监控配置的纯函数部分（不访问数据库）：单元格校验与错误码、默认模式折叠、签名、物化的地区规则、JSON 形态。</summary>
public sealed class TeamMonitoringConfigTests
{
    private static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static CollectorStoreException Rejects(IReadOnlyList<TeamMonitoringCellWrite>? cells, bool enforce = true)
        => Assert.Throws<CollectorStoreException>(() => ManagementStore.ValidateTeamCells(cells, enforce));

    [Fact]
    public void DefaultModesFoldToEmptyAndNonDefaultModesAreKept()
    {
        var cells = ManagementStore.ValidateTeamCells([
            new("cloro", "ChatGPT"), new(" DeepSeek_API ", "deepseek", AnswerMode.Deep, MonitoringFrequency.EveryThreeDays),
            new("deepseek_api", "deepseek", AnswerMode.Fast), new("doubao_api", "doubao", AnswerMode.Deep), new("doubao_api", "doubao", AnswerMode.Fast)]);
        Assert.Equal(("cloro", "chatgpt", (string?)null, AnswerMode.Fast, MonitoringFrequency.Daily),
            (cells[0].Provider, cells[0].Engine, cells[0].StoredMode, cells[0].Mode, cells[0].Frequency));
        Assert.Equal(("deepseek_api", "deep", AnswerMode.Deep, MonitoringFrequency.EveryThreeDays),
            (cells[1].Provider, cells[1].StoredMode, cells[1].Mode, cells[1].Frequency));
        Assert.Equal(((string?)null, AnswerMode.Fast), (cells[2].StoredMode, cells[2].Mode));
        // Doubao defaults to deep: deep folds, fast is stored.
        Assert.Equal(((string?)null, AnswerMode.Deep), (cells[3].StoredMode, cells[3].Mode));
        Assert.Equal(("fast", AnswerMode.Fast), (cells[4].StoredMode, cells[4].Mode));

        Assert.Equal("cloro|chatgpt||daily", cells[0].Signature);
        Assert.Equal("deepseek_api|deepseek|deep|every_three_days", cells[1].Signature);
        Assert.Equal("doubao_api|doubao|fast|daily", TeamMonitoringRules.Signature("doubao_api", "doubao", "fast", MonitoringFrequency.Daily));
    }

    [Fact]
    public void ErrorMatrixUsesTheSiteTargetCodes()
    {
        Assert.Equal(("MONITORING_TARGETS_REQUIRED", 400), Code(Rejects(null)));
        Assert.Equal(("MONITORING_TARGETS_REQUIRED", 400), Code(Rejects([])));
        Assert.Equal(("MONITORING_TARGETS_REQUIRED", 400), Code(Rejects([], enforce: false)));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Rejects([new("domestic_collector", "doubao")])));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Rejects([new("unknown", "x")])));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), Code(Rejects([new("cloro", "deepseek")])));
        Assert.Equal(("ANSWER_MODE_UNSUPPORTED", 400), Code(Rejects([new("cloro", "chatgpt", AnswerMode.Deep)])));
        Assert.Equal(("ANSWER_MODE_UNSUPPORTED", 400), Code(Rejects([new("packy_yuanbao", "tencent_yuanbao", AnswerMode.Fast)])));
        Assert.Equal(("FREQUENCY_INVALID", 400), Code(Rejects([new("cloro", "chatgpt", null, (MonitoringFrequency)9)])));
        // Omitted and explicit default mode are the same cell; another frequency does not make it distinct.
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(Rejects([new("deepseek_api", "deepseek"), new("deepseek_api", "deepseek", AnswerMode.Fast, MonitoringFrequency.Weekly)])));
        // Fast and deep of one engine are two cells.
        Assert.Equal(2, ManagementStore.ValidateTeamCells([new("deepseek_api", "deepseek"), new("deepseek_api", "deepseek", AnswerMode.Deep)]).Length);

        // More than 20 cells: 400 when saving; the estimate validates the cells themselves (21 cells always repeat one).
        var many = Enumerable.Range(0, 21).Select(_ => new TeamMonitoringCellWrite("cloro", "chatgpt")).ToArray();
        Assert.Equal(("MONITORING_TOO_LARGE", 400), Code(Rejects(many)));
        Assert.Equal(("DUPLICATE_TARGET", 400), Code(Rejects(many, enforce: false)));
        Assert.Equal(("INVALID_TARGETS", 400), Code(Rejects(Enumerable.Range(0, 31).Select(_ => new TeamMonitoringCellWrite("cloro", "chatgpt")).ToArray(), enforce: false)));
    }

    [Fact]
    public void EveryThreeDaysIsAcceptedAndSignedWithItsStorageName()
    {
        var cell = Assert.Single(ManagementStore.ValidateTeamCells([new("deepseek_api", "deepseek", AnswerMode.Deep, MonitoringFrequency.EveryThreeDays)]));
        Assert.Equal(MonitoringFrequency.EveryThreeDays, cell.Frequency);
        Assert.Equal("deepseek_api|deepseek|deep|every_three_days", cell.Signature);
        // Every frequency is a valid team cell frequency for API cells.
        foreach (var frequency in MonitoringFrequencyRules.All)
            Assert.Equal(frequency, Assert.Single(ManagementStore.ValidateTeamCells([new("cloro", "chatgpt", null, frequency)])).Frequency);
    }

    // Unsaved team default = the main brand's enabled cells, normalized like the brand rows of the team view.
    [Fact]
    public void MainBrandCellsAreNormalizedDeduplicatedAndInCatalogOrder()
    {
        (string, string, string?, string, string?)[] rows =
        [
            ("packy_kimi", "kimi", "", "weekly", null),
            ("doubao_api", "doubao", "fast", "daily", null),
            ("doubao_api", "doubao", "", "every_three_days", null),     // default mode (deep) is stored as NULL / empty
            ("cloro", "chatgpt", "", "daily", null),                    // US
            ("cloro", "chatgpt", "", "daily", null),                    // JP: same signature, collapses
            ("cloro", "chatgpt", "", "weekly", null),                   // GB: same model and mode, another frequency → dropped
            ("domestic_collector", "doubao", "", "daily", null),        // not a monitoring provider
            ("retired_provider", "x", "", "daily", null),               // no longer registered
            ("app_collector", "doubao", "", "weekly", null),            // per-channel domestic rows are history
            ("domestic_platform", "doubao", "", "weekly", null),
        ];
        var open = ManagementStore.MainBrandCells(rows);
        Assert.Equal(["cloro|chatgpt||daily", "doubao_api|doubao|fast|daily", "doubao_api|doubao||every_three_days", "packy_kimi|kimi||weekly",
            "domestic_platform|doubao||weekly"], open.Select(c => c.Signature));
        Assert.Equal([AnswerMode.Fast, AnswerMode.Fast, AnswerMode.Deep, AnswerMode.Fast, AnswerMode.Fast], open.Select(c => c.Mode));
        // Nothing usable → empty (the caller falls back to the baseline).
        Assert.Empty(ManagementStore.MainBrandCells([("domestic_collector", "doubao", null, "daily", null), ("app_collector", "kimi", null, "weekly", null),
            ("web_collector", "ernie", null, "daily", null)]));
        // The result is a valid team default: it passes the save validation unchanged and materializes without duplicates.
        var writes = open.Select(c => new TeamMonitoringCellWrite(c.Provider, c.Engine, c.Mode, c.Frequency)).ToArray();
        Assert.Equal(open.Select(c => c.Signature), ManagementStore.ValidateTeamCells(writes).Select(c => c.Signature));
    }

    [Fact]
    public void EveryCatalogCellIsAcceptedAndTheWholeCatalogFitsTheLimit()
    {
        var all = AnswerProviderDefinition.All.SelectMany(d => d.Engines.SelectMany(e => d.SupportedAnswerModes.Select(m => new TeamMonitoringCellWrite(d.Provider, e, m))))
            .ToArray();
        Assert.InRange(all.Length, 1, Jogeoai.Domain.MonitoringMatrix.MaxTargets);
        Assert.Equal(all.Length, ManagementStore.ValidateTeamCells(all).Length);
    }

    private static readonly IReadOnlyList<CollectionTargetView> Catalog =
    [
        new(null, "cloro", "chatgpt", "chatgpt", "scraped", "observed_surface", "US", "en-US", true, "available", "supported", "conditional", "conditional"),
        new(null, "cloro", "gemini", "gemini", "scraped", "observed_surface", "US", "en-US", true, "available", "supported", "conditional", "conditional"),
    ];

    [Fact]
    public void MaterializationKeepsBrandRegionsAndFallsBackToCatalogAndProviderDefaults()
    {
        var cells = ManagementStore.ValidateTeamCells([
            new("cloro", "chatgpt", null, MonitoringFrequency.Weekly), new("cloro", "gemini"),
            new("deepseek_api", "deepseek", AnswerMode.Deep), new("packy_kimi", "kimi")]);
        var existing = new ManagementStore.ExistingTargetRow[]
        {
            // Disabled US row and enabled CN row: the enabled row wins, then country / locale order.
            new("cloro", "chatgpt", "US", "zh-CN", false),
            new("cloro", "chatgpt", "JP", "ja-JP", true),
            new("cloro", "chatgpt", "CN", "zh-CN", true),
            new("cloro", "perplexity", "GB", "en-GB", true),
        };
        var targets = ManagementStore.MaterializeCells(cells, existing, "zh-CN", Catalog);
        Assert.Equal(4, targets.Length);
        Assert.Equal(new SiteTargetWrite("cloro", "chatgpt", "scraped", "CN", "zh-CN", true, AnswerMode.Fast, MonitoringFrequency.Weekly), targets[0]);
        // No existing gemini row: catalog country + brand locale (PromptMonitoringDefaults.Target rule).
        Assert.Equal(new SiteTargetWrite("cloro", "gemini", "scraped", "US", "zh-CN", true, AnswerMode.Fast), targets[1]);
        // Pinned providers always use their fixed surface.
        Assert.Equal(new SiteTargetWrite("deepseek_api", "deepseek", "api", "CN", "zh-CN", true, AnswerMode.Deep), targets[2]);
        Assert.Equal(new SiteTargetWrite("packy_kimi", "kimi", "api", "CN", "zh-CN", true, AnswerMode.Fast), targets[3]);

        // Only disabled rows: the first by country / locale. Every materialized target passes the site-target validation.
        targets = ManagementStore.MaterializeCells(cells[..1], [new("cloro", "chatgpt", "US", "zh-CN", false), new("cloro", "chatgpt", "DE", "de-DE", false)], "en-US", Catalog);
        Assert.Equal(("DE", "de-DE"), (targets[0].Country, targets[0].Locale));
        var normalized = ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(1,
            ManagementStore.MaterializeCells(cells, existing, "zh-CN", Catalog), SiteTargetsScope.Monitoring));
        // The default mode folds to NULL, so a default-mode cell keeps the legacy key.
        Assert.Equal(CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "zh-CN", "CN")), normalized[0].Key);
        Assert.Equal("deep", normalized[2].StoredMode);
    }

    [Fact]
    public void BaselineIsGeneratedFromTheTenantCatalogWithTheFirstMonitoringRule()
    {
        // Trial catalog (no foreign model): the domestic platforms only; paid catalog: foreign and domestic platforms, one cell each (PRD 3.1).
        var trial = ManagementStore.BaselineCells(PromptMonitoringTests.MixedCatalog(foreignModels: false));
        Assert.Equal(["domestic_platform|doubao||daily", "domestic_platform|deepseek||daily", "domestic_platform|kimi||daily"], trial.Select(c => c.Signature));
        var paidCatalog = PromptMonitoringTests.MixedCatalog(foreignModels: true);
        var paid = ManagementStore.BaselineCells(paidCatalog);
        Assert.Equal(["cloro|chatgpt||daily", "cloro|gemini||daily", "cloro|google-ai-mode||daily",
                "domestic_platform|doubao||daily", "domestic_platform|deepseek||daily", "domestic_platform|kimi||daily"],
            paid.Select(c => c.Signature));
        Assert.DoesNotContain(paid, c => c.Provider is "doubao_api" or "deepseek_api" or "domestic_collector");
        Assert.Empty(ManagementStore.BaselineCells([]));
        Assert.Equal(paid.Select(c => (c.Provider, c.Engine, c.Device)),
            TeamMonitoringRules.BaselineCells(paidCatalog).Select(c => (c.Provider, c.Engine, c.Device)));

        // AC-5: without any existing row the baseline materializes exactly as the first monitoring start writes it.
        foreach (var (cells, catalog) in new[] { (trial, PromptMonitoringTests.MixedCatalog(false)), (paid, paidCatalog) })
        {
            var materialized = ManagementStore.MaterializeCells(cells, [], "zh-CN", catalog);
            var first = PromptMonitoringDefaults.Targets(catalog, "zh-CN");
            Assert.Equal(first.Select(t => ManagementStore.NormalizeTarget(t).Key), materialized.Select(t => ManagementStore.NormalizeTarget(t).Key));
            Assert.Equal(first.Select(t => t.Frequency), materialized.Select(t => t.Frequency));
        }
    }

    [Fact]
    public void CatalogOrderFollowsTheProviderRegistry()
    {
        var ordered = new[] { ("packy_kimi", "kimi", AnswerMode.Fast), ("cloro", "gemini", AnswerMode.Fast), ("deepseek_api", "deepseek", AnswerMode.Deep),
                ("deepseek_api", "deepseek", AnswerMode.Fast), ("cloro", "chatgpt", AnswerMode.Fast) }
            .OrderBy(c => TeamMonitoringRules.CatalogOrder(c.Item1, c.Item2, c.Item3)).Select(c => $"{c.Item2}:{c.Item3}").ToArray();
        Assert.Equal(["chatgpt:Fast", "gemini:Fast", "deepseek:Fast", "deepseek:Deep", "kimi:Fast"], ordered);
    }

    [Fact]
    public void WireShapesUseCamelCaseAndStorageEnumNames()
    {
        var write = JsonSerializer.Deserialize<TeamMonitoringPlatformsWrite>(
            """{"expectedVersion":0,"platforms":[{"platformKey":"chatgpt","enabled":true,"frequency":"daily"},{"platformKey":"deepseek","enabled":false,"frequency":"every_three_days"}]}""", Api)!;
        Assert.Equal(0u, write.ExpectedVersion);
        Assert.Equal((true, MonitoringFrequency.Daily), (write.Platforms[0].Enabled, write.Platforms[0].Frequency));
        Assert.Equal((false, MonitoringFrequency.EveryThreeDays), (write.Platforms[1].Enabled, write.Platforms[1].Frequency));

        var view = new TeamMonitoringConfigView(3, true, [new("cloro", "chatgpt", "chatgpt", AnswerMode.Fast, MonitoringFrequency.Weekly)],
            [new(Guid.Empty, "优联", false, true, 12, [])],
            Platforms: [new("chatgpt", "ChatGPT", PlatformGroup.Global, true, true, MonitoringFrequency.Weekly)]);
        var json = JsonSerializer.Serialize(view, Api);
        Assert.Contains("\"configVersion\":3", json);
        Assert.Contains("\"canEdit\":true", json);
        // The platform form only (design §9.5): the stored cells, their provider and answer mode never leave the service.
        Assert.Contains("\"platforms\":[{\"platformKey\":\"chatgpt\",\"displayName\":\"ChatGPT\",\"group\":\"global\",\"available\":true,\"enabled\":true,", json);
        foreach (var name in new[] { "cells", "provider", "answerMode", "device" }) Assert.DoesNotContain($"\"{name}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"frequency\":\"weekly\"", json);
        Assert.Contains("\"followsTeamDefault\":false", json);
        Assert.Contains("\"monitoringStarted\":true", json);
        Assert.Contains("\"targetConfigVersion\":12", json);
        // A saved default: defaultSource = saved, no main brand.
        Assert.Contains("\"defaultSource\":\"saved\"", json);
        Assert.Contains("\"mainBrandSiteId\":null", json);
        Assert.Contains("\"mainBrandDisplayName\":null", json);
        var site = Guid.NewGuid();
        var unsaved = JsonSerializer.Serialize(new TeamMonitoringConfigView(0, false,
            [new("doubao_api", "doubao", "豆包", AnswerMode.Fast, MonitoringFrequency.EveryThreeDays)], [],
            TeamMonitoringDefaultSource.MainBrand, site, "Main brand", [new("doubao", "豆包", PlatformGroup.Domestic, false, true, MonitoringFrequency.EveryThreeDays)]), Api);
        Assert.Contains("\"defaultSource\":\"main_brand\"", unsaved);
        Assert.Contains($"\"mainBrandSiteId\":\"{site}\"", unsaved);
        Assert.Contains("\"mainBrandDisplayName\":\"Main brand\"", unsaved);
        Assert.Contains("\"frequency\":\"every_three_days\"", unsaved);
        Assert.Contains("\"defaultSource\":\"baseline\"",
            JsonSerializer.Serialize(new TeamMonitoringConfigView(0, false, [], [], TeamMonitoringDefaultSource.Baseline), Api));
        Assert.Contains("\"followsTeamDefault\":true", JsonSerializer.Serialize(new SiteTargetsView(1, [], true), Api));
        Assert.Contains("\"followsTeamDefault\":false", JsonSerializer.Serialize(new SiteTargetsView(1, []), Api));
    }

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);
}
