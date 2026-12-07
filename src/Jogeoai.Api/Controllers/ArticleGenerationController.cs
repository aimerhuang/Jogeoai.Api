namespace Jogeoai.Api.Controllers;

/// <summary>文章生成向导、RAG 素材预览、费用预览和异步任务。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/article-generation")]
public sealed class ArticleGenerationController(
    IContentStore store,
    IArticleMaterialSelectionService materials,
    TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>读取目标、问题、标签、策略和积分余额。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet("options"), ProducesResponseType<ArticleGenerationOptionsView>(200)]
    public Task<IActionResult> Options(Guid siteId, CancellationToken cancellationToken)
        => AsUser(async user => Ok(await store.GetGenerationOptionsAsync(user.TenantId, siteId, cancellationToken)));

    /// <summary>读取当前租户品牌可见的知识素材目录。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet("materials"), ProducesResponseType<ArticleMaterialCatalogView>(200)]
    public Task<IActionResult> Materials(Guid siteId, CancellationToken cancellationToken)
        => AsUser(async user => Ok(await materials.ListCatalogAsync(user.TenantId, siteId, cancellationToken)));

    /// <summary>按问题和资料选择创建 15 分钟 RAG 上下文预览。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">素材筛选与问题选择。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("material-preview"), ProducesResponseType<ArticleMaterialPreviewView>(200)]
    public Task<IActionResult> MaterialPreview(Guid siteId, [FromBody] ArticleMaterialPreviewRequest request, CancellationToken cancellationToken)
        => AsWriter(async user => Ok(await materials.PreviewAsync(user.TenantId, siteId, user.UserId, request, cancellationToken)));

    /// <summary>计算文章数量、单价和预占总额；此步骤不扣费。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">写作预览请求。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("preview"), ProducesResponseType<ArticleGenerationPreviewView>(200)]
    public Task<IActionResult> Preview(Guid siteId, [FromBody] ArticleGenerationPreviewRequest request, CancellationToken cancellationToken)
        => AsWriter(async user =>
        {
            var promptIds = request.PromptIds?.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
            var targetIds = request.TargetIds?.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
            ThrowIf(promptIds.Length is < 1 or > 10, "INVALID_PROMPT_SELECTION", "主问题数量必须为 1–10。");
            ThrowIf(targetIds.Length is < 1 or > 5, "INVALID_TARGET_SELECTION", "目标平台数量必须为 1–5。");
            ThrowIf(request.Language is not ("zh-CN" or "en-US"), "INVALID_LANGUAGE", "首期只支持 zh-CN 和 en-US。");
            ThrowIf(!ArticleWritingRules.IsSupportedStrategy(request.Strategy), "INVALID_STRATEGY", "文章类型无效。");
            ThrowIf(!ArticleWritingRules.IsSupportedLength(request.LengthProfile), "INVALID_LENGTH_PROFILE", "文章篇幅档位无效。");
            ThrowIf(request.Style is not ("professional" or "plain_explainer" or "purchase_decision"), "INVALID_STYLE", "写作风格无效。");
            ThrowIf(request.Strategy == "reference_structure" && request.ReferenceUrls?.Count is not > 0, "REFERENCE_REQUIRED", "参考范文策略需要至少一个参考链接。");
            ThrowIf(!request.WithoutRag && request.MaterialPreviewId is null, "KNOWLEDGE_CONTEXT_REQUIRED", "请完成文章参考素材预览或明确选择不使用知识库。");
            if (request.MaterialPreviewId is not null)
            {
                var material = await store.GetMaterialPreviewAsync(user.TenantId, siteId, request.MaterialPreviewId.Value, cancellationToken);
                ThrowIf(material is null || material.ExpiresAt <= DateTimeOffset.UtcNow, "KNOWLEDGE_CONTEXT_STALE", "文章参考素材预览已过期。", 409);
                ThrowIf(material.WithoutRag != request.WithoutRag, "KNOWLEDGE_CONTEXT_STALE", "文章参考素材选择已变化。", 409);
            }
            var account = await store.GetGenerationOptionsAsync(user.TenantId, siteId, cancellationToken);
            var normalized = request with { PromptIds = promptIds, TargetIds = targetIds };
            var hashInput = JsonSerializer.Serialize(new { SiteId = siteId, Request = normalized });
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput))).ToLowerInvariant();
            var preview = new ArticleGenerationPreviewView(Guid.NewGuid(), hash, promptIds, targetIds, promptIds.Length, ArticleGenerationPricing.UnitPrice,
                promptIds.Length * ArticleGenerationPricing.UnitPrice, account.Credits.AvailableCredits, DateTimeOffset.UtcNow.AddMinutes(15),
                request.WithoutRag ? ["未使用知识库依据，品牌事实均需人工核对。"] : [], [$"按主问题去重，每篇 {ArticleGenerationPricing.UnitPrice:0} 积分。"],
                request.MaterialPreviewId, request.WithoutRag);
            return Ok(await store.SaveGenerationPreviewAsync(user.TenantId, siteId, user.UserId, normalized, preview, cancellationToken));
        });

    /// <summary>提交已预览的生成批次并原子预占积分。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">生成预览标识和摘要。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost, ProducesResponseType<ArticleGenerationAccepted>(202)]
    public Task<IActionResult> Submit(Guid siteId, [FromBody] ArticleGenerationSubmitRequest request, CancellationToken cancellationToken)
        => AsWriter(async user => Accepted(
            await store.SubmitGenerationAsync(user.TenantId, siteId, user.UserId, request, IdempotencyKey(), cancellationToken)));

    /// <summary>查询生成批次和逐项积分结算状态。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="batchId">生成批次标识。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet("{batchId:guid}"), ProducesResponseType<ArticleGenerationBatchView>(200)]
    public Task<IActionResult> Batch(Guid siteId, Guid batchId, CancellationToken cancellationToken)
        => AsUser(async user => OkOrNotFound(await store.GetGenerationBatchAsync(user.TenantId, siteId, batchId, cancellationToken)));

    /// <summary>取消尚未开始的生成任务并释放对应预占。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="batchId">生成批次标识。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("{batchId:guid}/cancel"), ProducesResponseType<ArticleGenerationBatchView>(200)]
    public Task<IActionResult> Cancel(Guid siteId, Guid batchId, CancellationToken cancellationToken)
        => AsWriter(async user => OkOrNotFound(await store.CancelGenerationAsync(user.TenantId, siteId, user.UserId, batchId, cancellationToken)));
}
