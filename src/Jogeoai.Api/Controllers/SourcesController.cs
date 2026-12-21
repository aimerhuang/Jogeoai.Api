namespace Jogeoai.Api.Controllers;

/// <summary>
/// 信源管理「信源清单」：本品牌全部有效发布链接（平台生成文章的发布链接、手动导入或标记的链接、自动发现的链接）及其被 AI 引用的情况。
/// 品牌成员（含只读成员）可读；系统管理员只读视角不开放。移除信源使用 DELETE content/owned-urls/{urlHash}。
/// </summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/sources")]
public sealed class SourcesController(IContentStore content, TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>分页读取信源清单：每行一条有效发布链接，附引用次数、各平台次数、最早 / 最近被引时间、自有域名命中与能否移除；同时返回分段计数与总数。</summary>
    /// <remarks>
    /// 一行对应一条未停用、所属文章未归档的发布链接，不按文章合并。引用口径与文章引用摘要相同（链接发布后、停用前、文章追踪范围内、
    /// 已发布分析版本中的回答，次数按回答去重），但不限统计区间（全部历史）。
    /// 传 engine 时只保留被该平台引用过的信源，并且行内次数、平台、最早 / 最近被引、是否被引、最近被引筛选、分段计数与排序都只计该平台。
    /// counts 受除 cited 与游标外的全部筛选影响；totalLinks、citedLinks 不受任何筛选影响（引用口径随 collectionScope）。
    /// 排序时没有对应值的行（未被引用、未填发布日期）始终排在最后，并列时新登记的链接在前。游标与全部筛选和排序绑定，筛选变化后旧游标返回 400 INVALID_CURSOR。
    /// 非法筛选返回 400 INVALID_FILTER；品牌不存在返回 404；有效信源超过 10000 条时返回 422 SOURCE_LIST_TOO_LARGE。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="q">搜索词（1–200 字，去首尾空白）：不区分大小写匹配标题或链接；为 YYYY-MM-DD 时还匹配站点时区下的发布日期、最早被引日期或最近被引日期。</param>
    /// <param name="cited">是否被引用：true 只看被引用过的信源，false 只看从未被引用的信源，不传为全部。</param>
    /// <param name="engine">引用平台代码（如 chatgpt、doubao，忽略大小写）：只保留被该平台引用过的信源，行内统计只计该平台。</param>
    /// <param name="lastCitedDays">最近被引时间落在站点时区近 7、30 或 90 个自然日（含今天）内；不传为不限，其他取值返回 400 INVALID_FILTER。</param>
    /// <param name="ownership">域名归属：owned 只看命中品牌自有域名（主域名或附加域名）的信源，external 只看未命中的信源；不传为全部。</param>
    /// <param name="sourceKind">来源类型：ai_generated（平台生成）、published_import（手动导入或标记）、citation_discovered（自动发现）；不传为全部。</param>
    /// <param name="sort">排序：last_cited_desc（默认，最近被引新到旧）、last_cited_asc、first_cited_desc、first_cited_asc、citation_desc（引用次数多到少）、citation_asc、published_desc（发布时间新到旧）、published_asc。</param>
    /// <param name="cursor">上一页返回的 nextCursor；第一页不传。</param>
    /// <param name="limit">每页条数，1–100，默认 20；超出范围返回 400 INVALID_FILTER。</param>
    /// <param name="collectionScope">引用统计的实际采集渠道：all、app、api 或 web（前端固定 all）；不传沿用文章列表的默认口径。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet, ProducesResponseType<SourceListPage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(422)]
    public Task<IActionResult> List(Guid siteId, [FromQuery] string? q = null, [FromQuery] bool? cited = null,
        [FromQuery] string? engine = null, [FromQuery] int? lastCitedDays = null, [FromQuery] string? ownership = null,
        [FromQuery] string? sourceKind = null, [FromQuery] string? sort = null, [FromQuery] string? cursor = null,
        [FromQuery] int limit = 20, [FromQuery] string? collectionScope = null, CancellationToken cancellationToken = default)
        => AsUser(async user => Ok(await content.ListSourcesAsync(user.TenantId, siteId,
            new SourceListFilter(q, cited, engine, lastCitedDays, ownership, sourceKind, sort, cursor, limit, collectionScope),
            !user.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase), cancellationToken)));
}
