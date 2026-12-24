using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>独立检查补充（可运行性）：客户在转换后继续改配置，再回滚、再执行；回滚只写真的能采集的渠道；中途失败与并发执行。</summary>
public sealed partial class PlatformConversionSqlTests
{
    // The new version falls back to the backup by itself, the old one does not: writing the primary channel of a platform that has no account
    // there (or is paused there) would silently stop it after the rollback.
    [AppChannelMySqlFact]
    public Task TheRollbackPrefersAChannelThatCanCollect() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        foreach (var engine in new[] { "kimi", "qwen", "doubao", "deepseek" }) await TargetAsync(cs, tenant, site, "app", engine);
        await CellAsync(cs, tenant, AppChannelDefinition.Provider, "kimi");
        await RunFileAsync(cs, Migration);
        await PlatformCycleSqlTests.StopAccountAsync(cs, "web", "kimi", "disabled_by_operator"); // no web account left: App
        await PlatformCycleSqlTests.StopAccountAsync(cs, "web", "qwen", "device_offline");       // comes back by itself: still the primary web channel
        await PlatformCycleSqlTests.PauseAsync(cs, "app", "doubao"); // paused: web
        await PlatformCycleSqlTests.StopAccountAsync(cs, "app", "deepseek", "disabled_by_operator"); // neither channel has one: the primary
        await PlatformCycleSqlTests.StopAccountAsync(cs, "web", "deepseek", "disabled_by_operator");
        await RunFileAsync(cs, Rollback);
        Assert.Equal(["app_collector:deepseek", "app_collector:kimi", "web_collector:doubao", "web_collector:qwen"], await EnabledAsync(cs, site));
        Assert.Equal(["app_collector:kimi"], await LinesAsync(cs, "SELECT CONCAT(provider, ':', engine) FROM tenant_monitoring_default_cells;"));
    });

    [AppChannelMySqlFact]
    public async Task RandomEditsAfterTheConversionSurviveTheRollbackAndTheNextConversion()
    {
        foreach (var (web, seed) in new[] { (false, 1), (true, 2), (true, 3) }) await RoundTripAsync(web, seed);
    }

    private static Task RoundTripAsync(bool web, int seed) => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: web);
        var random = new Random(seed);
        string[] frequencies = ["daily", "every_three_days", "weekly"];
        var engines = DomesticPlatformDefinition.Engines.ToArray();
        // App ERNIE has no enabled entry; accounts are missing and platforms paused at random.
        var usable = new Dictionary<(string Channel, string Engine), bool>();
        foreach (var engine in engines)
            foreach (var channel in new[] { "app", "web" })
            {
                var state = random.Next(4);
                if (state == 0) await PlatformCycleSqlTests.StopAccountAsync(cs, channel, engine, "disabled_by_operator");
                if (state == 1) await PlatformCycleSqlTests.PauseAsync(cs, channel, engine);
                usable[(channel, engine)] = state > 1;
            }
        bool Open(string channel, string engine) => channel == "web" ? web : engine != "ernie";
        string Chosen(string engine) => new[] { "app", "web" }.OrderByDescending(channel => Open(channel, engine)).ThenByDescending(channel => usable[(channel, engine)])
            .ThenByDescending(channel => channel == (engine is "qwen" or "kimi" or "ernie" ? "web" : "app")).First();

        var tenant = await seedTenant();
        await CellAsync(cs, tenant, AppChannelDefinition.Provider, "doubao", "weekly");
        await CellAsync(cs, tenant, WebChannelDefinition.Provider, "qwen");
        await CellAsync(cs, tenant, "cloro", "chatgpt");
        var sites = new List<Guid>();
        var prompts = new List<(Guid Site, Guid Id)>();
        for (var b = 0; b < 16; b++)
        {
            var site = await BrandAsync(cs, tenant, $"品牌 {b}");
            sites.Add(site);
            var on = random.Next(4) > 0;
            foreach (var plan in new[] { new[] { Main }, [Main, AppPlan], [Main, AppPlan, WebPlan], [AppPlan], [AppPlan, WebPlan], [WebPlan], [] }[b % 7]) await PlanAsync(cs, tenant, site, plan, on);
            foreach (var engine in engines)
                foreach (var channel in new[] { "app", "web", "api" }.Where(channel => (channel == "web" || engine != "ernie") && random.Next(3) > 0))
                    await TargetAsync(cs, tenant, site, channel, engine, random.Next(3) > 0, frequencies[random.Next(3)]);
            for (var p = 0; p < 3; p++)
            {
                var id = await SeedPromptAsync(cs, site, $"第 {p} 条，哪个记账工具好用？", p + 1);
                prompts.Add((site, id));
                if (p > 0)
                    await ScopeAsync(cs, tenant, site, id, [Key("cloro", "chatgpt"), .. engines.Where(engine => engine != "ernie" && random.Next(3) == 0)
                        .Select(engine => Key(random.Next(2) == 0 ? "app" : "api", engine))]);
            }
        }
        await ConfirmAllAsync(cs);
        await RunFileAsync(cs, Migration);

        // The customers go on: platforms on and off, other frequencies, other scopes, plans paused and resumed, a brand made by the new version.
        foreach (var site in sites)
        {
            foreach (var engine in engines.Where(_ => random.Next(2) == 0))
                await ExecAsync(cs, """
                    INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, frequency, frequency_anchor, monitoring_enabled_at, created_at, updated_at)
                    VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'domestic_platform', @engine, 'platform', 'CN', 'zh-CN', @key, @enabled, @frequency, @anchor, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE enabled = VALUES(enabled), frequency = VALUES(frequency), frequency_anchor = VALUES(frequency_anchor);
                    """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@engine", engine), ("@key", Key("platform", engine)), ("@enabled", random.Next(2) == 0),
                    ("@frequency", frequencies[random.Next(3)]), ("@anchor", $"2026-07-0{random.Next(1, 9)}"));
            if (random.Next(3) == 0)
                await ExecAsync(cs, """
                    UPDATE collection_schedules SET next_slot_at = IF(enabled, NULL, '2099-08-08 04:01:00'), enabled = NOT enabled WHERE site_id = UUID_TO_BIN(@site) AND name IN (@main, @domestic);
                    """, ("@site", site.ToString()), ("@main", Main), ("@domestic", DomesticPlan));
        }
        foreach (var (site, id) in prompts.Where(_ => random.Next(3) == 0))
        {
            await ExecAsync(cs, "DELETE FROM prompt_target_scopes WHERE prompt_id = UUID_TO_BIN(@id);", ("@id", id.ToString()));
            await ScopeAsync(cs, tenant, site, id, engines.Where(_ => random.Next(2) == 0).Select(engine => Key("platform", engine)).Append(Key("cloro", "chatgpt")).ToArray());
        }
        var fresh = await BrandAsync(cs, tenant, "新品牌");
        sites.Add(fresh);
        await PlanAsync(cs, tenant, fresh, DomesticPlan);

        const string PlatformRows = """
            SELECT CONCAT_WS('|', BIN_TO_UUID(site_id), engine, provider, frequency, frequency_anchor) FROM site_targets
            WHERE enabled AND provider IN ('domestic_platform', 'app_collector', 'web_collector', 'doubao_api', 'deepseek_api', 'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao');
            """;
        const string Scopes = "SELECT CONCAT_WS('|', BIN_TO_UUID(prompt_id), target_key) FROM prompt_target_scopes;";
        const string DomesticRows = "SELECT CONCAT_WS('|', BIN_TO_UUID(id), enabled, local_time, time_zone, next_slot_at) FROM collection_schedules WHERE name = 'jogeoai:auto-prompt-monitoring:domestic:v1';";
        const string Cells = "SELECT CONCAT_WS('|', provider, engine, frequency) FROM tenant_monitoring_default_cells;";
        async Task<string[]> Sorted(string sql) => (await LinesAsync(cs, sql)).Order(StringComparer.Ordinal).ToArray();
        string ToOld(string text) => engines.Aggregate(text, (line, engine) => line.Replace(Key("platform", engine), Key(Chosen(engine), engine), StringComparison.Ordinal)
            .Replace($"|{engine}|domestic_platform|", $"|{engine}|{Provider(Chosen(engine), engine)}|", StringComparison.Ordinal)
            .Replace($"domestic_platform|{engine}|", $"{Provider(Chosen(engine), engine)}|{engine}|", StringComparison.Ordinal));
        var (rows, scopes, plans, cells) = (await Sorted(PlatformRows), await Sorted(Scopes), await Sorted(DomesticRows), await Sorted(Cells));
        Assert.All(rows, row => Assert.Contains("|domestic_platform|", row, StringComparison.Ordinal));
        var main = (await LinesAsync(cs, "SELECT CONCAT(BIN_TO_UUID(site_id), '|', enabled) FROM collection_schedules WHERE name = 'jogeoai:auto-prompt-monitoring:v1';")).ToHashSet();

        await RunFileAsync(cs, Rollback);
        // One channel per enabled platform with today's frequency; closed platforms stay closed; no scope lost, none left on a platform key.
        Assert.Equal(rows.Select(ToOld).Order(StringComparer.Ordinal), await Sorted(PlatformRows));
        Assert.Equal(scopes.Select(ToOld).Order(StringComparer.Ordinal), await Sorted(Scopes));
        Assert.Equal(cells.Select(ToOld).Order(StringComparer.Ordinal), await Sorted(Cells));
        foreach (var site in sites)
        {
            var left = (await PlansAsync(cs, site)).Select(line => line.Split('|')).ToDictionary(line => line[0]); // a second plan of one name would throw
            Assert.All(left.Values, line => Assert.Equal(line[1] == "1", line[4] != "-"));
            if (!left.TryGetValue("domestic:v1", out var domestic)) continue; // never had a system plan of its own channels
            Assert.Equal("0", domestic[1]);
            var enabled = (await EnabledAsync(cs, site)).Select(line => line.Split(':')[0]).ToHashSet();
            var lead = main.Contains($"{site}|1") || !main.Contains($"{site}|0") && await LeadOnAsync(cs, plans, site);
            if (enabled.Contains("app_collector") || !left.ContainsKey("v1")) Assert.Contains("app:v1", left.Keys);
            if (enabled.Contains("web_collector")) Assert.Contains("web:v1", left.Keys);
            foreach (var name in new[] { "app:v1", "web:v1" }.Where(left.ContainsKey)) Assert.Equal((name, lead ? "1" : "0"), (name, left[name][1]));
        }

        // Converted again: the same platforms, scopes, defaults and the very same plan rows.
        await ConfirmAllAsync(cs);
        await RunFileAsync(cs, Migration);
        Assert.Equal(rows, await Sorted(PlatformRows));
        Assert.Equal(scopes, await Sorted(Scopes));
        Assert.Equal(cells, await Sorted(Cells));
        var again = await Sorted(DomesticRows);
        Assert.Subset(again.ToHashSet(), plans.ToHashSet());
    });

    private static async Task<bool> LeadOnAsync(string cs, string[] plans, Guid site)
    {
        var id = await RowAsync(cs, "SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @name;", ("@site", site.ToString()), ("@name", DomesticPlan));
        return Assert.Single(plans, line => line.StartsWith(id, StringComparison.Ordinal)).Split('|')[1] == "1";
    }

    // Both scripts are one transaction: a failure at any later step leaves nothing behind, and a run beside another one changes nothing twice.
    [AppChannelMySqlFact]
    public Task AFailureLateInTheRollbackAndTwoRunsAtOnceLeaveOneResult() => PreparedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await ScopeAsync(cs, tenant, site, prompt, Key("app", "doubao"));
        await TargetAsync(cs, tenant, site, "app", "doubao");
        await PlanAsync(cs, tenant, site, AppPlan);
        await CellAsync(cs, tenant, AppChannelDefinition.Provider, "doubao");

        async Task<string> Run(string relative)
        {
            try { await RunBodyAsync(cs, relative); return "ok"; }
            catch (MySqlException exception) when (exception.ErrorCode is MySqlErrorCode.LockDeadlock or MySqlErrorCode.LockWaitTimeout) { return "retry"; }
        }
        // First run ever: there is no state row to queue on, so one of the two may be told to try again.
        Assert.Contains("ok", await Task.WhenAll(Run(Migration), Run(Migration)));
        Assert.Equal(["doubao:1:daily:2026-06-20"], await PlatformsAsync(cs, site));
        Assert.Equal(["app:v1|0|12:01|Asia/Shanghai|-", "domestic:v1|1|12:01|Asia/Shanghai|2099-01-01 04:01"], await PlansAsync(cs, site));
        Assert.Equal("2", await RowAsync(cs, "SELECT target_config_version FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));

        // The version column is at its end, so step 3 of the rollback fails after the targets were already written.
        await ExecAsync(cs, "UPDATE tenant_monitoring_defaults SET config_version = 4294967295 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
        var before = await DumpAsync(cs);
        Assert.Contains("Out of range", await RefusedAsync(cs, Rollback), StringComparison.Ordinal);
        Assert.Equal(before, await DumpAsync(cs));
        await ExecAsync(cs, "UPDATE tenant_monitoring_defaults SET config_version = 3 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
        Assert.Contains("ok", await Task.WhenAll(Run(Rollback), Run(Rollback)));
        Assert.Equal(["app_collector:doubao"], await EnabledAsync(cs, site));
        Assert.Equal("3", await RowAsync(cs, "SELECT target_config_version FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        Assert.Equal(["app:v1|1|12:01|Asia/Shanghai|2099-01-01 04:01", "domestic:v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, site));
    });

    // The script under a procedure name of its own, so that two runs only meet on the data.
    private static async Task RunBodyAsync(string cs, string relative)
    {
        var text = await File.ReadAllTextAsync(PathOf(relative));
        var name = $"conversion_test_{Guid.NewGuid():N}";
        var start = text.IndexOf("CREATE PROCEDURE ", StringComparison.Ordinal);
        var create = text[start..text.IndexOf("\nEND//", StringComparison.Ordinal)] + "\nEND";
        create = "CREATE PROCEDURE " + name + create[create.IndexOf('(', StringComparison.Ordinal)..];
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        try
        {
            await using (var body = new MySqlCommand(create, connection)) await body.ExecuteNonQueryAsync();
            await using var call = new MySqlCommand(string.Create(CultureInfo.InvariantCulture, $"CALL {name}();"), connection);
            await call.ExecuteNonQueryAsync();
        }
        finally
        {
            await using var drop = new MySqlCommand($"DROP PROCEDURE IF EXISTS {name};", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
