using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>品牌当前周期的采集完成度复核，每个平台一项。</summary>
public interface ICollectionCoverageService
{
    /// <summary>
    /// 读取品牌当前周期的采集完成度：每个已启用平台的应采数、已采数、进行中数、失败数、未生成数、未到采集时间数，以及缺失的提问与原因码。
    /// 应采按当前配置重算（启用提问 × 本周期到期的启用平台，套用采集范围；国内平台另按提问规则与人工排除剔除）；暂不可用的平台只统计本周期已有的任务。
    /// 只读：不创建计划、运行或任务，不加锁。积分字段总是计算，是否对调用者隐藏由接口层决定。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在、属于其他租户或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionCoverageView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 一键补采：补采当前周期还没有采到结果的「提问 × 平台」组合，还没到采集时间的不补。国外平台先算（为缺失组合建立一轮按每日监控计费的运行，
    /// 不够整批则不建），国内平台按剩余积分够几条补几条：本周期还没结束的任务只重新下发、不新建，正在采集的跳过，都已结束且未采到或还没有任务的
    /// 组合插入一个补采时隙，由当时可用的渠道采集；平台暂不可用的不新建。两部分合成一个结果。
    /// 同一个幂等键每部分最多建立一轮运行或一个补采时隙，重复调用直接返回它们；客户端的键只以摘要保存。
    /// 业务原因（余额不足、平台暂不可用、计划暂停、监控未开始、定时采集进行中等）不抛异常，在结果里说明。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="idempotencyKey">客户端的 Idempotency-Key（8–191 个字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">缺少幂等键为 400 IDEMPOTENCY_KEY_REQUIRED，长度不符为 400 INVALID_IDEMPOTENCY_KEY；
    /// 品牌不存在、属于其他租户或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, CancellationToken cancellationToken = default);
}
