namespace Jogeoai.Domain;

/// <summary>参与榜单计算的一条合格回答（采集成功且有回答正文）。</summary>
/// <param name="Platform">平台地址段（<see cref="PublicRankingPlatform.Slug"/>）。</param>
/// <param name="PromptId">对应的提问。</param>
/// <param name="FirstOffsets">这条回答里每个被提及品牌的首次出现偏移，见 <see cref="PublicRankingMentions.FirstOffsets"/>；没有被提及的品牌不出现。</param>
public sealed record PublicRankingAnswer(string Platform, Guid PromptId, IReadOnlyDictionary<Guid, int> FirstOffsets);

/// <summary>
/// 榜单的提及识别：用榜单自己的品牌、词和排除词构造主体配置，对回答正文调用 <see cref="MentionMatcher"/>。纯函数。
/// 不读客户侧的竞品配置，也不改变 <see cref="MentionMatcher"/> 的规则与版本。
/// </summary>
public static class PublicRankingMentions
{
    /// <summary>承载全部排除词的隐藏主体。它的命中只用来占住那段文字，不属于任何品牌。</summary>
    public static readonly Guid ExclusionSubjectId = Guid.Parse("e01a0760-0000-4000-8000-0000000000ee");

    /// <summary>上榜品牌主体的类型。</summary>
    public const string BrandSubjectType = "brand";

    /// <summary>隐藏主体的类型。</summary>
    public const string ExclusionSubjectType = "exclusion";

    /// <summary>
    /// 构造主体配置：每个品牌一个主体，全部排除词挂在一个隐藏主体下。<see cref="MentionMatcher.Match"/> 在候选重叠时取最长的，
    /// 所以排除词「王者荣耀」会占住那四个字，里面的「荣耀」不再命中；同一回答里别处单独出现的「荣耀」照常命中。
    /// </summary>
    /// <param name="brands">参与排名的品牌及其匹配词（显示名与别名）。</param>
    /// <param name="exclusions">排除词。</param>
    public static SubjectConfiguration Configuration(IReadOnlyList<PublicRankingResultBrand> brands, IReadOnlyList<string> exclusions)
    {
        var subjects = new List<AnalysisSubject>(brands.Count + 1);
        var terms = new List<AnalysisTerm>();
        foreach (var brand in brands)
        {
            subjects.Add(new AnalysisSubject(brand.Id, BrandSubjectType, brand.DisplayName));
            foreach (var term in brand.Terms)
                if (!string.IsNullOrWhiteSpace(term))
                    terms.Add(new AnalysisTerm(brand.Id, BrandSubjectType, PublicRankingTermKinds.Alias, term));
        }
        subjects.Add(new AnalysisSubject(ExclusionSubjectId, ExclusionSubjectType, ""));
        foreach (var exclusion in exclusions)
            if (!string.IsNullOrWhiteSpace(exclusion))
                terms.Add(new AnalysisTerm(ExclusionSubjectId, ExclusionSubjectType, PublicRankingTermKinds.Exclusion, exclusion));
        return new SubjectConfiguration(ExclusionSubjectId, 0, subjects, terms, IsComplete: true, IncludeSubdomains: false);
    }

    /// <summary>一条回答里对上榜品牌的全部命中（按出现位置排列），已去掉排除词的命中。后台抽查命中片段用它。</summary>
    /// <param name="answer">回答正文。</param>
    /// <param name="configuration"><see cref="Configuration"/> 构造的主体配置。</param>
    public static IReadOnlyList<MentionMatch> BrandMatches(string answer, SubjectConfiguration configuration)
        => MentionMatcher.Match(answer, configuration).Where(match => match.SubjectId != ExclusionSubjectId).ToArray();

    /// <summary>一条回答里每个被提及品牌的首次出现偏移（原文 UTF-16 下标）。没有被提及的品牌不出现在结果里。</summary>
    /// <param name="answer">回答正文。</param>
    /// <param name="configuration"><see cref="Configuration"/> 构造的主体配置。</param>
    public static IReadOnlyDictionary<Guid, int> FirstOffsets(string answer, SubjectConfiguration configuration)
    {
        var offsets = new Dictionary<Guid, int>();
        // 命中已按出现位置排列，每个品牌只记第一次。
        foreach (var match in BrandMatches(answer, configuration))
            offsets.TryAdd(match.SubjectId, match.OffsetStart);
        return offsets;
    }
}

/// <summary>
/// 榜单指标的计算（口径 <see cref="PublicRankingDefinition.CalcVersion"/>）。纯函数，不访问数据库。
/// <list type="bullet">
/// <item>提及次数 = 提到该品牌的合格回答数，一条回答里提到多次只算 1。</item>
/// <item>提及率 = 提及次数 ÷ 合格回答数。</item>
/// <item>单条名次 = 这条回答里首次出现早于该品牌的上榜品牌数 + 1；只提到这一个上榜品牌时为第 1 名。
/// 与 <c>DashboardAnalyticsProjector</c> 曝光分里的名次同一算法，与客户侧「竞品对比」的平均排名（跳过只提及一个主体的回答）不同。</item>
/// <item>平均提及排名 = 单条名次之和 ÷ 提及次数；提及次数为 0 时没有值。</item>
/// <item>排名：提及率从高到低，相同时平均提及排名从小到大，再相同时并列，下一名顺延。</item>
/// </list>
/// 不在品牌名单上的主体不参与计算，也不影响任何上榜品牌的名次。
/// </summary>
public static class PublicRankingProjector
{
    /// <summary>
    /// 计算一期的全部范围：第一项是「全部」（各平台的合格回答合并后计算，不是各平台结果的平均），其后按
    /// <paramref name="platforms"/> 的顺序每个平台一项。某个平台没有回答时仍然返回它的范围（合格回答数为 0、样本不足）。
    /// </summary>
    /// <param name="answers">本期的合格回答。平台不在 <paramref name="platforms"/> 里的回答不参与任何范围。</param>
    /// <param name="brands">参与排名的品牌。</param>
    /// <param name="platforms">平台地址段，按公开页面的顺序。</param>
    /// <param name="minEligiblePerPlatform">单个平台范围的样本量门槛。</param>
    /// <param name="minEligibleTotal">「全部」范围的样本量门槛。</param>
    public static IReadOnlyList<PublicRankingScope> Compute(IReadOnlyList<PublicRankingAnswer> answers,
        IReadOnlyList<PublicRankingResultBrand> brands, IReadOnlyList<string> platforms, int minEligiblePerPlatform, int minEligibleTotal)
    {
        var known = platforms.ToHashSet(StringComparer.Ordinal);
        var all = answers.Where(answer => known.Contains(answer.Platform)).ToArray();
        var scopes = new List<PublicRankingScope>(platforms.Count + 1) { ComputeScope(all, brands, null, minEligibleTotal) };
        foreach (var platform in platforms)
            scopes.Add(ComputeScope(all.Where(answer => string.Equals(answer.Platform, platform, StringComparison.Ordinal)).ToArray(),
                brands, platform, minEligiblePerPlatform));
        return scopes;
    }

    /// <summary>对给定的合格回答计算一个范围的排名表。</summary>
    /// <param name="answers">该范围内的合格回答。</param>
    /// <param name="brands">参与排名的品牌。</param>
    /// <param name="platform">范围的平台地址段；「全部」范围为空。</param>
    /// <param name="minEligible">样本量门槛：合格回答数低于它时标记为样本不足。</param>
    public static PublicRankingScope ComputeScope(IReadOnlyList<PublicRankingAnswer> answers,
        IReadOnlyList<PublicRankingResultBrand> brands, string? platform, int minEligible)
    {
        var mentions = brands.ToDictionary(brand => brand.Id, _ => 0L);
        var rankSums = brands.ToDictionary(brand => brand.Id, _ => 0L);
        foreach (var answer in answers)
        {
            var listed = answer.FirstOffsets.Where(entry => mentions.ContainsKey(entry.Key)).ToArray();
            foreach (var (brandId, offset) in listed)
            {
                mentions[brandId]++;
                rankSums[brandId] += listed.Count(other => other.Value < offset) + 1;
            }
        }

        long eligible = answers.Count;
        // 同一范围内分母相同，提及率的先后就是提及次数的先后；平均排名用交叉相乘比较，不经过浮点。
        var ordered = brands
            .Select(brand => (Brand: brand, Mentions: mentions[brand.Id], Average: new PublicRankingAverage(rankSums[brand.Id], mentions[brand.Id])))
            .OrderByDescending(entry => entry.Mentions)
            .ThenBy(entry => entry.Average, AverageComparer.Instance)
            .ThenBy(entry => entry.Brand.DisplayName, StringComparer.Ordinal)
            .ThenBy(entry => entry.Brand.Id)
            .ToArray();
        var rows = new List<PublicRankingRow>(ordered.Length);
        for (var index = 0; index < ordered.Length; index++)
        {
            var entry = ordered[index];
            var tied = index > 0 && ordered[index - 1].Mentions == entry.Mentions
                && AverageComparer.Instance.Compare(ordered[index - 1].Average, entry.Average) == 0;
            rows.Add(new PublicRankingRow(entry.Brand.Id, tied ? rows[index - 1].Rank : index + 1, entry.Mentions,
                new PublicRankingRatio(entry.Mentions, eligible), entry.Average));
        }
        return new PublicRankingScope(platform, eligible, eligible < minEligible, rows);
    }

    private sealed class AverageComparer : IComparer<PublicRankingAverage>
    {
        public static readonly AverageComparer Instance = new();

        // a.Sum / a.Count 与 b.Sum / b.Count 的比较；两边都没有提及（Count = 0）时相等。
        public int Compare(PublicRankingAverage? a, PublicRankingAverage? b)
            => (a!.Sum * b!.Count).CompareTo(b.Sum * a.Count);
    }
}
