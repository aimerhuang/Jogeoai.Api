using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 057 模型可见性表的结构探测。未迁移时：所有读取视同 13 个模型全部启用（行为与上线前一致）；
/// 只有管理接口返回 503 <see cref="ModelVisibilityRules.SchemaNotMigratedCode"/>。
/// </summary>
internal static class ModelVisibilitySchema
{
    // Only a positive probe is cached (same rule as TeamMonitoringSchema): an unmigrated database is re-probed until 057 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'model_visibility';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>管理接口在读写前调用；未执行 057 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(ModelVisibilityRules.SchemaNotMigratedCode, "模型可见性开关所需的迁移 057 尚未部署。", 503);
}
