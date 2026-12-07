namespace Jogeoai.Domain;

/// <summary>管理员对网页绑定的启停操作。</summary>
/// <param name="Enabled">允许新任务；恢复后还需原机探测。</param>
public sealed record AndroidWebEnableRequest(bool Enabled);

/// <summary>检查的安卓网页尝试审计。</summary>
/// <param name="LeaseVersion">租约版本。</param>
/// <param name="TaskId">任务标识。</param>
/// <param name="BindingId">绑定标识。</param>
/// <param name="NodeId">节点标识。</param>
/// <param name="DeviceId">设备标识。</param>
/// <param name="AccountAlias">该次尝试的账号代号。</param>
/// <param name="ContractVersion">当次契约。</param>
/// <param name="StartedAt">领取时间。</param>
/// <param name="ExecutionDeadlineAt">执行截止。</param>
/// <param name="EndedAt">结束时间。</param>
/// <param name="SendState">发送状态。</param>
/// <param name="IntentAt">登记意图时间。</param>
/// <param name="SentAt">已确认发送时间。</param>
/// <param name="FailurePhase">失败阶段。</param>
/// <param name="FailureCode">脱敏失败原因码。</param>
/// <param name="SourceStatus">来源读取状态。</param>
/// <param name="OriginalDisposition">结果原始处置。</param>
/// <param name="ClickObservedAt">服务器收到节点实际点击回报的时间。</param>
public sealed record AndroidWebAttemptView(
    int LeaseVersion,
    Guid TaskId,
    Guid BindingId,
    string NodeId,
    string DeviceId,
    string AccountAlias,
    string ContractVersion,
    DateTime StartedAt,
    DateTime ExecutionDeadlineAt,
    DateTime? EndedAt,
    string SendState,
    DateTime? IntentAt,
    DateTime? SentAt,
    string? FailurePhase,
    string? FailureCode,
    string? SourceStatus,
    string? OriginalDisposition,
    DateTime? ClickObservedAt = null);

/// <summary>品牌最近十四天建单批次按平台的执行和入库计数。</summary>
/// <param name="PlatformCode">平台。</param>
/// <param name="PlannedChecks">已创建检查数。</param>
/// <param name="SentChecks">已确认发送的检查数。</param>
/// <param name="ReturnedChecks">曾提交全文的检查数（含过期回传）。</param>
/// <param name="AcceptedChecks">已入库完整回答的检查数。</param>
/// <param name="LoginEvents">执行遇到登录的次数。</param>
/// <param name="ChallengeEvents">执行遇到验证的次数。</param>
/// <param name="MedianQueueSeconds">首次领取前排队时长中位数。</param>
/// <param name="MedianSendToAcceptedSeconds">确认发送至入库时长中位数。</param>
/// <param name="MedianLeaseToAcceptedSeconds">成功尝试从领取到回答入库的时长中位数。</param>
/// <param name="ClickedChecks">确认点击过发送的检查数，含已见到本轮用户气泡的检查。</param>
/// <param name="IntentWithoutConfirmedClick">有发送意图但未观察到点击或平台回显的检查数。</param>
public sealed record AndroidWebPlatformMetrics(
    string PlatformCode,
    int PlannedChecks,
    int SentChecks,
    int ReturnedChecks,
    int AcceptedChecks,
    int LoginEvents,
    int ChallengeEvents,
    double? MedianQueueSeconds,
    double? MedianSendToAcceptedSeconds,
    double? MedianLeaseToAcceptedSeconds = null,
    int ClickedChecks = 0,
    int IntentWithoutConfirmedClick = 0);
