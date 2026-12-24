using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 平台级监控配置（Trellis 12-23-domestic-channel-unify-api，design §2.2 / §9.5）：对外每个平台一项，存储仍是 site_targets 与
/// tenant_monitoring_default_cells 的行。国内平台一行（domestic_platform）；国外平台展开到各设备行，采集方式和单价不变。
/// 写入只触及请求里的平台：旧国内行、因渠道关闭而隐藏的设备行都不改。
/// </summary>
public sealed partial class ManagementStore
{
    /// <summary>一个平台目标或团队单元格的存储行（只含国外平台与国内平台目标）。</summary>
    internal sealed record PlatformRow(string Provider, string Engine, string Country, string Locale, bool Enabled,
        MonitoringFrequency Frequency, DateOnly? Anchor = null, string? Device = null);

    /// <summary>
    /// 平台集合展开后的写入。<see cref="Rows"/> 为要写入的行（启用的，以及请求里停用、但已有存储行的）；
    /// <see cref="Stopped"/> 为要停用的平台，它们的全部行（含隐藏的设备行）一起停用；<see cref="Started"/> 为从停用变为启用的平台。
    /// </summary>
    internal sealed record PlatformExpansion(IReadOnlyList<SiteTargetWrite> Rows, IReadOnlySet<string> Stopped, IReadOnlySet<string> Started);

    /// <inheritdoc />
    public async Task<CollectionPlatformCatalogView> GetPlatformCatalogAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        return new(PlatformCatalog(await TargetCatalogAsync(exclusion, cancellationToken, tenantId), exclusion));
    }

    /// <inheritdoc />
    public async Task<SitePlatformsView> GetSitePlatformsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
    {
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        var catalog = PlatformCatalog(await TargetCatalogAsync(exclusion, cancellationToken, tenantId), exclusion);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await EnsureSiteExists(connection, null, tenantId, siteId, cancellationToken);
        var follows = await TeamMonitoringSchema.IsMigratedAsync(connection, null, cancellationToken);
        var config = await Row(connection, null, $"""
            SELECT target_config_version, {(follows ? "monitoring_follows_default" : "0")} FROM site_brand_settings
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        var rows = await PlatformRowsAsync(connection, null, tenantId, siteId, cancellationToken);
        var samples = await PromptMonitoringScale.SampleCountAsync(connection, null, tenantId, siteId, cancellationToken);
        return new(uint.Parse(config![0], CultureInfo.InvariantCulture), Bool(config[1]), PlatformViews(catalog, rows, exclusion, samples));
    }

    /// <inheritdoc />
    public async Task<SitePlatformsView> PutSitePlatformsAsync(Guid tenantId, Guid siteId, SitePlatformsWrite request,
        CancellationToken cancellationToken = default)
    {
        var wanted = PlatformConfigRules.Validate(request?.Platforms);
        // Read outside the save's transaction: any later change of the brand's targets moves the version and ends this save with 409.
        var exclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var catalog = PlatformCatalog(await TargetCatalogAsync(exclusion, cancellationToken, tenantId), exclusion);
        PlatformExpansion expansion;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await RequireConvertedForAsync(connection, wanted, cancellationToken);
            var brand = await Row(connection, null, """
                SELECT b.default_locale FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
                WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site);
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()))
                ?? throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
            var rows = await PlatformRowsAsync(connection, null, tenantId, siteId, cancellationToken);
            EnsureAvailable(wanted, rows, catalog, exclusion);
            expansion = ExpandPlatforms(wanted, rows, catalog, exclusion, brand[0]);
        }
        var normalized = expansion.Rows.Select(NormalizeTarget).ToArray();
        if (normalized.Count(target => target.Eligible && target.Write.Enabled) > MonitoringMatrix.MaxTargets)
            throw Error("MONITORING_TOO_LARGE", $"每日监控最多启用 {MonitoringMatrix.MaxTargets} 个目标。", 400);
        var instant = await SaveTargetsAsync(tenantId, siteId, request!.ExpectedVersion, normalized, SiteTargetsScope.Monitoring,
            CollectionExclusion.None, true, cancellationToken, expansion);
        var view = await GetSitePlatformsAsync(tenantId, siteId, cancellationToken);
        // Only domestic platforms are collected at once by a save; the foreign ones start with the next round, as before. A brand without an
        // enabled domestic platform, or one that does not monitor yet (no plan), has nothing to report.
        if (instant is null || !view.Platforms.Any(platform => platform is { Enabled: true, Group: PlatformGroup.Domestic })) return view;
        return view with { InstantCollection = PromptMonitoringService.Combine(null, instant,
            instant.Missing > 0 ? await AvailableCreditsAsync(tenantId, cancellationToken) : 0m) };
    }

    /// <inheritdoc />
    public async Task<SitePlatformsView> FollowTeamDefaultPlatformsAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request,
        CancellationToken cancellationToken = default)
    {
        await RequireConvertedAsync(cancellationToken);
        await FollowTeamDefaultAsync(tenantId, siteId, request, true, cancellationToken);
        return await GetSitePlatformsAsync(tenantId, siteId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SiteTargetWrite>> ExpandSitePlatformsAsync(Guid tenantId, Guid siteId, IReadOnlyList<SitePlatformWrite> platforms,
        CancellationToken cancellationToken = default)
    {
        var wanted = PlatformConfigRules.Validate(platforms);
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken);
        var catalog = PlatformCatalog(await TargetCatalogAsync(exclusion, cancellationToken, tenantId), exclusion);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var brand = await Row(connection, null, """
            SELECT b.default_locale FROM sites s JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()))
            ?? throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        return ExpandPlatforms(wanted, await PlatformRowsAsync(connection, null, tenantId, siteId, cancellationToken), catalog, exclusion, brand[0])
            .Rows.Where(row => row.Enabled).ToArray();
    }

    /// <inheritdoc />
    public async Task<TeamMonitoringConfigView> PutTeamPlatformsAsync(Guid tenantId, Guid userId, TeamMonitoringPlatformsWrite request,
        CancellationToken cancellationToken = default)
    {
        // A team default always holds the domestic platforms as well: the whole save waits for the conversion.
        await RequireConvertedAsync(cancellationToken);
        var (cells, stopped) = await TeamExpansionAsync(tenantId, request?.Platforms, true, cancellationToken);
        return await PutTeamMonitoringConfigAsync(tenantId, userId, new TeamMonitoringConfigWrite(request!.ExpectedVersion, cells), cancellationToken, stopped);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamPlatformsForFollowersAsync(Guid tenantId,
        IReadOnlyList<SitePlatformWrite> platforms, CancellationToken cancellationToken = default)
        => await MaterializeTeamCellsForFollowersAsync(tenantId, (await TeamExpansionAsync(tenantId, platforms, false, cancellationToken)).Cells, true, cancellationToken);

    // The team cells of a platform set: the same rules as a brand, judged against the effective default the page shows (also when it only comes
    // from the main brand: a platform shown as enabled but not available is not dropped by the first save).
    private async Task<(IReadOnlyList<TeamMonitoringCellWrite> Cells, IReadOnlySet<string> Stopped)> TeamExpansionAsync(Guid tenantId,
        IReadOnlyList<SitePlatformWrite>? platforms, bool save, CancellationToken cancellationToken)
    {
        var wanted = PlatformConfigRules.Validate(platforms);
        var exclusion = await CurrentExclusionAsync(tenantId, cancellationToken);
        var targets = await TargetCatalogAsync(exclusion, cancellationToken, tenantId);
        var catalog = PlatformCatalog(targets, exclusion);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await TeamMonitoringSchema.RequireAsync(connection, null, cancellationToken);
        var current = await ReadTeamDefaultAsync(connection, null, tenantId, false, () => Task.FromResult(targets), cancellationToken);
        var rows = PlatformRows(current.Cells);
        if (save) EnsureAvailable(wanted, rows, catalog, exclusion);
        var expansion = ExpandPlatforms(wanted, rows, catalog, exclusion, "");
        return (expansion.Rows.Where(row => row.Enabled)
            .Select(row => new TeamMonitoringCellWrite(row.Provider, row.Engine, null, row.Frequency, row.Device)).ToArray(), expansion.Stopped);
    }

    /// <summary>
    /// 平台目录（纯函数）：由目标目录按平台合并，任一行可用即可用。全系统停用或套餐不含的模型不在目录中；旧配置还没有转换（迁移 094）时
    /// 国内平台仍列出，但都不可用。
    /// </summary>
    internal static IReadOnlyList<CollectionPlatformView> PlatformCatalog(IReadOnlyList<CollectionTargetView> catalog, CollectionExclusion exclusion)
        => ModelCatalog.All.Where(entry => !exclusion.IsModelDisabled(entry.Engine))
            .Where(entry => entry.Group == ModelGroup.Domestic || catalog.Any(row => MonitoringProviders.IsMainPlan(row.Provider) && row.Engine == entry.Engine))
            .Select(entry => PlatformView(entry.Engine, catalog.Any(row => row.Engine == entry.Engine && row.Availability == "available"
                && (entry.Group == ModelGroup.Domestic ? MonitoringProviders.IsDomesticPlatform(row.Provider) : MonitoringProviders.IsMainPlan(row.Provider)))))
            .ToArray();

    private static CollectionPlatformView PlatformView(string engine, bool available)
        => new(engine, PlatformConfigRules.DisplayName(engine), PlatformConfigRules.Group(engine), available,
            available ? null : PlatformConfigRules.UnavailableMessage, PromptMonitoringPricing.UnitPrice);

    /// <summary>品牌的平台视图（纯函数）：目录全部平台，之后是已启用但不在目录中的平台（不可用）。</summary>
    internal static IReadOnlyList<SitePlatformView> PlatformViews(IReadOnlyList<CollectionPlatformView> catalog, IReadOnlyList<PlatformRow> rows,
        CollectionExclusion exclusion, int sampleCount)
    {
        var visible = VisibleRows(rows, exclusion).ToLookup(row => row.Engine, StringComparer.Ordinal);
        return catalog.Concat(visible.Where(group => group.Any(row => row.Enabled) && catalog.All(platform => platform.PlatformKey != group.Key))
                .Select(group => group.Key).OrderBy(PlatformConfigRules.Order).ThenBy(engine => engine, StringComparer.Ordinal)
                .Select(engine => PlatformView(engine, false)))
            .Select(platform =>
            {
                var stored = visible[platform.PlatformKey].ToArray();
                var on = stored.Where(row => row.Enabled).ToArray();
                // Enabled device rows may differ: the higher frequency is what the platform shows (design §2.2).
                var shown = on.Length > 0 ? on.First(row => row.Frequency == PlatformConfigRules.Highest(on.Select(item => item.Frequency)))
                    : stored.OrderBy(row => CloroDeviceRules.IsAndroid(row.Device)).FirstOrDefault();
                return new SitePlatformView(platform.PlatformKey, platform.DisplayName, platform.Group, platform.Available, platform.UnavailableMessage,
                    platform.CreditsPerAnswer, on.Length > 0, shown?.Frequency,
                    shown is not null && MonitoringFrequencyRules.IsAnchored(shown.Frequency) ? shown.Anchor : null,
                    platform.Group == PlatformGroup.Domestic ? 1 : Math.Max(1, on.Length) * Math.Max(1, sampleCount));
            }).ToArray();
    }

    /// <summary>
    /// 请求的平台展开成存储行（纯函数，design §2.2 / §9.5）：
    /// <list type="bullet">
    /// <item>省略的可用平台停用；已启用但暂不可用的平台省略时保持原样，只有 enabled 为 false 才停用。</item>
    /// <item>国外平台已启用时，各设备行的启用状态不变，不补启桌面行；请求的频率与读取值（已启用行中较高的）相同就不改各行的频率，不同才写入全部已启用的行。</item>
    /// <item>国外平台从停用变为启用时只启用桌面行：沿用已有行的地区与语言，没有时为 <c>US</c> 与 <paramref name="locale"/>。</item>
    /// </list>
    /// 因渠道关闭而隐藏的设备行（<paramref name="exclusion"/>）不参与展开；平台停用时与其他行一起停用，频率确有修改时由写入路径一并改写。
    /// </summary>
    internal static PlatformExpansion ExpandPlatforms(IReadOnlyList<SitePlatformWrite> wanted, IReadOnlyList<PlatformRow> rows,
        IReadOnlyList<CollectionPlatformView> catalog, CollectionExclusion exclusion, string locale)
    {
        var visible = VisibleRows(rows, exclusion).ToLookup(row => row.Engine, StringComparer.Ordinal);
        var requests = wanted.ToDictionary(platform => platform.PlatformKey, StringComparer.Ordinal);
        var result = new List<SiteTargetWrite>();
        var stopped = new HashSet<string>(StringComparer.Ordinal);
        var started = new HashSet<string>(StringComparer.Ordinal);
        foreach (var engine in requests.Keys.Union(visible.Select(group => group.Key), StringComparer.Ordinal).OrderBy(PlatformConfigRules.Order))
        {
            var stored = visible[engine].ToArray();
            var on = stored.Where(row => row.Enabled).ToArray();
            var request = requests.GetValueOrDefault(engine);
            if (!(request?.Enabled ?? on.Length > 0 && !catalog.Any(platform => platform.PlatformKey == engine && platform.Available)))
            {
                if (on.Length > 0) stopped.Add(engine);
                // The chosen frequency of a platform turned off is remembered on its existing rows; no row is created for it.
                if (request is not null)
                    result.AddRange((on.Length > 0 ? on : stored.OrderBy(row => CloroDeviceRules.IsAndroid(row.Device)).Take(1))
                        .Select(row => Write(row, false, request.Frequency)));
                continue;
            }
            if (on.Length == 0) started.Add(engine);
            if (on.Length > 0)
            {
                var read = PlatformConfigRules.Highest(on.Select(row => row.Frequency));
                result.AddRange(on.Select(row => Write(row, true, request is null || request.Frequency == read ? row.Frequency : request.Frequency)));
            }
            else if (PlatformConfigRules.Group(engine) == PlatformGroup.Domestic)
                result.Add(new(DomesticPlatformDefinition.Provider, engine, DomesticPlatformDefinition.CaptureMode, DomesticPlatformDefinition.Country,
                    DomesticPlatformDefinition.Locale, true, null, request!.Frequency));
            else
            {
                var cloro = AnswerProviderDefinition.Cloro;
                var desktop = stored.Where(row => !CloroDeviceRules.IsAndroid(row.Device)).OrderBy(row => row.Country, StringComparer.Ordinal)
                    .ThenBy(row => row.Locale, StringComparer.Ordinal).FirstOrDefault()
                    ?? new PlatformRow(cloro.Provider, engine, cloro.DefaultCountry, locale.Length == 0 ? cloro.DefaultLocale : locale, false, request!.Frequency);
                result.Add(Write(desktop, true, request!.Frequency));
            }
        }
        return new(result, stopped, started);

        static SiteTargetWrite Write(PlatformRow row, bool enabled, MonitoringFrequency frequency)
            => new(row.Provider, row.Engine, MonitoringProviders.IsDomesticPlatform(row.Provider) ? DomesticPlatformDefinition.CaptureMode
                : AnswerProviderDefinition.Cloro.CaptureMode, row.Country, row.Locale, enabled, null, frequency, row.Device);
    }

    /// <summary>
    /// 平台级保存中频率确有变化的国外平台与新频率（纯函数）：各平台保存前后对外显示的频率（已启用行中较高的）不同，或保存前没有显示为启用。
    /// </summary>
    /// <param name="before">保存前已启用、且在本次写入范围内的行：平台与存储的频率。</param>
    /// <param name="after">本次写入的启用行。</param>
    internal static IReadOnlyList<(string Engine, MonitoringFrequency Frequency)> ChangedForeignFrequencies(
        IEnumerable<(string Engine, string Frequency)> before, IEnumerable<(string Engine, MonitoringFrequency Frequency)> after)
    {
        var shown = before.ToLookup(row => row.Engine, row => MonitoringFrequencyRules.TryParse(row.Frequency, out var frequency) ? frequency : MonitoringFrequency.Daily,
            StringComparer.Ordinal);
        return after.GroupBy(row => row.Engine, row => row.Frequency, StringComparer.Ordinal)
            .Select(group => (Engine: group.Key, Frequency: PlatformConfigRules.Highest(group)!.Value))
            .Where(row => PlatformConfigRules.Highest(shown[row.Engine]) != row.Frequency).ToArray();
    }

    /// <summary>
    /// 新启用一个暂不可用（或不在目录中）的平台时返回 400 PLATFORM_UNAVAILABLE，套餐不含的平台返回 400 PLAN_MODEL_NOT_INCLUDED；已启用的不检查（纯函数）。
    /// </summary>
    internal static void EnsureAvailable(IReadOnlyList<SitePlatformWrite> wanted, IReadOnlyList<PlatformRow> rows,
        IReadOnlyList<CollectionPlatformView> catalog, CollectionExclusion exclusion)
    {
        var on = VisibleRows(rows, exclusion).Where(row => row.Enabled).Select(row => row.Engine).ToHashSet(StringComparer.Ordinal);
        var refused = wanted.Where(platform => platform.Enabled && !on.Contains(platform.PlatformKey)
                && !catalog.Any(item => item.PlatformKey == platform.PlatformKey && item.Available))
            .Select(platform => platform.PlatformKey).ToArray();
        // Not a passing state: the plan has to be changed, so the customer is told so.
        if (refused.Where(exclusion.IsPlanExcluded).ToArray() is { Length: > 0 } outside) throw ModelDisabled(outside, exclusion);
        if (refused.Length > 0)
            throw Error(PlatformConfigRules.UnavailableCode, $"平台（{string.Join("、", refused.Select(PlatformConfigRules.DisplayName))}）暂不可用，不能新启用。", 400);
    }

    // Rows whose device switch is closed (Google mobile) are not part of what the brand sees or edits. A disabled model stays: the platform is
    // still enabled, only not available.
    private static IEnumerable<PlatformRow> VisibleRows(IEnumerable<PlatformRow> rows, CollectionExclusion exclusion)
        => rows.Where(row => !exclusion.IsTargetChannelDisabled(row.Provider, row.Engine, row.Device));

    private static PlatformRow[] PlatformRows(IEnumerable<NormalizedTeamCell> cells)
        => cells.Where(cell => MonitoringProviders.IsDomesticPlatform(cell.Provider) || MonitoringProviders.IsMainPlan(cell.Provider))
            .Select(cell => new PlatformRow(cell.Provider, cell.Engine, MonitoringProviders.IsDomesticPlatform(cell.Provider)
                    ? DomesticPlatformDefinition.Country : AnswerProviderDefinition.Cloro.DefaultCountry,
                MonitoringProviders.IsDomesticPlatform(cell.Provider) ? DomesticPlatformDefinition.Locale : AnswerProviderDefinition.Cloro.DefaultLocale,
                true, cell.Frequency, null, cell.Device)).ToArray();

    /// <summary>团队单元格对外的平台视图：每个平台一项，只列已启用的。</summary>
    private static IReadOnlyList<TeamMonitoringPlatformView> TeamPlatforms(IEnumerable<NormalizedTeamCell> cells,
        IReadOnlyList<CollectionPlatformView> catalog, CollectionExclusion exclusion)
        => PlatformViews(catalog, PlatformRows(cells), exclusion, 1).Where(platform => platform.Enabled)
            .Select(platform => new TeamMonitoringPlatformView(platform.PlatformKey, platform.DisplayName, platform.Group, platform.Available, true,
                platform.Frequency ?? MonitoringFrequency.Daily)).ToArray();

    // The brand's foreign and domestic platform targets, enabled or not; the retired per-channel domestic rows are never part of it.
    private static async Task<IReadOnlyList<PlatformRow>> PlatformRowsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CancellationToken cancellationToken)
    {
        var migrated = await AnswerModeSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        var device = await DeviceSchema.IsMigratedAsync(connection, transaction, cancellationToken);
        return (await Rows(connection, transaction, $"""
                SELECT provider, engine, country, locale, enabled, {(migrated ? "frequency, DATE_FORMAT(frequency_anchor, '%Y-%m-%d')" : "'daily', NULL")},
                       {(device ? "device" : "NULL")}
                FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND provider IN (@cloro, @platform)
                ORDER BY engine, country, locale, target_key;
                """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()),
                ("@cloro", AnswerProviderDefinition.Cloro.Provider), ("@platform", DomesticPlatformDefinition.Provider)))
            .Select(row => new PlatformRow(row[0], row[1], row[2], row[3], Bool(row[4]),
                MonitoringFrequencyRules.TryParse(row[5], out var frequency) ? frequency : MonitoringFrequency.Daily,
                DateOnly.TryParseExact(row[6], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var anchor) ? anchor : null,
                CloroDeviceRules.Normalize(row[7]))).ToArray();
    }

    private async Task RequireConvertedAsync(CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await PlatformRouteSchema.RequireConvertedAsync(connection, null, cancellationToken);
    }

    // Foreign platforms can be saved while the configuration is not converted; enabling a domestic one cannot (design §11.1).
    private static async Task RequireConvertedForAsync(MySqlConnection connection, IEnumerable<SitePlatformWrite> wanted, CancellationToken cancellationToken)
    {
        if (wanted.Any(platform => platform.Enabled && PlatformConfigRules.Group(platform.PlatformKey) == PlatformGroup.Domestic))
            await PlatformRouteSchema.RequireConvertedAsync(connection, null, cancellationToken);
    }

    private async Task<decimal> AvailableCreditsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await Row(connection, null, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", cancellationToken,
            ("@tenant", tenantId.ToString())) is { } row ? decimal.Parse(row[0], CultureInfo.InvariantCulture) : 0m;
    }
}
