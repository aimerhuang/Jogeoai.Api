using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>信源管理纯规则：自有域名最长匹配（与引用归属同序）、按回答去重的引用统计、备注规范化。不连数据库。</summary>
public sealed class SourceManagementRulesTests
{
    private static readonly (string, OwnedDomainKind)[] Domains =
    [
        ("acme.com", OwnedDomainKind.Primary),
        ("blog.acme.com", OwnedDomainKind.Additional),
        ("www.acme-extra.cn", OwnedDomainKind.Additional),
        ("shop.example.org", OwnedDomainKind.Additional)
    ];

    [Theory]
    [InlineData("acme.com", true, "acme.com")]
    [InlineData("www.acme.com", true, "acme.com")]
    [InlineData("blog.acme.com", false, "blog.acme.com")]
    [InlineData("cdn.blog.acme.com", true, "blog.acme.com")]
    [InlineData("news.acme.com", true, "acme.com")]
    [InlineData("acme-extra.cn", false, "www.acme-extra.cn")]
    [InlineData("m.shop.example.org", true, "shop.example.org")]
    [InlineData("example.org", true, null)]
    [InlineData("cdn.blog.acme.com", false, null)]
    [InlineData("news.acme.com", false, null)]
    [InlineData("notacme.com", true, null)]
    [InlineData("ACME.COM", true, "acme.com")]
    [InlineData("", true, null)]
    [InlineData(null, true, null)]
    public void MatchOwnedDomainPrefersExactThenTheLongestParent(string? host, bool includeSubdomains, string? expected)
        => Assert.Equal(expected, SourceManagementRules.MatchOwnedDomain(host, Domains, includeSubdomains));

    [Fact]
    public void ExactPrimaryWinsOverAnAdditionalDomainWithTheSameCanonicalHost()
    {
        (string, OwnedDomainKind)[] domains = [("www.acme.com", OwnedDomainKind.Additional), ("acme.com", OwnedDomainKind.Primary)];
        Assert.Equal("acme.com", SourceManagementRules.MatchOwnedDomain("acme.com", domains, false));
    }

    [Fact]
    public void AlreadyCanonicalHostsAreNotStrippedAgain()
    {
        (string, OwnedDomainKind)[] domains = [("www.acme.com", OwnedDomainKind.Primary)];
        // A normalized publication URL keeps the second www. of www.www.acme.com; matching must not strip it again.
        Assert.Null(SourceManagementRules.MatchOwnedDomain("www.acme.com", domains, false, alreadyCanonical: true));
        Assert.Equal("www.acme.com", SourceManagementRules.MatchOwnedDomain("acme.com", domains, false, alreadyCanonical: true));
    }

    [Fact]
    public void AggregateCountsEachAnswerOnceAcrossLinks()
    {
        var linkA = Guid.NewGuid();
        var linkB = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var stats = SourceManagementRules.Aggregate(
        [
            new(linkA, shared, "chatgpt", t0.AddDays(2)),
            new(linkB, shared, "chatgpt", t0.AddDays(2)),
            new(linkA, Guid.NewGuid(), "doubao", t0),
            new(linkB, Guid.NewGuid(), "doubao", t0.AddDays(5)),
            new(linkB, Guid.NewGuid(), "chatgpt", t0.AddDays(1))
        ]);
        Assert.Equal(4, stats.CitationCount);
        Assert.Equal([new SourceEngineCount("chatgpt", 2), new SourceEngineCount("doubao", 2)], stats.Engines);
        Assert.Equal(t0, stats.FirstCitedAt);
        Assert.Equal(t0.AddDays(5), stats.LastCitedAt);
        Assert.Same(SourceCitationStats.Empty, SourceManagementRules.Aggregate([]));
    }

    [Fact]
    public void NotesAreTrimmedBlankClearsAndOverLongIsRejected()
    {
        Assert.Equal("官网博客", SourceManagementRules.NormalizeNote("  官网博客 "));
        Assert.Null(SourceManagementRules.NormalizeNote("   "));
        Assert.Null(SourceManagementRules.NormalizeNote(null));
        Assert.Equal(100, SourceManagementRules.NormalizeNote(new string('备', 100))!.Length);
        var error = Assert.Throws<CollectorStoreException>(() => SourceManagementRules.NormalizeNote(new string('备', 101)));
        Assert.Equal(("VALIDATION_FAILED", 400), (error.Code, error.StatusCode));
    }
}
