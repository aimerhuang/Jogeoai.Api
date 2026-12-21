using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 迁移 091（网页端接入监控）与「网页采集」开关：
/// 文本契约（不连库）；隔离库（JOGEOAI_COLLECTION_CHANNEL_TEST_CONNECTION，已执行 001–091）上真实执行
/// 回滚前置 → 回滚 → 执行 → 重放 → 回滚 → 再执行：团队默认补网页端只在首次执行时发生（多数频率、并列取高频、只补 consumer_web 入口已启用的平台、
/// 没有单元格的租户不动、版本加 1），重放不补回被删的单元格、不再加版本号，回滚的两种拒绝条件，站点目标不变；
/// 以及开关打开 / 关闭只影响网页端（web_collector）。用例共用一个库里的全局开关表，与本类其他用例顺序执行，结束时 091 处于已执行、web 为关闭。
/// </summary>
public sealed partial class CollectionChannelSqlTests
{
    private const string Migration091 = "091_web_channel_monitoring.sql";
    private const string PreRollback091 = "rollback/091_web_channel_monitoring_pre_rollback.sql";
    private const string Rollback091 = "rollback/091_web_channel_monitoring_rollback.sql";
    private const string ThreeChannels = "CHECK (channel IN ('api','app','cloro_android'))";
    private const string FourChannels = "CHECK (channel IN ('api','app','cloro_android','web'))";

    private static string MigrationFile(string relative, [CallerFilePath] string source = "")
    {
        // The test assembly may be built under an --artifacts-path outside the repository: resolve from this source file instead.
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return path;
    }

    private static string Flat(string sql) => Regex.Replace(Regex.Replace(sql, @"--[^\r\n]*", ""), @"\s+", " ");

    [Fact]
    public void Migration091TextMatchesTheCodeContract()
    {
        var sql = File.ReadAllText(MigrationFile(Migration091));
        var code = Flat(sql);
        Assert.Contains($"ALTER TABLE collection_channel_switches DROP CHECK ck_collection_channel_switches_device_channel, ADD CONSTRAINT ck_collection_channel_switches_device_channel {FourChannels};",
            code, StringComparison.Ordinal);
        Assert.Contains("VALUES ('web', FALSE, NULL, UTC_TIMESTAMP(6))", code, StringComparison.Ordinal);
        Assert.Equal("web", CollectionChannelRules.Code(CollectionChannelSwitch.Web));
        // The platform list is exactly the web channel's engines (both copies), the provider / entry channel are the code constants.
        foreach (Match list in Regex.Matches(code, @"\(SELECT 'doubao' AS engine(?: UNION ALL SELECT '[a-z_]+')+\)"))
            Assert.Equal(WebChannelDefinition.Engines.Order(StringComparer.Ordinal),
                Regex.Matches(list.Value, "'([a-z_]+)'").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
        Assert.Equal(2, Regex.Matches(code, @"\(SELECT 'doubao' AS engine").Count);
        Assert.Contains($"'{WebChannelDefinition.Provider}'", code, StringComparison.Ordinal);
        Assert.Contains($"e.channel = '{WebChannelDefinition.CollectorChannel}' AND e.enabled = TRUE", code, StringComparison.Ordinal);
        // Majority frequency, ties to the higher one; every stored frequency is ranked.
        Assert.Contains("ORDER BY COUNT(*) DESC, CASE frequency WHEN 'daily' THEN 1 WHEN 'every_three_days' THEN 2 ELSE 3 END", code, StringComparison.Ordinal);
        Assert.Equal(3, MonitoringFrequencyRules.All.Count);
        // First run only, inside one transaction; never touches brand targets.
        Assert.Contains("IF NOT web_row_existed THEN", code, StringComparison.Ordinal);
        Assert.Contains("START TRANSACTION;", code, StringComparison.Ordinal);
        Assert.DoesNotContain("site_targets", code, StringComparison.Ordinal);
        Assert.DoesNotContain("TEMPORARY", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TRIGGER", code, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CollectionChannelRules.WebSchemaNotMigratedCode, sql, StringComparison.Ordinal);
        Assert.Contains("--default-character-set=utf8mb4", sql, StringComparison.Ordinal);

        var pre = Flat(File.ReadAllText(MigrationFile(PreRollback091)));
        Assert.Contains($"WHERE name = '{PromptMonitoringIdentity.WebScheduleName}' AND (enabled = TRUE OR next_slot_at IS NOT NULL)", pre, StringComparison.Ordinal);
        Assert.Contains("s.skip_code = 'SCHEDULE_DISABLED'", pre, StringComparison.Ordinal);
        Assert.Contains("SCHEDULE_DISABLED", Jogeoai.Application.AdminMonitoringRules.NormalSkipCodes);

        var rollback = Flat(File.ReadAllText(MigrationFile(Rollback091)));
        Assert.Contains($"ADD CONSTRAINT ck_collection_channel_switches_device_channel {ThreeChannels};", rollback, StringComparison.Ordinal);
        Assert.Contains("CHECK (channel IN ('api','app','cloro_android'))", Flat(File.ReadAllText(MigrationFile("062_cloro_device.sql"))), StringComparison.Ordinal);
        Assert.Contains($"t.channel = '{WebChannelDefinition.CollectorChannel}' AND t.required_web_executor = '{WebChannelDefinition.Executor}' AND c.provider = '{WebChannelDefinition.Provider}'",
            rollback, StringComparison.Ordinal);
        Assert.Contains($"name = '{PromptMonitoringIdentity.WebScheduleName}' AND enabled = TRUE", rollback, StringComparison.Ordinal);
        Assert.DoesNotContain("site_targets", rollback, StringComparison.Ordinal);
        var refuse = rollback.IndexOf("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 rollback refused: in-flight", StringComparison.Ordinal);
        Assert.True(refuse > 0 && refuse < rollback.IndexOf("DELETE FROM", StringComparison.Ordinal), "拒绝条件须先于任何删除");
    }

    [CollectionChannelMySqlFact]
    public async Task Migration091AddsWebCellsToSavedTeamDefaultsOnceAndRollsBackCleanly()
    {
        var cs = ConnectionString();
        var tenants = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var (a, b, c, d, e, f) = (tenants[0], tenants[1], tenants[2], tenants[3], tenants[4], tenants[5]);
        var site = Guid.NewGuid();
        var webCheck = Guid.NewGuid();
        var testCheck = Guid.NewGuid();
        var webPlan = Guid.NewGuid();
        var appPlan = Guid.NewGuid();
        try
        {
            // Start from the pre-091 state (the database was created through 091).
            await RunScriptAsync(cs, PreRollback091);
            await RunScriptAsync(cs, Rollback091);
            Assert.False(await ProbeWebSchemaAsync(cs));
            Assert.Equal(0L, await ScalarAsync(cs, "SELECT COUNT(*) FROM collection_channel_switches WHERE channel='web';"));
            await using (var connection = new MySqlConnection(cs))
            {
                await connection.OpenAsync();
                // Without the row the web channel reads as closed (the pre-091 rule), together with whatever else is closed.
                Assert.Contains(CollectionChannelSwitch.Web, await CollectionChannelStore.ReadDisabledChannelsAsync(connection, null, default));
            }

            foreach (var tenant in tenants)
                await ExecAsync(cs, "INSERT INTO tenants (id,name,status,created_at,updated_at) VALUES (UUID_TO_BIN(@t),'web-091-test','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
                    ("@t", tenant.ToString()));
            foreach (var (tenant, version) in new[] { (a, 3), (b, 1), (c, 5), (d, 2), (e, 7) })
                await ExecAsync(cs, """
                    INSERT INTO tenant_monitoring_defaults (tenant_id,config_version,updated_by,created_at,updated_at)
                    VALUES (UUID_TO_BIN(@t),@v,NULL,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                    """, ("@t", tenant.ToString()), ("@v", version));
            foreach (var (tenant, provider, engine, mode, frequency) in new[]
            {
                (a, "app_collector", "doubao", "", "daily"), (a, "app_collector", "deepseek", "deep", "daily"), (a, "cloro", "chatgpt", "", "weekly"),
                (b, "app_collector", "qwen", "", "weekly"), (b, "cloro", "chatgpt", "", "every_three_days"),
                (d, "cloro", "chatgpt", "", "weekly"), (d, "cloro", "perplexity", "", "weekly"), (d, "app_collector", "kimi", "", "daily"),
                (e, "cloro", "chatgpt", "", "weekly"), (e, "deepseek_api", "deepseek", "", "daily"),
            })
                await ExecAsync(cs, """
                    INSERT INTO tenant_monitoring_default_cells (tenant_id,provider,engine,answer_mode,frequency,device)
                    VALUES (UUID_TO_BIN(@t),@p,@e,@m,@f,'');
                    """, ("@t", tenant.ToString()), ("@p", provider), ("@e", engine), ("@m", mode), ("@f", frequency));
            await ExecAsync(cs, """
                INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
                  VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@t),@host,'Web 091','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO site_targets (id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,created_at,updated_at)
                  VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(@t),UUID_TO_BIN(@site),'web_collector','doubao','consumer_web','CN','zh-CN',@key,TRUE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@site", site.ToString()), ("@t", a.ToString()), ("@host", $"web-091-{site:N}.test"),
                ("@key", CollectionIdentity.TargetKey("web_collector", "doubao", "consumer_web", "CN", "zh-CN")));
            var targetsBefore = await SiteTargetsAsync(cs, site);
            // A platform whose consumer_web entry is disabled gets no web cell.
            await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'kimi' AND channel = 'consumer_web';");
            var enabledEngines = (await LinesAsync(cs, "SELECT DISTINCT platform_code FROM collector_platform_entries WHERE channel='consumer_web' AND enabled=TRUE;"))
                .Intersect(WebChannelDefinition.Engines).Order(StringComparer.Ordinal).ToArray();
            Assert.DoesNotContain("kimi", enabledEngines);
            Assert.Contains("ernie", enabledEngines);

            // 1. First execution (application account): CHECK widened, web row closed, web cells for saved defaults.
            await RunScriptAsync(cs, Migration091);
            Assert.True(await ProbeWebSchemaAsync(cs));
            Assert.Equal("0|seed", Assert.Single(await LinesAsync(cs, "SELECT CONCAT(enabled,'|',IF(updated_by IS NULL,'seed','set')) FROM collection_channel_switches WHERE channel='web';")));
            var first = await DefaultsAsync(cs, tenants);
            Assert.Equal((4u, Web(enabledEngines, "daily")), (first[a].Version, first[a].Web));
            Assert.Equal((2u, Web(enabledEngines, "every_three_days")), (first[b].Version, first[b].Web));   // 1 : 1 tie → higher
            Assert.Equal((5u, ""), (first[c].Version, first[c].Web));                                           // no cells: untouched
            Assert.Equal((3u, Web(enabledEngines, "weekly")), (first[d].Version, first[d].Web));
            Assert.Equal((8u, Web(enabledEngines, "daily")), (first[e].Version, first[e].Web));                 // 1 : 1 tie → higher
            Assert.False(first.ContainsKey(f));                                                                  // no saved default
            Assert.Equal(3 + enabledEngines.Length, first[a].Cells);
            Assert.Equal(targetsBefore, await SiteTargetsAsync(cs, site));

            // 2. Replay after an administrator removed one web cell: nothing comes back, no version bump.
            await ExecAsync(cs, "DELETE FROM tenant_monitoring_default_cells WHERE tenant_id=UUID_TO_BIN(@t) AND provider='web_collector' AND engine='ernie';",
                ("@t", a.ToString()));
            await RunScriptAsync(cs, Migration091);
            var replay = await DefaultsAsync(cs, tenants);
            Assert.Equal((4u, Web(enabledEngines.Where(x => x != "ernie"), "daily")), (replay[a].Version, replay[a].Web));
            foreach (var tenant in new[] { b, c, d, e }) Assert.Equal(first[tenant], replay[tenant]);

            // 3. Rollback refusals: an in-flight web monitoring task, then an enabled web plan. An admin web_node test run
            //    (provider domestic_collector) never blocks it.
            await SeedWebTaskAsync(cs, a, site, webCheck, "web_collector", "pending");
            await SeedWebTaskAsync(cs, a, site, testCheck, MonitoringProviders.DomesticWebProvider, "pending");
            Assert.Contains("in-flight web monitoring tasks exist", (await Assert.ThrowsAsync<MySqlException>(() => RunScriptAsync(cs, Rollback091))).Message);
            await ExecAsync(cs, "UPDATE collector_tasks SET status='succeeded' WHERE check_id=UUID_TO_BIN(@c);", ("@c", webCheck.ToString()));
            await ExecAsync(cs, """
                INSERT INTO collection_schedules (id,tenant_id,site_id,name,cadence,local_time,time_zone,selection_snapshot,enabled,next_slot_at,created_at,updated_at)
                VALUES (UUID_TO_BIN(@web),UUID_TO_BIN(@t),UUID_TO_BIN(@site),@webName,'daily','12:01','Asia/Shanghai','{}',TRUE,'2099-01-01 04:01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
                       (UUID_TO_BIN(@app),UUID_TO_BIN(@t),UUID_TO_BIN(@site),@appName,'daily','12:01','Asia/Shanghai','{}',TRUE,'2099-01-01 04:01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO schedule_slots (id,schedule_id,local_slot_key,selection_snapshot,status,created_at) VALUES
                  (UUID_TO_BIN(UUID()),UUID_TO_BIN(@web),'2098-12-31T12:01','{}','pending',UTC_TIMESTAMP(6)),
                  (UUID_TO_BIN(UUID()),UUID_TO_BIN(@web),'2098-12-30T12:01','{}','completed',UTC_TIMESTAMP(6)),
                  (UUID_TO_BIN(UUID()),UUID_TO_BIN(@app),'2098-12-31T12:01','{}','pending',UTC_TIMESTAMP(6));
                """, ("@web", webPlan.ToString()), ("@app", appPlan.ToString()), ("@t", a.ToString()), ("@site", site.ToString()),
                ("@webName", PromptMonitoringIdentity.WebScheduleName), ("@appName", PromptMonitoringIdentity.AppScheduleName));
            Assert.Contains("enabled web plans exist", (await Assert.ThrowsAsync<MySqlException>(() => RunScriptAsync(cs, Rollback091))).Message);

            // 4. Pre-rollback (twice): web plans stop, their pending slot is skipped as SCHEDULE_DISABLED; the App plan is untouched.
            await RunScriptAsync(cs, PreRollback091);
            await RunScriptAsync(cs, PreRollback091);
            Assert.Equal(["0|null|2|completed|", "0|null|2|skipped|SCHEDULE_DISABLED"], await PlanSlotsAsync(cs, webPlan));
            Assert.Equal(["1|set|1|pending|"], await PlanSlotsAsync(cs, appPlan));

            // 5. Rollback (twice): web cells and the web row go, versions bump where cells were removed, CHECK back to 062, targets stay.
            await RunScriptAsync(cs, Rollback091);
            await RunScriptAsync(cs, Rollback091);
            Assert.False(await ProbeWebSchemaAsync(cs));
            Assert.Equal(0L, await ScalarAsync(cs, "SELECT COUNT(*) FROM collection_channel_switches WHERE channel='web';"));
            Assert.Contains("cloro_android", Assert.Single(await LinesAsync(cs, """
                SELECT check_clause FROM information_schema.check_constraints WHERE constraint_schema=DATABASE()
                  AND constraint_name='ck_collection_channel_switches_device_channel';
                """)));
            var rolledBack = await DefaultsAsync(cs, tenants);
            Assert.Equal([5u, 3u, 5u, 4u, 9u], new[] { a, b, c, d, e }.Select(t => rolledBack[t].Version));
            Assert.All(rolledBack.Values, v => Assert.Equal("", v.Web));
            Assert.Equal(targetsBefore, await SiteTargetsAsync(cs, site));
            await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs,
                "INSERT INTO collection_channel_switches (channel,enabled,updated_by,updated_at) VALUES ('web',TRUE,NULL,UTC_TIMESTAMP(6));"));

            // 6. Re-execution starts over: all web cells (ernie included) are back, versions bump once more.
            await RunScriptAsync(cs, Migration091);
            var again = await DefaultsAsync(cs, tenants);
            Assert.Equal((6u, Web(enabledEngines, "daily")), (again[a].Version, again[a].Web));
            Assert.Equal((5u, ""), (again[c].Version, again[c].Web));
            Assert.Equal("0|seed", Assert.Single(await LinesAsync(cs, "SELECT CONCAT(enabled,'|',IF(updated_by IS NULL,'seed','set')) FROM collection_channel_switches WHERE channel='web';")));

            // The SQL-test helper opens the seeded row once per connection string (and a repeat call is a no-op).
            var fresh = new MySqlConnectionStringBuilder(cs) { ApplicationName = $"web-open-{Guid.NewGuid():N}" }.ConnectionString;
            Assert.Same(fresh, TestCollectionChannels.WithWebOpen(fresh));
            Assert.Equal("1|seed", Assert.Single(await LinesAsync(cs, "SELECT CONCAT(enabled,'|',IF(updated_by IS NULL,'seed','set')) FROM collection_channel_switches WHERE channel='web';")));
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM collector_tasks WHERE check_id IN (UUID_TO_BIN(@w), UUID_TO_BIN(@t));
                DELETE FROM visibility_checks WHERE id IN (UUID_TO_BIN(@w), UUID_TO_BIN(@t));
                UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'kimi' AND channel = 'consumer_web';
                UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL WHERE id IN (UUID_TO_BIN(@web), UUID_TO_BIN(@app));
                """, ("@w", webCheck.ToString()), ("@t", testCheck.ToString()), ("@web", webPlan.ToString()), ("@app", appPlan.ToString()));
            await RunScriptAsync(cs, Migration091);
            await ExecAsync(cs, "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web' AND updated_by IS NULL;");
            ModelVisibilityStore.Invalidate(new MySqlDatabase(cs));
        }
    }

    [CollectionChannelMySqlFact]
    public async Task WebSwitchIsListedClosedAndOnlyExcludesTheWebChannel()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var channels = new CollectionChannelStore(database, TestAudit.Writer);
        var visibility = new ModelVisibilityStore(database, TestAudit.Writer);
        await RunScriptAsync(cs, Migration091);
        var (tenant, site) = await SeedAsync(cs);
        await ExecAsync(cs, """
            INSERT INTO site_targets (id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,created_at,updated_at)
            VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(@t),UUID_TO_BIN(@s),'web_collector','ernie','consumer_web','CN','zh-CN',@key,TRUE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@t", tenant.ToString()), ("@s", site.ToString()),
            ("@key", CollectionIdentity.TargetKey("web_collector", "ernie", "consumer_web", "CN", "zh-CN")));
        var actor = Guid.NewGuid();
        try
        {
            await channels.SetAsync("web", false, null, TestAudit.Actor(actor), null);
            var list = await channels.ListAsync();
            Assert.Equal([CollectionChannelSwitch.Api, CollectionChannelSwitch.App, CollectionChannelSwitch.CloroAndroid, CollectionChannelSwitch.Web],
                list.Items.Select(i => i.Channel));
            var web = list.Items.Single(i => i.Channel == CollectionChannelSwitch.Web);
            Assert.Equal((false, "网页采集"), (web.Enabled, web.DisplayName));
            Assert.True(web.AffectedBrands >= 1);
            var closed = await visibility.GetExclusionAsync();
            Assert.Contains(CollectionChannelSwitch.Web, closed.DisabledChannels);
            Assert.True(closed.IsExcluded("ernie", WebChannelDefinition.Provider));
            Assert.False(closed.IsTargetChannelDisabled(MonitoringProviders.DomesticWebProvider, "doubao", null));

            var opened = await channels.SetAsync(" WEB ", true, web.UpdatedAt, TestAudit.Actor(actor), null);
            Assert.True(opened.Enabled);
            var open = await visibility.GetExclusionAsync();
            Assert.DoesNotContain(CollectionChannelSwitch.Web, open.DisabledChannels);
            Assert.False(open.IsExcluded("ernie", WebChannelDefinition.Provider));
            // Toggling web never changes the other switches.
            Assert.Equal(list.Items.Where(i => i.Channel != CollectionChannelSwitch.Web).Select(i => (i.Channel, i.Enabled)),
                (await channels.ListAsync()).Items.Where(i => i.Channel != CollectionChannelSwitch.Web).Select(i => (i.Channel, i.Enabled)));
            Assert.Equal(1L, await ScalarAsync(cs, """
                SELECT COUNT(*) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@a) AND action = @action AND target_id = 'web';
                """, ("@a", actor.ToString()), ("@action", AdminAuditActions.CollectionChannelSet)));
        }
        finally { await channels.SetAsync("web", false, null, TestAudit.Actor(actor), null); }
    }

    private static string Web(IEnumerable<string> engines, string frequency)
        => string.Join(",", engines.Order(StringComparer.Ordinal).Select(engine => $"{engine}:{frequency}"));

    private static async Task<bool> ProbeWebSchemaAsync(string cs)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        return await WebChannelSchema.ProbeAsync(connection, null, default);
    }

    private static async Task<Dictionary<Guid, (uint Version, string Web, int Cells)>> DefaultsAsync(string cs, IReadOnlyList<Guid> tenants)
    {
        var result = new Dictionary<Guid, (uint, string, int)>();
        foreach (var tenant in tenants)
        {
            var row = await LinesAsync(cs, """
                SELECT CONCAT(d.config_version, '|',
                    COALESCE((SELECT GROUP_CONCAT(CONCAT(c.engine, ':', c.frequency) ORDER BY c.engine SEPARATOR ',') FROM tenant_monitoring_default_cells c
                              WHERE c.tenant_id = d.tenant_id AND c.provider = 'web_collector' AND c.answer_mode = '' AND c.device = ''), ''), '|',
                    (SELECT COUNT(*) FROM tenant_monitoring_default_cells c WHERE c.tenant_id = d.tenant_id))
                FROM tenant_monitoring_defaults d WHERE d.tenant_id = UUID_TO_BIN(@t);
                """, ("@t", tenant.ToString()));
            if (row.Count == 0) continue;
            var parts = row[0].Split('|');
            result[tenant] = (uint.Parse(parts[0]), parts[1], int.Parse(parts[2]));
        }
        return result;
    }

    private static Task<List<string>> SiteTargetsAsync(string cs, Guid site) => LinesAsync(cs, """
        SELECT CONCAT_WS('|', BIN_TO_UUID(id), provider, engine, target_key, enabled, frequency, updated_at)
        FROM site_targets WHERE site_id = UUID_TO_BIN(@s) ORDER BY id;
        """, ("@s", site.ToString()));

    private static Task<List<string>> PlanSlotsAsync(string cs, Guid plan) => LinesAsync(cs, """
        SELECT CONCAT(p.enabled, '|', IF(p.next_slot_at IS NULL, 'null', 'set'), '|', p.version, '|', s.status, '|', COALESCE(s.skip_code, ''))
        FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id WHERE p.id = UUID_TO_BIN(@p) ORDER BY s.local_slot_key;
        """, ("@p", plan.ToString()));

    // A web_node task for a bare check (foreign keys off: only the rollback's refusal predicate reads these rows).
    private static async Task SeedWebTaskAsync(string cs, Guid tenant, Guid site, Guid check, string provider, string status)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("""
            SET FOREIGN_KEY_CHECKS = 0;
            INSERT INTO visibility_checks (id,site_id,run_id,prompt_id,engine,prompt_snapshot,created_at,updated_at,tenant_id,run_target_id,provider)
              VALUES (UUID_TO_BIN(@c),UUID_TO_BIN(@s),UUID_TO_BIN(UUID()),UUID_TO_BIN(UUID()),'doubao','q',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UUID_TO_BIN(@t),UUID_TO_BIN(UUID()),@p);
            INSERT INTO collector_tasks (id,tenant_id,run_id,check_id,platform_entry_id,platform_code,region,language,channel,question_snapshot,status,
                                         next_attempt_at,created_at,updated_at,required_web_executor)
              VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(@t),UUID_TO_BIN(UUID()),UUID_TO_BIN(@c),UUID_TO_BIN(UUID()),'doubao','cn','zh-CN','consumer_web','q',@status,
                      UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),'web_node');
            SET FOREIGN_KEY_CHECKS = 1;
            """, connection);
        command.Parameters.AddWithValue("@c", check.ToString());
        command.Parameters.AddWithValue("@s", site.ToString());
        command.Parameters.AddWithValue("@t", tenant.ToString());
        command.Parameters.AddWithValue("@p", provider);
        command.Parameters.AddWithValue("@status", status);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>按 mysql 客户端的方式逐条执行迁移文件（识别 DELIMITER）；失败时清掉脚本留下的辅助存储过程。</summary>
    private static async Task RunScriptAsync(string cs, string relative)
    {
        var lines = await File.ReadAllLinesAsync(MigrationFile(relative));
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
            foreach (var routine in await LinesAsync(cs, """
                SELECT routine_name FROM information_schema.routines WHERE routine_schema = DATABASE() AND routine_name LIKE 'jogeoai\_091\_%';
                """))
                await ExecAsync(cs, $"DROP PROCEDURE IF EXISTS `{routine}`;");
        }
    }

    private static async Task<long> ScalarAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<List<string>> LinesAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0))!);
        return result;
    }
}
