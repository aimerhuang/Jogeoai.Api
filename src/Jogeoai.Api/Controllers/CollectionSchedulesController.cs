namespace Jogeoai.Api.Controllers;

/// <summary>管理站点的每日或每周采集计划。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/collection-schedules")]
public sealed class CollectionSchedulesController(ICollectionScheduleStore schedules, TenantContextResolver tenantContext) : JogeoaiController
{
    /// <summary>按创建顺序列出当前站点的采集计划；每日监控（国内与国外平台）合成一条，已停用的系统计划不列出。</summary>
    /// <param name="siteId">站点标识。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，范围 1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<CursorPage<PlatformScheduleView>>(200)]
    [AdminViewReadable(AdminViewArea.Configuration)]
    public async Task<ActionResult<CursorPage<PlatformScheduleView>>> List(Guid siteId,
        [FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
        => await Query(() => schedules.ListPlatformSchedulesAsync(tenantContext.Resolve(HttpContext), siteId, cursor, limit, cancellationToken));

    /// <summary>
    /// 创建自定义采集计划；未指定 enabled 时保持关闭。计划的每个时隙运行都按每日监控同价预占积分（检测数 × 10），余额不足时该时隙
    /// 被跳过，计划保持启用。selection.platformKeys 只能是品牌已启用的国外平台：国内平台只按每日监控采集，返回 400 PLATFORM_MANUAL_RUN_UNSUPPORTED；
    /// 平台未启用返回 404 TARGET_NOT_ENABLED；暂不可用返回 400 PLATFORM_UNAVAILABLE；按旧格式提交 selection.targets 返回 409 CONFIG_FORMAT_CHANGED。
    /// 系统保留的计划名称（含仅大小写、全角或重音不同的写法）返回 409 SCHEDULE_NAME_RESERVED 或 400 INVALID_SCHEDULE_NAME；
    /// 站点的自定义计划数量达到上限（默认 20）时返回 409 SCHEDULE_LIMIT_REACHED。
    /// </summary>
    /// <param name="siteId">站点标识。</param>
    /// <param name="request">计划时区、频率和固定采集选择。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost, ProducesResponseType<PlatformScheduleView>(201), ProducesResponseType(400), ProducesResponseType(409)]
    [RejectLegacyConfig("selection.targets", "selection.promptTargets")]
    public async Task<ActionResult<PlatformScheduleView>> Create(Guid siteId,
        [FromBody] CreateCollectionScheduleRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var tenantId = Writer();
            var result = await schedules.CreateAsync(new CreateCollectionScheduleCommand(tenantId, siteId,
                request.Name, request.Cadence, request.DayOfWeek, request.LocalTime, request.TimeZone,
                await SelectionAsync(tenantId, siteId, request.Selection, cancellationToken), request.Enabled), cancellationToken);
            return CreatedAtAction(nameof(List), new { siteId }, await schedules.DescribeAsync(tenantId, result, cancellationToken));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 修改计划配置或启停状态；已领取的时隙仍使用领取时快照。启停「每日监控」对国内与国外平台同时生效。
    /// 只监控国内平台的品牌，「每日监控」只能修改 enabled，修改其他属性返回 400 INVALID_SCHEDULE。已停用的系统计划不能再修改（400 INVALID_SCHEDULE）。
    /// selection 的规则同创建。每日监控不能改名（409 SCHEDULE_NAME_LOCKED）；它的时刻由后台系统设置的每日监控时刻决定，localTime 与当前值不同时返回
    /// 400 SYSTEM_SCHEDULE_TIME_LOCKED（与当前值相同视为未修改），时区与启停照常可改；自定义计划不能改名为系统保留的计划名称
    /// （409 SCHEDULE_NAME_RESERVED 或 400 INVALID_SCHEDULE_NAME）。
    /// </summary>
    /// <param name="siteId">站点标识。</param>
    /// <param name="id">计划标识。</param>
    /// <param name="request">要修改的属性；未传属性保持原值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPatch("{id:guid}"), ProducesResponseType<PlatformScheduleView>(200), ProducesResponseType(400), ProducesResponseType(404)]
    [ProducesResponseType(409), RejectLegacyConfig("selection.targets", "selection.promptTargets")]
    public async Task<ActionResult<PlatformScheduleView>> Update(Guid siteId, Guid id,
        [FromBody] UpdateCollectionScheduleRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var tenantId = Writer();
            var result = await schedules.UpdateAsync(new UpdateCollectionScheduleCommand(tenantId, siteId, id, request.ExpectedVersion,
                request.Name, request.Cadence, request.DayOfWeek, request.LocalTime, request.TimeZone,
                request.Selection is null ? null : await SelectionAsync(tenantId, siteId, request.Selection, cancellationToken), request.Enabled), cancellationToken);
            return result is null ? NotFound(new { error = new { code = "RESOURCE_NOT_FOUND", message = "计划不存在。" } })
                : Ok(await schedules.DescribeAsync(tenantId, result, cancellationToken));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private Task<CollectionScheduleSelection> SelectionAsync(Guid tenantId, Guid siteId, PlatformScheduleSelection? selection, CancellationToken cancellationToken)
        => selection is null ? throw new CollectorStoreException("INVALID_SCHEDULE_SELECTION", "计划选择不能为空。", 400)
            : schedules.ExpandSelectionAsync(tenantId, siteId, selection, cancellationToken);

    // 只读角色（viewer）不能写；其他角色与开发环境兼容桥放行。
    private Guid Writer()
    {
        var access = tenantContext.RequireAccess(HttpContext);
        if (access.IsViewer)
            throw new CollectorStoreException("CONTENT_FORBIDDEN", "当前角色无权修改监控计划。", 403);
        return access.TenantId;
    }
}

/// <summary>创建采集计划的请求。</summary>
/// <param name="Name">计划名称；不能使用系统保留的计划名称。</param>
/// <param name="Cadence">daily 或 weekly。</param>
/// <param name="DayOfWeek">每周执行日；星期日为 0，星期六为 6。</param>
/// <param name="LocalTime">当地时刻，格式 HH:mm。</param>
/// <param name="TimeZone">IANA 时区标识。</param>
/// <param name="Selection">固定的提问、平台和样本数。</param>
/// <param name="Enabled">是否立即启用，默认为关闭。</param>
public sealed record CreateCollectionScheduleRequest(string Name, string Cadence, int? DayOfWeek,
    string LocalTime, string TimeZone, PlatformScheduleSelection Selection, bool Enabled = false);

/// <summary>修改采集计划的请求；null 属性保持原值。</summary>
/// <param name="ExpectedVersion">当前配置版本，版本不匹配返回 409。</param>
/// <param name="Name">新的名称；每日监控不能改名，自定义计划不能改为系统保留的计划名称。</param>
/// <param name="Cadence">新的 daily 或 weekly 频率。</param>
/// <param name="DayOfWeek">新的每周执行日。</param>
/// <param name="LocalTime">新的当地时刻。</param>
/// <param name="TimeZone">新的 IANA 时区。</param>
/// <param name="Selection">新的固定采集选择。</param>
/// <param name="Enabled">新的启用状态。</param>
public sealed record UpdateCollectionScheduleRequest(int ExpectedVersion, string? Name = null, string? Cadence = null,
    int? DayOfWeek = null, string? LocalTime = null, string? TimeZone = null,
    PlatformScheduleSelection? Selection = null, bool? Enabled = null);
