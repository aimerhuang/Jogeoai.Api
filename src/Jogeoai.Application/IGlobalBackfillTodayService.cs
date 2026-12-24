using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台「全局补采」（后台「任务监控」页，task 12-17-backfill-today-regardless-collector）：一次查遍全部活动品牌的全部启用平台，
/// 当前周期没有采到结果的组合都重新下发，不受采集端状态影响；客户不需要自己点补采。
/// </summary>
public interface IGlobalBackfillTodayService
{
    /// <summary>
    /// 对全部活动品牌（活动或冻结团队下、有任一启用的监控平台，排除内部系统租户）逐个、顺序处理：
    /// 团队冻结 → TENANT_FROZEN；国外平台补今天失败或未生成的组合；国内平台（在国外之后）把本周期还没结束的任务重新下发，
    /// 为都已结束且未采到或没有任务的组合排入补采，正在采集的跳过。两部分各自须有覆盖全部新组合的余额，不足时该部分整体跳过。
    /// 单个品牌出错只影响该品牌（BACKFILL_FAILED）。不限次数：每次按当时状态重新检查；同一幂等键重试返回该键已发起的补采，不重复下发。
    /// 本次新排队或重新下发了补采时写一条后台审计记录（collection.global_backfill_today，目标 feature_flag / all，摘要只含计数）；
    /// 请求中途取消时也为已经下发的部分写审计。
    /// </summary>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="idempotencyKey">本次调用的幂等键（必填，8–191 个字符）；服务端只保存它的摘要。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">缺少幂等键 400 IDEMPOTENCY_KEY_REQUIRED；长度不符 400 INVALID_IDEMPOTENCY_KEY；原因过长 400 INVALID_REASON。</exception>
    Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason, CancellationToken cancellationToken = default);
}
