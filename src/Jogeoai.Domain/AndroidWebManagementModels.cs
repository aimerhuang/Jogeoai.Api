namespace Jogeoai.Domain;

/// <summary>
/// 安卓网页采集的待处理事项，只对系统管理员显示。绑定、契约、设备类告警以终端 / 设备 / 平台标识，不带品牌（绑定可能为所有品牌共用）；
/// 只有检查类告警（排队到期未开始）带品牌。契约不按时间过期（D13），没有契约到期类告警。
/// </summary>
/// <param name="Kind">告警粒度：binding（绑定会话需处理）、contract（缺少契约复核时间）、device（设备掉线）、platform（平台熔断）、check（检查排队到期）。</param>
/// <param name="SiteId">品牌标识，只有 check 类告警有值，其余为空。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="DeviceId">涉及的设备标识，平台和检查类告警为空。</param>
/// <param name="Reason">稳定原因码：login_required、challenge_required、contract_invalid、identity_mismatch、missing、offline_15m、circuit_open、queue_expired。</param>
/// <param name="ReferenceId">涉及的绑定或检查。</param>
/// <param name="Action">运营处理步骤。</param>
/// <param name="NodeId">涉及的终端标识，平台和检查类告警为空。</param>
public sealed record AndroidWebAlert(string Kind, Guid? SiteId, string PlatformCode, string? DeviceId, string Reason, Guid? ReferenceId, string Action,
    string? NodeId = null);

/// <summary>品牌网页执行能力和本次选择的预计用时。</summary>
/// <param name="SupportedExecutors">API 支持的网页执行方式。</param>
/// <param name="PromptCount">提问数。</param>
/// <param name="ExpectedChecks">本次选择的检查数。</param>
/// <param name="MaxChecks">单次检查数上限。</param>
/// <param name="MaxForecastHours">预计完成小时上限。</param>
/// <param name="Billable">是否计费。</param>
/// <param name="CanSubmit">本次选择能否提交。</param>
/// <param name="RejectionCode">无法提交的原因码。</param>
/// <param name="EstimatedStartUtc">预计首条开始时间。</param>
/// <param name="EstimatedFinishUtc">预计全部完成时间。</param>
/// <param name="Platforms">逐平台能力。</param>
public sealed record AndroidWebAvailability(
    string[] SupportedExecutors,
    int PromptCount,
    int ExpectedChecks,
    int MaxChecks,
    int MaxForecastHours,
    bool Billable,
    bool CanSubmit,
    string? RejectionCode,
    DateTime? EstimatedStartUtc,
    DateTime? EstimatedFinishUtc,
    IReadOnlyList<AndroidWebPlatformAvailability> Platforms);

/// <summary>单个平台的实时可用性。</summary>
/// <param name="PlatformCode">国内网页平台代码。</param>
/// <param name="Mode">路由模式；迁移 070 之后没有路由行时为 on。</param>
/// <param name="CandidateDevices">候选服务端设备标识。</param>
/// <param name="AvailableBindings">目前可立即领取的健康绑定数。</param>
/// <param name="QueuedChecks">该品牌等待执行的检查数。</param>
/// <param name="TypicalDurationSeconds">最近七天成功耗时中位数，无历史时为 180 秒。</param>
/// <param name="QueueReason">影响当前派发的首个原因。</param>
/// <param name="EstimatedStartUtc">该平台预计首次开始时间。</param>
/// <param name="EstimatedFinishUtc">该平台预计最后完成时间。</param>
public sealed record AndroidWebPlatformAvailability(
    string PlatformCode,
    string Mode,
    IReadOnlyList<string>? CandidateDevices,
    int AvailableBindings,
    int QueuedChecks,
    double TypicalDurationSeconds,
    string? QueueReason,
    DateTime? EstimatedStartUtc,
    DateTime? EstimatedFinishUtc);

/// <summary>管理员设置品牌平台的网页路由。</summary>
/// <param name="Mode">迁移 070 之后为 on（开启）或 off（关闭），pilot、qualification 当作 on；之前为 off 关闭、qualification 单机验收、pilot 试点。</param>
/// <param name="CandidateDevices">许可的设备标识，空值表示全部；迁移 070 之后忽略。</param>
public sealed record AndroidWebRouteRequest(
    string Mode,
    string[]? CandidateDevices);

/// <summary>审核设备、账号与当前移动契约后登记或更新网页绑定。</summary>
/// <param name="NodeId">已登记的宿主节点。</param>
/// <param name="DeviceId">服务端设备标识。</param>
/// <param name="BrowserPackage">实际审核的浏览器包名。</param>
/// <param name="AccountId">同租户同平台的国内账号池标识。</param>
/// <param name="ContractVersion">经过审核的移动页面契约版本。</param>
/// <param name="ContractReviewedAt">实际审核时间。</param>
/// <param name="Enabled">允许探测和派单。</param>
public sealed record AndroidWebBindingRequest(
    string NodeId,
    string DeviceId,
    string BrowserPackage,
    Guid AccountId,
    string ContractVersion,
    DateTimeOffset ContractReviewedAt,
    bool Enabled);

/// <summary>运营核对两类真实题目、完整正文和引用后提交的验收证据。</summary>
/// <param name="ShortCheckId">短题检查标识。</param>
/// <param name="BusinessCheckId">多段业务题检查标识。</param>
/// <param name="RequireCompleteBusinessSources">该业务验收题是否要求读全网页来源。</param>
public sealed record AndroidWebQualificationRequest(
    Guid ShortCheckId,
    Guid BusinessCheckId,
    bool RequireCompleteBusinessSources = false);

/// <summary>设备绑定及其运维证据。</summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="NodeId">宿主节点。</param>
/// <param name="DeviceId">设备标识。</param>
/// <param name="PlatformCode">平台。</param>
/// <param name="BrowserPackage">浏览器包名。</param>
/// <param name="BrowserVersion">实测版本。</param>
/// <param name="Enabled">网页权限是否启用。</param>
/// <param name="DeviceOnline">设备是否在线。</param>
/// <param name="State">派单状态。</param>
/// <param name="AccountAlias">运营账号代号。</param>
/// <param name="ContractVersion">移动契约版本。</param>
/// <param name="ContractReviewedAt">上次契约复核时间。</param>
/// <param name="ObservedAt">最近探测时间。</param>
/// <param name="LastSuccessAt">最近一次真实入库时间。</param>
/// <param name="QualifiedAt">两题验收时间。</param>
/// <param name="CooldownUntil">冷却截止时间。</param>
/// <param name="ActiveTaskId">当前占机任务标识。</param>
/// <param name="ActivePlatformCode">当前占机平台。</param>
/// <param name="Sent14d">近十四天确认已发送数。</param>
/// <param name="Accepted14d">近十四天真实入库数。</param>
/// <param name="Interventions14d">近十四天登录与人工验证事件数。</param>
/// <param name="DeviceBusy">该设备有执行中的任务，其他品牌任务只显示占用状态。</param>
public sealed record AndroidWebBindingView(
    Guid BindingId,
    string NodeId,
    string DeviceId,
    string PlatformCode,
    string BrowserPackage,
    string? BrowserVersion,
    bool Enabled,
    bool DeviceOnline,
    string State,
    string AccountAlias,
    string ContractVersion,
    DateTime? ContractReviewedAt,
    DateTime? ObservedAt,
    DateTime? LastSuccessAt,
    DateTime? QualifiedAt,
    DateTime? CooldownUntil,
    Guid? ActiveTaskId,
    string? ActivePlatformCode,
    int Sent14d,
    int Accepted14d,
    int Interventions14d,
    bool DeviceBusy = false);

/// <summary>保存成功的绑定标识。</summary>
/// <param name="BindingId">绑定标识。</param>
public sealed record AndroidWebBindingSaved(
    Guid BindingId);
