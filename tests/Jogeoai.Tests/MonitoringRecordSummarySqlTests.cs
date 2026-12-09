using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 同库的其他 SQL 测试类（如 DashboardAnalyticsSqlTests）同时建品牌时，两边写 subject_terms 会互相死锁，
/// 所以本集合不与其他测试集合并行。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MonitoringRecordSummarySqlCollection
{
    public const string Name = "Monitoring record summary isolated SQL";
}

/// <summary>
/// 回答记录列表的摘要只为本页读取正文（12-08 R1）。只在已执行全部迁移的独立测试库上运行（JOGEOAI_DASHBOARD_TEST_CONNECTION，
/// 未设置时跳过），不能使用业务库 jogeoai。用例自建新团队并在结束时按团队 / 品牌清理。
/// </summary>
[Collection(MonitoringRecordSummarySqlCollection.Name)]
public sealed class MonitoringRecordSummarySqlTests
{
    /// <summary>
    /// 三种正文：带前导换行 / 制表符的正文（原始长度超过 240，Trim 后不足 240）、空正文、300 个字符的正文。
    /// 页大小 2：第 1 页与第 2 页的摘要和 truncated 都符合「先 Trim 再取前 240 个字符」，总数为 3，游标按偏移翻页。
    /// </summary>
    [DashboardMySqlFact]
    public async Task SummaryIsBuiltFromThePageAnswersWithTheTrimThenTruncateRule()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var analytics = new AnalyticsQueryStore(database, new AnalysisStore(database));
        var body = string.Concat(Enumerable.Repeat("Acme-ahead-of-Beta|", 13))[..235];
        var padded = "\n\t        " + body + "\r\n";
        var longAnswer = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + i % 26)));
        Assert.True(padded.Length > 240);
        Assert.Equal(300, longAnswer.Length);
        var tenant = Guid.NewGuid();
        var site = Guid.Empty;
        try
        {
            var fixture = await CreateFixtureAsync(cs, database, tenant);
            site = fixture.Site;
            var now = DateTimeOffset.UtcNow;
            // 列表按采集时间倒序：第 1 页是前导空白与空正文，第 2 页是 300 个字符的正文。
            var whitespace = await SeedCheckAsync(cs, fixture, 1, padded, now.AddMinutes(-3));
            var empty = await SeedCheckAsync(cs, fixture, 2, null, now.AddMinutes(-4));
            var truncated = await SeedCheckAsync(cs, fixture, 3, longAnswer, now.AddMinutes(-5));

            var first = await analytics.MonitoringRecordsAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(), null, null, 2);
            Assert.Equal(3, first.TotalCount);
            Assert.Equal([whitespace, empty], first.Items.Select(i => i.CheckId));
            Assert.Equal((body, false, true), (first.Items[0].AnswerSummary, first.Items[0].AnswerSummaryTruncated, first.Items[0].AnswerPresent));
            Assert.Equal(("", false, false), (first.Items[1].AnswerSummary, first.Items[1].AnswerSummaryTruncated, first.Items[1].AnswerPresent));
            Assert.NotNull(first.NextCursor);
            var token = first.Meta.SnapshotToken;
            Assert.Equal(2, AnalyticsQueryStore.DecodeDashboardCursor(first.NextCursor, token, "monitoring-records", "monitoring-records"));

            var second = await analytics.MonitoringRecordsAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(), token,
                first.NextCursor, 2);
            Assert.Equal(3, second.TotalCount);
            Assert.Null(second.NextCursor);
            Assert.Equal(token, second.Meta.SnapshotToken);
            var last = Assert.Single(second.Items);
            Assert.Equal(truncated, last.CheckId);
            Assert.Equal((longAnswer[..240], true), (last.AnswerSummary, last.AnswerSummaryTruncated));

            // 页大小不影响摘要：一页取完时与两页拼起来逐条相同。
            var all = await analytics.MonitoringRecordsAsync(fixture.Tenant, fixture.Site, new AnalyticsFilterRequest(), token, null, 50);
            Assert.Equal(3, all.TotalCount);
            Assert.Equal(first.Items.Concat(second.Items).Select(i => (i.CheckId, i.AnswerSummary, i.AnswerSummaryTruncated)),
                all.Items.Select(i => (i.CheckId, i.AnswerSummary, i.AnswerSummaryTruncated)));
        }
        // 准备数据中途失败时 site 仍为空：只按团队清理已写入的团队行。
        finally { await CleanupAsync(cs, tenant, site); }
    }

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("JOGEOAI_DASHBOARD_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_DASHBOARD_TEST_CONNECTION。");
        var builder = new MySqlConnectionStringBuilder(value!);
        Assert.NotEqual("jogeoai", builder.Database);
        return value!;
    }

    private sealed record Fixture(Guid Tenant, Guid Site, Guid Run, Guid Target, Guid Prompt);

    private static async Task<Fixture> CreateFixtureAsync(string cs, MySqlDatabase database, Guid tenant)
    {
        await ExecuteAsync(cs, """
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), 'record summary fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()));
        var management = new ManagementStore(database);
        var brand = await management.CreateBrandAsync(tenant, new BrandWrite("Summa", "summa.test", TimeZone: "UTC",
            Description: "测试品牌提供设备与服务。"));
        var prompt = (await management.CreatePromptAsync(tenant, brand.SiteId, new PromptWrite("best tools"))).PromptId;
        var run = Guid.NewGuid();
        var target = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key,
                requested_at, total_checks, succeeded_checks, created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'succeeded', @key,
                UTC_TIMESTAMP(6), 3, 3, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode,
                country, locale, created_at)
            VALUES (UUID_TO_BIN(@target), UUID_TO_BIN(@run), 'chatgpt', 'cloro', @targetKey,
                'scraped', 'US', 'en-US', UTC_TIMESTAMP(6));
            """, ("@run", run.ToString()), ("@tenant", tenant.ToString()), ("@site", brand.SiteId.ToString()),
            ("@key", Guid.NewGuid().ToString()), ("@target", target.ToString()), ("@targetKey", new string('e', 64)));
        return new Fixture(tenant, brand.SiteId, run, target, prompt);
    }

    /// <summary>一条已成功的 Cloro ChatGPT 检测（默认来源筛选内），并登记到达（AnalysisEnqueue）。</summary>
    private static async Task<Guid> SeedCheckAsync(string cs, Fixture fixture, int sample, string? answer, DateTimeOffset captured)
    {
        var check = Guid.NewGuid();
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new MySqlCommand("""
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider,
                status, prompt_snapshot, answer, answer_present, captured_at, capture_mode, evidence_class,
                country, locale, run_target_id, sample_index, prompt_version_id, prompt_tags_snapshot,
                branded_status_snapshot, subject_config_version, model_version, duration_ms, created_at, updated_at)
            SELECT UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), p.id,
                'chatgpt', 'cloro', 'succeeded', p.content, @answer, @present, @captured,
                'scraped', 'observed_surface', 'US', 'en-US', UUID_TO_BIN(@target), @sample,
                p.current_version_id, JSON_ARRAY(), 'unbranded', b.subject_config_version, NULL, 100,
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM prompts p JOIN site_brand_settings b ON b.site_id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@check", check.ToString());
            insert.Parameters.AddWithValue("@tenant", fixture.Tenant.ToString());
            insert.Parameters.AddWithValue("@site", fixture.Site.ToString());
            insert.Parameters.AddWithValue("@run", fixture.Run.ToString());
            insert.Parameters.AddWithValue("@prompt", fixture.Prompt.ToString());
            insert.Parameters.AddWithValue("@target", fixture.Target.ToString());
            insert.Parameters.AddWithValue("@sample", sample);
            insert.Parameters.AddWithValue("@answer", answer ?? (object)DBNull.Value);
            insert.Parameters.AddWithValue("@present", !string.IsNullOrWhiteSpace(answer));
            insert.Parameters.AddWithValue("@captured", captured.UtcDateTime);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        await AnalysisEnqueue.QueueAsync(connection, transaction, check, CancellationToken.None);
        await transaction.CommitAsync();
        return check;
    }

    private static async Task ExecuteAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private const string Scope = "tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)";
    private const string AnalysisScope =
        "JOIN check_analysis a ON a.release_id = x.release_id AND a.check_id = x.check_id"
        + " WHERE a.tenant_id = UUID_TO_BIN(@tenant) AND a.site_id = UUID_TO_BIN(@site)";

    /// <summary>
    /// 按依赖顺序删除本用例的团队与品牌；每条语句都限定在该团队 / 品牌（不做整表清空）。其他 SQL 测试类会并行调用
    /// ProcessPendingAsync 处理整个测试库的待分析工作，因此分析结果表也要清理。
    /// </summary>
    private static async Task CleanupAsync(string cs, Guid tenant, Guid site)
    {
        var statements = new[]
        {
            $"DELETE FROM analytics_snapshot_projections WHERE {Scope};",
            $"DELETE FROM analytics_snapshots WHERE {Scope};",
            $"DELETE FROM analysis_jobs WHERE {Scope};",
            $"DELETE FROM reputation_check_work WHERE {Scope};",
            "DELETE q FROM query_term_facts q JOIN check_query_events x ON x.release_id = q.release_id AND x.check_id = q.check_id"
                + $" AND x.query_hash = q.query_hash {AnalysisScope};",
            $"DELETE x FROM citation_classifications x {AnalysisScope};",
            $"DELETE x FROM google_internal_events x {AnalysisScope};",
            $"DELETE x FROM citation_events x {AnalysisScope};",
            $"DELETE x FROM check_query_events x {AnalysisScope};",
            $"DELETE x FROM mention_evidence x {AnalysisScope};",
            $"DELETE x FROM check_subject_presence x {AnalysisScope};",
            $"DELETE FROM check_detailed_completions WHERE {Scope};",
            $"UPDATE check_analysis SET completed_event_id = NULL WHERE {Scope};",
            $"DELETE FROM check_analysis WHERE {Scope};",
            "DELETE e FROM analysis_events e JOIN analysis_check_work w ON w.release_id = e.release_id AND w.check_id = e.check_id"
                + " WHERE w.tenant_id = UUID_TO_BIN(@tenant) AND w.site_id = UUID_TO_BIN(@site);",
            $"DELETE FROM analysis_check_work WHERE {Scope};",
            $"DELETE FROM site_analysis_state WHERE {Scope};",
            $"DELETE FROM analysis_releases WHERE {Scope};",
            $"DELETE FROM analytics_check_arrivals WHERE {Scope};",
            $"DELETE FROM visibility_checks WHERE {Scope};",
            $"DELETE FROM run_engines WHERE run_id IN (SELECT id FROM visibility_runs WHERE {Scope});",
            $"DELETE FROM visibility_runs WHERE {Scope};",
            $"DELETE FROM schedule_slots WHERE schedule_id IN (SELECT id FROM collection_schedules WHERE {Scope});",
            $"DELETE FROM collection_schedules WHERE {Scope};",
            $"DELETE FROM collection_previews WHERE {Scope};",
            $"DELETE FROM prompt_imports WHERE {Scope};",
            "UPDATE prompts SET current_version_id = NULL WHERE site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompt_version_tags WHERE prompt_version_id IN (SELECT id FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site));",
            "DELETE FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site);",
            "DELETE FROM prompts WHERE site_id = UUID_TO_BIN(@site);",
            $"DELETE FROM prompt_groups WHERE {Scope};",
            $"DELETE FROM subject_config_revisions WHERE {Scope};",
            $"DELETE FROM subject_terms WHERE {Scope};",
            $"DELETE FROM competitors WHERE {Scope};",
            $"DELETE FROM tags WHERE {Scope};",
            $"DELETE FROM site_targets WHERE {Scope};",
            $"DELETE FROM site_brand_settings WHERE {Scope};",
            $"DELETE FROM onboarding_progress WHERE {Scope};",
            $"DELETE FROM brand_research_jobs WHERE {Scope};",
            "DELETE FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);",
            "DELETE FROM usage_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);",
            "DELETE FROM outbox_events WHERE tenant_id = UUID_TO_BIN(@tenant);",
            "DELETE FROM tenant_subscriptions WHERE tenant_id = UUID_TO_BIN(@tenant);",
            "DELETE FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant);",
            "DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant);",
        };
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            foreach (var sql in statements)
            {
                await using var command = new MySqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("@tenant", tenant.ToString());
                command.Parameters.AddWithValue("@site", site.ToString());
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }
}
