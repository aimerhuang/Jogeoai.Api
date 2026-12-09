using Jogeoai.Application;
using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>只处理已入库回答的异步提及分析 Worker。</summary>
/// <remarks>
/// 空闲时等待从 3 秒起逐次翻倍，不超过 <see cref="IdlePollingOptions.MaxDelaySeconds"/>（默认 10 秒），处理到回答后回到 3 秒。
/// 有被节流跳过、待补做的进度统计时不退避，仍每 3 秒调用一次，进度最多滞后约 5 秒。
/// </remarks>
public sealed class AnalysisWorker(IAnalysisStore store, ILogger<AnalysisWorker> logger,
    IOptions<IdlePollingOptions>? idlePolling = null) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);

    // Idle waits use this clock; tests replace it to observe the waits without sleeping.
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = $"analysis-{Environment.MachineName}-{Guid.NewGuid():N}";
        var idle = IdlePollingBackoff.Create(IdleDelay, idlePolling);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await store.ProcessPendingAsync(workerId, 10, stoppingToken);
                if (processed > 0) idle.Reset();
                else if (store.HasDeferredProgressRefresh)
                {
                    // A skipped progress count is redone at the start of the next call; keep the 3 s cadence (batch one A1).
                    idle.Reset();
                    await Task.Delay(IdleDelay, Clock, stoppingToken);
                }
                else await Task.Delay(idle.Next(), Clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Analysis worker iteration failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
