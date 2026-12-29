namespace Jogeoai.Domain;

/// <summary>报告接口里解读的状态（<see cref="FreeCheckResult.InsightStatus"/>）。free_check_insights.status 里的 ready 与 none 是终态。</summary>
public static class FreeCheckInsightStatuses
{
    /// <summary>正在生成或还没开始：页面可以继续等。报告就绪 30 分钟后还没有的，不再是这个状态。</summary>
    public const string Pending = "pending";

    /// <summary>已经生成，不再变化。</summary>
    public const string Ready = "ready";

    /// <summary>没有解读，页面不用再等。已确定不会有，或报告就绪 30 分钟后还没写成；后一种情况在后台恢复后仍可能变成 ready。</summary>
    public const string None = "none";
}

/// <summary>
/// 一份体检的解读：模型根据本次回答整理，引用由程序逐字核对，条数由程序计算。访客可见全部内容，不含回答全文。没有内容的小节为空数组。
/// </summary>
/// <param name="Headline">一句话结论，由系统写：取说你好、说你不足里各自排第一的一条；所有回答都没有提到本品牌时写明这一点。两组都没有内容时为空。</param>
/// <param name="Praised">回答说本品牌好的地方，最多 3 条。</param>
/// <param name="Criticized">回答说本品牌不足的地方，最多 3 条。</param>
/// <param name="CompetitorStrengths">回答说竞品好的地方，最多 3 条。</param>
/// <param name="ToVerify">回答里关于本品牌的具体事实（价格、份额、参数等），没有核实过，请品牌方核对；最多 3 条。</param>
/// <param name="Needs">买家的需求，以及品类回答里和它放在一起说的品牌，最多 6 种；只是举例，不保证列全。</param>
/// <param name="OtherBrands">品类回答里还提到的其他品牌（不含本品牌与竞品），按提到的回答条数从多到少，最多 8 个。</param>
/// <param name="OpenAnswers">以上两项使用的品类回答条数：两个品类提问的回答，提问里没有写出本品牌或竞品。</param>
/// <param name="Actions">接下来先做什么，重要的在前，最多 3 条。</param>
public sealed record FreeCheckInsight(string? Headline, IReadOnlyList<FreeCheckInsightPoint> Praised, IReadOnlyList<FreeCheckInsightPoint> Criticized,
    IReadOnlyList<FreeCheckInsightPoint> CompetitorStrengths, IReadOnlyList<FreeCheckInsightPoint> ToVerify,
    IReadOnlyList<FreeCheckInsightNeed> Needs, IReadOnlyList<FreeCheckInsightBrand> OtherBrands, int OpenAnswers, IReadOnlyList<FreeCheckInsightAction> Actions);

/// <summary>解读中的一条概括及其依据。</summary>
/// <param name="Point">模型写的概括。</param>
/// <param name="Quotes">1 至 2 段回答原话。</param>
public sealed record FreeCheckInsightPoint(string Point, IReadOnlyList<FreeCheckInsightQuote> Quotes);

/// <summary>一段回答原话。</summary>
/// <param name="Engine">平台代码。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="PromptIndex">提问下标，从 0 开始；与平台代码一起定位逐题回答里的那一条。</param>
/// <param name="Text">去掉 Markdown 标记后的原文片段。</param>
public sealed record FreeCheckInsightQuote(string Engine, string DisplayName, int PromptIndex, string Text);

/// <summary>买家的一种需求，以及回答里和它放在一起说的品牌。</summary>
/// <param name="Need">需求，例如「拍照好」。</param>
/// <param name="Brands">品牌名，本品牌与竞品在前并用访客填写的写法；顺序不是排名。</param>
public sealed record FreeCheckInsightNeed(string Need, IReadOnlyList<string> Brands);

/// <summary>品类回答里提到的一个品牌。</summary>
/// <param name="Name">品牌名，回答里的写法。</param>
/// <param name="Answers">提到它的品类回答条数，由程序在原文里数；不是推荐次数，也不是排名。</param>
public sealed record FreeCheckInsightBrand(string Name, int Answers);

/// <summary>一条建议。</summary>
/// <param name="Title">做什么。</param>
/// <param name="How">具体怎么做。</param>
/// <param name="Platforms">依据哪些平台的回答，按平台目录顺序排列。</param>
public sealed record FreeCheckInsightAction(string Title, string How, IReadOnlyList<string> Platforms);

/// <summary>交给解读使用的一条回答。</summary>
/// <param name="Id">本次解读内的编号，例如 A1。</param>
/// <param name="PromptIndex">提问下标，从 0 开始。</param>
/// <param name="Engine">平台代码。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Question">提问原文。</param>
/// <param name="Text">整理过的回答，保留分行。</param>
/// <param name="CitationCount">来源条数；读不到时为空。</param>
/// <param name="BrandMentioned">是否提到本品牌；没有有效分析时为空。</param>
/// <param name="CompetitorMentioned">是否提到竞品；没有有效分析时为空。</param>
public sealed record FreeCheckInsightAnswer(string Id, int PromptIndex, string Engine, string DisplayName, string Question, string Text,
    int? CitationCount, bool? BrandMentioned, bool? CompetitorMentioned);

/// <summary>一份体检交给解读使用的全部内容。不含邮箱与令牌。</summary>
/// <param name="BrandName">本品牌名称，由访客填写。</param>
/// <param name="Category">核心品类，由访客填写。</param>
/// <param name="CompetitorName">竞品名称，由访客填写。</param>
/// <param name="Answers">取得的回答，按提问与平台目录顺序排列。</param>
/// <param name="HasUnread">还有回答没能整理成文字，所以不能说「都没有提到」。</param>
public sealed record FreeCheckInsightRecord(string BrandName, string Category, string CompetitorName, IReadOnlyList<FreeCheckInsightAnswer> Answers, bool HasUnread = false)
{
    /// <summary>两个品类提问的回答，且提问里没有出现本品牌或竞品：只有它们能说明买家不点名时 AI 想到谁。</summary>
    public IReadOnlyList<FreeCheckInsightAnswer> OpenAnswers => Answers.Where(answer => answer.PromptIndex < 2
        && !answer.Question.Contains(BrandName, StringComparison.OrdinalIgnoreCase)
        && !answer.Question.Contains(CompetitorName, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>
    /// 是否有回答提到本品牌：没有有效分析的回答不算「没提到」，所以全部分析过且都没提到时才是 false。
    /// </summary>
    public bool BrandMentioned => HasUnread || Answers.Count == 0 || Answers.Any(answer => answer.BrandMentioned != false);
}

/// <summary>模型返回的「怎么说这个品牌」与建议，尚未核对。</summary>
/// <param name="Praised">说本品牌好的。</param>
/// <param name="Criticized">说本品牌不足的。</param>
/// <param name="CompetitorStrengths">说竞品好的。</param>
/// <param name="ToVerify">具体事实。</param>
/// <param name="Actions">建议。</param>
/// <param name="BrandAliases">本品牌在回答里的其他叫法。</param>
/// <param name="CompetitorAliases">竞品在回答里的其他叫法。</param>
/// <param name="OtherBrands">回答里出现的其他同类品牌。</param>
public sealed record FreeCheckPortraitDraft(IReadOnlyList<FreeCheckPointDraft> Praised, IReadOnlyList<FreeCheckPointDraft> Criticized,
    IReadOnlyList<FreeCheckPointDraft> CompetitorStrengths, IReadOnlyList<FreeCheckPointDraft> ToVerify, IReadOnlyList<FreeCheckActionDraft> Actions,
    IReadOnlyList<string>? BrandAliases = null, IReadOnlyList<string>? CompetitorAliases = null, IReadOnlyList<string>? OtherBrands = null);

/// <summary>模型返回的一条概括。</summary>
/// <param name="Point">概括。</param>
/// <param name="Quotes">声称的原话。</param>
public sealed record FreeCheckPointDraft(string? Point, IReadOnlyList<FreeCheckQuoteDraft> Quotes);

/// <summary>模型声称的一段原话。</summary>
/// <param name="Sample">回答编号。</param>
/// <param name="Quote">声称的原话。</param>
public sealed record FreeCheckQuoteDraft(string? Sample, string? Quote);

/// <summary>模型返回的一条建议。</summary>
/// <param name="Issue">针对的情况，取值见 <see cref="FreeCheckInsightRules.Issues"/>。</param>
/// <param name="Title">做什么。</param>
/// <param name="How">怎么做。</param>
/// <param name="Basis">依据的回答编号。</param>
public sealed record FreeCheckActionDraft(string? Issue, string? Title, string? How, IReadOnlyList<string> Basis);

/// <summary>模型返回的一种需求。</summary>
/// <param name="Need">需求。</param>
/// <param name="Picks">和它放在一起说的品牌。</param>
public sealed record FreeCheckNeedDraft(string? Need, IReadOnlyList<FreeCheckPickDraft> Picks);

/// <summary>模型声称的一次「需求 + 品牌」。</summary>
/// <param name="Brand">品牌名。</param>
/// <param name="Sample">回答编号。</param>
/// <param name="Quote">声称的原话。</param>
/// <param name="Fitting">模型只看这段原话和它的下文再核对一次时，认为符合这种需求的品牌名；空数组是都不符合，没有核对过时为 null。</param>
public sealed record FreeCheckPickDraft(string? Brand, string? Sample, string? Quote, IReadOnlyList<string>? Fitting = null);

/// <summary>核对结果。</summary>
/// <param name="Insight">合格的内容；什么都没剩下时为空。</param>
/// <param name="Kept">保留的条目数（概括、建议、需求中的品牌、其他品牌）。</param>
/// <param name="Dropped">按原因码统计的去掉条数，用于日志。</param>
public sealed record FreeCheckInsightVerdict(FreeCheckInsight? Insight, int Kept, IReadOnlyDictionary<string, int> Dropped);
