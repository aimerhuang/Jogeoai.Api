using Jogeoai.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>
/// 官网诊断报告的后台清理（只在 API 进程注册，可以同时有多个实例）：每分钟退回中断的预占，每小时删除过期的首页快照。
/// 停机时先中断本进程正在进行的生成并退回积分；进程直接被杀掉的，由下一次清理在期限（10 分钟）过后退回。没有执行 097 时不做任何事。
/// </summary>
/// <param name="reports">报告。</param>
/// <param name="snapshots">快照。</param>
/// <param name="logger">日志。</param>
/// <param name="time">时钟；省略时用系统时钟。</param>
public sealed class SiteReportCleanupService(ISiteReportService reports, ISiteCheckSnapshotStore snapshots, ILogger<SiteReportCleanupService> logger, TimeProvider? time = null) : BackgroundService
{
    private static readonly EventId CycleFailedEvent = new(4433, "SiteReportCleanupFailed");
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromHours(1);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private DateTimeOffset nextSnapshots;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Nothing may escape: an exception from ExecuteAsync would stop the whole API host.
            try
            {
                await RunCycleAsync(stoppingToken);
                await Task.Delay(Interval, clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    /// <summary>执行一轮；两件事互不影响，出错时下一轮再试。</summary>
    /// <param name="ct">停机信号。</param>
    public async Task RunCycleAsync(CancellationToken ct)
    {
        await AttemptAsync(() => reports.SweepAsync(ct), ct);
        if (clock.GetUtcNow() < nextSnapshots) return;
        if (await AttemptAsync(() => snapshots.DeleteExpiredAsync(ct), ct)) nextSnapshots = clock.GetUtcNow() + SnapshotInterval;
    }

    private async Task<bool> AttemptAsync(Func<Task<int>> work, CancellationToken ct)
    {
        try
        {
            await work();
            return true;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(CycleFailedEvent, "SiteReportCleanupFailed error={ErrorType}", exception.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await reports.StopAsync(cancellationToken);
    }
}
