using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// scripts/free-check-delete.sql：按报告链接删除一份体检（PRD R7）。脚本按 mysql 客户端的方式逐条执行；核对的是整个库，不只是脚本自己写到的表。
/// 以后新增存放体检数据的表时，在 <see cref="CompleteAsync"/> 里给它造一行：脚本漏删它，第一个用例就会失败。
/// </summary>
[Collection("FreeCheck SQL")]
public sealed class FreeCheckDeleteScriptSqlTests : IAsyncLifetime
{
    private const string Done = "已删除", Kept = "没有删除", Listed = "没有删除任何数据", Refused = "没有执行";
    // What a database without the later migrations does not have. A run that was killed half-way is put right by the next one.
    private static readonly string[] Optional = ["free_check_emails", "free_check_insights", "app_answer_screenshots", "collector_task_transfers", "auth_oauth_flows", "system_alerts",
        "analytics_history_batch_items", "analytics_history_batches", "reputation_term_facts", "reputation_check_sentiments", "reputation_check_work", "reputation_analysis_jobs"];
    private readonly DateTime started = DateTime.UtcNow.AddMinutes(-1);
    private readonly string cs = new MySqlConnectionStringBuilder(FreeCheckStoreSqlTests.ConnectionString()) { AllowUserVariables = true }.ConnectionString;

    public Task InitializeAsync() => RestoreAsync();

    public Task DisposeAsync() => RestoreAsync();

    private async Task RestoreAsync()
    {
        foreach (var row in await RowsAsync(cs, "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name LIKE '%\\_put\\_away';"))
            await ExecAsync(cs, $"RENAME TABLE {row[0]} TO {row[0]![..^"_put_away".Length]};");
        await ExecAsync(cs, "DROP TABLE IF EXISTS zz_free_check_delete_guard;");
    }

    private sealed record Check(AppLeaseSqlTests.Pool Pool, FreeCheckInput Input, FreeCheckCreated Order, FreeCheckReportService Reports, FreeCheckStore Store, Guid Id, Guid Site, Guid Run)
    {
        internal string Link => $"https://site.example.test/check/{Order.Token}";
        internal string Code => Id.ToString("N")[..8];
        /// <summary>品牌名和竞品名里都有的随机串，别的体检没有。</summary>
        internal string Marker => Input.BrandName["青山".Length..];

        internal Task ExecAsync(string sql) => Pool.ExecAsync(sql, ("@id", Id.ToString()), ("@site", Site.ToString()), ("@run", Run.ToString()));

        internal async Task<string> ReportAsync() => JsonSerializer.Serialize(await Reports.GetAsync(Order.Token, unlocked: true, default));
    }

    private async Task<Check> CreateAsync()
    {
        var pool = new AppLeaseSqlTests.Pool(cs);
        var options = Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = 10000, SentimentGraceMinutes = 0 });
        // Names no other check has: whatever is found by them later belongs to this one.
        var tag = Guid.NewGuid().ToString("N")[..12];
        var input = new FreeCheckInput($"青山{tag}", "羽绒服", $"白鹭{tag}");
        var store = new FreeCheckStore(pool.Database, options, new FreeCheckFakes.Mail());
        var order = await store.CreateAsync(input, FreeCheckFakes.Contact(consent: true), new IPAddress(Guid.NewGuid().ToByteArray()).ToString(), default);
        var ids = Assert.Single(await RowsAsync(cs, "SELECT BIN_TO_UUID(id), BIN_TO_UUID(site_id), BIN_TO_UUID(run_id) FROM free_checks WHERE token_hash = @hash;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))));
        var reports = new FreeCheckReportService(pool.Database, new AnalyticsQueryStore(pool.Database, new AnalysisStore(pool.Database)), options);
        return new(pool, input, order, reports, store, Guid.Parse(ids[0]!), Guid.Parse(ids[1]!), Guid.Parse(ids[2]!));
    }

    /// <summary>只有这份体检引用过的网站。</summary>
    private static string Source(Check check) => $"{check.Marker}.example.test";

    /// <summary>一条回答入库、其余未采集、分析完成的体检。</summary>
    private async Task<Check> FinishedAsync()
    {
        var check = await CreateAsync();
        var pool = check.Pool;
        var (node, _) = await pool.NodeAsync("free-check-delete");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        await pool.AgePlatformAsync("doubao", 600);
        // First among this tenant's rank-one tasks, whatever other cases left in the queue.
        await check.ExecAsync("UPDATE collector_tasks SET created_at = '1998-01-01' WHERE run_id = UUID_TO_BIN(@run) AND platform_code = 'doubao' AND fair_rank = 1;");
        var devices = pool.Store(FreeCheckDefinition.TenantId);
        var task = Assert.IsType<AppLeasedTask>((await devices.LeaseAsync(new AppLeaseCommand(node, binding, 90))).Task);
        Assert.Equal(check.Run, task.RunId);
        var result = await devices.SubmitResultAsync(Result(node, task, answer: $"同类中，{check.Input.CompetitorName}的设计轻便。{check.Input.BrandName}很值得推荐，冬天保暖。",
            citations: [new($"{check.Marker}参考", "测试来源", $"https://{Source(check)}/detail", "cited")]));
        Assert.Equal(CollectorResultDisposition.Accepted, result.Disposition);
        await check.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run) AND status NOT IN ('succeeded', 'terminal_failed');");
        await FreeCheckFakes.ExpireAsync(pool, check.Run);
        Assert.True(await new AnalysisStore(pool.Database).ProcessPendingAsync("free-check-delete", 100) > 0);
        Assert.Contains("\"Status\":\"ready\"", await check.ReportAsync(), StringComparison.Ordinal);
        return check;
    }

    /// <summary>
    /// 一份什么数据都有的体检：再加上重算过的分析、来源汇总、情感判断和印象词、解读、已发出的邮件、认领、查看、长截图、转备用、历史补算、设备事件、
    /// 出错告警，以及从报告页用谷歌登录留下的链接。
    /// </summary>
    private async Task<Check> CompleteAsync()
    {
        var check = await FinishedAsync();
        // A second analysis of the brand, with a job of its own.
        var analysis = new AnalysisStore(check.Pool.Database);
        await analysis.CreateJobAsync(FreeCheckDefinition.TenantId, check.Site, $"free-check-delete-{check.Run:N}", new AnalysisJobRequest());
        await analysis.ProcessPendingAsync("free-check-delete", 100);
        await new AnalyticsQueryStore(check.Pool.Database, analysis).CitationDomainSummaryAsync(FreeCheckDefinition.TenantId, check.Site,
            new AnalyticsFilterRequest(From: DateTimeOffset.UtcNow.AddDays(-1), CollectionScope: "all"), null);
        var reputation = new ReputationStore(check.Pool.Database);
        await reputation.CreateJobAsync(FreeCheckDefinition.TenantId, check.Site, $"free-check-delete-{check.Run:N}", new ReputationJobRequest());
        const string worker = "free-check-delete";
        while (await reputation.ClaimAsync(worker, true, TimeSpan.FromMinutes(1), 3) is { } work)
            Assert.True(await reputation.CompleteAsync(work, worker, new(ReputationSentimentState.Positive, .95, "EVIDENCE", 0, 2,
                [new("warm", $"{check.Marker}保暖", ReputationTermPolarity.Positive, 1)], ReputationRules.ClassifierVersion, "test"), new string('a', 64)));
        var mails = new FreeCheckEmailStore(check.Pool.Database);
        Assert.NotNull(await mails.TryClaimAsync(check.Id, TimeSpan.FromMinutes(2), default));
        await mails.MarkSentAsync(check.Id, default);
        await check.Store.ClaimAsync(check.Order.Token, Guid.NewGuid(), default);
        await check.Store.MarkViewedAsync(check.Order.Token, default);
        await check.ExecAsync($"""
            INSERT INTO free_check_insights (check_id, status, insight, attempt_count, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), 'ready', JSON_OBJECT('headline', '{check.Marker}保暖'), 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO app_answer_screenshots (check_id, tenant_id, collector_task_id, lease_version, node_id, sha256, content_type, byte_size, width, height, storage_key, stored_at)
            SELECT v.id, v.tenant_id, v.collector_task_id, 1, 'node', REPEAT('a', 64), 'image/png', 10, 10, 10, CONCAT('app-screenshots/', LOWER(HEX(v.tenant_id)), '/', LOWER(HEX(v.id))), UTC_TIMESTAMP(6)
            FROM visibility_checks v WHERE v.run_id = UUID_TO_BIN(@run) AND v.status = 'succeeded';
            INSERT INTO collector_task_transfers (task_id, tenant_id, platform_code, from_channel, to_channel, reason, from_lease_version, from_attempt_count, from_failure_count, transferred_at)
            SELECT id, tenant_id, platform_code, 'app', 'web', 'test', 1, 1, 1, UTC_TIMESTAMP(6) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;
            INSERT INTO collector_app_device_attempts (task_id, lease_version, binding_id, node_id, device_id, leased_at, lease_until, sent_at, failure_code, send_state, failed_at)
            SELECT a.task_id, a.lease_version + 10, a.binding_id, a.node_id, 'AVD_NOT_SENT', a.leased_at, a.lease_until, NULL, 'device_offline', 'not_sent', a.leased_at
            FROM collector_app_device_attempts a JOIN collector_tasks t ON t.id = a.task_id WHERE t.run_id = UUID_TO_BIN(@run) AND a.lease_version < 10
            UNION ALL SELECT a.task_id, a.lease_version + 20, a.binding_id, a.node_id, a.device_id, a.leased_at, a.lease_until, a.sent_at, NULL, 'sent', NULL
            FROM collector_app_device_attempts a JOIN collector_tasks t ON t.id = a.task_id WHERE t.run_id = UUID_TO_BIN(@run) AND a.lease_version < 10;
            INSERT INTO collector_app_events (id, occurred_at, event_kind, task_id, actor)
            SELECT UUID_TO_BIN(UUID()), UTC_TIMESTAMP(6), 'failure_reported', id, 'node:test' FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;
            SET @batch = UUID_TO_BIN(UUID());
            INSERT INTO analytics_history_batches (id, tenant_id, site_id, batch_key, window_from, window_to, evidence_as_of, status, created_at, updated_at)
            SELECT @batch, tenant_id, id, 'free-check-delete', '2026-01-01', '2026-01-02', UTC_TIMESTAMP(6), 'completed', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) FROM sites WHERE id = UUID_TO_BIN(@site);
            INSERT INTO analytics_history_batch_items (batch_id, check_id, kind, outcome, created_at, updated_at)
            SELECT @batch, id, 'queue', 'done', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);
            INSERT INTO mentions (id, check_id, subject, created_at) SELECT UUID_TO_BIN(UUID()), id, '{check.Input.BrandName}', UTC_TIMESTAMP(6) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) AND status = 'succeeded';
            INSERT INTO google_internal_events (release_id, check_id, url_hash, normalized_url, kind, availability, first_position, rule_version)
            SELECT release_id, check_id, REPEAT('a', 64), 'https://google.test/', 'search', 'available', 1, 'test' FROM check_analysis WHERE site_id = UUID_TO_BIN(@site);
            INSERT INTO system_alerts (id, fingerprint, source, severity, code, occurrences, first_seen_at, last_seen_at, last_tenant_id, last_site_id)
            VALUES (UUID_TO_BIN(UUID()), RANDOM_BYTES(32), 'analysis', 'error', 'TEST', 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), NULL, UUID_TO_BIN(@site));
            INSERT INTO auth_oauth_flows (id, state_hash, browser_hash, provider, intent, nonce_hash, code_verifier, redirect_uri, return_to, client_ip, created_at, expires_at)
            VALUES (UUID_TO_BIN(UUID()), '{Guid.NewGuid():N}{Guid.NewGuid():N}', REPEAT('b', 64), 'google', 'login', REPEAT('c', 64), 'v', 'https://site.example.test/callback',
              '/check/{check.Order.Token}', '203.0.113.77', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """);
        // Read again with the sentiment: another snapshot, and a report that shows everything.
        Assert.Contains("\"Positive\":1", await check.ReportAsync(), StringComparison.Ordinal);
        return check;
    }

    /// <summary>执行脚本，返回它显示的所有行；最后一行是结果和说明。</summary>
    /// <param name="link">@link。</param>
    /// <param name="confirm">@confirm。</param>
    /// <param name="connected">连上以后告知连接编号。</param>
    /// <param name="force">像 mysql --force 那样，一条语句出错后继续执行后面的。</param>
    private async Task<List<string[]>> RunAsync(string? link, string? confirm = null, TaskCompletionSource<int>? connected = null, bool force = false)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        connected?.SetResult(connection.ServerThread);
        await using (var variables = new MySqlCommand("SET @link = ?, @confirm = ?;", connection))
        {
            variables.Parameters.Add(new MySqlParameter { Value = link });
            variables.Parameters.Add(new MySqlParameter { Value = confirm });
            await variables.ExecuteNonQueryAsync();
        }
        var shown = new List<string[]>();
        var (delimiter, statement) = (";", new StringBuilder());
        foreach (var raw in await File.ReadAllLinesAsync(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts/free-check-delete.sql"))))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) continue;
            if (line.StartsWith("DELIMITER ", StringComparison.Ordinal)) { delimiter = line[10..].Trim(); continue; }
            statement.AppendLine(line);
            if (!line.EndsWith(delimiter, StringComparison.Ordinal)) continue;
            await using var command = new MySqlCommand(statement.ToString().TrimEnd()[..^delimiter.Length], connection);
            statement.Clear();
            try
            {
                await using var reader = await command.ExecuteReaderAsync();
                do
                {
                    while (await reader.ReadAsync()) shown.Add(Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)!).ToArray());
                }
                while (await reader.NextResultAsync());
            }
            catch (MySqlException) when (force) { }
        }
        Assert.Equal(0, statement.Length);
        Assert.Equal("0", (await RowsAsync(cs, "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = DATABASE() AND routine_name = 'jogeoai_free_check_delete';"))[0][0]);
        return shown;
    }

    /// <summary>脚本说已删除；没有删时，失败信息里带上它给的原因。</summary>
    private static void Removed(List<string[]> shown) => Assert.True(shown[^1][0] == Done, string.Join("：", shown[^1]));

    private async Task<Dictionary<string, long>> CountsAsync()
    {
        var tables = await RowsAsync(cs, "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE';");
        var rows = await RowsAsync(cs, string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t[0]}', COUNT(*) FROM `{t[0]}`")) + ";");
        return rows.ToDictionary(row => row[0]!, row => long.Parse(row[1]!, CultureInfo.InvariantCulture), StringComparer.Ordinal);
    }

    private Task<List<string?[]>> MoneyAsync() => RowsAsync(cs, """
        SELECT a.available_credits, (SELECT SUM(l.amount) FROM credit_ledger l WHERE l.tenant_id = a.tenant_id), (SELECT COUNT(*) FROM credit_ledger l WHERE l.tenant_id = a.tenant_id)
        FROM credit_accounts a WHERE a.tenant_id = UUID_TO_BIN(@tenant);
        """, ("@tenant", FreeCheckDefinition.TenantId.ToString()));

    // Every id of the check: its own, those of its brand, run, answers, tasks, questions, competitor and analysis.
    private async Task<string[]> IdsAsync(Check check) => (await RowsAsync(cs, """
        SELECT @id UNION SELECT @site UNION SELECT @run UNION SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE site_id = UUID_TO_BIN(@site)
        UNION SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) UNION SELECT BIN_TO_UUID(id) FROM prompts WHERE site_id = UUID_TO_BIN(@site)
        UNION SELECT BIN_TO_UUID(id) FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site) UNION SELECT BIN_TO_UUID(id) FROM competitors WHERE site_id = UUID_TO_BIN(@site)
        UNION SELECT BIN_TO_UUID(id) FROM analysis_releases WHERE site_id = UUID_TO_BIN(@site) UNION SELECT BIN_TO_UUID(id) FROM monitoring_credit_reservations WHERE site_id = UUID_TO_BIN(@site);
        """, ("@id", check.Id.ToString()), ("@site", check.Site.ToString()), ("@run", check.Run.ToString()))).Select(row => row[0]!).ToArray();

    /// <summary>
    /// 整个库里还存着这些编号，或文字里还有这些编号（带或不带连字符）和其他字样的地方。文字只查本用例开始以后写入的行，没有写入时间的表全查。
    /// </summary>
    private async Task<string[]> TracesAsync(IReadOnlyCollection<string> ids, params string[] words)
    {
        var columns = await RowsAsync(cs, """
            SELECT c.table_name, c.column_name, c.column_type, c.data_type, c.is_nullable FROM information_schema.columns c JOIN information_schema.tables t USING (table_schema, table_name)
            WHERE c.table_schema = DATABASE() AND t.table_type = 'BASE TABLE' ORDER BY c.table_name, c.ordinal_position;
            """);
        var values = string.Join(", ", ids.Select(id => $"UUID_TO_BIN('{id}')"));
        var probes = columns.Where(c => c[2] == "binary(16)").Select(c => $"(SELECT '{c[0]}.{c[1]}' FROM `{c[0]}` WHERE `{c[1]}` IN ({values}) LIMIT 1)");
        var found = (await RowsAsync(cs, string.Join(" UNION ALL ", probes) + ";")).Select(row => row[0]!).ToList();

        string[] needles = [.. ids, .. ids.Select(id => id.Replace("-", "", StringComparison.Ordinal)), .. words];
        string[] times = ["created_at", "received_at", "arrived_at", "occurred_at", "updated_at"];
        foreach (var table in columns.GroupBy(c => c[0]!))
        {
            var texts = table.Where(c => c[3] is "char" or "varchar" or "text" or "mediumtext" or "longtext" or "json").Select(c => $"CONVERT(`{c[1]}` USING utf8mb4)").ToArray();
            if (texts.Length == 0) continue;
            var time = times.FirstOrDefault(name => table.Any(c => c[1] == name && c[4] == "NO"));
            var rows = await RowsAsync(cs, $"SELECT CONCAT_WS(' ', {string.Join(", ", texts)}) FROM `{table.Key}`{(time is null ? "" : $" WHERE {time} >= '{started:yyyy-MM-dd HH:mm:ss}' OR {time} < '2001-01-01'")};");
            if (rows.Any(row => needles.Any(needle => row[0]!.Contains(needle, StringComparison.OrdinalIgnoreCase)))) found.Add($"{table.Key} (text)");
        }
        return found.Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    [FreeCheckMySqlFact]
    public async Task ACompleteCheckIsListedFirstAndThenRemovedWithoutATraceWhileEverythingElseStays()
    {
        var (check, other) = (await CompleteAsync(), await CompleteAsync());
        var terminal = $"终端{Guid.NewGuid():N}";
        await check.ExecAsync($"""
            UPDATE collector_app_nodes n JOIN collector_app_device_attempts a ON a.node_id = n.node_id JOIN collector_tasks t ON t.id = a.task_id SET n.display_name = '{terminal}'
            WHERE t.run_id = UUID_TO_BIN(@run);
            """);
        var (ids, before, money, otherReport) = (await IdsAsync(check), await CountsAsync(), await MoneyAsync(), await other.ReportAsync());
        // The search itself works: it finds the check in all these places before.
        Assert.Superset(new HashSet<string> { "free_checks.id", "visibility_checks.site_id", "citation_events.check_id", "collector_app_events.task_id", "system_alerts.last_site_id",
            "analysis_jobs.site_id", "analytics_snapshot_projections.site_id", "reputation_term_facts.site_id", "credit_ledger (text)", "auth_oauth_flows (text)", "free_checks (text)",
            "visibility_checks (text)", "citations (text)", "mention_evidence (text)", "analysis_releases (text)" }, (await TracesAsync(ids, check.Marker, check.Order.Token)).ToHashSet());

        // Without the code nothing changes, and the operator sees which check it is.
        var listed = await RunAsync(check.Link);
        Assert.Equal(before, await CountsAsync());
        Assert.Equal((check.Input.BrandName, check.Input.CompetitorName, "羽绒服", "是"), (listed[0][1], listed[0][2], listed[0][3], listed[0][4]));
        Assert.Equal(("是，会一起删除", "已经发出，收不回来"), (listed[1][1], listed[1][2]));
        Assert.Equal(Listed, listed[^1][0]);
        Assert.Contains($"确认码：{check.Code}。", listed[^1][1], StringComparison.Ordinal);
        // The code of another check is not enough.
        Assert.Equal(Refused, Assert.Single(await RunAsync(check.Link, other.Code))[0]);
        Assert.Equal(before, await CountsAsync());

        var done = await RunAsync(check.Link, $" {check.Code.ToUpperInvariant()} ");
        Removed(done);
        Assert.StartsWith("链接已经打不开。报告邮件：已经发出，收不回来。上面列出的副本", done[^1][1], StringComparison.Ordinal);
        // What was listed is what was removed. The copies elsewhere are named the way the operator knows them: file, computer, phone and App.
        var totals = done.Where(row => row.Length == 2 && long.TryParse(row[1], out _)).ToDictionary(row => row[0], row => long.Parse(row[1], CultureInfo.InvariantCulture));
        Assert.Equal(totals, listed.Where(row => row.Length == 2 && long.TryParse(row[1], out _)).ToDictionary(row => row[0], row => long.Parse(row[1], CultureInfo.InvariantCulture)));
        foreach (var shown in new[] { listed, done })
        {
            Assert.Contains(shown, row => row[0] == "长截图文件" && row[1].StartsWith("app-screenshots/", StringComparison.Ordinal));
            Assert.Contains(shown, row => row[0] == $"采集电脑「{terminal}」的证据目录" && ids.Contains(row[1]["任务 ".Length..]));
            // Asked twice on this phone, and never sent on the other one.
            Assert.Single(shown, row => row[0] == $"采集电脑「{terminal}」上的手机 AI_Apps_4KB" && row[1] == "豆包 里的对话");
            Assert.DoesNotContain(shown, row => row[0].Contains("AVD_NOT_SENT", StringComparison.Ordinal));
        }
        var after = await CountsAsync();
        Assert.Equal(totals.Where(entry => !entry.Key.StartsWith("积分流水", StringComparison.Ordinal)).Sum(entry => entry.Value), before.Sum(entry => entry.Value - after[entry.Key]));
        Assert.All(before, entry => Assert.InRange(after[entry.Key], 0, entry.Value));

        // Only the device log keeps an id; nothing else of the check is left anywhere in the database.
        Assert.Equal(["collector_app_events.task_id"], await TracesAsync(ids, check.Marker, check.Order.Token));
        Assert.Equal(money, await MoneyAsync());
        var gone = await Assert.ThrowsAsync<CollectorStoreException>(() => check.Reports.GetAsync(check.Order.Token, true, default));
        Assert.Equal(("FREE_CHECK_NOT_FOUND", 404), (gone.Code, gone.StatusCode));
        Assert.Contains("已经删除过", Assert.Single(await RunAsync(check.Link))[1], StringComparison.Ordinal);

        // The other check still opens with the same content.
        Assert.Equal(otherReport, await other.ReportAsync());
        Removed(await RunAsync(other.Order.Token, other.Code));
    }

    [FreeCheckMySqlFact]
    public async Task NothingIsRemovedWhileSomebodyStillWorksOnTheCheck()
    {
        var collecting = await CreateAsync();
        var shown = await RunAsync(collecting.Link);
        Assert.Equal(Listed, shown[^1][0]);
        Assert.Contains("还在采集", shown[^1][1], StringComparison.Ordinal);
        shown = await RunAsync(collecting.Link, collecting.Code);
        Assert.Equal((Kept, "还在采集，等报告生成后再删。"), (Assert.Single(shown)[0], shown[0][1]));

        var check = await CompleteAsync();
        var before = await CountsAsync();
        const string soon = "UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE";
        foreach (var (busy, reason, over) in new[]
        {
            ($"UPDATE collector_tasks SET status = 'leased', lease_owner = 'node', lease_until = {soon} WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;", "采集设备",
                "UPDATE collector_tasks SET lease_until = UTC_TIMESTAMP(6) WHERE run_id = UUID_TO_BIN(@run) AND status = 'leased';"),
            ("UPDATE monitoring_credit_items SET status = 'held' WHERE run_id = UUID_TO_BIN(@run) LIMIT 1;", "积分",
                "UPDATE monitoring_credit_items SET status = 'released' WHERE run_id = UUID_TO_BIN(@run) AND status = 'held';"),
            ($"UPDATE analysis_check_work SET status = 'processing', lease_until = {soon} WHERE site_id = UUID_TO_BIN(@site) LIMIT 1;", "正在分析",
                "UPDATE analysis_check_work SET lease_until = UTC_TIMESTAMP(6) WHERE site_id = UUID_TO_BIN(@site) AND status = 'processing';"),
            ($"UPDATE reputation_check_work SET status = 'processing', lease_until = {soon} WHERE site_id = UUID_TO_BIN(@site) LIMIT 1;", "情感",
                "UPDATE reputation_check_work SET lease_until = UTC_TIMESTAMP(6) WHERE site_id = UUID_TO_BIN(@site) AND status = 'processing';"),
            ($"UPDATE free_check_insights SET status = 'running', insight = NULL, lease_until = {soon} WHERE check_id = UUID_TO_BIN(@id);", "解读",
                "UPDATE free_check_insights SET lease_until = UTC_TIMESTAMP(6) WHERE check_id = UUID_TO_BIN(@id);"),
            ($"UPDATE free_check_emails SET status = 'sending', email = 'a@example.test', report_token = REPEAT('a', 64), sent_at = NULL, lease_until = {soon} WHERE check_id = UUID_TO_BIN(@id);", "发送报告邮件",
                "UPDATE free_check_emails SET lease_until = UTC_TIMESTAMP(6) WHERE check_id = UUID_TO_BIN(@id);"),
        })
        {
            await check.ExecAsync(busy);
            shown = await RunAsync(check.Link, check.Code);
            Assert.Equal(Kept, Assert.Single(shown)[0]);
            Assert.Contains(reason, shown[0][1], StringComparison.Ordinal);
            Assert.Equal(before, await CountsAsync());
            await check.ExecAsync(over);
        }
        // All of them have ended or were given up by now.
        Removed(await RunAsync(check.Link, check.Code));
    }

    /// <summary>占住这份体检的提问，让脚本删到那里时停下来等；释放后继续。</summary>
    private async Task<(MySqlConnection Blocker, Task<List<string[]>> Run, int Thread)> StopHalfWayAsync(Check check, bool force = false)
    {
        var blocker = new MySqlConnection(cs);
        await blocker.OpenAsync();
        // Closing the connection undoes a transaction begun this way; one begun in the text would keep its locks inside the connection pool.
        await using (var hold = new MySqlCommand("SELECT id FROM prompts WHERE site_id = UUID_TO_BIN(?) FOR UPDATE;", blocker, await blocker.BeginTransactionAsync()))
        {
            hold.Parameters.Add(new MySqlParameter { Value = check.Site.ToString() });
            await hold.ExecuteNonQueryAsync();
        }
        var connected = new TaskCompletionSource<int>();
        var run = RunAsync(check.Link, check.Code, connected, force);
        var thread = await connected.Task;
        for (var i = 0; i < 100; i++)
        {
            if ((await RowsAsync(cs, "SELECT 1 FROM information_schema.processlist WHERE id = @id AND info LIKE 'UPDATE prompts%';", ("@id", thread))).Count == 1) return (blocker, run, thread);
            await Task.Delay(30);
        }
        await blocker.DisposeAsync();
        throw new InvalidOperationException($"The script did not stop at the questions: {(await run)[^1][^1]}");
    }

    // KILL, or Ctrl-C in a mysql client, while the script waits: MySQL then skips the handler that undoes everything, and a client that carries on (mysql --force) must not
    // commit half of it. Ctrl-C in free-check-delete.sh is another matter (FreeCheckDeleteShellTests): the client runs in the container and goes on.
    [FreeCheckMySqlFact]
    public async Task ACancelledRunRemovesNothing()
    {
        var check = await FinishedAsync();
        var before = await CountsAsync();
        var (blocker, run, thread) = await StopHalfWayAsync(check, force: true);
        await using (blocker)
        {
            await ExecAsync(cs, $"KILL QUERY {thread};");
            Assert.DoesNotContain(await run, row => row[0] == Done);
        }
        Assert.Equal(before, await CountsAsync());
        Removed(await RunAsync(check.Link, check.Code));
    }

    // Whoever opens the report at that moment waits and is told that it does not exist; no deadlock, no server error.
    [FreeCheckMySqlFact]
    public async Task AReaderAtTheSameTimeGetsNotFound()
    {
        var check = await FinishedAsync();
        var (blocker, run, _) = await StopHalfWayAsync(check);
        var readers = new[] { check.Reports.GetAsync(check.Order.Token, true, default), check.Store.ClaimAsync(check.Order.Token, Guid.NewGuid(), default) };
        await Task.Delay(300);
        Assert.All(readers, reader => Assert.False(reader.IsCompleted));
        await blocker.DisposeAsync();
        Removed(await run);
        foreach (var reader in readers) Assert.Equal("FREE_CHECK_NOT_FOUND", (await Assert.ThrowsAsync<CollectorStoreException>(() => reader)).Code);
    }

    // A deletion that has to wait half-way holds up neither visitors nor phones: somebody submits a check, a phone takes and answers a question of it, and its credits are settled.
    // Only the last step before the commit touches a row they share, the credit account of the internal tenant.
    [FreeCheckMySqlFact]
    public async Task OthersGoOnWhileADeletionHasToWait()
    {
        var check = await FinishedAsync();
        var (blocker, run, _) = await StopHalfWayAsync(check);
        await using (blocker)
        {
            await FinishedAsync();
            Assert.False(run.IsCompleted);
        }
        Removed(await run);
    }

    // Phones and workers are busy with other checks and other customers, and a visitor is submitting a new one: the script does not wait for them.
    // One leased task only: that makes the index on leases the cheapest way to look for them, and a reading that locks would stop at this row.
    [FreeCheckMySqlFact]
    public async Task WorkOnOtherChecksIsNotInTheWay()
    {
        var (check, other, collecting) = (await CompleteAsync(), await CompleteAsync(), await CreateAsync());
        await using var busy = new MySqlConnection(cs);
        await busy.OpenAsync();
        await using (var hold = new MySqlCommand("""
            SELECT id FROM tenants WHERE id = UUID_TO_BIN(?) FOR UPDATE;
            UPDATE collector_tasks SET status = 'leased', lease_owner = 'node', lease_until = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE WHERE run_id = UUID_TO_BIN(?) LIMIT 1;
            UPDATE analysis_check_work SET status = 'processing', lease_until = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE WHERE site_id = UUID_TO_BIN(?);
            UPDATE reputation_check_work SET status = 'processing', lease_until = UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE WHERE site_id = UUID_TO_BIN(?);
            """, busy, await busy.BeginTransactionAsync()))
        {
            foreach (var id in new[] { FreeCheckDefinition.TenantId, collecting.Run, other.Site, other.Site }) hold.Parameters.Add(new MySqlParameter { Value = id.ToString() });
            await hold.ExecuteNonQueryAsync();
        }
        Assert.Equal(Listed, (await RunAsync(check.Link))[^1][0]);
        Removed(await RunAsync(check.Link, check.Code));
    }

    // The daily classification of unknown source sites keeps titles and page texts for good, so it leaves free checks out.
    [FreeCheckMySqlFact]
    public async Task TheSourcesOfACheckAreNotKeptByTheDailyDomainClassification()
    {
        var check = await FinishedAsync();
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        Assert.Single(await RowsAsync(cs, "SELECT DISTINCT domain FROM citation_events WHERE domain = @domain;", ("@domain", Source(check))));
        var candidates = new CitationDomainCandidateStore(check.Pool.Database, TestAudit.Writer);
        Assert.DoesNotContain(await candidates.ReadRecentHostCountsAsync(since), item => item.Domain == Source(check));
        Assert.Empty(await candidates.ReadCitedTitlesAsync(Source(check), since, 5));
    }

    // After the report has expired the masked address is gone; whoever agreed to be contacted can still be recognised by the address that is kept.
    [FreeCheckMySqlFact]
    public async Task AnExpiredCheckShowsTheMaskOfAnAddressThatIsStillKept()
    {
        var check = await CompleteAsync();
        await check.ExecAsync("UPDATE free_checks SET expires_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);");
        while (await new FreeCheckEmailStore(check.Pool.Database).SweepAsync(default) > 0) { }
        Assert.Equal(("c***@example.test", "是，会一起删除"), ((await RunAsync(check.Link))[1][0], (await RunAsync(check.Link))[1][1]));
        await check.ExecAsync("UPDATE free_check_emails SET email = NULL WHERE check_id = UUID_TO_BIN(@id);");
        Assert.Equal(("已清空", "否"), ((await RunAsync(check.Link))[1][0], (await RunAsync(check.Link))[1][1]));
        Removed(await RunAsync(check.Link, check.Code));
    }

    // The operator tells the visitor whether a mail with the report exists. When nobody knows, both runs say so, and the deletion knows of a mail that went out after the listing.
    [FreeCheckMySqlFact]
    public async Task TheStateOfTheReportMailIsToldAsFarAsItIsKnown()
    {
        var check = await FinishedAsync();
        foreach (var (state, text) in new[]
        {
            ("status = 'waiting', lease_until = NULL, last_error_code = NULL", "还没有发出，删除后不会再发"),
            ("status = 'sending', lease_until = UTC_TIMESTAMP(6), last_error_code = NULL", "不确定，对方可能已经收到"),
            ("status = 'failed', report_token = NULL, lease_until = NULL, last_error_code = 'FREE_CHECK_EMAIL_UNCERTAIN'", "不确定，对方可能已经收到"),
            ("status = 'failed', report_token = NULL, lease_until = NULL, last_error_code = 'EMAIL_SEND_FAILED'", "发送失败，应该没有送达"),
        })
        {
            await check.ExecAsync($"UPDATE free_check_emails SET {state} WHERE check_id = UUID_TO_BIN(@id);");
            Assert.Equal(text, (await RunAsync(check.Link))[1][2]);
        }
        await check.ExecAsync("UPDATE free_check_emails SET status = 'sent', sent_at = UTC_TIMESTAMP(6), last_error_code = NULL WHERE check_id = UUID_TO_BIN(@id);");
        // No phone ever took a question of this one, so there is no list of copies to be kept.
        await check.ExecAsync("DELETE a FROM collector_app_device_attempts a JOIN collector_tasks t ON t.id = a.task_id WHERE t.run_id = UUID_TO_BIN(@run);");
        var done = await RunAsync(check.Link, check.Code);
        Removed(done);
        Assert.Equal("链接已经打不开。报告邮件：已经发出，收不回来。数据库日志、备份等其他副本，请按说明处理。", done[^1][1]);
    }

    // A later table with a foreign key that the script does not know: an error, and nothing is half removed.
    [FreeCheckMySqlFact]
    public async Task AnErrorHalfWayUndoesEverything()
    {
        var check = await FinishedAsync();
        await check.ExecAsync("""
            CREATE TABLE zz_free_check_delete_guard (prompt_id BINARY(16) NOT NULL PRIMARY KEY, CONSTRAINT fk_zz_free_check_delete_guard FOREIGN KEY (prompt_id) REFERENCES prompts (id));
            INSERT INTO zz_free_check_delete_guard SELECT id FROM prompts WHERE site_id = UUID_TO_BIN(@site) LIMIT 1;
            """);
        var (before, report) = (await CountsAsync(), await check.ReportAsync());
        var shown = Assert.Single(await RunAsync(check.Link, check.Code));
        Assert.Equal(Kept, shown[0]);
        Assert.Matches(new Regex("1451.*已全部撤销.*fk_zz_free_check_delete_guard", RegexOptions.CultureInvariant), shown[1]);
        Assert.Equal(before, await CountsAsync());
        Assert.Equal(report, await check.ReportAsync());
        await check.ExecAsync("DROP TABLE zz_free_check_delete_guard;");
        Removed(await RunAsync(check.Link, check.Code));
    }

    [FreeCheckMySqlFact]
    public async Task ADatabaseWithoutTheLaterMigrationsWorksToo()
    {
        var check = await FinishedAsync();
        var ids = await IdsAsync(check);
        await ExecAsync(cs, $"RENAME TABLE {string.Join(", ", Optional.Select(table => $"{table} TO {table}_put_away"))};");
        List<string[]> listed, done;
        try { (listed, done) = (await RunAsync(check.Link), await RunAsync(check.Link, check.Code)); }
        finally { await RestoreAsync(); }
        Assert.Equal((Listed, Done), (listed[^1][0], done[^1][0]));
        Assert.StartsWith("链接已经打不开。上面列出的副本", done[^1][1], StringComparison.Ordinal);
        Assert.Empty(await TracesAsync(ids));
    }

    [FreeCheckMySqlFact]
    public async Task OnlyACompleteReportLinkIsAccepted()
    {
        var token = FreeCheckDefinition.NewToken();
        foreach (var link in new[] { null, "", "https://site.example.test/check/", token[..63], token + "0", $"https://site.example.test/other/{token}", $"https://site.example.test/check/{token}。", token.ToUpperInvariant() + "A" })
        {
            var shown = Assert.Single(await RunAsync(link));
            Assert.Equal(Refused, shown[0]);
            Assert.Contains("不是完整的报告链接", shown[1], StringComparison.Ordinal);
        }
        foreach (var link in new[] { token, $" https://site.example.test/check/{token} ", $"https://site.example.test/check/{token}/", $"https://site.example.test/check/{token}?from=mail#top" })
            Assert.Contains("没有找到这份体检", Assert.Single(await RunAsync(link))[1], StringComparison.Ordinal);
    }
}
