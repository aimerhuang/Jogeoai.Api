namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「模型配置」的国内平台采集方式（迁移 093）：每个平台的主渠道与备用渠道、主渠道转备用的切换时刻、近 7 天的观察指标与引用判定明细。
/// 修改从各品牌的下一轮监控起生效，此前的立即采集与补采仍用旧设置；在途任务按生成时记下的主备执行。指标只供参考，不限制设置，系统也不会自动调整。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何读写之前完成。
/// 未执行迁移 093 时全部接口返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="routes">主备设置的读写。</param>
/// <param name="metrics">观察指标。</param>
/// <param name="citations">引用判定明细。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/platform-routes")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class PlatformRoutesController(IPlatformRouteStore routes, IPlatformRouteMetricsQuery metrics, ICitationCheckQuery citations,
    IResearchStore adminStore) : JogeoaiController
{
    /// <summary>全部国内平台的主备设置、两个渠道此刻是否可用与账号数，以及切换时刻；含版本号与最后修改人。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<PlatformRouteListView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<PlatformRouteListView>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => routes.ListAsync(cancellationToken));
    }

    /// <summary>
    /// 修改一个平台的主渠道、备用渠道与试运行标记，返回该平台的新设置。主备相同返回 400 ROUTE_CHANNEL_SAME；新选的渠道入口已停用返回
    /// 400 ROUTE_ENTRY_DISABLED，采集方式开关已关闭返回 400 ROUTE_CHANNEL_SWITCH_OFF（没有改动的渠道不校验；已暂停或没有账号的渠道可以选择）；
    /// 未知平台返回 404 PLATFORM_NOT_FOUND；expectedVersion 与当前版本不一致返回 409 PLATFORM_ROUTE_CONFLICT。
    /// 实际修改时写一条后台审计（collection_route.set），与当前设置相同时不写入。
    /// </summary>
    /// <param name="platformKey">平台代码，例如 doubao。</param>
    /// <param name="request">读取时的版本号与新的设置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{platformKey}"), ProducesResponseType<PlatformRouteView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PlatformRouteView>> Update(string platformKey, [FromBody] PlatformRouteUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => routes.UpdateAsync(platformKey, request, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 修改切换时刻（全部平台共用）：主渠道任务生成后多少小时仍未采到就转备用。不是 1–12 的整数返回 400 INVALID_SWITCH_HOURS；
    /// expectedVersion 与当前版本不一致返回 409 PLATFORM_ROUTE_CONFLICT。实际修改时写一条后台审计（collection_route_settings.set）。
    /// </summary>
    /// <param name="request">读取时的版本号与新的小时数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("settings"), ProducesResponseType<PlatformRouteSettingsView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PlatformRouteSettingsView>> UpdateSettings([FromBody] PlatformRouteSettingsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => routes.UpdateSettingsAsync(request, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 近 7 天各平台、各渠道的成功率、引用合格率与重复发题次数，备用补采的占比与原因，以及主渠道在切换时刻前约可完成的任务数与单轮最多任务数。
    /// 不含管理员测试运行。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("metrics"), ProducesResponseType<PlatformRouteMetricsView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<PlatformRouteMetricsView>> Metrics(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => metrics.GetAsync(cancellationToken));
    }

    /// <summary>
    /// 引用判定明细：每次采集尝试一行，按领取时间倒序游标分页，默认只列近 7 天不合格的；任务转备用后仍能看到主渠道那次。不含管理员测试运行，不返回回答正文。
    /// 参数错误返回 400 INVALID_QUERY（缺少平台、取值非法、时间范围超过 31 天）、INVALID_LIMIT 或 INVALID_CURSOR；未知平台返回 404 PLATFORM_NOT_FOUND。
    /// </summary>
    /// <param name="platformKey">平台代码，必填。</param>
    /// <param name="channel">渠道：app 或 web；省略时两个渠道都列。</param>
    /// <param name="verdict">判定结论：qualified（合格）、none（没有引用来源）或 below_minimum（可用来源不足 80%）；省略时只列不合格的。</param>
    /// <param name="from">领取时间下限（含），ISO 8601；省略时为 to 之前 7 天。</param>
    /// <param name="to">领取时间上限（不含），ISO 8601；省略时为现在。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("citation-checks"), ProducesResponseType<CitationCheckPage>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<CitationCheckPage>> CitationChecks([FromQuery] string? platformKey, [FromQuery] string? channel,
        [FromQuery] string? verdict, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? cursor,
        [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => citations.ListAsync(new(platformKey, channel, verdict, from, to, cursor, limit), cancellationToken));
    }
}
