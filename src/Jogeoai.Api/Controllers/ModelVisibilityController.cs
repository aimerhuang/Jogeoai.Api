namespace Jogeoai.Api.Controllers;

/// <summary>
/// 采集模型的全系统可见性开关（后台「模型配置」页）：国内 7 个、国际 6 个，共 13 个模型，每个模型一个开关，同时作用于该模型的
/// API、网页与 App 全部渠道。禁用后该模型对用户隐藏（目标目录、品牌监控配置、团队默认配置、提问平台范围等），所有采集入口自动剔除
/// （不建任务、不扣费、不连带跳过其他模型），各项指标不计；回答记录列表与详情仍保留其历史回答。品牌已勾选的配置不被改动，重新启用后
/// 于下一次计划时隙起自动恢复采集；错过当天定时采集的，可用「补采今日」对用到该模型的品牌补采当天缺失的组合。与编辑弹窗中的连接开关相互独立。
/// 仅系统管理员可用：未登录 401、非系统管理员 403；依赖迁移 057，未执行时返回 503 MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">模型可见性存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
/// <param name="backfill">「补采今日」服务。</param>
[ApiController, Route("api/v1/admin/model-visibility")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class ModelVisibilityController(IModelVisibilityStore store, IResearchStore adminStore,
    IModelBackfillTodayService backfill) : JogeoaiController
{
    /// <summary>列出 13 个采集模型的可见性：分组、顺序、是否启用、最后修改人与时间，以及已启用该模型目标的活动品牌数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<ModelVisibilityListView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<ModelVisibilityListView>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(cancellationToken));
    }

    /// <summary>
    /// 启用或禁用一个模型并返回其新视图。未知模型 404 MODEL_NOT_FOUND；带 expectedUpdatedAt 且与当前最后修改时间不一致时
    /// 409 MODEL_VISIBILITY_CONFLICT。禁用不取消已在途的采集任务，它们按现有流程结束、结果照常入库。
    /// 开关实际变化时写一条后台审计记录（feature_flag.model_visibility.set），提交与当前值相同不写；可选原因超过 500 字符返回 400 INVALID_REASON。
    /// </summary>
    /// <param name="engine">引擎代码，如 ernie、doubao、chatgpt。</param>
    /// <param name="request">是否启用、可选的预期最后修改时间与可选的修改原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{engine}"), ProducesResponseType<ModelVisibilityView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<ModelVisibilityView>> Update(string engine, [FromBody] ModelVisibilityUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null)
            return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        if (ModelCatalog.TryGet(engine) is null)
            return NotFound(new { error = new { code = ModelVisibilityRules.ModelNotFoundCode, message = "模型不存在。" } });
        return await Query(() => store.SetAsync(engine, request.Enabled, request.ExpectedUpdatedAt, AdminActorFactory.From(HttpContext), request.Reason,
            cancellationToken));
    }

    /// <summary>
    /// 补采今日：对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个判断，今天已到定时采集时间、
    /// 且该模型今天有应采但没采到的组合时，按渠道各补采一次，只含该模型的组合：先 API（整轮积分够才建运行，按每日监控口径扣费），
    /// 再 App（余额够这批组合的预计积分才排入补采时隙）。积分不够的渠道不补、不预留，结果标 CREDIT_INSUFFICIENT；
    /// 团队冻结、套餐不含该模型、监控暂停、还没到定时采集时间、定时采集进行中、该模型今天已采到等情况跳过并给出原因码。
    /// 同一品牌、同一模型、同一品牌本地日期最多补采一次，重复调用返回已有的补采（replayed）。同步执行、逐品牌顺序处理。
    /// 本次新发起了补采时写一条后台审计记录（collection.model_backfill_today，摘要只含计数）。
    /// 未知模型 404 MODEL_NOT_FOUND；模型当前停用 400 MODEL_DISABLED；原因超过 500 字符 400 INVALID_REASON。
    /// </summary>
    /// <param name="engine">引擎代码，如 ernie、doubao、chatgpt。</param>
    /// <param name="request">可选的操作原因；请求体可省略。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{engine}/backfill-today"), ProducesResponseType<ModelBackfillTodayView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<ModelBackfillTodayView>> BackfillToday(string engine,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ModelBackfillTodayRequest? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (ModelCatalog.TryGet(engine) is null)
            return NotFound(new { error = new { code = ModelVisibilityRules.ModelNotFoundCode, message = "模型不存在。" } });
        return await Query(() => backfill.BackfillTodayAsync(engine, AdminActorFactory.From(HttpContext), request?.Reason, cancellationToken));
    }
}
