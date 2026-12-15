using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>邮箱密码注册请求。</summary>
/// <param name="Email">登录邮箱。</param>
/// <param name="Password">登录密码。</param>
/// <param name="EmailCode">发送到该邮箱的 6 位注册验证码。</param>
/// <param name="DisplayName">团队和用户显示名称。</param>
/// <param name="InviteCode">
/// 可选邀请码（来自邀请链接）。有效时记录邀请关系，并按规则给邀请方团队发放一次奖励积分（依赖迁移 082）；
/// 无效、不存在或迁移未执行时忽略，注册照常成功。
/// </param>
public sealed record RegisterRequest(string Email, string Password, string EmailCode, string? DisplayName = null,
    string? InviteCode = null);

/// <summary>发送注册邮箱验证码。</summary>
/// <param name="Email">待验证的注册邮箱。</param>
public sealed record SendRegistrationCodeRequest(string Email);

/// <summary>验证码邮件已发送；不返回验证码本身。</summary>
/// <param name="ExpiresAt">验证码过期时间。</param>
/// <param name="ResendAfterSeconds">再次发送前应等待的秒数。</param>
public sealed record RegistrationCodeSentView(DateTimeOffset ExpiresAt, int ResendAfterSeconds);

/// <summary>邮箱密码登录请求。</summary>
/// <param name="Email">登录邮箱。</param>
/// <param name="Password">登录密码。</param>
public sealed record LoginRequest(string Email, string Password);

/// <summary>保存会话时记录的客户端信息。</summary>
/// <param name="IpAddress">客户端 IP 地址。</param>
/// <param name="UserAgent">客户端 User-Agent。</param>
public sealed record SessionMetadata(string? IpAddress = null, string? UserAgent = null);

/// <summary>租户成员摘要。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="TenantName">租户名称。</param>
/// <param name="Role">成员角色。</param>
/// <param name="Status">成员状态。</param>
/// <param name="TenantStatus">租户状态：active（正常）或 frozen（已冻结）。冻结的团队照常可读，租户侧写操作返回 403 TENANT_FROZEN。</param>
public sealed record TenantMembershipView(Guid TenantId, string TenantName, string Role, string Status,
    string TenantStatus = TenantStatuses.Active);

/// <summary>已登录用户摘要。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Email">规范化登录邮箱。</param>
/// <param name="DisplayName">显示名称。</param>
/// <param name="Status">用户状态。</param>
/// <param name="Memberships">用户所属的有效租户（成员关系 active，租户未删除且状态为 active 或 frozen）；冻结的团队也在其中，以 TenantStatus 区分。</param>
/// <param name="IsSystemAdmin">是否为系统管理员；决定前端是否显示兑换码管理等管理员入口。</param>
/// <param name="HasPassword">
/// 账号是否设置了密码。只用谷歌注册的账号为 false：不能用密码登录、不能修改密码（应通过「忘记密码」设置），也不能解绑谷歌账号。
/// </param>
/// <param name="Google">
/// 谷歌账号绑定状态。<c>GET /auth/me</c>、登录与注册响应总是返回；迁移 085 未执行时为未绑定。
/// </param>
public sealed record AuthUserView(Guid UserId, string Email, string? DisplayName, string Status,
    IReadOnlyList<TenantMembershipView> Memberships, bool IsSystemAdmin = false, bool HasPassword = true, GoogleLinkView? Google = null);

/// <summary>注册或登录成功后的会话响应。</summary>
/// <param name="SessionToken">
/// 会话令牌，仅当请求头 <c>X-Jogeoai-Session-Delivery: token</c>（非浏览器客户端）时返回，之后以 <c>Authorization: Bearer</c> 携带；
/// 默认的 Cookie 投递方式下令牌只写入 HttpOnly Cookie，响应体省略该字段。
/// </param>
/// <param name="ExpiresAt">会话过期时间。</param>
/// <param name="User">当前用户摘要。</param>
public sealed record AuthSessionView(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionToken,
    DateTimeOffset ExpiresAt,
    AuthUserView User);

/// <summary>请求上下文中的已验证身份。</summary>
/// <param name="User">已登录用户摘要。</param>
/// <param name="SessionId">服务端会话标识。</param>
/// <param name="SessionToken">本次请求使用的原始令牌，响应中不得回显。</param>
/// <param name="RenewedExpiresAt">本次验证顺延后的新过期时间；未顺延时为空。Cookie 会话据此刷新浏览器 Cookie 的过期时间。</param>
public sealed record AuthenticatedRequestContext(AuthUserView User, Guid SessionId, string SessionToken,
    DateTimeOffset? RenewedExpiresAt = null);
