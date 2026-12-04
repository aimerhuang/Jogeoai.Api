using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>官网首页「最新文章」区块使用的匿名接口：只返回已发布文章的标题、摘要、slug、发布日期、封面、封面替代文字与可见分类。</summary>
/// <param name="store">官网文章存储。</param>
[ApiController]
[Route("api/v1/public/blog-articles")]
public sealed class PublicBlogArticlesController(IBlogStore store) : ControllerBase
{
    /// <summary>
    /// 最近发布的文章，按发布时间倒序。草稿与已下线文章不会出现；没有已发布文章或迁移 061 未执行时返回空列表。
    /// 响应带 Cache-Control: public, max-age=300（发布后最多 5 分钟出现在首页）。
    /// </summary>
    /// <param name="limit">返回篇数，1–12，默认 3。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [AllowAnonymous]
    [HttpGet]
    [ProducesResponseType(typeof(BlogPublicArticleList), StatusCodes.Status200OK)]
    public async Task<ActionResult<BlogPublicArticleList>> Latest([FromQuery] int limit = 3, CancellationToken cancellationToken = default)
    {
        var items = await store.ListLatestAsync(Math.Clamp(limit, 1, BlogArticleRules.LatestLimitMax), null, cancellationToken);
        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(new BlogPublicArticleList(items
            .Select(item => new BlogPublicArticle(item.Slug, item.Title, item.Summary, item.CoverImageUrl, item.PublishedAt,
                CategorySlug: item.CategorySlug, CategoryName: item.CategoryName, CoverAlt: item.CoverAlt))
            .ToArray()));
    }
}
