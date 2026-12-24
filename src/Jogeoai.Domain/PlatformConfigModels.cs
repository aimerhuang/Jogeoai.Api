using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>AI 平台的分组。</summary>
public enum PlatformGroup
{
    /// <summary>国内平台。</summary>
    [JsonStringEnumMemberName("domestic")]
    Domestic,

    /// <summary>国外平台。</summary>
    [JsonStringEnumMemberName("global")]
    Global,
}

/// <summary>可监控的 AI 平台目录中的一个平台。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt；其他接口的 platformKey / platformKeys 使用同一取值。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">当前是否可以新启用；为 false 时已启用的品牌保持启用，恢复后继续采集。</param>
/// <param name="UnavailableMessage">暂不可用时的说明；可用时为空。</param>
/// <param name="CreditsPerAnswer">每条回答的积分单价。</param>
public sealed record CollectionPlatformView(string PlatformKey, string DisplayName, PlatformGroup Group, bool Available,
    string? UnavailableMessage, decimal CreditsPerAnswer);

/// <summary>可监控的 AI 平台目录；每个平台只有一项，暂不可用的平台也在其中。</summary>
/// <param name="Platforms">全部平台，按目录顺序排列。</param>
public sealed record CollectionPlatformCatalogView(IReadOnlyList<CollectionPlatformView> Platforms);

/// <summary>品牌监控配置中的一个平台。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">当前是否可用；已启用但暂不可用的平台保持启用，恢复后继续采集。</param>
/// <param name="UnavailableMessage">暂不可用时的说明；可用时为空。</param>
/// <param name="CreditsPerAnswer">每条回答的积分单价。</param>
/// <param name="Enabled">品牌是否启用该平台。</param>
/// <param name="Frequency">采集频率；从未保存过的平台为空。</param>
/// <param name="FrequencyAnchor">3天1次 / 1周1次的起算日期（品牌监控时区）；没有时为空。</param>
/// <param name="ChecksPerPrompt">每条提问每轮的检测次数。</param>
public sealed record SitePlatformView(string PlatformKey, string DisplayName, PlatformGroup Group, bool Available,
    string? UnavailableMessage, decimal CreditsPerAnswer, bool Enabled, MonitoringFrequency? Frequency, DateOnly? FrequencyAnchor,
    int ChecksPerPrompt);

/// <summary>品牌的监控配置：每个平台一项。</summary>
/// <param name="ConfigVersion">配置版本，保存时作为 expectedVersion。</param>
/// <param name="FollowsTeamDefault">是否跟随团队默认监控配置；保存品牌配置后变为 false。</param>
/// <param name="Platforms">目录中的全部平台，按目录顺序排列；已启用但不在目录中的平台排在最后，available 为 false。</param>
/// <param name="InstantCollection">保存后的立即采集结果；只在保存响应中出现，品牌还没有开始监控时不返回。</param>
public sealed record SitePlatformsView(uint ConfigVersion, bool FollowsTeamDefault, IReadOnlyList<SitePlatformView> Platforms,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstantCollectionView? InstantCollection = null);

/// <summary>要保存的一个平台。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt；未知平台返回 400 TARGET_NOT_ALLOWED，重复返回 400 DUPLICATE_TARGET。</param>
/// <param name="Enabled">是否启用，必填；新启用一个暂不可用的平台返回 400 PLATFORM_UNAVAILABLE，套餐不含的平台返回 400 PLAN_MODEL_NOT_INCLUDED。</param>
/// <param name="Frequency">采集频率（daily / every_three_days / weekly），必填；取值无效返回 400。停用的平台也要填，作为以后启用时的频率。</param>
public sealed record SitePlatformWrite([property: JsonRequired] string PlatformKey, [property: JsonRequired] bool Enabled = true,
    [property: JsonRequired] MonitoringFrequency Frequency = MonitoringFrequency.Daily);

/// <summary>整组替换品牌的监控配置。</summary>
/// <param name="ExpectedVersion">当前配置版本；不一致返回 409 CONFIG_VERSION_CONFLICT。</param>
/// <param name="Platforms">新的平台集合：省略的可用平台停用；已启用但暂不可用的平台只有 enabled 为 false 才停用。</param>
public sealed record SitePlatformsWrite(uint ExpectedVersion, IReadOnlyList<SitePlatformWrite> Platforms);

/// <summary>品牌监控配置草稿的预估请求；只计算，不保存。</summary>
/// <param name="Platforms">草稿，规则同保存；暂不可用的平台不报错，也不计入。</param>
public sealed record PlatformsEstimateRequest(IReadOnlyList<SitePlatformWrite> Platforms);

/// <summary>不采集国内平台的提问数。</summary>
/// <param name="Total">合计，每条提问只计一次；没有选择国内平台时为 0。</param>
/// <param name="ByReason">按原因汇总，按原因码排序。</param>
public sealed record ExcludedPromptsView(int Total, IReadOnlyList<ExcludedPromptReason> ByReason);

/// <summary>不采集国内平台的一种原因。</summary>
/// <param name="ReasonCode">EMPTY、TOO_LONG、MULTILINE、CONTROL_CHARACTER、CONTAINS_URL 或 EXCLUDED_BY_OPERATOR。</param>
/// <param name="Count">提问数。</param>
public sealed record ExcludedPromptReason(string ReasonCode, int Count);

/// <summary>预估中的一个平台。</summary>
/// <param name="PlatformKey">平台标识。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">当前是否可用；为 false 时数量与积分都为 0，也不计入合计。</param>
/// <param name="Frequency">草稿的采集频率。</param>
/// <param name="PromptCount">会在该平台采集的提问数。</param>
/// <param name="WeeklyChecks">每周检测次数（3天1次按 7/3，保留两位小数）。</param>
/// <param name="WeeklyCredits">每周积分。</param>
/// <param name="ExpectedUncollected">按当前产能预计每周采不到的检测数，不扣积分；国外平台为 0。</param>
public sealed record PlatformEstimateView(string PlatformKey, PlatformGroup Group, bool Available, MonitoringFrequency Frequency,
    int PromptCount, decimal WeeklyChecks, decimal WeeklyCredits, long ExpectedUncollected);

/// <summary>品牌监控配置草稿的预估，合计含国内与国外平台；余额不足只体现在 Shortfall，不作为阻断项。</summary>
/// <param name="PromptCount">品牌当前启用且未归档的提问数。</param>
/// <param name="WeeklyChecks">每周检测次数。</param>
/// <param name="WeeklyCredits">每周积分。</param>
/// <param name="NextSlotAt">下一个每日监控时刻（UTC）；没有会采集的平台时为空。</param>
/// <param name="NextSlotChecks">下一轮按采集频率到期的检测次数。</param>
/// <param name="NextSlotCredits">下一轮的积分。</param>
/// <param name="Balance">团队当前可用积分。</param>
/// <param name="Shortfall">max(0, NextSlotCredits − Balance)；只提示，不阻止保存。</param>
/// <param name="Blockers">阻止保存的原因码：MONITORING_TARGETS_REQUIRED（没有启用任何平台）、MONITORING_TOO_LARGE（提问或一轮的检测超过上限）。</param>
/// <param name="ExcludedPrompts">因提问规则或人工排除而不采集国内平台的提问。</param>
/// <param name="ScopeLimitedPrompts">因各自的采集范围而少采至少一个已选平台的提问数。</param>
/// <param name="Platforms">草稿中已启用的平台，按目录顺序排列。</param>
public sealed record PlatformsEstimateView(int PromptCount, decimal WeeklyChecks, decimal WeeklyCredits, DateTimeOffset? NextSlotAt,
    long NextSlotChecks, decimal NextSlotCredits, decimal Balance, decimal Shortfall, IReadOnlyList<string> Blockers,
    ExcludedPromptsView ExcludedPrompts, int ScopeLimitedPrompts, IReadOnlyList<PlatformEstimateView> Platforms);

/// <summary>团队默认监控配置或品牌监控配置中一个已启用的平台。</summary>
/// <param name="PlatformKey">平台标识。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">当前是否可用。</param>
/// <param name="Enabled">是否启用；只列出已启用的平台，恒为 true。</param>
/// <param name="Frequency">采集频率。</param>
public sealed record TeamMonitoringPlatformView(string PlatformKey, string DisplayName, PlatformGroup Group, bool Available, bool Enabled,
    MonitoringFrequency Frequency);

/// <summary>保存团队默认监控配置的请求；保存后在同一事务内同步到所有跟随的启用品牌。</summary>
/// <param name="ExpectedVersion">当前团队默认配置版本（从未保存过时为 0）；不一致返回 409 CONFIG_VERSION_CONFLICT。</param>
/// <param name="Platforms">新的平台集合，规则同品牌配置；没有启用任何平台时返回 400 MONITORING_TARGETS_REQUIRED。</param>
public sealed record TeamMonitoringPlatformsWrite(uint ExpectedVersion, IReadOnlyList<SitePlatformWrite> Platforms);

/// <summary>提问能否在国内平台采集。</summary>
/// <param name="Eligible">是否可以采集。</param>
/// <param name="ReasonCode">不能采集的原因；可以采集时为空。</param>
public sealed record DomesticPromptEligibility(bool Eligible, [property: System.ComponentModel.DataAnnotations.Required] DomesticIneligibleReason? ReasonCode = null)
{
    /// <summary>由提问规则的判断结果得出。</summary>
    /// <param name="eligibility">提问规则的判断结果。</param>
    public static DomesticPromptEligibility Of(AppPromptEligibility eligibility) => new(eligibility.Eligible, eligibility.ReasonCode switch
    {
        null => null,
        AppPromptRules.ReasonEmpty => DomesticIneligibleReason.Empty,
        AppPromptRules.ReasonTooLong => DomesticIneligibleReason.TooLong,
        AppPromptRules.ReasonMultiline => DomesticIneligibleReason.Multiline,
        AppPromptRules.ReasonControlCharacter => DomesticIneligibleReason.ControlCharacter,
        AppPromptRules.ReasonContainsUrl => DomesticIneligibleReason.ContainsUrl,
        AppPromptRules.ReasonExcludedByOperator => DomesticIneligibleReason.ExcludedByOperator,
        _ => throw new ArgumentOutOfRangeException(nameof(eligibility), eligibility.ReasonCode, null),
    });
}

/// <summary>提问不能在国内平台采集的原因。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DomesticIneligibleReason>))]
public enum DomesticIneligibleReason
{
    /// <summary>提问为空。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonEmpty)]
    Empty,

    /// <summary>超过 200 个字符。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonTooLong)]
    TooLong,

    /// <summary>含换行。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonMultiline)]
    Multiline,

    /// <summary>含换行以外的控制字符。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonControlCharacter)]
    ControlCharacter,

    /// <summary>含网址。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonContainsUrl)]
    ContainsUrl,

    /// <summary>被运营人员排除。</summary>
    [JsonStringEnumMemberName(AppPromptRules.ReasonExcludedByOperator)]
    ExcludedByOperator,
}

/// <summary>平台级监控配置的纯函数规则（Trellis 12-23-domestic-channel-unify，design §2.2 / §9.5）。平台标识就是模型代码。</summary>
public static class PlatformConfigRules
{
    /// <summary>按旧格式（逐个目标、单元格或目标键）提交配置时返回的错误码（409）：页面过旧，需要刷新。</summary>
    public const string FormatChangedCode = "CONFIG_FORMAT_CHANGED";

    /// <summary>新启用一个暂不可用的平台时返回的错误码（400）。</summary>
    public const string UnavailableCode = "PLATFORM_UNAVAILABLE";

    /// <summary>手动采集、采集预览或自定义采集计划包含国内平台时返回的错误码（400）。</summary>
    public const string ManualRunUnsupportedCode = "PLATFORM_MANUAL_RUN_UNSUPPORTED";

    /// <summary>平台暂不可用的说明。</summary>
    public const string UnavailableMessage = "该平台暂不可用";

    /// <summary>旧格式提交时的错误。</summary>
    public static CollectorStoreException FormatChanged() => new(FormatChangedCode, "监控配置的格式已更新，请刷新页面后重试。", 409);

    /// <summary>手动采集等入口包含国内平台时的错误。</summary>
    public static CollectorStoreException ManualRunUnsupported()
        => new(ManualRunUnsupportedCode, "国内平台只按每日监控自动采集，不支持手动采集、采集预览或自定义采集计划；请移除国内平台后重试。", 400);

    /// <summary>平台所属分组；不在目录中的平台按国外处理。</summary>
    /// <param name="platformKey">平台标识。</param>
    public static PlatformGroup Group(string platformKey)
        => ModelCatalog.TryGet(platformKey)?.Group == ModelGroup.Domestic ? PlatformGroup.Domestic : PlatformGroup.Global;

    /// <summary>平台名称；不在目录中时原样返回标识。</summary>
    /// <param name="platformKey">平台标识。</param>
    public static string DisplayName(string platformKey) => ModelCatalog.TryGet(platformKey)?.DisplayName ?? platformKey;

    /// <summary>目录顺序；不在目录中的平台排在最后。</summary>
    /// <param name="platformKey">平台标识。</param>
    public static int Order(string platformKey) => ModelCatalog.TryGet(platformKey)?.Order ?? int.MaxValue;

    /// <summary>
    /// 校验并规范化平台集合（按目录顺序返回）：为空 400 INVALID_TARGETS，未知平台 400 TARGET_NOT_ALLOWED，重复 400 DUPLICATE_TARGET，
    /// 频率无效 400 FREQUENCY_INVALID。
    /// </summary>
    /// <param name="platforms">请求中的平台。</param>
    public static IReadOnlyList<SitePlatformWrite> Validate(IReadOnlyList<SitePlatformWrite>? platforms)
    {
        if (platforms is null || platforms.Any(platform => platform is null))
            throw new CollectorStoreException("INVALID_TARGETS", "请提供平台列表。", 400);
        var result = platforms.Select(platform => platform with { PlatformKey = ModelCatalog.Normalize(platform.PlatformKey) }).ToArray();
        if (result.Any(platform => ModelCatalog.TryGet(platform.PlatformKey) is null))
            throw new CollectorStoreException("TARGET_NOT_ALLOWED", "所选平台不受支持。", 400);
        if (result.DistinctBy(platform => platform.PlatformKey).Count() != result.Length)
            throw new CollectorStoreException("DUPLICATE_TARGET", "同一平台不可重复。", 400);
        if (result.Any(platform => !Enum.IsDefined(platform.Frequency)))
            throw new CollectorStoreException(MonitoringFrequencyRules.FrequencyInvalid, "frequency 只支持 daily、every_three_days 或 weekly。", 400);
        return result.OrderBy(platform => Order(platform.PlatformKey)).ToArray();
    }

    /// <summary>一组频率中较高的一个（每周次数最多）；为空时返回空。</summary>
    /// <param name="frequencies">频率。</param>
    public static MonitoringFrequency? Highest(IEnumerable<MonitoringFrequency> frequencies)
        => frequencies.Select(frequency => (MonitoringFrequency?)frequency).MaxBy(frequency => MonitoringFrequencyRules.WeeklyRuns(frequency!.Value));
}
