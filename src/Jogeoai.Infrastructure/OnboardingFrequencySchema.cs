using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 引导确认的采集频率（迁移 096 的 onboarding_progress.monitoring_frequency）：结构探测与读取。它是品牌首次启动监控时系统基线的频率，
/// 保存下来而不是在启动时传递：引导完成后的启动是尽力而为，失败后由「提问」页再次启动时也要用同一个频率。
/// 未迁移时读取为 1天1次；完成引导只接受不带频率或 1天1次，其他频率返回 503 <see cref="NotMigratedCode"/>。
/// </summary>
internal static class OnboardingFrequencySchema
{
    internal const string NotMigratedCode = "ONBOARDING_FREQUENCY_SCHEMA_NOT_MIGRATED";

    // Only a positive probe is cached (same rule as AnswerModeSchema): an unmigrated database is re-probed until 096 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'onboarding_progress' AND column_name = 'monitoring_frequency';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>
    /// 完成引导时在任何写入之前调用：返回是否保存 <paramref name="frequency"/>。没有选择时不保存；未迁移时 1天1次 也不保存（读取结果相同），
    /// 其他频率返回 503，否则品牌会按 1天1次 采集，扣费比用户确认的更频繁。
    /// </summary>
    internal static async Task<bool> RequireForAsync(MySqlConnection connection, MySqlTransaction? transaction, MonitoringFrequency? frequency,
        CancellationToken ct)
    {
        if (frequency is null) return false;
        if (await IsMigratedAsync(connection, transaction, ct)) return true;
        if (frequency == MonitoringFrequency.Daily) return false;
        throw new CollectorStoreException(NotMigratedCode, "暂时只能选择「1天1次」，其他采集频率所需的迁移 096 尚未部署。", 503);
    }

    /// <summary>品牌在引导里确认的频率；没有引导记录、没有选择或未迁移时为 1天1次。</summary>
    internal static async Task<MonitoringFrequency> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId, Guid siteId,
        CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) return MonitoringFrequency.Daily;
        await using var command = new MySqlCommand("""
            SELECT monitoring_frequency FROM onboarding_progress WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
            """, connection, transaction);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        return MonitoringFrequencyRules.TryParse(await command.ExecuteScalarAsync(ct) as string, out var frequency) ? frequency : MonitoringFrequency.Daily;
    }
}
