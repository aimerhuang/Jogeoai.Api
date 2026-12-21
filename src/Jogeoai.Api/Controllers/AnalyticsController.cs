namespace Jogeoai.Api.Controllers;

/// <summary>基于已发布分析版本查询 Overview、Visibility、声量和证据。</summary>
[ApiController, Route("api/v1/sites/{siteId:guid}")]
public sealed partial class AnalyticsController(IAnalyticsQueryStore queries, IAnalysisStore analysis, TenantContextResolver tenantContext)
    : JogeoaiController
{
    private static readonly string[] FilterKeys =
    [
        "from", "to", "timeZone", "provider", "engine", "country", "locale", "captureMode", "evidenceClass", "promptId", "promptVersionId", "tag",
        "tagMode", "brandedStatus", "device", "collectionScope", "aggregationMode", "modelVersion", "modelVersionUnavailable", "subjectId",
        "competitorId", "status", "snapshotToken"
    ];

    private Guid Tenant() => tenantContext.Resolve(HttpContext);

    // 写入动作的租户解析：先解析租户，再按 TenantWriteAccess 拒绝只读角色（早于任何 Store 调用）。
    private Guid WriterTenant()
    {
        var tenant = Tenant();
        TenantWriteAccess.Require(HttpContext, tenant);
        return tenant;
    }

    private static CollectorStoreException Invalid(string message) => new("INVALID_FILTER", message, 400);

    private void AllowKeys(IEnumerable<string> allowed)
    {
        foreach (var key in Request.Query.Keys)
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase)) throw Invalid($"不支持的筛选参数：{key}。");
    }

    private AnalyticsFilterRequest Filter(params string[] extra)
    {
        AllowKeys(FilterKeys.Concat(extra));
        var scope = ReadCollectionScope();
        if (scope is null) RequireSingleChannelSources();
        var parentToken = One("parentSnapshotToken");
        var window = One("compareWindow");
        if ((parentToken is not null && (scope is null || Snapshot() is not null))
            || (window is not null && (parentToken is null || window != "previous")))
            throw Invalid("派生快照需要新版渠道范围与父快照；比较窗口只支持 previous。");
        return new AnalyticsFilterRequest(ParseTime("from"), ParseTime("to"), One("timeZone"), Many("provider"), Many("engine"), Many("country"),
            Many("locale"), Many("captureMode"), Many("evidenceClass"), ManyGuid("promptId"), ManyGuid("promptVersionId"), Many("tag"), One("tagMode"),
            One("brandedStatus"), One("aggregationMode"), Many("modelVersion"), OptionalBool("modelVersionUnavailable"),
            MergeIds(ManyGuid("subjectId"), ManyGuid("competitorId")), Many("status"), Many("device"), scope, parentToken, window == "previous");
    }

    // An explicitly empty captureMode= is an empty list, which the Store reads as "every capture mode". Together with a
    // provider list that is also "every provider" (an explicit empty provider=) or that names the App provider, one request
    // would merge App samples with the other channels into one number. The Store cannot refuse it: article monitoring passes
    // empty lists on purpose. Without the provider key the provider defaults exclude the App source, so captureMode= alone
    // keeps working.
    private void RequireSingleChannelSources()
    {
        if (!Request.Query.ContainsKey("captureMode") || Many("captureMode") is not [] || !Request.Query.ContainsKey("provider"))
            return;
        if (Many("provider") is not { } providers || providers.Length == 0 || providers.Any(MonitoringProviders.IsApp))
            throw Invalid(
                "captureMode 为空表示全部采集模式，此时 provider 不能为空或包含 app_collector；App 口径请显式传 captureMode=app 与 provider=app_collector。");
    }

    private string? ReadCollectionScope() => !Request.Query.TryGetValue("collectionScope", out var value) ? null
        : value.Count == 1 ? AnalyticsCollectionScope.Normalize(value[0]) : throw Invalid("collectionScope 只接受单个值。");

    private string? One(string key) => Request.Query.TryGetValue(key, out var values) ? values.FirstOrDefault() : null;
    private string? Snapshot() => One("snapshotToken");
    private int Limit(int fallback = 50) => Number("limit", fallback);
    // 未显式筛选来源时覆盖全部 Provider、采集模式与证据类别；其余旧分析入口仍沿用 Store 的 cloro scraped/observed_surface 默认。
    private AnalyticsFilterRequest AllSourcesFilter(params string[] extra)
    {
        var filter = Filter(extra);
        // A v2 token already freezes its source selection. Legacy tokens retain the original controller defaults.
        if (filter.CollectionScope is not null || Snapshot()?.StartsWith(AnalyticsCollectionScope.SnapshotTokenPrefix, StringComparison.Ordinal) == true)
            return filter;
        return filter with
        {
            Providers = Request.Query.ContainsKey("provider") ? filter.Providers : AnalyticsSourceDefaults.Providers,
            CaptureModes = Request.Query.ContainsKey("captureMode") ? filter.CaptureModes : AnalyticsSourceDefaults.CaptureModes,
            EvidenceClasses = Request.Query.ContainsKey("evidenceClass") ? filter.EvidenceClasses : AnalyticsSourceDefaults.EvidenceClasses
        };
    }
    private string[]? Many(string key) => !Request.Query.TryGetValue(key, out var values) ? null
        : values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
    private Guid[]? ManyGuid(string key)
        => Many(key)?.Select(value => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : throw Invalid($"{key} 必须是有效 ID。")).ToArray();
    private DateTimeOffset? ParseTime(string key) => One(key) is not { } value ? null
        : (value.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(value, @"[+-]\d{2}:\d{2}$"))
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result
        : throw new CollectorStoreException("INVALID_TIME_RANGE", $"{key} 必须是带时区的 ISO 时间。", 400);
    private int Number(string key, int fallback) => One(key) is not { } value ? fallback
        : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : throw Invalid($"{key} 必须是整数。");

    private double DecimalRatio(string key, double fallback) => One(key) is not { } value ? fallback
        : double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var result) && result is >= 0 and <= 1
            ? result : throw Invalid($"{key} 必须为 0–1 之间的小数。");

    /// <summary>模型监控摘要：检测数、可见率、采集耗时和质量水位。</summary>
    [HttpGet("monitoring/summary"), ProducesResponseType<MonitoringSummaryView>(200)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringSummary(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.MonitoringSummaryAsync(Tenant(), siteId, AllSourcesFilter(), Snapshot(), cancellationToken));

    /// <summary>模型监控卡片：模型身份、状态、样本和采集耗时。</summary>
    [HttpGet("monitoring/models"), ProducesResponseType<IReadOnlyList<MonitoringModelView>>(200)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringModels(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.MonitoringModelsAsync(Tenant(), siteId, AllSourcesFilter(), Snapshot(), cancellationToken));

    /// <summary>最近检测记录，历史问题搜索、品牌提及、被引域名、口碑状态、印象词和词极性筛选在分页前执行，按采集时间稳定游标分页；每行附口碑判定。
    /// 列表永不包含采集失败（failed）与未采集/已取消（cancelled）的检测，无论是否传 status 筛选，总数与提及筛选均在排除后计算；按 id 读取详情不受影响。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("monitoring/records"), ProducesResponseType<MonitoringRecordPage>(200)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringRecords(Guid siteId, CancellationToken cancellationToken)
        => Found(async () =>
        {
            var filter = AllSourcesFilter("cursor", "limit", "search", "mention", "citedDomain", "sentiment", "term", "termPolarity", "parentSnapshotToken");
            // 不带口碑筛选时仍走原有入口，旧调用的参数与游标作用域保持不变；单独的 termPolarity 也走口碑入口，由其返回 400。
            if (One("sentiment") is null && One("term") is null && One("termPolarity") is null)
                return await queries.MonitoringRecordsAsync(Tenant(), siteId, filter, Snapshot(), One("cursor"),
                    Limit(), One("search"), One("mention"), One("citedDomain"), cancellationToken);
            return await queries.MonitoringRecordsAsync(Tenant(), siteId, filter, Snapshot(), One("cursor"), Limit(), One("search"), One("mention"),
                One("citedDomain"), One("sentiment"), One("term"), One("termPolarity"), cancellationToken);
        });

    // 任务透视只接受来源维度与时间窗口；列表专属参数（search、mention、cursor …）、快照与其他分析维度返回 INVALID_FILTER。
    private static readonly string[] TaskStatusQueryKeys =
        ["engine", "provider", "device", "collectionScope", "captureMode", "evidenceClass", "from", "to", "timeZone"];
    private static readonly string[] DetailQueryKeys =
        ["snapshotToken", "search", "mention", "citedDomain", "sentiment", "term", "termPolarity", "citationProjection"];

    /// <summary>
    /// 任务透视：当前品牌采集任务所处阶段的计数，供回答记录页的状态条轮询。
    /// 实时三项（排队中 queued、执行中 running、采集完毕解析中 analyzing，另附 analyzingMentions 与 analyzingReputation）是此刻的数量，
    /// 只随模型、来源与采集范围筛选变化，忽略 from / to；只统计状态仍为 queued / running 的采集轮次下的检测，以及当前生效分析版本的待解析工作（历史补算批次不计入）。
    /// 区间三项（已完成 completed、采集失败 failed、App 未采集 notCollected）按 from / to 统计，缺省窗口与回答记录列表相同；已完成与列表同源，但不受列表的搜索与提及筛选影响。
    /// 未传 collectionScope 时不计入系统停用的模型与关闭的采集渠道；显式 collectionScope 时与回答记录列表一致。不创建也不接受分析快照；口碑迁移 038 未部署时口碑判定计 0。
    /// 团队任一成员可读，鉴权与回答记录列表相同。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("monitoring/task-status"), ProducesResponseType<MonitoringTaskStatusView>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(401), ProducesResponseType<MonitoringAnswerErrorResponse>(403)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringTaskStatus(Guid siteId, CancellationToken cancellationToken)
        => Found(async () =>
        {
            var tenant = Tenant();
            AllowKeys(TaskStatusQueryKeys);
            return await queries.MonitoringTaskStatusAsync(tenant, siteId, AllSourcesFilter(), cancellationToken);
        });

    /// <summary>查看同品牌、同列表快照下的完整回答、实际搜索词和引用来源；筛选不匹配仍可查看授权记录。</summary>
    /// <param name="siteId">当前品牌工作区标识。</param>
    /// <param name="checkId">检测标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("monitoring/records/{checkId:guid}"), ProducesResponseType<MonitoringAnswerDetailView>(200)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(400), ProducesResponseType<MonitoringAnswerErrorResponse>(401)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404), ProducesResponseType<MonitoringAnswerErrorResponse>(409)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringAnswerDetail(Guid siteId, Guid checkId, CancellationToken cancellationToken)
        => Found(async () =>
        {
            AllowKeys(DetailQueryKeys);
            // sentiment / term / termPolarity 只校验格式，便于从口碑筛选后的列表进入详情；不改变详情内容。
            if (One("sentiment") is { } sentimentValue && !string.IsNullOrWhiteSpace(sentimentValue)
                && ReputationRules.ParseState(sentimentValue) is null)
                throw Invalid("sentiment 仅支持 positive、neutral、negative、unknown、not_mentioned、pending、failed 或 not_applicable。");
            if (One("term") is { } termValue && ReputationRules.NormalizeTerm(termValue).Length > 64)
                throw Invalid("term 规范化后必须为 1–64 个字符。");
            if (One("termPolarity") is { } polarityValue && !string.IsNullOrWhiteSpace(polarityValue))
            {
                if (ReputationRules.ParsePolarity(polarityValue) is null)
                    throw Invalid("termPolarity 仅支持 positive、neutral 或 negative。");
                if (string.IsNullOrWhiteSpace(One("term")))
                    throw Invalid("termPolarity 只能与 term 一起使用。");
            }
            // citedDomain 只校验，便于从按被引域名筛选的列表进入详情；不改变详情内容。
            if (One("citedDomain") is { } cited && !string.IsNullOrWhiteSpace(cited)
                && CitationDomainRules.CanonicalHost(cited.Trim(), alreadyCanonical: true) is null)
                throw Invalid("citedDomain 必须是有效的规范化主机域名。");
            if (One("citationProjection") is { } projection)
            {
                if (projection != CitationDomainRules.ProjectionVersion)
                    throw Invalid("不支持的引用归属投影。");
                return await queries.MonitoringAnswerDetailAsync(Tenant(), siteId, checkId,
                    Snapshot(), One("search"), One("mention"), projection, cancellationToken);
            }
            return await queries.MonitoringAnswerDetailAsync(Tenant(), siteId, checkId, Snapshot(), One("search"), One("mention"), cancellationToken);
        });

    /// <summary>
    /// 读取一条 App 回答的长截图存证原图（迁移 086）。鉴权与回答详情相同（需要登录，按租户与品牌工作区隔离，团队任一成员可读）；
    /// 检测不属于该品牌工作区或租户、不是 App 回答、没有存证或文件读不到时返回 404；迁移 086 未执行时返回 503 APP_SCREENSHOT_SCHEMA_NOT_MIGRATED。
    /// 响应是图片字节（image/png、image/jpeg 或 image/webp），带 ETag（文件的 SHA-256），If-None-Match 相同时返回 304；
    /// 内容不可变，Cache-Control 为 private, max-age=86400，并带 X-Content-Type-Options: nosniff。不需要列表快照。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="checkId">检测标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("monitoring/records/{checkId:guid}/screenshot"), ProducesResponseType<FileResult>(200, "image/png", "image/jpeg", "image/webp")]
    [ProducesResponseType(304), ProducesResponseType<MonitoringAnswerErrorResponse>(401), ProducesResponseType<MonitoringAnswerErrorResponse>(403)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404), ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> MonitoringAnswerScreenshot(Guid siteId, Guid checkId, CancellationToken cancellationToken)
        => Execute(async () =>
        {
            var tenant = Tenant();
            static ObjectResult Missing() => new NotFoundObjectResult(new { error = new { code = "RESOURCE_NOT_FOUND", message = "截图不存在。" } });
            if (await queries.AppScreenshotAsync(tenant, siteId, checkId, cancellationToken) is not { } shot) return Missing();
            var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{shot.Sha256}\"");
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers.CacheControl = "private, max-age=86400";
            Response.Headers.ETag = etag.ToString();
            if (Request.GetTypedHeaders().IfNoneMatch is { Count: > 0 } match
                && match.Any(tag => tag.Equals(Microsoft.Net.Http.Headers.EntityTagHeaderValue.Any) || tag.Compare(etag, useStrongComparison: false)))
                return StatusCode(StatusCodes.Status304NotModified);
            var storage = HttpContext.RequestServices.GetRequiredService<IObjectStorage>();
            if (await storage.OpenReadAsync(shot.StorageKey, cancellationToken) is not { } stream)
            {
                Response.Headers.Remove("ETag");
                Response.Headers.Remove("Cache-Control");
                return Missing();
            }
            Response.Headers.ContentDisposition = "inline";
            return File(stream, shot.ContentType);
        });

    /// <summary>
    /// 品牌口碑：KPI（健康度 = 正面占比 × 100 + 中性占比 × 50，覆盖率不乘入）、环比、趋势、平台（provider + engine + captureMode）、
    /// 监测问题、问题 × 平台热力图、情感因子（按主要极性分组的印象词，每组前 10）和质量，全部来自同一筛选与同一快照；口碑迁移 038 未部署时返回 503 REPUTATION_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("analytics/reputation"), ProducesResponseType<ReputationSummaryView>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(404), ProducesResponseType<MonitoringAnswerErrorResponse>(409)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Reputation(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.ReputationAsync(Tenant(), siteId, AllSourcesFilter("view"), Snapshot(), One("view"), cancellationToken));

    /// <summary>品牌概览：KPI、趋势、竞品和提问分组使用同一分析快照；分组按提问当前所属的提问分组统计，「未分组」在最后。</summary>
    [HttpGet("analytics/brand-dashboard"), ProducesResponseType<BrandDashboardView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> BrandDashboard(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.BrandDashboardAsync(Tenant(), siteId,
            AllSourcesFilter("parentSnapshotToken", "compareWindow"), Snapshot(), cancellationToken));

    /// <summary>
    /// 可见度分析矩阵：监测问题 × 平台（Provider + 引擎 + 采集模式）。每格为所选范围内单条回答曝光分与名次的平均值（与回答记录列表行同一口径），
    /// 附逐日代表回答（当天最近一条，checkId 可在回答记录中打开）；列为当前启用的监控目标与范围内有回答的平台。
    /// 采集失败与未采集的检测不计入；「采集中」是此刻排队或执行的检测，与时间范围无关。筛选参数与品牌概览相同。
    /// </summary>
    [HttpGet("analytics/prompt-matrix"), ProducesResponseType<PromptMatrixView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> PromptMatrix(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.PromptMatrixAsync(Tenant(), siteId, AllSourcesFilter(), Snapshot(), cancellationToken));

    /// <summary>品牌概览提问分组（按提问当前所属分组统计，「未分组」在最后），按稳定游标分页。</summary>
    [HttpGet("analytics/brand-dashboard/breakdowns"), ProducesResponseType<AnalyticsPage<BrandDashboardGroup>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> BrandDashboardBreakdowns(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.BrandDashboardBreakdownsAsync(Tenant(), siteId,
            AllSourcesFilter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>概览：统一 C/N/M 指标、趋势、引擎分布与前期对比。</summary>
    [HttpGet("analytics/overview"), ProducesResponseType<OverviewView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Overview(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.OverviewAsync(Tenant(), siteId, Filter(), Snapshot(), cancellationToken));

    /// <summary>可见性：支持实际观测和显式最近观测。</summary>
    [HttpGet("analytics/visibility"), ProducesResponseType<VisibilityView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Visibility(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.VisibilityAsync(Tenant(), siteId, Filter(), Snapshot(), cancellationToken));

    /// <summary>声量卡片、环图、每日趋势及完整主体集合。</summary>
    [HttpGet("analytics/share-of-voice"), ProducesResponseType<ShareOfVoiceView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> ShareOfVoice(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.ShareOfVoiceAsync(Tenant(), siteId, Filter("topN"), Snapshot(), Number("topN", 5), cancellationToken));

    /// <summary>按同一快照分页读取包含零提及竞品的全榜。</summary>
    [HttpGet("analytics/share-of-voice/leaderboard"), ProducesResponseType<AnalyticsPage<SubjectShareEntry>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Leaderboard(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.LeaderboardAsync(Tenant(), siteId, Filter("cursor", "limit"),
            Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>稳定分页查询 Prompt 的提及率和自有引用率；默认覆盖 cloro、doubao_api、deepseek_api、packy_qwen、packy_glm、packy_kimi、packy_yuanbao、domestic_collector、web_collector 全部来源，每行对应一个 Prompt 版本与来源（provider|captureMode|evidenceClass）。</summary>
    [HttpGet("analytics/prompts"), ProducesResponseType<AnalyticsPage<PromptPerformanceView>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Prompts(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.PromptsAsync(Tenant(), siteId, AllSourcesFilter("cursor", "limit", "sort", "parentSnapshotToken", "compareWindow"),
            Snapshot(), One("cursor"), Limit(), One("sort"), cancellationToken));

    /// <summary>查看 Prompt 的历史版本、引擎表现、趋势、运行及证据摘要。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="promptId">Prompt 稳定标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("analytics/prompts/{promptId:guid}"), ProducesResponseType<PromptDetailView>(200), ProducesResponseType(404)]
    public Task<IActionResult> PromptDetail(Guid siteId, Guid promptId, CancellationToken cancellationToken)
        => Found(async () => await queries.PromptDetailAsync(Tenant(), siteId, promptId, Filter(), Snapshot(), cancellationToken));

    /// <summary>按主体或 Prompt 下钻贡献 Check，返回真实采集时间。</summary>
    [HttpGet("analytics/evidence"), ProducesResponseType<AnalyticsPage<AnalyticsEvidenceRow>>(200)]
    public Task<IActionResult> Evidence(Guid siteId, CancellationToken cancellationToken)
        => Found(async () =>
        {
            Guid? subjectId = ParseOptionalId("subjectId");
            Guid? promptId = ParseOptionalId("evidencePromptId");
            var queryHash = One("queryHash");
            var urlHash = One("urlHash");
            var domain = One("domain");
            var filter = Filter("cursor", "limit", "subjectId", "evidencePromptId", "queryHash", "urlHash", "domain");
            if (subjectId is not null && (queryHash is not null || urlHash is not null || domain is not null)
                || queryHash is not null && (urlHash is not null || domain is not null))
                throw Invalid("证据筛选维度不能混用。");
            if (queryHash is not null)
                return await queries.FanOutEvidenceAsync(Tenant(), siteId, filter, Snapshot(), One("cursor"), Limit(), queryHash, promptId, cancellationToken);
            if (urlHash is not null || domain is not null)
                return await queries.CitationEvidenceAsync(Tenant(), siteId, filter, Snapshot(), One("cursor"), Limit(), urlHash, domain, promptId,
                    cancellationToken);
            return await queries.EvidenceAsync(Tenant(), siteId, filter, Snapshot(), One("cursor"), Limit(), subjectId, promptId, cancellationToken);
        });

    /// <summary>按同一筛选和快照查看单个 Prompt 的跨 Run Check 历史。</summary>
    [HttpGet("prompts/{promptId:guid}/checks"), ProducesResponseType<AnalyticsPage<AnalyticsEvidenceRow>>(200)]
    public Task<IActionResult> PromptChecks(Guid siteId, Guid promptId, CancellationToken cancellationToken)
        => Found(async () => await queries.EvidenceAsync(Tenant(), siteId, Filter("cursor", "limit"),
            Snapshot(), One("cursor"), Limit(), null, promptId, cancellationToken));

    /// <summary>实际搜索词的扩展事件、可用率及引擎比较。</summary>
    [HttpGet("analytics/query-fanout"), ProducesResponseType<FanOutView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> FanOut(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.FanOutAsync(Tenant(), siteId, Filter(), Snapshot(), cancellationToken));

    /// <summary>按事件数列出 Provider 返回的搜索词。</summary>
    [HttpGet("analytics/query-fanout/queries"), ProducesResponseType<AnalyticsPage<FanOutQueryRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> FanOutQueries(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.FanOutQueriesAsync(Tenant(), siteId,
            Filter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>搜索词的 Prompt 变体、词项和 Check 入口。</summary>
    [HttpGet("analytics/query-fanout/queries/{queryHash}"), ProducesResponseType<FanOutQueryDetail>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> FanOutQueryDetail(Guid siteId, string queryHash, CancellationToken cancellationToken)
        => Found(async () => await queries.FanOutQueryDetailAsync(Tenant(), siteId, queryHash, Filter(), Snapshot(), cancellationToken));

    /// <summary>中英文搜索词项频次与相对 Prompt 的变化。</summary>
    [HttpGet("analytics/query-fanout/terms"), ProducesResponseType<FanOutTermsView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> FanOutTerms(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.FanOutTermsAsync(Tenant(), siteId,
            Filter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>按搜索词或 Prompt 分页下钻贡献 Check。</summary>
    [HttpGet("analytics/query-fanout/evidence"), ProducesResponseType<AnalyticsPage<AnalyticsEvidenceRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> FanOutEvidence(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.FanOutEvidenceAsync(Tenant(), siteId, Filter("cursor", "limit", "queryHash", "evidencePromptId"), Snapshot(),
            One("cursor"), Limit(), One("queryHash"), ParseOptionalId("evidencePromptId"), cancellationToken));

    /// <summary>外部引用事件、分类分布、日趋势与 Google 内部链接数。</summary>
    [HttpGet("analytics/citations"), ProducesResponseType<CitationsView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> Citations(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationsAsync(Tenant(), siteId, Filter(), Snapshot(), cancellationToken));

    /// <summary>外部引用 URL 榜，可按域名筛选。</summary>
    [HttpGet("analytics/citations/urls"), ProducesResponseType<AnalyticsPage<CitationUrlRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationUrls(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationUrlsAsync(Tenant(), siteId, Filter("cursor", "limit", "domain"), Snapshot(), One("cursor"), Limit(),
            One("domain"), cancellationToken));

    /// <summary>外部引用域名榜。</summary>
    [HttpGet("analytics/citations/domains"), ProducesResponseType<AnalyticsPage<CitationDomainRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationDomains(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationDomainsAsync(Tenant(), siteId,
            Filter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>单个引用 URL 的分类与原始位置证据。</summary>
    [HttpGet("analytics/citations/urls/{urlHash}"), ProducesResponseType<CitationUrlDetail>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationUrlDetail(Guid siteId, string urlHash, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationUrlDetailAsync(Tenant(), siteId, urlHash, Filter(), Snapshot(), cancellationToken));

    /// <summary>一个引用域名的 URL 和原始位置证据。</summary>
    [HttpGet("analytics/citations/domains/{domain}"), ProducesResponseType<CitationDomainDetail>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationDomainDetail(Guid siteId, string domain, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationDomainDetailAsync(Tenant(), siteId, domain, Filter(), Snapshot(), cancellationToken));

    /// <summary>与前一等长窗口相比的引用新增、消失、次数和标题变化。</summary>
    [HttpGet("analytics/citations/changes"), ProducesResponseType<CitationChangesView>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationChanges(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationChangesAsync(Tenant(), siteId, Filter("minimumEvents", "declineThreshold", "cursor", "limit"), Snapshot(),
            Number("minimumEvents", 2), DecimalRatio("declineThreshold", 0.5), One("cursor"), Limit(), cancellationToken));

    /// <summary>仅引用竞品、没有引用自有域名的 Prompt。</summary>
    [HttpGet("analytics/citations/gaps"), ProducesResponseType<AnalyticsPage<CompetitorCitationGapRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CompetitorCitationGaps(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CompetitorCitationGapsAsync(Tenant(), siteId,
            Filter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>已解析的 Google 内部搜索与购物链接。</summary>
    [HttpGet("analytics/citations/google-internal"), ProducesResponseType<AnalyticsPage<GoogleInternalRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> GoogleInternal(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.GoogleInternalAsync(Tenant(), siteId,
            Filter("cursor", "limit"), Snapshot(), One("cursor"), Limit(), cancellationToken));

    /// <summary>按 URL、域名或 Prompt 下钻贡献外部引用的 Check。</summary>
    [HttpGet("analytics/citations/evidence"), ProducesResponseType<AnalyticsPage<AnalyticsEvidenceRow>>(200)]
    [AdminViewReadable(AdminViewArea.Analytics)]
    public Task<IActionResult> CitationEvidence(Guid siteId, CancellationToken cancellationToken)
        => Found(async () => await queries.CitationEvidenceAsync(Tenant(), siteId, Filter("cursor", "limit", "urlHash", "domain", "evidencePromptId"),
            Snapshot(), One("cursor"), Limit(), One("urlHash"), One("domain"), ParseOptionalId("evidencePromptId"), cancellationToken));

    /// <summary>显式创建异步重算任务；同幂等键返回原任务。</summary>
    [HttpPost("analysis-jobs"), ProducesResponseType<AnalysisJobView>(202)]
    public Task<IActionResult> CreateJob(Guid siteId, [FromBody] AnalysisJobRequest request,
        CancellationToken cancellationToken)
        => Found(async () => await analysis.CreateJobAsync(WriterTenant(), siteId,
            Request.Headers["Idempotency-Key"].FirstOrDefault() ?? "", request, cancellationToken), 202);

    /// <summary>按租户和工作区读取重算进度与待发布版本。</summary>
    [HttpGet("analysis-jobs/{jobId:guid}"), ProducesResponseType<AnalysisJobView>(200)]
    public Task<IActionResult> GetJob(Guid siteId, Guid jobId, CancellationToken cancellationToken)
        => Found(async () => await analysis.GetJobAsync(Tenant(), siteId, jobId, cancellationToken));

    private Guid? ParseOptionalId(string key) => One(key) is not { } value ? null
        : Guid.TryParse(value, out var id) && id != Guid.Empty ? id : throw Invalid($"{key} 必须是有效 ID。");

    private bool? OptionalBool(string key) => One(key) is not { } value ? null
        : bool.TryParse(value, out var result) ? result : throw Invalid($"{key} 必须是布尔值。");

    private static Guid[]? MergeIds(Guid[]? left, Guid[]? right)
        => left is null && right is null ? null : (left ?? []).Concat(right ?? []).Distinct().ToArray();
}
