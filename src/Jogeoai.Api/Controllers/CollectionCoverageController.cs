namespace Jogeoai.Api.Controllers;

/// <summary>品牌当前周期的采集完成度复核与一键补采。</summary>
/// <param name="coverage">采集完成度复核与补采服务。</param>
/// <param name="tenants">租户解析。</param>
[ApiController, Route("api/v1/sites/{siteId:guid}")]
public sealed class CollectionCoverageController(ICollectionCoverageService coverage, TenantContextResolver tenants) : JogeoaiController
{
    /// <summary>
    /// 复核品牌当前周期的采集完成度，每个已启用的平台一项：应采数、已采数、进行中数、失败数、未生成数、未到采集时间数，以及缺失的提问和原因码。
    /// 应采按当前配置重算；国内平台按各自采集频率的周期计算，国外平台按品牌本地今天到期的采集计算。暂不可用的平台只统计本周期已有的任务。
    /// state 为品牌的监控状态（active、not_started、paused）。所有角色可读（含查看者）；查看者的响应里补采预计积分为空。只读，不创建计划、运行或任务。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">当前周期的采集完成度。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">当前用户不是该团队成员（TENANT_FORBIDDEN）。</response>
    /// <response code="404">品牌不存在、已归档或不属于当前团队（RESOURCE_NOT_FOUND）。</response>
    [HttpGet("collection-coverage"), ProducesResponseType<CollectionCoverageView>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(401)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(403), ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public async Task<ActionResult<CollectionCoverageView>> Get(Guid siteId, CancellationToken cancellationToken) => await Query(async () =>
    {
        var access = tenants.RequireAccess(HttpContext);
        var view = await coverage.GetAsync(access.TenantId, siteId, cancellationToken);
        // Viewers read the coverage but not credit figures, the same boundary as the prompt-monitoring billing view. Null, never
        // zero: zero is a meaningful amount.
        return access.IsViewer ? view with { EstimatedBackfillCredits = null } : view;
    });

    /// <summary>
    /// 一键补采：补采当前周期还没有采到结果的「提问 × 平台」组合，还没到采集时间的不补。本周期还没结束的任务只重新下发（requeuedCount，
    /// 不新建，也不另扣积分），正在采集的跳过（leasedCount），都已结束且未采到或还没有任务的组合新排队（queuedCount，采到才扣积分）。
    /// 积分不够时国内平台按提问创建顺序够几条补几条，其余计入 skippedForCredits；国外平台不够整批则不补。暂不可用的平台不新排队，
    /// 原因见 platforms。全部平台合成一组结果。同一个 Idempotency-Key 重复调用返回已提交的补采，不重复补采。业务结果一律 200，未补采的原因见
    /// reasonCode（余额不足、平台暂不可用、计划暂停、监控未开始、定时采集进行中等）。owner、admin、member 可调用，查看者返回 403。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="idempotencyKey">幂等键（请求头 Idempotency-Key，8–191 个字符）；服务端只保存它的摘要。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">补采结果。</response>
    /// <response code="400">缺少幂等键（IDEMPOTENCY_KEY_REQUIRED）或长度不符（INVALID_IDEMPOTENCY_KEY）。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">查看者无权补采（CONTENT_FORBIDDEN），或当前用户不是该团队成员（TENANT_FORBIDDEN）。</response>
    /// <response code="404">品牌不存在、已归档或不属于当前团队（RESOURCE_NOT_FOUND）。</response>
    [HttpPost("collection-runs"), ProducesResponseType<CollectionBackfillView>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(401), ProducesResponseType<MonitoringAnswerErrorResponse>(403)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    public async Task<ActionResult<CollectionBackfillView>> Backfill(Guid siteId, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken) => await Query(() =>
    {
        var tenantId = tenants.Resolve(HttpContext);
        // Before any store call (authorization.md §3).
        TenantWriteAccess.Require(HttpContext, tenantId, message: "当前角色为只读，无权发起补采。");
        return coverage.BackfillAsync(tenantId, siteId, idempotencyKey, cancellationToken);
    });
}
