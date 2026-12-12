namespace Jogeoai.Api.Controllers;

/// <summary>
/// 采集参数（后台「设备管理」页的「采集参数」）：全局一组心跳间隔，保存后不需要重启任何进程。
/// 心跳间隔作用于 App 终端的全量上报，随激活与 App 绑定上报的响应下发，采集端下一个周期起生效；
/// 服务端的终端失联阈值随之推算，API 与 Worker 最长 30 秒内生效。
/// 网页探测间隔：安卓网页采集已于 2026-12-11 下线，该字段只为兼容旧前端与 068 表保留，读写照旧但不再参与任何判定。
/// 仅系统管理员可用：未登录 401、非系统管理员 403；依赖迁移 068，未执行时两个接口返回 503 COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED，
/// 采集接口不受影响，按默认值 60 / 120 运行。
/// </summary>
/// <param name="settings">采集端运行参数的读取与保存。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/collector-runtime-settings")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class CollectorRuntimeSettingsController(ICollectorRuntimeSettings settings, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>读取当前的心跳间隔与网页探测间隔、各自允许的范围和默认值，以及最后修改人与时间。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<CollectorRuntimeSettingsResponse>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<CollectorRuntimeSettingsResponse>> Get(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(async () => CollectorRuntimeSettingsResponse.From(await settings.GetViewAsync(cancellationToken)));
    }

    /// <summary>
    /// 保存间隔并返回新的设置。心跳间隔必填，须为 15–300 秒的整数；网页探测间隔可省略（保留原值），给出时须为 60–300 秒的整数；否则 400 INVALID_RUNTIME_SETTINGS；
    /// 带 expectedUpdatedAt 且与当前最后修改时间不一致时 409 COLLECTOR_RUNTIME_SETTINGS_CONFLICT。
    /// 值没有变化时不写入，最后修改人与时间不变；每次实际变更记一条审计事件（修改人、两个参数的旧值与新值）。
    /// </summary>
    /// <param name="request">两个间隔，以及可选的预期最后修改时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut, ProducesResponseType<CollectorRuntimeSettingsResponse>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CollectorRuntimeSettingsResponse>> Update([FromBody] CollectorRuntimeSettingsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null)
            return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        // A missing value, a fraction (read as -1) or a number beyond Int32 becomes 0: outside both ranges, so the store
        // answers 400 INVALID_RUNTIME_SETTINGS with the ranges before it reads or writes anything.
        // An omitted web probe interval keeps the stored value; a present but invalid one still answers 400.
        return await Query(async () => CollectorRuntimeSettingsResponse.From(await settings.SaveAsync(
            Seconds(request.HeartbeatIntervalSeconds),
            request.WebProbeIntervalSeconds is null ? null : Seconds(request.WebProbeIntervalSeconds), request.ExpectedUpdatedAt, Actor(),
            cancellationToken)));
    }

    private static int Seconds(long? value) => value is >= 1 and <= int.MaxValue ? (int)value : 0;

    private Guid Actor() => SessionAuthenticationMiddleware.GetContext(HttpContext)!.User.UserId;
}

/// <summary>采集参数的当前设置。</summary>
/// <param name="HeartbeatIntervalSeconds">心跳间隔（秒）：App 终端的全量上报。</param>
/// <param name="WebProbeIntervalSeconds">网页探测间隔（秒），兼容保留，不再参与任何判定。</param>
/// <param name="HeartbeatIntervalRange">心跳间隔允许的范围与默认值。</param>
/// <param name="WebProbeIntervalRange">网页探测间隔允许的范围与默认值。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；保存时作为 expectedUpdatedAt 传回。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；从未修改时为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；从未修改或用户不存在时为空。</param>
public sealed record CollectorRuntimeSettingsResponse(int HeartbeatIntervalSeconds, int WebProbeIntervalSeconds,
    CollectorRuntimeIntervalRange HeartbeatIntervalRange, CollectorRuntimeIntervalRange WebProbeIntervalRange,
    DateTimeOffset? UpdatedAt, Guid? UpdatedBy, string? UpdatedByName)
{
    internal static CollectorRuntimeSettingsResponse From(CollectorRuntimeSettingsView view) => new(
        view.Settings.HeartbeatIntervalSeconds, view.Settings.WebProbeIntervalSeconds,
        new(CollectorRuntimeSettings.MinHeartbeatIntervalSeconds, CollectorRuntimeSettings.MaxHeartbeatIntervalSeconds,
            CollectorRuntimeSettings.DefaultHeartbeatIntervalSeconds),
        new(CollectorRuntimeSettings.MinWebProbeIntervalSeconds, CollectorRuntimeSettings.MaxWebProbeIntervalSeconds,
            CollectorRuntimeSettings.DefaultWebProbeIntervalSeconds),
        view.UpdatedAt, view.UpdatedBy, view.UpdatedByName);
}

/// <summary>一个间隔允许的取值范围。</summary>
/// <param name="Min">最小值（秒），含。</param>
/// <param name="Max">最大值（秒），含。</param>
/// <param name="Default">默认值（秒）。</param>
public sealed record CollectorRuntimeIntervalRange(int Min, int Max, int Default);

/// <summary>保存采集参数。</summary>
/// <param name="HeartbeatIntervalSeconds">心跳间隔（秒），必填，15–300 的整数。</param>
/// <param name="WebProbeIntervalSeconds">网页探测间隔（秒），可省略（保留原值）；给出时须为 60–300 的整数。兼容保留，不再参与任何判定。</param>
/// <param name="ExpectedUpdatedAt">可选：页面读取时的最后修改时间；与当前值不一致时返回 409 COLLECTOR_RUNTIME_SETTINGS_CONFLICT，省略则不检查。</param>
public sealed record CollectorRuntimeSettingsUpdateRequest([property: AppReportSeconds] long? HeartbeatIntervalSeconds,
    [property: AppReportSeconds] long? WebProbeIntervalSeconds, DateTimeOffset? ExpectedUpdatedAt = null);
