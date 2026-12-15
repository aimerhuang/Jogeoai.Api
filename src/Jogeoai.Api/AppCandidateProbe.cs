namespace Jogeoai.Api;

/// <summary>
/// 候选等待的后台探测（只在 API 进程注册，Worker 不注册）。没有等待者时阻塞在信号上，不查库；有等待者时按
/// AppChannel:CandidateWait:ProbeIntervalMs（默认 2 秒）每个 API 实例执行一轮聚合探测（<see cref="IAppCandidateQuery"/>：
/// 先一条 EXISTS 预检查，有可领任务时再读候选），新等待登记或进程内事件（<see cref="IAppDispatchSignal.Pulse"/>）时去抖 150 毫秒后提前一轮。
/// 查询异常时记警告，所有等待继续，连续失败按有上限（10 秒）的退避重试。进程停止时结束全部等待。
/// </summary>
/// <param name="registry">等待登记表。</param>
/// <param name="query">候选查询。</param>
/// <param name="options">App 渠道配置。</param>
/// <param name="logger">日志。</param>
public sealed class AppCandidateProbe(AppCandidateWaitRegistry registry, IAppCandidateQuery query, IOptions<AppChannelOptions> options,
    ILogger<AppCandidateProbe> logger) : BackgroundService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(options.Value.CandidateWait.ProbeIntervalMs);
        var failures = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (registry.Count == 0)
                {
                    // Nothing waits: no query at all until a wait registers (it pulses) or an in-process event arrives.
                    await registry.WaitForSignalAsync(Timeout.InfiniteTimeSpan, stoppingToken);
                    await Task.Delay(Debounce, stoppingToken);
                    continue;
                }
                var waiting = registry.Snapshot().Select(waiter => waiter.NodeId).Distinct(StringComparer.Ordinal).ToArray();
                var delay = interval;
                try
                {
                    if (waiting.Length > 0 && await query.ProbeAsync(waiting, stoppingToken) is { } snapshot) registry.Deliver(snapshot);
                    failures = 0;
                }
                // Any failure that is not the shutdown (including a driver-side cancellation or timeout) keeps the waits and backs off:
                // an exception escaping ExecuteAsync would stop the whole API host.
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    failures++;
                    var backoff = TimeSpan.FromMilliseconds(Math.Min(MaxBackoff.TotalMilliseconds, interval.TotalMilliseconds * Math.Pow(2, failures)));
                    delay = backoff;
                    logger.LogWarning("App candidate probe failed with {ExceptionType} ({Failures} in a row); waits continue, next probe in {Delay} ms.",
                        exception.GetType().Name, failures, (int)backoff.TotalMilliseconds);
                }
                // After a failure the back-off is not shortened by signals; otherwise a signal starts the next round early.
                if (failures > 0) await Task.Delay(delay, stoppingToken);
                else if (await registry.WaitForSignalAsync(delay, stoppingToken)) await Task.Delay(Debounce, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <inheritdoc />
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        registry.Stop();
        return base.StopAsync(cancellationToken);
    }
}
