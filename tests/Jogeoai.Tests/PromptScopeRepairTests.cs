using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Worker;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace Jogeoai.Tests;

public sealed class PromptScopeRepairTests
{
    private static readonly DateTime Created = new(2026, 1, 1);
    private static PromptScopeRepairStore.Target Api(string key) =>
        new(key, "cloro", true, Created.AddDays(-10), Created.AddDays(-10), Created.AddDays(-10));

    [Fact]
    public void ClassifiesOnlyCreationTimeCoverageWithUnchangedEvidence()
    {
        var first = Api("a");
        var later = Api("b") with { Created = Created.AddDays(1), Activated = Created.AddDays(1) };
        var mobile = Api("app") with { Provider = "app_collector" };
        string Class(PromptScopeRepairStore.Target[] targets, uint version = 1, double delay = 1, bool appOpen = false)
            => PromptScopeRepairStore.Classify(version, "manual", Created, false, new Dictionary<string, DateTime> { ["a"] = Created.AddSeconds(delay) },
                targets, appOpen).Class;
        Assert.Equal("可转", Class([first, later]));
        Assert.Equal("保留", Class([first, Api("b")]));
        Assert.Equal("人工核对", Class([first], version: 2));
        Assert.Equal("人工核对", Class([first], delay: 5.01));
        Assert.Equal("人工核对", Class([first with { Enabled = false }]));
        Assert.Equal("人工核对", Class([first, Api("b") with { Activated = null, Updated = Created.AddDays(1) }]));
        Assert.Equal("人工核对", Class([first, Api("b") with { Activated = Created.AddDays(1) }]));
        Assert.Equal("人工核对", Class([first, Api("b") with { Enabled = false, Updated = Created.AddDays(1) }]));
        Assert.Equal("人工核对", Class([first, mobile], appOpen: true));
        Assert.Equal("可转", Class([first, mobile], appOpen: false));
        // PRD 12-23-domestic-channel-unify §7: a web target became a platform, so 'all' would start collecting what the prompt left out. The rows
        // 094 turned off count like the ones still on.
        Assert.Equal("人工核对", Class([first, Api("web") with { Provider = "web_collector" }]));
        Assert.Equal("人工核对", Class([first, Api("web") with { Provider = "web_collector", Enabled = false, Updated = Created.AddDays(1) }]));
    }

    [Fact]
    public async Task CommandRejectsAmbiguousModesAndAnIncompleteOrDuplicateManifest()
    {
        Assert.True(PromptScopeRepairCommand.ValidArguments(["--PromptScopeRepair=audit", "--RepairSite", Guid.NewGuid().ToString()]));
        Assert.False(PromptScopeRepairCommand.ValidArguments(["--PromptScopeRepair=audit", "--RepairTenant"]));
        Assert.False(PromptScopeRepairCommand.ValidArguments(["--PromptScopeRepair=audit", "--RepairTenenat=bad"]));
        Assert.False(PromptScopeRepairCommand.ValidArguments(["--PromptScopeRepair=audit", "--PromptScopeRepair=apply"]));
        var db = new MySqlDatabase("Server=invalid;Database=invalid");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["PromptScopeRepair"] = "apply" }).Build();
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(2, await PromptScopeRepairCommand.RunAsync(db, new(), config, false, output, errors, default));
        Assert.Contains("RepairFile", errors.ToString());
        Assert.Equal(2, await PromptScopeRepairCommand.RunAsync(db, new(), config, true, output, errors, default));
        Assert.Contains("其他 Worker", errors.ToString());
        Assert.Empty(output.ToString());
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"classification":"可转"}""");
            await Assert.ThrowsAsync<JsonException>(() => PromptScopeRepairCommand.ReadReviewedFileAsync(path, default));
            var row = new PromptScopeRepairRow(Guid.NewGuid(), "fixture", Guid.NewGuid(), Guid.NewGuid(), "brand",
                Guid.NewGuid(), "preview", 1, "可转", "reason", 1, ["key"], [], 0);
            var line = JsonSerializer.Serialize(row, PromptScopeRepairCommand.Json);
            await File.WriteAllLinesAsync(path, [line, line]);
            await Assert.ThrowsAsync<ArgumentException>(() => PromptScopeRepairCommand.ReadReviewedFileAsync(path, default));
            await File.WriteAllTextAsync(path, line.Replace("{", """{"brand":"duplicate","""));
            await Assert.ThrowsAsync<JsonException>(() => PromptScopeRepairCommand.ReadReviewedFileAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [PromptScopeMySqlFact]
    public async Task AuditIsReadOnlyAndReviewedApplyRevalidatesTheDatabaseSelectionAndVersion()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_PROMPT_SCOPE_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_prompt_scope_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var apply = Guid.NewGuid();
        var unreviewed = Guid.NewGuid();
        var edited = Guid.NewGuid();
        var first = CollectionIdentity.TargetKey("cloro", "chatgpt", "scraped", "US", "en-US");
        var second = CollectionIdentity.TargetKey("cloro", "gemini", "scraped", "US", "en-US");
        async Task Sql(string sql, Guid? prompt = null)
        {
            await using var cmd = new MySqlCommand(sql, connection);
            cmd.Parameters.AddWithValue("@t", tenant.ToString()); cmd.Parameters.AddWithValue("@s", site.ToString());
            cmd.Parameters.AddWithValue("@p", prompt?.ToString()); cmd.Parameters.AddWithValue("@first", first); cmd.Parameters.AddWithValue("@second", second);
            await cmd.ExecuteNonQueryAsync();
        }
        await Sql("""
            INSERT INTO tenants(id,name,status,created_at,updated_at) VALUES(UUID_TO_BIN(@t),'repair','active',NOW(6),NOW(6));
            INSERT INTO sites(id,tenant_id,host,display_name,status,created_at,updated_at)
            VALUES(UUID_TO_BIN(@s),UUID_TO_BIN(@t),CONCAT(@s,'.test'),'scope test','active',NOW(6),NOW(6));
            INSERT INTO site_targets(id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,created_at,updated_at,monitoring_enabled_at)
            VALUES(UUID_TO_BIN(UUID()),UUID_TO_BIN(@t),UUID_TO_BIN(@s),'cloro','chatgpt','scraped','US','en-US',@first,1,'2026-01-01','2026-01-01','2026-01-01'),
                  (UUID_TO_BIN(UUID()),UUID_TO_BIN(@t),UUID_TO_BIN(@s),'cloro','gemini','scraped','US','en-US',@second,1,'2026-01-03','2026-01-03','2026-01-03');
            """);
        foreach (var id in new[] { apply, unreviewed, edited })
            await Sql("""
                INSERT INTO prompts(id,site_id,content,locale,enabled,created_at,updated_at,target_scope,creation_source)
                VALUES(UUID_TO_BIN(@p),UUID_TO_BIN(@s),CONCAT('题目 ',@p),'en-US',1,'2026-01-02','2026-01-02','custom','manual');
                INSERT INTO prompt_target_scopes(tenant_id,site_id,prompt_id,target_key,created_at)
                VALUES(UUID_TO_BIN(@t),UUID_TO_BIN(@s),UUID_TO_BIN(@p),@first,'2026-01-02');
                """, id);

        var db = new MySqlDatabase(connectionString);
        var store = new PromptScopeRepairStore(db, new());
        var auditOutput = new StringWriter();
        var errors = new StringWriter();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["PromptScopeRepair"] = "audit", ["RepairTenant"] = tenant.ToString(), ["RepairSite"] = site.ToString() }).Build();
        Assert.Equal(0, await PromptScopeRepairCommand.RunAsync(db, new(), config, false, auditOutput, errors, default));
        var rows = auditOutput.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<PromptScopeRepairRow>(line, PromptScopeRepairCommand.Json)!).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.All(rows, r => { Assert.Equal("可转", r.Classification); Assert.Equal(1, r.AddedChecks); Assert.Equal([second], r.AddedTargetKeys); });
        Assert.Empty(errors.ToString());
        // 库名 / 服务器不匹配即整份拒绝；达到可转条件但不在清单里的提问也不能被写入。
        var reviewed = rows.Where(r => r.PromptId != unreviewed).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() => store.ApplyAsync([reviewed[0], reviewed[1] with { ServerUuid = Guid.NewGuid() }], errors));
        await Sql("UPDATE prompts SET config_version=config_version+1 WHERE id=UUID_TO_BIN(@p);", edited);
        // 管理员在审计后调整目标历史状态，即使提问的版本不变也不得执行旧清单。
        await Sql("UPDATE site_targets SET created_at='2026-01-01',monitoring_enabled_at='2026-01-01' WHERE site_id=UUID_TO_BIN(@s) AND target_key=@second;");
        Assert.Equal(0, await store.ApplyAsync(reviewed, errors));
        await Sql("UPDATE site_targets SET created_at='2026-01-03',monitoring_enabled_at='2026-01-03' WHERE site_id=UUID_TO_BIN(@s) AND target_key=@second;");
        Assert.Equal(1, await store.ApplyAsync(reviewed, errors));
        Assert.Contains(reviewed[0].Database, errors.ToString()); Assert.Contains(reviewed[0].ServerUuid.ToString(), errors.ToString());
        Assert.Equal(0, await store.ApplyAsync(reviewed, errors));
        await using var check = new MySqlCommand("""
            SELECT BIN_TO_UUID(p.id), p.target_scope, p.config_version, COUNT(x.prompt_id)
            FROM prompts p LEFT JOIN prompt_target_scopes x ON x.prompt_id=p.id
            WHERE p.site_id=UUID_TO_BIN(@s) GROUP BY p.id;
            """, connection);
        check.Parameters.AddWithValue("@s", site.ToString());
        await using var r = await check.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var id = Guid.Parse(r.GetString(0));
            Assert.Equal(id == apply ? "all" : "custom", r.GetString(1));
            Assert.Equal(id == unreviewed ? 1u : 2u, r.GetUInt32(2));
            Assert.Equal(id == apply ? 0 : 1, r.GetInt32(3));
        }
    }
}
