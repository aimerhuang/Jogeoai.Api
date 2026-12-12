using System.Runtime.ExceptionServices;
using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Worker;

/// <summary>
/// 公开榜单的每周任务（design.md 4.4）：启动后立即执行一轮，之后每 5 分钟一轮——到点建新一期并发起采集，
/// 再检查采集中的各期，回答齐了或超过等待上限时计算。只在 <c>PublicRanking:Worker:Enabled=true</c> 时注册。
/// 榜单的表不存在（迁移 076 未执行）时记一条警告并停止本任务，不影响其他后台任务；其他异常记录异常类型名后等下一轮。
/// 单独一期的异常在采集器内部逐期隔离；建采集整体失败时同一轮的计算照常执行。
/// </summary>
public sealed class PublicRankingWorker(ILogger<PublicRankingWorker> logger, IPublicRankingCollector collector) : BackgroundService
{
    /// <summary>两轮之间的间隔。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 执行一轮；表不存在时返回 false（调用方应停止本任务）。建期与建采集整体失败（不是取消、不是未迁移）时照常执行计算，
    /// 计算完成后再把建采集的异常抛给调用方记录；两者都失败时先记一条建采集失败的错误日志，再抛出计算的异常。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<bool> RunPassAsync(CancellationToken cancellationToken = default)
    {
        var started = 0;
        ExceptionDispatchInfo? startFailure = null;
        try
        {
            started = await collector.StartDueAsync(cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.Code == PublicRankingErrorCodes.SchemaNotMigrated)
        {
            return Stop();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            startFailure = ExceptionDispatchInfo.Capture(exception);
        }

        int computed;
        try
        {
            computed = await collector.ComputeDueAsync(cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.Code == PublicRankingErrorCodes.SchemaNotMigrated)
        {
            return Stop();
        }
        catch when (startFailure is not null)
        {
            logger.LogError("Public ranking start step failed with {ExceptionType} before computing also failed.",
                startFailure.SourceException.GetType().Name);
            throw;
        }
        if (started > 0 || computed > 0)
            logger.LogInformation("Public ranking pass started {Started} collections and computed {Computed} editions.", started, computed);
        startFailure?.Throw();
        return true;
    }

    private bool Stop()
    {
        logger.LogWarning("Public ranking tables are missing (migration 076 not applied); the public ranking worker is stopped.");
        return false;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await RunPassAsync(stoppingToken)) return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning("Public ranking pass failed with {ExceptionType}.", exception.GetType().Name);
            }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
