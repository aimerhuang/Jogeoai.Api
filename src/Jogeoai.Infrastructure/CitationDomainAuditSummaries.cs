namespace Jogeoai.Infrastructure;

// Citation domain candidates (Trellis 12-12-citation-domain-daily-classify, migration 078). Target type citation_domain; the target id
// is the candidate host. Summaries hold only rule fields, category codes and counts; page evidence and model output stay out of the audit.

/// <summary>审核通过的审计摘要（白名单字段）。</summary>
/// <param name="RuleDomain">规则域名。</param>
/// <param name="IncludeSubdomains">是否覆盖子域。</param>
/// <param name="SiteType">站点粗类存储值。</param>
/// <param name="WebsiteCategory">类别存储值。</param>
/// <param name="UpdatedExistingRule">是否只补了已有字典行的类别。</param>
/// <param name="SuggestedCategory">模型建议的类别存储值；没有建议时为空。</param>
/// <param name="Confidence">模型置信度。</param>
/// <param name="SupersededCount">同时被标记为已被覆盖的其他候选数。</param>
internal sealed record CitationDomainApproveAuditSummary(string RuleDomain, bool IncludeSubdomains, string SiteType,
    string WebsiteCategory, bool UpdatedExistingRule, string? SuggestedCategory, double? Confidence, int SupersededCount);

/// <summary>驳回 / 退回待识别的审计摘要。</summary>
/// <param name="FromStatus">操作前状态。</param>
/// <param name="ToStatus">操作后状态。</param>
/// <param name="SuggestedCategory">操作前的建议类别存储值。</param>
internal sealed record CitationDomainStatusAuditSummary(string FromStatus, string ToStatus, string? SuggestedCategory);
