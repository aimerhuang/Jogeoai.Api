using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// <see cref="PublicRankingPublishedReader"/> 的隔离库用例：只读已发布的期、读取期间不写任何表、不加锁（另一个事务锁住这些行时照样读到），
/// 以及缓存与清缓存。每个用例自己插入一张唯一地址段的榜单（不改动库里其他榜单与期），不依赖其他用例的状态。
/// </summary>
[Collection("PublicRanking SQL")]
public sealed class PublicRankingPagesReaderSqlTests
{
    private static readonly DateOnly Latest = new(2026, 12, 14);
    private static readonly DateOnly Previous = new(2026, 12, 7);
    private static readonly DateOnly Withdrawn = new(2026, 11, 30);
    private static readonly DateOnly Ready = new(2026, 11, 23);
    private static readonly DateOnly Collecting = new(2026, 11, 16);

    [PublicRankingMySqlFact]
    public async Task ReaderSeesOnlyPublishedEditionsWritesNothingAndTakesNoLocks()
    {
        var cs = PublicRankingSqlFixture.ConnectionString();
        var (rankingId, slug) = await SeedAsync(cs);
        var reader = new PublicRankingPublishedReader(new MySqlDatabase(cs), new MemoryCache(new MemoryCacheOptions()));
        var before = await SnapshotAsync(cs, rankingId);

        var catalog = await reader.ListAsync();
        var entry = Assert.Single(catalog, c => c.Slug == slug);
        Assert.Equal(rankingId, entry.RankingId);
        Assert.Equal(new[] { Latest, Previous }, entry.Weeks.Select(w => w.WeekStart));
        Assert.Equal(PublicRankingDefinition.Platforms.Select(p => p.Slug), entry.Platforms);
        Assert.Equal("测试榜单 <页面>", entry.Name);

        var latest = await reader.GetEditionAsync(rankingId, null);
        Assert.Equal(Latest, latest!.WeekStart);
        Assert.Equal(287, latest.Result.Scopes[0].EligibleAnswers);
        Assert.Equal(Previous, (await reader.GetEditionAsync(rankingId, Previous))!.WeekStart);
        foreach (var hidden in new[] { Withdrawn, Ready, Collecting, new DateOnly(2026, 11, 9) })
            Assert.Null(await reader.GetEditionAsync(rankingId, hidden));

        // 另一个事务锁住这张榜单的全部行：普通一致性读不等锁（等锁会超过下面的 10 秒）。
        var fresh = new PublicRankingPublishedReader(new MySqlDatabase(cs), new MemoryCache(new MemoryCacheOptions()));
        await using (var locker = new MySqlConnection(cs))
        {
            await locker.OpenAsync();
            await using var transaction = await locker.BeginTransactionAsync();
            await using (var command = new MySqlCommand("""
                SELECT COUNT(*) FROM public_rankings WHERE id = UUID_TO_BIN(@id) FOR UPDATE;
                SELECT COUNT(*) FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@id) FOR UPDATE;
                """, locker, transaction))
            {
                command.Parameters.AddWithValue("@id", rankingId.ToString());
                await using var rows = await command.ExecuteReaderAsync();
                while (await rows.NextResultAsync()) { }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Contains(await fresh.ListAsync(timeout.Token), c => c.Slug == slug);
            Assert.Equal(Latest, (await fresh.GetEditionAsync(rankingId, null, timeout.Token))!.WeekStart);
            await transaction.RollbackAsync();
        }

        Assert.Equal(before, await SnapshotAsync(cs, rankingId));
    }

    [PublicRankingMySqlFact]
    public async Task CacheServesRepeatedReadsUntilInvalidatedForTheRanking()
    {
        var cs = PublicRankingSqlFixture.ConnectionString();
        var (rankingId, slug) = await SeedAsync(cs);
        var reader = new PublicRankingPublishedReader(new MySqlDatabase(cs), new MemoryCache(new MemoryCacheOptions()));
        Assert.Equal(Latest, (await reader.GetEditionAsync(rankingId, null))!.WeekStart);
        Assert.NotNull(await ReaderWeekAsync(reader, rankingId, Latest));
        Assert.Equal(2, (await reader.ListAsync()).Single(c => c.Slug == slug).Weeks.Count);

        // 下线最新一期（模拟后台操作）：清缓存之前仍是缓存里的结果，清缓存之后最新一期退回上一期，目录里也没有了它。
        await ExecAsync(cs, """
            UPDATE public_ranking_editions SET status = 'withdrawn', withdrawn_at = UTC_TIMESTAMP(6), row_version = row_version + 1
            WHERE ranking_id = UUID_TO_BIN(@id) AND week_start = @week;
            """, ("@id", rankingId.ToString()), ("@week", Latest.ToDateTime(TimeOnly.MinValue)));
        Assert.Equal(Latest, (await reader.GetEditionAsync(rankingId, null))!.WeekStart);
        Assert.NotNull(await ReaderWeekAsync(reader, rankingId, Latest));
        Assert.Equal(2, (await reader.ListAsync()).Single(c => c.Slug == slug).Weeks.Count);

        reader.Invalidate(rankingId);
        Assert.Equal(Previous, (await reader.GetEditionAsync(rankingId, null))!.WeekStart);
        Assert.Null(await reader.GetEditionAsync(rankingId, Latest));
        Assert.Equal(new[] { Previous }, (await reader.ListAsync()).Single(c => c.Slug == slug).Weeks.Select(w => w.WeekStart));

        // 全部下线后，这张榜单不在目录里。
        await ExecAsync(cs, """
            UPDATE public_ranking_editions SET status = 'withdrawn', withdrawn_at = UTC_TIMESTAMP(6), row_version = row_version + 1
            WHERE ranking_id = UUID_TO_BIN(@id) AND status = 'published';
            """, ("@id", rankingId.ToString()));
        reader.Invalidate(rankingId);
        Assert.DoesNotContain(await reader.ListAsync(), c => c.Slug == slug);
        Assert.Null(await reader.GetEditionAsync(rankingId, null));
    }

    private static Task<PublicRankingPublishedEdition?> ReaderWeekAsync(PublicRankingPublishedReader reader, Guid rankingId, DateOnly week)
        => reader.GetEditionAsync(rankingId, week);

    /// <summary>插入一张草稿状态的测试榜单（不参与采集）和 5 期：两期已发布、一期已下线、一期待发布、一期采集中。</summary>
    private static async Task<(Guid RankingId, string Slug)> SeedAsync(string cs)
    {
        var rankingId = Guid.NewGuid();
        var slug = "test-pages-" + Guid.NewGuid().ToString("N")[..10];
        await ExecAsync(cs, """
            INSERT INTO public_rankings (id, slug, name, industry, summary, site_id, platforms_json, status, row_version, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @slug, '测试榜单 <页面>', '测试', '', UUID_TO_BIN(@site),
                JSON_ARRAY('doubao_api', 'deepseek_api', 'packy_qwen', 'packy_yuanbao', 'packy_glm', 'packy_kimi'), 'draft', 1,
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", rankingId.ToString()), ("@slug", slug), ("@site", PublicRankingSqlFixture.SeedSite.ToString()));
        foreach (var (week, status) in new[]
                 {
                     (Latest, "published"), (Previous, "published"), (Withdrawn, "withdrawn"), (Ready, "ready"), (Collecting, "collecting"),
                 })
        {
            var result = status == "collecting" ? null : PublicRankingJson.Serialize(FakePublishedReader.Result(week, ["示例"], "拍照"));
            await ExecAsync(cs, """
                INSERT INTO public_ranking_editions (id, ranking_id, week_start, status, result_json, computed_at, published_at, withdrawn_at,
                    calc_version, mention_version, row_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), @week, @status, CAST(@result AS JSON),
                    IF(@result IS NULL, NULL, UTC_TIMESTAMP(6)), IF(@status IN ('published', 'withdrawn'), UTC_TIMESTAMP(6), NULL),
                    IF(@status = 'withdrawn', UTC_TIMESTAMP(6), NULL), 'public-ranking-v1', 'mention-v2', 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", Guid.NewGuid().ToString()), ("@ranking", rankingId.ToString()), ("@week", week.ToDateTime(TimeOnly.MinValue)),
                ("@status", status), ("@result", result));
        }
        return (rankingId, slug);
    }

    /// <summary>
    /// 读取前后要比较的状态：这张榜单与它各期的行数和版本、指向它们的审计行数，以及分析快照两张表的总行数
    /// （另一个并行的测试会话会在同一隔离库里写别的榜单与审计，所以榜单相关的计数只按本用例的数据统计）。
    /// </summary>
    private static async Task<string> SnapshotAsync(string cs, Guid rankingId)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT CONCAT_WS('|',
                (SELECT COUNT(*) FROM public_rankings WHERE id = UUID_TO_BIN(@id)),
                (SELECT CONCAT(row_version, '@', updated_at) FROM public_rankings WHERE id = UUID_TO_BIN(@id)),
                (SELECT COUNT(*) FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@id)),
                (SELECT GROUP_CONCAT(CONCAT(week_start, ':', status, ':', row_version, '@', updated_at) ORDER BY week_start)
                   FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@id)),
                (SELECT COUNT(*) FROM admin_audit_events WHERE target_type = 'public_ranking' AND (target_id = @target
                   OR target_id IN (SELECT BIN_TO_UUID(id) FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@id)))),
                (SELECT COUNT(*) FROM analytics_snapshots),
                (SELECT COUNT(*) FROM analytics_snapshot_projections));
            """, connection);
        command.Parameters.AddWithValue("@id", rankingId.ToString());
        command.Parameters.AddWithValue("@target", rankingId.ToString("D"));
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)!;
    }

    private static async Task ExecAsync(string cs, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
}
