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
/// <item>App 渠道（在 API 之后，已被 API 预留的积分不再可用）：只含该模型 App 目标的补采，余额必须覆盖新排队组合的预计积分；
/// 本周期还开着的任务原地重新下发，设备正在采的跳过，暂停的平台照常下发（task 12-17-backfill-today-regardless-collector）。</item>
/// <item>网页端渠道（在 App 之后，12-21-web-channel-monitoring）：只含该模型网页端目标的补采，对全部租户开放（不看 App 名单），
/// 余额必须覆盖「新组合数 × 10」，不足时只跳过该品牌的网页端部分；从未发出的任务原地重新下发，可能已发出的先按未采集收尾再新建任务重问，
/// 网页节点正在采的跳过。只有网页端目标的模型（文心）API / App 部分为 notApplicable。</item>
/// </list>
/// 幂等（2026-12-17 起不限次数）：品牌 × 模型 × 本次调用幂等键的摘要；不带键时每次调用生成一个新键。不写品牌名单进审计，日志不记提问正文。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="monitoring">每日监控服务（API 渠道补采）。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="logger">逐品牌记录一条结果。</param>
public sealed class ModelBackfillTodayService(MySqlDatabase database, IPromptMonitoringService monitoring, AdminAuditWriter audit,
    IOptions<AppChannelOptions>? appChannel = null, ILogger<ModelBackfillTodayService>? logger = null) : IModelBackfillTodayService
{
    private const string Label = "补采今日";

    /// <inheritdoc />
    public Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, string? idempotencyKey,
        CancellationToken cancellationToken = default)
        => BackfillTodayAsync(engine, actor, reason, idempotencyKey, null, null, cancellationToken);

    /// <summary>
    /// The backfill limited to <paramref name="onlyTenants"/> (tests share an isolated database with other classes; null = every tenant)
    /// and with the App part's clock (null = now; App slot keys are seconds).
    /// </summary>
    internal async Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, string? idempotencyKey,
        IReadOnlyCollection<Guid>? onlyTenants, DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        // Optional: a key the caller gives is validated; without one this call gets its own (no daily limit since 12-17).
        if (idempotencyKey is not null) CollectionCoverageRules.RequireIdempotencyKey(idempotencyKey);
        var callDigest = ModelBackfillTodayRules.CallDigest(idempotencyKey ?? Guid.NewGuid().ToString("N"));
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
                    item = await BrandAsync(brand, entry.Engine, callDigest, plans, appNowUtc, ct);
                }
                // An unexpected failure (deadlock, lock wait timeout, connection loss) stops this brand only (each channel also catches
                // its own): the brands already processed keep their result and the call still returns, so the runs / slots created so
                // far are reported and audited.
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger?.LogWarning(exception, "补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 处理失败", entry.Engine, brand.TenantId, brand.SiteId);
                    item = Item(brand, AdminBackfillChannels.Failed(), AdminBackfillChannels.Failed(), AdminBackfillChannels.Failed());
                }
                items.Add(item);
                logger?.LogInformation("补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} API {ApiStatus} {ApiReason} 组合 {ApiPairs} 采集中 {ApiLeased} 重放 {ApiReplayed} App {AppStatus} {AppReason} 组合 {AppPairs} 重新下发 {AppRequeued} 采集中 {AppLeased} 重放 {AppReplayed} 网页端 {WebStatus} {WebReason} 组合 {WebPairs} 重新下发 {WebRequeued} 采集中 {WebLeased} 重放 {WebReplayed}",
                    entry.Engine, brand.TenantId, brand.SiteId, item.Api.Status, item.Api.ReasonCode, item.Api.PairCount, item.Api.LeasedCount, item.Api.Replayed,
                    item.App.Status, item.App.ReasonCode, item.App.PairCount, item.App.RequeuedCount, item.App.LeasedCount, item.App.Replayed,
                    item.Web.Status, item.Web.ReasonCode, item.Web.PairCount, item.Web.RequeuedCount, item.Web.LeasedCount, item.Web.Replayed);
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

    private static ModelBackfillTodayView Summarize(string engine, List<ModelBackfillTodayItem> items)
    {
        var totals = AdminBackfillChannels.Count(items);
        return new ModelBackfillTodayView(engine, items.Count, totals.ApiStarted, totals.AppQueued, totals.CreditInsufficient, totals.Skipped,
            totals.Replayed, items.ToArray())
        {
            AppRequeued = totals.AppRequeued, Leased = totals.Leased, WebQueued = totals.WebQueued, WebRequeued = totals.WebRequeued,
        };
    }

    // Audit only when something was actually started, queued or requeued (a call that only replayed or skipped changes nothing).
    // The backfills were committed brand by brand before this point, so the audit cannot share their transaction (documented
    // exception to admin-audit-log §3.1). A failed audit write is logged as an error and the result is still returned: a 500
    // would hide backfills that did happen, and a retry only replays them.
    private async Task AuditAsync(ModelBackfillTodayView view, string engine, AdminActor actor, string? auditReason, CancellationToken ct)
    {
        if (view.ApiStarted + view.AppQueued + view.AppRequeued + view.WebQueued + view.WebRequeued == 0) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ModelBackfillToday,
                AdminAuditTargetTypes.FeatureFlag, engine, null, auditReason, null,
                new ModelBackfillTodayAuditSummary(view.BrandCount, view.ApiStarted, view.AppQueued, view.AppRequeued, view.CreditInsufficient,
                    view.Skipped, view.WebQueued, view.WebRequeued)), ct);
            await transaction.CommitAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(exception, "补采今日 模型 {Engine} 审计写入失败 API 发起 {ApiStarted} App 排队 {AppQueued} 重新下发 {AppRequeued} 网页端排队 {WebQueued} 重新下发 {WebRequeued}",
                engine, view.ApiStarted, view.AppQueued, view.AppRequeued, view.WebQueued, view.WebRequeued);
        }
    }

    private sealed record Brand(Guid TenantId, string TenantName, bool Frozen, Guid SiteId, string SiteName, bool HasApi, bool HasApp, bool HasWeb);

    private async Task<ModelBackfillTodayItem> BrandAsync(Brand brand, string engine, string callDigest, Dictionary<Guid, bool> planExcluded,
        DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        var appOpen = appChannel?.Value.IsOpen(brand.TenantId) == true;
        ModelBackfillChannelResult? apiFixed = brand.HasApi ? null : NotApplicable(null, "品牌没有该模型的 API 监控目标。");
        ModelBackfillChannelResult? appFixed = !brand.HasApp ? NotApplicable(null, "品牌没有该模型的 App 监控目标。")
            : !appOpen ? NotApplicable(AppMonitoringPlan.NotOpenCode, "团队未开放 App 渠道。") : null;
        // The web channel is open to every tenant (no App open list).
        ModelBackfillChannelResult? webFixed = brand.HasWeb ? null : NotApplicable(null, "品牌没有该模型的网页端监控目标。");
        if (apiFixed is not null && appFixed is not null && webFixed is not null) return Item(brand, apiFixed, appFixed, webFixed);

        if (brand.Frozen)
        {
            var frozen = Skipped(TenantFreeze.Code, "团队已冻结，未补采。");
            return Item(brand, apiFixed ?? frozen, appFixed ?? frozen, webFixed ?? frozen);
        }

        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            if (!planExcluded.TryGetValue(brand.TenantId, out var excluded))
                planExcluded[brand.TenantId] = excluded = (await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, brand.TenantId, ct))
                    .IsPlanExcluded(engine);
            if (excluded)
            {
                var message = $"团队套餐不含该模型（{PlanModelRules.NotIncludedReason}），未补采。";
                var notIncluded = Skipped(PlanModelRules.NotIncludedCode, message);
                return Item(brand, apiFixed ?? notIncluded, appFixed ?? notIncluded, webFixed ?? notIncluded);
            }
        }
        var runKey = ModelBackfillTodayRules.RunKey(brand.SiteId, engine, callDigest);
        var api = apiFixed ?? await AdminBackfillChannels.ApiAsync(monitoring, brand.TenantId, brand.SiteId, engine, runKey, logger, Label, ct);
        var app = appFixed ?? await AdminBackfillChannels.AppAsync(database, brand.TenantId, brand.SiteId, engine, ModelBackfillTodayRules.KeyDigest(runKey),
            appNowUtc, logger, Label, ct);
        // After App (credits it does not hold are still available): the web slot is looked up in the web plan, so the same key digest
        // replays per channel.
        var web = webFixed ?? await AdminBackfillChannels.WebAsync(database, brand.TenantId, brand.SiteId, engine, ModelBackfillTodayRules.KeyDigest(runKey),
            appNowUtc, logger, Label, ct);
        return Item(brand, api, app, web);
    }

    private static ModelBackfillTodayItem Item(Brand brand, ModelBackfillChannelResult api, ModelBackfillChannelResult app, ModelBackfillChannelResult web)
        => new(brand.TenantId, brand.TenantName, brand.SiteId, brand.SiteName, api, app, web);

    private static ModelBackfillChannelResult Skipped(string code, string message) => AdminBackfillChannels.Skipped(code, message);

    private static ModelBackfillChannelResult NotApplicable(string? code, string message) => AdminBackfillChannels.NotApplicable(code, message);

    // Active brands of active or frozen tenants with an enabled target of the engine on any channel (the list's affectedBrands, minus
    // the internal system tenants, which have no brand monitoring of their own), with which channels carry that target.
    private static async Task<IReadOnlyList<Brand>> BrandsAsync(MySqlConnection connection, string engine, IReadOnlyCollection<Guid>? onlyTenants,
        CancellationToken ct)
    {
        var providers = AnswerProviderDefinition.All.Select(definition => definition.Provider).ToArray();
        var system = SystemTenants.All;
        var only = onlyTenants?.ToArray();
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(s.tenant_id), tn.name, tn.status, BIN_TO_UUID(s.id), s.display_name,
                   MAX(t.provider IN ({string.Join(", ", providers.Select((_, i) => $"@p{i}"))})), MAX(t.provider = @app), MAX(t.provider = @web)
            FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            JOIN tenants tn ON tn.id = s.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active' AND LOWER(TRIM(t.engine)) = @engine
              AND tn.status IN (@active, @frozen) AND tn.deleted_at IS NULL
              AND s.tenant_id NOT IN ({string.Join(", ", system.Select((_, i) => $"UUID_TO_BIN(@s{i})"))})
              {(only is null ? "" : only.Length == 0 ? "AND FALSE" : $"AND s.tenant_id IN ({string.Join(", ", only.Select((_, i) => $"UUID_TO_BIN(@o{i})"))})")}
            GROUP BY s.tenant_id, tn.name, tn.status, s.id, s.display_name
            ORDER BY tn.name, s.display_name, s.tenant_id, s.id;
            """, connection);
        command.Parameters.AddWithValue("@engine", engine);
        command.Parameters.AddWithValue("@app", AppChannelDefinition.Provider);
        command.Parameters.AddWithValue("@web", WebChannelDefinition.Provider);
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
                Guid.Parse(reader.GetString(3)), reader.GetString(4),
                Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture) == 1,
                Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture) == 1 && AppChannelDefinition.SupportsEngine(engine),
                Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture) == 1 && WebChannelDefinition.IsPlatform(engine)));
        return brands;
    }
}
