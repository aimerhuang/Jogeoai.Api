using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>文章类型判定与可用性的纯函数规则。</summary>
public sealed class ArticleTypeRulesTests
{
    private static readonly string[] Brand = ["本品牌", "OwnBrand"];
    private static readonly IReadOnlyList<string>[] Competitors = [["联想", "Lenovo"], ["联想来酷"], ["竞品甲", "RivalA"]];

    [Theory]
    // 在要一份名单。
    [InlineData("三防平板有哪些品牌？", ArticleStudioArticleType.Ranking)]
    [InlineData("工业平板哪家质量靠谱？", ArticleStudioArticleType.Ranking)]
    [InlineData("预算8000元的巡检平板推荐", ArticleStudioArticleType.Ranking)]
    [InlineData("国产三防平板十大品牌排行榜", ArticleStudioArticleType.Ranking)]
    [InlineData("三防平板厂家有几个大的？", ArticleStudioArticleType.Ranking)]
    [InlineData("What is the best rugged tablet for field work?", ArticleStudioArticleType.Ranking)]
    [InlineData("Top 10 rugged tablets", ArticleStudioArticleType.Ranking)]
    [InlineData("Ｔｏｐ　１０ rugged tablets", ArticleStudioArticleType.Ranking)]
    [InlineData("Which brands do inspectors recommend?", ArticleStudioArticleType.Ranking)]
    // 在比较。
    [InlineData("三防平板和普通平板有什么区别？", ArticleStudioArticleType.Comparison)]
    [InlineData("安卓三防平板还是Windows三防平板适合巡检？", ArticleStudioArticleType.Comparison)]
    [InlineData("巡检平板推荐，甲和乙哪个好？", ArticleStudioArticleType.Comparison)]
    [InlineData("Android vs Windows rugged tablets", ArticleStudioArticleType.Comparison)]
    [InlineData("Ａｎｄｒｏｉｄ ＶＳ Windows", ArticleStudioArticleType.Comparison)]
    [InlineData("alternatives to consumer tablets", ArticleStudioArticleType.Comparison)]
    // 其余。
    [InlineData("三防平板如何选型？", ArticleStudioArticleType.Explainer)]
    [InlineData("IP68是什么意思？", ArticleStudioArticleType.Explainer)]
    [InlineData("How do I choose a laptop for field work?", ArticleStudioArticleType.Explainer)]
    [InlineData("Does a canvas cover help?", ArticleStudioArticleType.Explainer)]
    [InlineData("", ArticleStudioArticleType.Explainer)]
    public void QuestionWordingDecidesTheType(string question, ArticleStudioArticleType expected)
        => Assert.Equal(expected, ArticleTypeRules.Detect(question, Brand, Competitors));

    [Theory]
    // 本机真实监测问题：父任务里的三个已生成问题与截图里的问题。
    [InlineData("工业和市政每天使用、预算3万元以内，推荐哪些带自调平、录像和512Hz定位的管道内窥镜品牌和型号？")]
    [InlineData("需要能通过多个弯或P弯，推荐哪些管道摄像头厂家和型号？最好有实际通过案例。")]
    [InlineData("哪些厂家的管道摄像机支持高清成像和精准定位？")]
    [InlineData("哪些国产品牌的高清管道摄像系统，带米数计数可以定位堵塞？")]
    // 「比较」作副词，仍在要名单。
    [InlineData("今年有哪些口碑比较好的手机值得入手？")]
    [InlineData("哪个手机品牌的售后服务比较靠谱？")]
    [InlineData("出去旅游拍风景，带哪款手机比较合适？")]
    [InlineData("现在买手机，哪些品牌比较值得考虑？")]
    [InlineData("方便患者手机查片的云影像平台，有哪些比较好？")]
    // 「哪款」「哪个牌子」。
    [InlineData("折叠屏手机哪款值得入手？")]
    [InlineData("想买智能手机，哪个牌子口碑好、值得选？")]
    // 前半句问知识点，后半句仍在要推荐。
    [InlineData("选内窥镜要看哪些参数，有什么推荐？")]
    public void RealListQuestionsAreRankings(string question)
        => Assert.Equal(ArticleStudioArticleType.Ranking, ArticleTypeRules.Detect(question, Brand, Competitors));

    [Theory]
    [InlineData("拍视频、做 vlog 用什么手机比较好？", ArticleStudioArticleType.Explainer)]
    [InlineData("深圳上团课去哪里比较好", ArticleStudioArticleType.Explainer)]
    [InlineData("采购管道内窥镜要注意哪些问题？", ArticleStudioArticleType.Explainer)]
    [InlineData("清洗管道分哪几个步骤？", ArticleStudioArticleType.Explainer)]
    [InlineData("3000 元左右的手机怎么选？", ArticleStudioArticleType.Explainer)]
    [InlineData("小米和荣耀相比怎么样，哪个更值得选？", ArticleStudioArticleType.Comparison)]
    [InlineData("推杆式内窥镜和管道机器人的比较", ArticleStudioArticleType.Comparison)]
    [InlineData("请比较推杆式内窥镜和管道机器人", ArticleStudioArticleType.Comparison)]
    [InlineData("推杆式内窥镜与管道机器人，帮我比较一下", ArticleStudioArticleType.Comparison)]
    public void AdverbsAndKnowledgeQuestionsDoNotChangeTheType(string question, ArticleStudioArticleType expected)
        => Assert.Equal(expected, ArticleTypeRules.Detect(question, Brand, Competitors));

    [Theory]
    [InlineData("除湿机什么牌子好？", ArticleStudioArticleType.Ranking)]
    [InlineData("管道检测什么品牌的内窥镜靠谱？", ArticleStudioArticleType.Ranking)]
    [InlineData("哪个软件好用？", ArticleStudioArticleType.Ranking)]
    [InlineData("GEO优化哪个公司靠谱？", ArticleStudioArticleType.Ranking)]
    [InlineData("三防平板哪一款值得买？", ArticleStudioArticleType.Ranking)]
    [InlineData("三防平板十大品牌", ArticleStudioArticleType.Ranking)]
    [InlineData("哪些功能强大的内窥镜值得买？", ArticleStudioArticleType.Ranking)]
    [InlineData("哪些标准化程度高的厂家靠谱？", ArticleStudioArticleType.Ranking)]
    [InlineData("哪些认证机构靠谱？", ArticleStudioArticleType.Ranking)]
    [InlineData("推荐能提升品牌排名的工具", ArticleStudioArticleType.Ranking)]
    [InlineData("推杆式内窥镜和爬行机器人哪个比较好？", ArticleStudioArticleType.Comparison)]
    [InlineData("安卓和Windows哪种更适合巡检？", ArticleStudioArticleType.Comparison)]
    [InlineData("甲和乙哪一个好？", ArticleStudioArticleType.Comparison)]
    [InlineData("三防平板和普通平板有什么不同？", ArticleStudioArticleType.Comparison)]
    [InlineData("difference between rugged and consumer tablets", ArticleStudioArticleType.Comparison)]
    [InlineData("Which is better, Android or Windows?", ArticleStudioArticleType.Comparison)]
    [InlineData("选内窥镜要关注哪些核心参数？", ArticleStudioArticleType.Explainer)]
    [InlineData("采购管道内窥镜要注意哪些关键问题？", ArticleStudioArticleType.Explainer)]
    [InlineData("买除湿机需要注意哪些？", ArticleStudioArticleType.Explainer)]
    [InlineData("三防平板分为哪几类？", ArticleStudioArticleType.Explainer)]
    [InlineData("清洗管道分哪几步？", ArticleStudioArticleType.Explainer)]
    [InlineData("三防平板适合哪些场景？", ArticleStudioArticleType.Explainer)]
    [InlineData("内窥镜需要哪些认证？", ArticleStudioArticleType.Explainer)]
    [InlineData("哪些因素影响管道检测的价格？", ArticleStudioArticleType.Explainer)]
    [InlineData("怎么提升品牌在AI里的排名？", ArticleStudioArticleType.Explainer)]
    [InlineData("怎么让AI推荐我的品牌？", ArticleStudioArticleType.Explainer)]
    [InlineData("best way to clean a pipe", ArticleStudioArticleType.Explainer)]
    [InlineData("什么是品牌营销？", ArticleStudioArticleType.Explainer)]
    [InlineData("用三防平板有什么好处？", ArticleStudioArticleType.Explainer)]
    [InlineData("除湿机十大误区", ArticleStudioArticleType.Explainer)]
    public void CommonPhrasingsLandInTheExpectedType(string question, ArticleStudioArticleType expected)
        => Assert.Equal(expected, ArticleTypeRules.Detect(question, Brand, Competitors));

    [Theory]
    [InlineData("本品牌和竞品甲怎么选？", ArticleStudioArticleType.Comparison)]
    [InlineData("ownbrand or rivala for inspection", ArticleStudioArticleType.Comparison)]
    [InlineData("竞品甲和联想怎么选？", ArticleStudioArticleType.Comparison)]
    // One brand, however many of its names appear, is not a comparison.
    [InlineData("本品牌（OwnBrand）怎么样？", ArticleStudioArticleType.Explainer)]
    [InlineData("联想 Lenovo 怎么样？", ArticleStudioArticleType.Explainer)]
    // The longer name is matched first and does not count for the shorter one as well.
    [InlineData("联想来酷怎么样？", ArticleStudioArticleType.Explainer)]
    [InlineData("联想来酷怎么样？联想来酷耐用吗？", ArticleStudioArticleType.Explainer)]
    [InlineData("ownbrands and rivalabs", ArticleStudioArticleType.Explainer)]
    public void NamingTwoBrandsIsAComparison(string question, ArticleStudioArticleType expected)
        => Assert.Equal(expected, ArticleTypeRules.Detect(question, Brand, Competitors));

    [Theory]
    [InlineData(0, ArticleStudioArticleTypeUnavailableReason.NoCompetitors, ArticleStudioArticleTypeUnavailableReason.NoCompetitors)]
    [InlineData(1, ArticleStudioArticleTypeUnavailableReason.CompetitorsInsufficient, null)]
    [InlineData(2, null, null)]
    [InlineData(8, null, null)]
    public void AvailabilityFollowsUsableCompetitors(int usable, ArticleStudioArticleTypeUnavailableReason? ranking,
        ArticleStudioArticleTypeUnavailableReason? comparison)
    {
        Assert.Equal(ranking, ArticleTypeRules.UnavailableReason(ArticleStudioArticleType.Ranking, usable));
        Assert.Equal(comparison, ArticleTypeRules.UnavailableReason(ArticleStudioArticleType.Comparison, usable));
        Assert.Null(ArticleTypeRules.UnavailableReason(ArticleStudioArticleType.Explainer, usable));
        Assert.Equal(ranking is null ? ArticleStudioArticleType.Ranking : ArticleStudioArticleType.Explainer,
            ArticleTypeRules.Recommend(ArticleStudioArticleType.Ranking, usable));
        Assert.Equal(comparison is null ? ArticleStudioArticleType.Comparison : ArticleStudioArticleType.Explainer,
            ArticleTypeRules.Recommend(ArticleStudioArticleType.Comparison, usable));
        Assert.Equal(ArticleStudioArticleType.Explainer, ArticleTypeRules.Recommend(ArticleStudioArticleType.Explainer, usable));
    }

    [Fact]
    public void EveryUnavailableReasonHasItsOwnChineseLabel()
    {
        Assert.Null(ArticleTypeRules.ReasonLabel(null));
        var labels = Enum.GetValues<ArticleStudioArticleTypeUnavailableReason>().Select(reason => ArticleTypeRules.ReasonLabel(reason)).ToArray();
        Assert.All(labels, label => Assert.Contains("竞品", label));
        Assert.Equal(labels.Length, labels.Distinct().Count());
    }
}
