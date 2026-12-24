using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 系统告警的进程内缓冲（单例）：按同类键合并，最多 <see cref="Capacity"/> 类，写满时丢弃新的类别。
/// 由 <see cref="SystemAlertWriterService"/> 定期落库；进程被强制结束时最多丢失一个周期的计数。
/// </summary>
/// <param name="time">时钟。</param>
public sealed class SystemAlertBuffer(TimeProvider? time = null) : ISystemAlertRecorder
{
    /// <summary>最多同时缓冲的告警类别数。</summary>
    public const int Capacity = 256;

    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Lock gate = new();
    private Dictionary<string, SystemAlertBatchItem> items = new(StringComparer.Ordinal);
    private long dropped;

    /// <inheritdoc />
    public void Record(SystemAlertSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var now = clock.GetUtcNow();
        Merge(new SystemAlertBatchItem(signal, 1, now, now));
    }

    /// <summary>取出并清空当前缓冲。</summary>
    public IReadOnlyList<SystemAlertBatchItem> Drain()
    {
        lock (gate)
        {
            if (items.Count == 0) return [];
            var drained = items.Values.ToArray();
            items = new(StringComparer.Ordinal);
            return drained;
        }
    }

    /// <summary>把没有写入成功的告警放回缓冲，与期间新发生的同类合并。</summary>
    /// <param name="item">告警。</param>
    public void Restore(SystemAlertBatchItem item) => Merge(item);

    /// <summary>取出并清零因写满而丢弃的次数。</summary>
    public long TakeDropped()
    {
        lock (gate)
        {
            var value = dropped;
            dropped = 0;
            return value;
        }
    }

    private void Merge(SystemAlertBatchItem item)
    {
        var key = item.Signal.Fingerprint();
        lock (gate)
        {
            if (items.TryGetValue(key, out var existing))
                items[key] = new SystemAlertBatchItem(item.LastSeenAt >= existing.LastSeenAt ? item.Signal : existing.Signal,
                    existing.Occurrences + item.Occurrences,
                    item.FirstSeenAt < existing.FirstSeenAt ? item.FirstSeenAt : existing.FirstSeenAt,
                    item.LastSeenAt > existing.LastSeenAt ? item.LastSeenAt : existing.LastSeenAt);
            else if (items.Count < Capacity) items[key] = item;
            else dropped += item.Occurrences;
        }
    }
}

/// <summary>
/// 每 10 秒把 <see cref="SystemAlertBuffer"/> 写入数据库，停机时再写一次（API 与 Worker 都注册）。数据库出错时放回缓冲下次再写；
/// 迁移 095 未执行时丢弃本批，只记一次警告。
/// </summary>
/// <param name="buffer">缓冲。</param>
/// <param name="store">告警存储。</param>
/// <param name="logger">日志。</param>
public sealed partial class SystemAlertWriterService(SystemAlertBuffer buffer, ISystemAlertStore store, ILogger<SystemAlertWriterService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private bool schemaWarned;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) await FlushAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; StopAsync writes what is left.
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!cancellationToken.IsCancellationRequested) await FlushAsync(cancellationToken);
    }

    /// <summary>写入当前缓冲；除停机取消外不抛异常。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (buffer.TakeDropped() is > 0 and var dropped) BufferFull(logger, dropped);
        var batch = buffer.Drain();
        for (var index = 0; index < batch.Count; index++)
        {
            try
            {
                if (await store.RecordAsync(batch[index], cancellationToken))
                {
                    schemaWarned = false;
                    continue;
                }
                if (!schemaWarned) SchemaMissing(logger);
                schemaWarned = true;
                return;
            }
            catch (Exception exception)
            {
                // Not written (or unknown): keep this one and the rest for the next round.
                for (var rest = index; rest < batch.Count; rest++) buffer.Restore(batch[rest]);
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) return;
                WriteFailed(logger, exception.GetType().Name);
                return;
            }
        }
    }

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Table system_alerts is missing (migration 095 not applied); system alerts are not stored.")]
    private static partial void SchemaMissing(ILogger logger);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Warning, Message = "Writing system alerts failed ({ErrorType}); retrying in the next round.")]
    private static partial void WriteFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 7303, Level = LogLevel.Warning, Message = "The system alert buffer was full; {Dropped} occurrences were dropped.")]
    private static partial void BufferFull(ILogger logger, long dropped);
}
