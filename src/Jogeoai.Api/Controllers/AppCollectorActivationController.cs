using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Jogeoai.Api.Controllers;

/// <summary>采集终端首次激活与重新授权。未持有终端凭证时仅可凭短期授权码调用。</summary>
[ApiController]
[Route("internal/collector/app")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AppCollectorActivationController(IAppCollectorPoolStore pool) : ControllerBase
{
    /// <summary>将授权码兑换为终端凭证。同一安装在有效期内可重试，后签发的凭证立即替代旧凭证。</summary>
    /// <response code="200">终端身份、配额与仅显示一次的新凭证。</response>
    /// <response code="400">激活参数不合法。</response>
    /// <response code="403">授权码无效或已失效。</response>
    /// <response code="413">请求体超过 4 KiB。</response>
    /// <response code="429">尝试次数超限，按 Retry-After 指示的秒数重试。</response>
    /// <response code="503">终端授权迁移尚未部署。</response>
    [AllowAnonymous]
    [HttpPost("activate")]
    [RequestSizeLimit(4096)]
    [EnableRateLimiting(CollectorRateLimit.ActivationPolicy)]
    [ProducesResponseType(typeof(AppActivationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AppActivationResult>> Activate([FromBody] AppActivationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            AppEnrollmentRules.ValidateActivation(request);
            return Ok(await pool.ActivateNodeAsync(request, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken));
        }
        catch (CollectorStoreException exception) { return StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception)); }
    }
}
