using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>榜单状态（<c>public_rankings.status</c>）。</summary>
public static class PublicRankingStatuses
{
    /// <summary>草稿：不采集、不公开。</summary>
    public const string Draft = "draft";

    /// <summary>启用：按周采集。</summary>
    public const string Active = "active";

    /// <summary>暂停：不再采集新一期，已发布的各期仍公开。</summary>
    public const string Paused = "paused";
}

/// <summary>榜单品牌状态（<c>public_ranking_brands.status</c>）。</summary>
public static class PublicRankingBrandStatuses
{
    /// <summary>参与之后各期的排名。</summary>
    public const string Active = "active";

    /// <summary>已移出：不参与之后各期，已发布的往期不变。</summary>
    public const string Removed = "removed";
}

/// <summary>榜单匹配词的类型（<c>public_ranking_terms.kind</c>）。</summary>
public static class PublicRankingTermKinds
{
    /// <summary>品牌的显示名。</summary>
    public const string Name = "name";

    /// <summary>品牌的别名。</summary>
    public const string Alias = "alias";

    /// <summary>排除词：包含品牌名但不是在说该品牌的词，不属于任何品牌。</summary>
    public const string Exclusion = "exclusion";
}

/// <summary>榜单问题状态（<c>public_ranking_questions.status</c>）。</summary>
public static class PublicRankingQuestionStatuses
{
    /// <summary>参与之后各期的采集。</summary>
    public const string Active = "active";

    /// <summary>已停用。</summary>
    public const string Disabled = "disabled";
}

/// <summary>榜单一期的状态（<c>public_ranking_editions.status</c>）。</summary>
public static class PublicRankingEditionStatuses
{
    /// <summary>采集中（含等待计算）。</summary>
    public const string Collecting = "collecting";

    /// <summary>已计算，待发布。</summary>
    public const string Ready = "ready";

    /// <summary>已发布，公开可见。</summary>
    public const string Published = "published";

    /// <summary>已下线：全部公开地址返回 404，可以重新计算或重新发布。</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>采集失败：建不了采集轮次，可以重新发起。</summary>
    public const string Failed = "failed";

    /// <summary>已放弃。</summary>
    public const string Discarded = "discarded";
}

/// <summary>一张公开榜单的定义。</summary>
/// <param name="Id">榜单标识。</param>
/// <param name="Slug">公开地址段，如 smartphone。</param>
/// <param name="Name">公开显示的榜单名称。</param>
/// <param name="Industry">公开显示的行业名。</param>
/// <param name="Summary">公开显示的简介。</param>
/// <param name="SiteId">榜单租户里用于采集的品牌行。</param>
/// <param name="Providers">参与采集的 Provider 标识清单。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingStatuses"/>。</param>
/// <param name="RowVersion">乐观并发版本。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近修改时间（UTC）。</param>
public sealed record PublicRanking(Guid Id, string Slug, string Name, string Industry, string Summary, Guid SiteId,
    IReadOnlyList<string> Providers, string Status, int RowVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>榜单上的一个品牌。</summary>
/// <param name="Id">品牌标识。</param>
/// <param name="RankingId">所属榜单。</param>
/// <param name="DisplayName">公开显示的文字名。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingBrandStatuses"/>。</param>
/// <param name="RowVersion">乐观并发版本。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近修改时间（UTC）。</param>
public sealed record PublicRankingBrand(Guid Id, Guid RankingId, string DisplayName, string Status, int RowVersion,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>榜单的一个匹配词：品牌的显示名或别名，或者一个排除词。</summary>
/// <param name="Id">词标识。</param>
/// <param name="RankingId">所属榜单。</param>
/// <param name="BrandId">所属品牌；排除词为空。</param>
/// <param name="Kind">类型，取值见 <see cref="PublicRankingTermKinds"/>。</param>
/// <param name="DisplayValue">录入时的写法（去首尾空白）。</param>
/// <param name="NormalizedKey">规范化后的匹配词，见 <see cref="PublicRankingRules.NormalizeKey"/>；同一张榜单内唯一。</param>
public sealed record PublicRankingTerm(Guid Id, Guid RankingId, Guid? BrandId, string Kind, string DisplayValue, string NormalizedKey);

/// <summary>榜单问题集里的一个问题。</summary>
/// <param name="Id">问题标识。</param>
/// <param name="RankingId">所属榜单。</param>
/// <param name="PromptId">榜单租户里对应的提问。</param>
/// <param name="Content">问题文本（来自提问）。不公开，只有标记为示例的才出现在公开页面。</param>
/// <param name="Category">分类名（公开）。</param>
/// <param name="IsExample">是否作为公开示例。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingQuestionStatuses"/>。</param>
/// <param name="RowVersion">乐观并发版本。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近修改时间（UTC）。</param>
public sealed record PublicRankingQuestion(Guid Id, Guid RankingId, Guid PromptId, string Content, string Category, bool IsExample,
    string Status, int RowVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>榜单的一期：一次采集加一次计算的结果，用采集周的周一标识。</summary>
/// <param name="Id">期标识。</param>
/// <param name="RankingId">所属榜单。</param>
/// <param name="WeekStart">采集周的周一（按配置时区）。</param>
/// <param name="Status">状态，取值见 <see cref="PublicRankingEditionStatuses"/>。</param>
/// <param name="CollectAttempt">采集次数，重新采集时加 1。</param>
/// <param name="RunId">本期当前的采集轮次；还没建出来时为空。</param>
/// <param name="PlannedChecks">计划回答数；还没建出采集轮次时为空。</param>
/// <param name="FailureCode">建不了采集时的错误码。</param>
/// <param name="FailureMessage">建不了采集时的原因。</param>
/// <param name="CollectStartedAt">采集开始时间（UTC）。</param>
/// <param name="ComputedAt">最近一次计算时间（UTC）。</param>
/// <param name="CalcVersion">指标口径版本。</param>
/// <param name="MentionVersion">提及识别版本。</param>
/// <param name="Result">结果快照；还没计算时为空。</param>
/// <param name="Quality">质量提示；还没计算时为空。</param>
/// <param name="PublishedAt">发布时间（UTC）。</param>
/// <param name="PublishedBy">发布人。</param>
/// <param name="WithdrawnAt">下线时间（UTC）。</param>
/// <param name="WithdrawnBy">下线人。</param>
/// <param name="WithdrawReason">下线原因。</param>
/// <param name="RowVersion">乐观并发版本。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近修改时间（UTC）。</param>
public sealed record PublicRankingEdition(Guid Id, Guid RankingId, DateOnly WeekStart, string Status, int CollectAttempt, Guid? RunId,
    int? PlannedChecks, string? FailureCode, string? FailureMessage, DateTimeOffset? CollectStartedAt, DateTimeOffset? ComputedAt,
    string? CalcVersion, string? MentionVersion, PublicRankingResult? Result, PublicRankingQuality? Quality,
    DateTimeOffset? PublishedAt, Guid? PublishedBy, DateTimeOffset? WithdrawnAt, Guid? WithdrawnBy, string? WithdrawReason,
    int RowVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>以分子、分母保存的比率，显示时再计算，避免四舍五入后再比较。</summary>
/// <param name="Numerator">分子。</param>
/// <param name="Denominator">分母。</param>
public sealed record PublicRankingRatio(long Numerator, long Denominator)
{
    /// <summary>比率的值；分母为 0 时为空。</summary>
    [JsonIgnore]
    public double? Value => Denominator == 0 ? null : (double)Numerator / Denominator;
}

/// <summary>以总和、个数保存的平均值。</summary>
/// <param name="Sum">各条回答里的名次之和。</param>
/// <param name="Count">参与平均的回答数（提到该品牌的合格回答数）。</param>
public sealed record PublicRankingAverage(long Sum, long Count)
{
    /// <summary>平均值；个数为 0 时为空（公开页面显示「—」）。</summary>
    [JsonIgnore]
    public double? Value => Count == 0 ? null : (double)Sum / Count;
}

/// <summary>排名表的一行。</summary>
/// <param name="BrandId">品牌标识。</param>
/// <param name="Rank">排名；并列时相同，下一名顺延。</param>
/// <param name="Mentions">提及次数：提到该品牌的合格回答数，一条回答里提到多次只算 1。</param>
/// <param name="MentionRate">提及率：提及次数 ÷ 合格回答数。</param>
/// <param name="AverageRank">平均提及排名；提及次数为 0 时没有值。</param>
public sealed record PublicRankingRow(Guid BrandId, int Rank, long Mentions, PublicRankingRatio MentionRate, PublicRankingAverage AverageRank);

/// <summary>一个平台范围的榜单。</summary>
/// <param name="Platform">平台地址段（<see cref="PublicRankingPlatform.Slug"/>）；为空表示「全部」范围，即各平台的合格回答合并计算。</param>
/// <param name="EligibleAnswers">该范围的合格回答数（采集成功且有回答正文）。</param>
/// <param name="Insufficient">合格回答数是否低于样本量门槛。</param>
/// <param name="Rows">按排名排列的各品牌。</param>
public sealed record PublicRankingScope(string? Platform, long EligibleAnswers, bool Insufficient, IReadOnlyList<PublicRankingRow> Rows);

/// <summary>问题集里一个分类的问题数。</summary>
/// <param name="Name">分类名。</param>
/// <param name="QuestionCount">该分类的问题数。</param>
public sealed record PublicRankingCategoryCount(string Name, int QuestionCount);

/// <summary>结果快照里冻结的一个品牌：显示名和当时参与匹配的词。</summary>
/// <param name="Id">品牌标识。</param>
/// <param name="DisplayName">公开显示的文字名。</param>
/// <param name="Terms">当时参与匹配的词（规范化后的显示名与别名）。只供后台抽查命中片段，不出现在公开页面。</param>
public sealed record PublicRankingResultBrand(Guid Id, string DisplayName, IReadOnlyList<string> Terms);

/// <summary>
/// 一期的结果快照（<c>public_ranking_editions.result_json</c>）。写入后整体不可变；公开页面只读
/// <see cref="Scopes"/>、<see cref="Categories"/>、<see cref="Examples"/>、<see cref="QuestionCount"/>、时间和品牌显示名。
/// </summary>
/// <param name="CalcVersion">指标口径版本。</param>
/// <param name="MentionVersion">提及识别版本。</param>
/// <param name="WeekStart">采集周的周一。</param>
/// <param name="CollectedFrom">最早一条合格回答的采集时间（UTC）；没有合格回答时为空。</param>
/// <param name="CollectedTo">最晚一条合格回答的采集时间（UTC）；没有合格回答时为空。</param>
/// <param name="QuestionCount">本期实际使用的问题数。</param>
/// <param name="Categories">各分类的问题数。</param>
/// <param name="Examples">公开的示例问题。</param>
/// <param name="Brands">当时参与排名的品牌及其匹配词。</param>
/// <param name="Exclusions">当时的排除词（规范化后）。不出现在公开页面。</param>
/// <param name="Scopes">「全部」范围和各平台范围的榜单。</param>
public sealed record PublicRankingResult(string CalcVersion, string MentionVersion, DateOnly WeekStart, DateTimeOffset? CollectedFrom,
    DateTimeOffset? CollectedTo, int QuestionCount, IReadOnlyList<PublicRankingCategoryCount> Categories, IReadOnlyList<string> Examples,
    IReadOnlyList<PublicRankingResultBrand> Brands, IReadOnlyList<string> Exclusions, IReadOnlyList<PublicRankingScope> Scopes);

/// <summary>一种采集错误码的失败数。</summary>
/// <param name="Code">错误码；没有记录错误码时为空。</param>
/// <param name="Count">失败的回答数。</param>
public sealed record PublicRankingErrorCount(string? Code, int Count);

/// <summary>相对上一期已发布结果名次变化较大的品牌。</summary>
/// <param name="BrandId">品牌标识。</param>
/// <param name="PreviousRank">上一期已发布结果「全部」范围的排名。</param>
/// <param name="Rank">本期「全部」范围的排名。</param>
public sealed record PublicRankingRankShift(Guid BrandId, int PreviousRank, int Rank);

/// <summary>一期的质量提示（<c>public_ranking_editions.quality_json</c>），只在后台显示。</summary>
/// <param name="MissingPlatforms">本期没有任何回答的平台地址段（被渠道开关或模型显示开关剔除，或 Provider 未配置）。</param>
/// <param name="AllInsufficient">「全部」范围是否样本不足；为 true 时这一期不能发布。</param>
/// <param name="InsufficientPlatforms">样本不足的平台地址段。</param>
/// <param name="PlannedChecks">计划回答数。</param>
/// <param name="FailedChecks">没有成为合格回答的回答数（失败、取消或回答为空）。</param>
/// <param name="Errors">失败的错误码分布。</param>
/// <param name="RankShifts">相对上一期已发布结果名次变化超过 3 位的品牌。</param>
public sealed record PublicRankingQuality(IReadOnlyList<string> MissingPlatforms, bool AllInsufficient,
    IReadOnlyList<string> InsufficientPlatforms, int PlannedChecks, int FailedChecks, IReadOnlyList<PublicRankingErrorCount> Errors,
    IReadOnlyList<PublicRankingRankShift> RankShifts);

/// <summary>结果快照与质量提示的 JSON 读写：属性名为小驼峰，日期为 <c>yyyy-MM-dd</c>。</summary>
public static class PublicRankingJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>把结果快照写成 JSON。</summary>
    /// <param name="result">结果快照。</param>
    public static string Serialize(PublicRankingResult result) => JsonSerializer.Serialize(result, Options);

    /// <summary>把质量提示写成 JSON。</summary>
    /// <param name="quality">质量提示。</param>
    public static string Serialize(PublicRankingQuality quality) => JsonSerializer.Serialize(quality, Options);

    /// <summary>读取结果快照。</summary>
    /// <param name="json"><c>result_json</c> 的内容。</param>
    public static PublicRankingResult ReadResult(string json)
        => JsonSerializer.Deserialize<PublicRankingResult>(json, Options) ?? throw new JsonException("结果快照为空。");

    /// <summary>读取质量提示。</summary>
    /// <param name="json"><c>quality_json</c> 的内容。</param>
    public static PublicRankingQuality ReadQuality(string json)
        => JsonSerializer.Deserialize<PublicRankingQuality>(json, Options) ?? throw new JsonException("质量提示为空。");
}
