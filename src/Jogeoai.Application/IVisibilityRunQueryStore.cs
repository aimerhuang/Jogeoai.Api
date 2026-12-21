using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>跨 Provider 的运行历史和 HTTP 幂等键查询。</summary>
public interface IVisibilityRunQueryStore
{
    /// <summary>在读取可变配置前按租户和幂等键查找原始运行。</summary>
    Task<VisibilityRunReplay?> FindReplayAsync(Guid tenantId, string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>按租户、站点和筛选条件稳定分页读取运行历史。</summary>
    /// <remarks><paramref name="requiredWebExecutor"/> 可选，只接受 android_browser，非法值抛出 400 <c>INVALID_WEB_EXECUTOR</c>；它与其他筛选一起绑定游标。</remarks>
    Task<CursorPage<VisibilityRunSummary>> ListSiteRunsAsync(Guid tenantId, Guid siteId, string? status,
        string? provider, DateTimeOffset? from, DateTimeOffset? to, string? cursor, int limit,
        string? requiredWebExecutor = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按 Run 统计网页端周期 Run（检测 Provider 为 web_collector）中未采集（cancelled）的检测数；只读。没有未采集检测的 Run 不在结果里。
    /// App 周期 Run 的未采集数由 <see cref="IAppCollectionStore.CountNotCollectedAsync"/> 读取。
    /// </summary>
    Task<IReadOnlyDictionary<Guid, int>> CountWebNotCollectedAsync(Guid tenantId, IReadOnlyList<Guid> runIds,
        CancellationToken cancellationToken = default);
}
