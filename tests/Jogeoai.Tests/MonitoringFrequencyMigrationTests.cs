using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>055（every_three_days）只放宽两个频率 CHECK、可重放、不写数据；回滚在存在 every_three_days 时拒绝。只读 SQL 文本，不连接数据库。</summary>
public sealed class MonitoringFrequencyMigrationTests
{
    internal const string Migration = "055_monitoring_every_three_days.sql";
    internal const string Rollback = "rollback/055_monitoring_every_three_days_rollback.sql";
    internal const string FiveValues = "CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'))";
    internal const string FourValues = "CHECK (frequency IN ('twice_daily','daily','every_other_day','weekly'))";

    internal static string Path(string relative)
    {
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return path;
    }

    private static string Code(string sql) => Regex.Replace(sql, @"--[^\r\n]*", "");

    // Comment-free SQL with every whitespace run collapsed to one space.
    private static string Flat(string sql) => Regex.Replace(Code(sql), @"\s+", " ");

    [Fact]
    public void Migration055WidensBothFrequencyChecksAtomicallyAndReplaySafely()
    {
        var sql = File.ReadAllText(Path(Migration));
        var code = Flat(sql);
        // Both constraints, each replaced by one ALTER (DROP CHECK + ADD CONSTRAINT), or only added when missing.
        foreach (var (table, constraint) in new[] { ("site_targets", "ck_site_targets_frequency"), ("tenant_monitoring_default_cells", "ck_tmdc_frequency") })
        {
            Assert.Contains($"ALTER TABLE {table} DROP CHECK {constraint}, ADD CONSTRAINT {constraint} {FiveValues};", code, StringComparison.Ordinal);
            Assert.Contains($"ALTER TABLE {table} ADD CONSTRAINT {constraint} {FiveValues};", code, StringComparison.Ordinal);
            Assert.Contains($"constraint_name = '{constraint}' AND check_clause LIKE '%every\\_three\\_days%'", code, StringComparison.Ordinal);
        }
        // The value list is exactly the storage strings of MonitoringFrequencyRules.All.
        foreach (var frequency in MonitoringFrequencyRules.All)
            Assert.Contains($"'{MonitoringFrequencyRules.ToStorage(frequency)}'", FiveValues, StringComparison.Ordinal);
        Assert.Equal(MonitoringFrequencyRules.All.Count, Regex.Matches(FiveValues, "'").Count / 2);
        Assert.Contains("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '055 requires a selected database and migrations 047 and 048'", code, StringComparison.Ordinal);
        Assert.Contains("CALL jogeoai_055_monitoring_every_three_days();", code, StringComparison.Ordinal);
        Assert.Contains("DROP PROCEDURE jogeoai_055_monitoring_every_three_days;", code, StringComparison.Ordinal);
        // Header: deploy order and the 503 code of the runtime probe.
        Assert.Contains("先执行本迁移 → 再同时发布 API 与 Worker", sql, StringComparison.Ordinal);
        Assert.Contains(FrequencySchema.NotMigratedCode, sql, StringComparison.Ordinal);
        Assert.Contains("--default-character-set=utf8mb4", sql, StringComparison.Ordinal);
        // No data is written.
        foreach (var forbidden in new[] { "UPDATE ", "DELETE ", "INSERT ", "DROP TABLE", "DROP COLUMN", "ENUM(" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rollback055RefusesEveryThreeDaysRowsBeforeRestoringFourValues()
    {
        var code = Flat(File.ReadAllText(Path(Rollback)));
        var refuseTargets = code.IndexOf("SELECT 1 FROM site_targets WHERE frequency = 'every_three_days'", StringComparison.Ordinal);
        var refuseCells = code.IndexOf("SELECT 1 FROM tenant_monitoring_default_cells WHERE frequency = 'every_three_days'", StringComparison.Ordinal);
        var firstAlter = code.IndexOf("ALTER TABLE", StringComparison.Ordinal);
        Assert.True(refuseTargets > 0 && refuseCells > refuseTargets && firstAlter > refuseCells, "拒绝条件须先于任何 ALTER");
        Assert.Contains("055 rollback refused: site targets with every_three_days frequency exist", code, StringComparison.Ordinal);
        Assert.Contains("055 rollback refused: team default cells with every_three_days frequency exist", code, StringComparison.Ordinal);
        Assert.Contains($"ALTER TABLE site_targets DROP CHECK ck_site_targets_frequency, ADD CONSTRAINT ck_site_targets_frequency {FourValues};",
            code, StringComparison.Ordinal);
        Assert.Contains($"ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_frequency, ADD CONSTRAINT ck_tmdc_frequency {FourValues};",
            code, StringComparison.Ordinal);
        // The restored list is the 047 / 048 literal.
        Assert.Contains(FourValues, File.ReadAllText(Path("048_team_monitoring_defaults.sql")), StringComparison.Ordinal);
        foreach (var forbidden in new[] { "UPDATE ", "DELETE ", "INSERT ", "DROP TABLE", "DROP COLUMN" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 055 在 App 渠道隔离库（JOGEOAI_APP_CHANNEL_TEST_CONNECTION，库名含 _test，已执行 001–055）上真实执行：可重放、回滚后结构探测为未迁移、
/// 未迁移时 every_three_days 的保存返回 503 而其他保存照常、存在 every_three_days 的行时回滚拒绝且结构不变。用例结束时库保持「055 已执行」。
/// 与其他 App 用例同一个不并行的集合（会执行 DDL）。503 的断言依赖本进程尚未缓存该库的「已迁移」结论：同一个库上不应有其他用例
/// 写入 every_three_days（every_three_days 的存储用例在回答模式隔离库上，见 AnswerModeSqlTests）。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class MonitoringFrequencyMigrationSqlTests
{
    private const string Zone = "Asia/Shanghai";
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");

    [AppChannelMySqlFact]
    public Task Migration055AppliesReplaysAndItsRollbackRefusesEveryThreeDaysRows() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        try
        {
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration);
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration);
            Assert.True(await ProbeAsync(cs));
            var migrated = await ClausesAsync(cs);
            Assert.All(migrated, clause => Assert.Contains("every_three_days", clause, StringComparison.Ordinal));
            Assert.Empty(await RowsAsync(cs, """
                SELECT 1 FROM site_targets WHERE frequency = 'every_three_days'
                UNION ALL SELECT 1 FROM tenant_monitoring_default_cells WHERE frequency = 'every_three_days';
                """));

            // Rollback without every_three_days rows: four values again; a replay of the rollback changes nothing.
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback);
            Assert.False(await ProbeAsync(cs));
            var rolledBack = await ClausesAsync(cs);
            Assert.Equal(2, rolledBack.Count);
            Assert.All(rolledBack, clause => Assert.DoesNotContain("every_three_days", clause, StringComparison.Ordinal));
            Assert.All(rolledBack, clause => Assert.Contains("every_other_day", clause, StringComparison.Ordinal));
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback);
            Assert.Equal(rolledBack, await ClausesAsync(cs));

            // Not migrated: every_three_days saves are 503 before anything is written; other saves work as before.
            var tenant = await seedTenant();
            var site = await SeedBrandAsync(cs, tenant, "频率", follows: false, locale: "zh-CN", created: "2026-04-10");
            var store = new ManagementStore(new MySqlDatabase(cs));
            var view = await store.GetSiteTargetsAsync(tenant, site);
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutSiteTargetsAsync(tenant, site,
                new SiteTargetsWrite(view.ConfigVersion, [ChatGpt with { Frequency = MonitoringFrequency.EveryThreeDays }], SiteTargetsScope.Monitoring)));
            Assert.Equal((FrequencySchema.NotMigratedCode, 503), (refused.Code, refused.StatusCode));
            refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(),
                new TeamMonitoringConfigWrite(0, [new("cloro", "chatgpt", null, MonitoringFrequency.EveryThreeDays)])));
            Assert.Equal((FrequencySchema.NotMigratedCode, 503), (refused.Code, refused.StatusCode));
            Assert.Equal(view.ConfigVersion, (await store.GetSiteTargetsAsync(tenant, site)).ConfigVersion);
            Assert.Equal(0u, (await store.GetTeamMonitoringConfigAsync(tenant)).ConfigVersion);
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion,
                [ChatGpt with { Frequency = MonitoringFrequency.Weekly }], SiteTargetsScope.Monitoring));
            Assert.Equal(MonitoringFrequency.Weekly, Assert.Single(view.Items).Frequency);
            Assert.Equal(1u, (await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(),
                new TeamMonitoringConfigWrite(0, [new("cloro", "gemini", null, MonitoringFrequency.EveryOtherDay)]))).ConfigVersion);
            // The database itself refuses the value (CHECK violation 3819).
            var check = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "UPDATE site_targets SET frequency = 'every_three_days' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
            Assert.Equal(3819, check.Number);

            // Migrated again: the same saves succeed (anchor moves for weekly → every_three_days).
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration);
            Assert.True(await ProbeAsync(cs));
            Assert.Equal(migrated, await ClausesAsync(cs));
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion,
                [ChatGpt with { Frequency = MonitoringFrequency.EveryThreeDays }], SiteTargetsScope.Monitoring));
            var item = Assert.Single(view.Items);
            Assert.Equal((MonitoringFrequency.EveryThreeDays, ManagementStore.BrandLocalDate(Zone, DateTimeOffset.UtcNow)), (item.Frequency, item.FrequencyAnchor!.Value));

            // Rollback refused while a site target uses it; nothing changes.
            var error = await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback));
            Assert.Contains("055 rollback refused: site targets with every_three_days frequency exist", error.Message, StringComparison.Ordinal);
            Assert.Equal(migrated, await ClausesAsync(cs));

            // … and while a team default cell uses it.
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion, [ChatGpt], SiteTargetsScope.Monitoring));
            await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(),
                new TeamMonitoringConfigWrite(1, [new("cloro", "gemini", null, MonitoringFrequency.EveryThreeDays)]));
            error = await Assert.ThrowsAsync<MySqlException>(() => RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback));
            Assert.Contains("055 rollback refused: team default cells with every_three_days frequency exist", error.Message, StringComparison.Ordinal);
            Assert.Equal(migrated, await ClausesAsync(cs));
        }
        finally
        {
            // Leave the database migrated for every other case (replayable).
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration);
        }
    });

    private static async Task<bool> ProbeAsync(string cs)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        return await FrequencySchema.ProbeAsync(connection, null, CancellationToken.None);
    }

    private static async Task<List<string>> ClausesAsync(string cs)
        => (await RowsAsync(cs, """
                SELECT CONCAT(constraint_name, '=', check_clause) FROM information_schema.check_constraints
                WHERE constraint_schema = DATABASE() AND constraint_name IN ('ck_site_targets_frequency', 'ck_tmdc_frequency')
                ORDER BY constraint_name;
                """)).Select(row => row[0]!).ToList();

    /// <summary>按 mysql 客户端的方式逐条执行迁移文件（识别 DELIMITER）；被拒绝时清掉脚本留下的辅助存储过程。</summary>
    private static async Task RunFileAsync(string cs, string relative)
    {
        var lines = await File.ReadAllLinesAsync(MonitoringFrequencyMigrationTests.Path(relative));
        try
        {
            await using var connection = new MySqlConnection(cs);
            await connection.OpenAsync();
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
            foreach (var routine in await RowsAsync(cs, """
                SELECT routine_name FROM information_schema.routines
                WHERE routine_schema = DATABASE() AND routine_name LIKE 'jogeoai\_055\_%';
                """))
                await ExecAsync(cs, $"DROP PROCEDURE IF EXISTS `{routine[0]}`;");
        }
    }
}
