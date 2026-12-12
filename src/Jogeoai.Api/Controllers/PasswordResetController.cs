namespace Jogeoai.Api.Controllers;

/// <summary>
/// 用户凭管理员发送的重置链接设置新密码（免登录）。按客户端 IP 限流（每 10 分钟 20 次，超出返回 429 RATE_LIMITED 并附 Retry-After）；
/// 响应带 <c>Cache-Control: no-store</c>。依赖迁移 073，未执行时返回 503 PASSWORD_RESET_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">密码重置存储。</param>
/// <param name="logger">日志：拒绝时只记录原因与客户端地址，不记录令牌、密码或邮箱。</param>
[ApiController, Route("api/v1/auth/password-reset"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PasswordResetController(IPasswordResetStore store, ILogger<PasswordResetController> logger) : JogeoaiController
{
    /// <summary>限流策略名（按客户端 IP，每 10 分钟 20 次）。</summary>
    public const string RateLimitPolicy = "password-reset-confirm";

    private static readonly EventId PasswordResetRejectedEvent = new(4203, "PasswordResetRejected");

    /// <summary>
    /// 用重置链接中的令牌设置新密码。成功时在同一事务内更新密码、吊销该用户全部有效会话、清除登录锁定，并让本链接与该用户其他未使用的链接失效；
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
