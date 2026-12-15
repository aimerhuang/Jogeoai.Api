using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 049 App 采集渠道的结构探测。未迁移时：目录不返回 App 行，现有功能不受影响；
/// 只有 App 相关的写入和领取返回 503 <see cref="NotMigratedCode"/>。
/// </summary>
internal static class AppChannelSchema
{
    /// <summary>迁移 049 未执行时返回的稳定错误码。</summary>
    internal const string NotMigratedCode = "APP_CHANNEL_SCHEMA_NOT_MIGRATED";

    // 6 new tables + 8 new columns + 4 widened CHECK constraints (db/migrations/049_app_channel.sql).
    private const int ExpectedObjects = 18;

    // Migrations are forward-only while a process runs (049 rollback refuses once app data exists and requires the old build),
    // so only a positive probe is cached; an unmigrated database is re-probed until 049 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    /// <summary>049 是否已在当前库执行；肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。</summary>
    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var migrated = await ProbeAsync(connection, transaction, ct);
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>不经缓存直接探测 049 新增的表、列和放开后的 CHECK 是否齐全；缺任何一项都视为未迁移。</summary>
    // Do not catch arbitrary SQL errors as missing schema; probe information_schema explicitly.
    internal static async Task<bool> ProbeAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
                      AND table_name IN ('collector_app_nodes', 'collector_app_bindings', 'collector_app_platform_states',
                                         'collector_app_events', 'collector_app_daily_reports', 'prompt_app_exclusions'))
                 + (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND ((table_name = 'visibility_checks' AND column_name = 'app_binding_id')
                        OR (table_name = 'collector_platform_entries' AND column_name = 'unavailable_reason')
                        OR (table_name = 'collector_attempts' AND column_name = 'app_binding_id')
                        OR (table_name = 'collector_tasks' AND column_name IN ('deadline_at', 'fair_rank',
                              'prompt_rule_version', 'lease_app_binding_id', 'last_block_reason'))))
                 + (SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                      AND ((constraint_name = 'ck_visibility_checks_capture_mode' AND check_clause LIKE '%''app%')
                        OR (constraint_name IN ('ck_collector_entries_channel', 'ck_collector_tasks_channel')
                              AND check_clause LIKE '%consumer_app%')
                        OR (constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%emulator_rejected%')));
            """, connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == ExpectedObjects;
    }

    /// <summary>App 相关的写入和领取前调用；未执行 049 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    /// <summary>迁移 049 未执行时抛出的异常：503 <see cref="NotMigratedCode"/>。</summary>
    internal static CollectorStoreException Missing()
        => new(NotMigratedCode, "App 采集渠道所需的迁移 049 尚未部署。", 503);

    private static readonly ConcurrentDictionary<string, bool> DeviceDispatchMigrated = new(StringComparer.Ordinal);

    /// <summary>App 设备级派单的写入、领取和按尝试的读取前调用；未执行 051 时返回 503，不做任何写入。</summary>
    internal static async Task RequireDeviceDispatchAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await HasDeviceDispatchAsync(c, t, ct))
            throw new CollectorStoreException(NotMigratedCode, "App 设备级派单所需的迁移 051 尚未部署。", 503);
    }

    /// <summary>051 的设备尝试表是否已在当前库；肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。</summary>
    internal static async Task<bool> HasDeviceDispatchAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (DeviceDispatchMigrated.ContainsKey(key)) return true;
        await using var query = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
              AND table_name = 'collector_app_device_attempts' AND column_name IN
              ('task_id','lease_version','binding_id','node_id','device_id','leased_at','lease_until','sent_at','failure_code','send_state','failed_at');
            """, c, t);
        if (Convert.ToInt32(await query.ExecuteScalarAsync(ct)) != 11) return false;
        DeviceDispatchMigrated.TryAdd(key, true);
        return true;
    }

    private static readonly ConcurrentDictionary<string, bool> BindingApprovalMigrated = new(StringComparer.Ordinal);

    /// <summary>
    /// 绑定审批与节点设备上限（迁移 052）用到的读写前调用：绑定上报、领取、发题回执、失败上报、绑定停用与恢复、运营的节点与绑定视图、设备上限的设置。
    /// 未执行 052 时返回 503，不做任何写入。
    /// </summary>
    internal static async Task RequireBindingApprovalAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await HasBindingApprovalAsync(c, t, ct))
            throw new CollectorStoreException(NotMigratedCode, "App 绑定审批所需的迁移 052 尚未部署。", 503);
    }

    /// <summary>
    /// 052 是否已在当前库完成：两列都在，并且最后一步的 CHECK 也在。CHECK 是 052 的完成标记，它出现之前回填可能还没有做完，
    /// 这时把 approved_at 为空当作“待批准”会把全部现有绑定都算成待批准，所以只加了列的库仍按未迁移处理。
    /// 肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。
    /// </summary>
    internal static async Task<bool> HasBindingApprovalAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (BindingApprovalMigrated.ContainsKey(key)) return true;
        if (!await ProbeBindingApprovalAsync(c, t, ct)) return false;
        BindingApprovalMigrated.TryAdd(key, true);
        return true;
    }

    /// <summary>不经缓存直接探测 052 的两列和 CHECK 是否齐全。</summary>
    internal static async Task<bool> ProbeBindingApprovalAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND ((table_name = 'collector_app_bindings' AND column_name = 'approved_at')
                        OR (table_name = 'collector_app_nodes' AND column_name = 'max_devices')))
                 + (SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                      AND constraint_name = 'ck_collector_app_nodes_max_devices');
            """, c, t);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct)) == 3;
    }
    private static readonly ConcurrentDictionary<string, bool> EnrollmentMigrated = new(StringComparer.Ordinal);

    /// <summary>终端授权和设备状态的迁移 053 已完整执行时才允许相关读写。</summary>
    internal static async Task RequireEnrollmentAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await HasEnrollmentAsync(c, t, ct))
            throw new CollectorStoreException(NotMigratedCode, "App 终端授权所需的迁移 053 尚未部署。", 503);
    }

    /// <summary>按库缓存肯定结果，未完成迁移的库在下次请求时重新探测。</summary>
    internal static async Task<bool> HasEnrollmentAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (EnrollmentMigrated.ContainsKey(key)) return true;
        if (!await ProbeEnrollmentAsync(c, t, ct)) return false;
        EnrollmentMigrated.TryAdd(key, true);
        return true;
    }

    internal static async Task<bool> ProbeEnrollmentAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
                       AND table_name IN ('collector_app_enrollment_codes','collector_app_devices'))
                 + (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                       AND ((table_name = 'collector_app_nodes' AND column_name IN ('display_name','active_enrollment_code_id'))
                         OR (table_name = 'collector_app_device_attempts' AND column_name = 'reported_sent_at')));
            """, c, t);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct)) == 5;
    }

    private static readonly ConcurrentDictionary<string, bool> DeviceStatusMigrated = new(StringComparer.Ordinal);

    /// <summary>终端与模拟器详细状态的读写需要 054 的五列全部就绪。</summary>
    internal static async Task RequireDeviceStatusAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (DeviceStatusMigrated.ContainsKey(key)) return;
        await using var query = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND
                ((table_name = 'collector_app_nodes' AND column_name IN ('process_run_id','process_started_at','device_detail_supported'))
                OR (table_name = 'collector_app_devices' AND column_name IN ('detail_state','detail_changed_at')));
            """, c, t);
        if (Convert.ToInt32(await query.ExecuteScalarAsync(ct)) != 5)
            throw new CollectorStoreException(NotMigratedCode, "App 设备详细状态所需的迁移 054 尚未部署。", 503);
        DeviceStatusMigrated.TryAdd(key, true);
    }

    private static readonly ConcurrentDictionary<string, bool> AnswerModeControlMigrated = new(StringComparer.Ordinal);

    /// <summary>
    /// App 深度思考（迁移 075）的三列是否已在当前库：collector_app_platform_states.answer_mode_control（平台开关）、
    /// collector_app_bindings.answer_mode_control（绑定能力）与 collector_tasks.required_answer_mode（任务要求的模式），
    /// 并且 collector_attempts 的失败码 CHECK 已放宽到 answer_mode_unconfirmed（075 的最后一步，见 <see cref="ProbeAnswerModeControlAsync"/>）。
    /// 未迁移时读取按「平台开关全关」处理：目录只有快速回答，生成的任务不带模式，快速采集不受影响。
    /// 肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测（与 <see cref="AnswerModeSchema"/> 同一规则）。
    /// </summary>
    internal static async Task<bool> HasAnswerModeControlAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (AnswerModeControlMigrated.ContainsKey(key)) return true;
        if (!await ProbeAnswerModeControlAsync(c, t, ct)) return false;
        AnswerModeControlMigrated.TryAdd(key, true);
        return true;
    }

    /// <summary>
    /// 不经缓存直接探测 075 是否完整执行：三列齐全，并且 collector_attempts 的失败码 CHECK 已放宽到 answer_mode_unconfirmed。
    /// 放宽 CHECK 是 075 的最后一步，相当于它的完成标记（与 052 的做法相同）：只加了列、CHECK 还没放宽的库按未迁移处理，
    /// 否则 answer_mode_unconfirmed 的失败记录会违反约束。缺任何一项都视为未迁移。
    /// </summary>
    // Do not catch arbitrary SQL errors as missing schema; probe information_schema explicitly.
    internal static async Task<bool> ProbeAnswerModeControlAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND ((table_name IN ('collector_app_platform_states', 'collector_app_bindings') AND column_name = 'answer_mode_control')
                        OR (table_name = 'collector_tasks' AND column_name = 'required_answer_mode')))
                 + (SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                      AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%');
            """, c, t);
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct)) == 4;
    }

    private static readonly ConcurrentDictionary<string, bool> CollectorWaitMigrated = new(StringComparer.Ordinal);

    /// <summary>
    /// 等待模式的迁移 079 是否已在当前库完整执行：collector_app_device_attempts 的 failure_detail、failure_phase，collector_app_nodes 的
    /// inventory_revision，以及放宽到 recording_failed 的失败码 CHECK（079 的最后一步，相当于完成标记）。缺任何一项都视为未迁移：
    /// 失败细因被忽略、新失败码在 collector_attempts 里记为 collection_timeout、重试预算按关闭处理、轻心跳的 resync 只比较运行标识。
    /// 肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。
    /// </summary>
    internal static async Task<bool> HasCollectorWaitAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (CollectorWaitMigrated.ContainsKey(key)) return true;
        await using var query = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND ((table_name = 'collector_app_device_attempts' AND column_name IN ('failure_detail', 'failure_phase'))
                        OR (table_name = 'collector_app_nodes' AND column_name = 'inventory_revision')))
                 + (SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                      AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%recording_failed%');
            """, c, t);
        if (Convert.ToInt32(await query.ExecuteScalarAsync(ct)) != 4) return false;
        CollectorWaitMigrated.TryAdd(key, true);
        return true;
    }

    /// <summary>需要 075 新列的写入前调用（保存深度的 App 目标或团队单元格、平台开关与绑定能力的写入）；未执行 075 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAnswerModeControlAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        if (!await HasAnswerModeControlAsync(c, t, ct)) throw AnswerModeControlMissing();
    }

    /// <summary>
    /// 迁移 075 未执行时抛出的异常：503 <see cref="AnswerModeSchema.NotMigratedCode"/>（ANSWER_MODE_SCHEMA_NOT_MIGRATED，
    /// 与 047 未执行时保存非默认回答模式的错误码相同，文案指明缺的是 075）。
    /// </summary>
    internal static CollectorStoreException AnswerModeControlMissing()
        => new(AnswerModeSchema.NotMigratedCode, "App 采集的深度思考所需的迁移 075 尚未部署。", 503);
}
