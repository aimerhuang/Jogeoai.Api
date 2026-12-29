namespace Jogeoai.Api.Controllers;

/// <summary>
/// 谷歌账号登录（迁移 085，design §5）：查询可用的登录方式、发起谷歌登录、处理谷歌回调、在账号设置里绑定 / 解绑谷歌账号。
/// 标准 OAuth 2.0 / OpenID Connect 授权码流程，带 PKCE（S256）、state 与 nonce；授权流程 10 分钟有效、只能使用一次，并通过 HttpOnly Cookie
/// <c>jogeoai_oauth</c> 绑定发起它的浏览器。只支持浏览器 Cookie 会话，不支持 <c>X-Jogeoai-Session-Delivery: token</c>。
/// 发起与回调是浏览器整页跳转：结束时一律 302，失败落到 <c>/login?authError=代码</c>（绑定流程落到 <c>/account/security?google=代码</c>）。
/// 全部响应带 <c>Cache-Control: no-store</c>；授权码、令牌、state、nonce 与客户端密钥不写日志、不出现在响应体里。
/// </summary>
/// <param name="settingsStore">谷歌登录的生效配置。</param>
/// <param name="store">授权流程与账号匹配。</param>
/// <param name="oidc">谷歌 OpenID Connect 客户端。</param>
/// <param name="environment">宿主环境（Cookie 的 Secure 属性）。</param>
/// <param name="logger">日志。</param>
[ApiController, Route("api/v1/auth"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ExternalAuthController(IGoogleLoginSettingsStore settingsStore, IExternalLoginStore store, IGoogleOidcClient oidc,
    IHostEnvironment environment, ILogger<ExternalAuthController> logger) : JogeoaiController
{
    /// <summary>发起与回调共用的按 IP 限流策略（每 10 分钟 30 次）。</summary>
    public const string RateLimitPolicy = "google-oauth";

    private static readonly EventId RejectedEvent = new(4210, "GoogleLoginRejected");

    /// <summary>
    /// 查询可用的第三方登录方式（免登录）。<c>google.enabled</c> 为 true 表示开关打开，且客户端 ID、密钥和回调地址都已配置并有效；
    /// 前端据此显示或隐藏「使用谷歌账号登录」按钮。后台修改配置后最多 30 秒生效。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">各登录方式的状态。</response>
    [HttpGet("providers"), AllowAnonymous, ProducesResponseType<AuthProvidersView>(200)]
    public async Task<ActionResult<AuthProvidersView>> Providers(CancellationToken cancellationToken)
    {
        var settings = await settingsStore.CurrentAsync(cancellationToken);
        return Ok(new AuthProvidersView(new AuthProviderStatusView(settings.Usable)));
    }

    /// <summary>
    /// 发起谷歌登录或注册（免登录，浏览器整页跳转）。成功时写入 10 分钟有效的浏览器绑定 Cookie，并 302 到谷歌授权页
    /// （scope 为 openid email profile，prompt=select_account）。谷歌登录未启用、配置不完整、迁移 085 未执行或暂时连不上谷歌时
    /// 302 到 <c>/login?authError=GOOGLE_LOGIN_UNAVAILABLE</c>。同一 IP 每 10 分钟最多 30 次（与回调共用），超出返回 429。
    /// </summary>
    /// <param name="returnTo">登录后回到的站内相对路径（如 /overview）；不合法（外部地址、//、反斜杠、登录注册等页面）时忽略，不报错。</param>
    /// <param name="inviteCode">邀请码（可选）；新注册时按邀请规则处理，无效时忽略。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="302">跳转到谷歌授权页，或在不可用时跳转回登录页。</response>
    /// <response code="429">请求过于频繁（RATE_LIMITED）。</response>
    [HttpGet("google/start"), AllowAnonymous, EnableRateLimiting(RateLimitPolicy), ProducesResponseType(302), ProducesResponseType(429)]
    public async Task<IActionResult> Start([FromQuery] string? returnTo, [FromQuery] string? inviteCode, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await settingsStore.CurrentAsync(cancellationToken);
            if (!settings.Usable) return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Unavailable, "unavailable");
            var flow = await store.StartFlowAsync(new OAuthFlowRequest(ExternalLoginIntent.Login, null, settings.RedirectUri!,
                ExternalLoginRules.SafeReturnTo(returnTo), ExternalLoginRules.TruncateInviteCode(inviteCode), ClientIp()), cancellationToken);
            var url = await oidc.BuildAuthorizationUrlAsync(settings, settings.RedirectUri!, flow.State, flow.Nonce, flow.CodeChallenge,
                cancellationToken);
            SetFlowCookie(flow);
            return Redirect(url);
        }
        catch (CollectorStoreException exception) when (exception.Code == ExternalLoginCodes.SchemaNotMigrated)
        {
            return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Unavailable, "schema_not_migrated");
        }
        catch (GoogleOidcException exception)
        {
            return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Unavailable, exception.Reason);
        }
        catch (Exception exception) when (!IsRequestAborted(exception))
        {
            // Database down or any other unexpected failure: still a same-site 302, never a 500 page. Only the type is logged.
            return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Unavailable, "unexpected_" + exception.GetType().Name);
        }
    }

    /// <summary>
    /// 谷歌授权完成后的回调（免登录，由谷歌把浏览器带回来）。依次校验：流程存在、未过期、未使用且是本浏览器发起（否则 GOOGLE_LOGIN_EXPIRED）；
    /// 用户是否取消（GOOGLE_LOGIN_CANCELLED）；在服务端兑换授权码并校验 id_token 的签名、iss、aud、exp 与 nonce（否则 GOOGLE_LOGIN_FAILED）；
    /// 然后按账号匹配规则登录、自动关联、新建账号或完成绑定。成功时写入会话 Cookie，并 302 到落点：新注册 <c>/onboarding</c>，已有账号回到发起时的
    /// returnTo（缺省 <c>/overview</c>），绑定 <c>/account/security?google=linked</c>。失败 302 到 <c>/login?authError=代码</c>
    /// （绑定流程为 <c>/account/security?google=代码</c>）。无论成败都删除浏览器绑定 Cookie，响应带 <c>Referrer-Policy: no-referrer</c>。
    /// </summary>
    /// <param name="code">谷歌返回的授权码。</param>
    /// <param name="state">发起时生成的 state。</param>
    /// <param name="error">谷歌返回的错误（例如用户取消授权时为 access_denied）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="302">跳转到落点或带错误码的页面。</response>
    /// <response code="429">请求过于频繁（RATE_LIMITED）。</response>
    [HttpGet("google/callback"), AllowAnonymous, EnableRateLimiting(RateLimitPolicy), ProducesResponseType(302), ProducesResponseType(429)]
    public async Task<IActionResult> Callback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var browserBinding = Request.Cookies[ExternalLoginRules.FlowCookieName];
        DeleteFlowCookie();

        var intent = ExternalLoginIntent.Login;
        try
        {
            return await CallbackCoreAsync(code, state, error, browserBinding, consumed => intent = consumed, cancellationToken);
        }
        catch (Exception exception) when (!IsRequestAborted(exception))
        {
            // Database errors, a second 1062 after the one restart, or anything unexpected: the flow is already consumed, so end in
            // the same-site 302 (no-store, no-referrer) like every other failure. Only the exception type is logged.
            return Fail(intent, ExternalLoginCodes.Failed, "unexpected_" + exception.GetType().Name);
        }
    }

    private async Task<IActionResult> CallbackCoreAsync(string? code, string? state, string? error, string? browserBinding,
        Action<ExternalLoginIntent> onConsumed, CancellationToken cancellationToken)
    {
        OAuthFlow? flow;
        try
        {
            flow = string.IsNullOrEmpty(state) ? null : await store.ConsumeFlowAsync(state, browserBinding, cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.Code == ExternalLoginCodes.SchemaNotMigrated)
        {
            return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Unavailable, "schema_not_migrated");
        }
        if (flow is null) return Fail(ExternalLoginIntent.Login, ExternalLoginCodes.Expired, "flow_invalid");

        var intent = flow.Intent;
        onConsumed(intent);
        if (!string.IsNullOrEmpty(error)) return Fail(intent, ExternalLoginCodes.Cancelled, "cancelled");
        if (string.IsNullOrEmpty(code)) return Fail(intent, ExternalLoginCodes.Failed, "code_missing");
        var settings = await settingsStore.CurrentAsync(cancellationToken);
        if (!settings.Usable) return Fail(intent, ExternalLoginCodes.Unavailable, "unavailable");

        GoogleIdentityClaims claims;
        try
        {
            // No database connection is held here: the token exchange and the JWKS fetch are plain HTTP calls.
            claims = await oidc.RedeemAsync(settings, code, flow.CodeVerifier, flow.RedirectUri, flow.NonceHash, cancellationToken);
        }
        catch (GoogleOidcException exception)
        {
            return Fail(intent, exception.Unavailable ? ExternalLoginCodes.Unavailable : ExternalLoginCodes.Failed, exception.Reason);
        }

        ExternalLoginResult result;
        try
        {
            result = await store.CompleteAsync(flow, claims, SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.UserId, Metadata(),
                cancellationToken);
        }
        catch (CollectorStoreException exception)
        {
            return Fail(intent, exception.Code == ExternalLoginCodes.SchemaNotMigrated ? ExternalLoginCodes.Unavailable : ExternalLoginCodes.Failed,
                "store_" + exception.Code.ToLowerInvariant());
        }

        switch (result.Action)
        {
            case ExternalLoginAction.Link:
                return Redirect($"{ExternalLoginRules.SecurityPage}?google={ExternalLoginCodes.Linked}");
            case ExternalLoginAction.SignIn:
            case ExternalLoginAction.LinkAndSignIn:
                SetSessionCookie(result.Session!);
                return Redirect(ExternalLoginRules.SafeReturnTo(flow.ReturnTo) ?? ExternalLoginRules.DefaultLanding);
            case ExternalLoginAction.CreateAndSignIn:
                SetSessionCookie(result.Session!);
                return Redirect(ExternalLoginRules.NewAccountReturnTo(flow.ReturnTo));
            default:
                return Fail(intent, result.ErrorCode ?? ExternalLoginCodes.Failed, (result.ErrorCode ?? "rejected").ToLowerInvariant());
        }
    }

    /// <summary>
    /// 已登录用户发起绑定谷歌账号：写入 10 分钟有效的浏览器绑定 Cookie 并返回谷歌授权页地址，由前端整页跳转；授权完成后回到
    /// <c>/account/security?google=linked</c>（或带错误码）。谷歌邮箱可以与登录邮箱不同。用 POST 防止第三方页面用一个链接替用户发起绑定。
    /// 团队被冻结时仍可调用；系统管理员的跨租户只读视角下被拒绝。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">谷歌授权页地址。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="409">当前账号已经绑定了谷歌账号（GOOGLE_ALREADY_LINKED）。</response>
    /// <response code="503">谷歌登录未启用、配置不完整或暂时连不上谷歌（GOOGLE_LOGIN_UNAVAILABLE），或迁移 085 尚未部署（EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPost("google/link"), TenantFreezeExempt(TenantFreezeExemption.UserScoped), ProducesResponseType<GoogleLinkStartView>(200)]
    [ProducesResponseType(401), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<GoogleLinkStartView>> StartLink(CancellationToken cancellationToken)
    {
        var context = SessionAuthenticationMiddleware.GetContext(HttpContext);
        if (context is null) return Unauthorized(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        var settings = await settingsStore.CurrentAsync(cancellationToken);
        if (!settings.Usable) return UnavailableError();
        try
        {
            var flow = await store.StartFlowAsync(new OAuthFlowRequest(ExternalLoginIntent.Link, context.User.UserId, settings.RedirectUri!,
                null, null, ClientIp()), cancellationToken);
            var url = await oidc.BuildAuthorizationUrlAsync(settings, settings.RedirectUri!, flow.State, flow.Nonce, flow.CodeChallenge,
                cancellationToken);
            SetFlowCookie(flow);
            return Ok(new GoogleLinkStartView(url));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
        catch (GoogleOidcException) { return UnavailableError(); }
    }

    /// <summary>
    /// 解绑当前账号的谷歌账号，成功后向注册邮箱发送通知（发送失败不影响结果）。没有密码的账号不能解绑（解绑后将无法登录），
    /// 需要先通过「忘记密码」设置密码。团队被冻结时仍可调用；系统管理员的跨租户只读视角下被拒绝。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="204">已解绑。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="404">当前账号没有绑定谷歌账号（GOOGLE_NOT_LINKED）。</response>
    /// <response code="409">账号没有密码，不能解绑（GOOGLE_UNLINK_REQUIRES_PASSWORD）。</response>
    /// <response code="503">迁移 085 尚未部署（EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED）。</response>
    [HttpDelete("google/link"), TenantFreezeExempt(TenantFreezeExemption.UserScoped), ProducesResponseType(204), ProducesResponseType(401)]
    [ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<IActionResult> Unlink(CancellationToken cancellationToken)
    {
        var context = SessionAuthenticationMiddleware.GetContext(HttpContext);
        if (context is null) return Unauthorized(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        try
        {
            await store.UnlinkAsync(context.User.UserId, cancellationToken);
            return NoContent();
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private ObjectResult UnavailableError()
        => Error(StatusCodes.Status503ServiceUnavailable, ExternalLoginCodes.Unavailable, "谷歌登录暂不可用，请稍后再试或联系管理员。");

    /// <summary>失败落点：登录流程回登录页（authError），绑定流程回账号与安全页（google）。日志只记原因码、错误码与连接地址。</summary>
    private RedirectResult Fail(ExternalLoginIntent intent, string code, string reason)
    {
        logger.LogWarning(RejectedEvent, "GoogleLoginRejected intent={Intent} code={Code} reason={Reason} ip={RemoteIp}",
            intent, code, reason, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        return Redirect(intent == ExternalLoginIntent.Link
            ? $"{ExternalLoginRules.SecurityPage}?google={Uri.EscapeDataString(code)}"
            : $"{ExternalLoginRules.LoginPage}?authError={Uri.EscapeDataString(code)}");
    }

    private bool IsRequestAborted(Exception exception) => exception is OperationCanceledException && HttpContext.RequestAborted.IsCancellationRequested;

    private void SetFlowCookie(OAuthFlowStart flow)
        => Response.Cookies.Append(ExternalLoginRules.FlowCookieName, flow.BrowserBinding, FlowCookieOptions(flow.ExpiresAt));

    private void DeleteFlowCookie() => Response.Cookies.Delete(ExternalLoginRules.FlowCookieName, FlowCookieOptions(null));

    /// <summary>浏览器绑定 Cookie：HttpOnly、SameSite=Lax（随谷歌跳回的顶层 GET 发送）、Secure 同会话 Cookie、只发往 /api/v1/auth/google。</summary>
    private CookieOptions FlowCookieOptions(DateTimeOffset? expiresAt) => new()
    {
        HttpOnly = true,
        Secure = !environment.IsDevelopment(),
        SameSite = SameSiteMode.Lax,
        Path = ExternalLoginRules.FlowCookiePath,
        Expires = expiresAt,
        MaxAge = expiresAt is null ? null : ExternalLoginRules.FlowLifetime,
    };

    private void SetSessionCookie(AuthSessionView session) => Response.Cookies.Append(AuthController.CookieName,
        session.SessionToken ?? throw new InvalidOperationException("External login returned a session without a token."),
        AuthController.SessionCookieOptions(environment, session.ExpiresAt));

    private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();

    private SessionMetadata Metadata() => new(ClientIp(), Request.Headers.UserAgent.FirstOrDefault());
}
