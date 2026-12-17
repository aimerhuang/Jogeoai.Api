using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>为登录后的已选问题启动并查询后台每日监控。</summary>
public interface IPromptMonitoringService
{
    /// <summary>幂等建立每日计划和首轮采集，保留已经暂停的计划。</summary>
    Task<PromptMonitoringView> EnsureAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>读取当前计划与真实执行进度，不创建任务。</summary>
    Task<PromptMonitoringView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 纯读：只读出已保存的计划与执行进度，不对账（不更新主计划的选择与监控目标）、不建计划（含 App 计划）、不插入时隙（含 App 即时时隙）。
    /// 供系统管理员的只读视角使用；返回结构与 <see cref="GetAsync"/> 相同，内容是对账之前已保存的状态。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<PromptMonitoringView> ReadAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>预估新增问题后每轮检测与积分（与每日监控预留同一矩阵），只读，不创建计划或任务。</summary>
    Task<PromptMonitoringEstimateView> EstimateAsync(Guid tenantId, Guid siteId, PromptMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>预估品牌监控目标草稿（模型 × 回答模式 × 采集频率）的每周与下一轮检测、积分，只读，不保存目标。</summary>
    Task<MonitoringTargetsEstimateView> EstimateTargetsAsync(Guid tenantId, Guid siteId, MonitoringTargetsEstimateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预估团队默认监控配置草稿对所有启用且跟随品牌的影响：逐个品牌把草稿物化为该品牌的目标后复用品牌目标预估，再汇总每周与下一轮积分；
    /// 只读，不保存。
    /// </summary>
    Task<TeamMonitoringEstimateView> EstimateTeamMonitoringAsync(Guid tenantId, TeamMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 新建提问后的立即采集：对仍为启用状态的新提问 × 它的全部有效单元格（不看采集频率）建立一轮按每日监控计费的运行，
    /// 当天已采集的组合不重复采集。品牌尚无监控计划时建立计划与首轮。不适用（没有提问、计划无法建立且没有可报告的原因）时返回 null；
    /// 业务原因（余额不足、服务不可用、计划暂停等）不抛异常，而是返回 skipped 结果。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="promptIds">本次实际新建的提问标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<InstantCollectionView?> CollectNewPromptsAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 提问平台范围变更后，对新增的有效模型单元格立即补采一次（该提问 × 新增单元格）；没有新增、或保存前后提问不是启用状态时返回 null。
    /// 业务原因不抛异常，而是返回 skipped 结果。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="before">保存前的提问（须与本次更新的预期版本一致）。</param>
    /// <param name="after">保存后的提问。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<InstantCollectionView?> CollectAddedTargetsAsync(Guid tenantId, Guid siteId, PromptView before, PromptView after,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 提问写入（新建、导入、批量创建、编辑、启停）后同步品牌的 App 计划：当前周期尚未覆盖的「提问 × App 平台」（例如新提问、
    /// 新启用的提问、平台范围新加入 App 平台）立即进入一个即时时隙，Worker 下一轮展开成采集任务，不等下一个每周时隙。
    /// 尽力而为：租户未开放 App 渠道、计划不存在或已暂停时不做任何事，失败不抛异常，下一次懒对账会重试。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SyncAppPlanAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// API 渠道的一键补采：对品牌今天失败（检测都已失败）与未生成（采集已开始但没有检测）的「提问 × 模型」建立一轮按每日监控计费的运行，
    /// 发起人与立即采集相同，之后的定时采集、立即采集都按同日去重认它，不会再采一次。还没到采集时间的组合不补。
    /// 同一个幂等键摘要最多建立一轮运行，再次调用直接返回它（不重新计算）。不会自动开启监控（没有主计划时返回 MONITORING_NOT_STARTED），
    /// 主计划（或已停用的凌晨计划停用前留下的时隙）有未处理的时隙时返回 SCHEDULED_SLOT_PENDING；其余沿用立即采集的同日去重、Provider 预检、每轮 1000 次上限与余额检查。
    /// 业务原因不抛异常，而是返回 skipped 结果；品牌没有启用的 API 监控目标时返回 null（渠道不适用）。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="keyDigest">幂等键摘要（<see cref="CollectionCoverageRules.BackfillKeyDigest"/>）；不传幂等键原文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionBackfillApiResult?> BackfillAsync(Guid tenantId, Guid siteId, string keyDigest, CancellationToken cancellationToken = default)
        => Task.FromResult<CollectionBackfillApiResult?>(null);

    /// <summary>
    /// 管理员补采（按模型「补采今日」与后台「全局补采」）的 API 渠道部分：与 <see cref="BackfillAsync"/> 同一流程（品牌锁、监控暂停、定时采集进行中、
    /// 还没到采集时间、同日去重、Provider 预检、每轮 1000 次上限、整轮余额检查）。<paramref name="engine"/> 不为空时只补这个模型今天缺失的组合，
    /// 其他模型失败或未生成的组合不补；为空时补全部模型缺失的组合（全局补采）。运行使用调用方给出的幂等键 <paramref name="runKey"/>
    /// （<see cref="ModelBackfillTodayRules.RunKey"/> 或 <see cref="GlobalBackfillTodayRules.RunKey"/>），同键已有运行时直接返回它（Replayed）。
    /// 今天已有排队或进行中检测的组合不重复补采，计入 LeasedCount。积分不够整轮时不建运行、不预留，返回 CREDIT_INSUFFICIENT。
    /// 业务原因不抛异常；品牌没有启用的 API 监控目标时返回 null（渠道不适用）。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="engine">引擎代码（规范化后的小写）；为空表示全部模型。</param>
    /// <param name="runKey">补采运行的幂等键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<ModelBackfillChannelResult?> ModelBackfillAsync(Guid tenantId, Guid siteId, string? engine, string runKey,
        CancellationToken cancellationToken = default)
        => Task.FromResult<ModelBackfillChannelResult?>(null);
}
