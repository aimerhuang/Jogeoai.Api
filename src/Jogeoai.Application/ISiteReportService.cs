using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>官网诊断报告：领取首页报告、付费生成、付费下载。</summary>
public interface ISiteReportService
{
    /// <summary>领取首页诊断报告并返回完整内容；每个团队一份免费。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="userId">领取人。</param>
    /// <param name="request">诊断编号与当前品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportView> ClaimAsync(Guid tenantId, Guid userId, SiteReportClaimRequest request, CancellationToken cancellationToken = default);

    /// <summary>读取一个品牌的报告列表。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportListView> ListAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);

    /// <summary>读取一份报告的进度或内容。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportView> GetAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default);

    /// <summary>预占积分并在后台开始生成，立即返回。</summary>
    /// <param name="order">请求。</param>
    /// <param name="cancellationToken">只影响预占；已经开始的生成不受影响。</param>
    Task<SiteReportView> StartAsync(SiteReportOrder order, CancellationToken cancellationToken = default);

    /// <summary>为首页带来的报告付费；先生成一次 PDF，成功才扣。已付过时直接返回。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="userId">付费人。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportView> PurchaseAsync(Guid tenantId, Guid siteId, Guid reportId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>生成已付费报告的 PDF；不扣积分。</summary>
    /// <param name="tenantId">团队。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="reportId">报告。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteReportPdf> PdfAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default);

    /// <summary>退回过了期限仍在生成中的报告，返回份数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> SweepAsync(CancellationToken cancellationToken = default);

    /// <summary>停机：中断正在进行的生成并等它们退回积分。</summary>
    /// <param name="cancellationToken">停机的期限。</param>
    Task StopAsync(CancellationToken cancellationToken = default);
}
