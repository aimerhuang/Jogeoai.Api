using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Jogeoai.Infrastructure;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 全站重算耗时的测量用例（第二批 W2），默认跳过：同时设置 JOGEOAI_STAGE1_TEST_CONNECTION（库名 jogeoai_stage1_20260926）
/// 和 JOGEOAI_REBUILD_TIMING_CHECKS（逗号分隔的 Check 数，例如 "1000" 或 "1000,10000"）才运行。
/// 与 AnalysisWorker 一样每次调用 ProcessPendingAsync 处理至多 10 条，直到发布；输出耗时、全局 Innodb_rows_read 差值，
/// 以及 AnalysisStore 上存在的领取计数器（用反射读取，改动前的构建没有这些计数器时显示为 -）。
/// JOGEOAI_REBUILD_TIMING_SHAPE 选 Check 的形态（第二批 W1）：缺省 minimal，回答只提到一次品牌，没有搜索词和引用；
/// representative 按本机平均值造明细：6 个搜索词（每个产生 60 条比较词，共 360 条）、21 条外部引用、9 处品牌命中。
/// 与 AnalysisProgressRefreshSqlTests 共用造数方法和库，两者不要同时运行。
/// </summary>
[Collection(AnalysisStage1SqlCollection.Name)]
public sealed class AnalysisRebuildTimingSqlTests(ITestOutputHelper output)
{
    private const string Worker = "w2-timing-worker";

    [RebuildTimingFact]
    public async Task MeasureFullSiteRebuild()
    {
        var sizes = Environment.GetEnvironmentVariable("JOGEOAI_REBUILD_TIMING_CHECKS")!
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        var shape = Environment.GetEnvironmentVariable("JOGEOAI_REBUILD_TIMING_SHAPE") is { Length: > 0 } value ? value : "minimal";
        Assert.Contains(shape, new[] { "minimal", "representative" });
        output.WriteLine($"形态：{shape}");
        output.WriteLine("| Check 数 | 总耗时 | Innodb_rows_read 差值（参考） | 候选扫描次数 | 领取事务数 | 写回往返次数 |");
        output.WriteLine("|---:|---:|---:|---:|---:|---:|");
        foreach (var size in sizes)
        {
            await AnalysisProgressRefreshSqlTests.WithSiteAsync(async (cs, site) =>
            {
                await AnalysisProgressRefreshSqlTests.SeedChecksAsync(cs, site, size);
                if (shape == "representative") await AddRepresentativeDetailAsync(cs, site);
                var analyzer = new AnalysisStore(new MySqlDatabase(cs));
                var rowsBefore = await AnalysisProgressRefreshSqlTests.InnodbRowsReadAsync(cs);
                var clock = Stopwatch.StartNew();
                var job = await AnalysisProgressRefreshSqlTests.CreateJobAsync(analyzer, site);
                var processed = 0;
                for (int batch; (batch = await analyzer.ProcessPendingAsync(Worker, 10)) > 0;) processed += batch;
                clock.Stop();
                var rowsRead = await AnalysisProgressRefreshSqlTests.InnodbRowsReadAsync(cs) - rowsBefore;
                var done = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
                Assert.Equal(job.TotalChecks, processed);
                Assert.Equal(("published", job.TotalChecks, 0), (done.Status, done.CompletedChecks, done.FailedChecks));
                Assert.Equal(job.ReleaseId, await AnalysisProgressRefreshSqlTests.PublishedReleaseAsync(cs, site));
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {size:N0} | {clock.Elapsed.TotalSeconds:F1} s | {rowsRead:N0} | {Counter(analyzer, "CandidateScans")} | {Counter(analyzer, "ClaimTransactionsOpened")} | {Counter(analyzer, "WriteBackRoundTrips")} |"));
            });
        }
    }

    // 本机平均形态（PRD 基线：每条 Check 平均 6 个搜索词、364 条比较词、21 条外部引用、9 处命中）。Prompt 是 "best tools"，
    // 每个搜索词含这两个词和 58 个不同的词，比较词为两者并集 60 条。
    private static async Task AddRepresentativeDetailAsync(string cs, AnalysisProgressRefreshSqlTests.Fixture site)
    {
        var queries = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, 6)
            .Select(query => "best tools " + string.Join(' ', Enumerable.Range(1, 58).Select(word => $"q{query}w{word:D2}"))).ToArray());
        await TeamMonitoringConfigSqlTests.ExecAsync(cs, """
            SET SESSION cte_max_recursion_depth = 100000;
            UPDATE visibility_checks SET answer = REPEAT('Acme is listed. ', 9), search_queries = @queries,
                query_availability = 'available'
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
            INSERT INTO citations (id, check_id, normalized_url, title, source_domain, position, created_at)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 21)
            SELECT UUID_TO_BIN(UUID()), c.id, CONCAT('https://source', seq.n, '.test/article/', seq.n), CONCAT('Source ', seq.n),
                   CONCAT('source', seq.n, '.test'), seq.n, UTC_TIMESTAMP(6)
            FROM visibility_checks c JOIN seq
            WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site);
            """, ("@queries", queries), ("@tenant", site.Tenant.ToString()), ("@site", site.Id.ToString()));
    }

    private static string Counter(AnalysisStore analyzer, string name)
        => typeof(AnalysisStore).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?.GetValue(analyzer) is long value ? value.ToString("N0", CultureInfo.InvariantCulture) : "-";
}

/// <summary>仅在同时设置 JOGEOAI_STAGE1_TEST_CONNECTION 和 JOGEOAI_REBUILD_TIMING_CHECKS 时运行的测量用例。</summary>
public sealed class RebuildTimingFactAttribute : FactAttribute
{
    public RebuildTimingFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_REBUILD_TIMING_CHECKS")))
            Skip = "测量用例：需同时设置 JOGEOAI_STAGE1_TEST_CONNECTION 和 JOGEOAI_REBUILD_TIMING_CHECKS。";
    }
}
