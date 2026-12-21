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
public sealed class PromptMonitoringService(MySqlDatabase database, IManagementStore management,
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
                // The App plan is reconciled at the same moment (created when the brand now has App targets, snapshot, pause).
                await ReconcileAppPlanAsync(tenantId, siteId, cancellationToken);
                // Starting monitoring again also starts the web plan of a brand that now has web targets (every tenant).
                await ReconcileWebPlanAsync(tenantId, siteId, true, cancellationToken);
                return await View(tenantId, siteId, await FindSchedule(tenantId, siteId, cancellationToken), cancellationToken);
            }
            // KD-24: a brand may monitor through the App plan alone. With an App plan and no main plan this is not a first
            // start: the brand keeps its own targets (no team default, no baseline), and the main plan is only added below
            // once the brand has an enabled API target. Always null for a tenant the App channel is not open for.
            var appOpen = AppOpen(tenantId);
            var appPlan = appOpen
                ? await FindSchedule(tenantId, siteId, cancellationToken, PromptMonitoringIdentity.AppScheduleName) : null;
            // The web plan works the same way for every tenant: a brand that only monitors through it (e.g. only ERNIE on the
            // web channel) is not at its first start either.
            var webPlan = await FindSchedule(tenantId, siteId, cancellationToken, PromptMonitoringIdentity.WebScheduleName);
            var channelPlan = appPlan is not null || webPlan is not null;
            var prompts = new List<PromptView>();
            string? cursor = null;
            do
            {
                var page = await management.ListPromptsAsync(tenantId, siteId, null, null, cursor, 100, cancellationToken);
                prompts.AddRange(page.Items.Where(p => p.Enabled && p.ArchivedAt is null));
                cursor = page.NextCursor;
            } while (cursor is not null);
            if (prompts.Count == 0)
            {
                if (!channelPlan) return new PromptMonitoringView([], null, null);
                await ReconcileAppPlanAsync(tenantId, siteId, cancellationToken);
                await ReconcileWebPlanAsync(tenantId, siteId, true, cancellationToken);
                return await View(tenantId, siteId, null, cancellationToken);
            }
            if (prompts.Count > 200)
                throw new CollectorStoreException("MONITORING_TOO_LARGE", "自动监控每个品牌最多支持 200 个问题。", 400);

            var catalog = await management.GetTargetCatalogAsync(cancellationToken, tenantId);
            var targets = await management.GetSiteTargetsAsync(tenantId, siteId, cancellationToken);
            // A following brand with no enabled monitoring target starts with the effective team default — saved ?? main brand ??
            // baseline, the cells GET /team/monitoring-config shows (internal write: the follow flag is kept). Otherwise (an
            // individually configured brand, unmigrated 048, an empty baseline) the same baseline rule below.
            if (!channelPlan
                && await management.MaterializeTeamDefaultAsync(tenantId, siteId, cancellationToken) is { Count: > 0 } teamDefault)
            {
                targets = await management.PutSiteTargetsAsync(tenantId, siteId, new SiteTargetsWrite(
                    targets.ConfigVersion, teamDefault, SiteTargetsScope.Monitoring), cancellationToken);
            }
            // 057 / 060: rows of a model disabled system-wide or of a closed channel are hidden from Items but still stored; such a
            // brand is not "without targets" and never gets the baseline target added while its own models / channels are hidden.
            else if (!channelPlan && targets.Items.Count == 0 && !await HasHiddenTargetsAsync(connection, tenantId, siteId, cancellationToken))
            {
                // 首次引导没有目标选择步骤：默认启用租户目录中全部可用的 App 国内平台、网页端国内平台与 Cloro 模型（与团队默认的系统基线同一规则）；
                // Cloro 地区采用 Provider 目录，中文问题仍保持原文。没有可用行时 503 MONITORING_PROVIDER_UNAVAILABLE。
                targets = await management.PutSiteTargetsAsync(tenantId, siteId, new SiteTargetsWrite(
                    targets.ConfigVersion, PromptMonitoringDefaults.Targets(catalog, brand.DefaultLocale)), cancellationToken);
            }
            var selected = SelectMonitoringTargets(targets.Items);
            // KD-24: the App plan does not depend on the API side. It is ensured first, so that a refusal of the API side
            // below (provider unavailable, too large) does not keep App monitoring from starting; it never gets a run here.
            // App rows are only listed for a tenant the App channel is open for.
            var appSide = appPlan is not null || appOpen && targets.Items.Any(t => t.Enabled && MonitoringProviders.IsApp(t.Provider));
            // The web side is ensured the same way, for every tenant (never behind the App open list); it is independent of the
            // App side, so a brand with only web targets (ERNIE included) can start monitoring.
            var webSide = webPlan is not null || targets.Items.Any(t => t.Enabled && MonitoringProviders.IsWeb(t.Provider));
            if (appSide) await AppMonitoringPlan.ReconcileAsync(database, tenantId, siteId, true, true, cancellationToken);
            if (webSide) await WebMonitoringPlan.ReconcileAsync(database, tenantId, siteId, true, cancellationToken);
            if (appSide || webSide)
            {
                // App / web only: no main plan, no initial run, no baseline target.
                if (selected.Length == 0)
                {
                    // A brand that only uses the App or web channel is a normal state, not a fault.
                    LogPlanSkipped(tenantId, siteId, "MONITORING_TARGETS_REQUIRED", LogLevel.Information);
                    return await View(tenantId, siteId, null, cancellationToken);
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
            // No prompt is collected on an enabled API target. With an App side this is a valid state (every prompt scoped
            // to App targets): there is no main plan to create. Without one it is refused as before.
            if (selection.PromptIds.Count == 0 && (appSide || webSide))
            {
                LogPlanSkipped(tenantId, siteId, "MONITORING_TARGETS_REQUIRED");
                return await View(tenantId, siteId, null, cancellationToken);
            }
            if (selection.PromptIds.Count == 0)
                throw new CollectorStoreException("MONITORING_TARGETS_REQUIRED", "已启用问题所选的 AI 平台均未启用，请启用平台或调整问题的平台范围。", 409);
            if (selection.Targets.Count > 20 || MonitoringMatrix.CountChecks(selection) > MonitoringMatrix.MaxChecks)
                throw new CollectorStoreException("MONITORING_TOO_LARGE", "监控目标最多 20 个，每轮最多 1000 次检测。", 400);
            var initial = MonitoringMatrix.WithoutTargets(selection, t => !availableModels.Contains((t.Provider, t.Engine)));
            if (MonitoringMatrix.CountChecks(initial) == 0)
                throw new CollectorStoreException("MONITORING_PROVIDER_UNAVAILABLE", "监控服务当前不可用，请联系管理员检查采集配置。", 503);
            // Pause is one brand-level switch: a brand whose App or web plan is paused gets its main plan paused as well, without an
            // initial run. Without either plan (every API-only brand) the plan is created enabled, as always.
            var paused = appPlan is { Enabled: false } || webPlan is { Enabled: false };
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
                    await runs.CreateRunAsync(new CreateCloroVisibilityRunCommand(tenantId, siteId, initial.PromptIds,
                        initial.Targets, initialKey, $"prompt-monitor:{siteId:N}", RequireEnabledTargets: true,
                        ChargeMonitoringCredits: true, PromptTargetKeys: initial.PromptTargets), cancellationToken);
                }
                catch (CollectorStoreException exception) when (exception.StatusCode == 402)
                {
                    logger?.LogWarning("首轮监控未运行，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName} 原因 {ReasonCode}",
                        tenantId, siteId, schedule.Name, exception.Code);
                }
            }
            // The retired night plan (old twice_daily second round) is disabled if it is still enabled; it is never created. Runs
            // after the initial run and is best effort: once the main plan exists a later Ensure never creates the initial run, so a
            // failure here must not abort Ensure. The lazy ReconcileAsync (before each slot, on GET/POST) repeats it.
            try { await AutomaticMonitoringSelection.RetireNightScheduleAsync(database, tenantId, siteId, cancellationToken); }
            catch (Exception exception) when (exception is CollectorStoreException or System.Data.Common.DbException) { }
            // The App and web plans now follow the new main plan (pause flag, zone). Best effort like the night-plan retirement;
            // the lazy reconcile repeats it.
            await ReconcileAppPlanAsync(tenantId, siteId, cancellationToken);
            await ReconcileWebPlanAsync(tenantId, siteId, true, cancellationToken);
            return await View(tenantId, siteId, schedule, cancellationToken);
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
        // Lazy App plan reconcile, with or without a main plan (a no-op for a tenant the App channel is not open for).
        await ReconcileAppPlanAsync(tenantId, siteId, cancellationToken);
        // Lazy web plan reconcile: never starts monitoring (no new plan for a brand that does not monitor yet).
        await ReconcileWebPlanAsync(tenantId, siteId, false, cancellationToken);
        return await View(tenantId, siteId, schedule, cancellationToken);
    }

    /// <inheritdoc />
    // Pure read for the administrator's read-only view: GetAsync without either reconcile step (no selection update,
    // no App plan, no instant slot).
    public async Task<PromptMonitoringView> ReadAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
    {
        await RequireBrand(tenantId, siteId, cancellationToken);
        var schedule = await FindSchedule(tenantId, siteId, cancellationToken);
        return await View(tenantId, siteId, schedule, cancellationToken);
    }

    /// <inheritdoc />
    public Task SyncAppPlanAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        => ReconcileAppPlanAsync(tenantId, siteId, cancellationToken);

    // Lazy reconcile of the App plan (design 4.1). Best effort: a failure must not fail the read or the start of the daily
    // monitoring; the next lazy moment repeats it. It only creates the plan for a brand that already has its main plan.
    private async Task ReconcileAppPlanAsync(Guid tenantId, Guid siteId, CancellationToken ct)
    {
        if (!AppOpen(tenantId)) return;
        try { await AppMonitoringPlan.ReconcileAsync(database, tenantId, siteId, true, false, ct); }
        catch (Exception exception) when (exception is CollectorStoreException or System.Data.Common.DbException) { }
    }

    // Best-effort reconcile of the web plan (every tenant). starting = true only where monitoring is being started (POST
    // prompt-monitoring); every lazy moment passes false, which never creates a plan, an instant slot or a reservation.
    private async Task ReconcileWebPlanAsync(Guid tenantId, Guid siteId, bool starting, CancellationToken ct)
    {
        try { await WebMonitoringPlan.ReconcileAsync(database, tenantId, siteId, starting, ct); }
        catch (Exception exception) when (exception is CollectorStoreException or System.Data.Common.DbException) { }
    }

    /// <inheritdoc />
    public async Task<PromptMonitoringEstimateView> EstimateAsync(Guid tenantId, Guid siteId, PromptMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.NewPromptCount is < 0 or > MonitoringMatrix.MaxPrompts)
            throw new CollectorStoreException("INVALID_ESTIMATE", "newPromptCount 必须为 0–200。", 400);
        await RequireBrand(tenantId, siteId, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // One read-only snapshot for prompts, scopes, targets, plan sample count, plan usage and balance.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        // An empty list is "no platform selected" (reported as MONITORING_TARGETS_REQUIRED), not a validation error.
        var scope = request.TargetKeys is { Count: > 0 } keys
            ? await PromptMonitoringScale.ValidateTargetKeysAsync(connection, transaction, tenantId, siteId, keys, cancellationToken,
                AppOpen(tenantId))
            : request.TargetKeys;
        var snapshot = await PromptMonitoringScale.ReadAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var (limit, current) = await SubscriptionLimitGuard.ReadPromptUsageAsync(connection, transaction, tenantId, cancellationToken);
        await using var balance = new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection, transaction);
        balance.Parameters.AddWithValue("@tenant", tenantId.ToString());
        var value = await balance.ExecuteScalarAsync(cancellationToken);
        var available = value is null || value is DBNull ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        // KD-24: a brand that only has App or web targets is not "without a monitoring platform". Only read when it has no API target.
        var appTargetCount = snapshot.Targets.Count == 0 && AppOpen(tenantId)
            ? CollectionChannelRules.Visible(await AppMonitoringPlan.TargetsAsync(connection, transaction, tenantId, siteId, cancellationToken),
                target => target.Value.Engine, target => target.Value.Provider,
                await ModelVisibilityStore.ReadExclusionAsync(connection, transaction, cancellationToken)).Count : 0;
        // Web targets count for every tenant (the web channel has no open list).
        if (snapshot.Targets.Count == 0 && appTargetCount == 0)
            appTargetCount = CollectionChannelRules.Visible(
                (await PromptMonitoringScale.EnabledWebEnginesAsync(connection, transaction, tenantId, siteId, cancellationToken)).ToArray(),
                engine => engine, _ => WebChannelDefinition.Provider,
                await ModelVisibilityStore.ReadExclusionAsync(connection, transaction, cancellationToken)).Count;
        await transaction.CommitAsync(cancellationToken);
        return PromptMonitoringScale.Estimate(snapshot, request.NewPromptCount, scope, available, limit, current, appTargetCount);
    }

    /// <inheritdoc />
    public async Task<MonitoringTargetsEstimateView> EstimateTargetsAsync(Guid tenantId, Guid siteId, MonitoringTargetsEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        // Same validation as PUT /targets except that the 20-target limit is a blocker, not a 400.
        var validated = ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, request?.Targets!), enforceMonitoringLimit: false);
        // 057 / 060: draft cells of a model disabled system-wide or of a closed channel are ignored (never counted, never refused):
        // the save keeps such stored rows as they are and the slots exclude them, so the estimate matches what will be reserved.
        var normalized = CollectionChannelRules.Visible(validated, t => t.Write.Engine, t => t.Write.Provider,
            await ModelVisibilityStore.TenantExclusionAsync(database, tenantId, cancellationToken), t => t.Write.Device).ToArray();
        var brand = await RequireBrand(tenantId, siteId, cancellationToken);
        var appOpen = AppOpen(tenantId);
        var catalog = await management.GetTargetCatalogAsync(cancellationToken, tenantId);
        // Same App rule as PUT /targets: 400 for a tenant the App channel is not open for, 503 before 049, 400 for newly
        // enabling an unavailable platform (a target the brand already has enabled does not fail the estimate).
        var appTargets = normalized.Where(t => t.App).Select(t => (t.Write.Engine, t.Write.Enabled)).ToArray();
        ManagementStore.EnsureAppTargetsAllowed(appTargets, catalog, appOpen, appOpen
            ? await ManagementStore.EnabledAppEnginesIfNeededAsync(database, tenantId, siteId, appTargets, catalog, cancellationToken) : null);
        // Same web rule as PUT /targets (every tenant, no open list): 400 for a platform without a web row in the catalog and for
        // newly enabling one whose consumer_web entry is unavailable (a web target the brand already has enabled does not fail the
        // estimate). Web rows of a closed channel were dropped above (ignored like the save keeps them as stored).
        var webTargets = normalized.Where(t => t.Web).Select(t => (t.Write.Engine, t.Write.Enabled)).ToArray();
        ManagementStore.EnsureWebTargetsAllowed(webTargets, catalog,
            await ManagementStore.EnabledWebEnginesIfNeededAsync(database, tenantId, siteId, webTargets, catalog, cancellationToken));
        // Same deep-thinking rule as PUT /targets: 503 before 075, 400 for newly switching it on for a platform that does not
        // offer it (a target the brand already has deep does not fail the estimate). Drafts without a deep App target read nothing.
        await ManagementStore.EnsureAppDeepAllowedAsync(database, ManagementStore.DeepAppTargets(normalized), catalog,
            connection => ManagementStore.EnabledDeepAppEnginesAsync(connection, null, tenantId, siteId, cancellationToken), cancellationToken);
        foreach (var target in normalized)
            if (!catalog.Any(c => c.Provider == target.Write.Provider && c.Engine == target.Write.Engine))
                throw new CollectorStoreException("TARGET_NOT_ALLOWED", "目标不在 Provider 目录中。", 400);
        // App and web drafts are not Eligible: every figure below counts the API cells only (the App and web parts of the estimate
        // are added with the per-channel breakdown). They only keep MONITORING_TARGETS_REQUIRED from being reported (see below).
        var drafts = normalized.Where(t => t.Eligible && t.Write.Enabled).ToArray();
        var unsupported = await RuntimeUnsupportedKeysAsync(drafts, cancellationToken);
        // Display figures (next round, first App result): the cached round times are enough.
        var times = await MonitoringRoundSettingsStore.CurrentAsync(database, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (validated.Any(t => t.Write.Device is not null)) await DeviceSchema.RequireAsync(connection, null, cancellationToken);
        // One read-only snapshot for prompts, scopes, current targets (anchors), plan sample count and balance.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var snapshot = await PromptMonitoringScale.ReadAsync(connection, transaction, tenantId, siteId, cancellationToken);
        var existing = await AutomaticMonitoringSelection.Targets(connection, transaction, tenantId, siteId, false, cancellationToken);
        await using var balance = new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection, transaction);
        balance.Parameters.AddWithValue("@tenant", tenantId.ToString());
        var value = await balance.ExecuteScalarAsync(cancellationToken);
        var available = value is null || value is DBNull ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        // Slots (and the anchors PUT writes) use the main plan's zone once it exists; the brand zone only before that.
        var planZone = await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, transaction, tenantId, siteId, cancellationToken);
        // implement 8.1: the App part is only read for a draft with an enabled App cell (an open tenant after 049, see the
        // check above); every other draft runs exactly the reads it ran before and gets the API estimate unchanged.
        // The App write carries Deep when the draft switches deep thinking on (fast is stored as null): the cell is priced by it.
        var appDraftCells = normalized.Where(t => t.App && t.Write.Enabled)
            .Select(t => (t.Write.Engine, t.Write.Frequency, Mode: t.Write.AnswerMode ?? AnswerMode.Fast)).ToArray();
        var appEngines = appDraftCells.Select(cell => cell.Engine).ToArray();
        AppMonitoringEstimate.BrandPrompts? appPrompts = null;
        AppCapacityQuery.Snapshot? appCapacity = null;
        IReadOnlyList<AutomaticMonitoringSelection.Target> appStored = [];
        HashSet<string> appCovered = [];
        var zone = BrandZone(planZone ?? brand.TimeZone);
        var now = DateTimeOffset.UtcNow;
        var nowLocal = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        var today = DateOnly.FromDateTime(nowLocal);
        // Anchors as PUT writes them: an App target that is already enabled keeps its anchor unless its frequency changes to an
        // anchored one (MonitoringFrequencyRules.IsAnchored); a newly enabled one is anchored to today.
        var appAnchors = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        if (appEngines.Length > 0)
        {
            appPrompts = await AppMonitoringEstimate.BrandPromptsAsync(connection, transaction, tenantId, siteId, cancellationToken);
            appStored = await AppMonitoringPlan.TargetsAsync(connection, transaction, tenantId, siteId, cancellationToken);
            foreach (var (engine, frequency, _) in appDraftCells)
                appAnchors[engine] = appStored.FirstOrDefault(target => target.Value.Engine == engine) is { Anchor: { } stored } kept
                    && (kept.Frequency == frequency || !MonitoringFrequencyRules.IsAnchored(frequency)) ? stored : today;
            // Platforms on which the current App cycle already queued something that its draft frequency still counts (for a
            // frequency other than weekly, a task ending after the platform's next due slot under that frequency does not; see
            // AppCollectionStore.CoverBoundFunc); the others start with an instant slot.
            var draftFrequency = appDraftCells.GroupBy(cell => cell.Engine, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Frequency, StringComparer.Ordinal);
            appCovered = (await AppCollectionStore.CoveredPairsAsync(connection, transaction, tenantId, siteId, now, cancellationToken,
                    engine => draftFrequency.TryGetValue(engine, out var frequency) && frequency != MonitoringFrequency.Weekly
                        ? CoverWindow.For(times, frequency, AppCycleRules.InstantDeadlineUtc(times, nowLocal,
                            appAnchors.TryGetValue(engine, out var anchor) ? anchor : today, zone, frequency), zone)
                        : null))
                .Select(pair => pair.Platform).ToHashSet(StringComparer.Ordinal);
            appCapacity = await AppCapacityQuery.ReadAsync(connection, transaction, appChannel?.Value.Scope() ?? AppTenantScope.Closed, cancellationToken);
        }
        // design 7: the web part is only read for a draft with an enabled web cell (every tenant). Web prompts pass the static App
        // prompt check without the App operator exclusions; the capacity counts web bindings only (AppCapacityQuery.ReadWebAsync).
        var webDraftCells = normalized.Where(t => t.Web && t.Write.Enabled)
            .Select(t => new AppMonitoringEstimate.WebCell(t.Write.Engine, t.Write.Frequency)).ToArray();
        AppMonitoringEstimate.BrandPrompts? webPrompts = null;
        AppCapacityQuery.Snapshot? webCapacity = null;
        if (webDraftCells.Length > 0)
        {
            webPrompts = await AppMonitoringEstimate.BrandPromptsAsync(connection, transaction, tenantId, siteId, cancellationToken, false);
            webCapacity = await AppCapacityQuery.ReadWebAsync(connection, transaction, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        var cells = PromptMonitoringScale.ProjectCells(drafts, existing, today);
        // KD-24: enabled App and web drafts decide whether MONITORING_TARGETS_REQUIRED is reported; every API figure stays API-only.
        var channelDrafts = normalized.Where(t => t.PlatformChannel && t.Write.Enabled)
            .Select(t => AutomaticMonitoringSelection.StoredTarget(t.Write.Provider, t.Write.Engine, t.Write.Locale, t.Write.Country, null)).ToArray();
        var estimate = PromptMonitoringScale.EstimateTargets(snapshot, cells, unsupported, now, zone, available, channelDrafts, times);
        var web = webPrompts is null || webCapacity is null ? null
            : new AppMonitoringEstimate.WebDraft(webPrompts, webDraftCells,
                (engine, demand) => webCapacity.ForBrand(engine, tenantId, siteId, demand));
        if (appPrompts is null || appCapacity is null)
            return web is null ? estimate : AppMonitoringEstimate.Combine(estimate, null, [], null, now, zone, times, web);
        // A newly enabled cell, or a stored one that no current cycle covers yet, starts at once through an instant slot of the
        // App plan (11-27-app-first-cycle-now).
        var appCells = appDraftCells.Select(cell => new AppMonitoringEstimate.AppCell(cell.Engine, appAnchors[cell.Engine],
            !appStored.Any(target => target.Value.Engine == cell.Engine && target.Anchor is not null) || !appCovered.Contains(cell.Engine),
            cell.Frequency, cell.Mode)).ToArray();
        return AppMonitoringEstimate.Combine(estimate, appPrompts, appCells,
            (engine, demand) => appCapacity.ForBrand(engine, tenantId, siteId, demand), now, zone, times, web);
    }

    /// <inheritdoc />
    public async Task<TeamMonitoringEstimateView> EstimateTeamMonitoringAsync(Guid tenantId, TeamMonitoringEstimateRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validation as PUT team/monitoring-config (the 20-cell limit becomes a per-brand blocker); 503 before 048.
        var brands = await management.MaterializeTeamCellsForFollowersAsync(tenantId, request?.Cells!, cancellationToken);
        var rows = new List<TeamMonitoringBrandEstimate>(brands.Count);
        foreach (var brand in brands)
        {
            // Exactly the brand target estimate on the brand's materialized draft (anchors, scopes, sample count, next slot).
            var estimate = await EstimateTargetsAsync(tenantId, brand.SiteId, new MonitoringTargetsEstimateRequest(brand.Targets), cancellationToken);
            // The brand's channel breakdown is carried over as it is; it is null (and not written) without App and web cells.
            rows.Add(new(brand.SiteId, brand.DisplayName, estimate.PromptCount, estimate.WeeklyChecks, estimate.WeeklyCredits,
                estimate.NextSlotChecks, estimate.NextSlotCredits, WithTeamLimit(estimate.Blockers, brand.TeamTooLarge), estimate.Channels));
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
        return requests.Length == 0 ? Task.FromResult<InstantCollectionView?>(null) : CollectAsync(tenantId, siteId, requests, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstantCollectionView?> CollectAddedTargetsAsync(Guid tenantId, Guid siteId, PromptView before, PromptView after,
        CancellationToken cancellationToken = default)
    {
        if (before is null || after is null || before.PromptId != after.PromptId
            || !before.Enabled || before.ArchivedAt is not null || !after.Enabled || after.ArchivedAt is not null)
            return null;
        IReadOnlyList<string> added;
        try
        {
            // Both sides use the same current set of enabled monitoring cells.
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, cancellationToken);
            var cells = (await AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, cancellationToken))
                .Where(t => !exclusion.IsExcluded(t.Value))
                .Select(t => CollectionIdentity.TargetKey(t.Value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            added = InstantCollectionPlanner.AddedTargetKeys(before, after, cells);
        }
        catch (CollectorStoreException exception) { return InstantSkipped(exception.Code, exception.Message); }
        if (added.Count == 0) return null;
        return await CollectAsync(tenantId, siteId, [new InstantCollectionRequest(after.PromptId, added)], cancellationToken);
    }

    // Shared instant-collection flow (design §3). Business failures never throw: CollectorStoreException → skipped.
    private async Task<InstantCollectionView?> CollectAsync(Guid tenantId, Guid siteId, IReadOnlyList<InstantCollectionRequest> requests,
        CancellationToken ct)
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
                var ensured = await EnsureAsync(tenantId, siteId, ct);
                if (ensured.Run is { } initial && initial.CreatedAt >= startedAt.AddTicks(-10))
                    return InstantStarted(initial.RunId, initial.TotalChecks);
                // An initial run refused for credits (402) leaves the plan: continue, the run below reports the shortfall.
                schedule = await FindSchedule(tenantId, siteId, ct);
                // A brand that only monitors through the App or web plan has no main plan and nothing to collect instantly: the
                // same result as before the App plan existed (Ensure refused with this code), never a main plan or baseline.
                if (schedule is null && (ensured.AppSchedule is not null || ensured.WebSchedule is not null))
                    return InstantSkipped("MONITORING_TARGETS_REQUIRED", "请启用至少一个可用于每日监控的采集目标。");
                if (schedule is null) return null;
            }
            if (!schedule.Enabled) return InstantPaused();
            return await CollectLockedAsync(tenantId, siteId, requests, ct);
        }
        catch (CollectorStoreException exception) { return InstantSkipped(exception.Code, exception.Message); }
    }

    /// <inheritdoc />
    public async Task<CollectionBackfillApiResult?> BackfillAsync(Guid tenantId, Guid siteId, string keyDigest,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyDigest);
        await RequireBrand(tenantId, siteId, cancellationToken);
        var runKey = CollectionCoverageRules.BackfillRunKey(siteId, keyDigest);
        var pairs = 0;
        CollectionBackfillApiResult? result;
        try
        {
            result = await BackfillCoreAsync(tenantId, siteId, runKey, count => pairs = count, cancellationToken);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode != 404)
        {
            result = BackfillSkipped(exception.Code, exception.Message);
        }
        if (result is null) return null;
        var level = result.Status == CollectionBackfillApiStatus.Skipped && result.ReasonCode is not (CollectionCoverageCodes.MonitoringNotStarted
            or "MONITORING_PAUSED" or CollectionCoverageCodes.ScheduledSlotPending) ? LogLevel.Warning : LogLevel.Information;
        logger?.Log(level, "补采 渠道 {Channel} 租户 {TenantId} 品牌 {SiteId} 状态 {Status} 原因 {ReasonCode} 组合 {PairCount} 检测 {CheckCount} 重放 {Replayed} 键摘要 {KeyDigest}",
            "api", tenantId, siteId, result.Status, result.ReasonCode, pairs, result.CheckCount, result.Replayed, keyDigest[..Math.Min(8, keyDigest.Length)]);
        return result;
    }

    /// <inheritdoc />
    public async Task<ModelBackfillChannelResult?> ModelBackfillAsync(Guid tenantId, Guid siteId, string? engine, string runKey,
        CancellationToken cancellationToken = default)
    {
        if (engine is not null) ArgumentException.ThrowIfNullOrEmpty(engine);
        ArgumentException.ThrowIfNullOrEmpty(runKey);
        await RequireBrand(tenantId, siteId, cancellationToken);
        var pairs = 0;
        CollectionBackfillApiResult? result;
        try
        {
            result = await BackfillCoreAsync(tenantId, siteId, runKey, count => pairs = count, cancellationToken, engine);
        }
        catch (CollectorStoreException exception) when (exception.StatusCode != 404)
        {
            result = BackfillSkipped(exception.Code, exception.Message);
        }
        if (result is null) return null;
        // A started run (new or replayed) reports its own pairs; otherwise the missing pairs of the model that were considered.
        if (result.Status == CollectionBackfillApiStatus.Started && result.RunId is { } runId) pairs = await RunPairCountAsync(runId, cancellationToken);
        var status = result.Status switch
        {
            CollectionBackfillApiStatus.Started => ModelBackfillChannelStatus.Started,
            CollectionBackfillApiStatus.NothingToBackfill => ModelBackfillChannelStatus.NothingToBackfill,
            _ => ModelBackfillChannelStatus.Skipped,
        };
        var message = result.Replayed
            ? $"同一次补采已提交：{result.CheckCount} 次检测，不重复补采。"
            : result.Message;
        return new ModelBackfillChannelResult(status, result.ReasonCode, message, pairs, result.EstimatedCredits, result.Replayed)
        {
            LeasedCount = result.LeasedCount,
        };
    }

    private async Task<int> RunPairCountAsync(Guid runId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var query = new MySqlCommand(
            "SELECT COUNT(DISTINCT prompt_id, run_target_id) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);", connection);
        query.Parameters.AddWithValue("@run", runId.ToString());
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // The API backfill (design「补采 / API 渠道」). Null when the brand has no enabled API monitoring target. engine (admin「补采今日」):
    // only the missing pairs whose target is that model; null keeps the backfill of every missing pair (brand side, admin global).
    // In-progress pairs (a pending / running check today) are never collected again; they are reported as LeasedCount
    // (12-17-backfill-today-regardless-collector: the same judgement, now counted).
    private async Task<CollectionBackfillApiResult?> BackfillCoreAsync(Guid tenantId, Guid siteId, string runKey, Action<int> pairCount,
        CancellationToken ct, string? engine = null)
    {
        // Replay first: a run under this key is returned as it is, without recomputing anything.
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            if (await BackfillRunAsync(connection, tenantId, runKey, ct) is { } existing) return BackfillReplayed(existing.RunId, existing.Checks);
            if ((await AutomaticMonitoringSelection.Targets(connection, null, tenantId, siteId, false, ct)).Count == 0) return null;
        }
        // Never starts monitoring (no EnsureAsync): a brand without the main plan is reported, not set up.
        var schedule = await FindSchedule(tenantId, siteId, ct);
        if (schedule is null) return BackfillSkipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启每日监控，未补采。");
        if (!schedule.Enabled) return BackfillSkipped("MONITORING_PAUSED", "品牌监控已暂停，未补采。");
        var replayed = false;
        var leased = 0;
        var missingCount = 0;
        var view = await CollectLockedAsync(tenantId, siteId, async (connection, _, token) =>
        {
            // Under the brand lock: a concurrent call with the same key has committed its run by now.
            if (await BackfillRunAsync(connection, tenantId, runKey, token) is { } existing)
            {
                replayed = true;
                return new([], InstantStarted(existing.RunId, existing.Checks));
            }
            // A materialized main / night slot that the Worker has not processed yet would collect the same pairs again.
            if (await HasPendingMonitoringSlotAsync(connection, tenantId, siteId, token))
                return new([], InstantSkipped(CollectionCoverageCodes.ScheduledSlotPending, "定时采集进行中，稍后再试。"));
            var coverage = await CollectionCoverageService.ApiAsync(connection, null, tenantId, siteId, DateTimeOffset.UtcNow, token);
            // Pairs not due yet today are never collected ahead of the schedule (user decision 2026-12-07).
            if (coverage is not { Started: true })
                return new([], InstantSkipped(CollectionCoverageCodes.NothingToBackfill, "还没到今天的定时采集时间，没有可补的组合；到期的组合会由定时采集采集。"));
            var missing = coverage.Classification.Missing;
            var inProgress = coverage.Classification.Pairs.Where(item => item.Status == CollectionCoverageStatus.InProgress);
            if (engine is not null)
            {
                // Only this model's pairs: the expected targets of today's selection whose engine is the model.
                var keys = coverage.Targets.Where(target => string.Equals(ModelCatalog.Normalize(target.Engine), engine, StringComparison.Ordinal))
                    .Select(CollectionIdentity.TargetKey).ToHashSet(StringComparer.Ordinal);
                if (keys.Count == 0)
                    return new([], InstantSkipped(CollectionCoverageCodes.NothingToBackfill,
                        "该模型今天没有应采的组合（不在今天的采集频率内、渠道已关闭或不在提问的平台范围内），没有可补的组合。"));
                missing = missing.Where(item => keys.Contains(item.Pair.TargetKey)).ToArray();
                inProgress = inProgress.Where(item => keys.Contains(item.Pair.TargetKey));
                leased = inProgress.Count();
                if (missing.Count == 0)
                    return new([], InstantSkipped(CollectionCoverageCodes.NothingToBackfill, leased > 0
                        ? $"该模型今天没有缺失的组合，{leased} 个组合正在采集中。" : "该模型今天没有缺失的组合，没有可补的组合。"));
            }
            leased = inProgress.Count();
            if (missing.Count == 0)
                return new([], InstantSkipped(CollectionCoverageCodes.NothingToBackfill, leased > 0
                    ? $"今天没有缺失的组合，{leased} 个组合正在采集中。" : "今天没有缺失的组合，没有可补的组合。"));
            missingCount = missing.Count;
            pairCount(missing.Count);
            return new(missing.GroupBy(item => item.Pair.PromptId)
                .Select(group => new InstantCollectionRequest(group.Key, group.Select(item => item.Pair.TargetKey).ToArray())).ToArray());
        }, runKey, ct, "本次补采");
        if (view is null) return BackfillSkipped(CollectionCoverageCodes.MonitoringNotStarted, "品牌还没有开启每日监控，未补采。");
        if (replayed) return BackfillReplayed(view.RunId!.Value, view.CheckCount);
        // The same-day dedup found every missing pair live (a check queued or running since the coverage read): in progress too.
        if (view.Status == InstantCollectionStatus.AlreadyCollected) leased += missingCount;
        CollectionBackfillApiResult result = view.Status switch
        {
            InstantCollectionStatus.Started => new(CollectionBackfillApiStatus.Started, view.RunId, view.CheckCount, view.EstimatedCredits, null,
                (view.Message ?? "").Replace("已开始采集：", "已提交补采：", StringComparison.Ordinal)
                    + (leased > 0 ? $"另有 {leased} 个组合正在采集中。" : ""), false),
            InstantCollectionStatus.AlreadyCollected => new(CollectionBackfillApiStatus.NothingToBackfill, null, 0, 0m,
                CollectionCoverageCodes.NothingToBackfill, $"缺失的组合今天已有排队、进行中或成功的检测，{leased} 个组合正在采集中，没有可补的组合。", false),
            _ when view.ReasonCode == CollectionCoverageCodes.NothingToBackfill => new(CollectionBackfillApiStatus.NothingToBackfill, null, 0, 0m,
                view.ReasonCode, view.Message ?? "", false),
            _ => new(CollectionBackfillApiStatus.Skipped, null, view.CheckCount, view.EstimatedCredits, view.ReasonCode,
                BackfillMessage(view), false, view.Shortfall),
        };
        return result with { LeasedCount = leased };
    }

    private static CollectionBackfillApiResult BackfillReplayed(Guid runId, int checks)
    {
        var credits = PromptMonitoringPricing.Estimate((long)checks);
        return new(CollectionBackfillApiStatus.Started, runId, checks, credits, null,
            $"同一幂等键的补采已提交：{checks} 次检测，约 {credits:0.###} 积分。", true);
    }

    private static CollectionBackfillApiResult BackfillSkipped(string code, string message)
        => new(CollectionBackfillApiStatus.Skipped, null, 0, 0m, code, message, false);

    // The instant texts speak of 立即采集 and the next slot; the backfill reports its own wording for the codes it can meet.
    private static string BackfillMessage(InstantCollectionView view) => view.ReasonCode switch
    {
        "CREDIT_INSUFFICIENT" => $"余额不足，未补采：本次需要 {view.EstimatedCredits:0.###} 积分，还差 {view.Shortfall ?? 0m:0.###} 积分。",
        "MONITORING_TOO_LARGE" => "本次补采超过每轮 1000 次检测的上限，未补采。",
        "MONITORING_BUSY" => "品牌监控正在初始化或提交采集，本次未补采，请稍后再试。",
        "MONITORING_PAUSED" => "品牌监控已暂停，未补采。",
        "MONITORING_TARGETS_REQUIRED" => "缺失的组合当前没有可采集的提问或模型（已停用或已移出平台范围），未补采。",
        _ => view.Message ?? "未补采。",
    };

    private static async Task<(Guid RunId, int Checks)?> BackfillRunAsync(MySqlConnection connection, Guid tenantId, string runKey, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), total_checks FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;
            """, connection);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@key", runKey);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (Guid.Parse(reader.GetString(0)), Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture));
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
    // instant InstantRunKey with its numbered retries; otherwise that exact key (the backfill's).
    private async Task<InstantCollectionView?> CollectLockedAsync(Guid tenantId, Guid siteId,
        Func<MySqlConnection, CollectionScheduleView, CancellationToken, Task<LockedRequests>> underLock, string? runKey,
        CancellationToken ct, string subject = "本次立即采集")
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
                return preflight.Note is null ? started : started with { Message = preflight.Note.Value.Message + started.Message };
            }
            catch (CollectorStoreException exception) when (exception.StatusCode == 402)
            {
                // The whole run was rolled back: no run, no reservation, no ledger entry.
                var available = await AvailableCredits(tenantId, ct);
                return new InstantCollectionView(InstantCollectionStatus.Skipped, null, (int)checks, estimated, "CREDIT_INSUFFICIENT",
                    $"余额不足，未立即采集：本次需要 {estimated:0.###} 积分，当前可用 {available:0.###} 积分；将在下一个时隙按正常规则采集。",
                    Math.Max(0m, estimated - available));
            }
        }
        finally
        {
            await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@name);", connection);
            release.Parameters.AddWithValue("@name", lockName);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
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
        return new InstantCollectionView(InstantCollectionStatus.Started, runId, checks, credits,
            Message: $"已开始采集：{checks} 次检测，约 {credits:0.###} 积分。");
    }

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

    // Draft cells whose mode cannot be applied with the provider's current global options (e.g. Doubao fast outside the
    // messages request mode). Unconfigured providers are an availability matter, not a mode blocker.
    private async Task<IReadOnlySet<string>> RuntimeUnsupportedKeysAsync(IReadOnlyList<ManagementStore.NormalizedSiteTarget> drafts,
        CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (providerSettings is null) return result;
        var options = new Dictionary<string, AnswerProviderOptions?>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            if (AnswerProviderDefinition.TryGet(draft.Write.Provider) is not { NotConfiguredCode: not null } definition) continue;
            if (!options.TryGetValue(definition.Provider, out var current))
            {
                try { current = (await providerSettings.GetConfigurationAsync(definition.Provider, ct))?.Options; }
                catch (CollectorStoreException exception) when (exception.Code == AnswerProviderSchema.NotMigratedCode) { current = null; }
                options[definition.Provider] = current;
            }
            var mode = draft.Write.AnswerMode ?? definition.DefaultAnswerMode;
            if (current is not null && !AnswerModeProfile.TryApply(definition, current, mode, out _)) result.Add(draft.Key);
        }
        return result;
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

    private async Task<PromptMonitoringView> View(Guid tenantId, Guid siteId, CollectionScheduleView? schedule, CancellationToken ct)
    {
        var promptSummary = await management.SummarizePromptsAsync(tenantId, siteId, ct);
        // The App plan next to the main plan (KD-24). Run and Billing below stay the API round only.
        var appSchedule = AppOpen(tenantId) ? await FindSchedule(tenantId, siteId, ct, PromptMonitoringIdentity.AppScheduleName) : null;
        // The web plan (every tenant, no open list), so that a brand that only monitors on the web channel shows as started.
        var webSchedule = await FindSchedule(tenantId, siteId, ct, PromptMonitoringIdentity.WebScheduleName);
        if (schedule is null)
            return new PromptMonitoringView([], null, null,
                new PromptMonitoringBillingView(promptSummary.EnabledCount, 0, 1,
                    PromptMonitoringPricing.UnitPrice, 0, await AvailableCredits(tenantId, ct),
                    0, 0, 0, "not_started"), appSchedule, webSchedule);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        // The latest run also covers instant collections (new prompts / added models), so their progress shows in the banner.
        await using var latest = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), created_at FROM visibility_runs
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND requested_by IN (@initial, @scheduled, @instant)
              ORDER BY (status IN ('queued', 'running')) DESC, created_at DESC, id DESC LIMIT 1;
            """, connection);
        latest.Parameters.AddWithValue("@tenant", tenantId.ToString());
        latest.Parameters.AddWithValue("@site", siteId.ToString());
        latest.Parameters.AddWithValue("@initial", PromptMonitoringIdentity.InitialRequestedBy(siteId));
        latest.Parameters.AddWithValue("@scheduled", $"schedule:{schedule.Id:N}");
        latest.Parameters.AddWithValue("@instant", PromptMonitoringIdentity.InstantRequestedBy(siteId));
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
        var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, tenantId, ct);
        var billing = await Billing(connection, tenantId, siteId, schedule, promptSummary, id, runCreatedAt, exclusion, ct);
        // Same capacity view as the slot: closed Cloro Android cells do not count, and open ones that alone exceed the limit are dropped.
        if (AutomaticMonitoringSelection.InvalidReason(AutomaticMonitoringSelection.CapacitySelection(schedule.Selection, exclusion)) is { } selectionError)
            billing = billing with { Status = "selection_invalid", Reason = selectionError == "MONITORING_SELECTION_EMPTY"
                ? "自动监控当前没有有效问题或目标，新轮次将跳过。" : "自动监控选择超过规模限制，新轮次将跳过，不会缩减后收费。" };
        return new PromptMonitoringView(schedule.Selection.PromptIds, schedule, run, billing, appSchedule, webSchedule);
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

    // Enabled prompts whose custom scope names App / web target keys only (0 for every brand without such a prompt). The daily
    // plan drops them — they have no API cell — and when they are the brand's only custom prompts the plan carries no
    // PromptTargets, so the enabled-prompt product above would count them on every target.
    private static async Task<int> AppOnlyPromptCountAsync(MySqlConnection connection, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        var appKeys = AppChannelDefinition.Engines.Select(CollectionIdentity.AppTargetKey)
            .Concat(WebChannelDefinition.Engines.Select(CollectionIdentity.WebTargetKey)).ToHashSet(StringComparer.Ordinal);
        return (await AutomaticMonitoringSelection.Prompts(connection, null, tenantId, siteId, ct))
            .Count(p => p.TargetKeys is { Count: > 0 } keys && keys.All(appKeys.Contains));
    }

    private static async Task<PromptMonitoringBillingView> Billing(MySqlConnection connection, Guid tenantId, Guid siteId,
        CollectionScheduleView schedule, PromptSummaryView summary, string? runId, DateTimeOffset? runCreatedAt,
        CollectionExclusion exclusion, CancellationToken ct)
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
        var targetCount = planned.Targets.Count;
        var sampleCount = planned.SampleCount;
        // A custom-scoped plan stays on the matrix count even when the frequency filter leaves no custom prompt in the slot.
        var checkCount = schedule.Selection.PromptTargets is { Count: > 0 }
            ? MonitoringMatrix.CountChecks(planned)
            : BillingCheckCount(planned, summary.EnabledCount - await AppOnlyPromptCountAsync(connection, tenantId, siteId, ct));
        var estimated = PromptMonitoringPricing.Estimate(checkCount);
        var account = await new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection) { Parameters = { new("@tenant", tenantId.ToString()) } }.ExecuteScalarAsync(ct);
        var available = account is null || account is DBNull ? 0m : Convert.ToDecimal(account, CultureInfo.InvariantCulture);
        await using (var skipped = new MySqlCommand("""
            SELECT skip_code, skip_message, created_at FROM schedule_slots
            WHERE schedule_id = UUID_TO_BIN(@schedule) AND status = 'skipped'
            ORDER BY created_at DESC LIMIT 1;
            """, connection))
        {
            skipped.Parameters.AddWithValue("@schedule", schedule.Id.ToString());
            await using var skipReader = await skipped.ExecuteReaderAsync(ct);
            if (await skipReader.ReadAsync(ct) && !skipReader.IsDBNull(0)
                && string.Equals(skipReader.GetString(0), "CREDIT_INSUFFICIENT", StringComparison.Ordinal)
                && (runCreatedAt is null || Utc(skipReader.GetDateTime(2)) > runCreatedAt.Value))
            {
                var skipReason = skipReader.IsDBNull(1) ? "本轮余额不足，已跳过；下一次计划检查时重试。" : skipReader.GetString(1);
                return new PromptMonitoringBillingView(summary.EnabledCount, targetCount, sampleCount,
                    PromptMonitoringPricing.UnitPrice, estimated, available, 0, 0, 0, "insufficient", skipReason, CheckCount: checkCount);
            }
        }
        var nextSlotNeedsCheck = runId is null || (runCreatedAt is not null && schedule.NextSlotAt is not null
            && schedule.NextSlotAt.Value > runCreatedAt.Value);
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

    private async Task<decimal> AvailableCredits(Guid tenantId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = new MySqlCommand("""
            SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        var value = await command.ExecuteScalarAsync(ct);
        return value is null || value is DBNull ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // Daily monitoring covers every enabled target of a registered API answer provider (cloro, doubao_api, deepseek_api);
    // domestic_collector targets stay outside this plan.
    internal static CollectionTargetView[] SelectMonitoringTargets(IReadOnlyList<CollectionTargetView> items) =>
        items.Where(t => t.Enabled && AnswerProviderDefinition.IsRegistered(t.Provider)).ToArray();
}
