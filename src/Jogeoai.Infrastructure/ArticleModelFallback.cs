using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Infrastructure;

/// <summary>一次回退调用的成功结果。</summary>
/// <param name="Value">调用返回值。</param>
/// <param name="Model">实际成功的模型。</param>
/// <param name="FallbackCount">成功前失败并跳过的模型数。</param>
/// <typeparam name="T">调用返回值类型。</typeparam>
public sealed record ArticleModelResult<T>(T Value, ArticleModelConfiguration Model, int FallbackCount);

/// <summary>
/// 文章模型列表中的全部模型均失败：错误码、消息与状态码沿用最后一个模型的失败；<see cref="Retryable"/> 表示其中至少一个模型的失败是临时性的
/// （网络、该模型超时、408/429/5xx 等），Worker 据此决定任务整体重跑还是直接失败并释放积分。
/// </summary>
public sealed class ArticleModelsExhaustedException(string code, string message, int statusCode, bool retryable, int attempts)
    : CollectorStoreException(code, message, statusCode)
{
    /// <summary>是否至少一个模型因临时性错误失败。</summary>
    public bool Retryable { get; } = retryable;

    /// <summary>尝试过的模型数。</summary>
    public int Attempts { get; } = attempts;
}

/// <summary>
/// 文章模型自动回退（纯编排，不访问数据库）：按列表顺序（优先级从小到大）依次调用，每个模型使用 min(自身超时, 单模型上限) 的链接超时；
/// 失败时改用下一个模型。分类规则：
/// <list type="bullet">
/// <item>外层令牌已取消（Worker 期限、租约、用户取消或调用方总预算）→ 原样抛出。</item>
/// <item>租约丢失与任务性错误（主问题快照无效、知识依据为空或过期、参考范文不可读、输入无效、微调选区 / 基线类错误）→ 原样抛出，不回退。</item>
/// <item>网络错误、该模型超时与其他业务异常（接口错误、响应过大、修复重试后仍未通过的校验）→ 记一条警告（不含 Key）后试下一个。</item>
/// <item>其他未知异常（程序缺陷）→ 原样抛出。</item>
/// </list>
/// 全部失败抛出 <see cref="ArticleModelsExhaustedException"/>；列表为空抛出 503 ARTICLE_PROVIDER_UNAVAILABLE。
/// </summary>
/// <param name="logger">回退警告日志；不记录 API Key 或模型输出。</param>
public sealed class ArticleModelFallback(ILogger? logger = null)
{
    /// <summary>阶段 6 写作与旧向导生成。</summary>
    public const string GenerationOperation = "article_generation";
    /// <summary>阶段 3 结构提取。</summary>
    public const string StructureOperation = "article_structure";
    /// <summary>编辑器智能微调。</summary>
    public const string RefineOperation = "article_refine";

    private static readonly HashSet<string> TaskScopedCodes = new(StringComparer.Ordinal)
    {
        "ARTICLE_GENERATION_INPUT_INVALID", "ARTICLE_PROMPT_SNAPSHOT_INVALID", "KNOWLEDGE_CONTEXT_EMPTY", "KNOWLEDGE_CONTEXT_STALE",
        "REFERENCE_NOT_READABLE", "ARTICLE_GENERATION_LEASE_LOST",
        // Refine selection / baseline errors belong to the request, not to the model.
        "INVALID_REFINE_REQUEST", "ARTICLE_ARCHIVED", ArticleEditorErrorCodes.VersionConflict, ArticleEditorErrorCodes.SelectionNotFound,
        ArticleEditorErrorCodes.RefineInputTooLong, ArticleEditorErrorCodes.ContentUnsafe,
    };

    private readonly ILogger log = logger ?? NullLogger.Instance;

    /// <summary>按顺序调用模型，返回第一个成功的结果。</summary>
    /// <param name="models">可用模型（已按优先级排序）。</param>
    /// <param name="call">对单个模型的一次完整调用（含该模型自身的修复重试与输出校验）。</param>
    /// <param name="perModelCap">单个模型的超时上限；为空时只用模型自身的超时。</param>
    /// <param name="operation">操作名（日志与超时 / 网络错误码）。</param>
    /// <param name="subjectId">任务或微调操作标识（日志）。</param>
    /// <param name="cancellationToken">外层令牌：取消时原样抛出，不再尝试后续模型。</param>
    /// <typeparam name="T">调用返回值类型。</typeparam>
    public async Task<ArticleModelResult<T>> RunAsync<T>(IReadOnlyList<ArticleModelConfiguration> models,
        Func<ArticleModelConfiguration, CancellationToken, Task<T>> call, TimeSpan? perModelCap, string operation, Guid? subjectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(call);
        if (models.Count == 0)
            throw new CollectorStoreException("ARTICLE_PROVIDER_UNAVAILABLE", "文章生成 Provider 未配置。", 503);

        CollectorStoreException? last = null;
        var retryable = false;
        for (var index = 0; index < models.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = models[index];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PerModelTimeout(model, perModelCap));
            CollectorStoreException failure;
            bool transient;
            try
            {
                return new ArticleModelResult<T>(await call(model, timeout.Token), model, index);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (ArticleStudioLeaseLostException) { throw; }
            catch (CollectorStoreException exception) when (TaskScopedCodes.Contains(exception.Code)) { throw; }
            catch (CollectorStoreException exception)
            {
                failure = exception;
                transient = IsTransient(exception);
            }
            catch (OperationCanceledException)
            {
                failure = TimeoutError(operation);
                transient = true;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                failure = NetworkError(operation);
                transient = true;
            }
            last = failure;
            retryable |= transient;
            var next = index + 1 < models.Count;
            log.LogWarning("Article model {Operation} failed for {SubjectId} on model {ModelId} ({ModelName}): {Code}, transient {Transient}; {Action}",
                operation, subjectId, model.Id, model.Model, failure.Code, transient, next ? "falling back to the next model" : "no model left");
        }
        throw new ArticleModelsExhaustedException(last!.Code, $"所有文章模型均失败：{last.Message}", last.StatusCode, retryable, models.Count);
    }

    /// <summary>临时性失败：503/504 且不是配置错误（401/403 → *_CONFIG_INVALID、未配置 → ARTICLE_PROVIDER_UNAVAILABLE）。</summary>
    /// <param name="exception">单个模型的失败。</param>
    public static bool IsTransient(CollectorStoreException exception)
        => exception.StatusCode is 503 or 504
            && !exception.Code.EndsWith("_CONFIG_INVALID", StringComparison.Ordinal)
            && exception.Code != "ARTICLE_PROVIDER_UNAVAILABLE";

    /// <summary>单个模型的超时：模型超时秒数（≤0 视为 900，最多 900）与上限取小。</summary>
    /// <param name="model">模型配置。</param>
    /// <param name="perModelCap">单模型上限。</param>
    public static TimeSpan PerModelTimeout(ArticleModelConfiguration model, TimeSpan? perModelCap)
    {
        var seconds = model.TimeoutSeconds <= 0 ? ArticleModelRules.MaxTimeoutSeconds : Math.Min(model.TimeoutSeconds, ArticleModelRules.MaxTimeoutSeconds);
        var timeout = TimeSpan.FromSeconds(seconds);
        return perModelCap is { } cap && cap > TimeSpan.Zero && cap < timeout ? cap : timeout;
    }

    private static CollectorStoreException TimeoutError(string operation) => operation switch
    {
        StructureOperation => new("STRUCTURE_TIMEOUT", "结构提取超时。", 503),
        RefineOperation => new(ArticleEditorErrorCodes.RefineTimeout, "智能微调超时，积分已释放，请稍后重试。", 504),
        _ => new("ARTICLE_GENERATION_TIMEOUT", "文章生成超过时间限制。", 504),
    };

    private static CollectorStoreException NetworkError(string operation) => operation switch
    {
        StructureOperation => new("STRUCTURE_REQUEST_FAILED", "结构提取网络请求失败。", 503),
        _ => new("ARTICLE_PROVIDER_RETRYABLE", "文章生成服务网络请求失败。", 503),
    };
}
