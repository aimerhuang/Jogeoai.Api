using Jogeoai.Infrastructure;
using Jogeoai.Api.Mcp;
using Jogeoai.Domain;
using Jogeoai.Application;
using Jogeoai.Worker;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

public sealed partial class AppAnalyticsSqlTests
{
    [AppChannelMySqlFact]
    public Task HistoryRepairReusesHealthyFactsAndRestoresMissingArrivalWithoutCollectingAgain() =>
        PoolAsync(async (pool, seedTenant) =>
        {
            var (world, _) = await SeedWorldAsync(pool, await seedTenant());
            var ids = await SeedApiSamplesAsync(world);
            var store = new AnalyticsHistoryStore(world.Rig.Database);
            async Task<List<AnalyticsHistoryRow>> Inventory()
            {
                var rows = new List<AnalyticsHistoryRow>();
                await foreach (var row in store.AuditAsync(world.Tenant, world.Site, world.From, world.To))
                    rows.Add(row);
                return rows;
            }
            async Task<long> Count(string table) => await CountAsync(world.Cs,
                $"SELECT COUNT(*) FROM {table} WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", world.Tenant.ToString()));

            var worker = ReputationWorker(world);
            var baseline = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "baseline");
            Assert.Null(baseline.Job);
            Assert.Equal("completed", baseline.Batch.Status);
            Assert.Equal(3, baseline.Batch.ScannedChecks);
            Assert.Equal(2, (await worker.RunPassAsync()).Classified);
            // This published answer has an incompatible old judgment: only the real hash-valid unknown may carry over.
            await ExecAsync(world.Cs, "UPDATE reputation_check_sentiments SET input_hash=SHA2('stale',256) WHERE check_id=UUID_TO_BIN(@id);",
                ("@id", ids[0].ToString()));
            var tasks = await Count("collector_tasks");
            var credits = await Count("credit_ledger");
            var original = await Inventory();
            Assert.Equal(3, original.Count);
            Assert.All(original, row => Assert.Equal("ready", row.Detail));
            // Permanent observation exists while its derived fact is absent, with a valid completion proof.
            await ExecAsync(world.Cs, "UPDATE visibility_checks SET search_queries=JSON_ARRAY('bookkeeping tools') WHERE id=UUID_TO_BIN(@id);",
                ("@id", ids[0].ToString()));
            var missingQuery = (await Inventory()).Single(x => x.CheckId == ids[0]);
            Assert.Equal("available", missingQuery.Queries);
            Assert.Equal("needs_rebuild", missingQuery.QueryFacts);
            Assert.Equal("linked", missingQuery.CitationFacts);
            await ExecAsync(world.Cs, "DELETE FROM citation_classifications WHERE check_id=UUID_TO_BIN(@id);",
                ("@id", ids[0].ToString()));
            var missingClassification = (await Inventory()).Single(x => x.CheckId == ids[0]);
            Assert.Equal("linked", missingClassification.Sources);
            Assert.Equal("needs_rebuild", missingClassification.CitationFacts);
            await ExecAsync(world.Cs, "DELETE FROM check_detailed_completions WHERE check_id=UUID_TO_BIN(@id);",
                ("@id", ids[0].ToString()));
            await ExecAsync(world.Cs, "DELETE FROM analytics_check_arrivals WHERE check_id=UUID_TO_BIN(@id);",
                ("@id", ids[2].ToString()));
            var damaged = await Inventory();
            Assert.Equal("needs_rebuild", damaged.Single(x => x.CheckId == ids[0]).Detail);
            Assert.Equal("missing", damaged.Single(x => x.CheckId == ids[2]).Arrival);

            await Assert.ThrowsAsync<ArgumentException>(() => store.RepairAsync(Guid.NewGuid(), world.Site, world.From, world.To, "fixture"));
            var first = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "fixture");
            Assert.NotNull(first.Job);
            Assert.Equal(2, first.Job.ReusedChecks);
            Assert.Equal(1, first.Batch.RebuildChecks);
            Assert.Equal(1, first.Batch.QueuedChecks);
            Assert.Equal("rebuilding", first.Batch.Status);
            var replay = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "fixture");
            Assert.Equal(first.Job.JobId, replay.Job?.JobId);
            await AnalyzeAsync(world);
            // Analysis is done, but the rebuilt answer's judgment is not: the release waits instead of publishing half of it.
            var waiting = (await store.StatusAsync(world.Tenant, world.Site, "fixture"))!;
            Assert.Equal("awaiting_reputation", waiting.Batch.Status);
            Assert.NotNull(waiting.Notice);
            Assert.NotEqual(waiting.Batch.ReleaseId, await PublishedReleaseAsync(world));
            var pass = await worker.RunPassAsync();
            Assert.Equal(0, pass.Reused);
            Assert.Equal(1, pass.Classified);
            Assert.Equal(0, pass.NotMentioned);
            Assert.Equal("published", (await store.StatusAsync(world.Tenant, world.Site, "fixture"))!.Batch.Status);
            Assert.Equal(waiting.Batch.ReleaseId, await PublishedReleaseAsync(world));
            if (await CountAsync(world.Cs, "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name='reputation_check_sentiments' AND column_name='model_quote'") != 0)
                Assert.Equal(2, await CountAsync(world.Cs, "SELECT COUNT(*) FROM reputation_check_sentiments WHERE check_id=UUID_TO_BIN(@id) AND model_quote='保留判定依据'",
                    ("@id", ids[2].ToString())));
            var verify = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "verify");
            Assert.Null(verify.Job);
            Assert.Equal("completed", verify.Batch.Status);
            Assert.Equal(3, verify.Batch.ReadyChecks);
            var after = await Inventory();
            Assert.Equal(original.Select(x => x.CheckId), after.Select(x => x.CheckId));
            Assert.All(after, row =>
            {
                Assert.Equal("ready", row.Arrival);
                Assert.Equal("ready", row.Detail);
                Assert.False(row.NeedsRebuild);
                Assert.Equal(row.CheckId == ids[2] ? "unknown" : row.CheckId == ids[0] ? "positive" : "not_mentioned", row.Reputation);
            });
            var repaired = after.Single(x => x.CheckId == ids[0]);
            Assert.Equal("available", repaired.QueryFacts);
            Assert.Equal(1, repaired.QueryEvents);
            Assert.Equal("linked", repaired.CitationFacts);
            Assert.Equal(tasks, await Count("collector_tasks"));
            Assert.Equal(credits, await Count("credit_ledger"));

            var context = new DefaultHttpContext();
            context.Items[McpCallerContext.ItemKey] = new McpCallerContext(Guid.NewGuid(), world.Tenant, [world.Site]);
            var tools = new McpReadTools(world.Rig.Store, world.Analytics, new HttpContextAccessor { HttpContext = context }, NullLogger<McpReadTools>.Instance);
            var mcp = await tools.GetCollectionAnalytics(world.Site, "all", world.From.ToString("O"), world.To.ToString("O"));
            Assert.Equal(3L, mcp.Metrics.EligibleChecks);
            Assert.NotNull(mcp.AnswerCountsByChannel);
            Assert.Equal(2L, mcp.AnswerCountsByChannel["web"]);
            Assert.Equal(1L, mcp.AnswerCountsByChannel["api"]);
            Assert.Equal(1L, mcp.Reputation.Score.Classified);
            Assert.Equal(100d, mcp.Reputation.Score.Health);
            var api = await world.Analytics.OverviewAsync(world.Tenant, world.Site, new(CollectionScope: "all"), mcp.Window.SnapshotToken);
            Assert.Equal(api.Metrics.Visibility, mcp.Metrics.Visibility);
        });

    [AppChannelMySqlFact]
    public Task HistoryRepairResumesItsBatchRefusesSilentSiteRebuildAndKeepsPreviousFactsOfExhaustedChecks() =>
        PoolAsync(async (pool, seedTenant) =>
        {
            var (world, _) = await SeedWorldAsync(pool, await seedTenant());
            var ids = await SeedApiSamplesAsync(world);
            var store = new AnalyticsHistoryStore(world.Rig.Database);
            Assert.Equal("completed", (await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "baseline")).Batch.Status);
            await ReputationWorker(world).RunPassAsync();
            var previous = await PublishedReleaseAsync(world);
            // Only the derived query facts are missing; the old analysis and its completion proof stay valid.
            await ExecAsync(world.Cs, "UPDATE visibility_checks SET search_queries=JSON_ARRAY('bookkeeping tools') WHERE id=UUID_TO_BIN(@id);",
                ("@id", ids[0].ToString()));
            const string drift = "UPDATE analysis_releases SET extractor_version=CONCAT(extractor_version,'~') WHERE id=UUID_TO_BIN(@release);";
            await ExecAsync(world.Cs, drift, ("@release", previous.ToString()));
            var refused = await Assert.ThrowsAsync<AnalyticsHistoryException>(() =>
                store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "repair", new(SegmentSize: 1)));
            Assert.Equal("HISTORY_SITE_REBUILD_REQUIRED", refused.Code);
            var stopped = (await store.StatusAsync(world.Tenant, world.Site, "repair"))!.Batch;
            Assert.Equal("scanning", stopped.Status);
            Assert.Equal(3, stopped.ScannedChecks);
            Assert.Equal(1, stopped.RebuildChecks);
            Assert.Null(stopped.AnalysisJobId);
            var conflict = await Assert.ThrowsAsync<AnalyticsHistoryException>(() =>
                store.RepairAsync(world.Tenant, world.Site, world.From.AddHours(1), world.To, "repair"));
            Assert.Equal("HISTORY_BATCH_CONFLICT", conflict.Code);
            await ExecAsync(world.Cs, "UPDATE analysis_releases SET extractor_version=TRIM(TRAILING '~' FROM extractor_version) WHERE id=UUID_TO_BIN(@release);",
                ("@release", previous.ToString()));

            // The same key resumes after its cursor: nothing is scanned or counted twice.
            var first = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "repair", new(SegmentSize: 1));
            Assert.Equal(3, first.Batch.ScannedChecks);
            Assert.Equal(1, first.Batch.RebuildChecks);
            Assert.Equal("rebuilding", first.Batch.Status);
            Assert.NotNull(first.Job);
            Assert.Equal(previous, first.Batch.PreviousReleaseId);
            var release = first.Batch.ReleaseId!.Value;
            // The rebuilt answer exhausts its retries (as if the worker stopped after its fifth failure).
            await ExecAsync(world.Cs, "UPDATE analysis_check_work SET status='failed', attempt_count=5 WHERE release_id=UUID_TO_BIN(@release) AND check_id=UUID_TO_BIN(@id);",
                ("@release", release.ToString()), ("@id", ids[0].ToString()));
            var carried = await store.RepairAsync(world.Tenant, world.Site, world.From, world.To, "repair");
            Assert.Equal("published", carried.Batch.Status);
            Assert.Equal(1, carried.Batch.UnrecoverableChecks);
            Assert.Equal(1, carried.Batch.UnrecoverableByReason["ANALYSIS_RETRY_EXHAUSTED_PREVIOUS_KEPT"]);
            Assert.Equal(release, await PublishedReleaseAsync(world));
            var lost = new List<(Guid CheckId, string ReasonCode)>();
            await foreach (var item in store.UnrecoverableAsync(world.Tenant, world.Site, "repair")) lost.Add(item);
            Assert.Equal([(ids[0], "ANALYSIS_RETRY_EXHAUSTED_PREVIOUS_KEPT")], lost);
            var rows = new List<AnalyticsHistoryRow>();
            await foreach (var row in store.AuditAsync(world.Tenant, world.Site, world.From, world.To)) rows.Add(row);
            Assert.Equal(3, rows.Count);
            Assert.All(rows, row => Assert.Equal(release, row.ReleaseId));
            var kept = rows.Single(x => x.CheckId == ids[0]);
            // The previous analysis and judgment are carried over unchanged, so the query gap stays visible.
            Assert.Equal("ready", kept.Analysis);
            Assert.Equal("needs_rebuild", kept.QueryFacts);
            Assert.Equal("needs_rebuild", kept.Detail);
            Assert.Equal("positive", kept.Reputation);
            Assert.True(kept.NeedsRebuild);
            Assert.All(rows.Where(x => x.CheckId != ids[0]), row => Assert.False(row.NeedsRebuild));
            Assert.Equal(0, await CountAsync(world.Cs, "SELECT COUNT(*) FROM analysis_check_work WHERE release_id=UUID_TO_BIN(@release) AND status<>'completed';",
                ("@release", release.ToString())));
            var notPublishable = await Assert.ThrowsAsync<AnalyticsHistoryException>(() =>
                store.PublishAsync(world.Tenant, world.Site, "repair", true));
            Assert.Equal("HISTORY_BATCH_NOT_PUBLISHABLE", notPublishable.Code);
        });

    private static ReputationSentimentWorker ReputationWorker(World world)
    {
        var settings = StudioFakes.Of<IReputationClassifierSettings>((_, _) =>
            Task.FromResult<ResearchProviderConfiguration?>(new("openai-compatible", "fixture", "https://unused.invalid/", "unused", false, 30, 1)));
        var classifier = StudioFakes.Of<IReputationSentimentClassifier>((method, args) =>
        {
            if (method != nameof(IReputationSentimentClassifier.ClassifyAsync)) throw new InvalidOperationException(method);
            var input = (ReputationClassificationInput)args![0]!;
            var unknown = input.Answer.StartsWith(Competitor, StringComparison.Ordinal);
            return Task.FromResult(new ReputationClassification(unknown ? ReputationSentimentState.Unknown : ReputationSentimentState.Positive,
                0.8, unknown ? ReputationRules.LowConfidence : "PRAISE", null, null, [], ReputationRules.ClassifierVersion, "test",
                unknown ? "保留判定依据" : null));
        });
        return new ReputationSentimentWorker(new ReputationStore(world.Rig.Database), classifier, settings,
            Options.Create(new ReputationSentimentWorkerOptions { BatchSize = 10 }), NullLogger<ReputationSentimentWorker>.Instance);
    }

    private static async Task<Guid> PublishedReleaseAsync(World world)
    {
        await using var c = new MySqlConnector.MySqlConnection(world.Cs);
        await c.OpenAsync();
        await using var command = new MySqlConnector.MySqlCommand(
            "SELECT BIN_TO_UUID(published_release_id) FROM site_analysis_state WHERE site_id=UUID_TO_BIN(@site);", c);
        command.Parameters.AddWithValue("@site", world.Site.ToString());
        return Guid.Parse((string)(await command.ExecuteScalarAsync())!);
    }
}
