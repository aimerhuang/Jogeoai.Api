using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jogeoai.Api.Blog;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

public sealed class BlogMarkdownCmsTests
{
    private static readonly Guid ImageId = Guid.Parse("87bda840-8c62-40ad-a385-3cfc697656fe");
    private static readonly Guid VideoId = Guid.Parse("d25294f7-e4e9-4e41-8035-24e37c5a4352");
    private static readonly string Image = BlogArticleRules.ImageUrl(ImageId, "image/gif");
    private static readonly string Video = BlogArticleRules.VideoUrl(VideoId, "video/mp4");
    private static readonly Dictionary<Guid, BlogImageRecord> Images = new()
    {
        [ImageId] = new(ImageId, BlogImageKeys.For(ImageId), "image/gif", 1024, 100, 80)
    };
    private static readonly Dictionary<Guid, BlogVideoRecord> Videos = new()
    {
        [VideoId] = new(VideoId, BlogVideoKeys.For(VideoId), "video/mp4", 128, 200, 150, 75)
    };
    private static readonly BlogSiteOptions Site = new() { SiteDescription = "站点简介" };

    [Fact]
    public void ArticleRendersCaptionCalloutsAndAllVideoSources()
    {
        var md = $$"""
            ![动图]({{Image}} "说明 <安全>")

            :::note
            ## 参考

            这里有 ~~已删除~~ 和一张行内图 ![图]({{Image}} "行内")
            :::

            :::warning
            注意
            :::

            :::tip
            提示
            :::

            ::video{src="{{Video}}" poster="{{Image}}" title="介绍"}
            ::video{src="https://cdn.example.org/v.webm?x=1&y=2"}
            ::video{provider="youtube" id="dQw4w9WgXcQ" title="平台 A"}
            ::video{provider="bilibili" id="BV1xx411c7mu"}
            ::video{provider="tencent" id="x0012abcd34"}
            """;
        var (images, videos) = BlogMarkdown.Inspect(md);
        Assert.Equal([ImageId], images);
        Assert.Equal([VideoId], videos);
        var html = BlogMarkdown.Render(md, Images, Videos);
        Assert.Contains("<figure><img", html);
        Assert.Contains("<figcaption>说明 &lt;安全&gt;</figcaption>", html);
        Assert.DoesNotContain("<figcaption>行内</figcaption>", html);
        Assert.Contains("<del>已删除</del>", html);
        foreach (var kind in new[] { "note", "warning", "tip" })
            Assert.Contains($"<aside class=\"callout callout-{kind}\" role=\"note\">", html);
        Assert.Contains($"src=\"{Video}\" width=\"200\" height=\"150\" poster=\"{Image}\"", html);
        Assert.Contains("src=\"https://cdn.example.org/v.webm?x=1&amp;y=2\"", html);
        Assert.Contains("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", html);
        Assert.Contains("https://player.bilibili.com/player.html?bvid=BV1xx411c7mu&amp;autoplay=0", html);
        Assert.Contains("https://v.qq.com/txp/iframe/player.html?vid=x0012abcd34", html);
        Assert.Equal(3, Regex.Matches(html, "<iframe [^>]+ sandbox=").Count);
        Assert.Equal([VideoId], BlogMarkdown.PublishedVideoIds(md, html));
        var exported = BlogMarkdown.ExportMarkdown(md, html);
        Assert.DoesNotContain("::video", exported);
        Assert.Contains("[视频：平台 A](https://www.youtube.com/watch?v=dQw4w9WgXcQ)", exported);
        Assert.Contains($"![动图]({Image} \"说明 <安全>\")", exported);
    }

    [Theory]
    [InlineData("::video{src=\"http://cdn.example.org/v.mp4\"}")]
    [InlineData("::video{src=\"https://u:p@cdn.example.org/v.mp4\"}")]
    [InlineData("::video{provider=\"other\" id=\"dQw4w9WgXcQ\"}")]
    [InlineData("::video{provider=\"youtube\" id=\"bad\"}")]
    [InlineData("::video{src=\"https://a.test/a\" src=\"https://a.test/b\"}")]
    [InlineData("::video{src=\"https://a.test/a\" value=\"x\"}")]
    [InlineData("::video{src=\"https://a.test/a\" id=\"x\"}")]
    [InlineData("::video{src=\"https://a.test/a\" poster=\"https://a.test/a.jpg\"}")]
    [InlineData("::video{src=\"https://a.test/a\"} extra")]
    [InlineData("::video{src=\"https://a.test/a\"poster=\"x\"}")]
    public void RejectsInvalidVideoAtItsSourceLine(string directive)
    {
        var error = Assert.Throws<CollectorStoreException>(() => BlogMarkdown.Inspect("正文\n\n" + directive));
        Assert.Equal("BLOG_VIDEO_INVALID", error.Code);
        Assert.Contains("第 3 行", error.Message);
    }

    [Theory]
    [InlineData(":::other\n正文\n:::")]
    [InlineData(":::note\n没有闭合")]
    [InlineData(":::note attrs\n正文\n:::")]
    [InlineData("<iframe src=\"https://v.qq.com\"></iframe>")]
    public void RejectsDisallowedMarkup(string markdown)
    {
        var error = Assert.Throws<CollectorStoreException>(() => BlogMarkdown.Inspect(markdown));
        Assert.Equal("BLOG_CONTENT_UNSAFE", error.Code);
    }

    [Fact]
    public void CalloutCanShowItsOwnSyntaxInAFencedExample()
    {
        const string md = ":::tip\n```md\n:::note\n:::\n```\n提示\n:::";
        BlogMarkdown.Inspect(md);
        var html = BlogMarkdown.Render(md, Images);
        Assert.Contains(":::note\n:::\n</code></pre>\n<p>提示</p>\n</aside>", html);
    }

    [Fact]
    public void MediaMetadataMustExistAndMatchExtension()
    {
        foreach (var url in new[] { Video, Video.Replace(".mp4", ".webm") })
        {
            var error = Assert.Throws<CollectorStoreException>(() =>
                BlogMarkdown.Render($"::video{{src=\"{url}\"}}", Images, url == Video ? null : Videos));
            Assert.Equal("BLOG_VIDEO_INVALID", error.Code);
        }
        var noPoster = Assert.Throws<CollectorStoreException>(() =>
            BlogMarkdown.Render($"::video{{src=\"{Video}\" poster=\"{Image}\"}}", new Dictionary<Guid, BlogImageRecord>(), Videos));
        Assert.Equal("BLOG_VIDEO_INVALID", noPoster.Code);
    }

    [Fact]
    public void CodeSamplesAndLegacyProseRemainReadable()
    {
        const string sample = "```md\n::video{provider=\"unknown\"}\n:::bad\n<iframe>\n```\n\n`<iframe>`";
        Assert.Empty(BlogMarkdown.Inspect(sample).VideoIds);
        var html = BlogMarkdown.Render(sample, Images);
        Assert.Contains("::video", html);
        Assert.DoesNotContain("<iframe>", html);
        Assert.Equal(sample, BlogMarkdown.ExportMarkdown(sample, html));

        const string legacy = "::video{legacy text}\n:::other";
        Assert.Empty(BlogMarkdown.PublishedVideoIds(legacy, "<p>061</p>"));
        Assert.Equal(legacy, BlogMarkdown.ExportMarkdown(legacy, "<p>061</p>"));
        Assert.Equal("BLOG_VIDEO_INVALID", Assert.Throws<CollectorStoreException>(() =>
            BlogMarkdown.Inspect($":::tip\n::video{{src=\"{Video}\"}}\n:::")).Code);
    }

    [Fact]
    public void BlankVideoTitleIsTreatedAsAbsent()
    {
        var html = BlogMarkdown.Render("::video{provider=\"youtube\" id=\"dQw4w9WgXcQ\" title=\" \"}", Images, Videos);
        Assert.DoesNotContain("title=\"\"", html);
        Assert.DoesNotContain("<figcaption></figcaption>", html);
        Assert.DoesNotMatch("<a href=\"[^\"]+\"></a>", html);
        var local = BlogMarkdown.Render($"::video{{src=\"{Video}\" title=\"\"}}", Images, Videos);
        Assert.DoesNotContain("<figcaption></figcaption>", local);
    }

    [Fact]
    public void MediaFileNamesAcceptOnlyTheCanonicalLowercaseId()
    {
        var id = Guid.Parse("0f8c4b9e-1d2a-4c3b-9a8b-7c6d5e4f3a21");
        Assert.NotNull(BlogArticleRules.ParseVideoFile($"{id:N}.mp4"));
        Assert.Null(BlogArticleRules.ParseVideoFile($"{id:N}".ToUpperInvariant() + ".mp4"));
        Assert.NotNull(BlogArticleRules.ParseImageFile($"{id:N}.png"));
        Assert.Null(BlogArticleRules.ParseImageFile($"{id:N}".ToUpperInvariant() + ".png"));
        Assert.Null(BlogArticleRules.ImageIdFromUrl("/blog/images/" + $"{id:N}".ToUpperInvariant() + ".png"));
    }

    [Fact]
    public void KeywordsAreTrimmedDedupedAndMustNotContainSeparators()
    {
        Assert.Equal(["Geo", "AI"], BlogStore.NormalizeKeywords([" Geo ", "GEO", "", null, " AI"]));
        Assert.Empty(BlogStore.NormalizeKeywords(null));
        foreach (var bad in new[] { "GEO, AI", "GEO，AI", "GEO\nAI" })
            Assert.Equal(BlogArticleRules.InvalidCode,
                Assert.Throws<CollectorStoreException>(() => BlogStore.NormalizeKeywords([bad])).Code);
        Assert.Throws<CollectorStoreException>(() => BlogStore.NormalizeKeywords(Enumerable.Range(0, 11).Select(i => $"k{i}")));
        Assert.Throws<CollectorStoreException>(() => BlogStore.NormalizeKeywords([new string('长', 21)]));
    }

    [Fact]
    public async Task LlmsSkipsCategoriesWithoutListedArticlesAndMarkdownEscapesLineStarts()
    {
        var listed = new BlogVisibleCategory(Guid.NewGuid(), "guide", "入门", "", null, DateTimeOffset.UnixEpoch);
        var beyondCap = new BlogVisibleCategory(Guid.NewGuid(), "old", "旧分类", "", null, DateTimeOffset.UnixEpoch);
        BlogPublishedArticle Published(string slug, string summary, string? categorySlug) => new(slug, "标题 " + slug, summary, null, null,
            null, null, null, "<p>正文</p>", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
            { CategorySlug = categorySlug, CategoryName = categorySlug is null ? null : "入门", BodyMarkdown = "正文" };
        var withSummary = Published("listed", "1. 三步上手", "guide");
        var noSummary = Published("bare", "", null);
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.ListVisibleCategoriesAsync)] = _ =>
            Task.FromResult<IReadOnlyList<BlogVisibleCategory>>([listed, beyondCap]);
        proxy.Handlers[nameof(IBlogStore.ListForFeedAsync)] = _ => Task.FromResult<IReadOnlyList<BlogPublishedArticle>>([withSummary, noSummary]);
        var controller = new BlogPagesController(store, Options.Create(Site)) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        var llms = Assert.IsType<ContentResult>(await controller.Llms(default)).Content!;
        Assert.Contains("## 入门", llms);
        Assert.DoesNotContain("旧分类", llms);
        Assert.Contains("[标题 listed](https://jogeoai.com/blog/listed.md): 1. 三步上手", llms);
        Assert.Contains("[标题 bare](https://jogeoai.com/blog/bare.md)\n", llms.Replace("\r\n", "\n"));
        Assert.DoesNotContain("bare.md): ", llms);

        foreach (var (summary, line) in new[] { ("1. 三步上手", "1\\. 三步上手"), ("12) 列表", "12\\) 列表"), ("- 要点", "\\- 要点"),
                     ("+ 加号", "\\+ 加号"), ("| 表格 |", "\\| 表格 |"), ("===", "\\==="), ("2026 年", "2026 年") })
        {
            proxy.Handlers[nameof(IBlogStore.FindPublishedAsync)] = _ => Task.FromResult<BlogPublishedArticle?>(withSummary with { Summary = summary });
            var md = Assert.IsType<ContentResult>(await controller.Markdown("listed", default)).Content!.Replace("\r\n", "\n");
            Assert.Contains($"\n\n{line}\n\n", md);
        }
        proxy.Handlers[nameof(IBlogStore.FindPublishedAsync)] = _ => Task.FromResult<BlogPublishedArticle?>(noSummary);
        var bare = Assert.IsType<ContentResult>(await controller.Markdown("bare", default)).Content!.Replace("\r\n", "\n");
        Assert.StartsWith("# 标题 bare\n\n- Canonical: ", bare);
    }

    [Fact]
    public async Task DiscoveryOutputsShareVisibleMetadataAndCanonical()
    {
        var md = $"::video{{src=\"{Video}\" title=\"演示\"}}\n\n中文 AI";
        var article = new BlogPublishedArticle("geo-guide", "文章标题", "摘要 A & B", null, null, Image, 100, 80,
            BlogMarkdown.Render(md, Images, Videos), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        {
            AuthorName = "陈老师", Keywords = ["GEO", "AI 搜索"], CoverAlt = "封面描述", CategoryName = "入门",
            CategorySlug = "guide", BodyMarkdown = md, Videos = Videos, CoverByteSize = 1024, CoverContentType = "image/gif"
        };
        var category = new BlogVisibleCategory(Guid.NewGuid(), "guide", "入门", "起步知识", "入门指南", DateTimeOffset.UnixEpoch);
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.FindPublishedAsync)] = _ => Task.FromResult<BlogPublishedArticle?>(article);
        proxy.Handlers[nameof(IBlogStore.FindVisibleCategoryAsync)] = _ => Task.FromResult<BlogVisibleCategory?>(category);
        proxy.Handlers[nameof(IBlogStore.ListByCategoryAsync)] = args =>
        {
            Assert.Equal(category.Id, args[0]);
            Assert.Equal(12, args[2]);
            return Task.FromResult(new BlogPublishedPage((int)args[1]! == 1 ? [article] : [], 1));
        };
        proxy.Handlers[nameof(IBlogStore.ListForFeedAsync)] = args =>
        {
            Assert.Contains((int)args[0]!, new[] { 20, 200 });
            return Task.FromResult<IReadOnlyList<BlogPublishedArticle>>([article]);
        };
        proxy.Handlers[nameof(IBlogStore.ListVisibleCategoriesAsync)] = _ => Task.FromResult<IReadOnlyList<BlogVisibleCategory>>([category]);
        var controller = new BlogPagesController(store, Options.Create(Site)) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var page = BlogPageRenderer.RenderArticle(Site, article, []);
        Assert.Contains("<meta name=\"keywords\" content=\"GEO, AI 搜索\">", page);
        Assert.Contains("og:image:alt\" content=\"封面描述", page);
        Assert.Contains("<a href=\"/blog/category/guide\">入门</a>", page);
        Assert.Contains("type=\"text/markdown\" href=\"https://jogeoai.com/blog/geo-guide.md\"", page);
        Assert.Contains("type=\"application/rss+xml\"", page);
        var json = Regex.Match(page, "<script type=\"application/ld\\+json\">(.*?)</script>").Groups[1].Value;
        using var ld = JsonDocument.Parse(json);
        var articleLd = ld.RootElement;
        Assert.Equal("入门", articleLd.GetProperty("articleSection").GetString());
        Assert.Equal("Person", articleLd.GetProperty("author").GetProperty("@type").GetString());
        Assert.True(articleLd.GetProperty("wordCount").GetInt32() >= 3);
        var video = Assert.Single(articleLd.GetProperty("video").EnumerateArray());
        Assert.Equal("VideoObject", video.GetProperty("@type").GetString());
        Assert.Equal("PT1M15S", video.GetProperty("duration").GetString());
        Assert.Equal(Site.BaseUrl + Video, video.GetProperty("contentUrl").GetString());
        Assert.Equal(Site.BaseUrl + Image, video.GetProperty("thumbnailUrl").GetString());

        var categoryPage = Assert.IsType<ContentResult>(await controller.Category("guide", null, default)).Content;
        Assert.Contains("入门指南 - Jogeo AI", categoryPage);
        Assert.Contains("CollectionPage", categoryPage);
        Assert.Equal(404, Assert.IsType<ContentResult>(await controller.Category("guide", "2", default)).StatusCode);

        var rss = XElement.Parse(Assert.IsType<ContentResult>(await controller.Rss(default)).Content!);
        var item = rss.Element("channel")!.Element("item")!;
        Assert.Equal(article.Summary, item.Element("description")!.Value);
        Assert.Equal("1024", item.Element("enclosure")!.Attribute("length")!.Value);
        Assert.Equal("入门", item.Element("category")!.Value);
        var llms = Assert.IsType<ContentResult>(await controller.Llms(default)).Content;
        Assert.Contains("> 站点简介", llms);
        Assert.Contains("## 入门", llms);
        Assert.Contains("[文章标题](https://jogeoai.com/blog/geo-guide.md)", llms);
        var exported = Assert.IsType<ContentResult>(await controller.Markdown("geo-guide", default));
        Assert.Equal("text/markdown; charset=utf-8", exported.ContentType);
        Assert.Equal("noindex", controller.Response.Headers["X-Robots-Tag"].ToString());
        Assert.Equal("<https://jogeoai.com/blog/geo-guide>; rel=\"canonical\"", controller.Response.Headers.Link.ToString());
        Assert.Contains("[视频：演示]", exported.Content);
        Assert.Contains("- 分类：入门", exported.Content);
    }
}
