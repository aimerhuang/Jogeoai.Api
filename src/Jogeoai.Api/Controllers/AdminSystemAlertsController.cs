namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「系统告警」（迁移 095）：接口服务端错误、报表接口拒绝前端请求、回答分析重试耗尽，合并同类后供系统管理员查看与处理，不向普通用户展示。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED；迁移 095 未执行时返回 503 SYSTEM_ALERT_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">系统告警。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/system-alerts"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminSystemAlertsController(ISystemAlertStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 按最近发生时间倒序分页查询；各筛选条件可单独或组合使用，翻页使用上一页返回的 nextCursor。翻页期间再次发生的告警会移到最前，后续页可能不再出现，刷新即可。
    /// 参数不合法返回 400：INVALID_FILTER、INVALID_LIMIT、INVALID_CURSOR。
    /// </summary>
    /// <param name="status">状态：open（未处理）或 resolved（已处理）。</param>
    /// <param name="severity">级别：error（错误）或 warning（警告）。</param>
    /// <param name="source">来源：api（接口请求）或 analysis（回答分析）。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<SystemAlertPage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<SystemAlertPage>> List([FromQuery] string? status, [FromQuery] string? severity, [FromQuery] string? source,
        [FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(new SystemAlertQuery(status, severity, source, cursor, limit), cancellationToken));
    }

    /// <summary>未处理告警的数量，用于后台角标。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("summary"), ProducesResponseType<SystemAlertSummary>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<SystemAlertSummary>> Summary(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.SummaryAsync(cancellationToken));
    }

    /// <summary>
    /// 标记已处理或重新打开，返回修改后的告警。状态没有变化时原样返回；每次实际变化写一条后台审计（system_alert.resolve / system_alert.reopen）。
    /// 已处理的告警再次发生时会自动变回未处理。错误：400 INVALID_ALERT_STATUS、400 INVALID_REASON（说明超过 500 字符）、404 SYSTEM_ALERT_NOT_FOUND。
    /// </summary>
    /// <param name="id">告警标识。</param>
    /// <param name="request">目标状态与处理说明。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPatch("{id:guid}"), ProducesResponseType<SystemAlertView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<SystemAlertView>> SetStatus(Guid id, [FromBody] SystemAlertStatusRequest? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null) return Error(400, "INVALID_REQUEST", "请求体不能为空。");
        return await Query(() => store.SetStatusAsync(id, request, AdminActorFactory.From(HttpContext), cancellationToken));
    }
}
