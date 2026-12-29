namespace Jogeoai.Api.Controllers;

/// <summary>官网诊断报告：领取首页诊断、付费生成、查看与下载。报告只在本团队可见；没有执行迁移 097 时返回 503 SITE_REPORT_SCHEMA_NOT_MIGRATED。</summary>
/// <param name="reports">报告。</param>
/// <param name="tenantContext">租户解析。</param>
[ApiController, Route("api/v1/sites/{siteId:guid}/site-reports")]
public sealed class SiteReportController(ISiteReportService reports, TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>领取首页诊断并返回完整内容，每个团队一份免费；重复领取同一份返回原来的报告。</summary>
    /// <remarks>
    /// 网站与团队某个品牌的主域名或附加域名相同（不区分有没有 www）时归到那个品牌，否则归到 siteId；都没有时归到最早的品牌。团队还没有品牌时先不归，完成引导后归到新品牌。
    /// 诊断不存在或超过 7 天返回 404 SITE_CHECK_NOT_FOUND；免费的一份已用掉返回 409 SITE_REPORT_FREE_USED；siteId 不是本团队的启用品牌返回 404；只读成员返回 403。
    /// </remarks>
    /// <param name="request">首页诊断的编号与当前品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("/api/v1/site-reports/claims"), ProducesResponseType<SiteReportView>(200), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public Task<IActionResult> Claim([FromBody] SiteReportClaimRequest request, CancellationToken cancellationToken) => Execute(async () =>
    {
        var user = Writer();
        return Ok(await reports.ClaimAsync(user.TenantId, user.UserId, request, cancellationToken));
    });

    /// <summary>按时间倒序列出品牌的报告，附单价、可用积分和可以诊断的域名。只读成员的可用积分为空。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, AdminViewReadable(AdminViewArea.Analytics), ProducesResponseType<SiteReportListView>(200), ProducesResponseType(404), ProducesResponseType(503)]
    public Task<IActionResult> List(Guid siteId, CancellationToken cancellationToken) => AsUser(async user =>
    {
        var list = await reports.ListAsync(user.TenantId, siteId, cancellationToken);
        // The balance is not for viewers, the same as in CreditsController.
        return Ok(user.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase) ? list with { AvailableCredits = null } : list);
    });

    /// <summary>生成一份报告：预占 50 积分后在后台重新诊断，完整完成才扣，其他情况全部退回。需要 Idempotency-Key 请求头。</summary>
    /// <remarks>
    /// 返回 202 后用报告编号轮询，一般 1 到 2 分钟完成，离开页面不中断。重放同一幂等键返回原来的报告，不再生成；用于不同请求返回 409 IDEMPOTENCY_CONFLICT。
    /// 同一品牌同时只能生成一份（409 SITE_REPORT_GENERATING）；品牌没有官网返回 400 SITE_REPORT_WEBSITE_REQUIRED；不是本品牌的域名返回 400 SITE_REPORT_HOST_NOT_ALLOWED；
    /// 积分不足返回 402 CREDIT_INSUFFICIENT；24 小时内已失败 5 次返回 429 SITE_REPORT_TOO_MANY_FAILURES；内容分析已关闭返回 503 SITE_REPORT_UNAVAILABLE；只读成员返回 403。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">要诊断的域名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost, ProducesResponseType<SiteReportView>(202), ProducesResponseType(400), ProducesResponseType(402), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(429), ProducesResponseType(503)]
    public Task<IActionResult> Create(Guid siteId, [FromBody] SiteReportCreateRequest request, CancellationToken cancellationToken) => Execute(async () =>
    {
        var user = Writer();
        return StatusCode(202, await reports.StartAsync(new SiteReportOrder(user.TenantId, siteId, user.UserId, request.Host, IdempotencyKey()), cancellationToken));
    });

    /// <summary>读取一份报告：生成中返回进度，完成后返回完整内容。不属于本团队的这个品牌时返回 404。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="reportId">报告标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{reportId:guid}"), AdminViewReadable(AdminViewArea.Analytics), ProducesResponseType<SiteReportView>(200), ProducesResponseType(404), ProducesResponseType(503)]
    public Task<IActionResult> Get(Guid siteId, Guid reportId, CancellationToken cancellationToken) =>
        AsUser(async user => Ok(await reports.GetAsync(user.TenantId, siteId, reportId, cancellationToken)));

    /// <summary>为首页带来的报告付 50 积分，之后可以下载 PDF；已付过时直接返回，不再扣。</summary>
    /// <remarks>
    /// 先生成一次 PDF，成功才扣；不能生成时返回 503 SITE_REPORT_PDF_UNAVAILABLE，同时下载的人太多返回 429 SITE_REPORT_PDF_BUSY，都不扣积分。
    /// 积分不足返回 402 CREDIT_INSUFFICIENT；报告还没有生成好返回 409 SITE_REPORT_NOT_READY；只读成员返回 403。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="reportId">报告标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{reportId:guid}/purchase"), ProducesResponseType<SiteReportView>(200), ProducesResponseType(402), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(429), ProducesResponseType(503)]
    public Task<IActionResult> Purchase(Guid siteId, Guid reportId, CancellationToken cancellationToken) => Execute(async () =>
    {
        var user = Writer();
        return Ok(await reports.PurchaseAsync(user.TenantId, siteId, reportId, user.UserId, cancellationToken));
    });

    /// <summary>下载已付费报告的 PDF，内容是保存的那份；不产生任何扣费。没有付费返回 402 SITE_REPORT_NOT_PAID。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="reportId">报告标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{reportId:guid}/pdf"), AdminViewReadable(AdminViewArea.Analytics), ProducesResponseType<FileContentResult>(200, "application/pdf"), ProducesResponseType(402), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(429), ProducesResponseType(503)]
    public Task<IActionResult> Pdf(Guid siteId, Guid reportId, CancellationToken cancellationToken) => AsUser(async user =>
    {
        var file = await reports.PdfAsync(user.TenantId, siteId, reportId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return File(file.Content, "application/pdf", file.FileName);
    });

    private (Guid TenantId, Guid UserId, string Role) Writer()
    {
        var user = RequireUser();
        TenantWriteAccess.Require(HttpContext, user.TenantId, requireSession: true);
        return user;
    }
}
