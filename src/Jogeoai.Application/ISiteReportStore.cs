using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>团队的官网诊断报告与它的收费（迁移 097）。没有执行 097 时抛出 503 SITE_REPORT_SCHEMA_NOT_MIGRATED。</summary>
public interface ISiteReportStore
{
    /// <summary>把首页快照复制成团队的报告；已领取同一份时返回原来的。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="userId">领取人。</param>
    /// <param name="checkId">首页诊断的编号。</param>
    /// <param name="currentSiteId">当前品牌；网站不属于任何品牌时归到这里。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">快照不存在或已过期、品牌不存在（404）；免费的一份已用掉（409）。</exception>
    Task<SiteReportRecord> ClaimAsync(Guid tenantId, Guid userId, Guid checkId, Guid? currentSiteId, CancellationToken cancellationToken = default);

    /// <summary>读取一个品牌的报告列表，包含可用积分。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportListView> ListAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>读取一份报告；不存在或不属于这个团队的这个品牌时为空。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportRecord?> FindAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default);

    /// <summary>预占积分并新建一份生成中的报告；重放同一幂等键返回原来的报告。</summary>
    /// <param name="order">请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportHold> ReserveAsync(SiteReportOrder order, CancellationToken cancellationToken = default);

    /// <summary>写入内容并结算预占；报告已不在生成中（例如已被清理退回）时不写入，返回 false。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="result">技术检查结果。</param>
    /// <param name="diagnosis">完整诊断。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> CompleteAsync(Guid tenantId, Guid reportId, SiteCheckResult result, SiteDiagnosis diagnosis, CancellationToken cancellationToken = default);

    /// <summary>把生成中的报告标为失败并退回预占；已结束时不做任何事，返回 false。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="errorCode">原因码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> ReleaseAsync(Guid tenantId, Guid reportId, string errorCode, CancellationToken cancellationToken = default);

    /// <summary>可用积分够不够付一份报告；不够时抛出 402。只用来提前拒绝，收费时会再核对一次。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task RequireAffordableAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>为没有收费的报告收费；已收费时不做任何事，返回 false。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="userId">付费人。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> PurchaseAsync(Guid tenantId, Guid siteId, Guid reportId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>列出过了期限仍在生成中的报告（所有团队）；没有执行 097 时为空列表。</summary>
    /// <param name="limit">最多返回的份数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<(Guid TenantId, Guid ReportId)>> ListInterruptedAsync(int limit, CancellationToken cancellationToken = default);
}
