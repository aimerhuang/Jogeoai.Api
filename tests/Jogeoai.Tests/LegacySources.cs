using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 不带统计范围（CollectionScope 为空）时读取全部来源的取值：客户接口已固定为 all（12-23-domestic-channel-unify design 9.1），
/// 这组取值只供直接调用 Store 的测试继续覆盖内部口径。
/// </summary>
internal static class LegacySources
{
    internal static readonly string[] Providers = AnalyticsQueryStore.DefaultProviders;
    internal static readonly string[] CaptureModes = ["api", "scraped"];
    internal static readonly string[] EvidenceClasses = ["api_response", "observed_surface", "unknown"];
}
