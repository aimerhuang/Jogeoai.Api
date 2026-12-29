namespace Jogeoai.Domain;

/// <summary>当前登录用户的品牌引导摘要。</summary>
/// <param name="TenantId">当前请求解析出的租户标识。</param>
/// <param name="Tenant">当前用户在该租户中的成员关系；开发环境兼容桥请求可能为空。</param>
/// <param name="Brand">当前租户的首个有效品牌；尚未创建时为空。</param>
/// <param name="Progress">当前品牌的引导进度；尚未创建品牌时为空。</param>
/// <param name="TeamConfigured">是否已确认团队名称。</param>
/// <param name="Required">是否必须先完成注册引导。</param>
public sealed record OnboardingSummaryView(Guid TenantId, TenantMembershipView? Tenant, BrandView? Brand,
    OnboardingProgressView? Progress, bool TeamConfigured = true, bool Required = false);

/// <summary>品牌引导进度。</summary>
/// <param name="SiteId">品牌站点标识。</param>
/// <param name="CurrentStep">当前步骤。</param>
/// <param name="Completed">是否已完成。</param>
/// <param name="SelectedPromptLimit">允许选择的问题数量上限。</param>
/// <param name="UpdatedAt">最近更新时间。</param>
/// <param name="Draft">尚未完成的用户选择与研究任务，供刷新恢复。</param>
public sealed record OnboardingProgressView(Guid SiteId, string CurrentStep, bool Completed,
    int SelectedPromptLimit, DateTimeOffset UpdatedAt, OnboardingDraftWrite? Draft = null);

/// <summary>确认注册时预建的团队名称，不重复建立租户。</summary>
/// <param name="Name">团队名称，1–200 个字符。</param>
public sealed record OnboardingTeamWrite(string Name);

/// <summary>注册引导的租户级状态。</summary>
/// <param name="Required">是否尚需完成引导。</param>
/// <param name="TeamConfigured">团队名称是否已确认。</param>
/// <param name="SiteId">本次引导绑定的品牌。</param>
public sealed record OnboardingWorkspaceState(bool Required, bool TeamConfigured, Guid? SiteId);

/// <summary>保存品牌引导草稿，不创建正式问题或竞品。</summary>
/// <param name="CurrentStep">当前步骤，只允许 select_prompts 或 select_competitors。</param>
/// <param name="Prompts">已选择的问题，最多 5 个。</param>
/// <param name="Competitors">已选择的竞品，最多 10 个。</param>
/// <param name="ResearchJobId">最近一次研究任务标识。</param>
public sealed record OnboardingDraftWrite(string CurrentStep, IReadOnlyList<PromptWrite> Prompts,
    IReadOnlyList<CompetitorWrite> Competitors, Guid? ResearchJobId = null);

/// <summary>提交引导完成内容的请求。</summary>
/// <param name="Competitors">已选择的竞品，可以为空。</param>
/// <param name="Prompts">已选择或自定义的监控问题，必须选择 1–5 个。</param>
/// <param name="Frequency">用户确认的采集频率（daily / every_three_days / weekly），用于引导完成后默认启用的全部平台；省略为 daily（1天1次）。
/// 只在首次完成时保存；团队已保存默认配置、沿用主品牌配置，或品牌已有启用的平台时，不改动那些配置。取值无效返回 400；
/// 迁移 096 未部署时，daily 以外的取值返回 503 ONBOARDING_FREQUENCY_SCHEMA_NOT_MIGRATED，引导不会完成。</param>
public sealed record OnboardingCompletionRequest(IReadOnlyList<CompetitorWrite>? Competitors, IReadOnlyList<PromptWrite>? Prompts,
    MonitoringFrequency? Frequency = null);

/// <summary>引导完成后的摘要。</summary>
/// <param name="Brand">当前品牌。</param>
/// <param name="CompetitorsCreated">本次建立的竞品数。</param>
/// <param name="PromptsCreated">本次建立的监控问题数。</param>
/// <param name="Progress">完成后的引导进度。</param>
/// <param name="CreatedPromptIds">内部使用、不出现在响应中：本次新建且为启用状态的提问标识，引导完成后据此启动监控与立即采集；重复提交时为空。</param>
public sealed record OnboardingCompletionView(BrandView Brand, int CompetitorsCreated, int PromptsCreated, OnboardingProgressView Progress,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<Guid>? CreatedPromptIds = null);

/// <summary>引导完成前的首轮采集预估请求；只计算，不保存。</summary>
/// <param name="Prompts">当前选中的监控问题正文，1–5 个，限制与完成引导相同。</param>
public sealed record OnboardingFirstRoundEstimateRequest(IReadOnlyList<string>? Prompts);

/// <summary>首轮采集预估中的一个平台。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt。</param>
/// <param name="DisplayName">平台名称。</param>
/// <param name="Group">分组：国内或国外。</param>
/// <param name="Available">当前是否可用；为 false 时首轮不采集，不计入合计。</param>
/// <param name="Checks">首轮在该平台的检测条数。</param>
public sealed record OnboardingFirstRoundPlatformView(string PlatformKey, string DisplayName, PlatformGroup Group, bool Available, int Checks);

/// <summary>引导完成前的首轮采集预估，与完成引导后实际开始的首轮口径相同；余额不足只提示，不阻止完成引导。</summary>
/// <param name="Platforms">默认采集的平台，按目录顺序排列，暂不可用的也列出。</param>
/// <param name="PromptCount">首轮采集的提问数：本次选中的提问；品牌还没有开始监控时，也包括已有的启用提问。</param>
/// <param name="DomesticIneligibleCount">其中不能在国内平台采集的提问数（超过 200 个字符，或含网址、换行、控制字符）；它们只在国外平台采集。</param>
/// <param name="Checks">首轮的检测条数，为各平台之和。</param>
/// <param name="Credits">首轮所需积分，每条 10 积分。</param>
/// <param name="AvailableCredits">团队当前可用积分。</param>
/// <param name="Shortfall">首轮还差多少积分：max(0, credits − availableCredits)。</param>
/// <param name="RoundsCovered">可用积分够采集几轮，不足一轮为 0；首轮没有可采集的内容，或品牌已在监控（以后每轮还包括原有提问）时为空。</param>
/// <param name="FrequencyEditable">完成引导时能否选择采集频率；团队已保存默认配置、沿用主品牌配置、品牌已有启用的平台，或未执行迁移 096（只能 1天1次）时为 false。</param>
/// <param name="Frequency">不能选择时使用的采集频率；各平台不同，或可以选择时为空。</param>
public sealed record OnboardingFirstRoundEstimateView(IReadOnlyList<OnboardingFirstRoundPlatformView> Platforms, int PromptCount,
    int DomesticIneligibleCount, int Checks, decimal Credits, decimal AvailableCredits, decimal Shortfall, int? RoundsCovered,
    bool FrequencyEditable, MonitoringFrequency? Frequency);

/// <summary>引导所选提问的限制；完成引导与首轮预估使用同一份。</summary>
public static class OnboardingPromptRules
{
    /// <summary>最多选择的提问数。</summary>
    public const int MaxPrompts = 5;

    /// <summary>选择的提问数不在 1–5 时返回 400 PROMPT_SELECTION_LIMIT。</summary>
    /// <param name="count">选择的提问数。</param>
    public static void RequireCount(int count)
    {
        if (count is < 1 or > MaxPrompts) throw new CollectorStoreException("PROMPT_SELECTION_LIMIT", $"请选择 1–{MaxPrompts} 个监控问题。", 400);
    }

    /// <summary>
    /// 预估用的提问正文，去除首尾空白：数量不在 1–5 返回 400 PROMPT_SELECTION_LIMIT，正文为空或超过 10000 个字符返回 400 INVALID_PROMPT，
    /// 与完成引导时的检查一致。
    /// </summary>
    /// <param name="prompts">选中的提问正文。</param>
    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? prompts)
    {
        RequireCount(prompts?.Count ?? 0);
        var result = prompts!.Select(prompt => prompt?.Trim() ?? "").ToArray();
        if (result.Any(prompt => prompt.Length is < 1 or > 10000))
            throw new CollectorStoreException("INVALID_PROMPT", "问题内容长度必须为 1–10000。", 400);
        return result;
    }
}
