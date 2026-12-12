using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「来源域名审核」：Worker 每天识别一次「引用来源」里未分类的域名并给出建议类别，系统管理员在这里通过、修改后通过、批量通过、驳回或退回重新识别。
/// 只有审核通过的规则才写入全局来源域名字典（<c>citation_domain_types</c>，source = daily_review）并影响所有团队的引用来源分类；
/// 新签发的分析快照立即使用新规则，已打开的旧快照翻页会按既有规则返回 409 SNAPSHOT_REFRESH_REQUIRED。
/// 站点粗类为 media_platform 的规则会进入内容详情的「推荐渠道」。依赖迁移 078：未迁移时全部接口返回 503 CITATION_DOMAIN_CANDIDATE_SCHEMA_NOT_MIGRATED。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读写之前完成。
/// 写操作都要带 expectedVersion（缺少时 400），与当前版本不一致时 409 CITATION_DOMAIN_VERSION_CONFLICT；每个写操作在同一事务内写一条后台审计（目标类型 citation_domain）。
/// </summary>
/// <param name="store">候选审核存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/citation-domain-candidates")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminCitationDomainCandidatesController(ICitationDomainCandidateAdminStore store, IResearchStore adminStore)
    : JogeoaiController
{
    /// <summary>概览：六个状态各自的数量与最近一次每日识别运行（时间、计数、通用模型是否已配置）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("overview"), ProducesResponseType<CitationDomainCandidateOverview>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<CitationDomainCandidateOverview>> Overview(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.OverviewAsync(cancellationToken));
    }

    /// <summary>
    /// 候选列表：按近 30 天引用回答数降序、域名升序，游标翻页。错误：400 INVALID_FILTER（status 不是已知状态）、
    /// CITATION_DOMAIN_INVALID_INPUT（关键字超过 100 字）、INVALID_LIMIT、INVALID_CURSOR。
    /// </summary>
    /// <param name="status">状态：queued、pending_review、unresolved、approved、rejected、superseded；省略时全部。</param>
    /// <param name="q">域名包含的关键字（不区分大小写，按字面匹配）。</param>
    /// <param name="cursor">上一页返回的 nextCursor。</param>
    /// <param name="limit">每页条数，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<CursorPage<CitationDomainCandidateView>>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<CursorPage<CitationDomainCandidateView>>> List([FromQuery] string? status, [FromQuery] string? q,
        [FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        CitationDomainCandidateStatus? parsed = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!AppContractNames.TryParse<CitationDomainCandidateStatus>(status, out var value))
                return Error(400, "INVALID_FILTER", $"status 必须是 {string.Join("、", AppContractNames.All<CitationDomainCandidateStatus>())} 之一。");
            parsed = value;
        }
        return await Query(() => store.ListAsync(parsed, q, cursor, limit, cancellationToken));
    }

    /// <summary>读取一个候选。不存在时 404 RESOURCE_NOT_FOUND。</summary>
    /// <param name="domain">候选域名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{domain}"), ProducesResponseType<CitationDomainCandidateView>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<IActionResult> Get(string domain, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Found(async () => await store.GetAsync(domain, cancellationToken), notFound: "候选域名不存在。");
    }

    /// <summary>
    /// 审核通过，规则写入字典。省略的字段采用模型建议；规则域名必须是该域名本身或其上级域名（上级域名必须覆盖子域），不能是顶级域或公共后缀。
    /// 命中无类别字典行的候选只补类别，不能修改规则域名、子域覆盖或站点粗类。被新规则覆盖的其他未结束候选同时标为 superseded。
    /// 错误：400 CITATION_DOMAIN_INVALID_INPUT；404；409 CITATION_DOMAIN_VERSION_CONFLICT、CITATION_DOMAIN_INVALID_STATE（已通过、已驳回或已被覆盖）、
    /// CITATION_DOMAIN_RULE_CONFLICT（字典已有同名规则，或依据的字典行已变化）。审计动作 citation_domain.approve。
    /// </summary>
    /// <param name="domain">候选域名。</param>
    /// <param name="request">版本与可选的修改。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{domain}/approve"), ProducesResponseType<CitationDomainCandidateView>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CitationDomainCandidateView>> Approve(string domain, [FromBody] ApproveCitationDomainCandidateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request?.ExpectedVersion is null) return MissingVersion();
        return await Query(() => store.ApproveAsync(domain, request, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 按模型建议批量通过（1–100 条，只能是待审核且有建议的候选），整批在一个事务内：任一条失败则全部不生效。
    /// 同一批里被前面条目的上级规则覆盖的条目视为已处理，返回其 superseded 状态。错误同单条通过。
    /// </summary>
    /// <param name="request">候选域名与版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("batch-approve"), ProducesResponseType<CitationDomainCandidateBatchResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CitationDomainCandidateBatchResult>> BatchApprove(
        [FromBody] BatchApproveCitationDomainCandidatesRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request?.Items is { } items && items.Any(item => item?.ExpectedVersion is null)) return MissingVersion();
        return await Query(() => store.BatchApproveAsync(request ?? new(null), AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 驳回（可填原因）。驳回后默认 90 天内不再入队，期满仍未分类时重新识别。只能驳回待识别、待审核或无法识别的候选。
    /// 错误：400；404；409 CITATION_DOMAIN_VERSION_CONFLICT、CITATION_DOMAIN_INVALID_STATE。审计动作 citation_domain.reject。
    /// </summary>
    /// <param name="domain">候选域名。</param>
    /// <param name="request">版本与原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{domain}/reject"), ProducesResponseType<CitationDomainCandidateView>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CitationDomainCandidateView>> Reject(string domain, [FromBody] RejectCitationDomainCandidateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request?.ExpectedVersion is null) return MissingVersion();
        return await Query(() => store.RejectAsync(domain, request, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 退回待识别：清空建议与尝试次数，下一次每日运行重新识别。只能退回待审核、无法识别或已驳回的候选。
    /// 错误：400；404；409 CITATION_DOMAIN_VERSION_CONFLICT、CITATION_DOMAIN_INVALID_STATE。审计动作 citation_domain.requeue。
    /// </summary>
    /// <param name="domain">候选域名。</param>
    /// <param name="request">版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{domain}/requeue"), ProducesResponseType<CitationDomainCandidateView>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CitationDomainCandidateView>> Requeue(string domain, [FromBody] RequeueCitationDomainCandidateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request?.ExpectedVersion is null) return MissingVersion();
        return await Query(() => store.RequeueAsync(domain, request, AdminActorFactory.From(HttpContext), cancellationToken));
    }

    private ObjectResult MissingVersion()
        => Error(400, "CITATION_DOMAIN_INVALID_INPUT", "缺少 expectedVersion（批量通过时每一条都需要）。");
}
