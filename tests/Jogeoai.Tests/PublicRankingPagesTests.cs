using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Blog;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Rankings;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 公开榜单页面（design.md 第 6 节，源 PRD 第 8、10 节）：渲染内容（9 段结构、方法说明、申诉邮箱、样本不足、HTML 编码、
/// 规范链接、结构化数据）、进程内宿主上的匿名访问、404、缓存头与限流，以及 sitemap / robots。用替身数据源，不连数据库。
/// </summary>
public sealed class PublicRankingPagesTests : IAsyncLifetime
{
    internal const string Slug = "smartphone";
    internal static readonly DateOnly Latest = new(2026, 12, 14);
    internal static readonly DateOnly Previous = new(2026, 12, 7);
    internal static readonly DateOnly Withdrawn = new(2026, 11, 30);
    internal static readonly Guid RankingId = Guid.Parse("e01a0760-0000-4000-8000-000000000078");
    internal static readonly Guid BrandA = Guid.Parse("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid BrandB = Guid.Parse("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid BrandC = Guid.Parse("33333333-3333-4333-8333-333333333333");
    internal const string HostileName = "<script>alert(\"x\")</script> & 'q'";
    private const int PerIpLimit = 5;

    private static readonly BlogSiteOptions Site = new();
    private static readonly PublicRankingOptions Options = new() { ContactEmail = "appeal@example.com" };

    private readonly FakePublishedReader reader = FakePublishedReader.Standard();
    private WebApplication app = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var (identityStore, _) = McpStoreProxy.Create<IIdentityStore>();
        var (blogStore, blog) = McpStoreProxy.Create<IBlogStore>();
        blog.Handlers[nameof(IBlogStore.ListSitemapAsync)] = _ => Task.FromResult<IReadOnlyList<BlogSitemapEntry>>([]);
        blog.Handlers[nameof(IBlogStore.ListVisibleCategoriesAsync)] = _ => Task.FromResult<IReadOnlyList<BlogVisibleCategory>>([]);
        builder.Services.AddSingleton(identityStore);
        builder.Services.AddSingleton(blogStore);
        builder.Services.AddSingleton<IPublicRankingPublishedReader>(reader);
        builder.Services.Configure<BlogSiteOptions>(_ => { });
        builder.Services.Configure<PublicRankingOptions>(options =>
        {
            options.ContactEmail = Options.ContactEmail;
            options.RateLimit = new PublicRankingRateLimitOptions { PerIpPerMinute = PerIpLimit, SharedPerMinute = 1000 };
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(PublicRankingPagesController).Assembly);
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddJogeoaiForwardedHeaders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1" }).Build());
        builder.Services.AddRateLimiter(options => { options.OnRejected = RateLimitRejection.WriteAsync; options.AddPublicRankingPolicies(); });
        app = builder.Build();
        app.UseJogeoaiForwardedHeaders();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
    }

    // ---------- 宿主：地址、404、缓存头、限流 ----------

    public static TheoryData<string> PublishedPaths() => new()
    {
        "/rankings",
        "/rankings/smartphone",
        "/rankings/smartphone/doubao",
        "/rankings/smartphone/kimi",
        "/rankings/smartphone/weeks/2026-12-14",
        "/rankings/smartphone/weeks/2026-12-07",
        "/rankings/smartphone/weeks/2026-12-07/qingyan",
    };

    [Theory]
    [MemberData(nameof(PublishedPaths))]
    public async Task PublishedPagesAreAnonymousHtmlWithCacheHeader(string path)
    {
        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode}");
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("public, max-age=300", response.Headers.CacheControl!.ToString());
        Assert.Contains("<h1 class=\"blog-title\">", html);
        Assert.Contains("href=\"/free-check\"", html);
    }

    public static TheoryData<string> MissingPaths() => new()
    {
        "/rankings/zzprobe",
        "/rankings/Smartphone",
        "/rankings/smartphone/zzprobe",
        "/rankings/smartphone/DOUBAO",
        "/rankings/smartphone/weeks",
        "/rankings/smartphone/weeks/2026-12-15",
        "/rankings/smartphone/weeks/2026-12-7",
        "/rankings/smartphone/weeks/20261214zz",
        "/rankings/smartphone/weeks/2026-11-23",
        "/rankings/smartphone/weeks/2026-11-30",
        "/rankings/smartphone/weeks/2026-11-30/doubao",
        "/rankings/smartphone/weeks/2026-12-07/zzprobe",
        "/rankings/%3Cscript%3Ezzprobe",
    };

    [Theory]
    [MemberData(nameof(MissingPaths))]
    public async Task UnknownMalformedUnpublishedOrWithdrawnAddressesAre404WithoutEcho(string path)
    {
        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path}: {(int)response.StatusCode}");
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("public, max-age=60", response.Headers.CacheControl!.ToString());
        Assert.Contains("<meta name=\"robots\" content=\"noindex\">", html);
        Assert.DoesNotContain("zzprobe", html);
        Assert.DoesNotContain("20261214", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public async Task EditionWithdrawnAfterTheCatalogWasCachedIsAlready404()
    {
        // 目录还列着上一期（最多晚 60 秒），这一期本身已经读不到：页面按这一期 404。
        reader.Editions.Remove((RankingId, Previous));
        using var response = await client.GetAsync("/rankings/smartphone/weeks/2026-12-07");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task WithoutAnyPublishedEditionTheDirectoryAndTheRankingAre404()
    {
        reader.Catalog.Clear();
        reader.Editions.Clear();
        foreach (var path in new[] { "/rankings", "/rankings/smartphone", "/rankings/smartphone/doubao" })
        {
            using var response = await client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, path);
        }
    }

    [Fact]
    public async Task PerIpRateLimitReturns429AndOtherAddressesAreUnaffected()
    {
        for (var i = 0; i < PerIpLimit; i++)
        {
            using var accepted = await SendAsync("/rankings/smartphone", "198.51.100.7");
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        using var limited = await SendAsync("/rankings/smartphone/doubao", "198.51.100.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        using var other = await SendAsync("/rankings/smartphone", "198.51.100.8");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task SitemapOverHttpListsRankingsAndRobotsDoesNotBlockThem()
    {
        using var sitemap = await client.GetAsync("/sitemap.xml");
        Assert.Equal(HttpStatusCode.OK, sitemap.StatusCode);
        Assert.Contains("<loc>http", await sitemap.Content.ReadAsStringAsync());
        Assert.Contains("/rankings/smartphone</loc>", await sitemap.Content.ReadAsStringAsync());
        using var robots = await client.GetAsync("/robots.txt");
        Assert.DoesNotContain("/rankings", await robots.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return await client.SendAsync(request);
    }

    // ---------- 渲染 ----------

    [Fact]
    public void LatestPageHasTheNineSectionsInOrder()
    {
        var html = RenderLatest(null);
        string[] markers =
        [
            "<header class=\"blog-header\">",
            "<h1 class=\"blog-title\">智能手机品牌 AI 提及榜</h1>",
            "不是对产品质量的评价",
            "id=\"ranking-period-title\"",
            "aria-label=\"期数\"",
            "aria-label=\"AI 平台\"",
            "<table class=\"ranking-table\">",
            "提升 AI 曝光</a>",
            "id=\"ranking-method-title\"",
            "id=\"ranking-appeal-title\"",
            "<footer class=\"blog-footer\">",
        ];
        var position = -1;
        foreach (var marker in markers)
        {
            var next = html.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(next > position, $"缺少或顺序不对：{marker}");
            position = next;
        }
        Assert.Contains("<link rel=\"stylesheet\" href=\"/blog.css\">", html);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/rankings.css\">", html);
        Assert.DoesNotContain("style=", html);
        Assert.DoesNotContain("<script src", html);
    }

    [Fact]
    public void MethodSectionCoversEveryRequiredItemAndTheAppealEmail()
    {
        var html = RenderLatest(null);
        var method = html[html.IndexOf("id=\"ranking-method-title\"", StringComparison.Ordinal)..];
        foreach (var expected in new[]
                 {
                     // 第 10 节第 3 条：数据来源与差异、榜单含义
                     "各 AI 平台联网 API 对一组固定问题的回答", "与用户在各平台 App 里看到的回答可能不同",
                     "不代表产品质量、销量或口碑评价",
                     // 问题数、分类与各分类问题数、示例问题
                     "本期共 50 个问题", "分为 3 类", "拍照 20 个", "续航 18 个", "性价比 12 个", "<li>拍照好的手机有哪些？</li>",
                     // 平台清单、各平台合格回答数、合格回答总数
                     "本期统计 6 个平台", "合格回答共 287 条", "豆包 12 条（样本不足，不显示该平台的排名）", "DeepSeek 50 条", "千问 50 条",
                     "元宝 50 条", "智谱清言 75 条", "Kimi 50 条",
                     // 统计周、采集时间、发布时间
                     "统计周：2026-12-14 至 2026-12-20", "采集时间：2026-12-14 02:05（北京时间） 至 2026-12-14 07:30（北京时间）",
                     "发布时间：2026-12-15 10:00（北京时间）",
                     // 各指标的定义
                     "<dt>合格回答</dt>", "<dt>提及</dt>", "<dt>提及次数</dt>", "<dt>提及率</dt>", "<dt>平均提及排名</dt>", "<dt>排名</dt>",
                     "只提到这一个名单内品牌时记第 1 名", "下一名顺延",
                     // 收录标准与「未上榜不代表未被提及」、随机波动
                     "<h3>收录标准</h3>", "未上榜不代表未被 AI 提及", "名次相近的品牌之间的差异可能来自随机波动",
                     // 2026-12-12 审定：独立运营的子品牌单独上榜
                     "独立运营的子品牌单独上榜，与母品牌分别统计",
                     "不接受付费调整排名",
                     // 申诉与更正
                     "申请更正", "移出榜单", "对数据有异议", "<a href=\"mailto:appeal@example.com\">appeal@example.com</a>",
                 })
            Assert.Contains(expected, method);
    }

    [Fact]
    public void TableValuesAreComputedFromNumeratorsAndDenominators()
    {
        var html = RenderLatest(null);
        var table = Regex.Match(html, "<tbody>(.*?)</tbody>").Groups[1].Value;
        var rows = Regex.Matches(table, "<tr>(.*?)</tr>").Select(m => Regex.Matches(m.Groups[1].Value, "<t[dh][^>]*>(.*?)</t[dh]>")
            .Select(cell => cell.Groups[1].Value).ToArray()).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(new[] { "1", "小米", "70.0%", "201", "2.0" }, rows[0]);
        Assert.Equal(new[] { "2", WebUtility.HtmlEncode(HostileName), "34.8%", "100", "1.5" }, rows[1]);
        // 提及次数为 0：提及率 0.0%，平均提及排名「—」。
        Assert.Equal(new[] { "3", "华为", "0.0%", "0", "—" }, rows[2]);
        Assert.Contains("<span class=\"ranking-th-note\">", html);
    }

    [Theory]
    [InlineData(1, 8, "12.5%")]
    [InlineData(1, 16, "6.3%")]
    [InlineData(2, 3, "66.7%")]
    [InlineData(0, 0, "—")]
    public void PercentRoundsToOneDecimal(long numerator, long denominator, string expected)
        => Assert.Equal(expected, PublicRankingPageRenderer.Percent(new PublicRankingRatio(numerator, denominator)));

    [Fact]
    public void InsufficientPlatformPageShowsTheNoticeInsteadOfTheTable()
    {
        var html = RenderLatest("doubao");
        Assert.Contains("<p class=\"ranking-insufficient\">本期该平台样本不足。</p>", html);
        Assert.DoesNotContain("<table", html);
        Assert.DoesNotContain("\"ItemList\"", html);
        // 其他平台照常显示排名表。
        Assert.Contains("<table class=\"ranking-table\">", RenderLatest("kimi"));
    }

    [Fact]
    public void DynamicTextIsHtmlEncodedEverywhere()
    {
        var html = RenderLatest(null);
        Assert.DoesNotContain("<script>alert", html);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt; &amp; &#39;q&#39;", html);
        // JSON-LD 不能提前关闭 script 元素：每个结构化数据块只有自己的一个结束标签。
        var blocks = JsonLd(html);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(blocks.Count, Regex.Matches(html, "</script>").Count);
        var list = blocks.Single(b => b.GetProperty("@type").GetString() == "ItemList");
        Assert.Equal(HostileName, list.GetProperty("itemListElement")[1].GetProperty("name").GetString());
        // 示例问题、分类、榜单名称同样编码。
        var hostile = FakePublishedReader.Standard(examples: ["<b>问题</b>"], category: "<i>分类</i>");
        var other = Render(hostile, Latest, null, true);
        Assert.DoesNotContain("<b>问题</b>", other);
        Assert.DoesNotContain("<i>分类</i>", other);
        Assert.Contains("&lt;b&gt;问题&lt;/b&gt;", other);
    }

    [Fact]
    public void CanonicalLinksPointToTheLatestAddressOrToTheWeekAddress()
    {
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/rankings/smartphone\">", RenderLatest(null));
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/rankings/smartphone/kimi\">", RenderLatest("kimi"));
        var past = Render(reader, Previous, "kimi", false);
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/rankings/smartphone/weeks/2026-12-07/kimi\">", past);
        Assert.Contains("<meta property=\"og:url\" content=\"https://jogeoai.com/rankings/smartphone/weeks/2026-12-07/kimi\">", past);
        Assert.Contains("（2026-12-07 当周）", Regex.Match(past, "<title>(.*?)</title>").Groups[1].Value);

        // 期数切换与平台筛选是普通链接；往期页的平台链接带期号，最新一期的不带。
        Assert.Contains("<a href=\"/rankings/smartphone/weeks/2026-12-07/doubao\">豆包</a>", past);
        Assert.Contains("<a href=\"/rankings/smartphone/kimi\">2026-12-14 当周（最新）</a>", past);
        Assert.Contains("<a href=\"/rankings/smartphone/weeks/2026-12-07/kimi\" aria-current=\"page\">2026-12-07 当周</a>", past);
        var latest = RenderLatest(null);
        Assert.Contains("<a href=\"/rankings/smartphone\" aria-current=\"page\">全部</a>", latest);
        Assert.Contains("<a href=\"/rankings/smartphone/qingyan\">智谱清言</a>", latest);
        Assert.Contains("<a href=\"/rankings/smartphone/weeks/2026-12-07\">2026-12-07 当周</a>", latest);
        Assert.DoesNotContain("<script src", latest);
    }

    [Fact]
    public void TitlesAndDescriptionsAreUniquePerPage()
    {
        var pages = new[]
        {
            RenderLatest(null), RenderLatest("doubao"), RenderLatest("kimi"), Render(reader, Previous, null, false), Render(reader, Previous, "kimi", false),
        };
        var titles = pages.Select(p => Regex.Match(p, "<title>(.*?)</title>").Groups[1].Value).ToArray();
        var descriptions = pages.Select(p => Regex.Match(p, "<meta name=\"description\" content=\"(.*?)\">").Groups[1].Value).ToArray();
        Assert.Equal(titles.Length, titles.Distinct().Count());
        Assert.Equal(descriptions.Length, descriptions.Distinct().Count());
        Assert.All(pages, p => Assert.Contains("<meta property=\"og:title\"", p));
        var dataset = JsonLd(pages[0]).Single(b => b.GetProperty("@type").GetString() == "Dataset");
        Assert.Equal("https://jogeoai.com/rankings/smartphone", dataset.GetProperty("url").GetString());
        Assert.Equal("2026-12-14/2026-12-20", dataset.GetProperty("temporalCoverage").GetString());
    }

    [Fact]
    public void WordingIsNeutral()
    {
        foreach (var html in new[] { RenderLatest(null), RenderLatest("doubao"), PublicRankingPageRenderer.RenderNotFound(Site, Options) })
            foreach (var word in new[] { "最差", "垫底", "不推荐", "推荐", "最佳", "最好", "第一品牌", "领先", "落后", "表现优秀" })
                Assert.DoesNotContain(word, html);
    }

    [Fact]
    public void NavigationAndFooterAreSharedWithTheBlog()
    {
        var blog = BlogPageRenderer.RenderNotFound(Site);
        var ranking = RenderLatest(null);
        static string Between(string html, string start, string end)
        {
            var from = html.IndexOf(start, StringComparison.Ordinal);
            return html[from..(html.IndexOf(end, from, StringComparison.Ordinal) + end.Length)];
        }
        Assert.Equal(Between(blog, "<footer", "</footer>"), Between(ranking, "<footer", "</footer>"));
        // 榜单页面不在「文章」栏目下，导航里的「文章」不带 aria-current，其余与博客相同。
        Assert.Equal(Between(blog, "<a class=\"blog-skip\"", "</header>").Replace(" aria-current=\"page\"", "", StringComparison.Ordinal),
            Between(ranking, "<a class=\"blog-skip\"", "</header>"));
    }

    [Fact]
    public void WithoutAContactEmailTheAppealSectionStillRendersWithoutAMailtoLink()
    {
        var html = PublicRankingPageRenderer.RenderEdition(Site, new PublicRankingOptions(), reader.Catalog[0], reader.Editions[(RankingId, Latest)], null, true);
        Assert.Contains("id=\"ranking-appeal-title\"", html);
        Assert.DoesNotContain("mailto:", html);
    }

    [Fact]
    public void DirectoryPageListsEachRankingWhenThereIsMoreThanOne()
    {
        var second = reader.Catalog[0] with { RankingId = Guid.NewGuid(), Slug = "laptop", Name = "笔记本 <品牌>", Industry = "笔记本" };
        var html = PublicRankingPageRenderer.RenderDirectory(Site, Options, [reader.Catalog[0], second]);
        Assert.Contains("<a href=\"/rankings/smartphone\">智能手机品牌 AI 提及榜</a>", html);
        Assert.Contains("<a href=\"/rankings/laptop\">笔记本 &lt;品牌&gt;</a>", html);
        Assert.Contains("<link rel=\"canonical\" href=\"https://jogeoai.com/rankings\">", html);
    }

    // ---------- sitemap 与 robots ----------

    [Fact]
    public async Task SitemapListsTheDirectoryOnlyWhenThereIsMoreThanOneRanking()
    {
        var two = FakePublishedReader.Standard();
        two.Catalog.Add(two.Catalog[0] with { RankingId = Guid.NewGuid(), Slug = "laptop" });
        var locations = XDocument.Parse(await SitemapAsync(two)).Descendants().Where(e => e.Name.LocalName == "loc").Select(e => e.Value).ToArray();
        Assert.Contains("https://jogeoai.com/rankings", locations);
        Assert.Contains("https://jogeoai.com/rankings/laptop", locations);
    }

    [Fact]
    public async Task SitemapListsPublishedRankingPagesButNotWithdrawnOnes()
    {
        var xml = await SitemapAsync(reader);
        var locations = XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "loc").Select(e => e.Value).ToArray();
        // 只有一张榜单时 /rankings 不是规范地址（规范链接指向 /rankings/smartphone），不列入 sitemap。
        var expected = new List<string> { "https://jogeoai.com/rankings/smartphone" };
        expected.AddRange(PublicRankingDefinition.Platforms.Select(p => $"https://jogeoai.com/rankings/smartphone/{p.Slug}"));
        expected.Add("https://jogeoai.com/rankings/smartphone/weeks/2026-12-07");
        Assert.Equal(expected, locations.Where(l => l.Contains("/rankings", StringComparison.Ordinal)));
        // 已下线的期不在目录里，也就不在 sitemap 里；往期不列平台子页；最新一期只用不带期号的地址。
        Assert.DoesNotContain(locations, l => l.Contains("2026-11-30", StringComparison.Ordinal));
        Assert.DoesNotContain(locations, l => l.EndsWith("/weeks/2026-12-14", StringComparison.Ordinal));
        Assert.Contains("<lastmod>2026-12-15T02:00:00Z</lastmod>", xml);
        Assert.Contains("<loc>https://jogeoai.com/blog/geo-guide</loc>", xml);
    }

    [Fact]
    public async Task SitemapStillServesTheBlogPartWhenRankingsCannotBeRead()
    {
        var failing = FakePublishedReader.Standard();
        failing.Failure = new InvalidOperationException("数据库暂时不可用");
        var xml = await SitemapAsync(failing);
        Assert.Contains("<loc>https://jogeoai.com/blog/geo-guide</loc>", xml);
        Assert.DoesNotContain("/rankings", xml);
        // 没有已发布榜单时，与只有博客的 sitemap 逐字节相同。
        var empty = new FakePublishedReader();
        Assert.Equal(BlogPageRenderer.RenderSitemap(Site, [new BlogSitemapEntry("geo-guide", At("2026-12-02T02:00:00Z"))], []),
            await SitemapAsync(empty));
        Assert.Equal(await SitemapAsync(null), await SitemapAsync(empty));
    }

    [Fact]
    public void RobotsDoesNotDisallowRankings()
        => Assert.DoesNotContain("/rankings", BlogPageRenderer.RenderRobots(Site));

    private static async Task<string> SitemapAsync(IPublicRankingPublishedReader? rankings)
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        proxy.Handlers[nameof(IBlogStore.ListSitemapAsync)] = _ =>
            Task.FromResult<IReadOnlyList<BlogSitemapEntry>>([new BlogSitemapEntry("geo-guide", At("2026-12-02T02:00:00Z"))]);
        proxy.Handlers[nameof(IBlogStore.ListVisibleCategoriesAsync)] = _ => Task.FromResult<IReadOnlyList<BlogVisibleCategory>>([]);
        var controller = new BlogPagesController(store, Microsoft.Extensions.Options.Options.Create(Site), rankings)
            { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var result = Assert.IsType<ContentResult>(await controller.Sitemap(default));
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
        return result.Content!;
    }

    // ---------- 工具 ----------

    private string RenderLatest(string? platform) => Render(reader, Latest, platform, true);

    private static string Render(FakePublishedReader source, DateOnly week, string? platform, bool latest)
        => PublicRankingPageRenderer.RenderEdition(Site, Options, source.Catalog[0], source.Editions[(RankingId, week)],
            platform is null ? null : PublicRankingDefinition.TryGetBySlug(platform), latest);

    private static List<JsonElement> JsonLd(string html) => Regex.Matches(html, "<script type=\"application/ld\\+json\">(.*?)</script>")
        .Select(match => JsonDocument.Parse(match.Groups[1].Value).RootElement.Clone()).ToList();

    internal static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}

/// <summary>公开榜单页面的替身数据源：内存里的目录与各期；可模拟读取失败。</summary>
internal sealed class FakePublishedReader : IPublicRankingPublishedReader
{
    public List<PublicRankingCatalogEntry> Catalog { get; } = [];
    public Dictionary<(Guid RankingId, DateOnly Week), PublicRankingPublishedEdition> Editions { get; } = [];
    public Exception? Failure { get; set; }
    public int Invalidations { get; private set; }

    public Task<IReadOnlyList<PublicRankingCatalogEntry>> ListAsync(CancellationToken cancellationToken = default)
        => Failure is not null ? Task.FromException<IReadOnlyList<PublicRankingCatalogEntry>>(Failure)
            : Task.FromResult<IReadOnlyList<PublicRankingCatalogEntry>>(Catalog.ToArray());

    public Task<PublicRankingPublishedEdition?> GetEditionAsync(Guid rankingId, DateOnly? weekStart, CancellationToken cancellationToken = default)
    {
        if (Failure is not null) return Task.FromException<PublicRankingPublishedEdition?>(Failure);
        var match = Editions.Where(e => e.Key.RankingId == rankingId && (weekStart is null || e.Key.Week == weekStart))
            .OrderByDescending(e => e.Key.Week).Select(e => e.Value).FirstOrDefault();
        return Task.FromResult(match);
    }

    public void Invalidate(Guid rankingId) => Invalidations++;

    /// <summary>
    /// 智能手机榜：最新一期 2026-12-14（豆包样本不足）与上一期 2026-12-07 已发布；2026-11-30 已下线（不在目录、读不到）。
    /// 品牌：小米（201 / 287）、带特殊字符的品牌（100 / 287）、华为（0 次）。
    /// </summary>
    public static FakePublishedReader Standard(IReadOnlyList<string>? examples = null, string category = "拍照")
    {
        var reader = new FakePublishedReader();
        var platforms = PublicRankingDefinition.Platforms.Select(p => p.Slug).ToArray();
        reader.Catalog.Add(new PublicRankingCatalogEntry(PublicRankingPagesTests.RankingId, PublicRankingPagesTests.Slug, "智能手机品牌 AI 提及榜",
            "智能手机", "每周一期，用同一组中立的选购问题询问豆包、DeepSeek、千问、元宝、智谱清言、Kimi 六个平台。", platforms,
            [
                new PublicRankingPublishedWeek(PublicRankingPagesTests.Latest, PublicRankingPagesTests.At("2026-12-15T02:00:00Z")),
                new PublicRankingPublishedWeek(PublicRankingPagesTests.Previous, PublicRankingPagesTests.At("2026-12-08T02:00:00Z")),
            ]));
        foreach (var (week, published) in new[] { (PublicRankingPagesTests.Latest, "2026-12-15T02:00:00Z"), (PublicRankingPagesTests.Previous, "2026-12-08T02:00:00Z") })
            reader.Editions[(PublicRankingPagesTests.RankingId, week)] = new PublicRankingPublishedEdition(Guid.NewGuid(), week,
                PublicRankingPagesTests.At(published), Result(week, examples ?? ["拍照好的手机有哪些？"], category));
        return reader;
    }

    internal static PublicRankingResult Result(DateOnly week, IReadOnlyList<string> examples, string category)
    {
        PublicRankingScope Scope(string? platform, long eligible, bool insufficient) => new(platform, eligible, insufficient,
        [
            new PublicRankingRow(PublicRankingPagesTests.BrandA, 1, 201, new PublicRankingRatio(201, 287), new PublicRankingAverage(402, 201)),
            new PublicRankingRow(PublicRankingPagesTests.BrandB, 2, 100, new PublicRankingRatio(100, 287), new PublicRankingAverage(150, 100)),
            new PublicRankingRow(PublicRankingPagesTests.BrandC, 3, 0, new PublicRankingRatio(0, 287), new PublicRankingAverage(0, 0)),
        ]);
        var eligible = new Dictionary<string, long> { ["doubao"] = 12, ["deepseek"] = 50, ["qwen"] = 50, ["yuanbao"] = 50, ["qingyan"] = 75, ["kimi"] = 50 };
        var scopes = new List<PublicRankingScope> { Scope(null, 287, false) };
        scopes.AddRange(PublicRankingDefinition.Platforms.Select(p => Scope(p.Slug, eligible[p.Slug], eligible[p.Slug] < 30)));
        var start = week.ToDateTime(new TimeOnly(2, 5), DateTimeKind.Unspecified);
        return new PublicRankingResult(PublicRankingDefinition.CalcVersion, MentionMatcher.Version, week,
            new DateTimeOffset(start, TimeSpan.FromHours(8)).ToUniversalTime(),
            new DateTimeOffset(start.AddHours(5).AddMinutes(25), TimeSpan.FromHours(8)).ToUniversalTime(), 50,
            [new PublicRankingCategoryCount(category, 20), new PublicRankingCategoryCount("续航", 18), new PublicRankingCategoryCount("性价比", 12)],
            examples,
            [
                new PublicRankingResultBrand(PublicRankingPagesTests.BrandA, "小米", ["小米", "xiaomi"]),
                new PublicRankingResultBrand(PublicRankingPagesTests.BrandB, PublicRankingPagesTests.HostileName, ["x"]),
                new PublicRankingResultBrand(PublicRankingPagesTests.BrandC, "华为", ["华为"]),
            ],
            ["王者荣耀"], scopes);
    }
}
