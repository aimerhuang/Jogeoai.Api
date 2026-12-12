using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 公开榜单页面与 sitemap 的只读数据源：只读 <c>status = 'published'</c> 的各期，不加锁、不写库、不读采集表与客户数据。
/// 结果在进程内缓存不超过 60 秒；表不存在（迁移 076 未执行）时视同没有已发布的期。
/// </summary>
public interface IPublicRankingPublishedReader
{
    /// <summary>有已发布期的榜单及各自的已发布期（按统计周从新到旧），按地址段排序。没有任何已发布期的榜单不在列表里。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<PublicRankingCatalogEntry>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>读取一张榜单已发布的一期：<paramref name="weekStart"/> 为空时取最新一期；该周没有已发布的期时返回空值。</summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="weekStart">统计周的周一；为空表示最新一期。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PublicRankingPublishedEdition?> GetEditionAsync(Guid rankingId, DateOnly? weekStart, CancellationToken cancellationToken = default);

    /// <summary>
    /// 清掉某张榜单在本进程里的缓存（含榜单目录与 sitemap 用的列表）。发布、下线后调用，本进程的公开页面立即跟上；
    /// 其他进程最多 60 秒后跟上。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    void Invalidate(Guid rankingId);
}

/// <summary>公开榜单目录里的一张榜单。</summary>
/// <param name="RankingId">榜单标识。</param>
/// <param name="Slug">公开地址段。</param>
/// <param name="Name">公开显示的榜单名称。</param>
/// <param name="Industry">公开显示的行业名。</param>
/// <param name="Summary">公开显示的简介。</param>
/// <param name="Platforms">参与采集的平台地址段（按 <see cref="PublicRankingDefinition.Platforms"/> 的顺序）。</param>
/// <param name="Weeks">已发布的各期，按统计周从新到旧；至少一项。</param>
public sealed record PublicRankingCatalogEntry(Guid RankingId, string Slug, string Name, string Industry, string Summary,
    IReadOnlyList<string> Platforms, IReadOnlyList<PublicRankingPublishedWeek> Weeks);

/// <summary>一期已发布的榜单在目录里的摘要。</summary>
/// <param name="WeekStart">统计周的周一。</param>
/// <param name="PublishedAt">发布时间（UTC）。</param>
public sealed record PublicRankingPublishedWeek(DateOnly WeekStart, DateTimeOffset PublishedAt);

/// <summary>已发布的一期及其结果快照。</summary>
/// <param name="EditionId">期标识。</param>
/// <param name="WeekStart">统计周的周一。</param>
/// <param name="PublishedAt">发布时间（UTC）。</param>
/// <param name="Result">结果快照；公开页面只用其中的范围、分类、示例、问题数、时间与品牌显示名。</param>
public sealed record PublicRankingPublishedEdition(Guid EditionId, DateOnly WeekStart, DateTimeOffset PublishedAt, PublicRankingResult Result);
