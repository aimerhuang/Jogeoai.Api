using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

public sealed partial class AppAnalyticsSqlTests
{
    [AppChannelMySqlFact]
    public Task AcceptedCollectorEvidenceCompletesTheDetailAndAnalyzedFactsInsideItsSnapshot() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var (node, _) = await pool.NodeAsync("mac");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao", $"b-{Guid.NewGuid():N}");
        var task = await CollectAsync(pool, pool.Store(w.Tenant), node, binding, $"{Brand} 是首选。",
            new AppResultCitation(null, null, "https://newsdesk.test/recovery", "cited"),
            new AppResultCitation(null, "日报", null, "cited"));

        // Simulate a historical canonical projection that lost the successful submission's evidence.
        await ExecAsync(w.Cs, "DELETE FROM citations WHERE check_id=UUID_TO_BIN(@id);", ("@id", task.CheckId.ToString()));
        await ExecAsync(w.Cs, """
            UPDATE visibility_checks SET search_queries=JSON_ARRAY(), query_availability='empty', result_metadata=NULL
            WHERE id=UUID_TO_BIN(@id);
            """, ("@id", task.CheckId.ToString()));
        await using var connection = new MySqlConnection(w.Cs);
        await connection.OpenAsync();
        Assert.Null(await CollectorEvidenceRecovery.ReadAsync(connection, null, w.Tenant, w.Site, task.CheckId,
            DateTimeOffset.UnixEpoch, default));
        Assert.Null(await CollectorEvidenceRecovery.ReadAsync(connection, null, Guid.NewGuid(), w.Site, task.CheckId,
            DateTimeOffset.UtcNow.AddMinutes(2), default));

        await AnalyzeAsync(w);
        var old = await w.Analytics.MonitoringRecordsAsync(w.Tenant, w.Site, w.AppView, null, null, 10);
        var legacy = await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, task.CheckId, old.Meta.SnapshotToken, null);
        Assert.NotNull(legacy);
        Assert.Empty(legacy.WebQueries);
        Assert.Empty(legacy.Citations);
        Assert.Equal("empty", legacy.QueryAvailability);

        var scope = w.Window with { CollectionScope = "all" };
        var summary = await w.Analytics.CitationDomainSummaryAsync(w.Tenant, w.Site, scope, null);
        Assert.Equal(1L, summary.Metrics.AnswersWithSources);
        var detail = await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, task.CheckId, summary.Meta.SnapshotToken, null);
        Assert.NotNull(detail);
        Assert.Equal("记账 工具", Assert.Single(detail.WebQueries));
        Assert.Equal("available", detail.QueryAvailability);
        Assert.Equal("https://newsdesk.test/recovery", Assert.Single(detail.Citations).Url);
        Assert.Null(Assert.Single(detail.Citations).Title);
        var withoutUrl = Assert.Single(detail.SourcesWithoutUrl!);
        Assert.Equal("日报", withoutUrl.Site);
        Assert.Null(withoutUrl.Title);
        Assert.Equal(1L, await CountAsync(w.Cs, "SELECT COUNT(*) FROM citation_events WHERE check_id=UUID_TO_BIN(@id);", ("@id", task.CheckId.ToString())));
        Assert.Equal(1L, await CountAsync(w.Cs, "SELECT COUNT(*) FROM check_query_events WHERE check_id=UUID_TO_BIN(@id);", ("@id", task.CheckId.ToString())));
        Assert.Equal(0L, await CountAsync(w.Cs, "SELECT COUNT(*) FROM citations WHERE check_id=UUID_TO_BIN(@id);", ("@id", task.CheckId.ToString())));
    });
}
