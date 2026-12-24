namespace Jogeoai.Domain;

/// <summary>
/// 国内平台目标的固定定义（Trellis 12-23-domestic-channel-unify）。每个国内平台只有一个目标，不区分采集渠道：
/// 生成任务时按主备设置（<see cref="PlatformRouteRules"/>）决定由 App 还是网页端采集，检测与任务写实际渠道的 Provider。
/// 平台代码、国家与语言同 <see cref="AppChannelDefinition"/>；只有快速回答，10 积分一次。
/// </summary>
public static class DomesticPlatformDefinition
{
    /// <summary>国内平台目标的 Provider 标识，写入 site_targets 与 run_engines 的 provider 列。</summary>
    public const string Provider = "domestic_platform";

    /// <summary>国内平台目标的采集模式（目标键的一段），写入 site_targets 与 run_engines 的 capture_mode 列。</summary>
    public const string CaptureMode = "platform";

    /// <summary>国内平台目标固定的两位 ISO 国家代码。</summary>
    public const string Country = AppChannelDefinition.Country;

    /// <summary>国内平台目标固定的 BCP-47 区域语言。</summary>
    public const string Locale = AppChannelDefinition.Locale;

    /// <summary>全部国内平台代码（即目标的引擎标识）。</summary>
    public static IReadOnlyList<string> Engines => AppChannelDefinition.Engines;
}
