using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>
/// 文章类型判定与可用性的纯函数规则，不调用模型、不访问数据库。
/// 关键词表集中在本文件，按真实问题增补时只改这里和对应单测。
/// </summary>
public static class ArticleTypeRules
{
    /// <summary>榜单型至少需要的可用竞品数。</summary>
    public const int RankingMinCompetitors = 2;

    /// <summary>对比型至少需要的可用竞品数。</summary>
    public const int ComparisonMinCompetitors = 1;

    private static readonly string[] ComparisonTerms =
        ["对比", "区别", "差异", "哪个好", "哪个更", "哪个最好", "哪个比较", "哪种好", "哪种更", "哪种最好", "哪种比较",
            "还是", "相比", "替代", "有什么不同", "有何不同", "不同点"];

    // 「比较」多数时候是副词（比较好、比较靠谱），只有作动词或名词时才算在比较：位于句首、句末，或前后接下面的词。
    private const string CompareTerm = "比较";
    private static readonly string[] CompareLeads = ["请", "帮我", "帮忙", "横向", "同类", "参数", "性能", "价格", "优缺点", "优劣", "做个", "做一个", "做一下", "的"];
    private static readonly string[] CompareTails = ["一下", "下", "分析", "评测", "结果", "表"];

    private static readonly Word[] ComparisonWords =
        [new("vs"), new("versus"), new("compar", true), new("alternative", true), new("difference", true), new("which is better")];

    private static readonly string[] RankingTerms =
        ["哪些", "哪家", "哪几", "哪款", "推荐", "排行", "排名", "榜", "前十", "厂家有",
            "十大品牌", "十大厂家", "什么牌子", "什么品牌好", "什么品牌的", "什么品牌比较"];

    // 「哪个」与这些词相隔不超过 6 个字时在问品牌，例如「哪个手机品牌」「哪个牌子」「哪个软件」。
    private static readonly string[] BrandNouns =
        ["品牌", "牌子", "厂家", "厂商", "公司", "平台", "软件", "工具", "供应商", "服务商", "机构", "型号"];
    private const int BrandNounMaxGap = 6;

    // 「哪些 / 哪几个」后面是这些词时问的是知识点，不是名单，例如「要注意哪些问题」「看哪些核心参数」。
    // 名词后面另接产品或机构（哪些功能强大的内窥镜、哪些认证机构）时仍在要名单。
    private static readonly Regex KnowledgeList = Create(
        "哪(?:些|几[个种点项]?)(?:核心|关键|主要|重要|常见|具体|基本|技术|性能)*"
        + "(?:问题|因素|参数|指标|步骤|方法|原因|事项|作用|优势|标准|功能|误区|坑|类型|种类|方面|条件|要求|细节"
        + "|场景|行业|好处|优点|缺点|特点|资质|认证|证书|技巧|风险|费用|流程|内容|材料|用途)"
        + "(?!管理|机构|公司|厂家|厂商|服务|软件|平台|工具|品牌|供应|营销|评估|系统)"
        + "(?!(?:化|强大|齐全|全面|完善|丰富|好|多|少|高)[^,。?!\\s]{0,4}的)"
        + "|哪几[类步]|(?:注意|关注|考虑|留意|了解)哪些(?=[,。?!\\s]|\\z)");

    // 含有「排名」「推荐」「best」「top」但不是在要名单的说法。
    private static readonly Regex NotAList = Create(
        "(?:提升|提高|优化|影响)[^,。?!]{0,12}(?:排名|排行|推荐)|让[^,。?!]{0,8}推荐|榜样"
        + "|(?<![a-z])(?:best (?:way|practice|time|method)|top up)");

    private static readonly Word[] RankingWords =
        [new("best"), new("top"), new("which brand", true), new("recommend", true)];

    /// <summary>
    /// 按问题文字判定文章类型，先命中先用：对比词或点到两个以上品牌→对比型；在要一份名单→榜单型；其余→科普选购型。
    /// </summary>
    /// <param name="question">监测问题正文。</param>
    /// <param name="brandNames">自家品牌的名称与别名。</param>
    /// <param name="competitorNames">每个已配置竞品的名称与别名；同一竞品的多个叫法只算一个品牌。</param>
    public static ArticleStudioArticleType Detect(string question, IReadOnlyList<string> brandNames,
        IReadOnlyList<IReadOnlyList<string>> competitorNames)
    {
        // 「哪一款」「哪一家」「哪一个」与「哪款」「哪家」「哪个」同义。
        var text = Fold(question).Replace("哪一", "哪", StringComparison.Ordinal);
        if (ComparisonTerms.Any(term => text.Contains(term, StringComparison.Ordinal))
            || AsksToCompare(text)
            || ComparisonWords.Any(word => ContainsWord(text, word.Text, word.Prefix))
            || CountNamedBrands(text, brandNames, competitorNames) >= 2)
            return ArticleStudioArticleType.Comparison;
        // 只抹掉不是在要名单的说法，同一句里另有「推荐」等词时仍算在要名单。
        var listText = NotAList.Replace(KnowledgeList.Replace(text, " "), " ");
        return RankingTerms.Any(term => listText.Contains(term, StringComparison.Ordinal))
            || AsksWhichBrand(listText)
            || RankingWords.Any(word => ContainsWord(listText, word.Text, word.Prefix))
                ? ArticleStudioArticleType.Ranking
                : ArticleStudioArticleType.Explainer;
    }

    /// <summary>判断某种类型能否使用。</summary>
    /// <param name="type">文章类型。</param>
    /// <param name="usableCompetitorCount">可用竞品数（已配置且近 7 天有提及，最多 8 个）。</param>
    public static ArticleStudioArticleTypeUnavailableReason? UnavailableReason(ArticleStudioArticleType type,
        int usableCompetitorCount)
    {
        var required = type switch
        {
            ArticleStudioArticleType.Ranking => RankingMinCompetitors,
            ArticleStudioArticleType.Comparison => ComparisonMinCompetitors,
            _ => 0
        };
        if (usableCompetitorCount >= required) return null;
        return usableCompetitorCount <= 0
            ? ArticleStudioArticleTypeUnavailableReason.NoCompetitors
            : ArticleStudioArticleTypeUnavailableReason.CompetitorsInsufficient;
    }

    /// <summary>按固定顺序返回三种类型的可用性。</summary>
    /// <param name="usableCompetitorCount">可用竞品数。</param>
    public static IReadOnlyList<ArticleStudioArticleTypeOption> Availability(int usableCompetitorCount)
        => new[] { ArticleStudioArticleType.Ranking, ArticleStudioArticleType.Comparison, ArticleStudioArticleType.Explainer }
            .Select(type =>
            {
                var reason = UnavailableReason(type, usableCompetitorCount);
                return new ArticleStudioArticleTypeOption(type, reason is null, reason, ReasonLabel(reason), RequiresCompetitors(type));
            })
            .ToArray();

    /// <summary>推荐类型：判定出的类型可用时用它，否则用科普选购型。</summary>
    /// <param name="detected">判定出的类型。</param>
    /// <param name="usableCompetitorCount">可用竞品数。</param>
    public static ArticleStudioArticleType Recommend(ArticleStudioArticleType detected, int usableCompetitorCount)
        => UnavailableReason(detected, usableCompetitorCount) is null ? detected : ArticleStudioArticleType.Explainer;

    /// <summary>该类型是否必须加入竞品。</summary>
    /// <param name="type">文章类型。</param>
    public static bool RequiresCompetitors(ArticleStudioArticleType type) => type != ArticleStudioArticleType.Explainer;

    /// <summary>不可用原因的中文说明。</summary>
    /// <param name="reason">不可用原因。</param>
    public static string? ReasonLabel(ArticleStudioArticleTypeUnavailableReason? reason) => reason switch
    {
        null => null,
        ArticleStudioArticleTypeUnavailableReason.CompetitorsInsufficient => "可用竞品不足 2 个，榜单型至少需要 2 个近 7 天被提及的竞品",
        _ => "没有可用竞品，请先配置竞品并等待近 7 天内被提及"
    };

    private static bool AsksToCompare(string text)
    {
        for (var index = text.IndexOf(CompareTerm, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(CompareTerm, index + CompareTerm.Length, StringComparison.Ordinal))
        {
            var before = text[..index].TrimEnd();
            var after = text[(index + CompareTerm.Length)..].TrimStart();
            if (before.Length == 0 || after.Length == 0 || char.IsPunctuation(after[0])
                || CompareTails.Any(tail => after.StartsWith(tail, StringComparison.Ordinal))
                || CompareLeads.Any(lead => before.EndsWith(lead, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool AsksWhichBrand(string text)
    {
        const string which = "哪个";
        for (var index = text.IndexOf(which, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(which, index + which.Length, StringComparison.Ordinal))
        {
            var rest = text[(index + which.Length)..];
            if (BrandNouns.Any(noun => rest.IndexOf(noun, StringComparison.Ordinal) is >= 0 and <= BrandNounMaxGap)) return true;
        }
        return false;
    }

    private static int CountNamedBrands(string text, IReadOnlyList<string> brandNames,
        IReadOnlyList<IReadOnlyList<string>> competitorNames)
    {
        var names = competitorNames.Prepend(brandNames)
            .SelectMany((group, index) => group.Select(name => (Group: index, Name: Fold(name))))
            .Where(item => item.Name.Length >= 2)
            .OrderByDescending(item => item.Name.Length);
        var matched = new HashSet<int>();
        // 先匹配长名称并抹掉，避免「联想」在「联想来酷」里被重复计数。
        foreach (var (group, name) in names)
        {
            for (var index = IndexOfWord(text, name, false); index >= 0; index = IndexOfWord(text, name, false))
            {
                matched.Add(group);
                text = string.Concat(text.AsSpan(0, index), " ", text.AsSpan(index + name.Length));
            }
        }
        return matched.Count;
    }

    // 兼容分解会把全角字母、数字和空格统一为半角。
    private static string Fold(string? value)
        => (value ?? string.Empty).Normalize(NormalizationForm.FormKC).ToLowerInvariant().Trim();

    private static bool ContainsWord(string text, string word, bool prefix) => IndexOfWord(text, word, prefix) >= 0;

    // 拉丁字母的词按词边界匹配，避免 laptop 命中 top；中文没有词边界，直接按子串匹配。
    private static int IndexOfWord(string text, string word, bool prefix)
    {
        for (var index = text.IndexOf(word, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(word, index + 1, StringComparison.Ordinal))
        {
            var end = index + word.Length;
            var startsClean = !char.IsAsciiLetter(word[0]) || index == 0 || !char.IsAsciiLetter(text[index - 1]);
            var endsClean = prefix || !char.IsAsciiLetter(word[^1]) || end == text.Length || !char.IsAsciiLetter(text[end]);
            if (startsClean && endsClean) return index;
        }
        return -1;
    }

    private static Regex Create(string pattern) => new(pattern, RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);

    private sealed record Word(string Text, bool Prefix = false);
}
