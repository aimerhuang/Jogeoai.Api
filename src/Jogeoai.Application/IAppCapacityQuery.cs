using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 各采集平台的容量视图（App 与网页端分开）（design 6.5）：限速上限、实测产能、周容量、周需求与预计排不到。只读，不加锁。
/// 计算规则在 <see cref="AppCapacityRules"/>；预估（阶段 8A）与运营视图、每日汇报（阶段 8B）读同一份数据。
/// </summary>
public interface IAppCapacityQuery
{
    /// <summary>
    /// 读取每个已知平台（按 <see cref="AppChannelDefinition.Platforms"/> 的顺序）在一个渠道上的当前容量视图。国内平台目标的周需求计在它此刻使用的渠道上。
    /// 周需求只统计 App 渠道开放范围里的租户（Collector:AppTenantIds，AppChannel:OpenToAllTenants 开启时为全部租户）；开关关闭且名单为空时每个平台的周需求都是 0。迁移 049 未部署时返回 503 APP_CHANNEL_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="channel">渠道：App（默认）或网页端；网页端的周需求不受开放范围限制。</param>
    Task<IReadOnlyList<AppPlatformCapacity>> GetPlatformCapacitiesAsync(CancellationToken cancellationToken = default,
        CycleChannel channel = CycleChannel.App);
}
