namespace Jogeoai.Application;

/// <summary>过期分析快照（analytics_snapshots）的清理存储；每次调用删除一批。</summary>
public interface IAnalyticsSnapshotCleanupStore
{
    /// <summary>
    /// 删除一批过期时间早于截止时间的快照行，连同它们在 analytics_snapshot_projections 的子行（先删子行再删父行），
    /// 返回删除的快照行数。返回值小于 <paramref name="batchSize"/> 表示当前已没有更多可删的行。
    /// </summary>
    /// <param name="cutoff">截止时间（UTC）；只删除 expires_at 早于它的快照。</param>
    /// <param name="batchSize">本批最多删除的快照行数，必须大于 0。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> DeleteExpiredBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken = default);
}
