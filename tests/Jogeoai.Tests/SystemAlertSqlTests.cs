using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.CollectionCoverageSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 系统告警（095）在隔离库 <c>jogeoai_system_alert_test</c>（已执行 001–095）上的写入、查询、处理与审计，以及回答分析重试耗尽时的记录。
/// 需要 <c>JOGEOAI_SYSTEM_ALERT_TEST_CONNECTION</c>；未配置时跳过，绝不连接业务库。本类独占该库的 system_alerts。
/// </summary>
public sealed class SystemAlertSqlTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static string Cs
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("JOGEOAI_SYSTEM_ALERT_TEST_CONNECTION")!;
            Assert.Equal("jogeoai_system_alert_test", new MySqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    private static async Task<SystemAlertStore> StoreAsync()
    {
        await ExecAsync(Cs, "DELETE FROM system_alerts;");
        return new SystemAlertStore(new MySqlDatabase(Cs), TestAudit.Writer);
    }

    private static SystemAlertSignal Signal(string code, string severity = SystemAlertValues.SeverityError)
        => new(SystemAlertValues.SourceApi, severity, code, "固定说明", "GET", "api/v1/x", severity == SystemAlertValues.SeverityError ? 500 : 400);

    private static SystemAlertBatchItem At(SystemAlertSignal signal, int minute, long count = 1)
        => new(signal, count, Start.AddMinutes(minute), Start.AddMinutes(minute));

    [SystemAlertDatabaseFact]
    public async Task ConcurrentWritersKeepOneRowAndLoseNoOccurrences()
    {
        var store = await StoreAsync();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(index => store.RecordAsync(At(Signal("SAME"), index % 10))));
        var row = Assert.Single((await store.ListAsync(new())).Items);
        Assert.Equal((100L, Start, Start.AddMinutes(9)), (row.Occurrences, row.FirstSeenAt, row.LastSeenAt));
        Assert.Equal((1L, 1L), ((await store.SummaryAsync()).OpenCount, (await store.SummaryAsync()).OpenErrorCount));
    }

    [SystemAlertDatabaseFact]
    public async Task AnOlderBatchAddsToTheCountButKeepsTheLatestDetails()
    {
        var store = await StoreAsync();
        var (older, newer) = (Guid.NewGuid(), Guid.NewGuid());
        await store.RecordAsync(At(Signal("A") with { TenantId = newer, Message = "新" }, 10));
        await store.RecordAsync(At(Signal("A") with { TenantId = older, Message = "旧" }, 5, 4));
        var row = Assert.Single((await store.ListAsync(new())).Items);
        Assert.Equal((5L, newer, "新", Start.AddMinutes(5), Start.AddMinutes(10)),
            (row.Occurrences, row.LastTenantId!.Value, row.Message, row.FirstSeenAt, row.LastSeenAt));
    }

    [SystemAlertDatabaseFact]
    public async Task ResolvingIsAuditedOnceAndOnlyALaterOccurrenceReopensIt()
    {
        var store = await StoreAsync();
        var actor = TestAudit.Actor(Guid.NewGuid());
        await store.RecordAsync(At(Signal("A"), 0, 3));
        var id = Assert.Single((await store.ListAsync(new())).Items).Id;

        var resolved = await store.SetStatusAsync(id, new("resolved", "  已修复  "), actor);
        Assert.Equal(("resolved", "已修复", actor.UserId), (resolved.Status, resolved.ResolutionNote, resolved.ResolvedBy!.UserId));
        await store.SetStatusAsync(id, new("resolved", "再来一次"), actor);
        Assert.Equal(0, (await store.SummaryAsync()).OpenCount);

        // Seen before it was resolved, written afterwards (still in another instance's buffer): stays resolved.
        await store.RecordAsync(At(Signal("A"), 1));
        Assert.Equal(("resolved", 4L), await StateAsync(store));
        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        await store.RecordAsync(new(Signal("A"), 1, later, later));
        Assert.Equal(("open", 5L), await StateAsync(store));

        await store.SetStatusAsync(id, new("resolved"), actor);
        var reopened = await store.SetStatusAsync(id, new("open", "仍有问题"), actor);
        Assert.Equal("open", reopened.Status);
        Assert.NotNull(reopened.ResolvedAt);
        var audit = await RowsAsync(Cs, """
            SELECT action, reason, JSON_UNQUOTE(JSON_EXTRACT(before_json, '$.status')), JSON_UNQUOTE(JSON_EXTRACT(after_json, '$.status'))
            FROM admin_audit_events WHERE target_type = 'system_alert' AND target_id = @id ORDER BY seq;
            """, ("@id", id.ToString()));
        Assert.Equal(["system_alert.resolve|已修复|open|resolved", "system_alert.resolve||open|resolved", "system_alert.reopen|仍有问题|resolved|open"],
            audit.Select(row => string.Join('|', row)));
    }

    [SystemAlertDatabaseFact]
    public async Task FiltersPagesAndValidation()
    {
        var store = await StoreAsync();
        for (var index = 0; index < 5; index++) // two of them share one timestamp: the sequence decides
            await store.RecordAsync(At(Signal($"E{index}", index % 2 == 0 ? "error" : "warning"), index == 4 ? 3 : index));
        await store.RecordAsync(At(new(SystemAlertValues.SourceAnalysis, "error", "ANALYSIS_ERROR"), 9));

        var codes = new List<string>();
        string? cursor = null;
        do
        {
            var page = await store.ListAsync(new(Cursor: cursor, Limit: 2));
            codes.AddRange(page.Items.Select(item => item.Code));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(["ANALYSIS_ERROR", "E4", "E3", "E2", "E1", "E0"], codes);
        Assert.Equal(["E3", "E1"], (await store.ListAsync(new(Severity: "warning"))).Items.Select(item => item.Code));
        Assert.Equal(["ANALYSIS_ERROR"], (await store.ListAsync(new(Source: "analysis"))).Items.Select(item => item.Code));
        Assert.Empty((await store.ListAsync(new(Status: "resolved"))).Items);
        Assert.Equal((6L, 4L), ((await store.SummaryAsync()).OpenCount, (await store.SummaryAsync()).OpenErrorCount));

        async Task Fails(string code, int status, Func<Task> action)
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
            Assert.Equal((code, status), (error.Code, error.StatusCode));
        }
        await Fails("INVALID_FILTER", 400, () => store.ListAsync(new(Status: "closed")));
        await Fails("INVALID_LIMIT", 400, () => store.ListAsync(new(Limit: 101)));
        await Fails("INVALID_CURSOR", 400, () => store.ListAsync(new(Cursor: "***")));
        await Fails("INVALID_ALERT_STATUS", 400, () => store.SetStatusAsync(Guid.NewGuid(), new("done"), TestAudit.Actor(Guid.NewGuid())));
        await Fails("SYSTEM_ALERT_NOT_FOUND", 404, () => store.SetStatusAsync(Guid.NewGuid(), new("open"), TestAudit.Actor(Guid.NewGuid())));
    }

    [SystemAlertDatabaseFact]
    public async Task WithoutTheTableRecordingIsSkippedAndTheEndpointsReportTheMigration()
    {
        var store = await StoreAsync();
        await ExecAsync(Cs, "RENAME TABLE system_alerts TO system_alerts_hidden;");
        try
        {
            Assert.False(await store.RecordAsync(At(Signal("A"), 0)));
            foreach (var action in new Func<Task>[] { () => store.ListAsync(new()), () => store.SummaryAsync(),
                         () => store.SetStatusAsync(Guid.NewGuid(), new("open"), TestAudit.Actor(Guid.NewGuid())) })
            {
                var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
                Assert.Equal((SystemAlertStore.SchemaNotMigratedCode, 503), (error.Code, error.StatusCode));
            }
        }
        finally { await ExecAsync(Cs, "RENAME TABLE system_alerts_hidden TO system_alerts;"); }
    }

    [SystemAlertDatabaseFact]
    public async Task OnlyTheFifthFailedAnalysisAttemptIsRecorded()
    {
        var tenant = Guid.NewGuid();
        try
        {
            await AnalysisWriteBackSqlTests.InsertTenantAsync(Cs, tenant, "system alert");
            var management = new ManagementStore(new MySqlDatabase(Cs));
            var brand = await management.CreateBrandAsync(tenant, new BrandWrite("Acme", $"{tenant:N}.alert.test", Description: "测试品牌提供设备与服务。"));
            var prompt = await management.CreatePromptAsync(tenant, brand.SiteId, new PromptWrite("best tools"));
            var run = await AnalysisWriteBackSqlTests.SeedRunAsync(Cs, tenant, brand.SiteId);
            var check = await AnalysisWriteBackSqlTests.SeedCheckAsync(Cs, new(tenant, brand.SiteId, run.Run, run.Cloro, prompt.PromptId, 1,
                "Acme answer.", [], "empty", []));
            // An unreadable configuration snapshot makes every attempt fail.
            await ExecAsync(Cs, "UPDATE analysis_releases SET subject_snapshot = '[1]' WHERE site_id = UUID_TO_BIN(@site);", ("@site", brand.SiteId.ToString()));
            var buffer = new SystemAlertBuffer();
            var analyzer = new AnalysisStore(new MySqlDatabase(Cs), null, buffer);
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                await ExecAsync(Cs, "UPDATE analysis_check_work SET updated_at = UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE WHERE check_id = UUID_TO_BIN(@check);",
                    ("@check", check.ToString()));
                await analyzer.ProcessPendingAsync("system-alert-test", 100);
                Assert.Equal($"failed|{attempt}", string.Join('|', (await RowsAsync(Cs,
                    "SELECT status, attempt_count FROM analysis_check_work WHERE check_id = UUID_TO_BIN(@check);", ("@check", check.ToString())))[0]));
                var recorded = buffer.Drain();
                if (attempt < 5) Assert.Empty(recorded);
                else
                {
                    var signal = Assert.Single(recorded).Signal;
                    Assert.Equal((SystemAlertValues.SourceAnalysis, "ANALYSIS_ERROR", tenant, brand.SiteId),
                        (signal.Source, signal.Code, signal.TenantId!.Value, signal.SiteId!.Value));
                }
            }
        }
        finally { await AppSiteTargetsSqlTests.DeleteTenantAsync(Cs, tenant); }
    }

    private static async Task<(string, long)> StateAsync(SystemAlertStore store)
    {
        var row = Assert.Single((await store.ListAsync(new())).Items);
        return (row.Status, row.Occurrences);
    }
}

/// <summary>需要系统告警隔离库的用例；未配置连接时跳过。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SystemAlertDatabaseFactAttribute : FactAttribute
{
    /// <summary>未配置连接时跳过。</summary>
    public SystemAlertDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_SYSTEM_ALERT_TEST_CONNECTION")))
            Skip = "需要隔离测试库 jogeoai_system_alert_test（已执行 001–095）；不能使用业务库。";
    }
}
