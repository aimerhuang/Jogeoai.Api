namespace Jogeoai.Domain;

/// <summary>文章类型与篇幅的统一契约，供预览、提交和生成校验共同使用。</summary>
public static class ArticleWritingRules
{
    /// <summary>产品选型指南的稳定策略键。</summary>
    public const string ProductSelection = "product_selection";

    /// <summary>当前支持的文章类型；旧类型保持原有语义。</summary>
    public static IReadOnlyList<string> Strategies { get; } = Array.AsReadOnly(new[]
        { "answer_guide", ProductSelection, "pain_comparison", "reference_structure" });

    /// <summary>榜单型文章的策略键，仅文章创作使用。</summary>
    public const string RankingReview = "ranking_review";

    /// <summary>对比型文章的策略键，仅文章创作使用。</summary>
    public const string BrandComparison = "brand_comparison";

    /// <summary>科普选购型文章的策略键，仅文章创作使用。</summary>
    public const string ExplainerGuide = "explainer_guide";

    /// <summary>文章创作按文章类型使用的策略；旧向导不接受这些键。</summary>
    public static IReadOnlyList<string> StudioStrategies { get; } = Array.AsReadOnly(new[]
        { RankingReview, BrandComparison, ExplainerGuide });

    /// <summary>当前支持的篇幅档位。</summary>
    public static IReadOnlyList<string> LengthProfiles { get; } = Array.AsReadOnly(new[] { "short", "medium", "long" });

    /// <summary>判断文章类型是否受支持，键值区分大小写。</summary>
    public static bool IsSupportedStrategy(string? strategy) => strategy is not null && Strategies.Contains(strategy);

    /// <summary>判断是否为文章创作的三种文章类型策略，键值区分大小写。</summary>
    public static bool IsStudioStrategy(string? strategy) => strategy is not null && StudioStrategies.Contains(strategy);

    /// <summary>判断篇幅档位是否受支持。</summary>
    public static bool IsSupportedLength(string? profile) => profile is not null && LengthProfiles.Contains(profile);

    /// <summary>
    /// 返回所选类型的正文目标长度范围；中文按非空白字符，英文按词。该范围只写进提示词引导模型，
    /// 不作为硬校验：模型普遍数不准字数，硬卡上下限会让正常文章被反复拒绝。
    /// </summary>
    public static (int Min, int Max) LengthRange(string language, string profile, string strategy)
    {
        if (language == "en-US")
            return profile switch { "short" => (600, 900), "long" => (1600, 2200), _ => (1000, 1400) };
        return profile switch
        {
            "short" => (800, 1200),
            "long" => (2500, 3500),
            _ when strategy is ProductSelection or RankingReview => (2000, 3000),
            _ when strategy == BrandComparison => (1800, 2600),
            _ when strategy == ExplainerGuide => (1500, 2500),
            _ => (1500, 2200)
        };
    }

    /// <summary>
    /// 返回可接受正文的最低长度：目标下限的一半。低于它视为模型没有完整生成（空答、截断或只写了提纲），
    /// 触发修复重试；高于目标上限不再拒绝。
    /// </summary>
    public static int MinimumAcceptableLength(string language, string profile, string strategy)
        => LengthRange(language, profile, strategy).Min / 2;
}
