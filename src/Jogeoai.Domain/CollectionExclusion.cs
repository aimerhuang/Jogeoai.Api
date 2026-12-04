namespace Jogeoai.Domain;

/// <summary>
/// 全系统模型可见性和采集开关的联合判定。国内官方接口和 App 开关按 Provider 匹配，Cloro 安卓开关按 Provider 与设备匹配。
/// 实例不可变；什么都没停用时为 <see cref="None"/>。
/// </summary>
public sealed class CollectionExclusion
{
    private static readonly IReadOnlySet<CollectionChannelSwitch> NoChannels = new HashSet<CollectionChannelSwitch>();

    private CollectionExclusion(IReadOnlySet<string> disabledEngines, IReadOnlySet<CollectionChannelSwitch> disabledChannels)
    {
        DisabledEngines = disabledEngines;
        DisabledChannels = disabledChannels;
    }

    /// <summary>什么都没停用（所有读取在迁移未执行时也得到它）。</summary>
    public static CollectionExclusion None { get; } = new(ModelVisibilityRules.NoneDisabled, NoChannels);

    /// <summary>已停用的模型（引擎代码，小写）。</summary>
    public IReadOnlySet<string> DisabledEngines { get; }

    /// <summary>已关闭的采集来源开关。</summary>
    public IReadOnlySet<CollectionChannelSwitch> DisabledChannels { get; }

    /// <summary>是否什么都没停用。</summary>
    public bool IsEmpty => DisabledEngines.Count == 0 && DisabledChannels.Count == 0;

    /// <summary>由停用模型与关闭渠道构造判定；两者都为空时返回 <see cref="None"/>。未知开关代码会被忽略。</summary>
    /// <param name="disabledEngines">已停用的引擎代码集合；为空表示没有。</param>
    /// <param name="disabledChannels">已关闭的渠道；为空表示没有。</param>
    public static CollectionExclusion Create(IReadOnlySet<string>? disabledEngines, IEnumerable<CollectionChannelSwitch>? disabledChannels)
    {
        var engines = disabledEngines is { Count: > 0 } ? disabledEngines : ModelVisibilityRules.NoneDisabled;
        var channels = (disabledChannels ?? []).Where(CollectionChannelRules.IsSwitchable).ToHashSet();
        if (engines.Count == 0 && channels.Count == 0) return None;
        return new(engines, channels.Count == 0 ? NoChannels : channels);
    }

    /// <summary>只含停用模型的判定（057 的口径）。</summary>
    /// <param name="disabledEngines">已停用的引擎代码集合。</param>
    public static CollectionExclusion FromEngines(IReadOnlySet<string>? disabledEngines) => Create(disabledEngines, null);

    /// <summary>只保留模型维度的判定（国内网页采集等不受渠道开关控制的入口使用）。</summary>
    public CollectionExclusion ModelsOnly => DisabledChannels.Count == 0 ? this : FromEngines(DisabledEngines);

    /// <summary>引擎是否已在全系统停用。</summary>
    /// <param name="engine">引擎代码（忽略首尾空白与大小写）。</param>
    public bool IsModelDisabled(string? engine) => ModelVisibilityRules.IsDisabled(DisabledEngines, engine);

    /// <summary>Provider 所属的可开关渠道是否已关闭；Cloro、国内网页采集与未注册的 Provider 永远为 false。</summary>
    /// <param name="provider">Provider 标识（忽略首尾空白与大小写）。</param>
    public bool IsChannelDisabled(string? provider)
        => DisabledChannels.Count > 0 && CollectionChannelRules.SwitchChannel(provider) is { } channel && DisabledChannels.Contains(channel);

    /// <summary>Cloro 安卓移动网页全局开关是否关闭。</summary>
    public bool CloroAndroidDisabled => DisabledChannels.Contains(CollectionChannelSwitch.CloroAndroid);

    /// <summary>仅保留 Cloro 安卓开关，用于计算本轮可用的监控规模。</summary>
    public CollectionExclusion CloroAndroidOnly => CloroAndroidDisabled ? ClosedCloroAndroid : None;

    private static readonly CollectionExclusion ClosedCloroAndroid = Create(null, [CollectionChannelSwitch.CloroAndroid]);

    /// <summary>按目标的 Provider、引擎及设备判定采集开关。</summary>
    public bool IsTargetChannelDisabled(string? provider, string? engine, string? device)
        => DisabledChannels.Count > 0 && CollectionChannelRules.SwitchChannel(provider, device) is { } channel && DisabledChannels.Contains(channel);

    /// <summary>目标是否被排除（模型停用 或 渠道关闭）。</summary>
    /// <param name="engine">引擎代码。</param>
    /// <param name="provider">Provider 标识。</param>
    /// <param name="device">Cloro 设备。</param>
    public bool IsExcluded(string? engine, string? provider, string? device = null) => IsModelDisabled(engine) || IsTargetChannelDisabled(provider, engine, device);

    /// <summary>目标是否被排除（模型停用 或 渠道关闭）。</summary>
    /// <param name="target">采集目标。</param>
    public bool IsExcluded(CloroVisibilityTarget target) => IsExcluded(target.Engine, target.Provider, target.Device);

    /// <summary>已关闭渠道覆盖的全部 Provider 标识（按序数排序）；没有关闭的渠道时为空。</summary>
    public IReadOnlyList<string> DisabledProviders
        => DisabledChannels.SelectMany(CollectionChannelRules.ProvidersOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
