using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 信源管理「自有域名」（迁移 089）：统计口径、增删附加域名的版本与 ownership_match 重算、备注读写、未迁移行为与 089 的执行 / 重放 / 回滚 / 再执行。
/// 与本类其他用例共用独立测试库 JOGEOAI_CONTENT_TEST_CONNECTION（须已执行 001–089）。
/// </summary>
public sealed partial class ContentStoreSqlTests
{
    [ContentMySqlFact]
    public async Task OwnedDomainsCountOwnedLinksAndAddRemoveRecomputeOwnershipAndNotes()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var published = now.AddDays(-20);
            var article = await f.ArticleAsync("自有域名统计", now.AddDays(-30), withVersion: true, monitor: "active");
            var primaryLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/news/1", PublishedAt: published));
            var blogLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://blog.acme-content.test/p/2", PublishedAt: published));
            var externalLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://zhihu.com/p/3", PublishedAt: published));
            var extraLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://www.acme-extra.test/a", PublishedAt: published));
            var disabledLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, article, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/old", PublishedAt: published));
            await f.Store.DisablePublicationLinkAsync(f.Tenant, f.Site, article, disabledLink.LinkId, f.User);
            var archived = await f.ArticleAsync("已归档", now.AddDays(-30), withVersion: true, monitor: "active");
            var archivedLink = await f.Store.AddPublicationLinkAsync(f.Tenant, f.Site, archived, f.User,
                new ArticlePublicationLinkWrite("https://acme-content.test/archived", PublishedAt: published));
            await f.Store.SetArchivedAsync(f.Tenant, f.Site, archived, f.User, true);
            Assert.Equal((true, false, false, true), (primaryLink.OwnershipMatch, blogLink.OwnershipMatch, externalLink.OwnershipMatch,
                extraLink.OwnershipMatch));

            var first = now.AddDays(-5);
            var last = now.AddDays(-2);
            // c1 cites a primary-domain link and an additional-domain link: one answer, counted once in the summary.
            await f.CheckAsync(first, "chatgpt", primaryLink.UrlHash, extraLink.UrlHash);
            await f.CheckAsync(last, "doubao", primaryLink.UrlHash, externalLink.UrlHash);
            await f.CheckAsync(now.AddDays(-25), "doubao", primaryLink.UrlHash); // before publication: not counted
            await f.CheckAsync(now.AddDays(-1), "chatgpt", blogLink.UrlHash); // not owned until blog.* is added
            await f.CheckAsync(now.AddDays(-1), "doubao", disabledLink.UrlHash, archivedLink.UrlHash); // inactive sources
            await f.AnalysisStateAsync();

            var brand = (await f.Management.GetBrandAsync(f.Tenant, f.Site))!;
            var list = await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site);
            Assert.Equal((false, brand.SubjectConfigVersion, false), (list.IncludeSubdomains, list.ConfigVersion, list.AnalysisPending));
            Assert.Equal([("acme-content.test", OwnedDomainKind.Primary), ("www.acme-extra.test", OwnedDomainKind.Additional)],
                list.Items.Select(item => (item.Domain, item.Kind)));
            var primary = list.Items[0];
            Assert.Equal((1L, 2L, (string?)null), (primary.CitedSourceCount, primary.CitationCount, primary.Note));
            AssertClose(first, primary.FirstSeenAt!.Value);
            AssertClose(last, primary.LastSeenAt!.Value);
            var extra = list.Items[1];
            Assert.Equal((1L, 1L), (extra.CitedSourceCount, extra.CitationCount));
            AssertClose(first, extra.LastSeenAt!.Value);
            Assert.Equal(new OwnedDomainSummary(2, 2, 2), list.Summary);
            await AssertCodeAsync("INVALID_FILTER", 400, () => f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site, "desktop"));

            // Validation, duplicates and version conflicts write nothing.
            foreach (var invalid in new[] { "https://blog.acme-content.test", "blog.acme-content.test/p", "blog.acme-content.test:443", "", "nodot" })
                await AssertCodeAsync("INVALID_DOMAIN", 400, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                    new OwnedDomainCreateRequest(invalid, null, list.ConfigVersion)));
            foreach (var duplicate in new[] { "ACME-content.test", "www.acme-content.test", "www.acme-extra.test", "acme-extra.test" })
                await AssertCodeAsync("OWNED_DOMAIN_EXISTS", 409, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                    new OwnedDomainCreateRequest(duplicate, null, list.ConfigVersion)));
            await AssertCodeAsync("CONFIG_VERSION_REQUIRED", 400, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest("blog.acme-content.test")));
            await AssertCodeAsync("CONFIG_VERSION_CONFLICT", 409, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest("blog.acme-content.test", null, list.ConfigVersion - 1)));
            await AssertCodeAsync("VALIDATION_FAILED", 400, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest("blog.acme-content.test", new string('备', 101), list.ConfigVersion)));
            Assert.Equal(list.ConfigVersion, (await f.Management.GetBrandAsync(f.Tenant, f.Site))!.SubjectConfigVersion);
            Assert.False((await LinkAsync(f, article, blogLink.LinkId)).OwnershipMatch);

            // Add: same write path as PATCH (version + revision), ownership recomputed in the same transaction, note stored.
            var added = await f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest(" Blog.Acme-Content.test. ", "  博客  ", list.ConfigVersion));
            Assert.Equal(new OwnedDomainWriteResult("blog.acme-content.test", list.ConfigVersion + 1, 1), added);
            Assert.True((await LinkAsync(f, article, blogLink.LinkId)).OwnershipMatch);
            Assert.True((await LinkAsync(f, article, disabledLink.LinkId)).OwnershipMatch);
            Assert.Equal(["blog.acme-content.test", "www.acme-extra.test"], (await f.Management.GetBrandAsync(f.Tenant, f.Site))!.AdditionalDomains);
            Assert.Equal("1", (await f.RowAsync("SELECT COUNT(*) FROM subject_config_revisions WHERE site_id=UUID_TO_BIN(@id) AND version=" + added.ConfigVersion + ";", f.Site))[0]);
            var afterAdd = await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site);
            Assert.Equal((added.ConfigVersion, true), (afterAdd.ConfigVersion, afterAdd.AnalysisPending));
            var blog = afterAdd.Items.Single(item => item.Domain == "blog.acme-content.test");
            Assert.Equal((OwnedDomainKind.Additional, "博客", 1L, 1L), (blog.Kind, blog.Note, blog.CitedSourceCount, blog.CitationCount));
            Assert.Equal(new OwnedDomainSummary(3, 3, 3), afterAdd.Summary);

            // A domain that overlaps a competitor keeps the existing conflict.
            await f.Management.CreateCompetitorAsync(f.Tenant, f.Site, new CompetitorWrite("Rival", Domains: ["rival.test"]));
            var version = (await f.Management.GetBrandAsync(f.Tenant, f.Site))!.SubjectConfigVersion;
            await AssertCodeAsync("SUBJECT_TERM_CONFLICT", 409, () => f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest("shop.rival.test", null, version)));

            // Notes: upsert, primary allowed, no version change, blank clears, unknown domain 404.
            Assert.Equal(new OwnedDomainNoteView("acme-content.test", "官网"),
                await f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "ACME-content.test", " 官网 "));
            Assert.Equal(new OwnedDomainNoteView("acme-content.test", "官网主站"),
                await f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", "官网主站"));
            var noted = await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site);
            Assert.Equal(("官网主站", version), (noted.Items[0].Note, noted.ConfigVersion));
            Assert.Equal(new OwnedDomainNoteView("www.acme-extra.test", null),
                await f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "www.acme-extra.test", "   "));
            await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "unknown.test", "x"));
            await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => f.Management.SetOwnedDomainNoteAsync(f.Tenant, Guid.NewGuid(), "acme-content.test", "x"));
            await AssertCodeAsync("VALIDATION_FAILED", 400, () => f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", new string('备', 101)));
            Assert.Equal(2L, await NoteCountAsync(f));

            // Remove: primary is locked, unknown 404, stale version 409; success drops the note and recomputes ownership.
            await AssertCodeAsync("PRIMARY_DOMAIN_LOCKED", 400, () => f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "acme-content.test", version));
            await AssertCodeAsync("PRIMARY_DOMAIN_LOCKED", 400, () => f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "www.acme-content.test", version));
            await AssertCodeAsync("RESOURCE_NOT_FOUND", 404, () => f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "nope.test", version));
            await AssertCodeAsync("CONFIG_VERSION_CONFLICT", 409, () => f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "blog.acme-content.test", version - 1));
            await AssertCodeAsync("CONFIG_VERSION_REQUIRED", 400, () => f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "blog.acme-content.test", null));
            var removed = await f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "blog.acme-content.test", version);
            Assert.Equal(new OwnedDomainWriteResult("blog.acme-content.test", version + 1, 1), removed);
            Assert.False((await LinkAsync(f, article, blogLink.LinkId)).OwnershipMatch);
            Assert.Equal(1L, await NoteCountAsync(f));
            var afterRemove = await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site);
            Assert.Equal(["acme-content.test", "www.acme-extra.test"], afterRemove.Items.Select(item => item.Domain));
            Assert.Equal(new OwnedDomainSummary(2, 2, 2), afterRemove.Summary);
            // Removing the additional domain of an owned link turns it external; the source itself stays active.
            var extraRemoved = await f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "www.acme-extra.test", removed.ConfigVersion);
            Assert.Equal(1, extraRemoved.OwnershipChangedLinks);
            var extraAfter = await LinkAsync(f, article, extraLink.LinkId);
            Assert.Equal((false, ArticlePublicationStatus.Active), (extraAfter.OwnershipMatch, extraAfter.Status));
            Assert.Equal(new OwnedDomainSummary(1, 1, 2), (await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site)).Summary);
            // Re-adding the removed domain starts without its old note.
            await f.Management.AddOwnedDomainAsync(f.Tenant, f.Site, new OwnedDomainCreateRequest("blog.acme-content.test", null, extraRemoved.ConfigVersion));
            Assert.Null((await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site)).Items.Single(item => item.Domain == "blog.acme-content.test").Note);
        }
        finally
        {
            await f.OwnedDomainCleanupAsync();
            await f.CleanupAsync();
        }
    }

    [ContentMySqlFact]
    public async Task OwnedDomainNotesMigrationReplaysRollsBackAndOnlyThePatchNeedsIt()
    {
        var f = await Fixture.CreateAsync();
        var schema = await ShowCreateNotesAsync();
        Assert.NotNull(schema);
        try
        {
            await f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", "官网");
            // Replay changes nothing.
            await RunMigrationScriptAsync("089_site_owned_domain_notes.sql");
            Assert.Equal(schema, await ShowCreateNotesAsync());
            Assert.Equal(1L, await NoteCountAsync(f));
            Assert.Equal(0L, await HelperProcedureCountAsync());

            await RunMigrationScriptAsync("rollback/089_site_owned_domain_notes_rollback.sql");
            Assert.Null(await ShowCreateNotesAsync());
            await RunMigrationScriptAsync("rollback/089_site_owned_domain_notes_rollback.sql"); // the rollback replays too
            Assert.Equal(0L, await HelperProcedureCountAsync());

            // Unmigrated: reads return null notes, the note PATCH is 503, adding (note ignored) and removing still work.
            var list = await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site);
            Assert.All(list.Items, item => Assert.Null(item.Note));
            await AssertCodeAsync("OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED", 503,
                () => f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", "官网"));
            await AssertCodeAsync("OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED", 503,
                () => f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", "官网"));
            var added = await f.Management.AddOwnedDomainAsync(f.Tenant, f.Site,
                new OwnedDomainCreateRequest("news.acme-content.test", "新闻", list.ConfigVersion));
            Assert.Equal(list.ConfigVersion + 1, added.ConfigVersion);
            Assert.Null((await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site)).Items.Single(item => item.Domain == "news.acme-content.test").Note);
            var removed = await f.Management.RemoveOwnedDomainAsync(f.Tenant, f.Site, "news.acme-content.test", added.ConfigVersion);
            Assert.Equal(added.ConfigVersion + 1, removed.ConfigVersion);
        }
        finally
        {
            await RunMigrationScriptAsync("089_site_owned_domain_notes.sql");
        }
        try
        {
            Assert.Equal(schema, await ShowCreateNotesAsync());
            Assert.Equal(0L, await HelperProcedureCountAsync());
            // The re-created table is usable at once.
            Assert.Equal(new OwnedDomainNoteView("acme-content.test", "官网"),
                await f.Management.SetOwnedDomainNoteAsync(f.Tenant, f.Site, "acme-content.test", "官网"));
            Assert.Equal("官网", (await f.Store.ListOwnedDomainsAsync(f.Tenant, f.Site)).Items[0].Note);
        }
        finally
        {
            await f.OwnedDomainCleanupAsync();
            await f.CleanupAsync();
        }
    }

    private static async Task<ArticlePublicationLinkView> LinkAsync(Fixture f, Guid article, Guid linkId)
        => (await f.Store.GetArticleAsync(f.Tenant, f.Site, article))!.PublicationLinks.Single(link => link.LinkId == linkId);

    private static async Task<long> NoteCountAsync(Fixture f)
        => long.Parse((await f.RowAsync("SELECT COUNT(*) FROM site_owned_domain_notes WHERE site_id=UUID_TO_BIN(@id);", f.Site))[0]);

    private static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    private static void AssertClose(DateTimeOffset expected, DateTimeOffset actual)
        => Assert.True((expected - actual).Duration() < TimeSpan.FromSeconds(1), $"期望 {expected:O}，实际 {actual:O}");

    private static string ContentConnection => Environment.GetEnvironmentVariable("JOGEOAI_CONTENT_TEST_CONNECTION")!;

    private static async Task<string?> ShowCreateNotesAsync()
    {
        await using var connection = new MySqlConnection(ContentConnection);
        await connection.OpenAsync();
        await using var exists = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='site_owned_domain_notes';", connection);
        if (Convert.ToInt32(await exists.ExecuteScalarAsync()) == 0) return null;
        await using var command = new MySqlCommand("SHOW CREATE TABLE site_owned_domain_notes;", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetString(1);
    }

    private static async Task<long> HelperProcedureCountAsync()
    {
        await using var connection = new MySqlConnection(ContentConnection);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_name LIKE 'jogeoai\\_089%';", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>按 mysql 客户端的方式逐条执行迁移脚本（支持 DELIMITER；语句之前的整行注释跳过）。MySqlConnector 默认 utf8mb4。</summary>
    private static async Task RunMigrationScriptAsync(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        await using var connection = new MySqlConnection(ContentConnection);
        await connection.OpenAsync();
        var delimiter = ";";
        var statement = new System.Text.StringBuilder();
        foreach (var raw in File.ReadAllLines(Path.Combine(directory.FullName, "db", "migrations", relativePath)))
        {
            var line = raw.Trim();
            if (line.StartsWith("DELIMITER ", StringComparison.OrdinalIgnoreCase))
            {
                delimiter = line["DELIMITER ".Length..].Trim();
                continue;
            }
            if (statement.Length == 0 && (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal))) continue;
            statement.AppendLine(raw);
            if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
            var sql = statement.ToString().TrimEnd();
            await using (var command = new MySqlCommand(sql[..^delimiter.Length], connection)) await command.ExecuteNonQueryAsync();
            statement.Clear();
        }
        Assert.True(statement.ToString().Trim().Length == 0, $"{relativePath} 末尾有未结束的语句");
    }

    private sealed partial class Fixture
    {
        /// <summary>把站点的已发布分析版本指向本夹具的分析版本（配置版本 1），用于 analysisPending。首次 CheckAsync 之后调用。</summary>
        public Task AnalysisStateAsync()
            => ExecAsync("""
                INSERT INTO site_analysis_state (site_id, tenant_id, published_release_id, updated_at)
                SELECT site_id, tenant_id, id, UTC_TIMESTAMP(6) FROM analysis_releases
                WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) LIMIT 1;
                """, ("@tenant", Tenant.ToString()), ("@site", Site.ToString()));

        /// <summary>删除本夹具的自有域名备注（分析状态由 CleanupAsync 删除）。</summary>
        public Task OwnedDomainCleanupAsync()
            => ExecAsync("DELETE FROM site_owned_domain_notes WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", Tenant.ToString()));
    }
}
