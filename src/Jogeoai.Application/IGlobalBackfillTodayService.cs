using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台「全局补采」（后台「任务监控」页，task 12-17-backfill-today-regardless-collector）：一次查遍全部活动品牌的全部启用平台（API 与 App），
/// 当前周期没有采到结果的组合都重新下发，不受采集端状态影响；客户不需要自己点补采。
/// </summary>
public interface IGlobalBackfillTodayService
{
    /// <summary>
    /// 对全部活动品牌（活动或冻结团队下、有任一启用的 API 或 App 监控目标，排除内部系统租户）逐个、顺序处理：
    /// 团队冻结 → TENANT_FROZEN；API 渠道补今天失败或未生成的组合（整轮积分不够不建运行）；App 渠道（在 API 之后）把本周期还开着的任务
    /// 原地重新下发、为已作废或没有任务的组合排入补采（余额须覆盖新排队组合的预计积分），设备正在采的组合跳过，暂停的平台照常下发。
    /// 单个品牌出错只影响该品牌（BACKFILL_FAILED）。不限次数：每次按当时状态重新检查；同一幂等键重试返回该键已发起的补采，不重复下发。
    /// 本次新发起、新排队或重新下发了补采时写一条后台审计记录（collection.global_backfill_today，目标 feature_flag / all，摘要只含计数）；
    /// 请求中途取消时也为已经下发的部分写审计。
    /// </summary>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="idempotencyKey">本次调用的幂等键（必填，8–191 个字符）；服务端只保存它的摘要。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">缺少幂等键 400 IDEMPOTENCY_KEY_REQUIRED；长度不符 400 INVALID_IDEMPOTENCY_KEY；原因过长 400 INVALID_REASON。</exception>
    Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason, CancellationToken cancellationToken = default);
}
