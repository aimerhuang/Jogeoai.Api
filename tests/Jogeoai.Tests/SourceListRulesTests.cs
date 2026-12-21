using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>信源清单纯规则：筛选校验、平台收窄、分段计数、排序空值在后、游标作用域。</summary>
public sealed class SourceListRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 4, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    [Theory]
    [InlineData("sort", "created_desc")]
    [InlineData("ownership", "mine")]
    [InlineData("sourceKind", "manual")]
    [InlineData("lastCitedDays", "14")]
    [InlineData("limit", "0")]
    [InlineData("limit", "101")]
    [InlineData("engine", "chat gpt")]
    [InlineData("collectionScope", "desktop")]
    [InlineData("q", "long")]
    public void InvalidFiltersAreRejected(string field, string value)
    {
        var filter = field switch
        {
            "sort" => new SourceListFilter(Sort: value),
            "ownership" => new SourceListFilter(Ownership: value),
            "sourceKind" => new SourceListFilter(SourceKind: value),
            "lastCitedDays" => new SourceListFilter(LastCitedDays: int.Parse(value)),
            "limit" => new SourceListFilter(Limit: int.Parse(value)),
            "engine" => new SourceListFilter(Engine: value),
            "collectionScope" => new SourceListFilter(CollectionScope: value),
            _ => new SourceListFilter(Query: new string('a', 201))
        };
        var error = Assert.Throws<CollectorStoreException>(() => SourceListRules.Normalize(filter));
        Assert.Equal(("INVALID_FILTER", 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public void NormalizeAppliesDefaultsAndLowercases()
    {
        var filter = SourceListRules.Normalize(new SourceListFilter(Query: "  知乎  ", Engine: " ChatGPT ", Ownership: "OWNED",
            SourceKind: "Published_Import", Sort: " ", CollectionScope: "ALL"));
        Assert.Equal(("知乎", "chatgpt", "owned", "published_import", "last_cited_desc", "all"),
            (filter.Query, filter.Engine, filter.Ownership, filter.SourceKind, filter.Sort, filter.CollectionScope));
    }

    [Fact]
    public void EngineFilterDropsOtherRowsAndNarrowsStatsWhileTotalsStayUnfiltered()
    {
        var rows = new[]
        {
            Row(1, engines: [Stats("chatgpt", 3, -10, -2), Stats("doubao", 2, -5, -1)]),
            Row(2, engines: [Stats("doubao", 1, -3, -3)]),
            Row(3)
        };
        var page = Build(rows, new SourceListFilter(Engine: "chatgpt"));
        var item = Assert.Single(page.Items);
        Assert.Equal((Id(1), 3L, "chatgpt"), (item.LinkId, item.CitationCount, Assert.Single(item.Engines).Engine));
        Assert.Equal(Now.AddDays(-10), item.FirstCitedAt);
        Assert.Equal(Now.AddDays(-2), item.LastCitedAt);
        Assert.Equal(new SourceListCounts(1, 1, 0), page.Counts);
        Assert.Equal((3L, 2L), (page.TotalLinks, page.CitedLinks));

        var all = Build(rows, new SourceListFilter());
        var first = all.Items.Single(view => view.LinkId == Id(1));
        Assert.Equal(5L, first.CitationCount);
        Assert.Equal(["chatgpt", "doubao"], first.Engines.Select(e => e.Engine));
        Assert.Equal(Now.AddDays(-1), first.LastCitedAt);
        Assert.Equal(new SourceListCounts(3, 2, 1), all.Counts);
    }

    [Fact]
    public void CitedOwnershipKindAndQueryFiltersFeedTheCounts()
    {
        var rows = new[]
        {
            Row(1, title: "扫地机器人评测", owned: true, domain: "acme.test", engines: [Stats("chatgpt", 1, -1, -1)]),
            Row(2, url: "https://zhihu.com/p/2", kind: ArticleSourceKind.CitationDiscovered),
            Row(3, owned: true, domain: "acme.test", kind: ArticleSourceKind.AiGenerated, engines: [Stats("doubao", 2, -40, -35)]),
            Row(4, owned: false, domain: "acme.test")
        };
        var owned = Build(rows, new SourceListFilter(Ownership: "owned"));
        Assert.Equal(new SourceListCounts(2, 2, 0), owned.Counts);
        Assert.All(owned.Items, item => Assert.Equal("acme.test", item.MatchedDomain));
        var external = Build(rows, new SourceListFilter(Ownership: "external"));
        Assert.Equal(new[] { Id(2), Id(4) }.Order(), external.Items.Select(item => item.LinkId).Order());
        Assert.Null(external.Items.Single(item => item.LinkId == Id(4)).MatchedDomain); // not owned: domain hidden
        Assert.Equal(Id(2), Assert.Single(Build(rows, new SourceListFilter(SourceKind: "citation_discovered")).Items).LinkId);
        Assert.Equal(Id(1), Assert.Single(Build(rows, new SourceListFilter(Query: "机器人")).Items).LinkId);
        Assert.Equal(Id(2), Assert.Single(Build(rows, new SourceListFilter(Query: "ZHIHU.com")).Items).LinkId);
        var uncited = Build(rows, new SourceListFilter(Cited: false));
        Assert.Equal(new SourceListCounts(4, 2, 2), uncited.Counts);
        Assert.Equal(2, uncited.Items.Count);
        // lastCitedDays uses site-local natural days: row 3 was last cited 35 days ago.
        Assert.Equal(Id(1), Assert.Single(Build(rows, new SourceListFilter(LastCitedDays: 30)).Items).LinkId);
        Assert.Equal(2, Build(rows, new SourceListFilter(LastCitedDays: 90)).Items.Count);
    }

    [Fact]
    public void DateQueryMatchesSiteLocalPublishedOrCitedDates()
    {
        // 2026-12-10 16:30 UTC is 2026-12-11 in Shanghai.
        var cited = new DateTimeOffset(2026, 12, 10, 16, 30, 0, TimeSpan.Zero);
        var rows = new[]
        {
            Row(1, engines: [new SourceEngineStats("chatgpt", 1, cited, cited)]),
            Row(2, published: new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero)),
            Row(3, published: new DateTimeOffset(2026, 12, 9, 16, 0, 0, TimeSpan.Zero))
        };
        var page = Build(rows, new SourceListFilter(Query: "2026-12-11"));
        Assert.Equal(new[] { Id(1), Id(2) }.Order(), page.Items.Select(item => item.LinkId).Order());
    }

    [Theory]
    [InlineData("last_cited_desc", new[] { 2, 1, 4, 3 })]
    [InlineData("last_cited_asc", new[] { 1, 2, 4, 3 })]
    [InlineData("first_cited_desc", new[] { 2, 1, 4, 3 })]
    [InlineData("citation_desc", new[] { 1, 2, 4, 3 })]
    [InlineData("citation_asc", new[] { 4, 3, 2, 1 })]
    [InlineData("published_desc", new[] { 4, 1, 3, 2 })]
    [InlineData("published_asc", new[] { 1, 4, 3, 2 })]
    public void SortsPutNullsLastAndTieBreakOnNewerLinks(string sort, int[] expected)
    {
        // Row 3 and 4 are uncited; 4 is newer than 3. Rows 2 and 3 have no published date.
        var rows = new[]
        {
            Row(1, created: -40, published: Now.AddDays(-30), engines: [Stats("chatgpt", 5, -20, -10)]),
            Row(2, created: -30, engines: [Stats("chatgpt", 2, -8, -3)]),
            Row(3, created: -20),
            Row(4, created: -10, published: Now.AddDays(-1))
        };
        var page = Build(rows, new SourceListFilter(Sort: sort));
        Assert.Equal(expected.Select(Id), page.Items.Select(item => item.LinkId));
    }

    [Fact]
    public void CursorPagesThroughEveryRowOnceAndIsBoundToTheFilter()
    {
        var rows = Enumerable.Range(1, 7).Select(index => Row(index, created: -index,
            engines: index % 3 == 0 ? [] : [Stats("chatgpt", index % 2 + 1, -index, -index)])).ToArray();
        foreach (var sort in SourceListRules.Sorts)
        {
            var seen = new List<Guid>();
            string? cursor = null;
            do
            {
                var page = Build(rows, new SourceListFilter(Sort: sort, Limit: 3, Cursor: cursor));
                seen.AddRange(page.Items.Select(item => item.LinkId));
                cursor = page.NextCursor;
            } while (cursor is not null);
            Assert.Equal(Build(rows, new SourceListFilter(Sort: sort, Limit: 100)).Items.Select(item => item.LinkId), seen);
        }
        var firstPage = Build(rows, new SourceListFilter(Limit: 2));
        Assert.NotNull(firstPage.NextCursor);
        foreach (var other in new[]
                 {
                     new SourceListFilter(Limit: 2, Cursor: firstPage.NextCursor, Sort: "citation_desc"),
                     new SourceListFilter(Limit: 2, Cursor: firstPage.NextCursor, Cited: true),
                     new SourceListFilter(Limit: 2, Cursor: firstPage.NextCursor, Engine: "chatgpt"),
                     new SourceListFilter(Limit: 2, Cursor: "not-a-cursor")
                 })
        {
            var error = Assert.Throws<CollectorStoreException>(() => Build(rows, other));
            Assert.Equal(("INVALID_CURSOR", 400), (error.Code, error.StatusCode));
        }
        // limit is not part of the scope.
        Assert.Equal(3, Build(rows, new SourceListFilter(Limit: 3, Cursor: firstPage.NextCursor)).Items.Count);
    }

    [Fact]
    public void CanEditIsPassedThrough()
    {
        Assert.False(SourceListRules.BuildPage([Row(1)], SourceListRules.Normalize(new SourceListFilter()), Shanghai, Now, false).Items[0].CanEdit);
        Assert.True(Build([Row(1)], new SourceListFilter()).Items[0].CanEdit);
    }

    private static SourceListPage Build(IReadOnlyList<SourceListRow> rows, SourceListFilter filter)
        => SourceListRules.BuildPage(rows, SourceListRules.Normalize(filter), Shanghai, Now, true);

    private static Guid Id(int index) => new($"00000000-0000-0000-0000-{index:D12}");

    private static SourceEngineStats Stats(string engine, long count, int firstDays, int lastDays)
        => new(engine, count, Now.AddDays(firstDays), Now.AddDays(lastDays));

    private static SourceListRow Row(int index, string? title = null, string? url = null, bool owned = false, string? domain = null,
        ArticleSourceKind kind = ArticleSourceKind.PublishedImport, int created = -1, DateTimeOffset? published = null,
        SourceEngineStats[]? engines = null)
    {
        var link = url ?? $"https://acme.test/p/{index}";
        return new SourceListRow(Id(index), Guid.NewGuid(), link, link, new string((char)('a' + index % 6), 64), title ?? $"文章 {index}",
            kind, owned, domain, published, ArticleMonitorStatus.Active, Now.AddDays(created), engines ?? []);
    }
}
