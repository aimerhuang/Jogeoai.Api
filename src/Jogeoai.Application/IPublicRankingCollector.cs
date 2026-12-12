using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 公开榜单的建期、采集与计算（design.md 第 4 节）。只读写榜单租户的数据；计算只读这一期的采集轮次。
/// 表不存在时抛出 503 <see cref="PublicRankingErrorCodes.SchemaNotMigrated"/>。
/// </summary>
public interface IPublicRankingCollector
{
    /// <summary>
    /// 到点建新一期并发起采集：对每张启用的榜单，当前时间已过本周采集时刻、没有本周这一期、也没有其他采集中的期时建一期；
    /// 另外为所有还没有采集轮次的采集中的期（刚建的、重新采集的、上次中断的）发起采集。返回本次发起采集的期数。
    /// </summary>
    Task<int> StartDueAsync(CancellationToken cancellationToken = default);

    /// <summary>为一期采集中、还没有采集轮次的期发起采集；状态不符时不做任何事，返回当前的期。不存在时返回空值。</summary>
    Task<PublicRankingEdition?> StartCollectionAsync(Guid editionId, CancellationToken cancellationToken = default);

    /// <summary>检查所有采集中的期：轮次的检测都到终态，或超过等待上限时计算。返回本次计算完成的期数。</summary>
    Task<int> ComputeDueAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 计算一期（状态必须是 <c>collecting</c>、<c>ready</c> 或 <c>withdrawn</c>，并且已有采集轮次），完成后状态为 <c>ready</c>。
    /// 已发布的期绝不会被改写。计算期间这一期被其他操作修改时返回 false。
    /// </summary>
    Task<bool> ComputeAsync(Guid editionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 某一期、某个品牌的命中片段（后台抽查）：用结果快照里冻结的词对这一期的合格回答现算。
    /// 这一期还没有结果或品牌不在结果里时抛出 404。
    /// </summary>
    Task<PublicRankingMentionPage> GetMentionsAsync(Guid editionId, Guid brandId, int offset, int limit,
        CancellationToken cancellationToken = default);
}
