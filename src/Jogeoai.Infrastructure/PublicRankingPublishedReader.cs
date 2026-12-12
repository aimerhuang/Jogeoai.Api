using System.Collections.Concurrent;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 公开榜单页面的只读数据源（design.md 6.2）。每次读取是一条普通 <c>SELECT</c>（自动提交下的一致性读，不加锁），
/// 只读 <c>public_rankings</c> 与 <c>public_ranking_editions</c> 里 <c>status = 'published'</c> 的行；不写库，不读采集表和客户数据。
/// <para>
/// 缓存：榜单目录（各榜单与已发布各期的周）一条，每张榜单每个已读过的期一条（键的数量以已发布期数为上限：
/// 控制器先用目录判断地址是否存在，未知的地址段与期号不会到这里）。每条最多 60 秒；
/// <see cref="Invalidate"/> 立即清掉某张榜单的各期与目录。表不存在（1146）时视同没有已发布的期。
/// </para>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="cache">进程内缓存。</param>
/// <param name="logger">日志；可为空。</param>
public sealed class PublicRankingPublishedReader(MySqlDatabase database, IMemoryCache cache, ILogger<PublicRankingPublishedReader>? logger = null)
    : IPublicRankingPublishedReader
{
    /// <summary>缓存时长上限（源 PRD 8.4：不超过 60 秒）。</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

    private readonly object owner = new();
    private readonly object gate = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> rankingTokens = new();
    private CancellationTokenSource catalogToken = new();

    private sealed record CatalogKey(object Owner);

    private sealed record EditionKey(object Owner, Guid RankingId, DateOnly? WeekStart);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PublicRankingCatalogEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        var key = new CatalogKey(owner);
        if (cache.TryGetValue(key, out IReadOnlyList<PublicRankingCatalogEntry>? cached) && cached is not null) return cached;
        // 先取令牌再读库：读库期间发生的清缓存会让这次写入的缓存立即失效，不会留下旧数据。
        CancellationToken token;
        lock (gate) token = catalogToken.Token;
        var catalog = await ReadCatalogAsync(cancellationToken);
        Store(key, catalog, token);
        return catalog;
    }

    /// <inheritdoc />
    public async Task<PublicRankingPublishedEdition?> GetEditionAsync(Guid rankingId, DateOnly? weekStart,
        CancellationToken cancellationToken = default)
    {
        var key = new EditionKey(owner, rankingId, weekStart);
        if (cache.TryGetValue(key, out PublicRankingPublishedEdition? cached)) return cached;
        var token = rankingTokens.GetOrAdd(rankingId, _ => new CancellationTokenSource()).Token;
        var edition = await ReadEditionAsync(rankingId, weekStart, cancellationToken);
        Store(key, edition, token);
        return edition;
    }

    /// <inheritdoc />
    public void Invalidate(Guid rankingId)
    {
        CancellationTokenSource previous;
        lock (gate)
        {
            previous = catalogToken;
            catalogToken = new CancellationTokenSource();
        }
        previous.Cancel();
        if (rankingTokens.TryRemove(rankingId, out var ranking)) ranking.Cancel();
    }

    private void Store<T>(object key, T value, CancellationToken token)
    {
        using var entry = cache.CreateEntry(key);
        entry.Value = value;
        entry.AbsoluteExpirationRelativeToNow = CacheDuration;
        // 共用的 IMemoryCache 若设了 SizeLimit，未声明大小的条目会被拒绝；这里每条记 1。
        entry.Size = 1;
        entry.AddExpirationToken(new CancellationChangeToken(token));
    }

    private async Task<IReadOnlyList<PublicRankingCatalogEntry>> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var rows = await QueryAsync(connection, null, """
                SELECT BIN_TO_UUID(r.id), r.slug, r.name, r.industry, r.summary, r.platforms_json, e.week_start, e.published_at
                FROM public_rankings r
                JOIN public_ranking_editions e ON e.ranking_id = r.id AND e.status = 'published'
                ORDER BY r.slug, e.week_start DESC;
                """, r => (Id: Guid.Parse(r.GetString(0)), Slug: r.GetString(1), Name: r.GetString(2), Industry: r.GetString(3),
                    Summary: r.GetString(4), Providers: r.GetString(5), Week: DateOnly.FromDateTime(r.GetDateTime(6)),
                    PublishedAt: Utc(r.GetDateTime(7))), cancellationToken);
            return rows.GroupBy(row => row.Id).Select(group =>
            {
                var first = group.First();
                var providers = JsonSerializer.Deserialize<string[]>(first.Providers) ?? [];
                var platforms = PublicRankingDefinition.Platforms.Where(p => providers.Contains(p.Provider, StringComparer.Ordinal))
                    .Select(p => p.Slug).ToArray();
                return new PublicRankingCatalogEntry(first.Id, first.Slug, first.Name, first.Industry, first.Summary, platforms,
                    group.Select(row => new PublicRankingPublishedWeek(row.Week, row.PublishedAt)).ToArray());
            }).ToArray();
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            logger?.LogWarning("公开榜单的数据表尚未创建（迁移 076 未执行），公开页面视同没有已发布的期。");
            return [];
        }
    }

    private async Task<PublicRankingPublishedEdition?> ReadEditionAsync(Guid rankingId, DateOnly? weekStart, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var rows = await QueryAsync(connection, null, $"""
                SELECT BIN_TO_UUID(id), week_start, published_at, result_json
                FROM public_ranking_editions
                WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'published'{(weekStart is null ? "" : " AND week_start = @week")}
                ORDER BY week_start DESC
                LIMIT 1;
                """, r => new PublicRankingPublishedEdition(Guid.Parse(r.GetString(0)), DateOnly.FromDateTime(r.GetDateTime(1)),
                    Utc(r.GetDateTime(2)), PublicRankingJson.ReadResult(r.GetString(3))), cancellationToken,
                ("@ranking", rankingId.ToString()), ("@week", weekStart is { } week ? Date(week) : null));
            return rows.FirstOrDefault();
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            logger?.LogWarning("公开榜单的数据表尚未创建（迁移 076 未执行），公开页面视同没有已发布的期。");
            return null;
        }
    }
}
