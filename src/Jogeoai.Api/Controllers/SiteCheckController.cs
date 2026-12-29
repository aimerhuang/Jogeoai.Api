namespace Jogeoai.Api.Controllers;

/// <summary>要检测的官网。</summary>
/// <param name="Url">官网地址，可以不带协议，例如 example.com。</param>
public sealed record SiteCheckRequest(string? Url);

/// <summary>首页的官网 AI 可读性诊断。</summary>
/// <param name="checks">读取网页、检查并分析内容。</param>
[ApiController, Route("api/v1/public/site-checks")]
public sealed class SiteCheckController(ISiteCheckService checks) : JogeoaiController
{
    private const int BusyRetrySeconds = 10;

    /// <summary>
    /// 发起一次官网诊断并返回编号与当前进度，之后用编号轮询，一般 1 到 2 分钟完成。同一网站短时间内共用一份。
    /// 完成前只有阶段和计数。完整的诊断保存 7 天并锁定（locked 为 true）：只有总体结论、六个维度的水平和前 2 条优先提升，登录后用 POST /api/v1/site-reports/claims 领取全部内容；没有完整完成或没能保存的结果不锁定。
    /// 地址无效返回 400 INVALID_SITE_URL；同时检测的人太多返回 429 SITE_CHECK_BUSY；未开放返回 404 SITE_CHECK_DISABLED。
    /// </summary>
    [AllowAnonymous, HttpPost, RequestSizeLimit(4096), EnableRateLimiting(SiteCheckRateLimit.Policy)]
    public async Task<ActionResult<SiteCheckView>> Create([FromBody] SiteCheckRequest? request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        try { return Ok(await checks.StartAsync(request?.Url, FreeCheckRateLimit.ClientIp(HttpContext), ct)); }
        catch (CollectorStoreException exception)
        {
            if (exception.StatusCode == 429) Response.Headers.RetryAfter = BusyRetrySeconds.ToString(CultureInfo.InvariantCulture);
            return Error(exception);
        }
    }

    /// <summary>读取诊断的进度或结果。完整的诊断 7 天内可以读取，是否登录都只返回锁定版；其他结果只保留约 10 分钟。编号不存在或已过期返回 404 SITE_CHECK_NOT_FOUND，需要重新发起。</summary>
    /// <param name="id">发起时返回的编号。</param>
    /// <param name="ct">取消令牌。</param>
    [AllowAnonymous, HttpGet("{id:guid}"), EnableRateLimiting(SiteCheckRateLimit.ReadPolicy)]
    public async Task<ActionResult<SiteCheckView>> Get(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await checks.GetAsync(id, ct) is { } view ? Ok(view) : Error(404, "SITE_CHECK_NOT_FOUND", "这次检测已过期，请重新检测。");
    }
}
