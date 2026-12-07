namespace Jogeoai.Api.Controllers;

/// <summary>采集终端首次激活与重新授权。未持有终端凭证时仅可凭短期授权码调用。</summary>
[ApiController, Route("internal/collector/app"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AppCollectorActivationController(IAppCollectorPoolStore pool) : JogeoaiController
{
    /// <summary>将授权码兑换为终端凭证。同一安装在有效期内可重试，后签发的凭证立即替代旧凭证。</summary>
    /// <response code="200">终端身份、配额与仅显示一次的新凭证。</response>
    /// <response code="400">激活参数不合法。</response>
    /// <response code="403">授权码无效或已失效。</response>
    /// <response code="413">请求体超过 4 KiB。</response>
    /// <response code="429">尝试次数超限，按 Retry-After 指示的秒数重试。</response>
    /// <response code="503">终端授权迁移尚未部署。</response>
    [AllowAnonymous, HttpPost("activate"), RequestSizeLimit(4096), EnableRateLimiting(CollectorRateLimit.ActivationPolicy)]
    [ProducesResponseType<AppActivationResult>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(403), ProducesResponseType(413), ProducesResponseType<MonitoringAnswerErrorResponse>(429)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
    public Task<ActionResult<AppActivationResult>> Activate([FromBody] AppActivationRequest request, CancellationToken cancellationToken)
        => Query(() =>
        {
            AppEnrollmentRules.ValidateActivation(request);
            return pool.ActivateNodeAsync(request, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        });
}
