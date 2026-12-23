namespace Jogeoai.Api.Controllers;

/// <summary>文章创作（智能学习）：第 1 步创作准备、生成提交与第 2 步写作进度轮询。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/article-studio")]
public sealed class ArticleStudioController(
    IArticleStudioService studio,
    TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>读取创作准备：可选监测问题、单价与余额；传入 promptId 时返回优化目标、文章类型（articleType）、自动引用知识条数、竞品可用性、引擎数与当前稿件。</summary>
    /// <remarks>优化目标按该问题近 7 天全来源表现推导；文章类型按问题文字判定，竞品不足时榜单型与对比型不可用并返回原因，推荐类型回退为 explainer；知识库 0 命中时返回 hitCount=0（将以不使用知识库方式生成），不报 422；只读角色不创建素材预览，团队被冻结时同样不创建。</remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="promptId">选中的监测问题标识；省略时只返回问题列表、单价与余额。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet("prepare"), ProducesResponseType<ArticleStudioPrepareView>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public Task<IActionResult> Prepare(Guid siteId, [FromQuery] Guid? promptId, CancellationToken cancellationToken)
        => AsUser(async user => Ok(await studio.PrepareAsync(user.TenantId, siteId, user.UserId,
            !user.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase) && !TenantFrozen(user.TenantId), promptId, cancellationToken)));

    // GET 不经过冻结拦截；这个 GET 在可写时会建素材预览和知识上下文行，冻结的团队按只读角色处理。
    private bool TenantFrozen(Guid tenantId)
        => TenantContextResolver.FindMembership(HttpContext, tenantId) is { } membership
            && TenantStatuses.IsFrozen(membership.TenantStatus);

    /// <summary>提交文章创作生成：自动补齐目标平台、语言、篇幅与风格，按文章类型选择写作策略，预占 100 积分并进入六阶段写作；需要 Idempotency-Key 请求头。</summary>
    /// <remarks>传 articleId 时为重新生成：该文章没有有效发布链接则在同一文章生成新版本，否则新建文章并返回 regeneratedAsNew=true；同一文章已有进行中的任务返回 409。articleType 可省略，省略时使用推荐类型；指定 ranking 或 comparison 但未加入竞品返回 400 ARTICLE_TYPE_REQUIRES_COMPETITORS，指定的类型当前不可用返回 409 ARTICLE_TYPE_UNAVAILABLE，两者都不预占积分。</remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">生成请求（自定义写作要求最多 5000 字符）。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("generations"), ProducesResponseType<ArticleStudioGenerationAccepted>(202), ProducesResponseType(400), ProducesResponseType(402)]
    [ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public Task<IActionResult> Generate(Guid siteId, [FromBody] ArticleStudioGenerationRequest request, CancellationToken cancellationToken)
        => AsWriter(async user => Accepted(await studio.SubmitAsync(user.TenantId, siteId, user.UserId, request, IdempotencyKey(), cancellationToken)));

    /// <summary>轮询文章创作任务：六个阶段状态与耗时、引用源（已抓 / 命中及失败原因）、生成版本与错误。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="taskId">生成任务标识。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet("generations/{taskId:guid}"), ProducesResponseType<ArticleStudioGenerationView>(200), ProducesResponseType(404)]
    [ProducesResponseType(503)]
    public Task<IActionResult> Generation(Guid siteId, Guid taskId, CancellationToken cancellationToken)
        => AsUser(async user => OkOrNotFound(await studio.GetGenerationAsync(user.TenantId, siteId, taskId, cancellationToken)));
}
