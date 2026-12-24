using System.Text;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 迁移 093（国内平台主备设置）与它的回滚脚本，以及在隔离库上的主备解析。库须已执行 001–092；093 未执行时用例先执行它，
/// 无论成败，结束时库都处于已执行 093 的状态。迁移用例会删掉并重建 093 的表，还会回滚并重放 079，
/// 请在专用于迁移的库上运行；已执行 094 的库上它会直接失败，不改动任何内容。
/// 解析用例只在一个最后回滚的事务里写入。与其他 App 渠道隔离库用例同一个集合。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformRouteMigrationSqlTests
{
    private const string Migration = "093_platform_collection_routes.sql";
    private const string Rollback = "rollback/093_platform_collection_routes_rollback.sql";
    private const string Migration079 = "079_app_collector_wait.sql";
    private const string Rollback079 = "rollback/079_app_collector_wait_rollback.sql";
    private const string Seeds = "SELECT CONCAT_WS('|', platform_code, version, primary_channel, COALESCE(backup_channel, '-'), trial, changed_by IS NULL, changed_at) FROM platform_collection_routes ORDER BY 1;";

    // PRD 5.1.
    private static readonly string[] Initial =
    [
        "deepseek|1|app|web|1|1|2000-01-01 00:00:00.000000",
        "doubao|1|app|web|1|1|2000-01-01 00:00:00.000000",
        "ernie|1|web|-|0|1|2000-01-01 00:00:00.000000",
        "kimi|1|web|app|0|1|2000-01-01 00:00:00.000000",
        "qwen|1|web|app|0|1|2000-01-01 00:00:00.000000",
        "tencent_yuanbao|1|app|web|1|1|2000-01-01 00:00:00.000000",
        "zhipu_qingyan|1|app|web|1|1|2000-01-01 00:00:00.000000",
    ];

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(AppChannelMySqlFactAttribute.ConnectionVariable)!;
        var name = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.Contains("_test", name, StringComparison.Ordinal);
        Assert.NotEqual("jogeoai", name);
        return connectionString;
    }

    [AppChannelMySqlFact]
    public async Task Migration093RunsReplaysRollsBackAndRunsAgain()
    {
        var cs = ConnectionString();
        if (!await ProbeAsync(cs)) await RunFileAsync(cs, Migration);
        Assert.Empty(await LinesAsync(cs, "SELECT status FROM platform_conversion_state WHERE status = 'converted';"));
        var switches = await LinesAsync(cs, "SELECT CONCAT(channel, '|', enabled) FROM collection_channel_switches ORDER BY channel;");
        var task = Guid.NewGuid();
        try
        {
            // The state before 093, with every collection switch closed: the seeds do not look at them (AC16).
            await RunFileAsync(cs, Rollback);
            Assert.False(await ProbeAsync(cs));
            var before = await SchemaAsync(cs);
            await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = FALSE;");

            // 079 missing: refused before anything is changed.
            await RunFileAsync(cs, Rollback079);
            var without079 = await SchemaAsync(cs);
            Assert.Contains("requires migration 079", (await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, Migration))).Message, StringComparison.Ordinal);
            Assert.Equal(without079, await SchemaAsync(cs));
            await RunFileAsync(cs, Migration079);
            Assert.Equal(before.Order(StringComparer.Ordinal), (await SchemaAsync(cs)).Order(StringComparer.Ordinal));

            // Run.
            await RunFileAsync(cs, Migration);
            Assert.True(await ProbeAsync(cs));
            Assert.Equal(Initial, await LinesAsync(cs, Seeds));
            Assert.Equal(["1|6"], await LinesAsync(cs, "SELECT CONCAT(version, '|', switch_after_hours) FROM platform_collection_settings;"));
            Assert.Empty(await LinesAsync(cs, "SELECT status FROM platform_conversion_state;"));
            var migrated = await SchemaAsync(cs);
            Assert.All(before, line => Assert.Contains(line, migrated));

            // Replay keeps the changes made by an administrator.
            await ExecAsync(cs, """
                INSERT INTO platform_collection_routes VALUES ('doubao', 2, 'web', NULL, FALSE, UUID_TO_BIN(UUID()), UTC_TIMESTAMP(6));
                UPDATE platform_collection_routes SET trial = FALSE WHERE platform_code = 'deepseek';
                INSERT INTO platform_collection_settings VALUES (2, 4, UUID_TO_BIN(UUID()), UTC_TIMESTAMP(6));
                """);
            var changed = await LinesAsync(cs, Seeds);
            await RunFileAsync(cs, Migration);
            Assert.Equal(migrated, await SchemaAsync(cs));
            Assert.Equal(changed, await LinesAsync(cs, Seeds));
            Assert.Equal(["1|6", "2|4"], await LinesAsync(cs, "SELECT CONCAT(version, '|', switch_after_hours) FROM platform_collection_settings ORDER BY version;"));

            // The constraints of the new tables.
            foreach (var bad in new[]
            {
                "INSERT INTO platform_collection_routes VALUES ('kimi', 9, 'app', 'app', FALSE, NULL, UTC_TIMESTAMP(6));",
                "INSERT INTO platform_collection_routes VALUES ('kimi', 9, 'api', NULL, FALSE, NULL, UTC_TIMESTAMP(6));",
                "INSERT INTO platform_collection_settings VALUES (9, 0, NULL, UTC_TIMESTAMP(6));",
                "INSERT INTO platform_collection_settings VALUES (9, 13, NULL, UTC_TIMESTAMP(6));",
                "INSERT INTO collector_web_platform_states VALUES ('kimi', UTC_TIMESTAMP(6), NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));",
                "INSERT INTO platform_conversion_state VALUES (2, 'converted', UTC_TIMESTAMP(6), NULL);",
                "INSERT INTO platform_conversion_state VALUES (1, 'rolled_back', UTC_TIMESTAMP(6), NULL);",
            })
                Assert.Contains("Check constraint", (await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs, bad))).Message, StringComparison.Ordinal);

            // Rollback refusals: converted configuration, then an in-flight domestic platform task. Nothing is dropped.
            await ExecAsync(cs, "INSERT INTO platform_conversion_state VALUES (1, 'converted', UTC_TIMESTAMP(6), NULL);");
            Assert.Contains("run the 094 rollback first", await RefusalAsync(cs), StringComparison.Ordinal);
            await ExecAsync(cs, "UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = UTC_TIMESTAMP(6);");
            await SeedTaskAsync(cs, task);
            Assert.Contains("in-flight domestic platform tasks exist", await RefusalAsync(cs), StringComparison.Ordinal);
            Assert.Equal(migrated, await SchemaAsync(cs));
            await ExecAsync(cs, "UPDATE collector_tasks SET status = 'succeeded' WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));

            // Rollback, twice; the finished task stays.
            await RunFileAsync(cs, Rollback);
            await RunFileAsync(cs, Rollback);
            Assert.False(await ProbeAsync(cs));
            Assert.Equal(before.Order(StringComparer.Ordinal), (await SchemaAsync(cs)).Order(StringComparer.Ordinal));
            Assert.Single(await LinesAsync(cs, $"SELECT status FROM collector_tasks WHERE id = UUID_TO_BIN('{task}');"));

            // Run again: the initial settings are back, the administrator's versions are gone.
            await RunFileAsync(cs, Migration);
            Assert.Equal(migrated, await SchemaAsync(cs));
            Assert.Equal(Initial, await LinesAsync(cs, Seeds));
        }
        finally
        {
            await ExecAsync(cs, "DELETE FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", task.ToString()));
            foreach (var line in switches)
                await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = @channel;",
                    ("@enabled", line.EndsWith("|1", StringComparison.Ordinal)), ("@channel", line.Split('|')[0]));
            await RunFileAsync(cs, Migration079);
            await RunFileAsync(cs, Migration);
            // A failure halfway must not leave the database converted.
            await ExecAsync(cs, "DELETE FROM platform_conversion_state;");
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        }
    }

    [AppChannelMySqlFact]
    public async Task TheResolverReadsSwitchesEntriesPausesAndAccountsInTheCallersTransaction()
    {
        var cs = ConnectionString();
        if (!await ProbeAsync(cs)) await RunFileAsync(cs, Migration);
        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        // Rolled back at the end: the case leaves no row behind.
        await using var t = await c.BeginTransactionAsync();
        async Task Exec(string sql)
        {
            await using var command = new MySqlCommand(sql, c, t);
            await command.ExecuteNonQueryAsync();
        }
        var now = DateTimeOffset.UtcNow;
        async Task<string> Picks(bool appOpen = true, DateTimeOffset? asOf = null)
            => string.Join(' ', (await PlatformRouteResolver.ResolveAsync(c, t, asOf ?? now, appOpen, default)).Platforms.Values
                .OrderBy(d => d.Route.Platform, StringComparer.Ordinal)
                .Select(d => $"{d.Route.Platform}:{(d.Channel is { } channel ? PlatformRouteRules.ChannelCode(channel) : "-")}{(d.Reason is null ? "" : "!")}"));

        var node = $"route-{Guid.NewGuid():N}";
        await Exec($"""
            UPDATE collector_app_bindings SET approved_at = NULL;
            UPDATE collection_channel_switches SET enabled = TRUE WHERE channel IN ('app', 'web');
            UPDATE collector_platform_entries SET enabled = NOT (platform_code = 'ernie' AND channel = 'consumer_app');
            UPDATE collector_app_platform_states SET paused_at = NULL, pause_reason = NULL;
            DELETE FROM collector_web_platform_states;
            DELETE FROM platform_collection_routes WHERE version > 1;
            DELETE FROM platform_collection_settings WHERE version > 1;
            INSERT INTO collector_app_nodes (node_id, token_hash, status, created_at, updated_at)
              VALUES ('{node}', REPEAT('a', 64), 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """);
        Assert.Equal("deepseek:- doubao:- ernie:- kimi:- qwen:- tencent_yuanbao:- zhipu_qingyan:-", await Picks());

        // One approved account per platform and channel.
        await Exec($"""
            INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, channel, account_label, app_package, status, approved_at, created_at, updated_at)
            SELECT UUID_TO_BIN(UUID()), '{node}', CONCAT('device-', ch.channel), p.code, ch.channel, '{node}', 'pkg', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collector_platforms p CROSS JOIN (SELECT 'app' AS channel UNION ALL SELECT 'web') ch;
            """);
        const string AllPrimary = "deepseek:app doubao:app ernie:web kimi:web qwen:web tencent_yuanbao:app zhipu_qingyan:app";
        Assert.Equal(AllPrimary, await Picks());
        Assert.Equal("deepseek:web! doubao:web! ernie:web kimi:web qwen:web tencent_yuanbao:web! zhipu_qingyan:web!", await Picks(appOpen: false));

        // Offline clears by itself and still counts; login_required does not. A disabled node takes its accounts with it.
        await Exec($"UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = 'device_offline' WHERE node_id = '{node}';");
        Assert.Equal(AllPrimary, await Picks());
        await Exec($"UPDATE collector_app_bindings SET stop_reason = 'login_required' WHERE node_id = '{node}' AND platform_code IN ('doubao', 'ernie') AND channel = IF(platform_code = 'ernie', 'web', 'app');");
        Assert.Equal("deepseek:app doubao:web! ernie:- kimi:web qwen:web tencent_yuanbao:app zhipu_qingyan:app", await Picks());
        var states = await PlatformRouteResolver.ReadChannelStatesAsync(c, t, default);
        Assert.Equal(PlatformChannelUnavailableReason.NoAccount, states[("doubao", CycleChannel.App)].UnavailableReason);
        Assert.Equal(1, states[("doubao", CycleChannel.Web)].EnabledAccounts);
        Assert.Equal(PlatformChannelUnavailableReason.EntryDisabled, states[("ernie", CycleChannel.App)].UnavailableReason);
        await Exec($"UPDATE collector_app_nodes SET status = 'disabled' WHERE node_id = '{node}';");
        Assert.DoesNotContain("app", await Picks(), StringComparison.Ordinal);
        await Exec($"""
            UPDATE collector_app_nodes SET status = 'active' WHERE node_id = '{node}';
            UPDATE collector_app_bindings SET status = 'active', stop_reason = NULL, stopped_at = NULL WHERE node_id = '{node}';
            """);

        // Pauses are per platform and channel; the switches are per channel.
        await Exec("""
            INSERT INTO collector_web_platform_states VALUES ('kimi', UTC_TIMESTAMP(6), 'operator', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = 'deepseek';
            """);
        Assert.Equal("deepseek:web! doubao:app ernie:web kimi:app! qwen:web tencent_yuanbao:app zhipu_qingyan:app", await Picks());
        await Exec("UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';");
        Assert.Equal("deepseek:- doubao:app ernie:- kimi:app! qwen:app! tencent_yuanbao:app zhipu_qingyan:app", await Picks());

        // A later version is used only from the moment it was written.
        await Exec("""
            INSERT INTO platform_collection_routes VALUES ('qwen', 2, 'app', NULL, FALSE, NULL, '2026-01-01 00:00:00.000500');
            INSERT INTO platform_collection_settings VALUES (2, 3, NULL, '2026-01-01 00:00:00.000500');
            """);
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Contains("qwen:app!", await Picks(asOf: at), StringComparison.Ordinal);
        Assert.Equal(6, (await PlatformRouteResolver.ResolveAsync(c, t, at, true, default)).Settings.SwitchAfterHours);
        Assert.DoesNotContain("qwen:app!", await Picks(asOf: at.AddMilliseconds(1)), StringComparison.Ordinal);
        Assert.Equal(3, (await PlatformRouteResolver.ResolveAsync(c, t, at.AddMilliseconds(1), true, default)).Settings.SwitchAfterHours);

        // The conversion state is read as it is now: absent, converted, rolled back.
        await Exec("DELETE FROM platform_conversion_state;");
        Assert.Null(await PlatformRouteSchema.ReadConversionAsync(c, t, default));
        var pending = await Assert.ThrowsAsync<CollectorStoreException>(() => PlatformRouteSchema.RequireConvertedAsync(c, t, default));
        Assert.Equal(("PLATFORM_CONVERSION_PENDING", 503), (pending.Code, pending.StatusCode));
        await Exec("INSERT INTO platform_conversion_state VALUES (1, 'converted', '2026-12-24 01:02:03', NULL);");
        Assert.Equal(new(true, new(2026, 12, 24, 1, 2, 3, TimeSpan.Zero)), await PlatformRouteSchema.ReadConversionAsync(c, t, default));
        await PlatformRouteSchema.RequireConvertedAsync(c, t, default);
        await Exec("UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = UTC_TIMESTAMP(6);");
        Assert.False(await PlatformRouteSchema.IsConvertedAsync(c, t, default));
        await t.RollbackAsync();
    }

    [AppChannelMySqlFact]
    public async Task ADatabaseWithoutTheMigrationAnswers503AndCountsAsNotConverted()
    {
        // information_schema never has the objects of 093, so the case needs no rollback and is not affected by the cached positive probe.
        var cs = new MySqlConnectionStringBuilder(ConnectionString()) { Database = "information_schema" }.ConnectionString;
        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        foreach (var call in new Func<Task>[]
        {
            () => PlatformRouteSchema.RequireAsync(c, null, default),
            () => PlatformRouteSchema.RequireConvertedAsync(c, null, default),
            () => PlatformRouteResolver.ResolveAsync(c, null, DateTimeOffset.UtcNow, true, default),
            () => PlatformRouteResolver.ReadChannelStatesAsync(c, null, default),
        })
        {
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(call);
            Assert.Equal(("PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED", 503), (refused.Code, refused.StatusCode));
        }
        Assert.Null(await PlatformRouteSchema.ReadConversionAsync(c, null, default));
        Assert.False(await PlatformRouteSchema.IsConvertedAsync(c, null, default));
    }

    private static async Task<bool> ProbeAsync(string cs)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        return await PlatformRouteSchema.ProbeAsync(connection, null, default);
    }

    private static async Task<string[]> LinesAsync(string cs, string sql) => (await RowsAsync(cs, sql)).Select(row => row[0]!).ToArray();

    // Every column, index and constraint of the database.
    private static async Task<string[]> SchemaAsync(string cs) =>
    [
        .. await LinesAsync(cs, """
            SELECT CONCAT_WS('|', 'column', table_name, column_name, column_type, is_nullable, COALESCE(column_default, 'NULL'), extra, COALESCE(collation_name, '-'))
            FROM information_schema.columns WHERE table_schema = DATABASE() ORDER BY table_name, column_name;
            """),
        .. await LinesAsync(cs, """
            SELECT CONCAT_WS('|', 'index', table_name, index_name, seq_in_index, column_name, non_unique)
            FROM information_schema.statistics WHERE table_schema = DATABASE() ORDER BY table_name, index_name, seq_in_index;
            """),
        .. await LinesAsync(cs, """
            SELECT CONCAT_WS('|', 'constraint', tc.table_name, tc.constraint_name, tc.constraint_type, COALESCE(cc.check_clause, '-'))
            FROM information_schema.table_constraints tc
            LEFT JOIN information_schema.check_constraints cc ON cc.constraint_schema = tc.constraint_schema AND cc.constraint_name = tc.constraint_name
            WHERE tc.table_schema = DATABASE() ORDER BY tc.table_name, tc.constraint_name;
            """),
    ];

    private static async Task<string> RefusalAsync(string cs)
        => (await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, Rollback))).Message;

    // A routed task without its check (foreign keys off): only the rollback's refusal reads it.
    private static Task SeedTaskAsync(string cs, Guid task) => ExecAsync(cs, """
        SET FOREIGN_KEY_CHECKS = 0;
        INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language, channel, question_snapshot,
                                     status, next_attempt_at, created_at, updated_at, route_version, route_primary, route_role)
        VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(UUID()), UUID_TO_BIN(UUID()), UUID_TO_BIN(UUID()), UUID_TO_BIN(UUID()), 'doubao', 'cn', 'zh-CN',
                'consumer_app', 'q', 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1, 'app', 'primary');
        SET FOREIGN_KEY_CHECKS = 1;
        """, ("@id", task.ToString()));

    /// <summary>按 mysql 客户端的方式逐条执行迁移文件（识别 DELIMITER）；失败时清掉脚本留下的辅助存储过程。</summary>
    private static async Task RunFileAsync(string cs, string relative)
    {
        var lines = await File.ReadAllLinesAsync(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative)));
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
            foreach (var routine in new[] { "093_platform_collection_routes", "093_platform_collection_routes_rollback", "079_app_collector_wait", "079_app_collector_wait_rollback" })
            {
                await using var drop = new MySqlCommand($"DROP PROCEDURE IF EXISTS `jogeoai_{routine}`;", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
