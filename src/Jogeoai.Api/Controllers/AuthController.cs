namespace Jogeoai.Api.Controllers;

/// <summary>
/// 处理邮箱密码注册、登录、退出和当前用户查询。全部响应带 <c>Cache-Control: no-store</c>，身份数据不进入任何缓存。
/// 登录按账号（规范化邮箱）统计连续失败：达到阈值（默认 30 次）后锁定 1、2、4、8、15 分钟（上限 15 分钟），
/// 锁定期内返回 429 <c>RATE_LIMITED</c> 并附 <c>Retry-After</c>；不按 IP 限流。依赖迁移 045，未执行时登录返回 503。
/// </summary>
[ApiController, Route("api/v1/auth"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AuthController(IIdentityStore identityStore, IHostEnvironment environment,
    ILoginThrottleStore loginThrottle, TimeProvider timeProvider, ILogger<AuthController> logger) : JogeoaiController
{
    /// <summary>浏览器会话 Cookie 名称。</summary>
    public const string CookieName = "jogeoai_session";

    /// <summary>
    /// 会话投递方式请求头：缺省或 <c>cookie</c> 时写入 HttpOnly Cookie、响应体不含 <c>sessionToken</c>（浏览器默认）；
    /// <c>token</c> 时不写 Cookie、响应体返回 <c>sessionToken</c>（非浏览器客户端，之后以 <c>Authorization: Bearer</c> 携带）。
    /// </summary>
    public const string SessionDeliveryHeader = "X-Jogeoai-Session-Delivery";

    private static readonly EventId LoginRejectedEvent = new(4201, "LoginRejected");
    private static readonly EventId LoginSessionRevokeFailedEvent = new(4202, "LoginSessionRevokeFailed");

    /// <summary>向注册邮箱发送 6 位验证码，有效期 10 分钟，同一邮箱间隔至少 60 秒。</summary>
    /// <param name="request">待注册邮箱。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("register/email-code"), AllowAnonymous, EnableRateLimiting("registration-email"), ProducesResponseType<RegistrationCodeSentView>(200)]
    [ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<ActionResult<RegistrationCodeSentView>> SendCode([FromBody] SendRegistrationCodeRequest request,
        CancellationToken cancellationToken)
        => await Query(() => identityStore.SendRegistrationCodeAsync(request, cancellationToken));

    /// <summary>验证邮件验证码后创建用户、初始团队和服务端会话。</summary>
    /// <param name="request">邮箱、密码、邮件验证码和显示名称。</param>
    /// <param name="sessionDelivery">
    /// 会话投递方式（请求头 <c>X-Jogeoai-Session-Delivery</c>）：缺省或 <c>cookie</c> 写入 HttpOnly Cookie，响应体不含令牌；
    /// <c>token</c> 不写 Cookie，响应体返回 <c>sessionToken</c>；其他值返回 400 <c>INVALID_SESSION_DELIVERY</c>。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="201">注册成功，会话按投递方式返回。</response>
    /// <response code="400">邮箱、密码或验证码无效，或投递方式不是 cookie / token（INVALID_SESSION_DELIVERY）。</response>
    /// <response code="409">邮箱已注册（EMAIL_ALREADY_REGISTERED）。</response>
    [HttpPost("register"), AllowAnonymous, EnableRateLimiting("registration"), ProducesResponseType<AuthSessionView>(201), ProducesResponseType(400)]
    [ProducesResponseType(409)]
    public async Task<ActionResult<AuthSessionView>> Register([FromBody] RegisterRequest request,
        [FromHeader(Name = SessionDeliveryHeader)] string? sessionDelivery,
        CancellationToken cancellationToken)
    {
        if (!TryParseDelivery(sessionDelivery, out var delivery)) return InvalidDelivery();
        try
        {
            var result = await identityStore.RegisterAsync(request, Metadata(), cancellationToken);
            return StatusCode(StatusCodes.Status201Created, Deliver(result, delivery));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 验证邮箱密码并建立新的服务端会话。同一账号连续失败达到阈值后进入锁定期，锁定期内直接返回 429（不校验密码），
    /// 成功登录复位计数；已知与未知邮箱返回相同的 401 <c>INVALID_CREDENTIALS</c>。
    /// </summary>
    /// <param name="request">邮箱和密码。</param>
    /// <param name="sessionDelivery">
    /// 会话投递方式（请求头 <c>X-Jogeoai-Session-Delivery</c>）：缺省或 <c>cookie</c> 写入 HttpOnly Cookie，响应体不含令牌；
    /// <c>token</c> 不写 Cookie，响应体返回 <c>sessionToken</c>；其他值返回 400 <c>INVALID_SESSION_DELIVERY</c>。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">登录成功，会话按投递方式返回。</response>
    /// <response code="400">邮箱格式无效（INVALID_EMAIL），或投递方式不是 cookie / token（INVALID_SESSION_DELIVERY）。</response>
    /// <response code="401">邮箱或密码不正确（INVALID_CREDENTIALS），不区分账号是否存在。</response>
    /// <response code="429">该账号连续失败次数过多，处于锁定期（RATE_LIMITED）；<c>Retry-After</c> 给出剩余秒数。</response>
    /// <response code="503">迁移 045 尚未部署（AUTH_THROTTLE_SCHEMA_NOT_MIGRATED）或鉴权迁移缺失，暂时无法登录。</response>
    [HttpPost("login"), AllowAnonymous, ProducesResponseType<AuthSessionView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<ActionResult<AuthSessionView>> Login([FromBody] LoginRequest request,
        [FromHeader(Name = SessionDeliveryHeader)] string? sessionDelivery,
        CancellationToken cancellationToken)
    {
        if (!TryParseDelivery(sessionDelivery, out var delivery)) return InvalidDelivery();
        try
        {
            var accountHash = LoginThrottleRules.AccountSubjectHash(IdentityStore.NormalizeEmail(request.Email));
            var decision = await loginThrottle.CheckAsync(accountHash, timeProvider.GetUtcNow(), cancellationToken);
            if (!decision.IsAllowed)
            {
                LogRejected("account_locked", accountHash);
                Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return Error(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "登录尝试过于频繁，请稍后再试。");
            }

            var result = await identityStore.LoginAsync(request, Metadata(), cancellationToken);
            try
            {
                // 不使用请求的取消令牌：客户端在密码校验后断开也必须计入失败。
                await loginThrottle.RecordResultAsync(accountHash, result is not null, timeProvider.GetUtcNow(), CancellationToken.None);
            }
            catch when (result is not null)
            {
                // 失败即拒绝：复位写入失败时登录按原错误返回（缺表 503，其他 500），已创建的会话不会交付给客户端，
                // 尽力撤销，避免留下无人持有的有效会话。
                await RevokeUndeliveredSessionAsync(result, accountHash);
                throw;
            }
            if (result is null)
            {
                LogRejected("invalid_credentials", accountHash);
                return Unauthorized(new { error = new { code = "INVALID_CREDENTIALS", message = "邮箱或密码不正确。" } });
            }
            return Ok(Deliver(result, delivery));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>撤销当前会话并清除浏览器 Cookie。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("logout"), AllowAnonymous, ProducesResponseType(204)]
    public Task<IActionResult> Logout(CancellationToken cancellationToken) => Execute(async () =>
    {
        var token = SessionAuthenticationMiddleware.ReadToken(HttpContext);
        if (token is not null) await identityStore.RevokeSessionAsync(token, cancellationToken);
        Response.Cookies.Delete(CookieName, CookieOptions());
        return NoContent();
    });

    /// <summary>
    /// 读取当前会话用户及其有效租户成员关系，以及是否设置了密码（hasPassword）和谷歌账号绑定状态（google，邮箱脱敏；迁移 085 未执行时为未绑定）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("me"), ProducesResponseType<AuthUserView>(200), ProducesResponseType(401)]
    [AdminViewReadable(AdminViewArea.Account)]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        var context = SessionAuthenticationMiddleware.GetContext(HttpContext);
        if (context is null) return Unauthorized(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        // The Google link is read here, not on every session validation (one round trip per request, spec authorization §11).
        // Hosts that do not register the external login store (tests) answer "not linked".
        var external = HttpContext.RequestServices.GetService<IExternalLoginStore>();
        var google = external is null ? GoogleLinkView.NotLinked : await external.GetLinkAsync(context.User.UserId, cancellationToken);
        return Ok(context.User with { Google = google });
    }

    /// <summary>
    /// 已登录用户修改自己的密码（Cookie 或 Bearer 会话均可）。成功返回 204：当前会话继续有效（不重新签发、不改 Cookie），
    /// 该用户的其他会话全部吊销，未使用的重置链接全部作废，并向注册邮箱发送「密码已修改」通知（发送失败不影响结果）。
    /// 当前密码连续输错 5 次后锁定 5、10、20、40、60 分钟（上限 60 分钟），锁定期内返回 429 且不校验密码。
    /// 租户被冻结时仍可调用；系统管理员的跨租户只读视角下被拒绝。依赖迁移 084。
    /// </summary>
    /// <param name="request">当前密码与新密码。</param>
    /// <param name="store">修改密码存储。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="204">密码已修改。</response>
    /// <response code="400">新密码不是 8–128 个字符（INVALID_PASSWORD）、新密码与当前密码相同（PASSWORD_UNCHANGED），
    /// 或当前密码不正确 / 账号没有可用的密码（INVALID_CURRENT_PASSWORD）。</response>
    /// <response code="401">未登录或账号已不是启用状态（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="409">校验当前密码后、提交前密码已被其他请求修改（PASSWORD_CHANGED_CONCURRENTLY）。</response>
    /// <response code="429">当前密码输错次数过多，处于锁定期（RATE_LIMITED）；Retry-After 给出剩余秒数。</response>
    /// <response code="503">迁移 084 尚未部署（PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED）或前置迁移 045 缺失（AUTH_THROTTLE_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPost("password/change"), TenantFreezeExempt(TenantFreezeExemption.UserScoped), ProducesResponseType(204)]
    [ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(409), ProducesResponseType(429), ProducesResponseType(503)]
    public async Task<IActionResult> ChangePassword([FromBody] PasswordChangeRequest request, [FromServices] IAccountPasswordStore store,
        CancellationToken cancellationToken)
    {
        var context = SessionAuthenticationMiddleware.GetContext(HttpContext);
        if (context is null)
            return Unauthorized(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        try
        {
            var result = await store.ChangeAsync(context.User.UserId, context.SessionId,
                request ?? new PasswordChangeRequest(null, null), cancellationToken);
            if (result.Changed) return NoContent();
            Response.Headers.RetryAfter = result.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Error(StatusCodes.Status429TooManyRequests, PasswordChangeRules.RateLimitedCode, PasswordChangeRules.RateLimitedMessage);
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private enum SessionDelivery { Cookie, Token }

    private static bool TryParseDelivery(string? value, out SessionDelivery delivery)
    {
        delivery = SessionDelivery.Cookie;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        if (string.Equals(trimmed, "cookie", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(trimmed, "token", StringComparison.OrdinalIgnoreCase)) return false;
        delivery = SessionDelivery.Token;
        return true;
    }

    private ObjectResult InvalidDelivery() => BadRequest(new
    {
        error = new { code = "INVALID_SESSION_DELIVERY", message = $"{SessionDeliveryHeader} 只能是 cookie 或 token。" }
    });

    // Cookie 投递：令牌只进入 HttpOnly Cookie，响应体置空（序列化时省略）；token 投递：不写 Cookie，原样返回令牌。
    private AuthSessionView Deliver(AuthSessionView result, SessionDelivery delivery)
    {
        if (delivery == SessionDelivery.Token) return result;
        SetCookie(result);
        return result with { SessionToken = null };
    }

    private async Task RevokeUndeliveredSessionAsync(AuthSessionView result, string accountHash)
    {
        if (result.SessionToken is not { } token) return;
        try { await identityStore.RevokeSessionAsync(token, CancellationToken.None); }
        catch (Exception exception)
        {
            // 撤销失败不掩盖原错误；令牌未交付且库内只存哈希，会话到期后自然失效。日志不含令牌与邮箱。
            logger.LogWarning(LoginSessionRevokeFailedEvent, "LoginSessionRevokeFailed account={AccountHashPrefix} error={ErrorType}",
                accountHash[..12], exception.GetType().Name);
        }
    }

    // 审计日志：只记哈希前 12 位与连接地址，不记录邮箱明文、密码或令牌。C3 之前 IP 可能是反向代理地址。
    private void LogRejected(string reason, string accountHash)
        => logger.LogWarning(LoginRejectedEvent, "LoginRejected reason={Reason} account={AccountHashPrefix} ip={RemoteIp}",
            reason, accountHash[..12], HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");

    private SessionMetadata Metadata() => new(
        HttpContext.Connection.RemoteIpAddress?.ToString(),
        Request.Headers.UserAgent.FirstOrDefault());

    private void SetCookie(AuthSessionView result) => Response.Cookies.Append(CookieName,
        result.SessionToken ?? throw new InvalidOperationException("Identity store returned a session without a token."),
        CookieOptions(result.ExpiresAt));

    private CookieOptions CookieOptions(DateTimeOffset? expiresAt = null) => SessionCookieOptions(environment, expiresAt);

    /// <summary>会话 Cookie 的统一选项：登录写入、滑动续期刷新与退出删除共用，保证属性一致。</summary>
    /// <param name="environment">宿主环境；非 Development 时仅通过 HTTPS 发送。</param>
    /// <param name="expiresAt">Cookie 过期时间；删除时为空。</param>
    internal static CookieOptions SessionCookieOptions(IHostEnvironment environment, DateTimeOffset? expiresAt = null) => new()
    {
        HttpOnly = true,
        Secure = !environment.IsDevelopment(),
        SameSite = SameSiteMode.Lax,
        Expires = expiresAt,
        Path = "/"
    };
}
