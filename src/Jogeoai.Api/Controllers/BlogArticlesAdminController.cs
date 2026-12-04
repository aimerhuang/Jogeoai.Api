using Microsoft.AspNetCore.Mvc.ModelBinding;
using Jogeoai.Api.Blog;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 官网文章管理（后台「文章管理」）：新建草稿、保存、发布、下线、删除草稿与上传图片、视频。文章是全局数据，不属于任何租户。
/// 仅系统管理员可用：未登录 401、非系统管理员 403 ADMIN_REQUIRED；依赖迁移 061 和 065，未执行时返回 503 BLOG_SCHEMA_NOT_MIGRATED。
/// 已发布文章的修改保存后即对外生效（文章页缓存最长 5 分钟）。
/// </summary>
/// <param name="store">官网文章存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController]
[Route("api/v1/admin/blog-articles")]
public sealed class BlogArticlesAdminController(IBlogStore store, IResearchStore adminStore) : ControllerBase
{
    /// <summary>文章列表：按更新时间倒序，可按状态筛选，游标分页（items / nextCursor）。</summary>
    /// <param name="categoryId">可选分类标识。</param>
    /// <param name="status">可选状态：draft、published、unpublished。</param>
    /// <param name="cursor">上一页返回的 nextCursor。</param>
    /// <param name="limit">每页条数，1–100，默认 20。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet]
    [ProducesResponseType(typeof(CursorPage<BlogArticleListItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<CursorPage<BlogArticleListItem>>> List([FromQuery] BlogArticleStatus? status, [FromQuery] string? cursor,
        [FromQuery] int limit = 20, CancellationToken cancellationToken = default, [FromQuery] Guid? categoryId = null)
        => Execute(() => store.ListAsync(status, cursor, limit, cancellationToken, categoryId), cancellationToken);

    /// <summary>文章详情（编辑页）；不存在时 404 BLOG_ARTICLE_NOT_FOUND。</summary>
    /// <param name="id">文章标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(BlogArticleView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<BlogArticleView>> Get(Guid id, CancellationToken cancellationToken)
        => Execute(() => store.GetAsync(id, cancellationToken), cancellationToken);

    /// <summary>
    /// 新建草稿。标题与 slug 必填；slug 已被使用时 409 BLOG_SLUG_TAKEN；字段不合法 400 BLOG_ARTICLE_INVALID；
    /// 正文含不允许的链接 400 BLOG_CONTENT_UNSAFE；图片或封面不是本站文章图片 400 BLOG_IMAGE_SOURCE_INVALID。
    /// </summary>
    /// <param name="request">文章内容。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost]
    [ProducesResponseType(typeof(BlogArticleView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<BlogArticleView>> Create([FromBody] BlogArticleSaveRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return StatusCode(StatusCodes.Status201Created, await store.CreateAsync(request, Actor(), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 保存文章（不改变状态）。发布过的文章不能修改 slug（400 BLOG_SLUG_LOCKED）；已发布文章摘要与正文不能为空；
    /// 带 expectedUpdatedAt 且与当前值不一致时 409 BLOG_ARTICLE_CONFLICT。
    /// </summary>
    /// <param name="id">文章标识。</param>
    /// <param name="request">文章内容。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(BlogArticleView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<BlogArticleView>> Update(Guid id, [FromBody] BlogArticleSaveRequest request, CancellationToken cancellationToken)
        => Execute(() => store.UpdateAsync(id, request, Actor(), cancellationToken), cancellationToken);

    /// <summary>发布（草稿或已下线 → 已发布）。首次发布写入发布时间并锁定 slug；已发布时原样返回。摘要或正文为空时 400 BLOG_ARTICLE_INVALID。</summary>
    /// <param name="id">文章标识。</param>
    /// <param name="request">可选并发检查。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{id:guid}/publish")]
    [ProducesResponseType(typeof(BlogArticleView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<BlogArticleView>> Publish(Guid id, [FromBody] BlogArticleStateRequest? request, CancellationToken cancellationToken)
        => Execute(() => store.PublishAsync(id, request?.ExpectedUpdatedAt, Actor(), cancellationToken), cancellationToken);

    /// <summary>下线（已发布 → 已下线）：/blog/{slug} 返回 404，列表、sitemap 与首页不再出现。草稿下线 409 BLOG_ARTICLE_INVALID_STATE；已下线时原样返回。</summary>
    /// <param name="id">文章标识。</param>
    /// <param name="request">可选并发检查。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{id:guid}/unpublish")]
    [ProducesResponseType(typeof(BlogArticleView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<BlogArticleView>> Unpublish(Guid id, [FromBody] BlogArticleStateRequest? request, CancellationToken cancellationToken)
        => Execute(() => store.UnpublishAsync(id, request?.ExpectedUpdatedAt, Actor(), cancellationToken), cancellationToken);

    /// <summary>删除草稿（物理删除）。已发布或已下线的文章 409 BLOG_ARTICLE_INVALID_STATE。</summary>
    /// <param name="id">文章标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            await store.DeleteAsync(id, cancellationToken);
            return NoContent();
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 上传文章图片（multipart/form-data 字段 file），返回可写入正文或封面的地址 /blog/images/{imageId}.{ext}。
    /// 按文件头识别类型，GIF 最大 10 MB，PNG、JPEG、WebP 最大 5 MB；超限 413 BLOG_IMAGE_TOO_LARGE，格式不符 415 BLOG_IMAGE_TYPE_UNSUPPORTED。
    /// </summary>
    /// <param name="file">图片文件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("images")]
    [SystemAdministratorBeforeBinding]
    [BlogUploadLimit(video: false, Order = -2100)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BlogArticleRules.GifMaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = BlogArticleRules.GifMaxBytes + 1024 * 1024)]
    [ProducesResponseType(typeof(BlogImageUploadResult), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<BlogImageUploadResult>> UploadImage(IFormFile? file, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            // multipart 限制还包括边界与普通字段。实际图片的类型与对应上限均由 Store 校验。
            if (file?.Length > BlogArticleRules.GifMaxBytes + 1024 * 1024)
                throw new CollectorStoreException(BlogArticleRules.ImageTooLargeCode, "GIF 不能超过 10 MB，其他图片不能超过 5 MB。", 413);
            await using var input = file?.OpenReadStream() ?? Stream.Null;
            var content = new byte[file?.Length ?? 0];
            await input.ReadExactlyAsync(content, cancellationToken);
            var result = await store.UploadImageAsync(content, Actor(), cancellationToken);
            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>上传官网文章视频。按文件头识别 MP4 或 WebM，单个文件最大 100 MB，成功时返回站内视频地址。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="form">视频文件（必填）与可选的宽、高、时长。</param>
    [HttpPost("videos")]
    [SystemAdministratorBeforeBinding]
    [BlogUploadLimit(video: true, Order = -2100)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BlogArticleRules.VideoMaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = BlogArticleRules.VideoMaxBytes + 1024 * 1024)]
    [ProducesResponseType(typeof(BlogVideoUploadResult), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<BlogVideoUploadResult>> UploadVideo(CancellationToken cancellationToken, [FromForm] BlogVideoUploadForm form)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            await using var input = form.File.OpenReadStream();
            var result = await store.UploadVideoAsync(input, form.File.Length, form.Width, form.Height, form.DurationSeconds, Actor(), cancellationToken);
            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private async Task<ActionResult<T>> Execute<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return Ok(await action()); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private Guid Actor() => SessionAuthenticationMiddleware.GetContext(HttpContext)!.User.UserId;
    private ObjectResult Error(CollectorStoreException exception) => StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception));

}

/// <summary>官网视频上传的 multipart 表单。</summary>
public sealed class BlogVideoUploadForm
{
    /// <summary>必填的 MP4 或 WebM 文件。</summary>
    [BindRequired, FromForm(Name = "file")]
    public required IFormFile File { get; init; }
    /// <summary>视频宽度，1 至 8192 像素，可空。</summary>
    [FromForm(Name = "width")]
    public int? Width { get; init; }
    /// <summary>视频高度，1 至 8192 像素，可空。</summary>
    [FromForm(Name = "height")]
    public int? Height { get; init; }
    /// <summary>时长，1 至 86400 秒，可空。</summary>
    [FromForm(Name = "durationSeconds")]
    public int? DurationSeconds { get; init; }
}
