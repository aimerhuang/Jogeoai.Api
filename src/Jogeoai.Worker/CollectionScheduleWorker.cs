using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Worker;

/// <summary>领取到期计划并恢复尚未关联 Run 的时隙。</summary>
public sealed class CollectionScheduleWorker(
    ILogger<CollectionScheduleWorker> logger,
    ICollectionScheduleStore schedules,
    ICloroVisibilityStore runs) : BackgroundService
{
    private const int BatchSize = 20;
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)
    ];
    private readonly Dictionary<Guid, (int Failures, DateTimeOffset RetryAt)> retries = [];

    /// <summary>执行一轮计划领取和 pending 时隙恢复。</summary>
    public async Task<int> ProcessOnceAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        try
        {
            await schedules.MaterializeDueSlotsAsync(nowUtc, BatchSize, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Failed to materialize collection slots ({ExceptionType}).", ex.GetType().Name);
        }

        var pending = await schedules.GetPendingSlotsAsync(100, cancellationToken);
        var candidates = pending.Select(slot => slot.Id).ToHashSet();
        foreach (var id in retries.Keys.Where(id => !candidates.Contains(id)).ToArray()) retries.Remove(id);

        var completed = 0;
        // Even a slow round may outlast the maximum backoff. Share the batch between due retries and fresh slots,
        // and let either group use all remaining places when the other group has little or no work.
        var dueRetries = pending.Where(slot => retries.TryGetValue(slot.Id, out var failure) && failure.RetryAt <= nowUtc)
            .OrderBy(slot => retries[slot.Id].RetryAt).ToArray();
        var fresh = pending.Where(slot => !retries.ContainsKey(slot.Id));
        var batch = dueRetries.Take(BatchSize / 2).Concat(fresh).Concat(dueRetries.Skip(BatchSize / 2)).Take(BatchSize).ToArray();
        foreach (var slot in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await schedules.ProcessSlotAsync(slot, runs, cancellationToken)) completed++;
                retries.Remove(slot.Id);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var failures = Math.Min(retries.GetValueOrDefault(slot.Id).Failures + 1, RetryDelays.Length);
                var retryAt = nowUtc + RetryDelays[failures - 1];
                retries[slot.Id] = (failures, retryAt);
                logger.LogWarning("Schedule slot {SlotId} for schedule {ScheduleId}, site {SiteId} failed with {ReasonCode}; next retry at {RetryAt}.",
                    slot.Id, slot.ScheduleId, slot.SiteId, ex is CollectorStoreException error ? error.Code : ex.GetType().Name, retryAt);
            }
        }
        return completed;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var completed = await ProcessOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (completed > 0) logger.LogInformation("Created {Count} scheduled Runs.", completed);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning("Schedule loop failed with {ExceptionType}.", exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }
}
