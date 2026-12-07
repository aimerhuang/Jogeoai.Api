namespace Jogeoai.Api.Controllers;

/// <summary>提供注册后的团队、品牌和引导完成接口。</summary>
[ApiController, Route("api/v1/onboarding")]
public sealed class OnboardingController(IManagementStore management, IOnboardingProgressStore progress,
    TenantContextResolver tenantContext) : JogeoaiController
{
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
        var membership = SessionAuthenticationMiddleware.GetContext(HttpContext)?.User.Memberships
            .FirstOrDefault(item => item.TenantId == tenantId);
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

    /// <summary>保存用户审核后的竞品和监控问题并完成引导。</summary>
    /// <param name="siteId">品牌站点标识。</param>
    /// <param name="request">已选择的竞品和 Prompt。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("brands/{siteId:guid}/complete"), HttpPost("/api/v1/sites/{siteId:guid}/onboarding/complete")]
    [ProducesResponseType<OnboardingCompletionView>(200)]
    public async Task<ActionResult<OnboardingCompletionView>> Complete(Guid siteId,
        [FromBody] OnboardingCompletionRequest request, CancellationToken cancellationToken)
        => await Query(() => management.CompleteOnboardingAsync(Writer(), siteId, request, cancellationToken));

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
