using System.Collections.Concurrent;
using System.Globalization;
using Jogeoai.Application;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 迁移 070（安卓网页共享绑定）的结构探测。070 的每一步各留一个标志列，全部存在才算已迁移；
/// 与其他结构探测一样只缓存「已迁移」，未迁移不缓存，执行 070 后不需要重启即可生效。
/// </summary>
internal static class AndroidWebSharedSchema
{
    // 070 各步骤的标志列：账号表、绑定新列、定向任务、熔断表冷却参数、终端协议（最后一步）。
    private const string ProbeSql = """
        SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND (
            (table_name = 'collector_android_web_accounts' AND column_name = 'rate_limit_streak') OR
            (table_name = 'collector_android_web_bindings' AND column_name = 'shared') OR
            (table_name = 'collector_tasks' AND column_name = 'web_target_binding_id') OR
            (table_name = 'collector_android_web_circuits' AND column_name = 'rate_limit_cooldown_base_seconds') OR
            (table_name = 'collector_app_nodes' AND column_name = 'web_report_summary'));
        """;
    private const int Markers = 5;

    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    /// <summary>070 是否已完整执行。</summary>
    internal static async Task<bool> IsMigratedAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var row = await QuerySingleAsync(c, t, ProbeSql, ct);
        var migrated = row is not null && int.Parse(row[0], CultureInfo.InvariantCulture) == Markers;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>
    /// 清空「已迁移」缓存。只给在同一进程里回滚再重放 070 的迁移测试使用；生产进程回滚 070 须随旧版本或重启一起发布。
    /// </summary>
    internal static void Forget() => Migrated.Clear();

    /// <summary>
    /// 本次事务使用的派单口径：开关开启且已执行 070 时为共享口径，否则为上线前的口径。
    /// 开关关闭时不查询 information_schema。
    /// </summary>
    internal static async Task<bool> SharedModeAsync(AndroidWebQueueOptions? options, MySqlConnection c, MySqlTransaction? t,
        CancellationToken ct)
        => (options?.SharedBindings?.Enabled ?? true) && await IsMigratedAsync(c, t, ct);
}
