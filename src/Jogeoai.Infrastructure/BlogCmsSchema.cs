using System.Collections.Concurrent;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>官网文章模式探测。仅缓存已完成的迁移，同一进程可在部署迁移后继续服务。</summary>
internal static class BlogCmsSchema
{
    private static readonly ConcurrentDictionary<string, bool> BaseReady = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> CmsReady = new(StringComparer.Ordinal);

    internal static Task<bool> HasBaseAsync(MySqlDatabase database, MySqlConnection connection, CancellationToken ct)
        => ProbeAsync(database, connection, BaseReady, """
            SELECT COUNT(*) = 2 FROM information_schema.tables
            WHERE table_schema = DATABASE() AND table_name IN ('blog_articles', 'blog_images');
            """, ct);

    internal static Task<bool> HasCmsAsync(MySqlDatabase database, MySqlConnection connection, CancellationToken ct)
        => ProbeAsync(database, connection, CmsReady, """
            SELECT (SELECT COUNT(*) FROM information_schema.tables
                    WHERE table_schema = DATABASE() AND table_name IN ('blog_categories', 'blog_videos')) = 2
                AND (SELECT COUNT(*) FROM information_schema.columns
                    WHERE table_schema = DATABASE() AND table_name = 'blog_articles'
                        AND column_name IN ('category_id', 'keywords', 'cover_alt', 'author_name')) = 4
                AND EXISTS (SELECT 1 FROM information_schema.table_constraints
                    WHERE constraint_schema = DATABASE() AND table_name = 'blog_articles'
                        AND constraint_name = 'fk_blog_articles_category');
            """, ct);

    internal static async Task<MySqlConnection> OpenAdminAsync(MySqlDatabase database, CancellationToken ct)
    {
        var connection = database.CreateConnection();
        try
        {
            await connection.OpenAsync(ct);
            if (!await HasBaseAsync(database, connection, ct))
                throw new CollectorStoreException(BlogArticleRules.SchemaNotMigratedCode, "官网文章所需的迁移 061 尚未部署。", 503);
            if (!await HasCmsAsync(database, connection, ct))
                throw new CollectorStoreException(BlogArticleRules.SchemaNotMigratedCode, "官网文章管理所需的迁移 065 尚未部署。", 503);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> ProbeAsync(MySqlDatabase database, MySqlConnection connection,
        ConcurrentDictionary<string, bool> ready, string query, CancellationToken ct)
    {
        if (ready.ContainsKey(database.CacheKey)) return true;
        await using var command = new MySqlCommand(query, connection);
        var present = Convert.ToBoolean(await command.ExecuteScalarAsync(ct));
        if (present) ready.TryAdd(database.CacheKey, true);
        return present;
    }
}
