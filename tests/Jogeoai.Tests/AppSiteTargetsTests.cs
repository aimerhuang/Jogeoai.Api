using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Jogeoai.Tests;

/// <summary>
/// 与渠道有关、不随平台级配置改变的规则（无库）：App 渠道的开放名单、渠道由 Provider 推导、任务的回答模式要求。
/// App / 网页端目标的保存、目录与团队单元格用例随按渠道配置一起删除（12-23-domestic-channel-unify design §9.3 / §9.5），平台级规则见 PlatformConfigTests。
/// </summary>
public sealed class AppSiteTargetsTests
{
    // 3.9 A: the switch itself. An empty or missing list is closed for everyone; entries that are not GUIDs are ignored.
    [Fact]
    public void AppChannelIsOpenOnlyForListedTenants()
    {
        var tenant = Guid.NewGuid();
        Assert.Equal("Collector:AppTenantIds", AppChannelOptions.TenantIdsKey);
        Assert.Empty(new AppChannelOptions().AppTenantIds);
        Assert.False(new AppChannelOptions().IsOpen(tenant));
        Assert.False(new AppChannelOptions { AppTenantIds = null! }.IsOpen(tenant));
        Assert.False(new AppChannelOptions { AppTenantIds = ["", "not-a-guid", Guid.NewGuid().ToString()] }.IsOpen(tenant));
        var open = new AppChannelOptions { AppTenantIds = ["not-a-guid", tenant.ToString("N").ToUpperInvariant()] };
        Assert.True(open.IsOpen(tenant));
        Assert.False(open.IsOpen(Guid.NewGuid()));
        Assert.False(new AppChannelOptions { AppTenantIds = [Guid.Empty.ToString()] }.IsOpen(Guid.Empty));

        // Bound the way Program.cs binds it: the same array shape as Collector:ChinaTenantIds; a missing key is an empty list.
        static AppChannelOptions Bind(Dictionary<string, string?> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            return new AppChannelOptions { AppTenantIds = configuration.GetSection(AppChannelOptions.TenantIdsKey).Get<string[]>() ?? [] };
        }
        Assert.True(Bind(new() { ["Collector:AppTenantIds:0"] = Guid.NewGuid().ToString(), ["Collector:AppTenantIds:1"] = tenant.ToString() }).IsOpen(tenant));
        Assert.False(Bind(new() { ["Collector:ChinaTenantIds:0"] = tenant.ToString() }).IsOpen(tenant));
        Assert.False(Bind(new() { ["Collector:AppTenantIds"] = "" }).IsOpen(tenant));
        Assert.False(Bind([]).IsOpen(tenant));
    }

    // The channel comes from the provider, never from the capture mode (domestic web answers are stored as scraped, like Cloro).
    [Fact]
    public void ChannelIsDerivedFromTheProviderOnly()
    {
        foreach (var definition in AnswerProviderDefinition.All)
            Assert.Equal(CollectionChannel.Api, MonitoringProviders.Channel(definition.Provider));
        Assert.Equal(CollectionChannel.Api, MonitoringProviders.Channel(" CLORO "));
        Assert.Equal(CollectionChannel.Web, MonitoringProviders.Channel("domestic_collector"));
        Assert.Equal(CollectionChannel.Web, MonitoringProviders.Channel(" Domestic_Collector "));
        Assert.Equal(CollectionChannel.App, MonitoringProviders.Channel("app_collector"));
        Assert.Equal(CollectionChannel.App, MonitoringProviders.Channel(" APP_COLLECTOR "));

        CollectionTargetView Row(string provider, string capture, Guid? id = null)
            => new(id, provider, "doubao", "豆包", capture, "observed_surface", "CN", "zh-CN", true, "available", "supported", "conditional", "unknown");
        foreach (var capture in new[] { "scraped", "api", "app", "consumer_web" })
        {
            Assert.Equal(CollectionChannel.Web, ManagementStore.WithChannel(Row("domestic_collector", capture)).Channel);
            Assert.Equal(CollectionChannel.Api, ManagementStore.WithChannel(Row("cloro", capture)).Channel);
            Assert.Equal(CollectionChannel.Api, ManagementStore.WithChannel(Row("doubao_api", capture)).Channel);
            Assert.Equal(CollectionChannel.App, ManagementStore.WithChannel(Row("app_collector", capture)).Channel);
            Assert.Equal(CollectionChannel.Platform, ManagementStore.WithChannel(Row("domestic_platform", capture)).Channel);
        }
        // Rows of the other channels only gain the channel: every existing field keeps its value.
        var web = Row("domestic_collector", "consumer_web", Guid.NewGuid());
        Assert.Equal(web with { Channel = CollectionChannel.Web }, ManagementStore.WithChannel(web));
        var api = Row("doubao_api", "api", Guid.NewGuid());
        Assert.Equal(api with { Channel = CollectionChannel.Api }, ManagementStore.WithChannel(api));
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
