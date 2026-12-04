using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Api;
using Jogeoai.Api.Blog;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 官网文章（迁移 061）：slug 规则、正文 Markdown 的白名单渲染、服务端 HTML 页面（h1、canonical、JSON-LD、404）、
/// sitemap / robots，以及后台接口的系统管理员校验先于任何存储调用。不连数据库。
/// </summary>
public sealed class BlogTests
{
    private static readonly Guid ImageId = Guid.Parse("0f8c4b9e-1d2a-4c3b-9a8b-7c6d5e4f3a21");
    private static readonly string ImageUrl = $"/blog/images/{ImageId:N}.png";
    private static readonly BlogSiteOptions Site = new();

    [Theory]
    [InlineData("geo-guide", true)]
    [InlineData("ai-search-2026", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]
    [InlineData("Geo-guide", false)]
    [InlineData("-geo", false)]
    [InlineData("geo-", false)]
    [InlineData("geo--guide", false)]
    [InlineData("geo_guide", false)]
    [InlineData("中文标题", false)]
    [InlineData("images", false)]
    [InlineData("page", false)]
    public void SlugRules(string slug, bool valid) => Assert.Equal(valid, BlogArticleRules.IsValidSlug(slug));

    [Fact]
    public void SlugLengthIsCappedAt80()
    {
        Assert.True(BlogArticleRules.IsValidSlug(new string('a', 80)));
        Assert.False(BlogArticleRules.IsValidSlug(new string('a', 81)));
    }

    [Fact]
    public void ImageFileNamesRoundTripAndRejectOtherShapes()
    {
        Assert.Equal(ImageUrl, BlogArticleRules.ImageUrl(ImageId, "image/png"));
        Assert.Equal(ImageId, BlogArticleRules.ImageIdFromUrl(ImageUrl));
        Assert.Equal((ImageId, "png"), BlogArticleRules.ParseImageFile($"{ImageId:N}.png"));
        Assert.Null(BlogArticleRules.ParseImageFile($"{ImageId:D}.png"));
        Assert.Null(BlogArticleRules.ParseImageFile($"{ImageId:N}.svg"));
        Assert.Null(BlogArticleRules.ParseImageFile($"{Guid.Empty:N}.png"));
        Assert.Null(BlogArticleRules.ImageIdFromUrl($"https://example.com/blog/images/{ImageId:N}.png"));
        Assert.True(BlogImageKeys.IsValid(BlogImageKeys.For(ImageId)));
        Assert.True(ServerObjectKeys.IsValid(BlogImageKeys.For(ImageId)));
        Assert.False(BlogImageKeys.IsValid("blog/images/../x"));
    }

    [Fact]
    public void MarkdownEscapesRawHtmlAndDemotesH1()
    {
        var html = BlogMarkdown.Render("# 一级\n\n<script>alert(1)</script>\n\n正文 <b onclick=\"x()\">粗</b>", Images());
        Assert.DoesNotContain("<h1", html);
        Assert.Contains("<h2>一级</h2>", html);
        Assert.DoesNotContain("<script", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<b ", html);
    }

    [Fact]
    public void MarkdownRendersSemanticBlocksAndImagesWithSize()
    {
        var html = BlogMarkdown.Render(
            $"## 小节\n\n- 一\n- 二\n\n| 列 | 值 |\n| --- | --- |\n| a | 1 |\n\n![示意图]({ImageUrl})\n\n[官网](https://jogeoai.com) [站内](/blog)", Images());
        Assert.Contains("<h2>小节</h2>", html);
        Assert.Contains("<ul>", html);
        Assert.Contains("<table>", html);
        Assert.Matches(new Regex($"<img src=\"{Regex.Escape(ImageUrl)}\"[^>]*width=\"640\"[^>]*height=\"360\"[^>]*loading=\"lazy\"[^>]*alt=\"示意图\""), html);
        Assert.Contains("<a href=\"https://jogeoai.com\">官网</a>", html);
        Assert.Contains("<a href=\"/blog\">站内</a>", html);
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))", BlogArticleRules.ContentUnsafeCode)]
    [InlineData("[x](data:text/html,hi)", BlogArticleRules.ContentUnsafeCode)]
    [InlineData("[x](//evil.example/a)", BlogArticleRules.ContentUnsafeCode)]
    [InlineData("<javascript:alert(1)>", BlogArticleRules.ContentUnsafeCode)]
    [InlineData("![x](https://example.com/a.png)", BlogArticleRules.ImageSourceInvalidCode)]
    [InlineData("![x](/api/v1/content/images/0f8c4b9e-1d2a-4c3b-9a8b-7c6d5e4f3a21)", BlogArticleRules.ImageSourceInvalidCode)]
    public void InspectRejectsUnsafeLinksAndForeignImages(string markdown, string code)
    {
        var error = Assert.Throws<CollectorStoreException>(() => BlogMarkdown.Inspect(markdown));
        Assert.Equal(code, error.Code);
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void InspectReturnsReferencedImagesAndRenderDropsUnknownOnes()
    {
        var other = Guid.NewGuid();
        var markdown = $"![a]({ImageUrl}) ![b](/blog/images/{other:N}.jpg) ![a]({ImageUrl})";
        Assert.Equal([ImageId, other], BlogMarkdown.Inspect(markdown).ImageIds);
        var html = BlogMarkdown.Render(markdown, Images());
        Assert.DoesNotContain(other.ToString("N"), html);
        Assert.Equal(2, Regex.Matches(html, "<img ").Count);
    }

    [Fact]
    public void ArticlePageIsCompleteWithoutJavaScript()
    {
        var article = Article("geo-guide", "什么是 GEO <生成式引擎优化>", "<p>正文第一段</p>");
        var html = BlogPageRenderer.RenderArticle(Site, article, [Article("other-post", "另一篇", "")]);

        Assert.Single(Regex.Matches(html, "<h1[ >]"));
        Assert.Contains("<h1 class=\"blog-title\">什么是 GEO &lt;生成式引擎优化&gt;</h1>", html);
        Assert.Contains("<p>正文第一段</p>", html);
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/blog/geo-guide\">", html);
        Assert.Contains("<title>SEO 标题 - Jogeo AI</title>", html);
        Assert.Contains("<meta name=\"description\" content=\"摘要\">", html);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/blog.css\">", html);
        Assert.Contains("href=\"/free-check\"", html);
        Assert.Contains("href=\"/blog/other-post\"", html);
        Assert.DoesNotContain("style=", html);
        Assert.DoesNotContain("<script src", html);

        var blocks = JsonLd(html);
        Assert.Equal(2, blocks.Count);
        var articleLd = blocks.Single(block => block.GetProperty("@type").GetString() == "Article");
        Assert.Equal("什么是 GEO <生成式引擎优化>", articleLd.GetProperty("headline").GetString());
        Assert.Equal("2026-12-01T10:00:00+08:00", articleLd.GetProperty("datePublished").GetString());
        Assert.Equal("2026-12-02T10:00:00+08:00", articleLd.GetProperty("dateModified").GetString());
        var breadcrumb = blocks.Single(block => block.GetProperty("@type").GetString() == "BreadcrumbList");
        Assert.Equal(["https://jogeoai.com/", "https://jogeoai.com/blog", "https://jogeoai.com/blog/geo-guide"],
            breadcrumb.GetProperty("itemListElement").EnumerateArray().Select(item => item.GetProperty("item").GetString()));
    }

    [Fact]
    public void JsonLdCannotCloseTheScriptElement()
    {
        var html = BlogPageRenderer.RenderArticle(Site, Article("geo-guide", "</script><script>alert(1)</script>", ""), []);
        Assert.Equal(2, Regex.Matches(html, "</script>").Count);
    }

    [Fact]
    public void ListPageAndNotFoundPage()
    {
        var page = new BlogPublishedPage([Article("geo-guide", "标题", "")], 13);
        var html = BlogPageRenderer.RenderList(Site, page, 1, 12);
        Assert.Contains("<h1 class=\"blog-title\">文章</h1>", html);
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/blog\">", html);
        Assert.Contains("href=\"/blog?page=2\"", html);
        Assert.DoesNotContain("rel=\"prev\"", html);

        var notFound = BlogPageRenderer.RenderNotFound(Site);
        Assert.Contains("<meta name=\"robots\" content=\"noindex\">", notFound);
        Assert.DoesNotContain("rel=\"canonical\"", notFound);
    }

    [Fact]
    public void CategoryPageFallsBackToADefaultDescriptionWhenTheCategoryHasNone()
    {
        var page = new BlogPublishedPage([Article("geo-guide", "标题", "")], 1);
        var category = new BlogVisibleCategory(Guid.NewGuid(), "guide", "入门", "", null, DateTimeOffset.UnixEpoch);
        var html = BlogPageRenderer.RenderList(Site, page, 1, 12, [category], category);
        var expected = $"{Site.SiteName}「入门」分类下的文章。";
        Assert.Contains($"<meta name=\"description\" content=\"{expected}\">", html);
        Assert.DoesNotContain("content=\"\"", html);
        Assert.Contains(JsonLd(html), node => node.TryGetProperty("description", out var value) && value.GetString() == expected);

        var described = BlogPageRenderer.RenderList(Site, page, 1, 12, [category], category with { Description = "起步知识" });
        Assert.Contains("<meta name=\"description\" content=\"起步知识\">", described);
    }

    [Fact]
    public void UploadEndpointsCheckTheAdministratorBeforeModelBinding()
    {
        foreach (var name in new[] { nameof(BlogArticlesAdminController.UploadImage), nameof(BlogArticlesAdminController.UploadVideo) })
            Assert.NotNull(typeof(BlogArticlesAdminController).GetMethod(name)!.GetCustomAttribute<SystemAdministratorBeforeBindingAttribute>());
    }

    [Theory]
    [InlineData(false, false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, false, 403, "ADMIN_REQUIRED")]
    [InlineData(true, true, 0, "")]
    public async Task PreBindingAdministratorFilterRejectsWithoutReadingTheUploadBody(bool authenticated, bool admin, int status, string code)
    {
        var httpContext = new DefaultHttpContext();
        if (authenticated)
            httpContext.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(Guid.NewGuid(), "user@example.test", "User", "active", []), Guid.NewGuid(), "session");
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        httpContext.RequestServices = new ServiceCollection().AddSingleton(research).BuildServiceProvider();
        httpContext.Request.ContentType = "multipart/form-data; boundary=x";
        var body = new UnreadableStream();
        httpContext.Request.Body = body;
        var context = new AuthorizationFilterContext(new ActionContext(httpContext, new RouteData(), new ActionDescriptor()), []);

        await new SystemAdministratorBeforeBindingAttribute().OnAuthorizationAsync(context);

        Assert.False(body.Touched);
        if (status == 0) Assert.Null(context.Result);
        else AssertError(context.Result!, status, code);
    }

    private sealed class UnreadableStream : MemoryStream
    {
        public bool Touched { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) { Touched = true; throw new InvalidOperationException("body read"); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { Touched = true; throw new InvalidOperationException("body read"); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { Touched = true; throw new InvalidOperationException("body read"); }
    }

    [Fact]
    public void SitemapAndRobots()
    {
        var xml = BlogPageRenderer.RenderSitemap(Site, [new BlogSitemapEntry("geo-guide", At("2026-12-02T02:00:00Z"))]);
        Assert.Contains("<loc>https://jogeoai.com/</loc>", xml);
        Assert.Contains("<loc>https://jogeoai.com/blog</loc>", xml);
        Assert.Contains("<loc>https://jogeoai.com/blog/geo-guide</loc>", xml);
        Assert.Contains("<lastmod>2026-12-02T02:00:00Z</lastmod>", xml);

        var robots = BlogPageRenderer.RenderRobots(Site);
        foreach (var line in new[] { "Disallow: /api/", "Disallow: /admin", "Disallow: /check/", "Sitemap: https://jogeoai.com/sitemap.xml" })
            Assert.Contains(line, robots);
    }

    [Fact]
    public async Task PagesReturn404ForUnknownUnpublishedOrMalformedRequests()
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.FindPublishedAsync)] = _ => Task.FromResult<BlogPublishedArticle?>(null);
        proxy.Handlers[nameof(IBlogStore.ListPublishedAsync)] = _ => Task.FromResult(new BlogPublishedPage([], 0));
        proxy.Handlers[nameof(IBlogStore.FindImageAsync)] = _ => Task.FromResult<BlogImageRecord?>(
            new BlogImageRecord(ImageId, BlogImageKeys.For(ImageId), "image/png", 10, 1, 1));
        var controller = Pages(store);

        var missing = Assert.IsType<ContentResult>(await controller.Article("draft-post", default));
        Assert.Equal(404, missing.StatusCode);
        Assert.Contains("文章不存在", missing.Content);
        Assert.Equal(404, Assert.IsType<ContentResult>(await controller.List("abc", default)).StatusCode);
        Assert.Equal(404, Assert.IsType<ContentResult>(await controller.List("2", default)).StatusCode);
        // Extension must match the stored type.
        Assert.Equal(404, Assert.IsType<ContentResult>(await controller.Image($"{ImageId:N}.jpg", default)).StatusCode);
        Assert.Equal(404, Assert.IsType<ContentResult>(await controller.Image("not-an-image.png", default)).StatusCode);

        var empty = Assert.IsType<ContentResult>(await controller.List(null, default));
        Assert.Equal(200, empty.StatusCode);
        Assert.Contains("暂时还没有文章", empty.Content);
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task PublishedArticleIsServedWithCacheHeader()
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.FindPublishedAsync)] = _ => Task.FromResult<BlogPublishedArticle?>(Article("geo-guide", "标题", "<p>正文</p>"));
        proxy.Handlers[nameof(IBlogStore.ListLatestAsync)] = args =>
        {
            Assert.Equal("geo-guide", args[1]);
            return Task.FromResult<IReadOnlyList<BlogPublishedArticle>>([]);
        };
        var controller = Pages(store);
        var page = Assert.IsType<ContentResult>(await controller.Article("geo-guide", default));
        Assert.Equal(200, page.StatusCode);
        Assert.Equal("text/html; charset=utf-8", page.ContentType);
        Assert.Contains("<h1 class=\"blog-title\">标题</h1>", page.Content);
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryAdminEndpointRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        var controller = Admin(store, authenticated, admin: false);
        var id = Guid.NewGuid();
        var request = new BlogArticleSaveRequest("geo-guide", "标题", null, null, null, null, null);
        AssertError((await controller.List(null, null, 20, default)).Result!, status, code);
        AssertError((await controller.Get(id, default)).Result!, status, code);
        AssertError((await controller.Create(request, default)).Result!, status, code);
        AssertError((await controller.Update(id, request, default)).Result!, status, code);
        AssertError((await controller.Publish(id, null, default)).Result!, status, code);
        AssertError((await controller.Unpublish(id, null, default)).Result!, status, code);
        AssertError(await controller.Delete(id, default), status, code);
        AssertError((await controller.UploadImage(null, default)).Result!, status, code);
        Assert.Empty(proxy.Calls);
    }

    [Fact]
    public async Task AdministratorCreatesAsThemselvesAndStoreErrorsKeepTheirCode()
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        var controller = Admin(store, authenticated: true, admin: true);
        var userId = SessionAuthenticationMiddleware.GetContext(controller.HttpContext)!.User.UserId;
        var view = new BlogArticleView(Guid.NewGuid(), "geo-guide", "标题", "", null, null, null, "", BlogArticleStatus.Draft, false, null,
            At("2026-12-02T02:00:00Z"), At("2026-12-02T02:00:00Z"));
        proxy.Handlers[nameof(IBlogStore.CreateAsync)] = args =>
        {
            Assert.Equal(userId, args[1]);
            return Task.FromResult(view);
        };
        var created = Assert.IsType<ObjectResult>((await controller.Create(new("geo-guide", "标题", null, null, null, null, null), default)).Result);
        Assert.Equal(201, created.StatusCode);
        Assert.Same(view, created.Value);

        proxy.Handlers[nameof(IBlogStore.DeleteAsync)] = _ => throw new CollectorStoreException(BlogArticleRules.InvalidStateCode, "x", 409);
        AssertError(await controller.Delete(view.Id, default), 409, BlogArticleRules.InvalidStateCode);
        proxy.Handlers[nameof(IBlogStore.PublishAsync)] = _ => throw new CollectorStoreException(BlogArticleRules.SchemaNotMigratedCode, "x", 503);
        AssertError((await controller.Publish(view.Id, null, default)).Result!, 503, BlogArticleRules.SchemaNotMigratedCode);
    }

    [Fact]
    public async Task PublicLatestOnlyExposesPublicFields()
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.ListLatestAsync)] = args =>
        {
            Assert.Equal(12, args[0]);
            return Task.FromResult<IReadOnlyList<BlogPublishedArticle>>([Article("geo-guide", "标题", "<p>正文</p>")]);
        };
        var controller = new PublicBlogArticlesController(store) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var ok = Assert.IsType<OkObjectResult>((await controller.Latest(50, default)).Result);
        var json = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"slug\":\"geo-guide\"", json);
        Assert.DoesNotContain("正文", json);
        Assert.DoesNotContain("seo", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("https://jogeoai.com", true)]
    [InlineData("https://jogeoai.com/", true)]
    [InlineData("jogeoai.com", false)]
    [InlineData("ftp://jogeoai.com", false)]
    [InlineData("https://jogeoai.com?x=1", false)]
    public void SiteUrlValidation(string url, bool valid) => Assert.Equal(valid, new BlogSiteOptions { SiteUrl = url }.IsValid());

    private static Dictionary<Guid, BlogImageRecord> Images() => new()
    {
        [ImageId] = new BlogImageRecord(ImageId, BlogImageKeys.For(ImageId), "image/png", 1024, 640, 360),
    };

    private static BlogPublishedArticle Article(string slug, string title, string bodyHtml) => new(slug, title, "摘要", "SEO 标题", null,
        null, null, null, bodyHtml, At("2026-12-01T02:00:00Z"), At("2026-12-02T02:00:00Z"));

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static List<JsonElement> JsonLd(string html) => Regex.Matches(html, "<script type=\"application/ld\\+json\">(.*?)</script>")
        .Select(match => JsonDocument.Parse(match.Groups[1].Value).RootElement.Clone()).ToList();

    private static BlogPagesController Pages(IBlogStore store)
        => new(store, Options.Create(new BlogSiteOptions())) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

    private static BlogArticlesAdminController Admin(IBlogStore store, bool authenticated, bool admin)
    {
        var context = new DefaultHttpContext();
        if (authenticated)
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(Guid.NewGuid(), "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return new BlogArticlesAdminController(store, research) { ControllerContext = new() { HttpContext = context } };
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }
}
