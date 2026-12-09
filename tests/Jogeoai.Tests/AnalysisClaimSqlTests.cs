using System.Data;
using System.Diagnostics;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;
using static Jogeoai.Tests.AnalysisProgressRefreshSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 共用隔离库 jogeoai_stage1_20260926 并经 ProcessPendingAsync 领取全库分析工作项的测试类（进度节流、两步领取、重算耗时），
/// 彼此不能并行：一个类造的工作项会被另一个类的领取处理，计数器与断言都会失真。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AnalysisStage1SqlCollection
{
    public const string Name = "Analysis stage1 SQL";
}

/// <summary>
/// 分析两步领取（第二批 W2）的隔离库测试（JOGEOAI_STAGE1_TEST_CONNECTION，库名必须是 jogeoai_stage1_20260926）。
/// 造数、清理沿用 AnalysisProgressRefreshSqlTests.WithSiteAsync：开始前确认库里没有别的未完成工作项，结束时删除整个租户。
/// 锁范围用另一个连接逐行 FOR UPDATE NOWAIT 探测（应用账号读不到 performance_schema.data_locks）。
/// 写回（check_detailed_completions 的外键）会对 release 行和 Check 行取共享锁，所以持有这两类行锁的用例只在锁内观察领取，
/// 放锁后再等写回完成。
/// </summary>
[Collection(AnalysisStage1SqlCollection.Name)]
public sealed class AnalysisClaimSqlTests(ITestOutputHelper output)
{
    private const string Worker = "w2-claim-worker";
    private const string OtherWorker = "w2-other-worker";
    private const int LockNowait = 3572; // ER_LOCK_NOWAIT
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    // 空队列：只做一次无锁的候选扫描，不开领取事务。
    [Stage1MySqlFact]
    public Task EmptyQueueScansOnceAndOpensNoClaimTransaction() => WithSiteAsync(async (cs, _) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));
        Assert.Equal(0, await analyzer.ProcessPendingAsync(Worker, 10));
        Assert.Equal(1, analyzer.CandidateScans);
        Assert.Equal(0, analyzer.ClaimTransactionsOpened);
    });

    // 锁范围：200 条待处理工作项。改动前的单条领取语句锁住扫到的全部候选；第二步只锁领到的那一行，且不锁 release 和 Check 行。
    [Stage1MySqlFact]
    public Task ClaimLocksOnlyTheClaimedWorkItem() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = Hour };
        var checks = await SeedChecksAsync(cs, site, 200);
        var job = await CreateJobAsync(analyzer, site);
        Assert.Equal(200, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'pending';",
            ("@release", job.ReleaseId.ToString())));

        var legacy = await MeasureLocksAsync(cs, job.ReleaseId, checks, AnalysisClaimSqlTextTests.LegacyClaimSql);
        var first = (await CandidatesAsync(cs, 10))[0];
        var twoStep = await MeasureLocksAsync(cs, job.ReleaseId, checks, AnalysisStore.ClaimLockSql,
            ("@release", first.Release.ToString()), ("@check", first.Check.ToString()));
        output.WriteLine("| 领取语句 | 被锁工作项行 | release 行被锁 | 被锁 Check 行 |");
        output.WriteLine("|---|---:|---|---:|");
        output.WriteLine($"| 改动前单条领取 | {legacy.WorkRows} | {legacy.Release} | {legacy.CheckRows} |");
        output.WriteLine($"| 两步领取第二步 | {twoStep.WorkRows} | {twoStep.Release} | {twoStep.CheckRows} |");

        Assert.True(legacy.WorkRows >= 200, $"改动前的领取语句只锁住 {legacy.WorkRows} 行工作项。");
        Assert.Equal((1, false, 0), (twoStep.WorkRows, twoStep.Release, twoStep.CheckRows));
        Assert.Equal(first.Release, job.ReleaseId);
        Assert.Equal(200, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'pending';",
            ("@release", job.ReleaseId.ToString())));
    });

    // 另一个事务持有 release 行锁：领取照常成功。用已发布版本造数，写回后的进度刷新直接返回。
    [Stage1MySqlFact]
    public Task ClaimSucceedsWhileAnotherTransactionHoldsTheReleaseRow() => WithSiteAsync(async (cs, site) =>
    {
        var check = (await SeedChecksAsync(cs, site, 1))[0];
        await QueueAsync(cs, check);
        await ClaimUnderForeignLockAsync(cs, site.PublishedRelease, check,
            "SELECT id FROM analysis_releases WHERE id = UUID_TO_BIN(@id) FOR UPDATE;", site.PublishedRelease);
    });

    // 另一个事务持有 Check 行锁：第二步仍能锁到工作项。
    [Stage1MySqlFact]
    public Task ClaimSucceedsWhileAnotherTransactionHoldsTheCheckRow() => WithSiteAsync(async (cs, site) =>
    {
        var check = (await SeedChecksAsync(cs, site, 1))[0];
        await QueueAsync(cs, check);
        await ClaimUnderForeignLockAsync(cs, site.PublishedRelease, check,
            "SELECT id FROM visibility_checks WHERE id = UUID_TO_BIN(@id) FOR UPDATE;", check);
    });

    // 另一个连接锁住第一个候选：本轮跳过它，领到第二个候选，而不是整轮落空。
    [Stage1MySqlFact]
    public Task LockedFirstCandidateIsSkippedAndTheSecondIsClaimed() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));
        foreach (var check in await SeedChecksAsync(cs, site, 3)) await QueueAsync(cs, check);
        var candidates = await CandidatesAsync(cs, 10);
        Assert.Equal(3, candidates.Count);

        await using (var holder = await LockAsync(cs, """
            SELECT 1 FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check) FOR UPDATE;
            """, ("@release", candidates[0].Release.ToString()), ("@check", candidates[0].Check.ToString())))
        {
            Assert.Equal(1, await analyzer.ProcessPendingAsync(Worker, 2));
        }
        Assert.Equal((1L, 2L), (analyzer.CandidateScans, analyzer.ClaimTransactionsOpened));
        Assert.Equal(new string?[] { "pending", "completed", "pending" }, await StatusesAsync(cs, candidates));

        Assert.Equal(2, await analyzer.ProcessPendingAsync(Worker, 10));
        Assert.Equal(new string?[] { "completed", "completed", "completed" }, await StatusesAsync(cs, candidates));
    });

    // 两个实例并发处理 60 条：每条只领取、处理一次，analysis_events 恰为 60 行，任务发布。
    [Stage1MySqlFact]
    public Task TwoStoresDrainingConcurrentlyProcessEachItemOnce() => WithSiteAsync(async (cs, site) =>
    {
        var database = new MySqlDatabase(cs);
        var first = new AnalysisStore(database);
        var second = new AnalysisStore(database);
        await SeedChecksAsync(cs, site, 60);
        var job = await CreateJobAsync(first, site);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 领取时对方正持有候选行的锁会领不到（SKIP LOCKED），所以按库里的剩余项而不是返回 0 结束。
        async Task<int> Drain(AnalysisStore store, string worker)
        {
            await start.Task;
            var count = 0;
            var clock = Stopwatch.StartNew();
            while (await CountAsync(cs, """
                SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status <> 'completed';
                """, ("@release", job.ReleaseId.ToString())) > 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), "并发处理超过 2 分钟仍未完成。");
                count += await store.ProcessPendingAsync(worker, 10);
            }
            return count;
        }
        var draining = Task.WhenAll(Task.Run(() => Drain(first, Worker)), Task.Run(() => Drain(second, OtherWorker)));
        start.SetResult();
        var processed = await draining;
        output.WriteLine($"两个实例分别处理 {processed[0]} / {processed[1]} 项；候选扫描 {first.CandidateScans} / {second.CandidateScans} 次，"
            + $"领取事务 {first.ClaimTransactionsOpened} / {second.ClaimTransactionsOpened} 个。");

        Assert.Equal(60, processed.Sum());
        Assert.Equal(60, await CountAsync(cs, "SELECT COUNT(*) FROM analysis_events WHERE release_id = UUID_TO_BIN(@release);",
            ("@release", job.ReleaseId.ToString())));
        // 每条只被领取一次：领取会把尝试次数加一。
        Assert.Equal(60, await CountAsync(cs, """
            SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed' AND attempt_count = 1;
            """, ("@release", job.ReleaseId.ToString())));
        var done = (await first.GetJobAsync(site.Tenant, site.Id, job.JobId))!;
        Assert.Equal(("published", 60, 60, 0), (done.Status, done.TotalChecks, done.CompletedChecks, done.FailedChecks));
        Assert.Equal("published", await ReleaseStatusAsync(cs, job.ReleaseId));
        Assert.Equal(job.ReleaseId, await PublishedReleaseAsync(cs, site));
    });

    // 两步之间候选被另一个 Worker 领走：本轮第一项的写回在站点状态行锁上等待时，另一个 Worker 领走第二个候选，本轮不再领它。
    [Stage1MySqlFact]
    public Task CandidateTakenBetweenTheStepsIsNotClaimed() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = Hour };
        await SeedChecksAsync(cs, site, 2);
        var job = await CreateJobAsync(analyzer, site);
        var candidates = await CandidatesAsync(cs, 10);
        Assert.Equal(2, candidates.Count);
        var (claimed, taken) = (candidates[0], candidates[1]);

        Task<int> running;
        await using (var holder = await LockAsync(cs, "SELECT site_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site) FOR UPDATE;",
            ("@site", site.Id.ToString())))
        {
            running = Task.Run(() => analyzer.ProcessPendingAsync(Worker, 10));
            Assert.Equal("processing", await WaitForClaimAsync(cs, claimed, running));
            await ExecAsync(cs, """
                UPDATE analysis_check_work SET status = 'processing', lease_owner = @owner, lease_version = lease_version + 1,
                    lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, attempt_count = attempt_count + 1, updated_at = UTC_TIMESTAMP(6)
                WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check) AND status = 'pending';
                """, ("@owner", OtherWorker), ("@release", taken.Release.ToString()), ("@check", taken.Check.ToString()));
        }
        Assert.Equal(1, await running);
        Assert.Equal((1L, 2L), (analyzer.CandidateScans, analyzer.ClaimTransactionsOpened));
        Assert.Equal(new string?[] { "completed", "processing" }, await StatusesAsync(cs, candidates));
        Assert.Equal(new string?[] { OtherWorker, "1" }, (await RowsAsync(cs, """
            SELECT lease_owner, attempt_count FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
            """, ("@release", taken.Release.ToString()), ("@check", taken.Check.ToString())))[0]);
        Assert.Equal("building", await ReleaseStatusAsync(cs, job.ReleaseId));
    });

    // 两步之间 release 失败（模拟进度刷新在站点状态行锁下把它置为 failed）：已领到的第一项照常写回，第二个候选不再被领取。
    // 与串行执行一致：领取先提交则该项完成，release 先失败则其余项不可领；release 最终为 failed。
    [Stage1MySqlFact]
    public Task CandidateOfAReleaseThatFailsBetweenTheStepsIsNotClaimed() => WithSiteAsync(async (cs, site) =>
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs)) { ProgressRefreshInterval = Hour };
        await SeedChecksAsync(cs, site, 2);
        var job = await CreateJobAsync(analyzer, site);
        var candidates = await CandidatesAsync(cs, 10);
        Assert.Equal(2, candidates.Count);

        Task<int> running;
        await using (var holder = await LockAsync(cs, "SELECT site_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site) FOR UPDATE;",
            ("@site", site.Id.ToString())))
        {
            running = Task.Run(() => analyzer.ProcessPendingAsync(Worker, 10));
            Assert.Equal("processing", await WaitForClaimAsync(cs, candidates[0], running));
            await using (var fail = new MySqlCommand("UPDATE analysis_releases SET status = 'failed' WHERE id = UUID_TO_BIN(@release) AND status = 'building';",
                holder.Connection, holder.Transaction))
            {
                fail.Parameters.AddWithValue("@release", job.ReleaseId.ToString());
                Assert.Equal(1, await fail.ExecuteNonQueryAsync());
            }
            await holder.Transaction.CommitAsync();
        }
        Assert.Equal(1, await running);
        Assert.Equal((1L, 2L), (analyzer.CandidateScans, analyzer.ClaimTransactionsOpened));
        Assert.Equal(new string?[] { "completed", "pending" }, await StatusesAsync(cs, candidates));
        Assert.Equal("failed", await ReleaseStatusAsync(cs, job.ReleaseId));
        Assert.Equal(site.PublishedRelease, await PublishedReleaseAsync(cs, site));
        Assert.Equal(0, await analyzer.ProcessPendingAsync(Worker, 10));
        Assert.Equal(2L, analyzer.ClaimTransactionsOpened);
    });

    private sealed record LockFootprint(int WorkRows, bool Release, int CheckRows);

    // A 在 READ COMMITTED 事务里执行领取语句并保持未提交；B 对该版本的每行工作项、release 行和每行 Check 各在自己的事务里
    // 试 FOR UPDATE NOWAIT，统计被 A 锁住的行数。
    private static async Task<LockFootprint> MeasureLocksAsync(string cs, Guid release, IReadOnlyList<Guid> checks, string claimSql,
        params (string Name, object? Value)[] args)
    {
        await using var holder = await LockAsync(cs, claimSql, args);
        await using var probe = new MySqlConnection(cs);
        await probe.OpenAsync();
        var work = 0;
        var locked = 0;
        foreach (var check in checks)
        {
            if (await IsLockedAsync(probe, "SELECT 1 FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check) FOR UPDATE NOWAIT;",
                ("@release", release.ToString()), ("@check", check.ToString()))) work++;
            if (await IsLockedAsync(probe, "SELECT 1 FROM visibility_checks WHERE id = UUID_TO_BIN(@check) FOR UPDATE NOWAIT;",
                ("@check", check.ToString()))) locked++;
        }
        var releaseLocked = await IsLockedAsync(probe, "SELECT 1 FROM analysis_releases WHERE id = UUID_TO_BIN(@release) FOR UPDATE NOWAIT;",
            ("@release", release.ToString()));
        return new LockFootprint(work, releaseLocked, locked);
    }

    private static async Task<bool> IsLockedAsync(MySqlConnection probe, string sql, params (string Name, object? Value)[] args)
    {
        await using var transaction = await probe.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var command = new MySqlCommand(sql, probe, transaction);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        try
        {
            await command.ExecuteScalarAsync();
            return false;
        }
        catch (MySqlException exception) when (exception.Number == LockNowait) { return true; }
        finally { await transaction.RollbackAsync(); }
    }

    // 持有 lockSql 锁住的行时运行一轮领取：工作项在锁内就变为 processing（或已完成），领取事务恰为一个；放锁后写回完成。
    private async Task ClaimUnderForeignLockAsync(string cs, Guid release, Guid check, string lockSql, Guid lockedId)
    {
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));
        Task<int> running;
        await using (await LockAsync(cs, lockSql, ("@id", lockedId.ToString())))
        {
            running = Task.Run(() => analyzer.ProcessPendingAsync(Worker, 10));
            var status = await WaitForClaimAsync(cs, new Candidate(release, check), running);
            output.WriteLine($"锁内观察到的工作项状态：{status}（processing 表示写回在等待对方放锁）。");
            Assert.Contains(status, new[] { "processing", "completed" });
            Assert.Equal(1L, analyzer.ClaimTransactionsOpened);
        }
        Assert.Equal(1, await running);
        Assert.Equal((1L, 1L), (analyzer.CandidateScans, analyzer.ClaimTransactionsOpened));
        Assert.Equal(new string?[] { "completed" }, await StatusesAsync(cs, [new Candidate(release, check)]));
        Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM check_analysis WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check) AND status = 'completed';",
            ("@release", release.ToString()), ("@check", check.ToString())));
    }

    // 轮询工作项状态，直到它被领取（processing / completed）；领取那一轮提前结束或超时则返回当时的状态。
    private static async Task<string?> WaitForClaimAsync(string cs, Candidate item, Task<int> running)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var status = (await StatusesAsync(cs, [item]))[0];
            if (status is "processing" or "completed") return status;
            if (running.IsCompleted)
            {
                await running;
                return (await StatusesAsync(cs, [item]))[0];
            }
            if (clock.Elapsed > TimeSpan.FromSeconds(15)) return status;
            await Task.Delay(20);
        }
    }

    private sealed record Candidate(Guid Release, Guid Check);

    // 与 ProcessPendingAsync 第一步相同的候选扫描。
    private static async Task<IReadOnlyList<Candidate>> CandidatesAsync(string cs, int limit)
        => (await RowsAsync(cs, AnalysisStore.ClaimCandidatesSql, ("@limit", limit)))
            .Select(row => new Candidate(Guid.Parse(row[0]!), Guid.Parse(row[1]!))).ToArray();

    private static async Task<string?[]> StatusesAsync(string cs, IReadOnlyList<Candidate> items)
    {
        var statuses = new string?[items.Count];
        for (var i = 0; i < items.Count; i++)
            statuses[i] = (await RowsAsync(cs, "SELECT status FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);",
                ("@release", items[i].Release.ToString()), ("@check", items[i].Check.ToString()))).SingleOrDefault()?[0];
        return statuses;
    }

    // 在新连接上开 READ COMMITTED 事务执行一条加锁语句并读完结果；释放（Dispose）时回滚，除非调用方已提交。
    private static async Task<LockHolder> LockAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        var connection = new MySqlConnection(cs);
        try
        {
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (var command = new MySqlCommand(sql, connection, transaction))
            {
                foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                await using var reader = await command.ExecuteReaderAsync();
                var rows = 0;
                while (await reader.ReadAsync()) rows++;
                Assert.Equal(1, rows);
            }
            return new LockHolder(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class LockHolder(MySqlConnection connection, MySqlTransaction transaction) : IAsyncDisposable
    {
        public MySqlConnection Connection => connection;

        public MySqlTransaction Transaction => transaction;

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
