using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 公开榜单的后台存储（迁移 076）：配置读写、各期列表与状态流转。只供系统管理员使用；表不存在时全部方法抛出 503
/// <see cref="PublicRankingErrorCodes.SchemaNotMigrated"/>。
/// <para>
/// 版本约定：启用 / 暂停、新增品牌、替换排除词、新增问题携带榜单的版本（<see cref="PublicRanking.RowVersion"/>），成功后榜单版本加 1；
/// 修改品牌、修改问题携带各自的版本；各期的操作携带这一期的版本。不一致时抛出 409 <see cref="PublicRankingErrorCodes.VersionConflict"/>。
/// </para>
/// 每个有实际变化的写操作在同一事务内写一条后台审计（目标类型 <c>public_ranking</c>）；没有变化时不写。
/// </summary>
public interface IPublicRankingAdminStore
{
    /// <summary>榜单列表。</summary>
    Task<IReadOnlyList<PublicRankingListItem>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>一张榜单的完整配置；不存在时返回空值。</summary>
    Task<PublicRankingConfiguration?> GetAsync(Guid rankingId, CancellationToken cancellationToken = default);

    /// <summary>一张榜单的各期，按统计周倒序；榜单不存在时抛出 404。</summary>
    Task<IReadOnlyList<PublicRankingEditionListItem>> ListEditionsAsync(Guid rankingId, CancellationToken cancellationToken = default);

    /// <summary>一期的详情（结果快照与质量提示）；不存在时返回空值。</summary>
    Task<PublicRankingEdition?> GetEditionAsync(Guid editionId, CancellationToken cancellationToken = default);

    /// <summary>启用（<c>active</c>）或暂停（<c>paused</c>）榜单。启用时没有启用的问题或品牌少于 2 个抛出 409 <see cref="PublicRankingErrorCodes.NotReady"/>。</summary>
    Task<PublicRankingConfiguration> SetStatusAsync(Guid rankingId, string status, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>新增品牌；词与其他品牌或排除词冲突时抛出 409 <see cref="PublicRankingErrorCodes.TermConflict"/>。</summary>
    Task<PublicRankingConfiguration> CreateBrandAsync(Guid rankingId, PublicRankingBrandCreate request, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>修改品牌的显示名与别名，或移出、恢复品牌。</summary>
    Task<PublicRankingConfiguration> UpdateBrandAsync(Guid rankingId, Guid brandId, PublicRankingBrandUpdate request, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>整体替换排除词。</summary>
    Task<PublicRankingConfiguration> SetExclusionsAsync(Guid rankingId, IReadOnlyList<string> exclusions, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 新增问题：在榜单租户的采集用品牌下新建一条提问（不经过套餐上限校验）。与未归档的提问重复时抛出 409
    /// <see cref="PublicRankingErrorCodes.QuestionDuplicate"/>。
    /// </summary>
    Task<PublicRankingConfiguration> CreateQuestionAsync(Guid rankingId, PublicRankingQuestionCreate request, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>修改问题的文本、分类、示例标记，或停用、恢复问题。</summary>
    Task<PublicRankingConfiguration> UpdateQuestionAsync(Guid rankingId, Guid questionId, PublicRankingQuestionUpdate request, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>用当前的品牌、词与排除词重新计算一期（只允许 <c>ready</c>、<c>withdrawn</c>），完成后状态为 <c>ready</c>。</summary>
    Task<PublicRankingEdition> RecomputeAsync(Guid editionId, int expectedVersion, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// 发布一期（只允许 <c>ready</c>、<c>withdrawn</c>）。「全部」范围样本不足抛出 409 <see cref="PublicRankingErrorCodes.SampleInsufficient"/>；
    /// 未配置申诉邮箱抛出 409 <see cref="PublicRankingErrorCodes.ContactMissing"/>。
    /// </summary>
    Task<PublicRankingEdition> PublishAsync(Guid editionId, int expectedVersion, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>下线一期（只允许 <c>published</c>），原因必填。</summary>
    Task<PublicRankingEdition> WithdrawAsync(Guid editionId, int expectedVersion, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 重新采集一期（只允许 <c>failed</c>、<c>ready</c>、<c>discarded</c>）：采集次数加 1、清掉旧的轮次与结果，状态回到 <c>collecting</c>。
    /// 新一轮由 <see cref="IPublicRankingCollector.StartCollectionAsync"/> 发起（Worker 每一轮也会补发）。
    /// </summary>
    Task<PublicRankingEdition> RecollectAsync(Guid editionId, int expectedVersion, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// 放弃一期：允许 <c>ready</c>、<c>failed</c>，以及还没有采集轮次的 <c>collecting</c>（建采集反复出错时的出口）。
    /// 已有轮次的 <c>collecting</c> 返回 409 <c>PUBLIC_RANKING_INVALID_STATE</c>：那一轮已经预留了积分。
    /// </summary>
    Task<PublicRankingEdition> DiscardAsync(Guid editionId, int expectedVersion, AdminActor actor, CancellationToken cancellationToken = default);
}
