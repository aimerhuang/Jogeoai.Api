namespace Jogeoai.Domain;

/// <summary>
/// 采集端运行参数（迁移 068 collector_runtime_settings）：全局一组心跳间隔与网页探测间隔，以及由它们推算的服务端新鲜度阈值。
/// 两个值都是默认值时：安卓网页侧的设备新鲜度与探测新鲜度仍是原来的 300 秒；终端失联阈值是
/// max(配置的 AppChannel:TerminalStaleSeconds, 3 × 60 = 180)，配置值不低于 180（默认 180）时等于配置值，
/// 配置值低于 180（允许 60–3600）时是 180 而不是配置值——失联判定不少于 3 个心跳间隔。
/// </summary>
/// <param name="HeartbeatIntervalSeconds">心跳间隔（秒）：App 终端的全量上报、网页终端的在线心跳与读取绑定。</param>
/// <param name="WebProbeIntervalSeconds">网页探测间隔（秒），不随心跳间隔变化。</param>
public sealed record CollectorRuntimeSettings(int HeartbeatIntervalSeconds, int WebProbeIntervalSeconds)
{
    /// <summary>心跳间隔的默认值（秒）。</summary>
    public const int DefaultHeartbeatIntervalSeconds = 60;

    /// <summary>心跳间隔的下限（秒）。</summary>
    public const int MinHeartbeatIntervalSeconds = 15;

    /// <summary>心跳间隔的上限（秒）。</summary>
    public const int MaxHeartbeatIntervalSeconds = 300;

    /// <summary>网页探测间隔的默认值（秒）。</summary>
    public const int DefaultWebProbeIntervalSeconds = 120;

    /// <summary>网页探测间隔的下限（秒）。</summary>
    public const int MinWebProbeIntervalSeconds = 60;

    /// <summary>网页探测间隔的上限（秒）。</summary>
    public const int MaxWebProbeIntervalSeconds = 300;

    /// <summary>新鲜度阈值至少覆盖的间隔个数。</summary>
    public const int FreshnessIntervals = 3;

    /// <summary>安卓网页侧设备新鲜度与探测新鲜度在引入本参数之前的固定值（秒），现在是两者的下限。</summary>
    public const int WebFreshnessFloorSeconds = 300;

    /// <summary>保存的值不是范围内的整数：400。</summary>
    public const string InvalidCode = "INVALID_RUNTIME_SETTINGS";

    /// <summary>保存时带的 expectedUpdatedAt 与当前最后修改时间不一致：409。</summary>
    public const string VersionConflictCode = "COLLECTOR_RUNTIME_SETTINGS_CONFLICT";

    /// <summary>迁移 068 未执行时管理接口返回的错误码（503）；其余读取按默认值运行。</summary>
    public const string SchemaNotMigratedCode = "COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED";

    /// <summary>每次实际变更写入 collector_app_events 的事件种类。</summary>
    public const string ChangedEventKind = "runtime_settings_changed";

    /// <summary>默认值 60 / 120：未执行迁移 068、缺行或读不到时使用。</summary>
    public static CollectorRuntimeSettings Default { get; } = new(DefaultHeartbeatIntervalSeconds, DefaultWebProbeIntervalSeconds);

    /// <summary>两个值是否都在允许范围内（心跳 15–300，网页探测 60–300）。</summary>
    /// <param name="heartbeatIntervalSeconds">心跳间隔（秒）。</param>
    /// <param name="webProbeIntervalSeconds">网页探测间隔（秒）。</param>
    public static bool InRange(int heartbeatIntervalSeconds, int webProbeIntervalSeconds)
        => heartbeatIntervalSeconds is >= MinHeartbeatIntervalSeconds and <= MaxHeartbeatIntervalSeconds
           && webProbeIntervalSeconds is >= MinWebProbeIntervalSeconds and <= MaxWebProbeIntervalSeconds;

    /// <summary>
    /// 统一的阈值公式：max(现值, 3 × 对应间隔)。因为取较大值，把间隔调短不会让阈值低于现值，仍按 60 秒上报的旧采集端不会被误判。
    /// </summary>
    /// <param name="currentSeconds">该判定在引入本参数之前的阈值（秒），作为下限。</param>
    /// <param name="intervalSeconds">该判定对应的间隔（秒）。</param>
    public static int Freshness(int currentSeconds, int intervalSeconds)
        => Math.Max(currentSeconds, FreshnessIntervals * intervalSeconds);

    /// <summary>
    /// 终端失联阈值（秒）：max(配置的 AppChannel:TerminalStaleSeconds, 3 × 心跳间隔)。配置值是下限，但结果不少于 3 个心跳间隔：
    /// 默认心跳 60 秒时，配置值低于 180 的阈值是 180。
    /// </summary>
    /// <param name="configuredSeconds">配置的失联时限（秒）。</param>
    public int TerminalStaleSeconds(int configuredSeconds) => Freshness(configuredSeconds, HeartbeatIntervalSeconds);

    /// <summary>安卓网页侧的设备新鲜度（秒）：设备最近一次上报在此时间内才算在线，对应间隔是心跳。</summary>
    public int WebDeviceFreshnessSeconds => Freshness(WebFreshnessFloorSeconds, HeartbeatIntervalSeconds);

    /// <summary>
    /// 安卓网页侧的探测新鲜度（秒）：绑定最近一次探测在此时间内才可派单、可验收，探测时间戳也只在这个时间窗内被接受，对应间隔是网页探测。
    /// 探测间隔不大于默认值 120 秒时保持现值 300 秒：按公式默认值会得到 3 × 120 = 360 秒，那样部署后不改任何设置行为就变了；
    /// 大于默认值时按统一公式推算（上限 300 秒时为 900 秒）。
    /// </summary>
    public int WebProbeFreshnessSeconds => WebProbeIntervalSeconds <= DefaultWebProbeIntervalSeconds
        ? WebFreshnessFloorSeconds
        : Freshness(WebFreshnessFloorSeconds, WebProbeIntervalSeconds);

    /// <summary>安卓网页侧的两个新鲜度阈值，查询前取一次后传入 SQL。</summary>
    public AndroidWebFreshness WebFreshness => new(WebDeviceFreshnessSeconds, WebProbeFreshnessSeconds);

    /// <summary>终端自报间隔可接受的上限（秒）：一天。自报值只用于展示，不参与任何阈值推算。</summary>
    public const int MaxReportedIntervalSeconds = 86_400;

    /// <summary>下发给采集端的两个间隔（激活、App 绑定上报、网页绑定列表、网页在线心跳响应里的 runtime 对象）。</summary>
    public CollectorRuntimeIntervals ToRuntime() => new(HeartbeatIntervalSeconds, WebProbeIntervalSeconds);

    /// <summary>
    /// 终端自报的间隔是否可以记录：1–<see cref="MaxReportedIntervalSeconds"/> 的整数原样返回；缺失、非整数（解析为 -1）或超出范围时为空，
    /// 节点行上对应的列记为 NULL，上报本身不因此被拒绝。不按后台设置的范围限制：终端可能仍在使用本地默认值或上一次的值。
    /// </summary>
    /// <param name="seconds">终端自报的间隔（秒）。</param>
    public static int? ReportedInterval(long? seconds) => seconds is >= 1 and <= MaxReportedIntervalSeconds ? (int)seconds : null;
}

/// <summary>
/// 服务端下发给采集端的运行参数。采集端下一个周期起按这两个值运行；响应里没有该对象（旧 API）时沿用上一次的值，没有则用本地默认 60 / 120。
/// </summary>
/// <param name="HeartbeatIntervalSeconds">心跳间隔（秒），15–300：App 终端的全量上报、网页终端的在线心跳与读取绑定。</param>
/// <param name="WebProbeIntervalSeconds">网页探测间隔（秒），60–300。</param>
public sealed record CollectorRuntimeIntervals(int HeartbeatIntervalSeconds, int WebProbeIntervalSeconds)
{
    /// <summary>默认值 60 / 120：未执行迁移 068 时下发的值。</summary>
    public static CollectorRuntimeIntervals Default { get; } = CollectorRuntimeSettings.Default.ToRuntime();
}

/// <summary>安卓网页侧的新鲜度阈值。设备与探测是两个不同的判定，不能混用。</summary>
/// <param name="DeviceSeconds">设备新鲜度（秒）：比较 collector_app_devices.last_reported_at，随心跳间隔变化。</param>
/// <param name="ProbeSeconds">探测新鲜度（秒）：比较绑定的 observed_at 与探测时间戳的接收时间窗，随网页探测间隔变化。</param>
public readonly record struct AndroidWebFreshness(int DeviceSeconds, int ProbeSeconds)
{
    /// <summary>默认参数下的阈值：设备 300 秒、探测 300 秒。</summary>
    public static AndroidWebFreshness Default { get; } = CollectorRuntimeSettings.Default.WebFreshness;
}

/// <summary>运行参数的管理视图。</summary>
/// <param name="Settings">当前的两个间隔；缺行时为默认值。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；缺行时为空。保存时作为 expectedUpdatedAt 传回。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；迁移种子行为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；用户不存在或从未修改时为空。</param>
public sealed record CollectorRuntimeSettingsView(CollectorRuntimeSettings Settings, DateTimeOffset? UpdatedAt, Guid? UpdatedBy,
    string? UpdatedByName);
