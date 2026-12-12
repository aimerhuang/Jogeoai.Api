using System.Globalization;
using System.Text;
using Jogeoai.Api.Blog;
using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 博客输出逐字节不变：公开榜单把 <see cref="BlogPageRenderer"/> 的导航与页脚抽成共用方法、给 sitemap 加入榜单地址之前，
/// 用当时的渲染方法生成了列表页、文章页、分类页、404 页、sitemap 与 robots 的完整输出（tests/Jogeoai.Tests/Baselines/blog-*）。
/// 这里用同样的输入重新渲染并逐字节比较。页脚里的年份随当前时间变化，比较前两边都换成占位符。
/// 基线是改动前的产物，不要为了让测试通过而重新生成；博客输出确需改变时另立需求并在评审中说明。
/// </summary>
public sealed class PublicRankingPagesBlogBaselineTests
{
    private const string YearPlaceholder = "{{YEAR}}";
    private static readonly BlogSiteOptions Site = new();

    public static TheoryData<string> Pages() => new() { "list", "list-page-2", "article", "category", "not-found", "sitemap", "robots" };

    [Theory]
    [MemberData(nameof(Pages))]
    public void BlogOutputIsByteIdenticalToTheBaselineCapturedBeforeTheExtraction(string name)
    {
        var expected = File.ReadAllBytes(BaselinePath(name));
        var actual = Encoding.UTF8.GetBytes(Normalize(Render(name)));
        Assert.True(expected.AsSpan().SequenceEqual(actual),
            $"博客输出 {name} 与改动前的基线不一致。\n期望：\n{Encoding.UTF8.GetString(expected)}\n实际：\n{Encoding.UTF8.GetString(actual)}");
    }

    internal static string Render(string name) => name switch
    {
        "list" => BlogPageRenderer.RenderList(Site, new BlogPublishedPage([Article("geo-guide", "什么是 GEO <生成式引擎优化>", true),
            Article("second-post", "第二篇 & \"引号\"", false)], 30), 1, 12, [Category()]),
        "list-page-2" => BlogPageRenderer.RenderList(Site, new BlogPublishedPage([Article("geo-guide", "标题", false)], 30), 2, 12, [Category()]),
        "article" => BlogPageRenderer.RenderArticle(Site, Article("geo-guide", "什么是 GEO <生成式引擎优化>", true),
            [Article("other-post", "另一篇", false)]),
        "category" => BlogPageRenderer.RenderList(Site, new BlogPublishedPage([Article("geo-guide", "标题", true)], 1), 1, 12, [Category()],
            Category()),
        "not-found" => BlogPageRenderer.RenderNotFound(Site),
        "sitemap" => BlogPageRenderer.RenderSitemap(Site, [new BlogSitemapEntry("geo-guide", At("2026-12-02T02:00:00Z")),
            new BlogSitemapEntry("second-post", At("2026-12-03T02:00:00Z"))], [Category()]),
        "robots" => BlogPageRenderer.RenderRobots(Site),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    internal static string Normalize(string html) => html.Replace($"© {DateTime.UtcNow.Year} ", $"© {YearPlaceholder} ", StringComparison.Ordinal);

    internal static string BaselinePath(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var extension = name switch { "sitemap" => "xml", "robots" => "txt", _ => "html" };
        return Path.Combine(directory.FullName, "tests", "Jogeoai.Tests", "Baselines", $"blog-{name}.{extension}");
    }

    private static BlogVisibleCategory Category() => new(Guid.Parse("6b1f3f9e-2b1c-4b8e-9d55-0d4c7f1a2b3c"), "guide", "入门 <指南>",
        "起步知识 & 概念", "入门 SEO 标题", At("2026-12-04T02:00:00Z"));

    private static BlogPublishedArticle Article(string slug, string title, bool rich) => new(slug, title, "摘要 <b>", rich ? "SEO 标题" : null,
        rich ? "SEO 描述 \"引号\"" : null, rich ? "/blog/images/0f8c4b9e1d2a4c3b9a8b7c6d5e4f3a21.png" : null, rich ? 1200 : null,
        rich ? 630 : null, "<p>正文第一段</p><p>第二段 English words 123</p>", At("2026-12-01T02:00:00Z"),
        At(rich ? "2026-12-02T02:00:00Z" : "2026-12-01T02:00:00Z"))
    {
        Keywords = rich ? ["GEO", "AI 搜索"] : [],
        CategoryName = rich ? "入门 <指南>" : null,
        CategorySlug = rich ? "guide" : null,
        CoverAlt = rich ? "封面 \"说明\"" : null,
        AuthorName = rich ? "编辑部" : null,
    };

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
