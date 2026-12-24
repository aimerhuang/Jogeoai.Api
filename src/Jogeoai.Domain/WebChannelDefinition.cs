namespace Jogeoai.Domain;

/// <summary>
/// 网页端渠道（国内大模型网页版，由网页节点 web_node 采集；Trellis 12-21-web-channel-monitoring）的固定定义。
/// 每个国内平台只有一个网页端目标：采集模式、国家、语言固定，只有快速回答，单价与 App 快速回答相同（10 积分/次）。
/// 与旧桌面网页采集（<see cref="MonitoringProviders.DomesticWebProvider"/>，不参与监控）是两个不同的 Provider。
/// </summary>
public static class WebChannelDefinition
{
    /// <summary>网页端目标与检测的 Provider 标识。</summary>
    public const string Provider = "web_collector";

    /// <summary>网页端面向用户的显示名。</summary>
    public const string DisplayName = "网页采集";

    /// <summary>网页端目标的采集模式（目标键的一段，与 collector 一侧的渠道值相同）。</summary>
    public const string CaptureMode = "consumer_web";

    /// <summary>网页端回答入库时的采集方式（与 T4 一致，统计口径归「网页」）。</summary>
    public const string ResultCaptureMode = "scraped";

    /// <summary>证据类别：观察到的网页界面。</summary>
    public const string EvidenceClass = "observed_surface";

    /// <summary>网页端目标固定的两位 ISO 国家代码。</summary>
    public const string Country = "CN";

    /// <summary>网页端目标固定的 BCP-47 区域语言。</summary>
    public const string Locale = "zh-CN";

    /// <summary>collector_tasks / collector_platform_entries 的渠道值。</summary>
    public const string CollectorChannel = "consumer_web";

    /// <summary>collector_tasks.required_web_executor 的值：只由网页节点领取。</summary>
    public const string Executor = "web_node";

    /// <summary>collector_app_bindings.channel 的值。</summary>
    public const string BindingChannel = "web";

    /// <summary>网页端只支持快速回答。</summary>
    public static IReadOnlyList<AnswerMode> SupportedAnswerModes { get; } = [AnswerMode.Fast];

    /// <summary>网页端已知的平台（与 App 渠道同一组国内平台代码，含文心 ernie）；可用性以 consumer_web 入口是否启用为准。</summary>
    public static IReadOnlyList<string> Engines => AppChannelDefinition.Engines;

    /// <summary>引擎是否为网页端已知平台（忽略大小写）。</summary>
    /// <param name="engine">平台代码。</param>
    public static bool IsPlatform(string? engine)
        => engine is not null && Engines.Contains(engine.Trim(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 周期计划、覆盖、截止与补采按它区分的采集范围。<see cref="App"/> 与 <see cref="Web"/> 是任务实际使用的渠道；
/// <see cref="Platform"/> 是国内平台计划（12-23-domestic-channel-unify），不是渠道：它的每条任务按主备设置使用 App 或网页端。
/// </summary>
public enum CycleChannel
{
    /// <summary>手机 App（app_collector，consumer_app）。</summary>
    App,

    /// <summary>网页端（web_collector，consumer_web + web_node）。</summary>
    Web,

    /// <summary>国内平台（domestic_platform）：一个计划，两个渠道的任务互相覆盖。</summary>
    Platform,
}
