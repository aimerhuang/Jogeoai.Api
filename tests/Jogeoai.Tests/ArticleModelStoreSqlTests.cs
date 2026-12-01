using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–058、库名 jogeoai_article_model_*_test*）上的文章模型存储：增改删、优先级排序、Key 只写（留空保留原值与提示）、
/// 重名与 10 个上限、运行侧只读启用且有 Key 的模型、058 种子只在空表时复制 deepseek-article、表缺失时退回 deepseek-article 单一配置。
/// article_model_settings 是全局表：每个用例开始时清空它并把 deepseek-article 行写成已知值；只在名称校验通过的测试库上执行。
/// 未配置 JOGEOAI_ARTICLE_MODEL_TEST_CONNECTION 时跳过。
/// </summary>
public sealed class ArticleModelStoreSqlTests
{
    private const string Variable = "JOGEOAI_ARTICLE_MODEL_TEST_CONNECTION";

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(Variable)!;
        var database = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.StartsWith("jogeoai_article_model_", database, StringComparison.Ordinal);
        Assert.Contains("_test", database, StringComparison.Ordinal);
        return connectionString;
    }

    private static ArticleModelWrite Write(string name, int priority, string? key = "sk-test-key-0001", bool enabled = true)
        => new(name, "https://llm.test/v1/chat/completions", name + "-model", key, priority, enabled, DisableThinking: priority % 2 == 0);

    [ArticleModelMySqlFact]
    public async Task CrudKeepsPriorityOrderNeverReturnsTheKeyAndKeepsItWhenLeftBlank()
    {
        var cs = ConnectionString();
        await ResetAsync(cs);
        var store = Store(cs);
        var actor = Guid.NewGuid();

        var late = await store.CreateAsync(Write("备用B", 20, "sk-bbbb-9999"), actor);
        var first = await store.CreateAsync(Write("主模型", 5, "sk-aaaa-1234"), actor);
        var sameAsLate = await store.CreateAsync(Write("备用C", 20, "sk-cccc-5678"), actor);
        Assert.Equal(("****1234", true, 300), (first.CredentialHint, first.CredentialConfigured, first.TimeoutSeconds));
        Assert.Equal(["主模型", "备用B", "备用C"], (await store.ListAsync()).Select(view => view.Name));

        // Blank key keeps the stored key and its hint; other fields change.
        var updated = await store.UpdateAsync(late.Id, Write("备用B", 1, key: "  ") with { TimeoutSeconds = 120, DisableThinking = true }, actor);
        Assert.Equal(("****9999", 1, 120, true), (updated.CredentialHint, updated.Priority, updated.TimeoutSeconds, updated.DisableThinking));
        Assert.Equal("sk-bbbb-9999", await ScalarAsync(cs, "SELECT credential FROM article_model_settings WHERE id = UUID_TO_BIN(@id);", late.Id));
        Assert.Equal(actor.ToString(), await ScalarAsync(cs, "SELECT BIN_TO_UUID(updated_by) FROM article_model_settings WHERE id = UUID_TO_BIN(@id);", late.Id));

        // Runtime list: enabled with a key, priority order, real key and settings.
        await store.UpdateAsync(sameAsLate.Id, Write("备用C", 20, key: null, enabled: false), actor);
        var usable = await store.ListUsableAsync();
        Assert.Equal([("备用B-model", "sk-bbbb-9999", true, 120), ("主模型-model", "sk-aaaa-1234", false, 300)],
            usable.Select(model => (model.Model, model.Credential, model.DisableThinking, model.TimeoutSeconds)));
        Assert.Equal([late.Id, first.Id], usable.Select(model => model.Id));

        await store.DeleteAsync(late.Id);
        Assert.Equal(["主模型", "备用C"], (await store.ListAsync()).Select(view => view.Name));
        var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.DeleteAsync(late.Id));
        Assert.Equal((ArticleModelRules.NotFoundCode, 404), (missing.Code, missing.StatusCode));
        missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdateAsync(late.Id, Write("备用B", 1), actor));
        Assert.Equal((ArticleModelRules.NotFoundCode, 404), (missing.Code, missing.StatusCode));
    }

    [ArticleModelMySqlFact]
    public async Task DuplicateNamesAndTheEleventhModelAreRejected()
    {
        var cs = ConnectionString();
        await ResetAsync(cs);
        var store = Store(cs);
        var actor = Guid.NewGuid();
        var first = await store.CreateAsync(Write("Model", 1), actor);
        var other = await store.CreateAsync(Write("Other", 2), actor);

        var duplicate = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Write("model", 3), actor));
        Assert.Equal((ArticleModelRules.NameExistsCode, 409), (duplicate.Code, duplicate.StatusCode));
        duplicate = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdateAsync(other.Id, Write("MODEL", 2), actor));
        Assert.Equal((ArticleModelRules.NameExistsCode, 409), (duplicate.Code, duplicate.StatusCode));
        Assert.Equal("Model", (await store.ListAsync()).Single(view => view.Id == first.Id).Name);

        for (var index = 3; index <= ArticleModelRules.MaxModels; index++)
            await store.CreateAsync(Write($"模型{index}", index), actor);
        var full = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Write("第十一个", 11), actor));
        Assert.Equal((ArticleModelRules.LimitReachedCode, 409), (full.Code, full.StatusCode));
        Assert.Equal(ArticleModelRules.MaxModels, (await store.ListAsync()).Count);

        var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Write("无 Key", 1, key: null), actor));
        Assert.Equal((ArticleModelRules.InvalidCode, 400), (invalid.Code, invalid.StatusCode));
    }

    [ArticleModelMySqlFact]
    public async Task ConcurrentCreatesOnAnEmptyTableNeverExceedTheLimitOrSurfaceADeadlock()
    {
        var cs = ConnectionString();
        await ResetAsync(cs);
        var store = Store(cs);
        var actor = Guid.NewGuid();

        // Gap locks on an empty table make concurrent inserts deadlock; the store replays the victim instead of failing with 1213.
        var outcomes = await Task.WhenAll(Enumerable.Range(1, ArticleModelRules.MaxModels + 2).Select(async index =>
        {
            try { await store.CreateAsync(Write($"并发{index}", index), actor); return "created"; }
            catch (CollectorStoreException exception) { return exception.Code; }
        }));

        Assert.All(outcomes, outcome => Assert.Contains(outcome, new[] { "created", ArticleModelRules.LimitReachedCode }));
        Assert.Equal(ArticleModelRules.MaxModels, outcomes.Count(outcome => outcome == "created"));
        Assert.Equal(ArticleModelRules.MaxModels, (await store.ListAsync()).Count);
    }

    [ArticleModelMySqlFact]
    public async Task SeedCopiesDeepSeekArticleOnlyIntoAnEmptyTable()
    {
        var cs = ConnectionString();
        await ResetAsync(cs);
        var seed = SeedStatement();
        await ExecAsync(cs, seed);
        await ExecAsync(cs, seed);

        var store = Store(cs);
        var view = Assert.Single(await store.ListAsync());
        Assert.Equal(("DeepSeek（默认）", "deepseek-flash", "https://api.deepseek.com/chat/completions", "****cret", 10, true, true, 600),
            (view.Name, view.Model, view.ApiUrl, view.CredentialHint, view.Priority, view.Enabled, view.DisableThinking, view.TimeoutSeconds));
        var usable = Assert.Single(await store.ListUsableAsync());
        Assert.Equal(("deepseek-flash", "sk-legacy-secret", true), (usable.Model, usable.Credential, usable.DisableThinking));

        // A table that already has rows is never reseeded, even after the admin deleted the default row.
        await store.CreateAsync(Write("自建", 1), Guid.NewGuid());
        await store.DeleteAsync(view.Id);
        await ExecAsync(cs, seed);
        Assert.Equal(["自建"], (await store.ListAsync()).Select(item => item.Name));

        // Timeouts outside 30..900 are clamped (the research table allows 5..600).
        await ResetAsync(cs, researchTimeout: 5);
        await ExecAsync(cs, seed);
        Assert.Equal(30, Assert.Single(await store.ListAsync()).TimeoutSeconds);
    }

    [ArticleModelMySqlFact]
    public async Task MissingTableFallsBackToDeepSeekArticleAndAdminCallsReturn503()
    {
        var cs = ConnectionString();
        await ResetAsync(cs);
        var store = Store(cs);
        await store.CreateAsync(Write("自建", 1), Guid.NewGuid());
        Assert.Equal("自建-model", Assert.Single(await store.ListUsableAsync()).Model);

        await ExecAsync(cs, "RENAME TABLE article_model_settings TO article_model_settings_hidden_by_test;");
        try
        {
            var legacy = Assert.Single(await store.ListUsableAsync());
            Assert.Equal((Guid.Empty, "deepseek-flash", "sk-legacy-secret", true, 600),
                (legacy.Id, legacy.Model, legacy.Credential, legacy.DisableThinking, legacy.TimeoutSeconds));
            var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ListAsync());
            Assert.Equal((ArticleModelRules.SchemaNotMigratedCode, 503), (missing.Code, missing.StatusCode));
            missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Write("新", 1), Guid.NewGuid()));
            Assert.Equal((ArticleModelRules.SchemaNotMigratedCode, 503), (missing.Code, missing.StatusCode));

            // No deepseek-article key either: nothing is usable.
            await ExecAsync(cs, "UPDATE research_provider_settings SET credential = NULL WHERE provider = 'deepseek-article';");
            Assert.Empty(await store.ListUsableAsync());
        }
        finally
        {
            await ExecAsync(cs, "RENAME TABLE article_model_settings_hidden_by_test TO article_model_settings;");
        }
    }

    private static ArticleModelStore Store(string cs)
    {
        var database = new MySqlDatabase(cs);
        return new ArticleModelStore(database, new ResearchStore(database));
    }

    /// <summary>058 的种子语句原文（去掉注释），与迁移文件保持同一份 SQL。</summary>
    private static string SeedStatement()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations/058_article_model_settings.sql"));
        var code = Regex.Replace(File.ReadAllText(path), @"--[^\r\n]*", "");
        var seed = code[code.IndexOf("INSERT INTO article_model_settings", StringComparison.Ordinal)..].Trim();
        Assert.EndsWith(";", seed, StringComparison.Ordinal);
        return seed;
    }

    private static async Task ResetAsync(string cs, int researchTimeout = 600)
    {
        await ExecAsync(cs, "DELETE FROM article_model_settings;");
        await ExecAsync(cs, """
            INSERT INTO research_provider_settings
                (provider, model, api_url, credential, credential_hint, priority, enabled, web_search_enabled, timeout_seconds, created_at, updated_at)
            VALUES ('deepseek-article', 'ignored-column', 'https://api.deepseek.com/chat/completions', 'sk-legacy-secret', '****cret', 100, TRUE,
                    FALSE, @timeout, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE model = VALUES(model), api_url = VALUES(api_url), credential = VALUES(credential),
                credential_hint = VALUES(credential_hint), enabled = TRUE, timeout_seconds = VALUES(timeout_seconds);
            """, ("@timeout", researchTimeout));
    }

    private static async Task ExecAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(string cs, string sql, Guid id)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", id.ToString());
        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}

/// <summary>需要 JOGEOAI_ARTICLE_MODEL_TEST_CONNECTION 指向已执行 001–058 的独立测试库，否则跳过。</summary>
public sealed class ArticleModelMySqlFactAttribute : FactAttribute
{
    /// <summary>未配置连接时跳过。</summary>
    public ArticleModelMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_ARTICLE_MODEL_TEST_CONNECTION")))
            Skip = "需提供已执行 001–058 的独立测试库 JOGEOAI_ARTICLE_MODEL_TEST_CONNECTION（库名 jogeoai_article_model_*_test*）。";
    }
}
