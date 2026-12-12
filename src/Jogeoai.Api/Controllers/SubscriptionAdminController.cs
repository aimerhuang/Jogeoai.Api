namespace Jogeoai.Api.Controllers;

/// <summary>
/// 系统管理员维护卡密批次、租户订阅指派与套餐目录；未登录 401、非系统管理员 403，依赖迁移 024。
/// 生成卡密、作废卡密、指派订阅、修改套餐目录成功后各写一条后台审计记录（迁移 072；未迁移时照常执行、不写审计）。
/// </summary>
[ApiController, Route("api/v1/admin")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class SubscriptionAdminController(ISubscriptionStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 批量生成卡密；响应一次性返回明文数组，数据库只保存 SHA-256 与末 4 位，之后无法再次查看明文。
    /// 写一条后台审计记录（plan_code.batch_create），只含批次元数据，不含任何卡密明文或末 4 位；可选原因超过 500 字符返回 400 INVALID_REASON。
    /// </summary>
    /// <param name="request">套餐编码、月数（1–36）、数量（1–500）、兑换截止时间、备注，以及可选的操作原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("plan-codes/batches"), ProducesResponseType<PlanCodeBatchResult>(201), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<PlanCodeBatchResult>> CreateBatch([FromBody] PlanCodeBatchRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return StatusCode(StatusCodes.Status201Created, await store.CreateCodeBatchAsync(request, AdminActorFactory.From(HttpContext), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>分页查询卡密（末 4 位、状态、兑换租户与时间）；可按批次、状态（unused / redeemed / revoked / expired）、套餐过滤。</summary>
    /// <param name="batchId">批次标识。</param>
    /// <param name="status">状态过滤。</param>
    /// <param name="planCode">套餐编码过滤。</param>
    /// <param name="cursor">上页返回的游标。</param>
    /// <param name="limit">每页数量，范围 1–100。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("plan-codes"), ProducesResponseType<PlanCodePage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<PlanCodePage>> ListCodes([FromQuery] Guid? batchId, [FromQuery] string? status, [FromQuery] string? planCode,
        [FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
        => await Admin(() => store.ListCodesAsync(batchId, status, planCode, cursor, limit, cancellationToken), cancellationToken);

    /// <summary>
    /// 作废未使用的卡密；已兑换返回 409 PLAN_CODE_USED，已作废幂等返回（不重复写审计）。请求体可省略；
    /// 提供时可带作废原因（最多 500 字符，超过返回 400 INVALID_REASON）。实际作废时写一条后台审计记录（plan_code.revoke）。
    /// </summary>
    /// <param name="codeId">卡密标识。</param>
    /// <param name="request">可选请求体：作废原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("plan-codes/{codeId:guid}/revoke"), ProducesResponseType<PlanCodeView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409)]
    public async Task<ActionResult<PlanCodeView>> RevokeCode(Guid codeId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] PlanCodeRevokeRequest? request, CancellationToken cancellationToken)
        => await Admin(() => store.RevokeCodeAsync(codeId, AdminActorFactory.From(HttpContext), request?.Reason, cancellationToken), cancellationToken);

    /// <summary>查看任一租户的订阅详情、用量与最近 50 条订阅事件。</summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("tenants/{tenantId:guid}/subscription"), ProducesResponseType<AdminTenantSubscriptionView>(200), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404)]
    public async Task<ActionResult<AdminTenantSubscriptionView>> GetTenantSubscription(Guid tenantId, CancellationToken cancellationToken)
        => await Admin(() => store.GetForAdminAsync(tenantId, cancellationToken), cancellationToken);

    /// <summary>
    /// 为租户指派套餐：规则与卡密升级相同，但允许降级（立即生效，不清零、不发放）。
    /// months 与 expiresAt 二选一；目标为 free_trial 时两者都省略。停用的套餐返回 404 PLAN_NOT_FOUND。
    /// 成功后写一条后台审计记录（subscription.assign），原因沿用请求中必填的 reason。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="request">目标套餐、时长或到期时间、原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("tenants/{tenantId:guid}/subscription"), ProducesResponseType<TenantSubscriptionView>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404)]
    public async Task<ActionResult<TenantSubscriptionView>> AssignTenantSubscription(Guid tenantId, [FromBody] AssignSubscriptionRequest request,
        CancellationToken cancellationToken)
        => await Admin(() => store.AssignAsync(tenantId, AdminActorFactory.From(HttpContext), request, cancellationToken), cancellationToken);

    /// <summary>
    /// 修改套餐目录的上限、月度额度、一次性赠送、文案、功能标记、推荐标记与启用状态；编码不可新增或删除，修改不追溯已发放额度。
    /// 有字段实际变化时写一条后台审计记录（plan.update，只含变化字段的旧值与新值）；可选原因超过 500 字符返回 400 INVALID_REASON。
    /// </summary>
    /// <param name="code">套餐编码。</param>
    /// <param name="update">需要修改的字段；limits 与 features 提供时整体替换；可带可选的修改原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("plans/{code}"), ProducesResponseType<SubscriptionPlanView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404)]
    public async Task<ActionResult<SubscriptionPlanView>> UpdatePlan(string code, [FromBody] SubscriptionPlanUpdate update,
        CancellationToken cancellationToken)
        => await Admin(() => store.UpdatePlanAsync(code, update, AdminActorFactory.From(HttpContext), cancellationToken), cancellationToken);

    // 系统管理员校验先于任何 Store 调用。
    private async Task<ActionResult<T>> Admin<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        => await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure ? failure : await Query(action);
}
