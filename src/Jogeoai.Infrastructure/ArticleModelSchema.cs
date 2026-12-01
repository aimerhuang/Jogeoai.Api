using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 058 文章模型列表的结构探测。未迁移时：运行侧读取退回 deepseek-article 单一配置（行为同升级前）；
/// 只有管理接口返回 503 <see cref="ArticleModelRules.SchemaNotMigratedCode"/>。
/// </summary>
internal static class ArticleModelSchema
{
    // Only a positive probe is cached (same rule as ModelVisibilitySchema): an unmigrated database is re-probed until 058 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'article_model_settings';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>管理接口在读写前调用；未执行 058 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(ArticleModelRules.SchemaNotMigratedCode, "文章模型列表所需的迁移 058 尚未部署。", 503);
}
