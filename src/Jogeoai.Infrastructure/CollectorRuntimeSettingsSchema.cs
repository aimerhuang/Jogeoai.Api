using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 068 采集端运行参数表的结构探测。未迁移时：所有读取按默认值 60 / 120 运行——安卓网页侧的设备与探测新鲜度仍是 300 秒，
/// 终端失联阈值是 max(配置的 AppChannel:TerminalStaleSeconds, 180)（配置值低于 180 时为 180，不是配置值）；
/// 只有管理接口返回 503 <see cref="CollectorRuntimeSettings.SchemaNotMigratedCode"/>。
/// </summary>
internal static class CollectorRuntimeSettingsSchema
{
    // Only a positive probe is cached (same rule as CollectionChannelSchema): an unmigrated database is re-probed until 068 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_runtime_settings';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>
    /// collector_app_nodes 上终端自报间隔的两列（reported_heartbeat_seconds、reported_web_probe_seconds）是否都在。
    /// 与 collector_runtime_settings 表分开探测，而且不缓存：049 的回滚与重放会重建终端表，之后运行参数表还在而这两列没了
    /// （AppChannelMigrationTests 在同一个进程里就这样做）。缺列时调用方跳过对这两列的读写，不报错。
    /// 在事务里应当在终端行已被本事务读写之后调用：此后并发的 ALTER 要等本事务结束，探测结果在事务内不会过期。
    /// </summary>
    internal static async Task<bool> HasNodeReportColumnsAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes'
              AND column_name IN ('reported_heartbeat_seconds', 'reported_web_probe_seconds');
            """, connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 2;
    }

    /// <summary>管理接口在读写前调用；未执行 068 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(CollectorRuntimeSettings.SchemaNotMigratedCode, "采集端运行参数所需的迁移 068 尚未部署。", 503);
}
