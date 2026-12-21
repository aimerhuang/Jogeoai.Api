using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 团队默认监控配置（048）：读取、保存并下发到跟随品牌、恢复跟随、物化（预估与首次开启监控）。
/// 继承在写入时完成——下发把团队单元格物化为各品牌的 site_targets，并且只经过 <see cref="ApplySiteTargetsAsync"/>；
/// Worker 与时隙展开仍只读 site_targets。锁顺序：tenants → sites（按 site_id）→ site_targets。
/// 有效团队默认配置 = 已保存的配置 ?? 主品牌（团队内最早创建的启用品牌）当前启用的监控单元格 ?? 系统基线；读取、恢复跟随与
/// 首次开启监控的物化都用同一口径（<see cref="ReadTeamDefaultAsync"/>）。
/// </summary>
public sealed partial class ManagementStore
{
    /// <summary>
    /// 校验后的团队单元格：<see cref="StoredMode"/> 为折叠后的模式（与 Provider 默认模式相同时为空，对应
    /// tenant_monitoring_default_cells.answer_mode 空串与 site_targets.answer_mode IS NULL），<see cref="Mode"/> 为解析后的模式。
    /// </summary>
    internal sealed record NormalizedTeamCell(string Provider, string Engine, string? StoredMode, AnswerMode Mode, MonitoringFrequency Frequency, string? Device = null)
    {
        internal string Signature => TeamMonitoringRules.Signature(Provider, Engine, StoredMode, Frequency, Device);
    }

    /// <summary>品牌已有的站点目标行（物化时沿用其地区）。</summary>
    internal sealed record ExistingTargetRow(string Provider, string Engine, string Country, string Locale, bool Enabled, string? Device = null);

    /// <summary>
    /// 团队单元格的纯函数校验（与品牌目标保存同一套 Provider / 引擎 / 回答模式 / 频率规则）：为空 400 MONITORING_TARGETS_REQUIRED；
    /// 超过 20 个 400 MONITORING_TOO_LARGE（<paramref name="enforceMonitoringLimit"/> 为 false 时不检查，用于影响预估）；
    /// 非可监控 Provider 或引擎不属于 Provider 400 TARGET_NOT_ALLOWED；同一 provider + engine + 模式重复 400 DUPLICATE_TARGET。
    /// App 单元格（app_collector，三种频率任一）不计入 20 个与 30 个的上限，另有上限：App 平台数。App 单元格的回答模式是它的属性
    /// （fast 或 deep，deep 表示开启深度思考），每个平台仍然只能有一个 App 单元格：同一平台的 fast 与 deep 同时提交是 DUPLICATE_TARGET。
    /// 平台是否开放深度思考需要目录，见 <see cref="EnsureAppDeepAllowed"/>。
    /// 网页端单元格（web_collector，三种频率任一、只有快速回答，deep 返回 400 ANSWER_MODE_UNSUPPORTED）同样不计入 20 个与 30 个的上限，
    /// 另有上限：网页平台数，每个平台只能有一个网页端单元格。
    /// </summary>
    internal static NormalizedTeamCell[] ValidateTeamCells(IReadOnlyList<TeamMonitoringCellWrite>? cells, bool enforceMonitoringLimit = true)
    {
        if (cells is null || cells.Count == 0)
            throw Error("MONITORING_TARGETS_REQUIRED", "团队默认监控配置至少需要 1 个单元格。", 400);
        // App and web cells do not take any of the 20 daily-monitoring cells; they are capped by the number of platforms instead.
        var appCount = cells.Count(c => MonitoringProviders.IsApp(c?.Provider));
        var webCount = cells.Count(c => MonitoringProviders.IsWeb(c?.Provider));
        if (enforceMonitoringLimit && cells.Count - appCount - webCount > MonitoringMatrix.MaxTargets)
            throw Error("MONITORING_TOO_LARGE", $"团队默认监控配置最多 {MonitoringMatrix.MaxTargets} 个单元格（同一模型的两种回答模式计为 2 个）。", 400);
        if (cells.Count - appCount - webCount > 30) throw Error("INVALID_TARGETS", "单元格最多 30 个。", 400);
        if (appCount > AppChannelDefinition.Platforms.Count)
            throw Error("INVALID_TARGETS", $"App 单元格最多 {AppChannelDefinition.Platforms.Count} 个（每个平台一个）。", 400);
        if (webCount > WebChannelDefinition.Engines.Count)
            throw Error("INVALID_TARGETS", $"网页端单元格最多 {WebChannelDefinition.Engines.Count} 个（每个平台一个）。", 400);
        var result = new List<NormalizedTeamCell>(cells.Count);
        foreach (var cell in cells)
        {
            if (cell is null) throw Error("INVALID_TARGETS", "单元格不能为空。", 400);
            if (MonitoringProviders.IsApp(cell.Provider))
            {
                // An App cell is the App target on its fixed surface (CN / zh-CN / app): any of the three frequencies, fast
                // (stored as the empty default) or deep thinking (stored as "deep").
                var app = NormalizeTarget(new SiteTargetWrite(AppChannelDefinition.Provider, cell.Engine, AppChannelDefinition.CaptureMode,
                    AppChannelDefinition.Country, AppChannelDefinition.Locale, true, cell.AnswerMode, cell.Frequency, cell.Device));
                result.Add(new(app.Write.Provider, app.Write.Engine, app.StoredMode,
                    app.Write.AnswerMode ?? AppChannelDefinition.DefaultAnswerMode, app.Write.Frequency));
                continue;
            }
            if (MonitoringProviders.IsWeb(cell.Provider))
            {
                // A web cell is the web target on its fixed surface (CN / zh-CN / consumer_web): any of the three frequencies, fast only.
                var web = NormalizeTarget(new SiteTargetWrite(WebChannelDefinition.Provider, cell.Engine, WebChannelDefinition.CaptureMode,
                    WebChannelDefinition.Country, WebChannelDefinition.Locale, true, cell.AnswerMode, cell.Frequency, cell.Device));
                result.Add(new(web.Write.Provider, web.Write.Engine, null, AnswerMode.Fast, web.Write.Frequency));
                continue;
            }
            var definition = AnswerProviderDefinition.TryGet(cell.Provider)
                ?? throw Error("TARGET_NOT_ALLOWED", "团队默认监控配置只能包含可参与每日监控的模型。", 400);
            // The same normalization as a site target on the provider's default surface: engine, mode and frequency rules.
            var normalized = NormalizeTarget(new SiteTargetWrite(definition.Provider, cell.Engine, definition.CaptureMode,
                definition.DefaultCountry, definition.DefaultLocale, true, cell.AnswerMode, cell.Frequency, cell.Device));
            result.Add(new(normalized.Write.Provider, normalized.Write.Engine, normalized.StoredMode,
                AnswerModeSchema.ParseStored(normalized.StoredMode) ?? definition.DefaultAnswerMode, normalized.Write.Frequency, normalized.Write.Device));
        }
        // One App / web cell per platform: an App cell's mode is an attribute of the cell, so fast and deep of one platform are the same cell.
        if (result.Select(c => (c.Provider, c.Engine, MonitoringProviders.IsPlatformChannel(c.Provider) ? null : c.StoredMode, c.Device)).Distinct().Count() != result.Count)
            throw Error("DUPLICATE_TARGET", "同一模型、设备和回答模式不可重复（App 与网页端每个平台只能有一个单元格）。", 400);
        return result.ToArray();
    }

    /// <summary>
    /// 把团队单元格物化为某个品牌的站点目标（design §4.2）：品牌已有同 provider + engine 的行时沿用其国家 / 语言（优先启用的行，
    /// 同一设备优先，再按国家、语言排序取第一行）；没有时 Cloro 取目录国家 + 品牌语言，其他 Provider 取其默认国家 / 语言。固定地区的 Provider
    /// （豆包、DeepSeek、PackyAPI）始终取其固定地区。结果全部启用，按单元格顺序排列。
    /// App 单元格固定为 CN / zh-CN / app，不取品牌的地区和语言；目录里该平台的 App 入口已不可用时跳过该单元格，
    /// 除非品牌已经启用了它（<paramref name="enabledAppEngines"/>，design 3.4：已启用的目标保留）。
    /// App 单元格带着自己的回答模式下发。深度的单元格遇到目录里未开放深度思考的平台（单元格保存之后平台开关被关闭）时，
    /// 只有已经启用且为深度的品牌（<paramref name="deepAppEngines"/>）保持深度，其他品牌按快速回答下发：
    /// 与品牌保存同一条规则——未开放的平台从不新开启深度，已经是深度的保留。
    /// 网页端单元格固定为 CN / zh-CN / consumer_web、快速回答；目录里该平台的网页入口不可用时跳过，除非品牌已经启用了它
    /// （<paramref name="enabledWebEngines"/>）。网页端面向全部租户，不经过 App 开放过滤。
    /// </summary>
    internal static SiteTargetWrite[] MaterializeCells(IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<ExistingTargetRow> existing,
        string brandLocale, IReadOnlyList<CollectionTargetView>? catalog, IReadOnlySet<string>? enabledAppEngines = null,
        IReadOnlySet<string>? deepAppEngines = null, IReadOnlySet<string>? enabledWebEngines = null)
    {
        var result = new SiteTargetWrite[cells.Count];
        var skipped = false;
        for (var i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            if (MonitoringProviders.IsApp(cell.Provider))
            {
                // A platform whose App entry became unavailable after the default was saved is not handed to brands that do
                // not have it yet (unavailable platforms are never newly enabled). A brand that already has it enabled keeps it.
                var appRow = catalog?.FirstOrDefault(c => MonitoringProviders.IsApp(c.Provider) && c.Engine == cell.Engine);
                if (appRow is { Availability: not "available" } && enabledAppEngines?.Contains(cell.Engine) != true)
                {
                    skipped = true;
                    continue;
                }
                // Deep thinking is never newly switched on for a brand on a platform that does not offer it (any more): such a
                // brand gets the platform as fast. A brand whose target is already deep keeps it.
                var mode = cell.Mode == AnswerMode.Deep && appRow is not null
                    && appRow.SupportedAnswerModes?.Contains(AnswerMode.Deep) != true && deepAppEngines?.Contains(cell.Engine) != true
                    ? AppChannelDefinition.DefaultAnswerMode : cell.Mode;
                // App cells never take the brand's region or locale: the App surface is fixed.
                result[i] = new SiteTargetWrite(cell.Provider, cell.Engine, AppChannelDefinition.CaptureMode,
                    AppChannelDefinition.Country, AppChannelDefinition.Locale, true, mode, cell.Frequency, cell.Device);
                continue;
            }
            if (MonitoringProviders.IsWeb(cell.Provider))
            {
                // Same rule as App: an unavailable platform is never newly handed out; a brand that already has it keeps it.
                var webRow = catalog?.FirstOrDefault(c => MonitoringProviders.IsWeb(c.Provider) && c.Engine == cell.Engine);
                if (webRow is { Availability: not "available" } && enabledWebEngines?.Contains(cell.Engine) != true)
                {
                    skipped = true;
                    continue;
                }
                result[i] = new SiteTargetWrite(WebChannelDefinition.Provider, cell.Engine, WebChannelDefinition.CaptureMode,
                    WebChannelDefinition.Country, WebChannelDefinition.Locale, true, null, cell.Frequency);
                continue;
            }
            var definition = AnswerProviderDefinition.TryGet(cell.Provider)!;
            var current = existing.Where(r => r.Provider == cell.Provider && r.Engine == cell.Engine)
                .OrderByDescending(r => r.Device == cell.Device).ThenByDescending(r => r.Enabled)
                .ThenBy(r => r.Country, StringComparer.Ordinal).ThenBy(r => r.Locale, StringComparer.Ordinal)
                .FirstOrDefault();
            var (country, locale) = definition.PinnedSurface ? (definition.DefaultCountry, definition.DefaultLocale)
                : current is not null ? (current.Country, current.Locale)
                : definition == AnswerProviderDefinition.Cloro
                    ? (catalog?.FirstOrDefault(c => c.Provider == cell.Provider && c.Engine == cell.Engine)?.Country ?? definition.DefaultCountry, brandLocale)
                    : (definition.DefaultCountry, definition.DefaultLocale);
            result[i] = new SiteTargetWrite(cell.Provider, cell.Engine, definition.CaptureMode, country, locale, true, cell.Mode, cell.Frequency, cell.Device);
        }
        return skipped ? result.Where(target => target is not null).ToArray() : result;
    }

    // Identity of a team cell for the hidden-cell check: provider | engine | stored mode ('' = default), as stored in the cells table.
    private static string HiddenCellKey(NormalizedTeamCell cell) => $"{cell.Provider}|{cell.Engine}|{cell.StoredMode ?? ""}|{cell.Device ?? ""}";

    /// <summary>
    /// 团队默认配置的 20 个单元格上限（含保留的隐藏单元格）：团队保存时已存的、属于全系统停用模型的单元格原样保留
    /// （<paramref name="keptHidden"/>），它们与请求中可见的单元格（<paramref name="visible"/>）合计超过 20 个时返回 400 MONITORING_TOO_LARGE，
    /// 文案说明保留了几个隐藏单元格；没有保留的隐藏单元格时为空（请求本身超限由 <see cref="ValidateTeamCells"/> 报告）。
    /// 两边都只统计已注册的 API 回答 Provider 单元格：App 与网页端单元格（含渠道关闭时隐藏、保留的网页端单元格）不计入。
    /// 团队保存与团队影响预估用同一规则，预估把它报告为各跟随品牌的 MONITORING_TOO_LARGE 阻断项。
    /// </summary>
    internal static CollectorStoreException? TeamHiddenLimitError(IEnumerable<NormalizedTeamCell> visible,
        IEnumerable<NormalizedTeamCell> keptHidden)
    {
        var hidden = keptHidden.Count(c => AnswerProviderDefinition.IsRegistered(c.Provider));
        if (hidden == 0) return null;
        return visible.Count(c => AnswerProviderDefinition.IsRegistered(c.Provider)) + hidden > MonitoringMatrix.MaxTargets
            ? Error("MONITORING_TOO_LARGE",
                $"团队默认监控配置最多 {MonitoringMatrix.MaxTargets} 个单元格（含 {hidden} 个因模型停用或渠道关闭而暂时隐藏、仍保留的单元格）。", 400)
            : null;
    }

    /// <summary>
    /// 已保存的团队默认单元格中被排除（全系统停用的模型或已关闭的渠道）的单元格（团队保存时原样保留的那些）；
    /// <paramref name="exclusion"/> 为空时不查询。
    /// <paramref name="locking"/> 为 true 时用 FOR UPDATE（团队保存事务内，调用方已锁 tenants 与 tenant_monitoring_defaults）。
    /// </summary>
    private static async Task<NormalizedTeamCell[]> KeptHiddenCellsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, CollectionExclusion exclusion, bool locking, CancellationToken cancellationToken)
    {
        if (exclusion.IsEmpty) return [];
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        return (await Rows(connection, transaction,
                $"SELECT provider, engine, answer_mode, frequency, {(deviceSchema ? "device" : "NULL")} FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant)"
                + (locking ? " FOR UPDATE;" : ";"), cancellationToken, ("@tenant", tenantId.ToString())))
            .Where(r => exclusion.IsExcluded(r[1], r[0], r[4]))
            .Select(r => StoredCell(r[0], r[1], r[2], r[3], r[4])).OfType<NormalizedTeamCell>().ToArray();
    }

    /// <summary>
    /// 系统基线单元格（<see cref="TeamMonitoringRules.BaselineCells"/>，与首次开启监控的 <see cref="PromptMonitoringDefaults.Targets"/> 同一规则）：
    /// 按租户目录生成，目录中没有可用的 App 国内平台、网页端平台与 Cloro 行时为空。
    /// </summary>
    internal static NormalizedTeamCell[] BaselineCells(IReadOnlyList<CollectionTargetView> catalog)
        => TeamMonitoringRules.BaselineCells(catalog) is { Count: > 0 } cells
            ? InCatalogOrder(ValidateTeamCells(cells, enforceMonitoringLimit: false)).ToArray()
            : [];

    private static TeamMonitoringCellView CellView(NormalizedTeamCell cell)
        => new(cell.Provider, cell.Engine, TargetDisplayName(cell.Provider, cell.Engine), cell.Mode, cell.Frequency, CloroDeviceRules.ViewDevice(cell.Provider, cell.Device));

    private static IEnumerable<NormalizedTeamCell> InCatalogOrder(IEnumerable<NormalizedTeamCell> cells)
        => cells.OrderBy(c => TeamMonitoringRules.CatalogOrder(c.Provider, c.Engine, c.Mode, c.Device)).ThenBy(c => c.Frequency);

    // A stored cell or target row as a normalized cell; null for a provider that is no longer registered.
    private static NormalizedTeamCell? StoredCell(string provider, string engine, string? storedMode, string frequency, string? device)
    {
        // App cells and App target rows store no mode for fast and "deep" for deep thinking; an unreadable frequency reads as
        // weekly (historical rows).
        if (MonitoringProviders.IsApp(provider))
        {
            var deep = storedMode == AnswerModeRules.Deep;
            return new(provider, engine, deep ? AnswerModeRules.Deep : null, deep ? AnswerMode.Deep : AppChannelDefinition.DefaultAnswerMode,
                MonitoringFrequencyRules.TryParse(frequency, out var appFrequency) ? appFrequency : AppChannelDefinition.DefaultFrequency);
        }
        // Web cells and web target rows are fast only; an unreadable frequency reads as daily.
        if (MonitoringProviders.IsWeb(provider))
            return new(WebChannelDefinition.Provider, engine, null, AnswerMode.Fast,
                MonitoringFrequencyRules.TryParse(frequency, out var webFrequency) ? webFrequency : MonitoringFrequency.Daily);
        if (AnswerProviderDefinition.TryGet(provider) is not { } definition) return null;
        var stored = string.IsNullOrEmpty(storedMode) ? null : storedMode;
        return new(provider, engine, stored, AnswerModeSchema.ParseStored(stored) ?? definition.DefaultAnswerMode,
            MonitoringFrequencyRules.TryParse(frequency, out var parsed) ? parsed : MonitoringFrequency.Daily, CloroDeviceRules.Normalize(device));
    }

    /// <summary>
    /// 有效团队默认配置：<see cref="Source"/> 为单元格来源；来源为主品牌时带主品牌的标识与名称。<see cref="Saved"/> 只对已保存的配置为 true，
    /// 未保存时 <see cref="Version"/> 为 0。
    /// </summary>
    private sealed record TeamDefault(uint Version, TeamMonitoringDefaultSource Source, NormalizedTeamCell[] Cells, Guid? MainBrandId = null,
        string? MainBrandName = null)
    {
        internal bool Saved => Source == TeamMonitoringDefaultSource.Saved;
    }

    /// <summary>
    /// 主品牌（未保存团队默认配置时的来源）启用的站点目标行 → 团队单元格：与团队视图的品牌行同一口径（<see cref="StoredCell"/> 规范化、
    /// 保留 App 与网页端单元格、丢弃未注册的 Provider 与旧桌面网页采集、按签名去重、目录顺序），<paramref name="appOpen"/> 为 false 时不含 App 单元格。
    /// 同一 provider + engine + 模式只保留一个频率（团队单元格每个只有一个频率，多个地区频率不同时取目录顺序中的第一个），
    /// 保证结果能原样保存、下发与物化。没有可用行时为空。
    /// </summary>
    internal static NormalizedTeamCell[] MainBrandCells(IEnumerable<(string Provider, string Engine, string? Mode, string Frequency, string? Device)> rows,
        bool appOpen)
        => InCatalogOrder(rows.Select(r => StoredCell(r.Provider, r.Engine, r.Mode, r.Frequency, r.Device)).OfType<NormalizedTeamCell>()
                .Where(c => appOpen || !MonitoringProviders.IsApp(c.Provider))
                .DistinctBy(c => c.Signature))
            .DistinctBy(c => (c.Provider, c.Engine, c.StoredMode, c.Device))
            .ToArray();

    /// <summary>
    /// 有效团队默认配置（design §2）：有 tenant_monitoring_defaults 行时为已保存的配置；没有时取主品牌（租户内 status = 'active'、
    /// 按 created_at, id 排序的第一个品牌，与团队视图的品牌顺序相同）当前启用的监控单元格（<see cref="MainBrandCells"/>），为空或没有主品牌时
    /// 为系统基线。<paramref name="locking"/> 为 true 时全部用锁定读取（读到最新提交）：调用方已持有 tenants 行锁（品牌启用 / 归档也先锁
    /// tenants，主品牌是谁在事务内不会变），这里依次读 tenant_monitoring_defaults → sites / site_brand_settings → site_targets，
    /// 不在任何 site_targets 之后再锁 sites，保持 tenants → sites → site_targets 的锁顺序。
    /// <paramref name="appOpen"/> 为 false（租户未开放 App 渠道）时不返回 App 单元格（已保存的与主品牌的都一样）。
    /// 系统基线按租户目录生成（<see cref="BaselineCells"/>），<paramref name="catalog"/> 只在回退到基线时读取。
    /// </summary>
    private static async Task<TeamDefault> ReadTeamDefaultAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid tenantId, bool locking, bool appOpen, Func<Task<IReadOnlyList<CollectionTargetView>>> catalog,
        CancellationToken cancellationToken)
    {
        async Task<NormalizedTeamCell[]> Baseline()
            => BaselineCells(await catalog()).Where(c => appOpen || !MonitoringProviders.IsApp(c.Provider)).ToArray();
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        var suffix = locking ? " FOR SHARE;" : ";";
        var row = await Row(connection, transaction, "SELECT config_version FROM tenant_monitoring_defaults WHERE tenant_id = UUID_TO_BIN(@tenant)" + suffix,
            cancellationToken, ("@tenant", tenantId.ToString()));
        if (row is not null)
        {
            var cells = (await Rows(connection, transaction,
                    $"SELECT provider, engine, answer_mode, frequency, {(deviceSchema ? "device" : "NULL")} FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant)" + suffix,
                    cancellationToken, ("@tenant", tenantId.ToString())))
                .Select(r => StoredCell(r[0], r[1], r[2], r[3], r[4])).OfType<NormalizedTeamCell>()
                .Where(c => appOpen || !MonitoringProviders.IsApp(c.Provider));
            var ordered = InCatalogOrder(cells).ToArray();
            // A saved configuration always has at least one cell; an emptied row set falls back to the baseline (still "saved").
            return new(uint.Parse(row[0]), TeamMonitoringDefaultSource.Saved, ordered.Length == 0 ? await Baseline() : ordered);
        }
        // Never saved: the main brand's enabled cells. Same brand scope and order as GET /team/summary and the brand list below.
        var main = await Row(connection, transaction, """
            SELECT BIN_TO_UUID(s.id), s.display_name
            FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active'
            ORDER BY s.created_at, s.id LIMIT 1
            """ + suffix, cancellationToken, ("@tenant", tenantId.ToString()));
        if (main is null) return new(0, TeamMonitoringDefaultSource.Baseline, await Baseline());
        var mainCells = MainBrandCells((await Rows(connection, transaction,
                $"SELECT provider, engine, answer_mode, frequency, {(deviceSchema ? "device" : "NULL")} FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND enabled = TRUE"
                + suffix, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", main[0])))
            .Select(r => (r[0], r[1], (string?)r[2], r[3], (string?)r[4])), appOpen);
        return mainCells.Length == 0
            ? new(0, TeamMonitoringDefaultSource.Baseline, await Baseline())
            : new(0, TeamMonitoringDefaultSource.MainBrand, mainCells, Guid.Parse(main[0]), main[1]);
    }

    private static async Task<IReadOnlyList<ExistingTargetRow>> ExistingTargetsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, bool forUpdate, CancellationToken cancellationToken)
        => (await Rows(connection, transaction,
                $"SELECT provider, engine, country, locale, enabled, {(await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken) ? "device" : "NULL")} FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)"
                + (forUpdate ? " FOR UPDATE;" : ";"),
                cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())))
            .Where(r => AnswerProviderDefinition.IsRegistered(r[0]))
            .Select(r => new ExistingTargetRow(r[0], r[1], r[2], r[3], Bool(r[4]), CloroDeviceRules.Normalize(r[5]))).ToArray();

    private static void EnsureInCatalog(IEnumerable<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog, bool appOpen,
        IReadOnlySet<string>? savedAppEngines, IReadOnlySet<string>? savedWebEngines = null)
    {
        // App cells first (same rule as PUT /targets): 400 for a tenant the App channel is not open for, 503 before 049,
        // 400 with the reason for a new cell on an unavailable platform (a cell already in the saved default is kept).
        EnsureAppTargetsAllowed(cells.Where(c => MonitoringProviders.IsApp(c.Provider)).Select(c => (c.Engine, true)), catalog, appOpen,
            savedAppEngines);
        // Web cells (every tenant): 400 with the reason for a new cell on a platform whose web entry is unavailable.
        EnsureWebTargetsAllowed(cells.Where(c => MonitoringProviders.IsWeb(c.Provider)).Select(c => (c.Engine, true)), catalog,
            savedWebEngines);
        foreach (var cell in cells)
            if (!catalog.Any(c => c.Provider == cell.Provider && c.Engine == cell.Engine))
                throw Error("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
    }

    // App platforms of the cells in the saved team default. Only read when the request has an App cell on an unavailable
    // platform; a later save is still guarded by its version check (a concurrent change of the default ends in 409).
    private async Task<IReadOnlySet<string>?> SavedAppCellEnginesAsync(Guid tenantId, IReadOnlyList<NormalizedTeamCell> cells,
        IReadOnlyList<CollectionTargetView> catalog, CancellationToken cancellationToken)
    {
        if (UnavailableAppEngines(cells.Where(c => MonitoringProviders.IsApp(c.Provider)).Select(c => (c.Engine, true)), catalog).Length == 0)
            return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken)) return null;
        return (await Rows(connection, null,
                "SELECT engine FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider;",
                cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", AppChannelDefinition.Provider)))
            .Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
    }

    // Web platforms of the cells in the saved team default. Only read when the request has a web cell on an unavailable platform.
    private async Task<IReadOnlySet<string>?> SavedWebCellEnginesAsync(Guid tenantId, IReadOnlyList<NormalizedTeamCell> cells,
        IReadOnlyList<CollectionTargetView> catalog, CancellationToken cancellationToken)
    {
        if (UnavailableWebEngines(cells.Where(c => MonitoringProviders.IsWeb(c.Provider)).Select(c => (c.Engine, true)), catalog).Length == 0)
            return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken)) return null;
        return (await Rows(connection, null,
                "SELECT engine FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider;",
                cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", WebChannelDefinition.Provider)))
            .Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
    }

    // The deep App cells of a request or of a default, as (platform, enabled) pairs for the deep-thinking checks.
    private static (string Engine, bool Enabled)[] DeepAppCells(IEnumerable<NormalizedTeamCell> cells)
        => cells.Where(c => MonitoringProviders.IsApp(c.Provider) && c.Mode == AnswerMode.Deep).Select(c => (c.Engine, true)).ToArray();

    // Deep thinking on the App cells of a team default (PUT and estimate; after EnsureInCatalog): 503 before 075, 400 for a
    // cell that newly switches it on for a platform that does not offer it. A deep cell already in the saved default is kept.
    // Requests without a deep App cell read nothing here.
    private Task EnsureTeamDeepAllowedAsync(Guid tenantId, IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog,
        CancellationToken cancellationToken)
        => EnsureAppDeepAllowedAsync(database, DeepAppCells(cells), catalog, async connection =>
            !await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken)
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await Rows(connection, null,
                        "SELECT engine FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider AND answer_mode = @deep;",
                        cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", AppChannelDefinition.Provider), ("@deep", AnswerModeRules.Deep)))
                    .Select(row => row[0]).ToHashSet(StringComparer.Ordinal), cancellationToken);

    // The brand's App targets that are enabled and already deep. Only read when the cells carry deep thinking for a platform
    // that does not offer it (MaterializeCells then keeps deep for exactly these); every other brand runs no extra query.
    private static async Task<IReadOnlySet<string>?> BrandDeepAppEnginesIfNeededAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog,
        CancellationToken cancellationToken)
        => DeepUnofferedAppEngines(DeepAppCells(cells), catalog).Length == 0 ? null
            : await EnabledDeepAppEnginesAsync(connection, transaction, tenantId, siteId, cancellationToken);

    /// <inheritdoc />
    public async Task<TeamMonitoringConfigView> GetTeamMonitoringConfigAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await TeamMonitoringSchema.RequireAsync(connection, null, cancellationToken);
        var appOpen = AppOpen(tenantId);
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are hidden (the stored rows are kept and merged
        // back on save).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        // The baseline is generated from the same tenant catalog as the first monitoring start (MaterializeTeamDefaultAsync).
        var teamDefault = await ReadTeamDefaultAsync(connection, null, tenantId, false, appOpen,
            () => TargetCatalogAsync(exclusion, cancellationToken, tenantId), cancellationToken);
        // Same brand scope as GET /team/summary: active brands of the tenant ordered by creation.
        var brands = await Rows(connection, null, """
            SELECT BIN_TO_UUID(s.id), s.display_name, b.monitoring_follows_default, b.target_config_version
            FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active'
            ORDER BY s.created_at, s.id;
            """, cancellationToken, ("@tenant", tenantId.ToString()));
        // Started = the main plan, or (KD-24) the App plan of a brand that only uses the App channel, or the web plan of a
        // brand that only uses the web channel (every tenant). The App plan is not read for a tenant the channel is not open for.
        var started = (await Rows(connection, null, """
                SELECT BIN_TO_UUID(site_id) FROM collection_schedules
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND name IN (@name, @app, @web) AND enabled = TRUE;
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@name", PromptMonitoringIdentity.ScheduleName),
                ("@app", appOpen ? PromptMonitoringIdentity.AppScheduleName : PromptMonitoringIdentity.ScheduleName),
                ("@web", PromptMonitoringIdentity.WebScheduleName)))
            .Select(r => Guid.Parse(r[0])).ToHashSet();
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, null, cancellationToken);
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, null, cancellationToken);
        var targets = (await Rows(connection, null, $"""
                SELECT BIN_TO_UUID(site_id), provider, engine, {(migrated ? "answer_mode, frequency" : "NULL, 'daily'")}, {(deviceSchema ? "device" : "NULL")}
                FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND enabled = TRUE;
                """, cancellationToken, ("@tenant", tenantId.ToString())))
            .Select(r => (Site: Guid.Parse(r[0]), Cell: StoredCell(r[1], r[2], r[3], r[4], r[5])))
            // design 6.1: no App cells for a tenant the App channel is not open for.
            .Where(r => r.Cell is not null && (appOpen || !MonitoringProviders.IsApp(r.Cell.Provider))
                && !exclusion.IsExcluded(r.Cell.Engine, r.Cell.Provider, r.Cell.Device))
            .ToLookup(r => r.Site, r => r.Cell!);
        return new TeamMonitoringConfigView(teamDefault.Version, false, teamDefault.Cells
            .Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).Select(CellView).ToArray(), brands.Select(row =>
        {
            var siteId = Guid.Parse(row[0]);
            // Several regions of one model collapse into one cell (the signature ignores country / locale).
            var brandCells = InCatalogOrder(targets[siteId].DistinctBy(c => c.Signature)).Select(CellView).ToArray();
            return new TeamMonitoringBrandView(siteId, row[1], Bool(row[2]), started.Contains(siteId), uint.Parse(row[3]), brandCells);
        }).ToArray(), teamDefault.Source, teamDefault.MainBrandId, teamDefault.MainBrandName);
    }

    /// <inheritdoc />
    public async Task<TeamMonitoringConfigView> PutTeamMonitoringConfigAsync(Guid tenantId, Guid userId, TeamMonitoringConfigWrite request,
        CancellationToken cancellationToken = default)
    {
        var requested = InCatalogOrder(ValidateTeamCells(request?.Cells)).ToArray();
        var appOpen = AppOpen(tenantId);
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are never written from a request: a stored one is
        // kept as it is (merged back below), a new one is refused with 400 MODEL_DISABLED / CHANNEL_DISABLED inside the
        // transaction. Only the visible cells are checked here.
        var exclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var cells = requested.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        EnsureInCatalog(cells, catalog, appOpen, appOpen ? await SavedAppCellEnginesAsync(tenantId, cells, catalog, cancellationToken) : null,
            await SavedWebCellEnginesAsync(tenantId, cells, catalog, cancellationToken));
        await EnsureTeamDeepAllowedAsync(tenantId, cells, catalog, cancellationToken);
        var affected = new List<Guid>();
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await TeamMonitoringSchema.RequireAsync(connection, transaction, cancellationToken);
            await GeminiResultSchema.RequireAsync(connection, transaction, cancellationToken);
            var migrated = await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken);
            if (!migrated && cells.Any(c => c.StoredMode is not null || c.Frequency != MonitoringFrequency.Daily))
                throw AnswerModeSchema.Missing();
            // every_three_days needs the CHECKs of 055 (both tables); the other frequencies are saved as before.
            await FrequencySchema.RequireForAsync(connection, transaction, cells.Select(c => ((string?)c.Provider, c.Frequency)), cancellationToken);
            // tenants serializes team saves and follow-default of one team; every later read below is a locking read.
            if (await LockTenant(connection, transaction, tenantId, cancellationToken) is null)
                throw Error("RESOURCE_NOT_FOUND", "团队不存在。", 404);
            var current = await Row(connection, transaction,
                "SELECT config_version FROM tenant_monitoring_defaults WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;",
                cancellationToken, ("@tenant", tenantId.ToString()));
            if (request!.ExpectedVersion != (current is null ? 0u : uint.Parse(current[0])))
                throw Error("CONFIG_VERSION_CONFLICT", "团队默认监控配置已变化，请刷新后重试。", 409);
            // Stored cells of a model disabled system-wide or of a closed channel: kept as they are by the DELETE below (only a
            // saved default has any).
            var keptHidden = current is null ? []
                : await KeptHiddenCellsAsync(connection, transaction, tenantId, exclusion, true, cancellationToken);
            var hidden = requested.Where(c => exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
            if (hidden.Length > 0)
            {
                // A hidden cell already in the saved default (an old page replaying it) is not an error; a new one is.
                var newly = ModelVisibilityRules.NewlyEnabledHidden(hidden.Select(HiddenCellKey), keptHidden.Select(HiddenCellKey),
                    hidden.Select(HiddenCellKey).ToHashSet(StringComparer.Ordinal));
                if (newly.Count > 0)
                    throw ExcludedError(hidden.Where(c => newly.Contains(HiddenCellKey(c), StringComparer.Ordinal))
                        .Select(c => ((string?)c.Engine, (string?)c.Provider, c.Device)), exclusion);
            }
            if (cells.Length == 0)
                throw Error("MONITORING_TARGETS_REQUIRED", "团队默认监控配置至少需要 1 个未停用的模型。", 400);
            // The kept hidden cells stay in the saved default (and come back when the model is enabled again), so they count
            // toward the team's 20-cell limit; the followers are then written without any brand-level limit check.
            if (TeamHiddenLimitError(cells, keptHidden) is { } tooLarge) throw tooLarge;
            // Stored cells of a model disabled system-wide or of a closed channel are kept as they are (hidden, restored when it
            // is enabled again): the DELETE only removes cells whose engine is enabled and whose provider is not in a closed channel.
            var keptEngines = exclusion.DisabledEngines.ToArray();
            var keptProviders = exclusion.DisabledProviders;
            var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
            if (!deviceSchema && requested.Any(c => c.Device is not null)) throw DeviceSchema.Missing();
            await Exec(connection, transaction, """
                INSERT INTO tenant_monitoring_defaults (tenant_id, config_version, updated_by, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 1, UUID_TO_BIN(@user), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE config_version = config_version + 1, updated_by = VALUES(updated_by), updated_at = UTC_TIMESTAMP(6);
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()));
            // A tenant the App channel is not open for cannot see or submit App cells: stored ones are left as they are.
            await Exec(connection, transaction, "DELETE FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant)"
                + (appOpen ? "" : " AND provider <> @app")
                + (deviceSchema && exclusion.CloroAndroidDisabled ? " AND NOT (provider = 'cloro' AND device = 'android')" : "")
                + (keptEngines.Length == 0 ? "" : $" AND engine NOT IN ({string.Join(", ", keptEngines.Select((_, i) => $"@kept{i}"))})")
                + (keptProviders.Count == 0 ? ";" : $" AND provider NOT IN ({string.Join(", ", keptProviders.Select((_, i) => $"@keptProvider{i}"))});"),
                cancellationToken, [("@tenant", tenantId.ToString()), ("@app", AppChannelDefinition.Provider),
                    .. keptEngines.Select((engine, i) => ($"@kept{i}", (object?)engine)),
                    .. keptProviders.Select((provider, i) => ($"@keptProvider{i}", (object?)provider))]);
            foreach (var cell in cells)
                await Exec(connection, transaction, $"""
                    INSERT INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency{(deviceSchema ? ", device" : "")})
                    VALUES (UUID_TO_BIN(@tenant), @provider, @engine, @mode, @frequency{(deviceSchema ? ", @device" : "")});
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", cell.Provider), ("@engine", cell.Engine),
                    ("@device", cell.Device ?? ""), ("@mode", cell.StoredMode ?? ""), ("@frequency", MonitoringFrequencyRules.ToStorage(cell.Frequency)));
            // Locking read of the following brands (latest committed flags): a brand saved individually before this point is
            // skipped; one saved after it waits for these locks and then fails its version check (409).
            var followers = await Rows(connection, transaction, """
                SELECT BIN_TO_UUID(s.id) FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
                WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active' AND b.monitoring_follows_default = 1
                ORDER BY s.id FOR UPDATE;
                """, cancellationToken, ("@tenant", tenantId.ToString()));
            foreach (var siteId in followers.Select(r => Guid.Parse(r[0])))
            {
                var site = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
                if (site[2] != "active") continue;
                await ApplyTeamCellsAsync(connection, transaction, tenantId, siteId, site, cells, catalog, migrated, appOpen, exclusion,
                    cancellationToken);
                affected.Add(siteId);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        foreach (var siteId in affected) await ReconcileNightAfterSaveAsync(tenantId, siteId, cancellationToken);
        return await GetTeamMonitoringConfigAsync(tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SiteTargetsView> FollowTeamDefaultAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw Error("CONFIG_VERSION_REQUIRED", "缺少 expectedVersion。", 400);
        var appOpen = AppOpen(tenantId);
        // 057 / 060: hidden cells of the default are skipped for this brand (its own rows of those models / channels are kept as stored).
        var exclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await TeamMonitoringSchema.RequireAsync(connection, transaction, cancellationToken);
            await GeminiResultSchema.RequireAsync(connection, transaction, cancellationToken);
            var migrated = await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken);
            await LockTenant(connection, transaction, tenantId, cancellationToken);
            var site = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
            if (site[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区已归档。", 404);
            if (request.ExpectedVersion != uint.Parse(site[9])) throw Error("CONFIG_VERSION_CONFLICT", "Target 配置版本已变化。", 409);
            // The effective default (saved ?? main brand ?? baseline) is what the team view shows. Its main-brand read locks the
            // brand rows (sites) and then the main brand's site_targets, before this brand's site_targets are locked for the write:
            // tenants → sites → site_targets. The main brand may be this brand itself.
            var cells = (await ReadTeamDefaultAsync(connection, transaction, tenantId, true, appOpen, () => Task.FromResult(catalog),
                cancellationToken)).Cells;
            // Only the baseline can be empty (no available App platform or Cloro model in the catalog): following it would
            // remove every monitoring target of the brand.
            if (cells.Length == 0)
                throw Error("MONITORING_PROVIDER_UNAVAILABLE", "监控服务尚未配置或不可用，请联系管理员。", 503);
            if (!migrated && cells.Any(c => c.StoredMode is not null || c.Frequency != MonitoringFrequency.Daily))
                throw AnswerModeSchema.Missing();
            await ApplyTeamCellsAsync(connection, transaction, tenantId, siteId, site, cells, catalog, migrated, appOpen, exclusion,
                cancellationToken);
            await Exec(connection, transaction, "UPDATE site_brand_settings SET monitoring_follows_default = 1 WHERE site_id = UUID_TO_BIN(@site);",
                cancellationToken, ("@site", siteId.ToString()));
            await transaction.CommitAsync(cancellationToken);
        }
        await ReconcileNightAfterSaveAsync(tenantId, siteId, cancellationToken);
        return await GetSiteTargetsAsync(tenantId, siteId, cancellationToken);
    }

    // Materializes the cells for one locked brand and writes them through the single site-target write path (scope = monitoring).
    private async Task ApplyTeamCellsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        string[] site, IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog, bool migrated, bool appOpen,
        CollectionExclusion exclusion, CancellationToken cancellationToken)
    {
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are not materialized (the catalog has no row for
        // them); the brand's own rows of those models / channels are kept exactly as stored by ApplySiteTargetsAsync.
        cells = cells.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        // Same anchor zone as PUT /targets: the main plan's zone once it exists, otherwise the brand zone.
        var today = BrandLocalDate(await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, transaction, tenantId, siteId,
            cancellationToken) ?? site[5], DateTimeOffset.UtcNow);
        var existing = await ExistingTargetsAsync(connection, transaction, tenantId, siteId, true, cancellationToken);
        // Teams without App cells run no extra query; with App cells, a brand's already-enabled App targets survive their
        // platform becoming unavailable.
        var enabledApps = cells.Any(c => MonitoringProviders.IsApp(c.Provider))
            ? await EnabledAppEnginesAsync(connection, transaction, tenantId, siteId, cancellationToken) : null;
        var deepApps = await BrandDeepAppEnginesIfNeededAsync(connection, transaction, tenantId, siteId, cells, catalog, cancellationToken);
        // Same for web cells: a brand's already-enabled web targets survive their platform becoming unavailable.
        var enabledWebs = cells.Any(c => MonitoringProviders.IsWeb(c.Provider))
            ? await EnabledWebEnginesAsync(connection, transaction, tenantId, siteId, cancellationToken) : null;
        var normalized = MaterializeCells(cells, existing, site[4], catalog, enabledApps, deepApps, enabledWebs).Select(NormalizeTarget).ToArray();
        await ApplySiteTargetsAsync(connection, transaction, tenantId, siteId, normalized, SiteTargetsScope.Monitoring, today, migrated,
            appOpen, exclusion, rejectNewlyEnabledHidden: false, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SiteTargetWrite>?> MaterializeTeamDefaultAsync(Guid tenantId, Guid siteId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken)) return null;
        var brand = await Row(connection, null, """
            SELECT s.status, b.monitoring_follows_default, b.default_locale
            FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        if (brand is null || brand[0] != "active" || !Bool(brand[1])) return null;
        // 057 / 060: hidden cells are not handed to the brand (the caller writes through the public save path).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        IReadOnlyList<CollectionTargetView>? catalog = null;
        async Task<IReadOnlyList<CollectionTargetView>> Catalog() => catalog ??= await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        // Saved default ?? main brand ?? baseline. The baseline (every available App platform and Cloro model of the tenant
        // catalog) is materialized like the other two, so the first start writes exactly what the team view shows; an empty
        // baseline is left to the caller (PromptMonitoringDefaults.Targets refuses it with 503).
        var teamDefault = await ReadTeamDefaultAsync(connection, null, tenantId, false, AppOpen(tenantId), Catalog, cancellationToken);
        var cells = teamDefault.Cells.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var existing = await ExistingTargetsAsync(connection, null, tenantId, siteId, false, cancellationToken);
        // A brand that already has enabled web targets (a following brand with web-only cells, e.g. only ERNIE) is not without
        // targets either; otherwise every start would rewrite it.
        var enabledWebs = await EnabledWebEnginesAsync(connection, null, tenantId, siteId, cancellationToken);
        if (existing.Any(r => r.Enabled) || enabledWebs.Count > 0) return null;
        var enabledApps = cells.Any(c => MonitoringProviders.IsApp(c.Provider))
            ? await EnabledAppEnginesAsync(connection, null, tenantId, siteId, cancellationToken) : null;
        return MaterializeCells(cells, existing, brand[2], await Catalog(), enabledApps,
            await BrandDeepAppEnginesIfNeededAsync(connection, null, tenantId, siteId, cells, await Catalog(), cancellationToken), enabledWebs);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamCellsForFollowersAsync(Guid tenantId,
        IReadOnlyList<TeamMonitoringCellWrite> cells, CancellationToken cancellationToken = default)
    {
        var appOpen = AppOpen(tenantId);
        // 057 / 060: the estimate never counts a model disabled system-wide or a closed channel (its cells are ignored, not refused).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        var normalized = InCatalogOrder(ValidateTeamCells(cells, enforceMonitoringLimit: false))
            .Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        EnsureInCatalog(normalized, catalog, appOpen, appOpen ? await SavedAppCellEnginesAsync(tenantId, normalized, catalog, cancellationToken) : null,
            await SavedWebCellEnginesAsync(tenantId, normalized, catalog, cancellationToken));
        await EnsureTeamDeepAllowedAsync(tenantId, normalized, catalog, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await TeamMonitoringSchema.RequireAsync(connection, null, cancellationToken);
        if (cells.Any(c => CloroDeviceRules.IsAndroid(c.Device))) await DeviceSchema.RequireAsync(connection, null, cancellationToken);
        // Same team limit as the save: the stored hidden cells the save would keep count toward the 20 cells. Reported as a
        // per-brand MONITORING_TOO_LARGE blocker (like a draft over 20 cells), so the estimate and the save agree.
        var teamTooLarge = TeamHiddenLimitError(normalized,
            await KeptHiddenCellsAsync(connection, null, tenantId, exclusion, false, cancellationToken)) is not null;
        var followers = await Rows(connection, null, """
            SELECT BIN_TO_UUID(s.id), s.display_name, b.default_locale
            FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active' AND b.monitoring_follows_default = 1
            ORDER BY s.created_at, s.id;
            """, cancellationToken, ("@tenant", tenantId.ToString()));
        var result = new List<TeamMonitoringBrandTargets>(followers.Count);
        foreach (var row in followers)
        {
            var siteId = Guid.Parse(row[0]);
            var existing = await ExistingTargetsAsync(connection, null, tenantId, siteId, false, cancellationToken);
            var enabledApps = normalized.Any(c => MonitoringProviders.IsApp(c.Provider))
                ? await EnabledAppEnginesAsync(connection, null, tenantId, siteId, cancellationToken) : null;
            var deepApps = await BrandDeepAppEnginesIfNeededAsync(connection, null, tenantId, siteId, normalized, catalog, cancellationToken);
            var enabledWebs = normalized.Any(c => MonitoringProviders.IsWeb(c.Provider))
                ? await EnabledWebEnginesAsync(connection, null, tenantId, siteId, cancellationToken) : null;
            result.Add(new(siteId, row[1], MaterializeCells(normalized, existing, row[2], catalog, enabledApps, deepApps, enabledWebs), teamTooLarge));
        }
        return result;
    }
}
