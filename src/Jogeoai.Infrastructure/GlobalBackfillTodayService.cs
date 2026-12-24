using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台「全局补采」（task 12-17-backfill-today-regardless-collector）：对全部活动品牌逐个、顺序处理，与按模型「补采今日」
/// （<see cref="ModelBackfillTodayService"/>）同一核心（<see cref="AdminBackfillChannels.RunAsync"/>），只是不按模型过滤，运行键为
/// <see cref="GlobalBackfillTodayRules.RunKey"/>。团队冻结 → TENANT_FROZEN；套餐不含的模型与全局停用的模型由补采核心的排除判定自然剔除。
/// 幂等：每次调用一个必填的幂等键，按品牌 × 键摘要；不限次数。单个品牌出错只影响该品牌。审计只含计数，日志不记提问正文。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="monitoring">每日监控服务（国外平台的补采）。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="appChannel">App 渠道的开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；国内平台能否使用 App 渠道的条件之一。</param>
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
    /// and with the clock of the domestic part (null = now; its slot keys are seconds).
    /// </summary>
    internal async Task<GlobalBackfillTodayView> BackfillTodayAsync(AdminActor actor, string? idempotencyKey, string? reason,
        IReadOnlyCollection<Guid>? onlyTenants, DateTimeOffset? nowUtc, CancellationToken ct)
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
        var outcomes = new List<AdminBackfillChannels.Outcome>(brands.Count);
        try
        {
            foreach (var brand in brands)
            {
                ct.ThrowIfCancellationRequested();
                AdminBackfillChannels.Outcome outcome;
                try
                {
                    outcome = brand.Frozen ? new(AdminBackfillChannels.Skipped(TenantFreeze.Code, "团队已冻结，未补采。"))
                        : await AdminBackfillChannels.RunAsync(database, monitoring, brand.TenantId, brand.SiteId, appChannel?.Value.Scope() ?? AppTenantScope.Closed,
                            null, GlobalBackfillTodayRules.RunKey(brand.SiteId, callDigest), nowUtc, logger, Label, ct);
                }
                // An unexpected failure (deadlock, lock wait timeout, connection loss) stops this brand only (each part also catches
                // its own): the brands already processed keep their result and the call still returns, so what was dispatched so far is
                // reported and audited.
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger?.LogWarning(exception, "全局补采 租户 {TenantId} 品牌 {SiteId} 处理失败", brand.TenantId, brand.SiteId);
                    outcome = new(AdminBackfillChannels.Failed());
                }
                outcomes.Add(outcome);
                items.Add(new(brand.TenantId, brand.TenantName, brand.SiteId, brand.SiteName, outcome.Result));
                AdminBackfillChannels.Log(logger, Label, null, brand.TenantId, brand.SiteId, outcome.Result);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The request was aborted part-way: what was already dispatched still gets its audit row, then the cancellation propagates.
            await AuditAsync(outcomes, actor, auditReason, CancellationToken.None);
            throw;
        }

        await AuditAsync(outcomes, actor, auditReason, ct);
        return new GlobalBackfillTodayView(items);
    }

    // Audit only when something was actually queued or requeued (a call that only replayed or skipped changes nothing). The
    // backfills were committed brand by brand before this point, so the audit cannot share their transaction (documented exception to
    // admin-audit-log §3.1, as for the per-model backfill). A failed audit write is logged as an error and the result is still returned.
    private async Task AuditAsync(IReadOnlyCollection<AdminBackfillChannels.Outcome> outcomes, AdminActor actor, string? auditReason, CancellationToken ct)
    {
        if (AdminBackfillChannels.Audit(outcomes) is not { } summary) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.GlobalBackfillToday,
                AdminAuditTargetTypes.FeatureFlag, AuditTargetId, null, auditReason, null, summary), ct);
            await transaction.CommitAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(exception, "全局补采 审计写入失败 新排队 {Queued} 重新下发 {Requeued}", summary.QueuedCount, summary.RequeuedCount);
        }
    }

    private sealed record Brand(Guid TenantId, string TenantName, bool Frozen, Guid SiteId, string SiteName);

    // Active brands of active or frozen tenants with an enabled target of a monitored platform (a registered answer provider or a domestic
    // platform), minus the internal system tenants (no brand monitoring of their own). Same scope as the per-model backfill without the
    // engine filter.
    private static async Task<IReadOnlyList<Brand>> BrandsAsync(MySqlConnection connection, IReadOnlyCollection<Guid>? onlyTenants,
        CancellationToken ct)
    {
        string[] providers = [.. AnswerProviderDefinition.All.Select(definition => definition.Provider), DomesticPlatformDefinition.Provider];
        var system = SystemTenants.All;
        await using var command = new MySqlCommand($"""
            SELECT DISTINCT BIN_TO_UUID(s.tenant_id), tn.name, tn.status, BIN_TO_UUID(s.id), s.display_name
            FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            JOIN tenants tn ON tn.id = s.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active' AND t.provider IN ({string.Join(", ", providers.Select((_, i) => $"@p{i}"))})
              AND tn.status IN (@active, @frozen) AND tn.deleted_at IS NULL
              AND s.tenant_id NOT IN ({string.Join(", ", system.Select((_, i) => $"UUID_TO_BIN(@s{i})"))})
              {AdminBackfillChannels.OnlyTenants(onlyTenants)}
            ORDER BY 2, 5, 1, 4;
            """, connection);
        command.Parameters.AddWithValue("@active", TenantStatuses.Active);
        command.Parameters.AddWithValue("@frozen", TenantStatuses.Frozen);
        for (var i = 0; i < providers.Length; i++) command.Parameters.AddWithValue($"@p{i}", providers[i]);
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
