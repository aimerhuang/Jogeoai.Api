namespace Jogeoai.Api.Controllers;

/// <summary>提供注册后的团队、品牌和引导完成接口。</summary>
/// <param name="management">品牌、竞品与提问。</param>
/// <param name="progress">引导进度。</param>
/// <param name="tenantContext">租户解析。</param>
/// <param name="monitoring">可选的每日监控服务；提供时，引导完成并新建了启用提问后立即启动监控、采集一轮并同步 App 计划。</param>
/// <param name="logger">可选日志；引导完成后监控未能启动时记录警告。</param>
[ApiController, Route("api/v1/onboarding")]
public sealed class OnboardingController(IManagementStore management, IOnboardingProgressStore progress,
    TenantContextResolver tenantContext, IPromptMonitoringService? monitoring = null, ILogger<OnboardingController>? logger = null)
    : JogeoaiController
{
    private static readonly EventId InstantCollectionFailedEvent = new(4301, "InstantCollectionFailed");

    /// <summary>读取当前登录用户的活动租户、首个品牌和引导步骤。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<OnboardingSummaryView>(200)]
    public async Task<ActionResult<OnboardingSummaryView>> Get(CancellationToken cancellationToken = default) => await Query(async () =>
    {
        var tenantId = Tenant();
        var setup = await progress.GetWorkspaceAsync(tenantId, cancellationToken);
        var brand = setup.SiteId is { } siteId
            ? await management.GetBrandAsync(tenantId, siteId, cancellationToken)
            : setup.Required ? null : (await management.ListBrandsAsync(tenantId, null, 1, cancellationToken)).Items.FirstOrDefault();
        var onboarding = brand is null ? null : await progress.GetAsync(tenantId, brand.SiteId, cancellationToken);
        var membership = TenantContextResolver.FindMembership(HttpContext, tenantId);
        return new OnboardingSummaryView(tenantId, membership, brand, onboarding, setup.TeamConfigured, setup.Required || brand is null);
    });

    /// <summary>分页列出当前租户的品牌，供引导恢复和品牌切换使用。</summary>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，范围 1–100。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("brands"), ProducesResponseType<CursorPage<BrandView>>(200)]
    public async Task<ActionResult<CursorPage<BrandView>>> Brands([FromQuery] string? cursor, [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
        => await Query(() => management.ListBrandsAsync(Tenant(), cursor, limit, cancellationToken));

    /// <summary>为当前团队创建品牌；已完成团队引导时不修改原品牌和完成状态。</summary>
    /// <param name="request">必填名称与介绍、可选官网及创建请求标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("brands"), ProducesResponseType<BrandView>(201)]
    public async Task<ActionResult<BrandView>> CreateBrand([FromBody] BrandWrite request, CancellationToken cancellationToken)
    {
        try
        {
            var tenantId = Tenant();
            BrandWriteAccess.Require(HttpContext, tenantId);
            return StatusCode(StatusCodes.Status201Created, await management.CreateBrandAsync(tenantId, request, cancellationToken));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>读取指定品牌的引导步骤和问题选择上限。</summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{siteId:guid}"), ProducesResponseType<OnboardingProgressView>(200)]
    public async Task<ActionResult<OnboardingProgressView>> Progress(Guid siteId, CancellationToken cancellationToken)
    {
        Guid tenantId;
        try { tenantId = Tenant(); }
        catch (CollectorStoreException exception) { return Error(exception); }
        var result = await progress.GetAsync(tenantId, siteId, cancellationToken);
        return result is null ? NotFound(new { error = new { code = "RESOURCE_NOT_FOUND", message = "品牌引导不存在。" } }) : Ok(result);
    }

    /// <summary>
    /// 保存用户审核后的竞品和监控问题并完成引导。首次完成且新建了启用的提问时，提交后立即启动每日监控：品牌还没有监控目标时按默认规则
    /// 启用团队目录中全部可用的 App 国内平台与 Cloro 模型，建立监控计划并采集首轮（与新建提问相同的立即采集，每次检测按每日监控计费），
    /// 并把新提问排入 App 即时采集（仅限已开放 App 渠道的团队）。监控未能启动（例如没有可用模型、余额不足）不影响引导完成，响应不变；
    /// 重复提交已完成的引导不会再次触发。
    /// </summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="request">已选择的竞品和 Prompt。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("brands/{siteId:guid}/complete"), HttpPost("/api/v1/sites/{siteId:guid}/onboarding/complete")]
    [ProducesResponseType<OnboardingCompletionView>(200)]
    public async Task<ActionResult<OnboardingCompletionView>> Complete(Guid siteId,
        [FromBody] OnboardingCompletionRequest request, CancellationToken cancellationToken)
        => await Query(async () =>
        {
            var tenantId = Writer();
            var result = await management.CompleteOnboardingAsync(tenantId, siteId, request, cancellationToken);
            // Only the call that actually created enabled prompts starts monitoring; a replay of a completed onboarding creates none.
            if (result.CreatedPromptIds is { Count: > 0 } promptIds) await StartMonitoringAsync(tenantId, siteId, promptIds, cancellationToken);
            return result;
        });

    // The onboarding has already been committed: monitoring is started best effort, the same way a new prompt is collected at once
    // (ManagementController.CreatePrompt). A brand without a plan gets its targets, plan and first run through EnsureAsync; the
    // App plan is then synchronized. Failures are only logged; cancellation of this request still propagates.
    private async Task StartMonitoringAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds, CancellationToken cancellationToken)
    {
        if (monitoring is null) return;
        try
        {
            var instant = await monitoring.CollectNewPromptsAsync(tenantId, siteId, promptIds, cancellationToken);
            // Business refusals (no available model, credits, paused) come back as a skipped result, not as an exception. A brand
            // that monitors through the App plan alone has no main plan to collect instantly: a normal state, not a warning.
            if (instant is { Status: InstantCollectionStatus.Skipped })
                logger?.Log(instant.ReasonCode == "MONITORING_TARGETS_REQUIRED" ? LogLevel.Information : LogLevel.Warning,
                    InstantCollectionFailedEvent, "OnboardingMonitoringNotStarted site={SiteId} reason={ReasonCode}", siteId, instant.ReasonCode);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger?.LogWarning(InstantCollectionFailedEvent, exception, "InstantCollectionFailed site={SiteId} error={ErrorType}",
                siteId, exception.GetType().Name);
        }
        try { await monitoring.SyncAppPlanAsync(tenantId, siteId, cancellationToken); }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger?.LogWarning(InstantCollectionFailedEvent, exception, "AppPlanSyncFailed site={SiteId} error={ErrorType}",
                siteId, exception.GetType().Name);
        }
    }

    /// <summary>确认初始团队名称，要求当前用户为团队所有者。</summary>
    /// <param name="request">团队名称。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("team"), ProducesResponseType(204)]
    public Task<IActionResult> Team([FromBody] OnboardingTeamWrite request, CancellationToken cancellationToken) => Execute(async () =>
    {
        if (SessionAuthenticationMiddleware.GetContext(HttpContext) is not { } identity) return Unauthorized();
        await progress.ConfigureTeamAsync(Tenant(), identity.User.UserId, request.Name, cancellationToken);
        return NoContent();
    });

    /// <summary>保存当前品牌的引导步骤和选择。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="request">选择草稿。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{siteId:guid}/draft"), ProducesResponseType<OnboardingProgressView>(200)]
    public async Task<ActionResult<OnboardingProgressView>> Draft(Guid siteId, [FromBody] OnboardingDraftWrite request,
        CancellationToken cancellationToken)
        => await Query(() => progress.SaveDraftAsync(Writer(), siteId, request, cancellationToken));

    private Guid Tenant() => tenantContext.Resolve(HttpContext);

    private Guid Writer()
    {
        var tenantId = Tenant();
        TenantWriteAccess.Require(HttpContext, tenantId);
        return tenantId;
    }
}
