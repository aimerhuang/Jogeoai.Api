using System.Diagnostics.CodeAnalysis;
using Jogeoai.Api;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.AuthLoginThrottleTests;
using static Jogeoai.Tests.FreeCheckFakes;

namespace Jogeoai.Tests;

/// <summary>体检报告邮件后台服务的全部分支：用内存替身，不连数据库，也不发信。每个用例结束时核对日志里没有邮箱、令牌、链接或异常消息。</summary>
public sealed class FreeCheckEmailServiceTests : IDisposable
{
    private const string Secret = "secret-detail";
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Pdf = [1, 2, 3];
    private readonly ManualTimeProvider clock = new(Start);
    private readonly AdminUsersSql.CapturingLogger<FreeCheckEmailService> log = new();
    private readonly Mail mail = new();
    private readonly Reports reports = new();
    private readonly Insights insights = new();
    private readonly Renderer renderer = new();
    private readonly ApplicationLifetime lifetime = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly MemoryStore store;

    public FreeCheckEmailServiceTests() => store = new(clock);

    public void Dispose()
    {
        foreach (var (_, _, text) in log.Entries)
        {
            Assert.DoesNotContain("@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("://", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.All(store.Rows, row => Assert.DoesNotContain(row.Work.Token, text, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task NothingHappensBeforeTheMigration()
    {
        store.Migrated = false;
        Add(Answered);
        await Service().RunCycleAsync(default);
        Assert.Equal(["IsMigrated"], store.Calls.Select(call => call.Operation));
        Assert.Empty(reports.Reads);
        Assert.Empty(log.Entries);
    }

    // PRD R1.3: nobody has the page open; the service itself keeps reading the report until it is ready and then sends it once.
    [Fact]
    public async Task AReportNobodyWatchesIsReadUntilItIsReadyAndMailedOnceWithItsPdf()
    {
        var report = Generating;
        var row = Add(() => report());
        var service = Service();
        await service.RunCycleAsync(default);
        Assert.Equal(("waiting", 0, clock.GetUtcNow().AddSeconds(30)), (row.Status, row.Work.AttemptCount, row.Due));
        await service.RunCycleAsync(default);
        Assert.Single(reports.Reads);

        clock.Advance(TimeSpan.FromSeconds(30));
        report = Answered;
        await service.RunCycleAsync(default);
        var sent = Assert.Single(mail.Sent);
        Assert.Equal(("report", row.Work.Email, $"https://site.example.test/check/{row.Work.Token}", row.Work.ExpiresAt), (sent.Kind, sent.Email, sent.Url, sent.ExpiresAt));
        Assert.Same(Pdf, sent.Pdf);
        Assert.Equal(sent.Url, Assert.Single(renderer.Calls).Url);
        // The full answers are read once, for the interpretation. The attachment gets the visitor's view, read again after it.
        Assert.Equal([false, false, true, false], reports.Reads.Select(read => read.Unlocked));
        Assert.Equal([row.Work.CheckId], insights.Calls);
        Assert.Equal(("sent", 1), (row.Status, row.Work.AttemptCount));
        var entry = Assert.Single(log.Entries);
        Assert.Equal((LogLevel.Information, 4403, "FreeCheckEmailSent"), (entry.Level, entry.EventId.Id, entry.EventId.Name));
        Assert.StartsWith($"FreeCheckEmailSent check={row.Work.CheckId} |", entry.Text);

        clock.Advance(TimeSpan.FromHours(1));
        await service.RunCycleAsync(default);
        Assert.Single(mail.Sent);
    }

    // PRD R6.1: the mail waits for the interpretation, and the PDF shows it.
    [Fact]
    public async Task TheReportIsInterpretedBeforeItIsRendered()
    {
        var insight = new FreeCheckInsight("认可保暖。", [], [], [], [], [], [], 0, []);
        var report = Answered();
        var row = Add(() => report);
        insights.Body = _ =>
        {
            Assert.Equal("waiting", row.Status);
            Assert.Empty(renderer.Calls);
            report = report with { Insight = insight, InsightStatus = "ready" };
            return Task.FromResult(true);
        };
        await Service().RunCycleAsync(default);
        Assert.Same(insight, Assert.Single(renderer.Calls).Result.Insight);
        Assert.Equal("sent", row.Status);
    }

    // Another instance is writing it, or the second attempt is due soon. The row stays due, so that the instance that writes it can send the mail at once.
    [Fact]
    public async Task AnInterpretationThatIsNotReadyKeepsTheMailWaitingWithoutCostingAnAttempt()
    {
        var row = Add(Answered);
        var settled = false;
        insights.Body = _ => Task.FromResult(settled);
        var service = Service();
        await service.RunCycleAsync(default);
        Assert.Equal(("waiting", 0, Start), (row.Status, row.Work.AttemptCount, row.Due));
        Assert.DoesNotContain(store.Calls, call => call.Operation is "Claim" or "Postpone");
        Assert.Empty(renderer.Calls);
        settled = true;
        await service.RunCycleAsync(default);
        Assert.Equal(2, insights.Calls.Count);
        Assert.Single(mail.Sent);
        Assert.Equal([4403], log.Entries.Select(entry => entry.EventId.Id));
    }

    // PRD R6.8: a gateway that does not answer holds up its own check, not every mail behind it. Four at a time, the oldest first.
    [Fact]
    public async Task SlowInterpretationsDoNotStandInFrontOfTheOtherMails()
    {
        var rows = Enumerable.Range(0, 6).Select(index => Add(Answered, due: Start.AddMinutes(index - 10))).ToArray();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        insights.Body = async ct =>
        {
            // The first three hang; the others go through the fourth place.
            if (Interlocked.Increment(ref waiting) <= 3) await held.Task.WaitAsync(ct);
            return true;
        };
        var cycle = Service().RunCycleAsync(default);
        for (var turn = 0; turn < 500 && mail.Sent.Count < 3; turn++) await Task.Delay(10);
        Assert.Equal(3, mail.Sent.Count);
        Assert.False(cycle.IsCompleted);
        Assert.Equal(rows.Take(4).Select(row => row.Work.CheckId).Order(), insights.Calls.Take(4).Order());
        held.SetResult();
        await cycle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(6, mail.Sent.Count);
    }

    // PRD R6.8: whatever goes wrong with the interpretation, the report goes out. One blink of the database is given another cycle.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedInterpretationDoesNotStopTheReport(bool whileReading)
    {
        var row = Add(Answered);
        if (whileReading) reports.UnlockedFails = true;
        // A driver-side cancellation is not the shutdown.
        else insights.Body = _ => throw new OperationCanceledException(Secret);
        var service = Service();
        await service.RunCycleAsync(default);
        Assert.Equal(("waiting", 0, 0), (row.Status, row.Work.AttemptCount, mail.Attempts));
        await service.RunCycleAsync(default);
        Assert.Same(Pdf, Assert.Single(mail.Sent).Pdf);
        Assert.Equal("sent", row.Status);
        Assert.Equal([(LogLevel.Warning, 4406), (LogLevel.Error, 4406), (LogLevel.Information, 4403)], log.Entries.Select(entry => (entry.Level, entry.EventId.Id)));
        Assert.Contains($"check={row.Work.CheckId} step=insight error=", log.Entries.First().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterpretationThatWorksOnTheSecondTryIsInTheReport()
    {
        Add(Answered);
        var failures = 1;
        insights.Body = _ => failures-- > 0 ? throw new TimeoutException(Secret) : Task.FromResult(true);
        var service = Service();
        await service.RunCycleAsync(default);
        await service.RunCycleAsync(default);
        Assert.Single(mail.Sent);
        // Forgotten afterwards: the next check starts with a clean slate.
        Add(Answered);
        failures = 1;
        await service.RunCycleAsync(default);
        Assert.Single(mail.Sent);
        await service.RunCycleAsync(default);
        Assert.Equal(2, mail.Sent.Count);
    }

    // Rendered before the claim: a crash while rendering must leave the row waiting.
    [Fact]
    public async Task ThePdfIsRenderedBeforeTheRowIsClaimedForTwoMinutes()
    {
        var row = Add(Answered);
        renderer.Body = () =>
        {
            Assert.Equal("waiting", row.Status);
            return Pdf;
        };
        await Service().RunCycleAsync(default);
        Assert.Same(Pdf, Assert.Single(mail.Sent).Pdf);
        Assert.Equal(TimeSpan.FromMinutes(2), store.Lease);
    }

    [Theory]
    [InlineData("FREE_CHECK_NOT_FOUND", 404)]
    [InlineData("FREE_CHECK_EXPIRED", 410)]
    public async Task AReportThatCanNoLongerBeOpenedEndsItsMail(string code, int status)
    {
        var row = Add(() => throw new CollectorStoreException(code, Secret, status));
        await Service().RunCycleAsync(default);
        Assert.Equal(("failed", 0, code), (row.Status, row.Work.AttemptCount, row.Error));
        Assert.Equal(0, mail.Attempts);
        Assert.Equal((LogLevel.Warning, 4404), Assert.Single(log.Entries.Select(entry => (entry.Level, entry.EventId.Id))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportThatCannotBeReadNowIsTriedAgainInFiveMinutesWithoutCostingAnAttempt(bool business)
    {
        var row = Add(() => throw (business ? new CollectorStoreException("FREE_CHECK_UNAVAILABLE", Secret, 503) : new InvalidOperationException(Secret)));
        await Service().RunCycleAsync(default);
        Assert.Equal(("waiting", 0, clock.GetUtcNow().AddMinutes(5)), (row.Status, row.Work.AttemptCount, row.Due));
        var entry = Assert.Single(log.Entries);
        Assert.Equal((LogLevel.Warning, 4406), (entry.Level, entry.EventId.Id));
        Assert.Contains(business ? "code=FREE_CHECK_UNAVAILABLE error=CollectorStoreException" : "error=InvalidOperationException", entry.Text, StringComparison.Ordinal);
    }

    // PRD R1.4: honest about an empty result, and no PDF of nothing.
    [Fact]
    public async Task WithoutAnyAnswerTheOtherMailGoesOutAndNothingIsRendered()
    {
        var row = Add(() => Ready("not_collected", "no_answer"));
        await Service().RunCycleAsync(default);
        var sent = Assert.Single(mail.Sent);
        Assert.Equal(("no_answer", row.Work.Email, $"https://site.example.test/check/{row.Work.Token}", row.Work.ExpiresAt), (sent.Kind, sent.Email, sent.Url, sent.ExpiresAt));
        Assert.Empty(renderer.Calls);
        Assert.Empty(insights.Calls);
        Assert.Equal("sent", row.Status);
    }

    // PRD R1.6.
    [Fact]
    public async Task AFailedPdfIsLoggedAndTheMailGoesOutWithoutIt()
    {
        var row = Add(Answered);
        renderer.Body = () => throw new ArgumentException(Secret);
        await Service().RunCycleAsync(default);
        Assert.Equal(("report", null), (Assert.Single(mail.Sent).Kind, mail.Sent[0].Pdf));
        Assert.Equal("sent", row.Status);
        Assert.Equal([(LogLevel.Error, 4405), (LogLevel.Information, 4403)], log.Entries.Select(entry => (entry.Level, entry.EventId.Id)));
    }

    [Fact]
    public async Task APdfThatTakesLongerThanFifteenSecondsIsLeftOut()
    {
        // This clock fires every timer at once and records how long it would have been.
        var fast = new VirtualTimeProvider(Start);
        using var held = new ManualResetEventSlim();
        renderer.Body = () =>
        {
            held.Wait(TimeSpan.FromSeconds(30));
            return Pdf;
        };
        var row = Add(Answered);
        try
        {
            await Service(time: fast).RunCycleAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            held.Set();
        }
        Assert.Equal([TimeSpan.FromSeconds(15)], fast.Delays);
        Assert.Null(Assert.Single(mail.Sent).Pdf);
        Assert.Equal("sent", row.Status);
        Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Error && entry.EventId.Id == 4405 && entry.Text.Contains("TimeoutException", StringComparison.Ordinal));
    }

    // PRD R1.8: 1, 5 and 30 minutes, then never again.
    [Fact]
    public async Task AFailedDeliveryIsRetriedThreeTimesAndThenGivenUp()
    {
        var row = Add(Answered);
        var service = Service();
        foreach (var (minutes, failure) in new (int, Exception)[] { (1, SendFailure()), (5, new InvalidOperationException(Secret)), (30, SendFailure()) })
        {
            mail.Failures.Enqueue(failure);
            await service.RunCycleAsync(default);
            Assert.Equal(("waiting", "EMAIL_SEND_FAILED", clock.GetUtcNow().AddMinutes(minutes)), (row.Status, row.Error, row.Due));
            await service.RunCycleAsync(default);
            clock.Advance(TimeSpan.FromMinutes(minutes));
        }
        mail.Failures.Enqueue(new CollectorStoreException("EMAIL_NOT_CONFIGURED", Secret, 503));
        await service.RunCycleAsync(default);
        Assert.Equal(("failed", 4, "EMAIL_NOT_CONFIGURED"), (row.Status, row.Work.AttemptCount, row.Error));
        clock.Advance(TimeSpan.FromDays(1));
        await service.RunCycleAsync(default);
        Assert.Equal(4, mail.Attempts);
        Assert.Empty(mail.Sent);
        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Warning, LogLevel.Error], log.Entries.Select(entry => entry.Level));
        Assert.All(log.Entries, entry => Assert.Equal(4404, entry.EventId.Id));
    }

    [Fact]
    public async Task ARetryThatSucceedsSendsTheMailOnce()
    {
        var row = Add(Answered);
        mail.Failures.Enqueue(SendFailure());
        var service = Service();
        await service.RunCycleAsync(default);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.RunCycleAsync(default);
        Assert.Single(mail.Sent);
        Assert.Equal(("sent", 2), (row.Status, row.Work.AttemptCount));
    }

    // A mail that went out must not end as "failed" because the database blinked, and must never go out twice.
    [Theory]
    [InlineData(1, "sent")]
    [InlineData(int.MaxValue, "sending")]
    public async Task RecordingThatTheMailWasSentIsRepeatedButTheMailIsNot(int failures, string status)
    {
        var fast = new VirtualTimeProvider(Start);
        store.Fault = (operation, _) => operation == "MarkSent" && failures-- > 0 ? new TimeoutException(Secret) : null;
        var row = Add(() => Ready("not_collected"));
        var service = Service(time: fast);
        await service.RunCycleAsync(default);
        await service.RunCycleAsync(default);
        Assert.Equal((status, 1), (row.Status, mail.Attempts));
        Assert.Equal(status == "sent" ? 2 : 4, store.Calls.Count(call => call.Operation == "MarkSent"));
        // Brief: all repeats together take a few seconds, far less than the lease of the row.
        Assert.InRange(fast.Delays.Sum(delay => delay.TotalSeconds), 0.1, 10);
        Assert.Equal(status == "sent" ? [4403] : [4403, 4406], log.Entries.Select(entry => entry.EventId.Id));
    }

    [Theory]
    [InlineData(0, "Retry", "waiting")]
    [InlineData(3, "Fail", "failed")]
    public async Task RecordingAFailedDeliveryIsRepeatedToo(int attemptsBefore, string operation, string status)
    {
        var failures = 1;
        store.Fault = (called, _) => called == operation && failures-- > 0 ? new TimeoutException(Secret) : null;
        var row = Add(() => Ready("not_collected"), attemptsBefore);
        mail.Failures.Enqueue(SendFailure());
        await Service(time: new VirtualTimeProvider(Start)).RunCycleAsync(default);
        Assert.Equal((status, attemptsBefore + 1, "EMAIL_SEND_FAILED"), (row.Status, row.Work.AttemptCount, row.Error));
        Assert.Equal(2, store.Calls.Count(call => call.Operation == operation));
    }

    [Fact]
    public async Task TwoInstancesWithTheSameReportSendOneMail()
    {
        var row = Add(Answered);
        // Both have read and rendered the report before either of them claims it.
        using var both = new Barrier(2);
        renderer.Body = () =>
        {
            Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(10)));
            return Pdf;
        };
        await Task.WhenAll(Service().RunCycleAsync(default), Service().RunCycleAsync(default));
        Assert.Equal(2, renderer.Calls.Count);
        Assert.Equal(2, store.Calls.Count(call => call.Operation == "Claim"));
        Assert.Equal((1, 1), (mail.Attempts, mail.Sent.Count));
        Assert.Equal(("sent", 1), (row.Status, row.Work.AttemptCount));
    }

    [Fact]
    public async Task ABrokenRowDoesNotStopTheNextOne()
    {
        var unreadable = Add(() => throw new InvalidOperationException(Secret));
        var unclaimable = Add(Answered);
        var healthy = Add(Answered);
        store.Fault = (operation, id) => operation == "Postpone" && id == unreadable.Work.CheckId || operation == "Claim" && id == unclaimable.Work.CheckId
            ? new TimeoutException(Secret) : null;
        await Service().RunCycleAsync(default);
        Assert.Equal(healthy.Work.Email, Assert.Single(mail.Sent).Email);
        Assert.Equal(("waiting", "waiting", "sent"), (unreadable.Status, unclaimable.Status, healthy.Status));
        // The one whose postponement failed as well is simply still due; the other one waits.
        Assert.Equal((Start, Start.AddMinutes(5)), (unreadable.Due, unclaimable.Due));
    }

    // PRD R1.1: nothing is lost when the settings are missing, and the log is not flooded.
    [Fact]
    public async Task WithoutMailSettingsReportsWaitAndTheWarningIsGivenOnce()
    {
        mail.IsConfigured = false;
        var service = Service();
        await service.RunCycleAsync(default);
        // Nobody waits for a mail: an API without mail settings is not worth a warning.
        Assert.Empty(log.Entries);
        var row = Add(Answered);
        await service.RunCycleAsync(default);
        await service.RunCycleAsync(default);
        Assert.Equal((LogLevel.Warning, 4406), Assert.Single(log.Entries.Select(entry => (entry.Level, entry.EventId.Id))));
        Assert.Contains("EMAIL_NOT_CONFIGURED", log.Entries.Single().Text, StringComparison.Ordinal);
        Assert.Equal(("waiting", 0, Start), (row.Status, row.Work.AttemptCount, row.Due));
        Assert.Empty(reports.Reads);
        Assert.Single(store.Sweeps);

        mail.IsConfigured = true;
        await service.RunCycleAsync(default);
        Assert.Equal("sent", row.Status);
        mail.IsConfigured = false;
        Add(Answered);
        await service.RunCycleAsync(default);
        await service.RunCycleAsync(default);
        Assert.Equal(2, log.Entries.Count(entry => entry.EventId.Id == 4406));
    }

    [Fact]
    public async Task TheSweepRunsAtTheStartAndThenEveryTenMinutesAndItsFailureStopsNoMail()
    {
        var sweeps = 0;
        store.Fault = (operation, _) => operation == "Sweep" && ++sweeps == 1 ? new TimeoutException(Secret) : null;
        var service = Service();
        Add(Answered);
        await service.RunCycleAsync(default);
        Assert.Single(mail.Sent);
        Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Warning && entry.EventId.Id == 4406 && entry.Text.Contains("step=sweep", StringComparison.Ordinal));
        foreach (var seconds in new[] { 30, 569, 1, 30, 570 })
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            await service.RunCycleAsync(default);
        }
        Assert.Equal([Start.AddMinutes(10), Start.AddMinutes(20)], store.Sweeps);
        Assert.Equal(3, sweeps);
    }

    [Fact]
    public async Task ACycleTakesTheTwentyOldestRows()
    {
        var rows = Enumerable.Range(0, 25).Select(index => Add(Answered, due: Start.AddMinutes(-index))).ToArray();
        var service = Service();
        await service.RunCycleAsync(default);
        Assert.Equal(rows.OrderBy(row => row.Due).Take(20).Select(row => row.Work.Email).Order(), mail.Sent.Select(message => message.Email).Order());
        await service.RunCycleAsync(default);
        Assert.Equal(25, mail.Sent.Count);
    }

    // The host must survive anything a cycle throws, and a stop ends the loop without an error.
    [Fact]
    public async Task TheLoopOutlivesFailingCyclesAndEndsOnShutdown()
    {
        var fast = new VirtualTimeProvider(Start);
        var row = Add(() => Ready("not_collected"));
        var cycle = 0;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Fault = (operation, _) =>
        {
            if (operation == "IsMigrated" && ++cycle == 5) idle.SetResult();
            return operation switch
            {
                "IsMigrated" when cycle == 1 => new TimeoutException(Secret),
                // A driver-side cancellation is not the shutdown.
                "ListDue" when cycle == 2 => new OperationCanceledException(Secret),
                _ => null
            };
        };
        // The fifth cycle stays in its first query until the shutdown cancels it.
        store.HoldMigrationCheck = () => cycle == 5;
        using var service = Service(time: fast);
        await service.StartAsync(default);
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal("sent", row.Status);
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(30), 4), fast.Delays);
        Assert.Equal(["TimeoutException", "OperationCanceledException"], log.Entries.Where(entry => entry.EventId.Id == 4406)
            .Select(entry => entry.Text.Split("error=")[1].Split(' ')[0]));
        Assert.Equal(3, log.Entries.Count);
    }

    // The mail server may already have accepted a message: the deliveries under way and their records are finished, no further row is started. The host
    // announces the shutdown first and stops the service only after the web server has finished its requests; both must end the loop.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShutdownLetsTheRunningDeliveriesFinishAndStartsNoOther(bool onlyAnnounced)
    {
        var held = new HeldMail(mail, places: 4);
        var rows = Enumerable.Range(0, 5).Select(index => Add(Answered, due: Start.AddMinutes(index - 5))).ToArray();
        using var service = Service(held);
        await service.StartAsync(default);
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (onlyAnnounced) lifetime.StopApplication();
        var stopping = onlyAnnounced ? service.ExecuteTask! : service.StopAsync(default);
        Assert.False(stopping.IsCompleted);
        Assert.All(rows.Take(4), row => Assert.Equal("sending", row.Status));
        held.Release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(rows.Take(4).Select(row => row.Work.Email).Order(), mail.Sent.Select(message => message.Email).Order());
        Assert.All(rows.Take(4), row => Assert.Equal("sent", row.Status));
        Assert.Equal(("waiting", 0), (rows[4].Status, rows[4].Work.AttemptCount));
        Assert.All(held.Tokens, token => Assert.False(token.CanBeCanceled));
        Assert.All(store.Calls.Where(call => call.Operation is "Claim" or "MarkSent"), call => Assert.False(call.Cancellable));
        Assert.DoesNotContain(reports.Reads, read => read.Token == rows[4].Work.Token);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AShutdownDuringTheInterpretationLeavesTheRowWaiting()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        insights.Body = async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        };
        var row = Add(Answered);
        using var service = Service();
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lifetime.StopApplication();
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("waiting", 0, Start), (row.Status, row.Work.AttemptCount, row.Due));
        Assert.Equal(0, mail.Attempts);
        Assert.Empty(log.Entries);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AShutdownWhileRenderingLeavesTheRowWaiting()
    {
        using var held = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.Body = () =>
        {
            entered.SetResult();
            held.Wait(TimeSpan.FromSeconds(30));
            return Pdf;
        };
        var row = Add(Answered);
        using var service = Service();
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            held.Set();
        }
        Assert.Equal(("waiting", 0, Start), (row.Status, row.Work.AttemptCount, row.Due));
        Assert.Equal(0, mail.Attempts);
        Assert.DoesNotContain(store.Calls, call => call.Operation is "Claim" or "Postpone");
        Assert.Empty(log.Entries);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    private FreeCheckEmailService Service(IFreeCheckEmailSender? sender = null, TimeProvider? time = null)
        => new(store, reports, insights, renderer, sender ?? mail, lifetime, log, time ?? clock);

    private MemoryStore.Row Add(Func<FreeCheckResult> report, int attempts = 0, DateTimeOffset? due = null)
    {
        var token = FreeCheckDefinition.NewToken();
        var row = new MemoryStore.Row(new(Guid.NewGuid(), token, Contact().Email, attempts, Start.AddDays(30)), due ?? clock.GetUtcNow());
        store.Rows.Add(row);
        reports.ByToken[token] = report;
        return row;
    }

    private static CollectorStoreException SendFailure() => new("EMAIL_SEND_FAILED", Secret, 503);

    private static FreeCheckResult Generating() => Result(null);

    private static FreeCheckResult Answered() => Ready("done", "not_collected");

    private static FreeCheckResult Ready(params string[] cells) => Result(new(new(null, null, 0),
        [.. cells.Select((status, index) => new FreeCheckCell(index, "doubao", "豆包", status, null, null, null, null, null, null, null, null))], null, [], true, 0, 0));

    private static FreeCheckResult Result(FreeCheckReportView? report) => new(report is null ? "generating" : "ready", "青山牌", "羽绒服", "白鹭牌", ["问题"],
        0, 9, false, report, [new("doubao", "豆包")], Start, Start.AddDays(30));

    private sealed class Reports : IFreeCheckReportService
    {
        internal Dictionary<string, Func<FreeCheckResult>> ByToken { get; } = [];
        internal List<(string Token, bool Unlocked)> Reads { get; } = [];
        internal bool UnlockedFails { get; set; }

        public async Task<FreeCheckResult> GetAsync(string token, bool unlocked, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            lock (Reads) Reads.Add((token, unlocked));
            if (unlocked && UnlockedFails) throw new InvalidOperationException(Secret);
            return ByToken[token]();
        }
    }

    private sealed class Renderer : IFreeCheckPdfRenderer
    {
        internal Func<byte[]> Body { get; set; } = () => Pdf;
        internal List<(FreeCheckResult Result, string Url)> Calls { get; } = [];

        public byte[] Render(FreeCheckResult result, string reportUrl)
        {
            lock (Calls) Calls.Add((result, reportUrl));
            return Body();
        }
    }

    /// <summary>在测试放行之前一直停在发送途中的发送器，记下收到的取消令牌。</summary>
    /// <param name="inner">放行后交给它。</param>
    /// <param name="places">有这么多封停在途中时，<see cref="Entered"/> 完成。</param>
    private sealed class HeldMail(Mail inner, int places) : IFreeCheckEmailSender
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<CancellationToken> Tokens { get; } = [];
        public bool IsConfigured => inner.IsConfigured;
        public bool TryBuildReportUrl(string token, [NotNullWhen(true)] out string? url) => inner.TryBuildReportUrl(token, out url);

        public async Task SendReportAsync(string email, string reportUrl, DateTimeOffset expiresAt, byte[]? pdf, CancellationToken cancellationToken = default)
        {
            lock (Tokens)
            {
                Tokens.Add(cancellationToken);
                if (Tokens.Count == places) Entered.SetResult();
            }
            await Release.Task;
            await inner.SendReportAsync(email, reportUrl, expiresAt, pdf, cancellationToken);
        }

        public Task SendNoAnswerAsync(string email, string reportUrl, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>与 FreeCheckEmailStore 状态规则相同的内存实现；<see cref="Fault"/> 让某次调用失败。</summary>
    private sealed class MemoryStore(TimeProvider clock) : IFreeCheckEmailStore
    {
        internal sealed class Row(FreeCheckEmailWork work, DateTimeOffset due)
        {
            internal FreeCheckEmailWork Work { get; set; } = work;
            internal DateTimeOffset Due { get; set; } = due;
            internal string Status { get; set; } = "waiting";
            internal string? Error { get; set; }
        }

        private readonly Lock gate = new();
        internal List<Row> Rows { get; } = [];
        internal List<(string Operation, bool Cancellable)> Calls { get; } = [];
        internal List<DateTimeOffset> Sweeps { get; } = [];
        internal bool Migrated { get; set; } = true;
        internal TimeSpan? Lease { get; private set; }
        internal Func<string, Guid, Exception?> Fault { get; set; } = (_, _) => null;
        internal Func<bool> HoldMigrationCheck { get; set; } = () => false;

        public async Task<bool> IsMigratedAsync(CancellationToken ct)
        {
            await RunAsync("IsMigrated", default, ct, () => 0);
            if (HoldMigrationCheck()) await Task.Delay(Timeout.Infinite, ct);
            return Migrated;
        }

        public Task<IReadOnlyList<FreeCheckEmailWork>> ListDueAsync(int limit, CancellationToken ct)
            => RunAsync<IReadOnlyList<FreeCheckEmailWork>>("ListDue", default, ct, () =>
                [.. Rows.Where(row => row.Status == "waiting" && row.Due <= clock.GetUtcNow()).OrderBy(row => row.Due).Take(limit).Select(row => row.Work)]);

        public Task PostponeAsync(Guid checkId, TimeSpan delay, CancellationToken ct)
            => ChangeAsync("Postpone", checkId, ct, ["waiting"], row => row.Due = clock.GetUtcNow() + delay);

        public async Task<int?> TryClaimAsync(Guid checkId, TimeSpan lease, CancellationToken ct)
        {
            var attempt = 0;
            return await ChangeAsync("Claim", checkId, ct, ["waiting"], row =>
            {
                Lease = lease;
                row.Status = "sending";
                row.Work = row.Work with { AttemptCount = row.Work.AttemptCount + 1 };
                attempt = row.Work.AttemptCount;
            }) ? attempt : null;
        }

        public Task MarkSentAsync(Guid checkId, CancellationToken ct)
            => ChangeAsync("MarkSent", checkId, ct, ["sending"], row => row.Status = "sent");

        public Task RetryAsync(Guid checkId, string errorCode, TimeSpan retryAfter, CancellationToken ct)
            => ChangeAsync("Retry", checkId, ct, ["sending"], row => (row.Status, row.Error, row.Due) = ("waiting", errorCode, clock.GetUtcNow() + retryAfter));

        public Task FailAsync(Guid checkId, string errorCode, CancellationToken ct)
            => ChangeAsync("Fail", checkId, ct, ["waiting", "sending"], row => (row.Status, row.Error) = ("failed", errorCode));

        public Task<int> SweepAsync(CancellationToken ct) => RunAsync("Sweep", default, ct, () =>
        {
            Sweeps.Add(clock.GetUtcNow());
            return 0;
        });

        private Task<bool> ChangeAsync(string operation, Guid id, CancellationToken ct, string[] from, Action<Row> change) => RunAsync(operation, id, ct, () =>
        {
            var row = Rows.Single(row => row.Work.CheckId == id);
            if (!from.Contains(row.Status)) return false;
            change(row);
            return true;
        });

        private async Task<T> RunAsync<T>(string operation, Guid id, CancellationToken ct, Func<T> body)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                Calls.Add((operation, ct.CanBeCanceled));
                return Fault(operation, id) is { } fault ? throw fault : body();
            }
        }
    }

    /// <summary>记录调用、按设定回答的解读；默认已有定论。</summary>
    private sealed class Insights : IFreeCheckInsightService
    {
        internal List<Guid> Calls { get; } = [];
        internal Func<CancellationToken, Task<bool>> Body { get; set; } = _ => Task.FromResult(true);

        public Task<bool> EnsureAsync(Guid checkId, FreeCheckResult result, CancellationToken ct)
        {
            lock (Calls) Calls.Add(checkId);
            return Body(ct);
        }
    }
}
