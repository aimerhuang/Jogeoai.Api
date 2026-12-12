using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 未分类引用域名候选（迁移 078）在隔离库 <c>jogeoai_citation_candidates_test</c>（已执行 001–078）上的端到端：引用计数与标题、
/// 入队 / 刷新 / 冷却 / 重新入队、识别结果与失败、每日运行互斥、审核通过（新规则、补全无类别字典行、批量、覆盖其他候选）、
/// 驳回、重新识别、版本冲突与校验、列表与游标、审计。需要 <c>JOGEOAI_CITATION_CANDIDATES_TEST_CONNECTION</c>；未配置时跳过，绝不连接业务库。
/// 每个用例使用带随机后缀的域名，互不干扰；用例写入的数据保留在隔离库中，由清理隔离库时一并删除。
/// </summary>
public sealed class CitationDomainCandidateSqlTests
{
    private const string TestDatabase = "jogeoai_citation_candidates_test";

    private static string ConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("JOGEOAI_CITATION_CANDIDATES_TEST_CONNECTION")!;
            Assert.Equal(TestDatabase, new MySqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    [CitationCandidatesDatabaseFact]
    public async Task HostCountsDeduplicateAnswersAcrossReleasesAndTitlesComeNewestFirst()
    {
        var f = await Fixture.CreateAsync();
        var host = f.Host("insize");
        var other = "m." + f.Host("lbj");
        var now = DateTimeOffset.UtcNow;
        var (r1, r2) = (await f.ReleaseAsync("published"), await f.ReleaseAsync("building"));
        var c1 = await f.CheckAsync("succeeded", now.AddDays(-3));
        var c2 = await f.CheckAsync("succeeded", now.AddDays(-1));
        var failed = await f.CheckAsync("failed", now.AddDays(-1));
        var old = await f.CheckAsync("succeeded", now.AddDays(-40));
        await f.EventAsync(r1, c1, host, "旧标题");
        await f.EventAsync(r2, c1, host, "旧标题");
        await f.EventAsync(r1, c1, other, null);
        await f.EventAsync(r1, c2, host, "新标题");
        await f.EventAsync(r1, failed, host, null);
        await f.EventAsync(r1, old, host, "过期标题");

        var counts = (await f.Store.ReadRecentHostCountsAsync(now.AddDays(-30))).ToDictionary(c => c.Domain, c => c.Answers);
        Assert.Equal(2, counts[host]);
        Assert.Equal(1, counts[other]);
        Assert.Equal(["新标题", "旧标题"], await f.Store.ReadCitedTitlesAsync(host, now.AddDays(-30), 5));
    }

    [CitationCandidatesDatabaseFact]
    public async Task SyncQueuesRefreshesWithoutVersionChangesAndFailuresBecomeUnresolved()
    {
        var f = await Fixture.CreateAsync();
        var host = f.Host("bozhou");
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(new CitationDomainSyncResult(1, 0), await f.Store.SyncAsync([new(host, 2, null)], Empty, now.AddDays(-90), now));
        var first = (await f.Store.GetAsync(host))!;
        Assert.Equal((CitationDomainCandidateStatus.Queued, 2, 1), (first.Status, first.CitationAnswers, first.Version));

        Assert.Equal(new CitationDomainSyncResult(0, 0), await f.Store.SyncAsync([new(host, 5, null)], Empty, now.AddDays(-90), now));
        var refreshed = (await f.Store.GetAsync(host))!;
        Assert.Equal((5, 1), (refreshed.CitationAnswers, refreshed.Version));
        Assert.Contains(await f.Store.ReadQueuedAsync(1000), q => q.Domain == host);

        var evidence = new CitationDomainEvidence(null, null, "SOURCE_DNS_FAILED", ["亳州中药材"]);
        Assert.Equal(CitationDomainCandidateStatus.Queued, await f.Store.RecordFailureAsync(host, "NO_EVIDENCE", evidence, 3, now));
        Assert.Equal(CitationDomainCandidateStatus.Queued, await f.Store.RecordFailureAsync(host, "NO_EVIDENCE", evidence, 3, now));
        Assert.Equal(CitationDomainCandidateStatus.Unresolved, await f.Store.RecordFailureAsync(host, "NO_EVIDENCE", evidence, 3, now));
        Assert.Null(await f.Store.RecordFailureAsync(host, "NO_EVIDENCE", evidence, 3, now));
        var unresolved = (await f.Store.GetAsync(host))!;
        Assert.Equal((3, "NO_EVIDENCE", "SOURCE_DNS_FAILED", 4), (unresolved.Attempts, unresolved.LastErrorCode,
            unresolved.Evidence.FetchErrorCode, unresolved.Version));
        Assert.Equal(["亳州中药材"], unresolved.Evidence.CitedTitles);
        // 已不是待识别：不写建议。
        Assert.False(await f.Store.SaveSuggestionAsync(host, Suggestion(host), evidence, "gpt-test", now));
    }

    [CitationCandidatesDatabaseFact]
    public async Task RejectedCandidatesWaitForTheCooldownAndRequeueResetsTheRound()
    {
        var f = await Fixture.CreateAsync();
        var host = await f.PendingAsync("reject", CitationWebsiteCategory.NewsMedia);
        var pending = (await f.Store.GetAsync(host))!;
        var rejected = await f.Store.RejectAsync(host, new(pending.Version, "  不是网站  "), f.Actor);
        Assert.Equal((CitationDomainCandidateStatus.Rejected, "不是网站", "测试管理员"),
            (rejected.Status, rejected.Review!.Note, rejected.Review.ReviewerName));
        Assert.Equal("citation_domain.reject", (await f.AuditAsync(host)).Single().Action);

        var now = DateTimeOffset.UtcNow;
        await f.Store.SyncAsync([new(host, 9, null)], Empty, now.AddDays(-90), now);
        Assert.Equal(CitationDomainCandidateStatus.Rejected, (await f.Store.GetAsync(host))!.Status);
        Assert.Equal(new CitationDomainSyncResult(1, 0), await f.Store.SyncAsync([new(host, 9, null)], Empty, now.AddMinutes(1), now));
        var requeued = (await f.Store.GetAsync(host))!;
        Assert.Equal((CitationDomainCandidateStatus.Queued, 0, null, null), (requeued.Status, requeued.Attempts, requeued.Suggestion, requeued.Review));

        // 后台退回待识别：只允许待审核、无法识别、已驳回。
        await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.RequeueAsync(host, new(requeued.Version), f.Actor));
        var again = await f.PendingAsync(host, CitationWebsiteCategory.Video, exact: true);
        var view = await f.Store.RequeueAsync(again, new((await f.Store.GetAsync(again))!.Version), f.Actor);
        Assert.Equal((CitationDomainCandidateStatus.Queued, null), (view.Status, view.Suggestion));
        Assert.Contains(await f.AuditAsync(host), a => a.Action == "citation_domain.requeue");
    }

    [CitationCandidatesDatabaseFact]
    public async Task ApproveWritesADailyReviewRuleSupersedesCoveredCandidatesAndAudits()
    {
        var f = await Fixture.CreateAsync();
        var root = f.Host("yiwugo");
        var host = "tbc." + root;
        var sibling = "m." + root;
        var now = DateTimeOffset.UtcNow;
        await f.Store.SyncAsync([new(host, 4, null), new(sibling, 2, null)], Empty, now.AddDays(-90), now);
        Assert.True(await f.Store.SaveSuggestionAsync(host, new(root, true, CitationDomainSiteType.EcommerceB2b, CitationWebsiteCategory.Ecommerce,
            0.92, "小商品批发平台"), new("义乌购", "正文", null, ["标题"]), "gpt-test", now));
        var pending = (await f.Store.GetAsync(host))!;

        var stale = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.ApproveAsync(host, new(pending.Version - 1), f.Actor));
        Assert.Equal(("CITATION_DOMAIN_VERSION_CONFLICT", 409), (stale.Code, stale.StatusCode));
        var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.ApproveAsync(host, new(pending.Version, "other-" + root), f.Actor));
        Assert.Equal(("CITATION_DOMAIN_INVALID_INPUT", 400), (invalid.Code, invalid.StatusCode));
        var mismatch = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.ApproveAsync(host, new(pending.Version, SiteType: CitationDomainSiteType.BrandSite), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_INPUT", mismatch.Code);

        var approved = await f.Store.ApproveAsync(host, new(pending.Version), f.Actor);
        Assert.Equal((CitationDomainCandidateStatus.Approved, root, CitationWebsiteCategory.Ecommerce, pending.Version + 1),
            (approved.Status, approved.Review!.RuleDomain, approved.Review.WebsiteCategory, approved.Version));
        Assert.Equal((1, "ecommerce_b2b", "ecommerce", "daily_review"), await f.RuleAsync(root));
        var superseded = (await f.Store.GetAsync(sibling))!;
        Assert.Equal((CitationDomainCandidateStatus.Superseded, root), (superseded.Status, superseded.Review!.SupersededBy));

        var audit = (await f.AuditAsync(host)).Single();
        Assert.Equal(("citation_domain.approve", "citation_domain"), (audit.Action, audit.TargetType));
        using (var after = JsonDocument.Parse(audit.After!))
        {
            Assert.Equal(root, after.RootElement.GetProperty("ruleDomain").GetString());
            Assert.Equal(1, after.RootElement.GetProperty("supersededCount").GetInt32());
            Assert.Equal(0.92, after.RootElement.GetProperty("confidence").GetDouble());
        }

        var twice = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.ApproveAsync(host, new(approved.Version), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_STATE", twice.Code);

        // 另一个候选想写同名规则：不覆盖已审核的规则。
        var clash = "x." + f.Host("clash");
        var clashRoot = clash[2..];
        await f.ExecAsync("""
            INSERT INTO citation_domain_types (domain, include_subdomains, site_type, source, updated_at, website_category)
            VALUES (@domain, 0, 'other', 'manual', UTC_TIMESTAMP(6), 'other');
            """, ("@domain", clashRoot));
        await f.Store.SyncAsync([new(clash, 2, null)], Empty, now.AddDays(-90), now);
        var conflict = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.ApproveAsync(clash, new(1, clashRoot, true, CitationWebsiteCategory.NewsMedia), f.Actor));
        Assert.Equal(("CITATION_DOMAIN_RULE_CONFLICT", 409), (conflict.Code, conflict.StatusCode));
        // 没有建议时必须选择类别；选择后按类别推导站点粗类。
        var noCategory = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.ApproveAsync(clash, new(1), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_INPUT", noCategory.Code);
        var manual = await f.Store.ApproveAsync(clash, new(1, WebsiteCategory: CitationWebsiteCategory.NewsMedia), f.Actor);
        Assert.Equal(clash, manual.Review!.RuleDomain);
        Assert.Equal((1, "media_platform", "news_media", "daily_review"), await f.RuleAsync(clash));
    }

    [CitationCandidatesDatabaseFact]
    public async Task ApprovingACandidateOfAnUncategorizedRuleOnlyFillsTheCategory()
    {
        var f = await Fixture.CreateAsync();
        var root = f.Host("pending");
        await f.ExecAsync("""
            INSERT INTO citation_domain_types (domain, include_subdomains, site_type, platform_key, platform_name, source, updated_at)
            VALUES (@domain, 1, 'media_platform', 'test', '测试平台', 'ai_reviewed', UTC_TIMESTAMP(6));
            """, ("@domain", root));
        var (a, b) = ("a." + root, "b." + root);
        var now = DateTimeOffset.UtcNow;
        await f.Store.SyncAsync([new(a, 3, root), new(b, 2, root)], Empty, now.AddDays(-90), now);

        var change = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.ApproveAsync(a, new(1, a, WebsiteCategory: CitationWebsiteCategory.Reference), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_INPUT", change.Code);
        var approved = await f.Store.ApproveAsync(a, new(1, WebsiteCategory: CitationWebsiteCategory.Reference), f.Actor);
        Assert.Equal(root, approved.Review!.RuleDomain);
        // 粗类、平台字段与来源保持原样，只补细类。
        Assert.Equal((1, "media_platform", "reference", "ai_reviewed"), await f.RuleAsync(root));
        Assert.Equal(CitationDomainCandidateStatus.Superseded, (await f.Store.GetAsync(b))!.Status);
    }

    [CitationCandidatesDatabaseFact]
    public async Task BatchApproveTreatsCandidatesCoveredEarlierInTheBatchAsDoneAndRollsBackOnFailure()
    {
        var f = await Fixture.CreateAsync();
        var mall = f.Host("mall");
        var (shop, x) = ("shop." + mall, "x." + mall);
        var now = DateTimeOffset.UtcNow;
        await f.Store.SyncAsync([new(shop, 5, null), new(x, 4, null)], Empty, now.AddDays(-90), now);
        await f.Store.SaveSuggestionAsync(shop, new(mall, true, CitationDomainSiteType.EcommerceB2b, CitationWebsiteCategory.Ecommerce, 0.9, null),
            Evidence, "gpt-test", now);
        await f.Store.SaveSuggestionAsync(x, Suggestion(x), Evidence, "gpt-test", now);

        var result = await f.Store.BatchApproveAsync(new([new(shop, 2), new(x, 2)]), f.Actor);
        Assert.Equal([CitationDomainCandidateStatus.Approved, CitationDomainCandidateStatus.Superseded], result.Items.Select(i => i.Status).ToArray());
        Assert.Null(await f.RuleAsync(x));

        // 整批失败：前面的条目也不生效。
        var (ok, queued) = (f.Host("ok"), f.Host("queued"));
        await f.Store.SyncAsync([new(ok, 3, null), new(queued, 3, null)], Empty, now.AddDays(-90), now);
        await f.Store.SaveSuggestionAsync(ok, Suggestion(ok), Evidence, "gpt-test", now);
        var failure = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.BatchApproveAsync(new([new(ok, 2), new(queued, 1)]), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_STATE", failure.Code);
        Assert.Null(await f.RuleAsync(ok));
        Assert.Equal(CitationDomainCandidateStatus.PendingReview, (await f.Store.GetAsync(ok))!.Status);
        Assert.Empty(await f.AuditAsync(ok));

        var duplicate = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            f.Store.BatchApproveAsync(new([new(ok, 2), new(ok.ToUpperInvariant(), 2)]), f.Actor));
        Assert.Equal("CITATION_DOMAIN_INVALID_INPUT", duplicate.Code);
    }

    [CitationCandidatesDatabaseFact]
    public async Task ListFiltersSearchesAndPagesStably()
    {
        var f = await Fixture.CreateAsync();
        var token = f.Token;
        var now = DateTimeOffset.UtcNow;
        var hosts = new[] { (f.Host("a"), 900_000), (f.Host("b"), 900_000), (f.Host("c"), 899_999) };
        await f.Store.SyncAsync(hosts.Select(h => new CitationDomainDiscovered(h.Item1, h.Item2, null)).ToArray(), Empty, now.AddDays(-90), now);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await f.Store.ListAsync(CitationDomainCandidateStatus.Queued, token.ToUpperInvariant(), cursor, 1);
            seen.AddRange(page.Items.Select(i => i.Domain));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(hosts.Select(h => h.Item1).ToArray(), seen);
        Assert.Empty((await f.Store.ListAsync(CitationDomainCandidateStatus.Approved, token, null, 10)).Items);
        Assert.Empty((await f.Store.ListAsync(null, "%", null, 10)).Items);
        await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.ListAsync(null, null, "not-a-cursor", 10));

        var overview = await f.Store.OverviewAsync();
        Assert.Equal(6, overview.Counts.Count);
        Assert.True(overview.Counts.Single(c => c.Status == CitationDomainCandidateStatus.Queued).Count >= 3);
    }

    [CitationCandidatesDatabaseFact]
    public async Task DailyRunsAreMutuallyExclusiveAndFailedRunsCanBeRetakenLater()
    {
        var f = await Fixture.CreateAsync();
        var date = new DateOnly(2100 + Random.Shared.Next(0, 800), 1, 1).AddDays(Random.Shared.Next(0, 360));
        var now = DateTimeOffset.UtcNow;
        Assert.True(await f.Store.TryStartRunAsync(date, now.AddHours(-3)));
        Assert.False(await f.Store.TryStartRunAsync(date, now.AddHours(-3)));
        // 运行中但已超时：接管。
        Assert.True(await f.Store.TryStartRunAsync(date, now.AddMinutes(1)));
        await f.Store.FinishRunAsync(date, new("failed", true, 1, 1, 0, 0, 0, 0, "RUN_FAILED"));
        Assert.False(await f.Store.TryStartRunAsync(date, now.AddHours(-3)));
        await f.ExecAsync("UPDATE citation_domain_classifier_runs SET finished_at = UTC_TIMESTAMP(6) - INTERVAL 2 HOUR WHERE run_date = @date;",
            ("@date", date.ToDateTime(TimeOnly.MinValue)));
        Assert.True(await f.Store.TryStartRunAsync(date, now.AddHours(-3)));
        await f.Store.FinishRunAsync(date, new("completed", true, 3, 2, 1, 2, 0, 0, null));
        Assert.False(await f.Store.TryStartRunAsync(date, now.AddDays(1)));
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private static readonly CitationDomainEvidence Evidence = new("首页", "正文", null, []);

    private static CitationDomainSuggestion Suggestion(string host)
        => new(host, true, CitationDomainSiteType.MediaPlatform, CitationWebsiteCategory.NewsMedia, 0.8, "新闻站");

    private sealed class Fixture
    {
        private Fixture(string connection, Guid admin)
        {
            ConnectionString = connection;
            Store = new CitationDomainCandidateStore(new MySqlDatabase(connection), new AdminAuditWriter(NullLogger<AdminAuditWriter>.Instance));
            Actor = new AdminActor(admin, "203.0.113.7", "CitationCandidateSqlTest/1.0");
        }

        public string ConnectionString { get; }
        public string Token { get; } = Guid.NewGuid().ToString("N")[..10];
        public CitationDomainCandidateStore Store { get; }
        public AdminActor Actor { get; }
        public Guid Tenant { get; } = Guid.NewGuid();
        public Guid Site { get; } = Guid.NewGuid();

        public string Host(string label) => $"{label}-{Token}.test-candidates.cn";

        public static async Task<Fixture> CreateAsync()
        {
            var admin = Guid.NewGuid();
            var fixture = new Fixture(CitationDomainCandidateSqlTests.ConnectionString, admin);
            await fixture.ExecAsync("""
                INSERT INTO auth_users (id, email, password_hash, display_name, status, is_system_admin, created_at, updated_at)
                VALUES (UUID_TO_BIN(@user), @email, 'not-a-login', '测试管理员', 'active', TRUE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@user", admin.ToString()), ("@email", $"candidates-{admin:N}@example.test"));
            return fixture;
        }

        /// <summary>新建一个待审核候选（按需带随机后缀），返回域名。</summary>
        public async Task<string> PendingAsync(string label, CitationWebsiteCategory category, bool exact = false)
        {
            var host = exact ? label : Host(label);
            var now = DateTimeOffset.UtcNow;
            await Store.SyncAsync([new(host, 3, null)], Empty, now.AddDays(-90), now);
            Assert.True(await Store.SaveSuggestionAsync(host, new(host, true, CitationDomainCandidateRules.DefaultSiteType(category), category, 0.7, null),
                Evidence, "gpt-test", now));
            return host;
        }

        public async Task<Guid> ReleaseAsync(string status)
        {
            var release = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO analysis_releases (id, tenant_id, site_id, version, subject_config_version, subject_snapshot, extractor_version,
                    metric_version, status, created_at)
                VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @version, 1, JSON_OBJECT(), 'test', 'test', @status,
                    UTC_TIMESTAMP(6));
                """, ("@release", release.ToString()), ("@tenant", Tenant.ToString()), ("@site", Site.ToString()),
                ("@version", Random.Shared.Next(1, int.MaxValue)), ("@status", status));
            return release;
        }

        public async Task<Guid> CheckAsync(string status, DateTimeOffset capturedAt)
        {
            var check = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, run_target_id, engine, status, prompt_snapshot,
                    captured_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(UUID()), UUID_TO_BIN(UUID()),
                    UUID_TO_BIN(UUID()), 'test', @status, '测试提问', @captured, @captured, @captured);
                """, ("@check", check.ToString()), ("@tenant", Tenant.ToString()), ("@site", Site.ToString()), ("@status", status),
                ("@captured", capturedAt.UtcDateTime));
            return check;
        }

        public Task EventAsync(Guid release, Guid check, string domain, string? title)
        {
            var url = $"https://{domain}/{Guid.NewGuid():N}";
            return ExecAsync("""
                INSERT IGNORE INTO check_analysis (release_id, check_id, tenant_id, site_id, status)
                VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'completed');
                INSERT INTO citation_events (release_id, check_id, url_hash, normalized_url, domain, title, first_position, url_version)
                VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), SHA2(@url, 256), @url, @domain, @title, 1, 'url-v1');
                """, ("@release", release.ToString()), ("@check", check.ToString()), ("@tenant", Tenant.ToString()), ("@site", Site.ToString()),
                ("@url", url), ("@domain", domain), ("@title", title));
        }

        public async Task<(int Include, string SiteType, string? Category, string Source)?> RuleAsync(string domain)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(
                "SELECT include_subdomains, site_type, website_category, source FROM citation_domain_types WHERE domain = @domain;", connection);
            command.Parameters.AddWithValue("@domain", domain);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            return (reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3));
        }

        public async Task<List<(string Action, string TargetType, string? After)>> AuditAsync(string domain)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT action, target_type, CAST(after_json AS CHAR) FROM admin_audit_events
                WHERE target_type = 'citation_domain' AND target_id = @domain ORDER BY seq;
                """, connection);
            command.Parameters.AddWithValue("@domain", domain);
            var rows = new List<(string, string, string?)>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            return rows;
        }

        /// <summary>在关闭外键检查的会话里执行（只写本用例需要的最少列）。</summary>
        public async Task ExecAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("SET SESSION foreign_key_checks = 0;\n" + sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
    }
}

/// <summary>需要隔离测试库 jogeoai_citation_candidates_test（已执行 001–078）。</summary>
public sealed class CitationCandidatesDatabaseFactAttribute : FactAttribute
{
    /// <summary>未配置连接时跳过。</summary>
    public CitationCandidatesDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_CITATION_CANDIDATES_TEST_CONNECTION")))
            Skip = "需要隔离测试库 jogeoai_citation_candidates_test（已执行 001–078）；不能使用业务库。";
    }
}
