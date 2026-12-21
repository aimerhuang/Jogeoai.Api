namespace Jogeoai.Api.Controllers;

/// <summary>品牌监控目标（模型 × 回答模式 × 采集频率）配置的积分预估。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/targets")]
public sealed class MonitoringTargetsEstimateController(IPromptMonitoringService monitoring, TenantContextResolver tenants) : JogeoaiController
{
    /// <summary>
    /// 预估监控目标草稿保存后的每周与下一轮检测次数、积分；只计算，不保存目标、不创建计划或任务。
    /// 草稿校验与保存站点目标（PUT /targets）相同：回答模式不受支持返回 400 ANSWER_MODE_UNSUPPORTED，频率无效返回 400 FREQUENCY_INVALID，
    /// 目标（含回答模式）重复返回 400 DUPLICATE_TARGET；启用单元格超过 20 个不返回 400，而是在 blockers 中报告 MONITORING_TOO_LARGE。
    /// App 目标开启深度思考（answerMode=deep）的校验也与保存相同：平台未开放时新开启返回 400 ANSWER_MODE_UNSUPPORTED，
    /// 迁移 075 未部署时返回 503 ANSWER_MODE_SCHEMA_NOT_MIGRATED。
    /// 网页端目标（web_collector，只有快速回答）的校验也与保存相同：平台在目录中没有网页端行、或新启用网页入口不可用的平台返回 400 TARGET_NOT_ALLOWED，
    /// 开启深度思考返回 400 ANSWER_MODE_UNSUPPORTED；「网页采集」渠道关闭时网页端目标被忽略（与保存时原样保留一致）。
    /// 草稿含已启用的 App 或网页端目标时响应带 channels（api / app / web 三项），顶层每周数字是三项之和；只有网页端目标的草稿不报告 MONITORING_TARGETS_REQUIRED。
    /// 只有已启用且可参与每日监控的目标计入预估，旧桌面网页采集目标（domestic_collector）与停用目标被忽略。
    /// 下一轮取品牌时区下一个每日监控时刻（每天只有一轮，默认 12:01，可在后台系统设置修改；nextSlotKind 固定为 main），并按采集频率过滤；余额不足只体现在 shortfall。viewer 返回 403。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">监控目标草稿。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("estimate"), ProducesResponseType<MonitoringTargetsEstimateView>(200)]
    [TenantFreezeExempt(TenantFreezeExemption.ReadOnly)]
    public async Task<ActionResult<MonitoringTargetsEstimateView>> Estimate(Guid siteId, [FromBody] MonitoringTargetsEstimateRequest request,
        CancellationToken cancellationToken) => await Query(() =>
    {
        var tenantId = tenants.Resolve(HttpContext);
        // Same write boundary as PUT /targets: viewers cannot edit targets, nor see the shared balance.
        TenantWriteAccess.Require(HttpContext, tenantId, message: "当前角色无权修改监控目标。");
        return monitoring.EstimateTargetsAsync(tenantId, siteId, request, cancellationToken);
    });
}
