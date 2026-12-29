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

    /// <summary>
    /// 引导完成前预估首轮采集：平台、检测条数、所需积分与可用积分够几轮，与完成引导后首次启动监控实际采集的内容相同。
    /// 平台按首次启动的规则确定：品牌已有启用的平台时用它们，否则为团队已保存的默认配置、主品牌配置或全部可用平台；暂不可用的只列出，不计数。
    /// 只读，不保存提问与平台，也不创建计划或任务。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="request">当前选中的提问。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">提问数不在 1–5 时为 400 PROMPT_SELECTION_LIMIT，正文为空或过长时为 400 INVALID_PROMPT；品牌不存在或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<OnboardingFirstRoundEstimateView> EstimateFirstRoundAsync(Guid tenantId, Guid siteId, OnboardingFirstRoundEstimateRequest request,
        CancellationToken cancellationToken = default) => Task.FromException<OnboardingFirstRoundEstimateView>(new NotSupportedException());

    /// <summary>预估品牌监控配置草稿（平台与采集频率）的每周与下一轮检测、积分，合计国内与国外，只读，不保存。</summary>
    Task<PlatformsEstimateView> EstimateTargetsAsync(Guid tenantId, Guid siteId, PlatformsEstimateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预估团队默认监控配置草稿对所有启用且跟随品牌的影响：逐个品牌把草稿物化为该品牌的目标后复用品牌目标预估，再汇总每周与下一轮积分；
    /// 只读，不保存。
    /// </summary>
    Task<TeamMonitoringEstimateView> EstimateTeamMonitoringAsync(Guid tenantId, TeamMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 新建提问后的立即采集：对仍为启用状态的新提问 × 它的全部有效单元格（不看采集频率）建立一轮按每日监控计费的运行，
    /// 当天已采集的组合不重复采集。品牌尚无监控计划时建立计划与首轮。国外平台先算（不够则整批不采），国内平台按剩余积分够几条采几条，
    /// 由国内平台计划的即时时隙采集，两部分合成一个结果。不适用（没有提问、计划无法建立且没有可报告的原因）时返回 null；
    /// 业务原因（余额不足、服务不可用、计划暂停等）不抛异常，而是返回 skipped 结果。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="promptIds">本次实际新建的提问标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<InstantCollectionView?> CollectNewPromptsAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 提问平台范围变更后，对新增的有效模型单元格立即补采一次（该提问 × 新增单元格；新增的是国内平台时由国内平台计划采集）；没有新增、或保存前后提问不是启用状态时返回 null。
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
    /// 国外平台部分的补采，品牌侧补采、管理员按模型「补采今日」与全局补采共用：对品牌今天失败（检测都已失败）与未生成（采集已开始但没有检测）的
    /// 「提问 × 模型」建立一轮按每日监控计费的运行，发起人与立即采集相同，之后的定时采集、立即采集都按同日去重认它，不会再采一次。
    /// 还没到采集时间的组合不补；已有排队或进行中检测的组合计入 LeasedCount。
    /// 同一个运行键最多建立一轮运行，再次调用直接返回它（Replayed，不重新计算）。不会自动开启监控（没有主计划时返回 MONITORING_NOT_STARTED），
    /// 有未处理的定时时隙时返回 SCHEDULED_SLOT_PENDING；其余沿用立即采集的同日去重、服务预检（暂不可用的平台记 PLATFORM_UNAVAILABLE）、
    /// 每轮 1000 次上限与余额检查：积分不够整批时不建运行、不预留，返回 CREDIT_INSUFFICIENT。
    /// 业务原因不抛异常；品牌没有可补采的国外平台目标（已启用、未被停用或套餐排除，并属于 engine 指定的模型）时返回 null。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="engine">只补这个模型（规范化后的小写引擎代码）；为空表示全部模型。</param>
    /// <param name="runKey">补采运行的幂等键（<see cref="CollectionCoverageRules.BackfillRunKey"/>、<see cref="ModelBackfillTodayRules.RunKey"/>
    /// 或 <see cref="GlobalBackfillTodayRules.RunKey"/>）；不含客户端的键原文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">品牌不存在或已归档时为 404 RESOURCE_NOT_FOUND。</exception>
    Task<CollectionBackfillView?> BackfillAsync(Guid tenantId, Guid siteId, string? engine, string runKey, CancellationToken cancellationToken = default)
        => Task.FromResult<CollectionBackfillView?>(null);
}
