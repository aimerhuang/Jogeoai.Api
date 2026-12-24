namespace Jogeoai.Api.Controllers;

/// <summary>品牌监控配置（平台与采集频率）的积分预估。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/targets")]
public sealed class MonitoringTargetsEstimateController(IPromptMonitoringService monitoring, TenantContextResolver tenants) : JogeoaiController
{
    /// <summary>
    /// 预估监控配置草稿保存后的每周与下一轮检测次数、积分；只计算，不保存，也不创建计划或任务。
    /// 请求与保存（PUT /targets）相同；暂不可用的平台不报错，也不计入，在 platforms 中 available 为 false、数量为 0。
    /// 合计含国内与国外平台。因提问规则或人工排除而不采集国内平台的提问见 excludedPrompts，因各自的采集范围而少采平台的提问数见 scopeLimitedPrompts。
    /// 下一轮取品牌监控时区下一个每日监控时刻，并按采集频率过滤；余额不足只体现在 shortfall。
    /// blockers 只在没有启用任何平台（MONITORING_TARGETS_REQUIRED）或超过规模上限（MONITORING_TOO_LARGE）时有值。
    /// 按旧格式提交（targets）返回 409 CONFIG_FORMAT_CHANGED；viewer 返回 403。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">监控配置草稿。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("estimate"), ProducesResponseType<PlatformsEstimateView>(200)]
    [RejectLegacyConfig("targets")]
    [TenantFreezeExempt(TenantFreezeExemption.ReadOnly)]
    public async Task<ActionResult<PlatformsEstimateView>> Estimate(Guid siteId, [FromBody] PlatformsEstimateRequest request,
        CancellationToken cancellationToken) => await Query(() =>
    {
        var tenantId = tenants.Resolve(HttpContext);
        // Same write boundary as PUT /targets: viewers cannot edit targets, nor see the shared balance.
        TenantWriteAccess.Require(HttpContext, tenantId, message: "当前角色无权修改监控目标。");
        return monitoring.EstimateTargetsAsync(tenantId, siteId, request, cancellationToken);
    });
}
