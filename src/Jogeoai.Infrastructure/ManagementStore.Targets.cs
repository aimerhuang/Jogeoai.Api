using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class ManagementStore
{
    private static readonly IReadOnlyList<AnswerMode> FastOnly = [AnswerMode.Fast];

    /// <summary>
    /// 站点目标经规范化后的写入形态：<see cref="StoredMode"/> 为 site_targets.answer_mode（默认模式折叠为 NULL），
    /// <see cref="Key"/> 为含模式段的目标键，<see cref="Eligible"/> 表示可参与每日监控（已注册的 API 回答 Provider）。
    /// <see cref="App"/> 表示 App 目标（app_collector）：它参与每周的 App 计划，但 <see cref="Eligible"/> 为 false，
    /// 因此不占每轮 20 个目标的名额，也不进入每日监控的预估与主计划。
    /// <see cref="Web"/> 表示网页端目标（web_collector）：与 App 目标一样参与自己的网页计划、不占 20 个名额（另有上限：网页平台数），
    /// <see cref="Eligible"/> 与 <see cref="App"/> 都为 false。
    /// </summary>
    internal sealed record NormalizedSiteTarget(SiteTargetWrite Write, string? StoredMode, string Key, bool Eligible, bool App = false,
        bool Web = false)
    {
        /// <summary>是否为按平台启用的渠道目标（App 或网页端）：不占 20 个目标名额，scope=monitoring 可以提交。</summary>
        internal bool PlatformChannel => App || Web;
    }

    /// <summary>Provider 的回答模式能力；未注册 Provider（国内网页采集）没有能力表，按只支持 fast 处理。</summary>
    internal static (IReadOnlyList<AnswerMode> Supported, AnswerMode Default) AnswerModeCapabilities(string provider)
        => AnswerProviderDefinition.TryGet(provider) is { } definition
            ? (definition.SupportedAnswerModes, definition.DefaultAnswerMode)
            : (FastOnly, AnswerMode.Fast);

    /// <summary>站点目标的纯函数校验与规范化（不访问数据库）：Provider / 引擎 / 地区、回答模式与采集频率。</summary>
    internal static NormalizedSiteTarget NormalizeTarget(SiteTargetWrite target)
    {
        if (target is null) throw Error("INVALID_TARGETS", "目标不能为空。", 400);
        var provider = target.Provider?.Trim().ToLowerInvariant() ?? "";
        var engine = target.Engine?.Trim().ToLowerInvariant() ?? "";
        var capture = target.CaptureMode?.Trim().ToLowerInvariant() ?? "";
        var device = CloroDeviceRules.Normalize(provider, engine, target.Device);
        var country = ValidateCountry(target.Country);
        var locale = ValidateLocale(target.Locale);
        var definition = AnswerProviderDefinition.TryGet(provider);
        if (definition is not null)
        {
            if (!definition.SupportsEngine(engine) || capture != definition.CaptureMode)
                throw Error("TARGET_NOT_ALLOWED", definition.Provider == "cloro"
                    ? "Cloro 目标只支持目录中的引擎与 scraped 模式。"
                    : $"{definition.DisplayName}目标只支持 {string.Join(" / ", definition.Engines)} 引擎与 {definition.CaptureMode} 模式。", 400);
            // Pinned providers (doubao_api, deepseek_api) only answer for the Chinese consumer surface;
            // other API providers keep their free country/locale choice.
            if (definition.PinnedSurface
                && (country != definition.DefaultCountry || !string.Equals(locale, definition.DefaultLocale, StringComparison.Ordinal)))
                throw Error("TARGET_NOT_ALLOWED", $"{definition.DisplayName}目标仅支持 {definition.DefaultCountry}/{definition.DefaultLocale}。", 400);
        }
        else if (provider == "domestic_collector")
        {
            if (capture != "consumer_web") throw Error("TARGET_NOT_ALLOWED", "国内目标只支持 consumer_web 模式。", 400);
        }
        else if (MonitoringProviders.IsApp(provider)) return NormalizeAppTarget(target, engine, capture, country, locale);
        else if (MonitoringProviders.IsWeb(provider)) return NormalizeWebTarget(target, engine, capture, country, locale);
        else throw Error("TARGET_NOT_ALLOWED", "Provider 不受支持。", 400);
        if (!Enum.IsDefined(target.Frequency))
            throw Error(MonitoringFrequencyRules.FrequencyInvalid, "frequency 只支持 daily、every_three_days 或 weekly。", 400);
        var (supported, defaultMode) = AnswerModeCapabilities(provider);
        if (target.AnswerMode is { } mode && (!Enum.IsDefined(mode) || !supported.Contains(mode)))
            throw new CollectorStoreException(AnswerModeRules.AnswerModeUnsupported,
                $"{definition?.DisplayName ?? provider} 不支持回答模式 {(Enum.IsDefined(mode) ? AnswerModeRules.ToStorage(mode) : mode.ToString())}。", 400);
        // The default mode is stored as NULL so the key stays byte-identical to the pre-047 key.
        var stored = target.AnswerMode is { } explicitMode && explicitMode != defaultMode ? AnswerModeRules.ToStorage(explicitMode) : null;
        var write = new SiteTargetWrite(provider, engine, capture, country, locale, target.Enabled,
            stored is null ? null : target.AnswerMode, target.Frequency, device);
        return new NormalizedSiteTarget(write, stored, MonitoringTargetKey(provider, engine, capture, country, locale, stored, device),
            definition is not null);
    }

    /// <summary>
    /// App 目标（app_collector）的校验与规范化（design 3.4）：除平台、采集频率与是否开启深度思考外全部取值固定。平台不是已知的 App 平台、
    /// 采集模式不是 app、国家 / 语言不是 CN / zh-CN → 400 TARGET_NOT_ALLOWED；回答模式不是 fast / deep → 400 ANSWER_MODE_UNSUPPORTED；
    /// 频率不是三种已定义的取值 → 400 FREQUENCY_INVALID。三种频率都接受（12-16-monitoring-three-rounds），省略与 API 目标一样为 daily。
    /// 回答模式是目标的属性而不是另一个目标：快速回答（省略或 fast）不存储，深度思考存为 <c>deep</c>，两者的目标键相同（不含模式段），
    /// 同一平台重复提交仍是 DUPLICATE_TARGET。平台是否可用、是否开放深度思考需要目录，见 <see cref="EnsureAppTargetsAllowed"/> 与
    /// <see cref="EnsureAppDeepAllowed"/>。
    /// </summary>
    private static NormalizedSiteTarget NormalizeAppTarget(SiteTargetWrite target, string engine, string capture, string country, string locale)
    {
        if (!AppChannelDefinition.SupportsEngine(engine) || capture != AppChannelDefinition.CaptureMode
            || country != AppChannelDefinition.Country || !string.Equals(locale, AppChannelDefinition.Locale, StringComparison.Ordinal))
            throw Error("TARGET_NOT_ALLOWED",
                $"App 目标只支持 {string.Join(" / ", AppChannelDefinition.Engines)} 平台、{AppChannelDefinition.CaptureMode} 模式与 {AppChannelDefinition.Country}/{AppChannelDefinition.Locale}。", 400);
        if (target.AnswerMode is { } mode && (!Enum.IsDefined(mode) || !AppChannelDefinition.SupportsAnswerMode(mode)))
            throw new CollectorStoreException(AnswerModeRules.AnswerModeUnsupported,
                $"{AppChannelDefinition.DisplayName} 不支持回答模式 {(Enum.IsDefined(mode) ? AnswerModeRules.ToStorage(mode) : mode.ToString())}。", 400);
        if (!Enum.IsDefined(target.Frequency) || !AppChannelDefinition.SupportsFrequency(target.Frequency))
            throw Error(MonitoringFrequencyRules.FrequencyInvalid, "frequency 只支持 daily、every_three_days 或 weekly。", 400);
        // Fast is the default: nothing is stored, exactly as before deep thinking existed. Deep thinking is an attribute of the
        // same target (stored as "deep"), so the key has no mode segment either way.
        var deep = target.AnswerMode == AnswerMode.Deep;
        var write = new SiteTargetWrite(AppChannelDefinition.Provider, engine, AppChannelDefinition.CaptureMode, country, locale,
            target.Enabled, deep ? AnswerMode.Deep : null, target.Frequency);
        return new NormalizedSiteTarget(write, deep ? AnswerModeRules.Deep : null, CollectionIdentity.AppTargetKey(engine), false, true);
    }

    /// <summary>
    /// 网页端目标（web_collector）的校验与规范化：除平台与采集频率外全部取值固定。平台不是已知的网页平台、采集模式不是 consumer_web、
    /// 国家 / 语言不是 CN / zh-CN → 400 TARGET_NOT_ALLOWED；回答模式只接受省略或 fast，deep 等其他取值 → 400 ANSWER_MODE_UNSUPPORTED
    /// （网页端不开放深度思考）；频率不是三种已定义的取值 → 400 FREQUENCY_INVALID，省略为 daily。不存储回答模式，目标键恒为
    /// <see cref="CollectionIdentity.WebTargetKey"/>。平台是否可用需要目录，见 <see cref="EnsureWebTargetsAllowed"/>。
    /// </summary>
    private static NormalizedSiteTarget NormalizeWebTarget(SiteTargetWrite target, string engine, string capture, string country, string locale)
    {
        if (!WebChannelDefinition.IsPlatform(engine) || capture != WebChannelDefinition.CaptureMode
            || country != WebChannelDefinition.Country || !string.Equals(locale, WebChannelDefinition.Locale, StringComparison.Ordinal))
            throw Error("TARGET_NOT_ALLOWED",
                $"网页端目标只支持 {string.Join(" / ", WebChannelDefinition.Engines)} 平台、{WebChannelDefinition.CaptureMode} 模式与 {WebChannelDefinition.Country}/{WebChannelDefinition.Locale}。", 400);
        if (target.AnswerMode is { } mode && (!Enum.IsDefined(mode) || !WebChannelDefinition.SupportedAnswerModes.Contains(mode)))
            throw new CollectorStoreException(AnswerModeRules.AnswerModeUnsupported,
                $"网页端只支持快速回答，不支持回答模式 {(Enum.IsDefined(mode) ? AnswerModeRules.ToStorage(mode) : mode.ToString())}。", 400);
        if (!Enum.IsDefined(target.Frequency))
            throw Error(MonitoringFrequencyRules.FrequencyInvalid, "frequency 只支持 daily、every_three_days 或 weekly。", 400);
        var write = new SiteTargetWrite(WebChannelDefinition.Provider, engine, WebChannelDefinition.CaptureMode, country, locale,
            target.Enabled, null, target.Frequency);
        return new NormalizedSiteTarget(write, null, CollectionIdentity.WebTargetKey(engine), false, Web: true);
    }

    /// <summary>
    /// 网页端目标的目录校验（PUT、团队默认配置共用，纯函数）：平台在目录里没有网页端行 → 400 TARGET_NOT_ALLOWED；启用一个
    /// consumer_web 入口不可用的平台 → 400 TARGET_NOT_ALLOWED 并附原因。网页端面向全部租户，不看 App 开放名单。
    /// <paramref name="alreadyEnabled"/> 是保存前已经启用的网页平台：平台后来变为不可用时，这些目标仍被接受并保持启用，只拒绝新启用。
    /// 不含网页端目标时什么都不做。
    /// </summary>
    internal static void EnsureWebTargetsAllowed(IEnumerable<(string Engine, bool Enabled)> webTargets, IReadOnlyList<CollectionTargetView> catalog,
        IReadOnlySet<string>? alreadyEnabled = null)
    {
        foreach (var (engine, enabled) in webTargets)
        {
            var row = catalog.FirstOrDefault(c => MonitoringProviders.IsWeb(c.Provider) && c.Engine == engine)
                ?? throw Error("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
            if (enabled && row.Availability != "available" && alreadyEnabled?.Contains(engine) != true)
                throw Error("TARGET_NOT_ALLOWED",
                    $"{row.DisplayName} 的网页端目标当前不可用，不能启用：{row.UnavailableReason?.Message ?? "平台的网页入口已停用"}。", 400);
        }
    }

    /// <summary>请求里要启用、而目录中平台的网页入口不可用的网页平台；非空时调用方才读取保存前已启用的网页端目标。</summary>
    internal static string[] UnavailableWebEngines(IEnumerable<(string Engine, bool Enabled)> webTargets, IReadOnlyList<CollectionTargetView> catalog)
        => webTargets.Where(t => t.Enabled && catalog.Any(c => MonitoringProviders.IsWeb(c.Provider) && c.Engine == t.Engine
                && c.Availability != "available"))
            .Select(t => t.Engine).ToArray();

    /// <summary>品牌当前已启用的网页端目标的平台代码。</summary>
    internal static Task<IReadOnlySet<string>> EnabledWebEnginesAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CancellationToken cancellationToken)
        => EnabledProviderEnginesAsync(connection, transaction, tenantId, siteId, WebChannelDefinition.Provider, cancellationToken);

    /// <summary>
    /// 请求里有要启用、但平台已不可用的网页端目标时，读取品牌保存前已启用的网页平台；否则返回空（不访问数据库）。
    /// 读取不加锁：之后的保存有版本校验。
    /// </summary>
    internal static async Task<IReadOnlySet<string>?> EnabledWebEnginesIfNeededAsync(MySqlDatabase database, Guid tenantId, Guid siteId,
        IEnumerable<(string Engine, bool Enabled)> webTargets, IReadOnlyList<CollectionTargetView> catalog, CancellationToken cancellationToken)
    {
        if (UnavailableWebEngines(webTargets, catalog).Length == 0) return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await EnabledWebEnginesAsync(connection, null, tenantId, siteId, cancellationToken);
    }

    /// <summary>
    /// App 目标的目录校验（PUT、团队默认配置与预估共用，纯函数）：目录里没有任何 App 行表示迁移 049 未执行 → 503
    /// APP_CHANNEL_SCHEMA_NOT_MIGRATED；平台没有 App 入口 → 400 TARGET_NOT_ALLOWED；启用一个 App 入口不可用的平台 →
    /// 400 TARGET_NOT_ALLOWED 并附原因。不含 App 目标时什么都不做。
    /// <paramref name="open"/> 为 false（租户不在 Collector:AppTenantIds 里且 AppChannel:OpenToAllTenants 关闭，design 6.1）时，任何 App 目标都按“不在目录中”拒绝
    /// （400 TARGET_NOT_ALLOWED），先于其他判断。<paramref name="alreadyEnabled"/> 是保存前已经启用的 App 平台：平台后来变为不可用时，
    /// 这些目标仍被接受并保持启用（design 3.4），只拒绝新启用。
    /// </summary>
    internal static void EnsureAppTargetsAllowed(IEnumerable<(string Engine, bool Enabled)> appTargets, IReadOnlyList<CollectionTargetView> catalog,
        bool open, IReadOnlySet<string>? alreadyEnabled = null)
    {
        var requested = appTargets.ToArray();
        if (requested.Length == 0) return;
        if (!open) throw Error("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
        var rows = catalog.Where(c => MonitoringProviders.IsApp(c.Provider)).ToArray();
        if (rows.Length == 0) throw AppChannelSchema.Missing();
        foreach (var (engine, enabled) in requested)
        {
            var row = rows.FirstOrDefault(c => c.Engine == engine)
                ?? throw Error("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
            // Only newly enabling an unavailable platform is refused. A target that was enabled before this save stays
            // (it is no longer expanded); refusing it would block every other change to the same brand or team default.
            if (enabled && row.Availability != "available" && alreadyEnabled?.Contains(engine) != true)
                throw Error("TARGET_NOT_ALLOWED",
                    $"{row.DisplayName} 的 App 目标当前不可用，不能启用：{row.UnavailableReason?.Message ?? "平台的 App 入口已停用"}。", 400);
        }
    }

    /// <summary>
    /// 请求里要启用、而目录中平台的 App 入口不可用的 App 平台。非空时调用方才需要读取保存前已启用的 App 目标
    /// （<see cref="EnsureAppTargetsAllowed"/> 的 alreadyEnabled），其余请求不多执行任何查询。
    /// </summary>
    internal static string[] UnavailableAppEngines(IEnumerable<(string Engine, bool Enabled)> appTargets, IReadOnlyList<CollectionTargetView> catalog)
        => appTargets.Where(t => t.Enabled && catalog.Any(c => MonitoringProviders.IsApp(c.Provider) && c.Engine == t.Engine
                && c.Availability != "available"))
            .Select(t => t.Engine).ToArray();

    /// <summary>品牌当前已启用的 App 目标的平台代码。</summary>
    internal static Task<IReadOnlySet<string>> EnabledAppEnginesAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CancellationToken cancellationToken)
        => EnabledProviderEnginesAsync(connection, transaction, tenantId, siteId, AppChannelDefinition.Provider, cancellationToken);

    // Engines of the brand's enabled targets of one per-platform provider (App or web).
    private static async Task<IReadOnlySet<string>> EnabledProviderEnginesAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, string provider, CancellationToken cancellationToken)
        => (await Rows(connection, transaction, """
                SELECT engine FROM site_targets
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND provider = @provider AND enabled = TRUE;
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@provider", provider)))
            .Select(row => row[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// 请求里有要启用、但平台已不可用的 App 目标时，读取品牌保存前已启用的 App 平台；否则返回空（不访问数据库）。
    /// 读取不加锁：之后的保存有版本校验，期间任何对该品牌目标的改动都会使本次保存以 409 失败。
    /// </summary>
    internal static async Task<IReadOnlySet<string>?> EnabledAppEnginesIfNeededAsync(MySqlDatabase database, Guid tenantId, Guid siteId,
        IEnumerable<(string Engine, bool Enabled)> appTargets, IReadOnlyList<CollectionTargetView> catalog, CancellationToken cancellationToken)
    {
        if (UnavailableAppEngines(appTargets, catalog).Length == 0) return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await EnabledAppEnginesAsync(connection, null, tenantId, siteId, cancellationToken);
    }

    /// <summary>
    /// 深度思考的 App 目标的目录校验（PUT、团队默认配置与预估共用，纯函数，在 <see cref="EnsureAppTargetsAllowed"/> 之后调用）。
    /// <paramref name="deepTargets"/> 只含回答模式为 deep 的 App 目标；为空时什么都不做，所以没有深度目标的请求与引入本功能之前完全相同。
    /// 迁移 075 未执行（<paramref name="schemaMigrated"/> 为 false）→ 503 ANSWER_MODE_SCHEMA_NOT_MIGRATED，先于其他判断，启用与否都一样；
    /// 启用一个深度目标而目录里该平台没有开放深度思考（平台开关为 0）→ 400 ANSWER_MODE_UNSUPPORTED。
    /// <paramref name="alreadyDeep"/> 是保存前已经启用且为深度的 App 平台：平台开关后来关闭时，这些目标仍被接受并保持深度
    /// （与 alreadyEnabled 同一规则，否则会挡住同一品牌或团队默认配置的其他修改），只拒绝新开启。未启用的深度目标按原样保存。
    /// </summary>
    internal static void EnsureAppDeepAllowed(IEnumerable<(string Engine, bool Enabled)> deepTargets, IReadOnlyList<CollectionTargetView> catalog,
        bool schemaMigrated = true, IReadOnlySet<string>? alreadyDeep = null)
    {
        var requested = deepTargets.ToArray();
        if (requested.Length == 0) return;
        if (!schemaMigrated) throw AppChannelSchema.AnswerModeControlMissing();
        foreach (var engine in DeepUnofferedAppEngines(requested, catalog))
        {
            if (alreadyDeep?.Contains(engine) == true) continue;
            var name = AppChannelDefinition.TryGetPlatform(engine)?.DisplayName ?? engine;
            throw new CollectorStoreException(AnswerModeRules.AnswerModeUnsupported, $"{name} 的 App 采集当前未开放深度思考，不能新开启。", 400);
        }
    }

    /// <summary>
    /// 请求里要启用的深度 App 目标中，目录里该平台没有开放深度思考的平台。非空时调用方才需要读取保存前已经是深度的目标
    /// （<see cref="EnsureAppDeepAllowed"/> 的 alreadyDeep）。目录里没有的平台不在这里报告（由 <see cref="EnsureAppTargetsAllowed"/> 拒绝）。
    /// </summary>
    internal static string[] DeepUnofferedAppEngines(IEnumerable<(string Engine, bool Enabled)> deepTargets, IReadOnlyList<CollectionTargetView> catalog)
        => deepTargets.Where(t => t.Enabled && catalog.Any(c => MonitoringProviders.IsApp(c.Provider) && c.Engine == t.Engine
                && c.SupportedAnswerModes?.Contains(AnswerMode.Deep) != true))
            .Select(t => t.Engine).ToArray();

    /// <summary>品牌当前已启用且开启了深度思考的 App 目标的平台代码（迁移 047 未执行时为空）。</summary>
    internal static async Task<IReadOnlySet<string>> EnabledDeepAppEnginesAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CancellationToken cancellationToken)
        => !await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken)
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await Rows(connection, transaction, """
                    SELECT engine FROM site_targets
                    WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND provider = @provider AND enabled = TRUE
                        AND answer_mode = @deep;
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()),
                    ("@provider", AppChannelDefinition.Provider), ("@deep", AnswerModeRules.Deep)))
                .Select(row => row[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="EnsureAppDeepAllowed"/> 的带数据库版本：请求里没有深度的 App 目标时不访问数据库；有时探测迁移 075，并且只在有
    /// 「要启用深度而平台未开放」的目标时才用 <paramref name="alreadyDeep"/> 读取保存前已经是深度的平台。读取不加锁：之后的保存有版本校验。
    /// </summary>
    internal static async Task EnsureAppDeepAllowedAsync(MySqlDatabase database, IEnumerable<(string Engine, bool Enabled)> deepTargets,
        IReadOnlyList<CollectionTargetView> catalog, Func<MySqlConnection, Task<IReadOnlySet<string>>> alreadyDeep,
        CancellationToken cancellationToken)
    {
        var requested = deepTargets.ToArray();
        if (requested.Length == 0) return;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var migrated = await AppChannelSchema.HasAnswerModeControlAsync(connection, null, cancellationToken);
        EnsureAppDeepAllowed(requested, catalog, migrated,
            migrated && DeepUnofferedAppEngines(requested, catalog).Length > 0 ? await alreadyDeep(connection) : null);
    }

    /// <summary>请求里回答模式为深度思考的 App 目标（平台代码与是否启用），供 <see cref="EnsureAppDeepAllowed"/> 使用。</summary>
    internal static (string Engine, bool Enabled)[] DeepAppTargets(IEnumerable<NormalizedSiteTarget> targets)
        => targets.Where(t => t.App && t.StoredMode == AnswerModeRules.Deep).Select(t => (t.Write.Engine, t.Write.Enabled)).ToArray();

    /// <summary>
    /// PUT 的纯函数部分：逐项规范化、按含模式的目标键查重（DUPLICATE_TARGET）、限制启用的每日监控目标数（MONITORING_TOO_LARGE），
    /// scope=monitoring 时拒绝不参与定时监控的目标（TARGET_NOT_ALLOWED）。<paramref name="enforceMonitoringLimit"/> 为 false 时
    /// （目标预估）不因目标数超限抛错，由调用方作为阻断项报告。App 目标不计入 20 个目标的上限，也不计入单次请求 30 个的上限
    /// （它另有上限：App 平台数）。网页端目标同样不计入这两个上限，另有上限：网页平台数。
    /// </summary>
    internal static NormalizedSiteTarget[] ValidateSiteTargetsWrite(SiteTargetsWrite request, bool enforceMonitoringLimit = true)
    {
        var targets = request?.Targets;
        // App and web targets have their own caps, so a request may carry 30 other targets plus one App and one web target per platform.
        var appCount = targets?.Count(t => MonitoringProviders.IsApp(t?.Provider)) ?? 0;
        var webCount = targets?.Count(t => MonitoringProviders.IsWeb(t?.Provider)) ?? 0;
        if (targets is null || targets.Count - appCount - webCount > 30) throw Error("INVALID_TARGETS", "目标最多 30 个。", 400);
        if (appCount > AppChannelDefinition.Platforms.Count)
            throw Error("INVALID_TARGETS", $"App 目标最多 {AppChannelDefinition.Platforms.Count} 个（每个平台一个）。", 400);
        if (webCount > WebChannelDefinition.Engines.Count)
            throw Error("INVALID_TARGETS", $"网页端目标最多 {WebChannelDefinition.Engines.Count} 个（每个平台一个）。", 400);
        if (!Enum.IsDefined(request!.Scope)) throw Error("INVALID_TARGETS", "scope 只支持 all 或 monitoring。", 400);
        var normalized = targets.Select(NormalizeTarget).ToArray();
        if (normalized.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw Error("DUPLICATE_TARGET", "同一 Target（含回答模式、设备）不可重复。", 400);
        if (request.Scope == SiteTargetsScope.Monitoring && normalized.Any(t => !t.Eligible && !t.PlatformChannel))
            throw Error("TARGET_NOT_ALLOWED", "scope=monitoring 只能提交可参与每日监控的目标。", 400);
        // Both scopes end with exactly the request's eligible targets enabled (monitoring scope disables omitted eligible rows).
        if (enforceMonitoringLimit && normalized.Count(t => t.Eligible && t.Write.Enabled) > MonitoringMatrix.MaxTargets)
            throw Error("MONITORING_TOO_LARGE", $"每日监控最多启用 {MonitoringMatrix.MaxTargets} 个目标（同一模型的两种回答模式计为 2 个）。", 400);
        return normalized;
    }

    // Availability of a settings-backed API provider: migration 025 present, row enabled and a credential saved.
    // A missing settings store or an unmigrated schema makes the catalog row unavailable instead of failing the catalog.
    internal static async Task<string> ResolveApiProviderAvailabilityAsync(IAnswerProviderSettingsStore? settings,
        AnswerProviderDefinition definition, CancellationToken cancellationToken)
    {
        if (settings is null) return "unavailable";
        try { return await settings.GetConfigurationAsync(definition.Provider, cancellationToken) is null ? "unavailable" : "available"; }
        catch (CollectorStoreException exception) when (exception.Code == AnswerProviderSchema.NotMigratedCode) { return "unavailable"; }
    }

    internal static CollectionTargetView ApiProviderCatalogRow(AnswerProviderDefinition definition, string engine, string availability) =>
        new(null, definition.Provider, engine, EngineDisplayName(engine), definition.CaptureMode, definition.EvidenceClass,
            definition.DefaultCountry, definition.DefaultLocale, true, availability, "supported", "conditional", "conditional",
            MonitoringTargetKey(definition.Provider, engine, definition.CaptureMode, definition.DefaultCountry, definition.DefaultLocale),
            true, definition.SupportedAnswerModes, definition.DefaultAnswerMode);

    /// <summary>
    /// 与每日监控相同的目标键：API 回答 Provider 按 <see cref="CollectionIdentity.TargetKey(CloroVisibilityTarget)"/>（与计划、
    /// 运行展开和 prompt_target_scopes 一致），其他 Provider 按原始五元组；<paramref name="storedMode"/> 为空（默认模式）时与旧键逐字节一致。
    /// </summary>
    internal static string MonitoringTargetKey(string provider, string engine, string captureMode, string country, string locale,
        string? storedMode = null, string? device = null)
        => AnswerProviderDefinition.IsRegistered(provider)
            ? CollectionIdentity.TargetKey(new CloroVisibilityTarget(provider, engine, locale, country, null, storedMode, device))
            // App and web targets have one fixed key per platform (no region or mode segment of their own).
            : MonitoringProviders.IsApp(provider) ? CollectionIdentity.AppTargetKey(engine)
            : MonitoringProviders.IsWeb(provider) ? CollectionIdentity.WebTargetKey(engine)
            : CollectionIdentity.TargetKey(provider, engine, captureMode, country, locale, storedMode);

    /// <summary>
    /// 由站点目标视图构造每日监控目标：回答模式按 <see cref="AnswerModeRules.Normalize"/> 折叠（默认模式为空），
    /// 目标键、选择哈希与请求哈希在只有默认模式时与引入回答模式前一致。
    /// </summary>
    internal static CloroVisibilityTarget MonitoringTarget(CollectionTargetView target)
        => AnswerModeRules.Normalize(new CloroVisibilityTarget(target.Provider, target.Engine, target.Locale, target.Country, "{}",
            target.AnswerMode is { } mode ? AnswerModeRules.ToStorage(mode) : null, CloroDeviceRules.Normalize(target.Device)));

    private static string EngineDisplayName(string engine) => engine switch
    {
        "doubao" => "豆包",
        "deepseek" => "DeepSeek",
        "qwen" => "通义千问",
        "zhipu_qingyan" => "智谱清言",
        "kimi" => "Kimi",
        "tencent_yuanbao" => "腾讯元宝",
        "ernie" => "文心一言",
        _ => engine,
    };

    // App rows use the App platform names (AppChannelDefinition.Platforms), web rows the model catalog names (ModelCatalog,
    // never collector_platforms.display_name); every other row keeps EngineDisplayName.
    private static string TargetDisplayName(string provider, string engine)
        => MonitoringProviders.IsApp(provider) ? AppChannelDefinition.TryGetPlatform(engine)?.DisplayName ?? engine
            : MonitoringProviders.IsWeb(provider) ? WebDisplayName(engine)
            : EngineDisplayName(engine);

    private static string WebDisplayName(string engine) => ModelCatalog.TryGet(engine)?.DisplayName ?? EngineDisplayName(engine);

    /// <summary>平台的 App 入口状态：<see cref="Enabled"/> 为是否有启用的 consumer_app 入口，<see cref="Reason"/> 为停用时登记的原因码。</summary>
    internal sealed record AppEntryState(bool Enabled, string? Reason);

    /// <summary>
    /// 读取每个平台的 consumer_app 入口状态（049 已执行时调用）。有任一启用的入口即可用；全部停用时取版本最高那条的原因码。
    /// 不读 collector_platforms.enabled：那是网页渠道的开关。
    /// </summary>
    internal static Task<IReadOnlyDictionary<string, AppEntryState>> AppEntryStatesAsync(MySqlConnection connection,
        CancellationToken cancellationToken, MySqlTransaction? transaction = null)
        => EntryStatesAsync(connection, AppChannelDefinition.CollectorChannel, cancellationToken, transaction);

    /// <summary>
    /// 读取每个平台的 consumer_web 入口状态（网页端目标的可用性，049 已执行时调用）：规则同 <see cref="AppEntryStatesAsync"/>。
    /// 不读 collector_platforms.enabled：那是旧桌面网页采集的开关。
    /// </summary>
    internal static Task<IReadOnlyDictionary<string, AppEntryState>> WebEntryStatesAsync(MySqlConnection connection,
        CancellationToken cancellationToken, MySqlTransaction? transaction = null)
        => EntryStatesAsync(connection, WebChannelDefinition.CollectorChannel, cancellationToken, transaction);

    private static async Task<IReadOnlyDictionary<string, AppEntryState>> EntryStatesAsync(MySqlConnection connection, string channel,
        CancellationToken cancellationToken, MySqlTransaction? transaction)
    {
        var rows = await Rows(connection, transaction, """
            SELECT e.platform_code, e.enabled, e.unavailable_reason FROM collector_platform_entries e
            WHERE e.channel = @channel ORDER BY e.platform_code, e.enabled DESC, e.version DESC;
            """, cancellationToken, ("@channel", channel));
        var states = new Dictionary<string, AppEntryState>(StringComparer.Ordinal);
        foreach (var row in rows)
            states.TryAdd(row[0], new AppEntryState(Bool(row[1]), row[2].Length == 0 ? null : row[2]));
        return states;
    }

    /// <summary>App 入口不可用的原因：有登记的原因码时返回原因码与中文说明，没有登记原因时为空。</summary>
    internal static CollectionTargetUnavailableReason? AppUnavailableReason(string? code) => code switch
    {
        null or "" => null,
        AppUnavailableReasons.ContentUnreadable => new(code, "App 内容无法读取"),
        AppUnavailableReasons.EmulatorRejected => new(code, "App 拒绝在模拟器上运行"),
        _ => new(code, "平台的 App 入口已停用"),
    };

    /// <summary>
    /// 目录里的一行 App 目标（design 3.3）：每个平台一行，固定 CN / zh-CN / app；频率可选全部五种（FixedFrequency 为空）。
    /// <paramref name="deepOffered"/> 为该平台的回答模式开关（迁移 075，collector_app_platform_states.answer_mode_control）：
    /// 为 true 时回答模式是 [fast, deep] 并带上深度思考加收的积分；为 false（默认，也是迁移 075 未执行时的取值）时只有快速回答、
    /// 不带加收积分，与引入深度思考之前的目录行相同。
    /// </summary>
    internal static CollectionTargetView AppCatalogRow(AppChannelPlatform platform, AppEntryState entry, bool deepOffered = false) =>
        new(null, AppChannelDefinition.Provider, platform.Code, platform.DisplayName, AppChannelDefinition.CaptureMode,
            AppChannelDefinition.EvidenceClass, AppChannelDefinition.Country, AppChannelDefinition.Locale, entry.Enabled,
            entry.Enabled ? "available" : "unavailable", "supported", "conditional", "conditional",
            CollectionIdentity.AppTargetKey(platform.Code), true,
            deepOffered ? AppChannelDefinition.SupportedAnswerModes : AppChannelDefinition.FastOnlyAnswerModes,
            AppChannelDefinition.DefaultAnswerMode, Channel: CollectionChannel.App, FixedFrequency: null,
            UnavailableReason: entry.Enabled ? null : AppUnavailableReason(entry.Reason),
            DeepThinkingExtraCredits: deepOffered ? AppChannelPricing.DeepThinkingSurcharge : null);

    /// <summary>网页入口不可用的原因：有登记的原因码时返回原因码与中文说明，没有登记原因时为空。</summary>
    internal static CollectionTargetUnavailableReason? WebUnavailableReason(string? code)
        => string.IsNullOrEmpty(code) ? null : new(code, "平台的网页入口已停用");

    /// <summary>
    /// 目录里的一行网页端目标：每个有 consumer_web 入口的国内平台一行（含文心），固定 CN / zh-CN / consumer_web，只有快速回答、
    /// 不带深度思考加收积分，频率可选三种（FixedFrequency 为空）。可用性只看 consumer_web 入口是否启用（不看旧桌面网页的
    /// collector_platforms.enabled），显示名取 <see cref="ModelCatalog"/>。
    /// </summary>
    internal static CollectionTargetView WebCatalogRow(string engine, AppEntryState entry) =>
        new(null, WebChannelDefinition.Provider, engine, WebDisplayName(engine), WebChannelDefinition.CaptureMode,
            WebChannelDefinition.EvidenceClass, WebChannelDefinition.Country, WebChannelDefinition.Locale, entry.Enabled,
            entry.Enabled ? "available" : "unavailable", "supported", "conditional", "conditional",
            CollectionIdentity.WebTargetKey(engine), true, WebChannelDefinition.SupportedAnswerModes, AnswerMode.Fast,
            Channel: CollectionChannel.Web, FixedFrequency: null,
            UnavailableReason: entry.Enabled ? null : WebUnavailableReason(entry.Reason));

    /// <summary>
    /// 给目录行或站点目标行补上渠道字段。渠道只由 Provider 推导。站点目标里的 App 行另外补上 App 的显示名（固定频率为空）、
    /// 可参与定时监控的标记，以及入口停用时的不可用状态与原因（<paramref name="appEntries"/> 为空表示 049 未执行）。
    /// <paramref name="appDeepPlatforms"/> 为已开放深度思考的 App 平台（平台开关为 1）：站点目标里这些平台的 App 行的回答模式为
    /// [fast, deep] 并带上加收的积分，与目录行一致；为空或不含该平台时这两项不变（只有快速回答，不带加收积分）。行自己的回答模式不在这里改。
    /// 站点目标里的网页端行（web_collector）补上 <see cref="ModelCatalog"/> 显示名、可参与定时监控的标记、只有快速回答（不带加收积分），
    /// 以及 consumer_web 入口停用时的不可用状态与原因（<paramref name="webEntries"/>）。
    /// 其他行除 <see cref="CollectionTargetView.Channel"/> 外不变。
    /// </summary>
    internal static CollectionTargetView WithChannel(CollectionTargetView row, IReadOnlyDictionary<string, AppEntryState>? appEntries = null,
        IReadOnlySet<string>? appDeepPlatforms = null, IReadOnlyDictionary<string, AppEntryState>? webEntries = null)
    {
        var channel = MonitoringProviders.Channel(row.Provider);
        if (row.TargetId is not null && MonitoringProviders.IsWeb(row.Provider))
        {
            var webEntry = webEntries?.GetValueOrDefault(row.Engine);
            var webUsable = webEntry is { Enabled: true };
            return row with
            {
                DisplayName = WebDisplayName(row.Engine),
                Availability = !row.Enabled ? row.Availability : webUsable ? "available" : "unavailable",
                SearchQueryCapability = "conditional",
                MonitoringEligible = true,
                Channel = channel,
                FixedFrequency = null,
                UnavailableReason = webUsable ? null : WebUnavailableReason(webEntry?.Reason),
                SupportedAnswerModes = WebChannelDefinition.SupportedAnswerModes,
                DefaultAnswerMode = AnswerMode.Fast,
                DeepThinkingExtraCredits = null,
            };
        }
        if (channel != CollectionChannel.App) return row with { Channel = channel };
        if (row.TargetId is null) return row with { Channel = channel };
        var entry = appEntries?.GetValueOrDefault(row.Engine);
        var usable = entry is { Enabled: true };
        var deepOffered = appDeepPlatforms?.Contains(row.Engine) == true;
        return row with
        {
            DisplayName = TargetDisplayName(row.Provider, row.Engine),
            Availability = !row.Enabled ? row.Availability : usable ? "available" : "unavailable",
            SearchQueryCapability = "conditional",
            MonitoringEligible = true,
            Channel = channel,
            FixedFrequency = null,
            UnavailableReason = usable ? null : AppUnavailableReason(entry?.Reason),
            SupportedAnswerModes = deepOffered ? AppChannelDefinition.SupportedAnswerModes : row.SupportedAnswerModes,
            DeepThinkingExtraCredits = deepOffered ? AppChannelPricing.DeepThinkingSurcharge : null,
        };
    }

    /// <summary>
    /// 目标目录。已在全系统禁用的模型（迁移 057）与已关闭渠道（迁移 060）的行都被剔除（进程内缓存 30 秒），对所有调用者一致
    /// （包括管理员的用户视角）；带租户时再剔除该租户生效套餐不含的模型（体验版不含国外大模型，见 <see cref="PlanModelRules"/>）。
    /// </summary>
    public async Task<IReadOnlyList<CollectionTargetView>> GetTargetCatalogAsync(CancellationToken cancellationToken = default,
        Guid? tenantId = null)
        => await TargetCatalogAsync(tenantId is { } tenant
            ? await ModelVisibilityStore.TenantExclusionAsync(database, tenant, cancellationToken)
            : await ModelVisibilityStore.ExclusionAsync(database, cancellationToken), cancellationToken, tenantId);

    /// <summary>
    /// 当前的排除判定（禁用模型 + 关闭渠道），不走缓存（写路径用它拆分请求，并原样传给 <see cref="ApplySiteTargetsAsync"/>，
    /// 保证校验与写入同一口径）。
    /// </summary>
    private async Task<CollectionExclusion> CurrentExclusionAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, cancellationToken);
    }

    /// <summary>
    /// 新启用被排除模型时的 400：全系统停用为 <see cref="ModelVisibilityRules.DisabledCode"/>，只因套餐不含为
    /// <see cref="PlanModelRules.NotIncludedCode"/>。
    /// </summary>
    internal static CollectorStoreException ModelDisabled(IEnumerable<string?> engines, CollectionExclusion? exclusion = null)
    {
        exclusion ??= CollectionExclusion.None;
        var list = engines.ToArray();
        return new(exclusion.ModelErrorCode(list), $"模型（{ModelVisibilityRules.DisplayNames(list)}）{exclusion.ModelReason(list)}，不能新启用。", 400);
    }

    /// <summary>
    /// 新启用被排除目标时的 400：模型已禁用优先报 <see cref="ModelVisibilityRules.DisabledCode"/>，否则报
    /// <see cref="CollectionChannelRules.DisabledCode"/>。
    /// </summary>
    internal static CollectorStoreException ExcludedError(IEnumerable<(string? Engine, string? Provider, string? Device)> refused, CollectionExclusion exclusion)
        => CollectionChannelRules.NewlyEnabledError(refused, exclusion)!;

    /// <summary>按给定的排除判定构造目标目录（剔除已禁用模型与已关闭渠道的行）。</summary>
    private async Task<IReadOnlyList<CollectionTargetView>> TargetCatalogAsync(CollectionExclusion exclusion,
        CancellationToken cancellationToken, Guid? tenantId)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var settings = await Row(connection, null, "SELECT enabled, api_url FROM cloro_provider_settings WHERE id = 1;",
            cancellationToken);
        // Calls use the 022 key pool, never the singleton api_key. The pool is read with the same summary as
        // GET /providers/cloro/keys/pool, so a pool with no selectable key (and none merely cooling down) makes the
        // Cloro engines unavailable here with the same reason the admin page shows.
        var pool = await CloroKeyPoolSchema.ExistsAsync(connection, null, cancellationToken)
            ? await CloroKeyPoolStore.ReadSummaryAsync(connection, null, cloroKeyPool?.Value.LowBalanceThreshold ?? 0m,
                cloroKeyPool?.Value.PoolLowBalanceWarning ?? 0m, cancellationToken)
            : ((CloroKeyPoolSummary Summary, int EnabledKeys)?)null;
        var cloroReason = CloroAvailabilityRules.CatalogReason(settings is not null && Bool(settings[0]),
            settings is not null && Uri.TryCreate(settings[1], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https",
            pool?.EnabledKeys ?? 0, pool?.Summary.UnavailableReason);
        var cloro = AnswerProviderDefinition.Cloro;
        var result = CloroEngines.Select(engine => new CollectionTargetView(null, "cloro", engine, engine,
            "scraped", "observed_surface", "US", "en-US", true, cloroReason is null ? "available" : "unavailable",
            "supported", "conditional", "conditional", MonitoringTargetKey("cloro", engine, "scraped", "US", "en-US"), true,
            cloro.SupportedAnswerModes, cloro.DefaultAnswerMode, UnavailableReason: cloroReason, Device: "desktop")).ToList();
        if (!exclusion.CloroAndroidDisabled && await DeviceSchema.IsMigratedAsync(connection, null, cancellationToken))
        {
            result = result.SelectMany(row => CloroDeviceRules.SupportsAndroid(row.Provider, row.Engine)
                ? new[] { row, row with { Device = "android",
                    TargetKey = MonitoringTargetKey(row.Provider, row.Engine, row.CaptureMode, row.Country, row.Locale, device: "android") } }
                : new[] { row }).ToList();
        }
        // Settings-backed API providers (doubao_api, deepseek_api) follow answer_provider_settings instead of the Cloro key pool.
        foreach (var definition in AnswerProviderDefinition.All.Where(d => d.Provider != AnswerProviderDefinition.Cloro.Provider))
        {
            var availability = await ResolveApiProviderAvailabilityAsync(providerSettings, definition, cancellationToken);
            result.AddRange(definition.Engines.Select(engine => ApiProviderCatalogRow(definition, engine, availability)));
        }
        var domestic = await Rows(connection, null, """
            SELECT p.code, p.display_name, p.enabled FROM collector_platforms p WHERE p.region = 'cn' ORDER BY p.code;
            """, cancellationToken);
        result.AddRange(domestic.Select(row => new CollectionTargetView(null, "domestic_collector", row[0], row[1],
            "consumer_web", "observed_surface", "CN", "zh-CN", Bool(row[2]), Bool(row[2]) ? "available" : "unavailable",
            "supported", "conditional", "unknown", MonitoringTargetKey("domestic_collector", row[0], "consumer_web", "CN", "zh-CN"), false,
            FastOnly, AnswerMode.Fast)));
        // App segment (049): one row per known platform that has a consumer_app entry, in AppChannelDefinition.Platforms order.
        // Before 049 the catalog has no App rows and is otherwise unchanged. The same holds for a tenant the App channel is
        // not open for (Collector:AppTenantIds / AppChannel:OpenToAllTenants, design 6.1) and for a call without a tenant.
        if (tenantId is { } tenant && AppOpen(tenant) && await AppChannelSchema.IsMigratedAsync(connection, null, cancellationToken))
        {
            var entries = await AppEntryStatesAsync(connection, cancellationToken);
            // 075: deep thinking is offered per platform, by its answer-mode switch. Every switch is off by default and before
            // 075 none can be read, so the rows are then the fast-only rows they were before.
            var deepPlatforms = await AppAnswerModeControl.ControlledPlatformsAsync(connection, null, cancellationToken);
            result.AddRange(AppChannelDefinition.Platforms.Where(platform => entries.ContainsKey(platform.Code))
                .Select(platform => AppCatalogRow(platform, entries[platform.Code], deepPlatforms.Contains(platform.Code))));
        }
        // Web segment (12-21-web-channel-monitoring): one row per known domestic platform (ernie included) that has a consumer_web
        // entry, for every tenant (no App open list). Needs 091 (which needs 060 / 090): the web switch it seeds (off) decides
        // visibility below; without 091 the catalog has no web rows.
        if (await WebChannelSchema.IsMigratedAsync(connection, null, cancellationToken))
        {
            var webEntries = await WebEntryStatesAsync(connection, cancellationToken);
            result.AddRange(WebChannelDefinition.Engines.Where(webEntries.ContainsKey).Select(engine => WebCatalogRow(engine, webEntries[engine])));
        }
        // 057: a model disabled system-wide is hidden on every channel (API, web, App). 060: a closed channel (domestic API
        // providers, App or web) is hidden as well; 062 adds a switch for mobile Cloro rows.
        return result.Where(row => !exclusion.IsExcluded(row.Engine, row.Provider, row.Device)).Select(row => WithChannel(row)).ToList();
    }

    public async Task<SiteTargetsView> GetSiteTargetsAsync(Guid tenantId, Guid siteId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await EnsureSiteExists(connection, null, tenantId, siteId, cancellationToken);
        var config = await Row(connection, null, "SELECT target_config_version FROM site_brand_settings WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        // Before 047 every target reads as the provider default mode with daily frequency (the pre-047 behaviour).
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, null, cancellationToken);
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, null, cancellationToken);
        var rows = await Rows(connection, null, $"""
            SELECT BIN_TO_UUID(id), provider, engine, capture_mode, country, locale, enabled,
                   {(migrated ? "answer_mode, frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d')" : "NULL, 'daily', NULL")}, {(deviceSchema ? "device" : "NULL")}
            FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
            ORDER BY provider, engine, country, locale{(migrated ? ", answer_mode" : "")}{(deviceSchema ? ", device" : "")};
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        // design 6.1: a tenant the App channel is not open for never sees App rows, even when such rows are stored.
        if (!AppOpen(tenantId)) rows.RemoveAll(row => MonitoringProviders.IsApp(row[1]));
        // 057 / 060: rows of a model disabled system-wide or of a closed channel are hidden but kept as stored; every save keeps
        // them (ApplySiteTargetsAsync).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        rows.RemoveAll(row => exclusion.IsExcluded(row[2], row[1], row[10]));
        // Before 048 every brand reads as an individual configuration (followsTeamDefault = false).
        var follows = await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken)
            && await Row(connection, null, "SELECT monitoring_follows_default FROM site_brand_settings WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
                cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())) is { } flag && Bool(flag[0]);
        // App rows also report whether the platform's App entry is usable; brands without App rows never run this query.
        var appEntries = rows.Any(row => MonitoringProviders.IsApp(row[1])) && await AppChannelSchema.IsMigratedAsync(connection, null, cancellationToken)
            ? await AppEntryStatesAsync(connection, cancellationToken)
            : null;
        // 075: platforms whose answer-mode switch is on offer deep thinking on their App rows, as in the catalog.
        var appDeepPlatforms = appEntries is null ? null
            : await AppAnswerModeControl.ControlledPlatformsAsync(connection, null, cancellationToken);
        // Web rows report whether the platform's consumer_web entry is usable; brands without web rows never run this query.
        var webEntries = rows.Any(row => MonitoringProviders.IsWeb(row[1])) && await AppChannelSchema.IsMigratedAsync(connection, null, cancellationToken)
            ? await WebEntryStatesAsync(connection, cancellationToken)
            : null;
        // Evidence class and display name follow the catalog row of the same provider/engine (Cloro rows are unchanged).
        // App rows are listed after every other row, then web rows, as in the catalog; the other rows keep their order.
        return new SiteTargetsView(uint.Parse(config![0]), rows.OrderBy(row => MonitoringProviders.IsApp(row[1]) ? 1 : MonitoringProviders.IsWeb(row[1]) ? 2 : 0).Select(row =>
        {
            var (supported, defaultMode) = AnswerModeCapabilities(row[1]);
            var stored = row[7].Length == 0 ? null : row[7];
            return WithChannel(new CollectionTargetView(Guid.Parse(row[0]), row[1], row[2], EngineDisplayName(row[2]), row[3],
                AnswerProviderDefinition.TryGet(row[1])?.EvidenceClass ?? "observed_surface", row[4], row[5], Bool(row[6]), Bool(row[6]) ? "available" : "disabled",
                "supported", "conditional", AnswerProviderDefinition.IsRegistered(row[1]) ? "conditional" : "unknown",
                MonitoringTargetKey(row[1], row[2], row[3], row[4], row[5], stored, row[10]),
                // Same rule as AutomaticMonitoringSelection.Targets: every registered API answer provider joins daily monitoring.
                AnswerProviderDefinition.IsRegistered(row[1]), supported, defaultMode,
                AnswerModeSchema.ParseStored(stored) ?? defaultMode,
                MonitoringFrequencyRules.TryParse(row[8], out var frequency) ? frequency : MonitoringFrequency.Daily,
                DateOnly.TryParseExact(row[9], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var anchor) ? anchor : null,
                Device: CloroDeviceRules.ViewDevice(row[1], row[10])),
                appEntries, appDeepPlatforms, webEntries);
        }).ToArray(), follows);
    }

    public async Task<SiteTargetsView> PutSiteTargetsAsync(Guid tenantId, Guid siteId,
        SiteTargetsWrite request, CancellationToken cancellationToken = default, bool markIndividual = false)
    {
        var normalized = ValidateSiteTargetsWrite(request);
        var appOpen = AppOpen(tenantId);
        // 057 / 060: one uncached read decides which request rows belong to a disabled model or a closed channel. Those rows are
        // never written (the stored row is kept as it is) and are only checked for being newly enabled (400 MODEL_DISABLED, or
        // CHANNEL_DISABLED, inside the transaction), so the catalog checks below run on the visible rows only, against a catalog
        // built from the same exclusion.
        var exclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var visible = normalized.Where(t => !exclusion.IsExcluded(t.Write.Engine, t.Write.Provider, t.Write.Device)).ToArray();
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        // App targets first: 400 for a tenant the App channel is not open for, 503 before 049, 400 with the reason when an
        // App target is newly enabled on a platform whose App entry is unavailable (one enabled before this save is kept).
        var appTargets = visible.Where(t => t.App).Select(t => (t.Write.Engine, t.Write.Enabled)).ToArray();
        EnsureAppTargetsAllowed(appTargets, catalog, appOpen,
            appOpen ? await EnabledAppEnginesIfNeededAsync(database, tenantId, siteId, appTargets, catalog, cancellationToken) : null);
        // Web targets (every tenant): 400 when a web target is newly enabled on a platform whose consumer_web entry is unavailable
        // (one enabled before this save is kept). Deep thinking was already refused by NormalizeWebTarget.
        var webTargets = visible.Where(t => t.Web).Select(t => (t.Write.Engine, t.Write.Enabled)).ToArray();
        EnsureWebTargetsAllowed(webTargets, catalog,
            await EnabledWebEnginesIfNeededAsync(database, tenantId, siteId, webTargets, catalog, cancellationToken));
        // Deep thinking on App targets: 503 before 075, 400 when it is newly switched on for a platform that does not offer it
        // (a target that was already deep before this save is kept). Requests without a deep App target read nothing here.
        await EnsureAppDeepAllowedAsync(database, DeepAppTargets(visible), catalog,
            connection => EnabledDeepAppEnginesAsync(connection, null, tenantId, siteId, cancellationToken), cancellationToken);
        foreach (var target in visible)
            if (!catalog.Any(c => c.Provider == target.Write.Provider && c.Engine == target.Write.Engine))
                throw Error("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await GeminiResultSchema.RequireAsync(connection, transaction, cancellationToken);
        if (normalized.Any(t => t.Write.Device is not null)) await DeviceSchema.RequireAsync(connection, transaction, cancellationToken);
        // Before 047 only the legacy shape (default mode, daily) can be written; anything else needs the new columns.
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        if (!migrated && normalized.Any(t => t.StoredMode is not null || t.Write.Frequency != MonitoringFrequency.Daily))
            throw AnswerModeSchema.Missing();
        // every_three_days needs the CHECKs of 055, and an App target with a frequency other than weekly the Worker released
        // with 055; every other frequency is written as before.
        await FrequencySchema.RequireForAsync(connection, transaction,
            normalized.Select(t => ((string?)t.Write.Provider, t.Write.Frequency)), cancellationToken);
        var site = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
        if (site[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区已归档。", 404);
        if (request.ExpectedVersion != uint.Parse(site[9])) throw Error("CONFIG_VERSION_CONFLICT", "Target 配置版本已变化。", 409);
        // Frequency anchors are local dates in the zone the monitoring slots use: the main plan's zone once it exists
        // (it does not follow later brand time-zone edits), otherwise the brand zone the plan will be created with.
        var today = BrandLocalDate(await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, transaction, tenantId, siteId,
            cancellationToken) ?? site[5], DateTimeOffset.UtcNow);
        await ApplySiteTargetsAsync(connection, transaction, tenantId, siteId, normalized, request.Scope, today, migrated, appOpen,
            exclusion, rejectNewlyEnabledHidden: true, cancellationToken);
        // A public save makes the brand an individual configuration; the internal first-monitoring write keeps the flag.
        if (markIndividual && await TeamMonitoringSchema.IsMigratedAsync(connection, transaction, cancellationToken))
            await Exec(connection, transaction, "UPDATE site_brand_settings SET monitoring_follows_default = 0 WHERE site_id = UUID_TO_BIN(@site);",
                cancellationToken, ("@site", siteId.ToString()));
        await transaction.CommitAsync(cancellationToken);
        await ReconcileNightAfterSaveAsync(tenantId, siteId, cancellationToken);
        return await GetSiteTargetsAsync(tenantId, siteId, cancellationToken);
    }

    // The retired night plan (old twice_daily second round) is disabled right away if it is still enabled; it is never created.
    // Best effort: the saved targets are committed, and the lazy reconcile before each slot and on
    // GET/POST prompt-monitoring repeats this, so a failure here is logged and never fails the save.
    private async Task ReconcileNightAfterSaveAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken)
    {
        try { await AutomaticMonitoringSelection.RetireNightScheduleAsync(database, tenantId, siteId, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "站点目标已保存，但停用凌晨监控计划失败，将在下一次监控计划检查时重试。site={SiteId}", siteId);
        }
        // The web plan follows web targets for every tenant (never behind the App open list). A save never starts monitoring
        // (starting: false): no new plan for a brand that does not monitor yet, no instant slot, no reservation.
        try { await WebMonitoringPlan.ReconcileAsync(database, tenantId, siteId, false, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "站点目标已保存，但网页端采集计划同步失败，将在下一次监控计划检查时重试。site={SiteId}", siteId);
        }
        // The App plan follows App targets the same way (design 4.1): for a brand that already monitors it is created when
        // the brand now has App targets; its snapshot is refreshed and its pause flag follows the main plan. Never creates
        // the main plan, a run or a reservation. Nothing is read or written for a tenant the App channel is not open for.
        if (!AppOpen(tenantId)) return;
        try { await AppMonitoringPlan.ReconcileAsync(database, tenantId, siteId, true, false, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "站点目标已保存，但 App 采集计划同步失败，将在下一次监控计划检查时重试。site={SiteId}", siteId);
        }
    }

    /// <summary>
    /// 站点目标的唯一写入路径（品牌保存、团队默认配置下发、恢复跟随都经过这里）：停用 scope 内未提交的行 → 逐项 upsert
    /// （锚点、monitoring_enabled_at 按 047 语义）→ 目标配置版本加 1。调用方已持有该品牌的行锁（LockSite）并完成校验；
    /// <paramref name="today"/> 为该品牌时隙时区（主计划时区，没有主计划时为品牌时区）的本地日期。
    /// <paramref name="appOpen"/> 为 false（租户未开放 App 渠道）时不停用任何 App 行：这些行对该租户不可见，请求里也不可能带着它们。
    /// 被排除的行（<paramref name="exclusion"/>：迁移 057 已禁用的模型、迁移 060 已关闭的渠道）对用户隐藏、原样保留：被省略时不停用，
    /// 请求里带上时也不写入；<paramref name="rejectNewlyEnabledHidden"/> 为 true（品牌公开保存）时，请求里新启用（保存前未启用）的这类行返回 400
    /// <see cref="ModelVisibilityRules.DisabledCode"/>（模型已禁用时优先）或 <see cref="CollectionChannelRules.DisabledCode"/>，
    /// 原本就启用的行被旧页面重放不算错误，并且保留的隐藏启用行计入 20 个目标的上限
    /// （<see cref="BrandHiddenLimitError"/>）；团队下发与恢复跟随为 false，静默略过，也不做品牌级的隐藏行上限检查（团队上限在团队保存时检查）。
    /// </summary>
    private async Task ApplySiteTargetsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        NormalizedSiteTarget[] normalized, SiteTargetsScope scope, DateOnly today, bool migrated, bool appOpen,
        CollectionExclusion exclusion, bool rejectNewlyEnabledHidden, CancellationToken cancellationToken)
    {
        // Keep pre-PUT enablement intact until the upserts decide activation boundaries.
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        var existing = await Rows(connection, transaction,
            $"SELECT target_key, provider, engine, enabled, {(deviceSchema ? "device" : "NULL")} FROM site_targets WHERE site_id=UUID_TO_BIN(@site) FOR UPDATE;",
            cancellationToken, ("@site", siteId.ToString()));
        var hidden = normalized.Where(t => exclusion.IsExcluded(t.Write.Engine, t.Write.Provider, t.Write.Device)).ToArray();
        if (hidden.Length > 0)
        {
            if (rejectNewlyEnabledHidden)
            {
                var newly = ModelVisibilityRules.NewlyEnabledHidden(hidden.Where(t => t.Write.Enabled).Select(t => t.Key),
                    existing.Where(row => Bool(row[3])).Select(row => row[0]), hidden.Select(t => t.Key).ToHashSet(StringComparer.Ordinal));
                if (newly.Count > 0)
                    throw ExcludedError(hidden.Where(t => newly.Contains(t.Key, StringComparer.Ordinal))
                        .Select(t => ((string?)t.Write.Engine, (string?)t.Write.Provider, t.Write.Device)), exclusion);
            }
            normalized = normalized.Where(t => !exclusion.IsExcluded(t.Write.Engine, t.Write.Provider, t.Write.Device)).ToArray();
        }
        // The kept hidden rows still belong to the brand's daily plan (the slots only drop them at run time), so the brand's own
        // public save counts them toward the 20-target limit. Team propagation and follow-default (rejectNewlyEnabledHidden =
        // false) never run this brand-level check: the team limit is enforced on the team save itself (kept hidden team cells
        // included), and a brand-level message there would point at a brand the user did not edit.
        if (rejectNewlyEnabledHidden && !exclusion.IsEmpty
            && BrandHiddenLimitError(normalized.Count(t => t.Eligible && t.Write.Enabled),
                existing.Count(row => exclusion.IsExcluded(row[2], row[1], row[4])
                    && AnswerProviderDefinition.IsRegistered(row[1]) && Bool(row[3]))) is { } tooLarge)
            throw tooLarge;
        var keys = normalized.Select(t => t.Key).ToArray();
        // scope=monitoring replaces API rows, App rows and web-channel rows; every other row (legacy domestic web collector) stays untouched.
        // App rows of a tenant the App channel is not open for are invisible to it and are left exactly as stored.
        // Rows of a model disabled system-wide or of a closed channel are hidden from the user and are left exactly as stored as well.
        foreach (var omitted in existing.Where(row => !keys.Contains(row[0], StringComparer.Ordinal)
                     && (scope == SiteTargetsScope.All || MonitoringProviders.IsEligible(row[1]))
                     && (appOpen || !MonitoringProviders.IsApp(row[1]))
                     && !exclusion.IsExcluded(row[2], row[1], row[4])))
            await Exec(connection, transaction, "UPDATE site_targets SET enabled = FALSE, updated_at = UTC_TIMESTAMP(6) WHERE site_id = UUID_TO_BIN(@site) AND target_key=@key;",
                cancellationToken, ("@site", siteId.ToString()), ("@key", omitted[0]));
        foreach (var target in normalized)
        {
            var write = target.Write;
            // A newly enabled App target is anchored to the enabling day like an API target (11-27-app-first-cycle-now): its
            // first cycle starts at once through an instant slot of the App plan and runs to the target's next due App slot on a
            // later date (weekly: the same weekday's main round next week), after which the regular slots of its frequency take over. The SQL below only takes this value when the
            // target is newly enabled, so re-saving an enabled App target keeps its anchor.
            var anchor = today;
            (string, object?)[] parameters = [("@id", Guid.NewGuid().ToString()), ("@tenant", tenantId.ToString()),
                ("@site", siteId.ToString()), ("@provider", write.Provider), ("@engine", write.Engine),
                ("@capture", write.CaptureMode), ("@country", write.Country), ("@locale", write.Locale),
                ("@key", target.Key), ("@enabled", write.Enabled), ("@mode", target.StoredMode),
                ("@device", write.Device), ("@frequency", MonitoringFrequencyRules.ToStorage(write.Frequency)), ("@today", anchor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))];
            // ON DUPLICATE KEY UPDATE assigns left to right, so the anchor and the activation boundary read the old
            // enabled / frequency before they are overwritten. The anchor moves to today when the target is newly enabled
            // or its frequency changes to an anchored one (MonitoringFrequencyRules.IsAnchored: every_three_days / weekly);
            // otherwise it is kept (daily ignores it). A stored legacy value is compared as what it reads as (every_other_day →
            // every_three_days keeps its anchor, as migration 088 does), so re-saving such a row before 088 does not move the anchor.
            // The answer mode of an App target is an attribute of the row (its key has no mode segment), so a save that only
            // switches deep thinking on or off lands on the existing row and has to write it; for every other provider the mode
            // is part of the key, the row found always has the same mode, and it is left untouched.
            await Exec(connection, transaction, migrated
                ? $"""
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale,
                    target_key, enabled, monitoring_enabled_at, answer_mode, frequency, frequency_anchor{(deviceSchema ? ", device" : "")}, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @provider, @engine, @capture,
                    @country, @locale, @key, @enabled, IF(@enabled, UTC_TIMESTAMP(6), NULL), @mode, @frequency,
                    IF(@enabled, @today, NULL){(deviceSchema ? ", @device" : "")}, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE
                    frequency_anchor = IF((NOT enabled AND VALUES(enabled))
                        OR (VALUES(frequency) IN ({AnchoredFrequenciesSql}) AND {CurrentFrequencySql("frequency")} <> VALUES(frequency)),
                        VALUES(frequency_anchor), frequency_anchor),
                    monitoring_enabled_at = IF(NOT enabled AND VALUES(enabled), UTC_TIMESTAMP(6), monitoring_enabled_at),
                    answer_mode = IF(provider = '{AppChannelDefinition.Provider}', VALUES(answer_mode), answer_mode),
                    enabled = VALUES(enabled), frequency = VALUES(frequency), updated_at = UTC_TIMESTAMP(6);
                """
                : """
                INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale,
                    target_key, enabled, monitoring_enabled_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @provider, @engine, @capture,
                    @country, @locale, @key, @enabled, IF(@enabled, UTC_TIMESTAMP(6), NULL), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE monitoring_enabled_at = IF(NOT enabled AND VALUES(enabled), UTC_TIMESTAMP(6), monitoring_enabled_at),
                    enabled = VALUES(enabled), updated_at = UTC_TIMESTAMP(6);
                """, cancellationToken, migrated ? parameters : parameters[..10]);
        }
        var previousTargets = existing
            .Where(row => Bool(row[3]) && AnswerProviderDefinition.IsRegistered(row[1]) && !exclusion.IsExcluded(row[2], row[1], row[4]))
            .Select(row => new ScopeTarget(row[0], row[1], row[2], CloroDeviceRules.Normalize(row[4])));
        var nextTargets = normalized.Where(t => t.Eligible && t.Write.Enabled)
            .Select(t => new ScopeTarget(t.Key, t.Write.Provider, t.Write.Engine, t.Write.Device));
        var changes = ScopeTargetChanges(previousTargets, nextTargets);
        if (changes.Count > 0 && await PromptTargetScopeSchema.IsMigratedAsync(connection, transaction, cancellationToken))
        {
            foreach (var change in changes)
            {
                if (change.Removed.Length != 1 || change.Added.Length != 1)
                {
                    logger?.LogInformation("提问平台范围未迁移。租户 {TenantId} 品牌 {SiteId} Provider {Provider} 引擎 {Engine} 设备 {Device} 旧键数 {Removed} 新键数 {Added}",
                        tenantId, siteId, change.Provider, change.Engine, change.Device, change.Removed.Length, change.Added.Length);
                    continue;
                }
                // A re-enabled target may already have a scope row. Keep one row and preserve its creation time.
                await Exec(connection, transaction, """
                    INSERT IGNORE INTO prompt_target_scopes (tenant_id, site_id, prompt_id, target_key, created_at)
                    SELECT tenant_id, site_id, prompt_id, @new, created_at FROM prompt_target_scopes
                    WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND target_key=@old;
                    DELETE FROM prompt_target_scopes
                    WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND target_key=@old;
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()),
                    ("@old", change.Removed[0]), ("@new", change.Added[0]));
            }
        }
        // Every PUT (enable/disable, mode or frequency change) bumps the target config version; the daily plan is
        // reconciled lazily before each slot and on GET/POST prompt-monitoring, exactly as before.
        await Exec(connection, transaction, "UPDATE site_brand_settings SET target_config_version = target_config_version + 1, updated_at = UTC_TIMESTAMP(6) WHERE site_id = UUID_TO_BIN(@site);",
            cancellationToken, ("@site", siteId.ToString()));
    }

    internal sealed record ScopeTarget(string Key, string Provider, string Engine, string? Device);
    internal sealed record ScopeTargetChange(string Provider, string Engine, string? Device, string[] Removed, string[] Added);

    /// <summary>按同一平台和设备比较保存前后启用的可见 API 键，仅返回有旧键退出的组；组内一进一出才有明确的替换关系。</summary>
    internal static IReadOnlyList<ScopeTargetChange> ScopeTargetChanges(IEnumerable<ScopeTarget> previous, IEnumerable<ScopeTarget> next)
    {
        var before = previous.ToHashSet();
        var after = next.ToHashSet();
        var added = after.Except(before).ToLookup(t => (t.Provider, t.Engine, t.Device), t => t.Key);
        return before.Except(after).GroupBy(t => (t.Provider, t.Engine, t.Device), t => t.Key)
            .Select(group => new ScopeTargetChange(group.Key.Provider, group.Key.Engine, group.Key.Device,
                group.ToArray(), added[group.Key].ToArray())).ToArray();
    }

    /// <summary>
    /// 品牌公开保存的 20 个目标上限（含隐藏行）：<paramref name="hiddenEnabled"/> 个已在全系统停用、隐藏但仍启用的 API 目标
    /// 与 <paramref name="visibleEnabled"/> 个请求中启用的可监控目标合计超过 20 个时返回 400 MONITORING_TOO_LARGE；没有隐藏行时为空
    /// （只有请求本身超限由 <see cref="ValidateSiteTargetsWrite"/> 报告）。只用于品牌自己的保存，团队下发与恢复跟随不调用。
    /// </summary>
    internal static CollectorStoreException? BrandHiddenLimitError(int visibleEnabled, int hiddenEnabled)
        => hiddenEnabled > 0 && visibleEnabled + hiddenEnabled > MonitoringMatrix.MaxTargets
            ? Error("MONITORING_TOO_LARGE",
                $"每日监控最多启用 {MonitoringMatrix.MaxTargets} 个目标（含 {hiddenEnabled} 个因模型停用或渠道关闭而暂时隐藏、仍保留的目标）。", 400)
            : null;

    /// <summary>
    /// 有锚点的频率的 SQL 字面量列表（<c>'every_three_days', 'weekly'</c>），由
    /// <see cref="MonitoringFrequencyRules.IsAnchored"/> 生成，与预估的锚点推算同一处定义。取值是固定的存储字符串，不含用户输入。
    /// </summary>
    internal static string AnchoredFrequenciesSql
        => string.Join(", ", MonitoringFrequencyRules.All.Where(MonitoringFrequencyRules.IsAnchored)
            .Select(f => $"'{MonitoringFrequencyRules.ToStorage(f)}'"));

    /// <summary>
    /// 把存储的频率列按 <see cref="MonitoringFrequencyRules.TryParse"/> 的旧值映射折算成当前取值的 SQL 表达式
    /// （<c>twice_daily</c> → <c>daily</c>，<c>every_other_day</c> → <c>every_three_days</c>，其他原样）。迁移 088 之前的库里，
    /// 判断「频率是否变化」时用它，避免读出来是同一频率的旧行在重新保存时被当作改了频率。
    /// </summary>
    /// <param name="column">频率列（固定的列名，不含用户输入）。</param>
    internal static string CurrentFrequencySql(string column)
        => $"CASE {column} WHEN '{MonitoringFrequencyRules.LegacyTwiceDaily}' THEN '{MonitoringFrequencyRules.ToStorage(MonitoringFrequency.Daily)}' "
           + $"WHEN '{MonitoringFrequencyRules.LegacyEveryOtherDay}' THEN '{MonitoringFrequencyRules.ToStorage(MonitoringFrequency.EveryThreeDays)}' ELSE {column} END";

    /// <summary>品牌时区的当地日期；时区无效时退回 Asia/Shanghai（与团队汇总的默认时区一致）。</summary>
    internal static DateOnly BrandLocalDate(string? timeZone, DateTimeOffset utcNow)
    {
        TimeZoneInfo zone;
        try { zone = CollectionScheduleCalendar.ParseTimeZone(timeZone ?? ""); }
        catch (CollectorStoreException) { zone = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai"); }
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, zone).DateTime);
    }

    private sealed record FrozenPrompt(Guid PromptId, Guid VersionId);
    private sealed record FrozenSelection(Guid[] PromptIds, FrozenPrompt[] PromptVersions, SiteTargetWrite[] Targets, int SampleCount);

    private static async Task<(FrozenSelection Frozen, uint ConfigVersion, uint TargetConfigVersion)> ResolveSelection(MySqlConnection connection,
        MySqlTransaction transaction, Guid tenantId, Guid siteId, CollectionSelection selection, CancellationToken cancellationToken)
    {
        if (selection.SampleCount is < 1 or > 10) throw Error("INVALID_SAMPLE_COUNT", "sampleCount 必须为 1–10。", 400);
        if ((selection.PromptIds?.Count ?? 0) + (selection.TagIds?.Count ?? 0) == 0)
            throw Error("PROMPTS_REQUIRED", "请选择 Prompt ID 或标签。", 400);
        if (selection.TargetIds is not { Count: > 0 and <= 20 })
            throw Error("TARGETS_REQUIRED", "请选择 1–20 个已启用 Target。", 400);
        if (selection.TargetIds.Distinct().Count() != selection.TargetIds.Count)
            throw Error("DUPLICATE_TARGET", "同一 Target ID 不可重复。", 400);
        var site = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
        if (site[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区已归档。", 404);
        var promptIds = new HashSet<Guid>(selection.PromptIds ?? []);
        if (promptIds.Contains(Guid.Empty)) throw Error("INVALID_PROMPT", "Prompt ID 无效。", 400);
        foreach (var tagId in (selection.TagIds ?? []).Distinct())
        {
            var tag = await Row(connection, transaction, "SELECT status FROM tags WHERE site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@tag);",
                cancellationToken, ("@site", siteId.ToString()), ("@tag", tagId.ToString()));
            if (tag is null || tag[0] != "active") throw Error("RESOURCE_NOT_FOUND", "标签不存在或已归档。", 404);
            var tagged = await Rows(connection, transaction, """
                SELECT BIN_TO_UUID(p.id) FROM prompts p JOIN prompt_version_tags pvt ON pvt.prompt_version_id = p.current_version_id
                WHERE p.site_id = UUID_TO_BIN(@site) AND pvt.tag_id = UUID_TO_BIN(@tag) AND p.enabled = TRUE AND p.archived_at IS NULL;
                """, cancellationToken, ("@site", siteId.ToString()), ("@tag", tagId.ToString()));
            foreach (var row in tagged) promptIds.Add(Guid.Parse(row[0]));
        }
        if (promptIds.Count is < 1 or > 200) throw Error("INVALID_PROMPTS", "有效 Prompt 必须为 1–200 个。", 400);
        var frozenPrompts = new List<FrozenPrompt>();
        foreach (var promptId in promptIds.Order())
        {
            var row = await Row(connection, transaction, """
                SELECT BIN_TO_UUID(current_version_id), enabled, archived_at FROM prompts
                WHERE site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@prompt) FOR SHARE;
                """, cancellationToken, ("@site", siteId.ToString()), ("@prompt", promptId.ToString()));
            if (row is null || !Bool(row[1]) || row[2].Length > 0 || row[0].Length == 0)
                throw Error("RESOURCE_NOT_FOUND", "Prompt 不存在、未启用或已归档。", 404);
            frozenPrompts.Add(new FrozenPrompt(promptId, Guid.Parse(row[0])));
        }
        var targets = new List<SiteTargetWrite>();
        // A non-default mode is part of the target identity (deep and fast of one engine are two targets).
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        foreach (var targetId in selection.TargetIds.Distinct())
        {
            var row = await Row(connection, transaction, $"""
                SELECT provider, engine, capture_mode, country, locale, enabled, {(migrated ? "answer_mode" : "NULL")}, {(deviceSchema ? "device" : "NULL")} FROM site_targets
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@target) FOR SHARE;
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()),
                ("@target", targetId.ToString()));
            if (row is null || !Bool(row[5])) throw Error("RESOURCE_NOT_FOUND", "Target 不存在或未启用。", 404);
            // App targets are only expanded by the App plans: an explicit App target is refused, never silently dropped.
            if (MonitoringProviders.IsApp(row[0])) throw Error(AppChannelDefinition.TargetNotAllowedCode, AppChannelDefinition.TargetNotAllowedMessage, 400);
            if (!AnswerProviderDefinition.IsRegistered(row[0])) throw Error("TARGET_NOT_ALLOWED", "新编排仅支持 API 回答 Provider（Cloro、豆包）Target。", 400);
            targets.Add(new SiteTargetWrite(row[0], row[1], row[2], row[3], row[4], AnswerMode: AnswerModeSchema.ParseStored(row[6]), Device: CloroDeviceRules.Normalize(row[7])));
        }
        if (targets.Select(SelectionTargetKey).Distinct().Count() != targets.Count)
            throw Error("DUPLICATE_TARGET", "同一 Target 不可重复。", 400);
        if (promptIds.Count * targets.Count * selection.SampleCount > 1000)
            throw Error("RUN_TOO_LARGE", "一批最多 1000 个 Check。", 400);
        // The mode is the last sort key, so selections without non-default modes keep their historical order.
        return (new FrozenSelection(promptIds.Order().ToArray(), frozenPrompts.ToArray(),
            targets.OrderBy(t => t.Engine, StringComparer.Ordinal).ThenBy(t => t.Country, StringComparer.Ordinal)
                .ThenBy(t => t.Locale, StringComparer.Ordinal)
                .ThenBy(t => t.AnswerMode is { } mode ? AnswerModeRules.ToStorage(mode) : "", StringComparer.Ordinal)
                .ThenBy(t => t.Device, StringComparer.Ordinal).ToArray(),
            selection.SampleCount), uint.Parse(site[6]), uint.Parse(site[9]));
    }

    /// <summary>
    /// 采集预览不能冻结已在全系统停用的模型：<paramref name="targets"/> 中有属于 <paramref name="disabled"/> 的目标时返回 400
    /// <see cref="ModelVisibilityRules.DisabledCode"/>（列出这些模型），否则为空。
    /// </summary>
    internal static CollectorStoreException? PreviewDisabledError(IEnumerable<SiteTargetWrite> targets, IReadOnlySet<string> disabled)
        => PreviewExcludedError(targets, CollectionExclusion.FromEngines(disabled));

    /// <summary>
    /// 采集预览不能冻结被排除的目标：<paramref name="targets"/> 中有已禁用模型的目标时返回 400 <see cref="ModelVisibilityRules.DisabledCode"/>
    /// （列出这些模型，优先），否则有已关闭渠道的目标时返回 400 <see cref="CollectionChannelRules.DisabledCode"/>（列出渠道），都没有时为空。
    /// </summary>
    internal static CollectorStoreException? PreviewExcludedError(IEnumerable<SiteTargetWrite> targets, CollectionExclusion exclusion)
    {
        var all = targets.ToArray();
        var engines = all.Where(t => exclusion.IsModelDisabled(t.Engine)).Select(t => (string?)t.Engine).ToArray();
        if (engines.Length > 0)
            return new(exclusion.ModelErrorCode(engines),
                $"所选目标中的模型（{ModelVisibilityRules.DisplayNames(engines)}）{exclusion.ModelReason(engines)}，不能加入采集预览；请取消选择这些目标后重新预览。", 400);
        var providers = all.Where(t => exclusion.IsTargetChannelDisabled(t.Provider, t.Engine, t.Device))
            .Select(t => ((string?)t.Provider, t.Device)).ToArray();
        return providers.Length == 0 ? null
            : new(CollectionChannelRules.DisabledCode,
                $"所选目标中的采集渠道（{CollectionChannelRules.DisplayNames(providers)}）已在全系统关闭，不能加入采集预览；请取消选择这些目标后重新预览。", 400);
    }

    public async Task<CollectionPreviewView> CreatePreviewAsync(Guid tenantId, Guid siteId, CollectionSelection selection,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var (frozen, version, targetVersion) = await ResolveSelection(connection, transaction, tenantId, siteId, selection, cancellationToken);
        // 057 / 060: a preview is frozen as a whole and a run from it can never drop a target, so a target of a model disabled
        // system-wide or of a closed channel (uncached read, same transaction) is refused here instead of being frozen into a
        // preview that cannot run.
        if (PreviewExcludedError(frozen.Targets,
                await ModelVisibilityStore.ReadTenantExclusionAsync(connection, transaction, tenantId, cancellationToken)) is { } excluded)
            throw excluded;
        var cloroTargets = frozen.Targets.Select(SelectionTarget).ToArray();
        var hash = CollectionIdentity.SelectionHash(frozen.PromptIds, cloroTargets, frozen.SampleCount);
        var previewId = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(10);
        var expected = frozen.PromptIds.Length * frozen.Targets.Length * frozen.SampleCount;
        await Exec(connection, transaction, """
            INSERT INTO collection_previews (id, tenant_id, site_id, selection_hash, selection_snapshot,
                subject_config_version, target_config_version, expected_checks, expires_at, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @hash, @snapshot,
                @version, @target_version, @expected, @expires, UTC_TIMESTAMP(6));
            """, cancellationToken, ("@id", previewId.ToString()), ("@tenant", tenantId.ToString()),
            ("@site", siteId.ToString()), ("@hash", hash), ("@snapshot", JsonSerializer.Serialize(frozen,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })),
            ("@version", version), ("@target_version", targetVersion), ("@expected", expected), ("@expires", expires.UtcDateTime));
        await transaction.CommitAsync(cancellationToken);
        var catalog = await GetTargetCatalogAsync(cancellationToken, tenantId);
        var available = frozen.Targets.All(t => catalog.Any(c => c.Provider == t.Provider && c.Engine == t.Engine && c.Availability == "available"));
        // A run created from this preview reserves the same amount: checks × the monitoring unit price.
        return new CollectionPreviewView(previewId, siteId, frozen.PromptIds, frozen.Targets, frozen.SampleCount,
            expected, expected, PromptMonitoringPricing.Estimate((long)expected), available ? "available" : "unavailable", version, expires, targetVersion);
    }

    public async Task<(IReadOnlyList<Guid> PromptIds, IReadOnlyList<CloroVisibilityTarget> Targets, int SampleCount)> ResolveRunAsync(
        Guid tenantId, Guid siteId, CollectionSelection selection, Guid? previewId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        FrozenSelection frozen;
        if (previewId is { } id)
        {
            if (selection.PromptIds is { Count: > 0 } || selection.TagIds is { Count: > 0 }
                || selection.TargetIds is { Count: > 0 } || selection.SampleCount != 1)
                throw Error("PREVIEW_SELECTION_CONFLICT", "提供 previewId 时不要重复指定选择条件。", 400);
            var site = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
            var row = await Row(connection, transaction, """
                SELECT selection_snapshot, subject_config_version, target_config_version, expires_at FROM collection_previews
                WHERE id = UUID_TO_BIN(@id) AND tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) FOR SHARE;
                """, cancellationToken, ("@id", id.ToString()), ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
            if (row is null || uint.Parse(row[1]) != uint.Parse(site[6]) || uint.Parse(row[2]) != uint.Parse(site[9])
                || Utc(row[3]) <= DateTimeOffset.UtcNow)
                throw Error("PREVIEW_EXPIRED", "预览已过期或配置已变化。", 409);
            frozen = JsonSerializer.Deserialize<FrozenSelection>(row[0], new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            if (frozen is null) throw Error("PREVIEW_EXPIRED", "预览数据不可用。", 409);
            // Previews cannot freeze an App target (ResolveSelection refuses it); a snapshot that names one is refused as well.
            if (frozen.Targets.Any(t => MonitoringProviders.IsApp(t?.Provider)))
                throw Error(AppChannelDefinition.TargetNotAllowedCode, AppChannelDefinition.TargetNotAllowedMessage, 400);
        }
        else (frozen, _, _) = await ResolveSelection(connection, transaction, tenantId, siteId, selection, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (frozen.PromptIds, frozen.Targets.Select(SelectionTarget).ToArray(), frozen.SampleCount);
    }

    // Stored site-target rows carry the non-default mode (or none); the default folds to null so hashes stay unchanged.
    private static CloroVisibilityTarget SelectionTarget(SiteTargetWrite target)
        => AnswerModeRules.Normalize(new CloroVisibilityTarget(target.Provider, target.Engine, target.Locale, target.Country, "{}",
            target.AnswerMode is { } mode ? AnswerModeRules.ToStorage(mode) : null, CloroDeviceRules.Normalize(target.Device)));

    private static string SelectionTargetKey(SiteTargetWrite target) => CollectionIdentity.TargetKey(SelectionTarget(target));
}
