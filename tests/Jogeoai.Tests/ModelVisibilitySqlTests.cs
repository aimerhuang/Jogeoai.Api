using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–057、库名 jogeoai_model_visibility_*）上的模型可见性写路径：禁用期间保存品牌目标与提问平台范围时隐藏行原样保留、
/// 新启用被拒（400 MODEL_DISABLED），重新启用后原配置恢复显示。model_visibility 是全局表：本类的用例顺序执行，每个用例结束时把用到的模型
/// 恢复为启用。每个用例使用新的租户与品牌，不触碰共享 jogeoai 业务库；未配置 JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION 时跳过。用例保留其测试行。
/// </summary>
public sealed class ModelVisibilitySqlTests
{
    private const string Zone = "Asia/Shanghai";
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly SiteTargetWrite DeepSeekFast = new("deepseek_api", "deepseek", "api", "CN", "zh-CN");
    private static readonly SiteTargetWrite DeepSeekDeep = DeepSeekFast with { AnswerMode = AnswerMode.Deep };
    private static readonly SiteTargetWrite Gemini = ChatGpt with { Engine = "gemini" };
    private static readonly string GeminiKey = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "gemini", "en-US", "US", null));
    private static readonly string ChatGptKey = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US", null));
    private static readonly string DeepSeekKey = CollectionIdentity.TargetKey("deepseek_api", "deepseek", "api", "CN", "zh-CN");

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_model_visibility_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        return TestCollectionChannels.WithApiOpen(connectionString);
    }

    [ModelVisibilityMySqlFact]
    public async Task SavingTargetsKeepsHiddenRowsAndRefusesNewlyEnablingADisabledModel()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var visibility = new ModelVisibilityStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site, _) = await SeedAsync(cs);
        try
        {
            var view = await store.GetSiteTargetsAsync(tenant, site);
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [DeepSeekFast, ChatGpt], SiteTargetsScope.Monitoring));
            Assert.Contains(view.Items, i => i.Engine == "deepseek");

            var disabled = await visibility.SetAsync("deepseek", false, null, TestAudit.Actor(Guid.NewGuid()), null);
            Assert.False(disabled.Enabled);
            Assert.Contains("deepseek", await visibility.GetDisabledEnginesAsync());
            // Hidden from the brand view and from the catalog, still stored and enabled.
            view = await store.GetSiteTargetsAsync(tenant, site);
            Assert.DoesNotContain(view.Items, i => i.Engine == "deepseek");
            Assert.DoesNotContain(await store.GetTargetCatalogAsync(default, tenant), c => c.Engine == "deepseek");

            // A save that omits the hidden row (scope=monitoring would otherwise disable it) keeps it enabled.
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [ChatGpt], SiteTargetsScope.Monitoring));
            Assert.True((await EnabledAsync(cs, site))[DeepSeekKey]);
            // An old page replaying the already-enabled hidden row is not an error, and changes nothing.
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion,
                [ChatGpt, DeepSeekFast with { Frequency = MonitoringFrequency.Weekly }], SiteTargetsScope.Monitoring));
            Assert.True((await EnabledAsync(cs, site))[DeepSeekKey]);
            // Newly enabling a target of the disabled model (another mode = another target) is refused, and nothing is written.
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new SiteTargetsWrite(view.ConfigVersion, [ChatGpt, DeepSeekDeep], SiteTargetsScope.Monitoring)));
            Assert.Equal((ModelVisibilityRules.DisabledCode, 400), (refused.Code, refused.StatusCode));
            Assert.Equal(view.ConfigVersion, (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion);

            await visibility.SetAsync("deepseek", true, null, TestAudit.Actor(Guid.NewGuid()), null);
            view = await store.GetSiteTargetsAsync(tenant, site);
            var restored = Assert.Single(view.Items, i => i.Engine == "deepseek");
            Assert.True(restored.Enabled);
            Assert.Equal(MonitoringFrequency.Daily, restored.Frequency);
        }
        finally { await visibility.SetAsync("deepseek", true, null, TestAudit.Actor(Guid.NewGuid()), null); }
    }

    [ModelVisibilityMySqlFact]
    public async Task ReplacingAPromptScopeMergesBackTheHiddenKeys()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var visibility = new ModelVisibilityStore(database, TestAudit.Writer);
        var store = new ManagementStore(database);
        var (tenant, site, prompt) = await SeedAsync(cs);
        try
        {
            var view = await store.GetSiteTargetsAsync(tenant, site);
            await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [Gemini, ChatGpt], SiteTargetsScope.Monitoring));
            var before = (await store.GetPromptAsync(tenant, site, prompt))!;
            var scoped = await store.UpdatePromptAsync(tenant, site, prompt, new PromptPatch(ExpectedVersion: (int)before.ConfigVersion,
                PlatformKeys: ["chatgpt", "gemini"]));
            Assert.Equal(new[] { ChatGptKey, GeminiKey }.Order(StringComparer.Ordinal), scoped.TargetKeys!);

            await visibility.SetAsync("gemini", false, null, TestAudit.Actor(Guid.NewGuid()), null);
            var hidden = (await store.GetPromptAsync(tenant, site, prompt))!;
            Assert.Equal([ChatGptKey], hidden.TargetKeys!);
            Assert.Equal(["chatgpt"], hidden.PlatformKeys!);
            // Saving the visible scope keeps the stored hidden key.
            await store.UpdatePromptAsync(tenant, site, prompt, new PromptPatch(ExpectedVersion: (int)hidden.ConfigVersion, PlatformKeys: ["chatgpt"]));
            Assert.Equal(new[] { ChatGptKey, GeminiKey }.Order(StringComparer.Ordinal), await ScopeKeysAsync(cs, prompt));

            await visibility.SetAsync("gemini", true, null, TestAudit.Actor(Guid.NewGuid()), null);
            Assert.Equal(new[] { ChatGptKey, GeminiKey }.Order(StringComparer.Ordinal), (await store.GetPromptAsync(tenant, site, prompt))!.TargetKeys!);
        }
        finally { await visibility.SetAsync("gemini", true, null, TestAudit.Actor(Guid.NewGuid()), null); }
    }

    private static async Task<(Guid Tenant, Guid Site, Guid Prompt)> SeedAsync(string cs)
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var prompt = Guid.NewGuid();
        var version = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO tenants (id,name,status,created_at,updated_at) VALUES (UUID_TO_BIN(@tenant),'model-visibility-test','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@host,'Seed','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id,tenant_id,time_zone,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@zone,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO prompts (id,site_id,content,locale,enabled,created_at,updated_at)
              VALUES (UUID_TO_BIN(@prompt),UUID_TO_BIN(@site),'哪个 AI 写作工具好用？','zh-CN',TRUE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO prompt_versions (id,site_id,prompt_id,version,content,locale,branded_status,branded_source,created_at)
              VALUES (UUID_TO_BIN(@version),UUID_TO_BIN(@site),UUID_TO_BIN(@prompt),1,'哪个 AI 写作工具好用？','zh-CN','unbranded','system',UTC_TIMESTAMP(6));
            UPDATE prompts SET current_version_id=UUID_TO_BIN(@version) WHERE id=UUID_TO_BIN(@prompt);
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@host", $"model-visibility-{site:N}.test"), ("@zone", Zone),
            ("@prompt", prompt.ToString()), ("@version", version.ToString()));
        return (tenant, site, prompt);
    }

    private static async Task<Dictionary<string, bool>> EnabledAsync(string cs, Guid site)
        => (await RowsAsync(cs, "SELECT target_key, enabled FROM site_targets WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())))
            .ToDictionary(r => r[0]!, r => r[1] is "1" or "True");

    private static async Task<IReadOnlyList<string>> ScopeKeysAsync(string cs, Guid prompt)
        => (await RowsAsync(cs, "SELECT target_key FROM prompt_target_scopes WHERE prompt_id=UUID_TO_BIN(@prompt) ORDER BY target_key;",
            ("@prompt", prompt.ToString()))).Select(r => r[0]!).ToArray();

    private static async Task ExecAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string?[]>> RowsAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync())
        {
            var row = new string?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(row);
        }
        return rows;
    }
}

public sealed class ModelVisibilityMySqlFactAttribute : FactAttribute
{
    public ModelVisibilityMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION")))
            Skip = "需提供已执行 001–057 的独立测试库 JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION（库名 jogeoai_model_visibility_*）。";
    }
}
