using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 055（every_three_days）只放宽两个频率 CHECK、可重放、不写数据；回滚在存在 every_three_days 时拒绝。
/// 088（单轮、三档频率）改写旧频率、停用两个退役计划、把两个 CHECK 收为三值；回滚只放宽回五值。只读 SQL 文本，不连接数据库。
/// </summary>
public sealed class MonitoringFrequencyMigrationTests
{
    internal const string Migration = "055_monitoring_every_three_days.sql";
    internal const string Rollback = "rollback/055_monitoring_every_three_days_rollback.sql";
    internal const string Migration088 = "088_monitoring_single_round_frequency.sql";
    internal const string Rollback088 = "rollback/088_monitoring_single_round_frequency_rollback.sql";
    internal const string FiveValues = "CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'))";
    internal const string FourValues = "CHECK (frequency IN ('twice_daily','daily','every_other_day','weekly'))";
    internal const string ThreeValues = "CHECK (frequency IN ('daily','every_three_days','weekly'))";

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
        // The value list contains every current storage string of MonitoringFrequencyRules.All (plus the two retired by 088).
        foreach (var frequency in MonitoringFrequencyRules.All)
            Assert.Contains($"'{MonitoringFrequencyRules.ToStorage(frequency)}'", FiveValues, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Matches(FiveValues, "'").Count / 2);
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

    [Fact]
    public void Migration088RewritesRetiredFrequenciesDisablesRetiredPlansAndNarrowsBothChecks()
    {
        var sql = File.ReadAllText(Path(Migration088));
        var code = Flat(sql);
        // The narrowed list is exactly the storage strings of MonitoringFrequencyRules.All.
        Assert.Equal(MonitoringFrequencyRules.All.Count, Regex.Matches(ThreeValues, "'").Count / 2);
        foreach (var frequency in MonitoringFrequencyRules.All)
            Assert.Contains($"'{MonitoringFrequencyRules.ToStorage(frequency)}'", ThreeValues, StringComparison.Ordinal);
        // Precheck 055 before anything else.
        var precheck = code.IndexOf("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '088 requires migration 055", StringComparison.Ordinal);
        var firstUpdate = code.IndexOf("UPDATE ", StringComparison.Ordinal);
        var firstAlter = code.IndexOf("ALTER TABLE", StringComparison.Ordinal);
        Assert.True(precheck > 0 && firstUpdate > precheck && firstAlter > firstUpdate, "前置检查 → 改写数据 → 收紧 CHECK");
        foreach (var constraint in new[] { "ck_site_targets_frequency", "ck_tmdc_frequency" })
            Assert.Contains($"constraint_name = '{constraint}' AND check_clause LIKE '%every\\_three\\_days%'", code, StringComparison.Ordinal);
        // S5 rewrite on both tables, anchors untouched.
        Assert.Contains("UPDATE site_targets SET frequency = 'daily', updated_at = UTC_TIMESTAMP(6) WHERE frequency = 'twice_daily';", code, StringComparison.Ordinal);
        Assert.Contains("UPDATE site_targets SET frequency = 'every_three_days', updated_at = UTC_TIMESTAMP(6) WHERE frequency = 'every_other_day';", code, StringComparison.Ordinal);
        Assert.Contains("UPDATE tenant_monitoring_default_cells SET frequency = 'daily' WHERE frequency = 'twice_daily';", code, StringComparison.Ordinal);
        Assert.Contains("UPDATE tenant_monitoring_default_cells SET frequency = 'every_three_days' WHERE frequency = 'every_other_day';", code, StringComparison.Ordinal);
        Assert.DoesNotContain("frequency_anchor", code, StringComparison.Ordinal);
        Assert.DoesNotContain("monitoring_follows_default", code, StringComparison.Ordinal);
        // The two retired plans (the names of PromptMonitoringIdentity.RetiredScheduleNames), only enabled rows.
        Assert.Contains("UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL, version = version + 1, updated_at = UTC_TIMESTAMP(6) "
            + $"WHERE name IN ('{PromptMonitoringIdentity.NightScheduleName}', '{PromptMonitoringIdentity.AppEveningScheduleName}') AND enabled = TRUE;",
            code, StringComparison.Ordinal);
        // One ALTER per table (DROP CHECK + ADD CONSTRAINT), skipped once the clause no longer has twice_daily.
        foreach (var (table, constraint) in new[] { ("site_targets", "ck_site_targets_frequency"), ("tenant_monitoring_default_cells", "ck_tmdc_frequency") })
        {
            Assert.Contains($"ALTER TABLE {table} DROP CHECK {constraint}, ADD CONSTRAINT {constraint} {ThreeValues};", code, StringComparison.Ordinal);
            Assert.Contains($"constraint_name = '{constraint}' AND check_clause LIKE '%twice\\_daily%'", code, StringComparison.Ordinal);
        }
        Assert.Contains("CALL jogeoai_088_monitoring_single_round_frequency();", code, StringComparison.Ordinal);
        Assert.Contains("DROP PROCEDURE jogeoai_088_monitoring_single_round_frequency;", code, StringComparison.Ordinal);
        // Header: root, utf8mb4, release order and the read-only checks.
        Assert.Contains("须用 root", sql, StringComparison.Ordinal);
        Assert.Contains("--default-character-set=utf8mb4", sql, StringComparison.Ordinal);
        Assert.Contains("同时发布 API 与 Worker → 执行本迁移", sql, StringComparison.Ordinal);
        Assert.Contains("--   SELECT frequency, COUNT(*) AS targets", sql, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "DELETE ", "INSERT ", "DROP TABLE", "DROP COLUMN" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rollback088OnlyWidensBothChecksBackToFiveValues()
    {
        var code = Flat(File.ReadAllText(Path(Rollback088)));
        foreach (var (table, constraint) in new[] { ("site_targets", "ck_site_targets_frequency"), ("tenant_monitoring_default_cells", "ck_tmdc_frequency") })
        {
            Assert.Contains($"ALTER TABLE {table} DROP CHECK {constraint}, ADD CONSTRAINT {constraint} {FiveValues};", code, StringComparison.Ordinal);
            Assert.Contains($"constraint_name = '{constraint}' AND check_clause NOT LIKE '%twice\\_daily%'", code, StringComparison.Ordinal);
        }
        // The widened list is the 055 literal; no data is restored.
        Assert.Contains(FiveValues, Flat(File.ReadAllText(Path(Migration))), StringComparison.Ordinal);
        foreach (var forbidden in new[] { "UPDATE ", "DELETE ", "INSERT ", "DROP TABLE", "DROP COLUMN" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Migration087KeepsOnlyTheMainRoundTimeAndItsRollbackAcceptsTheEarlierThreeColumnTable()
    {
        var code = Flat(File.ReadAllText(Path("087_monitoring_round_times.sql")));
        Assert.Contains("main_local_time TIME NOT NULL, updated_at DATETIME(6) NOT NULL, updated_by BINARY(16) NULL,", code, StringComparison.Ordinal);
        Assert.Contains("CHECK (SECOND(main_local_time) = 0)", code, StringComparison.Ordinal);
        Assert.Contains("VALUES (1, '12:01:00', UTC_TIMESTAMP(6), NULL);", code, StringComparison.Ordinal);
        Assert.DoesNotContain("night_local_time", code, StringComparison.Ordinal);
        Assert.DoesNotContain("app_evening_local_time", code, StringComparison.Ordinal);
        var rollback = Flat(File.ReadAllText(Path("rollback/087_monitoring_round_times_rollback.sql")));
        Assert.Contains("main_local_time <> '12:01:00'", rollback, StringComparison.Ordinal);
        // The earlier columns are only read when they exist.
        var probe = rollback.IndexOf("column_name = 'night_local_time'", StringComparison.Ordinal);
        Assert.True(probe > 0 && rollback.IndexOf("night_local_time <> '00:05:00'", StringComparison.Ordinal) > probe);
        Assert.Contains("DROP TABLE monitoring_round_settings;", rollback, StringComparison.Ordinal);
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
            // The state right after 055 (088 narrows the same CHECKs; its rollback widens them back to the 055 list).
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback088);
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
                new TeamMonitoringConfigWrite(0, [new("cloro", "gemini", null, MonitoringFrequency.Daily)]))).ConfigVersion);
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
            // Leave the database migrated (055, then 088) for every other case (both replayable).
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration);
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
        }
    });

    // 088 on the App-channel isolated database (001–088 applied): rollback (five values) → legacy rows and enabled retired plans →
    // execute → replay → rollback → rollback replay → execute again. Ends with 088 applied.
    [AppChannelMySqlFact]
    public Task Migration088RewritesDisablesNarrowsReplaysAndRollsBack() => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        try
        {
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback088);
            var five = await ClausesAsync(cs);
            Assert.All(five, clause => Assert.Contains("twice_daily", clause, StringComparison.Ordinal));
            var tenant = await seedTenant();
            var site = await SeedBrandAsync(cs, tenant, "单轮", follows: false, locale: "zh-CN", created: "2026-04-11");
            var store = new ManagementStore(new MySqlDatabase(cs));
            var view = await store.GetSiteTargetsAsync(tenant, site);
            view = await store.PutSiteTargetsAsync(tenant, site, new SiteTargetsWrite(view.ConfigVersion,
                [ChatGpt, ChatGpt with { Engine = "gemini" }, ChatGpt with { Engine = "perplexity", Frequency = MonitoringFrequency.Weekly }],
                SiteTargetsScope.Monitoring));
            await store.PutTeamMonitoringConfigAsync(tenant, Guid.NewGuid(), new TeamMonitoringConfigWrite(0,
                [new("cloro", "chatgpt"), new("cloro", "gemini"), new("cloro", "perplexity", null, MonitoringFrequency.Weekly)]));
            await ExecAsync(cs, """
                UPDATE site_targets SET frequency = CASE engine WHEN 'chatgpt' THEN 'twice_daily' WHEN 'gemini' THEN 'every_other_day' ELSE frequency END,
                    frequency_anchor = '2026-01-02' WHERE site_id = UUID_TO_BIN(@site);
                UPDATE tenant_monitoring_default_cells SET frequency = CASE engine WHEN 'chatgpt' THEN 'twice_daily' WHEN 'gemini' THEN 'every_other_day' ELSE frequency END
                WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, ("@site", site.ToString()), ("@tenant", tenant.ToString()));
            var night = await InsertPlanAsync(cs, tenant, site, PromptMonitoringIdentity.NightScheduleName, "00:05", true);
            var evening = await InsertPlanAsync(cs, tenant, site, PromptMonitoringIdentity.AppEveningScheduleName, "21:11", true);
            var disabledNight = await InsertPlanAsync(cs, tenant, site, PromptMonitoringIdentity.NightScheduleName, "00:05", false);

            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
            var three = await ClausesAsync(cs);
            Assert.Equal(2, three.Count);
            Assert.All(three, clause => Assert.DoesNotContain("twice_daily", clause, StringComparison.Ordinal));
            Assert.All(three, clause => Assert.DoesNotContain("every_other_day", clause, StringComparison.Ordinal));
            Assert.All(three, clause => Assert.Contains("every_three_days", clause, StringComparison.Ordinal));
            // FrequencySchema still reads 055 as applied.
            Assert.True(await ProbeAsync(cs));
            async Task AssertRewrittenAsync()
            {
                Assert.Equal(["chatgpt|daily|2026-01-02", "gemini|every_three_days|2026-01-02", "perplexity|weekly|2026-01-02"],
                    (await RowsAsync(cs, """
                        SELECT CONCAT(engine, '|', frequency, '|', DATE_FORMAT(frequency_anchor, '%Y-%m-%d')) FROM site_targets
                        WHERE site_id = UUID_TO_BIN(@site) ORDER BY engine;
                        """, ("@site", site.ToString()))).Select(row => row[0]!));
                Assert.Equal(["chatgpt|daily", "gemini|every_three_days", "perplexity|weekly"], (await RowsAsync(cs, """
                    SELECT CONCAT(engine, '|', frequency) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) ORDER BY engine;
                    """, ("@tenant", tenant.ToString()))).Select(row => row[0]!));
                Assert.Equal(new[] { $"{night}|0|", $"{evening}|0|", $"{disabledNight}|0|" }.Order(), (await RowsAsync(cs, """
                    SELECT CONCAT(BIN_TO_UUID(id), '|', enabled, '|', COALESCE(next_slot_at, '')) FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site);
                    """, ("@site", site.ToString()))).Select(row => row[0]!).Order());
                // No retired plan stays enabled anywhere in the database.
                Assert.Empty(await RowsAsync(cs, "SELECT 1 FROM collection_schedules WHERE name IN (@night, @evening) AND enabled = TRUE;",
                    ("@night", PromptMonitoringIdentity.NightScheduleName), ("@evening", PromptMonitoringIdentity.AppEveningScheduleName)));
            }
            await AssertRewrittenAsync();
            var versions = await RowsAsync(cs, "SELECT BIN_TO_UUID(id), version FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY id;",
                ("@site", site.ToString()));
            // The database refuses the retired values now (CHECK violation 3819).
            var check = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "UPDATE site_targets SET frequency = 'twice_daily' WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
            Assert.Equal(3819, check.Number);
            check = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "UPDATE tenant_monitoring_default_cells SET frequency = 'every_other_day' WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())));
            Assert.Equal(3819, check.Number);

            // Replay: nothing changes (no version bump either).
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
            Assert.Equal(three, await ClausesAsync(cs));
            await AssertRewrittenAsync();
            Assert.Equal(versions.Select(row => string.Join('|', row)), (await RowsAsync(cs,
                "SELECT BIN_TO_UUID(id), version FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY id;",
                ("@site", site.ToString()))).Select(row => string.Join('|', row)));

            // Rollback: five values again, data not restored; its replay changes nothing.
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback088);
            Assert.Equal(five, await ClausesAsync(cs));
            await AssertRewrittenAsync();
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Rollback088);
            Assert.Equal(five, await ClausesAsync(cs));

            // Re-execute: three values again.
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
            Assert.Equal(three, await ClausesAsync(cs));
            await AssertRewrittenAsync();
        }
        finally
        {
            await RunFileAsync(cs, MonitoringFrequencyMigrationTests.Migration088);
        }
    });

    private static async Task<Guid> InsertPlanAsync(string cs, Guid tenant, Guid site, string name, string localTime, bool enabled)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', NULL, @local, 'Asia/Shanghai',
                '{"promptIds":[],"targets":[],"sampleCount":1}', @enabled, IF(@enabled, '2099-01-01', NULL), 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", id.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", name), ("@local", localTime),
            ("@enabled", enabled));
        return id;
    }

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
    internal static async Task RunFileAsync(string cs, string relative)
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
                WHERE routine_schema = DATABASE() AND (routine_name LIKE 'jogeoai\_055\_%' OR routine_name LIKE 'jogeoai\_088\_%');
                """))
                await ExecAsync(cs, $"DROP PROCEDURE IF EXISTS `{routine[0]}`;");
        }
    }
}
