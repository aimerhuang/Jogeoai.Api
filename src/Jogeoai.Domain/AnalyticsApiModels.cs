namespace Jogeoai.Domain;

/// <summary>统一分析筛选；省略时采用站点时区及最近 30 个当地自然日。Devices 可选单一设备 desktop 或 android，省略时统计全部设备。</summary>
public sealed record AnalyticsFilterRequest(DateTimeOffset? From = null, DateTimeOffset? To = null,
    string? TimeZone = null, IReadOnlyList<string>? Providers = null, IReadOnlyList<string>? Engines = null,
    IReadOnlyList<string>? Countries = null, IReadOnlyList<string>? Locales = null,
    IReadOnlyList<string>? CaptureModes = null, IReadOnlyList<string>? EvidenceClasses = null,
    IReadOnlyList<Guid>? PromptIds = null, IReadOnlyList<Guid>? PromptVersionIds = null,
    IReadOnlyList<string>? Tags = null, string? TagMode = null, string? BrandedStatus = null,
    string? AggregationMode = null, IReadOnlyList<string>? ModelVersions = null,
    bool? ModelVersionUnavailable = null, IReadOnlyList<Guid>? SubjectIds = null,
    IReadOnlyList<string>? Statuses = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Devices = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? CollectionScope = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ParentSnapshotToken = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool PreviousWindow = false);

/// <summary>已规范化并冻结到快照的所有筛选条件。</summary>
/// <param name="From">时间窗口起点（含，UTC）。</param>
/// <param name="To">时间窗口终点（不含，UTC）。</param>
/// <param name="TimeZone">按日聚合使用的 IANA 时区。</param>
/// <param name="Providers">来源 Provider。</param>
/// <param name="Engines">模型（引擎）筛选；为空表示不限。</param>
/// <param name="Countries">国家筛选。</param>
/// <param name="Locales">语言筛选。</param>
/// <param name="CaptureModes">采集模式。</param>
/// <param name="EvidenceClasses">证据类别。</param>
/// <param name="PromptIds">提问筛选。</param>
/// <param name="PromptVersionIds">提问版本筛选。</param>
/// <param name="Tags">标签筛选。</param>
/// <param name="TagMode">标签匹配模式：any 或 all。</param>
/// <param name="BrandedStatus">品牌词分类筛选。</param>
/// <param name="AggregationMode">聚合模式：observed 或 latest_observation。</param>
/// <param name="ModelVersions">模型版本筛选。</param>
/// <param name="ModelVersionUnavailable">是否只看缺少模型版本的回答。</param>
/// <param name="SubjectIds">主体筛选。</param>
/// <param name="Statuses">采集状态筛选。</param>
/// <param name="ExcludedEngines">签发快照时已在全系统停用的模型（引擎代码，按序数排序），由服务端冻结、请求不能指定：所有指标类查询
/// （概览、可见性、声量、提问表现、搜索词、引用与引用域名、口碑、团队概览、MCP 等）不计这些模型的回答；回答记录列表与回答详情不受影响。
/// 没有停用的模型时为空且不出现在 JSON 中，快照形状与之前逐字节一致。</param>
/// <param name="ExcludedChannels">签发快照时已在全系统关闭的采集渠道代码（api、app、cloro_android、web，按序数排序），由服务端冻结、请求不能指定：所有指标类查询
/// 不计这些渠道的回答。api 对应国内官方接口，app 对应国内原生 App，cloro_android 对应 Cloro 安卓移动网页，web 对应国内网页端（web_collector）。回答记录仍可查看历史回答。
/// 没有关闭的渠道时为空且不出现在 JSON 中，快照形状与之前逐字节一致。</param>
/// <param name="Devices">设备筛选。省略时合并全部，android 只统计 Cloro 安卓，desktop 统计同口径其余回答。</param>
/// <param name="CollectionScope">全渠道报表口径。all、app、api 或 web；旧快照未设置。</param>
public sealed record AnalyticsFilter(DateTimeOffset From, DateTimeOffset To, string TimeZone,
    IReadOnlyList<string> Providers, IReadOnlyList<string> Engines, IReadOnlyList<string> Countries,
    IReadOnlyList<string> Locales, IReadOnlyList<string> CaptureModes, IReadOnlyList<string> EvidenceClasses,
    IReadOnlyList<Guid> PromptIds, IReadOnlyList<Guid> PromptVersionIds, IReadOnlyList<string> Tags,
    string TagMode, string? BrandedStatus, string AggregationMode,
    IReadOnlyList<string> ModelVersions, bool? ModelVersionUnavailable,
    IReadOnlyList<Guid> SubjectIds, IReadOnlyList<string> Statuses,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? ExcludedEngines = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? ExcludedChannels = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Devices = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? CollectionScope = null)
{
    /// <summary>新采集渠道统计契约的版本；旧快照省略。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CollectionScopeVersion => CollectionScope is null ? null : "collection-scope-v2";
}

/// <summary>快照冻结的筛选条件（对外）：同一平台的回答一律合并统计。</summary>
/// <param name="From">时间窗口起点（含，UTC）。</param>
/// <param name="To">时间窗口终点（不含，UTC）。</param>
/// <param name="TimeZone">按日聚合使用的 IANA 时区。</param>
/// <param name="Engines">平台筛选；为空表示不限。</param>
/// <param name="Countries">国家筛选。</param>
/// <param name="Locales">语言筛选。</param>
/// <param name="PromptIds">提问筛选。</param>
/// <param name="PromptVersionIds">提问版本筛选。</param>
/// <param name="Tags">标签筛选。</param>
/// <param name="TagMode">标签匹配模式：any 或 all。</param>
/// <param name="BrandedStatus">品牌词分类筛选。</param>
/// <param name="AggregationMode">聚合模式：observed 或 latest_observation。</param>
/// <param name="ModelVersions">模型版本筛选。</param>
/// <param name="ModelVersionUnavailable">是否只看缺少模型版本的回答。</param>
/// <param name="SubjectIds">主体筛选。</param>
/// <param name="Statuses">采集状态筛选。</param>
/// <param name="ExcludedEngines">指标不计入的平台；没有时不返回。</param>
public sealed record PublicAnalyticsFilter(DateTimeOffset From, DateTimeOffset To, string TimeZone,
    IReadOnlyList<string> Engines, IReadOnlyList<string> Countries, IReadOnlyList<string> Locales,
    IReadOnlyList<Guid> PromptIds, IReadOnlyList<Guid> PromptVersionIds, IReadOnlyList<string> Tags,
    string TagMode, string? BrandedStatus, string AggregationMode,
    IReadOnlyList<string> ModelVersions, bool? ModelVersionUnavailable,
    IReadOnlyList<Guid> SubjectIds, IReadOnlyList<string> Statuses,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? ExcludedEngines = null)
{
    /// <summary>由快照内部筛选生成；采集来源的各个维度只保存在快照里。</summary>
    /// <param name="filter">快照内部筛选。</param>
    public static PublicAnalyticsFilter Of(AnalyticsFilter filter) => new(filter.From, filter.To, filter.TimeZone, filter.Engines,
        filter.Countries, filter.Locales, filter.PromptIds, filter.PromptVersionIds, filter.Tags, filter.TagMode, filter.BrandedStatus,
        filter.AggregationMode, filter.ModelVersions, filter.ModelVersionUnavailable, filter.SubjectIds, filter.Statuses, filter.ExcludedEngines);
}

/// <summary>每个分析响应共享的版本、筛选、时效和质量水位。</summary>
public sealed record AnalyticsMeta(string SnapshotToken,
    [property: System.Text.Json.Serialization.JsonIgnore] AnalyticsFilter Filters, string MetricVersion,
    int AnalysisVersion, int SubjectConfigVersion, bool ConfigurationOutdated,
    DateTimeOffset AsOf, DateTimeOffset ExpiresAt, DateTimeOffset? LastCapturedAt,
    DateTimeOffset? DataUpdatedAt, long ArrivalWatermark, long AnalysisWatermark,
    long PendingAnalysisChecks, long FailedAnalysisChecks, long MissingCapturedAtChecks)
{
    /// <summary>快照冻结的筛选条件。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("filters")]
    [System.ComponentModel.DataAnnotations.Required]
    public PublicAnalyticsFilter PublicFilters { get => PublicAnalyticsFilter.Of(Filters); init => _ = value; }
}

/// <summary>与前一个等长窗口相比的比率百分点差。</summary>
public sealed record RatioComparison(MetricRatio Current, MetricRatio Previous,
    double? PercentagePointDifference, string? UnavailableReason);

/// <summary>Overview 页面所需的指标、趋势、引擎分布和质量状态；EngineGroups 按平台拆分，键为平台标识。</summary>
public sealed record OverviewView(AnalyticsMeta Meta, CoreMetrics Metrics,
    IReadOnlyList<AnalyticsDayPoint> Trend, IReadOnlyDictionary<string, CoreMetrics> EngineDistribution,
    RatioComparison VisibilityComparison, RatioComparison ShareOfVoiceComparison,
    RatioComparison OwnCitationComparison,
    IReadOnlyDictionary<string, VoiceProjection>? EngineGroups = null);

/// <summary>按维度的可见性切片。</summary>
public sealed record VisibilitySlice(string Dimension, string Value, CoreMetrics Metrics);

/// <summary>实际观测或最近观测的可见性页面；EngineGroups 按平台拆分，键为平台标识。</summary>
public sealed record VisibilityView(AnalyticsMeta Meta, CoreMetrics Metrics,
    IReadOnlyList<AnalyticsDayPoint> Trend, IReadOnlyList<VisibilitySlice> Slices,
    CoreMetrics ObservedWindowTotals,
    IReadOnlyDictionary<string, VoiceProjection>? EngineGroups = null);

/// <summary>一份分母支撑卡片、环图、趋势和全榜的声量页面；EngineGroups 按平台拆分，键为平台标识。</summary>
public sealed record ShareOfVoiceView(AnalyticsMeta Meta, CoreMetrics Metrics,
    IReadOnlyList<SubjectShareEntry> Entries, IReadOnlyList<SubjectShareEntry> TopEntries,
    MetricRatio Others, IReadOnlyList<AnalyticsDayPoint> Trend, CoreMetrics ObservedWindowTotals,
    IReadOnlyDictionary<string, VoiceProjection>? EngineGroups = null);

/// <summary>Prompt 的单个版本在单个平台（PlatformKey）上、筛选窗口内的表现；同一 Prompt 跨版本或平台返回多行，汇总时按分子与分母分别相加。</summary>
public sealed record PromptPerformanceView(Guid PromptId, string? PromptSnapshot, long CheckCount,
    long EligibleChecks, long BrandMentions, MetricRatio Visibility,
    MetricRatio AnyCompetitorMentionRate, MetricRatio OwnCitationRate,
    DateTimeOffset? LastCapturedAt, long MissingSnapshotChecks, Guid? PromptVersionId,
    string PlatformKey);

/// <summary>Prompt 历史版本保存的标签名称快照。</summary>
/// <param name="TagId">标签稳定标识。</param>
/// <param name="Name">该版本创建时的标签名称。</param>
public sealed record PromptVersionTagView(Guid TagId, string Name);

/// <summary>从不可变版本表读取的问题正文、语言和分类。</summary>
/// <param name="VersionId">历史版本标识。</param>
/// <param name="Version">版本序号。</param>
/// <param name="Content">当时的问题正文。</param>
/// <param name="Locale">当时的语言标识。</param>
/// <param name="BrandedStatus">当时的品牌词分类。</param>
/// <param name="BrandedSource">分类来源。</param>
/// <param name="Tags">当时的标签名称快照。</param>
/// <param name="CreatedAt">版本创建 UTC 时间。</param>
public sealed record PromptVersionHistoryView(Guid VersionId, int Version, string Content, string Locale,
    string BrandedStatus, string BrandedSource, IReadOnlyList<PromptVersionTagView> Tags,
    DateTimeOffset CreatedAt);

/// <summary>同一平台的 Prompt Check 指标。</summary>
/// <param name="PlatformKey">平台标识。</param>
/// <param name="Engine">平台标识，与 PlatformKey 同值。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Metrics">该平台 Check 的指标。</param>
public sealed record PromptEnginePerformanceView(string PlatformKey, string Engine, string DisplayName, CoreMetrics Metrics);

/// <summary>Prompt 在一次 Run 中单个平台的 Check 摘要。</summary>
/// <param name="RunId">运行标识。</param>
/// <param name="PlatformKey">平台标识。</param>
/// <param name="Metrics">该 Run 在该平台的指标。</param>
/// <param name="LastCapturedAt">最后一次实际采集时间。</param>
public sealed record PromptRunHistoryView(Guid RunId, string PlatformKey, CoreMetrics Metrics,
    DateTimeOffset? LastCapturedAt);

/// <summary>按统一快照聚合的 Prompt 版本、平台表现、趋势与运行摘要。</summary>
/// <param name="Meta">统一筛选、发布版本和数据水位。</param>
/// <param name="PromptId">Prompt 稳定标识。</param>
/// <param name="Versions">快照创建前的全部不可变历史版本。</param>
/// <param name="Metrics">全部平台合并的指标。</param>
/// <param name="EngineGroups">按平台拆分的指标与主体声量，键为平台标识。</param>
/// <param name="Trend">每日实际观测趋势。</param>
/// <param name="EnginePerformance">逐平台的指标，按目录顺序排列。</param>
/// <param name="RecentRuns">最近二十条「Run × 平台」摘要。</param>
/// <param name="RunCount">筛选范围内的不同 Run 总数。</param>
/// <param name="HasMoreRuns">是否还有未列出的摘要。</param>
/// <param name="CheckHistoryPath">复用当前筛选和快照令牌的跨 Run Check 历史入口。</param>
public sealed record PromptDetailView(AnalyticsMeta Meta, Guid PromptId,
    IReadOnlyList<PromptVersionHistoryView> Versions, CoreMetrics Metrics,
    IReadOnlyDictionary<string, VoiceProjection> EngineGroups, IReadOnlyList<AnalyticsDayPoint> Trend,
    IReadOnlyList<PromptEnginePerformanceView> EnginePerformance,
    IReadOnlyList<PromptRunHistoryView> RecentRuns, long RunCount, bool HasMoreRuns,
    string CheckHistoryPath);

/// <summary>带稳定游标的分析列表。</summary>
public sealed record AnalyticsPage<T>(AnalyticsMeta Meta, IReadOnlyList<T> Items, string? NextCursor);

/// <summary>从指标到回答的轻量证据链接。</summary>
public sealed record AnalyticsEvidenceRow(Guid CheckId, Guid RunId, Guid PromptId,
    Guid? PromptVersionId, Guid? TargetId, int SampleIndex, DateTimeOffset? SourceCapturedAt,
    [property: System.Text.Json.Serialization.JsonIgnore] string Provider, string Engine, string Status, string AnalysisStatus,
    IReadOnlyList<Guid> MentionedSubjects, bool SnapshotMissing)
{
    /// <summary>平台标识，与 Engine 同值。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public string PlatformKey { get => PlatformIdentity.Key(Engine); init => _ = value; }
}

/// <summary>通用 Check 详情所含的公开引用。</summary>
/// <param name="Url">保存的完整公共引用链接。</param>
/// <param name="Domain">保存的来源域名；未提供时为空。</param>
/// <param name="Title">实际来源标题；未提供时为空。</param>
/// <param name="Position">原始引用位置，重复链接保留各自位置。</param>
public sealed record AnalysisCitationView(string Url, string? Domain, string? Title, int Position);

/// <summary>一次检测的回答、分析和安全元数据。</summary>
/// <param name="CheckId">检测标识。</param>
/// <param name="RunId">所属 Run 标识。</param>
/// <param name="PromptId">提问标识。</param>
/// <param name="PromptVersionId">采集时的提问版本标识；历史行可能为空。</param>
/// <param name="TargetId">本次运行中固定的 Target 标识；历史行可能为空。</param>
/// <param name="SampleIndex">同一提问与 Target 下的样本序号。</param>
/// <param name="PromptSnapshot">采集时的提问文本。</param>
/// <param name="Provider">采集来源，只在服务端使用。</param>
/// <param name="Engine">平台标识，与 PlatformKey 同值。</param>
/// <param name="ModelVersion">模型版本；未提供时为空。</param>
/// <param name="Country">采集国家或地区。</param>
/// <param name="Locale">采集语言区域。</param>
/// <param name="CaptureMode">采集模式，只在服务端使用。</param>
/// <param name="EvidenceClass">证据类别，只在服务端使用。</param>
/// <param name="Status">检测状态。</param>
/// <param name="Answer">回答原文；没有回答时为空。</param>
/// <param name="CapturedAt">采集完成时间。</param>
/// <param name="SearchQueries">AI 实际使用的搜索词。</param>
/// <param name="Citations">回答引用的公开来源。</param>
/// <param name="Analysis">已发布版本的提及分析和原文证据。</param>
/// <param name="PromptTagsSnapshot">采集时的标签名称快照。</param>
/// <param name="BrandedStatusSnapshot">采集时的品牌词分类。</param>
/// <param name="SnapshotMissing">历史行缺失完整快照的标记。</param>
/// <param name="ErrorCode">对外原因码（NOT_COLLECTED_* 或 PLATFORM_UNAVAILABLE）；没有错误时为空。</param>
/// <param name="ErrorMessage">原因说明；没有错误时为空。</param>
/// <param name="QueryAvailability">搜索词的可用状态。</param>
/// <param name="Device">采集设备，只在服务端使用。</param>
/// <param name="CitationSummary">引用来源概况。</param>
public sealed record AnalyticsCheckDetail(Guid CheckId, Guid RunId, Guid PromptId, Guid? PromptVersionId,
    Guid? TargetId, int SampleIndex, string PromptSnapshot,
    [property: System.Text.Json.Serialization.JsonIgnore] string Provider, string Engine,
    string? ModelVersion, string? Country, string? Locale,
    [property: System.Text.Json.Serialization.JsonIgnore] string? CaptureMode,
    [property: System.Text.Json.Serialization.JsonIgnore] string? EvidenceClass,
    string Status, string? Answer, DateTimeOffset? CapturedAt, IReadOnlyList<string> SearchQueries,
    IReadOnlyList<AnalysisCitationView> Citations, CheckAnalysisView? Analysis,
    IReadOnlyList<string> PromptTagsSnapshot, string? BrandedStatusSnapshot,
    bool SnapshotMissing, string? ErrorCode, string? ErrorMessage,
    string QueryAvailability = "unknown", [property: System.Text.Json.Serialization.JsonIgnore] string? Device = null,
    CitationSummaryView? CitationSummary = null)
{
    /// <summary>平台标识。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public string PlatformKey { get => PlatformIdentity.Key(Engine); init => _ = value; }
}
