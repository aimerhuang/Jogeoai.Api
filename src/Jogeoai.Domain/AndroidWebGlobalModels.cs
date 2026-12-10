namespace Jogeoai.Domain;

/// <summary>
/// 安卓网页绑定的阶段（design 第 8 节）。页面据此显示「止于哪个阶段」。按顺序取第一个成立的：
/// pending_approval → paused → platform_paused → not_declared → device_offline → identity_mismatch →
/// login_required / challenge_required / rate_limited / page_unreadable / contract_invalid → probe_expired →
/// account_unavailable → verifying → ready。
/// </summary>
public static class AndroidWebBindingStages
{
    /// <summary>派单前要处理的会话状态，原样作为阶段。</summary>
    private static readonly string[] SessionStages = ["login_required", "challenge_required", "rate_limited", "page_unreadable", "contract_invalid"];

    /// <summary>由绑定、设备、平台和账号的当前事实推出阶段。</summary>
    /// <param name="input">阶段推导所需的事实。</param>
    public static string Derive(AndroidWebStageInput input)
    {
        if (!input.Approved) return "pending_approval";
        if (!input.Enabled) return "paused";
        if (input.PlatformPaused) return "platform_paused";
        if (!input.Declared) return "not_declared";
        if (!input.DeviceOnline || input.SessionState == "device_offline") return "device_offline";
        if (input.SessionState == "identity_mismatch") return "identity_mismatch";
        if (SessionStages.Contains(input.SessionState)) return input.SessionState;
        // 绑定自身的限流冷却与契约复核时间缺失 / 在未来也不能派单，归入对应的会话类阶段。
        if (input.BindingCoolingDown) return "rate_limited";
        if (!input.ContractReviewed) return "contract_invalid";
        if (input.SessionState != "ready" || !input.ProbeFresh) return "probe_expired";
        if (!(input.AccountStatus == "active" || input.AccountStatus == "cooling" && input.AccountCooldownDue)) return "account_unavailable";
        return input.Qualified ? "ready" : "verifying";
    }

    /// <summary>
    /// 没有绑定的格子显示「未上报」的原因，按顺序取第一个成立的：terminal_offline（终端失联）、collector_outdated（采集端不支持上报，
    /// 网页协议低于 2）、device_over_quota（模拟器超出终端设备配额）、platform_unsupported（不支持的平台）、site_not_declared（终端没有声明这个网站）。
    /// </summary>
    /// <param name="terminalOnline">终端是否在失联阈值内出现过。</param>
    /// <param name="webProtocol">终端自报的网页协议，旧采集端为空。</param>
    /// <param name="ignoredReason">最近一次心跳里该设备 × 网站被拒的原因，没有时为空。</param>
    public static string EmptyReason(bool terminalOnline, int? webProtocol, string? ignoredReason)
    {
        if (!terminalOnline) return "terminal_offline";
        if (webProtocol is null or < 2) return "collector_outdated";
        return ignoredReason is "device_over_quota" or "platform_unsupported" ? ignoredReason : "site_not_declared";
    }
}

/// <summary>阶段推导所需的事实。</summary>
/// <param name="Approved">已批准（approved_at 非空）。</param>
/// <param name="Enabled">已启用（未被管理员暂停）。</param>
/// <param name="PlatformPaused">平台熔断中。</param>
/// <param name="Declared">终端仍在声明这个网站（未撤回）。</param>
/// <param name="DeviceOnline">终端启用、设备在线且在设备新鲜度内。</param>
/// <param name="SessionState">最近一次探测或上报的会话状态。</param>
/// <param name="ContractReviewed">契约复核时间非空且不在未来。</param>
/// <param name="BindingCoolingDown">绑定自身在限流冷却中。</param>
/// <param name="ProbeFresh">最近一次探测在探测新鲜度内。</param>
/// <param name="AccountStatus">账号状态：active、cooling、needs_verification、disabled。</param>
/// <param name="AccountCooldownDue">账号冷却已到期（领取时会恢复为 active）。</param>
/// <param name="Qualified">已通过自动验证。</param>
public sealed record AndroidWebStageInput(bool Approved, bool Enabled, bool PlatformPaused, bool Declared, bool DeviceOnline,
    string SessionState, bool ContractReviewed, bool BindingCoolingDown, bool ProbeFresh, string AccountStatus, bool AccountCooldownDue,
    bool Qualified);

/// <summary>全局绑定矩阵（系统管理员）。</summary>
/// <param name="ServerTime">服务器读取时间（UTC）。</param>
/// <param name="Platforms">矩阵的列：安卓网页支持的平台，按固定顺序。</param>
/// <param name="Terminals">全部未吊销凭证的终端（含停用和只跑 App 的终端）。</param>
public sealed record AndroidWebMatrix(DateTime ServerTime, IReadOnlyList<string> Platforms, IReadOnlyList<AndroidWebTerminalRow> Terminals);

/// <summary>矩阵里的一个终端。</summary>
/// <param name="NodeId">终端标识。</param>
/// <param name="DisplayName">终端显示名，没有时为空。</param>
/// <param name="Status">终端状态（active 等）。</param>
/// <param name="Online">终端是否在失联阈值内出现过。</param>
/// <param name="LastSeenAt">最近一次出现时间。</param>
/// <param name="WebProtocol">终端自报的网页协议；为空或 1 表示采集端不支持网站上报。</param>
/// <param name="Devices">模拟器行：App 绑定的设备、已登记的设备和网页绑定的设备，加上最近一次心跳里因超出配额未登记的模拟器。</param>
/// <param name="IgnoredDevices">最近一次心跳里被拒的模拟器及原因。</param>
/// <param name="IgnoredSites">最近一次心跳里被拒的网站声明及原因（含不在矩阵列里的平台）。</param>
public sealed record AndroidWebTerminalRow(string NodeId, string? DisplayName, string Status, bool Online, DateTime? LastSeenAt, int? WebProtocol,
    IReadOnlyList<AndroidWebDeviceRow> Devices, IReadOnlyList<AppIgnoredDevice> IgnoredDevices, IReadOnlyList<AndroidWebIgnoredSiteView> IgnoredSites);

/// <summary>最近一次心跳里被拒的网站声明。</summary>
/// <param name="DeviceId">模拟器标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Reason">原因：device_over_quota、invalid_device、platform_unsupported、duplicate_site、invalid_site。</param>
public sealed record AndroidWebIgnoredSiteView(string? DeviceId, string? PlatformCode, string Reason);

/// <summary>矩阵里的一台模拟器。</summary>
/// <param name="DeviceId">模拟器标识。</param>
/// <param name="Registered">是否已登记（有设备行或绑定）；超出终端设备配额未登记的模拟器为否。</param>
/// <param name="Online">模拟器在线且在设备新鲜度内。</param>
/// <param name="DetailState">详细状态（ready、booting 等），没有时为空。</param>
/// <param name="LastReportedAt">最近一次观测时间。</param>
/// <param name="Sites">按矩阵列顺序的格子。</param>
public sealed record AndroidWebDeviceRow(string DeviceId, bool Registered, bool Online, string? DetailState, DateTime? LastReportedAt,
    IReadOnlyList<AndroidWebMatrixCell> Sites);

/// <summary>矩阵的一个格子：一台模拟器上的一个网站。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Binding">该设备 × 网站的绑定，没有时为空。</param>
/// <param name="EmptyReason">没有绑定时「未上报」的原因：terminal_offline、collector_outdated、device_over_quota、platform_unsupported、site_not_declared。</param>
/// <param name="IgnoredReason">最近一次心跳里该网站被拒的原始原因，没有时为空。</param>
public sealed record AndroidWebMatrixCell(string PlatformCode, AndroidWebGlobalBinding? Binding, string? EmptyReason, string? IgnoredReason);

/// <summary>全局视图里的一条绑定。</summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="Stage">阶段，见 <see cref="AndroidWebBindingStages"/>。</param>
/// <param name="Enabled">已启用。</param>
/// <param name="Approved">已批准。</param>
/// <param name="Shared">所有品牌共用；否表示只服务原品牌的存量绑定。</param>
/// <param name="OriginalSiteId">存量绑定的原品牌，共享绑定为空。</param>
/// <param name="Source">来源：operator（管理员登记的存量）或 node（终端上报）。</param>
/// <param name="AccountId">账号标识。</param>
/// <param name="AccountLabel">账号代号。</param>
/// <param name="AccountStatus">账号状态：active、cooling、needs_verification、disabled。</param>
/// <param name="BrowserPackage">浏览器包名（身份基准）。</param>
/// <param name="BrowserVersion">最近探测到的浏览器版本。</param>
/// <param name="ContractVersion">当前契约版本。</param>
/// <param name="ContractReviewedAt">契约复核时间。</param>
/// <param name="SessionState">最近一次探测或上报的会话状态。</param>
/// <param name="ObservedAt">最近一次探测时间。</param>
/// <param name="QualifiedAt">最近一次自动验证通过的时间，未验证时为空。</param>
/// <param name="VerifySourceStatus">验证题的来源读取状态（complete 以外表示来源未读全）。</param>
/// <param name="DeclaredAt">终端最近一次声明时间。</param>
/// <param name="UndeclaredAt">终端撤回声明的时间，声明中为空。</param>
/// <param name="LastSuccessAt">最近一次入库时间。</param>
/// <param name="CooldownUntil">绑定或账号的冷却截止时间。</param>
/// <param name="Verify">自动验证进度，只在 stage 为 verifying 时提供。</param>
public sealed record AndroidWebGlobalBinding(Guid BindingId, string Stage, bool Enabled, bool Approved, bool Shared, Guid? OriginalSiteId,
    string Source, Guid AccountId, string AccountLabel, string AccountStatus, string BrowserPackage, string? BrowserVersion,
    string ContractVersion, DateTime? ContractReviewedAt, string SessionState, DateTime? ObservedAt, DateTime? QualifiedAt,
    string? VerifySourceStatus, DateTime? DeclaredAt, DateTime? UndeclaredAt, DateTime? LastSuccessAt, DateTime? CooldownUntil,
    AndroidWebVerifyProgress? Verify);

/// <summary>自动验证进度。</summary>
/// <param name="Attempts">本轮验证已失败的次数。</param>
/// <param name="InFlight">是否有在途的验证题。</param>
/// <param name="LastFailedStage">上次失败止于的阶段：not_started、before_send、after_send、read_answer、result_mismatch。</param>
/// <param name="LastFailedAt">上次失败时间。</param>
/// <param name="NextAttemptAt">下次允许建验证题的时间，为空表示随时。</param>
public sealed record AndroidWebVerifyProgress(int Attempts, bool InFlight, string? LastFailedStage, DateTime? LastFailedAt, DateTime? NextAttemptAt);

/// <summary>绑定管理操作的结果。</summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="Enabled">操作后是否启用。</param>
/// <param name="Approved">操作后是否已批准。</param>
/// <param name="Changed">本次是否实际改变了状态（没有变化时不写审计事件）。</param>
public sealed record AndroidWebBindingChange(Guid BindingId, bool Enabled, bool Approved, bool Changed);

/// <summary>确认身份并重新验证、或立即重试验证的请求，可以省略。</summary>
/// <param name="BrowserPackage">
/// 身份不符时确认的新浏览器包名（成为新的身份基准），可省略：省略时采用终端最近一次心跳声明的包名；
/// 都没有时保留原基准，只解除身份不符。
/// </param>
public sealed record AndroidWebReverifyRequest(string? BrowserPackage = null);

/// <summary>安卓网页账号（全局，不属于任何品牌）。</summary>
/// <param name="AccountId">账号标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Label">账号代号。</param>
/// <param name="Status">状态：active、cooling、needs_verification、disabled。</param>
/// <param name="StatusChangedAt">状态最近一次变化的时间。</param>
/// <param name="HourlyQuota">每小时最多领取次数。</param>
/// <param name="DailyQuota">每 24 小时最多领取次数。</param>
/// <param name="MinIntervalSeconds">两次领取的最小间隔（秒）。</param>
/// <param name="CooldownUntil">限流冷却截止时间。</param>
/// <param name="LastLeasedAt">最近一次领取时间。</param>
/// <param name="Leases1h">近 1 小时领取次数（各品牌合计）。</param>
/// <param name="Leases24h">近 24 小时领取次数（各品牌合计）。</param>
/// <param name="Bindings">使用该账号的绑定数。</param>
/// <param name="CreatedBy">建立来源：migration-070、operator、node:{终端}。</param>
public sealed record AndroidWebAccountView(Guid AccountId, string PlatformCode, string Label, string Status, DateTime StatusChangedAt,
    int HourlyQuota, int DailyQuota, int MinIntervalSeconds, DateTime? CooldownUntil, DateTime? LastLeasedAt, int Leases1h, int Leases24h,
    int Bindings, string CreatedBy);

/// <summary>修改安卓网页账号。省略的字段不变。</summary>
/// <param name="Status">active（启用，同时清除冷却和待人工验证）或 disabled（停用）。</param>
/// <param name="HourlyQuota">每小时最多领取次数，1–60。</param>
/// <param name="DailyQuota">每 24 小时最多领取次数，1–1000，且不小于每小时次数。</param>
/// <param name="MinIntervalSeconds">两次领取的最小间隔（秒），0–86400。</param>
public sealed record AndroidWebAccountUpdate(string? Status = null, int? HourlyQuota = null, int? DailyQuota = null, int? MinIntervalSeconds = null);

/// <summary>全局近十四天实绩，按设备和平台；验证题单列，不计入正式任务。</summary>
/// <param name="NodeId">终端标识。</param>
/// <param name="DeviceId">模拟器标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="FormalAttempts">正式任务的领取次数。</param>
/// <param name="FormalSent">正式任务确认发送的次数。</param>
/// <param name="FormalAccepted">正式任务入库的次数。</param>
/// <param name="LoginEvents">正式任务执行中遇到登录的次数。</param>
/// <param name="ChallengeEvents">正式任务执行中遇到人工验证的次数。</param>
/// <param name="VerificationAttempts">验证题的领取次数。</param>
/// <param name="VerificationAccepted">验证题入库的次数。</param>
public sealed record AndroidWebDeviceMetrics(string NodeId, string DeviceId, string PlatformCode, int FormalAttempts, int FormalSent,
    int FormalAccepted, int LoginEvents, int ChallengeEvents, int VerificationAttempts, int VerificationAccepted);
