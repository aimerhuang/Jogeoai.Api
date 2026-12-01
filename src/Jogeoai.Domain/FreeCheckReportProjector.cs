using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>从本次体检的终态检测与同一快照内的回答事实生成完整简报。</summary>
public static class FreeCheckReportProjector
{
    /// <summary>按实际参与的平台生成矩阵，计算品类提及对比、有效情感判定和引用域名榜。</summary>
    public static FreeCheckReportView Build(IReadOnlyList<FreeCheckCheckFact> checks)
    {
        var cells = checks.OrderBy(check => check.PromptIndex).Select(Cell).ToArray();
        var eligible = cells.Where(cell => cell.PromptIndex < 2 && cell.BrandMentioned.HasValue && cell.CompetitorMentioned.HasValue).ToArray();
        var comparison = new FreeCheckComparison(eligible.Length == 0 ? null : eligible.Count(cell => cell.BrandMentioned == true),
            eligible.Length == 0 ? null : eligible.Count(cell => cell.CompetitorMentioned == true), eligible.Length);
        var domains = cells.SelectMany(cell => cell.Citations ?? [])
            .Select(citation => CitationDomainRules.HostFromUrl(citation.Url)).OfType<string>()
            .GroupBy(host => host, StringComparer.Ordinal).Select(group => new FreeCheckDomainCount(group.Key, group.Count()))
            .OrderByDescending(host => host.Count).ThenBy(host => host.Domain, StringComparer.Ordinal).ToArray();
        var sentiments = checks.Where(check => check.CheckStatus == "succeeded" && check.Detail is { AnswerPresent: true })
            .Select(check => check.Detail!.ReputationSentiment?.State).ToArray();
        var positive = sentiments.Count(state => state == ReputationSentimentState.Positive);
        var neutral = sentiments.Count(state => state == ReputationSentimentState.Neutral);
        var negative = sentiments.Count(state => state == ReputationSentimentState.Negative);
        var total = positive + neutral + negative;
        var sentiment = total > 0 ? new FreeCheckSentiment(positive, neutral, negative, total) : null;
        return new(comparison, cells, sentiment, domains, cells.Any(cell => cell.Status == "not_collected"), 0, 0);
    }

    private static FreeCheckCell Cell(FreeCheckCheckFact check)
    {
        var cell = new FreeCheckCell(check.PromptIndex, check.Platform.Engine, check.Platform.DisplayName, "not_collected",
            null, null, null, null, null, null, null, null);
        if (check.CheckStatus is "failed" or "cancelled") return cell;
        if (check.CheckStatus != "succeeded" || check.Detail is not { Status: "succeeded" } detail)
            throw new InvalidOperationException("成功检测须有同一快照内的详情，且只可对终态检测生成简报。");
        if (!detail.AnswerPresent) return cell with { Status = "no_answer" };
        var answer = detail.Answer?.Text;
        if (string.IsNullOrWhiteSpace(answer)) throw new InvalidOperationException("回答快照缺失正文。");
        var analysis = detail.Analysis;
        var measured = analysis is { Status: "completed", ConfigurationMissing: false } && detail.MentionState is "mentioned" or "not_mentioned";
        bool? brand = measured ? detail.MentionState == "mentioned" : null;
        bool? competitor = measured ? analysis!.Mentions.Any(mention => mention.SubjectType == "competitor") : null;
        var rank = detail.BrandMetrics?.Ranking.Value;
        return cell with
        {
            Status = "done", BrandMentioned = brand, CompetitorMentioned = competitor,
            // With one competitor the stored rank is only the order between the two subjects, so it means something
            // only when both appear. A lone brand mention is not "first place" in the answer's own recommendation list.
            BrandRank = brand == true && competitor == true && rank.HasValue ? (int)rank.Value : null,
            CitationCount = detail.App is { CitationsStatus: AppCitationsStatus.Read or AppCitationsStatus.Absent } app
                ? app.CitationsTotal : null,
            Summary = Summary(answer, brand, competitor), Answer = answer, Citations = detail.Citations,
            SourcesWithoutUrl = detail.SourcesWithoutUrl
        };
    }

    // Only the opening of an answer is summarised, so cleaning a bounded prefix is enough even for a 1 MiB answer.
    private const int SummarySourceLength = 4000;
    private const string UrlCharacters = @"[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]";
    private static readonly TimeSpan SummaryRegexTimeout = TimeSpan.FromSeconds(1);
    private static Regex SummaryRegex(string pattern, RegexOptions options = RegexOptions.None) =>
        new(pattern, options | RegexOptions.CultureInvariant, SummaryRegexTimeout);
    // Fenced blocks (code, mermaid diagrams) are not prose. An unclosed fence runs to the end of the prefix.
    private static readonly Regex FencedBlock = SummaryRegex(@"(```|~~~).*?(\1|\z)", RegexOptions.Singleline);
    private static readonly Regex MarkdownLink = SummaryRegex(@"!?\[([^\]\n]*)\]\([^)\n]*\)");
    private static readonly Regex EmailAddress = SummaryRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+");
    private static readonly Regex SchemeUrl = SummaryRegex($@"(?:https?://|ftp://|www\.){UrlCharacters}*", RegexOptions.IgnoreCase);
    // A bare host such as "shop.example.cn/path". Version numbers ("3.5mm") and single-letter abbreviations do not match.
    private static readonly Regex BareHost = SummaryRegex(
        $@"(?<![A-Za-z0-9-])(?:[A-Za-z0-9-]+[.\uFF0E])+[A-Za-z]{{2,}}(?![A-Za-z0-9])(?:[/?#]{UrlCharacters}*)?");
    private static readonly Regex TableRule = SummaryRegex(@"^[ \t]*\|?[ \t]*:?-{3,}:?[ \t]*(?:\|[ \t]*:?-{3,}:?[ \t]*)*\|?[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex HorizontalRule = SummaryRegex(@"^[ \t]*([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex LineLead = SummaryRegex(@"^[ \t]*(?:#{1,6}[ \t]+|>+[ \t]*|[-*+\u2022\u00B7][ \t]+)", RegexOptions.Multiline);
    private static readonly Regex InlineMarkup = SummaryRegex(@"\*+|__|~~|`+");
    private static readonly Regex Whitespace = SummaryRegex(@"\s+");
    private static readonly Regex SpaceBeforePunctuation = SummaryRegex(@"\s+(?=[\uFF0C\u3002\u3001\uFF1B\uFF1A\uFF01\uFF1F\uFF09\u3011\u300B,.;:!?)])");

    /// <summary>
    /// 访客可见的回答摘要：去掉代码块、Markdown 标记、链接与网址后取回答开头的一段，保留原有标点。
    /// 长度不超过原回答的一半、且不超过 119 个字符再加省略号，所以很短的回答也不会被完整公开。
    /// </summary>
    private static string Summary(string answer, bool? brand, bool? competitor)
    {
        var count = Math.Min(119, answer.Trim().EnumerateRunes().Take(238).Count() / 2);
        var preview = "";
        if (count > 0)
        {
            try { preview = string.Concat(PlainOpening(answer).EnumerateRunes().Take(count)).Trim(); }
            // A pathological answer must not fail the whole report; the mention sentence below is still truthful.
            catch (RegexMatchTimeoutException) { preview = ""; }
        }
        if (preview.Length > 0) return preview + "…";
        return (brand, competitor) switch
        {
            (true, true) => "这条回答同时提到了本品牌和竞品。",
            (true, false) => "这条回答提到了本品牌。",
            (false, true) => "这条回答提到了竞品。",
            (false, false) => "这条回答没有提及本品牌或竞品。",
            _ => "已采集回答，暂无可用的品牌提及分析。"
        };
    }

    private static string PlainOpening(string answer)
    {
        var text = answer.Length > SummarySourceLength ? answer[..SummarySourceLength] : answer;
        text = FencedBlock.Replace(text, " ");
        text = MarkdownLink.Replace(text, "$1");
        text = EmailAddress.Replace(text, " ");
        text = SchemeUrl.Replace(text, " ");
        text = BareHost.Replace(text, " ");
        text = TableRule.Replace(text, " ");
        text = HorizontalRule.Replace(text, " ");
        text = LineLead.Replace(text, "");
        text = InlineMarkup.Replace(text, "").Replace('|', ' ');
        text = Whitespace.Replace(text, " ");
        return SpaceBeforePunctuation.Replace(text, "").Trim();
    }
}
