namespace Jogeoai.Domain;

/// <summary>
/// 哪些 Provider 可以参与定时监控。已注册的 API 回答 Provider（<see cref="AnswerProviderDefinition.All"/>）走每日监控主计划；
/// App 渠道（<see cref="AppChannelDefinition.Provider"/>）走 App 计划，网页端（<see cref="WebChannelDefinition.Provider"/>）走网页计划（都在每日监控时刻，默认 12:01，可在后台系统设置修改）。
/// 国内平台（<see cref="DomesticPlatformDefinition.Provider"/>，Trellis 12-23-domestic-channel-unify）取代后两者：每个平台一个目标、一个计划，
/// 采集渠道在生成任务时按主备设置决定。旧桌面网页采集（domestic_collector）不参与。
/// </summary>
public static class MonitoringProviders
{
    /// <summary>Provider 是否为 App 渠道（忽略首尾空白与大小写，与 <see cref="AnswerProviderDefinition.TryGet"/> 一致）。</summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsApp(string? provider)
    {
        var normalized = provider?.Trim();
        return !string.IsNullOrEmpty(normalized)
            && string.Equals(normalized, AppChannelDefinition.Provider, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Provider 是否为网页端渠道（web_collector，忽略首尾空白与大小写）。</summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsWeb(string? provider)
    {
        var normalized = provider?.Trim();
        return !string.IsNullOrEmpty(normalized)
            && string.Equals(normalized, WebChannelDefinition.Provider, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Provider 是否为国内平台目标（domestic_platform，忽略首尾空白与大小写）；只用于目标与计划，检测与任务上写的是实际渠道的 Provider。</summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsDomesticPlatform(string? provider)
    {
        var normalized = provider?.Trim();
        return !string.IsNullOrEmpty(normalized)
            && string.Equals(normalized, DomesticPlatformDefinition.Provider, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Provider 是否为按平台启用的目标（国内平台、App 或网页端），即不是经 API Provider 采集的目标。</summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsPlatformChannel(string? provider) => IsDomesticPlatform(provider) || IsApp(provider) || IsWeb(provider);

    /// <summary>Provider 的目标能否参与定时监控：已注册的 API 回答 Provider、国内平台、App 渠道或网页端。</summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsEligible(string? provider) => AnswerProviderDefinition.IsRegistered(provider) || IsPlatformChannel(provider);

    /// <summary>
    /// Provider 的目标是否由每日监控主计划采集：只有国外平台（Cloro）。国内官方接口的目标不再参与客户监控
    /// （Trellis 12-23-domestic-channel-unify），国内平台由国内平台计划采集。
    /// </summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsMainPlan(string? provider) => AnswerProviderDefinition.TryGet(provider) == AnswerProviderDefinition.Cloro;

    /// <summary>
    /// Provider 是否为按渠道区分的旧国内目标：App、网页端、国内官方接口与旧桌面网页。旧配置转换（迁移 094）后这些目标只作历史保留，不能再写入或采集。
    /// </summary>
    /// <param name="provider">Provider 标识。</param>
    public static bool IsLegacyDomestic(string? provider)
        => IsApp(provider) || IsWeb(provider) || AnswerProviderDefinition.IsRegistered(provider) && !IsMainPlan(provider)
            || string.Equals(provider?.Trim(), DomesticWebProvider, StringComparison.OrdinalIgnoreCase);

    /// <summary>自研国内网页采集的 Provider 标识；不参与定时监控。</summary>
    public const string DomesticWebProvider = "domestic_collector";

    /// <summary>
    /// 由 Provider 推导采集渠道（全部接口一致）：domestic_platform 为国内平台（没有固定渠道），app_collector 为 App，
    /// web_collector 与 domestic_collector 为网页，其余（Cloro 与各 API Provider）为 API。
    /// 不能只看采集模式：国内网页回答的采集模式存的是 scraped，与 Cloro 相同。
    /// </summary>
    /// <param name="provider">Provider 标识（忽略首尾空白与大小写）。</param>
    public static CollectionChannel Channel(string? provider)
    {
        if (IsDomesticPlatform(provider)) return CollectionChannel.Platform;
        if (IsApp(provider)) return CollectionChannel.App;
        if (IsWeb(provider)) return CollectionChannel.Web;
        return string.Equals(provider?.Trim(), DomesticWebProvider, StringComparison.OrdinalIgnoreCase)
            ? CollectionChannel.Web
            : CollectionChannel.Api;
    }
}
