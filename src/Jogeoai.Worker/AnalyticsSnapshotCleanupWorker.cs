using Jogeoai.Application;
using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>
/// 定期删除过期超过宽限期的分析快照（analytics_snapshots）及其投影子行，让快照表的行数有上界。
/// 启动后立即执行一轮，之后每隔 Interval（默认 10 分钟）一轮；一轮最多 MaxBatchesPerPass 批，某批不满即结束。
/// 日志只记录删除行数和批数，不记录令牌或哈希。异常时记录异常类型名并退避 1 分钟。
/// </summary>
public sealed class AnalyticsSnapshotCleanupWorker(
    ILogger<AnalyticsSnapshotCleanupWorker> logger,
    IAnalyticsSnapshotCleanupStore store,
    IOptions<AnalyticsSnapshotCleanupOptions> options) : BackgroundService
{
    private static readonly AnalyticsSnapshotCleanupOptions Defaults = new();

    /// <summary>执行一轮：截止时间为 utcNow 减宽限期，各批共用；返回本轮删除的快照行数。</summary>
    /// <param name="utcNow">本轮使用的 UTC 时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<int> RunPassAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var grace = settings.Grace > TimeSpan.Zero ? settings.Grace : Defaults.Grace;
        var batchSize = settings.BatchSize > 0 ? settings.BatchSize : Defaults.BatchSize;
        var maxBatches = settings.MaxBatchesPerPass > 0 ? settings.MaxBatchesPerPass : Defaults.MaxBatchesPerPass;
        var cutoff = utcNow - grace;
        var total = 0;
        var batches = 0;
        while (batches < maxBatches)
        {
            var deleted = await store.DeleteExpiredBatchAsync(cutoff, batchSize, cancellationToken);
            batches++;
            total += deleted;
            if (deleted < batchSize) break;
        }
        if (total > 0)
            logger.LogInformation("Analytics snapshot cleanup deleted {Deleted} expired snapshots in {Batches} batches.", total, batches);
        return total;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Interval > TimeSpan.Zero ? options.Value.Interval : Defaults.Interval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(DateTime.UtcNow, stoppingToken);
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning("Analytics snapshot cleanup loop failed with {ExceptionType}.", exception.GetType().Name);
                try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            }
        }
    }
}
