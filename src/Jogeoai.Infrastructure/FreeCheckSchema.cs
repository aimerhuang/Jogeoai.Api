using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

internal static class FreeCheckSchema
{
    internal const string NotMigratedCode = "FREE_CHECK_SCHEMA_NOT_MIGRATED";
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var cmd = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'free_checks';
            """, c, t);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 1) return false;
        Migrated.TryAdd(key, true);
        return true;
    }

    internal static async Task RequireAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await IsMigratedAsync(c, t, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing() => new(NotMigratedCode, "免费体检所需的迁移尚未部署。", 503);
}
