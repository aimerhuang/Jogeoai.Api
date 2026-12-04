using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>仅在 062 各表、设备主键和开关种子就绪后使用新列。</summary>
internal static class DeviceSchema
{
    internal const string NotMigratedCode = "DEVICE_SCHEMA_NOT_MIGRATED";
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                    AND table_name IN ('site_targets','visibility_checks','tenant_monitoring_default_cells') AND column_name='device') = 3
               AND EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema=DATABASE()
                    AND table_name='tenant_monitoring_default_cells' AND index_name='PRIMARY' AND column_name='device')
               AND EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='collection_channel_switches');
            """, connection, transaction);
        if (!Convert.ToBoolean(await command.ExecuteScalarAsync(ct))) return false;
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM collection_channel_switches WHERE channel='cloro_android');";
        if (!Convert.ToBoolean(await command.ExecuteScalarAsync(ct))) return false;
        Migrated.TryAdd(key, true);
        return true;
    }

    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(NotMigratedCode, "Cloro 安卓设备所需的迁移 062 尚未部署。", 503);
}
