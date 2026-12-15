using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 管理员「补采今日」（后台「模型配置」）：模型关闭期间错过当天定时采集、重新打开后，对所有用到该模型的活动品牌逐个判断，
/// 只补该模型今天缺失的组合，API 与 App 两个渠道各补一次，积分按渠道分别判断。
/// </summary>
public interface IModelBackfillTodayService
{
    /// <summary>
    /// 对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个补采今天缺失的该模型组合，并返回汇总与逐品牌结果。
    /// 同一品牌、同一模型、同一品牌本地日期最多补采一次，重复调用返回已有的补采。本次新发起了补采时写一条后台审计记录
    /// （collection.model_backfill_today，摘要只含计数）。
    /// </summary>
    /// <param name="engine">引擎代码。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">未知模型 404 MODEL_NOT_FOUND；模型当前停用 400 MODEL_DISABLED；原因过长 400 INVALID_REASON；
    /// 迁移 057 未执行 503 MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED。</exception>
    Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, CancellationToken cancellationToken = default);
}
