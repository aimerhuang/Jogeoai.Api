using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>哪些 Provider 可以参与定时监控：已注册的 API 回答 Provider 与 App 渠道。</summary>
public sealed class MonitoringProvidersTests
{
    [Theory]
    [InlineData("app_collector")]
    [InlineData("APP_COLLECTOR")]
    [InlineData("App_Collector")]
    [InlineData("  app_collector  ")]
    public void AppProviderIsRecognizedIgnoringCaseAndSurroundingWhitespace(string provider)
    {
        Assert.True(MonitoringProviders.IsApp(provider));
        Assert.True(MonitoringProviders.IsEligible(provider));
        // The App channel is deliberately not a registered API answer provider.
        Assert.False(AnswerProviderDefinition.IsRegistered(provider));
        Assert.Null(AnswerProviderDefinition.TryGet(provider));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("app")]
    [InlineData("consumer_app")]
    [InlineData("app_collector_v2")]
    [InlineData("app collector")]
    [InlineData("app-collector")]
    [InlineData("domestic_collector")]
    [InlineData("unknown")]
    public void OtherValuesAreNeitherAppNorEligible(string? provider)
    {
        Assert.False(MonitoringProviders.IsApp(provider));
        Assert.False(MonitoringProviders.IsEligible(provider));
    }

    [Fact]
    public void EveryRegisteredApiProviderIsEligibleAndNotApp()
    {
        Assert.NotEmpty(AnswerProviderDefinition.All);
        foreach (var definition in AnswerProviderDefinition.All)
            foreach (var provider in new[] { definition.Provider, definition.Provider.ToUpperInvariant(), $" {definition.Provider} " })
            {
                Assert.True(MonitoringProviders.IsEligible(provider), provider);
                Assert.False(MonitoringProviders.IsApp(provider), provider);
            }
    }

    // 12-23-domestic-channel-unify, design §2.2 / §14.3: a domestic platform target has no channel of its own, and no channel function may
    // take it for an API target — closing 国内 API would silently stop every platform.
    [Theory]
    [InlineData("domestic_platform")]
    [InlineData(" Domestic_Platform ")]
    public void ADomesticPlatformIsItsOwnKindOfTargetAndNeverReadsAsApi(string provider)
    {
        Assert.True(MonitoringProviders.IsDomesticPlatform(provider));
        Assert.True(MonitoringProviders.IsPlatformChannel(provider));
        Assert.True(MonitoringProviders.IsEligible(provider));
        Assert.False(MonitoringProviders.IsApp(provider));
        Assert.False(MonitoringProviders.IsWeb(provider));
        Assert.False(AnswerProviderDefinition.IsRegistered(provider));
        Assert.Equal(CollectionChannel.Platform, MonitoringProviders.Channel(provider));
        // A target on the platform plan has no channel; the task monitor reads channels from checks (design 9.5, step 8) and refuses to label it.
        Assert.Throws<ArgumentOutOfRangeException>(() => Jogeoai.Application.AdminMonitoringRules.Channel(provider));
        Assert.Null(CollectionChannelRules.SwitchChannel(provider));
        // No combination of closed switches excludes it; a model switched off system-wide does.
        var closed = CollectionExclusion.Create(null, CollectionChannelRules.Switchable);
        Assert.False(closed.IsExcluded("doubao", provider));
        Assert.DoesNotContain(CollectionChannelRules.Switchable.SelectMany(CollectionChannelRules.ProvidersOf), MonitoringProviders.IsDomesticPlatform);
        Assert.True(CollectionExclusion.FromEngines(new HashSet<string> { "doubao" }).IsExcluded("doubao", provider));
        Assert.Equal("unknown", AnalyticsCollectionScope.Classify("domestic_platform", null));
    }

    [Fact]
    public void ADomesticPlatformHasOneTargetKeyWhateverTheRowSays()
    {
        foreach (var engine in DomesticPlatformDefinition.Engines)
        {
            var key = CollectionIdentity.PlatformTargetKey(engine);
            Assert.Equal(CollectionIdentity.TargetKey("domestic_platform", engine, "platform", "CN", "zh-CN"), key);
            foreach (var target in new CloroVisibilityTarget[] { new("domestic_platform", engine, null, null, "{}"), new("domestic_platform", engine, "en-US", "US", "{}", "deep") })
                Assert.Equal(key, CollectionIdentity.TargetKey(target));
            Assert.NotEqual(CollectionIdentity.AppTargetKey(engine), key);
            Assert.NotEqual(CollectionIdentity.WebTargetKey(engine), key);
        }
        Assert.Equal(DomesticPlatformDefinition.Engines.Count, DomesticPlatformDefinition.Engines.Select(CollectionIdentity.PlatformTargetKey).Distinct().Count());
    }

    [Fact]
    public void EligibilityIsExactlyRegisteredOrApp()
    {
        string?[] candidates =
        [
            null, "", " ", "cloro", "Cloro", "doubao_api", "deepseek_api", "packy_qwen", "packy_glm", "packy_kimi", "packy_yuanbao",
            "app_collector", " APP_COLLECTOR ", "domestic_collector", "consumer_web", "app", "x",
        ];
        foreach (var provider in candidates)
            Assert.Equal(AnswerProviderDefinition.IsRegistered(provider) || MonitoringProviders.IsApp(provider),
                MonitoringProviders.IsEligible(provider));
        // Tabs and line breaks around the value are trimmed like spaces (same as AnswerProviderDefinition.TryGet).
        Assert.True(MonitoringProviders.IsApp("\tapp_collector\r\n"));
        Assert.True(AnswerProviderDefinition.IsRegistered("\tcloro\r\n"));
        // Domestic web collection stays out of scheduled monitoring.
        Assert.False(MonitoringProviders.IsEligible("domestic_collector"));
    }
}
