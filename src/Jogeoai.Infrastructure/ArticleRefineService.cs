using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 智能微调编排：幂等重放 → 读取可用的文章模型列表（为空时 503，不预占）→ 预占 40 积分（短事务）→ 不持有数据库连接地按优先级调用模型，
/// 某个模型失败或输出未通过校验时改用下一个（全部模型共享一个 120 秒总预算）→ 写入 refined 版本（记录成功模型名）+ 结算；任何失败都释放预占。
/// </summary>
/// <param name="store">微调预占与结算。</param>
/// <param name="research">未注入文章模型存储时退回读取 deepseek-article 配置（兼容旧宿主与测试）。</param>
/// <param name="provider">单个模型的微调调用。</param>
/// <param name="models">文章模型列表（迁移 058）。</param>
/// <param name="logger">回退警告日志。</param>
public sealed class ArticleRefineService(
    IArticleEditorStore store,
    IResearchStore research,
    IArticleRefineProvider provider,
    IArticleModelStore? models = null,
    ILogger<ArticleRefineService>? logger = null) : IArticleRefineService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(ArticleEditorLimits.RefineTimeoutSeconds);
    private readonly ArticleModelFallback fallback = new((ILogger?)logger);

    /// <inheritdoc />
    public async Task<ArticleRefineResult> RefineAsync(Guid tenantId, Guid siteId, Guid articleId, Guid userId,
        ArticleRefineRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "请提供 Idempotency-Key。", 400);
        if (idempotencyKey.Length > 191) throw new CollectorStoreException("INVALID_IDEMPOTENCY_KEY", "幂等键无效。", 400);
        var normalized = ArticleRefineRules.Normalize(request);
        var requestHash = ArticleRefineRules.RequestHash(siteId, articleId, normalized);

        // Replays are resolved before any balance, provider or article state is read again.
        if (await store.FindRefineAsync(tenantId, idempotencyKey, cancellationToken) is { } existing)
        {
            if (existing.SiteId != siteId || existing.ArticleId != articleId
                || !string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                throw new CollectorStoreException("IDEMPOTENCY_CONFLICT", "幂等键已用于不同的微调请求。", 409);
            return existing.Status switch
            {
                CreditReservationStatus.Captured => await store.GetRefineResultAsync(tenantId, existing.OperationId, cancellationToken)
                    ?? throw new CollectorStoreException("CREDIT_RECONCILIATION_REQUIRED", "微调结算记录缺少结果版本。", 503),
                CreditReservationStatus.Released => throw new CollectorStoreException(existing.ErrorCode ?? "REFINE_FAILED",
                    "该请求的智能微调已失败并释放积分，未扣费；请重新发起。", ArticleRefineRules.StatusFor(existing.ErrorCode)),
                _ => throw new CollectorStoreException(ArticleEditorErrorCodes.RefineInProgress, "该请求的智能微调正在进行，请稍后重试。", 409),
            };
        }

        var usable = models is not null
            ? await models.ListUsableAsync(cancellationToken)
            : ArticleModelStore.FromLegacy(await research.GetProviderConfigurationAsync(ArticleGenerationProvider.ProviderName, cancellationToken));
        if (usable.Count == 0)
            throw new CollectorStoreException("ARTICLE_PROVIDER_UNAVAILABLE", "文章生成 Provider 未配置。", 503);

        var hold = await store.ReserveRefineAsync(new ArticleRefineReservation(tenantId, siteId, articleId, userId, idempotencyKey,
            requestHash, normalized.Scope, normalized.SelectionMarkdown, normalized.BaseVersionId, normalized.ExpectedRevision,
            ArticleRefinePricing.UnitPrice), cancellationToken);

        (string Title, string Body) refined;
        string model;
        // One shared 120-second budget for every model tried; each model also stops at its own timeout.
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(Budget);
            try
            {
                var modelRequest = new ArticleRefineModelRequest(normalized.Scope, normalized.Instruction,
                    hold.Title, hold.BodyMarkdown, normalized.SelectionMarkdown, hold.Language);
                var outcome = await fallback.RunAsync(usable, async (configuration, modelToken) =>
                {
                    var output = await provider.RefineAsync(configuration, modelRequest, modelToken);
                    // Output validation belongs to the model: an invalid result falls back to the next model.
                    return ArticleRefineRules.BuildResult(hold, normalized.Scope, normalized.SelectionMarkdown, output);
                }, Budget, ArticleModelFallback.RefineOperation, hold.OperationId, timeout.Token);
                refined = outcome.Value;
                model = outcome.Model.Model;
            }
            catch (Exception exception)
            {
                var failure = exception switch
                {
                    CollectorStoreException known => known,
                    OperationCanceledException when cancellationToken.IsCancellationRequested
                        => new CollectorStoreException("REFINE_CANCELLED", "请求已取消，积分已释放。", 503),
                    OperationCanceledException => new CollectorStoreException(ArticleEditorErrorCodes.RefineTimeout, "智能微调超时，积分已释放，请稍后重试。", 504),
                    _ => new CollectorStoreException("REFINE_FAILED", "智能微调失败，积分已释放。", 502),
                };
                // Settlement must not depend on the caller still waiting.
                await store.ReleaseRefineAsync(tenantId, hold.OperationId, failure.Code, CancellationToken.None);
                if (ReferenceEquals(failure, exception)) throw;
                throw failure;
            }
        }
        try
        {
            return await store.CompleteRefineAsync(tenantId, hold.OperationId, refined.Title, refined.Body, model, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not CollectorStoreException)
        {
            // Settlement failed unexpectedly (database or connection error). Release is a no-op when the capture did commit
            // (status is no longer held), otherwise it returns the 40 credits now instead of after the abandon sweep.
            try { await store.ReleaseRefineAsync(tenantId, hold.OperationId, "REFINE_SETTLEMENT_FAILED", CancellationToken.None); }
            catch (Exception) { /* the abandoned-hold sweep releases it later */ }
            throw;
        }
    }
}
