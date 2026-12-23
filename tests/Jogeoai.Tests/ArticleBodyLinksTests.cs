using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>从正文和搜索摘要里找出网址，供来源列表与网页排序使用。</summary>
public sealed class ArticleBodyLinksTests
{
    private const string Page = "https://a.example/p";

    [Theory]
    [InlineData("见[官方参数页](https://a.example/p)。", Page)]
    [InlineData("见[参数](https://a.example/x_(y) \"标题\")，再看。", "https://a.example/x_(y)")]
    [InlineData("![外观图](https://a.example/p)说明", Page)]
    [InlineData("[![图](https://a.example/1.png)](https://a.example/p)后文", "https://a.example/1.png " + Page)]
    [InlineData("<a href=\"https://a.example/p\">产品页</a>显示", Page)]
    // The text of a link may be an address too.
    [InlineData("[https://b.example/q](https://a.example/p)", Page + " https://b.example/q")]
    // Bare URLs next to Chinese text and punctuation.
    [InlineData("续航10小时（来源：https://a.example/p）。", Page)]
    [InlineData("访问https://a.example/p，查看参数。", Page)]
    [InlineData("资料https://a.example/p显示续航10小时", Page)]
    [InlineData("见 www.a.example/p、说明书。", "https://www.a.example/p")]
    [InlineData("资料<https://a.example/p>显示", Page)]
    [InlineData("**https://a.example/p**", Page)]
    [InlineData("- 甲\n- https://a.example/p\n- 乙", Page)]
    [InlineData("| 甲 | https://a.example/p |https://b.example/q|", Page + " https://b.example/q")]
    // Reference definitions and footnotes.
    [InlineData("续航10小时[1]。\n\n[1]: https://a.example/p", Page)]
    [InlineData("见[参数页][spec]。\n\n[spec]: //a.example/p \"标题\"\n后文", Page)]
    [InlineData("续航10小时[^1]。\n\n[^1]: 官网 https://a.example/p", Page)]
    [InlineData("甲(https://a.example/p?x=1&amp;y=2). 乙 https://b.example/w_(1), 丙 www.c.example/z!",
        "https://a.example/p?x=1&y=2 https://b.example/w_(1) https://www.c.example/z")]
    public void EveryAddressIsFoundOnceWithoutThePunctuationAroundIt(string body, string expected)
        => Assert.Equal(expected.Split(' '), ArticleBodyLinks.Find(body));

    [Theory]
    [InlineData("| 品牌 | 续航 |\n| --- | --- |\n| 甲 | 10小时 |\n\n1. 第一步")]
    [InlineData("[甲](见2.5节)，[乙](v1.2)，数组a[0]，范围(3-5)。")]
    [InlineData("见[官网](example.com/path)和[章节](#怎么选)。")]
    [InlineData("[点我](javascript:alert(1))，邮箱 info@www.a.example")]
    [InlineData("")]
    public void TextWithoutACompleteAddressGivesNothing(string body) => Assert.Empty(ArticleBodyLinks.Find(body));

    [Fact]
    public void LongHostileInputFinishesWithinTheMatchTimeout()
    {
        foreach (var unit in new[] { "[", "![", "[a](", "(https://", "<a ", "[1]: ", "  " })
            Assert.Null(Record.Exception(() => ArticleBodyLinks.Find(string.Concat(Enumerable.Repeat(unit, 20_000)))));
    }
}
