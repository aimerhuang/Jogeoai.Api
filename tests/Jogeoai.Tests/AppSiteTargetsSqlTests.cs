using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–049、库名含 _test）上各用例共用的夹具：每个用例只用自己新建的租户，结束时删除该租户的全部行，
/// 并核对整库每张表的行数与用例开始前相同。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。
/// 按渠道保存 App / 网页端目标的用例随功能删除：监控配置只有平台级入口（12-23-domestic-channel-unify PRD 3.1、design §9.3 / §9.5），
/// 对应行为见 PlatformConfigTests 与 PlatformConfigSqlTests。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class AppSiteTargetsSqlTests
{
    private const string Zone = "Asia/Shanghai";
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly SiteTargetWrite Gemini = new("cloro", "gemini", "scraped", "US", "en-US");
    private static readonly string ChatGptKey = CollectionIdentity.TargetKey("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly string GeminiKey = CollectionIdentity.TargetKey("cloro", "gemini", "scraped", "US", "en-US");
    private static readonly string WebKey = CollectionIdentity.TargetKey("domestic_collector", "doubao", "consumer_web", "CN", "zh-CN");

    private static SiteTargetWrite App(string engine, bool enabled = true, MonitoringFrequency frequency = MonitoringFrequency.Weekly)
        => new("app_collector", engine, "app", "CN", "zh-CN", enabled, null, frequency);

    private static readonly SiteTargetWrite[] AvailableApps =
        AppChannelDefinition.Engines.Where(engine => engine != "ernie").Select(engine => App(engine)).ToArray();

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(AppChannelMySqlFactAttribute.ConnectionVariable)!;
        var name = new MySqlConnectionStringBuilder(connectionString).Database;
        Assert.Contains("_test", name, StringComparison.Ordinal);
        Assert.NotEqual("jogeoai", name);
        return TestCollectionChannels.WithApiOpen(connectionString);
    }

    private static DateOnly Today() => ManagementStore.BrandLocalDate(Zone, DateTimeOffset.UtcNow);

    // The App channel is closed unless the tenant is listed in Collector:AppTenantIds: the cases open their own tenants.
    internal static IOptions<AppChannelOptions> OpenFor(params Guid[] tenants)
        => Options.Create(new AppChannelOptions { AppTenantIds = tenants.Select(tenant => tenant.ToString()).ToArray() });

    internal static ManagementStore OpenStore(MySqlDatabase database, params Guid[] tenants) => new(database, appChannel: OpenFor(tenants));

    private static ManagementStore OpenStore(string cs, params Guid[] tenants) => OpenStore(new MySqlDatabase(cs), tenants);

    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    // Runs a case on tenants it creates itself, removes every row of those tenants and then checks that no table gained or lost a row.
    internal static async Task IsolatedAsync(Func<string, Func<Task<Guid>>, Task> body)
    {
        var cs = ConnectionString();
        var before = await RowCountsAsync(cs);
        var tenants = new List<Guid>();
        try
        {
            await body(cs, async () =>
            {
                var tenant = await SeedTenantAsync(cs);
                tenants.Add(tenant);
                return tenant;
            });
        }
        finally
        {
            foreach (var tenant in tenants) await DeleteTenantAsync(cs, tenant);
        }
        Assert.Equal(before, await RowCountsAsync(cs));
    }

    private static async Task<SortedDictionary<string, long>> RowCountsAsync(string cs)
    {
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in await RowsAsync(cs, """
            SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE' ORDER BY table_name;
            """))
            counts[table[0]!] = long.Parse((await RowsAsync(cs, $"SELECT COUNT(*) FROM `{table[0]}`;"))[0][0]!, System.Globalization.CultureInfo.InvariantCulture);
        return counts;
    }

    internal static Task SwitchAnswerModeControlAsync(string cs, bool on, params string[] platforms)
        => ExecAsync(cs, $"UPDATE collector_app_platform_states SET answer_mode_control = {(on ? 1 : 0)} WHERE platform_code IN ({string.Join(", ", platforms.Select(platform => $"'{platform}'"))});");

    internal static Task ResetAnswerModeControlAsync(string cs)
        => ExecAsync(cs, "UPDATE collector_app_platform_states SET answer_mode_control = 0 WHERE answer_mode_control <> 0;");

    // Deletes everything that belongs to one test tenant: every table that carries one of the owner columns below, by the ids
    // collected up front. Foreign-key checks are off for this session only, so the order of the tables does not matter.
    internal static async Task DeleteTenantAsync(string cs, Guid tenant)
    {
        async Task<string[]> Ids(string sql) => (await RowsAsync(cs, sql, ("@tenant", tenant.ToString()))).Select(row => row[0]!).ToArray();
        var owners = new (string Column, string[] Ids)[]
        {
            ("tenant_id", [tenant.ToString()]),
            ("site_id", await Ids("SELECT BIN_TO_UUID(id) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant);")),
            ("run_id", await Ids("SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);")),
            ("schedule_id", await Ids("SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE tenant_id = UUID_TO_BIN(@tenant);")),
            ("check_id", await Ids("SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);")),
            ("prompt_id", await Ids("SELECT BIN_TO_UUID(p.id) FROM prompts p JOIN sites s ON s.id = p.site_id WHERE s.tenant_id = UUID_TO_BIN(@tenant);")),
        };
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using (var off = new MySqlCommand("SET SESSION foreign_key_checks = 0;", connection)) await off.ExecuteNonQueryAsync();
        foreach (var (column, ids) in owners.Where(owner => owner.Ids.Length > 0))
        {
            var tables = new List<string>();
            await using (var find = new MySqlCommand("""
                SELECT c.table_name FROM information_schema.columns c
                JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
                WHERE c.table_schema = DATABASE() AND c.column_name = @column AND c.data_type = 'binary' AND t.table_type = 'BASE TABLE';
                """, connection))
            {
                find.Parameters.AddWithValue("@column", column);
                await using var reader = await find.ExecuteReaderAsync();
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            }
            var list = string.Join(",", ids.Select(id => $"UUID_TO_BIN('{Guid.Parse(id)}')"));
            foreach (var table in tables)
            {
                await using var delete = new MySqlCommand($"DELETE FROM `{table}` WHERE `{column}` IN ({list});", connection);
                await delete.ExecuteNonQueryAsync();
            }
        }
        await using var last = new MySqlCommand("DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant); SET SESSION foreign_key_checks = 1;", connection);
        last.Parameters.AddWithValue("@tenant", tenant.ToString());
        await last.ExecuteNonQueryAsync();
    }

    private sealed record TargetRow(string Provider, string Engine, string Capture, string Country, string Locale, bool Enabled, string? Mode,
        string Frequency, string? Anchor, bool Activated, string UpdatedAt);

    private static async Task<Dictionary<string, TargetRow>> TargetRowsAsync(string cs, Guid site)
        => (await RowsAsync(cs, """
                SELECT target_key, provider, engine, capture_mode, country, locale, enabled, answer_mode, frequency,
                       DATE_FORMAT(frequency_anchor, '%Y-%m-%d'), monitoring_enabled_at IS NOT NULL, DATE_FORMAT(updated_at, '%Y-%m-%d %H:%i:%s.%f')
                FROM site_targets WHERE site_id = UUID_TO_BIN(@site);
                """, ("@site", site.ToString())))
            .ToDictionary(r => r[0]!, r => new TargetRow(r[1]!, r[2]!, r[3]!, r[4]!, r[5]!, r[6] is "1" or "True", r[7], r[8]!, r[9], r[10] is "1" or "True", r[11]!));

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

}
