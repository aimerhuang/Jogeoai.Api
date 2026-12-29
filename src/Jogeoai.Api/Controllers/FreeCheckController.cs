namespace Jogeoai.Api.Controllers;

/// <summary>发起免费体检所需的品牌、核心品类、竞品与收件邮箱。</summary>
/// <param name="BrandName">品牌名。</param>
/// <param name="Category">核心品类词。</param>
/// <param name="CompetitorName">竞品名。</param>
/// <param name="Email">接收 PDF 报告的邮箱，必填；报告发出后清除，除非勾选了 contactConsent。</param>
/// <param name="ContactConsent">是否愿意让顾问联系；省略为否。</param>
/// <param name="CaptchaToken">人机验证组件返回的参数，原样提交，只能使用一次；availability 的 captcha 为空时可省略。</param>
public sealed record FreeCheckRequest(string? BrandName, string? Category, string? CompetitorName, string? Email = null,
    bool? ContactConsent = null, string? CaptchaToken = null);

/// <summary>首页免费 AI 可见度体检与报告。</summary>
/// <param name="store">名额、建单与认领。</param>
/// <param name="reports">进度与报告。</param>
/// <param name="verifier">提交前的人机验证。</param>
/// <param name="logger">可选日志；只记录查看时间写入失败。</param>
[ApiController, Route("api/v1/public/visibility-checks")]
public sealed class FreeCheckController(IFreeCheckStore store, IFreeCheckReportService reports, IHumanVerifier verifier,
    ILogger<FreeCheckController>? logger = null) : JogeoaiController
{
    private static readonly EventId ViewNotRecordedEvent = new(4401, "FreeCheckViewNotRecorded");

    /// <summary>查询当前可用平台、剩余名额、无法发起体检的原因，以及提交前需要完成的人机验证。</summary>
    [AllowAnonymous, HttpGet("availability"), EnableRateLimiting(FreeCheckRateLimit.Read)]
    public async Task<ActionResult<FreeCheckAvailability>> Availability(CancellationToken ct) =>
        Ok(await store.AvailabilityAsync(FreeCheckRateLimit.ClientIp(HttpContext), ct) with { Captcha = verifier.ClientParameters });

    /// <summary>
    /// 创建体检并取得报告令牌；报告完成后以 PDF 发到所填邮箱。同一邮箱每天一份，超出返回 429 FREE_CHECK_EMAIL_LIMIT。
    /// 需要人机验证时，验证参数缺失或未通过返回 400 FREE_CHECK_CAPTCHA_FAILED；验证参数只能用一次，建单失败后须重新验证。
    /// </summary>
    [AllowAnonymous, HttpPost, RequestSizeLimit(16384), EnableRateLimiting(FreeCheckRateLimit.Create), ProducesResponseType<FreeCheckCreated>(201)]
    public async Task<ActionResult<FreeCheckCreated>> Create([FromBody] FreeCheckRequest? request, CancellationToken ct)
    {
        try
        {
            // Everything that can be refused without a network call comes first, so that a typing mistake does not use up a one-time verification.
            var input = FreeCheckRules.Normalize(request?.BrandName, request?.Category, request?.CompetitorName);
            var contact = new FreeCheckContact(FreeCheckStore.NormalizeEmail(request?.Email), request?.ContactConsent == true);
            store.EnsureOpen();
            // An outage of the verification service lets the request through (the daily quotas still hold); a clear "no" never does.
            if (await verifier.VerifyAsync(request?.CaptchaToken, ct) == HumanVerificationOutcome.Rejected)
                throw new CollectorStoreException("FREE_CHECK_CAPTCHA_FAILED", "人机验证未通过，请重新验证后提交。", 400);
            var result = await store.CreateAsync(input, contact, FreeCheckRateLimit.ClientIp(HttpContext), ct);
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
            var result = await reports.GetAsync(token, SessionAuthenticationMiddleware.GetContext(HttpContext) is not null, ct);
            if (result.Report is not null) await MarkViewedAsync(token);
            return Ok(result);
        }
        catch (CollectorStoreException ex) { return Error(ex); }
    }

    /// <summary>记录首次登录认领报告的用户。</summary>
    [HttpPost("{token}/claim"), EnableRateLimiting(FreeCheckRateLimit.Read), ProducesResponseType(204)]
    [TenantFreezeExempt(TenantFreezeExemption.UserScoped)]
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

    // Opening the finished report is what the funnel counts. It never fails or delays the read beyond one indexed update, and it is not
    // cancelled when the visitor leaves: the report has been produced for them.
    private async Task MarkViewedAsync(string token)
    {
        try { await store.MarkViewedAsync(token, CancellationToken.None); }
        catch (Exception exception)
        {
            logger?.LogWarning(ViewNotRecordedEvent, "FreeCheckViewNotRecorded error={ErrorType}", exception.GetType().Name);
        }
    }

    private NotFoundObjectResult UnknownReport() => NotFound(new { error = new { code = "FREE_CHECK_NOT_FOUND", message = "未找到这份体检报告。" } });

    private new ObjectResult Error(CollectorStoreException ex)
    {
        if (ex is FreeCheckLimitException limit) Response.Headers.RetryAfter = limit.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return base.Error(ex);
    }
}
