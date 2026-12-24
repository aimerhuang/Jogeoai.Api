using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// One brand of an administrator's backfill, shared by the per-model「补采今日」(<see cref="ModelBackfillTodayService"/>) and the global
/// backfill (<see cref="GlobalBackfillTodayService"/>): the foreign platforms first (<see cref="IPromptMonitoringService.BackfillAsync"/>),
/// then the domestic ones with the credits that are left (<see cref="AppMonitoringPlan.InsertBackfillSlotAsync"/>, all new pairs or none),
/// combined into one result. The same cores as the brand's own backfill. A failure stops that part of that brand only.
/// </summary>
internal static class AdminBackfillChannels
{
    /// <summary>The combined result of a brand and what this very call dispatched (a replay dispatches nothing).</summary>
    internal sealed record Outcome(CollectionBackfillView Result, int Queued = 0, int Requeued = 0);

    internal static CollectionBackfillView Failed()
        => Skipped(CollectionBackfillRules.FailedCode, "处理该品牌时发生内部错误，未能确认补采结果，请稍后用同一幂等键重试（重试不会重复补采）。");

    internal static CollectionBackfillView Skipped(string code, string message)
        => CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, code, message);

    /// <summary>Both parts of one brand; <paramref name="engine"/> null = every platform (global).</summary>
    internal static async Task<Outcome> RunAsync(MySqlDatabase database, IPromptMonitoringService monitoring, Guid tenantId, Guid siteId,
        AppTenantScope openTenants, string? engine, string runKey, DateTimeOffset? nowUtc, ILogger? logger, string label, CancellationToken ct)
    {
        var foreign = await PartAsync("foreign", () => monitoring.BackfillAsync(tenantId, siteId, engine, runKey, ct));
        var domestic = await PartAsync("domestic", () => AppMonitoringPlan.InsertBackfillSlotAsync(database, tenantId, siteId, openTenants,
            ModelBackfillTodayRules.KeyDigest(runKey), ct, nowUtc, engine, requireFullCredits: true));
        var fresh = new[] { foreign, domestic }.OfType<CollectionBackfillView>().Where(part => !part.Replayed).ToArray();
        return new(CollectionBackfillRules.Combine(foreign, domestic, admin: true), fresh.Sum(part => part.QueuedCount), fresh.Sum(part => part.RequeuedCount));

        async Task<CollectionBackfillView?> PartAsync(string part, Func<Task<CollectionBackfillView?>> run)
        {
            try { return await run(); }
            // Archived between the listing and now (404) or any other business refusal: this brand only.
            catch (CollectorStoreException exception) { return Skipped(exception.Code, exception.Message); }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger?.LogWarning(exception, "{Label} 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 部分 {Part} 处理失败", label, engine ?? "*", tenantId, siteId, part);
                return Failed();
            }
        }
    }

    internal static void Log(ILogger? logger, string label, string? engine, Guid tenantId, Guid siteId, CollectionBackfillView result)
        => logger?.LogInformation("{Label} 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 状态 {Status} 原因 {ReasonCode} 新排队 {Queued} 重新下发 {Requeued} 采集中 {Leased} 积分不足 {SkippedForCredits} 重放 {Replayed}",
            label, engine ?? "*", tenantId, siteId, result.Status, result.ReasonCode, result.QueuedCount, result.RequeuedCount, result.LeasedCount,
            result.SkippedForCredits, result.Replayed);

    /// <summary>
    /// The counts of the audit row; null when the call dispatched nothing (it only replayed, skipped or found nothing): no row is written then.
    /// </summary>
    internal static BackfillTodayAuditSummary? Audit(IReadOnlyCollection<Outcome> outcomes)
    {
        var (queued, requeued) = (outcomes.Sum(item => item.Queued), outcomes.Sum(item => item.Requeued));
        if (queued + requeued == 0) return null;
        var fresh = outcomes.Select(item => item.Result).Where(result => !result.Replayed).ToArray();
        return new(outcomes.Count, queued, requeued, fresh.Sum(result => result.LeasedCount), fresh.Sum(result => result.SkippedForCredits),
            fresh.Count(result => result.Status is CollectionBackfillStatus.Skipped or CollectionBackfillStatus.NothingToBackfill),
            outcomes.Count - fresh.Length);
    }

    /// <summary>The SQL condition that keeps the brands of <paramref name="only"/> (tests); every brand without it.</summary>
    internal static string OnlyTenants(IReadOnlyCollection<Guid>? only)
        => only is null ? "" : only.Count == 0 ? "AND FALSE" : $"AND s.tenant_id IN ({string.Join(", ", only.Select((_, i) => $"UUID_TO_BIN(@o{i})"))})";

    internal static void AddOnlyTenants(MySqlCommand command, IReadOnlyCollection<Guid>? only)
    {
        foreach (var (tenant, i) in (only ?? []).Select((tenant, i) => (tenant, i))) command.Parameters.AddWithValue($"@o{i}", tenant.ToString());
    }
}
