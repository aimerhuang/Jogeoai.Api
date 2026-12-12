namespace Jogeoai.Domain;

/// <summary>App 渠道已知的一个平台（每个平台只有一个 App 目标）。</summary>
/// <param name="Code">平台代码（小写），同时是 App 目标的引擎标识与 collector_platforms.code。</param>
/// <param name="DisplayName">面向用户的平台显示名。</param>
public sealed record AppChannelPlatform(string Code, string DisplayName);

/// <summary>
/// App 采集渠道的静态定义：由自研安卓模拟器采集器在手机 App 里提问得到的回答。
/// 它与 <see cref="AnswerProviderDefinition"/> 并列，<b>不加入</b> <see cref="AnswerProviderDefinition.All"/>：
/// App 目标不进入 API 的 Run、不占每轮 20 个目标的名额、不参与立即采集和手动采集，只由 App 计划（09:11，2次/天 另有 21:11 的
/// App 晚间计划）按各目标的采集频率展开。
/// 平台是否可用（入口是否启用、不可用原因）来自数据库的 consumer_app 入口，不在这里。
/// </summary>
public static class AppChannelDefinition
{
    /// <summary>App 目标的 Provider 标识，写入 site_targets / run_engines / visibility_checks 的 provider 列。</summary>
    public const string Provider = "app_collector";

    /// <summary>App 渠道面向用户的显示名（错误信息中代替 Provider 标识）。</summary>
    public const string DisplayName = "App 采集";

    /// <summary>手动采集、立即采集、采集预览中显式指定 App 目标时返回的错误码（400）：App 目标只由 App 采集计划展开。</summary>
    public const string TargetNotAllowedCode = "APP_TARGET_NOT_ALLOWED";

    /// <summary><see cref="TargetNotAllowedCode"/> 的说明文字。</summary>
    public const string TargetNotAllowedMessage = "App 目标只按 App 采集计划定时采集，不支持手动采集、立即采集或采集预览；请从所选目标中移除 App 目标。";

    /// <summary>App 目标、Run 目标与回答三处统一使用的采集模式。</summary>
    public const string CaptureMode = "app";

    /// <summary>证据类别：观察到的 App 界面。</summary>
    public const string EvidenceClass = "observed_surface";

    /// <summary>App 目标固定的两位 ISO 国家代码；品牌的地区不同不改变它。</summary>
    public const string Country = "CN";

    /// <summary>App 目标固定的 BCP-47 区域语言；品牌的语言不同不改变它。</summary>
    public const string Locale = "zh-CN";

    /// <summary>
    /// App 目标的默认回答模式：快速回答。省略回答模式、或未勾选「开启深度思考」的 App 目标都是这个模式，存储时折叠为空值。
    /// 每个 App 平台只有一个目标，目标键不带模式段：勾选深度思考只改变这个目标的回答模式属性，不产生第二个目标。
    /// </summary>
    public const AnswerMode DefaultAnswerMode = AnswerMode.Fast;

    /// <summary>
    /// 读取时的回退频率：存储的频率缺失或无法解析时（只出现在历史数据上）按 1次/周 处理，与 App 渠道首期的固定频率一致。
    /// App 目标可以使用全部五档频率（<see cref="SupportsFrequency"/>），这不是写入时的固定值。
    /// </summary>
    public const MonitoringFrequency DefaultFrequency = MonitoringFrequency.Weekly;

    /// <summary>Collector 一侧（collector_platform_entries / collector_tasks 的 channel 列与内部协议）的渠道值，与 <see cref="CaptureMode"/> 固定一一对应。</summary>
    public const string CollectorChannel = "consumer_app";

    /// <summary>
    /// App 渠道已知的平台，按配置矩阵的展示顺序排列。文心一言（ernie）是已知平台，但其 App 的聊天内容读不到，
    /// 入口种子即为停用；可用性以数据库为准，不由本列表决定。
    /// </summary>
    public static IReadOnlyList<AppChannelPlatform> Platforms { get; } =
    [
        new("doubao", "豆包"),
        new("deepseek", "DeepSeek"),
        new("tencent_yuanbao", "腾讯元宝"),
        new("qwen", "千问"),
        new("kimi", "Kimi"),
        new("zhipu_qingyan", "智谱清言"),
        new("ernie", "文心一言"),
    ];

    /// <summary>App 渠道已知的平台代码（即 App 目标的引擎标识），顺序同 <see cref="Platforms"/>。</summary>
    public static IReadOnlyList<string> Engines { get; } = Platforms.Select(platform => platform.Code).ToArray();

    /// <summary>
    /// App 渠道本身支持的回答模式：快速回答与深度思考。这是渠道的能力上限；某个平台当前是否提供深度思考由运营按平台打开的开关决定
    /// （collector_app_platform_states.answer_mode_control，迁移 075），目录里每个平台的 supportedAnswerModes 以开关为准：
    /// 开关关闭的平台只有快速回答（见 <see cref="FastOnlyAnswerModes"/>）。
    /// </summary>
    public static IReadOnlyList<AnswerMode> SupportedAnswerModes { get; } = [AnswerMode.Fast, AnswerMode.Deep];

    /// <summary>平台开关关闭（或迁移 075 未执行）时，该平台的 App 目标可选的回答模式：只有快速回答。</summary>
    public static IReadOnlyList<AnswerMode> FastOnlyAnswerModes { get; } = [DefaultAnswerMode];

    /// <summary>按平台代码查找平台（忽略首尾空白与大小写）；不是已知平台时返回空值。</summary>
    /// <param name="engine">平台代码（引擎标识）。</param>
    public static AppChannelPlatform? TryGetPlatform(string? engine)
    {
        var normalized = engine?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        foreach (var platform in Platforms)
            if (string.Equals(platform.Code, normalized, StringComparison.OrdinalIgnoreCase)) return platform;
        return null;
    }

    /// <summary>引擎标识是否为 App 渠道已知的平台（忽略首尾空白与大小写）；只表示“认识这个平台”，不表示它当前可用。</summary>
    /// <param name="engine">平台代码（引擎标识）。</param>
    public static bool SupportsEngine(string? engine) => TryGetPlatform(engine) is not null;

    /// <summary>
    /// App 渠道是否认识指定回答模式（快速回答、深度思考）。这是不看数据库的纯函数判断：某个平台当前能否<b>新开启</b>深度思考，
    /// 还要看该平台的开关，由带目录的校验决定（保存时开关关闭返回 400 ANSWER_MODE_UNSUPPORTED）。
    /// </summary>
    /// <param name="mode">回答模式。</param>
    public static bool SupportsAnswerMode(AnswerMode mode) => mode is AnswerMode.Fast or AnswerMode.Deep;

    /// <summary>
    /// App 目标是否接受指定采集频率：全部五档（2次/天、1次/天、每2天1次、每3天1次、1次/周）都接受，未定义的取值不接受。
    /// App 周期随频率变化：2次/天为半天（09:11 与 21:11），其余为 1 / 2 / 3 / 7 天（09:11）。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    public static bool SupportsFrequency(MonitoringFrequency frequency) => MonitoringFrequencyRules.All.Contains(frequency);

    /// <summary>平台的 App 入口代码 <c>&lt;platform&gt;.consumer_app</c>（collector_platform_entries.entry_code）。</summary>
    /// <param name="platform">平台代码（忽略首尾空白与大小写）。</param>
    /// <exception cref="ArgumentException">不是 App 渠道已知的平台。</exception>
    public static string EntryCode(string platform)
    {
        var known = TryGetPlatform(platform)
            ?? throw new ArgumentException($"未知的 App 平台：{platform}", nameof(platform));
        return $"{known.Code}.{CollectorChannel}";
    }
}

/// <summary>
/// App 采集的积分单价：快速回答与每日监控相同（<see cref="PromptMonitoringPricing.UnitPrice"/>），深度思考每次加收
/// <see cref="DeepThinkingSurcharge"/>。按检测的回答模式计价，预留、结算、释放与预估都用这一个函数。
/// </summary>
public static class AppChannelPricing
{
    /// <summary>App 目标开启深度思考后，每次采集在基础单价之上加收的积分。</summary>
    public const decimal DeepThinkingSurcharge = 5m;

    /// <summary>App 一次采集的积分单价：快速回答 10，深度思考 15。</summary>
    /// <param name="mode">该次采集（检测）的回答模式。</param>
    public static decimal UnitPrice(AnswerMode mode)
        => PromptMonitoringPricing.UnitPrice + (mode == AnswerMode.Deep ? DeepThinkingSurcharge : 0m);

    /// <summary>
    /// 按存储的模式字符串取 App 一次采集的积分单价：<c>deep</c>（忽略首尾空白与大小写）为深度思考的单价，
    /// 空值、<c>fast</c> 或无法识别的取值按快速回答计。
    /// </summary>
    /// <param name="storedMode">visibility_checks.answer_mode 或 site_targets.answer_mode 的取值。</param>
    public static decimal UnitPrice(string? storedMode)
        => UnitPrice(AnswerModeRules.TryParse(storedMode, out var mode) ? mode : AppChannelDefinition.DefaultAnswerMode);

    /// <summary>
    /// 一批 App 检测的预计积分：快速回答的部分与 <see cref="PromptMonitoringPricing.Estimate(long)"/> 完全相同（没有深度思考的检测时
    /// 结果逐位相同），深度思考的检测每次按 <see cref="UnitPrice(AnswerMode)"/> 计。补采与覆盖视图的预估用它。
    /// </summary>
    /// <param name="fastChecks">按快速回答采集的检测数。</param>
    /// <param name="deepChecks">按深度思考采集的检测数。</param>
    public static decimal Estimate(long fastChecks, long deepChecks)
        => deepChecks <= 0 ? PromptMonitoringPricing.Estimate(fastChecks)
            : PromptMonitoringPricing.Estimate(fastChecks) + deepChecks * UnitPrice(AnswerMode.Deep);
}
