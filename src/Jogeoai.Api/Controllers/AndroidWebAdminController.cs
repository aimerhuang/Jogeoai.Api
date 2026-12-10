namespace Jogeoai.Api.Controllers;

/// <summary>
/// 系统管理员查看品牌的安卓网页采集能力并设置品牌路由。迁移 070 且共享绑定开关开启时：绑定由采集终端上报、所有品牌共用，
/// 本品牌的绑定列表只读；登记绑定和提交验收返回 410 WEB_BINDING_MANAGED_BY_NODE；路由只有开启 / 关闭，没有路由行视为开启。
/// 全局的绑定矩阵、账号和实绩见 /api/v1/admin/web-collection。
/// </summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/web-collection")]
public sealed class AndroidWebAdminController(AndroidWebAdminStore store, IResearchStore adminStore, TenantContextResolver tenantContext) : JogeoaiController
{
    /// <summary>
    /// 建单前查询当前版本能力、各站可用绑定数和所选检查的预计开始／完成时间。只读，不计费。
    /// 迁移 070 之后可用绑定含所有共享绑定，排队预估按全局队列算，没有路由行的平台视为开启（mode 为 on）。
    /// </summary>
    /// <param name="siteId">当前租户的品牌。</param>
    /// <param name="platformCodes">要估算的平台，可重复传入 query 参数，省略时估算已开通的平台。</param>
    /// <param name="promptCount">提问数量，默认一题。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpGet("availability")]
    public Task<ActionResult<AndroidWebAvailability>> Availability(Guid siteId, [FromQuery] string[]? platformCodes,
        CancellationToken ct, [FromQuery] int promptCount = 1)
        => Run(tenant => store.Availability(tenant, siteId, platformCodes, promptCount, ct), ct);

    /// <summary>
    /// 读取品牌可用的设备与网站绑定，包括探测、验收、占机和本品牌任务的入库计数。迁移 070 之后只读：含共享绑定和本品牌的存量绑定，
    /// 不含已撤回声明的绑定；新页面请改用全局矩阵 GET /api/v1/admin/web-collection/bindings。本接口保留一个版本。
    /// </summary>
    [HttpGet("bindings")]
    public Task<ActionResult<IReadOnlyList<AndroidWebBindingView>>> Bindings(Guid siteId, CancellationToken ct)
        => Run(tenant => store.Bindings(tenant, siteId, ct), ct);

    /// <summary>查询本品牌近十四天建单批次的各平台采集实绩，可按节点和设备对账。全池未指派检查仅计入平台汇总。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="nodeId">宿主节点标识，和 deviceId 同时提供。</param>
    /// <param name="deviceId">设备标识。计划数含本机已领取或明确单独指派给本机的检查，其余实绩仅计本机尝试。</param>
    [HttpGet("metrics")]
    public Task<ActionResult<IReadOnlyList<AndroidWebPlatformMetrics>>> Metrics(Guid siteId, CancellationToken ct,
        [FromQuery] string? nodeId = null, [FromQuery] string? deviceId = null)
        => Run(tenant => store.Metrics(tenant, siteId, ct, nodeId, deviceId), ct);

    /// <summary>从检查下钻到设备、账号代号、契约、发送意图和原始回执。</summary>
    [HttpGet("checks/{checkId:guid}/attempts")]
    public Task<ActionResult<IReadOnlyList<AndroidWebAttemptView>>> Attempts(Guid siteId, Guid checkId, CancellationToken ct)
        => Run(tenant => store.Attempts(tenant, siteId, checkId, ct), ct);

    /// <summary>
    /// 登记或更新网站绑定（旧流程）。迁移 070 且共享绑定开关开启时绑定由采集终端上报，返回 410 WEB_BINDING_MANAGED_BY_NODE。
    /// </summary>
    [HttpPut("bindings/{platform}"), ProducesResponseType<AndroidWebBindingSaved>(200), ProducesResponseType(410)]
    public Task<ActionResult<AndroidWebBindingSaved>> Binding(Guid siteId, string platform, AndroidWebBindingRequest request, CancellationToken ct)
        => Run(tenant => store.SaveBinding(tenant, siteId, platform, request, ct), ct);

    /// <summary>
    /// 暂停或恢复本品牌的网页绑定（旧流程），恢复后需重新探测。迁移 070 且共享绑定开关开启时绑定可能为所有品牌共用，
    /// 返回 410 WEB_BINDING_MANAGED_BY_NODE，请改用全局接口 PUT /api/v1/admin/web-collection/bindings/{bindingId}/enabled。
    /// </summary>
    [HttpPut("bindings/{bindingId:guid}/enabled"), ProducesResponseType<bool>(200), ProducesResponseType(410)]
    public Task<ActionResult<bool>> SetEnabled(Guid siteId, Guid bindingId, AndroidWebEnableRequest request, CancellationToken ct)
        => Run(tenant => store.SetEnabled(tenant, siteId, bindingId, request.Enabled, ct), ct);

    /// <summary>
    /// 记录短题和业务题的两个检查标识，核实当前绑定两条不同提问均已入库（旧流程）。迁移 070 且共享绑定开关开启时由自动验证取代，
    /// 返回 410 WEB_BINDING_MANAGED_BY_NODE。
    /// </summary>
    [HttpPost("bindings/{bindingId:guid}/qualify"), ProducesResponseType<bool>(200), ProducesResponseType(410)]
    public Task<ActionResult<bool>> Qualify(Guid siteId, Guid bindingId, AndroidWebQualificationRequest request, CancellationToken ct)
        => Run(tenant => store.Qualify(tenant, siteId, bindingId, request, ct), ct);

    /// <summary>
    /// 设置品牌平台的路由。迁移 070 且共享绑定开关开启时只有 on（开启）/ off（关闭）：旧前端传来的 pilot、qualification 当作 on，
    /// 候选设备集被忽略并清空；生效值变化时写审计事件 web_route_changed。其他模式值 400 INVALID_WEB_ANDROID_CONFIG。
    /// 未迁移或开关关闭时沿用试点、单机验收和关闭模式及候选设备集合。
    /// </summary>
    [HttpPut("routes/{platform}")]
    public Task<ActionResult<bool>> Route(Guid siteId, string platform, AndroidWebRouteRequest request, CancellationToken ct)
        => Run(tenant => store.ConfigureRoute(tenant, siteId, platform, request, ct,
            SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.UserId), ct);

    /// <summary>恢复指定平台的全局安卓网页熔断，并重置该平台的计数窗口。</summary>
    [HttpPost("/api/v1/admin/web-collection/circuits/{platform}/reset")]
    public async Task<IActionResult> Reset(string platform, CancellationToken ct)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { await store.ResetCircuit(platform, ct); return NoContent(); }
        catch (CollectorStoreException e) { return Error(e); }
        catch (MySqlException e) when (e.Number == 1146) { return Error(503, "WEB_ANDROID_SCHEMA_REQUIRED", "请先执行迁移 067。"); }
    }

    private async Task<ActionResult<T>> Run<T>(Func<Guid, Task<T>> action, CancellationToken ct)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { return Ok(await action(tenantContext.Resolve(HttpContext))); }
        catch (CollectorStoreException e) { return Error(e); }
    }
}
