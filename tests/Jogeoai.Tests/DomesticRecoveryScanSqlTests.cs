using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 恢复扫描是全库语句，读行数也按全库计；建品牌的夹具与同库的 CollectorResultIntakeTests 并行时会在 subject_terms 上死锁。
/// 所以本类单独成一个不并行的集合，在其他集合跑完后执行。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DomesticRecoveryScanSqlCollection
{
    public const string Name = "Domestic recovery scan SQL";
}

/// <summary>
/// 第二批 W4：网页采集恢复扫描的运行汇总只对未结束（queued/running）运行的任务分组。
/// 隔离库 JOGEOAI_COLLECTOR_TEST_CONNECTION（库名不能是 jogeoai，已执行全部迁移）。
/// 新旧对照：W4 之前的两条语句逐字保留在 LegacyReclaimSql / LegacyRunAggregateSql。每个用例先在事务里执行旧语句、读出、回滚，
/// 再调用新方法，逐字段比较。恢复扫描是全库语句，所以只比较本用例租户的行；用例结束时把本租户留下的未结束运行收尾。
/// </summary>
[Collection(DomesticRecoveryScanSqlCollection.Name)]
public sealed class DomesticRecoveryScanSqlTests(ITestOutputHelper output)
{
    // W4 之前 RecoverExpiredTasksAsync 的第一条语句（W4 未改动），用于在事务里重放旧方法。
    private const string LegacyReclaimSql = $"""
        UPDATE collector_tasks
        SET status = CASE WHEN attempt_count >= 3 THEN 'terminal_failed' ELSE 'retryable_failed' END,
            lease_owner = NULL, lease_until = NULL,
            last_error_code = 'lease_expired', last_error_message = 'Collector lease expired',
            next_attempt_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
        WHERE status IN ('leased', 'collecting') AND lease_until < UTC_TIMESTAMP(6) AND channel = 'consumer_web' AND NOT {DomesticCollectorStore.AndroidRunTask};
        """;

    // W4 之前的第二条语句：派生表对全部桌面网页、非安卓任务按运行分组，不看运行状态。
    internal const string LegacyRunAggregateSql = $"""
        UPDATE visibility_runs r
        JOIN (
            SELECT run_id,
                   COUNT(*) AS total,
                   SUM(status = 'succeeded') AS succeeded,
                   SUM(status IN ('retryable_failed', 'terminal_failed')) AS failed
            FROM collector_tasks
            WHERE channel = 'consumer_web' AND NOT {DomesticCollectorStore.AndroidRunTask}
            GROUP BY run_id
        ) x ON x.run_id = r.id
        SET r.status = CASE
                WHEN x.succeeded = x.total THEN 'succeeded'
                WHEN x.failed > 0 AND x.succeeded > 0 THEN 'partial_failed'
                WHEN x.failed = x.total THEN 'failed'
                ELSE 'running'
            END,
            r.succeeded_checks = x.succeeded,
            r.failed_checks = x.failed,
            r.started_at = CASE WHEN x.succeeded + x.failed > 0 THEN COALESCE(r.started_at, UTC_TIMESTAMP(6)) ELSE r.started_at END,
            r.completed_at = CASE WHEN x.succeeded + x.failed = x.total THEN COALESCE(r.completed_at, UTC_TIMESTAMP(6)) ELSE NULL END,
            r.updated_at = UTC_TIMESTAMP(6)
        WHERE r.status IN ('queued', 'running');
        """;

    private static readonly string[] Doubao = ["doubao"];
    private static readonly string[] FivePlatforms = ["doubao", "deepseek", "kimi", "qwen", "tencent_yuanbao"];

    // 外层 SET 与 WHERE 必须与旧语句逐字相同，只有派生表的来源变了。
    [Fact]
    public void SetAndOuterWhereAreByteIdenticalToTheLegacyStatement()
    {
        Assert.Equal(Tail(LegacyRunAggregateSql), Tail(DomesticCollectorStore.RecoverRunAggregateSql));
        Assert.StartsWith("UPDATE visibility_runs r\nJOIN (\n", DomesticCollectorStore.RecoverRunAggregateSql.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("WHERE active.status IN ('queued', 'running')", DerivedSelect(DomesticCollectorStore.RecoverRunAggregateSql), StringComparison.Ordinal);
        Assert.Contains("AND collector_tasks.channel = 'consumer_web' AND NOT " + DomesticCollectorStore.AndroidRunTask,
            DomesticCollectorStore.RecoverRunAggregateSql, StringComparison.Ordinal);

        static string Tail(string sql) => sql[sql.IndexOf("SET r.status", StringComparison.Ordinal)..];
    }

    // 逐一覆盖汇总规则、已结束运行、安卓运行、App 任务与过期租约：新方法写出的每个字段与旧方法相同。
    [CollectorMySqlFact]
    public async Task NewAggregateMatchesTheLegacyStatementForEveryRunShape()
    {
        var rig = await Rig.CreateAsync("equivalence", prompts: 3);
        try
        {
            var queuedPending = await rig.RunAsync(Doubao);

            var runningPartial = await rig.RunAsync(Doubao, "status = 'running', started_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY");
            await rig.TasksAsync(runningPartial, "status = 'succeeded'");

            var failedAndSucceededWithPending = await rig.RunAsync(Doubao);
            await rig.TasksAsync(failedAndSucceededWithPending, "status = 'succeeded'", "status = 'retryable_failed', attempt_count = 1");

            var allFailed = await rig.RunAsync(Doubao, "status = 'running', started_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY");
            await rig.TasksAsync(allFailed, "status = 'retryable_failed', attempt_count = 1", "status = 'terminal_failed', attempt_count = 3",
                "status = 'terminal_failed', attempt_count = 3");

            var allSucceeded = await rig.RunAsync(Doubao, "status = 'running', started_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY");
            await rig.TasksAsync(allSucceeded, "status = 'succeeded'", "status = 'succeeded'", "status = 'succeeded'");

            // 已结束的运行：任务与计数不一致也不改。
            var finished = await rig.RunAsync(Doubao, """
                status = 'succeeded', succeeded_checks = 2, started_at = UTC_TIMESTAMP(6) - INTERVAL 2 DAY,
                completed_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY, updated_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY
                """);
            await rig.TasksAsync(finished, "status = 'succeeded'", "status = 'succeeded'");
            var finishedFailed = await rig.RunAsync(Doubao, "status = 'failed', updated_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY");

            // 安卓运行：任务有终态、还有一条过期租约，回收与汇总都不碰。
            var android = await rig.RunAsync(Doubao, "status = 'running'");
            await rig.AndroidAsync(android);
            await rig.TasksAsync(android, "status = 'succeeded'",
                "status = 'leased', lease_owner = 'w4-node', lease_until = UTC_TIMESTAMP(6) - INTERVAL 10 MINUTE, attempt_count = 1");

            // 全是 App 任务的运行不参与汇总；网页与 App 混合的运行只数网页任务。
            var app = await rig.RunAsync(Doubao);
            await rig.TasksAsync(app, "channel = 'consumer_app', status = 'succeeded'", "channel = 'consumer_app'", "channel = 'consumer_app'");
            var mixed = await rig.RunAsync(Doubao, "status = 'running'");
            await rig.TasksAsync(mixed, "status = 'succeeded'", "channel = 'consumer_app', status = 'terminal_failed', attempt_count = 3");

            // 过期租约：第一条语句先回收，汇总看到回收后的状态；未过期的租约不动。
            var expired = await rig.RunAsync(Doubao, "status = 'running'");
            await rig.TasksAsync(expired,
                "status = 'leased', lease_owner = 'w4-node', lease_until = UTC_TIMESTAMP(6) - INTERVAL 10 MINUTE, attempt_count = 1",
                "status = 'collecting', lease_owner = 'w4-node', lease_until = UTC_TIMESTAMP(6) - INTERVAL 10 MINUTE, attempt_count = 3",
                "status = 'leased', lease_owner = 'w4-node', lease_until = UTC_TIMESTAMP(6) + INTERVAL 1 HOUR, attempt_count = 1");

            var beforeRuns = await rig.RunRowsAsync(null, null);
            var beforeTasks = await rig.TaskRowsAsync(null, null);

            int legacyReclaimed;
            Dictionary<Guid, string> legacyRuns, legacyTasks;
            await using (var connection = await rig.OpenAsync())
            {
                await using var transaction = await connection.BeginTransactionAsync();
                legacyReclaimed = await Rig.ExecuteAsync(connection, transaction, LegacyReclaimSql);
                await Rig.ExecuteAsync(connection, transaction, LegacyRunAggregateSql);
                legacyRuns = Normalize(await rig.RunRowsAsync(connection, transaction), beforeRuns);
                legacyTasks = Normalize(await rig.TaskRowsAsync(connection, transaction), beforeTasks);
                await transaction.RollbackAsync();
            }
            Assert.Equal(Flatten(beforeRuns), Flatten(await rig.RunRowsAsync(null, null)));

            var reclaimed = await rig.Store.RecoverExpiredTasksAsync();
            var runs = Normalize(await rig.RunRowsAsync(null, null), beforeRuns);
            var tasks = Normalize(await rig.TaskRowsAsync(null, null), beforeTasks);
            foreach (var (run, label) in new[]
            {
                (queuedPending, "queued, all pending"), (runningPartial, "running, partly succeeded"),
                (failedAndSucceededWithPending, "failed + succeeded + pending"), (allFailed, "all failed"), (allSucceeded, "all succeeded"),
                (finished, "finished succeeded"), (finishedFailed, "finished failed"), (android, "android run"), (app, "app tasks only"),
                (mixed, "web + app tasks"), (expired, "expired leases"),
            })
                output.WriteLine($"{label,-30} legacy {legacyRuns[run]}  new {runs[run]}");

            Assert.Equal(legacyReclaimed, reclaimed);
            Assert.Equal(legacyRuns, runs);
            Assert.Equal(legacyTasks, tasks);

            // 字段：status|succeeded|failed|started_at|completed_at|updated_at（null / kept 未变 / set 本轮写入）。
            Assert.Equal("running|0|0|null|null|set", runs[queuedPending]);
            Assert.Equal("running|1|0|kept|null|set", runs[runningPartial]);
            Assert.Equal("partial_failed|1|1|set|null|set", runs[failedAndSucceededWithPending]);
            Assert.Equal("failed|0|3|kept|set|set", runs[allFailed]);
            Assert.Equal("succeeded|3|0|kept|set|set", runs[allSucceeded]);
            Assert.Equal("succeeded|2|0|kept|kept|kept", runs[finished]);
            Assert.Equal("failed|0|0|null|null|kept", runs[finishedFailed]);
            Assert.Equal("running|0|0|null|null|kept", runs[android]);
            Assert.Equal("queued|0|0|null|null|kept", runs[app]);
            Assert.Equal("running|1|0|set|null|set", runs[mixed]);
            Assert.Equal("running|0|2|set|null|set", runs[expired]);
            Assert.Equal(["retryable_failed|1|-|lease_expired|set", "terminal_failed|3|-|lease_expired|set", "leased|1|w4-node|-|kept"],
                await rig.TaskStatesAsync(expired));
            Assert.Equal(["succeeded|0|-|-|kept", "leased|1|w4-node|-|kept", "pending|0|-|-|kept"], await rig.TaskStatesAsync(android));
        }
        finally
        {
            await rig.FinishAsync();
        }
    }

    // 10,000 条已结束运行的历史任务加 1 个 20 条任务的进行中运行：在测试连接上分别执行新旧语句（事务内、回滚），
    // 按会话 Handler_read% 计数器做差，并对两种派生表和两条完整 UPDATE 执行 EXPLAIN ANALYZE 留证。
    [CollectorMySqlFact]
    public async Task AggregateReadsOnlyTheTasksOfUnfinishedRuns()
    {
        var rig = await Rig.CreateAsync("scan", prompts: 4);
        try
        {
            var active = await rig.RunAsync(FivePlatforms, "status = 'running'");
            await rig.TasksAsync(active, "status = 'succeeded'", "status = 'succeeded'", "status = 'retryable_failed', attempt_count = 1");
            await rig.SeedHistoryAsync(active, runs: 100, tasksPerRun: 100);

            await using var connection = await rig.OpenAsync();
            var census = await Rig.QueryAsync(connection, null, """
                SELECT COUNT(*), COALESCE(SUM(r.status IN ('queued', 'running')), 0) FROM collector_tasks t JOIN visibility_runs r ON r.id = t.run_id
                WHERE t.channel = 'consumer_web';
                """);
            var (webTasks, activeTasks) = (long.Parse(census[0][0]!, CultureInfo.InvariantCulture), long.Parse(census[0][1]!, CultureInfo.InvariantCulture));
            var overhead = await HandlerReadsAsync(connection, "DO 0;");
            var legacy = await HandlerReadsAsync(connection, LegacyRunAggregateSql);
            var current = await HandlerReadsAsync(connection, DomesticCollectorStore.RecoverRunAggregateSql);
            var legacyPlan = await ExplainAnalyzeAsync(connection, DerivedSelect(LegacyRunAggregateSql));
            var currentPlan = await ExplainAnalyzeAsync(connection, DerivedSelect(DomesticCollectorStore.RecoverRunAggregateSql));
            // 单独的 SELECT 会把 NOT EXISTS 改写成对 run_engines 全表物化的反连接；UPDATE 里它仍是逐行索引查找，所以两种计划都留证。
            var legacyUpdatePlan = await ExplainAnalyzeAsync(connection, LegacyRunAggregateSql, rollback: true);
            var currentUpdatePlan = await ExplainAnalyzeAsync(connection, DomesticCollectorStore.RecoverRunAggregateSql, rollback: true);

            output.WriteLine($"web tasks in database: {webTasks:N0}; web tasks of queued/running runs: {activeTasks:N0}");
            output.WriteLine($"overhead (DO 0): {overhead.Total} [{overhead.Detail}]");
            output.WriteLine($"legacy : Handler_read total {legacy.Total - overhead.Total:N0}, runs updated {legacy.Affected} [{legacy.Detail}]");
            output.WriteLine($"new    : Handler_read total {current.Total - overhead.Total:N0}, runs updated {current.Affected} [{current.Detail}]");
            output.WriteLine("EXPLAIN ANALYZE legacy derived table:");
            output.WriteLine(legacyPlan);
            output.WriteLine("EXPLAIN ANALYZE new derived table:");
            output.WriteLine(currentPlan);
            output.WriteLine("EXPLAIN ANALYZE legacy UPDATE (transaction rolled back):");
            output.WriteLine(legacyUpdatePlan);
            output.WriteLine("EXPLAIN ANALYZE new UPDATE (transaction rolled back):");
            output.WriteLine(currentUpdatePlan);

            Assert.Equal(legacy.Affected, current.Affected);
            Assert.True(legacy.Total - overhead.Total >= webTasks, $"legacy read {legacy.Total - overhead.Total} rows");
            // 读取量与未结束运行的任务数同量级（每条任务一次索引读，加一次 run_engines 查找），不随历史任务增长。
            Assert.True(current.Total - overhead.Total <= 10 * activeTasks + 100, $"new read {current.Total - overhead.Total} rows");
        }
        finally
        {
            await rig.FinishAsync();
        }
    }

    internal static string DerivedSelect(string updateSql)
    {
        var text = updateSql.ReplaceLineEndings("\n");
        var start = text.IndexOf("JOIN (\n", StringComparison.Ordinal) + "JOIN (\n".Length;
        var end = text.IndexOf("\n) x ON x.run_id = r.id", StringComparison.Ordinal);
        var lines = text[start..end].Split('\n');
        var indent = lines.Where(l => l.Trim().Length > 0).Min(l => l.Length - l.TrimStart().Length);
        return string.Join("\n", lines.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart())) + ";";
    }

    private static Dictionary<Guid, string> Flatten(Dictionary<Guid, string?[]> rows) =>
        rows.ToDictionary(p => p.Key, p => string.Join("|", p.Value.Select(value => value ?? "∅")));

    // 时间字段：null、kept（与本轮前相同）或 set（本轮写入）。值来自 UTC_TIMESTAMP(6)，新旧两次执行不可能相等。
    private static Dictionary<Guid, string> Normalize(Dictionary<Guid, string?[]> rows, Dictionary<Guid, string?[]> before) =>
        rows.ToDictionary(p => p.Key, p => string.Join("|", p.Value.Select((value, index) =>
            !Rig.TimeColumns(p.Value.Length).Contains(index) ? value ?? "-"
            : value is null ? "null"
            : before.TryGetValue(p.Key, out var old) && old[index] == value ? "kept" : "set")));

    private static async Task<(long Total, string Detail, int Affected)> HandlerReadsAsync(MySqlConnection connection, string sql)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        var before = await SessionHandlerReadsAsync(connection, transaction);
        var affected = await Rig.ExecuteAsync(connection, transaction, sql);
        var after = await SessionHandlerReadsAsync(connection, transaction);
        await transaction.RollbackAsync();
        var deltas = after.ToDictionary(p => p.Key, p => p.Value - before.GetValueOrDefault(p.Key));
        return (deltas.Values.Sum(), string.Join(", ", deltas.Where(p => p.Value != 0).Select(p => $"{p.Key}={p.Value}")), affected);
    }

    private static async Task<Dictionary<string, long>> SessionHandlerReadsAsync(MySqlConnection connection, MySqlTransaction transaction)
    {
        await using var command = new MySqlCommand("SHOW SESSION STATUS LIKE 'Handler_read%';", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) values[reader.GetString(0)] = long.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        return values;
    }

    // EXPLAIN ANALYZE 会真正执行语句；UPDATE 放在事务里执行后回滚。
    private static async Task<string> ExplainAnalyzeAsync(MySqlConnection connection, string sql, bool rollback = false)
    {
        await using var transaction = rollback ? await connection.BeginTransactionAsync() : null;
        var rows = await Rig.QueryAsync(connection, transaction, "EXPLAIN ANALYZE " + sql);
        if (transaction is not null) await transaction.RollbackAsync();
        return string.Join("\n", rows.Select(row => row[0]));
    }

    private sealed class Rig
    {
        private readonly string connectionString;
        private readonly List<Guid> prompts = [];

        private Rig(string connection)
        {
            connectionString = connection;
            Store = new DomesticCollectorStore(new MySqlDatabase(connection));
        }

        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid Site { get; private set; }
        internal DomesticCollectorStore Store { get; }

        internal static async Task<Rig> CreateAsync(string label, int prompts)
        {
            var value = Environment.GetEnvironmentVariable("JOGEOAI_COLLECTOR_TEST_CONNECTION");
            Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_COLLECTOR_TEST_CONNECTION；SQL 测试不会静默通过。");
            var builder = new MySqlConnectionStringBuilder(value!);
            Assert.False(string.IsNullOrWhiteSpace(builder.Database), "必须显式指定独立测试库。");
            Assert.NotEqual("jogeoai", builder.Database, StringComparer.OrdinalIgnoreCase);
            var rig = new Rig(value!);
            await using (var connection = await rig.OpenAsync())
                await ExecuteAsync(connection, null, """
                    INSERT INTO tenants (id, name, status, created_at, updated_at)
                    VALUES (UUID_TO_BIN(@tenant), @name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                    """, ("@tenant", rig.Tenant.ToString()), ("@name", $"w4 recovery scan {label}"));
            var management = new ManagementStore(new MySqlDatabase(value!));
            rig.Site = (await management.CreateBrandAsync(rig.Tenant,
                new BrandWrite($"W4 Recovery {label}", $"w4-recovery-{label}.test", IncludeSubdomains: false, Description: "测试品牌提供设备与服务。"))).SiteId;
            for (var i = 1; i <= prompts; i++)
                rig.prompts.Add((await management.CreatePromptAsync(rig.Tenant, rig.Site, new PromptWrite($"管道摄像机怎么选？W4 第 {i} 问", "zh-CN"))).PromptId);
            return rig;
        }

        internal async Task<MySqlConnection> OpenAsync()
        {
            var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            return connection;
        }

        // 经真实建单路径建一个桌面网页运行（每个提示词 × 每个平台一条任务），再按需改运行字段。
        internal async Task<Guid> RunAsync(string[] platforms, string? runAssignments = null)
        {
            var run = await Store.CreateRunAsync(new CreateVisibilityRunCommand(Tenant, Site, prompts,
                platforms.Select(p => new CollectorPlatformSelection(p, $"{p}.consumer_web")).ToArray(), $"w4-{Guid.NewGuid():N}"));
            if (runAssignments is not null)
            {
                await using var connection = await OpenAsync();
                await ExecuteAsync(connection, null, $"UPDATE visibility_runs SET {runAssignments} WHERE id = UUID_TO_BIN(@run);",
                    ("@run", run.RunId.ToString()));
            }
            return run.RunId;
        }

        // 按任务 id 排序，第 i 个赋值作用于第 i 条任务；其余任务保持 pending。
        internal async Task TasksAsync(Guid run, params string[] assignments)
        {
            await using var connection = await OpenAsync();
            var ids = await QueryAsync(connection, null, "SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY id;",
                ("@run", run.ToString()));
            Assert.True(ids.Count >= assignments.Length);
            for (var i = 0; i < assignments.Length; i++)
                await ExecuteAsync(connection, null, $"UPDATE collector_tasks SET {assignments[i]} WHERE id = UUID_TO_BIN(@id);", ("@id", ids[i][0]));
        }

        // 与安卓建单相同的运行目标快照：AndroidRunTask 据此把整个运行排除在桌面恢复之外。
        internal async Task AndroidAsync(Guid run)
        {
            await using var connection = await OpenAsync();
            await ExecuteAsync(connection, null, """
                UPDATE run_engines SET request_options = JSON_OBJECT('requiredWebExecutor', 'android_browser') WHERE run_id = UUID_TO_BIN(@run);
                UPDATE collector_tasks SET required_web_executor = 'android_browser' WHERE run_id = UUID_TO_BIN(@run);
                """, ("@run", run.ToString()));
        }

        // 已结束运行的历史任务：照抄进行中运行的运行目标与平台入口，直接插入（runs × tasksPerRun 条 succeeded 任务）。
        internal async Task SeedHistoryAsync(Guid template, int runs, int tasksPerRun)
        {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var parameters = new (string, object?)[] { ("@tenant", Tenant.ToString()), ("@site", Site.ToString()), ("@template", template.ToString()),
                ("@prompt", prompts[0].ToString()), ("@runs", runs), ("@tasks", tasksPerRun) };
            await ExecuteAsync(connection, transaction, """
                INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key, requested_at, started_at, completed_at,
                    total_checks, succeeded_checks, failed_checks, created_at, updated_at)
                WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < @runs)
                SELECT UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'succeeded', CONCAT('w4-history-', i),
                    UTC_TIMESTAMP(6) - INTERVAL 30 DAY, UTC_TIMESTAMP(6) - INTERVAL 30 DAY, UTC_TIMESTAMP(6) - INTERVAL 29 DAY,
                    @tasks, @tasks, 0, UTC_TIMESTAMP(6) - INTERVAL 30 DAY, UTC_TIMESTAMP(6) - INTERVAL 29 DAY
                FROM n;
                INSERT INTO run_engines (id, run_id, engine, provider, request_options, sort_order, target_key, capture_mode, country, locale, created_at)
                SELECT UUID_TO_BIN(UUID()), r.id, e.engine, e.provider, e.request_options, 0, e.target_key, e.capture_mode, e.country, e.locale, r.created_at
                FROM visibility_runs r
                JOIN (SELECT * FROM run_engines WHERE run_id = UUID_TO_BIN(@template) AND engine = 'doubao') e
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider, status, prompt_snapshot,
                    run_target_id, sample_index, created_at, updated_at)
                WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < @tasks)
                SELECT UUID_TO_BIN(UUID()), r.tenant_id, r.site_id, r.id, UUID_TO_BIN(@prompt), e.engine, 'domestic_collector', 'succeeded',
                    'W4 历史问题', e.id, n.i, r.created_at, r.updated_at
                FROM visibility_runs r JOIN run_engines e ON e.run_id = r.id CROSS JOIN n
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language, channel,
                    question_snapshot, status, attempt_count, next_attempt_at, created_at, updated_at)
                SELECT UUID_TO_BIN(UUID()), c.tenant_id, c.run_id, c.id, t.platform_entry_id, t.platform_code, 'cn', t.language, 'consumer_web',
                    'W4 历史问题', 'succeeded', 1, c.created_at, c.created_at, c.updated_at
                FROM visibility_checks c
                JOIN visibility_runs r ON r.id = c.run_id
                JOIN (SELECT * FROM collector_tasks WHERE run_id = UUID_TO_BIN(@template) AND platform_code = 'doubao' ORDER BY id LIMIT 1) t
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                """, parameters);
            await transaction.CommitAsync();
            var seeded = await QueryAsync(connection, null, """
                SELECT COUNT(*) FROM collector_tasks t JOIN visibility_runs r ON r.id = t.run_id
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                """, ("@tenant", Tenant.ToString()));
            Assert.Equal((long)runs * tasksPerRun, long.Parse(seeded[0][0]!, CultureInfo.InvariantCulture));
        }

        // 收尾：删除直接插入的历史行；本租户留下的租约与未结束运行收为终态，免得后续的全库恢复扫描继续汇总它们。
        internal async Task FinishAsync()
        {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, transaction, """
                DELETE t FROM collector_tasks t JOIN visibility_runs r ON r.id = t.run_id
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                DELETE c FROM visibility_checks c JOIN visibility_runs r ON r.id = c.run_id
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                DELETE e FROM run_engines e JOIN visibility_runs r ON r.id = e.run_id
                WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.idempotency_key LIKE 'w4-history-%';
                DELETE FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key LIKE 'w4-history-%';
                UPDATE collector_tasks SET status = 'terminal_failed', lease_owner = NULL, lease_until = NULL
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('leased', 'collecting');
                UPDATE visibility_runs SET status = 'failed' WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('queued', 'running');
                """, ("@tenant", Tenant.ToString()));
            await transaction.CommitAsync();
        }

        // 列：status, succeeded_checks, failed_checks, started_at, completed_at, updated_at。
        internal Task<Dictionary<Guid, string?[]>> RunRowsAsync(MySqlConnection? connection, MySqlTransaction? transaction) => RowsAsync(connection, transaction, """
            SELECT BIN_TO_UUID(id), status, CAST(succeeded_checks AS CHAR), CAST(failed_checks AS CHAR),
                   DATE_FORMAT(started_at, '%Y-%m-%d %H:%i:%s.%f'), DATE_FORMAT(completed_at, '%Y-%m-%d %H:%i:%s.%f'),
                   DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f')
            FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);
            """);

        // 列：run, status, attempt_count, lease_owner, lease_until, last_error_code, last_error_message, next_attempt_at, updated_at。
        internal Task<Dictionary<Guid, string?[]>> TaskRowsAsync(MySqlConnection? connection, MySqlTransaction? transaction) => RowsAsync(connection, transaction, """
            SELECT BIN_TO_UUID(id), BIN_TO_UUID(run_id), status, CAST(attempt_count AS CHAR), lease_owner,
                   DATE_FORMAT(lease_until, '%Y-%m-%d %H:%i:%s.%f'), last_error_code, last_error_message,
                   DATE_FORMAT(next_attempt_at, '%Y-%m-%d %H:%i:%s.%f'), DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f')
            FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);
            """);

        // 时间列在两种行里的位置（不含 id）：运行 3–5，任务 4、7、8。
        internal static int[] TimeColumns(int width) => width == 6 ? [3, 4, 5] : [4, 7, 8];

        internal async Task<string[]> TaskStatesAsync(Guid run)
        {
            await using var connection = await OpenAsync();
            var rows = await QueryAsync(connection, null, """
                SELECT status, CAST(attempt_count AS CHAR), COALESCE(lease_owner, '-'), COALESCE(last_error_code, '-'),
                       IF(updated_at = created_at, 'kept', 'set')
                FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY id;
                """, ("@run", run.ToString()));
            return rows.Select(row => string.Join("|", row)).ToArray();
        }

        private async Task<Dictionary<Guid, string?[]>> RowsAsync(MySqlConnection? connection, MySqlTransaction? transaction, string sql)
        {
            if (connection is null)
            {
                await using var own = await OpenAsync();
                return await RowsAsync(own, null, sql);
            }
            var rows = await QueryAsync(connection, transaction, sql, ("@tenant", Tenant.ToString()));
            return rows.ToDictionary(row => Guid.Parse(row[0]!), row => row[1..]);
        }

        internal static async Task<int> ExecuteAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql,
            params (string Name, object? Value)[] parameters)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync();
        }

        internal static async Task<List<string?[]>> QueryAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql,
            params (string Name, object? Value)[] parameters)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string?[]>();
            while (await reader.ReadAsync())
            {
                var row = new string?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                    row[i] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
                rows.Add(row);
            }
            return rows;
        }
    }
}
