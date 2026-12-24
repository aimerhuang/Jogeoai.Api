namespace Jogeoai.Domain;

/// <summary>报表按回答实际产生的采集面归类，与调度渠道开关及观测设备独立。</summary>
public static class AnalyticsCollectionScope
{
    /// <summary>对外快照的不透明令牌前缀，让未指定筛选的翻页请求沿用快照范围。口径变化时升级，旧前缀按过期处理。</summary>
    public const string SnapshotTokenPrefix = "v3.";

    /// <summary>客户接口固定的统计范围：同一平台的全部回答合并。</summary>
    public const string All = "all";

    /// <summary>客户接口收到的快照令牌：空白原样返回，其他前缀（发布前生成的快照）返回 409 SNAPSHOT_EXPIRED。</summary>
    /// <param name="token">请求中的快照令牌。</param>
    public static string? RequirePublicSnapshot(string? token)
        => string.IsNullOrWhiteSpace(token) || token.StartsWith(SnapshotTokenPrefix, StringComparison.Ordinal) ? token
            : throw new CollectorStoreException("SNAPSHOT_EXPIRED", "快照已过期，请重新查询。", 409);

    /// <summary>验证并规范化新口径。省略时沿用旧报表默认值。</summary>
    public static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null => null,
        "all" or "app" or "api" or "web" => value.Trim().ToLowerInvariant(),
        _ => throw new CollectorStoreException("INVALID_FILTER", "collectionScope 仅支持 all、app、api、web。", 400)
    };

    /// <summary>确定单条观测渠道。历史采集模式缺失时从已知提供商补足，无法归类时返回 unknown。</summary>
    public static string Classify(string provider, string? captureMode) => captureMode switch
    {
        "app" => "app",
        "api" => "api",
        "scraped" => "web",
        _ when MonitoringProviders.IsApp(provider) => "app",
        _ when provider is "cloro" or "domestic_collector" or WebChannelDefinition.Provider => "web",
        _ when AnswerProviderDefinition.TryGet(provider) is not null => "api",
        _ => "unknown"
    };

    /// <summary>判断观测是否进入当前渠道范围。全部包含无法归类的已接收回答。</summary>
    public static bool Matches(string? scope, string provider, string? captureMode)
        => scope is null or "all" || scope == Classify(provider, captureMode);
}
