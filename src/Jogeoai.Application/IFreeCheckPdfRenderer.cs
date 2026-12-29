using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>把体检报告的访客摘要版渲染成 PDF。</summary>
public interface IFreeCheckPdfRenderer
{
    /// <summary>
    /// 渲染一份已就绪的报告。内容与网页访客版一致：提及对比、解读与情感统计（有才写）、每条回答的摘要、前 5 个引用域名；全文与引用链接需要注册后在网页查看。
    /// </summary>
    /// <param name="result">
    /// 访客口径的结果（<see cref="IFreeCheckReportService.GetAsync"/> 的 unlocked 为 false）。报告未就绪，或带有全文 / 引用明细时抛出
    /// <see cref="ArgumentException"/>，避免把需要注册才能看的内容写进附件。
    /// </param>
    /// <param name="reportUrl">网页报告地址，作为文末的链接。</param>
    /// <returns>PDF 文件内容。</returns>
    byte[] Render(FreeCheckResult result, string reportUrl);
}
