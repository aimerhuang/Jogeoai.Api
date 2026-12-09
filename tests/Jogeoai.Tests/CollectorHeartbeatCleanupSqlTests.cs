using Jogeoai.Application;
using Jogeoai.Infrastructure;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 本类与同库的 CollectorSessionPoolSqlTests 都建租户与品牌；两个类同时建品牌时 fixture 会死锁（1213），所以本集合不与其他集合并行。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CollectorHeartbeatCleanupSqlCollection
{
    public const string Name = "Collector heartbeat cleanup isolated SQL";
}

/// <summary>
/// 心跳行保留期清理（第二批 W6）的隔离库测试：JOGEOAI_COLLECTOR_POOL_TEST_CONNECTION，库名须含 _test，已执行全部迁移。
/// 清理是全库范围的，断言只针对本用例的租户；每个用例新建两个租户，在 finally 删除自己写入的 collector_attempts 行。
/// </summary>
[Collection(CollectorHeartbeatCleanupSqlCollection.Name)]
public sealed class CollectorHeartbeatCleanupSqlTests
{
    private static readonly string[] EventKinds = ["leased", "heartbeat", "accepted", "duplicate", "stale", "failed"];

    /// <summary>
    /// 两个租户、三个（租户, 地区）分区、六种事件类型，每种都有远早于截止、早于截止 1 微秒、恰为截止和晚于截止的行。
    /// 按默认保留期跑到一轮删 0 行后：只有早于截止的心跳行消失，其余行（含恰为截止的心跳行）逐列逐行不变。
    /// </summary>
    [CollectorPoolMySqlFact]
    public async Task OnlyHeartbeatRowsOlderThanTheRetentionAreDeletedAndEveryOtherRowIsUnchanged()
    {
        var a = await CollectorSessionPoolSqlTests.PoolFixture.CreateAsync(1);
        var b = await CollectorSessionPoolSqlTests.PoolFixture.CreateAsync(1);
        try
        {
            var now = DateTime.UtcNow;
            now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var cutoff = now - TimeSpan.FromDays(30);
            var expired = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (fixture, region) in new[] { (a, "cn"), (a, "overseas"), (b, "cn") })
            {
                var task = await TaskAsync(fixture);
                foreach (var kind in EventKinds)
                {
                    foreach (var created in new[]
                             {
                                 cutoff.AddDays(-10), cutoff.AddTicks(-TimeSpan.TicksPerMicrosecond), cutoff, cutoff.AddDays(1), now
                             })
                    {
                        var id = await InsertAsync(fixture, task, region, kind, created);
                        if (kind == "heartbeat" && created < cutoff) expired.Add(id);
                    }
                }
            }
            Assert.Equal(3 * 2, expired.Count);
            var before = await SnapshotAsync(a, b);
            Assert.Equal(3 * EventKinds.Length * 5, before.Count);

            var worker = Worker(new CollectorHeartbeatCleanupOptions());
            var passes = 0;
            while (await worker.RunPassAsync(now) > 0) Assert.True(++passes < 20, "The cleanup drains within a few passes.");

            var after = await SnapshotAsync(a, b);
            var expected = before.Where(row => !expired.Contains(row[0])).ToList();
            Assert.Equal(before.Count - expired.Count, after.Count);
            Assert.Equal(expected.Select(Join), after.Select(Join));
            // 恰为截止时刻的心跳行不早于截止，保留。
            Assert.Equal(3, after.Count(row => row[6] == "heartbeat" && row[10] == Format(cutoff)));
        }
        finally
        {
            await DeleteAttemptsAsync(a);
            await DeleteAttemptsAsync(b);
        }
    }

    /// <summary>
    /// 时钟定在 2001 年，以排除库里其他行。积压 35 行过期心跳（分在三个分区）、批大小 10、每轮 2 批：
    /// 第一轮两批各 10 行，第二轮 10 行和 5 行，第三轮 0 行；每批都不超过 10 行，跨分区时按剩余额度续删。
    /// 同期的其他事件行和截止之后的心跳行不动。
    /// </summary>
    [CollectorPoolMySqlFact]
    public async Task ABacklogLargerThanOnePassIsDrainedOverSeveralPassesWithEveryBatchWithinTheLimit()
    {
        var a = await CollectorSessionPoolSqlTests.PoolFixture.CreateAsync(1);
        var b = await CollectorSessionPoolSqlTests.PoolFixture.CreateAsync(1);
        try
        {
            var cutoff = new DateTime(2001, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            var store = new CollectorHeartbeatCleanupStore(new MySqlDatabase(ConnectionString()));
            // 清掉此前中断的运行留下的 2001 年心跳行，使下面的计数精确。
            while (await store.DeleteExpiredBatchAsync(cutoff, 1000) > 0) { }

            var start = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var (fixture, region, count) in new[] { (a, "cn", 13), (a, "overseas", 12), (b, "cn", 10) })
            {
                var task = await TaskAsync(fixture);
                for (var i = 0; i < count; i++) await InsertAsync(fixture, task, region, "heartbeat", start.AddMinutes(i));
                foreach (var kind in EventKinds.Where(kind => kind != "heartbeat"))
                    await InsertAsync(fixture, task, region, kind, start.AddMinutes(1));
                await InsertAsync(fixture, task, region, "heartbeat", cutoff.AddDays(30));
            }
            var before = await SnapshotAsync(a, b);
            Assert.Equal(35, before.Count(row => row[6] == "heartbeat" && string.CompareOrdinal(row[10], Format(cutoff)) < 0));

            var recording = new RecordingStore(store);
            var worker = new CollectorHeartbeatCleanupWorker(NullLogger<CollectorHeartbeatCleanupWorker>.Instance, recording,
                Options.Create(new CollectorHeartbeatCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 2 }));
            var utcNow = cutoff + new CollectorHeartbeatCleanupOptions().Retention;

            Assert.Equal(20, await worker.RunPassAsync(utcNow));
            Assert.Equal(15, await worker.RunPassAsync(utcNow));
            Assert.Equal(0, await worker.RunPassAsync(utcNow));
            Assert.Equal([10, 10, 10, 5, 0], recording.Deleted);
            Assert.All(recording.Calls, call => Assert.Equal((cutoff, 10), call));

            var after = await SnapshotAsync(a, b);
            var expected = before.Where(row => row[6] != "heartbeat" || string.CompareOrdinal(row[10], Format(cutoff)) >= 0).ToList();
            Assert.Equal(3 * 5 + 3, expected.Count);
            Assert.Equal(expected.Select(Join), after.Select(Join));
        }
        finally
        {
            await DeleteAttemptsAsync(a);
            await DeleteAttemptsAsync(b);
        }
    }

    private static CollectorHeartbeatCleanupWorker Worker(CollectorHeartbeatCleanupOptions options)
        => new(NullLogger<CollectorHeartbeatCleanupWorker>.Instance,
            new CollectorHeartbeatCleanupStore(new MySqlDatabase(ConnectionString())), Options.Create(options));

    private static string ConnectionString() => Environment.GetEnvironmentVariable("JOGEOAI_COLLECTOR_POOL_TEST_CONNECTION")!;

    private static Task<string> TaskAsync(CollectorSessionPoolSqlTests.PoolFixture fixture)
        => fixture.ScalarAsync<string>(
            "SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant) ORDER BY id LIMIT 1;");

    /// <summary>写一行尝试记录；可选列按事件类型填入不同的值（failed 必须带失败码，其他类型不能带），返回行 id 的十六进制。</summary>
    private static async Task<string> InsertAsync(CollectorSessionPoolSqlTests.PoolFixture fixture, string task, string region,
        string kind, DateTime createdAt)
    {
        var id = Guid.NewGuid().ToString();
        await fixture.ExecAsync("""
            INSERT INTO collector_attempts (id, tenant_id, collector_task_id, lease_version, node_id, region, event_kind,
                idempotency_key, payload_hash, error_code, created_at, session_profile_id, app_binding_id)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@task), @version, @node, @region, @kind,
                @key, @hash, @error, @created, UUID_TO_BIN(@profile), UUID_TO_BIN(@binding));
            """,
            ("@id", id), ("@task", task), ("@version", kind.Length), ("@node", $"w6-node-{kind}"), ("@region", region), ("@kind", kind),
            ("@key", kind is "accepted" or "duplicate" ? $"w6-key-{id}" : null),
            ("@hash", kind is "accepted" or "duplicate" ? new string('a', 64) : null),
            ("@error", kind == "failed" ? "collection_timeout" : null),
            ("@created", createdAt),
            ("@profile", kind is "leased" or "heartbeat" ? Guid.NewGuid().ToString() : null),
            ("@binding", kind is "heartbeat" or "failed" ? Guid.NewGuid().ToString() : null));
        return id.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
    }

    /// <summary>两个租户的全部尝试行，每列都按原值读出（二进制转十六进制，可空列经 QUOTE 区分 NULL 与空串），按 id 排序。</summary>
    private static Task<List<string[]>> SnapshotAsync(CollectorSessionPoolSqlTests.PoolFixture a, CollectorSessionPoolSqlTests.PoolFixture b)
        => a.RowsAsync("""
            SELECT HEX(id), HEX(tenant_id), HEX(collector_task_id), lease_version, node_id, region, event_kind,
                   QUOTE(idempotency_key), QUOTE(payload_hash), QUOTE(error_code),
                   DATE_FORMAT(created_at, '%Y-%m-%d %H:%i:%s.%f'), QUOTE(HEX(session_profile_id)), QUOTE(HEX(app_binding_id))
            FROM collector_attempts WHERE tenant_id IN (UUID_TO_BIN(@tenant), UUID_TO_BIN(@other)) ORDER BY id;
            """, ("@other", b.Tenant.ToString()));

    private static Task DeleteAttemptsAsync(CollectorSessionPoolSqlTests.PoolFixture fixture)
        => fixture.ExecAsync("DELETE FROM collector_attempts WHERE tenant_id = UUID_TO_BIN(@tenant);");

    private static string Format(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss.ffffff", System.Globalization.CultureInfo.InvariantCulture);

    private static string Join(string[] row) => string.Join('|', row);

    private sealed class RecordingStore(ICollectorHeartbeatCleanupStore inner) : ICollectorHeartbeatCleanupStore
    {
        internal List<(DateTime Cutoff, int BatchSize)> Calls { get; } = [];
        internal List<int> Deleted { get; } = [];

        public async Task<int> DeleteExpiredBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        {
            Calls.Add((cutoffUtc, batchSize));
            var deleted = await inner.DeleteExpiredBatchAsync(cutoffUtc, batchSize, cancellationToken);
            Deleted.Add(deleted);
            return deleted;
        }
    }
}
