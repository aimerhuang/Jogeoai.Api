namespace Jogeoai.Infrastructure;

// Public brand rankings (Trellis 12-12-public-geo-brand-ranking, design §5). Target type public_ranking; the target id is the ranking
// id for configuration writes and the edition id for edition actions. Brand names, aliases, exclusions, categories and question
// texts are operator-entered public-facing content, not secrets; lists are capped so that one summary stays far below 16KB.

/// <summary>public_ranking.status.set 的 before / after：榜单状态。</summary>
internal sealed record PublicRankingStatusAuditSummary(string Status);

/// <summary>public_ranking.brand.create 的 after，以及 public_ranking.brand.update 的 before / after：品牌的显示名、别名与状态。</summary>
internal sealed record PublicRankingBrandAuditSummary(Guid BrandId, string DisplayName, IReadOnlyList<string> Aliases, string Status);

/// <summary>public_ranking.exclusions.set 的 before：替换前的排除词数。</summary>
internal sealed record PublicRankingExclusionsBeforeAuditSummary(int Count);

/// <summary>
/// public_ranking.exclusions.set 的 after：替换后的排除词数，以及新增、删除的词（各最多列出前 10 个，另记总数）。
/// </summary>
internal sealed record PublicRankingExclusionsAfterAuditSummary(int Count, IReadOnlyList<string> Added, int AddedCount,
    IReadOnlyList<string> Removed, int RemovedCount)
{
    internal const int MaxListed = 10;
}

/// <summary>public_ranking.question.create 的 after，以及 public_ranking.question.update 的 before / after。</summary>
internal sealed record PublicRankingQuestionAuditSummary(Guid QuestionId, Guid PromptId, string Content, string Category, bool IsExample,
    string Status);

/// <summary>public_ranking.edition.* 的 before / after：这一期的状态、统计周与采集次数。</summary>
internal sealed record PublicRankingEditionAuditSummary(string Status, DateOnly WeekStart, int CollectAttempt);

/// <summary>public_ranking.edition.recompute 的 before / after：计算时间与「全部」范围的合格回答数。</summary>
internal sealed record PublicRankingRecomputeAuditSummary(string Status, DateTimeOffset? ComputedAt, long? EligibleAnswers);
