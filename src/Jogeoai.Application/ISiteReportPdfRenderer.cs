using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>把保存的报告渲染成 PDF。没有注册实现时，付费下载与下载接口返回 503 SITE_REPORT_PDF_UNAVAILABLE，不扣积分。</summary>
public interface ISiteReportPdfRenderer
{
    /// <summary>渲染一份报告。可能同时在两个线程上调用。</summary>
    /// <param name="report">已完成的报告：BrandName、Result 与 Diagnosis 都有值。</param>
    /// <returns>PDF 文件内容。</returns>
    byte[] Render(SiteReportRecord report);
}
