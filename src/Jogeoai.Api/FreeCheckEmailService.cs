using System.Collections.Concurrent;

namespace Jogeoai.Api;

/// <summary>
/// 体检报告邮件的后台发送（只在 API 进程注册，可以同时有多个实例）。报告只有被读取时才会推进到就绪，所以这里每 30 秒替访客读取还没发信的体检：
/// 仍在生成就推后再看；就绪后先生成解读（PDF 要带上它），再生成 PDF，然后领取并发信；没有解读时报告照发。同时处理 4 份：一份的模型没有响应时，同一轮的其他邮件照常发出，但这一轮全部结束后才读下一批。一条回答都没有时如实说明，不附 PDF。每份报告最多发出一封：领取是条件更新，
/// 只有一个实例成功；发信途中进程退出、无法确认是否已发出的，由清理记为失败，不重发。未执行迁移 096 时不做任何事；发件配置不齐全时只清理、不发信。
/// 日志只有体检标识、错误码与异常类型，不含邮箱、令牌、链接或异常消息。
/// </summary>
/// <param name="store">邮件的发送状态。</param>
/// <param name="reports">报告读取，同时推进停滞收尾与生成。</param>
/// <param name="insights">体检解读。</param>
/// <param name="pdf">PDF 渲染。</param>
/// <param name="sender">发信。</param>
/// <param name="lifetime">进程的停机通知。</param>
/// <param name="logger">日志。</param>
/// <param name="time">时钟；省略时用系统时钟。</param>
public sealed class FreeCheckEmailService(IFreeCheckEmailStore store, IFreeCheckReportService reports, IFreeCheckInsightService insights, IFreeCheckPdfRenderer pdf,
    IFreeCheckEmailSender sender, IHostApplicationLifetime lifetime, ILogger<FreeCheckEmailService> logger, TimeProvider? time = null) : BackgroundService
{
    private const int MaxPerCycle = 20, MaxParallel = 4;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GeneratingDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RenderLimit = TimeSpan.FromSeconds(15);
    // Longer than one delivery (20 s) and the repeated write of its outcome.
    private static readonly TimeSpan SendLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan[] OutcomeRetryDelays = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
    private static readonly EventId SentEvent = new(4403, "FreeCheckEmailSent");
    private static readonly EventId SendFailedEvent = new(4404, "FreeCheckEmailSendFailed");
    private static readonly EventId PdfFailedEvent = new(4405, "FreeCheckPdfFailed");
    private static readonly EventId CycleFailedEvent = new(4406, "FreeCheckEmailCycleFailed");
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, bool> interpretationFailed = [];
    private DateTimeOffset nextSweep;
    private bool warnedNotConfigured;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The host sends stoppingToken only after the web server has finished its open requests, and all of that shares one time limit (30 s).
        // A mail started in between could be cut off, so the loop already ends when the shutdown is announced.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var stopping = linked.Token;
        while (!stopping.IsCancellationRequested)
        {
            // Nothing may escape: an exception from ExecuteAsync would stop the whole API host.
            try
            {
                await RunCycleAsync(stopping);
            }
            catch (Exception exception)
            {
                if (stopping.IsCancellationRequested) return;
                logger.LogWarning(CycleFailedEvent, "FreeCheckEmailCycleFailed error={ErrorType}", exception.GetType().Name);
            }
            try
            {
                await Task.Delay(Interval, clock, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 执行一轮：到时间时先清理，再处理到期的邮件（最多 20 份，先到期的先处理）。单份出错只影响它自己；读不到待处理列表时抛出异常，由循环记录后下一轮再试。
    /// </summary>
    /// <param name="ct">停机信号：不再开始新的一份；已经领取的会发完并记录结果。</param>
    public async Task RunCycleAsync(CancellationToken ct)
    {
        if (!await store.IsMigratedAsync(ct)) return;
        await SweepAsync(ct);
        var configured = sender.IsConfigured;
        if (configured) warnedNotConfigured = false;
        var due = await store.ListDueAsync(MaxPerCycle, ct);
        if (!configured)
        {
            if (due.Count > 0 && !warnedNotConfigured)
            {
                logger.LogWarning(CycleFailedEvent, "FreeCheckEmailCycleFailed code=EMAIL_NOT_CONFIGURED; report emails wait for the mail and site settings.");
                warnedNotConfigured = true;
            }
            return;
        }
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct }, async (work, _) =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProcessAsync(work, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(CycleFailedEvent, "FreeCheckEmailCycleFailed check={CheckId} code={Code} error={ErrorType}",
                    work.CheckId, (exception as CollectorStoreException)?.Code, exception.GetType().Name);
                await PostponeAfterFailureAsync(work.CheckId, ct);
            }
        });
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (now < nextSweep) return;
        nextSweep = now + SweepInterval;
        try
        {
            await store.SweepAsync(ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(CycleFailedEvent, "FreeCheckEmailCycleFailed step=sweep error={ErrorType}", exception.GetType().Name);
        }
    }

    private async Task ProcessAsync(FreeCheckEmailWork work, CancellationToken ct)
    {
        FreeCheckResult result;
        try
        {
            result = await reports.GetAsync(work.Token, unlocked: false, ct);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode is 404 or 410)
        {
            // The link opens nothing any more, so there is nothing left to send.
            logger.LogWarning(SendFailedEvent, "FreeCheckEmailSendFailed check={CheckId} code={Code}", work.CheckId, exception.Code);
            await store.FailAsync(work.CheckId, exception.Code, ct);
            return;
        }
        if (result.Report is not { } report)
        {
            await store.PostponeAsync(work.CheckId, GeneratingDelay, ct);
            return;
        }

        if (!sender.TryBuildReportUrl(work.Token, out var url)) throw new InvalidOperationException("The site address is not usable.");
        var answered = report.Matrix.Any(cell => cell.Status == "done");
        if (answered)
        {
            // Left due as it is: the next cycle looks again, and the instance that writes the interpretation can send the mail as soon as it is done.
            if (!await InterpretAsync(work, ct)) return;
            // Read again: the visitor's version now holds the interpretation, and the PDF shows what the page shows.
            result = await reports.GetAsync(work.Token, unlocked: false, ct);
        }
        // Rendered before the claim: a crash while rendering leaves the row waiting and loses nothing.
        var attachment = answered ? await RenderAsync(work.CheckId, result, url, ct) : null;

        // From here on the shutdown is ignored. A claimed row whose sender stops half-way counts as failed, so the claim, the delivery
        // (which has its own time limit) and the record of its outcome belong together.
        ct.ThrowIfCancellationRequested();
        if (await store.TryClaimAsync(work.CheckId, SendLease, CancellationToken.None) is not { } attempt) return;
        try
        {
            if (answered) await sender.SendReportAsync(work.Email, url, work.ExpiresAt, attachment, CancellationToken.None);
            else await sender.SendNoAnswerAsync(work.Email, url, work.ExpiresAt, CancellationToken.None);
        }
        catch (Exception exception)
        {
            await RecordFailureAsync(work.CheckId, attempt, exception);
            return;
        }
        logger.LogInformation(SentEvent, "FreeCheckEmailSent check={CheckId}", work.CheckId);
        await RecordOutcomeAsync(work.CheckId, () => store.MarkSentAsync(work.CheckId, CancellationToken.None));
    }

    // False: another instance is on it, or it is tried again in the next cycle. The report matters more than its interpretation, so an error (the model
    // is never the cause, that ends inside the service) is given one more cycle and then only means that there is none.
    private async Task<bool> InterpretAsync(FreeCheckEmailWork work, CancellationToken ct)
    {
        try
        {
            var settled = await insights.EnsureAsync(work.CheckId, await reports.GetAsync(work.Token, unlocked: true, ct), ct);
            if (settled) interpretationFailed.TryRemove(work.CheckId, out _);
            return settled;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            var final = !interpretationFailed.TryAdd(work.CheckId, true);
            if (final) interpretationFailed.TryRemove(work.CheckId, out _);
            logger.Log(final ? LogLevel.Error : LogLevel.Warning, CycleFailedEvent, "FreeCheckEmailCycleFailed check={CheckId} step=insight error={ErrorType} final={Final}",
                work.CheckId, exception.GetType().Name, final);
            return final;
        }
    }

    // The mail matters more than its attachment: whatever goes wrong here, the link still goes out.
    private async Task<byte[]?> RenderAsync(Guid checkId, FreeCheckResult result, string url, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => pdf.Render(result, url), ct).WaitAsync(RenderLimit, clock, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogError(PdfFailedEvent, "FreeCheckPdfFailed check={CheckId} error={ErrorType}", checkId, exception.GetType().Name);
            return null;
        }
    }

    private Task RecordFailureAsync(Guid checkId, int attempt, Exception exception)
    {
        var code = (exception as CollectorStoreException)?.Code ?? "EMAIL_SEND_FAILED";
        var retryAfter = FreeCheckEmailRules.RetryDelay(attempt);
        logger.Log(retryAfter is null ? LogLevel.Error : LogLevel.Warning, SendFailedEvent,
            "FreeCheckEmailSendFailed check={CheckId} code={Code} error={ErrorType} attempts={Attempts} retryAfter={RetryAfter}",
            checkId, code, exception.GetType().Name, attempt, retryAfter);
        return RecordOutcomeAsync(checkId, () => retryAfter is { } delay
            ? store.RetryAsync(checkId, code, delay, CancellationToken.None)
            : store.FailAsync(checkId, code, CancellationToken.None));
    }

    // Repeated briefly: a row left in "sending" is later taken for a delivery of unknown outcome, although this one is known.
    private async Task RecordOutcomeAsync(Guid checkId, Func<Task> write)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await write();
                return;
            }
            catch (Exception exception)
            {
                if (attempt == OutcomeRetryDelays.Length)
                {
                    logger.LogError(CycleFailedEvent, "FreeCheckEmailCycleFailed check={CheckId} step=record error={ErrorType}", checkId, exception.GetType().Name);
                    return;
                }
            }
            await Task.Delay(OutcomeRetryDelays[attempt], clock);
        }
    }

    // Only moves a row that is still waiting. When this fails too, the row simply stays due for the next cycle.
    private async Task PostponeAfterFailureAsync(Guid checkId, CancellationToken ct)
    {
        try
        {
            await store.PostponeAsync(checkId, FailureDelay, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(CycleFailedEvent, "FreeCheckEmailCycleFailed check={CheckId} step=postpone error={ErrorType}", checkId, exception.GetType().Name);
        }
    }
}
