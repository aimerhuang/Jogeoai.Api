namespace Jogeoai.Domain;

/// <summary>团队默认监控配置中要保存的一个单元格（模型 × 回答模式 × 采集频率）；不含国家 / 语言，同步到品牌时按品牌取地区。</summary>
/// <param name="Provider">可参与定时监控的 Provider：API 回答 Provider（如 cloro、deepseek_api）、App 渠道 app_collector 或网页端 web_collector；其他返回 400 TARGET_NOT_ALLOWED。</param>
/// <param name="Engine">模型（引擎）标识，必须属于该 Provider，否则返回 400 TARGET_NOT_ALLOWED。</param>
/// <param name="AnswerMode">回答模式；省略为该 Provider 的默认模式（见目录 defaultAnswerMode）。不受支持返回 400 ANSWER_MODE_UNSUPPORTED。</param>
/// <param name="Frequency">采集频率（daily / every_three_days / weekly）；省略为 daily（1天1次）。取值无效（含已取消的 twice_daily、every_other_day）返回 400；
/// 迁移 055 未部署时，every_three_days（3天1次），以及 App 单元格 weekly 以外的频率（含省略时的 daily），保存返回 503 FREQUENCY_SCHEMA_NOT_MIGRATED。
/// App 单元格（provider=app_collector，engine 为平台代码）同样接受这三种频率，省略为 daily；同步到品牌时固定为 CN / zh-CN，不取品牌的地区。
/// App 单元格的 answerMode 省略或为 fast 表示快速回答，deep 表示开启深度思考：每个平台仍只有一个 App 单元格，只有目录中该平台的
/// supportedAnswerModes 含 deep 时才能新开启，否则返回 400 ANSWER_MODE_UNSUPPORTED（已保存为 deep 的单元格仍被接受，可以取消）；
/// 迁移 075 未部署时提交 deep 返回 503 ANSWER_MODE_SCHEMA_NOT_MIGRATED。同步到跟随品牌时带上回答模式；平台不再开放深度思考期间，
/// 尚未开启深度思考的品牌按快速回答同步。
/// 网页端单元格（provider=web_collector，engine 为国内平台代码，含 ernie）只有快速回答：省略或 fast，deep 返回 400 ANSWER_MODE_UNSUPPORTED；
/// 同样接受三种频率，同步到品牌时固定为 CN / zh-CN / consumer_web。每个平台最多一个网页端单元格，不计入 20 个单元格的上限。</param>
/// <param name="Device">Cloro 采集设备，desktop 表示网页端，android 表示安卓手机移动版网页。其他来源省略。</param>
public sealed record TeamMonitoringCellWrite(string Provider, string Engine, AnswerMode? AnswerMode = null,
    MonitoringFrequency Frequency = MonitoringFrequency.Daily,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Device = null);

/// <summary>团队默认监控配置或品牌已启用监控配置中的一个单元格（模型 × 回答模式 × 采集频率）。</summary>
/// <param name="Provider">API 回答 Provider。</param>
/// <param name="Engine">模型（引擎）标识。</param>
/// <param name="DisplayName">模型显示名称（与目录 displayName 相同）。</param>
/// <param name="AnswerMode">实际回答模式（已按 Provider 默认模式解析，不为空）。App 单元格开启了深度思考时为 deep，否则为 fast。</param>
/// <param name="Frequency">采集频率。</param>
/// <param name="Device">Cloro 采集设备，desktop 表示网页端，android 表示安卓手机移动版网页。其他来源省略。</param>
public sealed record TeamMonitoringCellView(string Provider, string Engine, string DisplayName, AnswerMode AnswerMode,
    MonitoringFrequency Frequency,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Device = null);

/// <summary>团队内一个启用品牌的监控配置状态。</summary>
/// <param name="SiteId">品牌工作区标识。</param>
/// <param name="DisplayName">品牌名称。</param>
/// <param name="FollowsTeamDefault">是否跟随团队默认监控配置：true = 跟随，false = 单独配置。</param>
/// <param name="MonitoringStarted">品牌监控是否已开启。</param>
/// <param name="TargetConfigVersion">品牌目标配置版本；恢复跟随（follow-default）与保存品牌目标时作为 expectedVersion。</param>
/// <param name="Cells">品牌当前启用的存储单元格，只在服务内部使用，不对外返回。</param>
/// <param name="Platforms">品牌当前启用的平台，每个平台一项，按目录顺序排列。</param>
public sealed record TeamMonitoringBrandView(Guid SiteId, string DisplayName, bool FollowsTeamDefault, bool MonitoringStarted,
    uint TargetConfigVersion, [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<TeamMonitoringCellView> Cells,
    IReadOnlyList<TeamMonitoringPlatformView> Platforms = null!)
{
    /// <summary>品牌当前启用的平台，每个平台一项，按目录顺序排列。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public IReadOnlyList<TeamMonitoringPlatformView> Platforms { get; init; } = Platforms ?? [];
}

/// <summary>团队默认监控配置单元格的来源。</summary>
public enum TeamMonitoringDefaultSource
{
    /// <summary>团队已保存的默认配置（configVersion ≥ 1）。</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("saved")]
    Saved,

    /// <summary>团队从未保存过默认配置，取主品牌（团队内最早创建的启用品牌）当前启用的平台。</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("main_brand")]
    MainBrand,

    /// <summary>团队从未保存过默认配置，且没有主品牌或主品牌没有启用的平台：系统基线（团队目录中全部可用的平台，1天1次；体验版只有国内平台；没有可用平台时为空）。</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("baseline")]
    Baseline,
}

/// <summary>团队默认监控配置及团队内各启用品牌的跟随状态。</summary>
/// <param name="ConfigVersion">团队默认配置版本；0 表示从未保存过，此时 platforms 为主品牌（团队内最早创建的启用品牌）当前启用的平台，
/// 主品牌不存在或没有启用的平台时为系统基线，见 defaultSource；保存时 expectedVersion 传 0。</param>
/// <param name="CanEdit">当前用户能否修改团队默认配置（团队所有者或管理员）。</param>
/// <param name="Cells">团队默认配置的存储单元格，只在服务内部使用，不对外返回。</param>
/// <param name="Brands">团队内的启用品牌，按创建时间排序。</param>
/// <param name="DefaultSource">platforms 的来源：saved = 已保存的团队默认配置；main_brand = 从未保存过，取主品牌的配置；baseline = 从未保存过且主品牌没有可用配置，取系统基线。</param>
/// <param name="MainBrandSiteId">defaultSource 为 main_brand 时为主品牌的工作区标识，其他情况为空。</param>
/// <param name="MainBrandDisplayName">defaultSource 为 main_brand 时为主品牌名称（用于提示「当前显示主品牌「X」的配置」），其他情况为空。</param>
/// <param name="Platforms">团队默认配置启用的平台，每个平台一项，按目录顺序排列。</param>
public sealed record TeamMonitoringConfigView(uint ConfigVersion, bool CanEdit, [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<TeamMonitoringCellView> Cells,
    IReadOnlyList<TeamMonitoringBrandView> Brands, TeamMonitoringDefaultSource DefaultSource = TeamMonitoringDefaultSource.Saved,
    Guid? MainBrandSiteId = null, string? MainBrandDisplayName = null, IReadOnlyList<TeamMonitoringPlatformView> Platforms = null!)
{
    /// <summary>团队默认配置启用的平台，每个平台一项，按目录顺序排列。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public IReadOnlyList<TeamMonitoringPlatformView> Platforms { get; init; } = Platforms ?? [];
}

/// <summary>保存团队默认监控配置的请求；保存后在同一事务内同步到所有跟随的启用品牌。</summary>
/// <param name="ExpectedVersion">当前团队默认配置版本（从未保存过时为 0）；不一致返回 409 CONFIG_VERSION_CONFLICT。</param>
/// <param name="Cells">新的完整单元格集合，1–20 个：为空返回 400 MONITORING_TARGETS_REQUIRED，超过 20 个返回 400 MONITORING_TOO_LARGE，
/// 同一 provider + engine + 回答模式重复返回 400 DUPLICATE_TARGET。App 与网页端单元格不计入这 20 个（每个平台最多一个 App 单元格与一个网页端单元格，
/// 同一平台的 App fast 与 deep 同时提交也是 DUPLICATE_TARGET）。
/// 已保存的、属于全系统停用模型的单元格保存时原样保留，也计入这 20 个：合计超过时返回 400 MONITORING_TOO_LARGE，文案说明保留的隐藏单元格数。</param>
public sealed record TeamMonitoringConfigWrite(uint ExpectedVersion, IReadOnlyList<TeamMonitoringCellWrite> Cells);

/// <summary>团队默认监控配置草稿的影响预估请求；只计算，不保存。</summary>
/// <param name="Platforms">草稿平台，规则同保存；暂不可用的平台不报错，也不计入。</param>
public sealed record TeamMonitoringEstimateRequest(IReadOnlyList<SitePlatformWrite> Platforms);

/// <summary>一个跟随品牌在草稿配置下的预估（与品牌目标预估 POST /sites/{siteId}/targets/estimate 的口径相同）。</summary>
/// <param name="SiteId">品牌工作区标识。</param>
/// <param name="DisplayName">品牌名称。</param>
/// <param name="PromptCount">品牌当前启用且未归档的提问数。</param>
/// <param name="WeeklyChecks">每周检测次数（3天1次按 7/3 轮计，可能带小数）。</param>
/// <param name="WeeklyCredits">每周积分。</param>
/// <param name="NextSlotChecks">下一轮时隙按采集频率过滤后的检测次数。</param>
/// <param name="NextSlotCredits">下一轮时隙的积分。</param>
/// <param name="Blockers">阻止该品牌采集的原因码（MONITORING_TOO_LARGE、MONITORING_TARGETS_REQUIRED），见品牌监控配置预估。</param>
public sealed record TeamMonitoringBrandEstimate(Guid SiteId, string DisplayName, int PromptCount, decimal WeeklyChecks,
    decimal WeeklyCredits, long NextSlotChecks, decimal NextSlotCredits, IReadOnlyList<string> Blockers);

/// <summary>团队默认监控配置草稿对所有跟随品牌的合计影响；余额不足只体现在 Shortfall，不阻止保存。</summary>
/// <param name="UnitPrice">每次检测的积分单价。</param>
/// <param name="Balance">团队当前可用积分。</param>
/// <param name="WeeklyChecks">跟随品牌合计每周检测次数。</param>
/// <param name="WeeklyCredits">跟随品牌合计每周积分。</param>
/// <param name="NextSlotCredits">跟随品牌各自下一轮积分之和。</param>
/// <param name="Shortfall">max(0, NextSlotCredits − Balance)；只提示，不阻止保存。</param>
/// <param name="Brands">参与预估的跟随品牌（启用且跟随团队默认配置），按创建时间排序。</param>
public sealed record TeamMonitoringEstimateView(decimal UnitPrice, decimal Balance, decimal WeeklyChecks, decimal WeeklyCredits,
    decimal NextSlotCredits, decimal Shortfall, IReadOnlyList<TeamMonitoringBrandEstimate> Brands);

/// <summary>恢复跟随团队默认监控配置的请求。</summary>
/// <param name="ExpectedVersion">品牌当前目标配置版本（GET /sites/{siteId}/targets 的 configVersion）；不一致返回 409 CONFIG_VERSION_CONFLICT。</param>
public sealed record FollowTeamDefaultRequest(uint ExpectedVersion);

/// <summary>团队默认单元格按某个品牌物化后的站点目标（内部使用：影响预估、首次开启监控）。</summary>
/// <param name="SiteId">品牌工作区标识。</param>
/// <param name="DisplayName">品牌名称。</param>
/// <param name="Targets">物化后的可监控站点目标（全部启用）。</param>
/// <param name="TeamTooLarge">草稿中可见的单元格加上团队保存时会保留的已停用模型单元格超过 20 个（团队保存会返回 400 MONITORING_TOO_LARGE）；
/// 影响预估据此为该品牌报告 MONITORING_TOO_LARGE 阻断项。</param>
public sealed record TeamMonitoringBrandTargets(Guid SiteId, string DisplayName, IReadOnlyList<SiteTargetWrite> Targets,
    bool TeamTooLarge = false);

/// <summary>团队默认监控配置的纯函数规则：基线、单元格签名与排序。</summary>
public static class TeamMonitoringRules
{
    /// <summary>团队接口在迁移 048 未部署时返回的错误码（503）。</summary>
    public const string SchemaNotMigratedCode = "TEAM_MONITORING_SCHEMA_NOT_MIGRATED";

    /// <summary>
    /// 系统基线（团队从未保存默认配置、且主品牌没有启用的监控单元格时的虚拟默认配置），按租户目录生成：目录中启用且可用
    /// （availability = available）的全部国内平台行与全部 Cloro 平台，永不包含国内 API Provider 与旧桌面网页采集（domestic_collector）行。
    /// 每个平台只有一个单元格（父 PRD 3.1「每个平台只采一份」）：国外平台只取桌面行，不同时启用安卓行。
    /// 每个单元格为默认回答模式、1次/天，按目录顺序排列。体验版的目录已剔除国外模型，因此只得到国内平台；目录为空或没有可用行时为空列表。
    /// 旧配置还没有转换（迁移 094）时目录里没有国内平台行，只得到国外平台。
    /// 首次开启监控（<see cref="PromptMonitoringDefaults.Targets"/>）与团队默认配置的 baseline 来源都用这一个函数。
    /// </summary>
    /// <param name="catalog">租户的 Provider 目标目录。</param>
    public static IReadOnlyList<TeamMonitoringCellWrite> BaselineCells(IReadOnlyList<CollectionTargetView> catalog)
        => catalog
            .Where(row => row.Enabled && row.Availability == "available"
                && (MonitoringProviders.IsPlatformChannel(row.Provider)
                    || row.Provider == AnswerProviderDefinition.Cloro.Provider && !CloroDeviceRules.IsAndroid(row.Device)))
            .Select(row => new TeamMonitoringCellWrite(row.Provider, row.Engine, null, MonitoringFrequency.Daily))
            .DistinctBy(cell => (cell.Provider, cell.Engine))
            .OrderBy(cell => CatalogOrder(cell.Provider, cell.Engine, AnswerMode.Fast, cell.Device))
            .ToArray();

    /// <summary>
    /// 单元格签名 <c>provider|engine|storedMode|frequency</c>：storedMode 为折叠后的模式（与 Provider 默认模式相同时为空串），
    /// 与迁移 048 的归类签名一致；比较品牌与默认配置时忽略国家 / 语言。
    /// </summary>
    /// <param name="provider">Provider 标识（小写）。</param>
    /// <param name="engine">引擎标识（小写）。</param>
    /// <param name="storedMode">折叠后的模式存储值；默认模式为空。</param>
    /// <param name="frequency">采集频率。</param>
    /// <param name="device">Cloro 采集设备。</param>
    public static string Signature(string provider, string engine, string? storedMode, MonitoringFrequency frequency, string? device = null)
        => string.Join('|', provider, engine, storedMode ?? "", MonitoringFrequencyRules.ToStorage(frequency))
            + (CloroDeviceRules.IsAndroid(device) ? "|device=android" : "");

    /// <summary>目录顺序的排序键：Provider 注册顺序、引擎在 Provider 中的顺序、回答模式（fast 在前）。
    /// App 单元格排在全部 API Provider 之后，App 平台之间按 <see cref="AppChannelDefinition.Platforms"/> 的顺序；网页端单元格排在 App 之后，
    /// 平台之间按 <see cref="WebChannelDefinition.Engines"/> 的顺序。</summary>
    /// <param name="provider">Provider 标识。</param>
    /// <param name="engine">引擎标识。</param>
    /// <param name="mode">已解析的回答模式。</param>
    /// <param name="device">同一引擎和模式内，桌面排在安卓前面。</param>
    public static (int Provider, int Engine, int Mode, int Device) CatalogOrder(string provider, string engine, AnswerMode mode, string? device = null)
    {
        // The App segment follows every registered API provider; App platforms keep the AppChannelDefinition.Platforms order.
        if (MonitoringProviders.IsApp(provider))
            return (AnswerProviderDefinition.All.Count, IndexOf(AppChannelDefinition.Engines, engine), (int)mode, 0);
        if (MonitoringProviders.IsDomesticPlatform(provider))
            return (AnswerProviderDefinition.All.Count, IndexOf(DomesticPlatformDefinition.Engines, engine), (int)mode, 0);
        if (MonitoringProviders.IsWeb(provider))
            return (AnswerProviderDefinition.All.Count + 1, IndexOf(WebChannelDefinition.Engines, engine), (int)mode, 0);
        var definition = AnswerProviderDefinition.TryGet(provider);
        var providerIndex = definition is null ? int.MaxValue : IndexOf(AnswerProviderDefinition.All, definition);
        var engineIndex = definition is null ? int.MaxValue : IndexOf(definition.Engines, engine);
        return (providerIndex, engineIndex, (int)mode, CloroDeviceRules.IsAndroid(device) ? 1 : 0);
    }

    private static int IndexOf<T>(IReadOnlyList<T> items, T value)
    {
        for (var i = 0; i < items.Count; i++)
            if (EqualityComparer<T>.Default.Equals(items[i], value)) return i;
        return int.MaxValue;
    }
}
