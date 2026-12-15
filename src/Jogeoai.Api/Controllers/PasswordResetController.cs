namespace Jogeoai.Api.Controllers;

/// <summary>
/// 忘记密码（免登录）：申请重置邮件，以及凭邮件中的重置链接（管理员发送或自助申请）设置新密码。两个接口各自按客户端 IP 限流
/// （申请每 10 分钟 10 次、设置新密码每 10 分钟 20 次，超出返回 429 RATE_LIMITED 并附 Retry-After）；响应带 <c>Cache-Control: no-store</c>。
/// 设置新密码依赖迁移 073；申请重置邮件另依赖迁移 084。
/// </summary>
/// <param name="store">密码重置存储。</param>
/// <param name="logger">日志：拒绝时只记录原因与客户端地址，不记录令牌、密码或邮箱。</param>
[ApiController, Route("api/v1/auth/password-reset"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PasswordResetController(IPasswordResetStore store, ILogger<PasswordResetController> logger) : JogeoaiController
{
    /// <summary>确认接口的限流策略名（按客户端 IP，每 10 分钟 20 次）。</summary>
    public const string RateLimitPolicy = "password-reset-confirm";

    /// <summary>申请重置邮件接口的限流策略名（按客户端 IP，每 10 分钟 10 次）。</summary>
    public const string RequestRateLimitPolicy = "password-reset-request";

    private static readonly EventId PasswordResetRejectedEvent = new(4203, "PasswordResetRejected");
    private static readonly EventId SelfRequestEvent = new(4205, "PasswordResetSelfRequest");

    /// <summary>
    /// 忘记密码时申请重置邮件。只做与账号无关的检查（邮箱格式、站点地址、发信配置、迁移 084），通过后把申请放进进程内队列并立即返回
    /// 202 <c>{ "resendAfterSeconds": 60 }</c>：不论邮箱是否注册、账号是否 active，状态码、响应体与响应头都完全相同，耗时也与账号无关。
    /// 查用户、频率判断与发信在后台完成：只有 active 账号会收到邮件；同一账号 60 秒内最多一封（与管理员发送共用间隔），滚动 24 小时内最多
    /// 5 封自助重置邮件，超出时同样返回 202 但不发信。新链接发出后，该用户此前未使用的链接全部作废。
    /// </summary>
    /// <param name="request">注册邮箱。</param>
    /// <param name="options">重置链接的站点地址配置（Auth:PasswordReset:SiteUrl）。</param>
    /// <param name="emailSender">发信配置检查。</param>
    /// <param name="schema">迁移 084 探测。</param>
    /// <param name="queue">后台处理队列。</param>
    /// <param name="timeProvider">应用时钟。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="202">申请已受理（与账号是否存在无关）；resendAfterSeconds 为建议的再次申请等待秒数。</response>
    /// <response code="400">邮箱格式无效（INVALID_EMAIL），只是格式问题，不涉及账号是否存在。</response>
    /// <response code="429">同一客户端申请过于频繁（RATE_LIMITED），Retry-After 给出等待秒数。</response>
    /// <response code="503">站点地址未配置（PASSWORD_RESET_NOT_CONFIGURED）、发信配置缺失（EMAIL_NOT_CONFIGURED）
    /// 或迁移 084 尚未部署（PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPost("request"), AllowAnonymous, EnableRateLimiting(RequestRateLimitPolicy), ProducesResponseType<PasswordResetRequestAccepted>(202)]
    [ProducesResponseType(400), ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<IActionResult> RequestSelfService([FromBody] PasswordResetSelfRequest request,
        [FromServices] IOptions<PasswordResetOptions> options, [FromServices] IPasswordResetEmailSender emailSender,
        [FromServices] IPasswordSelfServiceSchema schema, [FromServices] PasswordResetSelfRequestQueue queue,
        [FromServices] TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            // Only checks that do not depend on the account; the email is not looked up here.
            var email = IdentityStore.NormalizeEmail(request?.Email ?? string.Empty);
            if (!options.Value.TryBuildLink("configuration-check", out _))
                return Error(StatusCodes.Status503ServiceUnavailable, PasswordResetRules.NotConfiguredCode,
                    "重置链接的站点地址尚未配置，暂时无法发送重置密码邮件，请联系管理员。");
            emailSender.EnsureConfigured();
            if (!await schema.IsMigratedAsync(cancellationToken))
                return Error(StatusCodes.Status503ServiceUnavailable, PasswordResetRules.SelfServiceSchemaNotMigratedCode,
                    "自助重置密码所需迁移 084 尚未部署，请联系管理员。");
            if (!queue.TryEnqueue(new PasswordResetSelfRequestItem(email, timeProvider.GetUtcNow())))
                logger.LogWarning(SelfRequestEvent, "PasswordResetSelfRequest outcome={Outcome} user={UserId} error={ErrorType}",
                    PasswordResetSelfRequestOutcome.Dropped, string.Empty, string.Empty);
            return StatusCode(StatusCodes.Status202Accepted, new PasswordResetRequestAccepted(PasswordResetRules.ResendAfterSeconds));
        }
        catch (CollectorStoreException exception)
        {
            return Error(exception);
        }
    }

    /// <summary>
    /// 用重置链接中的令牌设置新密码（管理员发送与自助申请的链接相同）。成功时在同一事务内更新密码、吊销该用户全部有效会话、清除登录锁定，并让本链接与该用户其他未使用的链接失效；
    /// 返回 204，不写 Cookie、不自动登录，用户需要用新密码重新登录。令牌不存在、已过期、已使用、已作废或账号已不是 active 时统一返回
    /// 400 PASSWORD_RESET_TOKEN_INVALID，不区分原因；新密码不是 8–128 个字符返回 400 INVALID_PASSWORD（令牌仍可使用）。
    /// </summary>
    /// <param name="request">令牌与新密码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="204">新密码已生效。</response>
    /// <response code="400">令牌无效（PASSWORD_RESET_TOKEN_INVALID）或新密码不合规（INVALID_PASSWORD）。</response>
    /// <response code="429">同一客户端请求过于频繁（RATE_LIMITED），Retry-After 给出等待秒数。</response>
    /// <response code="503">迁移 073 尚未部署（PASSWORD_RESET_SCHEMA_NOT_MIGRATED），或前置迁移 045 缺失（AUTH_THROTTLE_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPost("confirm"), AllowAnonymous, EnableRateLimiting(RateLimitPolicy), ProducesResponseType(204), ProducesResponseType(400)]
    [ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<IActionResult> Confirm([FromBody] PasswordResetConfirmRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await store.ConfirmAsync(request ?? new PasswordResetConfirmRequest(null, null), cancellationToken);
            return NoContent();
        }
        catch (CollectorStoreException exception)
        {
            if (exception.Code == PasswordResetRules.TokenInvalidCode) LogRejected("token_invalid");
            return Error(exception);
        }
    }

    // 只记原因与连接地址，用来观察针对确认接口的探测；不记录令牌、令牌哈希、密码、邮箱或链接。
    private void LogRejected(string reason)
        => logger.LogWarning(PasswordResetRejectedEvent, "PasswordResetRejected reason={Reason} ip={RemoteIp}",
            reason, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
}
