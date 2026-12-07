namespace Jogeoai.Api.Controllers;

/// <summary>管理品牌研究候选结果和引导完成提交。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/brand-research")]
public sealed class BrandResearchController(IResearchStore store, TenantContextResolver tenantContext) : JogeoaiController
{
    /// <summary>
    /// 异步发起一次品牌研究。每个品牌同时只能有一个进行中的任务，每个团队在滚动 24 小时内最多发起 20 次（均可配置）；
    /// 相同 refreshKey 与相同内容的重放返回原任务，不计入次数。
    /// </summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="request">官网地址、品牌名称和候选数量限制。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="202">任务已创建，或命中幂等重放并返回原任务。</response>
    /// <response code="409">
    /// RESEARCH_ALREADY_ACTIVE：该品牌已有等待或进行中的研究任务，<c>error.details.jobId</c> 为现有任务标识，应改为展示或取消该任务；
    /// RESEARCH_IDEMPOTENCY_CONFLICT：refreshKey 已用于不同的研究请求（不带 details）。
    /// </response>
    /// <response code="429">RESEARCH_DAILY_LIMIT：当前团队在最近 24 小时内的研究次数已达上限（已取消和失败的任务同样计入）。</response>
    [HttpPost, ProducesResponseType<BrandResearchAccepted>(202), ProducesResponseType<MonitoringAnswerErrorResponse>(409)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(429)]
    public async Task<ActionResult<BrandResearchAccepted>> Start(Guid siteId, [FromBody] StartBrandResearchRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (tenantId, userId) = Identity();
            // 写权限检查必须排在 Store 调用之前：只读成员得到 403，不会先看到额度错误。
            TenantWriteAccess.Require(HttpContext, tenantId, requireSession: true);
            return Accepted(await store.EnqueueAsync(tenantId, siteId, userId, request, cancellationToken));
        }
        catch (ArgumentException exception) { return BadRequest(new { error = new { code = "INVALID_RESEARCH_REQUEST", message = exception.Message } }); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>查询品牌研究任务状态和候选结果。</summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="jobId">研究任务标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{jobId:guid}"), ProducesResponseType<BrandResearchJobView>(200)]
    public async Task<ActionResult<BrandResearchJobView>> Get(Guid siteId, Guid jobId, CancellationToken cancellationToken)
    {
        Guid tenantId;
        try { tenantId = Identity().TenantId; }
        catch (CollectorStoreException exception) { return Error(exception); }
        var result = await store.GetAsync(tenantId, siteId, jobId, cancellationToken);
        return result is null ? NotFound(new { error = new { code = "RESOURCE_NOT_FOUND", message = "研究任务不存在。" } }) : Ok(result);
    }

    /// <summary>取消尚未完成的品牌研究任务。</summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="jobId">研究任务标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{jobId:guid}/cancel")]
    public Task<IActionResult> Cancel(Guid siteId, Guid jobId, CancellationToken cancellationToken) => Execute(async () =>
    {
        var tenantId = Identity().TenantId;
        TenantWriteAccess.Require(HttpContext, tenantId, requireSession: true);
        return await store.CancelAsync(tenantId, siteId, jobId, cancellationToken)
            ? NoContent()
            : NotFound(new { error = new { code = "RESOURCE_NOT_FOUND", message = "研究任务不存在或已完成。" } });
    });

    // 会话用户与当前租户；未登录 401 AUTHENTICATION_REQUIRED，先于租户解析。
    private (Guid TenantId, Guid UserId) Identity() => SessionAuthenticationMiddleware.GetContext(HttpContext) is { } identity
        ? (tenantContext.Resolve(HttpContext), identity.User.UserId)
        : throw new CollectorStoreException("AUTHENTICATION_REQUIRED", "请先登录。", 401);
}
