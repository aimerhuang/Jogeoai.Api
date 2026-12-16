using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 每日监控时刻（迁移 087 monitoring_round_settings，每天只有一轮）的读取与后台写入。读取在进程内缓存 30 秒（API 与 Worker 各自一份），
/// 本进程保存后立即失效；写计划与决定截止的路径在各自事务内直接读表，不受缓存影响。
/// 未执行迁移 087 时读取返回 <see cref="MonitoringRoundTimes.Default"/>，只有后台读写抛 503 <see cref="MonitoringRoundTimes.SchemaNotMigratedCode"/>。
/// </summary>
public interface IMonitoringRoundSettingsStore
{
    /// <summary>当前生效的每日监控时刻（缓存 30 秒）；未迁移或缺行时为默认值。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<MonitoringRoundTimes> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>后台视图：每日监控时刻、最后修改人与时间，不走缓存；未迁移时 503。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<MonitoringRoundTimesView> GetViewAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存每日监控时刻，并在同一事务里对齐主计划与 App 计划的时刻与下一个时隙、把在途 App 周期任务的截止移到新时刻、写一条后台审计。
    /// 规则不满足 400 <see cref="MonitoringRoundTimes.InvalidCode"/>；<paramref name="expectedUpdatedAt"/> 与当前最后修改时间不一致
    /// 409 <see cref="MonitoringRoundTimes.ConflictCode"/>；未迁移 503。值没有变化时不写入、不审计。
    /// </summary>
    /// <param name="times">新的每日监控时刻。</param>
    /// <param name="expectedUpdatedAt">可选的预期最后修改时间。</param>
    /// <param name="actor">操作的系统管理员。</param>
    /// <param name="reason">可选的修改原因（最多 500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<MonitoringRoundTimesSaveResult> SaveAsync(MonitoringRoundTimes times, DateTimeOffset? expectedUpdatedAt, AdminActor actor, string? reason,
        CancellationToken cancellationToken = default);
}
