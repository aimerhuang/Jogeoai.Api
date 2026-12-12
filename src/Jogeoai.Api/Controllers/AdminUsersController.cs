namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台用户管理：查询用户、查看详情、禁用 / 启用账号、强制踢下线、解除登录锁定、发送密码重置链接、授予 / 撤销系统管理员。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读写之前完成；
/// userId 不存在返回 404 USER_NOT_FOUND，userId 不是合法 GUID 返回 400。每个真正产生变更的写操作写一条后台审计记录
/// （目标类型 user，迁移 072；未迁移时照常执行、不写审计）；无变化与校验失败不写。响应中不含密码、密码哈希、任何令牌或令牌哈希。
/// </summary>
/// <param name="store">用户管理存储。</param>
/// <param name="passwordResets">密码重置存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/users")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminUsersController(IAdminUserStore store, IPasswordResetStore passwordResets, IResearchStore adminStore)
    : JogeoaiController
{
    /// <summary>
    /// 按注册时间倒序（同一时间按用户标识倒序）分页查询用户；各筛选条件可单独或组合使用。翻页使用上一页返回的 nextCursor，
    /// 翻页过程中新注册的用户不会出现在后续页。参数非法返回 400：status 取值非法为 INVALID_STATUS，q 超过 200 字符为 INVALID_QUERY，
    /// limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR；isSystemAdmin 不是布尔值、limit 不是整数时返回框架默认的 400。
    /// 迁移 045 未执行时返回 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="q">搜索词：对邮箱和显示名做不区分大小写的包含匹配，最多 200 字符。</param>
    /// <param name="status">账号状态：active（启用）、disabled（已禁用）、pending（待激活）之一。</param>
    /// <param name="isSystemAdmin">是否为系统管理员：true 或 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<AdminUserPage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserPage>> List([FromQuery] string? q, [FromQuery] string? status, [FromQuery] bool? isSystemAdmin,
        [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(new AdminUserListQuery(q, status, isSystemAdmin, cursor, limit), cancellationToken));
    }

    /// <summary>
    /// 读取用户详情：账号信息、全部成员关系、有效会话（按最近活跃倒序最多 100 条，另返回总数；标记操作者当前会话）、登录频控状态、
    /// 该用户创建的有效 MCP 令牌数、最近一次已发出的密码重置请求（迁移 073 未执行时为空）。迁移 045 未执行时返回 503。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{userId}"), ProducesResponseType<AdminUserDetailView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserDetailView>> Get(Guid userId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        var currentSessionId = SessionAuthenticationMiddleware.GetContext(HttpContext)!.SessionId;
        return await Query(() => store.GetAsync(userId, currentSessionId, cancellationToken));
    }

    /// <summary>
    /// 禁用或启用账号。禁用时在同一事务内吊销该用户全部有效会话、其创建的全部有效 MCP 令牌，并作废未使用的密码重置链接，
    /// 被禁用用户的下一次请求即被拒绝；启用只把状态改回 active，已吊销的会话与令牌不恢复。提交与当前相同的状态返回成功、不做改动、不写审计。
    /// 错误：400 INVALID_STATUS / INVALID_REASON；404 USER_NOT_FOUND；409 CANNOT_MODIFY_SELF（禁用自己）、
    /// USER_STATUS_NOT_SWITCHABLE（pending 账号）、LAST_SYSTEM_ADMIN（禁用后将没有启用状态的系统管理员）。
    /// 审计动作码 user.disable / user.enable。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="request">目标状态（active 或 disabled）与必填原因（1–500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{userId}/status"), ProducesResponseType<AdminUserStatusResult>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserStatusResult>> SetStatus(Guid userId, [FromBody] AdminUserStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.SetStatusAsync(userId, request ?? new AdminUserStatusRequest(null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 强制踢下线：吊销该用户的全部有效会话（scope = all），或指定的一个会话（scope = session，必须带 sessionId）；不改变账号状态，
    /// 用户可以立即重新登录；管理员也可以对自己使用。返回实际吊销的会话数，为 0 时不写审计。
    /// 错误：400 INVALID_SCOPE（范围缺失或非法，或 all 带了 sessionId）/ SESSION_ID_REQUIRED / INVALID_REASON；
    /// 404 USER_NOT_FOUND / SESSION_NOT_FOUND（会话不属于该用户）。审计动作码 user.sessions.revoke。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="request">范围、指定会话与可选原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{userId}/sessions/revoke"), ProducesResponseType<AdminUserSessionsRevokeResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserSessionsRevokeResult>> RevokeSessions(Guid userId,
        [FromBody] AdminUserSessionsRevokeRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.RevokeSessionsAsync(userId, request ?? new AdminUserSessionsRevokeRequest(null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 解除登录锁定：把该用户邮箱对应的连续失败次数清零并清除锁定截止时间，账号立即可以用正确密码登录；不改变账号状态
    /// （被禁用的账号解锁后仍然无法登录）。没有频控记录或本来未锁定时返回 changed = false、不写审计。请求体可以省略。
    /// 错误：400 INVALID_REASON；404 USER_NOT_FOUND；503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。审计动作码 user.login.unlock。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="request">可选请求体：操作原因（最多 500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{userId}/unlock-login"), ProducesResponseType<AdminUserUnlockResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserUnlockResult>> UnlockLogin(Guid userId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AdminUserReasonRequest? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.UnlockLoginAsync(userId, request?.Reason, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 向用户的注册邮箱发送一次性密码重置链接（30 分钟内有效、只能使用一次），指向前端的「设置新密码」页；响应只返回过期时间，
    /// 链接与令牌不出现在响应、审计记录和日志中。发送成功后该用户此前未使用的链接作废。触发本身不改密码、不吊销会话。请求体可以省略。
    /// 错误：400 INVALID_REASON；404 USER_NOT_FOUND；409 USER_NOT_ACTIVE（disabled / pending 账号）、
    /// PASSWORD_RESET_SUPERSEDED（发送期间用户已用旧链接设置新密码，或账号被禁用后又启用：刚发出的链接不可用，可以立即重新发送）；
    /// 429 PASSWORD_RESET_RATE_LIMITED（同一用户 60 秒内重复发送）；503 PASSWORD_RESET_NOT_CONFIGURED（Auth:PasswordReset:SiteUrl 缺失或无效）、
    /// EMAIL_NOT_CONFIGURED、EMAIL_SEND_FAILED、PASSWORD_RESET_SCHEMA_NOT_MIGRATED（迁移 073 未执行）。
    /// 失败时不写审计、不留下可用的新链接，此前的链接仍然可用，发送失败后可以立即重试。审计动作码 user.password_reset.send。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="request">可选请求体：操作原因（最多 500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{userId}/password-reset"), ProducesResponseType<AdminUserPasswordResetResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409)]
    [ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserPasswordResetResult>> SendPasswordReset(Guid userId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AdminUserReasonRequest? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => passwordResets.RequestAsync(userId, request?.Reason, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 授予或撤销系统管理员；目标用户的下一次请求即生效，不需要重新登录。提交与当前相同的值返回成功、不写审计。
    /// 错误：400 IS_SYSTEM_ADMIN_REQUIRED / INVALID_REASON；404 USER_NOT_FOUND；409 CANNOT_MODIFY_SELF（撤销自己）、
    /// USER_NOT_ACTIVE（授予非 active 账号）、LAST_SYSTEM_ADMIN（撤销后将没有启用状态的系统管理员）。
    /// 审计动作码 user.system_admin.grant / user.system_admin.revoke。
    /// </summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="request">目标值（true 授予、false 撤销）与必填原因（1–500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{userId}/system-admin"), ProducesResponseType<AdminUserSystemAdminResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<AdminUserSystemAdminResult>> SetSystemAdmin(Guid userId,
        [FromBody] AdminUserSystemAdminRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.SetSystemAdminAsync(userId, request ?? new AdminUserSystemAdminRequest(null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }
}
