using System.Data;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 品牌当前周期的采集完成度复核（Trellis 12-23-domestic-channel-unify，design §9.5）：以「提问 × 平台」为单位，每个平台一项。
/// 国外平台按主计划时区的品牌本地今天计算；国内平台按各自采集频率的周期计算，任一渠道采到即算已采，周期与覆盖口径与国内平台计划相同。
/// 一个 REPEATABLE READ 快照内的普通读取：不加锁、不写入、不创建计划。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="monitoring">每日监控服务，提供国外平台的补采；不提供时补采只含国内平台。</param>
/// <param name="logger">记录补采的结果（不记提问正文与幂等键原文）。</param>
/// <param name="management">平台目录，决定平台当前是否可用；不提供时用同一数据库的目录。</param>
public sealed class CollectionCoverageService(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null,
    IPromptMonitoringService? monitoring = null, ILogger<CollectionCoverageService>? logger = null, IManagementStore? management = null) : ICollectionCoverageService
{
    private readonly IManagementStore management = management ?? new ManagementStore(database, appChannel: appChannel);

    /// <inheritdoc />
    public Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, CancellationToken cancellationToken = default)
        => BackfillAsync(tenantId, siteId, idempotencyKey, null, cancellationToken);

    /// <summary>
    /// The backfill with the clock of its domestic part (tests pass their own; null = now). The foreign platforms first, as one charged run,
    /// then the domestic ones with as many pairs as the credits left cover.
    /// </summary>
    internal async Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, DateTimeOffset? nowUtc,
        CancellationToken ct)
    {
        CollectionCoverageRules.RequireIdempotencyKey(idempotencyKey);
        await using (var c = database.CreateConnection())
        {
            await c.OpenAsync(ct);
            if (await BrandZoneAsync(c, null, tenantId, siteId, ct) is null)
                throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        }
        var digest = CollectionCoverageRules.BackfillKeyDigest(tenantId, idempotencyKey);
        var foreign = monitoring is null ? null
            : await monitoring.BackfillAsync(tenantId, siteId, null, CollectionCoverageRules.BackfillRunKey(siteId, digest), ct);
        Log("foreign", foreign);
        CollectionBackfillView? domestic;
        try
        {
            domestic = await AppMonitoringPlan.InsertBackfillSlotAsync(database, tenantId, siteId, appChannel?.Value.Scope() ?? AppTenantScope.Closed, digest, ct, nowUtc);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode != 404)
        {
            domestic = CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, exception.Code, exception.Message);
        }
        Log("domestic", domestic);
        return CollectionBackfillRules.Combine(foreign, domestic, admin: false);

        void Log(string part, CollectionBackfillView? result)
        {
            if (result is null) return;
            var level = result.Status == CollectionBackfillStatus.Skipped && result.ReasonCode is not (CollectionCoverageCodes.MonitoringNotStarted
                or "MONITORING_PAUSED" or CollectionCoverageCodes.ScheduledSlotPending) ? LogLevel.Warning : LogLevel.Information;
            logger?.Log(level, "补采 部分 {Part} 租户 {TenantId} 品牌 {SiteId} 状态 {Status} 原因 {ReasonCode} 新排队 {Queued} 重新下发 {Requeued} 采集中 {Leased} 积分不足 {SkippedForCredits} 重放 {Replayed} 键摘要 {KeyDigest}",
                part, tenantId, siteId, result.Status, result.ReasonCode, result.QueuedCount, result.RequeuedCount, result.LeasedCount, result.SkippedForCredits,
                result.Replayed, digest[..8]);
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly CollectionCoverageCounts NoCounts = new(0, 0, 0, 0, 0, 0);

    /// <inheritdoc />
    public Task<CollectionCoverageView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        => GetAsync(tenantId, siteId, DateTimeOffset.UtcNow, cancellationToken);

    /// <summary>The coverage as of <paramref name="nowUtc"/> (tests pass their own clock).</summary>
    internal async Task<CollectionCoverageView> GetAsync(Guid tenantId, Guid siteId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        // Same 404 as the other brand reads: another tenant's brand, a missing brand and an archived brand look the same.
        _ = await BrandZoneAsync(c, null, tenantId, siteId, ct) ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        // The same availability the configuration page shows (its own short reads, before the snapshot).
        var usable = (await management.GetPlatformCatalogAsync(tenantId, ct)).Platforms.Where(platform => platform.Available)
            .Select(platform => platform.PlatformKey).ToHashSet(StringComparer.Ordinal);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var brandZone = await BrandZoneAsync(c, t, tenantId, siteId, ct)
            ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        var converted = await PlatformRouteSchema.IsConvertedAsync(c, t, ct);
        // Pause is one brand-level switch: the main plan's, or the domestic plan's when the brand has no main plan.
        var lead = await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.ScheduleName, ct)
            ?? (converted ? await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.DomesticScheduleName, ct) : null);
        var state = lead is null ? CollectionCoverageState.NotStarted : lead.Enabled ? CollectionCoverageState.Active : CollectionCoverageState.Paused;
        var credits = await AvailableCreditsAsync(c, t, tenantId, ct);
        var parts = new[]
        {
            await ApiAsync(c, t, tenantId, siteId, nowUtc, ct, brandZone) is { } foreign
                ? await ForeignPlatformsAsync(c, t, foreign, usable, credits, nowUtc, ct) : ([], 0),
            converted ? await DomesticPlatformsAsync(c, t, tenantId, siteId, brandZone, usable, credits, nowUtc, ct) : ([], 0),
        };
        await t.CommitAsync(ct);
        var zone = Zone(lead?.TimeZone ?? brandZone);
        return new CollectionCoverageView(nowUtc, state, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime), zone.Id,
            PromptMonitoringPricing.Estimate(parts.Sum(part => part.MissingChecks)),
            parts.SelectMany(part => part.Platforms).OrderBy(platform => PlatformConfigRules.Order(platform.PlatformKey))
                .ThenBy(platform => platform.PlatformKey, StringComparer.Ordinal).ToArray());
    }

    private static CollectionCoveragePlatformView Platform(string engine, bool available, DateTimeOffset? startsAt, DateTimeOffset? endsAt,
        IReadOnlyCollection<CollectionCoveragePairState> states, IReadOnlyList<ExcludedPromptReason> excluded)
        => new(engine, PlatformConfigRules.Group(engine), available, startsAt, endsAt, CollectionCoverageRules.Count(states), excluded,
            states.Where(state => state.Status is CollectionCoverageStatus.Failed or CollectionCoverageStatus.NotGenerated)
                .Select(state => new CollectionCoverageMissingPrompt(state.Pair.PromptId, state.Status,
                    state.Status == CollectionCoverageStatus.Failed ? PublicReasonCodes.Check("failed", state.ReasonCode).Code : state.ReasonCode)).ToArray());

    // A platform that is not available now is not collected any more: only what it already has a task for this cycle counts.
    private static bool HasTask(CollectionCoveragePairState state)
        => state.Status is not (CollectionCoverageStatus.NotGenerated or CollectionCoverageStatus.NotYetScheduled);

    private static async Task<decimal> AvailableCreditsAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, CancellationToken ct)
    {
        await using var query = new MySqlCommand("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", c, t);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        return await query.ExecuteScalarAsync(ct) is { } value and not DBNull ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : 0m;
    }

    // The brand's own zone ("" without settings), or null when the brand is missing, archived or another tenant's.
    private static async Task<string?> BrandZoneAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = Scoped(c, t, """
            SELECT COALESCE(b.time_zone, '') FROM sites s
            LEFT JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site) AND s.status = 'active';
            """, tenantId, siteId);
        return await query.ExecuteScalarAsync(ct) as string;
    }

    // ---------------------------------------------------------------- foreign platforms (main plan)

    /// <summary>
    /// The foreign platforms' coverage of today, per target (a platform may have two device rows). <see cref="Classification"/> covers every
    /// enabled target due today, also of a model that is disabled system-wide or not in the tenant's plan; <see cref="Targets"/> are the ones that may be
    /// collected, which is all the backfill looks at. <see cref="Started"/>: today's collection has begun (today's main slot row exists or today
    /// has an initial run).
    /// </summary>
    internal sealed record ApiCoverage(bool HasPlan, DateOnly LocalDate, TimeZoneInfo Zone, CollectionCoverageClassification Classification,
        IReadOnlyList<CloroVisibilityTarget> Targets, bool Started, IReadOnlyList<AutomaticMonitoringSelection.Target> Enabled,
        IReadOnlySet<string> DueKeys, int SampleCount, MainSlot? Slot);

    /// <summary>The main slot of the day: its status, skip or note code and the pairs of its frozen selection.</summary>
    internal sealed record MainSlot(CollectionCoverageSlotStatus Status, string? Code, IReadOnlySet<PromptTargetPair> Pairs);

    /// <summary>State of the day's main slot row.</summary>
    internal enum CollectionCoverageSlotStatus { Pending, Completed, Skipped }

    /// <summary>
    /// 国外平台当天的完成度。品牌没有启用的国外目标时返回 null。读取全部走调用方的连接与事务（可以为空），
    /// 普通读取、不加锁，所以也能在立即采集的品牌命名锁内调用（补采）。
    /// <list type="bullet">
    /// <item>当天 = 主计划时区的本地今天；没有主计划时按品牌时区，没有应采组合。</item>
    /// <item>应采 = 启用提问 × 当天按频率到期、监控启用时刻不晚于当天主轮时刻的启用目标，套用提问平台范围
    /// （与主时隙同一个 <c>AutomaticMonitoringSelection.Select</c>，名义时刻为当天主计划行的时刻，即主轮时刻）。设备开关已关闭的行不算品牌的目标。</item>
    /// <item>当天主时隙 = 主计划当天日期的常规时隙（13 位键），不论它按哪个轮次时刻生成：轮次时刻修改当天已按旧时刻执行的仍算已生成。</item>
    /// <item>已生成 = 当天（本地日的 UTC 区间）建立、发起人为首轮、立即采集、主计划或（已停用的）凌晨计划的运行的检测，与同日去重同一组来源。</item>
    /// </list>
    /// </summary>
    internal static async Task<ApiCoverage?> ApiAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId,
        DateTimeOffset nowUtc, CancellationToken ct, string? brandZone = null)
    {
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(c, t, tenantId, ct);
        var all = (await AutomaticMonitoringSelection.Targets(c, t, tenantId, siteId, false, ct))
            .Where(target => !exclusion.IsTargetChannelDisabled(target.Value.Provider, target.Value.Engine, target.Value.Device)).ToArray();
        if (all.Length == 0) return null;
        brandZone ??= await BrandZoneAsync(c, t, tenantId, siteId, ct) ?? "";
        var plan = await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.ScheduleName, ct);
        var zone = Zone(plan?.TimeZone ?? brandZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        if (plan is null) return new(false, today, zone, new(NoCounts, []), [], false, all, new HashSet<string>(), 1, null);

        // Expected pairs: what today's main slot would select under the current configuration.
        var prompts = await AutomaticMonitoringSelection.Prompts(c, t, tenantId, siteId, ct);
        var nominal = AppCycleRules.LocalToUtc(today.ToDateTime(plan.LocalTime), zone);
        var due = all.Where(target => MonitoringFrequencyRules.IsDue(target.Frequency, target.Anchor, today, MonitoringSlotKind.Main)).ToArray();
        var selection = AutomaticMonitoringSelection.Select(prompts, due, plan.Selection, nominal);

        // Today's main slot (by date, whatever round time made it) and initial run decide whether today's collection has started.
        var slot = await MainSlotAsync(c, t, plan.Id, CollectionScheduleCalendar.LocalSlotKey(today, plan.LocalTime), ct);
        var (start, end) = (AutomaticMonitoringSelection.LocalDayStartUtc(today, zone), AutomaticMonitoringSelection.LocalDayStartUtc(today.AddDays(1), zone));
        var initial = PromptMonitoringIdentity.InitialRequestedBy(siteId);
        var started = slot is not null || await HasRunAsync(c, t, tenantId, siteId, initial, start, end, ct);

        List<string> requestedBy = [initial, PromptMonitoringIdentity.InstantRequestedBy(siteId), $"schedule:{plan.Id:N}"];
        // The retired night plan stays a read-only source: a night run made on the release day still collects its pairs.
        if (await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.NightScheduleName, ct) is { } night) requestedBy.Add($"schedule:{night.Id:N}");
        var checks = await ChecksAsync(c, t, tenantId, siteId, requestedBy, start, end, ct);
        // A slot waiting for the Worker collects what has no check yet.
        var classification = CollectionCoverageRules.Classify(PairsOf(selection), checks, started && slot?.Status != CollectionCoverageSlotStatus.Pending);
        return new(true, today, zone, classification, selection.Targets.Where(target => !exclusion.IsExcluded(target)).ToArray(), started, all,
            due.Select(target => CollectionIdentity.TargetKey(target.Value)).ToHashSet(StringComparer.Ordinal), Math.Clamp(plan.Selection.SampleCount, 1, 10), slot);
    }

    private static IEnumerable<PromptTargetPair> PairsOf(CollectionScheduleSelection selection)
        => MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets).Select(pair => new PromptTargetPair(pair.PromptId, pair.TargetKey));

    // One item per foreign platform, and the checks a backfill would add.
    private static async Task<(IReadOnlyList<CollectionCoveragePlatformView> Platforms, long MissingChecks)> ForeignPlatformsAsync(MySqlConnection c,
        MySqlTransaction t, ApiCoverage coverage, IReadOnlySet<string> usable, decimal credits, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var times = await MonitoringRoundSettingsStore.ReadAsync(c, t, ct);
        var platforms = new List<CollectionCoveragePlatformView>();
        long missing = 0;
        foreach (var platform in coverage.Enabled.GroupBy(target => PlatformIdentity.Key(target.Value.Engine), StringComparer.Ordinal))
        {
            var keys = platform.Select(target => CollectionIdentity.TargetKey(target.Value)).ToHashSet(StringComparer.Ordinal);
            var available = usable.Contains(platform.Key);
            var states = coverage.Classification.Pairs.Where(state => keys.Contains(state.Pair.TargetKey) && (available || HasTask(state)))
                .Select(state => state.Status != CollectionCoverageStatus.NotGenerated ? state : state with
                {
                    ReasonCode = CollectionCoverageRules.NotGeneratedReason(coverage.Slot?.Pairs.Contains(state.Pair) == true, coverage.Slot?.Code, credits),
                }).ToArray();
            if (available)
                missing += states.LongCount(state => state.Status is CollectionCoverageStatus.Failed or CollectionCoverageStatus.NotGenerated) * coverage.SampleCount;
            // The figures are today's: while today's round is still ahead they belong to no cycle yet.
            DateTimeOffset? startsAt = null, endsAt = null;
            if (coverage.HasPlan && (coverage.Started || !keys.Overlaps(coverage.DueKeys)))
            {
                var starts = platform.Select(target => AppCycleCalendar.CurrentCycleStart(times, target.Frequency, Anchor(target, coverage.LocalDate), nowUtc, coverage.Zone));
                var ends = platform.Select(target => AppCycleCalendar.NextCycleStart(times, target.Frequency, Anchor(target, coverage.LocalDate), nowUtc, coverage.Zone));
                (startsAt, endsAt) = (Utc(starts.Max()), Utc(ends.Min()));
                if (startsAt is null) endsAt = null;
            }
            platforms.Add(Platform(platform.Key, available, startsAt, endsAt, CollectionCoverageRules.ByPrompt(states, platform.Key), []));
        }
        return (platforms, missing);

        // A daily target runs every day whatever its anchor; without one it counts from the day before.
        static DateOnly? Anchor(AutomaticMonitoringSelection.Target target, DateOnly today)
            => target.Anchor ?? (target.Frequency == MonitoringFrequency.Daily ? today.AddDays(-1) : null);
        DateTimeOffset? Utc(DateTime? local) => local is { } value ? AppCycleRules.LocalToUtc(value, coverage.Zone) : null;
    }

    private sealed record Plan(Guid Id, bool Enabled, string TimeZone, CollectionScheduleSelection Selection, TimeOnly LocalTime,
        DateTimeOffset? NextSlotAt);

    private static async Task<Plan?> PlanAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, string name, CancellationToken ct)
    {
        await using var query = Scoped(c, t, """
            SELECT BIN_TO_UUID(id), enabled, time_zone, selection_snapshot, TIME_FORMAT(local_time, '%H:%i'), next_slot_at FROM collection_schedules
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND name = @name ORDER BY created_at, id LIMIT 1;
            """, tenantId, siteId);
        query.Parameters.AddWithValue("@name", name);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(Guid.Parse(reader.GetString(0)), reader.GetBoolean(1), reader.GetString(2),
            JsonSerializer.Deserialize<CollectionScheduleSelection>(reader.GetString(3), Json) ?? new([], [], 1),
            CollectionScheduleCalendar.ParseLocalTime(reader.GetString(4)), reader.IsDBNull(5) ? null : Utc(reader.GetDateTime(5)));
    }

    private static async Task<MainSlot?> MainSlotAsync(MySqlConnection c, MySqlTransaction? t, Guid planId, string slotKey, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT status, skip_code, selection_snapshot FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@plan) AND local_slot_key LIKE @prefix AND CHAR_LENGTH(local_slot_key) = 13
            ORDER BY created_at DESC, id DESC LIMIT 1;
            """, c, t);
        query.Parameters.AddWithValue("@plan", planId.ToString());
        query.Parameters.AddWithValue("@prefix", CollectionScheduleStore.RegularKeyPrefix(slotKey));
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var status = reader.GetString(0) switch
        {
            "pending" => CollectionCoverageSlotStatus.Pending,
            "completed" => CollectionCoverageSlotStatus.Completed,
            _ => CollectionCoverageSlotStatus.Skipped,
        };
        return new(status, reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1),
            JsonSerializer.Deserialize<CollectionScheduleSelection>(reader.GetString(2), Json) is { } selection ? PairsOf(selection).ToHashSet() : []);
    }

    private static async Task<bool> HasRunAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, string requestedBy,
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        await using var query = Scoped(c, t, """
            SELECT EXISTS(SELECT 1 FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
              AND requested_by = @by AND created_at >= @start AND created_at < @end);
            """, tenantId, siteId);
        query.Parameters.AddWithValue("@by", requestedBy);
        query.Parameters.AddWithValue("@start", startUtc);
        query.Parameters.AddWithValue("@end", endUtc);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    // Every check (any status) of today's runs of the given initiators, as prompt × run target key; same join as CollectedPairsAsync.
    private static async Task<IReadOnlyList<CollectionCoverageCheck>> ChecksAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId,
        Guid siteId, IReadOnlyList<string> requestedBy, DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        await using var query = Scoped(c, t, $"""
            SELECT BIN_TO_UUID(c.prompt_id), e.target_key, c.status, c.error_code, c.created_at
            FROM visibility_runs r
            JOIN visibility_checks c ON c.run_id = r.id
            JOIN run_engines e ON e.id = c.run_target_id
            WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site)
              AND r.requested_by IN ({string.Join(", ", requestedBy.Select((_, i) => $"@by{i}"))})
              AND r.created_at >= @start AND r.created_at < @end AND c.prompt_id IS NOT NULL;
            """, tenantId, siteId);
        for (var i = 0; i < requestedBy.Count; i++) query.Parameters.AddWithValue($"@by{i}", requestedBy[i]);
        query.Parameters.AddWithValue("@start", startUtc);
        query.Parameters.AddWithValue("@end", endUtc);
        var checks = new List<CollectionCoverageCheck>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            checks.Add(new(new(Guid.Parse(reader.GetString(0)), reader.GetString(1)), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), Utc(reader.GetDateTime(4))));
        return checks;
    }

    // ---------------------------------------------------------------- domestic platforms

    // A slot of the domestic plan: its pairs, whether it still waits for the Worker and whether it is a backfill's (which queues exactly its pairs,
    // also those written off earlier in the cycle).
    private sealed record DomesticSlot(DateTimeOffset CreatedAt, bool Pending, bool Backfill, string? Code, IReadOnlySet<PromptTargetPair> Pairs);

    /// <summary>
    /// 国内平台各自当前周期的完成度（调用方已确认旧配置已转换），以及补采会新建的检测数。
    /// <list type="bullet">
    /// <item>应采 = 国内平台计划会产生的组合：启用提问 × 启用平台，套用采集范围，去掉不符合提问规则或被人工排除的提问。</item>
    /// <item>本周期的任务 = 把「现在」当作即时时隙的名义时刻时，<see cref="AppCollectionStore.CoveredPairsAsync"/> 会算作覆盖的任务，不论哪个渠道，
    /// 加上转换当周国内官方接口已采的检测。</item>
    /// <item>周期起点：该频率下不晚于现在的最近一次到期轮次；还没有到期轮次但已有本周期任务（即时采集）时，取这些任务的最早创建时间。终点是下一次到期轮次。</item>
    /// <item>还在等待处理的时隙里的组合、以及轮次已到但时隙还没生成时的组合，算未到采集时间，不算缺失。</item>
    /// </list>
    /// </summary>
    private static async Task<(IReadOnlyList<CollectionCoveragePlatformView> Platforms, long MissingChecks)> DomesticPlatformsAsync(MySqlConnection c,
        MySqlTransaction t, Guid tenantId, Guid siteId, string brandZone, IReadOnlySet<string> usable, decimal credits, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var targets = await AppMonitoringPlan.TargetsAsync(c, t, tenantId, siteId, ct, CycleChannel.Platform);
        if (targets.Count == 0) return ([], 0);
        var brand = await AppMonitoringEstimate.BrandPromptsAsync(c, t, tenantId, siteId, ct);
        IReadOnlyList<ExcludedPromptReason> Excluded(string engine) => AppMonitoringEstimate.ExcludedPrompts(brand.Prompts, [engine]).ByReason;
        var plan = await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.DomesticScheduleName, ct);
        // Monitoring never started: there is no cycle, whatever the anchors say.
        if (plan is null)
            return (targets.Select(target => Platform(target.Value.Engine, usable.Contains(target.Value.Engine), null, null, [], Excluded(target.Value.Engine))).ToArray(), 0);

        var zone = Zone(plan.TimeZone);
        var key = AppCycleRules.InstantSlotKey(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        var cadences = await AppCollectionStore.CadencesAsync(c, t, tenantId, siteId, ct, CycleChannel.Platform);
        // The same round times as the planning and the Worker (read in this snapshot, not the process cache).
        var times = await MonitoringRoundSettingsStore.ReadAsync(c, t, ct);
        // Only the period of each platform is used here; which channel collects it does not matter to the coverage.
        var cycle = AppCollectionStore.PlatformCycle.For(times, key, zone, cadences, appOpen: true);
        var tasks = (await AppCollectionStore.CycleTasksAsync(c, t, tenantId, siteId, AppCycleRules.NominalUtc(key, zone), ct,
                AppCollectionStore.CoverBoundFunc(times, key, zone, cadences, CycleChannel.Platform), CycleChannel.Platform))
            .Select(task => new CollectionCoverageCheck(new(task.PromptId, task.Platform), task.CheckStatus, task.ErrorCode, task.CreatedAt))
            .Concat((await AppCollectionStore.ApiCoverChecksAsync(c, t, tenantId, siteId, cycle.PeriodStart, ct))
                .Select(check => new CollectionCoverageCheck(new(check.PromptId, check.Platform), check.Status, null, check.CreatedAt)))
            .ToLookup(check => check.Pair.TargetKey, StringComparer.Ordinal);
        var slots = await DomesticSlotsAsync(c, t, plan.Id, targets.Min(target => cycle.PeriodStart(target.Value.Engine)), ct);
        var skippedRound = await AppCollectionStore.SkippedRoundPairsAsync(c, t, tenantId, siteId, cycle, ct);
        // The round is due and its slot not materialized yet: everything it will collect is scheduled.
        var roundDue = plan.Enabled && plan.NextSlotAt <= nowUtc;

        var platforms = new List<CollectionCoveragePlatformView>(targets.Count);
        long missing = 0;
        foreach (var target in targets)
        {
            var engine = target.Value.Engine;
            var available = usable.Contains(engine);
            var checks = tasks[engine].ToArray();
            var asked = checks.Select(check => check.Pair).ToHashSet();
            var started = AppCycleCalendar.CurrentCycleStart(times, target.Frequency, target.Anchor, nowUtc, zone) is { } local
                ? AppCycleRules.LocalToUtc(local, zone) : (DateTimeOffset?)null;
            // An instant slot of this cycle may have queued tasks before the cycle's regular slot.
            var startsAt = checks.Length > 0 && (started is null || checks.Min(check => check.CreatedAt) < started) ? checks.Min(check => check.CreatedAt) : started;
            var period = cycle.PeriodStart(engine);
            var own = slots.Where(slot => slot.CreatedAt >= period).ToArray();
            bool Scheduled(PromptTargetPair pair) => roundDue && !asked.Contains(pair)
                || own.Any(slot => slot.Pending && (slot.Backfill || !asked.Contains(pair)) && slot.Pairs.Contains(pair));
            string? Reason(PromptTargetPair pair)
            {
                if (skippedRound.Contains((pair.PromptId, engine))) return PublicReasonCodes.Credit;
                var slot = own.FirstOrDefault(slot => slot.Pairs.Contains(pair));
                return CollectionCoverageRules.NotGeneratedReason(slot is not null, slot?.Code, credits);
            }
            var expected = brand.TooLarge ? [] : brand.Prompts
                .Where(prompt => prompt.Eligibility.Eligible && AppMonitoringEstimate.InScope(prompt.Scope, engine, CycleChannel.Platform))
                .Select(prompt => new PromptTargetPair(prompt.Scope.PromptId, engine));
            var states = CollectionCoverageRules.Classify(expected, checks, startsAt is not null, Reason, Scheduled).Pairs
                .Where(state => available || HasTask(state)).ToArray();
            if (available) missing += states.LongCount(state => state.Status is CollectionCoverageStatus.Failed or CollectionCoverageStatus.NotGenerated);
            var endsAt = startsAt is not null && AppCycleCalendar.NextCycleStart(times, target.Frequency, target.Anchor, nowUtc, zone) is { } next
                ? AppCycleRules.LocalToUtc(next, zone) : (DateTimeOffset?)null;
            platforms.Add(Platform(engine, available, startsAt, endsAt, states, Excluded(engine)));
        }
        return (platforms, missing);
    }

    // The domestic plan's slots of the current cycles, newest first, with their pairs as prompt × platform.
    private static async Task<IReadOnlyList<DomesticSlot>> DomesticSlotsAsync(MySqlConnection c, MySqlTransaction t, Guid planId, DateTimeOffset from,
        CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT created_at, status, skip_code, selection_snapshot, JSON_CONTAINS_PATH(selection_snapshot, 'one', '$.backfill') FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@plan) AND created_at >= @from ORDER BY created_at DESC, id DESC;
            """, c, t);
        query.Parameters.AddWithValue("@plan", planId.ToString());
        query.Parameters.AddWithValue("@from", from.UtcDateTime);
        var slots = new List<DomesticSlot>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (JsonSerializer.Deserialize<CollectionScheduleSelection>(reader.GetString(3), Json) is not { } selection) continue;
            slots.Add(new(Utc(reader.GetDateTime(0)), reader.GetString(1) == "pending", Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture) == 1,
                reader.IsDBNull(2) ? null : reader.GetString(2),
                MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
                    .Select(pair => new PromptTargetPair(pair.PromptId, selection.Targets[pair.TargetIndex].Engine)).ToHashSet()));
        }
        return slots;
    }

    // ---------------------------------------------------------------- helpers

    // Same fallback as the monitoring plans: an invalid stored zone reads as Asia/Shanghai.
    private static TimeZoneInfo Zone(string? name)
    {
        try { return CollectionScheduleCalendar.ParseTimeZone(name ?? ""); }
        catch (CollectorStoreException) { return CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai"); }
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static MySqlCommand Scoped(MySqlConnection c, MySqlTransaction? t, string sql, Guid tenantId, Guid siteId)
    {
        var command = new MySqlCommand(sql, c, t);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        return command;
    }
}
