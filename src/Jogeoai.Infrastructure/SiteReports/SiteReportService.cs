using System.Collections.Concurrent;
using System.Diagnostics;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>
/// 官网诊断报告的编排：先预占再在本进程后台生成，完整完成才结算，其他情况都退回；付费下载先渲染成功再扣。
/// 日志只有报告标识、结果和用时，不记网址、内容和异常消息。
/// </summary>
/// <param name="store">报告与收费。</param>
/// <param name="runner">诊断。</param>
/// <param name="logger">日志。</param>
/// <param name="pdf">PDF 渲染；没有注册时付费下载与下载返回 503。</param>
public sealed class SiteReportService(ISiteReportStore store, ISiteDiagnosisRunner runner, ILogger<SiteReportService> logger, ISiteReportPdfRenderer? pdf = null) : ISiteReportService
{
    private static readonly EventId GeneratedEvent = new(4430, "SiteReportGenerated");
    private static readonly EventId FailedEvent = new(4431, "SiteReportFailed");
    private static readonly EventId PdfFailedEvent = new(4432, "SiteReportPdfFailed");
    private const int MaxSwept = 100;

    private sealed class Run
    {
        internal volatile SiteReportProgress Progress = new("reading", 0, 0, 0);
        internal Task Task = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<Guid, Run> running = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim renders = new(2);

    // Tests shorten it to see the effect at once.
    internal TimeSpan RenderWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task<SiteReportView> ClaimAsync(Guid tenantId, Guid userId, SiteReportClaimRequest request, CancellationToken cancellationToken = default) =>
        View(await store.ClaimAsync(tenantId, userId, request.CheckId, request.SiteId, cancellationToken));

    /// <inheritdoc />
    public Task<SiteReportListView> ListAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default) => store.ListAsync(tenantId, siteId, cancellationToken);

    /// <inheritdoc />
    public async Task<SiteReportView> GetAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default) =>
        View(await RequireAsync(tenantId, siteId, reportId, cancellationToken));

    /// <inheritdoc />
    public async Task<SiteReportView> StartAsync(SiteReportOrder order, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(order.IdempotencyKey)) throw new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "请提供 Idempotency-Key。", 400);
        if (order.IdempotencyKey.Length > 191) throw new CollectorStoreException("INVALID_IDEMPOTENCY_KEY", "幂等键无效。", 400);
        // Without the analysis every run would end in a refund.
        if (!runner.AnalysisEnabled) throw new CollectorStoreException(SiteReportErrorCodes.Unavailable, "官网诊断报告暂时不能生成，请稍后再试。", 503);
        var hold = await store.ReserveAsync(order, cancellationToken);
        if (hold.Created)
        {
            var run = running[hold.Report.ReportId] = new Run();
            run.Task = Task.Run(() => GenerateAsync(hold.Report, run), CancellationToken.None);
        }
        return View(hold.Report);
    }

    private async Task GenerateAsync(SiteReportRecord report, Run run)
    {
        var started = Stopwatch.GetTimestamp();
        string? failure;
        try
        {
            var outcome = await runner.RunAsync(report.Host, progress => run.Progress = progress, stopping.Token);
            // A brand is often registered without "www." while only the address with it answers. Nothing has been analysed yet, so the second try costs little.
            if (outcome.FailureCode == SiteReportErrorCodes.SiteUnreachable && !report.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                outcome = await runner.RunAsync($"www.{report.Host}", progress => run.Progress = progress, stopping.Token);
            failure = outcome.FailureCode;
            // False when the cleanup has already given the credits back: then the content is not kept either.
            if (failure is null && !await store.CompleteAsync(report.TenantId, report.ReportId, outcome.Result!, outcome.Diagnosis!, CancellationToken.None))
                failure = SiteReportErrorCodes.Interrupted;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { failure = SiteReportErrorCodes.Interrupted; }
        catch (Exception exception)
        {
            logger.LogError(FailedEvent, "SiteReportFailed report={ReportId} error={ErrorType}", report.ReportId, exception.GetType().Name);
            failure = SiteReportErrorCodes.Failed;
        }
        try
        {
            // Changes nothing when the report has been settled after all.
            if (failure is not null) await store.ReleaseAsync(report.TenantId, report.ReportId, failure, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The credits stay held until the cleanup finds the report past its time.
            logger.LogError(FailedEvent, "SiteReportFailed report={ReportId} error={ErrorType} part=release", report.ReportId, exception.GetType().Name);
        }
        running.TryRemove(report.ReportId, out _);
        logger.LogInformation(GeneratedEvent, "SiteReportGenerated report={ReportId} code={Code} elapsedMs={ElapsedMs}",
            report.ReportId, failure ?? "OK", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SiteReportView> PurchaseAsync(Guid tenantId, Guid siteId, Guid reportId, Guid userId, CancellationToken cancellationToken = default)
    {
        var report = await RequireAsync(tenantId, siteId, reportId, cancellationToken);
        var renderer = Renderer();
        if (report.ChargeStatus == SiteReportChargeStatus.Captured) return View(report);
        if (report.Status != SiteReportStatus.Ready) throw new CollectorStoreException(SiteReportErrorCodes.NotReady, "报告还没有生成好。", 409);
        // Before the file is made: that takes one of the few places others are waiting for.
        await store.RequireAffordableAsync(tenantId, cancellationToken);
        // Nobody pays for a file that cannot be made.
        await RenderAsync(renderer, report, cancellationToken);
        await store.PurchaseAsync(tenantId, siteId, reportId, userId, CancellationToken.None);
        return View(await RequireAsync(tenantId, siteId, reportId, CancellationToken.None));
    }

    /// <inheritdoc />
    public async Task<SiteReportPdf> PdfAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default)
    {
        var report = await RequireAsync(tenantId, siteId, reportId, cancellationToken);
        var renderer = Renderer();
        if (report.Status != SiteReportStatus.Ready) throw new CollectorStoreException(SiteReportErrorCodes.NotReady, "报告还没有生成好。", 409);
        if (report.ChargeStatus != SiteReportChargeStatus.Captured) throw new CollectorStoreException(SiteReportErrorCodes.NotPaid, "这份报告还没有付费，付费后可以下载 PDF。", 402);
        return new SiteReportPdf(await RenderAsync(renderer, report, cancellationToken), SiteReportRules.FileName(report));
    }

    private ISiteReportPdfRenderer Renderer() => pdf ?? throw PdfUnavailable();

    private async Task<byte[]> RenderAsync(ISiteReportPdfRenderer renderer, SiteReportRecord report, CancellationToken cancellationToken)
    {
        if (!await renders.WaitAsync(RenderWait, cancellationToken)) throw new CollectorStoreException(SiteReportErrorCodes.PdfBusy, "现在下载的人比较多，请稍后再试。", 429);
        try
        {
            var content = await Task.Run(() => renderer.Render(report), CancellationToken.None);
            return content.Length > 0 ? content : throw new InvalidOperationException("The renderer returned an empty file.");
        }
        catch (Exception exception)
        {
            // The message may quote the report.
            logger.LogError(PdfFailedEvent, "SiteReportPdfFailed report={ReportId} error={ErrorType}", report.ReportId, exception.GetType().Name);
            throw PdfUnavailable();
        }
        finally { renders.Release(); }
    }

    /// <inheritdoc />
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var released = 0;
        foreach (var (tenantId, reportId) in await store.ListInterruptedAsync(MaxSwept, cancellationToken))
        {
            // One report that cannot be released must not keep the others from it.
            try { if (await store.ReleaseAsync(tenantId, reportId, SiteReportErrorCodes.Interrupted, cancellationToken)) released++; }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(FailedEvent, "SiteReportFailed report={ReportId} error={ErrorType} part=sweep", reportId, exception.GetType().Name);
            }
        }
        if (released > 0) logger.LogWarning(FailedEvent, "SiteReportFailed released={Released} part=sweep", released);
        return released;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await stopping.CancelAsync();
        try { await Task.WhenAll(running.Values.Select(run => run.Task)).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { /* what is left is released by the cleanup of the next process */ }
    }

    private async Task<SiteReportRecord> RequireAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken) =>
        await store.FindAsync(tenantId, siteId, reportId, cancellationToken) ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "报告不存在。", 404);

    private SiteReportView View(SiteReportRecord report) => new(report.ReportId, report.SiteId, report.Source, report.Status, report.BrandName, report.Host, report.Url,
        report.ChargeStatus == SiteReportChargeStatus.Captured, SiteReportRules.UnitPrice, report.ErrorCode,
        report.Status == SiteReportStatus.Failed ? SiteReportRules.FailureReason(report.ErrorCode) : null, report.CreatedAt, report.CompletedAt, report.ChargedAt,
        report.Status == SiteReportStatus.Generating && running.TryGetValue(report.ReportId, out var run) ? run.Progress : null, report.Result, report.Diagnosis);

    private static CollectorStoreException PdfUnavailable() => new(SiteReportErrorCodes.PdfUnavailable, "PDF 暂时不能生成，没有扣积分，请稍后再试。", 503);
}
