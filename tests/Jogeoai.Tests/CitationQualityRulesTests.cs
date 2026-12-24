using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>引用要求的判定（Trellis 12-23-domestic-channel-unify，PRD 4.4，design 5.1）：总数、可用数、去重、上限与各平台的搜索结果列表。</summary>
public sealed class CitationQualityRulesTests
{
    private static AppResultCitation Link(int i, string? list = null) => new($"来源 {i}", "站点", $"https://a.example/{i}", list);
    private static AppResultCitation Plain(int i, string? list = null) => new($"无链接 {i}", "站点", null, list);

    private static AppResultCommand Command(params AppResultCitation[] citations)
    {
        var at = new DateTimeOffset(2026, 12, 23, 4, 0, 0, TimeSpan.Zero);
        return new("node", Guid.NewGuid(), 1, "result-key-0001", "rev", at, at, "回答", citations,
            citations.Length > 0 ? AppCitationsStatus.Read : AppCitationsStatus.Absent, null, AppVisibleState.On, AppVisibleState.Off, null,
            "device", "15", null, "pkg", "1.0", null);
    }

    private static CitationQuality Judge(AppResultCommand command, string platform = "doubao", bool web = false, bool atLimit = false)
        => CitationQualityRules.Judge(AppResultRules.Validate(command), platform, web, atLimit);

    [Theory]
    [InlineData(8, 2, CitationVerdict.Qualified)]
    [InlineData(7, 3, CitationVerdict.BelowMinimum)]
    [InlineData(4, 1, CitationVerdict.Qualified)]
    [InlineData(7, 2, CitationVerdict.BelowMinimum)] // 77.8 % is not rounded up
    [InlineData(1, 0, CitationVerdict.Qualified)]
    [InlineData(0, 1, CitationVerdict.BelowMinimum)]
    public void EightOfTenIsEnoughAndNothingIsRounded(int usable, int unusable, CitationVerdict verdict)
    {
        AppResultCitation[] citations = [.. Enumerable.Range(0, usable).Select(i => Link(i)), .. Enumerable.Range(0, unusable).Select(i => Plain(i))];
        Assert.Equal(new CitationQuality(usable + unusable, usable, verdict, CitationBasis.Submitted), Judge(Command(citations)));
        // The same when the unusable ones were not submitted but stated.
        if (usable > 0)
            Assert.Equal(new CitationQuality(usable + unusable, usable, verdict, CitationBasis.Reported),
                Judge(Command(citations[..usable]) with { CitationsDisplayed = usable + unusable }));
    }

    [Fact]
    public void NoSourceIsNoneAndAnUnreadListWithoutATotalIsBelowTheMinimum()
    {
        Assert.Equal(new CitationQuality(0, 0, CitationVerdict.None, CitationBasis.Submitted), Judge(Command()));
        Assert.Equal(new CitationQuality(0, 0, CitationVerdict.None, CitationBasis.Submitted), Judge(Command() with { CitationsStatus = AppCitationsStatus.NotDeclared }));
        Assert.Equal(new CitationQuality(0, 0, CitationVerdict.None, CitationBasis.Reported), Judge(Command() with { CitationsDisplayed = 0 }));
        var unreadable = Command() with { CitationsStatus = AppCitationsStatus.Unreadable, CitationsIssue = "sources_not_read" };
        Assert.Equal(new CitationQuality(null, 0, CitationVerdict.BelowMinimum, CitationBasis.Submitted), Judge(unreadable, "qwen", web: true));
        Assert.Equal(new CitationQuality(12, 0, CitationVerdict.BelowMinimum, CitationBasis.Reported), Judge(unreadable with { CitationsDisplayed = 12 }));
        // The unread panel of DeepSeek and Kimi on the web is a list of search results.
        Assert.Equal(CitationVerdict.None, Judge(unreadable, "kimi", web: true).Verdict);
    }

    [Fact]
    public void ARepeatedSourceCountsOnce()
    {
        // The same address written differently, and the same title and site without one.
        var quality = Judge(Command(new("甲", null, "https://A.example/x", "cited"), new("甲（重复）", "站点", "https://a.example/x", "more"),
            Plain(1, "cited"), Plain(1, "more"), new("无链接 1", "另一站点", null, null)));
        Assert.Equal((3, 1), (quality.Displayed, quality.Usable));
        // An address that cannot be stored is not usable.
        Assert.Equal((2, 1), (Judge(Command(Link(1), new("内网", null, "http://localhost/x", null))) is var q ? (q.Displayed, q.Usable) : default));
    }

    [Fact]
    public void TheTotalIsTheLargerOfTheStatedAndTheSubmittedOne()
    {
        AppResultCitation[] five = [.. Enumerable.Range(0, 5).Select(i => Link(i))];
        Assert.Equal((5, true), Judge(Command(five) with { CitationsDisplayed = 3 }) is var low ? (low.Displayed, low.Qualified) : default);
        Assert.Equal((7, false), Judge(Command(five) with { CitationsDisplayed = 7 }) is var high ? (high.Displayed, high.Qualified) : default);
        // An old collector that knows it submitted only a part: judged by what it submitted, and marked.
        Assert.Equal(new CitationQuality(5, 5, CitationVerdict.Qualified, CitationBasis.SubmittedPartial), Judge(Command(five) with { CitationsPartial = true }));
    }

    [Fact]
    public void SourcesLeftOutByTheSubmissionLimitCountOnlyAtTheLimit()
    {
        var hundred = Command([.. Enumerable.Range(0, 100).Select(i => Link(i))]);
        Assert.Equal(new CitationQuality(130, 130, CitationVerdict.Qualified, CitationBasis.Reported),
            Judge(hundred with { CitationsDisplayed = 130, CitationsOmitted = 30 }, atLimit: true));
        Assert.Equal(new CitationQuality(130, 100, CitationVerdict.BelowMinimum, CitationBasis.Reported), Judge(hundred with { CitationsDisplayed = 130 }, atLimit: true));
        // Below the limit nothing can have been left out for it.
        Assert.Equal(new CitationQuality(10, 1, CitationVerdict.BelowMinimum, CitationBasis.Reported),
            Judge(Command(Link(1)) with { CitationsDisplayed = 10, CitationsOmitted = 9 }));
    }

    [Fact]
    public void SearchResultsAreLeftOutOnlyOnTheWebOfDeepSeekAndKimi()
    {
        var panelOnly = Command(Link(1, "search_results"), Link(2, "search_results"));
        var both = Command(Link(1, "inline"), Plain(2, "search_results"), Plain(3, "search_results"));
        foreach (var platform in AppChannelDefinition.Platforms.Select(p => p.Code))
        {
            var excluded = platform is "deepseek" or "kimi";
            Assert.Equal(excluded, CitationQualityRules.ExcludesSearchResults(platform, webTask: true));
            Assert.Equal(excluded ? CitationVerdict.None : CitationVerdict.Qualified, Judge(panelOnly, platform, web: true).Verdict);
            Assert.Equal(excluded ? CitationVerdict.Qualified : CitationVerdict.BelowMinimum, Judge(both, platform, web: true).Verdict);
            Assert.Equal(excluded ? 1 : 3, CitationQualityRules.Counted(both.Citations, platform, webTask: true).Count);
            // App tasks, DeepSeek's included: every submitted source counts, whatever its list is called.
            Assert.False(CitationQualityRules.ExcludesSearchResults(platform, webTask: false));
            Assert.Equal((2, CitationVerdict.Qualified), Judge(panelOnly, platform) is var app ? (app.Usable, app.Verdict) : default);
        }
    }

    [Theory]
    [InlineData(null, null, CitationVerdict.BelowMinimum)]
    [InlineData(null, AppFailureDetail.CitationListPartial, CitationVerdict.BelowMinimum)]
    [InlineData(null, AppFailureDetail.NoCitations, CitationVerdict.None)]
    [InlineData(0, null, CitationVerdict.None)]
    [InlineData(10, AppFailureDetail.CitationUrlMissing, CitationVerdict.BelowMinimum)]
    public void AReportedFailureIsNoneOnlyWhenNothingWasShown(int? displayed, AppFailureDetail? detail, CitationVerdict verdict)
        => Assert.Equal(verdict, CitationQualityRules.FailureVerdict(displayed, detail));

    [Fact]
    public void TheReportedCountsAreBounded()
    {
        foreach (var count in new int?[] { null, 0, 10_000 }) Assert.True(CitationQualityRules.IsValidCount(count));
        foreach (var count in new int?[] { -1, 10_001 })
        {
            Assert.False(CitationQualityRules.IsValidCount(count));
            foreach (var command in new[] { Command(Link(1)) with { CitationsDisplayed = count }, Command(Link(1)) with { CitationsOmitted = count } })
                Assert.Equal((AppResultRules.InvalidCode, 400), Assert.Throws<CollectorStoreException>(() => AppResultRules.Validate(command)) is var e
                    ? (e.Code, e.StatusCode) : default);
        }
        Assert.Equal((80, 1), (CitationQualityRules.MinUsablePercent, CitationQualityRules.Version));
        // The stored names (093: citation_verdict VARCHAR(16), citation_basis VARCHAR(20)).
        Assert.Equal(["qualified", "none", "below_minimum"], AppContractNames.All<CitationVerdict>());
        Assert.Equal(["reported", "submitted", "submitted_partial", "collector"], AppContractNames.All<CitationBasis>());
    }
}
