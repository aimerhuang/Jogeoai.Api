using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 055 采集频率「每3天1次」的结构探测：site_targets 的 ck_site_targets_frequency 与 tenant_monitoring_default_cells 的
/// ck_tmdc_frequency 两个 CHECK 都已允许 every_three_days 才算已迁移。未迁移时只有写入 every_three_days 的保存，以及给 App 目标或
/// App 单元格写入 weekly 以外频率的保存（品牌目标、团队默认配置）返回 503 <see cref="NotMigratedCode"/>，其余读写不受影响。
/// App 的非每周频率需要与 055 同批发布的 Worker（旧 Worker 永远不会让这样的 App 目标到期），055 是这一批发布的标志。
/// </summary>
internal static class FrequencySchema
{
    internal const string NotMigratedCode = "FREQUENCY_SCHEMA_NOT_MIGRATED";

    // Same rule as AnswerModeSchema: only a positive probe is cached (the 055 rollback refuses once every_three_days data
    // exists), so an unmigrated database is re-probed until 055 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    /// <summary>不论 Provider 都需要迁移 055 才能写入的频率（every_three_days）；App 目标另见 <see cref="RequiresMigration(string?, MonitoringFrequency)"/>。</summary>
    internal static bool RequiresMigration(MonitoringFrequency frequency) => frequency == MonitoringFrequency.EveryThreeDays;

    /// <summary>需要迁移 055 才能写入的目标频率：every_three_days，以及 App 目标的 weekly 以外的频率。</summary>
    internal static bool RequiresMigration(string? provider, MonitoringFrequency frequency)
        => RequiresMigration(frequency) || MonitoringProviders.IsApp(provider) && frequency != MonitoringFrequency.Weekly;

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var migrated = await ProbeAsync(connection, transaction, ct);
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>不使用缓存的探测（迁移测试在回滚与重放之间调用）。</summary>
    internal static async Task<bool> ProbeAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        // CHECK constraint names are unique per schema; the stored clause quotes each value, e.g. _utf8mb4'every_three_days'.
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.check_constraints
            WHERE constraint_schema = DATABASE() AND constraint_name IN ('ck_site_targets_frequency', 'ck_tmdc_frequency')
              AND check_clause LIKE '%every\_three\_days%';
            """, connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 2;
    }

    /// <summary>写入的频率含 every_three_days 而迁移 055 未执行时返回 503，不做任何写入；其他频率不访问数据库。</summary>
    internal static async Task RequireForAsync(MySqlConnection connection, MySqlTransaction? transaction,
        IEnumerable<MonitoringFrequency> frequencies, CancellationToken ct)
    {
        if (frequencies.Any(RequiresMigration) && !await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    /// <summary>写入的目标含需要迁移 055 的频率（<see cref="RequiresMigration(string?, MonitoringFrequency)"/>）而迁移未执行时返回 503，不做任何写入。</summary>
    internal static async Task RequireForAsync(MySqlConnection connection, MySqlTransaction? transaction,
        IEnumerable<(string? Provider, MonitoringFrequency Frequency)> targets, CancellationToken ct)
    {
        if (targets.Any(target => RequiresMigration(target.Provider, target.Frequency)) && !await IsMigratedAsync(connection, transaction, ct))
            throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(NotMigratedCode, "采集频率「3天1次」（every_three_days）或手机 App 的非每周频率所需的迁移 055 尚未部署。", 503);
}
