using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 回答长截图的对象键：app-screenshots/{tenantId:N}/{checkId:N}（迁移 086）。键由检测决定，同一检测的重试写同一个键；
/// 与知识库、编辑器图片（content-images/）和官网文章媒体（blog/）不重叠。
/// </summary>
public static class AppScreenshotKeys
{
    /// <summary>对象键前缀。</summary>
    public const string Prefix = "app-screenshots/";

    /// <summary>生成对象键。</summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="checkId">检测标识。</param>
    public static string For(Guid tenantId, Guid checkId) => $"{Prefix}{tenantId:N}/{checkId:N}";

    /// <summary>是否为服务端生成的长截图对象键。</summary>
    /// <param name="key">对象键。</param>
    public static bool IsValid(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = key[Prefix.Length..].Split('/');
        return parts.Length == 2 && parts.All(part => part.Length == 32 && Guid.TryParseExact(part, "N", out _));
    }
}

/// <summary>
/// 迁移 086（app_answer_screenshots）的结构探测。肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测
/// （database-guidelines「structure probes cache only migrated」）。读写时遇到 1146（表不存在）调用 <see cref="Forget"/>，
/// 这样进程运行期间回滚了 086 也会回到 503，而不是 500。
/// </summary>
internal static class AppScreenshotSchema
{
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    private static string Key(MySqlConnection connection) => $"{connection.DataSource}/{connection.Database}";

    /// <summary>086 是否已在当前库执行。</summary>
    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = Key(connection);
        if (Migrated.ContainsKey(key)) return true;
        if (!await ProbeAsync(connection, transaction, ct)) return false;
        Migrated.TryAdd(key, true);
        return true;
    }

    /// <summary>不经缓存直接探测表是否存在。</summary>
    // Do not catch arbitrary SQL errors as missing schema; probe information_schema explicitly.
    internal static async Task<bool> ProbeAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'app_answer_screenshots';
            """, connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
    }

    /// <summary>086 未执行时抛出 503 <see cref="AppScreenshotRules.SchemaNotMigratedCode"/>。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw AppScreenshotRules.NotMigrated();
    }

    /// <summary>查询报告表不存在（1146）后调用：清掉这个库的肯定缓存。</summary>
    internal static void Forget(MySqlConnection connection) => Migrated.TryRemove(Key(connection), out _);

    /// <summary>是否为「表不存在」（1146）。</summary>
    internal static bool IsMissingTable(MySqlException exception) => exception.ErrorCode == MySqlErrorCode.NoSuchTable;

    /// <summary>读取一行存证；<paramref name="tenantId"/> 与检测租户都核对。</summary>
    internal static async Task<AppScreenshotRecord?> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId,
        Guid checkId, CancellationToken ct, bool forUpdate = false)
    {
        await using var command = new MySqlCommand($"""
            SELECT sha256, content_type, byte_size, width, height, storage_key, stored_at
            FROM app_answer_screenshots WHERE check_id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant){(forUpdate ? " FOR UPDATE" : "")};
            """, connection, transaction);
        command.Parameters.AddWithValue("@check", checkId.ToString());
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new AppScreenshotRecord(tenantId, checkId, reader.GetString(0), reader.GetString(1), Convert.ToInt64(reader.GetValue(2)),
            Convert.ToInt32(reader.GetValue(3)), Convert.ToInt32(reader.GetValue(4)), reader.GetString(5),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)));
    }
}
