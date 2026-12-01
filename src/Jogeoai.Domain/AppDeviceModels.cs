using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>模拟器当前状态；所属终端无法报告时显示未知。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppDeviceState>))]
public enum AppDeviceState
{
    /// <summary>最近一次上报为在线，终端在线。</summary>
    [JsonStringEnumMemberName("online")] Online,
    /// <summary>最近一次上报为掉线，终端在线。</summary>
    [JsonStringEnumMemberName("offline")] Offline,
    /// <summary>终端失联、停用、待激活或凭证已吊销。</summary>
    [JsonStringEnumMemberName("unknown")] Unknown,
}

/// <summary>采集端只读扫描得到的模拟器状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppDeviceDetailState>))]
public enum AppDeviceDetailState
{
    /// <summary>唯一匹配的模拟器已经完成开机。</summary>
    [JsonStringEnumMemberName("ready")] Ready,
    /// <summary>模拟器正在开机。</summary>
    [JsonStringEnumMemberName("booting")] Booting,
    /// <summary>未发现该名称的运行中模拟器。</summary>
    [JsonStringEnumMemberName("not_running")] NotRunning,
    /// <summary>运行中的多个模拟器使用同一名称。</summary>
    [JsonStringEnumMemberName("ambiguous")] Ambiguous,
    /// <summary>终端的 ADB 检测失败。</summary>
    [JsonStringEnumMemberName("adb_unavailable")] AdbUnavailable,
}

/// <summary>在线模拟器的任务活动。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppDeviceActivity>))]
public enum AppDeviceActivity
{
    /// <summary>持有有效的采集租约。</summary>
    [JsonStringEnumMemberName("collecting")] Collecting,
    /// <summary>没有有效的采集租约。</summary>
    [JsonStringEnumMemberName("idle")] Idle,
}

/// <summary>采集进程运行信息。</summary>
/// <param name="RunId">每次启动生成的 16–64 位标识，只含字母、数字、下划线或连字符。</param>
/// <param name="UptimeSeconds">单调时钟测得的运行秒数，范围 0–31536000。</param>
public sealed record AppTerminalReport(string? RunId, [property: AppReportSeconds] long? UptimeSeconds);

/// <summary>一次模拟器状态观察。</summary>
/// <param name="DeviceId">声明的模拟器标识。</param>
/// <param name="State">详细状态，取值为 ready、booting、not_running、ambiguous 或 adb_unavailable。</param>
/// <param name="ObservedAgeSeconds">扫描距发送请求的秒数，范围 0–86400。</param>
public sealed record AppDeviceReport(string? DeviceId, string? State, [property: AppReportSeconds] long? ObservedAgeSeconds);

/// <summary>未接受的模拟器观察。</summary>
/// <param name="DeviceId">请求中的模拟器标识，缺失时为空。</param>
/// <param name="Code">原因代码，表示字段不合规、状态未知、标识重复或尚未登记。</param>
public sealed record AppIgnoredDevice(string? DeviceId, string Code);

/// <summary>运维可见的一台模拟器及其绑定统计。</summary>
/// <param name="NodeId">终端标识。</param>
/// <param name="NodeName">终端名称。</param>
/// <param name="DeviceId">终端内的模拟器标识。</param>
/// <param name="State">结合终端活动情况推导的当前状态。</param>
/// <param name="ReportedOnline">终端最近一次实际报告的在线状态。</param>
/// <param name="StateChangedAt">最近一次上报状态发生变化的时间。</param>
/// <param name="LastReportedAt">最近一次收到该模拟器上报的时间。</param>
/// <param name="AndroidVersion">上报的安卓版本。</param>
/// <param name="Bindings">已登记绑定数。</param>
/// <param name="ActiveBindings">状态为可用的绑定数。</param>
/// <param name="StoppedBindings">因掉线以外的原因停止的绑定数。</param>
/// <param name="LastSuccessAt">最近一次成功采集时间。</param>
/// <param name="CooldownUntil">设备发题间隔的截止时间，间隔结束时为空。</param>
public sealed record AppDeviceView(string NodeId, string? NodeName, string DeviceId, AppDeviceState State, bool ReportedOnline,
    [property: AppUtcTimestamp] DateTimeOffset StateChangedAt, [property: AppUtcTimestamp] DateTimeOffset LastReportedAt, string? AndroidVersion, int Bindings, int ActiveBindings,
    int StoppedBindings, [property: AppUtcTimestamp] DateTimeOffset? LastSuccessAt, [property: AppUtcTimestamp] DateTimeOffset? CooldownUntil)
{
    /// <summary>所属终端的当前状态。</summary>
    public AppTerminalState TerminalState { get; init; }
    /// <summary>最近一次上报的详细状态。</summary>
    public AppDeviceDetailState? DetailState { get; init; }
    /// <summary>详细状态最近一次变化的扫描时刻。</summary>
    [AppUtcTimestamp] public DateTimeOffset? DetailChangedAt { get; init; }
    /// <summary>在线模拟器的当前活动。</summary>
    public AppDeviceActivity? Activity { get; init; }
    /// <summary>当前租约所属的平台代码。</summary>
    public string? ActivityPlatformCode { get; init; }
    /// <summary>当前租约领取时刻。</summary>
    [AppUtcTimestamp] public DateTimeOffset? ActivitySince { get; init; }
}
