using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>文章生成 Provider：对文章模型列表中的单个模型执行一次生成（含该模型的修复重试）；模型之间的回退由调用方编排。</summary>
public interface IArticleGenerationProvider
{
    /// <summary>Provider 标识。</summary>
    string Provider { get; }

    /// <summary>用指定的文章模型执行一次冻结输入的文章生成。</summary>
    Task<ArticleGenerationResult> GenerateAsync(ArticleGenerationWorkItem workItem,
        ArticleModelConfiguration configuration, IReadOnlyList<KnowledgeEvidenceView> evidence,
        IReadOnlyList<ArticlePublicationLinkView> references,
        CancellationToken cancellationToken = default);

    /// <summary>文章创作阶段 6：在旧输入段之外追加优化目标、结构洞察、竞品名称与不可信来源后生成；未实现的 Provider 视为未配置。</summary>
    Task<ArticleGenerationResult> GenerateStudioAsync(ArticleGenerationWorkItem workItem,
        ArticleModelConfiguration configuration, IReadOnlyList<KnowledgeEvidenceView> evidence,
        ArticleStudioComposeInput studio, CancellationToken cancellationToken = default)
        => throw new CollectorStoreException("ARTICLE_PROVIDER_UNAVAILABLE", "文章生成 Provider 不支持文章创作。", 503);
}

/// <summary>公开网页或发布链接安全读取边界。</summary>
public interface IArticleSourceReader
{
    /// <summary>读取并抽取公开文章。</summary>
    Task<ArticleSourceReadResult> ReadAsync(string url, CancellationToken cancellationToken = default);
}

/// <summary>网页读取结果。</summary>
/// <param name="UrlOriginal">请求的网址。</param>
/// <param name="UrlNormalized">规范化后的最终网址。</param>
/// <param name="UrlHash">规范化网址的哈希。</param>
/// <param name="ReadStatus">读取状态。</param>
/// <param name="Title">网页标题。</param>
/// <param name="BodyMarkdown">压成一行的正文，不含表单里的内容。</param>
/// <param name="PublishedAt">发布时间。</param>
/// <param name="RedirectChain">重定向经过的网址。</param>
/// <param name="ErrorCode">失败原因码。</param>
/// <param name="ErrorMessage">失败说明。</param>
/// <param name="LayoutText">保留换行和表格行的正文，含表单里的文字；只供文章创作的三种文章类型使用。整页都在表单里时，读取失败（SOURCE_EMPTY）的结果也可能带有它。</param>
public sealed record ArticleSourceReadResult(string UrlOriginal, string UrlNormalized, string UrlHash,
    string ReadStatus, string? Title, string? BodyMarkdown, DateTimeOffset? PublishedAt,
    IReadOnlyList<string> RedirectChain, string? ErrorCode, string? ErrorMessage, string? LayoutText = null);

/// <summary>文章监控查询边界。</summary>
public interface IArticleMonitoringQuery
{
    /// <summary>读取文章引用汇总。devices 限定统计设备；省略时合并全部。</summary>
    Task<ArticleMonitoringSummaryView> SummaryAsync(Guid tenantId, Guid siteId, Guid? articleId,
        DateTimeOffset from, DateTimeOffset to, string? snapshotToken,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? devices = null, string? collectionScope = null);

    /// <summary>分页读取文章引用证据。</summary>
    Task<CursorPage<ArticleMonitoringEvidenceView>> EvidenceAsync(Guid tenantId, Guid siteId,
        Guid? articleId, DateTimeOffset from, DateTimeOffset to, string? cursor, int limit,
        CancellationToken cancellationToken = default, string? collectionScope = null, string? snapshotToken = null);

    /// <summary>读取全品牌引用域名排行（品牌引用域名汇总同一快照母集），并附带每个域名下已登记的有效发布链接计数。</summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">时间窗、时区与模型筛选；仅在未提供快照令牌时用于冻结新快照。</param>
    /// <param name="snapshotToken">已有分析快照令牌；提供时以快照冻结的范围为准。</param>
    /// <param name="q">域名搜索词。</param>
    /// <param name="cursor">绑定快照与搜索条件的分页游标。</param>
    /// <param name="limit">每页数量，1–100。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    Task<ArticleDomainRankingPage> DomainRankingsAsync(Guid tenantId, Guid siteId, AnalyticsFilterRequest request,
        string? snapshotToken, string? q, string? cursor, int limit, CancellationToken cancellationToken = default);

    /// <summary>冻结新的引用域名快照，只保留域名类型字典中的媒体平台（排除自有域名），按平台合并后返回高引用推荐渠道。</summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">时间窗、时区与模型筛选。</param>
    /// <param name="limit">返回数量，1–20。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    Task<ArticleRecommendedChannelList> RecommendedChannelsAsync(Guid tenantId, Guid siteId,
        AnalyticsFilterRequest request, int limit, CancellationToken cancellationToken = default);
}
