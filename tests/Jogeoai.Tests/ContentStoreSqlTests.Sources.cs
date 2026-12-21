using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 信源清单与信源导入（隔离库 JOGEOAI_CONTENT_TEST_CONNECTION）：不限区间的引用口径（发布前、停用链接、归档文章、追踪窗口外不计）、
/// 分段计数、平台 / 最近被引 / 归属 / 搜索筛选、排序空值在后、游标；导入预览不写库、确认的发布日期与 30 天回溯窗口、幂等重放与 409、
/// already_tracked 与 reactivate。
/// </summary>
public sealed partial class ContentStoreSqlTests
{
    [ContentMySqlFact]
    public async Task SourceListCountsAllHistoryWithinLinkLifetimeAndFiltersSortsAndPages()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var published = now.AddDays(-20);
            var article = await f.ArticleAsync("平台生成文章", now.AddDays(-30), withVersion: true, monitor: "active");
            var owned = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/s/1", PublishedAt: published));
            var external = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://www.zhihu.com/s/2", PublishedAt: published));
            var extra = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://www.acme-extra.test/u", PublishedAt: published));
            var disabled = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/old", PublishedAt: published));
            await f.Store.DisablePublicationLinkAsync(f.Tenant, f.Site, article, disabled.LinkId, f.User);
            var archived = await f.ArticleAsync("已归档", now.AddDays(-30), withVersion: true, monitor: "active");
            var archivedLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, archived, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/archived", PublishedAt: published));
            await f.Store.SetArchivedAsync(f.Tenant, f.Site, archived, f.User, true);

            await f.CheckAsync(now.AddDays(-10), "chatgpt", external.UrlHash);
            await f.CheckAsync(now.AddDays(-5), "chatgpt", owned.UrlHash);
            await f.CheckAsync(now.AddDays(-2), "doubao", owned.UrlHash);
            await f.CheckAsync(now.AddDays(-25), "doubao", owned.UrlHash, external.UrlHash); // before publication
            await f.CheckAsync(now.AddDays(-1), "doubao", disabled.UrlHash, archivedLink.UrlHash); // inactive sources

            var page = await f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(), canEdit: true);
            Assert.Equal((3L, 2L, new SourceListCounts(3, 2, 1)), (page.TotalLinks, page.CitedLinks, page.Counts));
            Assert.Equal([owned.LinkId, external.LinkId, extra.LinkId], page.Items.Select(item => item.LinkId)); // last_cited_desc, nulls last
            var first = page.Items[0];
            Assert.Equal((article, owned.UrlOriginal, owned.UrlHash, "平台生成文章", ArticleSourceKind.AiGenerated, true, "acme-content.test"),
                (first.ArticleId, first.Url, first.UrlHash, first.Title, first.SourceKind, first.OwnershipMatch, first.MatchedDomain));
            Assert.Equal((2L, ArticleMonitorStatus.Active, true), (first.CitationCount, first.MonitorStatus, first.CanEdit));
            Assert.Equal([new SourceEngineCount("chatgpt", 1), new SourceEngineCount("doubao", 1)], first.Engines);
            AssertClose(now.AddDays(-5), first.FirstCitedAt!.Value);
            AssertClose(now.AddDays(-2), first.LastCitedAt!.Value);
            AssertClose(published, first.PublishedAt!.Value);
            var second = page.Items[1];
            Assert.Equal((false, (string?)null, 1L), (second.OwnershipMatch, second.MatchedDomain, second.CitationCount));
            var third = page.Items[2];
            Assert.Equal(("www.acme-extra.test", 0L, (DateTimeOffset?)null), (third.MatchedDomain, third.CitationCount, third.LastCitedAt));

            async Task<Guid[]> Ids(SourceListFilter filter)
                => (await f.Store.ListSourcesAsync(f.Tenant, f.Site, filter, false)).Items.Select(item => item.LinkId).ToArray();
            var doubao = await f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(Engine: "DouBao"), false);
            Assert.Equal((owned.LinkId, 1L, new SourceListCounts(1, 1, 0), 3L), (Assert.Single(doubao.Items).LinkId,
                doubao.Items[0].CitationCount, doubao.Counts, doubao.TotalLinks));
            Assert.False(doubao.Items[0].CanEdit);
            Assert.Equal([owned.LinkId], await Ids(new SourceListFilter(LastCitedDays: 7)));
            Assert.Equal([owned.LinkId, external.LinkId], await Ids(new SourceListFilter(LastCitedDays: 30)));
            Assert.Equal([owned.LinkId, extra.LinkId], await Ids(new SourceListFilter(Ownership: "owned")));
            Assert.Equal([external.LinkId], await Ids(new SourceListFilter(Ownership: "external")));
            Assert.Equal([external.LinkId], await Ids(new SourceListFilter(Query: "ZHIHU")));
            Assert.Equal([extra.LinkId], await Ids(new SourceListFilter(Cited: false)));
            Assert.Empty(await Ids(new SourceListFilter(SourceKind: "published_import")));
            var day = now.AddDays(-5).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Assert.Contains(owned.LinkId, await Ids(new SourceListFilter(Query: day)));
            Assert.Equal([external.LinkId, owned.LinkId, extra.LinkId], await Ids(new SourceListFilter(Sort: "last_cited_asc")));
            Assert.Equal([owned.LinkId, external.LinkId, extra.LinkId], await Ids(new SourceListFilter(Sort: "citation_desc")));

            var paged = new List<Guid>();
            string? cursor = null;
            do
            {
                var next = await f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(Limit: 1, Cursor: cursor), true);
                paged.AddRange(next.Items.Select(item => item.LinkId));
                cursor = next.NextCursor;
            } while (cursor is not null);
            Assert.Equal(page.Items.Select(item => item.LinkId), paged);
            var firstPage = await f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(Limit: 1), true);
            await AssertCodeAsync("INVALID_CURSOR", 400, () => f.Store.ListSourcesAsync(f.Tenant, f.Site,
                new SourceListFilter(Limit: 1, Cursor: firstPage.NextCursor, Ownership: "owned"), true));

            await AssertCodeAsync("INVALID_FILTER", 400, () => f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(Sort: "created_desc"), true));
            await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => f.Store.ListSourcesAsync(f.Tenant, Guid.NewGuid(), new SourceListFilter(), true));
        }
        finally
        {
            await f.CleanupAsync();
        }
    }

    [ContentMySqlFact]
    public async Task SourceImportPreviewWritesNothingAndConfirmWritesPublishedDateBackfillAndIsIdempotent()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(now.UtcDateTime); // fixture brand uses UTC
            string Date(int daysAgo) => today.AddDays(-daysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var generated = await f.ArticleAsync("生成文章", now.AddDays(-3), withVersion: true, monitor: "active");
            var tracked = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, generated, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/tracked"));
            var removed = await f.Store.MarkOwnedUrlAsync(f.Tenant, f.Site, f.User, "https://news.example.org/removed", "曾经的信源");
            await f.Store.UnmarkOwnedUrlAsync(f.Tenant, f.Site, f.User, removed.UrlHash);

            SourceImportRow[] rows =
            [
                new("https://acme-content.test/import/a", "导入标题", Date(15)),
                new("https://news.example.org/b?utm_source=x"),
                new("https://www.acme-content.test/import/a#top", "重复"),
                new("not a url"),
                new("https://acme-content.test/tracked"),
                new("https://news.example.org/removed", null, Date(3)),
                new("https://news.example.org/future", null, Date(-1))
            ];
            var articlesBefore = await CountAsync(f, "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant);");
            var preview = await f.Store.PreviewSourceImportAsync(f.Tenant, f.Site, rows);
            Assert.Equal(
            [
                SourceImportRowStatus.Ok, SourceImportRowStatus.Ok, SourceImportRowStatus.DuplicateInBatch, SourceImportRowStatus.InvalidUrl,
                SourceImportRowStatus.AlreadyTracked, SourceImportRowStatus.Reactivate, SourceImportRowStatus.InvalidDate
            ], preview.Items.Select(item => item.Status));
            Assert.Equal((7, 2, 1, 1, 1, 2), (preview.TotalCount, preview.OkCount, preview.ReactivateCount, preview.AlreadyTrackedCount,
                preview.DuplicateCount, preview.InvalidCount));
            Assert.Equal((generated, removed.ArticleId), (preview.Items[4].ArticleId, preview.Items[5].ArticleId));
            Assert.Equal(articlesBefore, await CountAsync(f, "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant);"));
            Assert.Equal(0L, await CountAsync(f, "SELECT COUNT(*) FROM article_import_previews WHERE tenant_id=UUID_TO_BIN(@tenant);"));
            await AssertCodeAsync("IMPORT_LIMIT", 400, () => f.Store.PreviewSourceImportAsync(f.Tenant, f.Site, []));

            // Confirm: key required, stale hash 409, nothing written on failure.
            await AssertCodeAsync("IDEMPOTENCY_KEY_REQUIRED", 400, () => f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User,
                new SourceImportConfirmRequest(rows, preview.RequestHash), " "));
            await AssertCodeAsync("IMPORT_PREVIEW_STALE", 409, () => f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User,
                new SourceImportConfirmRequest(rows[..2], preview.RequestHash), "stale-key"));
            Assert.Equal(articlesBefore, await CountAsync(f, "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant);"));

            var key = $"import-{Guid.NewGuid():N}";
            var result = await f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User, new SourceImportConfirmRequest(rows, preview.RequestHash), key);
            Assert.Equal((2, 1, 4, preview.RequestHash), (result.CreatedCount, result.ReactivatedCount, result.SkippedCount, result.RequestHash));
            Assert.Equal(
            [
                SourceImportOutcome.Created, SourceImportOutcome.Created, SourceImportOutcome.Skipped, SourceImportOutcome.Skipped,
                SourceImportOutcome.Skipped, SourceImportOutcome.Reactivated, SourceImportOutcome.Skipped
            ], result.Items.Select(item => item.Outcome));
            Assert.Equal((SourceImportRowStatus.AlreadyTracked, (Guid?)generated), (result.Items[4].Status, result.Items[4].ArticleId));

            var titled = (await f.Store.GetArticleAsync(f.Tenant, f.Site, result.Items[0].ArticleId!.Value))!;
            Assert.Equal((ArticleSourceKind.PublishedImport, ArticleMonitorStatus.Active, "导入标题"),
                (titled.Article.SourceKind, titled.Article.MonitorStatus, titled.Article.Title));
            var titledLink = Assert.Single(titled.PublicationLinks);
            var publishedAt = new DateTimeOffset(today.AddDays(-15).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            Assert.Equal((publishedAt, ContentStore.OwnedUrlReadStatus, (bool?)true), (titledLink.PublishedAt, titledLink.ReadStatus, titledLink.OwnershipMatch));
            AssertClose(publishedAt, await WindowFromAsync(f, titled.Article.ArticleId));

            var untitled = (await f.Store.GetArticleAsync(f.Tenant, f.Site, result.Items[1].ArticleId!.Value))!;
            var untitledLink = Assert.Single(untitled.PublicationLinks);
            Assert.Equal(("https://news.example.org/b", "pending", (DateTimeOffset?)null, (bool?)false),
                (untitled.Article.Title, untitledLink.ReadStatus, untitledLink.PublishedAt, untitledLink.OwnershipMatch));
            Assert.True((await WindowFromAsync(f, untitled.Article.ArticleId) - now).Duration() < TimeSpan.FromMinutes(1));

            var reactivated = (await f.Store.GetArticleAsync(f.Tenant, f.Site, removed.ArticleId!.Value))!;
            Assert.Equal((ArticleStatus.Active, "曾经的信源"), (reactivated.Article.Status, reactivated.Article.Title));
            Assert.Equal(new DateTimeOffset(today.AddDays(-3).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                Assert.Single(reactivated.PublicationLinks).PublishedAt);

            // Replay: same key and body returns the same result and writes nothing.
            var afterConfirm = await CountAsync(f, "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant);");
            var replay = await f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User, new SourceImportConfirmRequest(rows, preview.RequestHash), key);
            Assert.Equal(result.Items.Select(item => (item.Outcome, item.ArticleId)), replay.Items.Select(item => (item.Outcome, item.ArticleId)));
            Assert.Equal((2, 1), (replay.CreatedCount, replay.ReactivatedCount));
            Assert.Equal(afterConfirm, await CountAsync(f, "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant);"));
            // Same key with other rows: 409.
            var otherRows = new[] { new SourceImportRow("https://news.example.org/other") };
            var otherHash = (await f.Store.PreviewSourceImportAsync(f.Tenant, f.Site, otherRows)).RequestHash;
            await AssertCodeAsync("IDEMPOTENCY_CONFLICT", 409, () => f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User,
                new SourceImportConfirmRequest(otherRows, otherHash), key));
            // A new key for the same rows: everything is already tracked now.
            var again = await f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User,
                new SourceImportConfirmRequest(rows, preview.RequestHash), key + "-2");
            Assert.Equal((0, 0, 7), (again.CreatedCount, again.ReactivatedCount, again.SkippedCount));
            Assert.Equal(4, again.Items.Count(item => item.Status == SourceImportRowStatus.AlreadyTracked)); // rows 0, 1, 4, 5
            // The key also blocks the legacy article-import confirm (shared idempotency column).
            await AssertCodeAsync("IDEMPOTENCY_CONFLICT", 409, () => f.Store.ConfirmImportAsync(f.Tenant, f.Site, f.User,
                new ArticleImportConfirmRequest(Guid.NewGuid(), new string('d', 64)), key));
        }
        finally
        {
            await f.CleanupAsync();
        }
    }

    [ContentMySqlFact]
    public async Task ImportedPublishedDateBackfillsCitationsAtMostThirtyDays()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            string Date(int daysAgo) => today.AddDays(-daysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            SourceImportRow[] rows =
            [
                new("https://news.example.org/fifteen", "十五天前发布", Date(15)),
                new("https://news.example.org/sixty", "六十天前发布", Date(60)),
                new("https://news.example.org/undated", "未填日期")
            ];
            var preview = await f.Store.PreviewSourceImportAsync(f.Tenant, f.Site, rows);
            var result = await f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User,
                new SourceImportConfirmRequest(rows, preview.RequestHash), $"backfill-{Guid.NewGuid():N}");
            Assert.Equal(3, result.CreatedCount);
            var hashes = result.Items.Select(item => item.UrlHash!).ToArray();

            await f.CheckAsync(now.AddDays(-10), "chatgpt", hashes[0], hashes[1], hashes[2]); // 10 days before import: counted when dated
            await f.CheckAsync(now.AddDays(-20), "chatgpt", hashes[0]); // before the 15-day publication: not counted
            await f.CheckAsync(now.AddDays(-40), "doubao", hashes[1]);  // after publication but beyond the 30-day backfill: not counted
            await f.CheckAsync(now.AddMinutes(-1), "doubao", hashes[2]); // just before import of the undated row: not counted

            var page = await f.Store.ListSourcesAsync(f.Tenant, f.Site, new SourceListFilter(Sort: "published_desc"), true);
            var byHash = page.Items.ToDictionary(item => item.UrlHash);
            Assert.Equal(1L, byHash[hashes[0]].CitationCount);
            Assert.Equal(1L, byHash[hashes[1]].CitationCount);
            Assert.Equal(0L, byHash[hashes[2]].CitationCount);
            AssertClose(now.AddDays(-10), byHash[hashes[1]].FirstCitedAt!.Value);
            Assert.Equal([hashes[0], hashes[1], hashes[2]], page.Items.Select(item => item.UrlHash)); // unpublished last
            Assert.All(page.Items, item => Assert.Equal(ArticleSourceKind.PublishedImport, item.SourceKind));
        }
        finally
        {
            await f.CleanupAsync();
        }
    }

    [ContentMySqlFact]
    public async Task ConcurrentSourceImportConfirmsWithTheSameKeyWriteOnceAndReplay()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var rows = Enumerable.Range(0, 40)
                .Select(index => new SourceImportRow($"https://news.example.org/concurrent/{index}", index % 2 == 0 ? $"标题 {index}" : null))
                .ToArray();
            var preview = await f.Store.PreviewSourceImportAsync(f.Tenant, f.Site, rows);
            var request = new SourceImportConfirmRequest(rows, preview.RequestHash);
            var key = $"concurrent-{Guid.NewGuid():N}";
            var results = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() => f.Store.ConfirmSourceImportAsync(f.Tenant, f.Site, f.User, request, key))));
            Assert.All(results, result => Assert.Equal((40, 0, 0), (result.CreatedCount, result.ReactivatedCount, result.SkippedCount)));
            Assert.All(results, result => Assert.Equal(results[0].Items.Select(item => item.ArticleId), result.Items.Select(item => item.ArticleId)));
            Assert.Equal(40L, await CountAsync(f,
                "SELECT COUNT(*) FROM content_articles WHERE tenant_id=UUID_TO_BIN(@tenant) AND source_kind='published_import';"));
            Assert.Equal(1L, await CountAsync(f, "SELECT COUNT(*) FROM article_import_previews WHERE tenant_id=UUID_TO_BIN(@tenant);"));
        }
        finally
        {
            await f.CleanupAsync();
        }
    }

    private static async Task<long> CountAsync(Fixture f, string sql)
        => long.Parse((await f.RowAsync(sql, Guid.Empty))[0], CultureInfo.InvariantCulture);

    private static async Task<DateTimeOffset> WindowFromAsync(Fixture f, Guid article)
    {
        var row = await f.RowAsync(
            "SELECT JSON_UNQUOTE(JSON_EXTRACT(filter_snapshot,'$.activeWindows[0].from')) FROM content_monitor_scopes WHERE tenant_id=UUID_TO_BIN(@tenant) AND article_id=UUID_TO_BIN(@id);",
            article);
        return DateTimeOffset.Parse(row[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }
}
