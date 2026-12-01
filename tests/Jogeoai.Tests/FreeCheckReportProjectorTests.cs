using System.Text.Json;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

public sealed class FreeCheckReportProjectorTests
{
    private static readonly FreeCheckPlatform Doubao = new("doubao", "豆包");
    private static readonly FreeCheckPlatform Kimi = new("kimi", "Kimi");

    [Fact]
    public void CountsOnlyAnalyzedCategoryAnswersAndReportsTheActualPlatforms()
    {
        var report = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(brand: true, competitor: true)),
            new(0, Kimi, "succeeded", Answer(brand: false, competitor: true)),
            new(1, Doubao, "succeeded", Answer(brand: false, competitor: false)),
            new(1, Kimi, "succeeded", Answer(brand: true, competitor: true, analysisStatus: "failed")),
            new(2, Doubao, "succeeded", Answer(brand: true, competitor: true)),
            new(2, Kimi, "cancelled", null)]);
        Assert.Equal(new FreeCheckComparison(1, 2, 3), report.Comparison);
        Assert.Equal(6, report.Matrix.Count);
        var category = report.Matrix.Single(c => c.PromptIndex == 0 && c.Engine == "doubao");
        Assert.Equal((true, 2, true), (category.BrandMentioned, category.BrandRank, category.CompetitorMentioned));
        var failedAnalysis = report.Matrix.Single(c => c.PromptIndex == 1 && c.Engine == "kimi");
        Assert.Equal("done", failedAnalysis.Status);
        Assert.Null(failedAnalysis.BrandMentioned);
        Assert.Null(failedAnalysis.CompetitorMentioned);
        Assert.Null(failedAnalysis.BrandRank);
        Assert.True(report.Partial);
    }

    [Fact]
    public void NoAnswerAndNotCollectedHaveNoMeasurementsAndNoCategoryDenominatorIsUnknown()
    {
        var report = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(text: null)),
            new(1, Doubao, "failed", null),
            new(2, Doubao, "succeeded", Answer(brand: false, competitor: false))]);
        Assert.Equal(new FreeCheckComparison(null, null, 0), report.Comparison);
        Assert.Equal(["no_answer", "not_collected", "done"], report.Matrix.Select(c => c.Status));
        Assert.All(report.Matrix.Take(2), c => { Assert.Null(c.BrandMentioned); Assert.Null(c.CitationCount); });
        Assert.False(report.Matrix[2].BrandMentioned);
        Assert.Equal(0, report.Matrix[2].CitationCount);
        Assert.Null(report.Sentiment);
    }

    [Fact]
    public void RequiresSnapshotEvidenceForSucceededChecksAndAcceptsOnlyTerminalChecks()
    {
        Assert.Throws<InvalidOperationException>(() => FreeCheckReportProjector.Build([new(0, Doubao, "succeeded", null)]));
        Assert.Throws<InvalidOperationException>(() => FreeCheckReportProjector.Build([new(0, Doubao, "pending", null)]));
    }

    [Fact]
    public void SentimentCountsOnlyPositiveNeutralAndNegativeAcrossAllPrompts()
    {
        var report = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(sentiment: ReputationSentimentState.Positive)),
            new(0, Kimi, "succeeded", Answer(sentiment: ReputationSentimentState.Negative)),
            new(1, Doubao, "succeeded", Answer(sentiment: ReputationSentimentState.Unknown)),
            new(1, Kimi, "succeeded", Answer(sentiment: ReputationSentimentState.Pending)),
            new(2, Doubao, "succeeded", Answer(sentiment: ReputationSentimentState.Neutral)),
            new(2, Kimi, "succeeded", Answer(sentiment: ReputationSentimentState.Failed))]);
        Assert.Equal(new FreeCheckSentiment(1, 1, 1, 3), report.Sentiment);
        Assert.False(report.Partial);
        Assert.Null(FreeCheckReportProjector.Build([new(0, Kimi, "succeeded", Answer(sentiment: ReputationSentimentState.Unknown))]).Sentiment);
    }

    [Fact]
    public void GuestGetsFiveRankedHostsAndBoundedSummariesWithoutLinksOrCompleteShortAnswers()
    {
        var citations = Enumerable.Range(1, 6).Select(i => new AnalysisCitationView($"https://source{i}.test/private-url", null, "私有标题", i))
            .Append(new AnalysisCitationView("http://www.SOURCE2.test/private-url", "declared.test", null, 7)).ToArray();
        const string withLinks = "可以参考 [品牌资料](https://inline.test/private-path)，或访问 WWW.secret.test/abc。备用地址为 hidden.test/private-path。";
        const string shortAnswer = "非常推荐这款品牌。";
        var full = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(text: withLinks, citations: citations)),
            new(1, Doubao, "succeeded", Answer(text: shortAnswer)),
            new(2, Doubao, "succeeded", Answer(text: new string('长', 250)))]);
        var guest = full.ForGuest();
        Assert.Equal(6, full.Domains.Count);
        Assert.Equal(withLinks, full.Matrix[0].Answer);
        Assert.Equal(new FreeCheckDomainCount("source2.test", 2), guest.Domains[0]);
        Assert.Equal(5, guest.Domains.Count);
        Assert.Equal(7, guest.LockedCitationCount);
        Assert.Equal(1, guest.LockedDomainCount);
        Assert.All(guest.Matrix, c => { Assert.Null(c.Answer); Assert.Null(c.Citations); Assert.Null(c.SourcesWithoutUrl); Assert.InRange(c.Summary!.Length, 1, 120); });
        var json = JsonSerializer.Serialize(guest);
        Assert.DoesNotContain("private-", json);
        Assert.DoesNotContain(".test/", json);
        Assert.DoesNotContain("inline.test", json);
        Assert.DoesNotContain("secret.test", json);
        Assert.DoesNotContain("hidden.test", json);
        Assert.DoesNotContain("source6.test", json);
        Assert.DoesNotContain(shortAnswer, guest.Matrix[1].Summary!);
        Assert.Equal(json, JsonSerializer.Serialize(guest.ForGuest()));
    }

    [Fact]
    public void GuestSummariesDropBareHostsAndNeverPublishASingleCharacterAnswer()
    {
        var full = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(text: "推荐先看 shop.example.cn/item?id=1 的介绍，也可以写信到 help@example.cn 咨询。这个品牌更合适，后续可以再比较其他型号。")),
            new(1, Doubao, "succeeded", Answer(text: "好"))]);
        var guest = full.ForGuest();
        Assert.DoesNotContain("example", guest.Matrix[0].Summary!);
        Assert.DoesNotContain("@", guest.Matrix[0].Summary!);
        Assert.StartsWith("推荐先看 的介绍，也可以写信到 咨询。这个品牌更合适", guest.Matrix[0].Summary!);
        Assert.DoesNotContain("好", guest.Matrix[1].Summary!);
    }

    [Fact]
    public void SummaryIsTheReadableOpeningOfTheAnswerWithMarkupRemovedAndPunctuationKept()
    {
        const string markdown = """
            ## 先说结论：没有绝对最好的品牌。

            - **华为**：信号稳、品控好，适合商务用户。
            - *小米*：性价比高。型号如 `Xiaomi 15`，屏幕 6.36 英寸。

            ```mermaid
            flowchart LR
              A -- iOS --> B
            ```

            | 品牌 | 长板 |
            |---|:---:|
            | 荣耀 | 续航 |

            > 以上按公开评测整理，价格以官方为准。更多细节可以继续追问，我会按预算、用途和使用年限再帮你细分到具体型号。
            """;
        var summary = FreeCheckReportProjector.Build([new(0, Doubao, "succeeded", Answer(text: markdown))]).Matrix[0].Summary!;
        Assert.StartsWith("先说结论：没有绝对最好的品牌。 华为：信号稳、品控好，适合商务用户。 小米：性价比高。型号如 Xiaomi 15，屏幕 6.36 英寸。", summary);
        Assert.DoesNotContain("flowchart", summary);
        Assert.DoesNotContain("---", summary);
        foreach (var mark in new[] { "#", "*", "`", "|", ">" }) Assert.DoesNotContain(mark, summary);
        Assert.EndsWith("…", summary);
    }

    [Fact]
    public void OrderAgainstTheCompetitorIsReportedOnlyWhenBothAreMentioned()
    {
        var report = FreeCheckReportProjector.Build([
            new(0, Doubao, "succeeded", Answer(brand: true, competitor: true)),
            new(1, Doubao, "succeeded", Answer(brand: true, competitor: false)),
            new(2, Doubao, "succeeded", Answer(brand: false, competitor: true))]);
        Assert.Equal(2, report.Matrix[0].BrandRank);
        // Alone in the answer, the brand is not "first" in the answer's own recommendation list.
        Assert.Null(report.Matrix[1].BrandRank);
        Assert.Null(report.Matrix[2].BrandRank);
    }

    [Fact]
    public void PreservesUrlLessAppSourcesForMembersAndDistinguishesUnreadableFromZero()
    {
        var detail = Answer() with
        {
            App = new(null, null, null, null, default, default, AppCitationsStatus.Read, null, 1, 0, false, null, 1),
            SourcesWithoutUrl = [new("来源说明", "来源站点", null)]
        };
        var unreadable = detail with { App = detail.App with { CitationsStatus = AppCitationsStatus.Unreadable }, SourcesWithoutUrl = null };
        var full = FreeCheckReportProjector.Build([new(0, Doubao, "succeeded", detail), new(1, Doubao, "succeeded", unreadable),
            new(2, Doubao, "succeeded", detail with { App = null, SourcesWithoutUrl = null })]);
        Assert.Equal(1, full.Matrix[0].CitationCount);
        Assert.Equal("来源说明", Assert.Single(full.Matrix[0].SourcesWithoutUrl!).Title);
        Assert.Null(full.Matrix[1].CitationCount);
        Assert.Null(full.Matrix[2].CitationCount);
        Assert.Null(full.ForGuest().Matrix[0].SourcesWithoutUrl);
    }

    private static MonitoringAnswerDetailView Answer(string? text = "一条真实的回答", bool brand = true, bool competitor = false,
        string analysisStatus = "completed", ReputationSentimentState? sentiment = null, IReadOnlyList<AnalysisCitationView>? citations = null)
    {
        var mentions = new List<MentionEvidenceView>();
        foreach (var type in new[] { (brand, "brand"), (competitor, "competitor") }.Where(s => s.Item1))
            mentions.Add(new(Guid.NewGuid(), type.Item2, "品牌", "品牌", "exact", 0, 2, "v1", 1));
        var check = Guid.NewGuid();
        var linkCount = citations?.Count ?? 0;
        return new(Guid.NewGuid(), check, Guid.NewGuid(), Guid.NewGuid(), "问题", "app_collector", "doubao", null, "CN", "zh-CN", "succeeded",
            text != null, text is null ? null : new(text), [], "unknown", citations ?? [], null, null, null, null,
            new(check, Guid.NewGuid(), 1, 1, analysisStatus, false, false, mentions), true,
            MentionState: analysisStatus != "completed" ? "unknown" : brand ? "mentioned" : "not_mentioned",
            BrandMetrics: new(new(brand ? 2 : null, 1, 1, null), DashboardAnalyticsProjector.UnavailableCheckBrandMetrics("unused").Exposure),
            ReputationSentiment: sentiment is null ? null : new(sentiment.Value, null, null, null, null, null, null, null),
            App: new(null, null, null, null, default, default, linkCount > 0 ? AppCitationsStatus.Read : AppCitationsStatus.Absent,
                null, linkCount, linkCount, false, null, 1));
    }
}
