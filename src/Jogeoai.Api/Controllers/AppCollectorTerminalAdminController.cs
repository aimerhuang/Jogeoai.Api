namespace Jogeoai.Api.Controllers;

/// <summary>系统管理员签发和管理采集终端授权码，维护终端名称与凭证。</summary>
[ApiController, Route("api/v1/admin/collector-app"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<MonitoringAnswerErrorResponse>(401), ProducesResponseType<MonitoringAnswerErrorResponse>(403)]
[ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AppCollectorTerminalAdminController(IAppCollectorAdminStore admin, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>新建待激活终端并生成授权码，明文仅在本次响应显示。</summary>
    [HttpPost("enrollment-codes"), ProducesResponseType<AppEnrollmentReveal>(201), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(409)]
    public Task<ActionResult<AppEnrollmentReveal>> Enroll([FromBody] AppEnrollRequest request, CancellationToken cancellationToken)
        => RunAsync(() => admin.EnrollNodeAsync(request, OperatorId(), cancellationToken), cancellationToken, StatusCodes.Status201Created);

    /// <summary>为已有终端重新生成授权码。新码使用时旧凭证立即失效，模拟器与历史保留。</summary>
    /// <param name="nodeId">采集终端标识。</param>
    /// <param name="request">操作参数。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    [HttpPost("nodes/{nodeId}/enrollment-codes"), ProducesResponseType<AppEnrollmentReveal>(201)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(400), ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    public Task<ActionResult<AppEnrollmentReveal>> Reauthorize(string nodeId, [FromBody] AppReauthorizeRequest request, CancellationToken cancellationToken)
        => RunAsync(() => admin.ReauthorizeNodeAsync(nodeId, request, OperatorId(), cancellationToken), cancellationToken, StatusCodes.Status201Created);

    /// <summary>按生成时间倒序查询授权码记录，可按终端和状态筛选。</summary>
    /// <param name="nodeId">终端标识。</param>
    /// <param name="status">未使用 unused、已使用 used、已过期 expired、已撤销 revoked。</param>
    /// <param name="limit">记录数，1–200，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("enrollment-codes"), ProducesResponseType<IReadOnlyList<AppEnrollmentCodeView>>(200)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    public Task<ActionResult<IReadOnlyList<AppEnrollmentCodeView>>> ListCodes([FromQuery] string? nodeId, [FromQuery] string? status,
        [FromQuery] int? limit, CancellationToken cancellationToken)
        => RunAsync(() =>
        {
            AppEnrollmentCodeStatus? filter = status is null ? null
                : AppContractNames.TryParse<AppEnrollmentCodeStatus>(status, out var value) ? value
                : throw new CollectorStoreException("INVALID_FILTER", "不支持的授权码状态。", 400);
            return admin.ListEnrollmentCodesAsync(nodeId, filter, limit ?? 50, cancellationToken);
        }, cancellationToken);

    /// <summary>撤销尚可使用的授权码。已使用、已过期或已撤销时返回原记录。</summary>
    /// <param name="id">授权码记录标识。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    [HttpPost("enrollment-codes/{id:guid}/revoke"), ProducesResponseType<AppEnrollmentMutation>(200)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    public Task<ActionResult<AppEnrollmentMutation>> RevokeCode(Guid id, CancellationToken cancellationToken)
        => RunAsync(() => admin.RevokeEnrollmentCodeAsync(id, OperatorId(), cancellationToken), cancellationToken);

    /// <summary>修改终端名称，名称在全部终端间唯一。</summary>
    /// <param name="nodeId">采集终端标识。</param>
    /// <param name="request">操作参数。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    [HttpPut("nodes/{nodeId}/name"), ProducesResponseType<AppNodeChange>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404), ProducesResponseType<MonitoringAnswerErrorResponse>(409)]
    public Task<ActionResult<AppNodeChange>> Rename(string nodeId, [FromBody] AppRenameRequest request, CancellationToken cancellationToken)
        => RunAsync(async () => new AppNodeChange(await admin.RenameNodeAsync(nodeId, request.Name, OperatorId(), cancellationToken),
            await admin.GetNodeAsync(nodeId, cancellationToken)), cancellationToken);

    /// <summary>立即吊销当前凭证，再次采集前需重新授权。</summary>
    /// <param name="nodeId">采集终端标识。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    [HttpPost("nodes/{nodeId}/revoke-credential"), ProducesResponseType<AppNodeChange>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    public Task<ActionResult<AppNodeChange>> RevokeCredential(string nodeId, CancellationToken cancellationToken)
        => RunAsync(async () => new AppNodeChange(await admin.RevokeCredentialAsync(nodeId, OperatorId(), cancellationToken),
            await admin.GetNodeAsync(nodeId, cancellationToken)), cancellationToken);

    private Guid? OperatorId() => SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.UserId;

    private async Task<ActionResult<T>> RunAsync<T>(Func<Task<T>> work, CancellationToken ct, int status = StatusCodes.Status200OK)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { return StatusCode(status, await work()); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }
}

/// <summary>修改采集终端名称。</summary>
/// <param name="Name">新的终端名称，1–64 个字符。</param>
public sealed record AppRenameRequest(string? Name);
