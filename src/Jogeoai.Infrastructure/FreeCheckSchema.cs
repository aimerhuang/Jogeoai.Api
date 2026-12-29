using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

internal static class FreeCheckSchema
{
    internal const string NotMigratedCode = "FREE_CHECK_SCHEMA_NOT_MIGRATED";
    private static readonly ConcurrentDictionary<string, bool> Present = new(StringComparer.Ordinal);

    /// <summary>Migration 059: reports can be read and claimed.</summary>
    internal static Task<bool> IsMigratedAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct) => HasTableAsync(c, t, "free_checks", ct);

    /// <summary>
    /// Migration 096: report emails, the first-view time and new checks. free_check_emails is the last object the migration creates, so its
    /// presence means the whole migration is applied.
    /// </summary>
    internal static Task<bool> HasEmailsAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct) => HasTableAsync(c, t, "free_check_emails", ct);

    // Only a found table is remembered: a migration applied while the process runs takes effect without a restart.
    private static async Task<bool> HasTableAsync(MySqlConnection c, MySqlTransaction? t, string table, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}/{table}";
        if (Present.ContainsKey(key)) return true;
        await using var cmd = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = @table;
            """, c, t);
        cmd.Parameters.AddWithValue("@table", table);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 1) return false;
        Present.TryAdd(key, true);
        return true;
    }

    internal static async Task RequireAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await IsMigratedAsync(c, t, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing() => new(NotMigratedCode, "免费体检所需的迁移尚未部署。", 503);
}
