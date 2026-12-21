using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台「全局补采」（task 12-17-backfill-today-regardless-collector）：对全部活动品牌逐个、顺序处理，与按模型「补采今日」
/// （<see cref="ModelBackfillTodayService"/>）同一套渠道核心，只是不按模型过滤。
/// <list type="number">
/// <item>团队冻结 → 两个渠道都记 TENANT_FROZEN，不补。套餐不含的模型、全局停用的模型与关闭的渠道由补采核心的排除判定自然剔除。</item>
/// <item>API 渠道：<see cref="IPromptMonitoringService.ModelBackfillAsync"/>（engine 为空 = 全部模型），运行键
/// <see cref="GlobalBackfillTodayRules.RunKey"/>；整轮积分不够不建运行。</item>
/// <item>App 渠道（在 API 之后，已被 API 预留的积分不再可用）：<see cref="AppMonitoringPlan.InsertBackfillSlotAsync"/>（requireFullCredits）：
/// 开着的任务原地重新下发、已作废或没有任务的组合排入补采时隙，设备正在采的跳过，暂停的平台照常下发。</item>
/// <item>网页端渠道（在 App 之后，12-21-web-channel-monitoring）：同一核心按网页口径（对全部租户开放；从未发出的任务原地重新下发，
/// 可能已发出的先按未采集收尾再新建任务重问；余额须覆盖「新组合数 × 10」，不足时只跳过该品牌的网页端部分）。</item>
/// </list>
/// 幂等：每次调用一个必填的幂等键，按品牌 × 键摘要；不限次数。单个品牌出错只影响该品牌。审计只含计数，日志不记提问正文。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="monitoring">每日监控服务（API 渠道补采）。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放。</param>
/// <param name="logger">逐品牌记录一条结果。</param>
public sealed class GlobalBackfillTodayService(MySqlDatabase database, IPromptMonitoringService monitoring, AdminAuditWriter audit,
    IOptions<AppChannelOptions>? appChannel = null, ILogger<GlobalBackfillTodayService>? logger = null) : IGlobalBackfillTodayService
{
    private const string Label = "全局补采";

    /// <summary>审计目标标识（target_type 为 feature_flag）：全局补采不针对某个模型或团队。</summary>
    internal const string AuditTargetId = "all";

    /// <inheritdoc />
    public Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason,
        CancellationToken cancellationToken = default)
        => BackfillTodayAsync(actor, idempotencyKey, reason, null, null, cancellationToken);

    /// <summary>
    /// The backfill limited to <paramref name="onlyTenants"/> (tests share an isolated database with other classes; null = every tenant)
    /// and with the App part's clock (null = now; App slot keys are seconds).
    /// </summary>
    internal async Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason,
        IReadOnlyCollection<Guid>? onlyTenants, DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        CollectionCoverageRules.RequireIdempotencyKey(idempotencyKey);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        var callDigest = ModelBackfillTodayRules.CallDigest(idempotencyKey);
        IReadOnlyList<Brand> brands;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            brands = await BrandsAsync(connection, onlyTenants, ct);
        }

        var items = new List<ModelBackfillTodayItem>(brands.Count);
        try
        {
            foreach (var brand in brands)
            {
                ct.ThrowIfCancellationRequested();
                ModelBackfillTodayItem item;
                try
                {
                    item = await BrandAsync(brand, callDigest, appNowUtc, ct);
                }
                // An unexpected failure (deadlock, lock wait timeout, connection loss) stops this brand only (each channel also catches
                // its own): the brands already processed keep their result and the call still returns, so what was dispatched so far is
                // reported and audited.
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger?.LogWarning(exception, "全局补采 租户 {TenantId} 品牌 {SiteId} 处理失败", brand.TenantId, brand.SiteId);
                    item = Item(brand, AdminBackfillChannels.Failed(), AdminBackfillChannels.Failed(), AdminBackfillChannels.Failed());
                }
                items.Add(item);
                logger?.LogInformation("全局补采 租户 {TenantId} 品牌 {SiteId} API {ApiStatus} {ApiReason} 组合 {ApiPairs} 采集中 {ApiLeased} 重放 {ApiReplayed} App {AppStatus} {AppReason} 组合 {AppPairs} 重新下发 {AppRequeued} 采集中 {AppLeased} 重放 {AppReplayed} 网页端 {WebStatus} {WebReason} 组合 {WebPairs} 重新下发 {WebRequeued} 采集中 {WebLeased} 重放 {WebReplayed}",
                    brand.TenantId, brand.SiteId, item.Api.Status, item.Api.ReasonCode, item.Api.PairCount, item.Api.LeasedCount, item.Api.Replayed,
                    item.App.Status, item.App.ReasonCode, item.App.PairCount, item.App.RequeuedCount, item.App.LeasedCount, item.App.Replayed,
                    item.Web.Status, item.Web.ReasonCode, item.Web.PairCount, item.Web.RequeuedCount, item.Web.LeasedCount, item.Web.Replayed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request was aborted part-way: what was already dispatched still gets its audit row, then the cancellation propagates.
            await AuditAsync(Summarize(items), actor, auditReason, CancellationToken.None);
            throw;
        }

        var view = Summarize(items);
        await AuditAsync(view, actor, auditReason, ct);
        return view;
    }

    private static GlobalBackfillTodayView Summarize(List<ModelBackfillTodayItem> items)
    {
        var totals = AdminBackfillChannels.Count(items);
        return new GlobalBackfillTodayView(items.Count, totals.ApiStarted, totals.AppQueued, totals.AppRequeued, totals.Leased,
            totals.CreditInsufficient, totals.Skipped, totals.Replayed, items.ToArray())
        {
            WebQueued = totals.WebQueued, WebRequeued = totals.WebRequeued,
        };
    }

    // Audit only when something was actually started, queued or requeued (a call that only replayed or skipped changes nothing). The
    // backfills were committed brand by brand before this point, so the audit cannot share their transaction (documented exception to
    // admin-audit-log §3.1, as for the per-model backfill). A failed audit write is logged as an error and the result is still returned.
    private async Task AuditAsync(GlobalBackfillTodayView view, AdminActor actor, string? auditReason, CancellationToken ct)
    {
        if (view.ApiStarted + view.AppQueued + view.AppRequeued + view.WebQueued + view.WebRequeued == 0) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.GlobalBackfillToday,
                AdminAuditTargetTypes.FeatureFlag, AuditTargetId, null, auditReason, null,
                new GlobalBackfillTodayAuditSummary(view.BrandCount, view.ApiStarted, view.AppQueued, view.AppRequeued, view.Leased,
                    view.CreditInsufficient, view.Skipped, view.WebQueued, view.WebRequeued)), ct);
            await transaction.CommitAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(exception, "全局补采 审计写入失败 API 发起 {ApiStarted} App 排队 {AppQueued} 重新下发 {AppRequeued} 网页端排队 {WebQueued} 重新下发 {WebRequeued}",
                view.ApiStarted, view.AppQueued, view.AppRequeued, view.WebQueued, view.WebRequeued);
        }
    }

    private sealed record Brand(Guid TenantId, string TenantName, bool Frozen, Guid SiteId, string SiteName, bool HasApi, bool HasApp, bool HasWeb);

    private async Task<ModelBackfillTodayItem> BrandAsync(Brand brand, string callDigest, DateTimeOffset? appNowUtc, CancellationToken ct)
    {
        var appOpen = appChannel?.Value.IsOpen(brand.TenantId) == true;
        ModelBackfillChannelResult? apiFixed = brand.HasApi ? null : AdminBackfillChannels.NotApplicable(null, "品牌没有 API 监控目标。");
        ModelBackfillChannelResult? appFixed = !brand.HasApp ? AdminBackfillChannels.NotApplicable(null, "品牌没有 App 监控目标。")
            : !appOpen ? AdminBackfillChannels.NotApplicable(AppMonitoringPlan.NotOpenCode, "团队未开放 App 渠道。") : null;
        // The web channel is open to every tenant (no App open list).
        ModelBackfillChannelResult? webFixed = brand.HasWeb ? null : AdminBackfillChannels.NotApplicable(null, "品牌没有网页端监控目标。");
        if (apiFixed is not null && appFixed is not null && webFixed is not null) return Item(brand, apiFixed, appFixed, webFixed);
        if (brand.Frozen)
        {
            var frozen = AdminBackfillChannels.Skipped(TenantFreeze.Code, "团队已冻结，未补采。");
            return Item(brand, apiFixed ?? frozen, appFixed ?? frozen, webFixed ?? frozen);
        }

        var runKey = GlobalBackfillTodayRules.RunKey(brand.SiteId, callDigest);
        var api = apiFixed ?? await AdminBackfillChannels.ApiAsync(monitoring, brand.TenantId, brand.SiteId, null, runKey, logger, Label, ct);
        var app = appFixed ?? await AdminBackfillChannels.AppAsync(database, brand.TenantId, brand.SiteId, null, ModelBackfillTodayRules.KeyDigest(runKey),
            appNowUtc, logger, Label, ct);
        var web = webFixed ?? await AdminBackfillChannels.WebAsync(database, brand.TenantId, brand.SiteId, null, ModelBackfillTodayRules.KeyDigest(runKey),
            appNowUtc, logger, Label, ct);
        return Item(brand, api, app, web);
    }

    private static ModelBackfillTodayItem Item(Brand brand, ModelBackfillChannelResult api, ModelBackfillChannelResult app, ModelBackfillChannelResult web)
        => new(brand.TenantId, brand.TenantName, brand.SiteId, brand.SiteName, api, app, web);

    // Active brands of active or frozen tenants with an enabled API (registered answer provider), App or web target, minus the internal system
    // tenants (no brand monitoring of their own), with which channels carry such a target. Same scope as the per-model backfill without
    // the engine filter.
    private static async Task<IReadOnlyList<Brand>> BrandsAsync(MySqlConnection connection, IReadOnlyCollection<Guid>? onlyTenants,
        CancellationToken ct)
    {
        var providers = AnswerProviderDefinition.All.Select(definition => definition.Provider).ToArray();
        var providerList = string.Join(", ", providers.Select((_, i) => $"@p{i}"));
        var system = SystemTenants.All;
        var only = onlyTenants?.ToArray();
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(s.tenant_id), tn.name, tn.status, BIN_TO_UUID(s.id), s.display_name,
                   MAX(t.provider IN ({providerList})), MAX(t.provider = @app), MAX(t.provider = @web)
            FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            JOIN tenants tn ON tn.id = s.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active' AND (t.provider IN ({providerList}) OR t.provider IN (@app, @web))
              AND tn.status IN (@active, @frozen) AND tn.deleted_at IS NULL
              AND s.tenant_id NOT IN ({string.Join(", ", system.Select((_, i) => $"UUID_TO_BIN(@s{i})"))})
              {(only is null ? "" : only.Length == 0 ? "AND FALSE" : $"AND s.tenant_id IN ({string.Join(", ", only.Select((_, i) => $"UUID_TO_BIN(@o{i})"))})")}
            GROUP BY s.tenant_id, tn.name, tn.status, s.id, s.display_name
            ORDER BY tn.name, s.display_name, s.tenant_id, s.id;
            """, connection);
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
                Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture) == 1,
                Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture) == 1));
        return brands;
    }
}
