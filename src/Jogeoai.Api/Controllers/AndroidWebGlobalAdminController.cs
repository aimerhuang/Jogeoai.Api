namespace Jogeoai.Api.Controllers;

/// <summary>
/// 安卓网页采集的全局管理（迁移 070 之后绑定由采集终端上报、所有品牌共用）：绑定矩阵、暂停 / 恢复 / 批准、确认身份并重新验证、
/// 账号停用与配额、全局近十四天实绩。仅系统管理员可用：未登录 401、非系统管理员 403；未执行迁移 070 时返回 503
/// ANDROID_WEB_SHARED_SCHEMA_NOT_MIGRATED。写操作只在状态实际变化时写审计事件，操作人记为 operator:{用户}。
/// </summary>
/// <param name="store">安卓网页管理存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/web-collection")]
public sealed class AndroidWebGlobalAdminController(AndroidWebAdminStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 读取全局绑定矩阵：网页终端、模拟器和 7 个网站的绑定及其阶段（stage）。阶段为 verifying 时附自动验证进度（verify）；
    /// 没有绑定的格子给出「未上报」原因（terminal_offline、collector_outdated、device_over_quota、platform_unsupported、site_not_declared），
    /// 并附终端最近一次心跳里被拒的模拟器和网站。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    [HttpGet("bindings")]
    [ProducesResponseType<AndroidWebMatrix>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public Task<ActionResult<AndroidWebMatrix>> Bindings(CancellationToken ct) => Run(_ => store.Matrix(ct), ct);

    /// <summary>
    /// 暂停或恢复一条绑定；对待批准的绑定，enabled=true 即批准。恢复后需要一次新的探测才能派单，身份不符不会因恢复而解除。
    /// 绑定不存在时 404 WEB_ANDROID_BINDING_NOT_FOUND；请求体缺失时 400 INVALID_REQUEST。
    /// </summary>
    /// <param name="bindingId">绑定标识。</param>
    /// <param name="request">目标启用状态。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpPut("bindings/{bindingId:guid}/enabled")]
    [ProducesResponseType<AndroidWebBindingChange>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AndroidWebBindingChange>> SetEnabled(Guid bindingId, [FromBody] AndroidWebEnableRequest? request, CancellationToken ct)
    {
        // 先校验身份（401 / 403），再校验请求体：未登录的请求不因缺请求体而得到 400。
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        if (request is null) return InvalidBody();
        try { return Ok(await store.SetBindingEnabled(bindingId, request.Enabled, SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.UserId, ct)); }
        catch (CollectorStoreException e) { return Error(e); }
    }

    /// <summary>
    /// 确认身份并重新验证（解除身份不符），或立即重试验证：清空验证、退避归零，由自动验证重新建题。
    /// 身份不符时，请求里的 browserPackage（可省略，省略时取终端最近一次心跳声明的包名）成为新的身份基准。
    /// 包名不合规 400 INVALID_WEB_ANDROID_CONFIG；绑定不存在 404 WEB_ANDROID_BINDING_NOT_FOUND；有在途验证题 409 WEB_ANDROID_VERIFICATION_IN_FLIGHT；
    /// 不是身份不符的存量绑定无法自动验证 409 WEB_ANDROID_REVERIFY_UNSUPPORTED。
    /// </summary>
    /// <param name="bindingId">绑定标识。</param>
    /// <param name="request">可选：确认的新浏览器包名。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpPost("bindings/{bindingId:guid}/reverify")]
    [ProducesResponseType<AndroidWebBindingChange>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public Task<ActionResult<AndroidWebBindingChange>> Reverify(Guid bindingId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] AndroidWebReverifyRequest? request,
        CancellationToken ct)
        => Run(user => store.Reverify(bindingId, request, user, ct), ct);

    /// <summary>列出安卓网页账号（全局，不属于品牌）及近 1 / 24 小时用量（各品牌合计）。平台不受支持时 400 INVALID_WEB_ANDROID_CONFIG。</summary>
    /// <param name="ct">取消令牌。</param>
    /// <param name="platformCode">只看某个平台，可省略。</param>
    [HttpGet("accounts")]
    [ProducesResponseType<IReadOnlyList<AndroidWebAccountView>>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public Task<ActionResult<IReadOnlyList<AndroidWebAccountView>>> Accounts(CancellationToken ct, [FromQuery] string? platformCode = null)
        => Run(_ => store.Accounts(platformCode, ct), ct);

    /// <summary>
    /// 停用 / 启用账号或修改配额，省略的字段不变。启用同时清除冷却和待人工验证。范围：每小时 1–60、每 24 小时 1–1000 且不小于每小时、
    /// 最小间隔 0–86400 秒，不合规 400 INVALID_WEB_ANDROID_ACCOUNT；账号不存在 404 WEB_ANDROID_ACCOUNT_NOT_FOUND。
    /// </summary>
    /// <param name="accountId">账号标识。</param>
    /// <param name="request">要修改的内容。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpPut("accounts/{accountId:guid}")]
    [ProducesResponseType<AndroidWebAccountView>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public Task<ActionResult<AndroidWebAccountView>> UpdateAccount(Guid accountId, [FromBody] AndroidWebAccountUpdate? request, CancellationToken ct)
        => Run(user => store.UpdateAccount(accountId, request, user, ct), ct);

    /// <summary>全局近十四天实绩，按终端、设备和平台；验证题单列（verification*），不计入正式任务的发送和入库。</summary>
    /// <param name="ct">取消令牌。</param>
    [HttpGet("metrics")]
    [ProducesResponseType<IReadOnlyList<AndroidWebDeviceMetrics>>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public Task<ActionResult<IReadOnlyList<AndroidWebDeviceMetrics>>> Metrics(CancellationToken ct) => Run(_ => store.GlobalMetrics(ct), ct);

    private ObjectResult InvalidBody() => Error(400, "INVALID_REQUEST", "缺少请求体。");

    private async Task<ActionResult<T>> Run<T>(Func<Guid?, Task<T>> action, CancellationToken ct)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, ct) is { } failure) return failure;
        try { return Ok(await action(SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.UserId)); }
        catch (CollectorStoreException e) { return Error(e); }
    }
}
