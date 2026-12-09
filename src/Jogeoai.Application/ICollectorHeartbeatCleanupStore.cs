namespace Jogeoai.Application;

/// <summary>采集尝试表（collector_attempts）中过期心跳行的清理存储；每次调用删除一批。</summary>
public interface ICollectorHeartbeatCleanupStore
{
    /// <summary>
    /// 删除一批 event_kind 为 heartbeat、创建时间早于截止时间的行，返回删除的行数；其他事件类型的行不受影响。
    /// 返回值小于 <paramref name="batchSize"/> 表示当前已没有更多可删的行。
    /// </summary>
    /// <param name="cutoffUtc">截止时间（UTC）；只删除 created_at 早于它的心跳行。</param>
    /// <param name="batchSize">本批最多删除的行数，必须大于 0。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> DeleteExpiredBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default);
}
