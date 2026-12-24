using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 管理员「补采今日」（task 12-15-model-reenable-admin-backfill）：对所有用到该模型的活动品牌逐个、顺序处理，只补该模型当前周期还缺的组合。
/// 团队冻结 → TENANT_FROZEN；团队套餐不含该模型 → PLAN_MODEL_NOT_INCLUDED；其余与品牌侧补采同一核心（<see cref="AdminBackfillChannels.RunAsync"/>），
/// 余额须覆盖全部新组合。
/// 幂等（2026-12-17 起不限次数）：品牌 × 模型 × 本次调用幂等键的摘要；不带键时每次调用生成一个新键。不写品牌名单进审计，日志不记提问正文。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="monitoring">每日监控服务（国外平台的补采）。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；国内平台能否使用 App 渠道的条件之一。</param>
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
    /// and with the clock of the domestic part (null = now; its slot keys are seconds).
    /// </summary>
    internal async Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, string? idempotencyKey,
        IReadOnlyCollection<Guid>? onlyTenants, DateTimeOffset? nowUtc, CancellationToken ct)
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
        var outcomes = new List<AdminBackfillChannels.Outcome>(brands.Count);
        var plans = new Dictionary<Guid, bool>();
        try
        {
            foreach (var brand in brands)
            {
                ct.ThrowIfCancellationRequested();
                AdminBackfillChannels.Outcome outcome;
                try
                {
                    outcome = await BrandAsync(brand, entry.Engine, callDigest, plans, nowUtc, ct);
                }
                // An unexpected failure (deadlock, lock wait timeout, connection loss) stops this brand only (each part also catches
                // its own): the brands already processed keep their result and the call still returns, so what was dispatched so far is
                // reported and audited.
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger?.LogWarning(exception, "补采今日 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 处理失败", entry.Engine, brand.TenantId, brand.SiteId);
                    outcome = new(AdminBackfillChannels.Failed());
                }
                outcomes.Add(outcome);
                items.Add(new(brand.TenantId, brand.TenantName, brand.SiteId, brand.SiteName, outcome.Result));
                AdminBackfillChannels.Log(logger, Label, entry.Engine, brand.TenantId, brand.SiteId, outcome.Result);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request was aborted part-way: what was already dispatched still gets its audit row, then the cancellation
            // propagates as before.
            await AuditAsync(outcomes, entry.Engine, actor, auditReason, CancellationToken.None);
            throw;
        }

        await AuditAsync(outcomes, entry.Engine, actor, auditReason, ct);
        return new ModelBackfillTodayView(entry.Engine, items);
    }

    // Audit only when something was actually queued or requeued (a call that only replayed or skipped changes nothing).
    // The backfills were committed brand by brand before this point, so the audit cannot share their transaction (documented
    // exception to admin-audit-log §3.1). A failed audit write is logged as an error and the result is still returned: a 500
    // would hide backfills that did happen, and a retry only replays them.
    private async Task AuditAsync(IReadOnlyCollection<AdminBackfillChannels.Outcome> outcomes, string engine, AdminActor actor, string? auditReason,
        CancellationToken ct)
    {
        if (AdminBackfillChannels.Audit(outcomes) is not { } summary) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ModelBackfillToday,
                AdminAuditTargetTypes.FeatureFlag, engine, null, auditReason, null, summary), ct);
            await transaction.CommitAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(exception, "补采今日 模型 {Engine} 审计写入失败 新排队 {Queued} 重新下发 {Requeued}", engine, summary.QueuedCount, summary.RequeuedCount);
        }
    }

    private sealed record Brand(Guid TenantId, string TenantName, bool Frozen, Guid SiteId, string SiteName);

    private async Task<AdminBackfillChannels.Outcome> BrandAsync(Brand brand, string engine, string callDigest, Dictionary<Guid, bool> planExcluded,
        DateTimeOffset? nowUtc, CancellationToken ct)
    {
        if (brand.Frozen) return new(AdminBackfillChannels.Skipped(TenantFreeze.Code, "团队已冻结，未补采。"));
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(ct);
            if (!planExcluded.TryGetValue(brand.TenantId, out var excluded))
                planExcluded[brand.TenantId] = excluded = (await ModelVisibilityStore.ReadTenantExclusionAsync(connection, null, brand.TenantId, ct))
                    .IsPlanExcluded(engine);
            if (excluded)
                return new(AdminBackfillChannels.Skipped(PlanModelRules.NotIncludedCode, $"团队套餐不含该模型（{PlanModelRules.NotIncludedReason}），未补采。"));
        }
        return await AdminBackfillChannels.RunAsync(database, monitoring, brand.TenantId, brand.SiteId, appChannel?.Value.Scope() ?? AppTenantScope.Closed,
            engine, ModelBackfillTodayRules.RunKey(brand.SiteId, engine, callDigest), nowUtc, logger, Label, ct);
    }

    // Active brands of active or frozen tenants with an enabled target of the engine (the list's affectedBrands, minus the internal system
    // tenants, which have no brand monitoring of their own).
    private static async Task<IReadOnlyList<Brand>> BrandsAsync(MySqlConnection connection, string engine, IReadOnlyCollection<Guid>? onlyTenants,
        CancellationToken ct)
    {
        var system = SystemTenants.All;
        await using var command = new MySqlCommand($"""
            SELECT DISTINCT BIN_TO_UUID(s.tenant_id), tn.name, tn.status, BIN_TO_UUID(s.id), s.display_name
            FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            JOIN tenants tn ON tn.id = s.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active' AND LOWER(TRIM(t.engine)) = @engine
              AND tn.status IN (@active, @frozen) AND tn.deleted_at IS NULL
              AND s.tenant_id NOT IN ({string.Join(", ", system.Select((_, i) => $"UUID_TO_BIN(@s{i})"))})
              {AdminBackfillChannels.OnlyTenants(onlyTenants)}
            ORDER BY 2, 5, 1, 4;
            """, connection);
        command.Parameters.AddWithValue("@engine", engine);
        command.Parameters.AddWithValue("@active", TenantStatuses.Active);
        command.Parameters.AddWithValue("@frozen", TenantStatuses.Frozen);
        for (var i = 0; i < system.Count; i++) command.Parameters.AddWithValue($"@s{i}", system[i].ToString());
        AdminBackfillChannels.AddOnlyTenants(command, onlyTenants);
        var brands = new List<Brand>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            brands.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), TenantStatuses.IsFrozen(reader.GetString(2)),
                Guid.Parse(reader.GetString(3)), reader.GetString(4)));
        return brands;
    }
}
