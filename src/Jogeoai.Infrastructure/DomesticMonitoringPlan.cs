using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 国内平台计划（<see cref="PromptMonitoringIdentity.DomesticScheduleName"/>，Trellis 12-23-domestic-channel-unify）的对齐入口，供保存目标、
/// 开启监控、团队下发与 Worker 调用。每个品牌一个计划，取代 App 计划与网页端计划；实现由 <see cref="AppMonitoringPlan"/> 提供。
/// </summary>
internal static class DomesticMonitoringPlan
{
    /// <summary>
    /// 对齐品牌的国内平台计划：品牌有启用的国内平台目标、且正在开启监控（<paramref name="starting"/>）或已有主计划时，缺计划就新建；
    /// 已有计划时刷新快照，启用状态与时区跟随主计划（没有主计划时保持自己的）。启用中且有当前周期尚未覆盖、平台可用的组合时插入即时时隙（可用积分不够一条时不插；因积分不足整轮跳过的组合留给下一次到期的轮次）。
    /// 旧配置还没有转换（迁移 094）时什么都不做；转换之后 App 计划与网页端计划的对齐入口什么都不做。
    /// </summary>
    /// <param name="database">业务数据库。</param>
    /// <param name="tenant">租户标识。</param>
    /// <param name="site">品牌标识。</param>
    /// <param name="appOpen">App 渠道是否对该租户开放；不开放时以 App 为主的平台改用备用渠道。</param>
    /// <param name="starting">是否正在开启监控；为 false 时不会为还没有监控的品牌新建计划。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>当前周期还缺多少组合，或本次不立即采集的原因；计划不适用于该品牌时为空。</returns>
    internal static Task<AppMonitoringPlan.InstantPlan?> ReconcileAsync(MySqlDatabase database, Guid tenant, Guid site, bool appOpen, bool starting, CancellationToken ct)
        => AppMonitoringPlan.ReconcileAsync(database, tenant, site, starting, CycleChannel.Platform, ct, appOpen);
}
