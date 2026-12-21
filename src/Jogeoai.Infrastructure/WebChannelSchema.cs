using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 091（网页端接入监控）的结构探测：开关表的渠道约束 ck_collection_channel_switches_device_channel 已允许 'web'。
/// 未迁移时开关表没有 web 行（缺行按关闭，见 <see cref="CollectionChannelRules.EnabledWhenMissing"/>），网页端不显示、不排程；
/// 后台开关列表不返回「网页采集」，写入它返回 503 <see cref="CollectionChannelRules.WebSchemaNotMigratedCode"/>。
/// </summary>
internal static class WebChannelSchema
{
    // Only a positive probe is cached (same rule as CollectionChannelSchema / DeviceSchema).
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var migrated = await ProbeAsync(connection, transaction, ct);
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>不走缓存的探测（迁移测试用）：check_clause 含 web 即已执行 091（其余三个取值都不含 web）。</summary>
    internal static async Task<bool> ProbeAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%');
            """, connection, transaction);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(ct));
    }

    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(CollectionChannelRules.WebSchemaNotMigratedCode, "网页采集开关所需的迁移 091 尚未部署。", 503);
}
