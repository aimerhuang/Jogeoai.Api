using System.Net;
using System.Text.RegularExpressions;
using Jogeoai.Api;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.FreeCheckFakes;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 报告邮件发送状态（迁移 096 的 free_check_emails）的 SQL 用例，以及没有人打开页面时从建单到发信的完整过程。体检一律经真实建单产生，
/// 时间用真实时钟；测试库里还有其他用例留下的行，所以只核对本用例建立的行。
/// </summary>
[Collection("FreeCheck SQL")]
public sealed class FreeCheckEmailStoreSqlTests : IAsyncLifetime
{
    private static readonly FreeCheckInput Input = new("青山牌", "羽绒服", "白鹭牌");
    private readonly List<Fixture> created = [];

    public Task InitializeAsync() => Task.CompletedTask;

    // Nothing stays behind for others on this database: a real service would mail an open row, and FreeCheckStoreSqlTests (whose clock runs
    // in 2040) expects its own check among the few oldest ones that are still to be archived.
    public async Task DisposeAsync()
    {
        foreach (var fixture in created)
        {
            await fixture.Store.FailAsync(fixture.Id, "TEST", default);
            await fixture.ExecAsync("UPDATE free_checks SET site_archived_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);");
        }
    }

    private sealed record Fixture(AppLeaseSqlTests.Pool Pool, FreeCheckEmailStore Store, IOptions<FreeCheckOptions> Options, FreeCheckCreated Order,
        string Email, string Ip, Guid Id, Guid Run)
    {
        internal Task ExecAsync(string sql) => Pool.ExecAsync(sql, ("@id", Id.ToString()), ("@run", Run.ToString()));

        internal Task SetAsync(string assignments) => ExecAsync($"UPDATE free_check_emails SET {assignments} WHERE check_id = UUID_TO_BIN(@id);");

        /// <summary>把提交日期改成 UTC 日期的前几天；体检和它的邮件行各存一份。</summary>
        internal Task SubmittedAsync(int daysAgo) => ExecAsync($"""
            UPDATE free_checks SET local_date = UTC_DATE() - INTERVAL {daysAgo} DAY WHERE id = UUID_TO_BIN(@id);
            UPDATE free_check_emails SET local_date = UTC_DATE() - INTERVAL {daysAgo} DAY WHERE check_id = UUID_TO_BIN(@id);
            """);

        internal Task DueAsync() => SetAsync("next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND");

        internal Task<string> ReadAsync(string columns) => Pool.RowAsync($"""
            SELECT {columns} FROM free_check_emails e JOIN free_checks f ON f.id = e.check_id WHERE e.check_id = UUID_TO_BIN(@id);
            """, ("@id", Id.ToString()));

        /// <summary>状态、次数、错误码，以及邮箱、令牌、租约、发送时间是否存在。</summary>
        internal Task<string> StateAsync() => ReadAsync(
            "e.status, e.attempt_count, COALESCE(e.last_error_code, '-'), e.email IS NOT NULL, e.report_token IS NOT NULL, e.lease_until IS NOT NULL, e.sent_at IS NOT NULL");

        internal async Task<long> SecondsUntilAsync(string column) => long.Parse(await ReadAsync($"TIMESTAMPDIFF(SECOND, UTC_TIMESTAMP(6), e.{column})"));

        internal async Task<FreeCheckEmailWork?> ListedAsync()
            => (await Store.ListDueAsync(100_000, default)).SingleOrDefault(work => work.CheckId == Id);

        internal async Task<bool> ClaimAsync(int leaseSeconds = 120)
        {
            var before = (await ListedAsync())?.AttemptCount;
            var attempt = await Store.TryClaimAsync(Id, TimeSpan.FromSeconds(leaseSeconds), default);
            // The claim itself says which attempt it is; that is the number the retry rule goes by.
            if (attempt is not null) Assert.Equal((await ReadAsync("e.attempt_count"), before + 1 ?? attempt), ($"{attempt}", attempt));
            return attempt is not null;
        }
    }

    private async Task<Fixture> CreateAsync(bool consent = false)
    {
        var pool = new AppLeaseSqlTests.Pool(FreeCheckStoreSqlTests.ConnectionString());
        var options = Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = 10000, SentimentGraceMinutes = 0 });
        var contact = Contact(consent);
        // A new address each time: one check a day is allowed per address.
        var ip = new IPAddress(Guid.NewGuid().ToByteArray()).ToString();
        var order = await new FreeCheckStore(pool.Database, options, new Mail()).CreateAsync(Input, contact, ip, default);
        var ids = (await RowsAsync(pool.Cs, "SELECT BIN_TO_UUID(id), BIN_TO_UUID(run_id) FROM free_checks WHERE token_hash = @hash;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))))[0];
        var fixture = new Fixture(pool, new FreeCheckEmailStore(pool.Database), options, order, contact.Email, ip, Guid.Parse(ids[0]!), Guid.Parse(ids[1]!));
        created.Add(fixture);
        // The row is due from the application clock's "now"; the database clock may be a moment behind.
        await fixture.DueAsync();
        return fixture;
    }

    [FreeCheckMySqlFact]
    public async Task TheMigrationIsDetected()
    {
        var cs = FreeCheckStoreSqlTests.ConnectionString();
        Assert.True(await new FreeCheckEmailStore(new MySqlDatabase(cs)).IsMigratedAsync(default));
        // The metadata database on the test server is readable and has no application tables.
        var empty = new MySqlConnectionStringBuilder(cs) { Database = "information_schema" }.ConnectionString;
        Assert.False(await new FreeCheckEmailStore(new MySqlDatabase(empty)).IsMigratedAsync(default));
    }

    [FreeCheckMySqlFact]
    public async Task AMailGoesFromWaitingThroughARetryToSent()
    {
        var f = await CreateAsync();
        var listed = Assert.IsType<FreeCheckEmailWork>(await f.ListedAsync());
        Assert.Equal((f.Id, f.Order.Token, f.Email, 0), (listed.CheckId, listed.Token, listed.Email, listed.AttemptCount));
        Assert.Equal(f.Order.ExpiresAt, listed.ExpiresAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(TimeSpan.Zero, listed.ExpiresAt.Offset);

        // Still generating: looked at again later, and that is not an attempt.
        await f.Store.PostponeAsync(f.Id, TimeSpan.FromSeconds(30), default);
        Assert.InRange(await f.SecondsUntilAsync("next_attempt_at"), 25, 30);
        Assert.Null(await f.ListedAsync());
        Assert.False(await f.ClaimAsync());
        Assert.Equal("waiting|0|-|1|1|0|0", await f.StateAsync());

        await f.DueAsync();
        Assert.True(await f.ClaimAsync());
        Assert.Equal("sending|1|-|1|1|1|0", await f.StateAsync());
        Assert.InRange(await f.SecondsUntilAsync("lease_until"), 115, 120);
        Assert.Null(await f.ListedAsync());
        Assert.False(await f.ClaimAsync());
        await f.Store.PostponeAsync(f.Id, TimeSpan.FromDays(1), default);
        Assert.InRange(await f.SecondsUntilAsync("next_attempt_at"), -60, 0);

        // The delivery failed. An instance that listed the row earlier can neither claim it now nor bring the retry forward.
        await f.Store.RetryAsync(f.Id, "EMAIL_SEND_FAILED", TimeSpan.FromMinutes(5), default);
        Assert.Equal("waiting|1|EMAIL_SEND_FAILED|1|1|0|0", await f.StateAsync());
        Assert.False(await f.ClaimAsync());
        await f.Store.PostponeAsync(f.Id, TimeSpan.FromSeconds(30), default);
        Assert.InRange(await f.SecondsUntilAsync("next_attempt_at"), 290, 300);

        await f.DueAsync();
        Assert.Equal(1, (await f.ListedAsync())!.AttemptCount);
        Assert.True(await f.ClaimAsync());
        await f.Store.MarkSentAsync(f.Id, default);
        Assert.Equal("sent|2|-|0|0|0|1", await f.StateAsync());
        Assert.InRange(await f.SecondsUntilAsync("sent_at"), -10, 0);

        // Sent is final.
        await f.DueAsync();
        Assert.Null(await f.ListedAsync());
        Assert.False(await f.ClaimAsync());
        await f.Store.RetryAsync(f.Id, "LATE", TimeSpan.Zero, default);
        await f.Store.FailAsync(f.Id, "LATE", default);
        await f.Store.MarkSentAsync(f.Id, default);
        Assert.Equal("sent|2|-|0|0|0|1", await f.StateAsync());
    }

    [FreeCheckMySqlFact]
    public async Task OnlyAClaimedMailCanBecomeSentOrReturnToTheQueue()
    {
        var f = await CreateAsync();
        await f.Store.MarkSentAsync(f.Id, default);
        await f.Store.RetryAsync(f.Id, "EMAIL_SEND_FAILED", TimeSpan.FromHours(1), default);
        Assert.Equal("waiting|0|-|1|1|0|0", await f.StateAsync());
        Assert.NotNull(await f.ListedAsync());
    }

    [FreeCheckMySqlFact]
    public async Task ExactlyOneOfEightConcurrentClaimsWins()
    {
        var f = await CreateAsync();
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => f.ClaimAsync())));
        Assert.Equal(1, claims.Count(claimed => claimed));
        Assert.Equal("sending|1|-|1|1|1|0", await f.StateAsync());
    }

    // PRD R1.9: the token goes with every end, the address too unless the visitor agreed to be contacted.
    [FreeCheckMySqlFact]
    public async Task EveryEndClearsTheTokenAndKeepsTheAddressOnlyWithConsent()
    {
        foreach (var consent in new[] { false, true })
        {
            var kept = consent ? "1" : "0";
            var sent = await CreateAsync(consent);
            Assert.True(await sent.ClaimAsync());
            await sent.Store.MarkSentAsync(sent.Id, default);
            Assert.Equal($"sent|1|-|{kept}|0|0|1", await sent.StateAsync());

            var waiting = await CreateAsync(consent);
            await waiting.Store.FailAsync(waiting.Id, "FREE_CHECK_NOT_FOUND", default);
            Assert.Equal($"failed|0|FREE_CHECK_NOT_FOUND|{kept}|0|0|0", await waiting.StateAsync());

            var sending = await CreateAsync(consent);
            Assert.True(await sending.ClaimAsync());
            await sending.Store.FailAsync(sending.Id, "EMAIL_SEND_FAILED", default);
            Assert.Equal($"failed|1|EMAIL_SEND_FAILED|{kept}|0|0|0", await sending.StateAsync());
            Assert.False(await sending.ClaimAsync());
            if (consent) Assert.Equal(sending.Email, await sending.ReadAsync("e.email"));
        }
    }

    [FreeCheckMySqlFact]
    public async Task TheOldestDueRowsComeFirst()
    {
        var rows = new[] { await CreateAsync(), await CreateAsync(), await CreateAsync() };
        // Older than anything else in this database.
        foreach (var (row, day) in rows.Zip([2, 3, 1])) await row.SetAsync($"next_attempt_at = '2001-01-0{day}'");
        Assert.Equal([rows[2].Id, rows[0].Id], (await rows[0].Store.ListDueAsync(2, default)).Select(work => work.CheckId));
    }

    [FreeCheckMySqlFact]
    public async Task TheSweepEndsAbandonedAndExpiredMailsAndRemovesPersonalDataInTime()
    {
        const string columns = "e.status, COALESCE(e.last_error_code, '-'), e.email IS NOT NULL, e.report_token IS NOT NULL, e.email_masked IS NOT NULL, e.email_key IS NOT NULL, f.client_key IS NOT NULL";
        // One sweep takes at most 500 rows of a kind: what other cases left behind must not take the places of the rows below.
        var backlog = new FreeCheckEmailStore(new MySqlDatabase(FreeCheckStoreSqlTests.ConnectionString()));
        while (await backlog.SweepAsync(default) > 0) { }
        var abandoned = await CreateAsync();
        Assert.True(await abandoned.ClaimAsync(0));
        var delivering = await CreateAsync();
        Assert.True(await delivering.ClaimAsync());
        var expired = await CreateAsync();
        await expired.ExecAsync("UPDATE free_checks SET expires_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);");
        var waiting = await CreateAsync();
        await waiting.SubmittedAsync(1);
        async Task<Fixture> SentAsync(string assignments)
        {
            var f = await CreateAsync(consent: true);
            Assert.True(await f.ClaimAsync());
            await f.Store.MarkSentAsync(f.Id, default);
            await f.SetAsync(assignments);
            return f;
        }
        var old = await SentAsync($"created_at = UTC_TIMESTAMP(6) - INTERVAL {FreeCheckEmailRules.ContactRetentionDays} DAY");
        await old.SubmittedAsync(2);
        var retained = await SentAsync($"created_at = UTC_TIMESTAMP(6) - INTERVAL {FreeCheckEmailRules.ContactRetentionDays - 1} DAY");
        // The mail may still be waiting after two days, for example while the mail settings are missing.
        var unsent = await CreateAsync();
        await unsent.SubmittedAsync(2);
        // A check from before migration 096 has no mail, and its brand may be archived already.
        var legacy = await CreateAsync();
        await legacy.SubmittedAsync(2);
        await legacy.ExecAsync("""
            DELETE FROM free_check_emails WHERE check_id = UUID_TO_BIN(@id);
            UPDATE free_checks SET site_archived_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);
            """);

        var changed = await abandoned.Store.SweepAsync(default);
        // Of this case alone: the abandoned mail, the expired one twice (status, masked address), the old one three times (address, both day keys),
        // the unsent one twice (both day keys) and the one without a mail.
        Assert.True(changed >= 9, $"{changed} rows changed");
        // Whether an abandoned delivery arrived is unknown, so it is never repeated.
        Assert.Equal("failed|FREE_CHECK_EMAIL_UNCERTAIN|0|0|1|1|1", await abandoned.ReadAsync(columns));
        Assert.Equal("sending|-|1|1|1|1|1", await delivering.ReadAsync(columns));
        Assert.Equal("failed|FREE_CHECK_EXPIRED|0|0|0|1|1", await expired.ReadAsync(columns));
        // Yesterday (UTC) can still be today somewhere; the quota keys of that day stay.
        Assert.Equal("waiting|-|1|1|1|1|1", await waiting.ReadAsync(columns));
        Assert.Equal("sent|-|0|0|1|0|0", await old.ReadAsync(columns));
        Assert.Equal("sent|-|1|0|1|1|1", await retained.ReadAsync(columns));
        Assert.Equal("waiting|-|1|1|1|0|0", await unsent.ReadAsync(columns));
        Assert.Equal("1", await legacy.Pool.RowAsync("SELECT client_key IS NULL FROM free_checks WHERE id = UUID_TO_BIN(@id);", ("@id", legacy.Id.ToString())));

        // The sweep comes to an end and changes nothing twice.
        while (await abandoned.Store.SweepAsync(default) > 0) { }
        Assert.Equal("sending|-|1|1|1|1|1", await delivering.ReadAsync(columns));
        Assert.Equal("waiting|-|1|1|1|1|1", await waiting.ReadAsync(columns));
        // Today's address still counts.
        var store = new FreeCheckStore(delivering.Pool.Database, delivering.Options, new Mail());
        Assert.Equal("FREE_CHECK_IP_LIMIT", (await store.AvailabilityAsync(delivering.Ip, default)).ReasonCode);
    }

    private sealed class Renderer : IFreeCheckPdfRenderer
    {
        internal static readonly byte[] Pdf = [37, 80, 68, 70];
        internal List<(FreeCheckResult Result, string Url)> Calls { get; } = [];

        public byte[] Render(FreeCheckResult result, string reportUrl)
        {
            Calls.Add((result, reportUrl));
            return Pdf;
        }
    }

    private sealed class Settled : IFreeCheckInsightService
    {
        public Task<bool> EnsureAsync(Guid checkId, FreeCheckResult result, CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>真实的发送状态与报告读取，只有发信和 PDF 是替身。先把其他用例留下的行推到以后，一轮里只处理本用例的体检。</summary>
    private sealed class Mailer
    {
        private readonly Fixture fixture;
        private readonly FreeCheckEmailService service;
        internal Mail Mail { get; } = new();
        internal Renderer Renderer { get; } = new();
        internal AdminUsersSql.CapturingLogger<FreeCheckEmailService> Log { get; } = new();
        internal AnalysisStore Analysis { get; }

        internal Mailer(Fixture fixture)
        {
            this.fixture = fixture;
            Analysis = new AnalysisStore(fixture.Pool.Database);
            var reports = new FreeCheckReportService(fixture.Pool.Database, new AnalyticsQueryStore(fixture.Pool.Database, Analysis), fixture.Options);
            service = new(fixture.Store, reports, new Settled(), Renderer, Mail, new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), Log);
        }

        internal async Task CycleAsync()
        {
            await fixture.ExecAsync("""
                UPDATE free_check_emails SET next_attempt_at = IF(check_id = UUID_TO_BIN(@id), UTC_TIMESTAMP(6) - INTERVAL 1 SECOND,
                  GREATEST(next_attempt_at, UTC_TIMESTAMP(6) + INTERVAL 1 DAY))
                WHERE status = 'waiting';
                """);
            await service.RunCycleAsync(default);
        }
    }

    // AC1 without answers: the page is never opened. The service's own reads end the stalled collection, and the visitor hears about it once.
    [FreeCheckMySqlFact]
    public async Task ACheckNobodyWatchesEndsInOneHonestMailWhenNothingWasCollected()
    {
        var f = await CreateAsync();
        var mailer = new Mailer(f);
        await mailer.CycleAsync();
        Assert.Equal("waiting|0|-|1|1|0|0", await f.StateAsync());
        Assert.InRange(await f.SecondsUntilAsync("next_attempt_at"), 25, 30);

        // Every device that could try the tasks has failed, and nothing has happened since.
        await f.ExecAsync("""
            UPDATE collector_tasks SET status = 'retryable_failed', attempt_count = 1, updated_at = UTC_TIMESTAMP(6) - INTERVAL 11 MINUTE
            WHERE run_id = UUID_TO_BIN(@run);
            """);
        await mailer.CycleAsync();
        Assert.Empty(mailer.Mail.Sent);
        await FreeCheckFakes.ExpireAsync(f.Pool, f.Run);
        await mailer.CycleAsync();
        await mailer.CycleAsync();

        var sent = Assert.Single(mailer.Mail.Sent);
        Assert.Equal(("no_answer", f.Email, $"https://site.example.test/check/{f.Order.Token}"), (sent.Kind, sent.Email, sent.Url));
        Assert.Equal(f.Order.ExpiresAt, sent.ExpiresAt, TimeSpan.FromMilliseconds(1));
        Assert.Empty(mailer.Renderer.Calls);
        Assert.Equal("sent|1|-|0|0|0|1", await f.StateAsync());
        // Finished without a reader: the funnel must not count this as an opened report.
        Assert.Equal("1|0", await f.ReadAsync("f.ready_at IS NOT NULL, f.first_viewed_at IS NOT NULL"));
        AssertCleanLog(mailer, f);
    }

    // AC1 with an answer: one mail with the PDF, made from the visitor's view.
    [FreeCheckMySqlFact]
    public async Task ACheckNobodyWatchesEndsInOneMailWithAPdfWhenAnAnswerWasCollected()
    {
        var f = await CreateAsync(consent: true);
        await CollectOneAnswerAsync(f);
        await f.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);");
        await FreeCheckFakes.ExpireAsync(f.Pool, f.Run);
        var mailer = new Mailer(f);
        await mailer.CycleAsync();
        // Collected, but not analysed yet.
        Assert.Equal(0, mailer.Mail.Attempts);
        Assert.True(await mailer.Analysis.ProcessPendingAsync("free-check-email", 100) > 0);
        await mailer.CycleAsync();
        await mailer.CycleAsync();

        var sent = Assert.Single(mailer.Mail.Sent);
        Assert.Equal(("report", f.Email, $"https://site.example.test/check/{f.Order.Token}"), (sent.Kind, sent.Email, sent.Url));
        Assert.Same(Renderer.Pdf, sent.Pdf);
        var (result, url) = Assert.Single(mailer.Renderer.Calls);
        Assert.Equal((sent.Url, false, "ready"), (url, result.Unlocked, result.Status));
        var answered = Assert.Single(result.Report!.Matrix, cell => cell.Status == "done");
        Assert.NotNull(answered.Summary);
        // The full text and the sources stay behind the registration.
        Assert.Equal((null, null, null), (answered.Answer, answered.Citations, answered.SourcesWithoutUrl));
        Assert.Equal("sent|1|-|1|0|0|1", await f.StateAsync());
        Assert.Equal("1|0", await f.ReadAsync("f.ready_at IS NOT NULL, f.first_viewed_at IS NOT NULL"));
        AssertCleanLog(mailer, f);
    }

    private static async Task CollectOneAnswerAsync(Fixture f)
    {
        var (node, _) = await f.Pool.NodeAsync("free-check-email");
        var binding = await f.Pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        await f.Pool.AgePlatformAsync("doubao", 600);
        // First among this tenant's rank-one tasks, whatever other cases left in the queue.
        await f.ExecAsync("UPDATE collector_tasks SET created_at = '1999-01-01' WHERE run_id = UUID_TO_BIN(@run) AND platform_code = 'doubao' AND fair_rank = 1;");
        var store = f.Pool.Store(FreeCheckDefinition.TenantId);
        var task = Assert.IsType<AppLeasedTask>((await store.LeaseAsync(new AppLeaseCommand(node, binding, 90))).Task);
        Assert.Equal(f.Run, task.RunId);
        var result = await store.SubmitResultAsync(Result(node, task, answer: "同类中，白鹭牌的设计轻便。青山牌很值得推荐，冬天保暖。",
            citations: [new("产品参考", "测试来源", "https://example.test/detail", "cited")]));
        Assert.Equal(CollectorResultDisposition.Accepted, result.Disposition);
    }

    private static void AssertCleanLog(Mailer mailer, Fixture f)
    {
        var entry = Assert.Single(mailer.Log.Entries);
        Assert.Equal((LogLevel.Information, 4403), (entry.Level, entry.EventId.Id));
        Assert.Contains(f.Id.ToString(), entry.Text, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex($"@|://|{f.Order.Token}", RegexOptions.CultureInvariant), entry.Text);
    }
}
