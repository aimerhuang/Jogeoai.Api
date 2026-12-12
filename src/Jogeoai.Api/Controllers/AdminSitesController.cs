namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台全局品牌目录（只读）：跨租户检索品牌及其所属租户、每日监控状态、今日检测数和最近 24 小时的失败标记。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读取之前完成。
/// </summary>
/// <param name="store">品牌目录存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/sites")]
public sealed class AdminSitesController(IAdminSiteDirectoryStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 按品牌创建时间倒序（同一时间按品牌标识倒序）分页查询品牌；不含已删除租户的品牌，冻结租户的品牌照常返回。
    /// 各筛选条件可单独或组合使用，翻页使用上一页返回的 nextCursor。今日检测数按北京时间自然日统计，与租户侧「任务透视」同口径，
    /// 但不套用模型显示开关；筛选用的监控状态、失败标记与行里显示的是同一个值。
    /// 参数非法返回 400：limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR，q 超过 200 字符或 status 取值非法为
    /// INVALID_QUERY；tenantId 不是合法 GUID，monitoringEnabled、hasFailure24h 不是布尔值，limit 不是整数时返回框架默认的 400。
    /// </summary>
    /// <param name="q">搜索词：对品牌名和主域名做不区分大小写的包含匹配，最多 200 字符；不搜索别名和附加域名。</param>
    /// <param name="tenantId">所属租户精确匹配。</param>
    /// <param name="status">品牌状态：active 或 archived。</param>
    /// <param name="monitoringEnabled">每日监控是否开启：true 只返回开启的品牌，false 返回已暂停或从未建立的品牌。</param>
    /// <param name="hasFailure24h">最近 24 小时内是否有检测失败或未采集：true 或 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<AdminSitePage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<AdminSitePage>> List([FromQuery] string? q, [FromQuery] Guid? tenantId, [FromQuery] string? status,
        [FromQuery] bool? monitoringEnabled, [FromQuery] bool? hasFailure24h, [FromQuery] string? cursor, [FromQuery] int? limit,
        CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(new AdminSiteListQuery(q, tenantId, status, monitoringEnabled, hasFailure24h, cursor,
            limit), cancellationToken));
    }
}
