using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>按提问的 AI 平台范围（平台标识 ↔ 目标键，12-23-domestic-channel-unify design §2.2 / §9.5）：校验、保留规则、全选、PATCH 互斥规则与契约默认值（无库）。</summary>
public sealed class PromptTargetScopeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string ChatGpt = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US"));
    private static readonly string Gemini = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "gemini", "en-US", "US"));
    private static readonly string Doubao = CollectionIdentity.PlatformTargetKey("doubao");
    private static readonly string AiMode = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "google-ai-mode", "en-US", "US"));
    private static readonly string AiModeAndroid = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "google-ai-mode", "en-US", "US", Device: "android"));

    // Enabled: ChatGPT, Gemini, Google AI Mode (desktop and mobile rows) and 豆包. Kimi is known but off.
    private static readonly PromptMonitoringScale.PlatformKeyMap Map = new(
        new Dictionary<string, string[]> { ["chatgpt"] = [ChatGpt], ["gemini"] = [Gemini], ["google-ai-mode"] = [AiMode, AiModeAndroid], ["doubao"] = [Doubao] },
        new Dictionary<string, string>
        {
            [ChatGpt] = "chatgpt", [Gemini] = "gemini", [AiMode] = "google-ai-mode", [AiModeAndroid] = "google-ai-mode", [Doubao] = "doubao",
            [CollectionIdentity.AppTargetKey("doubao")] = "doubao", [CollectionIdentity.PlatformTargetKey("kimi")] = "kimi",
        });

    [Fact]
    public void PlatformsAreStoredAsTheKeysOfTheirEnabledRowsAndReadBackAsPlatforms()
    {
        var keys = PromptMonitoringScale.PlatformScope([" Google-AI-Mode ", "doubao"], Map);
        Assert.Equal(new[] { AiMode, AiModeAndroid, Doubao }.Order(StringComparer.Ordinal), keys);
        // Catalog order, one entry per platform; a key of a replaced domestic channel reads as its platform, an unknown one is left out.
        Assert.Equal(["doubao", "google-ai-mode"], Map.PlatformsOf([.. keys, CollectionIdentity.AppTargetKey("doubao"), "unknown"]));
    }

    [Fact]
    public void AStoredPlatformTheBrandTurnedOffIsKeptAndADisabledModelIsKeptEvenWhenOmitted()
    {
        var kimi = CollectionIdentity.PlatformTargetKey("kimi");
        Assert.Equal(new[] { ChatGpt, kimi }.Order(StringComparer.Ordinal), PromptMonitoringScale.PlatformScope(["chatgpt", "kimi"], Map, [kimi]));
        // The page never shows a model disabled system-wide in a scope, so omitting it is not a choice.
        Assert.Equal(new[] { ChatGpt, Gemini }.Order(StringComparer.Ordinal),
            PromptMonitoringScale.PlatformScope(["chatgpt"], Map, [Gemini, Doubao], new HashSet<string>([Gemini])));
        // A closed device hides one key of a platform: with its other key shown the platform can be left out, without it it cannot.
        var closed = new HashSet<string>([AiModeAndroid]);
        Assert.Equal([ChatGpt], PromptMonitoringScale.PlatformScope(["chatgpt"], Map, [AiMode, AiModeAndroid], closed));
        Assert.Equal(new[] { ChatGpt, AiModeAndroid }.Order(StringComparer.Ordinal), PromptMonitoringScale.PlatformScope(["chatgpt"], Map, [AiModeAndroid], closed));
    }

    [Fact]
    public void FullScopeCoversEveryEnabledPlatform()
    {
        Assert.True(PromptMonitoringScale.CoversAll(["doubao", "chatgpt", "gemini", "google-ai-mode"], Map));
        Assert.False(PromptMonitoringScale.CoversAll(["doubao", "chatgpt", "gemini"], Map));
        Assert.False(PromptMonitoringScale.CoversAll([], new(new Dictionary<string, string[]>(), new Dictionary<string, string>())));
    }

    [Fact]
    public void ScopeChangesPairOnlyOneReplacementOfTheSameProviderEngineAndDevice()
    {
        var old = new ManagementStore.ScopeTarget("old", "cloro", "google-ai-mode", null);
        var next = old with { Key = "new" };
        var kept = old with { Key = "kept" };
        var change = Assert.Single(ManagementStore.ScopeTargetChanges([old, kept], [next, kept]));
        Assert.Equal(["old"], change.Removed);
        Assert.Equal(["new"], change.Added);

        Assert.Empty(Assert.Single(ManagementStore.ScopeTargetChanges([old], [])).Added);
        Assert.Empty(Assert.Single(ManagementStore.ScopeTargetChanges([old], [next with { Device = "android" }])).Added);
        var ambiguous = Assert.Single(ManagementStore.ScopeTargetChanges([old, old with { Key = "old2" }], [next, next with { Key = "new2" }]));
        Assert.Equal(2, ambiguous.Removed.Length);
        Assert.Equal(2, ambiguous.Added.Length);
        Assert.Empty(ManagementStore.ScopeTargetChanges([kept], [kept, next]));
    }

    public static TheoryData<string[]> InvalidKeySets()
    {
        var data = new TheoryData<string[]>
        {
            Array.Empty<string>(),              // 空数组在创建时无效（恢复 all 只用于 PATCH）
            new[] { "chatgpt", " ChatGPT " },   // 重复
            new[] { " " },                      // 空白
            new[] { "kimi" },                   // 未启用
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidKeySets))]
    public void InvalidKeySetsAreRejectedWithPromptTargetInvalid(string[] keys)
    {
        var error = Assert.Throws<CollectorStoreException>(() => PromptMonitoringScale.PlatformScope(keys, Map));
        Assert.Equal(("PROMPT_TARGET_INVALID", 400), (error.Code, error.StatusCode));
        // An unknown platform has its own code (design §9.5「写入错误」); a target key is not a platform.
        var unknown = Assert.Throws<CollectorStoreException>(() => PromptMonitoringScale.PlatformScope([ChatGpt], Map));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), (unknown.Code, unknown.StatusCode));
    }

    [Fact]
    public async Task ResetTogetherWithNonEmptyKeysIsRejectedBeforeTouchingTheDatabase()
    {
        // Unreachable server: the mutual-exclusion check must fail first.
        var store = new ManagementStore(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none;Connect Timeout=1"));
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdatePromptAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new PromptPatch(ExpectedVersion: 1, PlatformKeys: ["chatgpt"], ResetTargetScope: true)));
        Assert.Equal(("PROMPT_TARGET_INVALID", 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public void PatchDistinguishesOmittedEmptyAndResetScopes()
    {
        var omitted = JsonSerializer.Deserialize<PromptPatch>("""{"expectedVersion":3,"content":"x"}""", Web)!;
        Assert.Null(omitted.PlatformKeys);
        Assert.Null(omitted.ResetTargetScope);
        var empty = JsonSerializer.Deserialize<PromptPatch>("""{"expectedVersion":3,"platformKeys":[]}""", Web)!;
        Assert.NotNull(empty.PlatformKeys);
        Assert.Empty(empty.PlatformKeys!);
        Assert.True(JsonSerializer.Deserialize<PromptPatch>("""{"expectedVersion":3,"resetTargetScope":true}""", Web)!.ResetTargetScope);
        var write = JsonSerializer.Deserialize<PromptWrite>("""{"content":"q","platformKeys":["gemini"]}""", Web)!;
        Assert.Equal(["gemini"], write.PlatformKeys);
    }

    [Fact]
    public void PromptViewDefaultsToAllWithoutKeysOrSource()
    {
        var view = new PromptView(Guid.NewGuid(), "q", 1, "en-US", true, [], "unbranded", "system", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var json = JsonSerializer.SerializeToElement(view, Web);
        Assert.Equal("all", json.GetProperty("targetScope").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("platformKeys").ValueKind);
        Assert.False(json.TryGetProperty("targetKeys", out _));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("creationSource").ValueKind);
    }

    [Fact]
    public void TargetViewsUseTheSameKeyAsDailyMonitoring()
    {
        // API answer providers use the monitoring key (provider definition capture mode and canonical provider name).
        foreach (var definition in AnswerProviderDefinition.All)
        {
            var engine = definition.Engines[0];
            var row = ManagementStore.ApiProviderCatalogRow(definition, engine, "available");
            Assert.Equal(CollectionIdentity.TargetKey(new CloroVisibilityTarget(definition.Provider, engine, definition.DefaultLocale,
                definition.DefaultCountry)), row.TargetKey);
            Assert.True(row.MonitoringEligible);
            Assert.Equal(row.TargetKey, ManagementStore.MonitoringTargetKey(definition.Provider, engine, definition.CaptureMode,
                definition.DefaultCountry, definition.DefaultLocale));
        }
        // Cloro keys stay byte-identical to the stored site_targets.target_key form.
        Assert.Equal(CollectionIdentity.TargetKey("cloro", "gemini", "scraped", "US", "en-US"),
            ManagementStore.MonitoringTargetKey("cloro", "gemini", "scraped", "US", "en-US"));
        Assert.Equal(CollectionIdentity.TargetKey("domestic_collector", "kimi", "consumer_web", "CN", "zh-CN"),
            ManagementStore.MonitoringTargetKey("domestic_collector", "kimi", "consumer_web", "CN", "zh-CN"));
    }
}
