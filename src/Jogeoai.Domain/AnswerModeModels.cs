using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>回答模式：模型以快速回答还是深度思考方式作答。每个 Provider 支持的模式由 <see cref="AnswerProviderDefinition.SupportedAnswerModes"/> 声明。</summary>
public enum AnswerMode
{
    /// <summary>快速回答：关闭或压低思考，直接作答。</summary>
    [JsonStringEnumMemberName("fast")]
    Fast,

    /// <summary>深度思考：开启模型思考后作答。</summary>
    [JsonStringEnumMemberName("deep")]
    Deep,
}

/// <summary>
/// 监控单元格（品牌 × 模型 × 回答模式）的采集频率；时刻按品牌（团队）时区计算。每天只有一轮监控（每日监控时刻，默认 12:01，可在后台系统设置修改），
/// 官方接口与手机 App 目标都支持这三种频率，都在这一轮采集；App 周期即相邻两个到期时隙之间（1 / 3 / 7 天）。
/// 旧取值 twice_daily（1天2次）与 every_other_day（2天1次）已取消，写入时与其他未知取值一样返回 400。
/// 成员的数值保持取消前的编号（1、2 不再定义），按数字提交的旧值不会被解释成别的频率。
/// </summary>
public enum MonitoringFrequency
{
    /// <summary>1天1次（默认）：每天每日监控时刻（默认 12:01，可在后台系统设置修改）一轮。</summary>
    [JsonStringEnumMemberName("daily")]
    Daily = 0,

    /// <summary>3天1次：从锚点日期起每隔两天的每日监控时刻一轮（需要迁移 055）。</summary>
    [JsonStringEnumMemberName("every_three_days")]
    EveryThreeDays = 3,

    /// <summary>1周1次：每周与锚点日期同一星期几的每日监控时刻一轮。</summary>
    [JsonStringEnumMemberName("weekly")]
    Weekly = 4,
}

/// <summary>每日监控时隙的种类（每天只有一轮，两个渠道各一个时隙）。成员的数值保持凌晨 / App 晚间时隙取消前的编号。</summary>
public enum MonitoringSlotKind
{
    /// <summary>主计划时隙：本地每日监控时刻（默认 12:01，可在后台系统设置修改），包含所有到期的官方接口单元格。</summary>
    [JsonStringEnumMemberName("main")]
    Main = 0,

    /// <summary>App 计划时隙：本地每日监控时刻（默认 12:01，可在后台系统设置修改），只包含按各自频率到期的 App 目标（自锚点日起）。</summary>
    [JsonStringEnumMemberName("app")]
    App = 2,
}

/// <summary>回答模式的存储字符串、解析与目标规范化规则；失败抛出 400 级 <see cref="CollectorStoreException"/>。</summary>
public static class AnswerModeRules
{
    /// <summary>Provider 不支持所选回答模式，或模式取值无效。</summary>
    public const string AnswerModeUnsupported = "ANSWER_MODE_UNSUPPORTED";

    /// <summary>快速回答的存储 / 传输值。</summary>
    public const string Fast = "fast";
    /// <summary>深度思考的存储 / 传输值。</summary>
    public const string Deep = "deep";

    /// <summary>把回答模式转换为稳定的小写存储字符串（fast / deep）。</summary>
    /// <param name="mode">回答模式。</param>
    public static string ToStorage(AnswerMode mode) => mode switch
    {
        AnswerMode.Fast => Fast,
        AnswerMode.Deep => Deep,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>解析存储字符串（忽略首尾空白与大小写）；空值或未知取值返回 false。</summary>
    /// <param name="value">存储字符串。</param>
    /// <param name="mode">解析结果。</param>
    public static bool TryParse(string? value, out AnswerMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case Fast: mode = AnswerMode.Fast; return true;
            case Deep: mode = AnswerMode.Deep; return true;
            default: mode = default; return false;
        }
    }

    /// <summary>把可空的模式字符串解析为实际模式：空值取 Provider 默认模式；无效或不受支持时返回 false。</summary>
    /// <param name="definition">Provider 定义。</param>
    /// <param name="value">目标或检测上的模式字符串，空值表示默认模式。</param>
    /// <param name="mode">实际模式。</param>
    public static bool TryResolve(AnswerProviderDefinition definition, string? value, out AnswerMode mode)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(value)) { mode = definition.DefaultAnswerMode; return true; }
        return TryParse(value, out mode) && definition.SupportsAnswerMode(mode);
    }

    /// <summary>
    /// 规范化目标的回答模式：与 Provider 默认模式相同（忽略首尾空白与大小写）或为空时折叠为 null，保证目标键与哈希不变；
    /// 其他受支持的模式写为小写存储值。已注册 Provider 的模式无效或不受支持时返回 false。
    /// 未注册 Provider 没有能力表：非空模式只做小写化并保留（目标键会追加模式段）。
    /// App 目标（<see cref="AppChannelDefinition.Provider"/>）：fast 折叠为 null，deep 保留为小写存储值 <c>deep</c>，其他取值返回 false。
    /// App 目标键不带模式段，所以保留下来的 deep 不改变目标键与选择哈希。这里不看平台开关：某个平台当前是否提供深度思考由带目录的校验判断。
    /// </summary>
    /// <param name="target">待规范化的目标。</param>
    /// <param name="normalized">规范化后的目标；失败时为原目标。</param>
    public static bool TryNormalize(CloroVisibilityTarget target, out CloroVisibilityTarget normalized)
    {
        ArgumentNullException.ThrowIfNull(target);
        normalized = target;
        if (string.IsNullOrWhiteSpace(target.AnswerMode))
        {
            normalized = target.AnswerMode is null ? target : target with { AnswerMode = null };
            return true;
        }
        // App targets: fast (the default) folds to null, deep is kept as the stored value. The App key carries no mode
        // segment either way, so one platform stays one target; anything else fails.
        if (MonitoringProviders.IsApp(target.Provider))
        {
            if (!TryParse(target.AnswerMode, out var appMode) || !AppChannelDefinition.SupportsAnswerMode(appMode)) return false;
            normalized = target with { AnswerMode = appMode == AppChannelDefinition.DefaultAnswerMode ? null : ToStorage(appMode) };
            return true;
        }
        var definition = AnswerProviderDefinition.TryGet(target.Provider);
        if (definition is null)
        {
            normalized = target with { AnswerMode = target.AnswerMode.Trim().ToLowerInvariant() };
            return true;
        }
        if (!TryParse(target.AnswerMode, out var mode) || !definition.SupportsAnswerMode(mode)) return false;
        normalized = target with { AnswerMode = mode == definition.DefaultAnswerMode ? null : ToStorage(mode) };
        return true;
    }

    /// <summary>规范化目标的回答模式（规则同 <see cref="TryNormalize"/>）；不受支持时抛出 400 ANSWER_MODE_UNSUPPORTED。</summary>
    /// <param name="target">待规范化的目标。</param>
    public static CloroVisibilityTarget Normalize(CloroVisibilityTarget target)
        => TryNormalize(target, out var normalized) ? normalized : throw Unsupported(target.Provider, target.AnswerMode);

    /// <summary>构造 400 ANSWER_MODE_UNSUPPORTED 异常。</summary>
    /// <param name="provider">Provider 标识。</param>
    /// <param name="mode">请求的模式。</param>
    public static CollectorStoreException Unsupported(string? provider, string? mode)
    {
        var name = AnswerProviderDefinition.TryGet(provider)?.DisplayName
            ?? (MonitoringProviders.IsApp(provider) ? AppChannelDefinition.DisplayName : provider);
        return new(AnswerModeUnsupported, $"{name} 不支持回答模式 {mode?.Trim()}。", 400);
    }
}

/// <summary>采集频率的存储字符串、解析、每周次数与到期判定；时隙展开、预估与测试共用。</summary>
public static class MonitoringFrequencyRules
{
    /// <summary>采集频率取值无效。</summary>
    public const string FrequencyInvalid = "FREQUENCY_INVALID";

    /// <summary>已取消的旧存储值「1天2次」：读取时按 1天1次 解释（迁移 088 把它改写为 daily）。</summary>
    public const string LegacyTwiceDaily = "twice_daily";

    /// <summary>已取消的旧存储值「2天1次」：读取时按 3天1次 解释，沿用原锚点（迁移 088 把它改写为 every_three_days）。</summary>
    public const string LegacyEveryOtherDay = "every_other_day";

    /// <summary>全部频率，按界面展示顺序排列。</summary>
    public static IReadOnlyList<MonitoringFrequency> All { get; } =
        [MonitoringFrequency.Daily, MonitoringFrequency.EveryThreeDays, MonitoringFrequency.Weekly];

    /// <summary>把频率转换为稳定的小写存储字符串（daily / every_three_days / weekly）。</summary>
    /// <param name="frequency">采集频率。</param>
    public static string ToStorage(MonitoringFrequency frequency) => frequency switch
    {
        MonitoringFrequency.Daily => "daily",
        MonitoringFrequency.EveryThreeDays => "every_three_days",
        MonitoringFrequency.Weekly => "weekly",
        _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, null),
    };

    /// <summary>
    /// 解析存储字符串（忽略首尾空白与大小写）；空值或未知取值返回 false。已取消的旧值按迁移 088 的映射解释：
    /// twice_daily → 1天1次，every_other_day → 3天1次（迁移前的库与回滚窗口里读到旧行时不报错，也不落到调用方的兜底频率）。
    /// 只用于存储层读取；接口请求里的频率走 JSON 枚举绑定，旧值在绑定阶段返回 400。
    /// </summary>
    /// <param name="value">存储字符串。</param>
    /// <param name="frequency">解析结果。</param>
    public static bool TryParse(string? value, out MonitoringFrequency frequency)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "daily" or LegacyTwiceDaily: frequency = MonitoringFrequency.Daily; return true;
            case "every_three_days" or LegacyEveryOtherDay: frequency = MonitoringFrequency.EveryThreeDays; return true;
            case "weekly": frequency = MonitoringFrequency.Weekly; return true;
            default: frequency = default; return false;
        }
    }

    /// <summary>每周采集次数（用于预估）：1天1次 7、3天1次 7/3、1周1次 1。</summary>
    /// <param name="frequency">采集频率。</param>
    public static decimal WeeklyRuns(MonitoringFrequency frequency) => frequency switch
    {
        MonitoringFrequency.Daily => 7m,
        MonitoringFrequency.EveryThreeDays => 7m / 3m,
        MonitoringFrequency.Weekly => 1m,
        _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, null),
    };

    /// <summary>
    /// 有锚点的频率（3天1次、1周1次）：到期按锚点日期计算，目标新启用或频率改为其中之一时锚点移到当天。1天1次不看锚点。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    public static bool IsAnchored(MonitoringFrequency frequency)
        => frequency is MonitoringFrequency.EveryThreeDays or MonitoringFrequency.Weekly;

    /// <summary>
    /// 判断单元格是否在某个时隙到期。1天1次每天到期；3天1次在 (时隙日期 − 锚点).Days 能被 3 整除时到期，
    /// 1周1次在与锚点同一星期几时到期；两者在锚点之前的日期都不到期。
    /// 主时隙：锚点为空时这两种频率按每天处理（存储层启用或改为这些频率时总会写入锚点，空值只出现在历史数据或预估草稿中）。
    /// App 时隙：只在时隙日期不早于锚点时到期，锚点为空时<b>不到期</b>（App 目标启用时总会写入锚点）。
    /// </summary>
    /// <param name="frequency">采集频率。</param>
    /// <param name="anchor">锚点日期（品牌时区的本地日期）。</param>
    /// <param name="slotLocalDate">时隙在品牌时区的本地日期。</param>
    /// <param name="kind">时隙种类。</param>
    public static bool IsDue(MonitoringFrequency frequency, DateOnly? anchor, DateOnly slotLocalDate, MonitoringSlotKind kind)
    {
        _ = WeeklyRuns(frequency); // rejects undefined values
        DateOnly start;
        if (kind == MonitoringSlotKind.App)
        {
            if (anchor is not { } appStart || slotLocalDate < appStart) return false;
            start = appStart;
        }
        else
        {
            if (kind != MonitoringSlotKind.Main) throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            if (frequency == MonitoringFrequency.Daily || anchor is not { } mainStart) return true;
            if (slotLocalDate < mainStart) return false;
            start = mainStart;
        }
        return frequency switch
        {
            MonitoringFrequency.Daily => true,
            MonitoringFrequency.EveryThreeDays => (slotLocalDate.DayNumber - start.DayNumber) % 3 == 0,
            _ => slotLocalDate.DayOfWeek == start.DayOfWeek,
        };
    }
}

/// <summary>
/// 按回答模式覆盖 Provider 全局选项中的思考参数（只改 Thinking / ReasoningEffort，requestMode、sources、maxToolCalls 仍取全局配置）。
/// 默认模式的结果必须与迁移前全局配置下发的选项一致：
/// deepseek_api / packy_qwen / packy_kimi：fast → thinking=disabled，deep → thinking=enabled；
/// packy_glm：fast → thinking=disabled + reasoningEffort=low（不支持 deep）；
/// doubao_api：messages 模式 fast → thinking=disabled、deep → thinking 为空（模型默认开启）；非 messages 模式只支持 deep（原样返回），fast 视为不支持；
/// packy_yuanbao：只支持 deep，原样返回；cloro：只支持 fast，原样返回。
/// </summary>
public static class AnswerModeProfile
{
    /// <summary>按模式覆盖思考参数；Provider 不支持该模式时抛出 400 ANSWER_MODE_UNSUPPORTED。</summary>
    /// <param name="definition">Provider 定义。</param>
    /// <param name="options">Provider 全局选项。</param>
    /// <param name="mode">回答模式。</param>
    public static AnswerProviderOptions Apply(AnswerProviderDefinition definition, AnswerProviderOptions options, AnswerMode mode)
        => TryApply(definition, options, mode, out var applied)
            ? applied
            : throw AnswerModeRules.Unsupported(definition.Provider, AnswerModeRules.ToStorage(mode));

    /// <summary>按模式字符串覆盖思考参数；空值取 Provider 默认模式，无效或不受支持时抛出 400 ANSWER_MODE_UNSUPPORTED。</summary>
    /// <param name="definition">Provider 定义。</param>
    /// <param name="options">Provider 全局选项。</param>
    /// <param name="mode">模式存储字符串，空值表示默认模式。</param>
    public static AnswerProviderOptions Apply(AnswerProviderDefinition definition, AnswerProviderOptions options, string? mode)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return AnswerModeRules.TryResolve(definition, mode, out var resolved)
            ? Apply(definition, options, resolved)
            : throw AnswerModeRules.Unsupported(definition.Provider, mode);
    }

    /// <summary>按模式覆盖思考参数；不支持时返回 false 且 <paramref name="applied"/> 为原选项。</summary>
    /// <param name="definition">Provider 定义。</param>
    /// <param name="options">Provider 全局选项。</param>
    /// <param name="mode">回答模式。</param>
    /// <param name="applied">覆盖后的选项。</param>
    public static bool TryApply(AnswerProviderDefinition definition, AnswerProviderOptions options, AnswerMode mode,
        out AnswerProviderOptions applied)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(options);
        applied = options;
        if (!definition.SupportsAnswerMode(mode)) return false;
        var provider = definition.Provider;
        if (provider == AnswerProviderDefinition.DeepSeekApi.Provider
            || provider == AnswerProviderDefinition.PackyQwen.Provider
            || provider == AnswerProviderDefinition.PackyKimi.Provider)
        {
            applied = options with
            {
                Thinking = mode == AnswerMode.Deep ? AnswerProviderOptions.ThinkingEnabled : AnswerProviderOptions.ThinkingDisabled,
            };
            return true;
        }
        if (provider == AnswerProviderDefinition.PackyGlm.Provider)
        {
            // glm-5.3-flash ignores thinking=disabled, so "fast" is pinned by the low reasoning effort as well.
            applied = options with { Thinking = AnswerProviderOptions.ThinkingDisabled, ReasoningEffort = "low" };
            return true;
        }
        if (provider == AnswerProviderDefinition.DoubaoApi.Provider)
        {
            if (!string.Equals(options.RequestMode?.Trim(), AnswerProviderOptions.MessagesMode, StringComparison.OrdinalIgnoreCase))
            {
                // web_search / doubao_app have no verified way to switch thinking off; only the existing (deep) behaviour is allowed.
                return mode == AnswerMode.Deep;
            }
            // Deep omits thinking so the model default (on) applies, byte-identical to the pre-mode messages request.
            applied = options with { Thinking = mode == AnswerMode.Fast ? AnswerProviderOptions.ThinkingDisabled : null };
            return true;
        }
        // cloro (fast only) and packy_yuanbao (deep only) have no thinking parameter to override.
        return true;
    }
}
