using Jogeoai.Api.Rankings;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 公开榜单页面（design.md 6.1，源 PRD 第 8 节）：服务端输出完整 HTML，匿名访问，按 IP 限流，不进入 OpenAPI。
/// 只读已发布的结果（<see cref="IPublicRankingPublishedReader"/>，进程内缓存不超过 60 秒），不触发计算、不写库、不加锁。
/// 不存在的榜单、平台、期号，非周一或格式不对的期号，以及未发布或已下线的期一律返回 404 页面，且不回显请求的内容。
/// </summary>
/// <param name="reader">已发布榜单的只读数据源。</param>
/// <param name="site">站点配置（Blog:SiteUrl、Blog:StylesheetUrl、站点名称）。</param>
/// <param name="options">公开榜单配置（样式表、申诉邮箱、时区）。</param>
[ApiController, AllowAnonymous, ApiExplorerSettings(IgnoreApi = true)]
public sealed class PublicRankingPagesController(IPublicRankingPublishedReader reader, IOptions<BlogSiteOptions> site,
    IOptions<PublicRankingOptions> options) : ControllerBase
{
    private const string PageCache = "public, max-age=300";
    private const string NotFoundCache = "public, max-age=60";
    private const string HtmlType = "text/html; charset=utf-8";

    /// <summary>榜单目录。只有一张榜单时直接显示它的最新一期（规范链接指向 /rankings/{slug}）；没有任何已发布的期时 404。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/rankings"), EnableRateLimiting(PublicRankingRateLimit.Read)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var catalog = await reader.ListAsync(cancellationToken);
        if (catalog.Count == 0) return NotFoundPage();
        if (catalog.Count > 1) return Html(PublicRankingPageRenderer.RenderDirectory(site.Value, options.Value, catalog), StatusCodes.Status200OK);
        return await RenderAsync(catalog[0], null, null, cancellationToken);
    }

    /// <summary>榜单最新已发布的一期，全部平台。</summary>
    /// <param name="slug">榜单地址段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/rankings/{slug}"), EnableRateLimiting(PublicRankingRateLimit.Read)]
    public Task<IActionResult> Latest(string slug, CancellationToken cancellationToken)
        => ResolveAsync(slug, null, null, cancellationToken);

    /// <summary>榜单最新已发布的一期，单个平台。</summary>
    /// <param name="slug">榜单地址段。</param>
    /// <param name="platform">平台地址段：doubao、deepseek、qwen、yuanbao、qingyan、kimi。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/rankings/{slug}/{platform}"), EnableRateLimiting(PublicRankingRateLimit.Read)]
    public Task<IActionResult> LatestPlatform(string slug, string platform, CancellationToken cancellationToken)
        => ResolveAsync(slug, null, platform, cancellationToken);

    /// <summary>指定的一期，全部平台。</summary>
    /// <param name="slug">榜单地址段。</param>
    /// <param name="week">统计周的周一，<c>yyyy-MM-dd</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/rankings/{slug}/weeks/{week}"), EnableRateLimiting(PublicRankingRateLimit.Read)]
    public Task<IActionResult> Week(string slug, string week, CancellationToken cancellationToken)
        => ResolveAsync(slug, week, null, cancellationToken);

    /// <summary>指定的一期，单个平台。</summary>
    /// <param name="slug">榜单地址段。</param>
    /// <param name="week">统计周的周一，<c>yyyy-MM-dd</c>。</param>
    /// <param name="platform">平台地址段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/rankings/{slug}/weeks/{week}/{platform}"), EnableRateLimiting(PublicRankingRateLimit.Read)]
    public Task<IActionResult> WeekPlatform(string slug, string week, string platform, CancellationToken cancellationToken)
        => ResolveAsync(slug, week, platform, cancellationToken);

    private async Task<IActionResult> ResolveAsync(string slug, string? weekText, string? platformText, CancellationToken cancellationToken)
    {
        // 先做不读库的校验：非法的地址段、平台与期号直接 404，不进入缓存也不查库。
        if (!PublicRankingRules.IsSlug(slug)) return NotFoundPage();
        PublicRankingPlatform? platform = null;
        if (platformText is not null && (platform = PublicRankingDefinition.TryGetBySlug(platformText)) is null) return NotFoundPage();
        DateOnly? week = null;
        if (weekText is not null)
        {
            if (!PublicRankingRules.TryParseWeek(weekText, out var parsed)) return NotFoundPage();
            week = parsed;
        }

        var catalog = await reader.ListAsync(cancellationToken);
        var ranking = catalog.FirstOrDefault(r => string.Equals(r.Slug, slug, StringComparison.Ordinal));
        if (ranking is null) return NotFoundPage();
        if (week is { } w && !ranking.Weeks.Any(item => item.WeekStart == w)) return NotFoundPage();
        return await RenderAsync(ranking, week, platform, cancellationToken);
    }

    private async Task<IActionResult> RenderAsync(PublicRankingCatalogEntry ranking, DateOnly? week, PublicRankingPlatform? platform,
        CancellationToken cancellationToken)
    {
        // 目录最多晚 60 秒；这一期本身再按 status = 'published' 读一次，刚下线的期不会显示。
        var edition = await reader.GetEditionAsync(ranking.RankingId, week, cancellationToken);
        if (edition is null || !edition.Result.Scopes.Any(s => s.Platform is null)) return NotFoundPage();
        if (platform is not null && !edition.Result.Scopes.Any(s => s.Platform == platform.Slug)) return NotFoundPage();
        var latest = week is null || ranking.Weeks.Count > 0 && ranking.Weeks[0].WeekStart == edition.WeekStart;
        return Html(PublicRankingPageRenderer.RenderEdition(site.Value, options.Value, ranking, edition, platform, latest), StatusCodes.Status200OK);
    }

    private ContentResult NotFoundPage()
    {
        // 短缓存：刚发布的一期不会被缓存的 404 挡太久。
        Response.Headers.CacheControl = NotFoundCache;
        return Html(PublicRankingPageRenderer.RenderNotFound(site.Value, options.Value), StatusCodes.Status404NotFound, setCache: false);
    }

    private ContentResult Html(string html, int status, bool setCache = true)
    {
        if (setCache) Response.Headers.CacheControl = PageCache;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new ContentResult { Content = html, ContentType = HtmlType, StatusCode = status };
    }
}
