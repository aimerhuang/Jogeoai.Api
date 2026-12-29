namespace Jogeoai.Domain;

/// <summary>一次官网检测的进度与结果；页面轮询它直到 stage 为 done。</summary>
/// <param name="Id">检测编号；完整的诊断凭它可以读取 7 天。</param>
/// <param name="Stage">reading 读取网站、technical 检查技术基础、analyzing 分析内容、verifying 核对结论、concluding 整理建议、done 完成、failed 中途出错。</param>
/// <param name="PagesRead">已读到的页面数。</param>
/// <param name="TextLength">已读到的正文字数。</param>
/// <param name="DimensionsAnalyzed">已分析完的内容维度数，共 5 个。</param>
/// <param name="Result">技术检查结果；完成后才有值。锁定时只有地址和检测时间，计数为 0，列表为空。</param>
/// <param name="Diagnosis">诊断；完成且首页能打开时有值。锁定时只有总体结论、各维度的名称与水平、优先提升的总条数与前 2 条。</param>
/// <param name="Locked">是否锁定：完整诊断已保存，登录后可以领取全部内容。没有完整完成或没能保存的结果不锁定。</param>
public sealed record SiteCheckView(Guid Id, string Stage, int PagesRead, int TextLength, int DimensionsAnalyzed, SiteCheckResult? Result, SiteDiagnosis? Diagnosis, bool Locked = false);

/// <summary>官网诊断。结论由模型根据公开网页整理、程序核对，不打分。</summary>
/// <param name="Conclusion">总体结论。</param>
/// <param name="Introduction">只凭官网内容，AI 能怎样介绍这个品牌；没有写成时为空。</param>
/// <param name="Unclear">只凭官网读不出来的关键信息。</param>
/// <param name="Dimensions">各维度的结论，次序固定；技术基础总是有。</param>
/// <param name="Priorities">优先提升的事项，重要的在前。</param>
/// <param name="Note">内容分析没有完成时的说明；完成时为空。</param>
public sealed record SiteDiagnosis(string Conclusion, string? Introduction, IReadOnlyList<string> Unclear, IReadOnlyList<SiteDimension> Dimensions,
    IReadOnlyList<SiteImprovement> Priorities, string? Note)
{
    private readonly int? priorityCount;

    /// <summary>优先提升的总条数。锁定的结果只列出前 2 条，这里仍是总数。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public int PriorityCount
    {
        get => priorityCount ?? Priorities.Count;
        init => priorityCount = value;
    }
}

/// <summary>一个维度的诊断。</summary>
/// <param name="Key">identity 品牌识别、quotable 内容可引用性、authority 权威与证据、coverage 客户问题覆盖、distinct 差异与时效、technical 技术基础。</param>
/// <param name="Title">维度名称。</param>
/// <param name="Level">strong 表现良好、improve 可以提升、weak 明显短板。</param>
/// <param name="Conclusion">这个维度的结论。</param>
/// <param name="Factors">细分项。</param>
/// <param name="Improvements">提升建议。</param>
public sealed record SiteDimension(string Key, string Title, string Level, string Conclusion, IReadOnlyList<SiteFactor> Factors, IReadOnlyList<SiteImprovement> Improvements)
{
    private readonly IReadOnlyList<string>? factorLevels;

    /// <summary>各细分项的水平，次序与细分项相同，用来画总览图。锁定的结果没有细分项，只有这个列表。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public IReadOnlyList<string> FactorLevels
    {
        get => factorLevels ?? [.. Factors.Select(factor => factor.Level)];
        init => factorLevels = value;
    }
}

/// <summary>一个细分项。</summary>
/// <param name="Name">名称。</param>
/// <param name="Level">strong、improve 或 weak。</param>
/// <param name="Finding">查到的情况。</param>
/// <param name="Quote">页面原话；没有时为空。</param>
/// <param name="Page">原话所在页面的地址。</param>
public sealed record SiteFactor(string Name, string Level, string Finding, string? Quote, string? Page);

/// <summary>一条提升建议。</summary>
/// <param name="Dimension">所属维度的 key。</param>
/// <param name="Factor">针对的细分项名称。</param>
/// <param name="Title">做什么。</param>
/// <param name="Why">为什么值得做。</param>
/// <param name="How">具体怎么做。</param>
/// <param name="Example">可以参考的写法，【】里的内容由网站自己补充；没有时为空。</param>
/// <param name="Impact">high 影响大、medium 影响中等。</param>
public sealed record SiteImprovement(string Dimension, string Factor, string Title, string Why, string How, string? Example, string Impact);
