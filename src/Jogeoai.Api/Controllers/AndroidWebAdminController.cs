using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;

namespace Jogeoai.Api.Controllers;

/// <summary>系统管理员查看品牌的安卓网页采集能力并管理试点资格。</summary>
[ApiController]
[Route("api/v1/sites/{siteId:guid}/web-collection")]
public sealed class AndroidWebAdminController(AndroidWebAdminStore store, IResearchStore adminStore, TenantContextResolver tenantContext) : ControllerBase
{
    /// <summary>建单前查询当前版本能力、各站可用绑定数和所选检查的预计开始／完成时间。只读，不计费。</summary>
    /// <param name="siteId">当前租户的品牌。</param>
    /// <param name="platformCodes">要估算的平台，可重复传入 query 参数，省略时估算已开通的平台。</param>
    /// <param name="promptCount">提问数量，默认一题。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpGet("availability")]
    public Task<ActionResult<AndroidWebAvailability>> Availability(Guid siteId, [FromQuery] string[]? platformCodes,
        CancellationToken ct, [FromQuery] int promptCount = 1)
        => Run(tenant => store.Availability(tenant, siteId, platformCodes, promptCount, ct), ct);

    /// <summary>读取品牌的设备与网站绑定矩阵，包括探测、验收、占机和入库计数。</summary>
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

    /// <summary>登记或更新网站绑定，包括启用、暂停、恢复和更新已复核契约。</summary>
    [HttpPut("bindings/{platform}")]
    public Task<ActionResult<AndroidWebBindingSaved>> Binding(Guid siteId, string platform, AndroidWebBindingRequest request, CancellationToken ct)
        => Run(tenant => store.SaveBinding(tenant, siteId, platform, request, ct), ct);

    /// <summary>暂停或恢复本品牌的网页绑定。恢复后需重新探测。</summary>
    [HttpPut("bindings/{bindingId:guid}/enabled")]
    public Task<ActionResult<bool>> SetEnabled(Guid siteId, Guid bindingId, AndroidWebEnableRequest request, CancellationToken ct)
        => Run(tenant => store.SetEnabled(tenant, siteId, bindingId, request.Enabled, ct), ct);

    /// <summary>记录短题和业务题的两个检查标识，核实当前绑定两条不同提问均已入库。</summary>
    [HttpPost("bindings/{bindingId:guid}/qualify")]
    public Task<ActionResult<bool>> Qualify(Guid siteId, Guid bindingId, AndroidWebQualificationRequest request, CancellationToken ct)
        => Run(tenant => store.Qualify(tenant, siteId, bindingId, request, ct), ct);

    /// <summary>配置品牌平台的试点、单机验收或关闭模式及候选设备集合。</summary>
    [HttpPut("routes/{platform}")]
    public Task<ActionResult<bool>> Route(Guid siteId, string platform, AndroidWebRouteRequest request, CancellationToken ct)
        => Run(tenant => store.ConfigureRoute(tenant, siteId, platform, request, ct), ct);

    /// <summary>恢复指定平台的全局安卓网页熔断，并重置该平台的计数窗口。</summary>
    [HttpPost("/api/v1/admin/web-collection/circuits/{platform}/reset")]
    public async Task<IActionResult> Reset(string platform, CancellationToken ct)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { await store.ResetCircuit(platform, ct); return NoContent(); }
        catch (CollectorStoreException e) { return Failure(e); }
        catch (MySqlException e) when (e.Number == 1146) { return StatusCode(503, new { error = new { code = "WEB_ANDROID_SCHEMA_REQUIRED", message = "请先执行迁移 067。" } }); }
    }

    private async Task<ActionResult<T>> Run<T>(Func<Guid, Task<T>> action, CancellationToken ct)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { return Ok(await action(tenantContext.Resolve(HttpContext))); }
        catch (CollectorStoreException e) { return Failure(e); }
    }
    private ObjectResult Failure(CollectorStoreException e) => StatusCode(e.StatusCode, new { error = new { code = e.Code, message = e.Message } });
}
