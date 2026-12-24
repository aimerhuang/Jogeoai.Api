using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>按品牌并行（并发度 3）汇总分析指标、提问、分组、竞品、文章与启用目标。</summary>
public sealed class TeamSummaryQuery(IManagementStore management, IAnalyticsQueryStore analytics,
    IContentStore content, IArticleMonitoringQuery monitoring) : ITeamSummaryQuery
{
    private const int MaxParallelBrands = 3;
    private const int CitedWindowDays = 30;

    /// <inheritdoc />
    public async Task<TeamSummaryView> SummaryAsync(Guid tenantId, Guid userId, TeamSummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        var active = new List<BrandView>();
        string? cursor = null;
        do
        {
            var page = await management.ListBrandsAsync(tenantId, cursor, 100, cancellationToken);
            active.AddRange(page.Items.Where(b => b.Status == "active"));
            cursor = page.NextCursor;
        } while (cursor is not null);
        var brands = active.DistinctBy(b => b.SiteId).OrderBy(b => b.CreatedAt).ThenBy(b => b.SiteId).ToList();
        if (request.SiteId is not null)
        {
            brands = brands.Where(b => b.SiteId == request.SiteId.Value).ToList();
            if (brands.Count == 0) throw new CollectorStoreException("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        }
        var engine = Normalize(request.Engine);
        var (zoneId, zone) = ResolveZone(request.TimeZone, brands);
        var range = TeamSummaryProjector.Range(request.From, request.To, zoneId, zone, DateTimeOffset.UtcNow);
        // 与品牌概览使用同一母集：全部平台的全部回答。
        var filter = new AnalyticsFilterRequest(range.From, range.To, zoneId, Engines: engine is null ? null : [engine],
            CollectionScope: AnalyticsCollectionScope.All);
        using var gate = new SemaphoreSlim(MaxParallelBrands);
        var rows = await Task.WhenAll(brands.Select(brand => RowAsync(tenantId, brand, filter, range.To, gate, cancellationToken)));
        return TeamSummaryProjector.View(range, rows);
    }

    private async Task<TeamBrandRow> RowAsync(Guid tenantId, BrandView brand, AnalyticsFilterRequest filter,
        DateTimeOffset to, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            BrandPeriodMetrics? metrics = null;
            string? reason = null;
            try { metrics = await analytics.BrandPeriodMetricsAsync(tenantId, brand.SiteId, filter, cancellationToken); }
            catch (CollectorStoreException exception) { reason = exception.Code; }
            catch (Exception exception) when (exception is not OperationCanceledException) { reason = "ANALYTICS_UNAVAILABLE"; }
            var prompts = await management.SummarizePromptsAsync(tenantId, brand.SiteId, cancellationToken);
            var groups = await management.CountPromptGroupsAsync(tenantId, brand.SiteId, cancellationToken);
            var competitors = (await management.ListCompetitorsAsync(tenantId, brand.SiteId, null, 100, cancellationToken)).Items
                .Count(c => c.Status == "active");
            var articles = await content.ListArticlesAsync(tenantId, brand.SiteId, new ArticleListFilter(Limit: 1), cancellationToken);
            long? cited = null;
            try
            {
                cited = (await monitoring.SummaryAsync(tenantId, brand.SiteId, null, to.AddDays(-CitedWindowDays), to, null,
                    cancellationToken, collectionScope: filter.CollectionScope)).CitedArticleCount;
            }
            catch (CollectorStoreException) { /* 引用汇总依赖分析快照；不可用时保持为空。 */ }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { /* 引用汇总的 SQL / 连接故障同样只影响本品牌的被引用计数，不能让整个团队汇总 500。 */ }
            // 每个平台只列一次：国外平台可能有多个站点目标；按渠道区分的旧国内目标不再采集，不算启用。
            var targets = TeamBrandTarget.Of((await management.GetSiteTargetsAsync(tenantId, brand.SiteId, cancellationToken)).Items
                .Where(t => t.Enabled && !MonitoringProviders.IsLegacyDomestic(t.Provider)).Select(t => t.Engine));
            return TeamSummaryProjector.Row(brand, metrics, reason, prompts.EnabledCount, groups, competitors,
                TeamSummaryProjector.Articles(articles, cited), targets);
        }
        finally { gate.Release(); }
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    /// <summary>请求时区必须是有效 IANA；否则取最早创建的启用品牌时区，无品牌或无法解析时为 Asia/Shanghai。</summary>
    private static (string Id, TimeZoneInfo Zone) ResolveZone(string? requested, IReadOnlyList<BrandView> brands)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return (requested.Trim(), CollectionScheduleCalendar.ParseTimeZone(requested.Trim()));
        var candidate = brands.Count == 0 || string.IsNullOrWhiteSpace(brands[0].TimeZone)
            ? TeamSummaryProjector.DefaultTimeZone : brands[0].TimeZone;
        try { return (candidate, TimeZoneInfo.FindSystemTimeZoneById(candidate)); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        { return (TeamSummaryProjector.DefaultTimeZone, TimeZoneInfo.FindSystemTimeZoneById(TeamSummaryProjector.DefaultTimeZone)); }
    }
}
