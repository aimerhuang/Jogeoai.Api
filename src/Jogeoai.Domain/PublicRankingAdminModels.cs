namespace Jogeoai.Domain;

/// <summary>后台榜单列表的一项。</summary>
/// <param name="Id">榜单标识。</param>
/// <param name="Slug">公开地址段。</param>
/// <param name="Name">公开显示的榜单名称。</param>
/// <param name="Industry">公开显示的行业名。</param>
/// <param name="Status">榜单状态，取值见 <see cref="PublicRankingStatuses"/>。</param>
/// <param name="RowVersion">榜单的乐观并发版本。</param>
/// <param name="ActiveBrandCount">参与排名的品牌数。</param>
/// <param name="ActiveQuestionCount">启用的问题数。</param>
/// <param name="LatestWeekStart">最近一期的统计周；还没有任何一期时为空。</param>
/// <param name="LatestStatus">最近一期的状态；还没有任何一期时为空。</param>
/// <param name="NextCollectAt">下一次自动采集的时间（UTC）；榜单未启用时为空。</param>
public sealed record PublicRankingListItem(Guid Id, string Slug, string Name, string Industry, string Status, int RowVersion,
    int ActiveBrandCount, int ActiveQuestionCount, DateOnly? LatestWeekStart, string? LatestStatus, DateTimeOffset? NextCollectAt);

/// <summary>后台看到的一个品牌：显示名、别名与状态。</summary>
/// <param name="Id">品牌标识。</param>
/// <param name="DisplayName">公开显示的文字名。</param>
/// <param name="Aliases">别名（录入时的写法，按录入顺序）。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingBrandStatuses"/>。</param>
/// <param name="RowVersion">品牌的乐观并发版本；修改品牌时回传。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近修改时间（UTC）。</param>
public sealed record PublicRankingBrandView(Guid Id, string DisplayName, IReadOnlyList<string> Aliases, string Status, int RowVersion,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>一张榜单的完整配置：定义、品牌与别名、排除词、问题集、下一次采集时间。</summary>
/// <param name="Ranking">榜单定义；其中的版本用于启用 / 暂停、新增品牌、替换排除词与新增问题。</param>
/// <param name="Brands">全部品牌（含已移出的），按创建顺序。</param>
/// <param name="Exclusions">排除词（录入时的写法，按录入顺序）。</param>
/// <param name="Questions">全部问题（含已停用的），按创建顺序；问题文本来自当前指向的提问。</param>
/// <param name="NextCollectAt">下一次自动采集的时间（UTC）；榜单未启用时为空。</param>
public sealed record PublicRankingConfiguration(PublicRanking Ranking, IReadOnlyList<PublicRankingBrandView> Brands,
    IReadOnlyList<string> Exclusions, IReadOnlyList<PublicRankingQuestion> Questions, DateTimeOffset? NextCollectAt);

/// <summary>各期列表的一项（不含结果快照正文）。</summary>
/// <param name="Id">期标识。</param>
/// <param name="WeekStart">统计周的周一。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingEditionStatuses"/>。</param>
/// <param name="CollectAttempt">采集次数。</param>
/// <param name="PlannedChecks">计划回答数；还没建出采集轮次时为空。</param>
/// <param name="EligibleAnswers">「全部」范围的合格回答数；还没计算时为空。</param>
/// <param name="AllInsufficient">「全部」范围是否样本不足；还没计算时为空。</param>
/// <param name="FailureCode">建不了采集时的错误码。</param>
/// <param name="FailureMessage">建不了采集时的原因。</param>
/// <param name="CollectStartedAt">采集开始时间（UTC）。</param>
/// <param name="ComputedAt">最近一次计算时间（UTC）。</param>
/// <param name="PublishedAt">发布时间（UTC）。</param>
/// <param name="WithdrawnAt">下线时间（UTC）。</param>
/// <param name="RowVersion">这一期的乐观并发版本。</param>
public sealed record PublicRankingEditionListItem(Guid Id, DateOnly WeekStart, string Status, int CollectAttempt, int? PlannedChecks,
    long? EligibleAnswers, bool? AllInsufficient, string? FailureCode, string? FailureMessage, DateTimeOffset? CollectStartedAt,
    DateTimeOffset? ComputedAt, DateTimeOffset? PublishedAt, DateTimeOffset? WithdrawnAt, int RowVersion);

/// <summary>新增品牌。</summary>
/// <param name="DisplayName">公开显示的文字名，1–60 个字符。</param>
/// <param name="Aliases">别名，每个 1–100 个字符，最多 <see cref="PublicRankingAdminLimits.MaxAliasesPerBrand"/> 个；为空表示没有别名。</param>
public sealed record PublicRankingBrandCreate(string DisplayName, IReadOnlyList<string>? Aliases);

/// <summary>修改品牌；为空的字段保持不变。</summary>
/// <param name="DisplayName">新的显示名。</param>
/// <param name="Aliases">新的完整别名清单（整体替换）。</param>
/// <param name="Status">新的状态：<c>removed</c> 移出，<c>active</c> 恢复。</param>
public sealed record PublicRankingBrandUpdate(string? DisplayName = null, IReadOnlyList<string>? Aliases = null, string? Status = null);

/// <summary>新增问题。</summary>
/// <param name="Content">问题文本，1–500 个字符，单行。</param>
/// <param name="Category">分类名，1–32 个字符。</param>
/// <param name="IsExample">是否作为公开示例（每张榜单最多 6 个）。</param>
public sealed record PublicRankingQuestionCreate(string Content, string Category, bool IsExample = false);

/// <summary>修改问题；为空的字段保持不变。</summary>
/// <param name="Content">新的问题文本：停用旧的提问并新建一条，之后各期使用新文本。</param>
/// <param name="Category">新的分类名。</param>
/// <param name="IsExample">是否作为公开示例。</param>
/// <param name="Status">新的状态：<c>disabled</c> 停用，<c>active</c> 恢复。</param>
public sealed record PublicRankingQuestionUpdate(string? Content = null, string? Category = null, bool? IsExample = null, string? Status = null);

/// <summary>一处命中片段（后台抽查用）：用结果快照里冻结的词对这一期的回答现算。</summary>
/// <param name="CheckId">回答所在的检测。</param>
/// <param name="Platform">平台地址段。</param>
/// <param name="Question">问题文本（采集时的快照）。</param>
/// <param name="MatchedText">命中的原文。</param>
/// <param name="Snippet">命中处前后各 40 个字符的原文片段。</param>
/// <param name="OffsetStart">命中在回答原文里的起始下标（UTF-16）。</param>
public sealed record PublicRankingMentionSnippet(Guid CheckId, string Platform, string Question, string MatchedText, string Snippet,
    int OffsetStart);

/// <summary>命中片段的一页。</summary>
/// <param name="Items">本页片段，按平台顺序、问题、出现位置排列。</param>
/// <param name="Total">命中总数。</param>
/// <param name="Offset">本页起始位置。</param>
/// <param name="Limit">每页数量。</param>
public sealed record PublicRankingMentionPage(IReadOnlyList<PublicRankingMentionSnippet> Items, int Total, int Offset, int Limit);

/// <summary>榜单后台写操作的数量上限（阶段 2 实现时确定，保证审计摘要不超过 16KB）。</summary>
public static class PublicRankingAdminLimits
{
    /// <summary>每个品牌最多的别名数。</summary>
    public const int MaxAliasesPerBrand = 20;

    /// <summary>每张榜单最多的排除词数。</summary>
    public const int MaxExclusions = 100;

    /// <summary>命中片段每页最多的条数。</summary>
    public const int MaxMentionPageSize = 100;

    /// <summary>每张榜单最多启用的问题数；与单轮采集最多 200 个提问（<c>CreateRunAsync</c>）一致。</summary>
    public const int MaxActiveQuestions = 200;

    /// <summary>
    /// 一期问题快照（<c>public_ranking_editions.questions_json</c>）的上限，按 MySQL 的 <c>JSON_STORAGE_SIZE</c> 计，
    /// 与迁移 076 的约束 <c>ck_public_ranking_editions_questions_size</c> 一致（1MB）。
    /// </summary>
    public const int MaxQuestionSnapshotBytes = 1048576;
}
