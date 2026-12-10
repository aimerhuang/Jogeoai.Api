using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 6 处 Schema 探测（021、022、025、042、067、070）的进程内缓存：对象缺失时连续两次都返回未迁移（不缓存否定结果），
/// 建出对象后不重启即通过，删掉对象后仍然通过（已命中缓存，不再查询 information_schema）。
/// 缓存是进程级静态字典，所以本类独占不执行任何迁移的空库 jogeoai_schema_probe_test；每个用例只建、只删自己的表，
/// 同一进程里每个用例只能跑一次。未配置 JOGEOAI_SCHEMA_PROBE_TEST_CONNECTION 时跳过。
/// </summary>
public sealed class SchemaProbeCacheSqlTests
{
    internal const string Variable = "JOGEOAI_SCHEMA_PROBE_TEST_CONNECTION";
    private const string Database = "jogeoai_schema_probe_test";

    [SchemaProbeMySqlFact]
    public async Task GeminiResultSchemaCachesOnlyAMigratedDatabase()
    {
        string[] tables = ["visibility_checks", "site_targets"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            await AssertNotMigratedAsync("GEMINI_RESULT_SCHEMA_NOT_MIGRATED", () => GeminiResultSchema.RequireAsync(connection, null, ct));
            await AssertNotMigratedAsync("GEMINI_RESULT_SCHEMA_NOT_MIGRATED", () => GeminiResultSchema.RequireAsync(connection, null, ct));

            // The probe also checks data_type, so the columns use the 021 types.
            await ExecAsync(connection, "CREATE TABLE visibility_checks (id INT NOT NULL PRIMARY KEY, result_metadata JSON NULL);");
            await ExecAsync(connection, "CREATE TABLE site_targets (id INT NOT NULL PRIMARY KEY, monitoring_enabled_at DATETIME(6) NULL);");
            await GeminiResultSchema.RequireAsync(connection, null, ct);

            await DropAsync(connection, tables);
            await GeminiResultSchema.RequireAsync(connection, null, ct);
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    [SchemaProbeMySqlFact]
    public async Task CloroKeyPoolSchemaCachesOnlyAMigratedDatabase()
    {
        string[] tables = ["cloro_api_keys", "cloro_key_events", "provider_tasks"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            Assert.False(await CloroKeyPoolSchema.ExistsAsync(connection, null, ct));
            await AssertNotMigratedAsync(CloroKeyPoolSchema.NotMigratedCode, () => CloroKeyPoolSchema.RequireAsync(connection, null, ct));

            await ExecAsync(connection, "CREATE TABLE cloro_api_keys (id INT NOT NULL PRIMARY KEY);");
            await ExecAsync(connection, "CREATE TABLE cloro_key_events (id INT NOT NULL PRIMARY KEY);");
            await ExecAsync(connection, """
                CREATE TABLE provider_tasks (id INT NOT NULL PRIMARY KEY, cloro_key_id BINARY(16) NULL,
                    credit_resubmit_count INT NOT NULL DEFAULT 0, pool_exhausted_since DATETIME(6) NULL);
                """);
            Assert.True(await CloroKeyPoolSchema.ExistsAsync(connection, null, ct));

            await DropAsync(connection, tables);
            Assert.True(await CloroKeyPoolSchema.ExistsAsync(connection, null, ct));
            await CloroKeyPoolSchema.RequireAsync(connection, null, ct);
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    [SchemaProbeMySqlFact]
    public async Task AnswerProviderSchemaCachesOnlyAMigratedDatabase()
    {
        string[] tables = ["answer_provider_settings"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            Assert.False(await AnswerProviderSchema.ExistsAsync(connection, null, ct));
            await AssertNotMigratedAsync(AnswerProviderSchema.NotMigratedCode, () => AnswerProviderSchema.RequireAsync(connection, null, ct));

            await ExecAsync(connection, """
                CREATE TABLE answer_provider_settings (provider VARCHAR(64) NOT NULL PRIMARY KEY, api_url VARCHAR(512) NULL,
                    model VARCHAR(128) NULL, credential TEXT NULL, credential_hint VARCHAR(32) NULL, enabled BOOLEAN NOT NULL DEFAULT FALSE,
                    timeout_seconds INT NOT NULL DEFAULT 60, options JSON NULL);
                """);
            Assert.True(await AnswerProviderSchema.ExistsAsync(connection, null, ct));

            await DropAsync(connection, tables);
            Assert.True(await AnswerProviderSchema.ExistsAsync(connection, null, ct));
            await AnswerProviderSchema.RequireAsync(connection, null, ct);
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    [SchemaProbeMySqlFact]
    public async Task PromptTargetScopeSchemaCachesOnlyAMigratedDatabase()
    {
        string[] tables = ["prompts", "prompt_target_scopes"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            Assert.False(await PromptTargetScopeSchema.IsMigratedAsync(connection, null, ct));
            await AssertNotMigratedAsync(PromptTargetScopeSchema.NotMigratedCode, () => PromptTargetScopeSchema.RequireAsync(connection, null, ct));

            await ExecAsync(connection, """
                CREATE TABLE prompts (id INT NOT NULL PRIMARY KEY, target_scope VARCHAR(16) NULL, creation_source VARCHAR(32) NULL);
                """);
            await ExecAsync(connection, "CREATE TABLE prompt_target_scopes (id INT NOT NULL PRIMARY KEY);");
            Assert.True(await PromptTargetScopeSchema.IsMigratedAsync(connection, null, ct));

            await DropAsync(connection, tables);
            Assert.True(await PromptTargetScopeSchema.IsMigratedAsync(connection, null, ct));
            await PromptTargetScopeSchema.RequireAsync(connection, null, ct);
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    [SchemaProbeMySqlFact]
    public async Task AndroidWebNodeStoreInstalledCachesOnlyAMigratedDatabase()
    {
        string[] tables = ["collector_android_web_attempts"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            Assert.False(await AndroidWebNodeStore.Installed(connection, null, ct));
            Assert.False(await AndroidWebNodeStore.Installed(connection, null, ct));

            await ExecAsync(connection, "CREATE TABLE collector_android_web_attempts (id INT NOT NULL PRIMARY KEY);");
            Assert.True(await AndroidWebNodeStore.Installed(connection, null, ct));

            await DropAsync(connection, tables);
            Assert.True(await AndroidWebNodeStore.Installed(connection, null, ct));
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    /// <summary>
    /// 迁移 070（安卓网页共享绑定）的探测：五个标志列缺一个都算未迁移（不缓存）；全部建出后通过，删掉后仍通过（已缓存）。
    /// </summary>
    [SchemaProbeMySqlFact]
    public async Task AndroidWebSharedSchemaCachesOnlyACompleteMigration()
    {
        string[] tables = ["collector_android_web_accounts", "collector_android_web_bindings", "collector_tasks",
            "collector_android_web_circuits", "collector_app_nodes"];
        var ct = CancellationToken.None;
        await using var connection = await OpenAsync();
        try
        {
            await DropAsync(connection, tables);
            Assert.False(await AndroidWebSharedSchema.IsMigratedAsync(connection, null, ct));
            await ExecAsync(connection, "CREATE TABLE collector_android_web_accounts (id INT NOT NULL PRIMARY KEY, rate_limit_streak INT NOT NULL);");
            await ExecAsync(connection, "CREATE TABLE collector_android_web_bindings (id INT NOT NULL PRIMARY KEY, shared BOOLEAN NOT NULL);");
            await ExecAsync(connection, "CREATE TABLE collector_tasks (id INT NOT NULL PRIMARY KEY, web_target_binding_id BINARY(16) NULL);");
            await ExecAsync(connection, "CREATE TABLE collector_android_web_circuits (id INT NOT NULL PRIMARY KEY, rate_limit_cooldown_base_seconds INT NOT NULL);");
            // 最后一步（终端两列）缺失：中途失败的 070 不算已迁移，也不缓存。
            Assert.False(await AndroidWebSharedSchema.IsMigratedAsync(connection, null, ct));
            Assert.False(await AndroidWebSharedSchema.SharedModeAsync(null, connection, null, ct));
            await ExecAsync(connection, "CREATE TABLE collector_app_nodes (id INT NOT NULL PRIMARY KEY, web_report_summary JSON NULL);");
            // 开关关闭时不论结构如何都走旧口径。
            Assert.False(await AndroidWebSharedSchema.SharedModeAsync(
                new() { SharedBindings = new() { Enabled = false } }, connection, null, ct));
            Assert.True(await AndroidWebSharedSchema.IsMigratedAsync(connection, null, ct));
            Assert.True(await AndroidWebSharedSchema.SharedModeAsync(null, connection, null, ct));

            await DropAsync(connection, tables);
            Assert.True(await AndroidWebSharedSchema.IsMigratedAsync(connection, null, ct));
        }
        finally
        {
            await DropAsync(connection, tables);
        }
    }

    // Only the dedicated empty database may receive this class's DDL.
    private static async Task<MySqlConnection> OpenAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(Variable)!;
        Assert.Equal(Database, new MySqlConnectionStringBuilder(connectionString).Database);
        var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        Assert.Equal(Database, connection.Database);
        return connection;
    }

    private static async Task AssertNotMigratedAsync(string code, Func<Task> probe)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(probe);
        Assert.Equal((code, 503), (error.Code, error.StatusCode));
    }

    private static Task DropAsync(MySqlConnection connection, string[] tables)
        => ExecAsync(connection, $"DROP TABLE IF EXISTS {string.Join(", ", tables)};");

    private static async Task ExecAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>需要 JOGEOAI_SCHEMA_PROBE_TEST_CONNECTION 指向本类独占的空库 jogeoai_schema_probe_test，否则跳过。</summary>
public sealed class SchemaProbeMySqlFactAttribute : FactAttribute
{
    /// <summary>未配置连接时跳过。</summary>
    public SchemaProbeMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SchemaProbeCacheSqlTests.Variable)))
            Skip = "需提供本类独占、未执行任何迁移的空库 JOGEOAI_SCHEMA_PROBE_TEST_CONNECTION（库名 jogeoai_schema_probe_test）。";
    }
}
