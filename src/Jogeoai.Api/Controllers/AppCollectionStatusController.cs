namespace Jogeoai.Api.Controllers;

/// <summary>品牌 App 渠道（按各目标的采集频率）的采集状态。</summary>
/// <param name="status">App 渠道采集状态查询。</param>
/// <param name="tenants">租户解析。</param>
[ApiController, Route("api/v1/sites/{siteId:guid}/app-collection")]
public sealed class AppCollectionStatusController(IAppCollectionStatusQuery status, TenantContextResolver tenants) : JogeoaiController
{
    /// <summary>
    /// 读取品牌每个已启用 App 目标的采集状态：当前周期（包含现在的那个周期，长度随目标的采集频率：1天1次 / 3天1次 / 1周1次 分别为 1 / 3 / 7 天）的起止、计划数、已采集数、进行中数、未采集数及原因分布、
    /// 不进入 App 渠道的提问数，预计首次结果时间，以及最近一个已结束周期的同样统计。所有角色可读（含 viewer）。
    /// 团队未开放 App 渠道、或迁移 049 未部署时返回空的目标列表。只读，不创建计划或任务。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">App 渠道采集状态。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">当前用户不是该团队成员（TENANT_FORBIDDEN）。</response>
    /// <response code="404">品牌不存在、已归档或不属于当前团队（RESOURCE_NOT_FOUND）。</response>
    [HttpGet("status"), ProducesResponseType<AppCollectionStatusView>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(401)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(403), ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<ActionResult<AppCollectionStatusView>> Get(Guid siteId, CancellationToken cancellationToken)
        => Query(() => status.GetAsync(tenants.Resolve(HttpContext), siteId, cancellationToken));
}
