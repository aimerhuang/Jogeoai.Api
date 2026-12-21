namespace Jogeoai.Api.Controllers;

/// <summary>
/// 信源管理「自有域名」：品牌配置里的主域名与附加域名、团队备注与被引统计。附加域名的增删与 PATCH 品牌只改 additionalDomains
/// 走同一写入路径（递增品牌主体配置版本、触发分析重算），并同时重算本品牌发布链接的「自有域名」判定。品牌成员（含只读成员）可读；
/// 写入与内容管理相同（所有者、管理员、成员），只读成员返回 403 CONTENT_FORBIDDEN。系统管理员只读视角不开放。
/// </summary>
[ApiController, Route("api/v1/sites/{siteId:guid}/owned-domains")]
public sealed class OwnedDomainsController(IContentStore content, IManagementStore management, TenantContextResolver tenantContext)
    : ContentControllerBase(tenantContext)
{
    /// <summary>读取自有域名列表：每个域名的类型、备注、被引信源条数、被引用次数、首次与最近被引时间，以及汇总、子域名开关、配置版本和分析重算状态。</summary>
    /// <remarks>
    /// 统计对象是命中自有域名（ownership_match）的有效发布链接（未停用、文章未归档），每条链接只归入最长匹配的一个域名；
    /// 引用口径与文章引用摘要相同（链接发布后、停用前、追踪范围内、已发布分析版本），不限统计区间，次数按回答去重。
    /// analysisPending 为 true 表示刚改过域名设置、分析仍在重算，概览等处的「自有引用」统计稍后更新。
    /// 迁移 089 未执行时 note 一律为 null。品牌不存在返回 404。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="collectionScope">引用统计的实际采集渠道：all、app、api 或 web；不传沿用文章列表的默认口径。其他取值返回 400 INVALID_FILTER。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpGet, ProducesResponseType<OwnedDomainListView>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public Task<IActionResult> List(Guid siteId, [FromQuery] string? collectionScope, CancellationToken cancellationToken)
        => AsUser(async user => Ok(await content.ListOwnedDomainsAsync(user.TenantId, siteId, collectionScope, cancellationToken)));

    /// <summary>添加附加域名（可带备注），成功后返回刷新后的自有域名列表。</summary>
    /// <remarks>
    /// 域名只填主机名，不含协议、端口、路径或参数，否则返回 400 INVALID_DOMAIN；已是本品牌主域名或附加域名（含只差一个前导 www.）返回
    /// 409 OWNED_DOMAIN_EXISTS；与竞品域名重叠返回 409 SUBJECT_TERM_CONFLICT；缺少 expectedVersion 返回 400 CONFIG_VERSION_REQUIRED，
    /// 版本已变化返回 409 CONFIG_VERSION_CONFLICT；备注超过 100 字返回 400 VALIDATION_FAILED。
    /// 成功后品牌配置版本加一、分析按新域名重算；本品牌全部发布链接的「自有域名」判定立即按新域名集合更新。
    /// 新域名下被 AI 引用的链接会在下一轮引用发现时自动登记为信源并开启追踪（每条每天 10 积分）。迁移 089 未执行时忽略备注。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="request">域名、可选备注与当前配置版本。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPost, ProducesResponseType<OwnedDomainListView>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(409)]
    public Task<IActionResult> Add(Guid siteId, [FromBody] OwnedDomainCreateRequest request, CancellationToken cancellationToken)
        => AsWriter(async user =>
        {
            await management.AddOwnedDomainAsync(user.TenantId, siteId, request, cancellationToken);
            return Ok(await content.ListOwnedDomainsAsync(user.TenantId, siteId, null, cancellationToken));
        });

    /// <summary>修改自有域名（主域名或附加域名）的备注；不改变品牌配置版本。</summary>
    /// <remarks>
    /// note 为空或空白表示清空；超过 100 字返回 400 VALIDATION_FAILED。域名不是本品牌的自有域名返回 404 RESOURCE_NOT_FOUND；
    /// 域名格式错误返回 400 INVALID_DOMAIN。迁移 089 未执行时返回 503 OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="domain">自有域名（列表返回的 domain）。</param>
    /// <param name="request">新备注。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpPatch("{domain}"), ProducesResponseType<OwnedDomainNoteView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public Task<IActionResult> SetNote(Guid siteId, string domain, [FromBody] OwnedDomainNoteRequest request, CancellationToken cancellationToken)
        => AsWriter(async user => Ok(await management.SetOwnedDomainNoteAsync(user.TenantId, siteId, domain, request.Note, cancellationToken)));

    /// <summary>删除附加域名及其备注，成功后返回刷新后的自有域名列表。</summary>
    /// <remarks>
    /// 主域名不能在这里删除，返回 400 PRIMARY_DOMAIN_LOCKED（请在团队管理的品牌设置中修改）；不是本品牌附加域名返回 404 RESOURCE_NOT_FOUND；
    /// 缺少 expectedVersion 返回 400 CONFIG_VERSION_REQUIRED，版本已变化返回 409 CONFIG_VERSION_CONFLICT。
    /// 成功后品牌配置版本加一、分析按新域名重算，本品牌发布链接的「自有域名」判定立即更新；已登记的信源和文章不会被删除或停用。
    /// </remarks>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="domain">要删除的附加域名。</param>
    /// <param name="expectedVersion">当前品牌主体配置版本（自有域名列表的 configVersion）。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    [HttpDelete("{domain}"), ProducesResponseType<OwnedDomainListView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409)]
    public Task<IActionResult> Remove(Guid siteId, string domain, [FromQuery] uint? expectedVersion, CancellationToken cancellationToken)
        => AsWriter(async user =>
        {
            await management.RemoveOwnedDomainAsync(user.TenantId, siteId, domain, expectedVersion, cancellationToken);
            return Ok(await content.ListOwnedDomainsAsync(user.TenantId, siteId, null, cancellationToken));
        });
}
