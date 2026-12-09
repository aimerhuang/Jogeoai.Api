using Jogeoai.Application;
using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>
/// 定期删除超过保留期（默认 30 天）的采集心跳行（collector_attempts 中 event_kind = 'heartbeat'），其他事件行不动。
/// 启动后立即执行一轮，之后每隔 Interval（默认 1 小时）一轮；一轮最多 MaxBatchesPerPass 批，某批不满即结束。
/// 日志只记录删除行数和批数。异常时记录异常类型名并退避 1 分钟。
/// </summary>
public sealed class CollectorHeartbeatCleanupWorker(
    ILogger<CollectorHeartbeatCleanupWorker> logger,
    ICollectorHeartbeatCleanupStore store,
    IOptions<CollectorHeartbeatCleanupOptions> options) : BackgroundService
{
    private static readonly CollectorHeartbeatCleanupOptions Defaults = new();

    /// <summary>执行一轮：截止时间为 utcNow 减保留期，各批共用；返回本轮删除的心跳行数。</summary>
    /// <param name="utcNow">本轮使用的 UTC 时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<int> RunPassAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var retention = settings.Retention > TimeSpan.Zero ? settings.Retention : Defaults.Retention;
        var batchSize = settings.BatchSize > 0 ? settings.BatchSize : Defaults.BatchSize;
        var maxBatches = settings.MaxBatchesPerPass > 0 ? settings.MaxBatchesPerPass : Defaults.MaxBatchesPerPass;
        var cutoff = utcNow - retention;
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
            logger.LogInformation("Collector heartbeat cleanup deleted {Deleted} expired heartbeat rows in {Batches} batches.", total, batches);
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
                logger.LogWarning("Collector heartbeat cleanup loop failed with {ExceptionType}.", exception.GetType().Name);
                try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            }
        }
    }
}
