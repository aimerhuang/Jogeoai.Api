namespace Jogeoai.Api.Controllers;

/// <summary>登录工作空间后的已选问题每日监控。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/prompt-monitoring")]
public sealed class PromptMonitoringController(IPromptMonitoringService monitoring, TenantContextResolver tenants) : JogeoaiController
{
    /// <summary>
    /// 幂等启动首轮采集和每日计划；重复登录不会重复创建。本次有要立即采集的内容时响应附带 instantCollection：已开始多少、多少因积分不足未采；
    /// 没有要采集的内容时不返回。
    /// </summary>
    [HttpPost, ProducesResponseType<PromptMonitoringView>(200)]
    public Task<ActionResult<PromptMonitoringView>> Start(Guid siteId, CancellationToken cancellationToken)
        => Monitoring(siteId, true, cancellationToken);

    /// <summary>查询真实监控进度和下次执行时间。系统管理员的只读视角下只读出已保存的计划与进度（不对账、不建计划、不插入时隙），计费信息为空。</summary>
    [HttpGet, ProducesResponseType<PromptMonitoringView>(200)]
    [AdminViewReadable(AdminViewArea.Configuration)]
    public Task<ActionResult<PromptMonitoringView>> Get(Guid siteId, CancellationToken cancellationToken)
        => Monitoring(siteId, false, cancellationToken);

    /// <summary>
    /// 预估新增监测问题后每轮（每日）的检测次数与积分，口径与每日监控预留一致；只读，不创建计划或任务。
    /// 余额不足只体现在 shortfall，不作为阻断项；blockers 列出阻止创建的原因（MONITORING_TOO_LARGE、PLAN_LIMIT_EXCEEDED、
    /// MONITORING_TARGETS_REQUIRED）。合计含国内与国外平台，暂不可用的平台不计入。domesticIneligibleCount 超出 0 到 newPromptCount 返回
    /// 400 INVALID_ESTIMATE；按旧格式提交 targetKeys 返回 409 CONFIG_FORMAT_CHANGED；viewer 返回 403。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">新增问题数与平台范围。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("estimate"), ProducesResponseType<PromptMonitoringEstimateView>(200)]
    [RejectLegacyConfig("targetKeys")]
    [TenantFreezeExempt(TenantFreezeExemption.ReadOnly)]
    public async Task<ActionResult<PromptMonitoringEstimateView>> Estimate(Guid siteId, [FromBody] PromptMonitoringEstimateRequest request,
        CancellationToken cancellationToken) => await Query(() =>
    {
        var access = tenants.RequireAccess(HttpContext);
        // Same write boundary as ManagementController.TenantForWrite: viewers cannot create prompts, nor see the shared balance.
        if (access.IsViewer) throw new CollectorStoreException("CONTENT_FORBIDDEN", "当前角色无权修改提问。", 403);
        return monitoring.EstimateAsync(access.TenantId, siteId, request, cancellationToken);
    });

    private async Task<ActionResult<PromptMonitoringView>> Monitoring(Guid siteId, bool start, CancellationToken ct) => await Query(async () =>
    {
        var access = tenants.RequireAccess(HttpContext);
        var viewer = access.IsViewer;
        // Viewers may read monitoring state but must not create a plan or
        // trigger the first billable run through the shared POST lifecycle.
        // The administrator's read-only view (F4.1) never reconciles: no selection update, no App plan, no instant slot —
        // even if the POST got past the entry layer. Ordinary viewers keep the existing lazy reconcile on GET.
        var result = access.IsAdminView
            ? await monitoring.ReadAsync(access.TenantId, siteId, ct)
            : start && !viewer
                ? await monitoring.EnsureAsync(access.TenantId, siteId, ct) : await monitoring.GetAsync(access.TenantId, siteId, ct);
        // Prompt monitoring remains readable to viewers, but the shared
        // team balance and credit settlement details follow the same
        // visibility boundary as /credits. Do not turn the redaction into
        // a zero value because zero is a meaningful balance.
        return viewer ? result with { Billing = null } : result;
    });
}
