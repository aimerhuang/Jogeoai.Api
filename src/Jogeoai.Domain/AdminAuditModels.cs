using System.Text.Json;

namespace Jogeoai.Domain;

/// <summary>后台写操作的操作人上下文：系统管理员用户、客户端 IP 与 User-Agent（迁移 072 审计记录的来源字段）。</summary>
/// <param name="UserId">操作的系统管理员用户标识；业务表里原有的 actor / updated_by 列也写这个值。</param>
/// <param name="ClientIp">客户端 IP（经受信转发头处理后的连接地址；IPv4 映射的 IPv6 地址已转回 IPv4）；未知时为空。</param>
/// <param name="UserAgent">User-Agent，已去除控制字符并截断到 512 字符；未提供时为空。</param>
public sealed record AdminActor(Guid UserId, string? ClientIp, string? UserAgent);

/// <summary>
/// 一条待写入的后台审计记录。<paramref name="Before"/> / <paramref name="After"/> 只能是各动作专用的白名单摘要，
/// 不得传入请求对象或包含密码、会话 Token、卡密明文 / 哈希 / 末 4 位、Provider 凭据的对象。
/// </summary>
/// <param name="Actor">操作人上下文。</param>
/// <param name="Action">动作码，见 <see cref="AdminAuditActions"/>。</param>
/// <param name="TargetType">目标类型，见 <see cref="AdminAuditTargetTypes"/>。</param>
/// <param name="TargetId">目标标识（GUID、引擎代码、渠道代码或套餐编码），最多 128 字符。</param>
/// <param name="TenantId">关联租户；全局操作为空。</param>
/// <param name="Reason">操作原因（已规范化，最多 500 字符）；未提供时为空。</param>
/// <param name="Before">变更前的白名单摘要；没有时为空。</param>
/// <param name="After">变更后的白名单摘要；没有时为空。</param>
public sealed record AdminAuditEntry(AdminActor Actor, string Action, string TargetType, string TargetId, Guid? TenantId,
    string? Reason, object? Before, object? After);

/// <summary>后台审计动作码。</summary>
public static class AdminAuditActions
{
    /// <summary>批量生成卡密。</summary>
    public const string PlanCodeBatchCreate = "plan_code.batch_create";

    /// <summary>作废卡密。</summary>
    public const string PlanCodeRevoke = "plan_code.revoke";

    /// <summary>为租户指派订阅套餐。</summary>
    public const string SubscriptionAssign = "subscription.assign";

    /// <summary>修改套餐目录。</summary>
    public const string PlanUpdate = "plan.update";

    /// <summary>为租户发放积分。</summary>
    public const string CreditGrant = "credit.grant";

    /// <summary>修改采集模型全系统显示开关。</summary>
    public const string ModelVisibilitySet = "feature_flag.model_visibility.set";

    /// <summary>修改采集渠道全局开关。</summary>
    public const string CollectionChannelSet = "feature_flag.collection_channel.set";

    /// <summary>修改 App 平台的深度思考开关（迁移 075；目标为平台代码）。</summary>
    public const string AppAnswerModeControlSet = "feature_flag.app_answer_mode_control.set";

    /// <summary>对用到某个采集模型、今天还没采到的品牌各补采一次（后台「模型配置」的「补采今日」；目标为引擎代码，摘要只含计数）。</summary>
    public const string ModelBackfillToday = "collection.model_backfill_today";

    /// <summary>后台「全局补采」：对全部活动品牌补采当前周期还缺的组合（目标为 feature_flag / all，摘要只含计数）。</summary>
    public const string GlobalBackfillToday = "collection.global_backfill_today";

    /// <summary>禁用用户账号（同时吊销其有效会话、创建的有效 MCP 令牌，作废未使用的重置链接）。</summary>
    public const string UserDisable = "user.disable";

    /// <summary>启用用户账号。</summary>
    public const string UserEnable = "user.enable";

    /// <summary>强制踢下线（吊销用户的全部或指定会话）。</summary>
    public const string UserSessionsRevoke = "user.sessions.revoke";

    /// <summary>解除用户的登录锁定。</summary>
    public const string UserLoginUnlock = "user.login.unlock";

    /// <summary>向用户发送密码重置链接。</summary>
    public const string UserPasswordResetSend = "user.password_reset.send";

    /// <summary>授予系统管理员。</summary>
    public const string UserSystemAdminGrant = "user.system_admin.grant";

    /// <summary>撤销系统管理员。</summary>
    public const string UserSystemAdminRevoke = "user.system_admin.revoke";

    /// <summary>冻结租户（只读冻结）。</summary>
    public const string TenantFreeze = "tenant.freeze";

    /// <summary>恢复已冻结的租户。</summary>
    public const string TenantUnfreeze = "tenant.unfreeze";

    /// <summary>把已有注册用户加入租户。</summary>
    public const string TenantMemberAdd = "tenant.member.add";

    /// <summary>调整租户成员的角色。</summary>
    public const string TenantMemberRoleChange = "tenant.member.role_change";

    /// <summary>停用租户成员（同时吊销其在该租户创建的有效 MCP 令牌）。</summary>
    public const string TenantMemberSuspend = "tenant.member.suspend";

    /// <summary>恢复已停用的租户成员。</summary>
    public const string TenantMemberRestore = "tenant.member.restore";

    /// <summary>启用或暂停公开榜单。</summary>
    public const string PublicRankingStatusSet = "public_ranking.status.set";

    /// <summary>公开榜单新增品牌。</summary>
    public const string PublicRankingBrandCreate = "public_ranking.brand.create";

    /// <summary>公开榜单修改品牌（显示名、别名、移出、恢复）。</summary>
    public const string PublicRankingBrandUpdate = "public_ranking.brand.update";

    /// <summary>公开榜单整体替换排除词。</summary>
    public const string PublicRankingExclusionsSet = "public_ranking.exclusions.set";

    /// <summary>公开榜单新增问题。</summary>
    public const string PublicRankingQuestionCreate = "public_ranking.question.create";

    /// <summary>公开榜单修改问题（文本、分类、示例标记、停用、恢复）。</summary>
    public const string PublicRankingQuestionUpdate = "public_ranking.question.update";

    /// <summary>发布榜单的一期。</summary>
    public const string PublicRankingEditionPublish = "public_ranking.edition.publish";

    /// <summary>下线榜单的一期。</summary>
    public const string PublicRankingEditionWithdraw = "public_ranking.edition.withdraw";

    /// <summary>重新计算榜单的一期。</summary>
    public const string PublicRankingEditionRecompute = "public_ranking.edition.recompute";

    /// <summary>重新采集榜单的一期。</summary>
    public const string PublicRankingEditionRecollect = "public_ranking.edition.recollect";

    /// <summary>放弃榜单的一期。</summary>
    public const string PublicRankingEditionDiscard = "public_ranking.edition.discard";

    /// <summary>系统管理员进入租户的只读视角（创建视图会话，含续期；迁移 077，目标为视图会话）。</summary>
    public const string ImpersonationViewStart = "impersonation.view_start";

    /// <summary>系统管理员主动结束只读视角（结束视图会话；迁移 077，目标为视图会话）。</summary>
    public const string ImpersonationViewEnd = "impersonation.view_end";

    /// <summary>审核通过一个未分类引用域名，规则写入来源域名字典（迁移 078，目标为候选域名）。</summary>
    public const string CitationDomainApprove = "citation_domain.approve";

    /// <summary>驳回一个未分类引用域名的识别建议（迁移 078）。</summary>
    public const string CitationDomainReject = "citation_domain.reject";

    /// <summary>把一个未分类引用域名退回待识别（迁移 078）。</summary>
    public const string CitationDomainRequeue = "citation_domain.requeue";

    /// <summary>
    /// 修改后台「登录方式」页面的谷歌登录配置（迁移 085）；目标类型 <see cref="AdminAuditTargetTypes.FeatureFlag"/>，
    /// 目标 ID <c>auth_provider.google</c>；摘要只有开关、客户端 ID、回调地址与密钥提示，不含密钥。
    /// </summary>
    public const string AuthProviderGoogleUpdate = "auth_provider.google.update";

    /// <summary>
    /// 修改后台「系统设置」的监控轮次时刻（迁移 087）；目标类型 <see cref="AdminAuditTargetTypes.FeatureFlag"/>，
    /// 目标 ID <c>monitoring_round_times</c>；摘要为每日监控时刻（mainLocalTime），after 另带本次对齐的计划数与调整截止的任务数。
    /// </summary>
    public const string MonitoringRoundTimesUpdate = "monitoring_round_times.update";

    /// <summary>
    /// 修改一个国内平台的主备渠道（迁移 093）；目标类型 <see cref="AdminAuditTargetTypes.FeatureFlag"/>，目标 ID 为平台代码；摘要为改动前后的主备设置。
    /// </summary>
    public const string PlatformRouteSet = "collection_route.set";

    /// <summary>
    /// 修改主渠道转备用的切换时刻（迁移 093）；目标类型 <see cref="AdminAuditTargetTypes.FeatureFlag"/>，目标 ID <c>collection_route_settings</c>；
    /// 摘要为改动前后的小时数。
    /// </summary>
    public const string PlatformRouteSettingsSet = "collection_route_settings.set";

    /// <summary>把系统告警标记为已处理（迁移 095）；目标类型 <see cref="AdminAuditTargetTypes.SystemAlert"/>，目标 ID 为告警标识。</summary>
    public const string SystemAlertResolve = "system_alert.resolve";

    /// <summary>重新打开已处理的系统告警（迁移 095）；目标同 <see cref="SystemAlertResolve"/>。</summary>
    public const string SystemAlertReopen = "system_alert.reopen";
}

/// <summary>后台审计目标类型白名单（与迁移 072 的 CHECK 约束一致；collector 由迁移 074 加入，public_ranking 由迁移 076 加入，citation_domain 由迁移 078 加入，system_alert 由迁移 095 加入）。</summary>
public static class AdminAuditTargetTypes
{
    /// <summary>用户（后台用户管理）。</summary>
    public const string User = "user";

    /// <summary>租户。</summary>
    public const string Tenant = "tenant";

    /// <summary>品牌站点（本期没有写入方，预留）。</summary>
    public const string Site = "site";

    /// <summary>积分账本记录。</summary>
    public const string Credit = "credit";

    /// <summary>租户订阅。</summary>
    public const string Subscription = "subscription";

    /// <summary>功能开关（模型显示开关、采集渠道开关）与全局登录方式配置（谷歌登录，目标 ID auth_provider.google）。</summary>
    public const string FeatureFlag = "feature_flag";

    /// <summary>系统管理员的跨租户只读视角（视图会话，迁移 077）：目标 ID 为视图会话 ID，租户为被查看的租户。不是可写的代登录。</summary>
    public const string Impersonation = "impersonation";

    /// <summary>套餐目录。</summary>
    public const string Plan = "plan";

    /// <summary>卡密或卡密批次。</summary>
    public const string PlanCode = "plan_code";

    /// <summary>采集终端或采集平台（迁移 074 起合法；原写入方安卓网页采集已于 2026-12-11 下线，现无写入方，保留以与库内约束一致）。</summary>
    public const string Collector = "collector";

    /// <summary>公开榜单或榜单的一期（迁移 076 起合法）。</summary>
    public const string PublicRanking = "public_ranking";

    /// <summary>未分类引用域名的识别候选（迁移 078 起合法），目标标识为候选域名。</summary>
    public const string CitationDomain = "citation_domain";

    /// <summary>系统告警（迁移 095 起合法），目标标识为告警 ID。</summary>
    public const string SystemAlert = "system_alert";

    /// <summary>全部合法目标类型。</summary>
    public static IReadOnlyList<string> All { get; } = [User, Tenant, Site, Credit, Subscription, FeatureFlag, Impersonation, Plan, PlanCode, Collector,
        PublicRanking, CitationDomain, SystemAlert];

    /// <summary>是否为白名单内的目标类型（区分大小写，均为小写）。</summary>
    /// <param name="value">目标类型。</param>
    public static bool IsKnown(string? value) => value is not null && All.Contains(value, StringComparer.Ordinal);
}

/// <summary>后台写操作的原因规则（可选原因与必填原因）。</summary>
public static class AdminAuditReason
{
    /// <summary>原因最大长度（字符）。</summary>
    public const int MaxLength = 500;

    /// <summary>必填原因：去掉首尾空白后必须为 1–500 字符；缺失、全空白或超长抛出 400 INVALID_REASON。</summary>
    /// <param name="reason">请求中的原因。</param>
    public static string NormalizeRequired(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength)
            throw new CollectorStoreException("INVALID_REASON", $"请填写操作原因（1–{MaxLength} 字符）。", 400);
        return trimmed;
    }

    /// <summary>可选原因：去掉首尾空白，空串视为空；超过 500 字符抛出 400 INVALID_REASON。</summary>
    /// <param name="reason">请求中的原因。</param>
    public static string? NormalizeOptional(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > MaxLength)
            throw new CollectorStoreException("INVALID_REASON", $"操作原因最多 {MaxLength} 字符。", 400);
        return trimmed;
    }
}

/// <summary>作废卡密的可选请求体；不带请求体的调用仍然有效。</summary>
/// <param name="Reason">作废原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record PlanCodeRevokeRequest(string? Reason = null);

/// <summary>后台审计日志查询条件；省略的条件不过滤。</summary>
/// <param name="ActorUserId">操作人用户标识。</param>
/// <param name="Action">动作码（精确匹配），如 credit.grant。</param>
/// <param name="TenantId">关联租户。</param>
/// <param name="TargetType">目标类型；必须在白名单内。</param>
/// <param name="TargetId">目标标识；只能与 <paramref name="TargetType"/> 一起使用。</param>
/// <param name="From">起始时间（含）。</param>
/// <param name="To">结束时间（不含）。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminAuditLogQuery(Guid? ActorUserId = null, string? Action = null, Guid? TenantId = null, string? TargetType = null,
    string? TargetId = null, DateTimeOffset? From = null, DateTimeOffset? To = null, string? Cursor = null, int Limit = 50);

/// <summary>审计记录的操作人。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="DisplayName">显示名；用户已删除或未设置时为空。</param>
/// <param name="Email">邮箱；用户已删除时为空。</param>
public sealed record AdminAuditActorView(Guid UserId, string? DisplayName, string? Email);

/// <summary>一条后台审计记录。</summary>
/// <param name="Id">事件标识。</param>
/// <param name="OccurredAt">写入时间（UTC）。</param>
/// <param name="Actor">操作人。</param>
/// <param name="Action">动作码。</param>
/// <param name="TargetType">目标类型。</param>
/// <param name="TargetId">目标标识。</param>
/// <param name="TenantId">关联租户；全局操作为空。</param>
/// <param name="TenantName">关联租户名称；租户已删除或全局操作时为空。</param>
/// <param name="Reason">操作原因；未填写时为空。</param>
/// <param name="ClientIp">客户端 IP。</param>
/// <param name="UserAgent">User-Agent（最多 512 字符）。</param>
/// <param name="Before">变更前的白名单摘要（JSON 对象）；没有时为空。</param>
/// <param name="After">变更后的白名单摘要（JSON 对象）；没有时为空。</param>
public sealed record AdminAuditLogView(Guid Id, DateTimeOffset OccurredAt, AdminAuditActorView Actor, string Action, string TargetType,
    string TargetId, Guid? TenantId, string? TenantName, string? Reason, string? ClientIp, string? UserAgent, JsonElement? Before,
    JsonElement? After);

/// <summary>后台审计日志分页（按写入顺序倒序）。</summary>
/// <param name="Items">本页记录。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminAuditLogPage(IReadOnlyList<AdminAuditLogView> Items, string? NextCursor);
