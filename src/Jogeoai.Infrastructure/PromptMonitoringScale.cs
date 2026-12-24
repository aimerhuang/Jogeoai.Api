using System.Globalization;
using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 新增提问前的每日监控规模口径：与 <see cref="AutomaticMonitoringSelection"/> 相同的启用提问（含平台范围）、
/// 启用且可监控的目标和计划采样数，经 <see cref="MonitoringMatrix"/> 计数。批量创建的 200 / 1000 校验与预估接口共用这里，
/// 保证预估、创建拦截与下一轮实际预留一致。只读，不加锁；调用方负责事务与锁顺序。
/// </summary>
internal static class PromptMonitoringScale
{
    internal const string TargetInvalidCode = "PROMPT_TARGET_INVALID";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>品牌当前的监控规模输入。</summary>
    /// <param name="Prompts">启用、未归档提问及其平台范围（最多读取 201 条，超过 200 已由 <paramref name="EnabledPromptCount"/> 判定）。</param>
    /// <param name="EnabledPromptCount">品牌启用且未归档的提问数。</param>
    /// <param name="Targets">启用且可参与每日监控的目标，按目标键排序（与计划冻结顺序一致）。</param>
    /// <param name="SampleCount">自动监控计划的采样数；尚无计划时为首轮默认值 1。</param>
    /// <param name="CapacityTargets">时隙规模上限使用的目标。模型停用、国内 API 关闭仍占用原有容量，关闭的 Cloro 安卓不占用；
    /// 为空时同 <paramref name="Targets"/>。检测数与积分只用 <paramref name="Targets"/>。</param>
    internal sealed record Snapshot(IReadOnlyList<MonitoringPromptScope> Prompts, int EnabledPromptCount,
        IReadOnlyList<CloroVisibilityTarget> Targets, int SampleCount, IReadOnlyList<CloroVisibilityTarget>? CapacityTargets = null);

    internal static async Task<IReadOnlyList<CloroVisibilityTarget>> EligibleTargetsAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid tenantId, Guid siteId, CancellationToken ct)
        => (await AutomaticMonitoringSelection.Targets(connection, transaction, tenantId, siteId, false, ct))
            .Select(t => t.Value).OrderBy(CollectionIdentity.TargetKey, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 品牌的平台与存储目标键的对应（Trellis 12-23-domestic-channel-unify，design §2.2）：提问范围库内仍存目标键，对外收发平台标识。
    /// </summary>
    /// <param name="Enabled">已启用的平台 → 它当前启用的目标键（国外平台可能有多个设备行）。</param>
    /// <param name="Platforms">目标键 → 平台，含停用的行；国内各旧渠道的键也映射到同一平台。</param>
    internal sealed record PlatformKeyMap(IReadOnlyDictionary<string, string[]> Enabled, IReadOnlyDictionary<string, string> Platforms)
    {
        /// <summary>存储键对应的平台，按目录顺序去重；对应不到平台的键忽略。</summary>
        internal IReadOnlyList<string> PlatformsOf(IEnumerable<string> keys)
            => keys.Select(key => Platforms.GetValueOrDefault(key)).OfType<string>().Distinct(StringComparer.Ordinal)
                .OrderBy(PlatformConfigRules.Order).ThenBy(platform => platform, StringComparer.Ordinal).ToArray();
    }

    // Fixed keys of the domestic targets: the platform target and the App / web targets it replaced. The domestic API keys carry a mode
    // segment and are mapped from the brand's own rows.
    private static readonly IReadOnlyDictionary<string, string> DomesticKeys = DomesticPlatformDefinition.Engines
        .SelectMany(engine => new[] { CollectionIdentity.PlatformTargetKey(engine), CollectionIdentity.AppTargetKey(engine), CollectionIdentity.WebTargetKey(engine) }
            .Select(key => (key, engine))).ToDictionary(item => item.key, item => item.engine, StringComparer.Ordinal);

    /// <summary>读取品牌的平台与目标键的对应；只读，不加锁。</summary>
    internal static async Task<PlatformKeyMap> PlatformKeysAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT target_key, provider, engine, country, locale, enabled FROM site_targets
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) ORDER BY target_key;
            """, connection, transaction);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        var platforms = new Dictionary<string, string>(DomesticKeys, StringComparer.Ordinal);
        var enabled = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var (key, provider, engine) = (reader.GetString(0), reader.GetString(1), ModelCatalog.Normalize(reader.GetString(2)));
            platforms[key] = engine;
            // A scope may name the Google mobile key of a desktop row that has no mobile row of its own (063).
            if (CloroDeviceRules.SupportsAndroid(provider, engine))
                platforms[CollectionIdentity.TargetKey(provider, engine, AnswerProviderDefinition.Cloro.CaptureMode, reader.GetString(3), reader.GetString(4),
                    null, CloroDeviceRules.Android)] = engine;
            if (!reader.GetBoolean(5) || !MonitoringProviders.IsMainPlan(provider) && !MonitoringProviders.IsDomesticPlatform(provider)) continue;
            if (!enabled.TryGetValue(engine, out var keys)) enabled[engine] = keys = [];
            keys.Add(key);
        }
        return new(enabled.ToDictionary(item => item.Key, item => item.Value.ToArray(), StringComparer.Ordinal), platforms);
    }

    /// <summary>
    /// 把提问的平台范围换成要存储的目标键（按序数排序），平台须为品牌已启用的平台（可以是已启用但暂不可用的）。未知平台返回 400 TARGET_NOT_ALLOWED；
    /// 套餐不含的平台返回 400 PLAN_MODEL_NOT_INCLUDED；为空、重复或未启用返回 400 PROMPT_TARGET_INVALID；旧配置还没有转换（迁移 094）时选择国内平台返回 503 PLATFORM_CONVERSION_PENDING。
    /// <paramref name="stored"/> 是修改前的范围：已在其中、但品牌已停用的平台保留原来的键；其中范围里不展示的平台（全系统停用，或它的键全部因设备开关关闭而隐藏）即使没有提交也保留。
    /// </summary>
    internal static async Task<IReadOnlyList<string>> PlatformScopeAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid tenantId, Guid siteId, IReadOnlyList<string> platformKeys, CancellationToken ct, IReadOnlyCollection<string>? stored = null)
    {
        var map = await PlatformKeysAsync(connection, transaction, tenantId, siteId, ct);
        if (platformKeys?.Any(key => PlatformConfigRules.Group(ModelCatalog.Normalize(key)) == PlatformGroup.Domestic) == true)
            await PlatformRouteSchema.RequireConvertedAsync(connection, transaction, ct);
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, transaction, tenantId, ct);
        var hidden = stored is not { Count: > 0 } ? null
            : (await ModelVisibilityStore.HiddenTargetKeysAsync(connection, transaction, tenantId, siteId, exclusion, ct)).All;
        return PlatformScope(platformKeys!, map, stored, hidden, exclusion);
    }

    /// <summary><see cref="PlatformScopeAsync"/> 的纯函数部分。</summary>
    internal static IReadOnlyList<string> PlatformScope(IReadOnlyList<string> platformKeys, PlatformKeyMap map,
        IReadOnlyCollection<string>? stored = null, IReadOnlySet<string>? hidden = null, CollectionExclusion? exclusion = null)
    {
        var platforms = (platformKeys ?? []).Select(ModelCatalog.Normalize).ToArray();
        if (platforms.Length == 0 || platforms.Any(platform => platform.Length == 0) || platforms.Distinct(StringComparer.Ordinal).Count() != platforms.Length)
            throw Invalid("AI 平台范围必须为至少 1 个、不重复的平台。");
        if (platforms.Any(platform => ModelCatalog.TryGet(platform) is null))
            throw new CollectorStoreException("TARGET_NOT_ALLOWED", "所选平台不受支持。", 400);
        var kept = (stored ?? []).ToLookup(key => map.Platforms.GetValueOrDefault(key) ?? "", StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var platform in platforms)
        {
            if (map.Enabled.TryGetValue(platform, out var current)) keys.UnionWith(current);
            else if (kept[platform].Any()) keys.UnionWith(kept[platform]);
            else if (exclusion?.IsPlanExcluded(platform) == true)
                throw new CollectorStoreException(PlanModelRules.NotIncludedCode,
                    $"模型（{PlatformConfigRules.DisplayName(platform)}）{PlanModelRules.NotIncludedReason}，不能加入平台范围。", 400);
            else throw Invalid("所选 AI 平台须为品牌当前启用的平台。");
        }
        // A platform all of whose stored keys are hidden is not shown in the scope, so leaving it out is not a choice.
        foreach (var group in kept.Where(group => group.Key.Length > 0 && hidden is not null && group.All(hidden.Contains))) keys.UnionWith(group);
        return keys.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 新增或批量创建提问的平台范围：提交的平台覆盖品牌已启用的全部平台时返回空（存为 all，以后新启用的平台自动包含），否则返回要存储的目标键。
    /// </summary>
    internal static async Task<IReadOnlyList<string>?> CreationScopeAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid tenantId, Guid siteId, IReadOnlyList<string> platformKeys, CancellationToken ct)
    {
        var keys = await PlatformScopeAsync(connection, transaction, tenantId, siteId, platformKeys, ct);
        var map = await PlatformKeysAsync(connection, transaction, tenantId, siteId, ct);
        return CoversAll(platformKeys, map) ? null : keys;
    }

    /// <summary>选中的平台是否覆盖品牌已启用的全部平台（纯函数）。</summary>
    internal static bool CoversAll(IEnumerable<string> platformKeys, PlatformKeyMap map)
        => map.Enabled.Count > 0 && map.Enabled.Keys.All(platformKeys.Select(ModelCatalog.Normalize).ToHashSet(StringComparer.Ordinal).Contains);

    /// <summary>自动监控计划（主计划）的采样数；尚无计划时为首轮默认值 1。</summary>
    internal static async Task<int> SampleCountAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId, Guid siteId,
        CancellationToken ct)
    {
        await using var plan = new MySqlCommand("""
            SELECT selection_snapshot FROM collection_schedules
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND name = @name;
            """, connection, transaction);
        plan.Parameters.AddWithValue("@tenant", tenantId.ToString());
        plan.Parameters.AddWithValue("@site", siteId.ToString());
        plan.Parameters.AddWithValue("@name", PromptMonitoringIdentity.ScheduleName);
        // PromptMonitoringService creates the plan with one sample; reconcile keeps the plan's own sample count afterwards.
        return await plan.ExecuteScalarAsync(ct) is string snapshot
            ? JsonSerializer.Deserialize<CollectionScheduleSelection>(snapshot, Json)?.SampleCount ?? 1 : 1;
    }

    internal static async Task<Snapshot> ReadAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var prompts = await AutomaticMonitoringSelection.Prompts(connection, transaction, tenantId, siteId, ct);
        await using var count = new MySqlCommand("""
            SELECT COUNT(*) FROM prompts p JOIN sites s ON s.id = p.site_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND p.site_id = UUID_TO_BIN(@site)
              AND p.enabled = TRUE AND p.archived_at IS NULL;
            """, connection, transaction);
        count.Parameters.AddWithValue("@tenant", tenantId.ToString());
        count.Parameters.AddWithValue("@site", siteId.ToString());
        var enabled = Convert.ToInt32(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        // Match the automatic slot: Android added by 063 cannot block an otherwise valid desktop round while the switch is off.
        // The pre-existing model and domestic API exclusions retain their reserved capacity.
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, transaction, tenantId, ct);
        var allTargets = await EligibleTargetsAsync(connection, transaction, tenantId, siteId, ct);
        var targets = CollectionChannelRules.Visible(allTargets, t => t.Engine, t => t.Provider, exclusion, t => t.Device);
        var capacityTargets = CollectionChannelRules.Visible(allTargets, t => t.Engine, t => t.Provider, exclusion.CloroAndroidOnly, t => t.Device);
        var sampleCount = await SampleCountAsync(connection, transaction, tenantId, siteId, ct);
        return new(prompts, enabled, targets, sampleCount, capacityTargets);
    }

    /// <summary>当前提问加上 <paramref name="added"/> 条使用 <paramref name="scope"/>（null 为 all）的假想新提问。</summary>
    internal static IReadOnlyList<MonitoringPromptScope> WithAdded(Snapshot snapshot, int added, IReadOnlyList<string>? scope)
        => [.. snapshot.Prompts, .. Enumerable.Range(0, Math.Max(0, added)).Select(_ => new MonitoringPromptScope(Guid.NewGuid(), scope))];

    /// <summary>新增后的规模是否超过每日监控上限（200 个问题、20 个目标或每轮 1000 次检测）。</summary>
    internal static bool TooLarge(Snapshot snapshot, int added, IReadOnlyList<string>? scope)
    {
        if (snapshot.EnabledPromptCount + added > MonitoringMatrix.MaxPrompts) return true;
        var prompts = WithAdded(snapshot, added, scope);
        var targets = snapshot.CapacityTargets ?? snapshot.Targets;
        if (MonitoringMatrix.CountChecks(prompts, targets, snapshot.SampleCount) > MonitoringMatrix.MaxChecks) return true;
        return MonitoringMatrix.BuildSelection(prompts, targets, snapshot.SampleCount).Targets.Count > MonitoringMatrix.MaxTargets;
    }

    /// <summary>批量创建前调用：新增 <paramref name="added"/> 条启用提问后超过每日监控规模时抛 400 MONITORING_TOO_LARGE。</summary>
    internal static async Task EnsureCapacityAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        int added, IReadOnlyList<string>? scope, CancellationToken ct)
    {
        if (added <= 0) return;
        var snapshot = await ReadAsync(connection, transaction, tenantId, siteId, ct);
        if (snapshot.EnabledPromptCount + added > MonitoringMatrix.MaxPrompts)
            throw new CollectorStoreException("MONITORING_TOO_LARGE",
                $"自动监控每个品牌最多支持 {MonitoringMatrix.MaxPrompts} 个问题；当前 {snapshot.EnabledPromptCount} 个，本次新增 {added} 个。", 400);
        if (TooLarge(snapshot, added, scope))
            throw new CollectorStoreException("MONITORING_TOO_LARGE",
                $"创建后每轮检测将超过 {MonitoringMatrix.MaxChecks} 次（或目标超过 {MonitoringMatrix.MaxTargets} 个），请减少问题或平台。", 400);
    }

    /// <summary>国内平台部分的规模输入（design §9.5「提问预估」）。</summary>
    /// <param name="CurrentChecks">现有提问在已启用且可用的国内平台上每轮的检测数（已扣除不能采集的提问，采样数固定为 1）。</param>
    /// <param name="TargetKeys">已启用且可用的国内平台的目标键。</param>
    internal sealed record DomesticScale(long CurrentChecks, IReadOnlyCollection<string> TargetKeys);

    /// <summary>
    /// 预估接口的纯计算：当前与新增后的每轮检测、积分、差额和阻断项，合计国内与国外。<paramref name="scope"/> 为 null 表示新增提问使用 all，
    /// 空列表表示没有选中平台（新增部分为 0 次检测，并报告 MONITORING_TARGETS_REQUIRED）。余额不足只体现在 Shortfall。
    /// 国内平台按「<paramref name="added"/> − <paramref name="domesticIneligible"/>」条计算，国外按全部计算；规模上限只约束国外主计划与提问总数。
    /// <paramref name="platformsEnabled"/> 为品牌是否启用了任何平台（暂不可用的也算）：都没有启用时才报告 MONITORING_TARGETS_REQUIRED。
    /// </summary>
    internal static PromptMonitoringEstimateView Estimate(Snapshot snapshot, int added, IReadOnlyList<string>? scope,
        decimal availableCredits, int? planLimit, int planCurrent, bool platformsEnabled = true, DomesticScale? domestic = null, int domesticIneligible = 0)
    {
        var current = MonitoringMatrix.CountChecks(snapshot.Prompts, snapshot.Targets, snapshot.SampleCount) + (domestic?.CurrentChecks ?? 0);
        var addedDomestic = (long)Math.Max(0, added - domesticIneligible) * (domestic?.TargetKeys.Count(key => scope is null || scope.Contains(key, StringComparer.Ordinal)) ?? 0);
        var total = MonitoringMatrix.CountChecks(WithAdded(snapshot, added, scope), snapshot.Targets, snapshot.SampleCount)
            + (domestic?.CurrentChecks ?? 0) + addedDomestic;
        var totalCredits = PromptMonitoringPricing.Estimate(total);
        var blockers = new List<string>();
        if (added > 0 && TooLarge(snapshot, added, scope)) blockers.Add("MONITORING_TOO_LARGE");
        if (added > 0 && planLimit is { } limit && planCurrent + added > limit) blockers.Add("PLAN_LIMIT_EXCEEDED");
        if (!platformsEnabled || added > 0 && scope is { Count: 0 }) blockers.Add("MONITORING_TARGETS_REQUIRED");
        return new PromptMonitoringEstimateView(PromptMonitoringPricing.UnitPrice, snapshot.SampleCount,
            snapshot.EnabledPromptCount, current, PromptMonitoringPricing.Estimate(current),
            total - current, PromptMonitoringPricing.Estimate(total - current),
            total, totalCredits, availableCredits, Math.Max(0m, totalCredits - availableCredits), blockers, domesticIneligible);
    }

    /// <summary>目标预估中的一个已启用可监控单元格；<paramref name="Anchor"/> 为保存后将生效的频率锚点。</summary>
    internal sealed record EstimateCell(CloroVisibilityTarget Target, string Key, string Engine, AnswerMode Mode,
        MonitoringFrequency Frequency, DateOnly? Anchor);

    /// <summary>
    /// 把草稿中已启用、可监控的目标投影为单元格，并按 PUT 的锚点规则推算锚点：目标原本未启用（或不存在）时为今天；
    /// 已启用且频率改为有锚点的频率（3天1次 / 1周1次，<see cref="MonitoringFrequencyRules.IsAnchored"/>）时为今天；否则保留现有锚点。
    /// </summary>
    internal static IReadOnlyList<EstimateCell> ProjectCells(IReadOnlyList<ManagementStore.NormalizedSiteTarget> drafts,
        IReadOnlyList<AutomaticMonitoringSelection.Target> enabledTargets, DateOnly today)
    {
        var existing = new Dictionary<string, AutomaticMonitoringSelection.Target>(StringComparer.Ordinal);
        foreach (var target in enabledTargets) existing.TryAdd(CollectionIdentity.TargetKey(target.Value), target);
        var cells = new List<EstimateCell>();
        foreach (var draft in drafts.Where(d => d.Eligible && d.Write.Enabled))
        {
            var write = draft.Write;
            var definition = AnswerProviderDefinition.TryGet(write.Provider)!;
            var target = AnswerModeRules.Normalize(new CloroVisibilityTarget(write.Provider, write.Engine, write.Locale, write.Country, "{}", draft.StoredMode, write.Device));
            var key = CollectionIdentity.TargetKey(target);
            DateOnly? anchor = today;
            if (existing.TryGetValue(key, out var current)
                && !(MonitoringFrequencyRules.IsAnchored(write.Frequency) && write.Frequency != current.Frequency))
                anchor = current.Anchor;
            cells.Add(new(target, key, write.Engine, write.AnswerMode ?? definition.DefaultAnswerMode, write.Frequency, anchor));
        }
        return cells.OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 目标预估的纯计算：每周检测 = Σ 提问 × 有效单元格（提问平台范围取交集）× 采样数 × 每周轮数；下一轮取品牌时区下一个每日监控时刻
    /// （<paramref name="times"/>，每天只有一轮），只计到期单元格。Shortfall 按下一轮积分计算，只提示，不阻断。
    /// 只含国外平台（主计划）；国内平台与两者合计见 <see cref="AppMonitoringEstimate.Combine"/>。
    /// </summary>
    internal static MonitoringTargetsEstimateView EstimateTargets(Snapshot snapshot, IReadOnlyList<EstimateCell> cells,
        IReadOnlySet<string> unsupportedKeys, DateTimeOffset nowUtc, TimeZoneInfo zone, decimal availableCredits,
        MonitoringRoundTimes? times = null)
    {
        // The service always passes the current round times; pure tests may leave them at the defaults.
        times ??= MonitoringRoundTimes.Default;
        var sample = snapshot.SampleCount;
        var targets = cells.Select(c => c.Target).ToArray();
        var pairs = MonitoringMatrix.Expand(snapshot.Prompts, targets);
        var perKey = pairs.GroupBy(p => p.TargetKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var cellViews = cells.Select(c => new MonitoringTargetCellEstimate(c.Key, c.Engine, c.Mode, c.Frequency,
            MonitoringFrequencyRules.WeeklyRuns(c.Frequency), perKey.GetValueOrDefault(c.Key),
            CloroDeviceRules.ViewDevice(c.Target.Provider, c.Target.Device))).ToArray();
        // every_three_days runs 7/3 times a week: keep two decimals so 3 × 7/3 reads 7 and not 6.999…; every other frequency
        // yields whole numbers and is unchanged by the rounding.
        var weeklyChecks = Math.Round(cellViews.Sum(c => c.PromptCount * (decimal)Math.Max(0, sample) * c.WeeklyRuns), 2,
            MidpointRounding.AwayFromZero);
        // One monitoring round a day: the next slot is always the next main round.
        var (kind, slotAt) = (MonitoringSlotKind.Main, CollectionScheduleCalendar.NextAfter("daily", null, times.Main, zone, nowUtc));
        var slotDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slotAt, zone).DateTime);
        var due = cells.Where(c => MonitoringFrequencyRules.IsDue(c.Frequency, c.Anchor, slotDate, kind)).Select(c => c.Target).ToArray();
        var nextChecks = MonitoringMatrix.CountChecks(snapshot.Prompts, due, sample);
        var nextCredits = PromptMonitoringPricing.Estimate(nextChecks);
        var blockers = new List<string>();
        // Any slot may have every cell due, so the round limits use the full matrix.
        if (cells.Count > MonitoringMatrix.MaxTargets || snapshot.EnabledPromptCount > MonitoringMatrix.MaxPrompts
            || (long)pairs.Count * sample > MonitoringMatrix.MaxChecks)
            blockers.Add("MONITORING_TOO_LARGE");
        // "Nothing would be collected": no cell, or no prompt on one.
        if ((cells.Count == 0 || snapshot.Prompts.Count > 0 && pairs.Count == 0)) blockers.Add("MONITORING_TARGETS_REQUIRED");
        if (cells.Any(c => unsupportedKeys.Contains(c.Key))) blockers.Add(AnswerModeRules.AnswerModeUnsupported);
        return new MonitoringTargetsEstimateView(snapshot.EnabledPromptCount, weeklyChecks, weeklyChecks * PromptMonitoringPricing.UnitPrice,
            nextChecks, nextCredits, cellViews, availableCredits, Math.Max(0m, nextCredits - availableCredits), blockers,
            PromptMonitoringPricing.UnitPrice, sample, slotAt, kind);
    }

    private static CollectorStoreException Invalid(string message) => new(TargetInvalidCode, message, 400);
}
