using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure.SiteReports;
using Jogeoai.Tests.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.SiteReportFakes;

namespace Jogeoai.Tests;

/// <summary>官网诊断报告的编排：生成的各种结局、付费下载的次序、清理。存储用替身，不连数据库。</summary>
public sealed class SiteReportServiceTests
{
    private readonly ISiteReportStore store;
    private readonly McpStoreProxy calls;
    private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SiteReportOrder order = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, "key");
    private SiteReportRecord report = Record(SiteReportStatus.Generating, SiteReportChargeStatus.Held);
    private bool completes = true;

    public SiteReportServiceTests()
    {
        (store, calls) = McpStoreProxy.Create<ISiteReportStore>();
        calls.Handlers[nameof(ISiteReportStore.FindAsync)] = _ => Task.FromResult<SiteReportRecord?>(report);
        calls.Handlers[nameof(ISiteReportStore.ReserveAsync)] = _ => Task.FromResult(new SiteReportHold(report, true));
        calls.Handlers[nameof(ISiteReportStore.CompleteAsync)] = _ => { if (completes) settled.TrySetResult(); return Task.FromResult(completes); };
        calls.Handlers[nameof(ISiteReportStore.ReleaseAsync)] = _ => { settled.TrySetResult(); return Task.FromResult(true); };
        calls.Handlers[nameof(ISiteReportStore.RequireAffordableAsync)] = _ => Task.CompletedTask;
        calls.Handlers[nameof(ISiteReportStore.PurchaseAsync)] = _ => { report = report with { ChargeStatus = SiteReportChargeStatus.Captured }; return Task.FromResult(true); };
    }

    private SiteReportService Service(ISiteDiagnosisRunner? runner = null, ISiteReportPdfRenderer? pdf = null, ILogger<SiteReportService>? logger = null) =>
        new(store, runner ?? Runner.Complete(), logger ?? NullLogger<SiteReportService>.Instance, pdf) { RenderWait = TimeSpan.FromMilliseconds(100) };

    private string[] Settlements => [.. calls.Calls.Where(call => call.Method is nameof(ISiteReportStore.CompleteAsync) or nameof(ISiteReportStore.ReleaseAsync))
        .Select(call => call.Method == nameof(ISiteReportStore.CompleteAsync) ? "complete" : $"release {call.Args[2]}")];

    private async Task<string[]> GenerateAsync(ISiteDiagnosisRunner runner)
    {
        var view = await Service(runner).StartAsync(order);
        Assert.Equal((SiteReportStatus.Generating, false), (view.Status, view.Paid));
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return Settlements;
    }

    [Fact]
    public async Task OnlyACompleteDiagnosisIsCharged() => Assert.Equal(["complete"], await GenerateAsync(Runner.Complete()));

    [Theory]
    [InlineData("SITE_UNREACHABLE")]
    [InlineData("PARTIAL")]
    [InlineData("MODEL_TIMEOUT")]
    public async Task EverythingElseGivesTheCreditsBack(string code) => Assert.Equal([$"release {code}"], await GenerateAsync(Runner.Fails(code)));

    [Fact]
    public async Task AWebsiteThatOnlyAnswersWithWwwIsTriedAgainOnce()
    {
        report = report with { Host = "example.test" };
        var runner = new Runner((_, _) => throw new InvalidOperationException());
        runner = new Runner((_, _) => Task.FromResult(runner.Runs == 1 ? new SiteDiagnosisOutcome(null, null, "SITE_UNREACHABLE") : new SiteDiagnosisOutcome(Result(), Diagnosis(), null)));
        Assert.Equal(["complete"], await GenerateAsync(runner));
        Assert.Equal(["example.test", "www.example.test"], runner.Hosts);
    }

    [Fact]
    public async Task AnErrorGivesTheCreditsBackAndIsNotQuoted()
    {
        var log = new Log();
        var service = Service(new Runner((_, _) => throw new InvalidOperationException("quotes www.example.test")), logger: log);
        await service.StartAsync(order);
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync();
        Assert.Equal(["release SITE_REPORT_FAILED"], Settlements);
        Assert.Contains(log.Lines, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("example", StringComparison.Ordinal) || line.Contains("优联", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReportTheCleanupHasReleasedIsNotReportedAsDone()
    {
        completes = false;
        Assert.Equal(["complete", "release SITE_REPORT_INTERRUPTED"], await GenerateAsync(Runner.Complete()));
    }

    [Fact]
    public async Task ProgressIsShownAndStoppingGivesTheCreditsBack()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = Service(new Runner(async (progress, ct) =>
        {
            progress(new("analyzing", 7, 5200, 3));
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }));
        await service.StartAsync(order);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new SiteReportProgress("analyzing", 7, 5200, 3), (await service.GetAsync(order.TenantId, order.SiteId, report.ReportId)).Progress);
        await service.StopAsync();
        Assert.Equal(["release SITE_REPORT_INTERRUPTED"], Settlements);
        Assert.Null((await service.GetAsync(order.TenantId, order.SiteId, report.ReportId)).Progress);
    }

    [Fact]
    public async Task AReplayStartsNothing()
    {
        calls.Handlers[nameof(ISiteReportStore.ReserveAsync)] = _ => Task.FromResult(new SiteReportHold(report, false));
        var runner = Runner.Complete();
        await Service(runner).StartAsync(order);
        await Task.Delay(50);
        Assert.Equal(0, runner.Runs);
    }

    [Fact]
    public async Task NothingIsHeldWhenARunCannotSucceed()
    {
        await ErrorAsync("SITE_REPORT_UNAVAILABLE", 503, () => Service(new Runner((_, _) => throw new InvalidOperationException()) { AnalysisEnabled = false }).StartAsync(order));
        await ErrorAsync("IDEMPOTENCY_KEY_REQUIRED", 400, () => Service().StartAsync(order with { IdempotencyKey = " " }));
        await ErrorAsync("INVALID_IDEMPOTENCY_KEY", 400, () => Service().StartAsync(order with { IdempotencyKey = new string('k', 192) }));
        Assert.Empty(calls.Calls);
    }

    // PDF (design: first make the file, then charge).

    [Fact]
    public async Task WithoutARendererNothingIsCharged()
    {
        report = Record();
        await ErrorAsync("SITE_REPORT_PDF_UNAVAILABLE", 503, () => Service().PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId));
        await ErrorAsync("SITE_REPORT_PDF_UNAVAILABLE", 503, () => Service().PdfAsync(order.TenantId, order.SiteId, report.ReportId));
        Assert.DoesNotContain(calls.Calls, call => call.Method == nameof(ISiteReportStore.PurchaseAsync));
    }

    [Fact]
    public async Task AFileThatCannotBeMadeIsNotCharged()
    {
        report = Record();
        var log = new Log();
        foreach (var render in new Func<SiteReportRecord, byte[]>[] { _ => throw new InvalidOperationException("quotes 优联"), _ => [] })
            await ErrorAsync("SITE_REPORT_PDF_UNAVAILABLE", 503, () => Service(pdf: new Pdf(render), logger: log).PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId));
        Assert.DoesNotContain(calls.Calls, call => call.Method == nameof(ISiteReportStore.PurchaseAsync));
        Assert.DoesNotContain(log.Lines, line => line.Contains("优联", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFileComesBeforeTheChargeAndAPaidReportIsNotChargedAgain()
    {
        report = Record();
        var pdf = new Pdf(_ => { Assert.DoesNotContain(calls.Calls, call => call.Method == nameof(ISiteReportStore.PurchaseAsync)); return [1]; });
        var service = Service(pdf: pdf);
        await ErrorAsync("SITE_REPORT_NOT_PAID", 402, () => service.PdfAsync(order.TenantId, order.SiteId, report.ReportId));
        Assert.True((await service.PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId)).Paid);
        Assert.True((await service.PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId)).Paid);
        Assert.Single(calls.Calls, call => call.Method == nameof(ISiteReportStore.PurchaseAsync));
        Assert.Equal(1, pdf.Renders);
    }

    [Fact]
    public async Task WithoutTheCreditsNoFileIsMade()
    {
        report = Record();
        calls.Handlers[nameof(ISiteReportStore.RequireAffordableAsync)] = _ => Task.FromException(new CollectorStoreException("CREDIT_INSUFFICIENT", "积分余额不足。", 402));
        var pdf = new Pdf();
        await ErrorAsync("CREDIT_INSUFFICIENT", 402, () => Service(pdf: pdf).PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId));
        Assert.Equal(0, pdf.Renders);
    }

    [Fact]
    public async Task ADownloadHasANameWithTheBrandAndTheDate()
    {
        report = Record(charge: SiteReportChargeStatus.Captured);
        var file = await Service(pdf: new Pdf()).PdfAsync(order.TenantId, order.SiteId, report.ReportId);
        // 17:30 UTC on the 28th is the 29th in Beijing.
        Assert.Equal("官网诊断报告-优联_科技__深圳-20261229.pdf", file.FileName);
        Assert.Equal(4, file.Content.Length);
    }

    [Fact]
    public async Task ReportsThatAreNotReadyHaveNoFile()
    {
        var service = Service(pdf: new Pdf());
        await ErrorAsync("SITE_REPORT_NOT_READY", 409, () => service.PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId));
        await ErrorAsync("SITE_REPORT_NOT_READY", 409, () => service.PdfAsync(order.TenantId, order.SiteId, report.ReportId));
        calls.Handlers[nameof(ISiteReportStore.FindAsync)] = _ => Task.FromResult<SiteReportRecord?>(null);
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => service.PdfAsync(order.TenantId, order.SiteId, report.ReportId));
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => service.PurchaseAsync(order.TenantId, order.SiteId, report.ReportId, order.UserId));
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => service.GetAsync(order.TenantId, order.SiteId, report.ReportId));
    }

    [Fact]
    public async Task TwoFilesAreMadeAtATime()
    {
        report = Record(charge: SiteReportChargeStatus.Captured);
        using var gate = new ManualResetEventSlim();
        var pdf = new Pdf(_ => { gate.Wait(TimeSpan.FromSeconds(5)); return [1]; });
        var service = Service(pdf: pdf);
        var busy = new[] { service.PdfAsync(order.TenantId, order.SiteId, report.ReportId), service.PdfAsync(order.TenantId, order.SiteId, report.ReportId) };
        await ErrorAsync("SITE_REPORT_PDF_BUSY", 429, () => service.PdfAsync(order.TenantId, order.SiteId, report.ReportId));
        gate.Set();
        await Task.WhenAll(busy);
        Assert.Equal(2, pdf.Renders);
    }

    // Cleanup.

    [Fact]
    public async Task OneReportThatCannotBeReleasedDoesNotKeepTheOthers()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        calls.Handlers[nameof(ISiteReportStore.ListInterruptedAsync)] = _ => Task.FromResult<IReadOnlyList<(Guid, Guid)>>([.. ids.Select(id => (Guid.NewGuid(), id))]);
        calls.Handlers[nameof(ISiteReportStore.ReleaseAsync)] = args => (Guid)args[1]! == ids[0] ? throw new InvalidOperationException() : Task.FromResult((Guid)args[1]! == ids[1]);
        Assert.Equal(1, await Service().SweepAsync());
        Assert.Equal(3, Settlements.Length);
    }

    [Fact]
    public async Task TheCleanupKeepsRunningAndDeletesSnapshotsByTheHour()
    {
        var (reports, sweeps) = McpStoreProxy.Create<ISiteReportService>();
        var (snapshots, deletions) = McpStoreProxy.Create<ISiteCheckSnapshotStore>();
        sweeps.Handlers[nameof(ISiteReportService.SweepAsync)] = _ => throw new InvalidOperationException();
        sweeps.Handlers[nameof(ISiteReportService.StopAsync)] = _ => Task.CompletedTask;
        deletions.Handlers[nameof(ISiteCheckSnapshotStore.DeleteExpiredAsync)] = _ => Task.FromResult(0);
        var clock = new Clock();
        using var cleanup = new SiteReportCleanupService(reports, snapshots, NullLogger<SiteReportCleanupService>.Instance, clock);
        await cleanup.RunCycleAsync(default);
        clock.Now += TimeSpan.FromMinutes(59);
        await cleanup.RunCycleAsync(default);
        Assert.Equal((2, 1), (sweeps.Calls.Count, deletions.Calls.Count));
        clock.Now += TimeSpan.FromMinutes(1);
        await cleanup.RunCycleAsync(default);
        Assert.Equal(2, deletions.Calls.Count);
        // Stopping the process stops what this process is generating.
        await cleanup.StopAsync(default);
        Assert.Equal(nameof(ISiteReportService.StopAsync), sweeps.Calls.Last().Method);
    }

    private static async Task ErrorAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Log : ILogger<SiteReportService>
    {
        internal List<string> Lines { get; } = [];
        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (Lines) Lines.Add(formatter(state, exception)); }
    }
}
