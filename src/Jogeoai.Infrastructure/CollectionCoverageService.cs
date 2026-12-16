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
/// 品牌当前周期的采集完成度复核（task 12-07-collection-completeness-coverage design「当前周期与组合状态」）。
/// API 渠道按主计划时区的品牌本地今天计算；App 渠道按各平台当前采集频率的周期计算，周期与覆盖口径与 App 规划相同。
/// 一个 REPEATABLE READ 快照内的普通读取：不加锁、不写入、不创建计划。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="monitoring">每日监控服务，提供 API 渠道的补采；不提供时补采的 API 部分为空。</param>
/// <param name="logger">记录 App 渠道补采的结果（不记提问正文与幂等键原文）。</param>
public sealed class CollectionCoverageService(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null,
    IPromptMonitoringService? monitoring = null, ILogger<CollectionCoverageService>? logger = null) : ICollectionCoverageService
{
    /// <inheritdoc />
    public Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, CancellationToken cancellationToken = default)
        => BackfillAsync(tenantId, siteId, idempotencyKey, null, cancellationToken);

    /// <summary>The backfill with the App part's clock (tests pass their own; null = now). The API part always uses now.</summary>
    internal async Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, DateTimeOffset? appNowUtc,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
            throw new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "补采请求必须带 Idempotency-Key。", 400);
        if (!CollectionCoverageRules.IsValidIdempotencyKey(idempotencyKey))
            throw new CollectorStoreException("INVALID_IDEMPOTENCY_KEY", "Idempotency-Key 长度须为 8–191 个字符。", 400);
        await using (var c = database.CreateConnection())
        {
            await c.OpenAsync(ct);
            if (await BrandZoneAsync(c, null, tenantId, siteId, ct) is null)
                throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        }
        var digest = CollectionCoverageRules.BackfillKeyDigest(tenantId, idempotencyKey);
        var api = monitoring is null ? null : await monitoring.BackfillAsync(tenantId, siteId, digest, ct);
        CollectionBackfillAppResult? app;
        try
        {
            app = await AppMonitoringPlan.InsertBackfillSlotAsync(database, tenantId, siteId, appChannel?.Value.IsOpen(tenantId) == true, digest, ct, appNowUtc);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode != 404)
        {
            app = new(CollectionBackfillAppStatus.Skipped, null, 0, 0m, null, [], exception.Code, exception.Message, false);
        }
        if (app is not null)
        {
            var level = app.Status == CollectionBackfillAppStatus.Skipped && app.ReasonCode is not (CollectionCoverageCodes.MonitoringNotStarted
                or "MONITORING_PAUSED" or CollectionCoverageCodes.ScheduledSlotPending) ? LogLevel.Warning : LogLevel.Information;
            logger?.Log(level, "补采 渠道 {Channel} 租户 {TenantId} 品牌 {SiteId} 状态 {Status} 原因 {ReasonCode} 组合 {PairCount} 检测 {CheckCount} 重放 {Replayed} 键摘要 {KeyDigest}",
                "app", tenantId, siteId, app.Status, app.ReasonCode, app.PairCount, app.PairCount, app.Replayed, digest[..8]);
        }
        return new CollectionBackfillView(api, app);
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
        await using var t = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        // Same 404 as the other brand reads: another tenant's brand, a missing brand and an archived brand look the same.
        var brandZone = await BrandZoneAsync(c, t, tenantId, siteId, ct)
            ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        var api = await ApiAsync(c, t, tenantId, siteId, nowUtc, ct, brandZone);
        CollectionCoverageAppView? app = null;
        if (appChannel?.Value.IsOpen(tenantId) == true && await AppChannelSchema.IsMigratedAsync(c, t, ct))
            app = await AppAsync(c, t, tenantId, siteId, brandZone, nowUtc, ct);
        await t.CommitAsync(ct);
        return new CollectionCoverageView(nowUtc, api?.View, app);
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

    // ---------------------------------------------------------------- API channel

    /// <summary>
    /// The API channel's coverage of today together with what the backfill needs: the classified pairs and the enabled targets
    /// they refer to. <see cref="Started"/>: today's collection has begun (today's main slot row exists or today has an
    /// initial run).
    /// </summary>
    internal sealed record ApiCoverage(CollectionCoverageApiView View, CollectionCoverageClassification Classification,
        IReadOnlyList<CloroVisibilityTarget> Targets, bool Started);

    /// <summary>
    /// API 渠道当天的完成度。品牌没有启用的 API 监控目标时返回 null。读取全部走调用方的连接与事务（可以为空），
    /// 普通读取、不加锁，所以也能在立即采集的品牌命名锁内调用（补采）。
    /// <list type="bullet">
    /// <item>当天 = 主计划时区的本地今天；没有主计划时按品牌时区，只返回「监控未开始」。</item>
    /// <item>应采 = 启用提问 × 当天按频率到期、未被 057/060 排除、监控启用时刻不晚于当天主轮时刻的启用 API 目标，套用提问平台范围
    /// （与主时隙同一个 <c>AutomaticMonitoringSelection.Select</c>，名义时刻为当天主计划行的时刻，即主轮时刻）。</item>
    /// <item>当天主时隙 = 主计划当天日期的常规时隙（13 位键），不论它按哪个轮次时刻生成：轮次时刻修改当天已按旧时刻执行的仍算已生成。</item>
    /// <item>已生成 = 当天（本地日的 UTC 区间）建立、发起人为首轮、立即采集、主计划或（已停用的）凌晨计划的运行的检测，与同日去重同一组来源。</item>
    /// </list>
    /// </summary>
    internal static async Task<ApiCoverage?> ApiAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId,
        DateTimeOffset nowUtc, CancellationToken ct, string? brandZone = null)
    {
        var all = await AutomaticMonitoringSelection.Targets(c, t, tenantId, siteId, false, ct);
        if (all.Count == 0) return null;
        brandZone ??= await BrandZoneAsync(c, t, tenantId, siteId, ct) ?? "";
        var plan = await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.ScheduleName, ct);
        var zone = Zone(plan?.TimeZone ?? brandZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        var empty = new CollectionCoverageClassification(NoCounts, []);
        if (plan is null)
            return new(new(CollectionCoverageApiState.NotStarted, today, zone.Id, new(CollectionCoverageSlotStatus.NotGenerated, null),
                NoCounts, [], 0m), empty, [], false);

        // Expected pairs: exactly what today's main slot would select under the current configuration (incl. the tenant's plan).
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(c, t, tenantId, ct);
        var prompts = await AutomaticMonitoringSelection.Prompts(c, t, tenantId, siteId, ct);
        var nominal = AppCycleRules.LocalToUtc(today.ToDateTime(plan.LocalTime), zone);
        var due = all.Where(target => !exclusion.IsExcluded(target.Value)
            && MonitoringFrequencyRules.IsDue(target.Frequency, target.Anchor, today, MonitoringSlotKind.Main)).ToArray();
        var selection = AutomaticMonitoringSelection.Select(prompts, due, plan.Selection, nominal);
        var expected = MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
            .Select(pair => new PromptTargetPair(pair.PromptId, pair.TargetKey)).ToArray();

        // Today's main slot (by date, whatever round time made it) and initial run decide whether today's collection has started.
        var (slotStatus, slotCode) = await MainSlotAsync(c, t, plan.Id, CollectionScheduleCalendar.LocalSlotKey(today, plan.LocalTime), ct);
        var (start, end) = (AutomaticMonitoringSelection.LocalDayStartUtc(today, zone), AutomaticMonitoringSelection.LocalDayStartUtc(today.AddDays(1), zone));
        var initial = PromptMonitoringIdentity.InitialRequestedBy(siteId);
        var started = slotStatus != CollectionCoverageSlotStatus.NotGenerated || await HasRunAsync(c, t, tenantId, siteId, initial, start, end, ct);

        List<string> requestedBy = [initial, PromptMonitoringIdentity.InstantRequestedBy(siteId), $"schedule:{plan.Id:N}"];
        // The retired night plan stays a read-only source: a night run made on the release day still collects its pairs.
        if (await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.NightScheduleName, ct) is { } night) requestedBy.Add($"schedule:{night.Id:N}");
        var checks = await ChecksAsync(c, t, tenantId, siteId, requestedBy, start, end, ct);
        var reason = CollectionCoverageRules.ApiNotGeneratedReason(slotStatus, slotCode);
        var classification = CollectionCoverageRules.Classify(expected, checks, started, _ => reason);

        var byKey = selection.Targets.GroupBy(CollectionIdentity.TargetKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var missing = classification.Missing.Select(item =>
        {
            var target = byKey[item.Pair.TargetKey];
            return new CollectionCoverageMissingItem(item.Pair.PromptId, item.Pair.TargetKey, target.Provider, target.Engine, target.Device,
                item.Status, item.ReasonCode);
        }).ToArray();
        var sampleCount = Math.Clamp(plan.Selection.SampleCount, 1, 10);
        var view = new CollectionCoverageApiView(plan.Enabled ? CollectionCoverageApiState.Active : CollectionCoverageApiState.Paused,
            today, zone.Id, new(slotStatus, slotCode), classification.Counts, missing,
            PromptMonitoringPricing.Estimate((long)missing.Length * sampleCount));
        return new(view, classification, selection.Targets, started);
    }

    private sealed record Plan(Guid Id, bool Enabled, string TimeZone, CollectionScheduleSelection Selection, TimeOnly LocalTime);

    private static async Task<Plan?> PlanAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, string name, CancellationToken ct)
    {
        await using var query = Scoped(c, t, """
            SELECT BIN_TO_UUID(id), enabled, time_zone, selection_snapshot, TIME_FORMAT(local_time, '%H:%i') FROM collection_schedules
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND name = @name ORDER BY created_at, id LIMIT 1;
            """, tenantId, siteId);
        query.Parameters.AddWithValue("@name", name);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(Guid.Parse(reader.GetString(0)), reader.GetBoolean(1), reader.GetString(2),
            JsonSerializer.Deserialize<CollectionScheduleSelection>(reader.GetString(3), Json) ?? new([], [], 1),
            CollectionScheduleCalendar.ParseLocalTime(reader.GetString(4)));
    }

    private static async Task<(CollectionCoverageSlotStatus Status, string? Code)> MainSlotAsync(MySqlConnection c, MySqlTransaction? t,
        Guid planId, string slotKey, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT status, skip_code FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@plan) AND local_slot_key LIKE @prefix AND CHAR_LENGTH(local_slot_key) = 13
            ORDER BY created_at DESC, id DESC LIMIT 1;
            """, c, t);
        query.Parameters.AddWithValue("@plan", planId.ToString());
        query.Parameters.AddWithValue("@prefix", CollectionScheduleStore.RegularKeyPrefix(slotKey));
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (CollectionCoverageSlotStatus.NotGenerated, null);
        var status = reader.GetString(0) switch
        {
            "pending" => CollectionCoverageSlotStatus.Pending,
            "completed" => CollectionCoverageSlotStatus.Completed,
            _ => CollectionCoverageSlotStatus.Skipped,
        };
        return (status, reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1));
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

    // ---------------------------------------------------------------- App channel

    /// <summary>
    /// App 渠道各平台当前周期的完成度（调用方已确认租户开放且 049 已执行）。品牌没有可见的启用 App 目标时返回 null。
    /// <list type="bullet">
    /// <item>应采 = App 规划会产生的组合：启用提问 × 启用 App 目标（App 计划快照同一规则），去掉 057/060 排除的平台、不通过 App 提问规则或被运营排除的提问、
    /// 没有启用入口的平台（<see cref="AppCollectionStore.ReadPlanInputsAsync"/> 与 <see cref="AppCollectionStore.ExpandEligible"/>）。</item>
    /// <item>本周期的任务 = 把「现在」当作即时时隙的名义时刻时，<see cref="AppCollectionStore.CoveredPairsAsync"/> 会算作覆盖的任务
    /// （<see cref="AppCollectionStore.CycleTasksAsync"/>，同一截止上限与创建下限）。</item>
    /// <item>周期起点：该频率下不晚于现在的最近一个到期时隙（与 App 采集状态相同）；还没有到期时隙但已有本周期任务（即时时隙）时，取这些任务的最早创建时间与最晚截止。</item>
    /// </list>
    /// </summary>
    internal static async Task<CollectionCoverageAppView?> AppAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid siteId,
        string brandZone, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(c, t, ct);
        var targets = (await AppMonitoringPlan.TargetsAsync(c, t, tenantId, siteId, ct))
            .Where(target => !exclusion.IsExcluded(target.Value))
            .OrderBy(target => Position(target.Value.Engine)).ToArray();
        if (targets.Length == 0) return null;
        var plan = await PlanAsync(c, t, tenantId, siteId, PromptMonitoringIdentity.AppScheduleName, ct);
        var zone = Zone(plan?.TimeZone ?? await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(c, t, tenantId, siteId, ct) ?? brandZone);

        // Expected pairs, as the App planning would produce them for the current configuration.
        var prompts = await AutomaticMonitoringSelection.Prompts(c, t, tenantId, siteId, ct);
        var selection = AppMonitoringPlan.Snapshot(prompts, targets);
        var inputs = await AppCollectionStore.ReadPlanInputsAsync(c, t, tenantId, siteId, selection, ct, lockRows: false);
        var entries = await AppCollectionStore.EnabledEntriesAsync(c, t, ct);
        var expected = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var excluded = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (inputs.Skip is null)
        {
            foreach (var pair in AppCollectionStore.ExpandEligible(selection, inputs))
            {
                var engine = inputs.Targets[pair.TargetIndex].Engine;
                if (!entries.ContainsKey(engine)) continue;
                if (!expected.TryGetValue(engine, out var list)) expected[engine] = list = [];
                list.Add(pair.PromptId);
            }
            // Prompts that do not enter the App channel, counted on each platform their scope covers.
            var reasons = inputs.Excluded.ToDictionary(item => item.PromptId, item => item.Reason);
            foreach (var pair in MonitoringMatrix.Expand(inputs.Excluded.Select(item => item.PromptId).ToArray(), inputs.Targets, selection.PromptTargets))
            {
                var engine = inputs.Targets[pair.TargetIndex].Engine;
                if (!excluded.TryGetValue(engine, out var list)) excluded[engine] = list = [];
                list.Add(reasons[pair.PromptId]);
            }
        }

        // The tasks of the current cycle: what an instant slot at this moment would count as covered.
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        var instantKey = AppCycleRules.InstantSlotKey(nowLocal);
        var cadences = await AppCollectionStore.CadencesAsync(c, t, tenantId, siteId, ct);
        // The same round times as the planning and the Worker (read in this snapshot, not the process cache).
        var times = await MonitoringRoundSettingsStore.ReadAsync(c, t, ct);
        var coverBound = AppCollectionStore.CoverBoundFunc(times, instantKey, zone, cadences);
        // The current cycle ends where a backfill queued now would end (the planning and the Worker use the same function).
        var cycleEnd = AppCollectionStore.DeadlineFunc(times, instantKey, zone, cadences, backfill: true);
        var tasks = (await AppCollectionStore.CycleTasksAsync(c, t, tenantId, siteId, AppCycleRules.NominalUtc(instantKey, zone), ct, coverBound))
            .GroupBy(task => task.Platform, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var appSkip = plan is null ? null : await LatestSlotAsync(c, t, plan.Id, ct);

        var platforms = new List<CollectionCoverageAppPlatformView>(targets.Length);
        var missingTotal = 0;
        // Missing pairs are priced as a backfill would queue them: by the platform's target mode (deep 15, fast 10).
        var modes = await AppAnswerModeControl.TaskModesAsync(c, t, tenantId, siteId, ct);
        long missingDeep = 0;
        foreach (var target in targets)
        {
            var engine = target.Value.Engine;
            var cycleTasks = tasks.GetValueOrDefault(engine, []);
            // Without an App plan (monitoring never started) there is no cycle yet, whatever the anchor says.
            var cycleStart = plan is null ? null : AppCycleCalendar.CurrentCycleStart(times, target.Frequency, target.Anchor, nowUtc, zone);
            DateTimeOffset? startsAt = null, endsAt = null;
            if (cycleStart is { } local)
            {
                startsAt = AppCycleRules.LocalToUtc(local, zone);
                endsAt = cycleEnd(engine);
                // An instant slot of this cycle may have queued tasks before the cycle's regular slot.
                if (cycleTasks.Length > 0 && cycleTasks.Min(task => task.CreatedAt) < startsAt) startsAt = cycleTasks.Min(task => task.CreatedAt);
            }
            else if (cycleTasks.Length > 0)
                (startsAt, endsAt) = (cycleTasks.Min(task => task.CreatedAt), cycleTasks.Max(task => task.DeadlineAt));
            var started = startsAt is not null;

            // The latest App slot of the App plan (the only App plan since the App evening plan was retired; the tasks of an evening slot
            // made on the release day are still counted through the cycle tasks above).
            var reason = CollectionCoverageRules.AppNotGeneratedReason(appSkip?.SkipCode);
            var classification = CollectionCoverageRules.Classify(
                expected.GetValueOrDefault(engine, []).Select(prompt => new PromptTargetPair(prompt, engine)),
                cycleTasks.Select(task => new CollectionCoverageCheck(new(task.PromptId, engine), task.CheckStatus, task.ErrorCode, task.CreatedAt)),
                started, _ => reason);
            var missing = classification.Missing.Select(item => new CollectionCoverageAppMissingItem(item.Pair.PromptId, item.Status, item.ReasonCode)).ToArray();
            missingTotal += missing.Length;
            if (modes.CheckMode(engine) == AnswerMode.Deep) missingDeep += missing.Length;
            var excludedPrompts = excluded.GetValueOrDefault(engine, []).GroupBy(code => code, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => new AppReasonCount(group.Key, group.Count())).ToArray();
            var lastNotCollected = cycleStart is { } current
                ? await NotCollectedAsync(c, t, tenantId, siteId, engine,
                    AppCycleRules.LocalToUtc(AppCycleRules.PreviousPatternLocal(times, target.Frequency, current), zone), AppCycleRules.LocalToUtc(current, zone), ct)
                : 0;
            platforms.Add(new(engine, startsAt, endsAt, classification.Counts, excludedPrompts, lastNotCollected, missing));
        }
        return new CollectionCoverageAppView(platforms, AppChannelPricing.Estimate(missingTotal - missingDeep, missingDeep));
    }

    private static async Task<(string? SkipCode, DateTimeOffset CreatedAt)?> LatestSlotAsync(MySqlConnection c, MySqlTransaction? t, Guid planId,
        CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT skip_code, created_at FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) ORDER BY created_at DESC, id DESC LIMIT 1;
            """, c, t);
        query.Parameters.AddWithValue("@plan", planId.ToString());
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.IsDBNull(0) ? null : reader.GetString(0), Utc(reader.GetDateTime(1)));
    }

    // Checks of the platform written off as not collected whose task ended in (fromUtc, toUtc]: the previous cycle of the platform
    // (a cycle's tasks end at the next cycle's start).
    private static async Task<int> NotCollectedAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid siteId, string engine,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        await using var query = Scoped(c, t, """
            SELECT COUNT(*) FROM collector_tasks task JOIN visibility_checks chk ON chk.id = task.check_id
            WHERE task.tenant_id = UUID_TO_BIN(@tenant) AND task.channel = @channel AND task.platform_code = @platform
              AND task.deadline_at > @from AND task.deadline_at <= @to
              AND chk.tenant_id = UUID_TO_BIN(@tenant) AND chk.site_id = UUID_TO_BIN(@site) AND chk.status = 'cancelled';
            """, tenantId, siteId);
        query.Parameters.AddWithValue("@channel", AppChannelDefinition.CollectorChannel);
        query.Parameters.AddWithValue("@platform", engine);
        query.Parameters.AddWithValue("@from", fromUtc.UtcDateTime);
        query.Parameters.AddWithValue("@to", toUtc.UtcDateTime);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------- helpers

    private static int Position(string engine)
    {
        for (var i = 0; i < AppChannelDefinition.Engines.Count; i++)
            if (string.Equals(AppChannelDefinition.Engines[i], engine, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }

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
