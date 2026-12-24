using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>文章链接的自动发现与标题读取边界；链接追踪不消耗积分。</summary>
public interface IArticleLinkMonitoringStore
{
    /// <summary>列出需要处理的品牌（启用状态的 Site，且所属租户状态为 active；冻结的租户不在其中）。</summary>
    Task<IReadOnlyList<(Guid TenantId, Guid SiteId)>> ListSitesAsync(CancellationToken cancellationToken = default);

    /// <summary>按到达水位扫描已发布分析中归属品牌自有域名的引用，为未登记的 URL 自动建文并开启追踪。</summary>
    Task<ArticleDiscoveryPassResult> DiscoverAsync(Guid tenantId, Guid siteId, DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    /// <summary>为尚未读取标题的自动发现链接，以及导入时未填写标题（仍以链接占位）的手动导入信源读取页面标题；两者共用每轮上限，返回处理条数。</summary>
    Task<int> ReadPendingTitlesAsync(Guid tenantId, Guid siteId, int limit, CancellationToken cancellationToken = default);

    /// <summary>把停止链接追踪扣费之前预占、尚未结算的积分退回可用余额；没有遗留轮次时不写入。返回退回的轮次数。siteId 非空时只处理该品牌。</summary>
    Task<int> ReleaseHeldRoundsAsync(DateTimeOffset utcNow, Guid? siteId = null, CancellationToken cancellationToken = default);
}
