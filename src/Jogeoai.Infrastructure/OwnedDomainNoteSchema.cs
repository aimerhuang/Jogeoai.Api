using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 迁移 089（site_owned_domain_notes）的结构探测。肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测
/// （database-guidelines「structure probes cache only migrated」）。读写时遇到 1146（表不存在）调用 <see cref="Forget"/>，
/// 进程运行期间回滚了 089 也会回到「备注为 null / 修改备注 503」，而不是 500。
/// </summary>
internal static class OwnedDomainNoteSchema
{
    /// <summary>089 未执行时修改备注返回的错误码。</summary>
    internal const string NotMigratedCode = "OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED";

    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    private static string Key(MySqlConnection connection) => $"{connection.DataSource}/{connection.Database}";

    /// <summary>089 是否已在当前库执行。</summary>
    // Do not catch arbitrary SQL errors as missing schema; probe information_schema explicitly.
    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = Key(connection);
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'site_owned_domain_notes';
            """, connection, transaction);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 1) return false;
        Migrated.TryAdd(key, true);
        return true;
    }

    /// <summary>查询报告表不存在（1146）后调用：清掉这个库的肯定缓存。</summary>
    internal static void Forget(MySqlConnection connection) => Migrated.TryRemove(Key(connection), out _);

    /// <summary>是否为「表不存在」（1146）。</summary>
    internal static bool IsMissingTable(MySqlException exception) => exception.ErrorCode == MySqlErrorCode.NoSuchTable;

    /// <summary>089 未执行时修改备注的 503。</summary>
    internal static CollectorStoreException NotMigrated()
        => new(NotMigratedCode, "自有域名备注所需的迁移 089 尚未部署。", 503);
}
