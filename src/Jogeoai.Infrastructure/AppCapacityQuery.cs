using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 与网页端各平台容量的数据读取（design 6.5）。计算在 <see cref="AppCapacityRules"/>；这里只把绑定、平台闸门、App 入口、实测成功次数和
/// 开放租户的需求读出来。预估在自己的只读事务里调用 <see cref="ReadAsync"/>；运营视图与每日汇报（阶段 8B）调用
/// <see cref="GetPlatformCapacitiesAsync"/>。只读，不加锁。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 与 AppChannel:OpenToAllTenants）；不提供时没有开放的租户，周需求都是 0。</param>
public sealed class AppCapacityQuery(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null) : IAppCapacityQuery
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPlatformCapacity>> GetPlatformCapacitiesAsync(CancellationToken cancellationToken = default,
        CycleChannel channel = CycleChannel.App)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await AppChannelSchema.RequireAsync(connection, null, cancellationToken);
        var scope = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        var snapshot = channel == CycleChannel.Web ? await ReadWebAsync(connection, null, cancellationToken, scope)
            : await ReadAsync(connection, null, scope, cancellationToken);
        return AppChannelDefinition.Engines.Select(engine => AppCapacityRules.Compute(snapshot.Platforms[engine])).ToArray();
    }

    /// <summary>
    /// One brand's weekly demand on one platform: its enabled prompts that pass the App check and are in scope of the platform,
    /// times the weekly runs of the brand's App target frequency (<see cref="AppMonitoringEstimate.WeeklyDemand"/>).
    /// <paramref name="RoundTasks"/>: the tasks one round can create for it, when all its prompts are due (domestic platform targets of a brand
    /// whose plan is on; 0 otherwise).
    /// </summary>
    internal sealed record BrandDemand(Guid TenantId, Guid SiteId, long Demand, long RoundTasks = 0);

    /// <summary>
    /// Everything the capacity of every platform is computed from. <see cref="Platforms"/> carries the stored total demand;
    /// <see cref="ForBrand"/> recomputes it with one brand's demand replaced (the estimate's draft).
    /// </summary>
    internal sealed record Snapshot(IReadOnlyDictionary<string, AppPlatformCapacityInput> Platforms,
        IReadOnlyDictionary<string, IReadOnlyList<BrandDemand>> Demands)
    {
        internal AppBrandCapacityShare ForBrand(string platform, Guid tenantId, Guid siteId, long brandDemand)
        {
            var others = Demands.GetValueOrDefault(platform, [])
                .Where(demand => demand.TenantId != tenantId || demand.SiteId != siteId).Select(demand => demand.Demand).ToArray();
            return AppCapacityRules.ForBrand(Platforms[platform], others, brandDemand);
        }
    }

    /// <summary>
    /// Reads the inputs of every known platform (049 must be applied) and assembles them with <see cref="AppCapacityRules.Inputs"/>.
    /// Bindings: every App binding (channel 'app' from 090; web accounts are counted by <see cref="ReadWebAsync"/>) with its own status and its node's status (the rules count active bindings on active nodes only,
    /// for the rate limit and for the device time); from 075, on a platform whose deep-thinking switch is on, a binding that did
    /// not declare the answer-mode switch counts as not active. Task durations: per accepted App result whose accepted row falls in the last
    /// 14 Asia/Shanghai days including today, the time from the 'leased' row of the same task and lease version to the
    /// 'accepted' row; results without such a leased row are not samples. Demand: brands of the open tenants with an enabled
    /// App target on the platform (active brands only), their enabled prompts that pass the App check, are not excluded by an
    /// operator and whose scope covers the platform, times the weekly runs of that target's frequency (weekly: × 1).
    /// </summary>
    internal static async Task<Snapshot> ReadAsync(MySqlConnection c, MySqlTransaction? t, AppTenantScope openTenants, CancellationToken ct)
    {
        var demands = await DemandsAsync(c, t, openTenants, ct);
        await AddPlatformDemandsAsync(c, t, CycleChannel.App, openTenants, demands, ct);
        // 075: on a platform whose deep-thinking switch is on every task carries a required answer mode, so only the bindings
        // that declared the mode switch can collect there; the others do not count (design 2.6). Without the switch, or before
        // 075, the query is the one it was.
        var modeGate = await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct)
            ? """
               AND (b.answer_mode_control = 1 OR COALESCE((SELECT p.answer_mode_control FROM collector_app_platform_states p
                                                           WHERE p.platform_code = b.platform_code), 0) = 0)
              """
            : "";
        // 090: web accounts share the binding table; only App bindings make App capacity (12-21-web-channel-monitoring design 8).
        var appOnly = await AppBindingChannelSql.AppOnlyAsync(c, t, "b", ct);
        var entries = (await QueryRowsAsync(c, t, """
                SELECT DISTINCT e.platform_code FROM collector_platform_entries e
                LEFT JOIN collector_app_platform_states p ON p.platform_code = e.platform_code
                WHERE e.channel = 'consumer_app' AND e.region = 'cn' AND e.enabled = TRUE AND p.paused_at IS NULL;
                """, ct)).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        return await AssembleAsync(c, t, AppChannelDefinition.Engines, modeGate, appOnly, entries, demands, ct);
    }

    /// <summary>
    /// 网页端各平台的容量输入（Trellis 12-21-web-channel-monitoring design 7 / 8）：与 <see cref="ReadAsync"/> 同一套公式
    /// （<see cref="AppCapacityRules"/>），但只看 channel = 'web' 的绑定（090 之前没有网页绑定，容量为 0），入口看 consumer_web
    /// 与网页端自己的平台暂停（093，不看 App 的暂停与深度思考开关），实测耗时只取网页绑定的成功结果；需求是全部租户（网页不设开放名单）里启用了该平台网页端目标
    /// （web_collector）的活跃品牌的「通过静态检查、范围覆盖网页端目标键的启用提问数 × 该目标频率的每周次数」之和（App 人工排除不作用于网页）。
    /// 平台为 <see cref="WebChannelDefinition.Engines"/>（含文心）。只读，不加锁；预估在自己的只读事务里调用，用
    /// <see cref="Snapshot.ForBrand"/> 换上草稿品牌的需求，用 <see cref="AppCapacityRules.Compute"/> 得到各平台的视图。
    /// </summary>
    internal static async Task<Snapshot> ReadWebAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct, AppTenantScope? openTenants = null)
    {
        var demands = await WebDemandsAsync(c, t, ct);
        await AddPlatformDemandsAsync(c, t, CycleChannel.Web, openTenants ?? AppTenantScope.Closed, demands, ct);
        var webOnly = await AppBindingChannelSql.WebOnlyAsync(c, t, "b", ct);
        var paused = await PlatformRouteSchema.IsMigratedAsync(c, t, ct)
            ? " AND NOT EXISTS (SELECT 1 FROM collector_web_platform_states p WHERE p.platform_code = e.platform_code AND p.paused_at IS NOT NULL)" : "";
        var entries = (await QueryRowsAsync(c, t, $"""
                SELECT DISTINCT e.platform_code FROM collector_platform_entries e
                WHERE e.channel = '{WebChannelDefinition.CollectorChannel}' AND e.region = 'cn' AND e.enabled = TRUE{paused};
                """, ct)).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        return await AssembleAsync(c, t, WebChannelDefinition.Engines, "", webOnly, entries, demands, ct);
    }

    /// <summary>网页端各平台的周容量视图（<see cref="ReadWebAsync"/> + <see cref="AppCapacityRules.Compute"/>），顺序同 <see cref="WebChannelDefinition.Engines"/>。</summary>
    internal static IReadOnlyList<AppPlatformCapacity> WebCapacities(Snapshot snapshot)
        => WebChannelDefinition.Engines.Select(engine => AppCapacityRules.Compute(snapshot.Platforms[engine])).ToArray();

    private static async Task<Snapshot> AssembleAsync(MySqlConnection c, MySqlTransaction? t, IReadOnlyList<string> engines, string modeGate,
        string channelFilter, IReadOnlySet<string> entries, Dictionary<string, List<BrandDemand>> demands, CancellationToken ct)
    {
        var bindings = (await QueryRowsAsync(c, t, $"""
                SELECT b.node_id, b.device_id, b.platform_code,
                       b.status = 'active' AND b.last_seen_at > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.BindingOfflineMinutes} MINUTE
                         AND (b.cooldown_until IS NULL OR b.cooldown_until <= UTC_TIMESTAMP(6)){modeGate}, n.status = 'active'
                FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                WHERE TRUE{channelFilter};
                """, ct))
            .Select(row => new AppPoolBinding(row[0], row[1], row[2], AppPoolRules.DeviceCooldownSeconds, null, Flag(row[3]), Flag(row[4])))
            .ToArray();
        // Asia/Shanghai days, the same fixed offset as the platform daily cap (CollectorSessionDispatch.ShanghaiDayStartSql).
        // The accepted rows are found through the bindings (ix_collector_attempts_app_binding_quota); the leased row of the same
        // task and lease version through ix_collector_attempts_task_created.
        var durations = (await QueryRowsAsync(c, t, $"""
                SELECT b.platform_code,
                       TIMESTAMPDIFF(MICROSECOND,
                           (SELECT MIN(l.created_at) FROM collector_attempts l
                            WHERE l.collector_task_id = a.collector_task_id AND l.lease_version = a.lease_version AND l.event_kind = 'leased'),
                           a.created_at)
                FROM collector_app_bindings b
                JOIN collector_attempts a ON a.app_binding_id = b.id AND a.event_kind = 'accepted'
                    AND a.created_at >= {CollectorSessionDispatch.ShanghaiDayStartSql} - INTERVAL {AppCapacityRules.MeasurementWindowDays - 1} DAY
                WHERE TRUE{channelFilter};
                """, ct))
            .Where(row => row[1].Length > 0)
            .GroupBy(row => row[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyList<double>)group.Select(row => long.Parse(row[1], CultureInfo.InvariantCulture) / 1_000_000d).ToArray(),
                StringComparer.Ordinal);
        var inputs = AppCapacityRules.Inputs(engines, bindings, new Dictionary<string, (int, int?)>(), entries, durations,
            demands.ToDictionary(pair => pair.Key, pair => pair.Value.Sum(demand => demand.Demand), StringComparer.Ordinal));
        return new Snapshot(inputs.ToDictionary(input => input.Platform, StringComparer.Ordinal),
            demands.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<BrandDemand>)pair.Value, StringComparer.Ordinal));
    }

    // The demand of the domestic platform targets (12-23-domestic-channel-unify) falls on the channel each platform is collected on now, by its
    // main / backup settings; the per-channel targets counted by the two readers around this one are all off once the configuration is converted.
    // openTenants only decides which brands may use the App channel. Nothing is added before the conversion.
    private static async Task AddPlatformDemandsAsync(MySqlConnection c, MySqlTransaction? t, CycleChannel channel, AppTenantScope openTenants,
        Dictionary<string, List<BrandDemand>> result, CancellationToken ct)
    {
        if (!await PlatformRouteSchema.IsConvertedAsync(c, t, ct)) return;
        var open = await PlatformRouteResolver.CurrentAsync(c, t, true, ct);
        var closed = await PlatformRouteResolver.CurrentAsync(c, t, false, ct);
        var targets = await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(st.tenant_id), BIN_TO_UUID(st.site_id), st.engine, st.frequency,
                   EXISTS (SELECT 1 FROM collection_schedules plan WHERE plan.site_id = st.site_id AND plan.name = @plan AND plan.enabled = TRUE)
            FROM site_targets st
            JOIN sites s ON s.id = st.site_id AND s.tenant_id = st.tenant_id
            WHERE st.provider = @provider AND st.enabled = TRUE AND s.status = 'active'
            ORDER BY st.tenant_id, st.site_id, st.engine;
            """, ct, ("@provider", DomesticPlatformDefinition.Provider), ("@plan", PromptMonitoringIdentity.DomesticScheduleName));
        foreach (var brand in targets.GroupBy(row => (Tenant: Guid.Parse(row[0]), Site: Guid.Parse(row[1]))))
        {
            var routes = openTenants.Contains(brand.Key.Tenant) ? open : closed;
            var rows = brand.Where(row => routes.GetValueOrDefault(row[2])?.Channel == channel).ToArray();
            if (rows.Length == 0) continue;
            var prompts = await AppMonitoringEstimate.BrandPromptsAsync(c, t, brand.Key.Tenant, brand.Key.Site, ct);
            foreach (var row in rows)
            {
                if (!result.TryGetValue(row[2], out var list)) result[row[2]] = list = [];
                var demand = AppMonitoringEstimate.Demand(prompts, row[2], CycleChannel.Platform);
                list.Add(new BrandDemand(brand.Key.Tenant, brand.Key.Site, AppMonitoringEstimate.WeeklyDemand(demand,
                    MonitoringFrequencyRules.TryParse(row[3], out var frequency) ? frequency : MonitoringFrequency.Daily), Flag(row[4]) ? demand : 0));
            }
        }
    }

    private static async Task<Dictionary<string, List<BrandDemand>>> WebDemandsAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var result = new Dictionary<string, List<BrandDemand>>(StringComparer.Ordinal);
        var targets = await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(st.tenant_id), BIN_TO_UUID(st.site_id), st.engine, st.frequency FROM site_targets st
            JOIN sites s ON s.id = st.site_id AND s.tenant_id = st.tenant_id
            WHERE st.provider = @provider AND st.enabled = TRUE AND s.status = 'active'
            ORDER BY st.tenant_id, st.site_id, st.engine;
            """, ct, ("@provider", WebChannelDefinition.Provider));
        foreach (var brand in targets.Where(row => WebChannelDefinition.IsPlatform(row[2]))
                     .GroupBy(row => (Tenant: Guid.Parse(row[0]), Site: Guid.Parse(row[1]))))
        {
            var prompts = await WebBrandPromptsAsync(c, t, brand.Key.Tenant, brand.Key.Site, ct);
            foreach (var row in brand.DistinctBy(row => row[2], StringComparer.Ordinal))
            {
                var engine = row[2];
                var key = CollectionIdentity.WebTargetKey(engine);
                var demand = prompts.TooLarge ? 0 : prompts.Prompts.Count(prompt => prompt.Eligible
                    && (prompt.Scope.TargetKeys is not { } keys || keys.Contains(key, StringComparer.Ordinal)));
                var frequency = MonitoringFrequencyRules.TryParse(row[3], out var parsed) ? parsed : AppChannelDefinition.DefaultFrequency;
                if (!result.TryGetValue(engine, out var list)) result[engine] = list = [];
                list.Add(new BrandDemand(brand.Key.Tenant, brand.Key.Site, AppMonitoringEstimate.WeeklyDemand(demand, frequency)));
            }
        }
        return result;
    }

    // The brand's enabled prompts (at most 201, as the plan reads them) with the static App prompt check; operator exclusions are
    // an App decision and do not apply to the web channel.
    private static async Task<(IReadOnlyList<(MonitoringPromptScope Scope, bool Eligible)> Prompts, bool TooLarge)> WebBrandPromptsAsync(
        MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var scopes = await AutomaticMonitoringSelection.Prompts(c, t, tenantId, siteId, ct);
        var contents = (await QueryRowsAsync(c, t, """
                SELECT BIN_TO_UUID(p.id), p.content FROM prompts p JOIN sites s ON s.id = p.site_id
                WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND p.site_id = UUID_TO_BIN(@site) AND p.enabled = TRUE AND p.archived_at IS NULL;
                """, ct, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString())))
            .ToDictionary(row => Guid.Parse(row[0]), row => row[1]);
        return (scopes.Select(scope => (scope, contents.TryGetValue(scope.PromptId, out var content)
                && AppPromptRules.Eligibility(content, false).Eligible)).ToArray(),
            scopes.Count > MonitoringMatrix.MaxPrompts);
    }

    private static async Task<Dictionary<string, List<BrandDemand>>> DemandsAsync(MySqlConnection c, MySqlTransaction? t,
        AppTenantScope openTenants, CancellationToken ct)
    {
        var result = new Dictionary<string, List<BrandDemand>>(StringComparer.Ordinal);
        if (openTenants.IsEmpty) return result;
        // The list keeps its own text (joined with "," as it always was); every tenant when the channel is open to all.
        var tenants = openTenants.All
            ? "TRUE"
            : $"st.tenant_id IN ({string.Join(",", openTenants.Tenants.Select((_, i) => $"UUID_TO_BIN(@tenant{i})"))})";
        object[] parameters = [.. openTenants.Parameters("tenant").Select(parameter => (object)parameter), ("@provider", AppChannelDefinition.Provider)];
        var targets = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(st.tenant_id), BIN_TO_UUID(st.site_id), st.engine, st.frequency FROM site_targets st
            JOIN sites s ON s.id = st.site_id AND s.tenant_id = st.tenant_id
            WHERE {tenants} AND st.provider = @provider AND st.enabled = TRUE AND s.status = 'active'
            ORDER BY st.tenant_id, st.site_id, st.engine;
            """, ct, parameters);
        foreach (var brand in targets.Where(row => AppChannelDefinition.SupportsEngine(row[2]))
                     .GroupBy(row => (Tenant: Guid.Parse(row[0]), Site: Guid.Parse(row[1]))))
        {
            var prompts = await AppMonitoringEstimate.BrandPromptsAsync(c, t, brand.Key.Tenant, brand.Key.Site, ct);
            foreach (var row in brand.DistinctBy(row => row[2], StringComparer.Ordinal))
            {
                var engine = row[2];
                var frequency = MonitoringFrequencyRules.TryParse(row[3], out var parsed) ? parsed : AppChannelDefinition.DefaultFrequency;
                if (!result.TryGetValue(engine, out var list)) result[engine] = list = [];
                list.Add(new BrandDemand(brand.Key.Tenant, brand.Key.Site,
                    AppMonitoringEstimate.WeeklyDemand(AppMonitoringEstimate.Demand(prompts, engine), frequency)));
            }
        }
        return result;
    }

    private static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static bool Flag(string value) => value is "1" or "True" or "true";
}
