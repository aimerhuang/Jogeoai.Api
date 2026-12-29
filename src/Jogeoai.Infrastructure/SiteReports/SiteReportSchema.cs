using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>迁移 097 的结构探测。只缓存肯定的结果，执行迁移后不用重启。</summary>
internal static class SiteReportSchema
{
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    // credit_ledger.site_report_id is the last column the migration creates, so its presence means the tables are there too.
    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'credit_ledger' AND column_name = 'site_report_id';
            """, connection, transaction);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 1) return false;
        Migrated.TryAdd(key, true);
        return true;
    }

    internal static async Task RequireAsync(MySqlConnection connection, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, null, ct))
            throw new CollectorStoreException(SiteReportErrorCodes.SchemaNotMigrated, "官网诊断报告所需的迁移 097 尚未部署。", 503);
    }

    /// <summary>测试用：忘掉探测结果。</summary>
    internal static void Reset() => Migrated.Clear();
}
