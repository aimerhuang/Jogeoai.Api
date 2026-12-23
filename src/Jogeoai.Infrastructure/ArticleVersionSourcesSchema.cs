using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>迁移 092 的存在性探测：未迁移的库上照常生成与保存文章，只是不保存来源列表，读取版本时来源为空。</summary>
internal static class ArticleVersionSourcesSchema
{
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(60);
    private static volatile bool migrated;
    private static long checkedAtTicks;

    // Positive results are cached for the process lifetime (092 is additive and is not rolled back while the
    // application runs); a negative result is re-checked after a minute so an applied migration is picked up.
    internal static async Task<bool> ExistsAsync(MySqlConnection connection, CancellationToken ct)
    {
        if (migrated) return true;
        var last = Interlocked.Read(ref checkedAtTicks);
        if (last != 0 && DateTime.UtcNow.Ticks - last < NegativeCacheTtl.Ticks) return false;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
              AND table_name = 'content_article_versions' AND column_name = 'sources_json';
            """, connection);
        var exists = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (exists) migrated = true;
        else Interlocked.Exchange(ref checkedAtTicks, DateTime.UtcNow.Ticks);
        return exists;
    }

    /// <summary>测试用：清除探测缓存。</summary>
    internal static void Reset()
    {
        migrated = false;
        Interlocked.Exchange(ref checkedAtTicks, 0);
    }
}
