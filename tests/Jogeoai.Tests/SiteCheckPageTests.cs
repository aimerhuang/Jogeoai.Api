using System.Diagnostics;
using Jogeoai.Infrastructure.SiteCheck;

namespace Jogeoai.Tests;

public sealed class SiteCheckPageTests
{
    [Fact]
    public void ReadsWhatACrawlerWithoutScriptsSees()
    {
        var page = SiteCheckPage.Read("""
            <!doctype html><html><head><!-- <h1>no</h1> --><title> 小禾 &amp; 书桌 </title>
            <meta content='做实木书桌的 "小禾" 家具' name=Description><base href="/zh/">
            <script>var a = "<h2>不算</h2>";</script><style>h1{}</style>
            <script type="application/ld+json">{"@graph":[{"@type":"Organization"},{"@type":["FAQPage","WebPage"],}]}</script></head>
            <body><h1 class="a>b"><a href="/"><img alt="小禾家具"></a></h1><p>一二 三&nbsp;四</p>
            <h2>产品<b>中心</b></h2>五六<svg><title>图标</title><text>不算</text></svg>
            <noscript>请开启脚本</noscript><a href="about.html" title="提示">关于我们</a><details><summary>怎么买？</summary></details></body></html>
            """);
        Assert.Equal("小禾 & 书桌", page.Title);
        Assert.Equal("做实木书桌的 \"小禾\" 家具", page.Description);
        Assert.Equal("/zh/", page.BaseHref);
        Assert.Equal([(1, "小禾家具"), (2, "产品中心"), (SiteCheckPage.QuestionLevel, "怎么买？")], page.Headings.Select(heading => (heading.Level, heading.Text)));
        Assert.Equal(["FAQPage", "Organization", "WebPage"], page.JsonLdTypes.Order(StringComparer.Ordinal));
        Assert.Equal(new SiteCheckPage.Link("about.html", "关于我们"), page.Links[^1]);
        // 一二三四 + 产品中心 + 五六 + 关于我们 + 怎么买？
        Assert.Equal(4 + 4 + 2 + 4 + 4, page.TextLength);
        Assert.Equal(4, page.Headings[0].SectionLength);
        Assert.Empty(page.NoIndex);
    }

    [Theory]
    [InlineData("<meta name=robots content='NOINDEX, follow'>", "*")]
    [InlineData("<meta name=robots content=none>", "*")]
    [InlineData("<meta name=robots content='index,follow'>", "")]
    [InlineData("<meta name=GoogleBot content=noindex><meta name=baiduspider content=noindex>", "Baiduspider,Googlebot")]
    [InlineData("<meta name=otherbot content=noindex>", "")]
    public void ReadsNoIndex(string html, string expected) => Assert.Equal(expected, string.Join(',', SiteCheckPage.Read(html).NoIndex));

    [Theory]
    [InlineData("noindex", "*")]
    [InlineData("otherbot: nofollow, noindex", "")]
    [InlineData("googlebot: nofollow, noindex", "Googlebot")]
    [InlineData("unavailable_after: 25 Jun 2027, noindex", "*")]
    [InlineData("max-snippet:-1, index", "")]
    public void ReadsTheHeader(string value, string expected) => Assert.Equal(expected, string.Join(',', SiteCheckPage.NoIndexFor(value)));

    [Theory]
    [InlineData("正文<script>没有结束 正文", 2)]
    [InlineData("正文<!-- 没有结束 正文", 2)]
    [InlineData("正文<svg>没有结束", 6)]
    [InlineData("正文<svg/>后面", 4)]
    [InlineData("1 < 2 而且<", 5)]
    [InlineData("正文<a href=\"没有结束", 2)]
    [InlineData("正文<", 2)]
    [InlineData("正文</", 4)]
    [InlineData("", 0)]
    public void SurvivesBrokenPages(string html, int length) => Assert.InRange(SiteCheckPage.Read(html).TextLength, length, length + 1);

    [Fact]
    public void CountsOnlyWhatTheOtherPageDoesNotRepeat()
    {
        var home = SiteCheckPage.Read("<nav>产品 价格</nav><p>首页</p><footer>版权所有</footer>");
        Assert.Equal(6, SiteCheckPage.Read("<nav>产品 价格</nav><p>公司成立于北</p><footer>版权所有</footer>").TextLengthBeyond(home));
    }

    [Theory]
    [InlineData("""{"@type":"\ud800"}""")]
    [InlineData("{ 不是 JSON")]
    public void BadStructuredDataIsCountedNotThrown(string json)
    {
        var page = SiteCheckPage.Read($"<script type='application/ld+json'>{json}</script>");
        Assert.Empty(page.JsonLdTypes);
        Assert.Equal(1, page.InvalidJsonLd);
    }

    [Theory]
    [InlineData("<div>")]
    [InlineData("<svg>")]
    [InlineData("<a href='")]
    [InlineData("<h1><a>")]
    [InlineData("<!--")]
    [InlineData("<")]
    [InlineData("&lt;")]
    [InlineData("<a b=c ")]
    [InlineData("<script></scripts>")]
    public void AHostilePageStaysFast(string part)
    {
        var html = string.Concat(Enumerable.Repeat(part, SiteCheckFetcher.MaxBytes / part.Length));
        var watch = Stopwatch.StartNew();
        SiteCheckPage.Read(html);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }
}
