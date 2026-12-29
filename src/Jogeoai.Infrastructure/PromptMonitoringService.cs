using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Providers.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using System.Globalization;

namespace Jogeoai.Infrastructure;

/// <summary>复用现有 Target、计划和 Run；无需新增业务表。</summary>
/// <param name="database">业务数据库。</param>
/// <param name="management">品牌、提问与站点目标。</param>
/// <param name="schedules">采集计划。</param>
/// <param name="runs">采集运行。</param>
/// <param name="providerSettings">可选 API 回答 Provider 设置；提供时，目标预估按 Provider 当前全局配置检查回答模式能否采集，
/// 立即采集也据此预检豆包、DeepSeek 等 Provider 是否已配置。</param>
/// <param name="keyPool">可选 Cloro key 池；提供时，含 Cloro 目标且池耗尽的立即采集在预留积分前跳过（与时隙预检相同）。</param>
/// <param name="appChannel">可选的 App 渠道开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="logger">记录未建主计划及部分采集的原因。</param>
public sealed partial class PromptMonitoringService(MySqlDatabase database, IManagementStore management,
    ICollectionScheduleStore schedules, ICloroVisibilityStore runs, IAnswerProviderSettingsStore? providerSettings = null,
    ICloroKeyPool? keyPool = null, IOptions<AppChannelOptions>? appChannel = null, ILogger<PromptMonitoringService>? logger = null) : IPromptMonitoringService
{
    // Same switch as ManagementStore: closed for everyone unless the tenant is listed in Collector:AppTenantIds or AppChannel:OpenToAllTenants is on.
    private bool AppOpen(Guid tenantId) => appChannel?.Value.IsOpen(tenantId) == true;

    private const int MonitoringLockSeconds = 5;
    // Same-day retries of an identical pair set after the earlier instant run failed get a numbered key suffix.
    private const int MaxInstantKeyAttempts = 10;
    /// <inheritdoc />
    public async Task<PromptMonitoringView> EnsureAsync(Guid tenantId, Guid siteId,
        CancellationToken cancellationToken = default)
    {
        // What this start collects at once, for the caller to report (PRD D8): the initial run of the foreign platforms and the domestic pairs. Nothing
        // is reported when neither had anything to collect, which is every later start.
        AppMonitoringPlan.InstantPlan? domestic = null;
        InstantCollectionView? foreign = null;
        var view = await EnsureAsync(tenantId, siteId, decision => { if (domestic is not { Missing: > 0 }) domestic = decision ?? domestic; },
            result => foreign = result, false, cancellationToken);
        if (foreign is null && domestic is not { Missing: > 0 }) return view;
        return view with { InstantCollection = Combine(foreign, domestic, domestic is { Missing: > 0 } ? await AvailableCredits(tenantId, cancellationToken) : 0m) };
    }

    // onDomestic hears every decision of the domestic platform plan about collecting now, also when the start is refused afterwards: that plan is
    // reconciled more than once here, and what a refusal of the foreign side leaves running still belongs to the caller's result.
    // onForeign hears the initial run of the foreign platforms, or that the balance did not cover it. foreignRun: the view reports the foreign run only.
    private async Task<PromptMonitoringView> EnsureAsync(Guid tenantId, Guid siteId, Action<AppMonitoringPlan.InstantPlan?> onDomestic,
        Action<InstantCollectionView>? onForeign, bool foreignRun, CancellationToken cancellationToken)
    {
        void Domestic(AppMonitoringPlan.InstantPlan? decision) => onDomestic(decision);
        var brand = await RequireBrand(tenantId, siteId, cancellationToken);
        // MySQL 命名锁跨 API 实例串行化启动；连接持有期间显式释放，避免池化连接遗留锁。
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var lockName = $"prompt-monitor:{siteId:N}";
        await using var acquire = new MySqlCommand("SELECT GET_LOCK(@name, 5);", connection);
        acquire.Parameters.AddWithValue("@name", lockName);
        try
        {
            if (Convert.ToInt32(await acquire.ExecuteScalarAsync(cancellationToken)) != 1)
                throw new CollectorStoreException("MONITORING_BUSY", "监控正在初始化，请稍后重试。", 409);
            var schedule = await FindSchedule(tenantId, siteId, cancellationToken);
            if (schedule is not null)
            {
                await AutomaticMonitoringSelection.ReconcileAsync(database, tenantId, siteId, cancellationToken);
                Domestic(await ReconcileDomesticPlanAsync(tenantId, siteId, true, cancellationToken));
                return await View(tenantId, siteId, await FindSchedule(tenantId, siteId, cancellationToken), cancellationToken, foreignRun);
            }
            // A brand may monitor through the domestic platform plan alone (12-23-domestic-channel-unify). With that plan and no main plan this is not a
            // first start: the brand keeps its own platforms (no team default, no baseline), and the main plan is only added below once it has an
            // enabled foreign platform. While the configuration is not converted domestic platforms are not scheduled at all.
            var converted = await PlatformRouteSchema.IsConvertedAsync(connection, null, cancellationToken);
            var domesticPlan = converted
                ? await FindSchedule(tenantId, siteId, cancellationToken, PromptMonitoringIdentity.DomesticScheduleName) : null;
            var prompts = await EnabledPromptsAsync(tenantId, siteId, cancellationToken);
            if (prompts.Count == 0)
            {
                if (domesticPlan is null) return new PromptMonitoringView([], null, null);
                Domestic(await ReconcileDomesticPlanAsync(tenantId, siteId, true, cancellationToken));
                return await View(tenantId, siteId, null, cancellationToken, foreignRun);
            }
            if (prompts.Count > 200)
                throw new CollectorStoreException("MONITORING_TOO_LARGE", "自动监控每个品牌最多支持 200 个问题。", 400);

            var catalog = await management.GetTargetCatalogAsync(cancellationToken, tenantId);
            var (targets, domesticSide, defaults) = await StartTargetsAsync(connection, tenantId, brand, catalog, converted, domesticPlan is not null, cancellationToken);
            if (defaults is not null) targets = await management.PutSiteTargetsAsync(tenantId, siteId, defaults, cancellationToken);
            // The defaults just written may hold domestic platforms as well: the brand then has a domestic side from its first start.
            domesticSide |= converted && targets.Items.Any(t => t.Enabled && MonitoringProviders.IsDomesticPlatform(t.Provider));
            var selected = SelectMonitoringTargets(targets.Items);
            // The domestic side is ensured first and does not depend on the foreign one, so that a refusal of the foreign side below (provider
            // unavailable, too large) does not keep the domestic platforms from starting; it never gets a run here.
            if (domesticSide)
            {
                Domestic(await DomesticMonitoringPlan.ReconcileAsync(database, tenantId, siteId, AppOpen(tenantId), true, cancellationToken));
                // Domestic platforms only: no main plan, no initial run, no baseline target.
                if (selected.Length == 0)
                {
                    // A normal state, not a fault.
                    LogPlanSkipped(tenantId, siteId, "MONITORING_TARGETS_REQUIRED", LogLevel.Information);
                    return await View(tenantId, siteId, null, cancellationToken, foreignRun);
                }
            }
            if (selected.Length == 0)
                throw new CollectorStoreException("MONITORING_TARGETS_REQUIRED", "请启用至少一个可用于每日监控的采集目标。", 409);
            var availableModels = catalog.Where(t => t.Availability == "available").Select(t => (t.Provider, t.Engine)).ToHashSet();
            // Same matrix as the daily slot: 'all' prompts × every target, custom prompts × their enabled scope.
            // Without custom prompts this is exactly the historical cartesian selection.
            var scopes = await PromptScopes(tenantId, siteId, cancellationToken);
            var selection = MonitoringMatrix.BuildSelection(
                prompts.Select(p => scopes.GetValueOrDefault(p.PromptId) ?? new MonitoringPromptScope(p.PromptId)).ToArray(),
                selected.Select(ManagementStore.MonitoringTarget)
                    .OrderBy(CollectionIdentity.TargetKey).ToArray(), 1);
            // No prompt is collected on an enabled foreign platform. With a domestic side this is a valid state (every prompt scoped to domestic
            // platforms): there is no main plan to create. Without one it is refused as before.
            if (selection.PromptIds.Count == 0 && domesticSide)
            {
                LogPlanSkipped(tenantId, siteId, "MONITORING_TARGETS_REQUIRED");
                return await View(tenantId, siteId, null, cancellationToken, foreignRun);
            }
            if (selection.PromptIds.Count == 0)
                throw new CollectorStoreException("MONITORING_TARGETS_REQUIRED", "已启用问题所选的 AI 平台均未启用，请启用平台或调整问题的平台范围。", 409);
            if (selection.Targets.Count > 20 || MonitoringMatrix.CountChecks(selection) > MonitoringMatrix.MaxChecks)
                throw new CollectorStoreException("MONITORING_TOO_LARGE", "监控目标最多 20 个，每轮最多 1000 次检测。", 400);
            var initial = MonitoringMatrix.WithoutTargets(selection, t => !availableModels.Contains((t.Provider, t.Engine)));
            if (MonitoringMatrix.CountChecks(initial) == 0)
                throw new CollectorStoreException("MONITORING_PROVIDER_UNAVAILABLE", "监控服务当前不可用，请联系管理员检查采集配置。", 503);
            // Pause is one brand-level switch: a brand whose domestic plan is paused gets its main plan paused as well, without an initial run.
            var paused = domesticPlan is { Enabled: false };
            // Internal entry point: the public CreateAsync refuses the reserved monitoring names.
            // The store re-reads the main round time in its insert transaction; the cached value only fills the command.
            var roundTimes = await MonitoringRoundSettingsStore.CurrentAsync(database, cancellationToken);
            schedule = await schedules.CreateAutomaticPlanAsync(new(tenantId, siteId, PromptMonitoringIdentity.ScheduleName,
                "daily", null, MonitoringRoundTimes.Format(roundTimes.Main), brand.TimeZone, selection, !paused), cancellationToken);

            // The first run is created only when this monitoring plan is first
            // created. Once the plan exists, a refresh or a re-login must not
            // turn a missed/insufficient day into an ad-hoc catch-up run; the
            // next scheduled slot owns the next attempt.
            if (!paused && !await HasMonitoringRunForLocalDateAsync(tenantId, siteId, schedule, cancellationToken))
            {
                if (initial.Targets.Count < selection.Targets.Count)
                {
                    var providers = selection.Targets.Where(t => !availableModels.Contains((t.Provider, t.Engine)))
                        .Select(t => t.Provider).Distinct().Order(StringComparer.Ordinal);
                    logger?.LogInformation("首轮采集裁剪不可用目标，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName} 原因 {ReasonCode} Provider {Providers}",
                        tenantId, siteId, schedule.Name, CollectionScheduleStore.ProviderTargetsSkippedCode, string.Join(",", providers));
                }
                var initialKey = PromptMonitoringIdentity.InitialRunKey(siteId, brand.SubjectConfigVersion, prompts, initial);
                try
                {
                    var startedAt = DateTimeOffset.UtcNow;
                    var run = await runs.CreateRunAsync(new CreateCloroVisibilityRunCommand(tenantId, siteId, initial.PromptIds,
                        initial.Targets, initialKey, $"prompt-monitor:{siteId:N}", RequireEnabledTargets: true,
                        ChargeMonitoringCredits: true, PromptTargetKeys: initial.PromptTargets), cancellationToken);
                    if (run.CreatedAt >= startedAt.AddTicks(-10)) onForeign?.Invoke(InstantStarted(run.RunId, run.TotalChecks));
                }
                catch (CollectorStoreException exception) when (exception.StatusCode == 402)
                {
                    logger?.LogWarning("首轮监控未运行，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName} 原因 {ReasonCode}",
                        tenantId, siteId, schedule.Name, exception.Code);
                    onForeign?.Invoke(InsufficientCredits(MonitoringMatrix.CountChecks(initial), await AvailableCredits(tenantId, cancellationToken)));
                }
            }
            // The retired night plan (old twice_daily second round) is disabled if it is still enabled; it is never created. Runs
            // after the initial run and is best effort: once the main plan exists a later Ensure never creates the initial run, so a
            // failure here must not abort Ensure. The lazy ReconcileAsync (before each slot, on GET/POST) repeats it.
            try { await AutomaticMonitoringSelection.RetireNightScheduleAsync(database, tenantId, siteId, cancellationToken); }
            catch (Exception exception) when (exception is CollectorStoreException or System.Data.Common.DbException) { }
            // The domestic plan now follows the new main plan (pause flag, zone). Best effort like the night-plan retirement; the lazy reconcile
            // repeats it.
            Domestic(await ReconcileDomesticPlanAsync(tenantId, siteId, true, cancellationToken));
            return await View(tenantId, siteId, schedule, cancellationToken, foreignRun);
        }
        catch (CollectorStoreException exception) when (exception.Code is "MONITORING_TARGETS_REQUIRED"
            or "MONITORING_PROVIDER_UNAVAILABLE" or "MONITORING_TOO_LARGE")
        {
            LogPlanSkipped(tenantId, siteId, exception.Code);
            throw;
        }
        finally
        {
            await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@name);", connection);
            release.Parameters.AddWithValue("@name", lockName);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    // The targets a brand without a main plan starts with: its own, whether it already has a domestic side, and the default ones to write first (null: it
    // keeps its own). Shared by EnsureAsync, which writes them, and the estimate of the first round, which only counts them.
    private async Task<(SiteTargetsView Targets, bool DomesticSide, SiteTargetsWrite? Defaults)> StartTargetsAsync(MySqlConnection connection, Guid tenantId,
        BrandView brand, IReadOnlyList<CollectionTargetView> catalog, bool converted, bool domesticPlan, CancellationToken ct)
    {
        var siteId = brand.SiteId;
        var targets = await management.GetSiteTargetsAsync(tenantId, siteId, ct);
        var domesticSide = domesticPlan || converted
            && (await AppMonitoringPlan.TargetsAsync(connection, null, tenantId, siteId, ct, CycleChannel.Platform)).Count > 0;
        // Not converted: a brand that so far only used domestic channels is not a brand without targets, and is not given the default ones.
        if (domesticSide || !converted && await HasLegacyDomesticAsync(connection, tenantId, siteId, ct)) return (targets, domesticSide, null);
        // A following brand with no enabled monitoring target starts with the effective team default — saved ?? main brand ??
        // baseline, the platforms GET /team/monitoring-config shows (internal write: the follow flag is kept). Otherwise (an
        // individually configured brand, unmigrated 048, an empty baseline) the same baseline rule below.
        if (await management.MaterializeTeamDefaultAsync(tenantId, siteId, ct) is { Count: > 0 } teamDefault)
            return (targets, false, new SiteTargetsWrite(targets.ConfigVersion, teamDefault, SiteTargetsScope.Monitoring));
        // 057 / 060: rows of a model disabled system-wide or of a closed channel are hidden from Items but still stored; such a
        // brand is not "without targets" and never gets the baseline target added while its own models / channels are hidden.
        if (targets.Items.Count > 0 || await HasHiddenTargetsAsync(connection, tenantId, siteId, ct)) return (targets, false, null);
        // 首次引导没有目标选择步骤：默认启用租户目录中全部可用的平台，每个平台一份（与团队默认的系统基线同一规则），频率为引导里确认的频率；
        // Cloro 地区采用 Provider 目录，中文问题仍保持原文。没有可用行时 503 MONITORING_PROVIDER_UNAVAILABLE。
        return (targets, false, new SiteTargetsWrite(targets.ConfigVersion, PromptMonitoringDefaults.Targets(catalog, brand.DefaultLocale,
            await OnboardingFrequencySchema.ReadAsync(connection, null, tenantId, siteId, ct))));
    }

    private void LogPlanSkipped(Guid tenantId, Guid siteId, string code, LogLevel level = LogLevel.Warning) =>
        logger?.Log(level, "监控主计划未创建，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName} 原因 {ReasonCode}",
            tenantId, siteId, PromptMonitoringIdentity.ScheduleName, code);

    /// <inheritdoc />
    public async Task<PromptMonitoringView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
    {
        await RequireBrand(tenantId, siteId, cancellationToken);
        var schedule = await FindSchedule(tenantId, siteId, cancellationToken);
        if (schedule is not null)
        {
            await AutomaticMonitoringSelection.ReconcileAsync(database, tenantId, siteId, cancellationToken);
            schedule = await FindSchedule(tenantId, siteId, cancellationToken);
        }
        // Lazy reconcile of the domestic plan: never starts monitoring (no new plan for a brand that does not monitor yet).
        await ReconcileDomesticPlanAsync(tenantId, siteId, false, cancellationToken);
        return await View(tenantId, siteId, schedule, cancellationToken);
    }

    /// <inheritdoc />
    // Pure read for the administrator's read-only view: GetAsync without either reconcile step (no selection update,
    // no domestic plan, no instant slot).
    public async Task<PromptMonitoringView> ReadAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
    {
        await RequireBrand(tenantId, siteId, cancellationToken);
        var schedule = await FindSchedule(tenantId, siteId, cancellationToken);
        return await View(tenantId, siteId, schedule, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SyncAppPlanAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        => await ReconcileDomesticPlanAsync(tenantId, siteId, false, cancellationToken);

    // What a brand without a plan starts with, over all pages of its list.
    private async Task<List<PromptView>> EnabledPromptsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken)
    {
        var prompts = new List<PromptView>();
        string? cursor = null;
        do
        {
            var page = await management.ListPromptsAsync(tenantId, siteId, null, null, cursor, 100, cancellationToken);
            prompts.AddRange(page.Items.Where(p => p.Enabled && p.ArchivedAt is null));
            cursor = page.NextCursor;
        } while (cursor is not null);
        return prompts;
    }

    // Best-effort reconcile of the domestic platform plan (12-23-domestic-channel-unify); before the stored configuration is converted it does
    // nothing. Returns what it decided about collecting now.
    private async Task<AppMonitoringPlan.InstantPlan?> ReconcileDomesticPlanAsync(Guid tenantId, Guid siteId, bool starting, CancellationToken ct)
    {
        try { return await DomesticMonitoringPlan.ReconcileAsync(database, tenantId, siteId, AppOpen(tenantId), starting, ct); }
        catch (Exception exception) when (exception is CollectorStoreException or System.Data.Common.DbException) { return null; }
    }

    /// <inheritdoc />
    public async Task<PromptMonitoringEstimateView> EstimateAsync(Guid tenantId, Guid siteId, PromptMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.NewPromptCount is < 0 or > MonitoringMatrix.MaxPrompts)
            throw new CollectorStoreException("INVALID_ESTIMATE", "newPromptCount 必须为 0–200。", 400);
        if (request.DomesticIneligibleCount < 0 || request.DomesticIneligibleCount > request.NewPromptCount)
            throw new CollectorStoreException("INVALID_ESTIMATE", "domesticIneligibleCount 必须在 0 到 newPromptCount 之间。", 400);
        await RequireBrand(tenantId, siteId, cancellationToken);
        var catalog = await management.GetPlatformCatalogAsync(tenantId, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // One read-only snapshot for prompts, scopes, targets, plan sample count, plan usage and balance.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        // An empty list is "no platform selected" (reported as MONITORING_TARGETS_REQUIRED), not a validation error.
        var scope = request.PlatformKeys is { Count: > 0 } keys
            ? await PromptMonitoringScale.CreationScopeAsync(connection, transaction, tenantId, siteId, keys, cancellationToken)
            : request.PlatformKeys is null ? null : [];
        // A platform that is not available now is collected by neither plan: it costs nothing, and it blocks nothing either.
        var usable = catalog.Platforms.Where(platform => platform.Available).Select(platform => platform.PlatformKey).ToHashSet(StringComparer.Ordinal);
        var stored = await PromptMonitoringScale.ReadAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var snapshot = stored with { CapacityTargets = stored.CapacityTargets ?? stored.Targets,
            Targets = stored.Targets.Where(target => usable.Contains(ModelCatalog.Normalize(target.Engine))).ToArray() };
        var enabled = await PromptMonitoringScale.PlatformKeysAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var domestic = (await AppMonitoringPlan.TargetsAsync(connection, transaction, tenantId, siteId, cancellationToken, CycleChannel.Platform))
            .Select(target => target.Value.Engine).Where(usable.Contains).ToArray();
        var prompts = domestic.Length == 0 ? null
            : await AppMonitoringEstimate.BrandPromptsAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var (limit, current) = await SubscriptionLimitGuard.ReadPromptUsageAsync(connection, transaction, tenantId, cancellationToken);
        var available = await AvailableCreditsAsync(connection, transaction, tenantId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PromptMonitoringScale.Estimate(snapshot, request.NewPromptCount, scope, available, limit, current, enabled.Enabled.Count > 0,
            prompts is null ? null : new(domestic.Sum(engine => AppMonitoringEstimate.Demand(prompts, engine, CycleChannel.Platform)),
                domestic.Select(CollectionIdentity.PlatformTargetKey).ToArray()), request.DomesticIneligibleCount);
    }

    /// <inheritdoc />
    public async Task<PlatformsEstimateView> EstimateTargetsAsync(Guid tenantId, Guid siteId, PlatformsEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        var platforms = PlatformConfigRules.Validate(request?.Platforms);
        // Before any read of the brand: 404 for a brand of another team or an archived one, whatever the draft holds.
        await RequireBrand(tenantId, siteId, cancellationToken);
        return await EstimateRowsAsync(tenantId, siteId, await management.ExpandSitePlatformsAsync(tenantId, siteId, platforms, cancellationToken), cancellationToken);
    }

    // The estimate of the rows a save would leave enabled (a platform-level draft expanded by the store, or a team default materialized for a
    // brand). Same anchors, scopes, prompt rule and due dates as the slots, so the figures are what the next rounds reserve.
    private async Task<PlatformsEstimateView> EstimateRowsAsync(Guid tenantId, Guid siteId, IReadOnlyList<SiteTargetWrite> rows, CancellationToken cancellationToken)
    {
        var brand = await RequireBrand(tenantId, siteId, cancellationToken);
        var catalog = await management.GetPlatformCatalogAsync(tenantId, cancellationToken);
        var usable = catalog.Platforms.Where(platform => platform.Available).Select(platform => platform.PlatformKey).ToHashSet(StringComparer.Ordinal);
        var enabled = rows.Where(row => row.Enabled).Select(ManagementStore.NormalizeTarget).ToArray();
        var foreign = enabled.Where(target => target.Eligible).ToArray();
        // Display figures: the cached round times are enough.
        var times = await MonitoringRoundSettingsStore.CurrentAsync(database, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // One read-only snapshot for prompts, scopes, current targets (anchors), plan sample count, capacity and balance.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var snapshot = await PromptMonitoringScale.ReadAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var existing = await AutomaticMonitoringSelection.Targets(connection, transaction, tenantId, siteId, false, cancellationToken);
        var stored = await AppMonitoringPlan.TargetsAsync(connection, transaction, tenantId, siteId, cancellationToken, CycleChannel.Platform);
        var prompts = await AppMonitoringEstimate.BrandPromptsAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var available = await AvailableCreditsAsync(connection, transaction, tenantId, cancellationToken);
        // Slots (and the anchors a save writes) use the plan's zone once it exists; the brand zone only before that.
        var zone = BrandZone(await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, transaction, tenantId, siteId, cancellationToken) ?? brand.TimeZone);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var cells = enabled.Where(target => target.Domestic).Select(target =>
        {
            // The anchor the save would leave: a platform already on keeps its own unless its frequency changes to an anchored one.
            var (engine, frequency) = (target.Write.Engine, target.Write.Frequency);
            var kept = stored.FirstOrDefault(item => item.Value.Engine == engine) is { Anchor: { } anchor } on
                && (on.Frequency == frequency || !MonitoringFrequencyRules.IsAnchored(frequency)) ? anchor : (DateOnly?)null;
            return new AppMonitoringEstimate.PlatformCell(engine, frequency, kept ?? today);
        }).ToArray();
        var scope = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        var routes = cells.Any(cell => usable.Contains(cell.Engine))
            ? await PlatformRouteResolver.CurrentAsync(connection, transaction, AppOpen(tenantId), cancellationToken) : null;
        var app = routes is null ? null : await AppCapacityQuery.ReadAsync(connection, transaction, scope, cancellationToken);
        var web = routes is null ? null : await AppCapacityQuery.ReadWebAsync(connection, transaction, cancellationToken, scope);
        await transaction.CommitAsync(cancellationToken);
        var estimate = PromptMonitoringScale.EstimateTargets(snapshot, PromptMonitoringScale.ProjectCells(
            foreign.Where(target => usable.Contains(ModelCatalog.Normalize(target.Write.Engine))).ToArray(), existing, today),
            new HashSet<string>(), now, zone, available, times);
        return AppMonitoringEstimate.Combine(estimate, foreign.GroupBy(target => ModelCatalog.Normalize(target.Write.Engine), StringComparer.Ordinal)
                .Select(group => new AppMonitoringEstimate.ForeignPlatform(group.Key,
                    PlatformConfigRules.Highest(group.Select(target => target.Write.Frequency))!.Value, group.Select(target => target.Key).ToArray())).ToArray(),
            prompts, cells, usable.Contains,
            (engine, demand) => (routes!.GetValueOrDefault(engine)?.Channel == CycleChannel.Web ? web! : app!).ForBrand(engine, tenantId, siteId, demand).Scheduled, zone);
    }

    /// <inheritdoc />
    public async Task<TeamMonitoringEstimateView> EstimateTeamMonitoringAsync(Guid tenantId, TeamMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validation as PUT team/monitoring-config (the 20-cell limit becomes a per-brand blocker); 503 before 048.
        var brands = await management.MaterializeTeamPlatformsForFollowersAsync(tenantId, request?.Platforms!, cancellationToken);
        var rows = new List<TeamMonitoringBrandEstimate>(brands.Count);
        foreach (var brand in brands)
        {
            // Exactly the brand estimate on the brand's materialized draft (anchors, scopes, sample count, next slot).
            var estimate = await EstimateRowsAsync(tenantId, brand.SiteId, brand.Targets, cancellationToken);
            rows.Add(new(brand.SiteId, brand.DisplayName, estimate.PromptCount, estimate.WeeklyChecks, estimate.WeeklyCredits,
                estimate.NextSlotChecks, estimate.NextSlotCredits, WithTeamLimit(estimate.Blockers, brand.TeamTooLarge)));
        }
        var balance = await AvailableCredits(tenantId, cancellationToken);
        var nextSlotCredits = rows.Sum(r => r.NextSlotCredits);
        return new TeamMonitoringEstimateView(PromptMonitoringPricing.UnitPrice, balance, rows.Sum(r => r.WeeklyChecks),
            rows.Sum(r => r.WeeklyCredits), nextSlotCredits, Math.Max(0m, nextSlotCredits - balance), rows);
    }

    /// <summary>
    /// 团队保存会因保留的隐藏单元格超过 20 个而拒绝时（<paramref name="teamTooLarge"/>），品牌阻断项里补上 MONITORING_TOO_LARGE（已有时不重复，放在最前，
    /// 与品牌目标预估的阻断项顺序一致）；否则原样返回。
    /// </summary>
    internal static IReadOnlyList<string> WithTeamLimit(IReadOnlyList<string> blockers, bool teamTooLarge)
        => !teamTooLarge || blockers.Contains("MONITORING_TOO_LARGE") ? blockers : ["MONITORING_TOO_LARGE", .. blockers];

    /// <inheritdoc />
    public Task<InstantCollectionView?> CollectNewPromptsAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds,
        CancellationToken cancellationToken = default)
    {
        if (promptIds is not { Count: > 0 }) return Task.FromResult<InstantCollectionView?>(null);
        // Every effective cell of each new prompt (TargetKeys null); prompts that are no longer enabled are dropped later.
        var requests = promptIds.Where(id => id != Guid.Empty).Distinct().Select(id => new InstantCollectionRequest(id)).ToArray();
        return requests.Length == 0 ? Task.FromResult<InstantCollectionView?>(null) : CollectAsync(tenantId, siteId, requests, requests.Select(request => request.PromptId).ToArray(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstantCollectionView?> CollectAddedTargetsAsync(Guid tenantId, Guid siteId, PromptView before, PromptView after,
        CancellationToken cancellationToken = default)
    {
        if (before is null || after is null || before.PromptId != after.PromptId
            || !before.Enabled || before.ArchivedAt is not null || !after.Enabled || after.ArchivedAt is not null)
            return null;
        IReadOnlyList<string> added;
        HashSet<string> domestic;
        try
        {
            // Both sides use the same current set of enabled monitoring cells.
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, cancellationToken);
            async Task<string[]> KeysAsync(Task<IReadOnlyList<AutomaticMonitoringSelection.Target>> targets) => (await targets)
                .Where(t => !exclusion.IsExcluded(t.Value)).Select(t => CollectionIdentity.TargetKey(t.Value)).Distinct(StringComparer.Ordinal).ToArray();
            var cells = await KeysAsync(AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, cancellationToken));
            // Domestic platforms are collected by their own plan, once the stored configuration is converted.
            domestic = await PlatformRouteSchema.IsConvertedAsync(connection, null, cancellationToken)
                ? (await KeysAsync(AppMonitoringPlan.TargetsAsync(connection, null, tenantId, siteId, cancellationToken, CycleChannel.Platform))).ToHashSet(StringComparer.Ordinal)
                : [];
            added = InstantCollectionPlanner.AddedTargetKeys(before, after, cells.Concat(domestic).Order(StringComparer.Ordinal).ToArray());
        }
        catch (CollectorStoreException exception) { return InstantSkipped(exception.Code, exception.Message); }
        if (added.Count == 0) return null;
        var foreign = added.Where(key => !domestic.Contains(key)).ToArray();
        return await CollectAsync(tenantId, siteId, foreign.Length == 0 ? [] : [new InstantCollectionRequest(after.PromptId, foreign)], [after.PromptId], cancellationToken,
            platforms: AppChannelDefinition.Engines.Where(engine => added.Contains(CollectionIdentity.PlatformTargetKey(engine))).ToHashSet(StringComparer.Ordinal));
    }

    // A foreign run is all or nothing: refused for credits, none of its checks started.
    private static InstantCollectionView InsufficientCredits(long checks, decimal available)
    {
        var estimated = PromptMonitoringPricing.Estimate(checks);
        return new(InstantCollectionStatus.Skipped, null, (int)checks, estimated, AppCollectionStore.CreditInsufficientCode,
            $"余额不足，未立即采集：本次需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分；将在下一个时隙按正常规则采集。", Math.Max(0m, estimated - available));
    }

    // The instant collection of a write (design §6): the foreign targets first, as one charged run, then the domestic platforms with the
    // credits that are left (their plan's instant slot, expanded by the Worker), both in one result. An empty request list means
    // there is nothing to collect on foreign targets; platforms are the domestic ones the write is about (null: all, empty: none).
    private async Task<InstantCollectionView?> CollectAsync(Guid tenantId, Guid siteId, IReadOnlyList<InstantCollectionRequest> requests,
        IReadOnlyList<Guid> promptIds, CancellationToken ct, IReadOnlySet<string>? platforms = null)
    {
        AppMonitoringPlan.InstantPlan? plan = null;
        // The first decision that found something missing stands: its slot makes every later look answer "a slot is pending".
        void Keep(AppMonitoringPlan.InstantPlan? decision)
        {
            if (plan is not { Missing: > 0 }) plan = decision ?? plan;
        }
        var foreign = await CollectForeignAsync(tenantId, siteId, requests, Keep, ct);
        if (platforms is { Count: 0 }) return Combine(foreign, null, 0m);
        if (plan is null) Keep(await ReconcileDomesticPlanAsync(tenantId, siteId, false, ct));
        // The plan speaks for the whole brand; what is reported is the part of this write.
        var available = plan is { Missing: > 0 } ? await AvailableCredits(tenantId, ct) : 0m;
        plan = plan?.For(promptIds, platforms, available);
        // "Collected already" and "left to the next round" are about its other prompts when the ones of this
        // write cannot be asked on a domestic platform at all (PRD 3.2: never left out silently).
        if (plan is { Missing: 0, Code: AutomaticMonitoringSelection.AlreadyCollectedCode or AppCollectionStore.CreditInsufficientCode }
            && !await AnyDomesticEligibleAsync(tenantId, siteId, promptIds, ct))
            plan = new(0, AppMonitoringPlan.SelectionEmptyCode, "提问不符合国内平台的采集规则，未在国内平台采集。");
        return Combine(foreign, plan, available);
    }

    // Whether one of the prompts may be asked on a domestic platform: its current text passes the rule and no operator excluded it.
    private async Task<bool> AnyDomesticEligibleAsync(Guid tenantId, Guid siteId, IReadOnlyList<Guid> promptIds, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var excluded = await AppCollectionStore.ActiveExclusionsAsync(connection, null, tenantId, siteId, ct);
        await using var query = new MySqlCommand($"""
            SELECT BIN_TO_UUID(p.id), p.content FROM prompts p JOIN sites s ON s.id = p.site_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.id = UUID_TO_BIN(@site)
              AND p.id IN ({string.Join(", ", promptIds.Select((_, i) => $"UUID_TO_BIN(@p{i})"))});
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        for (var i = 0; i < promptIds.Count; i++) query.Parameters.AddWithValue($"@p{i}", promptIds[i].ToString());
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (AppPromptRules.Eligibility(reader.GetString(1), excluded.Contains(Guid.Parse(reader.GetString(0)))).Eligible) return true;
        return false;
    }

    /// <summary>
    /// One result for the foreign run and the domestic platforms (design §6 / §9.5). Anything started → started, with the checks and credits of
    /// what starts; otherwise, when only credits are missing → skipped / CREDIT_INSUFFICIENT with everything that would have been
    /// collected. A refusal of one side is only the result when the other side did not start; its reason is then kept in the message.
    /// </summary>
    /// <param name="foreign">The result of the foreign targets; null when there was nothing to collect there.</param>
    /// <param name="domestic">The decision of the domestic platform plan; null when it does not apply.</param>
    /// <param name="available">The credits left after the foreign run; the domestic platforms take what they cover.</param>
    internal static InstantCollectionView? Combine(InstantCollectionView? foreign, AppMonitoringPlan.InstantPlan? domestic, decimal available)
    {
        // Foreign targets are all or nothing: refused for credits, every check of the request is one that was not affordable.
        if (foreign is { Status: InstantCollectionStatus.Skipped, ReasonCode: AppCollectionStore.CreditInsufficientCode })
            foreign = foreign with { CheckCount = 0, SkippedForCredits = foreign.CheckCount };
        if (domestic is null) return foreign;
        var plain = domestic.Missing > 0 ? null : new InstantCollectionView(
            domestic.Code == AutomaticMonitoringSelection.AlreadyCollectedCode ? InstantCollectionStatus.AlreadyCollected : InstantCollectionStatus.Skipped,
            null, 0, 0m, domestic.Code switch
            {
                AutomaticMonitoringSelection.AlreadyCollectedCode => null,
                AppMonitoringPlan.PlatformUnavailableCode => "PLATFORM_UNAVAILABLE",
                _ => domestic.Code,
            }, domestic.Code switch
            {
                AutomaticMonitoringSelection.AlreadyCollectedCode => "所选提问与平台本周期已处理过，未重复采集；未采到的由下一轮继续采集。",
                AppMonitoringPlan.PlatformUnavailableCode => "所选国内平台暂不可用，未立即采集。",
                _ => domestic.Message,
            });
        var started = foreign is { Status: InstantCollectionStatus.Started } ? foreign : null;
        // The slot collects for the whole brand: what it takes of the balance, and how much of that is the part reported here (InstantPlan.For).
        var taken = Math.Min(domestic.Pairs?.Count ?? domestic.Missing, AppCollectionStore.AffordableChecks(available));
        var covered = domestic.Covered ?? taken;
        var checks = (started?.CheckCount ?? 0) + covered;
        var refused = domestic.Missing - covered + (foreign?.SkippedForCredits ?? 0);
        // The domestic checks that start use up part of what is left.
        decimal? shortfall = refused == 0 ? null
            : domestic.Missing == 0 ? foreign!.Shortfall
            : Math.Max(0m, PromptMonitoringPricing.Estimate((long)refused) - (available - PromptMonitoringPricing.Estimate((long)taken)));
        if (checks > 0)
        {
            var text = StartedText(checks);
            // Keep the note in front of the foreign text (targets left out of the run).
            if (started?.Message is { } message && message.EndsWith(StartedText(started.CheckCount), StringComparison.Ordinal))
                text = message[..^StartedText(started.CheckCount).Length] + text;
            if (refused > 0) text += $"其余 {refused} 条积分不足，未采集。";
            foreach (var other in new[] { started is null ? foreign : null, plain })
                if (Rank(other) == 0 && other!.ReasonCode != AppCollectionStore.CreditInsufficientCode) text += other.Message;
            return new(InstantCollectionStatus.Started, started?.RunId, checks, PromptMonitoringPricing.Estimate((long)checks), Message: text,
                Shortfall: shortfall, SkippedForCredits: refused);
        }
        if (domestic.Missing > 0)
        {
            var needed = PromptMonitoringPricing.Estimate((long)refused);
            return new(InstantCollectionStatus.Skipped, null, 0, needed, AppCollectionStore.CreditInsufficientCode,
                taken > 0 ? $"余额不足，未立即采集：可用积分先用于此前未采到的提问，本次还需要 {needed:0.###} 积分。"
                    : $"余额不足，未立即采集：本次需要 {needed:0.###} 积分，当前可用 {available:0.###} 积分。", shortfall, refused);
        }
        // Nothing started and nothing left to pay for on the domestic side: the more telling of the two answers, the foreign one first.
        return new[] { foreign, plain }.Where(view => view is not null).MinBy(Rank);

        static int Rank(InstantCollectionView? view) => view switch
        {
            null => 3,
            { Status: InstantCollectionStatus.AlreadyCollected } => 1,
            { ReasonCode: "MONITORING_TARGETS_REQUIRED" or AppMonitoringPlan.SelectionEmptyCode } => 2,
            _ => 0,
        };
    }

    // Shared instant-collection flow (design §3) of the foreign targets. Business failures never throw: CollectorStoreException → skipped.
    // Null: nothing to collect here — no request, or a brand that only monitors domestic platforms (it has no main plan).
    private async Task<InstantCollectionView?> CollectForeignAsync(Guid tenantId, Guid siteId, IReadOnlyList<InstantCollectionRequest> requests,
        Action<AppMonitoringPlan.InstantPlan?> onDomestic, CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            await RequireBrand(tenantId, siteId, ct);
            var schedule = await FindSchedule(tenantId, siteId, ct);
            if (schedule is null)
            {
                // No plan yet (e.g. the brand's first prompts): Ensure creates the plan and the initial run, which already covers
                // every enabled prompt. Ensure takes the brand monitoring lock itself, so it is called before ours.
                var ensured = await EnsureAsync(tenantId, siteId, onDomestic, null, true, ct);
                if (ensured.Run is { } initial && initial.CreatedAt >= startedAt.AddTicks(-10))
                    return InstantStarted(initial.RunId, initial.TotalChecks);
                // An initial run refused for credits (402) leaves the plan: continue, the run below reports the shortfall.
                schedule = await FindSchedule(tenantId, siteId, ct);
                if (schedule is null) return null;
            }
            if (requests.Count == 0) return null;
            if (!schedule.Enabled) return InstantPaused();
            return ForCustomer(await CollectLockedAsync(tenantId, siteId, requests, ct));
        }
        catch (CollectorStoreException exception) { return InstantSkipped(exception.Code, exception.Message); }
    }

    // The slot codes and texts of an unusable collection service name the service behind a platform; a customer is told that the platform is
    // not available (design §9.4). The backfill reads the codes themselves and words its own result.
    internal static InstantCollectionView? ForCustomer(InstantCollectionView? view)
        => view is { Status: InstantCollectionStatus.Skipped } && PublicReasonCodes.Slot(view.ReasonCode) == PublicReasonCodes.PlatformUnavailable
            ? view with { ReasonCode = PublicReasonCodes.PlatformUnavailable, Message = "所选平台暂不可用，未立即采集。" } : view;

    /// <inheritdoc />
    public async Task<CollectionBackfillView?> BackfillAsync(Guid tenantId, Guid siteId, string? engine, string runKey,
        CancellationToken cancellationToken = default)
    {
        if (engine is not null) ArgumentException.ThrowIfNullOrEmpty(engine);
        ArgumentException.ThrowIfNullOrEmpty(runKey);
        await RequireBrand(tenantId, siteId, cancellationToken);
        try
        {
            return await BackfillCoreAsync(tenantId, siteId, engine, runKey, cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode != 404)
        {
            return BackfillSkipped(exception.Code, exception.Message);
        }
    }

    // The backfill of the foreign platforms. Null when the brand has no enabled target of them that is not excluded (disabled model, plan).
    // engine: only the missing pairs of that model (null when no such target has it); null: every missing pair. In-progress pairs (a pending /
    // running check today) are never collected again; they are reported as LeasedCount (12-17-backfill-today-regardless-collector). All or
    // nothing for credits. A Google platform counts one check per device.
    private async Task<CollectionBackfillView?> BackfillCoreAsync(Guid tenantId, Guid siteId, string? engine, string runKey, CancellationToken ct)
    {
        // Replay first: a run under this key is returned as it is, without recomputing anything.
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            if (await BackfillRunAsync(connection, tenantId, runKey, ct) is { } existing) return BackfillReplayed(existing);
            // Nothing of this side to backfill: its plan (missing, paused, a pending slot) is then no reason to report either.
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, ct);
            if (!(await AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, ct)).Any(target => !exclusion.IsExcluded(target.Value)
                    && (engine is null || ModelCatalog.Normalize(target.Value.Engine) == engine))) return null;
        }
        // Never starts monitoring (no EnsureAsync): a brand without the main plan is reported, not set up.
        var schedule = await FindSchedule(tenantId, siteId, ct);
        if (schedule is null) return BackfillSkipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启监控，未补采。");
        if (!schedule.Enabled) return BackfillSkipped("MONITORING_PAUSED", "品牌监控已暂停，未补采。");
        CollectionBackfillView? decided = null;
        // Per platform: the missing pairs, those in progress, and the checks left after the unavailable providers were dropped.
        var (missing, leased, planned) = (new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>());
        var view = await CollectLockedAsync(tenantId, siteId, async (connection, _, token) =>
        {
            LockedRequests Decide(CollectionBackfillView result)
            {
                decided = result;
                return new([], InstantSkipped(CollectionCoverageCodes.NothingToBackfill, result.Message));
            }
            // Under the brand lock: a concurrent call with the same key has committed its run by now.
            if (await BackfillRunAsync(connection, tenantId, runKey, token) is { } existing) return Decide(BackfillReplayed(existing));
            // A materialized main / night slot that the Worker has not processed yet would collect the same pairs again.
            if (await HasPendingMonitoringSlotAsync(connection, tenantId, siteId, token))
                return Decide(BackfillSkipped(CollectionCoverageCodes.ScheduledSlotPending, "定时采集进行中，稍后再试。"));
            var coverage = await CollectionCoverageService.ApiAsync(connection, null, tenantId, siteId, DateTimeOffset.UtcNow, token);
            // Pairs not due yet today are never collected ahead of the schedule (user decision 2026-12-07).
            if (coverage is not { Started: true })
                return Decide(BackfillNothing("还没到今天的定时采集时间，没有可补的组合；到期的组合会由定时采集采集。"));
            var engines = coverage.Targets.Select(target => (Key: CollectionIdentity.TargetKey(target), Engine: ModelCatalog.Normalize(target.Engine)))
                .Where(item => engine is null || item.Engine == engine).DistinctBy(item => item.Key)
                .ToDictionary(item => item.Key, item => item.Engine, StringComparer.Ordinal);
            var pairs = coverage.Classification.Missing.Where(item => engines.ContainsKey(item.Pair.TargetKey)).Select(item => item.Pair).ToArray();
            Count(missing, pairs.Select(pair => engines[pair.TargetKey]));
            Count(leased, coverage.Classification.Pairs.Where(item => item.Status == CollectionCoverageStatus.InProgress
                && engines.ContainsKey(item.Pair.TargetKey)).Select(item => engines[item.Pair.TargetKey]));
            if (pairs.Length == 0) return Decide(CollectionBackfillRules.Of(BackfillRows(leased: leased)));
            return new(pairs.GroupBy(pair => pair.PromptId)
                .Select(group => new InstantCollectionRequest(group.Key, group.Select(pair => pair.TargetKey).ToArray())).ToArray());
        }, runKey, ct, "本次补采", selection => Count(planned, MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets)
            .SelectMany(pair => Enumerable.Repeat(ModelCatalog.Normalize(selection.Targets[pair.TargetIndex].Engine), Math.Max(1, selection.SampleCount)))));
        if (decided is not null) return decided;
        if (view is null) return BackfillSkipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启监控，未补采。");
        switch (view)
        {
            case { Status: InstantCollectionStatus.Started }:
                return CollectionBackfillRules.Of(BackfillRows(queued: planned, leased: leased, unavailable: missing.Keys.Except(planned.Keys)));
            case { Status: InstantCollectionStatus.AlreadyCollected }:
                // The same-day dedup found every missing pair live (a check queued or running since the coverage read): in progress too.
                Count(leased, missing.SelectMany(item => Enumerable.Repeat(item.Key, item.Value)));
                return CollectionBackfillRules.Of(BackfillRows(leased: leased));
            case { ReasonCode: CollectionBackfillRules.CreditInsufficientCode }:
                return CollectionBackfillRules.Of(BackfillRows(unpaid: planned, leased: leased, unavailable: missing.Keys.Except(planned.Keys)));
            case { ReasonCode: "TARGET_UNAVAILABLE" or "CLORO_KEY_POOL_EXHAUSTED" }:
                logger?.LogWarning("补采 国外平台服务暂不可用 租户 {TenantId} 品牌 {SiteId} 原因 {ReasonCode}", tenantId, siteId, view.ReasonCode);
                return CollectionBackfillRules.Of(BackfillRows(leased: leased, unavailable: missing.Keys));
            default:
                return CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, view.ReasonCode, view.ReasonCode switch
                {
                    // The instant texts speak of 立即采集 and the next slot; the backfill has its own wording for the codes it can meet.
                    "MONITORING_TOO_LARGE" => "本次补采超过每轮 1000 次检测的上限，未补采。",
                    "MONITORING_BUSY" => "品牌监控正在初始化或提交采集，本次未补采，请稍后再试。",
                    "MONITORING_PAUSED" => "品牌监控已暂停，未补采。",
                    "MONITORING_TARGETS_REQUIRED" => "缺失的组合当前没有可采集的提问或模型（已停用或已移出平台范围），未补采。",
                    _ => view.Message ?? "未补采。",
                }, BackfillRows(leased: leased));
        }
    }

    private static void Count(Dictionary<string, int> counts, IEnumerable<string> engines)
    {
        foreach (var engine in engines) counts[engine] = counts.GetValueOrDefault(engine) + 1;
    }

    private static IEnumerable<CollectionBackfillPlatformView> BackfillRows(IReadOnlyDictionary<string, int>? queued = null,
        IReadOnlyDictionary<string, int>? unpaid = null, IReadOnlyDictionary<string, int>? leased = null, IEnumerable<string>? unavailable = null)
        =>
        [
            .. (queued ?? new Dictionary<string, int>()).Select(item => new CollectionBackfillPlatformView(item.Key, item.Value, 0, 0, 0, null)),
            .. (unpaid ?? new Dictionary<string, int>()).Select(item => new CollectionBackfillPlatformView(item.Key, 0, 0, 0, item.Value, CollectionBackfillRules.CreditInsufficientCode)),
            .. (leased ?? new Dictionary<string, int>()).Select(item => new CollectionBackfillPlatformView(item.Key, 0, 0, item.Value, 0, null)),
            .. (unavailable ?? []).Select(engine => new CollectionBackfillPlatformView(engine, 0, 0, 0, 0, CollectionBackfillRules.PlatformUnavailableCode)),
        ];

    private static CollectionBackfillView BackfillReplayed(IReadOnlyDictionary<string, int> checks)
        => CollectionBackfillRules.Of(BackfillRows(queued: checks), replayed: true);

    private static CollectionBackfillView BackfillSkipped(string code, string message)
        => CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, code, message);

    private static CollectionBackfillView BackfillNothing(string message)
        => CollectionBackfillRules.Refused(CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, message);

    // The checks by platform of the run under a backfill's key; null when there is none.
    private static async Task<IReadOnlyDictionary<string, int>?> BackfillRunAsync(MySqlConnection connection, Guid tenantId, string runKey, CancellationToken ct)
    {
        await using var query = new MySqlCommand(
            "SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;", connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@key", runKey);
        return await query.ExecuteScalarAsync(ct) is string run ? await AppMonitoringPlan.RunChecksAsync(connection, null, run, ct) : null;
    }

    // The retired night plan stays in the list: a night slot materialized before it was disabled may still be pending.
    private static async Task<bool> HasPendingMonitoringSlotAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT EXISTS(SELECT 1 FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
              WHERE p.tenant_id = UUID_TO_BIN(@tenant) AND p.site_id = UUID_TO_BIN(@site) AND p.name IN (@main, @night) AND s.status = 'pending');
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@main", PromptMonitoringIdentity.ScheduleName);
        query.Parameters.AddWithValue("@night", PromptMonitoringIdentity.NightScheduleName);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    // Instant collection: the given requests, the numbered InstantRunKey. Behaviour, key and dedup are those of the shared core below.
    private Task<InstantCollectionView?> CollectLockedAsync(Guid tenantId, Guid siteId, IReadOnlyList<InstantCollectionRequest> requests,
        CancellationToken ct)
        => CollectLockedAsync(tenantId, siteId, (_, _, _) => Task.FromResult(new LockedRequests(requests)), null, ct);

    /// <summary>
    /// What a caller of the shared core decides once the brand lock is held and the plan is known to be enabled: the requests to
    /// plan, or a <see cref="Result"/> returned as it is (nothing is planned or created).
    /// </summary>
    private sealed record LockedRequests(IReadOnlyList<InstantCollectionRequest> Requests, InstantCollectionView? Result = null);

    // Shared core of the instant collection and the API backfill. Under the brand lock: re-read the plan, ask underLock for the
    // requests, then plan them (enabled prompts × enabled, non-excluded cells), drop pairs already live or succeeded today, pre-flight
    // the providers, check the 1000-check limit and create one charged run with requested_by InstantRequestedBy. runKey null: the
    // instant InstantRunKey with its numbered retries; otherwise that exact key (the backfill's). onPlanned is told what the run would
    // collect, before the limit and the balance are judged.
    private async Task<InstantCollectionView?> CollectLockedAsync(Guid tenantId, Guid siteId,
        Func<MySqlConnection, CollectionScheduleView, CancellationToken, Task<LockedRequests>> underLock, string? runKey,
        CancellationToken ct, string subject = "本次立即采集", Action<CollectionScheduleSelection>? onPlanned = null)
    {
        // Same named lock as EnsureAsync and the slot worker: plan creation, slot runs and instant runs of one brand are serialized.
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var lockName = $"prompt-monitor:{siteId:N}";
        await using (var acquire = new MySqlCommand("SELECT GET_LOCK(@name, @wait);", connection))
        {
            acquire.Parameters.AddWithValue("@name", lockName);
            acquire.Parameters.AddWithValue("@wait", MonitoringLockSeconds);
            var acquired = await acquire.ExecuteScalarAsync(ct);
            if (acquired is null or DBNull || Convert.ToInt32(acquired, CultureInfo.InvariantCulture) != 1)
                return InstantSkipped("MONITORING_BUSY", "品牌监控正在初始化或提交采集，本次未立即采集，将在下一个时隙按正常规则采集。");
        }
        try
        {
            var schedule = await FindSchedule(tenantId, siteId, ct);
            if (schedule is null) return null;
            if (!schedule.Enabled) return InstantPaused();
            var locked = await underLock(connection, schedule, ct);
            if (locked.Result is not null) return locked.Result;
            var requests = locked.Requests;
            // Enabled prompts with their scope and every enabled monitoring cell; no frequency filter (instant ignores due dates).
            var prompts = await AutomaticMonitoringSelection.Prompts(connection, null, tenantId, siteId, ct);
            // 057 / 060: models disabled system-wide and closed channels are never collected instantly (uncached read, like the slot).
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, ct);
            var targets = (await AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, ct))
                .Where(t => !exclusion.IsExcluded(t.Value))
                .Select(t => t.Value).OrderBy(CollectionIdentity.TargetKey, StringComparer.Ordinal).ToArray();
            var wanted = InstantCollectionPlanner.Plan(requests, prompts, targets);
            if (wanted.Count == 0)
                return InstantSkipped("MONITORING_TARGETS_REQUIRED", "提问没有可采集的 AI 平台（品牌已启用的可监控模型与提问的平台范围没有交集），未立即采集。");

            // Same-day dedup on the main plan's local day: initial, instant, main and (retired, read-only source: a night slot run on
            // the release day still counts) night plan runs with a live or succeeded check.
            var zone = BrandZone(schedule.TimeZone);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
            var requestedBy = new List<string>
            {
                PromptMonitoringIdentity.InitialRequestedBy(siteId), PromptMonitoringIdentity.InstantRequestedBy(siteId), $"schedule:{schedule.Id:N}",
            };
            if (await NightScheduleIdAsync(connection, tenantId, siteId, ct) is { } nightId) requestedBy.Add($"schedule:{nightId:N}");
            var collected = await AutomaticMonitoringSelection.CollectedPairsAsync(connection, null, tenantId, siteId, requestedBy, localDate, zone, ct);
            var remaining = InstantCollectionPlanner.RemoveCollected(wanted, collected);
            if (remaining.Count == 0)
                return new InstantCollectionView(InstantCollectionStatus.AlreadyCollected, null, 0, 0m,
                    Message: "所选提问与模型今天已采集，未重复采集。");

            // Filter before deriving the run key, check count and reservation. The plan keeps its full membership.
            var sampleCount = Math.Clamp(schedule.Selection.SampleCount, 1, 10);
            var selection = InstantCollectionPlanner.BuildRun(remaining, targets, sampleCount);
            var preflight = await CollectionScheduleStore.PreflightAsync(selection, keyPool, providerSettings, ct, subject);
            if (preflight.Skip is { } unavailable)
            {
                if (unavailable.Code != "TARGET_UNAVAILABLE") return InstantSkipped(unavailable.Code, unavailable.Message);
                // An unconfigured provider reports the size of the request it stopped. Nothing is left here, so every Cloro
                // pair was dropped by an exhausted pool first and is not part of that size.
                var stopped = (long)remaining.Count(p => !targets.Any(t => CollectionScheduleStore.IsCloroTarget(t)
                    && CollectionIdentity.TargetKey(t) == p.TargetKey)) * sampleCount;
                return InstantSkipped(unavailable.Code, unavailable.Message, stopped, PromptMonitoringPricing.Estimate(stopped));
            }
            if (preflight.Note is not null)
            {
                var kept = preflight.Selection.Targets.Select(CollectionIdentity.TargetKey).ToHashSet(StringComparer.Ordinal);
                remaining = remaining.Where(p => kept.Contains(p.TargetKey)).ToArray();
                selection = InstantCollectionPlanner.BuildRun(remaining, targets, sampleCount);
                logger?.LogInformation("立即采集裁剪目标，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName} 原因 {ReasonCode} Provider {Providers}",
                    tenantId, siteId, schedule.Name, preflight.Note.Value.Code, preflight.Providers);
            }
            onPlanned?.Invoke(selection);
            var checks = (long)remaining.Count * sampleCount;
            var estimated = PromptMonitoringPricing.Estimate(checks);
            if (checks > MonitoringMatrix.MaxChecks)
                return InstantSkipped("MONITORING_TOO_LARGE", "本次立即采集超过每轮 1000 次检测的上限，未立即采集。", checks, estimated);

            CreateCloroVisibilityRunCommand? command = null;
            // The backfill's own key: one run per idempotency key. Its caller looked the key up under this lock already.
            if (runKey is not null)
                command = new CreateCloroVisibilityRunCommand(tenantId, siteId, selection.PromptIds, selection.Targets, runKey,
                    PromptMonitoringIdentity.InstantRequestedBy(siteId), sampleCount, RequireEnabledTargets: true, ChargeMonitoringCredits: true,
                    PromptTargetKeys: selection.PromptTargets);
            var baseKey = PromptMonitoringIdentity.InstantRunKey(siteId, localDate, remaining, sampleCount);
            for (var attempt = 1; attempt <= MaxInstantKeyAttempts && command is null; attempt++)
            {
                // Dedup already removed live and succeeded pairs, so an existing run under this key only holds failed checks:
                // the same pairs may be collected again today under the next numbered key.
                var candidate = new CreateCloroVisibilityRunCommand(tenantId, siteId, selection.PromptIds, selection.Targets,
                    attempt == 1 ? baseKey : $"{baseKey}:{attempt}", PromptMonitoringIdentity.InstantRequestedBy(siteId), sampleCount,
                    RequireEnabledTargets: true, ChargeMonitoringCredits: true, PromptTargetKeys: selection.PromptTargets);
                try
                {
                    if (await runs.GetExistingRunByKeyAsync(candidate, ct) is null) command = candidate;
                }
                catch (CollectorStoreException exception) when (exception.Code == "RUN_IDEMPOTENCY_CONFLICT")
                {
                    // The key holds an earlier failed run whose request differs (e.g. a target's fields changed): also taken.
                }
            }
            if (command is null)
                return InstantSkipped("INSTANT_COLLECTION_FAILED", "今天对这些提问与模型的立即采集已多次失败，本次未再提交，将在下一个时隙按正常规则采集。",
                    checks, estimated);
            try
            {
                var created = await runs.CreateRunAsync(command, ct);
                var started = InstantStarted(created.RunId, created.TotalChecks);
                return preflight.Note is null ? started : started with { Message = $"部分平台暂不可用，{subject}跳过这些平台（未提交、未预留其积分）。" + started.Message };
            }
            catch (CollectorStoreException exception) when (exception.StatusCode == 402)
            {
                // The whole run was rolled back: no run, no reservation, no ledger entry.
                return InsufficientCredits(checks, await AvailableCredits(tenantId, ct));
            }
        }
        finally
        {
            await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@name);", connection);
            release.Parameters.AddWithValue("@name", lockName);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    // Whether the brand has an enabled per-channel domestic target; only asked while the configuration is not converted.
    private static async Task<bool> HasLegacyDomesticAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT EXISTS(SELECT 1 FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND enabled = TRUE
              AND provider IN (@app, @web));
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@app", AppChannelDefinition.Provider);
        query.Parameters.AddWithValue("@web", WebChannelDefinition.Provider);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    // Whether the brand stores a site target (enabled or not) of a model disabled system-wide or of a closed channel: such rows
    // are hidden from GetSiteTargetsAsync (same cached exclusion), so an empty Items list does not mean "no targets". With nothing
    // excluded (or 057 / 060 not applied) no query runs and the baseline rule is exactly the pre-057 one (Items.Count == 0).
    private async Task<bool> HasHiddenTargetsAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var exclusion = await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, ct);
        var engines = exclusion.DisabledEngines.ToArray();
        var providers = exclusion.DisabledProviders;
        if (exclusion.IsEmpty) return false;
        var conditions = new List<string>();
        if (exclusion.CloroAndroidDisabled) conditions.Add("(provider = 'cloro' AND device = 'android')");
        if (engines.Length > 0) conditions.Add($"engine IN ({string.Join(", ", engines.Select((_, i) => $"@e{i}"))})");
        if (providers.Count > 0) conditions.Add($"provider IN ({string.Join(", ", providers.Select((_, i) => $"@p{i}"))})");
        await using var query = new MySqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM site_targets WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
              AND ({string.Join(" OR ", conditions)}));
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        for (var i = 0; i < engines.Length; i++) query.Parameters.AddWithValue($"@e{i}", engines[i]);
        for (var i = 0; i < providers.Count; i++) query.Parameters.AddWithValue($"@p{i}", providers[i]);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<Guid?> NightScheduleIdAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT BIN_TO_UUID(id) FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1;
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@name", PromptMonitoringIdentity.NightScheduleName);
        return await query.ExecuteScalarAsync(ct) is string id ? Guid.Parse(id) : null;
    }

    private static InstantCollectionView InstantStarted(Guid runId, int checks)
    {
        var credits = PromptMonitoringPricing.Estimate((long)checks);
        return new InstantCollectionView(InstantCollectionStatus.Started, runId, checks, credits, Message: StartedText(checks));
    }

    private static string StartedText(int checks) => $"已开始采集：{checks} 次检测，约 {PromptMonitoringPricing.Estimate((long)checks):0.###} 积分。";

    private static InstantCollectionView InstantPaused()
        => InstantSkipped("MONITORING_PAUSED", "品牌监控已暂停，未立即采集。");

    private static InstantCollectionView InstantSkipped(string code, string message, long checks = 0, decimal credits = 0m)
        => new(InstantCollectionStatus.Skipped, null, (int)Math.Min(checks, int.MaxValue), credits, code, message);

    // Brand time zone as used by the monitoring plans; an invalid stored zone falls back to Asia/Shanghai (BrandLocalDate rule).
    private static TimeZoneInfo BrandZone(string? timeZone)
    {
        try { return CollectionScheduleCalendar.ParseTimeZone(timeZone ?? ""); }
        catch (CollectorStoreException) { return CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai"); }
    }

    private async Task<BrandView> RequireBrand(Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var brand = await management.GetBrandAsync(tenantId, siteId, ct);
        if (brand is null || brand.Status != "active")
            throw new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        return brand;
    }

    private async Task<CollectionScheduleView?> FindSchedule(Guid tenantId, Guid siteId, CancellationToken ct,
        string name = PromptMonitoringIdentity.ScheduleName)
    {
        string? cursor = null;
        do
        {
            var page = await schedules.ListAsync(tenantId, siteId, cursor, 100, ct);
            var schedule = page.Items.FirstOrDefault(s => s.Name == name);
            if (schedule is not null) return schedule;
            cursor = page.NextCursor;
        } while (cursor is not null);
        return null;
    }

    private async Task<bool> HasMonitoringRunForLocalDateAsync(Guid tenantId, Guid siteId,
        CollectionScheduleView schedule, CancellationToken ct)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZone);
        var localDate = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        var localStart = new DateTime(localDate.Year, localDate.Month, localDate.Day, 0, 0, 0,
            DateTimeKind.Unspecified);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(localStart, zone);
        var endUtc = TimeZoneInfo.ConvertTimeToUtc(localStart.AddDays(1), zone);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var query = new MySqlCommand("""
            SELECT EXISTS(
                SELECT 1 FROM visibility_runs
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
                  AND requested_by IN (@initial, @scheduled)
                  AND created_at >= @start AND created_at < @end);
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@initial", $"prompt-monitor:{siteId:N}");
        query.Parameters.AddWithValue("@scheduled", $"schedule:{schedule.Id:N}");
        query.Parameters.AddWithValue("@start", startUtc);
        query.Parameters.AddWithValue("@end", endUtc);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    // The brand's monitoring as one plan: the main plan (foreign platforms) and the domestic platform plan. foreignRun: only the runs of the
    // foreign platforms (the internal caller that looks for the initial run it just made).
    private async Task<PromptMonitoringView> View(Guid tenantId, Guid siteId, CollectionScheduleView? schedule, CancellationToken ct, bool foreignRun = false)
    {
        var promptSummary = await management.SummarizePromptsAsync(tenantId, siteId, ct);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        // Not converted (or rolled back): the plan does not run and is not shown.
        var domestic = await PlatformRouteSchema.IsConvertedAsync(connection, null, ct)
            ? await FindSchedule(tenantId, siteId, ct, PromptMonitoringIdentity.DomesticScheduleName) : null;
        if ((schedule ?? domestic) is not { } lead)
            return new PromptMonitoringView([], null, null,
                new PromptMonitoringBillingView(promptSummary.EnabledCount, 0, 1,
                    PromptMonitoringPricing.UnitPrice, 0, await AvailableCredits(tenantId, ct),
                    0, 0, 0, "not_started"));
        // The latest run also covers instant collections (new prompts / added models), so their progress shows in the banner.
        await using var latest = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), created_at FROM visibility_runs
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND requested_by IN (@initial, @scheduled, @instant, @domestic)
              ORDER BY (status IN ('queued', 'running')) DESC, created_at DESC, id DESC LIMIT 1;
            """, connection);
        latest.Parameters.AddWithValue("@tenant", tenantId.ToString());
        latest.Parameters.AddWithValue("@site", siteId.ToString());
        latest.Parameters.AddWithValue("@initial", PromptMonitoringIdentity.InitialRequestedBy(siteId));
        latest.Parameters.AddWithValue("@scheduled", schedule is null ? null : $"schedule:{schedule.Id:N}");
        latest.Parameters.AddWithValue("@instant", PromptMonitoringIdentity.InstantRequestedBy(siteId));
        latest.Parameters.AddWithValue("@domestic", domestic is null || foreignRun ? null : $"schedule:{domestic.Id:N}");
        string? id = null;
        DateTimeOffset? runCreatedAt = null;
        await using (var reader = await latest.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                id = reader.GetString(0);
                runCreatedAt = Utc(reader.GetDateTime(1));
            }
        }
        var run = id is null ? null : await runs.GetRunAsync(tenantId, Guid.Parse(id), ct);
        if (run is not null)
            run = run with { CancelledChecks = (await AppCollectionStore.CountNotCollectedAsync(connection, tenantId, [run.RunId], ct)).GetValueOrDefault(run.RunId) };
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, ct);
        var billing = await Billing(connection, tenantId, siteId, schedule, domestic, promptSummary, id, runCreatedAt, exclusion, ct);
        // Same capacity view as the slot: closed Cloro Android cells do not count, and open ones that alone exceed the limit are dropped.
        if (schedule is not null
            && AutomaticMonitoringSelection.InvalidReason(AutomaticMonitoringSelection.CapacitySelection(schedule.Selection, exclusion)) is { } selectionError
            // A main plan left without foreign platforms is no fault of a brand that monitors domestic ones.
            && !(selectionError == "MONITORING_SELECTION_EMPTY" && domestic is { Selection.PromptIds.Count: > 0 }))
            billing = billing with { Status = "selection_invalid", Reason = selectionError == "MONITORING_SELECTION_EMPTY"
                ? "自动监控当前没有有效问题或目标，新轮次将跳过。" : "自动监控选择超过规模限制，新轮次将跳过，不会缩减后收费。" };
        var plan = PlatformSchedules.Of(lead, schedule is null ? null : domestic);
        return new PromptMonitoringView(plan.Selection.PromptIds, plan, run, billing);
    }

    private async Task<IReadOnlyDictionary<Guid, MonitoringPromptScope>> PromptScopes(Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return (await AutomaticMonitoringSelection.Prompts(connection, null, tenantId, siteId, ct)).ToDictionary(p => p.PromptId);
    }

    // Checks per round for the billing view. With custom scopes it is the same matrix the slot reserves; without them
    // the historical enabled-prompt × target × sample product is kept unchanged.
    internal static long BillingCheckCount(CollectionScheduleSelection selection, int enabledPromptCount)
        => selection.PromptTargets is { Count: > 0 }
            ? MonitoringMatrix.CountChecks(selection)
            : (long)Math.Max(0, enabledPromptCount) * selection.Targets.Count * Math.Max(0, selection.SampleCount);

    // Enabled prompts whose custom scope names domestic platform / App / web target keys only (0 for every brand without such a prompt). The daily
    // plan drops them — they have no API cell — and when they are the brand's only custom prompts the plan carries no
    // PromptTargets, so the enabled-prompt product above would count them on every target.
    private static async Task<int> AppOnlyPromptCountAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var appKeys = AppChannelDefinition.Engines.Select(CollectionIdentity.AppTargetKey)
            .Concat(WebChannelDefinition.Engines.Select(CollectionIdentity.WebTargetKey))
            .Concat(DomesticPlatformDefinition.Engines.Select(CollectionIdentity.PlatformTargetKey)).ToHashSet(StringComparer.Ordinal);
        return (await AutomaticMonitoringSelection.Prompts(connection, null, tenantId, siteId, ct))
            .Count(p => p.TargetKeys is { Count: > 0 } keys && keys.All(appKeys.Contains));
    }

    // Estimate of the next round (both plans) and the settlement of the latest run, whichever plan made it.
    private async Task<PromptMonitoringBillingView> Billing(MySqlConnection connection, Guid tenantId, Guid siteId,
        CollectionScheduleView? schedule, CollectionScheduleView? domestic, PromptSummaryView summary, string? runId, DateTimeOffset? runCreatedAt,
        CollectionExclusion exclusion, CancellationToken ct)
    {
        var (targetCount, sampleCount, checkCount) = schedule is null ? (0, 1, 0L)
            : await MainRoundAsync(connection, tenantId, siteId, schedule, summary, exclusion, ct);
        if (domestic is not null)
        {
            var (platforms, checks) = await DomesticRoundAsync(connection, tenantId, siteId, domestic, exclusion, ct);
            targetCount += platforms;
            checkCount += checks;
        }
        var nextSlotAt = new[] { schedule?.NextSlotAt, domestic?.NextSlotAt }.Min();
        var estimated = PromptMonitoringPricing.Estimate(checkCount);
        var account = await new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection) { Parameters = { new("@tenant", tenantId.ToString()) } }.ExecuteScalarAsync(ct);
        var available = account is null || account is DBNull ? 0m : Convert.ToDecimal(account, CultureInfo.InvariantCulture);
        await using (var skipped = new MySqlCommand("""
            SELECT skip_code, created_at FROM schedule_slots
            WHERE schedule_id IN (UUID_TO_BIN(@schedule), UUID_TO_BIN(@domestic)) AND status = 'skipped'
            ORDER BY created_at DESC LIMIT 1;
            """, connection))
        {
            skipped.Parameters.AddWithValue("@schedule", schedule?.Id.ToString());
            skipped.Parameters.AddWithValue("@domestic", domestic?.Id.ToString());
            await using var skipReader = await skipped.ExecuteReaderAsync(ct);
            if (await skipReader.ReadAsync(ct) && !skipReader.IsDBNull(0)
                && string.Equals(skipReader.GetString(0), "CREDIT_INSUFFICIENT", StringComparison.Ordinal)
                && (runCreatedAt is null || Utc(skipReader.GetDateTime(1)) > runCreatedAt.Value))
            {
                // Worded here: the message stored with an older slot names the channels.
                var skipReason = $"最近一轮因可用积分不足已整轮跳过，下一轮重新判断：预计需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分。";
                return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
                    PromptMonitoringPricing.UnitPrice, estimated, available, 0, 0, 0, "insufficient", skipReason, CheckCount: checkCount);
            }
        }
        var nextSlotNeedsCheck = runId is null || runCreatedAt is not null && nextSlotAt > runCreatedAt;
        if (nextSlotNeedsCheck && available < estimated)
        {
            return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
                PromptMonitoringPricing.UnitPrice, estimated, available, 0, 0, 0,
                "insufficient", $"下一轮预计需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分。", CheckCount: checkCount);
        }
        if (runId is null)
        {
            return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
                PromptMonitoringPricing.UnitPrice, estimated, available, 0, 0, 0,
                available < estimated ? "insufficient" : "ready",
                available < estimated ? $"本轮预计需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分。" : null, CheckCount: checkCount);
        }
        await using var reservation = new MySqlCommand("""
            SELECT estimated_credits, held_credits, captured_credits, released_credits, status, reason
            FROM monitoring_credit_reservations
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
              AND run_id = UUID_TO_BIN(@run)
            LIMIT 1;
            """, connection);
        reservation.Parameters.AddWithValue("@tenant", tenantId.ToString());
        reservation.Parameters.AddWithValue("@site", siteId.ToString());
        reservation.Parameters.AddWithValue("@run", runId);
        await using var reader = await reservation.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
                PromptMonitoringPricing.UnitPrice, estimated, available, 0, 0, 0,
                available < estimated ? "insufficient" : "pending",
                available < estimated ? $"本轮预计需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分。" : null, CheckCount: checkCount);
        }
        var status = reader.GetString(4);
        var reason = reader.IsDBNull(5) ? null : reader.GetString(5);
        return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
            PromptMonitoringPricing.UnitPrice, reader.GetDecimal(0), available,
            reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), status, reason, CheckCount: checkCount);
    }

    // The main plan's part of its next round: target cells, samples and checks.
    private static async Task<(int Targets, int Samples, long Checks)> MainRoundAsync(MySqlConnection connection, Guid tenantId, Guid siteId,
        CollectionScheduleView schedule, PromptSummaryView summary, CollectionExclusion exclusion, CancellationToken ct)
    {
        // The next main slot only takes cells due that day (every_three_days / weekly off-days are skipped).
        var planned = schedule.Selection;
        if (schedule.NextSlotAt is { } nextSlot)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZone);
            planned = AutomaticMonitoringSelection.DueSelection(planned,
                await AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, ct),
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nextSlot, zone).DateTime), MonitoringSlotKind.Main);
        }
        // 057 / 060: the next round never reserves models disabled system-wide or closed channels (the slot removes them the same way).
        planned = CollectionChannelRules.WithoutExcluded(planned, exclusion);
        // Open Cloro Android cells that alone push the plan over the per-round limit are not reserved either (PlanSlot drops them).
        if (AutomaticMonitoringSelection.OverLimitOnlyByCloroAndroid(
                CollectionChannelRules.WithoutExcluded(schedule.Selection, exclusion.CloroAndroidOnly)))
            planned = MonitoringMatrix.WithoutTargets(planned, AutomaticMonitoringSelection.IsCloroAndroid);
        // A custom-scoped plan stays on the matrix count even when the frequency filter leaves no custom prompt in the slot.
        return (planned.Targets.Count, planned.SampleCount, schedule.Selection.PromptTargets is { Count: > 0 }
            ? MonitoringMatrix.CountChecks(planned)
            : BillingCheckCount(planned, summary.EnabledCount - await AppOnlyPromptCountAsync(connection, tenantId, siteId, ct)));
    }

    // The domestic platforms' part of their next round: the platforms due and available now, one check per prompt that can be asked there.
    private async Task<(int Platforms, long Checks)> DomesticRoundAsync(MySqlConnection connection, Guid tenantId, Guid siteId,
        CollectionScheduleView plan, CollectionExclusion exclusion, CancellationToken ct)
    {
        var routes = await PlatformRouteResolver.CurrentAsync(connection, null, AppOpen(tenantId), ct);
        DateOnly? day = plan.NextSlotAt is { } next
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(next, TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZone)).DateTime) : null;
        var due = (await AppMonitoringPlan.TargetsAsync(connection, null, tenantId, siteId, ct, CycleChannel.Platform))
            .Where(target => !exclusion.IsExcluded(target.Value) && routes.GetValueOrDefault(target.Value.Engine)?.Channel is not null
                && (day is not { } date || MonitoringFrequencyRules.IsDue(target.Frequency, target.Anchor, date, MonitoringSlotKind.App)))
            .Select(target => target.Value.Engine).ToArray();
        if (due.Length == 0) return (0, 0);
        var prompts = await AppMonitoringEstimate.BrandPromptsAsync(connection, null, tenantId, siteId, ct);
        return (due.Length, due.Sum(engine => AppMonitoringEstimate.Demand(prompts, engine, CycleChannel.Platform)));
    }

    private async Task<decimal> AvailableCredits(Guid tenantId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return await AvailableCreditsAsync(connection, null, tenantId, ct);
    }

    private static async Task<decimal> AvailableCreditsAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection, transaction);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        var value = await command.ExecuteScalarAsync(ct);
        return value is null || value is DBNull ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // The main plan covers the foreign platforms (MonitoringProviders.IsMainPlan); domestic platforms are collected by their own plan.
    internal static CollectionTargetView[] SelectMonitoringTargets(IReadOnlyList<CollectionTargetView> items) =>
        items.Where(t => t.Enabled && MonitoringProviders.IsMainPlan(t.Provider)).ToArray();
}
