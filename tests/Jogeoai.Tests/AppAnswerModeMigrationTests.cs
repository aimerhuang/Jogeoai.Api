using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 迁移 075（App 采集的回答模式控制）与它的回滚脚本。隔离库用例在 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 的库（须已执行 075）上真实执行两个脚本：
/// 可重复执行、回滚的四个拒绝条件、回滚后三列与 CHECK 都不存在、重新执行后结构还原。无论成败，用例结束时库都回到已执行 075 的状态。
/// 与其他 App 渠道隔离库用例同一个集合（会执行 DDL，不能并行）。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class AppAnswerModeMigrationTests
{
    private const string Migration = "075_app_answer_mode_control.sql";
    private const string Rollback = "rollback/075_app_answer_mode_control_rollback.sql";
    private static readonly string[] Tables = ["collector_app_bindings", "collector_app_platform_states", "collector_tasks"];

    private static readonly string[] Added =
    [
        "collector_app_bindings|answer_mode_control|tinyint(1)|NO|0",
        "collector_app_platform_states|answer_mode_control|tinyint(1)|NO|0",
        "collector_tasks|required_answer_mode|varchar(8)|YES|NULL",
    ];

    private static string MigrationPath(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return path;
    }

    private static string Code(string sql) => Regex.Replace(sql, @"--[^\r\n]*", "");

    [Fact]
    public void Migration075AddsThreeColumnsAndOneCheckAndWidensTheFailureCodeCheck()
    {
        var code = Code(File.ReadAllText(MigrationPath(Migration)));
        Assert.Equal(3, Regex.Matches(code, @"ADD COLUMN\s").Count);
        Assert.Contains("ADD COLUMN answer_mode_control TINYINT(1) NOT NULL DEFAULT 0", code, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN required_answer_mode VARCHAR(8) NULL", code, StringComparison.Ordinal);
        Assert.Contains("CHECK (required_answer_mode IS NULL OR required_answer_mode IN ('fast','deep'))", code, StringComparison.Ordinal);
        // Additive and replayable: nothing is dropped, updated or backfilled, and every change is guarded by information_schema.
        foreach (var forbidden in new[] { "DROP COLUMN", "DROP TABLE", "UPDATE ", "DELETE ", "INSERT ", "TRIGGER", "MODIFY ", "CHANGE " })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, Regex.Matches(code, @"ALTER TABLE\s").Count);
        Assert.Equal(5, Regex.Matches(code, @"(IF|ELSEIF) NOT EXISTS \(SELECT 1 FROM information_schema\.(columns|table_constraints|check_constraints)").Count);
        // The one CHECK that is replaced is collector_attempts' failure code (dropped and added in one ALTER, guarded by its new value);
        // AppChannelDefinitionTests compares its clause with 049's word for word.
        Assert.Single(Regex.Matches(code, @"DROP CHECK\s"));
        Assert.Contains("DROP CHECK ck_collector_attempts_failure_code,", code, StringComparison.Ordinal);
        Assert.Contains("constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%') THEN", code, StringComparison.Ordinal);
        // The header tells the operator how to run it.
        var header = File.ReadAllText(MigrationPath(Migration));
        Assert.Contains("--default-character-set=utf8mb4", header, StringComparison.Ordinal);
        Assert.Contains("rollback/075_app_answer_mode_control_rollback.sql", header, StringComparison.Ordinal);
    }

    [Fact]
    public void Rollback075ChecksEveryRefusalBeforeItChangesAnything()
    {
        var code = Code(File.ReadAllText(MigrationPath(Rollback)));
        var firstChange = code.IndexOf("ALTER TABLE", StringComparison.Ordinal);
        var refusals = Regex.Matches(code, @"SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: [^']+'");
        Assert.Equal(5, refusals.Count);
        Assert.All(refusals, refusal => Assert.True(refusal.Index < firstChange));
        Assert.Contains("SELECT 1 FROM collector_attempts WHERE error_code = 'answer_mode_unconfirmed'", code, StringComparison.Ordinal);
        // The failure-code CHECK goes back to 049's, only while it is still 075's (replayable).
        Assert.Contains("constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%') THEN", code, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(code, @"DROP COLUMN\s").Count);
        Assert.Contains("DROP CHECK ck_collector_tasks_required_answer_mode", code, StringComparison.Ordinal);
        // Open tasks are the ones that are neither succeeded nor terminally failed; deep targets count whether enabled or not.
        Assert.Contains("required_answer_mode IS NOT NULL AND status NOT IN ('succeeded', 'terminal_failed')", code, StringComparison.Ordinal);
        Assert.Contains("FROM site_targets WHERE provider = 'app_collector' AND answer_mode = 'deep'", code, StringComparison.Ordinal);
        Assert.DoesNotContain("enabled", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE ", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE ", code, StringComparison.OrdinalIgnoreCase);
    }

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(AppChannelMySqlFactAttribute.ConnectionVariable)!;
        var name = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.Contains("_test", name, StringComparison.Ordinal);
        Assert.NotEqual("jogeoai", name);
        return connectionString;
    }

    // Runs a migration file the way the mysql client does (DELIMITER aware); a refused run stops at CALL and leaves the helper
    // procedure behind, which is dropped here.
    private static async Task RunFileAsync(string cs, string relative)
    {
        var lines = await File.ReadAllLinesAsync(MigrationPath(relative));
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        try
        {
            var delimiter = ";";
            var statement = new StringBuilder();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) continue;
                if (line.StartsWith("DELIMITER ", StringComparison.Ordinal)) { delimiter = line[10..].Trim(); continue; }
                statement.AppendLine(line);
                if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
                var sql = statement.ToString().TrimEnd();
                await using var command = new MySqlCommand(sql[..^delimiter.Length], connection);
                await command.ExecuteNonQueryAsync();
                statement.Clear();
            }
            Assert.Equal(0, statement.Length);
        }
        finally
        {
            foreach (var routine in new[] { "jogeoai_075_app_answer_mode_control", "jogeoai_075_app_answer_mode_control_rollback" })
            {
                await using var drop = new MySqlCommand($"DROP PROCEDURE IF EXISTS `{routine}`;", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task<string[]> LinesAsync(string cs, string sql)
        => (await RowsAsync(cs, sql)).Select(row => row[0]!).ToArray();

    // The columns 075 adds, as table|column|type|nullable|default.
    internal static Task<string[]> AddedColumnsAsync(string cs)
        => LinesAsync(cs, """
            SELECT CONCAT_WS('|', table_name, column_name, column_type, is_nullable, COALESCE(column_default, 'NULL'))
            FROM information_schema.columns
            WHERE table_schema = DATABASE() AND column_name IN ('answer_mode_control', 'required_answer_mode')
            ORDER BY table_name, column_name;
            """);

    // Every column, index, CHECK and foreign key of the three altered tables.
    private static async Task<string[]> SnapshotAsync(string cs)
    {
        var tables = string.Join(", ", Tables.Select(table => $"'{table}'"));
        return
        [
            .. await LinesAsync(cs, $"""
                SELECT CONCAT_WS('|', 'column', table_name, ordinal_position, column_name, column_type, is_nullable, COALESCE(column_default, 'NULL'),
                    extra, COALESCE(collation_name, '-'), column_comment)
                FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name IN ({tables}) ORDER BY table_name, ordinal_position;
                """),
            .. await LinesAsync(cs, $"""
                SELECT CONCAT_WS('|', 'index', table_name, index_name, seq_in_index, column_name, non_unique)
                FROM information_schema.statistics WHERE table_schema = DATABASE() AND table_name IN ({tables}) ORDER BY table_name, index_name, seq_in_index;
                """),
            .. await LinesAsync(cs, $"""
                SELECT CONCAT_WS('|', 'constraint', tc.table_name, tc.constraint_name, tc.constraint_type, COALESCE(cc.check_clause, '-'))
                FROM information_schema.table_constraints tc
                LEFT JOIN information_schema.check_constraints cc ON cc.constraint_schema = tc.constraint_schema AND cc.constraint_name = tc.constraint_name
                WHERE tc.table_schema = DATABASE() AND tc.table_name IN ({tables}) ORDER BY tc.table_name, tc.constraint_name;
                """),
        ];
    }

    // The clause of collector_attempts' failure-code CHECK as the database stores it.
    private static async Task<string> FailureCheckAsync(string cs)
        => Assert.Single(await LinesAsync(cs, """
            SELECT check_clause FROM information_schema.check_constraints
            WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_collector_attempts_failure_code';
            """));

    // A failed attempt row with the given code on the run's task (what a failure report writes).
    private static Task FailedAttemptAsync(string cs, Guid run, string code)
        => ExecAsync(cs, """
            INSERT INTO collector_attempts (id, tenant_id, collector_task_id, lease_version, node_id, region, event_kind, error_code, created_at)
            SELECT UUID_TO_BIN(UUID()), tenant_id, id, 1, 'migration-075-test', region, 'failed', @code, UTC_TIMESTAMP(6)
            FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()), ("@code", code));

    private static async Task<string> RefusalAsync(string cs)
        => (await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, Rollback))).Message;

    [AppChannelMySqlFact]
    public Task Migration075IsReplayableAndItsRollbackRefusesWhileTheFeatureIsInUse() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        Assert.Equal(cs, ConnectionString());
        // The database of this collection is migrated to 075 (the other cases of the feature need it).
        Assert.Equal(Added, await AddedColumnsAsync(cs));
        var migrated = await SnapshotAsync(cs);
        Assert.Contains(migrated, line => line.StartsWith("constraint|collector_tasks|ck_collector_tasks_required_answer_mode|CHECK|", StringComparison.Ordinal));
        var widened = await FailureCheckAsync(cs);
        Assert.Contains("answer_mode_unconfirmed", widened, StringComparison.Ordinal);
        try
        {
            // Replayable: a second run changes nothing and leaves no helper procedure.
            await RunFileAsync(cs, Migration);
            Assert.Equal(migrated, await SnapshotAsync(cs));
            Assert.Equal(widened, await FailureCheckAsync(cs));
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs,
                "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = DATABASE() AND routine_name LIKE 'jogeoai\\_075\\_%';"));
            // Existing rows read as "not controlled": every switch and capability 0, no task with a required mode.
            Assert.Equal(0, await AppCycleRunSqlTests.CountAsync(cs, """
                SELECT (SELECT COUNT(*) FROM collector_app_platform_states WHERE answer_mode_control <> 0)
                     + (SELECT COUNT(*) FROM collector_app_bindings WHERE answer_mode_control <> 0)
                     + (SELECT COUNT(*) FROM collector_tasks WHERE required_answer_mode IS NOT NULL);
                """));

            // Refusal 4: a platform switch is on.
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "doubao");
            Assert.Contains("075 rollback refused: an App platform still has answer mode control switched on", await RefusalAsync(cs), StringComparison.Ordinal);

            // Refusal 3: a deep App cell in a team default (saved while the switch was on; the switch is off again).
            var tenant = await seedTenant();
            var rig = AppCycleRunSqlTests.Build(cs, tenant);
            await rig.Store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(), new TeamMonitoringConfigWrite(0,
                [new("app_collector", "doubao", AnswerMode.Deep, MonitoringFrequency.Weekly)]));
            await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(cs);
            Assert.Contains("075 rollback refused: App team default cells with deep answer mode exist", await RefusalAsync(cs), StringComparison.Ordinal);

            // Refusal 2: a deep App target, even a disabled one.
            var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "回滚 075", "doubao", "kimi");
            await ExecAsync(cs, "UPDATE site_targets SET answer_mode = 'deep', enabled = FALSE WHERE site_id = UUID_TO_BIN(@site) AND engine = 'doubao';",
                ("@site", site.ToString()));
            Assert.Contains("075 rollback refused: App site targets with deep answer mode exist", await RefusalAsync(cs), StringComparison.Ordinal);

            // Refusal 1: an open task with a required mode (kimi is fast on a controlled platform); a finished one does not count.
            await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
            var plan = await AppCycleRunSqlTests.StartAsync(rig, site);
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "kimi");
            var run = (await AppCycleRunSqlTests.RunSlotAsync(rig, plan, 3)).RunId!.Value;
            Assert.Equal(["kimi|fast|fast"], await AppCycleRunSqlTests.ModesAsync(cs, run));
            // The widened CHECK takes the new failure code and still refuses an unknown one.
            await FailedAttemptAsync(cs, run, "answer_mode_unconfirmed");
            var unknown = await Assert.ThrowsAsync<MySqlException>(() => FailedAttemptAsync(cs, run, "no_such_failure"));
            Assert.Contains("ck_collector_attempts_failure_code", unknown.Message, StringComparison.Ordinal);
            Assert.Contains("075 rollback refused: open collector tasks with a required answer mode exist", await RefusalAsync(cs), StringComparison.Ordinal);
            await ExecAsync(cs, "UPDATE collector_tasks SET status = 'terminal_failed' WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
            Assert.Contains("075 rollback refused: App site targets with deep answer mode exist", await RefusalAsync(cs), StringComparison.Ordinal);

            // Every refusal left the schema and the data as they were.
            Assert.Equal(migrated, await SnapshotAsync(cs));
            Assert.Equal("fast", (await RowsAsync(cs, "SELECT required_answer_mode FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())))[0][0]);

            // With the feature out of use the rollback removes the three columns and the CHECK, and can be replayed.
            await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(cs);
            await ExecAsync(cs, """
                UPDATE site_targets SET answer_mode = NULL WHERE site_id = UUID_TO_BIN(@site) AND provider = 'app_collector';
                DELETE FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = 'app_collector';
                """, ("@site", site.ToString()), ("@tenant", tenant.ToString()));
            // Refusal 5: a failure recorded with answer_mode_unconfirmed (049's CHECK would not take it back).
            Assert.Contains("075 rollback refused: collector attempts with failure code answer_mode_unconfirmed exist", await RefusalAsync(cs), StringComparison.Ordinal);
            Assert.Equal(migrated, await SnapshotAsync(cs));
            Assert.Equal(widened, await FailureCheckAsync(cs));
            await ExecAsync(cs, "DELETE FROM collector_attempts WHERE node_id = 'migration-075-test' AND tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            await RunFileAsync(cs, Rollback);
            Assert.Empty(await AddedColumnsAsync(cs));
            var rolledBack = await SnapshotAsync(cs);
            Assert.DoesNotContain(rolledBack, line => line.Contains("answer_mode", StringComparison.Ordinal));
            // The failure-code CHECK is 049's again: every former value, not the new one (AppChannelDefinitionTests compares the text).
            var restored = await FailureCheckAsync(cs);
            Assert.DoesNotContain("answer_mode_unconfirmed", restored, StringComparison.Ordinal);
            Assert.Equal(widened.Replace(",_utf8mb4\\'answer_mode_unconfirmed\\'", "", StringComparison.Ordinal), restored);
            Assert.Contains("ck_collector_attempts_failure_code", (await Assert.ThrowsAsync<MySqlException>(()
                => FailedAttemptAsync(cs, run, "answer_mode_unconfirmed"))).Message, StringComparison.Ordinal);
            await RunFileAsync(cs, Rollback);
            Assert.Equal(rolledBack, await SnapshotAsync(cs));
            Assert.Equal(restored, await FailureCheckAsync(cs));
            // The task rows themselves survive the rollback.
            Assert.Equal(1, await AppCycleRunSqlTests.CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())));

            // Applying 075 again gives the same structure as before, on top of the rolled-back one: nothing else differs.
            await RunFileAsync(cs, Migration);
            Assert.Equal(migrated, await SnapshotAsync(cs));
            Assert.Equal(widened, await FailureCheckAsync(cs));
            Assert.Equal(rolledBack, migrated.Where(line => !line.Contains("answer_mode", StringComparison.Ordinal)));
            Assert.Equal("-", (await RowsAsync(cs, "SELECT COALESCE(required_answer_mode, '-') FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString())))[0][0]);
        }
        finally
        {
            // Whatever happened above, the database ends migrated to 075 with every switch off.
            await RunFileAsync(cs, Migration);
            await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(cs);
        }
    });
}

/// <summary>未执行 075 的隔离库（JOGEOAI_APP_ANSWER_MODE_PRE075_TEST_CONNECTION）；未设置时跳过。</summary>
public sealed class AppAnswerModePre075MySqlFactAttribute : FactAttribute
{
    public const string ConnectionVariable = "JOGEOAI_APP_ANSWER_MODE_PRE075_TEST_CONNECTION";

    public AppAnswerModePre075MySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
            Skip = "需提供已执行 001–074、未执行 075、库名含 pre075 与 _test 的独立测试库 JOGEOAI_APP_ANSWER_MODE_PRE075_TEST_CONNECTION；不能使用业务库 jogeoai。";
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppAnswerModePre075Collection
{
    public const string Name = "App answer mode pre-075 SQL";
}

/// <summary>
/// 未执行迁移 075 的库上的行为（implement 1.8）：读取按「平台开关全关」处理，保存 App 深度返回 503 ANSWER_MODE_SCHEMA_NOT_MIGRATED，
/// 快速采集照常。结构探测只缓存「已迁移」（按库名），所以必须用一个从未执行过 075 的独立库，不能在同一个库上先回滚再测。
/// 用例只用自己新建的租户，结束时删除该租户的全部行。
/// </summary>
[Collection(AppAnswerModePre075Collection.Name)]
public sealed class AppAnswerModePre075SqlTests
{
    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(AppAnswerModePre075MySqlFactAttribute.ConnectionVariable)!;
        var name = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.Contains("pre075", name, StringComparison.Ordinal);
        Assert.Contains("_test", name, StringComparison.Ordinal);
        Assert.NotEqual("jogeoai", name);
        return connectionString;
    }

    private static SiteTargetWrite App(string engine, bool enabled = true, AnswerMode? mode = null)
        => new("app_collector", engine, "app", "CN", "zh-CN", enabled, mode, MonitoringFrequency.Weekly);

    [AppAnswerModePre075MySqlFact]
    public async Task WithoutMigration075ReadsAreFastOnlyDeepSavesAre503AndFastCollectionIsUnchanged()
    {
        var cs = ConnectionString();
        Assert.Empty(await AppAnswerModeMigrationTests.AddedColumnsAsync(cs));
        var tenant = await SeedTenantAsync(cs);
        try
        {
            var rig = AppCycleRunSqlTests.Build(cs, tenant);
            var store = rig.Store;

            // Reads behave as "every platform switch off": fast only, no surcharge, in the catalog and on the brand's rows.
            var catalog = (await store.GetTargetCatalogAsync(tenantId: tenant)).Where(c => c.Provider == "app_collector").ToArray();
            Assert.Equal(AppChannelDefinition.Engines, catalog.Select(c => c.Engine));
            Assert.All(catalog, row =>
            {
                Assert.Equal([AnswerMode.Fast], row.SupportedAnswerModes);
                Assert.Null(row.DeepThinkingExtraCredits);
            });
            var site = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "未执行 075", "doubao", "kimi");
            var view = await store.GetSiteTargetsAsync(tenant, site);
            Assert.Equal(2, view.Items.Count);
            Assert.All(view.Items, item =>
            {
                Assert.Equal([AnswerMode.Fast], item.SupportedAnswerModes);
                Assert.Equal((AnswerMode.Fast, (decimal?)null, true), (item.AnswerMode!.Value, item.DeepThinkingExtraCredits, item.Enabled));
            });

            // Saving deep thinking for an App target or an App team cell is 503, enabled or not, and nothing is written.
            static void IsMissing(CollectorStoreException exception)
            {
                Assert.Equal(("ANSWER_MODE_SCHEMA_NOT_MIGRATED", 503), (exception.Code, exception.StatusCode));
                Assert.Contains("075", exception.Message, StringComparison.Ordinal);
            }
            foreach (var deep in new[] { App("doubao", mode: AnswerMode.Deep), App("doubao", enabled: false, mode: AnswerMode.Deep) })
            {
                IsMissing(await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                    new SiteTargetsWrite(view.ConfigVersion, [deep, App("kimi")]), markIndividual: true)));
                IsMissing(await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Service.EstimateTargetsAsync(tenant, site,
                    new MonitoringTargetsEstimateRequest([deep, App("kimi")]))));
            }
            IsMissing(await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(),
                new TeamMonitoringConfigWrite(0, [new("app_collector", "doubao", AnswerMode.Deep, MonitoringFrequency.Weekly)]))));
            IsMissing(await Assert.ThrowsAsync<CollectorStoreException>(() => store.MaterializeTeamCellsForFollowersAsync(tenant,
                [new("app_collector", "doubao", AnswerMode.Deep, MonitoringFrequency.Weekly)])));
            Assert.Equal(view.ConfigVersion, (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion);
            Assert.Equal("2|2", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT COUNT(*), CAST(SUM(answer_mode IS NULL) AS SIGNED) FROM site_targets WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
            Assert.Equal(0u, (await store.GetTeamMonitoringConfigAsync(tenant)).ConfigVersion);

            // Fast targets are saved and collected as before: a fast save still works, and a due slot becomes fast checks and
            // tasks without touching the column that does not exist.
            await rig.PutAsync(site, App("doubao", mode: AnswerMode.Fast), App("kimi"));
            await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
            var plan = await AppCycleRunSqlTests.StartAsync(rig, site);
            var slot = await AppCycleRunSqlTests.RunSlotAsync(rig, plan, 3);
            Assert.Equal("completed", slot.Status);
            var run = slot.RunId!.Value;
            Assert.Equal(["doubao|fast|pending|pending", "kimi|fast|pending|pending"], (await RowsAsync(cs, """
                SELECT CONCAT_WS('|', c.engine, c.answer_mode, c.status, t.status) FROM visibility_checks c JOIN collector_tasks t ON t.check_id = c.id
                WHERE c.run_id = UUID_TO_BIN(@run) AND t.channel = 'consumer_app' ORDER BY c.engine;
                """, ("@run", run.ToString()))).Select(row => row[0]!));
            Assert.Equal("queued|2|0|0|0|0", await AppCycleRunSqlTests.RunAsync(cs, run));
            Assert.Empty(await AppAnswerModeMigrationTests.AddedColumnsAsync(cs));
        }
        finally { await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant); }
    }

    // implement 1.5–1.7 before 075: the new wire fields are accepted and ignored (no column is referenced), dispatch and credits
    // are exactly the fast path, answer_mode_unconfirmed is still handled as a not-sent failure, the platform list reads every
    // switch off, and the operator switch is 503.
    [AppAnswerModePre075MySqlFact]
    public async Task WithoutMigration075DispatchIgnoresTheModeFieldsAndTheOperatorSwitchIs503()
    {
        var cs = ConnectionString();
        Assert.Empty(await AppAnswerModeMigrationTests.AddedColumnsAsync(cs));
        var tenant = await SeedTenantAsync(cs);
        var pool = new AppLeaseSqlTests.Pool(cs);
        var eventsBefore = (await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM collector_app_events;")).Select(row => row[0]!).ToHashSet();
        var platforms = await RowsAsync(cs, """
            SELECT platform_code, min_interval_seconds, daily_cap, DATE_FORMAT(last_dispatched_at, '%Y-%m-%d %H:%i:%s.%f'),
                   DATE_FORMAT(paused_at, '%Y-%m-%d %H:%i:%s.%f'), pause_reason FROM collector_app_platform_states;
            """);
        var entries = await RowsAsync(cs, "SELECT BIN_TO_UUID(id), enabled, unavailable_reason FROM collector_platform_entries WHERE channel = 'consumer_app';");
        await ExecAsync(cs, "UPDATE collector_app_platform_states SET last_dispatched_at = NULL, paused_at = NULL, pause_reason = NULL, daily_cap = NULL, min_interval_seconds = 30;");
        try
        {
            var rig = AppCycleRunSqlTests.Build(cs, tenant);
            var store = pool.Store(tenant);
            var cycle = await AppLeaseSqlTests.CycleAsync(rig, "未执行 075 派单", 1, "doubao");
            var (node, _) = await pool.NodeAsync("mac");
            // The capability is accepted and ignored.
            var report = await store.ReportBindingsAsync(new AppBindingReportCommand(node, "test-rev",
                [new AppBindingReport("AI_Apps_4KB", "doubao", $"doubao-{node}", "pkg.doubao", "1.0", "1.0", "15", "ok", true)]));
            var binding = Assert.Single(report.Bindings).BindingId;
            Assert.True(await store.ResumeBindingAsync(binding, null));

            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            Assert.Null(task.AnswerMode);
            Assert.Equal("990.000|10.000|0.000", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT available_credits, reserved_credits, lifetime_captured FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));
            Assert.Equal("10.000|10.000|held", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT estimated_credits, held_credits, status FROM monitoring_credit_reservations WHERE run_id = UUID_TO_BIN(@run);", ("@run", cycle.Run.ToString())));
            // A not-sent answer_mode_unconfirmed requeues the task; the same device takes it again.
            Assert.Equal(CollectorTaskDisposition.Requeued, (await store.ReportFailureAsync(new AppFailureCommand(node, binding,
                AppFailureCode.AnswerModeUnconfirmed, CollectorPhase.PreSend, new CollectorReportedTask(task.Id, task.LeaseVersion), "not_sent"))).TaskDisposition);
            var again = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            Assert.Equal((task.Id, 2, (AnswerMode?)null), (again.Id, again.LeaseVersion, again.AnswerMode));
            // A confirmed mode on a result is ignored: the task has none.
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(AppCreditSqlTests.Result(node, again)
                with { ConfirmedAnswerMode = AnswerMode.Deep })).Disposition);
            Assert.Equal("990.000|0.000|10.000", await AppCycleRunSqlTests.RowAsync(cs,
                "SELECT available_credits, reserved_credits, lifetime_captured FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));

            // The operator view reads every switch off; the switch itself is 503 and writes nothing.
            var admin = new AppCollectorPoolStore(pool.Database);
            Assert.All(await admin.ListPlatformsAsync(), platform => Assert.Equal((false, 0), (platform.AnswerModeControl, platform.AnswerModeCapableBindings)));
            var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => admin.SetPlatformAnswerModeControlAsync("doubao", true,
                new AdminActor(Guid.NewGuid(), null, null)));
            Assert.Equal(("ANSWER_MODE_SCHEMA_NOT_MIGRATED", 503), (missing.Code, missing.StatusCode));
            Assert.Contains("075", missing.Message, StringComparison.Ordinal);
            // The capacity view runs without the columns.
            Assert.Equal(AppChannelDefinition.Engines, (await new AppCapacityQuery(pool.Database).GetPlatformCapacitiesAsync()).Select(item => item.Platform));
            Assert.Empty(await AppAnswerModeMigrationTests.AddedColumnsAsync(cs));
        }
        finally
        {
            await pool.CleanAsync(eventsBefore, platforms, entries);
            await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }
}
