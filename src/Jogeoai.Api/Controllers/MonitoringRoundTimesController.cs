using Jogeoai.Api.Authorization;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「系统设置」的每日监控时刻（迁移 087）：每天只有一轮监控，默认 12:01，每日监控主计划（官方接口与国外大模型）与 App 计划共用，
/// 按各计划自己的时区解释，作用于所有租户的系统监控计划，不影响免费体检、公开品牌榜与用户自建计划。
/// 保存后在同一事务里对齐主计划与 App 计划（含停用的）的时刻，并从下一个时隙起生效：保留下一个时隙的本地日期、换成新时刻（当天还没执行的当天按新时刻执行，
/// 新时刻已过则立即补这一次；当天已执行的从次日新时刻开始），App 在途周期的截止同步移到新时刻（改早不丢轮）。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何读写之前完成。
/// 迁移 087 未执行时两个接口返回 503 MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED，采集按默认时刻运行。
/// </summary>
/// <param name="settings">监控轮次时刻的读取与保存。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/system-settings/monitoring-round-times"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminMonitoringRoundTimesController(IMonitoringRoundSettingsStore settings, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>读取当前的每日监控时刻、默认值，以及最后修改人与时间。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">当前设置。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">不是系统管理员（ADMIN_REQUIRED）。</response>
    /// <response code="503">迁移 087 尚未部署（MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED）。</response>
    [HttpGet, ProducesResponseType<MonitoringRoundTimesSettingsResponse>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<MonitoringRoundTimesSettingsResponse>> Get(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(async () => MonitoringRoundTimesSettingsResponse.From(await settings.GetViewAsync(cancellationToken)));
    }

    /// <summary>
    /// 保存每日监控时刻并返回新的设置与本次对齐的计划数、调整截止的任务数。规则：<c>HH:mm</c> 整分钟；不满足返回 400 MONITORING_ROUND_TIMES_INVALID。
    /// 带 expectedUpdatedAt 且与当前最后修改时间不一致返回 409 MONITORING_ROUND_TIMES_CONFLICT；与正在执行的计划冲突且重试仍失败时同样返回 409。
    /// 值没有变化时不写入、不记审计；实际变更写一条后台审计（monitoring_round_times.update）。可选原因超过 500 字符返回 400 INVALID_REASON。
    /// </summary>
    /// <param name="request">每日监控时刻、可选的预期最后修改时间与可选的修改原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">保存后的设置与对齐结果。</response>
    /// <response code="400">时刻格式或规则不满足，或原因超长。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">不是系统管理员（ADMIN_REQUIRED）。</response>
    /// <response code="409">已被其他管理员修改，或与正在执行的计划冲突（MONITORING_ROUND_TIMES_CONFLICT）。</response>
    /// <response code="503">迁移 087 尚未部署（MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPut, ProducesResponseType<MonitoringRoundTimesSaveResponse>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<MonitoringRoundTimesSaveResponse>> Update([FromBody] MonitoringRoundTimesUpdateRequest? request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null) return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        if (!MonitoringRoundTimes.TryParse(request.MainLocalTime, out var main))
            return Error(400, MonitoringRoundTimes.InvalidCode, "每日监控时刻必须是 HH:mm 格式（例如 12:01）。");
        return await Query(async () => MonitoringRoundTimesSaveResponse.From(await settings.SaveAsync(new MonitoringRoundTimes(main),
            request.ExpectedUpdatedAt, AdminActorFactory.From(HttpContext), request.Reason, cancellationToken)));
    }
}

/// <summary>
/// 每日监控时刻的只读接口（任何已登录用户可读）：前端用它显示「每天 HH:mm 采集」一类文案，不能修改。迁移 087 未执行时返回默认值
/// 12:01。系统管理员的只读视角下可读。值最多缓存 30 秒。
/// </summary>
/// <param name="settings">监控轮次时刻的读取。</param>
[ApiController, Route("api/v1/monitoring/round-times")]
public sealed class MonitoringRoundTimesController(IMonitoringRoundSettingsStore settings) : JogeoaiController
{
    /// <summary>读取当前的每日监控时刻（<c>HH:mm</c>，按各计划自己的时区解释）。未登录 401。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">当前的每日监控时刻。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    [HttpGet, AdminViewReadable(AdminViewArea.Configuration), ProducesResponseType<MonitoringRoundTimesPublicView>(200), ProducesResponseType(401)]
    public async Task<ActionResult<MonitoringRoundTimesPublicView>> Get(CancellationToken cancellationToken)
        => await Query(async () => MonitoringRoundTimesPublicView.From(await settings.GetAsync(cancellationToken)));
}

/// <summary>每日监控时刻（<c>HH:mm</c>）。每天只有一轮监控。</summary>
/// <param name="MainLocalTime">每日监控时刻（<c>HH:mm</c>，按品牌监控时区），国内与国外平台共用。</param>
public sealed record MonitoringRoundTimesPublicView(string MainLocalTime)
{
    internal static MonitoringRoundTimesPublicView From(MonitoringRoundTimes times) => new(MonitoringRoundTimes.Format(times.Main));
}

/// <summary>后台读取的每日监控时刻设置。</summary>
/// <param name="MainLocalTime">每日监控时刻（<c>HH:mm</c>）：每日监控主计划与 App 计划。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；保存时作为 expectedUpdatedAt 传回。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；从未修改时为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；从未修改或用户不存在时为空。</param>
/// <param name="Defaults">默认时刻（12:01）。</param>
public sealed record MonitoringRoundTimesSettingsResponse(string MainLocalTime, DateTimeOffset? UpdatedAt, Guid? UpdatedBy, string? UpdatedByName,
    MonitoringRoundTimesPublicView Defaults)
{
    internal static MonitoringRoundTimesSettingsResponse From(MonitoringRoundTimesView view)
        => new(MonitoringRoundTimes.Format(view.Times.Main), view.UpdatedAt, view.UpdatedBy, view.UpdatedByName,
            MonitoringRoundTimesPublicView.From(MonitoringRoundTimes.Default));
}

/// <summary>保存每日监控时刻的结果。</summary>
/// <param name="Settings">保存后的设置。</param>
/// <param name="AlignedPlanCount">本次改了时刻的系统计划数（主计划、App 计划，含停用的）；值没变时为 0。</param>
/// <param name="AdjustedTaskCount">本次把截止移到新时刻的 App 任务数；值没变时为 0。</param>
public sealed record MonitoringRoundTimesSaveResponse(MonitoringRoundTimesSettingsResponse Settings, int AlignedPlanCount, int AdjustedTaskCount)
{
    internal static MonitoringRoundTimesSaveResponse From(MonitoringRoundTimesSaveResult result)
        => new(MonitoringRoundTimesSettingsResponse.From(result.View), result.AlignedPlanCount, result.AdjustedTaskCount);
}

/// <summary>保存每日监控时刻。</summary>
/// <param name="MainLocalTime">每日监控时刻，<c>HH:mm</c>（整分钟），必填。</param>
/// <param name="ExpectedUpdatedAt">可选：页面读取时的最后修改时间；与当前值不一致时返回 409 MONITORING_ROUND_TIMES_CONFLICT，省略则不检查。</param>
/// <param name="Reason">可选的修改原因（最多 500 字符），写入后台审计。</param>
public sealed record MonitoringRoundTimesUpdateRequest(string? MainLocalTime, DateTimeOffset? ExpectedUpdatedAt = null, string? Reason = null);
