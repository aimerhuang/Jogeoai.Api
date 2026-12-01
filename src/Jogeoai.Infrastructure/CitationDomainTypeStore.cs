using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>读取全局引用域名字典，分别缓存 034 粗类和带细分类别的完整规则。</summary>
public sealed class CitationDomainTypeStore(MySqlDatabase database, TimeProvider? time = null) : ICitationDomainTypeStore
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile CacheEntry? coarse;
    private volatile CacheEntry? detailed;
    private sealed record CacheEntry(CitationDomainTypeIndex Index, DateTimeOffset LoadedAt);

    /// <inheritdoc />
    public Task<CitationDomainTypeIndex> LoadAsync(CancellationToken cancellationToken = default)
        => LoadAsync(false, false, cancellationToken);

    /// <inheritdoc />
    public Task<CitationDomainTypeIndex> LoadWebsiteCategoriesAsync(bool forceRefresh, CancellationToken cancellationToken = default)
        => LoadAsync(true, forceRefresh, cancellationToken);

    private async Task<CitationDomainTypeIndex> LoadAsync(bool websiteCategories, bool forceRefresh, CancellationToken cancellationToken)
    {
        CacheEntry? Current() => websiteCategories ? detailed : coarse;
        bool Fresh(CacheEntry? entry) => entry is not null && clock.GetUtcNow() - entry.LoadedAt < CacheDuration;
        var initial = Current();
        if (!forceRefresh && Fresh(initial)) return initial!.Index;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = Current();
            if ((!forceRefresh || current != initial) && Fresh(current)) return current!.Index;
            var index = await ReadAsync(websiteCategories, cancellationToken);
            var entry = new CacheEntry(index, clock.GetUtcNow());
            if (websiteCategories) detailed = entry;
            else coarse = entry;
            return index;
        }
        catch (MySqlException error) when (websiteCategories && error.Number is 1054 or 1146)
        {
            throw new CollectorStoreException("CITATION_PROJECTION_SCHEMA_NOT_MIGRATED", "引用域名分类字典尚未部署，请联系管理员。", 503);
        }
        finally { gate.Release(); }
    }

    private async Task<CitationDomainTypeIndex> ReadAsync(bool websiteCategories, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var categoryColumn = websiteCategories ? ", website_category" : "";
        await using var command = new MySqlCommand($"SELECT domain, include_subdomains, site_type, platform_key, platform_name, publish_url{categoryColumn} FROM citation_domain_types", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rules = new List<CitationDomainTypeRule>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (CitationDomainTypeRule.ParseSiteType(reader.GetString(2)) is not { } siteType) continue;
            CitationWebsiteCategory? category = null;
            if (websiteCategories && !reader.IsDBNull(6))
            {
                if (!AppContractNames.TryParse<CitationWebsiteCategory>(reader.GetString(6), out var parsed)
                    || parsed == CitationWebsiteCategory.Unclassified)
                    throw new CollectorStoreException("ANALYSIS_VERSION_NOT_READY", "当前部署不支持字典中的网站类别。", 503);
                category = parsed;
            }
            rules.Add(new(reader.GetString(0), reader.GetBoolean(1), siteType,
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), category));
        }
        return new(rules);
    }
}
