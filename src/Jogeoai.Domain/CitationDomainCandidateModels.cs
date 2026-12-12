using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>未分类引用域名识别候选的状态（迁移 078 citation_domain_candidates.status）。</summary>
public enum CitationDomainCandidateStatus
{
    /// <summary>待识别：等待每日任务抓取证据并调用模型。</summary>
    [JsonStringEnumMemberName("queued")] Queued,
    /// <summary>待审核：已有模型建议，等待系统管理员通过或驳回。</summary>
    [JsonStringEnumMemberName("pending_review")] PendingReview,
    /// <summary>无法识别：多次拿不到证据或模型输出无效，需人工定类。</summary>
    [JsonStringEnumMemberName("unresolved")] Unresolved,
    /// <summary>已通过：规则已写入来源域名字典。</summary>
    [JsonStringEnumMemberName("approved")] Approved,
    /// <summary>已驳回：冷却期内不再入队。</summary>
    [JsonStringEnumMemberName("rejected")] Rejected,
    /// <summary>已被覆盖：其他规则（例如审核通过的上级域名）已让它有了类别。</summary>
    [JsonStringEnumMemberName("superseded")] Superseded
}

/// <summary>一个未分类引用域名的识别候选。</summary>
/// <param name="Domain">规范化主机域名（小写、去一个前导 www.）。</param>
/// <param name="Status">状态。</param>
/// <param name="CitationAnswers">最近一次每日运行统计的近 30 天引用该域名的不同回答数（全平台）。</param>
/// <param name="FirstSeenAt">首次入队时间。</param>
/// <param name="LastSeenAt">最近一次在每日运行中被统计到的时间。</param>
/// <param name="Attempts">本轮识别已尝试次数（重新识别时清零）。</param>
/// <param name="LastErrorCode">最近一次识别失败的错误码；成功后清空。</param>
/// <param name="ExistingRuleDomain">命中的字典行没有细分类别时为该行域名；审核通过只补类别，规则域名与子域覆盖不可改。</param>
/// <param name="Suggestion">模型建议；尚未识别成功时为空。</param>
/// <param name="Evidence">识别时使用的证据。</param>
/// <param name="Review">审核结果；未审核时为空。</param>
/// <param name="Version">乐观锁版本，写操作需原样带回。</param>
/// <param name="UpdatedAt">最近更新时间。</param>
public sealed record CitationDomainCandidateView(string Domain, CitationDomainCandidateStatus Status, int CitationAnswers,
    DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, int Attempts, string? LastErrorCode, string? ExistingRuleDomain,
    CitationDomainSuggestionView? Suggestion, CitationDomainEvidenceView Evidence, CitationDomainReviewView? Review,
    int Version, DateTimeOffset UpdatedAt);

/// <summary>模型给出的分类建议。</summary>
/// <param name="RuleDomain">建议写入字典的规则域名（候选域名本身或其上级域名）。</param>
/// <param name="IncludeSubdomains">规则是否覆盖全部子域。</param>
/// <param name="SiteType">站点粗类（由类别推导，推荐渠道只取媒体平台）。</param>
/// <param name="WebsiteCategory">建议类别。</param>
/// <param name="Confidence">模型置信度，0–1。</param>
/// <param name="Reason">模型给出的中文理由（最多 200 字）。</param>
/// <param name="Model">实际调用的模型。</param>
/// <param name="ClassifiedAt">识别时间。</param>
public sealed record CitationDomainSuggestionView(string RuleDomain, bool IncludeSubdomains, CitationDomainSiteType SiteType,
    CitationWebsiteCategory WebsiteCategory, double Confidence, string? Reason, string? Model, DateTimeOffset ClassifiedAt);

/// <summary>识别证据。</summary>
/// <param name="PageTitle">首页标题；读取失败时为空。</param>
/// <param name="PageExcerpt">首页正文摘要（最多 600 字）；读取失败时为空。</param>
/// <param name="FetchErrorCode">首页读取失败的错误码；成功或尚未读取时为空。</param>
/// <param name="CitedTitles">AI 回答引用该域名的文章标题（最多 5 条）。</param>
public sealed record CitationDomainEvidenceView(string? PageTitle, string? PageExcerpt, string? FetchErrorCode,
    IReadOnlyList<string> CitedTitles);

/// <summary>审核结果。</summary>
/// <param name="ReviewedAt">审核时间；被其他规则覆盖时为覆盖发生的时间。</param>
/// <param name="ReviewerUserId">审核人；被覆盖时为空。</param>
/// <param name="ReviewerName">审核人显示名；用户已删除或被覆盖时为空。</param>
/// <param name="Note">驳回原因。</param>
/// <param name="RuleDomain">通过时实际写入的规则域名。</param>
/// <param name="WebsiteCategory">通过时实际写入的类别。</param>
/// <param name="SupersededBy">被覆盖时命中的规则（字典域名或规则标识）。</param>
public sealed record CitationDomainReviewView(DateTimeOffset ReviewedAt, Guid? ReviewerUserId, string? ReviewerName, string? Note,
    string? RuleDomain, CitationWebsiteCategory? WebsiteCategory, string? SupersededBy);

/// <summary>候选列表概览：各状态数量与最近一次每日运行。</summary>
/// <param name="Counts">每个状态的数量（六个状态都返回，没有时为 0）。</param>
/// <param name="LastRun">最近一次每日运行；从未运行时为空。</param>
public sealed record CitationDomainCandidateOverview(IReadOnlyList<CitationDomainCandidateStatusCount> Counts,
    CitationDomainClassifierRunView? LastRun);

/// <summary>一个状态的候选数量。</summary>
/// <param name="Status">状态。</param>
/// <param name="Count">数量。</param>
public sealed record CitationDomainCandidateStatusCount(CitationDomainCandidateStatus Status, int Count);

/// <summary>一次每日识别运行。</summary>
/// <param name="RunDate">运行所属的本地日期（Worker 配置时区）。</param>
/// <param name="Status">running、completed 或 failed。</param>
/// <param name="StartedAt">开始时间。</param>
/// <param name="FinishedAt">结束时间；运行中为空。</param>
/// <param name="ProviderConfigured">开始时通用模型是否已配置；未配置时只发现、不识别。</param>
/// <param name="Discovered">本次统计到的未分类且达到阈值的域名数。</param>
/// <param name="NewlyQueued">本次新入队（含冷却期满重新入队）的域名数。</param>
/// <param name="Superseded">本次标记为已被覆盖的候选数。</param>
/// <param name="Classified">本次识别成功、进入待审核的数量。</param>
/// <param name="Failed">本次识别失败（将重试）的数量。</param>
/// <param name="Unresolved">本次转为无法识别的数量。</param>
/// <param name="ErrorCode">运行失败或提前结束的错误码。</param>
public sealed record CitationDomainClassifierRunView(DateOnly RunDate, string Status, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, bool ProviderConfigured, int Discovered, int NewlyQueued, int Superseded, int Classified,
    int Failed, int Unresolved, string? ErrorCode);

/// <summary>审核通过一个候选。除 expectedVersion 外都可省略，省略时采用模型建议。</summary>
/// <param name="ExpectedVersion">候选当前版本（必填）。</param>
/// <param name="RuleDomain">写入字典的规则域名：候选域名本身或其上级域名；命中无类别字典行的候选不可修改。</param>
/// <param name="IncludeSubdomains">规则是否覆盖全部子域；规则域名是上级域名时必须为 true。</param>
/// <param name="WebsiteCategory">类别（11 个具体值之一）。没有模型建议时必填。</param>
/// <param name="SiteType">站点粗类；省略时按类别推导。brand_site 只能配 corporate，ecommerce_b2b 只能配 ecommerce。</param>
public sealed record ApproveCitationDomainCandidateRequest(int? ExpectedVersion, string? RuleDomain = null,
    bool? IncludeSubdomains = null, CitationWebsiteCategory? WebsiteCategory = null, CitationDomainSiteType? SiteType = null);

/// <summary>批量通过：直接采用模型建议，任一条不满足条件整批失败。</summary>
/// <param name="Items">候选域名与版本，1–100 条，不可重复。</param>
public sealed record BatchApproveCitationDomainCandidatesRequest(IReadOnlyList<CitationDomainCandidateVersionRef>? Items);

/// <summary>候选域名与其当前版本。</summary>
/// <param name="Domain">候选域名。</param>
/// <param name="ExpectedVersion">候选当前版本。</param>
public sealed record CitationDomainCandidateVersionRef(string? Domain, int? ExpectedVersion);

/// <summary>批量通过的结果。</summary>
/// <param name="Items">通过后的候选，顺序与请求一致。</param>
public sealed record CitationDomainCandidateBatchResult(IReadOnlyList<CitationDomainCandidateView> Items);

/// <summary>驳回一个候选。</summary>
/// <param name="ExpectedVersion">候选当前版本（必填）。</param>
/// <param name="Reason">驳回原因，可选，最多 500 字。</param>
public sealed record RejectCitationDomainCandidateRequest(int? ExpectedVersion, string? Reason = null);

/// <summary>把一个候选退回待识别（清零尝试次数），下一次每日运行重新识别。</summary>
/// <param name="ExpectedVersion">候选当前版本（必填）。</param>
public sealed record RequeueCitationDomainCandidateRequest(int? ExpectedVersion);

/// <summary>审核写入的最终规则。</summary>
/// <param name="RuleDomain">规则域名。</param>
/// <param name="IncludeSubdomains">是否覆盖子域。</param>
/// <param name="SiteType">站点粗类。</param>
/// <param name="WebsiteCategory">类别。</param>
/// <param name="UpdatesExistingRule">true 时只给已有的无类别字典行补类别。</param>
public sealed record CitationDomainApprovedRule(string RuleDomain, bool IncludeSubdomains, CitationDomainSiteType SiteType,
    CitationWebsiteCategory WebsiteCategory, bool UpdatesExistingRule);

/// <summary>模型的原始分类输出（未校验）。</summary>
/// <param name="Category">类别字符串。</param>
/// <param name="RuleDomain">建议规则域名。</param>
/// <param name="IncludeSubdomains">是否覆盖子域。</param>
/// <param name="Confidence">置信度。</param>
/// <param name="Reason">理由。</param>
public sealed record CitationDomainClassifierOutput(string? Category, string? RuleDomain, bool? IncludeSubdomains,
    double? Confidence, string? Reason);

/// <summary>校验后的分类建议。</summary>
/// <param name="RuleDomain">规则域名。</param>
/// <param name="IncludeSubdomains">是否覆盖子域。</param>
/// <param name="SiteType">站点粗类。</param>
/// <param name="WebsiteCategory">类别。</param>
/// <param name="Confidence">置信度，0–1，保留三位小数。</param>
/// <param name="Reason">理由（最多 200 字）。</param>
public sealed record CitationDomainSuggestion(string RuleDomain, bool IncludeSubdomains, CitationDomainSiteType SiteType,
    CitationWebsiteCategory WebsiteCategory, double Confidence, string? Reason);

/// <summary>未分类引用域名识别与审核的纯规则。</summary>
public static class CitationDomainCandidateRules
{
    /// <summary>经本流程审核写入字典的 <c>citation_domain_types.source</c>。</summary>
    public const string DictionarySource = "daily_review";

    /// <summary>批量通过的上限。</summary>
    public const int MaxBatch = 100;

    /// <summary>理由最大长度。</summary>
    public const int MaxReasonLength = 200;

    /// <summary>未迁移 078 时的错误码。</summary>
    public const string SchemaNotMigrated = "CITATION_DOMAIN_CANDIDATE_SCHEMA_NOT_MIGRATED";

    /// <summary>审核尚未结束（可识别、可审核）的状态。</summary>
    public static IReadOnlyList<CitationDomainCandidateStatus> OpenStatuses { get; } =
        [CitationDomainCandidateStatus.Queued, CitationDomainCandidateStatus.PendingReview, CitationDomainCandidateStatus.Unresolved];

    // 两段式公共后缀：规则域名不能是它们本身（否则会覆盖整个后缀下的所有网站）。单段顶级域由「至少两段」排除。
    private static readonly HashSet<string> PublicSuffixes = new(StringComparer.Ordinal)
    {
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "ac.cn", "mil.cn",
        "com.hk", "org.hk", "edu.hk", "gov.hk", "com.tw", "org.tw", "edu.tw", "gov.tw", "com.mo",
        "co.jp", "ne.jp", "or.jp", "ac.jp", "go.jp", "co.kr", "or.kr", "ac.kr", "go.kr",
        "co.uk", "org.uk", "ac.uk", "gov.uk", "com.au", "net.au", "org.au", "edu.au", "gov.au",
        "com.sg", "edu.sg", "gov.sg", "com.my", "co.in", "co.id", "co.th", "com.vn", "com.br", "com.mx",
        "co.nz", "co.za", "com.tr", "com.ru", "github.io", "blogspot.com"
    };

    private static readonly SubjectConfiguration GlobalScope = new(Guid.Empty, 0, [], [], false);

    /// <summary>
    /// 与引用域名汇总同一套规则判断主机在全局范围内是否未分类（不看只对单个品牌成立的冻结品牌主域）。
    /// 未分类且命中的字典行没有有效类别时，同时返回该字典行。
    /// </summary>
    /// <param name="host">规范化主机。</param>
    /// <param name="index">含细类的字典索引。</param>
    public static (bool Unclassified, CitationDomainTypeRule? UncategorizedRule) Inspect(string host, CitationDomainTypeIndex index)
    {
        var (category, _) = CitationDomainRules.Category(host, GlobalScope, index);
        if (category != CitationWebsiteCategory.Unclassified) return (false, null);
        return (true, index.Match(host) is { EffectiveWebsiteCategory: null } rule ? rule : null);
    }

    /// <summary>类别对应的默认站点粗类。</summary>
    /// <param name="category">具体类别。</param>
    public static CitationDomainSiteType DefaultSiteType(CitationWebsiteCategory category) => category switch
    {
        CitationWebsiteCategory.Corporate => CitationDomainSiteType.BrandSite,
        CitationWebsiteCategory.Ecommerce => CitationDomainSiteType.EcommerceB2b,
        CitationWebsiteCategory.NewsMedia or CitationWebsiteCategory.CommunityForum or CitationWebsiteCategory.Reference
            or CitationWebsiteCategory.BlogPersonal or CitationWebsiteCategory.Video or CitationWebsiteCategory.SocialMedia
            => CitationDomainSiteType.MediaPlatform,
        _ => CitationDomainSiteType.Other
    };

    /// <summary>站点粗类与类别是否可以组合：品牌官网只能是企业官网，电商B2B 只能是电商平台。</summary>
    /// <param name="siteType">站点粗类。</param>
    /// <param name="category">类别。</param>
    public static bool IsCompatible(CitationDomainSiteType siteType, CitationWebsiteCategory category) => siteType switch
    {
        CitationDomainSiteType.BrandSite => category == CitationWebsiteCategory.Corporate,
        CitationDomainSiteType.EcommerceB2b => category == CitationWebsiteCategory.Ecommerce,
        _ => category != CitationWebsiteCategory.Unclassified
    };

    /// <summary>
    /// 校验规则域名能否覆盖候选主机：必须是合法主机、至少两段且不是公共后缀；等于候选主机，
    /// 或是其上级域名且覆盖子域。不合法时返回中文原因，否则返回空。
    /// </summary>
    /// <param name="host">候选主机。</param>
    /// <param name="ruleDomain">规范化后的规则域名。</param>
    /// <param name="includeSubdomains">是否覆盖子域。</param>
    public static string? RuleProblem(string host, string ruleDomain, bool includeSubdomains)
    {
        if (CitationDomainRules.CanonicalHost(ruleDomain, alreadyCanonical: true) != ruleDomain
            || Uri.CheckHostName(ruleDomain) != UriHostNameType.Dns)
            return "规则域名不是有效的主机域名。";
        if (!ruleDomain.Contains('.') || PublicSuffixes.Contains(ruleDomain))
            return "规则域名不能是顶级域或公共后缀。";
        if (ruleDomain == host) return null;
        if (!host.EndsWith('.' + ruleDomain, StringComparison.Ordinal)) return "规则域名必须是该域名本身或它的上级域名。";
        return includeSubdomains ? null : "规则域名是上级域名时必须覆盖子域。";
    }

    /// <summary>
    /// 把模型输出校验为建议：类别必须是 11 个具体值之一、置信度必须在 0–1 之间，否则返回空（按输出无效处理）。
    /// 命中无类别字典行时规则固定为那一行；否则规则域名不合法、或字典里已有同名规则时退回候选主机的精确规则（覆盖子域）。
    /// </summary>
    /// <param name="host">候选主机。</param>
    /// <param name="output">模型输出。</param>
    /// <param name="index">含细类的字典索引。</param>
    /// <param name="uncategorizedRule">候选命中的无类别字典行。</param>
    public static CitationDomainSuggestion? Evaluate(string host, CitationDomainClassifierOutput output, CitationDomainTypeIndex index,
        CitationDomainTypeRule? uncategorizedRule)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!AppContractNames.TryParse<CitationWebsiteCategory>(output.Category, out var category)
            || category == CitationWebsiteCategory.Unclassified) return null;
        if (output.Confidence is not { } confidence || double.IsNaN(confidence) || confidence is < 0 or > 1) return null;
        var reason = CleanReason(output.Reason);
        confidence = Math.Round(confidence, 3, MidpointRounding.AwayFromZero);
        if (uncategorizedRule is not null)
        {
            var siteType = IsCompatible(uncategorizedRule.SiteType, category) ? uncategorizedRule.SiteType : DefaultSiteType(category);
            return new(CitationDomainTypeIndex.Normalize(uncategorizedRule.Domain), uncategorizedRule.IncludeSubdomains,
                siteType, category, confidence, reason);
        }
        var include = output.IncludeSubdomains ?? true;
        var proposed = CitationDomainRules.CanonicalHost(output.RuleDomain);
        var ruleDomain = proposed is not null && RuleProblem(host, proposed, include) is null && index.Exact(proposed) is null
            ? proposed : host;
        if (ruleDomain == host && proposed != host) include = true;
        return new(ruleDomain, include, DefaultSiteType(category), category, confidence, reason);
    }

    private static string? CleanReason(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length <= MaxReasonLength) return cleaned.Length == 0 ? null : cleaned;
        var cut = char.IsHighSurrogate(cleaned[MaxReasonLength - 1]) ? MaxReasonLength - 1 : MaxReasonLength;
        return cleaned[..cut];
    }
}
