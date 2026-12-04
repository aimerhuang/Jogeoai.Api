using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 官网文章（迁移 061、065）。管理方法在未迁移时抛出 503 <see cref="BlogArticleRules.SchemaNotMigratedCode"/>；
/// 对外读取在只有 061 时按旧字段输出，连 061 也缺失时视同没有文章。业务错误以 <see cref="CollectorStoreException"/> 抛出。
/// </summary>
public interface IBlogStore
{
    /// <summary>后台列表：按更新时间倒序，可按状态筛选，游标分页。</summary>
    Task<CursorPage<BlogArticleListItem>> ListAsync(BlogArticleStatus? status, string? cursor, int limit,
        CancellationToken cancellationToken = default, Guid? categoryId = null);

    /// <summary>后台详情；不存在时抛出 404。</summary>
    Task<BlogArticleView> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>新建草稿。</summary>
    Task<BlogArticleView> CreateAsync(BlogArticleSaveRequest request, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>保存（不改变状态）。</summary>
    Task<BlogArticleView> UpdateAsync(Guid id, BlogArticleSaveRequest request, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>发布：草稿或已下线 → 已发布；首次发布写入 publishedAt 并锁定 slug。</summary>
    Task<BlogArticleView> PublishAsync(Guid id, DateTimeOffset? expectedUpdatedAt, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>下线：已发布 → 已下线。</summary>
    Task<BlogArticleView> UnpublishAsync(Guid id, DateTimeOffset? expectedUpdatedAt, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>物理删除，仅草稿。</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>上传文章图片（按文件头识别 PNG / JPEG / WebP / GIF，GIF 最大 10 MB，其余最大 5 MB）。</summary>
    Task<BlogImageUploadResult> UploadImageAsync(ReadOnlyMemory<byte> content, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>查找文章图片元数据；不存在或未迁移时为空。</summary>
    Task<BlogImageRecord?> FindImageAsync(Guid imageId, CancellationToken cancellationToken = default);

    /// <summary>打开图片内容；对象缺失时为空。</summary>
    Task<Stream?> OpenImageAsync(BlogImageRecord image, CancellationToken cancellationToken = default);

    /// <summary>最近发布的文章（首页与文章页底部）。</summary>
    Task<IReadOnlyList<BlogPublishedArticle>> ListLatestAsync(int limit, string? excludeSlug = null,
        CancellationToken cancellationToken = default);

    /// <summary>/blog 的第 <paramref name="page"/> 页（从 1 开始）。</summary>
    Task<BlogPublishedPage> ListPublishedAsync(int page, int pageSize, CancellationToken cancellationToken = default);

    /// <summary>按 slug 查找已发布文章；草稿、已下线或不存在时为空。</summary>
    Task<BlogPublishedArticle?> FindPublishedAsync(string slug, CancellationToken cancellationToken = default);

    /// <summary>全部已发布文章的 slug 与最后修改时间（sitemap）。</summary>
    Task<IReadOnlyList<BlogSitemapEntry>> ListSitemapAsync(CancellationToken cancellationToken = default);

    /// <summary>上传 MP4 或 WebM，文件大小上限为 100 MB，尺寸和时长可空。</summary>
    Task<BlogVideoUploadResult> UploadVideoAsync(Stream content, long byteSize, int? width, int? height,
        int? durationSeconds, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>取得本站视频元数据；缺少记录或迁移时为空。</summary>
    Task<BlogVideoRecord?> FindVideoAsync(Guid videoId, CancellationToken cancellationToken = default);

    /// <summary>打开视频从指定偏移量开始的字节范围；对象缺失时为空。</summary>
    Task<Stream?> OpenVideoAsync(BlogVideoRecord video, long offset, long length, CancellationToken cancellationToken = default);

    /// <summary>列出可见且至少有一篇已发布文章的分类，按导航顺序排列。</summary>
    Task<IReadOnlyList<BlogVisibleCategory>> ListVisibleCategoriesAsync(CancellationToken cancellationToken = default);

    /// <summary>按地址查找可见且非空的分类。</summary>
    Task<BlogVisibleCategory?> FindVisibleCategoryAsync(string slug, CancellationToken cancellationToken = default);

    /// <summary>分页返回指定可见分类下的已发布文章。</summary>
    Task<BlogPublishedPage> ListByCategoryAsync(Guid categoryId, int page, int pageSize, CancellationToken cancellationToken = default);

    /// <summary>为 RSS 和 llms.txt 读取最近的已发布文章，最多两百篇。</summary>
    Task<IReadOnlyList<BlogPublishedArticle>> ListForFeedAsync(int limit, CancellationToken cancellationToken = default);
}
