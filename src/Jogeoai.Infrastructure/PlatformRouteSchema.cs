using System.Collections.Concurrent;
using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>旧配置转换（迁移 094）的状态：platform_conversion_state 的唯一一行。</summary>
/// <param name="Converted">当前是否处于已转换；回滚 094 后为 false。</param>
/// <param name="ConvertedAt">最近一次转换的时间（UTC）。</param>
internal sealed record PlatformConversion(bool Converted, DateTimeOffset ConvertedAt);

/// <summary>
/// 093（国内平台主备设置）的结构探测，以及旧配置转换（094）状态的读取。
/// 未执行 093 时返回 503 <see cref="PlatformRouteRules.SchemaNotMigratedCode"/>；
/// 未转换时国内不排程，国内配置写入返回 503 <see cref="PlatformRouteRules.ConversionPendingCode"/>，国外平台照常。
/// </summary>
internal static class PlatformRouteSchema
{
    // 10 new tables + 7 columns of collector_tasks + 4 columns of collector_app_device_attempts + the last index
    // (db/migrations/093_platform_collection_routes.sql). The index is the migration's last step, so the seeds are in too.
    private const int ExpectedObjects = 22;

    // Only a positive probe is cached (same rule as AppChannelSchema): an unmigrated database is re-probed until 093 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    /// <summary>093 是否已在当前库执行；肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。</summary>
    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var migrated = await ProbeAsync(connection, transaction, ct);
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>不经缓存直接探测 093 新增的表、列与最后一个索引是否齐全；缺任何一项都视为未迁移。</summary>
    internal static async Task<bool> ProbeAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
                      AND table_name IN ('platform_collection_routes', 'platform_collection_settings', 'collector_web_platform_states',
                                         'collector_task_transfers', 'platform_conversion_state', 'platform_conversion_confirmations',
                                         'platform_conversion_targets', 'platform_conversion_prompt_scopes', 'platform_conversion_team_cells',
                                         'platform_conversion_schedules'))
                 + (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND ((table_name = 'collector_tasks' AND column_name IN ('route_version', 'route_primary', 'route_backup', 'route_role',
                                                                               'route_reason', 'switch_at', 'citation_rule'))
                        OR (table_name = 'collector_app_device_attempts' AND column_name IN ('citations_displayed', 'citations_usable',
                                                                                             'citation_verdict', 'citation_basis'))))
                 + (SELECT COUNT(DISTINCT index_name) FROM information_schema.statistics WHERE table_schema = DATABASE()
                      AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_leased');
            """, connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == ExpectedObjects;
    }

    /// <summary>读写主备设置前调用；未执行 093 时返回 503。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct))
            throw new CollectorStoreException(PlatformRouteRules.SchemaNotMigratedCode, "国内平台主备设置所需的迁移 093 尚未部署。", 503);
    }

    /// <summary>旧配置转换的状态；未执行 093 或从未转换时为空。每次直接读，不缓存：094 与它的回滚会改变它。</summary>
    internal static async Task<PlatformConversion?> ReadConversionAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) return null;
        var row = await QuerySingleAsync(connection, transaction,
            "SELECT status, CAST(converted_at AS CHAR) FROM platform_conversion_state WHERE id = 1;", ct);
        return row is null ? null : new(row[0] == "converted", AppAdminSql.ParseIso(row[1]));
    }

    /// <summary>旧配置是否已转换成平台配置；为 false 时国内平台不排程。</summary>
    internal static async Task<bool> IsConvertedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
        => await ReadConversionAsync(connection, transaction, ct) is { Converted: true };

    /// <summary>写入国内平台配置前调用；未执行 093 或尚未转换时返回 503。</summary>
    internal static async Task RequireConvertedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await RequireAsync(connection, transaction, ct);
        if (!await IsConvertedAsync(connection, transaction, ct))
            throw new CollectorStoreException(PlatformRouteRules.ConversionPendingCode, "国内平台配置正在升级，暂时不能修改，请稍后再试。", 503);
    }
}
