using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页端计划（<see cref="Jogeoai.Domain.PromptMonitoringIdentity.WebScheduleName"/>）的对齐入口，供保存目标、开启监控与团队下发调用。
/// 实现由按渠道参数化的 <see cref="AppMonitoringPlan"/> 提供；网页端面向全部租户，不经过 App 开放名单判断。
/// </summary>
internal static class WebMonitoringPlan
{
    /// <summary>
    /// 对齐品牌的网页端计划：品牌有启用的网页端目标、且正在开启监控（<paramref name="starting"/>）或品牌已在监控（已有主计划或 App 计划）时，
    /// 缺计划就新建（新建时按主计划 / App 计划的暂停状态，启用时插入即时时隙）；已有计划时刷新快照，启用状态与时区跟随主计划
    /// （没有主计划时跟随 App 计划），启用中且有当前周期尚未覆盖的组合时插入即时时隙。品牌没有启用的网页端目标时保留计划和启停状态
    /// （时隙按「没有到期目标」跳过），与 App 计划相同。<paramref name="starting"/> 为 false 且品牌还没有开启监控时从不新建计划、
    /// 不插入即时时隙；这里从不建运行、任务或积分预留（即时时隙由 Worker 展开时整批预留）。品牌或租户不是启用状态（含冻结）时什么都不做。
    /// </summary>
    internal static Task ReconcileAsync(MySqlDatabase database, Guid tenant, Guid site, bool starting, CancellationToken ct)
        => AppMonitoringPlan.ReconcileAsync(database, tenant, site, starting, CycleChannel.Web, ct);
}
