using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 信源（一条有效发布链接）的共享读取：有效链接清单与不限统计区间的引用观测。自有域名统计与信源清单共用，
/// 引用口径与 <see cref="ArticleCitationObservationsSql"/> / <see cref="LoadArticleCitationSummariesAsync"/> 相同，只是不加区间。
/// </summary>
public sealed partial class ContentStore
{
    private const int LinkIdChunk = 500;

    /// <summary>有效信源：未停用的发布链接，且所属文章未归档。</summary>
    /// <param name="LinkId">发布链接标识。</param>
    /// <param name="ArticleId">所属文章标识。</param>
    /// <param name="UrlNormalized">规范化 URL（去片段、跟踪参数与一个前导 www.）。</param>
    /// <param name="OwnershipMatch">链接是否命中品牌自有域名（ownership_match）；未知时为空。</param>
    internal sealed record ActiveSourceLink(Guid LinkId, Guid ArticleId, string UrlNormalized, bool? OwnershipMatch);

    /// <summary>
    /// 一条有效发布链接（别名 p，所属文章别名 a）在全部历史里被引用的观测（FROM…WHERE 片段，不含区间）：链接 → 引用事实 →
    /// 已发布分析版本中的回答，链接发布（未填写取登记时间）后、停用前，且在文章追踪范围内（<see cref="CitationMonitorScopeSql"/>）。
    /// 绑定 @tenant、@site，按 <paramref name="collectionScope"/> 另需 @citation_scope。
    /// </summary>
    internal static string SourceCitationObservationsSql(string? collectionScope) => $"""
        FROM content_publication_links p
        JOIN content_articles a ON a.tenant_id=p.tenant_id AND a.site_id=p.site_id AND a.id=p.article_id
        JOIN content_references r ON r.tenant_id=p.tenant_id AND r.id=p.reference_id
        JOIN citation_events ce ON ce.url_hash=r.url_hash
        JOIN visibility_checks vc ON vc.tenant_id=p.tenant_id AND vc.site_id=p.site_id AND vc.id=ce.check_id
        JOIN analysis_releases ar ON ar.tenant_id=p.tenant_id AND ar.site_id=p.site_id
            AND ar.id=ce.release_id AND ar.status='published'
        LEFT JOIN content_monitor_scopes ms ON ms.tenant_id=a.tenant_id AND ms.site_id=a.site_id AND ms.article_id=a.id
        WHERE p.tenant_id=UUID_TO_BIN(@tenant) AND p.site_id=UUID_TO_BIN(@site)
          AND p.status='active' AND a.status='active'
          AND vc.captured_at IS NOT NULL
          AND COALESCE(p.published_at,p.created_at)<=vc.captured_at
          AND (p.status='active' OR p.disabled_at IS NULL OR vc.captured_at<p.disabled_at)
          {CitationCollectionCondition(collectionScope)}
          AND {CitationMonitorScopeSql}
        """;

    /// <summary>读取本品牌全部有效信源（未停用的发布链接，所属文章未归档），按链接登记时间与标识排序。</summary>
    internal static async Task<IReadOnlyList<ActiveSourceLink>> LoadActiveSourceLinksAsync(MySqlConnection connection, Guid tenantId,
        Guid siteId, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, null, """
            SELECT BIN_TO_UUID(p.id),BIN_TO_UUID(p.article_id),r.url_normalized,p.ownership_match
            FROM content_publication_links p
            JOIN content_articles a ON a.tenant_id=p.tenant_id AND a.site_id=p.site_id AND a.id=p.article_id
            JOIN content_references r ON r.tenant_id=p.tenant_id AND r.id=p.reference_id
            WHERE p.tenant_id=UUID_TO_BIN(@tenant) AND p.site_id=UUID_TO_BIN(@site)
              AND p.status='active' AND a.status='active'
            ORDER BY p.created_at,p.id;
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        return rows.Select(row => new ActiveSourceLink(Guid.Parse(row[0]), Guid.Parse(row[1]), row[2],
            string.IsNullOrEmpty(row[3]) ? null : ParseBool(row[3]))).ToArray();
    }

    /// <summary>
    /// 读取有效信源在全部历史里的引用观测（不限统计区间），每个（链接, 回答）只返回一条；聚合用
    /// <see cref="SourceManagementRules.Aggregate"/>（按回答去重，与文章 citationSummary 的 citationCount 一致）。
    /// </summary>
    /// <param name="connection">已打开的连接。</param>
    /// <param name="tenantId">租户。</param>
    /// <param name="siteId">品牌。</param>
    /// <param name="linkIds">只读这些链接；null 表示本品牌全部有效信源。空集合直接返回空。</param>
    /// <param name="collectionScope">采集渠道口径（all / app / api / web）；null 沿用文章列表的旧口径（不按回答状态筛选）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    internal static async Task<IReadOnlyList<LinkCitationObservation>> LoadSourceCitationObservationsAsync(MySqlConnection connection,
        Guid tenantId, Guid siteId, IReadOnlyCollection<Guid>? linkIds, string? collectionScope, CancellationToken cancellationToken)
    {
        if (linkIds is { Count: 0 }) return [];
        Guid[]?[] chunks = linkIds is null ? [null] : [.. linkIds.Distinct().Chunk(LinkIdChunk)];
        var result = new List<LinkCitationObservation>();
        foreach (var chunk in chunks)
        {
            var parameters = new List<(string Name, object? Value)>
            {
                ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@citation_scope", collectionScope)
            };
            var linkFilter = "";
            if (chunk is not null)
            {
                linkFilter = $" AND p.id IN ({string.Join(',', chunk.Select((_, index) => $"UUID_TO_BIN(@link{index})"))})";
                parameters.AddRange(chunk.Select((id, index) => ($"@link{index}", (object?)id.ToString())));
            }
            // DISTINCT: one check may cite the same URL in several published releases or positions.
            var rows = await RowsAsync(connection, null, $"""
                SELECT DISTINCT BIN_TO_UUID(p.id),BIN_TO_UUID(vc.id),vc.engine,DATE_FORMAT(vc.captured_at,'%Y-%m-%d %H:%i:%s.%f')
                {SourceCitationObservationsSql(collectionScope)}{linkFilter};
                """, cancellationToken, [.. parameters]);
            result.AddRange(rows.Select(row => new LinkCitationObservation(Guid.Parse(row[0]), Guid.Parse(row[1]), row[2],
                ParseDate(row[3]))));
        }
        return result;
    }

    /// <summary>信源清单一次最多读取的有效信源条数；超过时返回 422 SOURCE_LIST_TOO_LARGE（清单在内存中筛选、排序与分页）。</summary>
    internal const int SourceListMaxLinks = 10_000;

    /// <summary>品牌的自有域名（主域名在前，附加域名按配置顺序去重）。</summary>
    internal static List<(string Domain, OwnedDomainKind Kind)> OwnedDomainEntries(BrandView brand)
    {
        var domains = new List<(string Domain, OwnedDomainKind Kind)>();
        if (brand.PrimaryDomain is { } primary) domains.Add((primary, OwnedDomainKind.Primary));
        foreach (var additional in brand.AdditionalDomains ?? [])
            if (domains.All(existing => existing.Domain != additional)) domains.Add((additional, OwnedDomainKind.Additional));
        return domains;
    }

    /// <inheritdoc />
    public async Task<SourceListPage> ListSourcesAsync(Guid tenantId, Guid siteId, SourceListFilter filter, bool canEdit,
        CancellationToken cancellationToken = default)
    {
        filter = SourceListRules.Normalize(filter);
        await using var connection = database.CreateConnection(); await connection.OpenAsync(cancellationToken);
        await AssertSiteAsync(connection, tenantId, siteId, cancellationToken);
        var zone = (await LoadCitationWindowAsync(connection, tenantId, siteId, 1, cancellationToken)).Zone;
        var brand = await management.GetBrandAsync(tenantId, siteId, cancellationToken);
        List<(string Domain, OwnedDomainKind Kind)> domains = brand is null ? [] : OwnedDomainEntries(brand);
        (string Name, object? Value)[] site = [("@tenant", tenantId.ToString()), ("@site", siteId.ToString())];

        var total = await RowAsync(connection, null, """
            SELECT COUNT(*) FROM content_publication_links p
            JOIN content_articles a ON a.tenant_id=p.tenant_id AND a.site_id=p.site_id AND a.id=p.article_id
            WHERE p.tenant_id=UUID_TO_BIN(@tenant) AND p.site_id=UUID_TO_BIN(@site) AND p.status='active' AND a.status='active';
            """, cancellationToken, site);
        if (long.Parse(total![0], CultureInfo.InvariantCulture) > SourceListMaxLinks)
            throw new CollectorStoreException("SOURCE_LIST_TOO_LARGE", $"有效信源超过 {SourceListMaxLinks} 条，暂不支持在线列出。", 422);

        var links = await RowsAsync(connection, null, """
            SELECT BIN_TO_UUID(p.id),BIN_TO_UUID(p.article_id),r.url_original,r.url_normalized,r.url_hash,a.title,a.source_kind,
                   COALESCE(p.ownership_match,0),COALESCE(DATE_FORMAT(p.published_at,'%Y-%m-%d %H:%i:%s.%f'),''),a.monitor_status,
                   DATE_FORMAT(p.created_at,'%Y-%m-%d %H:%i:%s.%f')
            FROM content_publication_links p
            JOIN content_articles a ON a.tenant_id=p.tenant_id AND a.site_id=p.site_id AND a.id=p.article_id
            JOIN content_references r ON r.tenant_id=p.tenant_id AND r.id=p.reference_id
            WHERE p.tenant_id=UUID_TO_BIN(@tenant) AND p.site_id=UUID_TO_BIN(@site) AND p.status='active' AND a.status='active';
            """, cancellationToken, site);
        // One row per (link, engine): a check has exactly one engine, so summing per-engine distinct checks gives the per-link count.
        var stats = await RowsAsync(connection, null, $"""
            SELECT BIN_TO_UUID(p.id),vc.engine,COUNT(DISTINCT vc.id),
                   DATE_FORMAT(MIN(vc.captured_at),'%Y-%m-%d %H:%i:%s.%f'),DATE_FORMAT(MAX(vc.captured_at),'%Y-%m-%d %H:%i:%s.%f')
            {SourceCitationObservationsSql(filter.CollectionScope)}
            GROUP BY p.id,vc.engine;
            """, cancellationToken, [.. site, ("@citation_scope", filter.CollectionScope)]);
        var byLink = stats.ToLookup(row => Guid.Parse(row[0]), row => new SourceEngineStats(row[1],
            long.Parse(row[2], CultureInfo.InvariantCulture), ParseDate(row[3]), ParseDate(row[4])));

        var rows = links.Select(row =>
        {
            var linkId = Guid.Parse(row[0]);
            var owned = ParseBool(row[7]);
            var matched = owned
                ? SourceManagementRules.MatchOwnedDomain(CitationDomainRules.HostFromUrl(row[3], alreadyNormalized: true), domains,
                    brand?.IncludeSubdomains ?? false, alreadyCanonical: true)
                : null;
            var monitor = row[9] switch { "active" => ArticleMonitorStatus.Active, "paused" => ArticleMonitorStatus.Paused, _ => ArticleMonitorStatus.Inactive };
            return new SourceListRow(linkId, Guid.Parse(row[1]), row[2], row[3], row[4], row[5], ParseSourceKind(row[6]), owned, matched,
                string.IsNullOrEmpty(row[8]) ? null : ParseDate(row[8]), monitor, ParseDate(row[10]), byLink[linkId].ToArray());
        }).ToArray();
        return SourceListRules.BuildPage(rows, filter, zone, DateTimeOffset.UtcNow, canEdit);
    }
}
