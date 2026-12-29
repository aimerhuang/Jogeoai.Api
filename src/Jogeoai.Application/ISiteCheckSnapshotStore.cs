using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>首页完整诊断的快照（迁移 097）：保留 7 天，凭检测编号读取。</summary>
public interface ISiteCheckSnapshotStore
{
    /// <summary>保存一份快照。没有执行 097 时不保存并返回 false。</summary>
    /// <param name="snapshot">完整诊断。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> SaveAsync(SiteCheckSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>读取没有过期的快照；不存在、已过期或没有执行 097 时为空。</summary>
    /// <param name="checkId">检测编号。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteCheckSnapshot?> FindAsync(Guid checkId, CancellationToken cancellationToken = default);

    /// <summary>删除过期的快照，返回条数。已领取的报告有自己的内容，不受影响。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default);
}
