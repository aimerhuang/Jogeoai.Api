using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

[Collection("FreeCheck SQL")]
public sealed class FreeCheckReportSqlTests
{
    private static readonly FreeCheckInput Input = new("青山牌", "羽绒服", "白鹭牌");
    private sealed record Fixture(AppLeaseSqlTests.Pool Pool, FreeCheckCreated Created, Guid Run, Guid Site,
        AnalysisStore Analysis, FreeCheckReportService Reports)
    {
        internal Task<FreeCheckResult> Read(bool unlocked = false) => Reports.GetAsync(Created.Token, unlocked, default);
        internal Task<long> Snapshots() => Pool.CountAsync("SELECT COUNT(*) FROM analytics_snapshots WHERE site_id=UUID_TO_BIN(@id)", ("@id", Site.ToString()));
        internal async Task Deadline()
        {
            await Pool.ExecAsync("""
                UPDATE collector_tasks SET deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE run_id=UUID_TO_BIN(@run);
                UPDATE free_checks SET collect_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE run_id=UUID_TO_BIN(@run);
                """, ("@run", Run.ToString()));
            await FreeCheckFakes.ExpireAsync(Pool, Run);
        }

        internal async Task<AppLeasedTask> Collect(string answer)
        {
            const string platform = "doubao";
            var (node, _) = await Pool.NodeAsync("free-check");
            var binding = await Pool.BindAsync(node, "AI_Apps_4KB", platform);
            await Pool.AgePlatformAsync(platform, 600);
            // Put this fixture's first category prompt first among this tenant's rank-one tasks on repeat runs.
            await Pool.ExecAsync("""
                UPDATE collector_tasks SET created_at='2000-01-01' WHERE run_id=UUID_TO_BIN(@run) AND question_snapshot=@question;
                """, ("@run", Run.ToString()), ("@question", FreeCheckRules.Prompts(Input)[0]));
            var store = Pool.Store(FreeCheckDefinition.TenantId);
            var lease = await store.LeaseAsync(new AppLeaseCommand(node, binding, 90));
            var task = Assert.IsType<AppLeasedTask>(lease.Task);
            Assert.Equal((Run, Site, FreeCheckDefinition.TenantId), (task.RunId, task.SiteId, task.TenantId));
            Assert.Equal(FreeCheckRules.Prompts(Input)[0], task.QuestionText);
            Assert.Equal("held|10.000|0|0", await ItemAsync(Pool, task.CheckId));
            var result = await store.SubmitResultAsync(Result(node, task, answer: answer,
                citations: [new("产品参考", "测试来源", "https://example.test/detail", "cited")]));
            Assert.Equal((CollectorResultDisposition.Accepted, task.CheckId), (result.Disposition, result.CheckId));
            Assert.Equal("captured|10.000|1|0", await ItemAsync(Pool, task.CheckId));
            return task;
        }
    }

    private static async Task<Fixture> CreateAsync(int stallMinutes = 10, FreeCheckContact? contact = null)
    {
        var cs = FreeCheckStoreSqlTests.ConnectionString();
        var pool = new AppLeaseSqlTests.Pool(cs);
        var settings = Options.Create(new FreeCheckOptions
            { Enabled = true, DailyLimit = 10000, SentimentGraceMinutes = 5, StallMinutes = stallMinutes });
        var order = await new FreeCheckStore(pool.Database, settings, new FreeCheckFakes.Mail()).CreateAsync(Input, contact ?? FreeCheckFakes.Contact(), null, default);
        var ids = Assert.Single(await RowsAsync(cs, "SELECT BIN_TO_UUID(run_id), BIN_TO_UUID(site_id) FROM free_checks WHERE token_hash=@hash;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))));
        var analysis = new AnalysisStore(pool.Database);
        return new(pool, order, Guid.Parse(ids[0]!), Guid.Parse(ids[1]!), analysis,
            new FreeCheckReportService(pool.Database, new AnalyticsQueryStore(pool.Database, analysis), settings));
    }

    // PRD R1.10 / AC5: the link can be passed on, so whoever holds it sees the address only in its masked form. The page and the PDF print both times.
    [FreeCheckMySqlFact]
    public async Task TheResultHoldsTheMaskedAddressAndTheTimesOfTheCheck()
    {
        var (contact, before) = (FreeCheckFakes.Contact(), DateTimeOffset.UtcNow);
        var f = await CreateAsync(contact: contact);
        foreach (var unlocked in new[] { false, true })
        {
            var result = await f.Read(unlocked);
            Assert.Equal(new FreeCheckEmailDeliveryView("waiting", FreeCheckEmailRules.Mask(contact.Email)), result.EmailDelivery);
            Assert.DoesNotContain(contact.Email, JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
            Assert.InRange(result.RequestedAt, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
            Assert.Equal(f.Created.ExpiresAt, result.ExpiresAt, TimeSpan.FromMilliseconds(1));
        }
    }

    // A check from before this change asked other platforms and has no email row.
    [FreeCheckMySqlFact]
    public async Task AnOlderCheckKeepsItsPlatformsAndHasNoDelivery()
    {
        var f = await CreateAsync();
        await f.Pool.ExecAsync("""
            DELETE e FROM free_check_emails e JOIN free_checks f ON f.id = e.check_id WHERE f.run_id = UUID_TO_BIN(@run);
            UPDATE visibility_checks SET engine = 'kimi' WHERE run_id = UUID_TO_BIN(@run) AND engine = 'doubao';
            """, ("@run", f.Run.ToString()));
        var result = await f.Read();
        Assert.Equal(["deepseek", "tencent_yuanbao", "kimi"], result.Platforms.Select(platform => platform.Engine));
        Assert.Null(result.EmailDelivery);
        await f.Deadline();
    }

    // PRD AC5, a database that has 059 but not 096 yet: the form is closed and says why, and what exists stays readable. The email table is out of the way for
    // a moment; the other spelling of the host keeps this answer out of the cache the other cases use.
    [FreeCheckMySqlFact]
    public async Task Without096TheFormIsClosedAndExistingReportsStayReadable()
    {
        var cs = new MySqlConnectionStringBuilder(FreeCheckStoreSqlTests.ConnectionString());
        await using (var c = new MySqlConnection(cs.ConnectionString))
        {
            // Put back what an earlier run that was killed half-way left behind.
            await c.OpenAsync();
            if (await RowsAsync(cs.ConnectionString, "SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'free_check_emails_away';") is { Count: 1 })
                await ExecAsync(cs.ConnectionString, "RENAME TABLE free_check_emails_away TO free_check_emails;");
        }
        var f = await CreateAsync();
        cs.Server = cs.Server == "localhost" ? "127.0.0.1" : "localhost";
        var database = new MySqlDatabase(cs.ConnectionString);
        var settings = Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = 10000 });
        var store = new FreeCheckStore(database, settings, new FreeCheckFakes.Mail());
        await f.Pool.ExecAsync("RENAME TABLE free_check_emails TO free_check_emails_away;");
        try
        {
            var form = await store.AvailabilityAsync(null, default);
            Assert.Equal((false, "FREE_CHECK_SCHEMA_NOT_MIGRATED"), (form.Available, form.ReasonCode));
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, FreeCheckFakes.Contact(), null, default));
            Assert.Equal(("FREE_CHECK_SCHEMA_NOT_MIGRATED", 503), (refused.Code, refused.StatusCode));
            Assert.False(await new FreeCheckEmailStore(database).IsMigratedAsync(default));

            var reports = new FreeCheckReportService(database, new AnalyticsQueryStore(database, new AnalysisStore(database)), settings);
            var result = await reports.GetAsync(f.Created.Token, false, default);
            Assert.Equal(("generating", 9, null), (result.Status, result.TotalChecks, result.EmailDelivery));
            await store.ClaimAsync(f.Created.Token, Guid.NewGuid(), default);
            // Without 096 there is no column for the first view either, so opening a finished report writes nothing.
            await f.Pool.ExecAsync("UPDATE free_checks SET ready_at = UTC_TIMESTAMP(6) WHERE run_id = UUID_TO_BIN(@run);", ("@run", f.Run.ToString()));
            await store.MarkViewedAsync(f.Created.Token, default);
            Assert.Equal(1, await f.Pool.CountAsync("SELECT COUNT(*) FROM free_checks WHERE run_id = UUID_TO_BIN(@run) AND first_viewed_at IS NULL", ("@run", f.Run.ToString())));
        }
        finally { await f.Pool.ExecAsync("RENAME TABLE free_check_emails_away TO free_check_emails;"); }
        await f.Deadline();
    }

    [FreeCheckMySqlFact]
    public async Task UnscheduledRunLeasesSettlesAnalyzesAndReturnsPartialReportWithLateSentiment()
    {
        var f = await CreateAsync();
        var pool = f.Pool;
        var visitor = await SeedTenantAsync(pool.Cs);
        var balanceBefore = await AccountAsync(pool, visitor);
        Assert.Equal(("generating", 0, f.Created.TotalChecks, null), await State());
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM site_analysis_state WHERE site_id=UUID_TO_BIN(@id)", ("@id", f.Site.ToString())));
        const string answer = "同类中，白鹭牌的设计轻便。青山牌很值得推荐，冬天保暖。";
        var task = await f.Collect(answer);
        Assert.Equal(("generating", 1, f.Created.TotalChecks, null), await State());
        // Result intake bootstrapped this order's first published subject revision without a scheduled plan or rebuild.
        Assert.Equal("1|published|1", await pool.RowAsync("""
            SELECT r.version, r.status, r.subject_config_version FROM site_analysis_state s JOIN analysis_releases r ON r.id=s.published_release_id
            WHERE s.site_id=UUID_TO_BIN(@id);
            """, ("@id", f.Site.ToString())));
        await f.Deadline();
        Assert.Equal(("generating", f.Created.TotalChecks, f.Created.TotalChecks, null), await State());
        Assert.Equal(0, await f.Snapshots());
        Assert.True(await f.Analysis.ProcessPendingAsync("free-check-analysis", 100) > 0);
        // No reputation worker has enqueued this answer yet. Collection/analysis completion starts the grace clock once.
        Assert.Equal(("generating", f.Created.TotalChecks, f.Created.TotalChecks, null), await State());
        Assert.Equal("1|1", await pool.RowAsync("SELECT collected_at IS NOT NULL, ready_at IS NULL FROM free_checks WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString())));
        Assert.Equal(0, await f.Snapshots());
        await pool.ExecAsync("UPDATE free_checks SET collected_at=UTC_TIMESTAMP(6)-INTERVAL 6 MINUTE WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString()));
        var both = await Task.WhenAll(f.Read(), f.Read(true));
        var guest = Assert.IsType<FreeCheckReportView>(both[0].Report);
        var full = Assert.IsType<FreeCheckReportView>(both[1].Report);
        Assert.Null(guest.Sentiment);
        Assert.True(full.Partial);
        Assert.Equal(new FreeCheckComparison(1, 1, 1), full.Comparison);
        Assert.Equal(f.Created.TotalChecks - 1, full.Matrix.Count(cell => cell.Status == "not_collected"));
        // Question by question, the platforms in the order of the platform list.
        Assert.Equal(["doubao", "deepseek", "tencent_yuanbao"], both[0].Platforms.Select(platform => platform.Engine));
        Assert.Equal(Enumerable.Range(0, 3).SelectMany(index => both[0].Platforms.Select(platform => (index, platform.Engine))),
            full.Matrix.Select(cell => (cell.PromptIndex, cell.Engine)));
        var cell = Assert.Single(full.Matrix, c => c.Status == "done");
        Assert.Equal((0, "doubao", answer, 2), (cell.PromptIndex, cell.Engine, cell.Answer, cell.BrandRank));
        Assert.Equal("https://example.test/detail", Assert.Single(cell.Citations!).Url);
        Assert.All(guest.Matrix, c => { Assert.Null(c.Answer); Assert.Null(c.Citations); });
        var snapshotCount = await f.Snapshots();
        Assert.InRange(snapshotCount, 1, 2);
        Assert.Equal(answer, Assert.Single((await f.Read(true)).Report!.Matrix, c => c.Status == "done").Answer);
        Assert.Equal(snapshotCount, await f.Snapshots());
        Assert.Equal("1|1", await pool.RowAsync("SELECT ready_at IS NOT NULL, report_basis IS NOT NULL FROM free_checks WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString())));

        // Feed a deterministic classification to the real sentiment store after the grace window; no network service is used.
        var reputation = new ReputationStore(pool.Database);
        var scopedJob = new ReputationJobRequest();
        await reputation.CreateJobAsync(FreeCheckDefinition.TenantId, f.Site, $"free-check-{f.Run:N}", scopedJob);
        Assert.Null((await f.Read()).Report!.Sentiment);
        Assert.Equal(snapshotCount, await f.Snapshots());
        const string worker = "free-check-sentiment";
        var work = Assert.IsType<ReputationWorkLease>(await reputation.ClaimAsync(worker, true, TimeSpan.FromMinutes(1), 3));
        Assert.Equal(task.CheckId, work.CheckId);
        var classification = new ReputationClassification(ReputationSentimentState.Positive, .95, "EVIDENCE", 0, 2, [], ReputationRules.ClassifierVersion, "test");
        Assert.True(await reputation.CompleteAsync(work, worker, classification, new string('a', 64)));
        Assert.Equal(new FreeCheckSentiment(1, 0, 0, 1), (await f.Read()).Report!.Sentiment);
        Assert.Equal(snapshotCount + 1, await f.Snapshots());
        Assert.Equal(balanceBefore, await AccountAsync(pool, visitor));
        Assert.Equal(0, await pool.CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id=UUID_TO_BIN(@visitor)", ("@visitor", visitor.ToString())));
        Assert.Equal(2, await pool.CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id=UUID_TO_BIN(@tenant) AND monitoring_check_id=UUID_TO_BIN(@check) AND entry_type IN ('reserve','capture')",
            ("@tenant", FreeCheckDefinition.TenantId.ToString()), ("@check", task.CheckId.ToString())));

        async Task<(string, int, int, FreeCheckReportView?)> State()
        {
            var view = await f.Read();
            return (view.Status, view.CompletedChecks, view.TotalChecks, view.Report);
        }
    }

    [FreeCheckMySqlFact]
    public async Task StalledFailedTasksEndBeforeTheWindowWhileUntriedOrLeasedTasksKeepIt()
    {
        var f = await CreateAsync();
        var run = ("@run", (object?)f.Run.ToString());
        Task<long> Ended() => f.Pool.CountAsync(
            "SELECT COUNT(*) FROM collector_tasks WHERE run_id=UUID_TO_BIN(@run) AND deadline_at<=UTC_TIMESTAMP(6)", run);
        Task Idle(int minutes) => f.Pool.ExecAsync(
            $"UPDATE collector_tasks SET updated_at=UTC_TIMESTAMP(6)-INTERVAL {minutes} MINUTE WHERE run_id=UUID_TO_BIN(@run)", run);
        async Task StillWaiting()
        {
            Assert.Equal("generating", (await f.Read()).Status);
            Assert.Equal(0, await Ended());
        }

        // Every task failed on the devices that could try it, but the last activity is still recent.
        await f.Pool.ExecAsync("UPDATE collector_tasks SET status='retryable_failed', attempt_count=1 WHERE run_id=UUID_TO_BIN(@run)", run);
        await Idle(9);
        await StillWaiting();
        // Idle long enough, but one task was never attempted: a device may still collect it.
        await Idle(11);
        await f.Pool.ExecAsync("""
            UPDATE collector_tasks SET status='pending', attempt_count=0
            WHERE run_id=UUID_TO_BIN(@run) AND question_snapshot=@question AND platform_code='doubao'
            """, run, ("@question", FreeCheckRules.Prompts(Input)[0]));
        await StillWaiting();
        // The same task is now being collected under a live lease.
        await f.Pool.ExecAsync("""
            UPDATE collector_tasks SET status='leased', attempt_count=1, lease_owner='free-check-test', lease_until=UTC_TIMESTAMP(6)+INTERVAL 5 MINUTE
            WHERE run_id=UUID_TO_BIN(@run) AND question_snapshot=@question AND platform_code='doubao'
            """, run, ("@question", FreeCheckRules.Prompts(Input)[0]));
        await StillWaiting();
        // That attempt failed too. Nothing is in flight and nothing has happened for longer than StallMinutes.
        await f.Pool.ExecAsync("UPDATE collector_tasks SET status='retryable_failed', lease_owner=NULL, lease_until=NULL WHERE run_id=UUID_TO_BIN(@run)", run);
        await Idle(11);
        Assert.Equal("generating", (await f.Read()).Status);
        Assert.Equal(f.Created.TotalChecks, await Ended());
        // The original window is untouched; only the regular deadline pass closes the checks and the Run.
        Assert.Equal(1, await f.Pool.CountAsync(
            "SELECT COUNT(*) FROM free_checks WHERE run_id=UUID_TO_BIN(@run) AND collect_deadline_at>UTC_TIMESTAMP(6)+INTERVAL 60 MINUTE", run));
        await FreeCheckFakes.ExpireAsync(f.Pool, f.Run);
        var ready = await f.Read();
        Assert.Equal(("ready", f.Created.TotalChecks), (ready.Status, ready.CompletedChecks));
        Assert.True(ready.Report!.Partial);
        Assert.All(ready.Report.Matrix, cell => Assert.Equal("not_collected", cell.Status));
    }

    [FreeCheckMySqlFact]
    public async Task AStalledOrderWaitsForTheWindowWhenEarlyEndingIsSwitchedOff()
    {
        var f = await CreateAsync(stallMinutes: 0);
        var run = ("@run", (object?)f.Run.ToString());
        await f.Pool.ExecAsync("""
            UPDATE collector_tasks SET status='retryable_failed', attempt_count=1, updated_at=UTC_TIMESTAMP(6)-INTERVAL 60 MINUTE
            WHERE run_id=UUID_TO_BIN(@run)
            """, run);
        Assert.Equal("generating", (await f.Read()).Status);
        Assert.Equal(0, await f.Pool.CountAsync(
            "SELECT COUNT(*) FROM collector_tasks WHERE run_id=UUID_TO_BIN(@run) AND deadline_at<=UTC_TIMESTAMP(6)", run));
    }

    // PRD 4.4: the free check follows the same citation rule. The answer is not collected at once, not asked again and not charged.
    [FreeCheckMySqlFact]
    public async Task AnAnswerWithoutSourcesIsNotCollectedAndReleasesItsCredits()
    {
        var f = await CreateAsync();
        var (node, _) = await f.Pool.NodeAsync("free-check");
        var binding = await f.Pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        await f.Pool.AgePlatformAsync("doubao", 600);
        await f.Pool.ExecAsync("UPDATE collector_tasks SET created_at='2000-01-01' WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString()));
        var store = f.Pool.Store(FreeCheckDefinition.TenantId);
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 90))).Task!;
        Assert.Equal((f.Run, AppCitationRule.Current), (task.RunId, task.CitationRule));
        var result = await store.SubmitResultAsync(Result(node, task) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent });
        Assert.Equal((CollectorResultDisposition.Stale, CitationQualityRules.UnqualifiedReason), (result.Disposition, result.Reason));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|released", await f.Pool.RowAsync("""
            SELECT c.status, c.error_code, (SELECT status FROM monitoring_credit_items WHERE check_id=c.id) FROM visibility_checks c WHERE c.id=UUID_TO_BIN(@id);
            """, ("@id", task.CheckId.ToString())));
        Assert.Equal(1, (await f.Read()).CompletedChecks);
        await f.Deadline();
        var ready = await f.Read();
        Assert.Equal("ready", ready.Status);
        Assert.All(ready.Report!.Matrix, cell => Assert.Equal("not_collected", cell.Status));
    }

    [FreeCheckMySqlFact]
    public async Task AllMissedNeedsNoSnapshotAndExpiredReportsReturnGone()
    {
        var f = await CreateAsync();
        await f.Deadline();
        var ready = await f.Read();
        Assert.Equal(("ready", f.Created.TotalChecks), (ready.Status, ready.CompletedChecks));
        Assert.True(ready.Report!.Partial);
        Assert.Equal(new FreeCheckComparison(null, null, 0), ready.Report.Comparison);
        Assert.Null(ready.Report.Sentiment);
        Assert.All(ready.Report.Matrix, cell => Assert.Equal("not_collected", cell.Status));
        Assert.Equal(0, await f.Snapshots());
        await f.Pool.ExecAsync("UPDATE free_checks SET expires_at=UTC_TIMESTAMP(6) WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString()));
        var expired = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Read(true));
        Assert.Equal((410, "FREE_CHECK_EXPIRED"), (expired.StatusCode, expired.Code));
    }

    [FreeCheckMySqlFact]
    public async Task CompletedSentimentOrAnAbsent038SchemaCanFinishTheReport()
    {
        var f = await CreateAsync();
        var task = await f.Collect("青山牌很保暖。");
        await f.Deadline();
        await f.Analysis.ProcessPendingAsync("free-check-analysis", 100);
        var reputation = new ReputationStore(f.Pool.Database);
        Assert.Equal("generating", (await f.Read()).Status);
        var hasSentimentSchema = await reputation.SchemaReadyAsync();
        if (hasSentimentSchema)
        {
            await reputation.CreateJobAsync(FreeCheckDefinition.TenantId, f.Site, $"free-check-{f.Run:N}", new());
            var lease = Assert.IsType<ReputationWorkLease>(await reputation.ClaimAsync("free-check", true, TimeSpan.FromMinutes(1), 1));
            Assert.Equal(task.CheckId, lease.CheckId);
            var neutral = new ReputationClassification(ReputationSentimentState.Neutral, .95, "EVIDENCE", 0, 2, [], ReputationRules.ClassifierVersion, "test");
            Assert.True(await reputation.CompleteAsync(lease, "free-check", neutral, new string('a', 64)));
        }
        else
        {
            await f.Pool.ExecAsync("UPDATE free_checks SET collected_at=UTC_TIMESTAMP(6)-INTERVAL 6 MINUTE WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString()));
        }
        var ready = await f.Read();
        Assert.Equal("ready", ready.Status);
        Assert.Equal(new FreeCheckComparison(1, 0, 1), ready.Report!.Comparison);
        Assert.Equal(hasSentimentSchema ? new FreeCheckSentiment(0, 1, 0, 1) : null, ready.Report.Sentiment);
    }

    [FreeCheckMySqlFact]
    public async Task TerminalAnalysisFailureAndAnOversizedAnswerRemainReadableWithoutPublishingFalseZeroes()
    {
        var f = await CreateAsync();
        var answer = new string('x', AppResultRules.MaxAnswerBytes);
        var task = await f.Collect(answer);
        await f.Deadline();
        await f.Pool.ExecAsync("UPDATE analysis_check_work SET status='failed', attempt_count=1 WHERE check_id=UUID_TO_BIN(@check)", ("@check", task.CheckId.ToString()));
        Assert.Equal("generating", (await f.Read()).Status);
        await f.Pool.ExecAsync("UPDATE analysis_check_work SET attempt_count=5 WHERE check_id=UUID_TO_BIN(@check)", ("@check", task.CheckId.ToString()));
        var guest = (await f.Read()).Report!;
        Assert.Equal(new FreeCheckComparison(null, null, 0), guest.Comparison);
        Assert.Null(guest.Sentiment);
        Assert.Null(Assert.Single(guest.Matrix, c => c.Status == "done").Answer);
        var full = (await f.Read(true)).Report!;
        Assert.Equal(answer, Assert.Single(full.Matrix, c => c.Status == "done").Answer);
        Assert.Equal(guest.Comparison, (await f.Read()).Report!.Comparison);
        Assert.Equal(1, await f.Snapshots());
        Assert.InRange(await f.Pool.CountAsync("SELECT JSON_STORAGE_SIZE(report_json) FROM free_checks WHERE run_id=UUID_TO_BIN(@run)", ("@run", f.Run.ToString())), 1, 1048576);
    }
}
