using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 采集端运行参数（迁移 068 collector_runtime_settings）的读取与管理写入：心跳间隔与网页探测间隔。
/// 读取在进程内缓存 30 秒（API 与 Worker 各自一份），本进程保存后立即失效，跨进程最多滞后 30 秒。
/// 未执行迁移 068 时读取返回默认值 60 / 120，只有管理读写抛 503 <see cref="CollectorRuntimeSettings.SchemaNotMigratedCode"/>。
/// </summary>
public interface ICollectorRuntimeSettings
{
    /// <summary>当前生效的运行参数；未迁移或缺行时为 <see cref="CollectorRuntimeSettings.Default"/>。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CollectorRuntimeSettings> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>管理视图：两个值、最后修改人与时间，不走缓存；未迁移时 503。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CollectorRuntimeSettingsView> GetViewAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存两个间隔并返回新视图。值越界 400 <see cref="CollectorRuntimeSettings.InvalidCode"/>；
    /// <paramref name="expectedUpdatedAt"/> 与当前最后修改时间不一致 409 <see cref="CollectorRuntimeSettings.VersionConflictCode"/>；
    /// 未迁移时 503。值没有变化时不写入、不记事件；实际变更在同一事务里向 collector_app_events 写一条
    /// <see cref="CollectorRuntimeSettings.ChangedEventKind"/>（操作人、两个参数的旧值与新值）。
    /// </summary>
    /// <param name="heartbeatIntervalSeconds">心跳间隔（秒），15–300。</param>
    /// <param name="webProbeIntervalSeconds">网页探测间隔（秒），60–300；为空时保留库内原值（安卓网页采集下线后只为兼容保留）。</param>
    /// <param name="expectedUpdatedAt">可选的预期最后修改时间。</param>
    /// <param name="actor">操作的系统管理员用户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CollectorRuntimeSettingsView> SaveAsync(int heartbeatIntervalSeconds, int? webProbeIntervalSeconds, DateTimeOffset? expectedUpdatedAt,
        Guid actor, CancellationToken cancellationToken = default);
}
