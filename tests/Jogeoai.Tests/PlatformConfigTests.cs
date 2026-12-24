using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

namespace Jogeoai.Tests;

/// <summary>
/// 平台级监控配置的纯函数规则（Trellis 12-23-domestic-channel-unify-api，design §2.2 / §9.5）：平台名称（PRD D9）、校验、目录与品牌视图、
/// 国外平台到设备行的展开、暂不可用平台的保存规则、预估合并，以及旧格式请求在任何写入之前返回 409。真实读写见 PlatformConfigSqlTests。
/// </summary>
public sealed class PlatformConfigTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    // 2026-11-09 (Monday) 08:00 Asia/Shanghai: the next round is 12:01 the same day.
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Monday = new(2026, 11, 9);

    private static ManagementStore.PlatformRow Foreign(string engine, bool enabled, MonitoringFrequency frequency = MonitoringFrequency.Daily,
        string? device = null, string country = "US", string locale = "en-US")
        => new("cloro", engine, country, locale, enabled, frequency, Monday, device);

    private static ManagementStore.PlatformRow Domestic(string engine, bool enabled, MonitoringFrequency frequency = MonitoringFrequency.Daily)
        => new("domestic_platform", engine, "CN", "zh-CN", enabled, frequency, Monday);

    // Every model of the catalog; the named ones are not available now.
    private static CollectionPlatformView[] Catalog(params string[] unavailable) => ModelCatalog.All.Select(entry => new CollectionPlatformView(entry.Engine,
        entry.DisplayName, PlatformConfigRules.Group(entry.Engine), !unavailable.Contains(entry.Engine),
        unavailable.Contains(entry.Engine) ? PlatformConfigRules.UnavailableMessage : null, 10m)).ToArray();

    private static ManagementStore.PlatformExpansion Expand(IEnumerable<ManagementStore.PlatformRow> rows, CollectionPlatformView[] catalog,
        CollectionExclusion? exclusion, params SitePlatformWrite[] wanted)
        => ManagementStore.ExpandPlatforms(PlatformConfigRules.Validate(wanted), rows.ToArray(), catalog, exclusion ?? CollectionExclusion.None, "zh-CN");

    private static string[] Rows(ManagementStore.PlatformExpansion expansion)
        => expansion.Rows.Select(row => $"{row.Engine}:{row.Device ?? "desktop"}:{(row.Enabled ? "on" : "off")}:{MonitoringFrequencyRules.ToStorage(row.Frequency)}").ToArray();

    // ---- PRD D9: one name per platform everywhere ----

    [Fact]
    public void EveryCatalogUsesTheSamePlatformNames()
    {
        Assert.Equal(("千问", "文心一言", "腾讯元宝"), (PlatformConfigRules.DisplayName("qwen"), PlatformConfigRules.DisplayName("ernie"),
            PlatformConfigRules.DisplayName("tencent_yuanbao")));
        Assert.All(AppChannelDefinition.Platforms, platform => Assert.Equal(ModelCatalog.TryGet(platform.Code)!.DisplayName, platform.DisplayName));
        Assert.All(PublicRankingDefinition.Platforms.Where(platform => ModelCatalog.TryGet(platform.Engine) is not null),
            platform => Assert.Equal(ModelCatalog.TryGet(platform.Engine)!.DisplayName, platform.DisplayName));
        foreach (var definition in AnswerProviderDefinition.All.Where(definition => definition != AnswerProviderDefinition.Cloro))
            Assert.Equal(ModelCatalog.TryGet(definition.Engines[0])!.DisplayName, ManagementStore.ApiProviderCatalogRow(definition, definition.Engines[0], "available").DisplayName);
        Assert.StartsWith("腾讯元宝", AnswerProviderDefinition.TryGet("packy_yuanbao")!.DisplayName, StringComparison.Ordinal);
    }

    // ---- validation ----

    [Fact]
    public void PlatformsAreNormalizedInCatalogOrderAndBadOnesAreRefused()
    {
        Assert.Equal(["doubao", "chatgpt"], PlatformConfigRules.Validate([new(" ChatGPT "), new("doubao", false)]).Select(platform => platform.PlatformKey));
        foreach (var (platforms, code) in new (SitePlatformWrite[]?, string)[]
        {
            (null, "INVALID_TARGETS"), ([null!], "INVALID_TARGETS"), ([new("app_collector")], "TARGET_NOT_ALLOWED"), ([new("")], "TARGET_NOT_ALLOWED"),
            ([new("kimi"), new("KIMI")], "DUPLICATE_TARGET"), ([new("kimi", true, (MonitoringFrequency)9)], "FREQUENCY_INVALID"),
        })
        {
            var error = Assert.Throws<CollectorStoreException>(() => PlatformConfigRules.Validate(platforms));
            Assert.Equal((code, 400), (error.Code, error.StatusCode));
        }
    }

    // design §9.5: a platform is saved with all three fields. One left out is no "enabled, daily".
    [Fact]
    public void ASavedPlatformNamesItsStateAndFrequency()
    {
        var saved = JsonSerializer.Deserialize<SitePlatformsWrite>("""{"expectedVersion":1,"platforms":[{"platformKey":"doubao","enabled":false,"frequency":"weekly"}]}""", Web)!;
        Assert.Equal(new SitePlatformWrite("doubao", false, MonitoringFrequency.Weekly), Assert.Single(saved.Platforms));
        foreach (var platform in new[] { """{"platformKey":"doubao","frequency":"daily"}""", """{"platformKey":"doubao","enabled":true}""", """{"enabled":true,"frequency":"daily"}""", """{"platformKey":"doubao","enabled":null,"frequency":"daily"}""" })
            foreach (var body in new[] { typeof(SitePlatformsWrite), typeof(TeamMonitoringPlatformsWrite), typeof(PlatformsEstimateRequest), typeof(TeamMonitoringEstimateRequest) })
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize($$"""{"expectedVersion":1,"platforms":[{{platform}}]}""", body, Web));
    }

    // The errors a customer can meet here name no channel (PRD 3.3, design §9.5「写入错误」).
    [Fact]
    public void ErrorTextsNameNoChannel()
    {
        var unavailable = Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureAvailable([new("ernie")], [], Catalog("ernie"), CollectionExclusion.None));
        Assert.Equal((PlatformConfigRules.UnavailableCode, 400), (unavailable.Code, unavailable.StatusCode));
        Assert.Contains("文心一言", unavailable.Message, StringComparison.Ordinal);
        foreach (var error in new[] { unavailable, PlatformConfigRules.FormatChanged(), PlatformConfigRules.ManualRunUnsupported(), new("", PlatformConfigRules.UnavailableMessage, 400) })
            foreach (var word in new[] { "App", "网页端", "官方接口", "渠道", "Cloro" }) Assert.DoesNotContain(word, error.Message, StringComparison.Ordinal);
    }

    // ---- foreign device rows (design §2.2) ----

    [Fact]
    public void AMobileOnlyPlatformIsReadAndSavedWithoutTurningOnTheDesktopRow()
    {
        ManagementStore.PlatformRow[] rows = [Foreign("google-ai-mode", false), Foreign("google-ai-mode", true, MonitoringFrequency.Weekly, "android")];
        var read = Assert.Single(ManagementStore.PlatformViews(Catalog(), rows, CollectionExclusion.None, 1), platform => platform.PlatformKey == "google-ai-mode");
        Assert.Equal((true, MonitoringFrequency.Weekly, 1), (read.Enabled, read.Frequency!.Value, read.ChecksPerPrompt));
        var saved = Expand(rows, Catalog(), null, new SitePlatformWrite("google-ai-mode", true, read.Frequency.Value));
        Assert.Equal(["google-ai-mode:android:on:weekly"], Rows(saved));
        Assert.Empty(saved.Stopped);
        Assert.Empty(saved.Started);
    }

    [Fact]
    public void AStoppedPlatformStopsEveryRowAndComesBackOnTheDesktopRow()
    {
        ManagementStore.PlatformRow[] both = [Foreign("google-ai-mode", true, country: "DE", locale: "de-DE"), Foreign("google-ai-mode", true, device: "android", country: "DE", locale: "de-DE")];
        var stopped = Expand(both, Catalog(), null, new SitePlatformWrite("google-ai-mode", false));
        Assert.Equal(["google-ai-mode"], stopped.Stopped);
        Assert.All(stopped.Rows, row => Assert.False(row.Enabled));
        // Omitting an available platform stops it as well.
        Assert.Equal(["google-ai-mode"], Expand(both, Catalog(), null, new SitePlatformWrite("chatgpt")).Stopped);

        var again = Expand(both.Select(row => row with { Enabled = false }), Catalog(), null, new SitePlatformWrite("google-ai-mode", true, MonitoringFrequency.EveryThreeDays));
        Assert.Equal(["google-ai-mode:desktop:on:every_three_days"], Rows(again));
        // The region and language the brand used before are kept; a platform it never had takes the catalog region and the brand language.
        Assert.Equal(("DE", "de-DE"), (again.Rows[0].Country, again.Rows[0].Locale));
        Assert.Equal(["google-ai-mode"], again.Started);
        var first = Assert.Single(Expand([], Catalog(), null, new SitePlatformWrite("gemini")).Rows);
        Assert.Equal(new SiteTargetWrite("cloro", "gemini", "scraped", "US", "zh-CN"), first);
    }

    [Fact]
    public void RowsOfDifferentFrequencyAreOnlyRewrittenWhenTheFrequencyIsReallyChanged()
    {
        ManagementStore.PlatformRow[] rows = [Foreign("google-ai-mode", true, MonitoringFrequency.Weekly), Foreign("google-ai-mode", true, MonitoringFrequency.Daily, "android")];
        var read = Assert.Single(ManagementStore.PlatformViews(Catalog(), rows, CollectionExclusion.None, 3), platform => platform.Enabled);
        // The higher frequency is shown; checks per prompt are the enabled rows × samples.
        Assert.Equal((MonitoringFrequency.Daily, 6), (read.Frequency!.Value, read.ChecksPerPrompt));
        Assert.Equal(["google-ai-mode:desktop:on:weekly", "google-ai-mode:android:on:daily"], Rows(Expand(rows, Catalog(), null, new SitePlatformWrite("google-ai-mode"))));
        Assert.Equal(["google-ai-mode:desktop:on:weekly", "google-ai-mode:android:on:weekly"],
            Rows(Expand(rows, Catalog(), null, new SitePlatformWrite("google-ai-mode", true, MonitoringFrequency.Weekly))));
    }

    [Fact]
    public void ARowOfAClosedDeviceIsNeitherShownNorTurnedOffByAnUnrelatedSave()
    {
        var closed = CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid]);
        ManagementStore.PlatformRow[] rows = [Foreign("google-ai-mode", false), Foreign("google-ai-mode", true, device: "android"), Foreign("chatgpt", true)];
        Assert.Equal(["chatgpt"], ManagementStore.PlatformViews(Catalog(), rows, closed, 1).Where(platform => platform.Enabled).Select(platform => platform.PlatformKey));
        var saved = Expand(rows, Catalog(), closed, new SitePlatformWrite("chatgpt"), new SitePlatformWrite("google-ai-mode", false));
        Assert.Empty(saved.Stopped);
        Assert.DoesNotContain(saved.Rows, row => row.Device is not null);
        // Stopping a platform that is on goes for the hidden row too: it must not come back with the switch.
        Assert.Equal(["google-ai-mode"], Expand([rows[0] with { Enabled = true }, rows[1]], Catalog(), closed, new SitePlatformWrite("google-ai-mode", false)).Stopped);
    }

    // ---- platforms that are not available now (design §9.5) ----

    [Fact]
    public void AnUnavailablePlatformStaysOnUntilItIsTurnedOffAndIsNeverNewlyEnabled()
    {
        var catalog = Catalog("ernie");
        ManagementStore.PlatformRow[] on = [Domestic("doubao", true), Domestic("ernie", true)];
        // Changing 豆包 while 文心一言 is not available: named or omitted, it stays on.
        var named = Expand(on, catalog, null, new SitePlatformWrite("doubao", true, MonitoringFrequency.Weekly), new SitePlatformWrite("ernie"));
        Assert.Equal(["doubao:desktop:on:weekly", "ernie:desktop:on:daily"], Rows(named));
        var omitted = Expand(on, catalog, null, new SitePlatformWrite("doubao", true, MonitoringFrequency.Weekly));
        Assert.Equal(Rows(named), Rows(omitted));
        Assert.Empty(omitted.Stopped);
        // Its frequency can be changed, and enabled: false turns it off.
        Assert.Equal(["doubao:desktop:on:daily", "ernie:desktop:on:every_three_days"],
            Rows(Expand(on, catalog, null, new SitePlatformWrite("doubao"), new SitePlatformWrite("ernie", true, MonitoringFrequency.EveryThreeDays))));
        Assert.Equal(["ernie"], Expand(on, catalog, null, new SitePlatformWrite("doubao"), new SitePlatformWrite("ernie", false)).Stopped);

        ManagementStore.EnsureAvailable([new("ernie")], on, catalog, CollectionExclusion.None);
        Assert.Throws<CollectorStoreException>(() => ManagementStore.EnsureAvailable([new("ernie")], [Domestic("ernie", false)], catalog, CollectionExclusion.None));
        ManagementStore.EnsureAvailable([new("ernie", false)], [], catalog, CollectionExclusion.None);
    }

    [Fact]
    public void TheViewListsTheWholeCatalogThenEnabledPlatformsOutsideIt()
    {
        var disabled = CollectionExclusion.FromEngines(ModelVisibilityRules.DisabledSet(["gemini", "kimi"]));
        var catalog = Catalog("ernie").Where(platform => !disabled.IsModelDisabled(platform.PlatformKey)).ToArray();
        var views = ManagementStore.PlatformViews(catalog, [Domestic("doubao", true, MonitoringFrequency.EveryThreeDays), Domestic("qwen", false, MonitoringFrequency.Weekly),
            Foreign("gemini", true), Foreign("kimi", false)], disabled, 1);
        Assert.Equal([.. catalog.Select(platform => platform.PlatformKey), "gemini"], views.Select(view => view.PlatformKey));
        var gemini = views[^1];
        Assert.Equal((true, false, "该平台暂不可用"), (gemini.Enabled, gemini.Available, gemini.UnavailableMessage));
        // Never saved: off, without a frequency or an anchor. Saved but off: the stored frequency. An anchor only where the frequency uses one.
        var never = views.Single(view => view.PlatformKey == "deepseek");
        Assert.Equal((false, (MonitoringFrequency?)null, (DateOnly?)null, 1), (never.Enabled, never.Frequency, never.FrequencyAnchor, never.ChecksPerPrompt));
        Assert.Equal((false, MonitoringFrequency.Weekly), (views.Single(view => view.PlatformKey == "qwen").Enabled, views.Single(view => view.PlatformKey == "qwen").Frequency!.Value));
        Assert.Equal(Monday, views.Single(view => view.PlatformKey == "doubao").FrequencyAnchor);
        Assert.Null(gemini.FrequencyAnchor);

        var json = JsonSerializer.SerializeToElement(new SitePlatformsView(3, true, views), Web);
        Assert.Equal(["configVersion", "followsTeamDefault", "platforms"], json.EnumerateObject().Select(member => member.Name));
        Assert.Equal(["platformKey", "displayName", "group", "available", "unavailableMessage", "creditsPerAnswer", "enabled", "frequency", "frequencyAnchor", "checksPerPrompt"],
            json.GetProperty("platforms")[0].EnumerateObject().Select(member => member.Name));
        Assert.Equal(("domestic", "global"), (json.GetProperty("platforms")[0].GetProperty("group").GetString(), json.GetProperty("platforms")[views.Count - 1].GetProperty("group").GetString()));
    }

    // Before the conversion (094) the row catalog has no platform rows: the domestic platforms are listed, and none is available.
    [Fact]
    public void TheCatalogHasOneEntryPerPlatformAndNoDomesticOneIsAvailableBeforeTheConversion()
    {
        var rows = PromptMonitoringTests.MixedCatalog(foreignModels: true);
        var converted = ManagementStore.PlatformCatalog(rows, CollectionExclusion.None);
        Assert.Equal(converted.Select(platform => platform.PlatformKey).Distinct(), converted.Select(platform => platform.PlatformKey));
        Assert.Equal(["doubao", "deepseek", "kimi", "chatgpt", "gemini", "google-ai-mode"], converted.Where(platform => platform.Available).Select(platform => platform.PlatformKey));
        Assert.False(converted.Single(platform => platform.PlatformKey == "ernie").Available);
        var legacy = ManagementStore.PlatformCatalog(rows.Where(row => row.Provider != "domestic_platform").ToArray(), CollectionExclusion.None);
        Assert.Equal(7, legacy.Count(platform => platform.Group == PlatformGroup.Domestic));
        Assert.DoesNotContain(legacy, platform => platform is { Group: PlatformGroup.Domestic, Available: true });
        // A model disabled system-wide is not in the catalog at all.
        Assert.DoesNotContain(ManagementStore.PlatformCatalog(rows, CollectionExclusion.FromEngines(ModelVisibilityRules.DisabledSet(["doubao"]))), platform => platform.PlatformKey == "doubao");
    }

    // ---- the per-channel targets are not writable any more, and the main plan never takes one ----

    [Fact]
    public void PerChannelTargetsAndCellsAreAnOldFormat()
    {
        foreach (var provider in new[] { "app_collector", "web_collector" })
        {
            var target = Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(new SiteTargetWrite(provider, "doubao", "app", "CN", "zh-CN")));
            var cell = Assert.Throws<CollectorStoreException>(() => ManagementStore.ValidateTeamCells([new(provider, "doubao")]));
            Assert.Equal((("CONFIG_FORMAT_CHANGED", 409), ("CONFIG_FORMAT_CHANGED", 409)), ((target.Code, target.StatusCode), (cell.Code, cell.StatusCode)));
        }
        var platform = ManagementStore.NormalizeTarget(new SiteTargetWrite("domestic_platform", "ernie", "platform", "CN", "zh-CN"));
        Assert.Equal((CollectionIdentity.PlatformTargetKey("ernie"), false, true, (string?)null), (platform.Key, platform.Eligible, platform.Domestic, platform.StoredMode));
        Assert.Equal("TARGET_NOT_ALLOWED", Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(
            new SiteTargetWrite("domestic_platform", "doubao", "platform", "CN", "zh-CN", true, AnswerMode.Deep))).Code);

        Assert.All(AnswerProviderDefinition.All, definition => Assert.Equal(definition.Provider == "cloro", MonitoringProviders.IsMainPlan(definition.Provider)));
        Assert.All(AnswerProviderDefinition.All, definition => Assert.Equal(definition.Provider != "cloro", MonitoringProviders.IsLegacyDomestic(definition.Provider)));
        Assert.False(MonitoringProviders.IsMainPlan("domestic_platform") || MonitoringProviders.IsLegacyDomestic("domestic_platform"));
    }

    // ---- the platform-level estimate ----

    private static AppMonitoringEstimate.BrandPrompt Prompt(string[]? scope = null, string? reason = null)
        => new(new MonitoringPromptScope(Guid.NewGuid(), scope), new AppPromptEligibility(reason is null, reason));

    private static PlatformsEstimateView Estimate(AppMonitoringEstimate.BrandPrompt[] prompts, AppMonitoringEstimate.PlatformCell[] domestic,
        SiteTargetWrite[] foreign, Func<string, bool>? available = null, decimal balance = 1000m, long capacity = long.MaxValue)
    {
        available ??= _ => true;
        var normalized = foreign.Select(ManagementStore.NormalizeTarget).ToArray();
        var api = PromptMonitoringScale.EstimateTargets(new(prompts.Select(prompt => prompt.Scope).ToArray(), prompts.Length, [], 1),
            PromptMonitoringScale.ProjectCells(normalized.Where(target => available(target.Write.Engine)).ToArray(), [], Monday), new HashSet<string>(), Now, Shanghai, balance);
        return AppMonitoringEstimate.Combine(api, normalized.GroupBy(target => target.Write.Engine).Select(group => new AppMonitoringEstimate.ForeignPlatform(group.Key,
                PlatformConfigRules.Highest(group.Select(target => target.Write.Frequency))!.Value, group.Select(target => target.Key).ToArray())).ToArray(),
            new(prompts, false), domestic, available, (_, demand) => Math.Min(demand, capacity), Shanghai);
    }

    [Fact]
    public void TheEstimateAddsForeignAndDomesticAndNamesWhatIsLeftOut()
    {
        var chatGpt = new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US");
        var chatKey = ManagementStore.NormalizeTarget(chatGpt).Key;
        var doubao = CollectionIdentity.PlatformTargetKey("doubao");
        AppMonitoringEstimate.BrandPrompt[] prompts =
        [
            Prompt(), Prompt(reason: AppPromptRules.ReasonTooLong), Prompt([chatKey]), Prompt([doubao]), Prompt([chatKey], AppPromptRules.ReasonContainsUrl),
            Prompt(reason: AppPromptRules.ReasonExcludedByOperator),
        ];
        // 豆包 daily, Kimi weekly but not due on Monday (anchored yesterday), ChatGPT daily.
        var view = Estimate(prompts, [new("doubao", MonitoringFrequency.Daily, Monday), new("kimi", MonitoringFrequency.Weekly, Monday.AddDays(-1))], [chatGpt], balance: 50m, capacity: 10);

        // 豆包: the open prompt and its own one; Kimi: the open one; ChatGPT: every prompt but the 豆包-only one (5 × 7 = 35).
        Assert.Equal(["doubao:2:14:4", "kimi:1:1:0", "chatgpt:5:35:0"], view.Platforms.Select(row => $"{row.PlatformKey}:{row.PromptCount}:{row.WeeklyChecks:0}:{row.ExpectedUncollected}"));
        Assert.Equal((6, 50m, 500m), (view.PromptCount, view.WeeklyChecks, view.WeeklyCredits));
        Assert.Equal((7L, 70m, 50m, 20m), (view.NextSlotChecks, view.NextSlotCredits, view.Balance, view.Shortfall));
        Assert.Equal(new DateTimeOffset(2026, 11, 9, 4, 1, 0, TimeSpan.Zero), view.NextSlotAt);
        Assert.Empty(view.Blockers);
        // The prompt that only goes to ChatGPT cannot be asked on a domestic platform either, but it was never meant to be.
        Assert.Equal((2, "EXCLUDED_BY_OPERATOR:1,TOO_LONG:1"), (view.ExcludedPrompts.Total, string.Join(',', view.ExcludedPrompts.ByReason.Select(reason => $"{reason.ReasonCode}:{reason.Count}"))));
        Assert.Equal(3, view.ScopeLimitedPrompts);
    }

    [Fact]
    public void AnUnavailablePlatformCostsNothingAndBlocksNothing()
    {
        var chatGpt = new SiteTargetWrite("cloro", "chatgpt", "scraped", "US", "en-US");
        AppMonitoringEstimate.PlatformCell[] ernie = [new("ernie", MonitoringFrequency.Daily, Monday)];
        var none = Estimate([Prompt()], ernie, [chatGpt], _ => false);
        Assert.Equal(["ernie:False:0:0", "chatgpt:False:0:0"], none.Platforms.Select(row => $"{row.PlatformKey}:{row.Available}:{row.PromptCount}:{row.WeeklyChecks:0}"));
        Assert.Equal((0m, 0L, (DateTimeOffset?)null, 0), (none.WeeklyChecks, none.NextSlotChecks, none.NextSlotAt, none.Blockers.Count));
        // No prompt that may be asked there: 0 as well, not a blocker (design §9.5「阻断码」). Nothing enabled at all is one.
        Assert.Empty(Estimate([Prompt(reason: AppPromptRules.ReasonTooLong)], ernie, []).Blockers);
        var empty = Estimate([Prompt(reason: AppPromptRules.ReasonTooLong)], [], []);
        Assert.Equal(["MONITORING_TARGETS_REQUIRED"], empty.Blockers);
        Assert.Equal((0, 0), (empty.ExcludedPrompts.Total, empty.ScopeLimitedPrompts));
        Assert.Empty(Estimate([Prompt()], ernie, [], engine => engine != "ernie").Blockers);
    }

    // ---- 409 before anything is bound or written ----

    [Theory]
    [InlineData("""{"expectedVersion":1,"targets":[]}""", true)]
    [InlineData("""{"expectedVersion":1,"Targets":[{"provider":"app_collector"}],"platforms":[]}""", true)]
    [InlineData("""{"expectedVersion":1,"platforms":[{"platformKey":"doubao","targets":1}]}""", false)]
    [InlineData("""{"expectedVersion":1,"targets":""", false)]
    [InlineData("""[{"targets":1}]""", false)]
    [InlineData("""{"expectedVersion":1,"targets":[]}""", true, "text/json; charset=utf-8")]
    // A collection schedule names its targets one level down.
    [InlineData("""{"name":"每周对比","Selection":{"promptIds":[],"targets":[]}}""", true, "application/json", "selection.targets")]
    [InlineData("""{"name":"每周对比","targets":[],"selection":{"promptIds":[],"platformKeys":["chatgpt"]}}""", false, "application/json", "selection.targets")]
    [InlineData("""{"enabled":true,"selection":null}""", false, "application/json", "selection.targets")]
    public async Task AnOldFormatBodyIsRefusedBeforeTheAction(string body, bool refused, string contentType = "application/json", string field = "targets")
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = contentType;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var context = new ResourceExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);
        var ran = false;
        await new RejectLegacyConfigAttribute(field).OnResourceExecutionAsync(context, async () =>
        {
            ran = true;
            // The body is still there for the model binding.
            using var reader = new StreamReader(http.Request.Body);
            Assert.Equal(body, await reader.ReadToEndAsync());
            return new ResourceExecutedContext(context, []);
        });
        Assert.Equal(!refused, ran);
        if (!refused) return;
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal((409, "CONFIG_FORMAT_CHANGED"), (result.StatusCode, JsonSerializer.SerializeToElement(result.Value).GetProperty("error").GetProperty("code").GetString()));
    }

    [Theory]
    [InlineData(typeof(ManagementController), nameof(ManagementController.PutTargets), "targets")]
    [InlineData(typeof(ManagementController), nameof(ManagementController.CreatePrompt), "targetKeys")]
    [InlineData(typeof(ManagementController), nameof(ManagementController.PatchPrompt), "targetKeys")]
    [InlineData(typeof(ManagementController), nameof(ManagementController.CreateBatch), "targetKeys")]
    [InlineData(typeof(MonitoringTargetsEstimateController), nameof(MonitoringTargetsEstimateController.Estimate), "targets")]
    [InlineData(typeof(PromptMonitoringController), nameof(PromptMonitoringController.Estimate), "targetKeys")]
    [InlineData(typeof(TeamController), nameof(TeamController.PutMonitoringConfig), "cells")]
    [InlineData(typeof(TeamController), nameof(TeamController.EstimateMonitoringConfig), "cells")]
    public void EveryEndpointThatChangedItsFormatRefusesTheOldOne(Type controller, string action, string field)
        => Assert.Equal([field], controller.GetMethod(action)!.GetCustomAttribute<RejectLegacyConfigAttribute>()!.Fields);

    [Theory]
    [InlineData(nameof(CollectionSchedulesController.Create))]
    [InlineData(nameof(CollectionSchedulesController.Update))]
    public void ACollectionScheduleRefusesTheOldSelection(string action)
        => Assert.Equal(["selection.targets", "selection.promptTargets"], typeof(CollectionSchedulesController).GetMethod(action)!.GetCustomAttribute<RejectLegacyConfigAttribute>()!.Fields);

    [Fact]
    public async Task TheCatalogEndpointAsksForTheCallersTenant()
    {
        var tenant = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new AuthUserView(Guid.NewGuid(), "qa@example.test", "QA", "active", [new(tenant, "QA", "viewer", "active")]), Guid.NewGuid(), "test-only");
        var catalog = new CollectionPlatformCatalogView(Catalog("ernie"));
        var store = StudioFakes.Of<IManagementStore>((method, args) =>
        {
            Assert.Equal((nameof(IManagementStore.GetPlatformCatalogAsync), tenant), (method, (Guid)args![0]!));
            return Task.FromResult(catalog);
        });
        var controller = new ManagementController(store, new TenantContextResolver(new ProductionEnvironment())) { ControllerContext = new() { HttpContext = context } };
        Assert.Same(catalog, Assert.IsType<OkObjectResult>(await controller.TargetCatalog(default)).Value);
    }

    private sealed class ProductionEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
