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
    /// 国内平台单元格（domestic_platform，每个平台一个、只有快速回答）不计入 20 个与 30 个的上限。App 与网页端单元格是旧格式，返回 409 CONFIG_FORMAT_CHANGED。
    /// </summary>
    internal static NormalizedTeamCell[] ValidateTeamCells(IReadOnlyList<TeamMonitoringCellWrite>? cells, bool enforceMonitoringLimit = true)
    {
        if (cells is null || cells.Count == 0)
            throw Error("MONITORING_TARGETS_REQUIRED", "请至少启用 1 个平台。", 400);
        // One cell per domestic platform (12-23-domestic-channel-unify), outside the 20 as well.
        var platformCount = cells.Count(c => MonitoringProviders.IsDomesticPlatform(c?.Provider));
        if (enforceMonitoringLimit && cells.Count - platformCount > MonitoringMatrix.MaxTargets)
            throw Error("MONITORING_TOO_LARGE", $"团队默认监控配置最多 {MonitoringMatrix.MaxTargets} 个单元格（同一模型的两种回答模式计为 2 个）。", 400);
        if (cells.Count - platformCount > 30) throw Error("INVALID_TARGETS", "单元格最多 30 个。", 400);
        var result = new List<NormalizedTeamCell>(cells.Count);
        foreach (var cell in cells)
        {
            if (cell is null) throw Error("INVALID_TARGETS", "单元格不能为空。", 400);
            if (MonitoringProviders.IsDomesticPlatform(cell.Provider))
            {
                var platform = NormalizeTarget(new SiteTargetWrite(DomesticPlatformDefinition.Provider, cell.Engine, DomesticPlatformDefinition.CaptureMode,
                    DomesticPlatformDefinition.Country, DomesticPlatformDefinition.Locale, true, cell.AnswerMode, cell.Frequency));
                result.Add(new(platform.Write.Provider, platform.Write.Engine, null, AnswerMode.Fast, platform.Write.Frequency));
                continue;
            }
            if (MonitoringProviders.IsApp(cell.Provider) || MonitoringProviders.IsWeb(cell.Provider)) throw PlatformConfigRules.FormatChanged();
            var definition = AnswerProviderDefinition.TryGet(cell.Provider)
                ?? throw Error("TARGET_NOT_ALLOWED", "团队默认监控配置只能包含可参与每日监控的模型。", 400);
            // The same normalization as a site target on the provider's default surface: engine, mode and frequency rules.
            var normalized = NormalizeTarget(new SiteTargetWrite(definition.Provider, cell.Engine, definition.CaptureMode,
                definition.DefaultCountry, definition.DefaultLocale, true, cell.AnswerMode, cell.Frequency, cell.Device));
            result.Add(new(normalized.Write.Provider, normalized.Write.Engine, normalized.StoredMode,
                AnswerModeSchema.ParseStored(normalized.StoredMode) ?? definition.DefaultAnswerMode, normalized.Write.Frequency, normalized.Write.Device));
        }
        if (result.Select(c => (c.Provider, c.Engine, c.StoredMode, c.Device)).Distinct().Count() != result.Count)
            throw Error("DUPLICATE_TARGET", "同一平台不可重复。", 400);
        return result.ToArray();
    }

    /// <summary>
    /// 把团队单元格物化为某个品牌的站点目标（design §4.2）：品牌已有同 provider + engine 的行时沿用其国家 / 语言（优先启用的行，
    /// 同一设备优先，再按国家、语言排序取第一行）；没有时 Cloro 取目录国家 + 品牌语言，其他 Provider 取其默认国家 / 语言。固定地区的 Provider
    /// （豆包、DeepSeek、PackyAPI）始终取其固定地区。结果全部启用，按单元格顺序排列。
    /// 国内平台单元格（domestic_platform）固定为 CN / zh-CN / platform、快速回答；目录里该平台暂不可用时跳过，除非品牌已经启用了它
    /// （<paramref name="enabledPlatforms"/>）。
    /// </summary>
    internal static SiteTargetWrite[] MaterializeCells(IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<ExistingTargetRow> existing,
        string brandLocale, IReadOnlyList<CollectionTargetView>? catalog, IReadOnlySet<string>? enabledPlatforms = null)
    {
        var result = new SiteTargetWrite[cells.Count];
        var skipped = false;
        for (var i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            if (MonitoringProviders.IsDomesticPlatform(cell.Provider))
            {
                // An unavailable platform is never newly handed out; a brand that already has it keeps it (design §9.5).
                if (enabledPlatforms?.Contains(cell.Engine) != true && catalog?.Any(c => MonitoringProviders.IsDomesticPlatform(c.Provider)
                        && c.Engine == cell.Engine && c.Availability == "available") == false)
                {
                    skipped = true;
                    continue;
                }
                result[i] = new SiteTargetWrite(DomesticPlatformDefinition.Provider, cell.Engine, DomesticPlatformDefinition.CaptureMode,
                    DomesticPlatformDefinition.Country, DomesticPlatformDefinition.Locale, true, null, cell.Frequency);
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
                $"团队默认监控配置最多 {MonitoringMatrix.MaxTargets} 个单元格（含 {hidden} 个暂不可用、仍保留的单元格）。", 400)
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
        // App and web cells (or rows) are history: a domestic platform is one cell of its own.
        if (MonitoringProviders.IsApp(provider) || MonitoringProviders.IsWeb(provider)) return null;
        if (MonitoringProviders.IsDomesticPlatform(provider))
            return new(DomesticPlatformDefinition.Provider, engine, null, AnswerMode.Fast,
                MonitoringFrequencyRules.TryParse(frequency, out var platformFrequency) ? platformFrequency : MonitoringFrequency.Daily);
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
    internal static NormalizedTeamCell[] MainBrandCells(IEnumerable<(string Provider, string Engine, string? Mode, string Frequency, string? Device)> rows)
        => InCatalogOrder(rows.Select(r => StoredCell(r.Provider, r.Engine, r.Mode, r.Frequency, r.Device)).OfType<NormalizedTeamCell>()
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
        MySqlTransaction? transaction, Guid tenantId, bool locking, Func<Task<IReadOnlyList<CollectionTargetView>>> catalog,
        CancellationToken cancellationToken)
    {
        async Task<NormalizedTeamCell[]> Baseline()
            => BaselineCells(await catalog());
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        var suffix = locking ? " FOR SHARE;" : ";";
        var row = await Row(connection, transaction, "SELECT config_version FROM tenant_monitoring_defaults WHERE tenant_id = UUID_TO_BIN(@tenant)" + suffix,
            cancellationToken, ("@tenant", tenantId.ToString()));
        if (row is not null)
        {
            var cells = (await Rows(connection, transaction,
                    $"SELECT provider, engine, answer_mode, frequency, {(deviceSchema ? "device" : "NULL")} FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant)" + suffix,
                    cancellationToken, ("@tenant", tenantId.ToString())))
                .Select(r => StoredCell(r[0], r[1], r[2], r[3], r[4])).OfType<NormalizedTeamCell>();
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
            .Select(r => (r[0], r[1], (string?)r[2], r[3], (string?)r[4])));
        return mainCells.Length == 0
            ? new(0, TeamMonitoringDefaultSource.Baseline, await Baseline())
            : new(0, TeamMonitoringDefaultSource.MainBrand, mainCells, Guid.Parse(main[0]), main[1]);
    }

    private static void EnsureInCatalog(IEnumerable<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog)
    {
        if (cells.Any(cell => !catalog.Any(c => c.Provider == cell.Provider && c.Engine == cell.Engine)))
            throw Error("TARGET_NOT_ALLOWED", "所选平台不受支持。", 400);
    }

    private static async Task<IReadOnlyList<ExistingTargetRow>> ExistingTargetsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, bool forUpdate, CancellationToken cancellationToken)
        => (await Rows(connection, transaction,
                $"SELECT provider, engine, country, locale, enabled, {(await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken) ? "device" : "NULL")} FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)"
                + (forUpdate ? " FOR UPDATE;" : ";"),
                cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())))
            .Where(r => AnswerProviderDefinition.IsRegistered(r[0]))
            .Select(r => new ExistingTargetRow(r[0], r[1], r[2], r[3], Bool(r[4]), CloroDeviceRules.Normalize(r[5]))).ToArray();

    /// <inheritdoc />
    public async Task<TeamMonitoringConfigView> GetTeamMonitoringConfigAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await TeamMonitoringSchema.RequireAsync(connection, null, cancellationToken);
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are hidden (the stored rows are kept and merged
        // back on save).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        // The baseline is generated from the same tenant catalog as the first monitoring start (MaterializeTeamDefaultAsync).
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        var platforms = PlatformCatalog(catalog, exclusion);
        var teamDefault = await ReadTeamDefaultAsync(connection, null, tenantId, false, () => Task.FromResult(catalog), cancellationToken);
        // Same brand scope as GET /team/summary: active brands of the tenant ordered by creation.
        var brands = await Rows(connection, null, """
            SELECT BIN_TO_UUID(s.id), s.display_name, b.monitoring_follows_default, b.target_config_version
            FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active'
            ORDER BY s.created_at, s.id;
            """, cancellationToken, ("@tenant", tenantId.ToString()));
        // Started = the main plan, or the domestic platform plan of a brand that only uses domestic platforms.
        var started = (await Rows(connection, null, """
                SELECT BIN_TO_UUID(site_id) FROM collection_schedules
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND name IN (@name, @domestic) AND enabled = TRUE;
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@name", PromptMonitoringIdentity.ScheduleName),
                ("@domestic", PromptMonitoringIdentity.DomesticScheduleName)))
            .Select(r => Guid.Parse(r[0])).ToHashSet();
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, null, cancellationToken);
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, null, cancellationToken);
        var targets = (await Rows(connection, null, $"""
                SELECT BIN_TO_UUID(site_id), provider, engine, {(migrated ? "answer_mode, frequency" : "NULL, 'daily'")}, {(deviceSchema ? "device" : "NULL")}
                FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND enabled = TRUE;
                """, cancellationToken, ("@tenant", tenantId.ToString())))
            .Select(r => (Site: Guid.Parse(r[0]), Cell: StoredCell(r[1], r[2], r[3], r[4], r[5])))
            .Where(r => r.Cell is not null)
            .ToLookup(r => r.Site, r => r.Cell!);
        return new TeamMonitoringConfigView(teamDefault.Version, false, teamDefault.Cells
            .Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).Select(CellView).ToArray(), brands.Select(row =>
        {
            var siteId = Guid.Parse(row[0]);
            // Several regions of one model collapse into one cell (the signature ignores country / locale).
            var brandCells = InCatalogOrder(targets[siteId].Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).DistinctBy(c => c.Signature))
                .Select(CellView).ToArray();
            return new TeamMonitoringBrandView(siteId, row[1], Bool(row[2]), started.Contains(siteId), uint.Parse(row[3]), brandCells,
                TeamPlatforms(targets[siteId], platforms, exclusion));
        }).ToArray(), teamDefault.Source, teamDefault.MainBrandId, teamDefault.MainBrandName, TeamPlatforms(teamDefault.Cells, platforms, exclusion));
    }

    /// <inheritdoc />
    public async Task<TeamMonitoringConfigView> PutTeamMonitoringConfigAsync(Guid tenantId, Guid userId, TeamMonitoringConfigWrite request,
        CancellationToken cancellationToken = default, IReadOnlySet<string>? stoppedPlatforms = null)
    {
        var requested = InCatalogOrder(ValidateTeamCells(request?.Cells)).ToArray();
        await EnsureCellFormatAsync(requested, cancellationToken);
        // A platform-level save (PutTeamPlatformsAsync) shows a model disabled system-wide as "enabled, not available", so its cells are edited like
        // any other: only the closed Google mobile cells stay hidden (design §9.5).
        var platformLevel = stoppedPlatforms is not null;
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are never written from a request: a stored one is
        // kept as it is (merged back below), a new one is refused with 400 MODEL_DISABLED / CHANNEL_DISABLED inside the
        // transaction. Only the visible cells are checked here.
        var tenantExclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var exclusion = platformLevel ? tenantExclusion.CloroAndroidOnly : tenantExclusion;
        var cells = requested.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var catalog = await TargetCatalogAsync(tenantExclusion, cancellationToken, tenantId);
        EnsureInCatalog(cells.Where(c => !tenantExclusion.IsModelDisabled(c.Engine)), catalog);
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
                throw Error("MONITORING_TARGETS_REQUIRED", "请至少启用 1 个未停用的平台。", 400);
            // The kept hidden cells stay in the saved default (and come back when the model is enabled again), so they count
            // toward the team's 20-cell limit; the followers are then written without any brand-level limit check.
            if (TeamHiddenLimitError(cells, keptHidden) is { } tooLarge) throw tooLarge;
            // Stored cells of a model disabled system-wide or of a closed channel are kept as they are (hidden, restored when it
            // is enabled again): the DELETE only removes cells whose engine is enabled and whose provider is not in a closed channel.
            var keptEngines = exclusion.DisabledEngines.ToArray();
            var keptProviders = tenantExclusion.DisabledProviders;
            var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
            if (!deviceSchema && requested.Any(c => c.Device is not null)) throw DeviceSchema.Missing();
            await Exec(connection, transaction, """
                INSERT INTO tenant_monitoring_defaults (tenant_id, config_version, updated_by, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 1, UUID_TO_BIN(@user), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE config_version = config_version + 1, updated_by = VALUES(updated_by), updated_at = UTC_TIMESTAMP(6);
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()));
            // As for a brand (ApplySiteTargetsAsync): a changed frequency of a platform is also written to its cell hidden by the closed Google mobile switch.
            var hiddenMobile = keptHidden.Where(c => c.Device == CloroDeviceRules.Android).Select(c => c.Engine).ToHashSet(StringComparer.Ordinal);
            var changed = !platformLevel || hiddenMobile.Count == 0 ? [] : ChangedForeignFrequencies(
                (await Rows(connection, transaction, "SELECT engine, frequency, device FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider;",
                    cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", AnswerProviderDefinition.Cloro.Provider)))
                .Where(row => CloroDeviceRules.Normalize(row[2]) != CloroDeviceRules.Android).Select(row => (row[0], row[1])),
                cells.Where(c => MonitoringProviders.IsMainPlan(c.Provider)).Select(c => (c.Engine, c.Frequency)));
            await Exec(connection, transaction, "DELETE FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant)"
                + (deviceSchema && exclusion.CloroAndroidDisabled ? " AND NOT (provider = 'cloro' AND device = 'android')" : "")
                + (keptEngines.Length == 0 ? "" : $" AND engine NOT IN ({string.Join(", ", keptEngines.Select((_, i) => $"@kept{i}"))})")
                + (keptProviders.Count == 0 ? ";" : $" AND provider NOT IN ({string.Join(", ", keptProviders.Select((_, i) => $"@keptProvider{i}"))});"),
                cancellationToken, [("@tenant", tenantId.ToString()),
                    .. keptEngines.Select((engine, i) => ($"@kept{i}", (object?)engine)),
                    .. keptProviders.Select((provider, i) => ($"@keptProvider{i}", (object?)provider))]);
            // A platform turned off by a platform-level save goes with all its cells, the ones hidden above included.
            foreach (var engine in stoppedPlatforms ?? new HashSet<string>())
                await Exec(connection, transaction, """
                    DELETE FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) AND engine = @engine AND provider IN (@cloro, @platform);
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@engine", engine),
                    ("@cloro", AnswerProviderDefinition.Cloro.Provider), ("@platform", DomesticPlatformDefinition.Provider));
            foreach (var cell in cells)
                await Exec(connection, transaction, $"""
                    INSERT INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency{(deviceSchema ? ", device" : "")})
                    VALUES (UUID_TO_BIN(@tenant), @provider, @engine, @mode, @frequency{(deviceSchema ? ", @device" : "")});
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", cell.Provider), ("@engine", cell.Engine),
                    ("@device", cell.Device ?? ""), ("@mode", cell.StoredMode ?? ""), ("@frequency", MonitoringFrequencyRules.ToStorage(cell.Frequency)));
            foreach (var (engine, frequency) in changed.Where(item => hiddenMobile.Contains(item.Engine)))
                await Exec(connection, transaction, """
                    UPDATE tenant_monitoring_default_cells SET frequency = @frequency WHERE tenant_id = UUID_TO_BIN(@tenant) AND provider = @provider AND engine = @engine AND device = @device;
                    """, cancellationToken, ("@tenant", tenantId.ToString()), ("@provider", AnswerProviderDefinition.Cloro.Provider), ("@engine", engine),
                    ("@device", CloroDeviceRules.Android), ("@frequency", MonitoringFrequencyRules.ToStorage(frequency)));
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
                await ApplyTeamCellsAsync(connection, transaction, tenantId, siteId, site, cells, catalog, migrated, tenantExclusion,
                    cancellationToken, platformLevel);
                affected.Add(siteId);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        foreach (var siteId in affected) await ReconcileNightAfterSaveAsync(tenantId, siteId, cancellationToken);
        return await GetTeamMonitoringConfigAsync(tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SiteTargetsView> FollowTeamDefaultAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request,
        CancellationToken cancellationToken = default)
        => FollowTeamDefaultAsync(tenantId, siteId, request, false, cancellationToken);

    private async Task<SiteTargetsView> FollowTeamDefaultAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request, bool platformLevel,
        CancellationToken cancellationToken)
    {
        if (request is null) throw Error("CONFIG_VERSION_REQUIRED", "缺少 expectedVersion。", 400);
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
            if (request.ExpectedVersion != uint.Parse(site[9])) throw Error("CONFIG_VERSION_CONFLICT", "监控配置已变化，请刷新后重试。", 409);
            // The effective default (saved ?? main brand ?? baseline) is what the team view shows. Its main-brand read locks the
            // brand rows (sites) and then the main brand's site_targets, before this brand's site_targets are locked for the write:
            // tenants → sites → site_targets. The main brand may be this brand itself.
            var cells = (await ReadTeamDefaultAsync(connection, transaction, tenantId, true, () => Task.FromResult(catalog),
                cancellationToken)).Cells;
            // Only the baseline can be empty (no available App platform or Cloro model in the catalog): following it would
            // remove every monitoring target of the brand.
            if (cells.Length == 0)
                throw Error("MONITORING_PROVIDER_UNAVAILABLE", "监控服务尚未配置或不可用，请联系管理员。", 503);
            if (!migrated && cells.Any(c => c.StoredMode is not null || c.Frequency != MonitoringFrequency.Daily))
                throw AnswerModeSchema.Missing();
            await ApplyTeamCellsAsync(connection, transaction, tenantId, siteId, site, cells, catalog, migrated, exclusion,
                cancellationToken, platformLevel);
            await Exec(connection, transaction, "UPDATE site_brand_settings SET monitoring_follows_default = 1 WHERE site_id = UUID_TO_BIN(@site);",
                cancellationToken, ("@site", siteId.ToString()));
            await transaction.CommitAsync(cancellationToken);
        }
        await ReconcileNightAfterSaveAsync(tenantId, siteId, cancellationToken);
        return await GetSiteTargetsAsync(tenantId, siteId, cancellationToken);
    }

    // Materializes the cells for one locked brand and writes them through the single site-target write path (scope = monitoring).
    // platformLevel: the brand's page lists a model disabled system-wide as "enabled, not available", so the default replaces it as well — a brand
    // that has it keeps it with the default's frequency or loses it, one that does not have it is not given it (design §9.5).
    private async Task ApplyTeamCellsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        string[] site, IReadOnlyList<NormalizedTeamCell> cells, IReadOnlyList<CollectionTargetView> catalog, bool migrated,
        CollectionExclusion exclusion, CancellationToken cancellationToken, bool platformLevel = false)
    {
        var existing = await ExistingTargetsAsync(connection, transaction, tenantId, siteId, true, cancellationToken);
        var enabledPlatforms = await EnabledPlatformsIfNeededAsync(connection, transaction, tenantId, siteId, cells, cancellationToken);
        // The platforms of the default, before anything is left out for this brand: any other platform goes with its hidden mobile row.
        var platforms = platformLevel ? cells.Select(c => c.Engine).ToHashSet(StringComparer.Ordinal) : null;
        // 057 / 060: cells of a model disabled system-wide or of a closed channel are not materialized (the catalog has no row for
        // them); the brand's own rows of those models / channels are kept exactly as stored by ApplySiteTargetsAsync.
        cells = platformLevel ? BrandCells(cells, existing, enabledPlatforms, exclusion)
            : cells.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        if (platformLevel) exclusion = exclusion.CloroAndroidOnly;
        // Same anchor zone as PUT /targets: the main plan's zone once it exists, otherwise the brand zone.
        var today = BrandLocalDate(await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, transaction, tenantId, siteId,
            cancellationToken) ?? site[5], DateTimeOffset.UtcNow);
        var normalized = MaterializeCells(cells, existing, site[4], catalog, enabledPlatforms).Select(NormalizeTarget).ToArray();
        await ApplySiteTargetsAsync(connection, transaction, tenantId, siteId, normalized, SiteTargetsScope.Monitoring, today, migrated,
            exclusion, rejectNewlyEnabledHidden: false, cancellationToken, platforms: platforms);
        // A platform may come (back) on another device row than the one a prompt's custom scope names.
        if (platformLevel)
            await ScopeStartedPlatformsAsync(connection, transaction, tenantId, siteId, normalized, normalized.Where(t => t.Eligible
                    && !existing.Any(r => r.Enabled && r.Provider == t.Write.Provider && r.Engine == t.Write.Engine && r.Device == t.Write.Device))
                .Select(t => t.Write.Engine).ToHashSet(StringComparer.Ordinal), cancellationToken);
    }

    // The cells of a platform-level default that apply to one brand: all visible ones, and those of a model disabled system-wide only when the brand
    // already has that platform enabled.
    private static NormalizedTeamCell[] BrandCells(IEnumerable<NormalizedTeamCell> cells, IReadOnlyList<ExistingTargetRow> existing,
        IReadOnlySet<string>? enabledPlatforms, CollectionExclusion exclusion)
        => cells.Where(c => !exclusion.IsTargetChannelDisabled(c.Provider, c.Engine, c.Device) && (!exclusion.IsModelDisabled(c.Engine)
            || enabledPlatforms?.Contains(c.Engine) == true || existing.Any(r => r.Enabled && r.Provider == c.Provider && r.Engine == c.Engine))).ToArray();

    // Once the configuration is converted (094) per-channel domestic cells are refused before anything is written; before it, platform cells are.
    private async Task EnsureCellFormatAsync(IReadOnlyList<NormalizedTeamCell> cells, CancellationToken cancellationToken)
        => await EnsureTargetFormatAsync(cells.Where(cell => MonitoringProviders.IsDomesticPlatform(cell.Provider) || MonitoringProviders.IsLegacyDomestic(cell.Provider))
            .Select(cell => new NormalizedSiteTarget(new SiteTargetWrite(cell.Provider, cell.Engine), null, "", false)).ToArray(), cancellationToken);

    // The brand's domestic platforms that are already on; only read when the cells name one.
    private static async Task<IReadOnlySet<string>?> EnabledPlatformsIfNeededAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, IReadOnlyList<NormalizedTeamCell> cells, CancellationToken cancellationToken)
        => cells.Any(cell => MonitoringProviders.IsDomesticPlatform(cell.Provider))
            ? await EnabledProviderEnginesAsync(connection, transaction, tenantId, siteId, DomesticPlatformDefinition.Provider, cancellationToken) : null;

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
        // catalog) is materialized like the other two, so the first start writes the platforms the team view shows; an empty
        // baseline is left to the caller (PromptMonitoringDefaults.Targets refuses it with 503).
        var teamDefault = await ReadTeamDefaultAsync(connection, null, tenantId, false, Catalog, cancellationToken);
        var cells = teamDefault.Cells.Where(c => !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var existing = await ExistingTargetsAsync(connection, null, tenantId, siteId, false, cancellationToken);
        var enabledPlatforms = await EnabledProviderEnginesAsync(connection, null, tenantId, siteId, DomesticPlatformDefinition.Provider, cancellationToken);
        // Converted (094): the per-channel rows are history, whatever they say.
        if (await PlatformRouteSchema.IsConvertedAsync(connection, null, cancellationToken))
            existing = existing.Where(r => MonitoringProviders.IsMainPlan(r.Provider)).ToArray();
        if (existing.Any(r => r.Enabled) || enabledPlatforms.Count > 0) return null;
        // The baseline starts with the frequency confirmed in the brand's onboarding; a saved default and the main brand's configuration are used as they are.
        if (teamDefault.Source == TeamMonitoringDefaultSource.Baseline)
        {
            var frequency = await OnboardingFrequencySchema.ReadAsync(connection, null, tenantId, siteId, cancellationToken);
            cells = cells.Select(c => c with { Frequency = frequency }).ToArray();
        }
        var result = MaterializeCells(cells, existing, brand[2], await Catalog(), enabledPlatforms);
        // The team default names platforms, none of which is available now. The caller would take an empty list for "no default" and start the brand
        // on every other platform, collecting (and charging) what the team did not choose.
        if (result.Length == 0 && teamDefault.Source != TeamMonitoringDefaultSource.Baseline)
            throw Error("MONITORING_PROVIDER_UNAVAILABLE", "监控服务尚未配置或不可用，请联系管理员。", 503);
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamCellsForFollowersAsync(Guid tenantId,
        IReadOnlyList<TeamMonitoringCellWrite> cells, CancellationToken cancellationToken = default)
        => await MaterializeTeamCellsForFollowersAsync(tenantId, cells, false, cancellationToken);

    private async Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamCellsForFollowersAsync(Guid tenantId,
        IReadOnlyList<TeamMonitoringCellWrite> cells, bool platformLevel, CancellationToken cancellationToken)
    {
        // 057 / 060: the estimate never counts a model disabled system-wide or a closed channel (its cells are ignored, not refused).
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        var normalized = InCatalogOrder(ValidateTeamCells(cells, enforceMonitoringLimit: false))
            .Where(c => platformLevel || !exclusion.IsExcluded(c.Engine, c.Provider, c.Device)).ToArray();
        var catalog = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        EnsureInCatalog(normalized.Where(c => !exclusion.IsModelDisabled(c.Engine)), catalog);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await TeamMonitoringSchema.RequireAsync(connection, null, cancellationToken);
        if (cells.Any(c => CloroDeviceRules.IsAndroid(c.Device))) await DeviceSchema.RequireAsync(connection, null, cancellationToken);
        // Same team limit as the save: the stored hidden cells the save would keep count toward the 20 cells. Reported as a
        // per-brand MONITORING_TOO_LARGE blocker (like a draft over 20 cells), so the estimate and the save agree.
        var teamTooLarge = TeamHiddenLimitError(normalized,
            await KeptHiddenCellsAsync(connection, null, tenantId, platformLevel ? exclusion.CloroAndroidOnly : exclusion, false,
                cancellationToken)) is not null;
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
            var enabledPlatforms = await EnabledPlatformsIfNeededAsync(connection, null, tenantId, siteId, normalized, cancellationToken);
            result.Add(new(siteId, row[1], MaterializeCells(platformLevel ? BrandCells(normalized, existing, enabledPlatforms, exclusion) : normalized,
                existing, row[2], catalog, enabledPlatforms), teamTooLarge));
        }
        return result;
    }
}
