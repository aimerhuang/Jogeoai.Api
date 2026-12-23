using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>文章创作里与品牌有关的文字判断；品牌名均为合成。</summary>
public sealed class ArticleBrandContentTests
{
    [Theory]
    [InlineData("管道检测怎么选 - 合成品牌 - 资讯平台", "正文", true)]
    [InlineData("选型指南_合成品牌|平台", "正文", true)]
    [InlineData("选型指南", "作者：合成品牌 发布于平台", true)]
    [InlineData("选型指南", "来源: SynBrand", true)]
    [InlineData("选型指南", "合成品牌 · 2026-05-01 阅读 20", true)]
    [InlineData("选型指南", "欢迎关注@合成品牌 了解更多", true)]
    [InlineData("合成品牌设备评测 - 资讯平台", "文中提到合成品牌，合成品牌成立于2001年。", false)]
    [InlineData("选型指南", "联系邮箱 info@synbrand.com，数据来源：合成品牌", false)]
    [InlineData("选型指南", "作者：合成品牌研究者", false)]
    public void OnlyPagesWrittenByTheBrandCountAsItsOwn(string title, string content, bool expected)
        => Assert.Equal(expected, ArticleBrandContent.IsAuthoredBy(title, content, ["合成品牌", "SynBrand"]));

    [Theory]
    [InlineData("ＢＩＮＧ 设备怎么选", true)]
    [InlineData("用bing设备", true)]
    [InlineData("Bingo 怎么选", false)]
    [InlineData("Bingo 和 Bing 怎么选", true)]
    [InlineData("丙牌怎么样", true)]
    [InlineData("甲怎么样", false)]
    public void ANameCountsAtWordBordersWhateverItsWidthOrCase(string text, bool expected)
        // A name of one character is too short to mean anything.
        => Assert.Equal(expected, ArticleBrandContent.Mentions(ArticleBrandContent.Fold(text), ["丙牌", "Bing", "甲"]));

    [Fact]
    public void ATextThatEndsInHalfAnEmojiIsStillRead()
    {
        // A page cut at the length limit can end like this.
        Assert.Equal("线缆 20 米\uFFFD", ArticleBrandContent.Fold("线缆 20 米" + "😀"[..1]));
        Assert.Equal("线缆 20 米 \uFFFD", ArticleBrandContent.Fold("线缆 20 米 \uFFFE"));
    }

    [Theory]
    [InlineData("www.a.example", true)]
    [InlineData("shop.A.example", true)]
    [InlineData("nota.example", false)]
    [InlineData("", false)]
    public void ASubdomainBelongsToItsDomain(string host, bool expected)
        => Assert.Equal(expected, ArticleBrandContent.MatchesDomain(host, ["", "www.a.example"]));
}
