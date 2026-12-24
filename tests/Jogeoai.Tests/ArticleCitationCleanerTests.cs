using System.Diagnostics;
using System.Text.RegularExpressions;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

public sealed class ArticleCitationCleanerTests
{
    [Theory]
    [InlineData("还应结合现场复核。[S1]", "还应结合现场复核。")]
    [InlineData("对应探头停留位置。 [S1][S3]", "对应探头停留位置。")]
    [InlineData("续航 4 小时 [S1, S3]，防水 IP68【S2】。", "续航 4 小时，防水 IP68。")]
    [InlineData("续航 4 小时[1][2]，防水 IP68<sup>[3]</sup>。", "续航 4 小时，防水 IP68。")]
    [InlineData("续航 4 小时[^1]。\n\n[^1]: 厂商页面", "续航 4 小时。")]
    [InlineData("续航 4 小时[[1]](https://a.example/p)。", "续航 4 小时。")]
    [InlineData("参考[厂商参数](https://a.example/p)后再定。", "参考厂商参数后再定。")]
    [InlineData("它有 4 小时续航（来源：[产品页](https://a.example/p)）。", "它有 4 小时续航。")]
    [InlineData("它有 4 小时续航（[S1]、[S2]）。", "它有 4 小时续航。")]
    [InlineData("参数以官方为准，详见 https://a.example/p。", "参数以官方为准。")]
    [InlineData("先看参数。\n\n来源：[产品页](https://a.example/p)", "先看参数。")]
    [InlineData("先看参数。\n\n- 产品页：https://a.example/p\n- 再看报价", "先看参数。\n\n- 再看报价")]
    [InlineData("看图。\n\n![外站图](https://a.example/p.png)\n\n完。", "看图。\n\n完。")]
    [InlineData("The battery lasts 4 hours [1] and is sealed [S2].", "The battery lasts 4 hours and is sealed.")]
    public void MarkersAndWebLinksLeaveOnlyTheText(string body, string expected)
        => Assert.Equal(expected, ArticleCitationCleaner.Clean(body));

    [Theory]
    [InlineData("## 参考来源\n\n- [S1] [选型指南](https://a.example/p)，2026 年 9 月 18 日；厂商说明。\n- [S2] 只有文字的来源")]
    [InlineData("---\n\n### 六、参考资料（2026 年核验）\n\n1. [产品页](https://a.example/p)\n\n资料说明：来自厂商。")]
    [InlineData("**参考来源：**\n\n[1] 甲：[产品页](https://a.example/p)\n\n[2] 乙：目录")]
    [InlineData("## Sources\n\n1. Maker, product page")]
    public void TheListOfSourcesIsRemoved(string section)
    {
        Assert.Equal("## 常见问题\n\n结论。", ArticleCitationCleaner.Clean("## 常见问题\n\n结论。\n\n" + section));
        Assert.Equal("## 常见问题\n\n结论。\n\n## 下一步\n\n联系厂家。",
            ArticleCitationCleaner.Clean("## 常见问题\n\n结论。\n\n" + section.Replace("---\n\n", "").Replace("###", "##") + "\n\n## 下一步\n\n联系厂家。"));
    }

    [Fact]
    public void AColumnThatOnlyHoldsSourcesIsRemoved()
    {
        const string body = """
            | 品牌与主体全称 | 厂商资料入口 | 定价口径 | 依据 |
            |---|:---:|---|---|
            | 优联科技 | [选型指南](https://a.example/p)、[目录](https://a.example/q) | 引用页未列价 [S1] | [S1] |
            | 中仪 \| 武汉 | https://b.example/ | 询价 | [S2][S3] |
            """;
        Assert.Equal("""
            | 品牌与主体全称 | 定价口径 |
            |---|---|
            | 优联科技 | 引用页未列价 |
            | 中仪 \| 武汉 | 询价 |
            """, ArticleCitationCleaner.Clean(body));
    }

    [Fact]
    public void LinkedProductNamesStayInTheTable()
        => Assert.Equal("| 品牌 | 型号 |\n|---|---|\n| 优联 | 3188DH |",
            ArticleCitationCleaner.Clean("| 品牌 | 型号 |\n|---|---|\n| 优联 | [3188DH](https://a.example/p) |"));

    [Theory]
    [InlineData("## 怎样核对资料来源\n\n先看主体，再看日期。\r\n")]
    [InlineData("量程取 [10, 50]，型号 S1，2024 年数据 [2024]。")]
    [InlineData("[1] 先确认管径\n[2] 再确认长度")]
    [InlineData("见[下一节](#next)，或[写信](mailto:a@b.example)。\n\n![图](/api/v1/content/images/1)")]
    [InlineData("- [ ] 核对报价\n- [x] 核对主体\n\n\n\n参考来源要自己核对。")]
    public void TextWithoutCitationsIsReturnedAsItIs(string body) => Assert.Equal(body, ArticleCitationCleaner.Clean(body));

    [Fact]
    public void LongRepetitiveTextFinishesOrTimesOut()
    {
        var watch = Stopwatch.StartNew();
        foreach (var unit in new[] { "[", "[S1", "（来源", "（来源：[S1]", "| [S1] ", " , [1]", "<sup>[1]", "https://a.example/", "[a](https://a.example/", "见 ", "\n" })
            Assert.True(Record.Exception(() => ArticleCitationCleaner.Clean(string.Concat(Enumerable.Repeat(unit, 100_000 / unit.Length)))) is null or RegexMatchTimeoutException);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), watch.Elapsed.ToString());
    }
}
