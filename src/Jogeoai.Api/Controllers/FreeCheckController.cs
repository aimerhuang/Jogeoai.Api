using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Jogeoai.Api.Controllers;

/// <summary>发起免费体检所需的品牌、核心品类与竞品。</summary>
/// <param name="BrandName">品牌名。</param>
/// <param name="Category">核心品类词。</param>
/// <param name="CompetitorName">竞品名。</param>
public sealed record FreeCheckRequest(string? BrandName, string? Category, string? CompetitorName);

/// <summary>首页免费 AI 可见度体检与报告。</summary>
[ApiController]
[Route("api/v1/public/visibility-checks")]
public sealed class FreeCheckController(IFreeCheckStore store, IFreeCheckReportService reports) : ControllerBase
{
    /// <summary>查询当前可用平台、剩余名额及无法发起体检的原因。</summary>
    [AllowAnonymous, HttpGet("availability"), EnableRateLimiting(FreeCheckRateLimit.Read)]
    public async Task<ActionResult<FreeCheckAvailability>> Availability(CancellationToken ct) =>
        Ok(await store.AvailabilityAsync(FreeCheckRateLimit.ClientIp(HttpContext), ct));

    /// <summary>创建体检并取得报告令牌。</summary>
    [AllowAnonymous, HttpPost, RequestSizeLimit(4096), EnableRateLimiting(FreeCheckRateLimit.Create)]
    [ProducesResponseType<FreeCheckCreated>(StatusCodes.Status201Created)]
    public async Task<ActionResult<FreeCheckCreated>> Create([FromBody] FreeCheckRequest? request, CancellationToken ct)
    {
        try
        {
            var input = FreeCheckRules.Normalize(request?.BrandName, request?.Category, request?.CompetitorName);
            var result = await store.CreateAsync(input, FreeCheckRateLimit.ClientIp(HttpContext), ct);
            return CreatedAtAction(nameof(Get), new { token = result.Token }, result);
        }
        catch (CollectorStoreException ex) { return Error(ex); }
    }

    /// <summary>读取体检进度或报告，已登录用户可查看全文与完整引用。</summary>
    [AllowAnonymous, HttpGet("{token}"), EnableRateLimiting(FreeCheckRateLimit.Read)]
    public async Task<ActionResult<FreeCheckResult>> Get(string token, CancellationToken ct)
    {
        try
        {
            if (!FreeCheckDefinition.IsToken(token)) return UnknownReport();
            return Ok(await reports.GetAsync(token, SessionAuthenticationMiddleware.GetContext(HttpContext) is not null, ct));
        }
        catch (CollectorStoreException ex) { return Error(ex); }
    }

    /// <summary>记录首次登录认领报告的用户。</summary>
    [HttpPost("{token}/claim"), EnableRateLimiting(FreeCheckRateLimit.Read)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Claim(string token, CancellationToken ct)
    {
        var session = SessionAuthenticationMiddleware.GetContext(HttpContext);
        if (session is null) return Unauthorized(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        try
        {
            if (!FreeCheckDefinition.IsToken(token)) return UnknownReport();
            await store.ClaimAsync(token, session.User.UserId, ct);
            return NoContent();
        }
        catch (CollectorStoreException ex) { return Error(ex); }
    }

    private NotFoundObjectResult UnknownReport() => NotFound(new { error = new { code = "FREE_CHECK_NOT_FOUND", message = "未找到这份体检报告。" } });

    private ObjectResult Error(CollectorStoreException ex)
    {
        if (ex is FreeCheckLimitException limit) Response.Headers.RetryAfter = limit.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return StatusCode(ex.StatusCode, StoreErrorResponse.Body(ex));
    }
}
