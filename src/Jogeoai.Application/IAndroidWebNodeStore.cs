using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>以已认证节点及管理员批准的设备站点绑定为边界的安卓网页控制面。</summary>
public interface IAndroidWebNodeStore
{
    /// <summary>列出管理员为该节点登记的全部网页绑定，含已暂停的绑定。</summary>
    Task<IReadOnlyList<AndroidWebNodeBinding>> BindingsAsync(string node, CancellationToken ct);
    /// <summary>记录绑定的实时探测。</summary>
    Task<string> ProbeAsync(string node, AndroidWebProbe probe, CancellationToken ct);
    /// <summary>领取一个新任务，或仅恢复原设备的发送意图。</summary>
    Task<AndroidWebLease?> LeaseAsync(string node, AndroidWebLeaseRequest request, CancellationToken ct);
    /// <summary>核对租约，更新心跳或发送状态。</summary>
    Task<AndroidWebReceipt> AdvanceAsync(string node, Guid taskId, AndroidWebAction request, string action, CancellationToken ct);
    /// <summary>按原始幂等处置保存结果。</summary>
    Task<CollectorResultResponse> ResultAsync(string node, Guid taskId, AndroidWebResult request, CancellationToken ct);
    /// <summary>收回过期租约并结算超过截止时间的任务。</summary>
    Task<int> ExpireAsync(CancellationToken ct);
    /// <summary>当前下发给终端的心跳间隔与网页探测间隔（进程内缓存 30 秒）；未执行迁移 068 时为默认值 60 / 120。</summary>
    Task<CollectorRuntimeIntervals> RuntimeAsync(CancellationToken ct);
    /// <summary>
    /// 网页终端的在线心跳，不依赖任何绑定：刷新终端的最近出现时间和自报的两个间隔，并在终端设备配额内登记或更新它声明的设备。
    /// 配额与 App 绑定上报共用同一个 max_devices 和同一段判定，同一 device_id 只算一台；超出配额的新设备不入库，出现在返回值的 IgnoredDevices 里。
    /// 设备行只接受观测时间不早于已记录时间的观察，与探测一致；心跳不改任何绑定，绑定能否派单仍取决于它自己的探测。
    /// 审计事件与 App 绑定上报一致：新登记写 device_registered；已登记设备的在线状态翻转写 device_online / device_offline，
    /// 只有详细状态变化写 device_state_changed；观察早于已记录时间、没有更新设备行的不写事件。
    /// 缺迁移 049、052、053、054 时 503 APP_CHANNEL_SCHEMA_NOT_MIGRATED；缺 068 时照常工作，不记录自报间隔，返回默认间隔。
    /// </summary>
    /// <param name="node">令牌对应的终端。</param>
    /// <param name="heartbeat">心跳内容。</param>
    /// <param name="remoteIp">服务器观测到的请求来源地址，无法确定时为空。</param>
    /// <param name="ct">取消令牌。</param>
    Task<AndroidWebHeartbeatResult> HeartbeatAsync(string node, AndroidWebHeartbeat heartbeat, string? remoteIp, CancellationToken ct);
}

/// <summary>网页终端的在线心跳。没有任何绑定的终端也要发送。</summary>
/// <param name="CollectorBuildRevision">采集端构建版本，1–128 个字符。</param>
/// <param name="Terminal">采集进程信息和正在使用的心跳间隔、网页探测间隔，可省略；心跳只记录两个间隔，运行标识与运行时长不记录。</param>
/// <param name="Devices">本终端声明的模拟器及其当前状态，最多 64 条，可省略；没有出现在这里的已登记设备保持不变。</param>
public sealed record AndroidWebHeartbeat(string? CollectorBuildRevision, AppTerminalReport? Terminal = null,
    IReadOnlyList<AndroidWebHeartbeatDevice?>? Devices = null);

/// <summary>在线心跳里的一台模拟器。online 与 state 至少提供一个。</summary>
/// <param name="DeviceId">终端内稳定的模拟器标识，1–128 个字符，首尾不含空白，不含控制字符。</param>
/// <param name="Online">模拟器是否在线。提供了 state 时以 state 为准（ready 为在线，其余为离线）。</param>
/// <param name="State">详细状态，取值为 ready、booting、not_running、ambiguous 或 adb_unavailable；省略时在线记为 ready，离线记为 not_running。</param>
/// <param name="ObservedAgeSeconds">扫描距发送请求的秒数，范围 0–86400，省略时按 0；观测时间取服务器收到心跳的时间减去它。</param>
/// <param name="AndroidVersion">安卓版本，最多 32 个字符，可省略。</param>
public sealed record AndroidWebHeartbeatDevice(string? DeviceId, bool? Online = null, string? State = null,
    [property: AppReportSeconds] long? ObservedAgeSeconds = null, string? AndroidVersion = null);

/// <summary>在线心跳的结果。</summary>
/// <param name="ServerTime">服务器收到心跳的时刻（ISO 8601 UTC，毫秒，以 Z 结尾）。</param>
/// <param name="Runtime">当前的心跳间隔与网页探测间隔，终端下一个周期起按它运行。</param>
/// <param name="IgnoredDevices">
/// 没有被接受的模拟器及原因，没有时为空数组：INVALID_DEVICE（字段不合规）、UNKNOWN_DEVICE_STATE（状态未知）、
/// DUPLICATE_DEVICE（同一标识出现多次）、device_limit_exceeded（超出终端设备配额，未登记）。
/// </param>
public sealed record AndroidWebHeartbeatResult(string ServerTime, CollectorRuntimeIntervals Runtime, IReadOnlyList<AppIgnoredDevice> IgnoredDevices);

/// <summary>节点名下的一条网页绑定。宿主机据此同步各设备要探测和领题的站点，无需手工抄录标识。</summary>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="TenantId">租户标识。</param>
/// <param name="SiteId">品牌标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="PlatformCode">国内网页平台代码。</param>
/// <param name="BrowserPackage">登记时审核的浏览器包名。</param>
/// <param name="ContractVersion">登记时审核的移动页面契约版本。</param>
/// <param name="Enabled">是否允许探测和派单。暂停的绑定仍会列出，便于节点收尾在途任务。</param>
public sealed record AndroidWebNodeBinding(Guid BindingId, Guid TenantId, Guid SiteId, string DeviceId, string PlatformCode,
    string BrowserPackage, string ContractVersion, bool Enabled);
/// <summary>设备对授权站点的会话、浏览器和页面规则观测。</summary>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="BrowserPackage">通过身份核对的浏览器包名。</param>
/// <param name="BrowserVersion">实际浏览器版本。</param>
/// <param name="PlatformCode">国内网页平台代码。</param>
/// <param name="ContractVersion">经过审核的移动页面契约版本。</param>
/// <param name="ObservedAt">节点实际观测时间（UTC）。</param>
/// <param name="State">会话或页面探测状态。</param>
public sealed record AndroidWebProbe(Guid BindingId, string DeviceId, string BrowserPackage, string BrowserVersion,
    string PlatformCode, string ContractVersion, DateTimeOffset ObservedAt, string State);
/// <summary>以绑定和设备身份申请租约，租期单位为秒。</summary>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="LeaseSeconds">申请领取或延长租约的秒数（5 至 900）。</param>
/// <param name="RecoveryTaskId">本机日志待恢复的原任务；与原租约版本同时提供时仅允许恢复该尝试。</param>
/// <param name="RecoveryLeaseVersion">本机日志中的原租约版本。</param>
public sealed record AndroidWebLeaseRequest(Guid BindingId, string DeviceId, int LeaseSeconds = 60,
    Guid? RecoveryTaskId = null, int? RecoveryLeaseVersion = null);
/// <summary>冻结的真实题文及摘要、业务身份、租约和截止时间；仅恢复标志禁止再次发题。</summary>
/// <param name="TaskId">任务标识。</param>
/// <param name="CheckId">业务检查标识。</param>
/// <param name="RunId">运行标识。</param>
/// <param name="TenantId">租户标识。</param>
/// <param name="SiteId">品牌标识。</param>
/// <param name="PromptId">已有提问的标识。</param>
/// <param name="PromptVersionId">冻结的提问版本。</param>
/// <param name="PromptText">保留原始换行和标点的题文。</param>
/// <param name="PromptSha256">UTF-8 原文的 SHA-256 十六进制摘要。</param>
/// <param name="PlatformCode">国内网页平台代码。</param>
/// <param name="EntryCode">官网入口代码。</param>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="BrowserPackage">通过身份核对的浏览器包名。</param>
/// <param name="ContractVersion">经过审核的移动页面契约版本。</param>
/// <param name="LeaseVersion">本次尝试的租约版本。</param>
/// <param name="LeaseUntil">当前租约到期时间。</param>
/// <param name="ExecutionDeadlineAt">执行和原会话恢复的最终截止时间。</param>
/// <param name="QueueDeadlineAt">建单时冻结的排队截止时间。</param>
/// <param name="RecoveryOnly">只能从原设备原会话读取，禁止再次发送。</param>
public sealed record AndroidWebLease(Guid TaskId, Guid CheckId, Guid RunId, Guid TenantId, Guid SiteId, Guid PromptId,
    Guid? PromptVersionId, string PromptText, string PromptSha256, string PlatformCode, string EntryCode, Guid BindingId,
    string DeviceId, string BrowserPackage, string ContractVersion, int LeaseVersion, DateTimeOffset LeaseUntil,
    DateTimeOffset ExecutionDeadlineAt, DateTimeOffset QueueDeadlineAt, bool RecoveryOnly);
/// <summary>任务状态回执。首次接受意图时允许一次发送，重复意图只允许原会话恢复。</summary>
/// <param name="Disposition">本次操作处置，如 accepted、duplicate、stale。</param>
/// <param name="LeaseUntil">当前租约到期时间。</param>
/// <param name="AttemptEnded">失败上报对应尝试是否已结束；为真时可以清理本地恢复日志。</param>
/// <param name="ResultDisposition">服务端已登记的结果人工核对状态。</param>
public sealed record AndroidWebReceipt(string Disposition, DateTimeOffset? LeaseUntil = null, bool? AttemptEnded = null,
    string? ResultDisposition = null);
/// <summary>节点在其授权设备和租约内上报心跳、发送意图、发题或失败。</summary>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="LeaseVersion">本次尝试的租约版本。</param>
/// <param name="LeaseSeconds">申请领取或延长租约的秒数（5 至 900）。</param>
/// <param name="Code">脱敏的故障原因码。</param>
/// <param name="Phase">失败阶段，open、input、send、read 或 upload。</param>
/// <param name="SendState">发送状态，not_sent、sent 或 unknown。</param>
/// <param name="ClickObserved">节点确认点击动作已完成，可在心跳或失败回报中补报。</param>
public sealed record AndroidWebAction(Guid BindingId, string DeviceId, int LeaseVersion, int LeaseSeconds = 60,
    string? Code = null, string? Phase = null, string? SendState = null, bool ClickObserved = false);
/// <summary>一次可幂等重传的网页采集结果以及来源读取状态。</summary>
/// <param name="BindingId">管理员批准的网页绑定标识。</param>
/// <param name="DeviceId">节点内稳定的服务端设备标识。</param>
/// <param name="LeaseVersion">本次尝试的租约版本。</param>
/// <param name="IdempotencyKey">在同一任务内重传时保持不变的结果幂等键。</param>
/// <param name="AnswerText">已经完成且稳定的本轮回答正文。</param>
/// <param name="Citations">网页可见且可打开的来源，按原序排列。</param>
/// <param name="SourceStatus">来源读取状态，complete、empty、not_exposed、partial 或 unreadable。</param>
/// <param name="CompletedAt">取得完整回答的 UTC 时间，重传时保持不变。缺省、早于本次领取或晚于服务器当前时间时以接收时间记为采集时间。</param>
/// <param name="CollectorBuildRevision">宿主采集端版本。</param>
/// <param name="SearchQueries">本轮网页实际展示的搜索词。</param>
/// <param name="QueryAvailability">搜索词的读取状态。</param>
/// <param name="ReportedCitationCount">网页明确展示的来源总数。</param>
public sealed record AndroidWebResult(Guid BindingId, string DeviceId, int LeaseVersion, string IdempotencyKey,
    string AnswerText, IReadOnlyList<CollectorCitationInput> Citations, string SourceStatus,
    DateTimeOffset? CompletedAt = null, string? CollectorBuildRevision = null, IReadOnlyList<string>? SearchQueries = null,
    string? QueryAvailability = null, int? ReportedCitationCount = null);
