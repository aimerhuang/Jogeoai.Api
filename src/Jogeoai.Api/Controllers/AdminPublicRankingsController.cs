namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「榜单管理」：维护公开行业品牌榜的品牌、别名、排除词与问题集，查看各期、预览结果与质量提示、按品牌抽查命中片段，
/// 发布、下线、重新计算、重新采集、放弃一期。依赖迁移 076：未迁移时全部接口返回 503 PUBLIC_RANKING_SCHEMA_NOT_MIGRATED。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读写之前完成。
/// 写操作都要带 expectedVersion（缺少时 400 PUBLIC_RANKING_INVALID_INPUT），与当前版本不一致时 409 PUBLIC_RANKING_VERSION_CONFLICT；
/// 启用 / 暂停、新增品牌、替换排除词、新增问题带榜单的版本，修改品牌、修改问题带各自的版本，各期的操作带这一期的版本。
/// 写操作返回最新的完整配置（或这一期），前端用返回值刷新版本。每个有实际变化的写操作在同一事务内写一条后台审计（目标类型 public_ranking），
/// 没有变化时不写库、不写审计、版本不变。不存在的对象返回 404 RESOURCE_NOT_FOUND。
/// 管理员自己的租户被冻结时本控制器的写接口仍然可用（操作对象是全局的榜单，不是调用者的租户）。
/// </summary>
/// <param name="store">榜单后台存储。</param>
/// <param name="collector">榜单的采集与计算（重新采集后立即发起新一轮、命中片段）。</param>
/// <param name="adminStore">系统管理员校验。</param>
/// <param name="published">公开页面的已发布读取；发布、下线后清掉这张榜单的缓存，让公开页面立即跟上（另有 Cache-Control 最多 5 分钟）。</param>
/// <param name="logger">日志。</param>
[ApiController, Route("api/v1/admin/public-rankings")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminPublicRankingsController(IPublicRankingAdminStore store, IPublicRankingCollector collector, IResearchStore adminStore,
    IPublicRankingPublishedReader published, ILogger<AdminPublicRankingsController> logger) : JogeoaiController
{
    /// <summary>榜单列表：每张榜单的定义、状态与版本、参与排名的品牌数、启用的问题数、最近一期的统计周与状态、下一次自动采集时间。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<PublicRankingListView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingListView>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(async () => new PublicRankingListView(await store.ListAsync(cancellationToken)));
    }

    /// <summary>
    /// 一张榜单的完整配置：定义（含榜单版本）、全部品牌与别名（含已移出的）、排除词、全部问题（含已停用的，问题文本来自当前指向的提问）、
    /// 下一次自动采集时间（榜单未启用时为空）。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{rankingId:guid}"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<IActionResult> Get(Guid rankingId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Found(async () => await store.GetAsync(rankingId, cancellationToken), notFound: "榜单不存在。");
    }

    /// <summary>
    /// 启用（active）或暂停（paused）榜单。启用后 Worker 每周到点建新一期并发起采集；暂停后不再建新一期，已发布的各期仍然公开。
    /// 错误：400 PUBLIC_RANKING_INVALID_INPUT（状态不是 active / paused，或缺少 expectedVersion）；409 PUBLIC_RANKING_NOT_READY
    /// （启用时没有启用的问题或品牌少于 2 个）、PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.status.set。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="request">目标状态与榜单的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{rankingId:guid}/status"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> SetStatus(Guid rankingId, [FromBody] PublicRankingStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.SetStatusAsync(rankingId, request!.Status!, request.ExpectedVersion!.Value, Actor(), cancellationToken));
    }

    /// <summary>
    /// 新增品牌（显示名与别名），从下一次计算起参与排名。显示名与别名在同一张榜单内唯一（不区分大小写与全角半角，已移出品牌的词仍被占用），
    /// 也不能与排除词相同。错误：400 PUBLIC_RANKING_INVALID_INPUT（长度、字符或别名数超限）；409 PUBLIC_RANKING_TERM_CONFLICT、
    /// PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.brand.create。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="request">显示名、别名与榜单的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{rankingId:guid}/brands"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> CreateBrand(Guid rankingId, [FromBody] PublicRankingBrandCreateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.CreateBrandAsync(rankingId, new PublicRankingBrandCreate(request!.DisplayName!, request.Aliases),
            request.ExpectedVersion!.Value, Actor(), cancellationToken));
    }

    /// <summary>
    /// 修改品牌：改显示名、整体替换别名、移出（removed）或恢复（active）。改动从下一次计算起生效，已发布的各期不变。
    /// 错误：400 PUBLIC_RANKING_INVALID_INPUT；409 PUBLIC_RANKING_TERM_CONFLICT、PUBLIC_RANKING_VERSION_CONFLICT（品牌的版本）。
    /// 审计动作 public_ranking.brand.update。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="brandId">品牌标识。</param>
    /// <param name="request">要修改的字段与品牌的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPatch("{rankingId:guid}/brands/{brandId:guid}"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> UpdateBrand(Guid rankingId, Guid brandId,
        [FromBody] PublicRankingBrandUpdateRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.UpdateBrandAsync(rankingId, brandId,
            new PublicRankingBrandUpdate(request!.DisplayName, request.Aliases, request.Status), request.ExpectedVersion!.Value, Actor(),
            cancellationToken));
    }

    /// <summary>
    /// 整体替换排除词（包含品牌名但不是在说该品牌的词，如「王者荣耀」之于「荣耀」）。从下一次计算起生效。
    /// 错误：400 PUBLIC_RANKING_INVALID_INPUT（长度、字符或超过 100 个）；409 PUBLIC_RANKING_TERM_CONFLICT（与品牌的显示名或别名相同）、
    /// PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.exclusions.set。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="request">新的完整排除词清单与榜单的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{rankingId:guid}/exclusions"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> SetExclusions(Guid rankingId, [FromBody] PublicRankingExclusionsRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.SetExclusionsAsync(rankingId, request!.Exclusions ?? [], request.ExpectedVersion!.Value, Actor(),
            cancellationToken));
    }

    /// <summary>
    /// 新增问题：在榜单租户的采集用品牌下新建一条提问，从下一期采集起使用。
    /// 错误：400 PUBLIC_RANKING_INVALID_INPUT（文本或分类的长度、字符）、PUBLIC_RANKING_EXAMPLE_LIMIT（公开示例超过 6 个）；
    /// 409 PUBLIC_RANKING_QUESTION_DUPLICATE（与已有问题重复，含已停用的问题）、PUBLIC_RANKING_QUESTION_LIMIT（启用的问题已达 200 个）、
    /// PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.question.create。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="request">问题文本、分类、示例标记与榜单的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{rankingId:guid}/questions"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> CreateQuestion(Guid rankingId,
        [FromBody] PublicRankingQuestionCreateRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.CreateQuestionAsync(rankingId,
            new PublicRankingQuestionCreate(request!.Content!, request.Category!, request.IsExample ?? false), request.ExpectedVersion!.Value,
            Actor(), cancellationToken));
    }

    /// <summary>
    /// 修改问题：改文本（停用旧的提问并新建一条）、分类、示例标记，或停用（disabled）、恢复（active）。从下一期采集起生效；
    /// 已经开始采集的各期按采集时冻结的问题计算，不受影响。错误：400 PUBLIC_RANKING_INVALID_INPUT、PUBLIC_RANKING_EXAMPLE_LIMIT；
    /// 409 PUBLIC_RANKING_QUESTION_DUPLICATE、PUBLIC_RANKING_QUESTION_LIMIT（恢复时启用的问题已达 200 个）、
    /// PUBLIC_RANKING_VERSION_CONFLICT（问题的版本）。审计动作 public_ranking.question.update。
    /// </summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="questionId">问题标识。</param>
    /// <param name="request">要修改的字段与问题的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPatch("{rankingId:guid}/questions/{questionId:guid}"), ProducesResponseType<PublicRankingConfiguration>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingConfiguration>> UpdateQuestion(Guid rankingId, Guid questionId,
        [FromBody] PublicRankingQuestionUpdateRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.UpdateQuestionAsync(rankingId, questionId,
            new PublicRankingQuestionUpdate(request!.Content, request.Category, request.IsExample, request.Status), request.ExpectedVersion!.Value,
            Actor(), cancellationToken));
    }

    /// <summary>一张榜单的各期，按统计周倒序：状态、采集次数、计划回答数、「全部」范围的合格回答数与是否样本不足、失败原因、各时间点与版本。</summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{rankingId:guid}/editions"), ProducesResponseType<PublicRankingEditionListView>(200), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEditionListView>> ListEditions(Guid rankingId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(async () => new PublicRankingEditionListView(await store.ListEditionsAsync(rankingId, cancellationToken)));
    }

    /// <summary>
    /// 一期的详情：状态与版本、采集轮次、结果快照（各范围的排名、分类、示例、当时参与匹配的品牌与词）和质量提示（缺少的平台、
    /// 样本不足的范围、失败数与错误码分布、相对上一期已发布结果名次变化超过 3 位的品牌）。还没计算时结果与质量提示为空。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("editions/{editionId:guid}"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<IActionResult> GetEdition(Guid editionId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Found(async () => await store.GetEditionAsync(editionId, cancellationToken), notFound: "这一期不存在。");
    }

    /// <summary>
    /// 某一期、某个品牌的命中片段（后台抽查）：平台、问题、命中文字、前后各 40 个字符的原文片段。用这一期结果快照里冻结的词现算，
    /// 与这一期的数字一致，不受之后的名单改动影响。按平台顺序、问题文本、检测排列，分页返回本页与总数。
    /// 错误：400 PUBLIC_RANKING_INVALID_INPUT（offset 为负或 limit 不在 1–100）；404 RESOURCE_NOT_FOUND（这一期不存在、还没有结果，
    /// 或品牌不在这一期的结果里）。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="brandId">品牌标识（这一期结果快照里的品牌）。</param>
    /// <param name="offset">跳过的条数，默认 0。</param>
    /// <param name="limit">每页条数，1–100，默认 20。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("editions/{editionId:guid}/brands/{brandId:guid}/mentions"), ProducesResponseType<PublicRankingMentionPage>(200)]
    [ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingMentionPage>> ListMentions(Guid editionId, Guid brandId, [FromQuery] int? offset,
        [FromQuery] int? limit, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => collector.GetMentionsAsync(editionId, brandId, offset ?? 0, limit ?? 20, cancellationToken));
    }

    /// <summary>
    /// 用当前的品牌、别名与排除词重新计算一期（只允许 ready、withdrawn），完成后状态为 ready；问题的分类与示例仍按采集时冻结的问题。
    /// 已发布的期不能重新计算。错误：409 PUBLIC_RANKING_INVALID_STATE、PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.edition.recompute。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="request">这一期的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("editions/{editionId:guid}/recompute"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEdition>> Recompute(Guid editionId, [FromBody] PublicRankingEditionActionRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.RecomputeAsync(editionId, request!.ExpectedVersion!.Value, Actor(), cancellationToken));
    }

    /// <summary>
    /// 发布一期（只允许 ready、withdrawn），发布后在公开页面可见，并成为该榜单的最新一期（按统计周）。
    /// 错误：409 PUBLIC_RANKING_INVALID_STATE、PUBLIC_RANKING_SAMPLE_INSUFFICIENT（「全部」范围样本不足）、PUBLIC_RANKING_CONTACT_MISSING
    /// （未配置申诉邮箱 PublicRanking:ContactEmail）、PUBLIC_RANKING_VERSION_CONFLICT。审计动作 public_ranking.edition.publish。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="request">这一期的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("editions/{editionId:guid}/publish"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEdition>> Publish(Guid editionId, [FromBody] PublicRankingEditionActionRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(async () => Invalidated(
            await store.PublishAsync(editionId, request!.ExpectedVersion!.Value, Actor(), cancellationToken)));
    }

    /// <summary>
    /// 下线一期（只允许 published）：这一期的全部公开地址返回 404，最新一期回退到上一个已发布的期。之后可以重新计算或重新发布。
    /// 错误：400 INVALID_REASON（原因缺失或超过 500 字符）；409 PUBLIC_RANKING_INVALID_STATE、PUBLIC_RANKING_VERSION_CONFLICT。
    /// 审计动作 public_ranking.edition.withdraw（原因写入审计）。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="request">这一期的版本与必填的下线原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("editions/{editionId:guid}/withdraw"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEdition>> Withdraw(Guid editionId, [FromBody] PublicRankingWithdrawRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(async () => Invalidated(
            await store.WithdrawAsync(editionId, request!.ExpectedVersion!.Value, request.Reason, Actor(), cancellationToken)));
    }

    /// <summary>
    /// 重新采集一期（只允许 failed、ready、discarded）：采集次数加 1、清掉旧的轮次与结果，状态回到 collecting，随后立即按当前的问题集
    /// 与平台发起新一轮采集（会预留积分）。发起采集失败不影响本接口成功：建不了采集时这一期记为 failed（带原因），其他临时错误时保持
    /// collecting、由 Worker 下一轮补发。返回这一期的最新状态。错误：409 PUBLIC_RANKING_INVALID_STATE、PUBLIC_RANKING_VERSION_CONFLICT。
    /// 审计动作 public_ranking.edition.recollect。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="request">这一期的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("editions/{editionId:guid}/recollect"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEdition>> Recollect(Guid editionId, [FromBody] PublicRankingEditionActionRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(async () =>
        {
            var edition = await store.RecollectAsync(editionId, request!.ExpectedVersion!.Value, Actor(), cancellationToken);
            try
            {
                return await collector.StartCollectionAsync(edition.Id, cancellationToken) ?? edition;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 状态已经回到采集中并提交：Worker 每一轮都会为「采集中但没有轮次」的期补发，这里不让接口失败。
                logger.LogWarning(exception, "Public ranking edition {EditionId} was reset for recollection but starting the run failed; the worker will retry.",
                    edition.Id);
                return edition;
            }
        });
    }

    /// <summary>
    /// 放弃一期：允许 ready、failed，以及还没有建出采集轮次的 collecting（建采集一直没成功、卡在采集中的期）。
    /// 已建出采集轮次的 collecting 不能放弃（那一轮已预留积分），返回 409 PUBLIC_RANKING_INVALID_STATE。放弃后可以重新采集。
    /// 错误：409 PUBLIC_RANKING_INVALID_STATE、PUBLIC_RANKING_VERSION_CONFLICT。
    /// 审计动作 public_ranking.edition.discard。
    /// </summary>
    /// <param name="editionId">期标识。</param>
    /// <param name="request">这一期的版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("editions/{editionId:guid}/discard"), ProducesResponseType<PublicRankingEdition>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<PublicRankingEdition>> Discard(Guid editionId, [FromBody] PublicRankingEditionActionRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (MissingVersion(request?.ExpectedVersion) is { } invalid) return invalid;
        return await Query(() => store.DiscardAsync(editionId, request!.ExpectedVersion!.Value, Actor(), cancellationToken));
    }

    private AdminActor Actor() => AdminActorFactory.From(HttpContext);

    private ObjectResult? MissingVersion(int? expectedVersion)
        => expectedVersion is null
            ? Error(400, PublicRankingErrorCodes.InvalidInput, "请求缺少 expectedVersion（当前版本号），请刷新后重试。")
            : null;

    // 发布、下线成功后清掉公开页面对这张榜单的缓存（目录与各期）；同一进程内立即生效，多实例时其他实例最多晚 60 秒。
    private PublicRankingEdition Invalidated(PublicRankingEdition edition)
    {
        published.Invalidate(edition.RankingId);
        return edition;
    }
}
