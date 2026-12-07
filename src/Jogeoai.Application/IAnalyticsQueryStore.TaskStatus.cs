using Jogeoai.Domain;

namespace Jogeoai.Application;

public partial interface IAnalyticsQueryStore
{
    /// <summary>
    /// 任务透视：当前品牌采集任务的实时计数（排队中、执行中、解析中，忽略 from / to）与所选区间计数（已完成、采集失败、App 未采集）。
    /// 筛选只使用 provider、engine、device、collectionScope、captureMode、evidenceClass、from、to、timeZone；不创建也不读取分析快照。
    /// 未传 collectionScope 时去掉被停用的模型（057）与关闭的渠道（060），显式 collectionScope 时与回答记录列表一致不做排除。
    /// 品牌不属于该团队时返回 RESOURCE_NOT_FOUND。
    /// </summary>
    Task<MonitoringTaskStatusView> MonitoringTaskStatusAsync(Guid tenantId, Guid siteId, AnalyticsFilterRequest request,
        CancellationToken cancellationToken = default);
}
