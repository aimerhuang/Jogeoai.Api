using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 采集模型的全系统可见性（迁移 057 model_visibility）。读取在进程内缓存 30 秒，本进程写入后立即失效；
/// 未执行迁移时读取视同全部启用，管理读写抛 503 <see cref="ModelVisibilityRules.SchemaNotMigratedCode"/>。
/// </summary>
public interface IModelVisibilityStore
{
    /// <summary>列出 13 个模型的可见性、最后修改人与时间，以及已启用该模型目标的活动品牌数；未迁移时 503。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ModelVisibilityListView> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改一个模型的可见性并返回新视图。不在目录中的模型 404 <see cref="ModelVisibilityRules.ModelNotFoundCode"/>；
    /// <paramref name="expectedUpdatedAt"/> 与当前最后修改时间不一致时 409 <see cref="ModelVisibilityRules.VersionConflictCode"/>；未迁移时 503。
    /// </summary>
    /// <param name="engine">引擎代码。</param>
    /// <param name="enabled">是否启用。</param>
    /// <param name="expectedUpdatedAt">可选的预期最后修改时间。</param>
    /// <param name="actor">操作的系统管理员上下文；开关实际变化时在同一事务内写一条后台审计记录，提交相同值不写。</param>
    /// <param name="reason">修改原因（可选），最多 500 字符。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ModelVisibilityView> SetAsync(string engine, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
        string? reason, CancellationToken cancellationToken = default);

    /// <summary>当前被禁用的引擎代码（进程内缓存 30 秒）；未迁移时为空集合。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlySet<string>> GetDisabledEnginesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 当前的全系统采集排除判定：已停用的模型（057）叠加已关闭的采集渠道（060），进程内缓存 30 秒；未迁移的部分视同全部启用。
    /// 默认实现只含模型维度（供只关心 057 的替身实现使用）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    async Task<CollectionExclusion> GetExclusionAsync(CancellationToken cancellationToken = default)
        => CollectionExclusion.FromEngines(await GetDisabledEnginesAsync(cancellationToken));

    /// <summary>
    /// 租户的采集排除判定：全系统判定叠加租户生效套餐不含的模型（体验版不含国外大模型，见 <see cref="PlanModelRules"/>）。
    /// 默认实现不叠加套餐限制（供替身实现使用）。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    async Task<CollectionExclusion> GetTenantExclusionAsync(Guid tenantId, CancellationToken cancellationToken = default)
        => await GetExclusionAsync(cancellationToken);
}
