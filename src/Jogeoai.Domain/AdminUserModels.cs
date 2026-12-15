namespace Jogeoai.Domain;

/// <summary>后台用户列表的查询条件；省略的条件不过滤，各条件可以组合使用。</summary>
/// <param name="Q">搜索词：对邮箱和显示名做不区分大小写的包含匹配，最多 200 字符；空串等同于不筛选。</param>
/// <param name="Status">账号状态：active（启用）、disabled（已禁用）、pending（待激活）之一。</param>
/// <param name="IsSystemAdmin">是否为系统管理员。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminUserListQuery(string? Q = null, string? Status = null, bool? IsSystemAdmin = null,
    string? Cursor = null, int? Limit = null);

/// <summary>后台用户列表中的一行。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Email">注册邮箱（规范化后的小写形式）。</param>
/// <param name="DisplayName">显示名；未设置时为空。</param>
/// <param name="Status">账号状态：active（启用）、disabled（已禁用）、pending（待激活）。</param>
/// <param name="IsSystemAdmin">是否为系统管理员。</param>
/// <param name="TenantCount">所属租户数：该用户的成员关系数量，不含已删除的租户。</param>
/// <param name="CreatedAt">注册时间（UTC）。</param>
/// <param name="LastActiveAt">最近活跃时间：该用户全部会话（含已吊销、已过期）最近活跃时间的最大值，精度 60 秒；从未登录为空。</param>
/// <param name="IsLoginLocked">是否处于登录锁定期（连续输错密码后的锁定截止时间晚于当前时间）。</param>
/// <param name="LoginMethods">登录方式：password（有密码）、google（已绑定谷歌账号），可以两者都有；迁移 085 未执行时只看密码。</param>
public sealed record AdminUserListItem(Guid UserId, string Email, string? DisplayName, string Status, bool IsSystemAdmin,
    int TenantCount, DateTimeOffset CreatedAt, DateTimeOffset? LastActiveAt, bool IsLoginLocked, IReadOnlyList<string>? LoginMethods = null);

/// <summary>后台用户列表分页（按注册时间倒序，同一时间按用户标识倒序）。</summary>
/// <param name="Items">本页用户。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminUserPage(IReadOnlyList<AdminUserListItem> Items, string? NextCursor);

/// <summary>后台用户详情。不含密码、密码哈希、任何令牌或令牌哈希。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Email">注册邮箱（规范化后的小写形式）。</param>
/// <param name="DisplayName">显示名；未设置时为空。</param>
/// <param name="Status">账号状态：active（启用）、disabled（已禁用）、pending（待激活）。</param>
/// <param name="IsSystemAdmin">是否为系统管理员。</param>
/// <param name="EmailVerifiedAt">邮箱验证时间（UTC）；未验证时为空。</param>
/// <param name="CreatedAt">注册时间（UTC）。</param>
/// <param name="UpdatedAt">账号最近更新时间（UTC）。</param>
/// <param name="Memberships">全部成员关系（含非 active 的成员关系、已停用或已删除的租户），按加入时间排序。</param>
/// <param name="Sessions">有效会话（未吊销且未过期），按最近活跃时间倒序，最多 100 条。</param>
/// <param name="ActiveSessionCount">有效会话总数（可能大于 <paramref name="Sessions"/> 的条数）。</param>
/// <param name="LoginThrottle">登录频控状态；没有频控记录时为 0 / 空 / 否。</param>
/// <param name="ActiveMcpTokenCount">该用户创建的有效 MCP 访问令牌数量（未吊销且未过期）；禁用账号时会全部吊销。</param>
/// <param name="PasswordReset">最近一次已发出的密码重置请求；没有请求或迁移 073 未执行时为空。</param>
/// <param name="LoginMethods">登录方式：password（有密码）、google（已绑定谷歌账号），可以两者都有；迁移 085 未执行时只看密码。</param>
/// <param name="Google">谷歌绑定信息（脱敏邮箱、绑定时间、最近一次谷歌登录时间）；未绑定或迁移 085 未执行时为空。</param>
public sealed record AdminUserDetailView(Guid UserId, string Email, string? DisplayName, string Status, bool IsSystemAdmin,
    DateTimeOffset? EmailVerifiedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyList<AdminUserMembershipView> Memberships,
    IReadOnlyList<AdminUserSessionView> Sessions, int ActiveSessionCount,
    AdminUserLoginThrottleView LoginThrottle, int ActiveMcpTokenCount, AdminUserPasswordResetView? PasswordReset,
    IReadOnlyList<string>? LoginMethods = null, AdminUserGoogleLinkView? Google = null);

/// <summary>用户的一条租户成员关系。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="TenantName">租户名称。</param>
/// <param name="TenantStatus">租户状态，如 active。</param>
/// <param name="TenantDeleted">租户是否已删除。</param>
/// <param name="Role">成员角色：owner、admin、member、viewer 之一。</param>
/// <param name="MemberStatus">成员状态：active、invited、suspended 之一。</param>
/// <param name="JoinedAt">加入时间（UTC）。</param>
public sealed record AdminUserMembershipView(Guid TenantId, string TenantName, string TenantStatus, bool TenantDeleted,
    string Role, string MemberStatus, DateTimeOffset JoinedAt);

/// <summary>用户的一个有效会话（不含会话令牌及其哈希）。</summary>
/// <param name="SessionId">会话标识；可用于按会话踢下线。</param>
/// <param name="CreatedAt">登录时间（UTC）。</param>
/// <param name="LastSeenAt">最近活跃时间（UTC），精度 60 秒；从未使用时为空。</param>
/// <param name="ExpiresAt">过期时间（UTC）。</param>
/// <param name="CreatedIp">登录时的客户端 IP；未知时为空。</param>
/// <param name="UserAgent">登录时的 User-Agent；未提供时为空。</param>
/// <param name="IsCurrent">是否为当前操作者正在使用的会话。</param>
public sealed record AdminUserSessionView(Guid SessionId, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt,
    DateTimeOffset ExpiresAt, string? CreatedIp, string? UserAgent, bool IsCurrent);

/// <summary>用户的登录频控状态（按注册邮箱统计连续输错密码的次数）。</summary>
/// <param name="ConsecutiveFailures">连续失败次数。</param>
/// <param name="LockedUntil">锁定截止时间（UTC）；未锁定过或已清除时为空。</param>
/// <param name="IsLocked">当前是否处于锁定期（锁定截止时间晚于当前时间）。</param>
public sealed record AdminUserLoginThrottleView(int ConsecutiveFailures, DateTimeOffset? LockedUntil, bool IsLocked);

/// <summary>最近一次已发出的密码重置请求（不含令牌与链接）。</summary>
/// <param name="RequestedAt">发起时间（UTC）。</param>
/// <param name="ExpiresAt">链接过期时间（UTC）。</param>
/// <param name="Status">状态：pending（待使用）、used（已使用）、expired（已过期）、voided（已作废）之一。</param>
/// <param name="Origin">来源：admin（管理员在后台发起）或 self（用户自助申请）；迁移 084 未执行时为空。</param>
public sealed record AdminUserPasswordResetView(DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, string Status, string? Origin = null);

/// <summary>禁用或启用账号的请求。</summary>
/// <param name="Status">目标状态：active（启用）或 disabled（禁用）；缺失或其他值返回 400 INVALID_STATUS。</param>
/// <param name="Reason">操作原因（必填），去掉首尾空白后 1–500 字符；缺失、全空白或超长返回 400 INVALID_REASON。</param>
public sealed record AdminUserStatusRequest(string? Status, string? Reason);

/// <summary>强制踢下线的请求。</summary>
/// <param name="Scope">范围（必填）：all（该用户全部有效会话）或 session（指定会话）；缺失或其他值返回 400 INVALID_SCOPE。</param>
/// <param name="SessionId">范围为 session 时必填（缺失返回 400 SESSION_ID_REQUIRED）；范围为 all 时不能提供（返回 400 INVALID_SCOPE）。</param>
/// <param name="Reason">操作原因（可选），最多 500 字符，超长返回 400 INVALID_REASON。</param>
public sealed record AdminUserSessionsRevokeRequest(string? Scope, Guid? SessionId = null, string? Reason = null);

/// <summary>只含可选原因的请求体（解除登录锁定、发送密码重置链接共用）；不带请求体的调用同样有效。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，超长返回 400 INVALID_REASON。</param>
public sealed record AdminUserReasonRequest(string? Reason = null);

/// <summary>授予或撤销系统管理员的请求。</summary>
/// <param name="IsSystemAdmin">目标值（必填）：true 授予、false 撤销；缺失返回 400 IS_SYSTEM_ADMIN_REQUIRED。</param>
/// <param name="Reason">操作原因（必填），去掉首尾空白后 1–500 字符；缺失、全空白或超长返回 400 INVALID_REASON。</param>
public sealed record AdminUserSystemAdminRequest(bool? IsSystemAdmin, string? Reason);

/// <summary>用户凭重置链接设置新密码的请求（免登录）。</summary>
/// <param name="Token">重置链接中的令牌（链接片段 #token= 之后的部分），最多 128 字符。</param>
/// <param name="NewPassword">新密码，8–128 个字符（与注册规则相同）。</param>
public sealed record PasswordResetConfirmRequest(string? Token, string? NewPassword);

/// <summary>忘记密码时申请重置邮件的请求（免登录）。</summary>
/// <param name="Email">注册邮箱；只校验格式，不论是否注册都返回相同的响应。</param>
public sealed record PasswordResetSelfRequest(string? Email);

/// <summary>
/// 申请已受理（202）。不论邮箱是否注册、账号状态如何，响应都完全相同；只有 active 账号会真正收到邮件。
/// </summary>
/// <param name="ResendAfterSeconds">建议前端等待多少秒后才允许再次申请：60。</param>
public sealed record PasswordResetRequestAccepted(int ResendAfterSeconds);

/// <summary>已登录用户修改密码的请求。</summary>
/// <param name="CurrentPassword">当前密码。</param>
/// <param name="NewPassword">新密码，8–128 个字符（与注册规则相同），不能与当前密码相同。</param>
public sealed record PasswordChangeRequest(string? CurrentPassword, string? NewPassword);

/// <summary>禁用 / 启用账号的结果。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Status">操作后的账号状态：active 或 disabled。</param>
/// <param name="Changed">是否实际发生变化；提交与当前相同的状态时为 false（不做任何改动，不写审计）。</param>
/// <param name="RevokedSessionCount">本次吊销的有效会话数（只有禁用会吊销）。</param>
/// <param name="RevokedMcpTokenCount">本次吊销的该用户创建的有效 MCP 访问令牌数（只有禁用会吊销）。</param>
public sealed record AdminUserStatusResult(Guid UserId, string Status, bool Changed, int RevokedSessionCount, int RevokedMcpTokenCount);

/// <summary>强制踢下线的结果。</summary>
/// <param name="RevokedSessionCount">实际吊销的会话数；为 0 时不写审计。</param>
public sealed record AdminUserSessionsRevokeResult(int RevokedSessionCount);

/// <summary>解除登录锁定的结果。</summary>
/// <param name="Changed">是否实际清除了失败次数或锁定；没有频控记录或本来未锁定时为 false（不写审计）。</param>
public sealed record AdminUserUnlockResult(bool Changed);

/// <summary>发送密码重置链接的结果；链接与令牌不在响应中返回。</summary>
/// <param name="ExpiresAt">链接过期时间（UTC），发出后 30 分钟。</param>
public sealed record AdminUserPasswordResetResult(DateTimeOffset ExpiresAt);

/// <summary>授予 / 撤销系统管理员的结果。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="IsSystemAdmin">操作后是否为系统管理员。</param>
/// <param name="Changed">是否实际发生变化；提交与当前相同的值时为 false（不写审计）。</param>
public sealed record AdminUserSystemAdminResult(Guid UserId, bool IsSystemAdmin, bool Changed);
