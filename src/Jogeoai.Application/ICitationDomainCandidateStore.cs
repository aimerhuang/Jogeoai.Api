using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>近一段时间里一个引用域名被多少个不同的成功回答引用（全平台）。</summary>
/// <param name="Domain">规范化主机。</param>
/// <param name="Answers">不同回答数。</param>
public sealed record CitationDomainHostCount(string Domain, int Answers);

/// <summary>每日运行发现的一个未分类域名。</summary>
/// <param name="Domain">规范化主机。</param>
/// <param name="Answers">近 30 天引用回答数。</param>
/// <param name="ExistingRuleDomain">命中的无类别字典行域名；没有时为空。</param>
public sealed record CitationDomainDiscovered(string Domain, int Answers, string? ExistingRuleDomain);

/// <summary>一个未结束的候选（每日运行判断是否已被覆盖时使用）。</summary>
/// <param name="Domain">候选域名。</param>
/// <param name="Status">状态。</param>
/// <param name="ReviewedAt">审核时间（驳回冷却期判断）。</param>
public sealed record CitationDomainCandidateState(string Domain, CitationDomainCandidateStatus Status, DateTimeOffset? ReviewedAt);

/// <summary>一个待识别的候选。</summary>
/// <param name="Domain">候选域名。</param>
/// <param name="ExistingRuleDomain">命中的无类别字典行域名。</param>
/// <param name="Attempts">已尝试次数。</param>
public sealed record CitationDomainQueuedCandidate(string Domain, string? ExistingRuleDomain, int Attempts);

/// <summary>一次识别使用的证据。</summary>
/// <param name="PageTitle">首页标题（最多 300 字）。</param>
/// <param name="PageExcerpt">首页正文摘要（最多 600 字）。</param>
/// <param name="FetchErrorCode">首页读取失败的错误码。</param>
/// <param name="CitedTitles">被引用文章标题（最多 5 条）。</param>
public sealed record CitationDomainEvidence(string? PageTitle, string? PageExcerpt, string? FetchErrorCode, IReadOnlyList<string> CitedTitles)
{
    /// <summary>是否有任何可供模型判断的内容。</summary>
    public bool HasContent => !string.IsNullOrWhiteSpace(PageTitle) || !string.IsNullOrWhiteSpace(PageExcerpt) || CitedTitles.Count > 0;
}

/// <summary>同步发现结果后的计数。</summary>
/// <param name="NewlyQueued">新入队（含重新入队）的数量。</param>
/// <param name="Superseded">标记为已被覆盖的数量。</param>
public sealed record CitationDomainSyncResult(int NewlyQueued, int Superseded);

/// <summary>一次每日运行结束时的计数。</summary>
/// <param name="Status">completed 或 failed。</param>
/// <param name="ProviderConfigured">通用模型是否已配置。</param>
/// <param name="Discovered">未分类且达到阈值的域名数。</param>
/// <param name="NewlyQueued">新入队数。</param>
/// <param name="Superseded">已被覆盖数。</param>
/// <param name="Classified">识别成功数。</param>
/// <param name="Failed">识别失败（将重试）数。</param>
/// <param name="Unresolved">转为无法识别数。</param>
/// <param name="ErrorCode">错误码。</param>
public sealed record CitationDomainRunResult(string Status, bool ProviderConfigured, int Discovered, int NewlyQueued, int Superseded,
    int Classified, int Failed, int Unresolved, string? ErrorCode);

/// <summary>
/// 未分类引用域名识别候选（迁移 078）的 Worker 侧存储：每日运行互斥、全平台引用计数、候选同步、识别结果写入。
/// 表不存在时抛出 503 <see cref="CitationDomainCandidateRules.SchemaNotMigrated"/>。
/// </summary>
public interface ICitationDomainCandidateStore
{
    /// <summary>登记本地日期的运行；当天已有完成记录或未超时的运行中记录时返回 false。超过 <paramref name="staleBefore"/> 的运行中记录被接管。</summary>
    Task<bool> TryStartRunAsync(DateOnly runDate, DateTimeOffset staleBefore, CancellationToken cancellationToken = default);

    /// <summary>写入运行结束计数。</summary>
    Task FinishRunAsync(DateOnly runDate, CitationDomainRunResult result, CancellationToken cancellationToken = default);

    /// <summary>统计 <paramref name="since"/> 之后成功回答中每个引用域名的不同回答数（全平台、全部已发布分析版本去重）；不计免费体检的回答。</summary>
    Task<IReadOnlyList<CitationDomainHostCount>> ReadRecentHostCountsAsync(DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>读取全部候选的状态（表规模与未分类域名数同级）。</summary>
    Task<IReadOnlyList<CitationDomainCandidateState>> ReadStatesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 同步本次发现：新域名入队；已在队列中的只刷新引用数；已驳回且冷却期满、或已通过 / 已被覆盖却又未分类的重新入队；
    /// <paramref name="supersede"/> 中的未结束候选标为已被覆盖（值为命中的规则）。
    /// </summary>
    Task<CitationDomainSyncResult> SyncAsync(IReadOnlyList<CitationDomainDiscovered> discovered,
        IReadOnlyDictionary<string, string> supersede, DateTimeOffset rejectedBefore, DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>按引用数降序读取待识别的候选。</summary>
    Task<IReadOnlyList<CitationDomainQueuedCandidate>> ReadQueuedAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>读取 <paramref name="since"/> 之后引用该域名的文章标题（去重，最多 <paramref name="limit"/> 条，最近的优先）；不取免费体检的回答。</summary>
    Task<IReadOnlyList<string>> ReadCitedTitlesAsync(string domain, DateTimeOffset since, int limit, CancellationToken cancellationToken = default);

    /// <summary>写入识别成功的建议并转为待审核；候选已不是待识别时不写，返回 false。</summary>
    Task<bool> SaveSuggestionAsync(string domain, CitationDomainSuggestion suggestion, CitationDomainEvidence evidence, string model,
        DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>记一次识别失败；尝试次数达到 <paramref name="maxAttempts"/> 时转为无法识别。返回写入后的状态；候选已不是待识别时为空。</summary>
    Task<CitationDomainCandidateStatus?> RecordFailureAsync(string domain, string errorCode, CitationDomainEvidence evidence,
        int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>
/// 未分类引用域名识别候选的后台审核存储（仅系统管理员调用）。写操作都校验 expectedVersion，并在同一事务内写字典与审计。
/// 表不存在时抛出 503 <see cref="CitationDomainCandidateRules.SchemaNotMigrated"/>。
/// </summary>
public interface ICitationDomainCandidateAdminStore
{
    /// <summary>各状态数量与最近一次运行。</summary>
    Task<CitationDomainCandidateOverview> OverviewAsync(CancellationToken cancellationToken = default);

    /// <summary>按状态与关键字筛选，引用数降序、域名升序，游标翻页。</summary>
    Task<CursorPage<CitationDomainCandidateView>> ListAsync(CitationDomainCandidateStatus? status, string? query, string? cursor, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>读取一个候选；不存在时为空。</summary>
    Task<CitationDomainCandidateView?> GetAsync(string domain, CancellationToken cancellationToken = default);

    /// <summary>审核通过一个候选并写入字典。</summary>
    Task<CitationDomainCandidateView> ApproveAsync(string domain, ApproveCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>按模型建议批量通过。</summary>
    Task<CitationDomainCandidateBatchResult> BatchApproveAsync(BatchApproveCitationDomainCandidatesRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>驳回一个候选。</summary>
    Task<CitationDomainCandidateView> RejectAsync(string domain, RejectCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>把一个候选退回待识别。</summary>
    Task<CitationDomainCandidateView> RequeueAsync(string domain, RequeueCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);
}

/// <summary>调用通用模型为一个域名给出分类。</summary>
public interface ICitationDomainClassifier
{
    /// <summary>
    /// 调用模型；非法输出重试一次，仍非法返回空。配置无效抛出 <see cref="CitationDomainClassifierException"/>（<c>ProviderConfigInvalid</c>）；
    /// 网络与网关错误抛出可重试或不可重试的同类异常。
    /// </summary>
    Task<CitationDomainClassifierOutput?> ClassifyAsync(string domain, CitationDomainEvidence evidence, string? existingRuleDomain,
        ResearchProviderConfiguration configuration, CancellationToken cancellationToken = default);
}

/// <summary>域名分类调用失败。</summary>
/// <param name="code">稳定错误码。</param>
/// <param name="message">说明。</param>
/// <param name="inner">内部异常。</param>
public sealed class CitationDomainClassifierException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Provider 未配置或凭据被拒绝：本次运行停止识别。</summary>
    public const string ProviderConfigInvalid = "PROVIDER_CONFIG_INVALID";
    /// <summary>网络、超时或网关繁忙。</summary>
    public const string Retryable = "CLASSIFIER_UNAVAILABLE";
    /// <summary>请求被网关拒绝。</summary>
    public const string Rejected = "CLASSIFIER_REJECTED";
    /// <summary>模型输出两次都无效。</summary>
    public const string InvalidOutput = "INVALID_OUTPUT";

    /// <summary>稳定错误码。</summary>
    public string Code { get; } = code;
}
