using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 管理员「补采今日」（task 12-15-model-reenable-admin-backfill）：对所有用到该模型的活动品牌逐个、顺序处理。
/// <list type="number">
/// <item>团队冻结 → 两个渠道都记 TENANT_FROZEN；团队套餐不含该模型 → PLAN_MODEL_NOT_INCLUDED；都不补。</item>
/// <item>API 渠道：<see cref="IPromptMonitoringService.ModelBackfillAsync"/>（品牌侧一键补采的同一核心，只补该模型的缺失组合，整轮积分不够不建运行）。</item>
/// <item>App 渠道（在 API 之后，已被 API 预留的积分不再可用）：只含该模型 App 目标的补采时隙，余额必须覆盖这批组合的预计积分。</item>
/// </list>
/// 幂等：品牌 × 模型 × 品牌本地日期（主计划时区）一个固定键。不写品牌名单进审计，日志不记提问正文。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="monitoring">每日监控服务（API 渠道补采）。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="logger">逐品牌记录一条结果。</param>
public sealed class ModelBackfillTodayService(MySqlDatabase database, IPromptMonitoringService monitoring, AdminAuditWriter audit,
    IOptions<AppChannelOptions>? appChannel = null, ILogger<ModelBackfillTodayService>? logger = null) : IModelBackfillTodayService
{
    /// <inheritdoc />
    public Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, CancellationToken cancellationToken = default)
        => BackfillTodayAsync(engine, actor, reason, null, null, cancellationToken);

    /// <summary>
    /// The backfill limited to <paramref name="onlyTenants"/> (tests share an isolated database with other classes; null = every tenant)
    /// and with the App part's clock (null = now; App slot keys are seconds).
    /// </summary>
    internal async Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason,
        IReadOnlyCollection<Guid>? onlyTenants, DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        var entry = ModelCatalog.TryGet(engine)
            ?? throw new CollectorStoreException(ModelVisibilityRules.ModelNotFoundCode, "模型不存在。", 404);
        IReadOnlyList<Brand> brands;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await ModelVisibilitySchema.RequireAsync(connection, null, ct);
            if ((await ModelVisibilityStore.ReadDisabledAsync(connection, null, ct)).Contains(entry.Engine))
                throw new CollectorStoreException(ModelVisibilityRules.DisabledCode, "该模型当前已停用，请先启用后再补采。", 400);
            brands = await BrandsAsync(connection, entry.Engine, onlyTenants, ct);
        }

        var items = new List<ModelBackfillTodayItem>(brands.Count);
        var plans = new Dictionary<Guid, bool>();
        try
        {
            foreach (var brand in brands)
            {
                ct.ThrowIfCancellationRequested();
                ModelBackfillTodayItem item;
                try
                {
                    item = await BrandAsync(brand, entry.Engine, plans, appNowUtc, ct);
                }
                // An unexpected failure (deadlock, lock wait timeout, connection loss) stops this brand only (each channel also catches
                // its own): the brands already processed keep their result and the call still returns, so the runs / slots created so
                // far are reported and audited.
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger?.LogWarning(exception, "补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 处理失败", entry.Engine, brand.TenantId, brand.SiteId);
                    item = Item(brand, Failed(), Failed());
                }
                items.Add(item);
                logger?.LogInformation("补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} API {ApiStatus} {ApiReason} 组合 {ApiPairs} 重放 {ApiReplayed} App {AppStatus} {AppReason} 组合 {AppPairs} 重放 {AppReplayed}",
                    entry.Engine, brand.TenantId, brand.SiteId, item.Api.Status, item.Api.ReasonCode, item.Api.PairCount, item.Api.Replayed,
                    item.App.Status, item.App.ReasonCode, item.App.PairCount, item.App.Replayed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request was aborted part-way: what was already started or queued still gets its audit row, then the cancellation
            // propagates as before.
            await AuditAsync(Summarize(entry.Engine, items), entry.Engine, actor, auditReason, CancellationToken.None);
            throw;
        }

        var view = Summarize(entry.Engine, items);
        await AuditAsync(view, entry.Engine, actor, auditReason, ct);
        return view;
    }

    private const string FailedCode = "BACKFILL_FAILED";

    private static ModelBackfillChannelResult Failed()
        => Skipped(FailedCode, "处理该品牌时发生内部错误，未能确认补采结果，请稍后重试（重试不会重复补采）。");

    private static ModelBackfillTodayView Summarize(string engine, List<ModelBackfillTodayItem> items)
    {
        var results = items.SelectMany(item => new[] { item.Api, item.App }).Where(result => result.Status != ModelBackfillChannelStatus.NotApplicable).ToArray();
        var apiStarted = items.Count(item => item.Api.Status == ModelBackfillChannelStatus.Started && !item.Api.Replayed);
        var appQueued = items.Count(item => item.App.Status == ModelBackfillChannelStatus.Queued && !item.App.Replayed);
        var replayed = results.Count(result => result.Replayed);
        var credit = results.Count(result => !result.Replayed && result.ReasonCode == CreditInsufficientCode);
        var skipped = results.Count(result => !result.Replayed && result.ReasonCode != CreditInsufficientCode
            && result.Status is ModelBackfillChannelStatus.Skipped or ModelBackfillChannelStatus.NothingToBackfill);
        return new ModelBackfillTodayView(engine, items.Count, apiStarted, appQueued, credit, skipped, replayed, items.ToArray());
    }

    // Audit only when something was actually started or queued (a call that only replayed or skipped changes nothing).
    // The backfills were committed brand by brand before this point, so the audit cannot share their transaction (documented
    // exception to admin-audit-log §3.1). A failed audit write is logged as an error and the result is still returned: a 500
    // would hide backfills that did happen, and a retry only replays them.
    private async Task AuditAsync(ModelBackfillTodayView view, string engine, AdminActor actor, string? auditReason, CancellationToken ct)
    {
        if (view.ApiStarted + view.AppQueued == 0) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ModelBackfillToday,
                AdminAuditTargetTypes.FeatureFlag, engine, null, auditReason, null,
                new ModelBackfillTodayAuditSummary(view.BrandCount, view.ApiStarted, view.AppQueued, view.CreditInsufficient, view.Skipped)), ct);
            await transaction.CommitAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(exception, "补采今日 模型 {Engine} 审计写入失败 API 发起 {ApiStarted} App 排队 {AppQueued}", engine, view.ApiStarted, view.AppQueued);
        }
    }

    private const string CreditInsufficientCode = "CREDIT_INSUFFICIENT";

    private sealed record Brand(Guid TenantId, string TenantName, bool Frozen, Guid SiteId, string SiteName, string BrandZone, bool HasApi, bool HasApp);

    private async Task<ModelBackfillTodayItem> BrandAsync(Brand brand, string engine, Dictionary<Guid, bool> planExcluded,
        DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        var appOpen = appChannel?.Value.IsOpen(brand.TenantId) == true;
        ModelBackfillChannelResult? apiFixed = brand.HasApi ? null : NotApplicable(null, "品牌没有该模型的 API 监控目标。");
        ModelBackfillChannelResult? appFixed = !brand.HasApp ? NotApplicable(null, "品牌没有该模型的 App 监控目标。")
            : !appOpen ? NotApplicable(AppMonitoringPlan.NotOpenCode, "团队未开放 App 渠道。") : null;
        if (apiFixed is not null && appFixed is not null) return Item(brand, apiFixed, appFixed);

        if (brand.Frozen)
            return Item(brand, apiFixed ?? Skipped(TenantFreeze.Code, "团队已冻结，未补采。"), appFixed ?? Skipped(TenantFreeze.Code, "团队已冻结，未补采。"));

        string runKey;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            if (!planExcluded.TryGetValue(brand.TenantId, out var excluded))
                planExcluded[brand.TenantId] = excluded = (await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, brand.TenantId, ct))
                    .IsPlanExcluded(engine);
            if (excluded)
            {
                var message = $"团队套餐不含该模型（{PlanModelRules.NotIncludedReason}），未补采。";
                return Item(brand, apiFixed ?? Skipped(PlanModelRules.NotIncludedCode, message), appFixed ?? Skipped(PlanModelRules.NotIncludedCode, message));
            }
            // The brand-local date on the main plan's zone (the brand's own zone without a main plan), as the API backfill counts today.
            var zone = await AutomaticMonitoringSelection.MainPlanTimeZoneAsync(connection, null, brand.TenantId, brand.SiteId, ct) ?? brand.BrandZone;
            runKey = ModelBackfillTodayRules.RunKey(brand.SiteId, engine, ManagementStore.BrandLocalDate(zone, DateTimeOffset.UtcNow));
        }

        var api = apiFixed ?? await ApiAsync(brand, engine, runKey, ct);
        var app = appFixed ?? await AppAsync(brand, engine, ModelBackfillTodayRules.KeyDigest(runKey), appNowUtc, ct);
        return Item(brand, api, app);
    }

    private async Task<ModelBackfillChannelResult> ApiAsync(Brand brand, string engine, string runKey, CancellationToken ct)
    {
        try
        {
            return await monitoring.ModelBackfillAsync(brand.TenantId, brand.SiteId, engine, runKey, ct)
                ?? NotApplicable(null, "品牌没有可监控的 API 目标。");
        }
        // Archived between the listing and now (404) or any other business refusal: this brand only.
        catch (CollectorStoreException exception) { return Skipped(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 渠道 {Channel} 处理失败", engine, brand.TenantId, brand.SiteId, "api");
            return Failed();
        }
    }

    private async Task<ModelBackfillChannelResult> AppAsync(Brand brand, string engine, string keyDigest, DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        CollectionBackfillAppResult? result;
        try
        {
            result = await AppMonitoringPlan.InsertBackfillSlotAsync(database, brand.TenantId, brand.SiteId, true, keyDigest, ct, appNowUtc,
                onlyEngine: engine, requireFullCredits: true);
        }
        catch (CollectorStoreException exception) { return Skipped(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 渠道 {Channel} 处理失败", engine, brand.TenantId, brand.SiteId, "app");
            return Failed();
        }
        if (result is null) return NotApplicable(null, "品牌没有该模型可采集的 App 目标。");
        switch (result.Status)
        {
            case CollectionBackfillAppStatus.Queued:
                return new(ModelBackfillChannelStatus.Queued, null,
                    result.Replayed ? $"今天已为该品牌排入这个模型的 App 补采：{result.PairCount} 个组合，不重复补采。" : result.Message,
                    result.PairCount, result.EstimatedCredits, result.Replayed);
            case CollectionBackfillAppStatus.NothingToBackfill:
                // The model's platform was dropped (paused or without an entry): that is the reason, not "nothing missing".
                if (result.SkippedPlatforms.FirstOrDefault(skip => skip.Engine == engine) is { } platform)
                    return Skipped(platform.ReasonCode, platform.ReasonCode == CollectionCoverageCodes.AppPlatformPaused
                        ? "该模型的 App 平台已暂停，未补采。" : "该模型的 App 平台当前没有可用入口，未补采。");
                return new(ModelBackfillChannelStatus.NothingToBackfill, result.ReasonCode, result.Message, 0, 0m, false);
            default:
                return new(ModelBackfillChannelStatus.Skipped, result.ReasonCode, result.Message, result.PairCount, result.EstimatedCredits, result.Replayed);
        }
    }

    private static ModelBackfillTodayItem Item(Brand brand, ModelBackfillChannelResult api, ModelBackfillChannelResult app)
        => new(brand.TenantId, brand.TenantName, brand.SiteId, brand.SiteName, api, app);

    private static ModelBackfillChannelResult Skipped(string code, string message) => new(ModelBackfillChannelStatus.Skipped, code, message, 0, 0m, false);

    private static ModelBackfillChannelResult NotApplicable(string? code, string message) => new(ModelBackfillChannelStatus.NotApplicable, code, message, 0, 0m, false);

    // Active brands of active or frozen tenants with an enabled target of the engine on any channel (the list's affectedBrands, minus
    // the internal system tenants, which have no brand monitoring of their own), with which channels carry that target.
    private static async Task<IReadOnlyList<Brand>> BrandsAsync(MySqlConnection connection, string engine, IReadOnlyCollection<Guid>? onlyTenants,
        CancellationToken ct)
    {
        var providers = AnswerProviderDefinition.All.Select(definition => definition.Provider).ToArray();
        var system = SystemTenants.All;
        var only = onlyTenants?.ToArray();
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(s.tenant_id), tn.name, tn.status, BIN_TO_UUID(s.id), s.display_name, COALESCE(b.time_zone, ''),
                   MAX(t.provider IN ({string.Join(", ", providers.Select((_, i) => $"@p{i}"))})), MAX(t.provider = @app)
            FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            JOIN tenants tn ON tn.id = s.tenant_id
            LEFT JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active' AND LOWER(TRIM(t.engine)) = @engine
              AND tn.status IN (@active, @frozen) AND tn.deleted_at IS NULL
              AND s.tenant_id NOT IN ({string.Join(", ", system.Select((_, i) => $"UUID_TO_BIN(@s{i})"))})
              {(only is null ? "" : only.Length == 0 ? "AND FALSE" : $"AND s.tenant_id IN ({string.Join(", ", only.Select((_, i) => $"UUID_TO_BIN(@o{i})"))})")}
            GROUP BY s.tenant_id, tn.name, tn.status, s.id, s.display_name, b.time_zone
            ORDER BY tn.name, s.display_name, s.tenant_id, s.id;
            """, connection);
        command.Parameters.AddWithValue("@engine", engine);
        command.Parameters.AddWithValue("@app", AppChannelDefinition.Provider);
        command.Parameters.AddWithValue("@active", TenantStatuses.Active);
        command.Parameters.AddWithValue("@frozen", TenantStatuses.Frozen);
        for (var i = 0; i < providers.Length; i++) command.Parameters.AddWithValue($"@p{i}", providers[i]);
        for (var i = 0; i < system.Count; i++) command.Parameters.AddWithValue($"@s{i}", system[i].ToString());
        if (only is not null)
            for (var i = 0; i < only.Length; i++) command.Parameters.AddWithValue($"@o{i}", only[i].ToString());
        var brands = new List<Brand>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            brands.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), TenantStatuses.IsFrozen(reader.GetString(2)),
                Guid.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5),
                Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture) == 1,
                Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture) == 1 && AppChannelDefinition.SupportsEngine(engine)));
        return brands;
    }
}
