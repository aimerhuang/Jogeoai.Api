namespace Jogeoai.Api.Controllers;

/// <summary>
/// 信源管理「导入信源」：文本或 Excel 批量导入链接（每次 1–200 行，可带标题与发布日期）。先预览再确认；预览与 Excel 解析不抓取网页、不写库。
/// 只有内容写入者（所有者、管理员、成员）可用，只读成员返回 403 CONTENT_FORBIDDEN；系统管理员只读视角不开放。
/// </summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/source-imports")]
public sealed class SourceImportsController(IContentStore content, TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>预览导入：逐行规范化链接、校验标题与发布日期、本批去重，并对照已有信源；返回逐行状态与 requestHash。</summary>
    /// <remarks>
    /// 不抓取网页、不写库。状态：ok 可新建；invalid_url 链接不是公开 http(s) 地址；invalid_date 日期格式无效或晚于站点时区的今天；
    /// duplicate_in_batch 与本批前面的行重复；already_tracked 已是有效信源（附 articleId）；reactivate 之前被移除，确认后恢复（附 articleId）。
    /// 标题超过 200 字会截断并在 message 中提示。行数不在 1–200 之间返回 400 IMPORT_LIMIT；品牌不存在返回 404。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">待导入的行。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("preview"), ProducesResponseType<SourceImportPreview>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404)]
    public Task<IActionResult> Preview(Guid siteId, [FromBody] SourceImportPreviewRequest request, CancellationToken cancellationToken)
        => AsWriter(async user => Ok(await content.PreviewSourceImportAsync(user.TenantId, siteId, request?.Rows, cancellationToken)));

    /// <summary>确认导入：按同一规则重新校验后，只写入 ok（新建）与 reactivate（恢复）行，必须带 Idempotency-Key 请求头。</summary>
    /// <remarks>
    /// 新建的信源是「手动导入」文章（published_import）加一条有效发布链接，追踪默认开启（进入文章监控计费口径），不抓取网页、不消耗积分。
    /// 未填标题时先用规范化链接占位，后台稍后读取网页标题。填写发布日期时，链接发布时间记为站点时区当天 00:00，
    /// 引用统计从发布日期开始回算，但最早不超过导入前 30 天（历史引用只计入统计，不补收追踪费）；不填日期时从导入时刻开始统计。
    /// 确认时已是信源的行记为 skipped。行内容与预览不一致（requestHash 不匹配）返回 409 IMPORT_PREVIEW_STALE；
    /// 缺少 Idempotency-Key 返回 400 IDEMPOTENCY_KEY_REQUIRED；同一幂等键重放返回同一结果，用于不同内容返回 409 IDEMPOTENCY_CONFLICT。
    /// 行数不在 1–200 之间返回 400 IMPORT_LIMIT；品牌不存在返回 404。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">与预览相同的行和预览返回的 requestHash。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("confirm"), ProducesResponseType<SourceImportConfirmResult>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409)]
    public Task<IActionResult> Confirm(Guid siteId, [FromBody] SourceImportConfirmRequest request, CancellationToken cancellationToken)
        => AsWriter(async user =>
        {
            var key = IdempotencyKey();
            ThrowIf(string.IsNullOrWhiteSpace(key), "IDEMPOTENCY_KEY_REQUIRED", "请提供 Idempotency-Key。");
            return Ok(await content.ConfirmSourceImportAsync(user.TenantId, siteId, user.UserId, request, key, cancellationToken));
        });

    /// <summary>下载 Excel 导入模板（.xlsx）：三列「链接（必填）/ 标题 / 发布日期（YYYY-MM-DD）」，带一行示例。</summary>
    /// <remarks>模板固定，不读取品牌数据。只读成员返回 403 CONTENT_FORBIDDEN。</remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    [HttpGet("template"), Produces(SourceImportExcel.ContentType), ProducesResponseType<FileContentResult>(200, SourceImportExcel.ContentType)]
    [ProducesResponseType(401), ProducesResponseType(403)]
    public Task<IActionResult> Template(Guid siteId)
        => AsWriter(_ => Task.FromResult<IActionResult>(
            File(SourceImportExcel.CreateTemplate(), SourceImportExcel.ContentType, SourceImportExcel.TemplateFileName)));

    /// <summary>解析上传的 Excel（multipart/form-data 字段 file）为导入行，之后由前端调用预览接口校验。</summary>
    /// <remarks>
    /// 只读第一个工作表的 A（链接）、B（标题）、C（发布日期）三列；首个非空行与模板表头相同时跳过；三列都为空的行跳过并计入 skippedEmptyRows。
    /// 日期单元格接受 Excel 日期序列值（转成 YYYY-MM-DD）与文本。不抓取网页、不写库。文件超过 2 MiB 返回 413 IMPORT_FILE_TOO_LARGE；
    /// 未选择文件或不是有效的 .xlsx 返回 400 INVALID_EXCEL；数据行超过 200 返回 400 IMPORT_LIMIT。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="file">Excel 文件（.xlsx）。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost("parse-excel"), Consumes("multipart/form-data")]
    [RequestSizeLimit(SourceImportExcel.MaxFileBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = SourceImportExcel.MaxFileBytes + 64 * 1024)]
    [ProducesResponseType<SourceExcelParseResult>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(413)]
    public Task<IActionResult> ParseExcel(Guid siteId, IFormFile? file, CancellationToken cancellationToken)
        => AsWriter(async _ =>
        {
            ThrowIf(file is null || file.Length == 0, "INVALID_EXCEL", "请选择要上传的 .xlsx 文件。");
            ThrowIf(file.Length > SourceImportExcel.MaxFileBytes, "IMPORT_FILE_TOO_LARGE", "Excel 文件不能超过 2 MiB。", 413);
            await using var input = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, cancellationToken);
            ThrowIf(buffer.Length > SourceImportExcel.MaxFileBytes, "IMPORT_FILE_TOO_LARGE", "Excel 文件不能超过 2 MiB。", 413);
            buffer.Position = 0;
            return Ok(SourceImportExcel.Parse(buffer));
        });
}
