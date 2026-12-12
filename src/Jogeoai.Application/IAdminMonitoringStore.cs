using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 全平台任务大盘与计划时隙监控（仅系统管理员，只读，不写审计）。调用方必须先完成系统管理员校验。
/// 只统计未删除的租户；includeSystemTenants 为否时排除系统租户。参数非法时抛出 400：limit 超出 1–100 为 INVALID_LIMIT，
/// 游标无法解析为 INVALID_CURSOR，其余为 INVALID_QUERY。租户或品牌查不到时返回空结果，不是 404。
/// </summary>
public interface IAdminMonitoringStore
{
    /// <summary>
    /// 概览：实时的排队中、执行中、分析中与进行中的轮次，以及窗口内的已完成、失败、未采集、成功率与失败原因，按 Provider 与模型分组。
    /// 实时部分最多缓存 10 秒，窗口部分最多缓存 60 秒；part=live 时不计算窗口部分。
    /// </summary>
    /// <param name="query">查询参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminMonitoringOverview> GetOverviewAsync(AdminMonitoringOverviewQuery query, CancellationToken cancellationToken = default);

    /// <summary>轮次列表：按创建时间倒序游标分页。不传时间范围时，state=active 不限时间，其余默认最近 24 小时；跨度不超过 7 天。</summary>
    /// <param name="query">查询参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminMonitoringRunPage> ListRunsAsync(AdminMonitoringRunsQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// 某一天（北京时间，按物化时间归日）的计划时隙：当天汇总加按物化时间倒序的游标分页。汇总最多缓存 30 秒，列表不缓存。
    /// </summary>
    /// <param name="query">查询参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminMonitoringSlotPage> ListScheduleSlotsAsync(AdminMonitoringSlotsQuery query, CancellationToken cancellationToken = default);

    /// <summary>逾期未生成时隙的计划：已启用且下一个时隙时间早于当前时间 15 分钟以上，逾期最久的在前，游标分页。</summary>
    /// <param name="query">查询参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminMonitoringOverduePage> ListOverdueSchedulesAsync(AdminMonitoringOverdueQuery query, CancellationToken cancellationToken = default);
}
