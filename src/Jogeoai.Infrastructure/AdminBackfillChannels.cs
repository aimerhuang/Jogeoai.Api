using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The per-brand channel calls and their results shared by the two admin backfills: the per-model「补采今日」
/// (<see cref="ModelBackfillTodayService"/>) and the global backfill (<see cref="GlobalBackfillTodayService"/>). Both call the
/// brand-side cores (<see cref="IPromptMonitoringService.ModelBackfillAsync"/>, <see cref="AppMonitoringPlan.InsertBackfillSlotAsync"/>)
/// and turn their results into <see cref="ModelBackfillChannelResult"/>; a failure stops that channel of that brand only.
/// </summary>
internal static class AdminBackfillChannels
{
    internal const string FailedCode = "BACKFILL_FAILED";
    internal const string CreditInsufficientCode = "CREDIT_INSUFFICIENT";

    internal static ModelBackfillChannelResult Failed()
        => Skipped(FailedCode, "处理该品牌时发生内部错误，未能确认补采结果，请稍后用同一幂等键重试（重试不会重复补采）。");

    internal static ModelBackfillChannelResult Skipped(string code, string message) => new(ModelBackfillChannelStatus.Skipped, code, message, 0, 0m, false);

    internal static ModelBackfillChannelResult NotApplicable(string? code, string message)
        => new(ModelBackfillChannelStatus.NotApplicable, code, message, 0, 0m, false);

    /// <summary>The API part of one brand; engine null = every model (global). Business refusals become Skipped, never an exception.</summary>
    internal static async Task<ModelBackfillChannelResult> ApiAsync(IPromptMonitoringService monitoring, Guid tenantId, Guid siteId, string? engine,
        string runKey, ILogger? logger, string label, CancellationToken ct)
    {
        try
        {
            return await monitoring.ModelBackfillAsync(tenantId, siteId, engine, runKey, ct)
                ?? NotApplicable(null, "品牌没有可监控的 API 目标。");
        }
        // Archived between the listing and now (404) or any other business refusal: this brand only.
        catch (CollectorStoreException exception) { return Skipped(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "{Label} 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 渠道 {Channel} 处理失败", label, engine ?? "*",
                tenantId, siteId, "api");
            return Failed();
        }
    }

    /// <summary>
    /// The App part of one brand (the balance must cover the batch of new pairs: requireFullCredits). engine null = every platform
    /// (global). A replay of the same key returns the slot queued then.
    /// </summary>
    internal static async Task<ModelBackfillChannelResult> AppAsync(MySqlDatabase database, Guid tenantId, Guid siteId, string? engine,
        string keyDigest, DateTimeOffset? appNowUtc, ILogger? logger, string label, CancellationToken ct)
    {
        CollectionBackfillAppResult? result;
        try
        {
            result = await AppMonitoringPlan.InsertBackfillSlotAsync(database, tenantId, siteId, true, keyDigest, ct, appNowUtc,
                onlyEngine: engine, requireFullCredits: true);
        }
        catch (CollectorStoreException exception) { return Skipped(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "{Label} 模型 {Engine} 租户 {TenantId} 品牌 {SiteId} 渠道 {Channel} 处理失败", label, engine ?? "*",
                tenantId, siteId, "app");
            return Failed();
        }
        if (result is null)
            return NotApplicable(null, engine is null ? "品牌没有可采集的 App 目标。" : "品牌没有该模型可采集的 App 目标。");
        var mapped = result.Status switch
        {
            CollectionBackfillAppStatus.Queued => new ModelBackfillChannelResult(ModelBackfillChannelStatus.Queued, null,
                result.Replayed ? $"同一次补采已排入 App 补采：{result.PairCount} 个组合，不重复补采。" : result.Message,
                result.PairCount, result.EstimatedCredits, result.Replayed),
            // The model's platform has no entry: that is the reason, not "nothing missing" (a paused platform is queued since 12-17).
            CollectionBackfillAppStatus.NothingToBackfill when engine is not null
                    && result.SkippedPlatforms.FirstOrDefault(skip => skip.Engine == engine) is { } platform
                => Skipped(platform.ReasonCode, "该模型的 App 平台当前没有可用入口，未补采。"),
            CollectionBackfillAppStatus.NothingToBackfill => new ModelBackfillChannelResult(ModelBackfillChannelStatus.NothingToBackfill,
                result.ReasonCode, result.Message, 0, 0m, false),
            _ => new ModelBackfillChannelResult(ModelBackfillChannelStatus.Skipped, result.ReasonCode, result.Message, result.PairCount,
                result.EstimatedCredits, result.Replayed),
        };
        return mapped with { RequeuedCount = result.RequeuedCount, LeasedCount = result.LeasedCount, PausedPlatforms = result.PausedPlatforms };
    }

    /// <summary>The totals of the per-brand results; channels that do not apply are not counted.</summary>
    internal sealed record Totals(int ApiStarted, int AppQueued, int AppRequeued, int Leased, int CreditInsufficient, int Skipped, int Replayed)
    {
        /// <summary>Something was started, queued or requeued by this call (the audit condition).</summary>
        internal bool Dispatched => ApiStarted + AppQueued + AppRequeued > 0;
    }

    internal static Totals Count(IReadOnlyCollection<ModelBackfillTodayItem> items)
    {
        var results = items.SelectMany(item => new[] { item.Api, item.App }).Where(result => result.Status != ModelBackfillChannelStatus.NotApplicable).ToArray();
        return new Totals(
            items.Count(item => item.Api.Status == ModelBackfillChannelStatus.Started && !item.Api.Replayed),
            // A new backfill slot: a queued App result with new pairs (a result that only requeued has none).
            items.Count(item => item.App.Status == ModelBackfillChannelStatus.Queued && !item.App.Replayed && item.App.PairCount > 0),
            items.Sum(item => item.App.RequeuedCount),
            results.Sum(result => result.LeasedCount),
            results.Count(result => !result.Replayed && result.ReasonCode == CreditInsufficientCode),
            results.Count(result => !result.Replayed && result.ReasonCode != CreditInsufficientCode
                && result.Status is ModelBackfillChannelStatus.Skipped or ModelBackfillChannelStatus.NothingToBackfill),
            results.Count(result => result.Replayed));
    }
}
