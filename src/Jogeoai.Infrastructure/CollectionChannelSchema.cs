using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 060 采集渠道开关表的结构探测。未迁移时：所有读取视同两个渠道都开启（行为与上线前一致）；
/// 只有管理接口返回 503 <see cref="CollectionChannelRules.SchemaNotMigratedCode"/>。
/// </summary>
internal static class CollectionChannelSchema
{
    // Only a positive probe is cached (same rule as ModelVisibilitySchema): an unmigrated database is re-probed until 060 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collection_channel_switches';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>管理接口在读写前调用；未执行 060 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(CollectionChannelRules.SchemaNotMigratedCode, "采集渠道开关所需的迁移 060 尚未部署。", 503);
}
