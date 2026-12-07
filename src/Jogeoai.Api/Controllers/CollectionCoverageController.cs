using Jogeoai.Api.Authorization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>品牌当前周期的采集完成度复核与一键补采（API 渠道与 App 渠道分开计算）。</summary>
/// <param name="coverage">采集完成度复核与补采服务。</param>
/// <param name="tenants">租户解析。</param>
[ApiController]
[Route("api/v1/sites/{siteId:guid}")]
public sealed class CollectionCoverageController(ICollectionCoverageService coverage, TenantContextResolver tenants) : ControllerBase
{
    /// <summary>
    /// 复核品牌当前周期的采集完成度：应采数、已采数、进行中数、失败数、未生成数、未到采集时间数，以及缺失的「提问 × 目标」清单和原因码。
    /// API 渠道按主计划时区的品牌本地今天计算；App 渠道按各平台当前采集频率的周期计算，两个口径分开返回。应采按当前配置重算。
    /// 所有角色可读（含查看者）；查看者的响应里补采预计积分为空。只读，不创建计划、运行或任务。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">当前周期的采集完成度。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">当前用户不是该团队成员（TENANT_FORBIDDEN）。</response>
    /// <response code="404">品牌不存在、已归档或不属于当前团队（RESOURCE_NOT_FOUND）。</response>
    [HttpGet("collection-coverage")]
    [ProducesResponseType(typeof(CollectionCoverageView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CollectionCoverageView>> Get(Guid siteId, CancellationToken cancellationToken)
    {
        try
        {
            var tenantId = tenants.Resolve(HttpContext);
            var view = await coverage.GetAsync(tenantId, siteId, cancellationToken);
            // Viewers read the coverage but not credit figures, the same boundary as the prompt-monitoring billing view. Null, never
            // zero: zero is a meaningful amount.
            if (IsViewer(tenantId))
                view = view with
                {
                    Api = view.Api is null ? null : view.Api with { EstimatedBackfillCredits = null },
                    App = view.App is null ? null : view.App with { EstimatedBackfillCredits = null },
                };
            return Ok(view);
        }
        catch (CollectorStoreException error)
        { return StatusCode(error.StatusCode, StoreErrorResponse.Body(error)); }
    }

    /// <summary>
    /// 一键补采：对 API 与 App 两个渠道当前周期的缺失项（失败与未生成）发起补采，还没到采集时间的组合不补。
    /// API 渠道为缺失组合建立一轮按每日监控计费的运行；App 渠道插入一个补采时隙，只重新排队本周期内已记为未采集（积分已释放）
    /// 或还没有任务的组合，仍在排队的组合与已暂停的平台不排队。同一个 Idempotency-Key 对每个渠道最多建立一轮运行或一个补采时隙，
    /// 重复调用返回它们。业务结果一律 200，未提交的原因见各渠道的 reasonCode（余额不足、Provider 未配置、计划暂停、监控未开始、
    /// 定时采集进行中、平台暂停、渠道未开放等）。owner、admin、member 可调用，查看者返回 403。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="idempotencyKey">幂等键（请求头 Idempotency-Key，8–191 个字符）；服务端只保存它的摘要。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">两个渠道的补采结果。</response>
    /// <response code="400">缺少幂等键（IDEMPOTENCY_KEY_REQUIRED）或长度不符（INVALID_IDEMPOTENCY_KEY）。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">查看者无权补采（CONTENT_FORBIDDEN），或当前用户不是该团队成员（TENANT_FORBIDDEN）。</response>
    /// <response code="404">品牌不存在、已归档或不属于当前团队（RESOURCE_NOT_FOUND）。</response>
    [HttpPost("collection-runs")]
    [ProducesResponseType(typeof(CollectionBackfillView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CollectionBackfillView>> Backfill(Guid siteId, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var tenantId = tenants.Resolve(HttpContext);
            // Before any store call (authorization.md §3).
            TenantWriteAccess.Require(HttpContext, tenantId, message: "当前角色为只读，无权发起补采。");
            return Ok(await coverage.BackfillAsync(tenantId, siteId, idempotencyKey, cancellationToken));
        }
        catch (CollectorStoreException error)
        { return StatusCode(error.StatusCode, StoreErrorResponse.Body(error)); }
    }

    private bool IsViewer(Guid tenantId)
    {
        var membership = SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.Memberships
            .FirstOrDefault(item => item.TenantId == tenantId && item.Status == "active");
        return membership?.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase) == true;
    }
}
