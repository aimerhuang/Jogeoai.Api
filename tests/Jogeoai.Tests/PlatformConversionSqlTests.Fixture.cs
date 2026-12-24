using System.Text;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

public sealed partial class PlatformConversionSqlTests
{
    private const string Migration = "db/migrations/094_domestic_platform_conversion.sql";
    private const string Rollback = "db/migrations/rollback/094_domestic_platform_conversion_rollback.sql";
    private const string Preview = "scripts/domestic-platform-conversion-preview.sql";
    private const string Main = PromptMonitoringIdentity.ScheduleName;
    private const string AppPlan = PromptMonitoringIdentity.AppScheduleName;
    private const string WebPlan = PromptMonitoringIdentity.WebScheduleName;
    private const string DomesticPlan = PromptMonitoringIdentity.DomesticScheduleName;
    private const string Node = "platform-conversion-test";

    // The state of a deployment before 「网页采集」 is opened (PRD 8.4): App on, the other two off, an enabled account per platform and channel.
    // The conversion works on the whole database, so the case refuses to start on one that holds configuration of its own.
    private static Task PreparedAsync(Func<string, Func<Task<Guid>>, Task> body) => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        Assert.Empty(await RowsAsync(cs, """
            SELECT 1 FROM platform_conversion_state UNION ALL SELECT 1 FROM site_targets UNION ALL SELECT 1 FROM collection_schedules
            UNION ALL SELECT 1 FROM tenant_monitoring_default_cells UNION ALL SELECT 1 FROM collector_app_bindings LIMIT 1;
            """));
        var switches = await RowsAsync(cs, "SELECT channel, enabled + 0 FROM collection_channel_switches;");
        var entries = await RowsAsync(cs, "SELECT BIN_TO_UUID(id), enabled + 0 FROM collector_platform_entries;");
        try
        {
            await ExecAsync(cs, """
                INSERT INTO collector_app_nodes (node_id, token_hash, status, created_at, updated_at)
                  VALUES (@node, REPEAT('c', 64), 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, channel, account_label, app_package, status, approved_at, created_at, updated_at)
                SELECT UUID_TO_BIN(UUID()), @node, CONCAT('device-', ch.channel), p.code, ch.channel, 'a', 'pkg', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM collector_platforms p CROSS JOIN (SELECT 'app' AS channel UNION ALL SELECT 'web') ch;
                """, ("@node", Node));
            await SwitchAsync(cs, api: false, app: true, web: false);
            await body(cs, seedTenant);
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM platform_conversion_state;
                DELETE FROM platform_conversion_confirmations;
                DELETE FROM collector_app_bindings WHERE node_id = @node;
                DELETE FROM collector_app_nodes WHERE node_id = @node;
                DELETE FROM collector_web_platform_states;
                DELETE FROM platform_collection_routes WHERE version > 1;
                UPDATE collector_app_platform_states SET paused_at = NULL, pause_reason = NULL;
                """, ("@node", Node));
            foreach (var row in switches)
                await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = @enabled WHERE channel = @channel;", ("@enabled", row[1] == "1"), ("@channel", row[0]));
            foreach (var row in entries)
                await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = @enabled WHERE id = UUID_TO_BIN(@id);", ("@enabled", row[1] == "1"), ("@id", row[0]));
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        }
    });

    private static async Task SwitchAsync(string cs, bool api, bool app, bool web)
    {
        await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = CASE channel WHEN 'api' THEN @api WHEN 'app' THEN @app WHEN 'web' THEN @web ELSE enabled END;",
            ("@api", api), ("@app", app), ("@web", web));
        ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
    }

    private static Task<Guid> BrandAsync(string cs, Guid tenant, string name = "品牌")
        => SeedBrandAsync(cs, tenant, name, follows: false, locale: "zh-CN", created: "2026-06-20");

    // The target key of a channel: app, web, api, old (the retired desktop web collector) or cloro.
    private static string Key(string channel, string engine, string? mode = null) => channel switch
    {
        "app" => CollectionIdentity.AppTargetKey(engine),
        "web" => CollectionIdentity.WebTargetKey(engine),
        "platform" => CollectionIdentity.PlatformTargetKey(engine),
        "old" => CollectionIdentity.TargetKey("domestic_collector", engine, "consumer_web", "CN", "zh-CN"),
        "cloro" => CollectionIdentity.TargetKey("cloro", engine, "scraped", "US", "en-US"),
        _ => CollectionIdentity.TargetKey(Provider(channel, engine), engine, "api", "CN", "zh-CN", mode),
    };

    private static string Provider(string channel, string engine) => channel switch
    {
        "app" => AppChannelDefinition.Provider,
        "web" => WebChannelDefinition.Provider,
        "old" => "domestic_collector",
        "cloro" => "cloro",
        _ => AnswerProviderDefinition.All.Single(definition => definition.Provider != "cloro" && definition.SupportsEngine(engine)).Provider,
    };

    private static Task TargetAsync(string cs, Guid tenant, Guid site, string channel, string engine, bool enabled = true, string frequency = "daily",
        string? anchor = "2026-06-20", string? mode = null) => ExecAsync(cs, """
        INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, monitoring_enabled_at, answer_mode,
                                  frequency, frequency_anchor, created_at, updated_at)
        VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @provider, @engine, @capture, @country, @locale, @key, @enabled, '2026-06-21 01:02:03', @mode,
                @frequency, @anchor, '2026-06-20', '2026-06-20');
        """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@provider", Provider(channel, engine)), ("@engine", engine),
        ("@capture", channel switch { "app" => "app", "web" or "old" => "consumer_web", "cloro" => "scraped", _ => "api" }), ("@country", channel == "cloro" ? "US" : "CN"),
        ("@locale", channel == "cloro" ? "en-US" : "zh-CN"), ("@key", Key(channel, engine, channel == "api" ? mode : null)), ("@enabled", enabled), ("@mode", mode),
        ("@frequency", frequency), ("@anchor", anchor));

    private static async Task<Guid> PlanAsync(string cs, Guid tenant, Guid site, string name, bool enabled = true, string? next = "2099-01-01 04:01:00",
        string selection = """{"promptIds":[],"targets":[],"sampleCount":1}""", string zone = "Asia/Shanghai", string time = "12:01")
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, local_time, time_zone, selection_snapshot, enabled, version, next_slot_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', @time, @zone, @selection, @enabled, 5, @next, '2026-06-20', '2026-06-20');
            """, ("@id", id.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", name), ("@enabled", enabled), ("@next", enabled ? next : null),
            ("@selection", selection), ("@zone", zone), ("@time", time));
        return id;
    }

    private static async Task<Guid> SlotAsync(string cs, Guid plan, string key)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, status, created_at)
            SELECT UUID_TO_BIN(@id), id, @key, selection_snapshot, 'pending', UTC_TIMESTAMP(6) FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@id", id.ToString()), ("@plan", plan.ToString()), ("@key", key));
        return id;
    }

    private static Task CellAsync(string cs, Guid tenant, string provider, string engine, string frequency = "daily", string mode = "", string device = "") => ExecAsync(cs, """
        INSERT IGNORE INTO tenant_monitoring_defaults (tenant_id, config_version, created_at, updated_at) VALUES (UUID_TO_BIN(@tenant), 3, '2026-06-20', '2026-06-20');
        INSERT INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency, device) VALUES (UUID_TO_BIN(@tenant), @provider, @engine, @mode, @frequency, @device);
        """, ("@tenant", tenant.ToString()), ("@provider", provider), ("@engine", engine), ("@mode", mode), ("@frequency", frequency), ("@device", device));

    private static async Task<string[]> LinesAsync(string cs, string sql, params (string, object?)[] args) => (await RowsAsync(cs, sql, args)).Select(row => row[0]!).ToArray();

    // platform:enabled:frequency:anchor of the brand's platform rows.
    private static Task<string[]> PlatformsAsync(string cs, Guid site) => LinesAsync(cs, """
        SELECT CONCAT_WS(':', engine, enabled, frequency, COALESCE(frequency_anchor, '-')) FROM site_targets
        WHERE site_id = UUID_TO_BIN(@site) AND provider = 'domestic_platform' ORDER BY engine;
        """, ("@site", site.ToString()));

    // provider:engine of the brand's other enabled rows.
    private static Task<string[]> EnabledAsync(string cs, Guid site) => LinesAsync(cs, """
        SELECT CONCAT_WS(':', provider, engine) FROM site_targets
        WHERE site_id = UUID_TO_BIN(@site) AND provider <> 'domestic_platform' AND enabled ORDER BY provider, engine;
        """, ("@site", site.ToString()));

    private static async Task<string[]> ScopeOfAsync(string cs, Guid prompt)
        => (await LinesAsync(cs, "SELECT target_key FROM prompt_target_scopes WHERE prompt_id = UUID_TO_BIN(@prompt);", ("@prompt", prompt.ToString()))).Order(StringComparer.Ordinal).ToArray();

    private static string[] Keys(params string[] keys) => keys.Order(StringComparer.Ordinal).ToArray();

    // name:enabled:time:zone:next of the brand's plans.
    private static Task<string[]> PlansAsync(string cs, Guid site) => LinesAsync(cs, """
        SELECT CONCAT_WS('|', REPLACE(name, 'jogeoai:auto-prompt-monitoring:', ''), enabled, TIME_FORMAT(local_time, '%H:%i'), time_zone, COALESCE(DATE_FORMAT(next_slot_at, '%Y-%m-%d %H:%i'), '-'))
        FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY name;
        """, ("@site", site.ToString()));

    // Everything the conversion may write, plus the history it must not touch.
    private static async Task<string> DumpAsync(string cs, bool withState = true)
    {
        var dump = new StringBuilder();
        foreach (var table in new[]
        {
            "site_targets", "prompt_target_scopes", "tenant_monitoring_default_cells", "tenant_monitoring_defaults", "site_brand_settings", "collection_schedules", "schedule_slots", "prompts",
            "collector_tasks", "visibility_checks", "credit_ledger", "platform_conversion_targets", "platform_conversion_prompt_scopes", "platform_conversion_team_cells",
            "platform_conversion_schedules", "platform_conversion_confirmations", "platform_conversion_state",
        })
        {
            if (!withState && table == "platform_conversion_state") continue;
            var columns = await LinesAsync(cs, "SELECT CONCAT('`', column_name, '`') FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = @table ORDER BY ordinal_position;", ("@table", table));
            var rows = await LinesAsync(cs, $"SELECT SHA2(CONCAT_WS('|', {string.Join(", ", columns.Select(c => $"COALESCE({c}, '~')"))}), 256) FROM `{table}`;");
            dump.Append(table).Append('=').AppendJoin(',', rows.Order(StringComparer.Ordinal)).AppendLine();
        }
        return dump.ToString();
    }

    private static string PathOf(string relative) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", relative));

    // One row of the pre-release list.
    private sealed record Item(IReadOnlyDictionary<string, string> Cells)
    {
        internal string this[string column] => Cells[column];
        internal bool NeedsConfirmation => Cells["类别"].Length > 0;
    }

    private static async Task<List<Item>> PreviewAsync(string cs)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(await File.ReadAllTextAsync(PathOf(Preview)), connection);
        await using var reader = await command.ExecuteReaderAsync();
        var items = new List<Item>();
        do
            while (await reader.ReadAsync())
                items.Add(new(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName,
                    i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!)));
        while (await reader.NextResultAsync());
        return items;
    }

    private static async Task<Item> ItemAsync(string cs, Guid id, string platform = "")
        => Assert.Single(await PreviewAsync(cs), item => item["对象标识"] == id.ToString() && item["平台代码"] == platform);

    // Runs the statement the list prints, with the user's decision filled in.
    private static Task ConfirmAsync(string cs, Item item, string decision)
        => ExecAsync(cs, item["确认语句"].Replace("<填决定>", decision, StringComparison.Ordinal));

    // Confirms every item that needs it: enable where the list allows it.
    private static async Task ConfirmAllAsync(string cs)
    {
        foreach (var item in (await PreviewAsync(cs)).Where(item => item.NeedsConfirmation)) await ConfirmAsync(cs, item, "enable");
    }

    private static async Task<string> RefusedAsync(string cs, string relative = Migration)
        => (await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, relative))).Message;

    // Statement by statement like the mysql client (DELIMITER); a failure removes the helper procedure the script leaves behind.
    private static async Task RunFileAsync(string cs, string relative)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        try
        {
            var (delimiter, statement) = (";", new StringBuilder());
            foreach (var raw in await File.ReadAllLinesAsync(PathOf(relative)))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) continue;
                if (line.StartsWith("DELIMITER ", StringComparison.Ordinal)) { delimiter = line[10..].Trim(); continue; }
                statement.AppendLine(line);
                if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
                await using var command = new MySqlCommand(statement.ToString().TrimEnd()[..^delimiter.Length], connection);
                await command.ExecuteNonQueryAsync();
                statement.Clear();
            }
            Assert.Equal(0, statement.Length);
        }
        finally
        {
            await using var drop = new MySqlCommand("""
                DROP PROCEDURE IF EXISTS jogeoai_094_domestic_platform_conversion; DROP PROCEDURE IF EXISTS jogeoai_094_domestic_platform_conversion_rollback;
                """, connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
