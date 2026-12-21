using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>信源管理「自有域名」的读取：品牌配置里的主域名与附加域名、089 备注、被引统计与分析重算状态。写入见 ManagementStore.OwnedDomains。</summary>
public sealed partial class ContentStore
{
    /// <inheritdoc />
    public async Task<OwnedDomainListView> ListOwnedDomainsAsync(Guid tenantId, Guid siteId, string? collectionScope = null,
        CancellationToken cancellationToken = default)
    {
        var scope = AnalyticsCollectionScope.Normalize(collectionScope);
        await using var connection = database.CreateConnection(); await connection.OpenAsync(cancellationToken);
        await AssertSiteAsync(connection, tenantId, siteId, cancellationToken);
        var brand = await management.GetBrandAsync(tenantId, siteId, cancellationToken)
            ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "工作区不存在。", 404);

        var domains = OwnedDomainEntries(brand);

        var notes = await LoadOwnedDomainNotesAsync(connection, tenantId, siteId, cancellationToken);
        var analysisPending = await AnalysisPendingAsync(connection, tenantId, siteId, cancellationToken);

        // Only links currently marked as owned are counted; each one belongs to its longest-matching owned domain.
        var domainOfLink = new Dictionary<Guid, string>();
        foreach (var link in await LoadActiveSourceLinksAsync(connection, tenantId, siteId, cancellationToken))
        {
            if (link.OwnershipMatch != true) continue;
            var host = CitationDomainRules.HostFromUrl(link.UrlNormalized, alreadyNormalized: true);
            if (SourceManagementRules.MatchOwnedDomain(host, domains, brand.IncludeSubdomains, alreadyCanonical: true) is { } domain)
                domainOfLink[link.LinkId] = domain;
        }
        var observations = await LoadSourceCitationObservationsAsync(connection, tenantId, siteId, domainOfLink.Keys, scope,
            cancellationToken);
        var byDomain = observations.ToLookup(observation => domainOfLink[observation.LinkId], StringComparer.Ordinal);

        var items = domains.Select(item =>
        {
            var domainObservations = byDomain[item.Domain].ToArray();
            var stats = SourceManagementRules.Aggregate(domainObservations);
            return new OwnedDomainView(item.Domain, item.Kind, notes.GetValueOrDefault(item.Domain),
                domainObservations.Select(observation => observation.LinkId).Distinct().LongCount(), stats.CitationCount,
                stats.FirstCitedAt, stats.LastCitedAt);
        }).ToArray();
        var summary = new OwnedDomainSummary(items.Length, items.Sum(item => item.CitedSourceCount),
            SourceManagementRules.Aggregate(observations).CitationCount);
        return new OwnedDomainListView(items, summary, brand.IncludeSubdomains, brand.SubjectConfigVersion, analysisPending);
    }

    /// <summary>读取本品牌的自有域名备注；089 未执行时返回空。</summary>
    private static async Task<IReadOnlyDictionary<string, string>> LoadOwnedDomainNotesAsync(MySqlConnection connection, Guid tenantId,
        Guid siteId, CancellationToken cancellationToken)
    {
        if (!await OwnedDomainNoteSchema.IsMigratedAsync(connection, null, cancellationToken)) return new Dictionary<string, string>();
        try
        {
            var rows = await RowsAsync(connection, null,
                "SELECT domain,note FROM site_owned_domain_notes WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site);",
                cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
            return rows.ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
        }
        catch (MySqlException exception) when (OwnedDomainNoteSchema.IsMissingTable(exception))
        {
            OwnedDomainNoteSchema.Forget(connection);
            return new Dictionary<string, string>();
        }
    }

    /// <summary>
    /// 品牌配置版本与已发布分析版本所用的配置版本不同（与 AnalysisStore.FindSitesNeedingRebuildAsync 的判定相同）时为 true；
    /// 还没有已发布分析版本时为 false。
    /// </summary>
    private static async Task<bool> AnalysisPendingAsync(MySqlConnection connection, Guid tenantId, Guid siteId,
        CancellationToken cancellationToken)
    {
        var row = await RowAsync(connection, null, """
            SELECT b.subject_config_version<>r.subject_config_version
            FROM site_brand_settings b
            JOIN site_analysis_state s ON s.tenant_id=b.tenant_id AND s.site_id=b.site_id
            JOIN analysis_releases r ON r.site_id=s.site_id AND r.id=s.published_release_id
            WHERE b.tenant_id=UUID_TO_BIN(@tenant) AND b.site_id=UUID_TO_BIN(@site);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        return row is not null && ParseBool(row[0]);
    }
}
