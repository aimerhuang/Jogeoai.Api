using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 管理员「补采今日」（后台「模型配置」）：模型关闭期间错过当天定时采集、重新打开后，对所有用到该模型的活动品牌逐个判断，
/// 只补该模型当前周期还缺的组合，API 与 App 两个渠道各补一次，积分按渠道分别判断。2026-12-17 起不限次数，App 渠道不受采集端状态影响
/// （与后台「全局补采」同一口径，只限该模型）。
/// </summary>
public interface IModelBackfillTodayService
{
    /// <summary>
    /// 对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个补采当前周期还缺的该模型组合，并返回汇总与逐品牌结果。
    /// 每次调用按当时状态重新检查；同一个幂等键重试时返回该键已发起的补采，不重复下发。本次新发起、新排队或重新下发了补采时写一条后台审计记录
    /// （collection.model_backfill_today，摘要只含计数）。
    /// </summary>
    /// <param name="engine">引擎代码。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="idempotencyKey">本次调用的幂等键（可选，8–191 个字符）；不带时服务端为本次调用生成一个。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">未知模型 404 MODEL_NOT_FOUND；模型当前停用 400 MODEL_DISABLED；原因过长 400 INVALID_REASON；
    /// 幂等键长度不符 400 INVALID_IDEMPOTENCY_KEY；迁移 057 未执行 503 MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED。</exception>
    Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, string? idempotencyKey,
        CancellationToken cancellationToken = default);
}
