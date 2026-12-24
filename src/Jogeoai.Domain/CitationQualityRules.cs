using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>引用要求的判定结论（collector_app_device_attempts.citation_verdict）。</summary>
public enum CitationVerdict
{
    /// <summary>合格：有引用来源，且可用来源不少于要求的比例。</summary>
    [JsonStringEnumMemberName("qualified")]
    Qualified,

    /// <summary>不合格：平台没有展示引用来源。</summary>
    [JsonStringEnumMemberName("none")]
    None,

    /// <summary>不合格：有引用来源，但能拿到可用网址的不足要求的比例。</summary>
    [JsonStringEnumMemberName("below_minimum")]
    BelowMinimum,
}

/// <summary>来源总数的依据（collector_app_device_attempts.citation_basis）。</summary>
public enum CitationBasis
{
    /// <summary>采集端上报了平台展示的来源总数。</summary>
    [JsonStringEnumMemberName("reported")]
    Reported,

    /// <summary>旧采集端没有上报总数：以提交的来源条数为总数。</summary>
    [JsonStringEnumMemberName("submitted")]
    Submitted,

    /// <summary>旧采集端没有上报总数，并说明只提交了部分来源：以提交的条数为总数，可能放过不足比例的回答。</summary>
    [JsonStringEnumMemberName("submitted_partial")]
    SubmittedPartial,

    /// <summary>采集端自己判定不合格，以失败上报（citation_incomplete）。</summary>
    [JsonStringEnumMemberName("collector")]
    Collector,
}

/// <summary>领取响应里的引用要求；任务按旧规则处理时没有这个字段的值。</summary>
/// <param name="MinUsablePercent">可用来源占平台展示来源的最低百分比（整数）。</param>
public sealed record AppCitationRule(int MinUsablePercent)
{
    /// <summary>当前的引用要求。</summary>
    public static AppCitationRule Current { get; } = new(CitationQualityRules.MinUsablePercent);
}

/// <summary>结果不合格时返回给采集端的来源计数。</summary>
/// <param name="Displayed">平台展示的来源总数；来源没有读到、也没有上报总数时为空。</param>
/// <param name="Usable">能拿到可用网址的来源数。</param>
/// <param name="MinUsablePercent">要求的最低百分比。</param>
public sealed record AppCitationCounts(int? Displayed, int Usable, int MinUsablePercent);

/// <summary>一条回答的引用判定。</summary>
/// <param name="Displayed">来源总数；来源没有读到、也没有上报总数时为空。</param>
/// <param name="Usable">能拿到可用网址的来源数。</param>
/// <param name="Verdict">结论。</param>
/// <param name="Basis">来源总数的依据。</param>
public sealed record CitationQuality(int? Displayed, int Usable, CitationVerdict Verdict, CitationBasis Basis)
{
    /// <summary>是否合格。</summary>
    public bool Qualified => Verdict == CitationVerdict.Qualified;
}

/// <summary>
/// 引用要求（Trellis 12-23-domestic-channel-unify，PRD 4.4）：国内平台的回答至少有一条引用来源，并且可用来源不少于展示来源的 80%，
/// 否则算失败。App 与网页端同一规则，只用于 collector_tasks.citation_rule 为 <see cref="Version"/> 的任务。纯函数，不访问数据库。
/// </summary>
public static class CitationQualityRules
{
    /// <summary>可用来源的最低百分比。</summary>
    public const int MinUsablePercent = 80;

    /// <summary>collector_tasks.citation_rule 的取值；为空的旧任务不判定。</summary>
    public const int Version = 1;

    /// <summary>采集端上报的来源计数上限。</summary>
    public const int MaxReportedCount = 10_000;

    /// <summary>不合格的结果在响应里的原因码。</summary>
    public const string UnqualifiedReason = "citation_unqualified";

    /// <summary>网页端的搜索结果列表名（AppResultCitation.List）。</summary>
    public const string SearchResultsList = "search_results";

    /// <summary>采集端上报的计数是否有效：可省略，否则在 0 到 <see cref="MaxReportedCount"/> 之间。</summary>
    /// <param name="count">上报的计数。</param>
    public static bool IsValidCount(int? count) => count is null or >= 0 and <= MaxReportedCount;

    /// <summary>
    /// 该任务是否不把 <see cref="SearchResultsList"/> 列表算作引用来源：只有 DeepSeek 与 Kimi 的网页任务，它们的面板是搜索结果，
    /// 只计正文标注的引用。其余平台的网页面板，以及全部 App 任务（包括 DeepSeek App）的来源照常计入。
    /// </summary>
    /// <param name="platformCode">平台代码。</param>
    /// <param name="webTask">是否为网页端任务。</param>
    public static bool ExcludesSearchResults(string platformCode, bool webTask) => webTask && platformCode is "deepseek" or "kimi";

    /// <summary>
    /// 参与判定和入库的来源：按 <see cref="ExcludesSearchResults"/> 去掉搜索结果，其余保持原顺序。
    /// </summary>
    /// <param name="citations">采集端提交的来源。</param>
    /// <param name="platformCode">平台代码。</param>
    /// <param name="webTask">是否为网页端任务。</param>
    public static IReadOnlyList<AppResultCitation> Counted(IReadOnlyList<AppResultCitation> citations, string platformCode, bool webTask)
        => ExcludesSearchResults(platformCode, webTask)
            ? citations.Where(citation => citation.List != SearchResultsList).ToArray()
            : citations;

    /// <summary>
    /// 判定一条已通过 <see cref="AppResultRules.Validate"/> 的结果。可用网址按规范化后的 URL 去重，其余来源按标题与站点名去重；
    /// 总数取「上报的总数」与「提交的去重来源 + 因上限没提交的来源」中较大的一个；全用整数比较，不四舍五入。
    /// </summary>
    /// <param name="command">采集端提交的结果。</param>
    /// <param name="platformCode">平台代码。</param>
    /// <param name="webTask">是否为网页端任务。</param>
    /// <param name="atSubmissionLimit">提交的来源是否已达到条数或字节上限；没有达到时不采信 citationsOmitted。</param>
    public static CitationQuality Judge(AppResultCommand command, string platformCode, bool webTask, bool atSubmissionLimit)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        var others = new HashSet<(string?, string?)>();
        foreach (var citation in Counted(command.Citations, platformCode, webTask))
        {
            if (citation.Url is { } url && AppResultRules.NormalizeCitationUrl(url) is { } normalized) links.Add(normalized.Url);
            else others.Add((citation.Title, citation.Site));
        }
        var omitted = atSubmissionLimit ? command.CitationsOmitted ?? 0 : 0;
        var usable = links.Count + omitted;
        var total = Math.Max(command.CitationsDisplayed ?? 0, usable + others.Count);
        var basis = command.CitationsDisplayed.HasValue ? CitationBasis.Reported
            : command.CitationsPartial ? CitationBasis.SubmittedPartial : CitationBasis.Submitted;
        // Sources were shown but none was read, and nobody said how many. A search-results panel that was not read is no citation.
        if (total == 0 && command.CitationsStatus == AppCitationsStatus.Unreadable && command.CitationsDisplayed is null
            && !ExcludesSearchResults(platformCode, webTask))
            return new(null, 0, CitationVerdict.BelowMinimum, basis);
        var verdict = total == 0 ? CitationVerdict.None
            : usable * 100L >= total * (long)MinUsablePercent ? CitationVerdict.Qualified : CitationVerdict.BelowMinimum;
        return new(total, usable, verdict, basis);
    }

    /// <summary>
    /// 采集端以 citation_incomplete 上报的不合格回答：展示数为 0，或没有上报展示数而细因为 no_citations 时是「无引用」，其余是「不足比例」；没有上报的计数留空。
    /// 旧版采集端两者都不上报，结论只能是「不足比例」，后台指标按「未上报条数」单列。
    /// </summary>
    /// <param name="displayed">采集端上报的展示总数；可空。</param>
    /// <param name="detail">失败细因；可空。</param>
    public static CitationVerdict FailureVerdict(int? displayed, AppFailureDetail? detail)
        => displayed == 0 || displayed is null && detail == AppFailureDetail.NoCitations ? CitationVerdict.None : CitationVerdict.BelowMinimum;
}
