namespace Jogeoai.Api.Controllers;

/// <summary>
/// 官网文章、分类、图片、Markdown、RSS 和搜索引擎收录文件。匿名访问，不存在或未公开的内容返回 404。
/// 不进入 OpenAPI 文档。
/// </summary>
/// <param name="store">官网文章存储。</param>
/// <param name="options">站点配置（Blog:SiteUrl、Blog:StylesheetUrl）。</param>
/// <param name="rankings">已发布公开榜单的只读数据源（sitemap 用）；为空时 sitemap 只有博客部分。</param>
/// <param name="logger">日志；可为空。</param>
[ApiController, AllowAnonymous, ApiExplorerSettings(IgnoreApi = true)]
public sealed class BlogPagesController(IBlogStore store, IOptions<BlogSiteOptions> options,
    IPublicRankingPublishedReader? rankings = null, ILogger<BlogPagesController>? logger = null) : ControllerBase
{
    private const string PageCache = "public, max-age=300";
    private const string HtmlType = "text/html; charset=utf-8";

    /// <summary>已发布文章列表，每页 12 篇，?page=2 翻页；超出范围的页码返回 404。</summary>
    /// <param name="page">页码，从 1 开始。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog")]
    public async Task<IActionResult> List([FromQuery] string? page, CancellationToken cancellationToken)
    {
        var site = options.Value;
        if (!TryParsePage(page, out var number)) return NotFoundPage(site);
        var result = await store.ListPublishedAsync(number, BlogArticleRules.PublicPageSize, cancellationToken);
        if (number > 1 && result.Items.Count == 0) return NotFoundPage(site);
        var categories = result.Total == 0 ? [] : await store.ListVisibleCategoriesAsync(cancellationToken);
        return Html(BlogPageRenderer.RenderList(site, result, number, BlogArticleRules.PublicPageSize, categories), StatusCodes.Status200OK);
    }

    /// <summary>文章详情：标题、发布与更新日期、正文、免费体检 CTA 与最近 3 篇文章。</summary>
    /// <param name="slug">文章地址段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/{slug}")]
    public async Task<IActionResult> Article(string slug, CancellationToken cancellationToken)
    {
        var site = options.Value;
        if (await store.FindPublishedAsync(slug, cancellationToken) is not { } article) return NotFoundPage(site);
        var recent = await store.ListLatestAsync(3, article.Slug, cancellationToken);
        return Html(BlogPageRenderer.RenderArticle(site, article, recent), StatusCodes.Status200OK);
    }

    /// <summary>公开分类下的文章，每页 12 篇。隐藏分类、空分类和越界页返回 404。</summary>
    /// <param name="slug">分类地址段。</param>
    /// <param name="page">页码，从 1 开始。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/category/{slug}")]
    public async Task<IActionResult> Category(string slug, [FromQuery] string? page, CancellationToken cancellationToken)
    {
        var site = options.Value;
        if (!TryParsePage(page, out var number)) return NotFoundPage(site);
        if (await store.FindVisibleCategoryAsync(slug, cancellationToken) is not { } category) return NotFoundPage(site);
        var result = await store.ListByCategoryAsync(category.Id, number, BlogArticleRules.PublicPageSize, cancellationToken);
        if (result.Items.Count == 0) return NotFoundPage(site);
        return Html(BlogPageRenderer.RenderList(site, result, number, BlogArticleRules.PublicPageSize, category: category), StatusCodes.Status200OK);
    }

    /// <summary>已发布文章的 Markdown 版本，响应包含指向 HTML 正文的规范链接。</summary>
    /// <param name="slug">文章地址段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/{slug}.md")]
    public async Task<IActionResult> Markdown(string slug, CancellationToken cancellationToken)
    {
        if (await store.FindPublishedAsync(slug, cancellationToken) is not { } article) return NotFoundPage(options.Value);
        Response.Headers.CacheControl = PageCache;
        Response.Headers.Link = $"<{options.Value.BaseUrl}/blog/{article.Slug}>; rel=\"canonical\"";
        Response.Headers["X-Robots-Tag"] = "noindex";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Content(BlogDiscoveryRenderer.Markdown(options.Value, article), "text/markdown; charset=utf-8");
    }

    /// <summary>最近 20 篇已发布文章的 RSS 2.0 订阅源。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/rss.xml")]
    public async Task<IActionResult> Rss(CancellationToken cancellationToken)
    {
        var articles = await store.ListForFeedAsync(20, cancellationToken);
        Response.Headers.CacheControl = PageCache;
        return Content(BlogDiscoveryRenderer.Rss(options.Value, articles), "application/rss+xml; charset=utf-8");
    }

    /// <summary>站点简介、公开分类与最多 200 篇文章的 Markdown 索引。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/llms.txt")]
    public async Task<IActionResult> Llms(CancellationToken cancellationToken)
    {
        var categories = await store.ListVisibleCategoriesAsync(cancellationToken);
        var articles = await store.ListForFeedAsync(200, cancellationToken);
        Response.Headers.CacheControl = "public, max-age=3600";
        return Content(BlogDiscoveryRenderer.Llms(options.Value, categories, articles), "text/plain; charset=utf-8");
    }

    /// <summary>文章图片（匿名，长缓存）。扩展名必须与图片实际格式一致，否则 404。</summary>
    /// <param name="file">文件名 {imageId}.{ext}（imageId 为 32 位十六进制）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/images/{file}")]
    public async Task<IActionResult> Image(string file, CancellationToken cancellationToken)
    {
        if (BlogArticleRules.ParseImageFile(file) is not { } parsed) return PlainNotFound();
        var image = await store.FindImageAsync(parsed.ImageId, cancellationToken);
        if (image is null || BlogArticleRules.Extension(image.ContentType) != parsed.Extension) return PlainNotFound();
        if (await store.OpenImageAsync(image, cancellationToken) is not { } stream) return PlainNotFound();
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        return File(stream, image.ContentType);
    }

    /// <summary>sitemap.xml：首页、/blog 与全部已发布文章（带 lastmod），以及已发布的公开榜单页面。榜单读取失败时只输出博客部分。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/sitemap.xml")]
    public async Task<IActionResult> Sitemap(CancellationToken cancellationToken)
    {
        var entries = await store.ListSitemapAsync(cancellationToken);
        Response.Headers.CacheControl = PageCache;
        var categories = await store.ListVisibleCategoriesAsync(cancellationToken);
        IReadOnlyList<PublicRankingCatalogEntry>? ranked = null;
        if (rankings is not null)
        {
            try { ranked = await rankings.ListAsync(cancellationToken); }
            // 表不存在时读取方已视同没有已发布的期；其他错误（如数据库暂时不可用）不能让博客部分的 sitemap 失败。
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogWarning(exception, "读取公开榜单失败，sitemap 只输出博客部分。");
            }
        }
        return Content(BlogPageRenderer.RenderSitemap(options.Value, entries, categories, ranked), "application/xml; charset=utf-8");
    }

    /// <summary>robots.txt：允许抓取，禁止 /api/、/admin、/check/，指向 sitemap。</summary>
    [HttpGet("/robots.txt")]
    public IActionResult Robots()
    {
        Response.Headers.CacheControl = "public, max-age=3600";
        return Content(BlogPageRenderer.RenderRobots(options.Value), "text/plain; charset=utf-8");
    }

    private static bool TryParsePage(string? value, out int page)
    {
        page = 1;
        return value is null || int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out page)
            && page is >= 1 and <= 10_000;
    }

    private ContentResult NotFoundPage(BlogSiteOptions site)
    {
        // Short cache so a newly published slug is not hidden behind a cached 404 for long.
        Response.Headers.CacheControl = "public, max-age=60";
        return Html(BlogPageRenderer.RenderNotFound(site), StatusCodes.Status404NotFound, setCache: false);
    }

    private ContentResult Html(string html, int status, bool setCache = true)
    {
        if (setCache) Response.Headers.CacheControl = PageCache;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new ContentResult { Content = html, ContentType = HtmlType, StatusCode = status };
    }

    private ContentResult PlainNotFound()
    {
        Response.Headers.CacheControl = "public, max-age=60";
        return new ContentResult { Content = "Not Found", ContentType = "text/plain; charset=utf-8", StatusCode = StatusCodes.Status404NotFound };
    }
}
