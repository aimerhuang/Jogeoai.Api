using System.Diagnostics;
using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 分析进度统计节流（A1）的隔离库测试（JOGEOAI_STAGE1_TEST_CONNECTION，库名必须是 jogeoai_stage1_20260926，已执行 001–067）。
/// ProcessPendingAsync 领取全库的分析工作项，所以每个用例先确认库里没有别的未完成工作项，再在自己新建的租户上造数，
/// 结束时删除该租户的全部行。完整统计的次数和扫描行数取自 AnalysisStore 的内部计数器。
/// </summary>
[Collection(AnalysisStage1SqlCollection.Name)]
public sealed class AnalysisProgressRefreshSqlTests(ITestOutputHelper output)
{
    private const string DatabaseName = "jogeoai_stage1_20260926";
    private const string Worker = "a1-progress-worker";
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    // 日常入库：已发布版本上的 Check 不加锁、不统计，事实照常写入。
    [Stage1MySqlFact]
    public Task IngestionIntoThePublishedReleaseMakesNoFullRefresh() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));
        var checks = await SeedChecksAsync(cs, site, 20);
        foreach (var check in checks) await QueueAsync(cs, check);

        Assert.Equal(20, await DrainAsync(analyzer));
        Assert.Equal(0, analyzer.FullRefreshCount);
        Assert.Equal(0, analyzer.FullRefreshRowsScanned);
        foreach (var check in checks)
        {
            var analysis = (await analyzer.GetCheckAnalysisAsync(site.Tenant, check))!;
            Assert.Equal((site.PublishedRelease, "completed"), (analysis.ReleaseId, analysis.Status));
            Assert.Contains(analysis.Mentions, mention => mention.SubjectId == site.Id);
        }
        Assert.Equal(20, await CountAsync(cs, "SELECT COUNT(*) FROM check_analysis WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed';",
            ("@release", site.PublishedRelease.ToString())));
    });

    // 重算直到发布：间隔 1 小时，只有建任务时和最后一项完成时做完整统计；最后一项所在的那次调用里就发布。
    [Stage1MySqlFact]
    public Task RebuildCountsOnlyFirstAndLastAndPublishesInTheFinalCall() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = Hour };
        await SeedChecksAsync(cs, site, 200);
        var job = await CreateJobAsync(analyzer, site);
        Assert.Equal(("processing", 200, 0), (job.Status, job.TotalChecks, job.CompletedChecks));
        Assert.Equal(1, analyzer.FullRefreshCount);

        Assert.Equal(100, await analyzer.ProcessPendingAsync(Worker, 100));
        var midway = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(("processing", 0), (midway.Status, midway.CompletedChecks));
        Assert.Equal("building", await ReleaseStatusAsync(cs, job.ReleaseId));
        Assert.Equal(100, await analyzer.ProcessPendingAsync(Worker, 100));

        var done = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(("published", 200, 200, 0), (done.Status, done.TotalChecks, done.CompletedChecks, done.FailedChecks));
        Assert.NotNull(done.PublishedAt);
        Assert.Equal("published", await ReleaseStatusAsync(cs, job.ReleaseId));
        Assert.Equal(job.ReleaseId, await PublishedReleaseAsync(cs, site));
        Assert.Equal(2, analyzer.FullRefreshCount);
        Assert.Equal(400, analyzer.FullRefreshRowsScanned);
        Assert.Equal(0, await analyzer.ProcessPendingAsync(Worker, 100));
        Assert.Equal(2, analyzer.FullRefreshCount);
    });

    // 重试耗尽：一项连续失败 5 次；它不算可处理的项，第 5 次失败后立即统计并把版本置为失败。
    [Stage1MySqlFact]
    public Task ExhaustedItemFailsTheReleaseOnceNothingIsLeftToProcess() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = Hour };
        var checks = await SeedChecksAsync(cs, site, 20);
        var job = await CreateJobAsync(analyzer, site);
        var poisoned = checks[7];
        // 完成事件已存在：CompleteAsync 每次插入都撞唯一键，这一项每次尝试都失败。
        await ExecAsync(cs, """
            INSERT INTO analysis_events (release_id, check_id, completed_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UTC_TIMESTAMP(6));
            """, ("@release", job.ReleaseId.ToString()), ("@check", poisoned.ToString()));

        Assert.Equal(20, await analyzer.ProcessPendingAsync(Worker, 100));
        for (var attempt = 2; attempt <= 5; attempt++)
        {
            Assert.Equal("building", await ReleaseStatusAsync(cs, job.ReleaseId));
            // 跳过 5 秒的重试退避。
            await ExecAsync(cs, """
                UPDATE analysis_check_work SET updated_at = updated_at - INTERVAL 10 SECOND
                WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
                """, ("@release", job.ReleaseId.ToString()), ("@check", poisoned.ToString()));
            Assert.Equal(1, await analyzer.ProcessPendingAsync(Worker, 100));
        }

        var work = (await RowsAsync(cs, """
            SELECT status, attempt_count FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
            """, ("@release", job.ReleaseId.ToString()), ("@check", poisoned.ToString())))[0];
        Assert.Equal(new string?[] { "failed", "5" }, work);
        var failed = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(("failed", 20, 19, 1), (failed.Status, failed.TotalChecks, failed.CompletedChecks, failed.FailedChecks));
        Assert.NotNull(failed.ErrorSummary);
        Assert.Equal("failed", await ReleaseStatusAsync(cs, job.ReleaseId));
        Assert.Equal(site.PublishedRelease, await PublishedReleaseAsync(cs, site));
        Assert.Equal(2, analyzer.FullRefreshCount);
        Assert.Equal(0, await analyzer.ProcessPendingAsync(Worker, 100));
    });

    // 滞后补做：间隔 200 毫秒；处理几项后停下，300 毫秒后一次领不到项的调用也把任务计数补到实际值。
    [Stage1MySqlFact]
    public Task SkippedCountIsRedoneByTheNextCallEvenWithNothingToClaim() => WithSiteAsync(async (cs, site) =>
    {
        var interval = TimeSpan.FromMilliseconds(200);
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = interval };
        await SeedChecksAsync(cs, site, 30);
        var clock = Stopwatch.StartNew();
        var job = await CreateJobAsync(analyzer, site);
        Assert.Equal(5, await analyzer.ProcessPendingAsync(Worker, 5));
        var stale = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        // 建任务时的完整统计到这里不足一个间隔：其后的刷新都被跳过，任务计数还停在 0。
        if (clock.Elapsed < interval) Assert.Equal(0, stale.CompletedChecks);
        output.WriteLine($"处理 5 项后用时 {clock.Elapsed.TotalMilliseconds:F0} ms，任务完成计数 {stale.CompletedChecks}。");

        // 其余项由另一个 Worker 持有租约，下一次调用领不到项。
        await ExecAsync(cs, """
            UPDATE analysis_check_work SET status = 'processing', lease_owner = 'a1-other-worker', lease_version = lease_version + 1,
                lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND status = 'pending';
            """, ("@release", job.ReleaseId.ToString()));
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        var before = analyzer.FullRefreshCount;
        Assert.Equal(0, await analyzer.ProcessPendingAsync(Worker, 10));
        var caughtUp = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(5, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed';",
            ("@release", job.ReleaseId.ToString())));
        Assert.Equal(("processing", 30, 5, 0), (caughtUp.Status, caughtUp.TotalChecks, caughtUp.CompletedChecks, caughtUp.FailedChecks));
        if (stale.CompletedChecks != 5) Assert.Equal(before + 1, analyzer.FullRefreshCount);

        await ExecAsync(cs, """
            UPDATE analysis_check_work SET status = 'pending', lease_owner = NULL, lease_until = NULL
            WHERE release_id = UUID_TO_BIN(@release) AND lease_owner = 'a1-other-worker';
            """, ("@release", job.ReleaseId.ToString()));
        Assert.Equal(25, await DrainAsync(analyzer));
        var done = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(("published", 30, 30, 0), (done.Status, done.TotalChecks, done.CompletedChecks, done.FailedChecks));
        Assert.Equal(job.ReleaseId, await PublishedReleaseAsync(cs, site));
    });

    // 并发收尾：两个进程（两个实例，各自节流）同时处理同一版本的最后几项；最后一次刷新总能看到全部终态，发布不推迟。
    [Stage1MySqlFact]
    public Task TwoStoresFinishingTheSameReleasePublishItOnceWithCorrectCounts() => WithSiteAsync(async (cs, site) =>
    {
        var database = new MySqlDatabase(cs);
        var first = new AnalysisStore(database) { ProgressRefreshInterval = Hour };
        var second = new AnalysisStore(database) { ProgressRefreshInterval = Hour };
        await SeedChecksAsync(cs, site, 60);
        for (var round = 1; round <= 3; round++)
        {
            var job = await CreateJobAsync(first, site);
            Assert.Equal(40, await first.ProcessPendingAsync(Worker, 40));
            // 两边同时起步，每次只领一项，直到该版本没有可处理的项，让两个实例的领取、完成和刷新交错。
            // 领取时对方正持有候选行的锁会领不到（SKIP LOCKED），所以不能以返回 0 作为结束条件。
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<int> Finish(AnalysisStore store, string worker)
            {
                await start.Task;
                var count = 0;
                while (await CountAsync(cs, """
                    SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status <> 'completed';
                    """, ("@release", job.ReleaseId.ToString())) > 0)
                    count += await store.ProcessPendingAsync(worker, 1);
                return count;
            }
            var finishing = Task.WhenAll(Task.Run(() => Finish(first, Worker)), Task.Run(() => Finish(second, "a1-progress-second")));
            start.SetResult();
            var processed = await finishing;
            Assert.Equal(20, processed.Sum());

            // 两个循环都已结束，此后没有任何调用：发布不能等到下一次补做。
            var done = (await first.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
            Assert.Equal(("published", 60, 60, 0), (done.Status, done.TotalChecks, done.CompletedChecks, done.FailedChecks));
            Assert.Equal("published", await ReleaseStatusAsync(cs, job.ReleaseId));
            Assert.Equal(job.ReleaseId, await PublishedReleaseAsync(cs, site));
            Assert.Equal(60, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_events WHERE release_id = UUID_TO_BIN(@release);",
                ("@release", job.ReleaseId.ToString())));
            Assert.Equal(0, await CountAsync(cs, """
                SELECT COUNT(*) FROM analysis_releases WHERE site_id = UUID_TO_BIN(@site) AND status = 'building';
                """, ("@site", site.Id.ToString())));
            output.WriteLine($"第 {round} 轮：两个实例分别处理 {processed[0]} / {processed[1]} 项，"
                + $"累计完整统计 {first.FullRefreshCount} / {second.FullRefreshCount} 次。");
        }
    });

    // 测量：10,000 条 Check 的全站重算，分别用「每次都统计」（间隔 0）和默认间隔跑到发布。
    // 两种模式各用一个新品牌，跑完即删除：第二次运行时库里不留第一次的 10,000 行工作项，两次的条件相同。
    [Stage1MySqlFact]
    public async Task MeasureTenThousandCheckRebuildWithAndWithoutTheThrottle()
    {
        const int checks = 10_000;
        var everyTime = await MeasureOnNewSiteAsync(checks, TimeSpan.Zero);
        var throttled = await MeasureOnNewSiteAsync(checks, null);
        output.WriteLine("| 模式 | 完整统计次数 | 统计扫描行数 | Innodb_rows_read 差值（参考） | 总耗时 |");
        output.WriteLine("|---|---:|---:|---:|---:|");
        foreach (var (name, m) in new[] { ("间隔 0（每次都统计）", everyTime), ("默认 2 秒", throttled) })
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {name} | {m.Refreshes:N0} | {m.RowsScanned:N0} | {m.InnodbRowsRead:N0} | {m.Elapsed.TotalSeconds:F1} s |"));

        Assert.Equal(checks + 1, everyTime.Refreshes);
        Assert.Equal((checks + 1L) * checks, everyTime.RowsScanned);
        // 同一进程内两次完整统计至少相隔 2 秒；另加建任务时和最后一项各一次。
        Assert.InRange(throttled.Refreshes, 2, 3 + (long)(throttled.Elapsed.TotalSeconds / 2));
        Assert.Equal(throttled.Refreshes * checks, throttled.RowsScanned);
    }

    internal sealed record Fixture(Guid Tenant, Guid Id, Guid Prompt, Guid PublishedRelease);

    private sealed record Measurement(long Refreshes, long RowsScanned, long InnodbRowsRead, TimeSpan Elapsed);

    /// <param name="interval">为 null 时用默认间隔。</param>
    private static async Task<Measurement> MeasureOnNewSiteAsync(int checks, TimeSpan? interval)
    {
        Measurement? result = null;
        await WithSiteAsync(async (cs, site) =>
        {
            await SeedChecksAsync(cs, site, checks);
            var database = new MySqlDatabase(cs);
            result = await MeasureAsync(cs, site,
                interval is { } value ? new AnalysisStore(database) { ProgressRefreshInterval = value } : new AnalysisStore(database));
        });
        return result!;
    }

    private static async Task<Measurement> MeasureAsync(string cs, Fixture site, AnalysisStore analyzer)
    {
        var rowsBefore = await InnodbRowsReadAsync(cs);
        var clock = Stopwatch.StartNew();
        var job = await CreateJobAsync(analyzer, site);
        var processed = await DrainAsync(analyzer);
        clock.Stop();
        var rowsRead = await InnodbRowsReadAsync(cs) - rowsBefore;
        var done = (await analyzer.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(job.TotalChecks, processed);
        Assert.Equal(("published", job.TotalChecks, 0), (done.Status, done.CompletedChecks, done.FailedChecks));
        Assert.Equal(job.ReleaseId, await PublishedReleaseAsync(cs, site));
        return new Measurement(analyzer.FullRefreshCount, analyzer.FullRefreshRowsScanned, rowsRead, clock.Elapsed);
    }

    internal static async Task<long> InnodbRowsReadAsync(string cs)
        => long.Parse((await RowsAsync(cs, "SHOW GLOBAL STATUS LIKE 'Innodb_rows_read';"))[0][1]!, CultureInfo.InvariantCulture);

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_STAGE1_TEST_CONNECTION。");
        Assert.Equal(DatabaseName, new MySqlConnectionStringBuilder(value!).Database);
        return value!;
    }

    internal static async Task WithSiteAsync(Func<string, Fixture, Task> body)
    {
        var cs = ConnectionString();
        // 计数器按实例累计全库的刷新：库里另有未完成的工作项时，本类的断言不成立，也不应替别的用例处理它们。
        Assert.Equal(0, await CountAsync(cs, """
            SELECT COUNT(*) FROM analysis_check_work w JOIN analysis_releases r ON r.id = w.release_id
            WHERE r.status IN ('published','building')
              AND (w.status IN ('pending','processing') OR (w.status = 'failed' AND w.attempt_count < 5));
            """));
        var tenant = Guid.NewGuid();
        try
        {
            await ExecAsync(cs, """
                INSERT INTO tenants (id, name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 'analysis progress refresh', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@tenant", tenant.ToString()));
            var management = new ManagementStore(new MySqlDatabase(cs));
            var brand = await management.CreateBrandAsync(tenant,
                new BrandWrite("Acme", $"{tenant:N}.progress.test", Description: "测试品牌提供设备与服务。"));
            var prompt = await management.CreatePromptAsync(tenant, brand.SiteId, new PromptWrite("best tools"));
            await using (var connection = new MySqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await AnalysisEnqueue.EnsureSiteStateAsync(connection, transaction, tenant, brand.SiteId, CancellationToken.None);
                await transaction.CommitAsync();
            }
            var site = new Fixture(tenant, brand.SiteId, prompt.PromptId, Guid.Empty);
            await body(cs, site with { PublishedRelease = await PublishedReleaseAsync(cs, site) });
        }
        finally { await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant); }
    }

    // 新建一个 Run，每 250 条 Check 一个采集目标（sample_index 是 TINYINT）；回答都提到品牌 Acme。只写 Check，不入队。
    internal static async Task<IReadOnlyList<Guid>> SeedChecksAsync(string cs, Fixture site, int count)
    {
        var run = Guid.NewGuid();
        await ExecAsync(cs, """
            SET SESSION cte_max_recursion_depth = 100000;
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key,
                requested_at, total_checks, succeeded_checks, created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'succeeded', @key,
                UTC_TIMESTAMP(6), @count, @count, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode, country, locale, created_at)
            WITH RECURSIVE seq (n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM seq WHERE n + 1 < CEIL(@count / 250))
            SELECT UUID_TO_BIN(UUID()), UUID_TO_BIN(@run), 'chatgpt', 'cloro', SHA2(CONCAT(@run, ':', n), 256),
                   'scraped', 'US', 'en-US', UTC_TIMESTAMP(6)
            FROM seq;
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine,
                provider, status, prompt_snapshot, answer, answer_present, captured_at,
                capture_mode, evidence_class, country, locale, run_target_id, sample_index,
                prompt_version_id, prompt_tags_snapshot, branded_status_snapshot,
                subject_config_version, created_at, updated_at)
            WITH RECURSIVE seq (n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM seq WHERE n + 1 < @count)
            SELECT UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run),
                   p.id, 'chatgpt', 'cloro', 'succeeded', p.content, CONCAT('Answer ', seq.n, ' recommends Acme.'), TRUE,
                   UTC_TIMESTAMP(6), 'scraped', 'observed_surface', 'US', 'en-US',
                   e.id, seq.n MOD 250 + 1, p.current_version_id, JSON_ARRAY(), 'unbranded',
                   b.subject_config_version, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM seq JOIN run_engines e ON e.run_id = UUID_TO_BIN(@run) AND e.target_key = SHA2(CONCAT(@run, ':', seq.n DIV 250), 256)
            JOIN prompts p ON p.id = UUID_TO_BIN(@prompt) JOIN site_brand_settings b ON b.site_id = p.site_id;
            """, ("@run", run.ToString()), ("@tenant", site.Tenant.ToString()), ("@site", site.Id.ToString()),
            ("@key", Guid.NewGuid().ToString()), ("@count", count), ("@prompt", site.Prompt.ToString()));
        var checks = (await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) ORDER BY id;",
            ("@run", run.ToString()))).Select(row => Guid.Parse(row[0]!)).ToArray();
        Assert.Equal(count, checks.Length);
        return checks;
    }

    // 采集完成事务里的入队（日常入库路径）。
    internal static async Task QueueAsync(string cs, Guid check)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await AnalysisEnqueue.QueueAsync(connection, transaction, check, CancellationToken.None);
        await transaction.CommitAsync();
    }

    internal static Task<AnalysisJobView> CreateJobAsync(AnalysisStore analyzer, Fixture site)
        => analyzer.CreateJobAsync(site.Tenant, site.Id, $"a1-progress-{Guid.NewGuid():N}", new AnalysisJobRequest());

    private static async Task<int> DrainAsync(AnalysisStore analyzer)
    {
        var processed = 0;
        for (int batch; (batch = await analyzer.ProcessPendingAsync(Worker, 100)) > 0;) processed += batch;
        return processed;
    }

    internal static async Task<string?> ReleaseStatusAsync(string cs, Guid release)
        => (await RowsAsync(cs, "SELECT status FROM analysis_releases WHERE id = UUID_TO_BIN(@release);", ("@release", release.ToString())))
            .SingleOrDefault()?[0];

    internal static async Task<Guid> PublishedReleaseAsync(string cs, Fixture site)
        => Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(published_release_id) FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", site.Id.ToString())))[0][0]!);

    internal static async Task<long> CountAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => long.Parse((await RowsAsync(cs, sql, args))[0][0]!, CultureInfo.InvariantCulture);
}
