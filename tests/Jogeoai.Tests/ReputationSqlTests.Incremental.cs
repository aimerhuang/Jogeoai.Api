using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 增量登记：只按 analysis_events 序号范围读取新完成的分析，资格与全量登记相同；没有新事件的资格变化留给全量兜底；
/// 读行数不随历史回答总量增长（会话级 Handler_read% 计数器）。与其他口碑 SQL 用例同一类，串行使用专用测试库。
/// </summary>
public sealed partial class ReputationSqlTests(ITestOutputHelper output)
{
    [ReputationMySqlFact]
    public async Task IncrementalEnqueueRegistersEachNewCompletionOnce()
    {
        var connectionString = ConnectionString();
        var database = new MySqlDatabase(connectionString);
        var analyzer = new AnalysisStore(database);
        var store = new ReputationStore(database);
        var fixture = await CreateFixtureAsync(connectionString, new ManagementStore(database));
        try
        {
            var start = await store.GetMaxAnalysisEventIdAsync();
            var check = await SeedCheckAsync(connectionString, fixture, fixture.PromptA, 1, "Acme is excellent.", "cloro",
                "chatgpt", "scraped", DateTimeOffset.UtcNow.AddMinutes(-5));
            await DrainAnalysisAsync(analyzer);
            Assert.True(await store.GetMaxAnalysisEventIdAsync() > start);

            // AutoEnqueueSinceUtc 的下界在增量登记里同样生效。
            Assert.Equal(0, await store.EnqueueAfterEventAsync(start, DateTimeOffset.UtcNow.AddDays(1), 200, 3));
            Assert.Equal(0L, await WorkCountAsync(connectionString, check));
            Assert.Equal(1, await store.EnqueueAfterEventAsync(start, DateTimeOffset.UnixEpoch, 200, 3));
            // 重叠回看会再次读到同一事件：INSERT IGNORE 与资格里的 NOT EXISTS 保证不重复登记。
            Assert.Equal(0, await store.EnqueueAfterEventAsync(start, DateTimeOffset.UnixEpoch, 200, 3));
            Assert.Equal(0, await store.EnqueueRecentAsync(DateTimeOffset.UnixEpoch, 200, 3));
            Assert.Equal(1L, await WorkCountAsync(connectionString, check));
            Assert.Equal(0, await store.EnqueueAfterEventAsync(await store.GetMaxAnalysisEventIdAsync(), DateTimeOffset.UnixEpoch, 200, 3));
        }
        finally
        {
            await CleanupFixtureAsync(connectionString, fixture);
        }
    }

    [ReputationMySqlFact]
    public async Task EligibleRowWithoutANewEventIsLeftToTheFullSweep()
    {
        var connectionString = ConnectionString();
        var database = new MySqlDatabase(connectionString);
        var analyzer = new AnalysisStore(database);
        var store = new ReputationStore(database);
        var fixture = await CreateFixtureAsync(connectionString, new ManagementStore(database));
        try
        {
            var start = await store.GetMaxAnalysisEventIdAsync();
            var check = await SeedCheckAsync(connectionString, fixture, fixture.PromptA, 1, "Acme is excellent.", "cloro",
                "chatgpt", "scraped", DateTimeOffset.UtcNow.AddMinutes(-5));
            await DrainAnalysisAsync(analyzer);
            Assert.Equal(1, await store.EnqueueAfterEventAsync(start, DateTimeOffset.UnixEpoch, 200, 3));

            // 工作项被删除后该回答重新可以登记，但没有新的完成事件：增量不登记，全量登记。
            await ExecuteAsync(connectionString, "DELETE FROM reputation_check_work WHERE check_id = UUID_TO_BIN(@check);",
                ("@check", check.ToString()));
            var newest = await store.GetMaxAnalysisEventIdAsync();
            Assert.Equal(0, await store.EnqueueAfterEventAsync(newest, DateTimeOffset.UnixEpoch, 200, 3));
            Assert.Equal(0L, await WorkCountAsync(connectionString, check));
            Assert.Equal(1, await store.EnqueueRecentAsync(DateTimeOffset.UnixEpoch, 200, 3));
            Assert.Equal(1L, await WorkCountAsync(connectionString, check));
        }
        finally
        {
            await CleanupFixtureAsync(connectionString, fixture);
        }
    }

    [ReputationMySqlFact]
    public async Task IncrementalEnqueueReadsTheSameRowsWhateverTheHistorySize()
    {
        const int SmallHistory = 20;
        const int LargeHistory = 200;
        var connectionString = ConnectionString();
        var database = new MySqlDatabase(connectionString);
        var analyzer = new AnalysisStore(database);
        var store = new ReputationStore(database);
        var fixture = await CreateFixtureAsync(connectionString, new ManagementStore(database));
        try
        {
            await SeedHistoryAsync(connectionString, fixture, analyzer, store, 0, SmallHistory);
            var small = await MeasureEnqueueReadsAsync(connectionString, fixture, analyzer, store, LargeHistory);
            await SeedHistoryAsync(connectionString, fixture, analyzer, store, SmallHistory, LargeHistory);
            var large = await MeasureEnqueueReadsAsync(connectionString, fixture, analyzer, store, LargeHistory + 1);

            output.WriteLine($"1x: analyses={small.Analyses} incremental={small.Incremental} full={small.Full} overhead={small.Overhead}");
            output.WriteLine($"10x: analyses={large.Analyses} incremental={large.Incremental} full={large.Full} overhead={large.Overhead}");
            output.WriteLine($"1x incremental counters: {small.IncrementalDetail}");
            output.WriteLine($"10x incremental counters: {large.IncrementalDetail}");
            output.WriteLine($"1x full counters: {small.FullDetail}");
            output.WriteLine($"10x full counters: {large.FullDetail}");
            output.WriteLine($"10x incremental plan:{Environment.NewLine}{large.Plan}");
            Assert.Equal(SmallHistory + 1, small.Analyses);
            Assert.Equal(LargeHistory + 2, large.Analyses);
            // 历史放大 10 倍：增量登记的读行数保持同一量级；对照的全量登记随历史增长，说明计数器能区分两者。
            Assert.InRange(large.Incremental, 1, Math.Max(small.Incremental, 1) * 2);
            Assert.True(large.Full >= small.Full * 5, $"full 1x={small.Full} 10x={large.Full}");
            // 执行计划：analysis_events 按主键范围读取，且排在所有被读表之前（第一行是 INSERT 目标表）。
            Assert.StartsWith("e type=range key=PRIMARY", large.Plan.Split(Environment.NewLine)[1]);
        }
        finally
        {
            await CleanupFixtureAsync(connectionString, fixture);
        }
    }

    private sealed record EnqueueReads(long Analyses, long Incremental, long Full, long Overhead, string IncrementalDetail,
        string FullDetail, string Plan);

    // 起点设在当前最新事件，再完成一条新分析；在测试自己的连接上分别执行增量与全量登记语句，按会话 Handler_read% 计数器做差。
    private static async Task<EnqueueReads> MeasureEnqueueReadsAsync(string connectionString, Fixture fixture,
        AnalysisStore analyzer, ReputationStore store, int index)
    {
        var start = await store.GetMaxAnalysisEventIdAsync();
        await SeedHistoryCheckAsync(connectionString, fixture, index);
        await DrainAnalysisAsync(analyzer);

        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        var plan = await ExplainAsync(connection, ReputationStore.EnqueueAfterEventSql, start);
        var (overhead, _, _) = await HandlerReadsAsync(connection, "DO 0;", start);
        var (incremental, incrementalDetail, incrementalInserted) =
            await HandlerReadsAsync(connection, ReputationStore.EnqueueAfterEventSql, start);
        var (full, fullDetail, fullInserted) = await HandlerReadsAsync(connection, ReputationStore.EnqueueRecentSql, start);
        Assert.Equal(1, incrementalInserted);
        Assert.Equal(0, fullInserted);

        await using var count = new MySqlCommand("SELECT COUNT(*) FROM check_analysis WHERE site_id = UUID_TO_BIN(@site);", connection);
        count.Parameters.AddWithValue("@site", fixture.Site.ToString());
        var analyses = Convert.ToInt64(await count.ExecuteScalarAsync());
        return new EnqueueReads(analyses, incremental - overhead, full - overhead, overhead, incrementalDetail, fullDetail, plan);
    }

    private static async Task<(long Total, string Detail, int Affected)> HandlerReadsAsync(MySqlConnection connection, string sql,
        long afterEvent)
    {
        var before = await SessionHandlerReadsAsync(connection);
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@afterEvent", afterEvent);
        command.Parameters.AddWithValue("@since", DateTimeOffset.UnixEpoch.UtcDateTime);
        command.Parameters.AddWithValue("@limit", 200);
        var affected = await command.ExecuteNonQueryAsync();
        var after = await SessionHandlerReadsAsync(connection);
        var deltas = after.ToDictionary(p => p.Key, p => p.Value - before.GetValueOrDefault(p.Key));
        var detail = string.Join(", ", deltas.Where(p => p.Value != 0).Select(p => $"{p.Key}={p.Value}"));
        return (deltas.Values.Sum(), detail, affected);
    }

    private static async Task<Dictionary<string, long>> SessionHandlerReadsAsync(MySqlConnection connection)
    {
        await using var command = new MySqlCommand("SHOW SESSION STATUS LIKE 'Handler_read%';", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) values[reader.GetString(0)] = long.Parse(reader.GetString(1));
        return values;
    }

    private static async Task<string> ExplainAsync(MySqlConnection connection, string sql, long afterEvent)
    {
        await using var command = new MySqlCommand("EXPLAIN " + sql, connection);
        command.Parameters.AddWithValue("@afterEvent", afterEvent);
        command.Parameters.AddWithValue("@since", DateTimeOffset.UnixEpoch.UtcDateTime);
        command.Parameters.AddWithValue("@limit", 200);
        await using var reader = await command.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
            lines.Add($"{reader["table"]} type={reader["type"]} key={reader["key"]} rows={reader["rows"]} extra={reader["Extra"]}");
        return string.Join(Environment.NewLine, lines);
    }

    // 第 index 条历史回答：两个问题交替，sample_index 在每个问题内递增（唯一键 run, prompt, target, sample）。
    private static Task<Guid> SeedHistoryCheckAsync(string connectionString, Fixture fixture, int index)
        => SeedCheckAsync(connectionString, fixture, index % 2 == 0 ? fixture.PromptA : fixture.PromptB, index / 2 + 1,
            index % 3 == 0 ? "Beta only." : "Acme is excellent.", "cloro", "chatgpt", "scraped",
            DateTimeOffset.UtcNow.AddMinutes(-60));

    private static async Task SeedHistoryAsync(string connectionString, Fixture fixture, AnalysisStore analyzer,
        ReputationStore store, int from, int to)
    {
        for (var i = from; i < to; i++) await SeedHistoryCheckAsync(connectionString, fixture, i);
        await DrainAnalysisAsync(analyzer);
        // 历史回答先全部登记，与本机稳态一致：全量扫描读全部分析，但不再插入。
        while (await store.EnqueueRecentAsync(DateTimeOffset.UnixEpoch, 5000, 3) > 0) { }
    }

    private static async Task DrainAnalysisAsync(AnalysisStore analyzer)
    {
        for (var i = 0; i < 50 && await analyzer.ProcessPendingAsync("reputation-test", 100) > 0; i++) { }
    }

    private static async Task<long> WorkCountAsync(string connectionString, Guid check)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM reputation_check_work WHERE check_id = UUID_TO_BIN(@check);", connection);
        command.Parameters.AddWithValue("@check", check.ToString());
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
