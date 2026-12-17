using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>品牌当前周期的采集完成度复核（API 与 App 两个渠道分开计算）。</summary>
public interface ICollectionCoverageService
{
    /// <summary>
    /// 读取品牌当前周期的采集完成度：应采数、已采数、进行中数、失败数、未生成数、未到采集时间数，以及缺失的「提问 × 目标」与原因码。
    /// 应采按当前配置重算（启用提问 × 本周期到期的启用目标，套用提问平台范围、模型显示开关与渠道开关；App 渠道另按 App 提问规则与平台入口剔除）。
    /// 只读：不创建计划、运行或任务，不加锁。积分字段总是计算，是否对调用者隐藏由接口层决定。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在、属于其他租户或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionCoverageView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 一键补采：对两个渠道的缺失项（失败与未生成）发起补采，还没到采集时间的组合不补。
    /// API 渠道为缺失组合建立一轮按每日监控计费的运行；App 渠道把本周期还开着的任务（排队、等重试、重试预算暂停、租约过期）原地重新下发，
    /// 为本周期内已记为未采集（积分已释放）或还没有任务的组合插入一个补采时隙，设备正持有有效租约的跳过，暂停的平台照常下发
    /// （12-17-backfill-today-regardless-collector）。
    /// 同一个幂等键每个渠道最多建立一轮运行或一个补采时隙，重复调用直接返回它们；客户端的键只以摘要保存。
    /// 业务原因（余额不足、Provider 未配置、计划暂停、监控未开始、定时采集进行中等）不抛异常，在对应渠道的结果里说明。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="idempotencyKey">客户端的 Idempotency-Key（8–191 个字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">缺少幂等键为 400 IDEMPOTENCY_KEY_REQUIRED，长度不符为 400 INVALID_IDEMPOTENCY_KEY；
    /// 品牌不存在、属于其他租户或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, CancellationToken cancellationToken = default);
}
