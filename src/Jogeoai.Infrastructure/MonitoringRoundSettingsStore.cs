using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 监控轮次时刻（迁移 087 monitoring_round_settings，固定一行）的 MySQL 实现，也是运行侧唯一的读取入口。未迁移、缺行、表被回滚删除，
/// 或库里的值不满足 <see cref="MonitoringRoundTimes.Validate"/> 时读取为 <see cref="MonitoringRoundTimes.Default"/>。
/// <list type="bullet">
/// <item><see cref="CurrentAsync"/>：进程内缓存 30 秒（API 与 Worker 各自一份），本进程保存后立即失效。只用于展示、预估与租户只读接口。</item>
/// <item><see cref="ReadAsync"/>：不走缓存，在调用方事务内直接读表。写计划或决定截止的路径都用它；插入系统计划的事务带
/// <c>forShare</c>（FOR SHARE），与保存（设置行 FOR UPDATE）串行，新建的计划一定落在保存前或保存后的时刻上，不会漏对齐。</item>
/// </list>
/// 锁顺序：设置行 → 计划行（按 id）→ App 任务行。插入计划的事务在锁计划行之前读设置（站点行 → 设置行 → 计划行），与保存不成环。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（值实际变化时在同一事务内追加一条记录，迁移 072）。</param>
public sealed class MonitoringRoundSettingsStore(MySqlDatabase database, AdminAuditWriter audit) : IMonitoringRoundSettingsStore
{
    /// <summary>进程内缓存时长。</summary>
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>审计目标 ID（目标类型 feature_flag）。</summary>
    internal const string AuditTargetId = "monitoring_round_times";

    // One UPDATE per this many plan or task rows.
    private const int WriteBatch = 500;

    private static readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, MonitoringRoundTimes Times)> Cache =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<MonitoringRoundTimes> GetAsync(CancellationToken cancellationToken = default) => CurrentAsync(database, cancellationToken);

    /// <summary>当前的每日监控时刻，进程内缓存 30 秒；缓存过期时另开一个连接读取。</summary>
    internal static async Task<MonitoringRoundTimes> CurrentAsync(MySqlDatabase database, CancellationToken ct)
    {
        if (Cache.TryGetValue(database.CacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.Times;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var times = await ReadAsync(connection, null, ct);
        Cache[database.CacheKey] = (DateTimeOffset.UtcNow + CacheDuration, times);
        return times;
    }

    /// <summary>
    /// 不走缓存，直接读当前的每日监控时刻（可在调用方事务内使用）。<paramref name="forShare"/> 为 true 时加共享锁（FOR SHARE），
    /// 供插入系统计划的事务使用：保存提交前等待，之后读到新值。未迁移、缺行或值不合规时为默认值。
    /// </summary>
    internal static async Task<MonitoringRoundTimes> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct,
        bool forShare = false)
    {
        if (!await MonitoringRoundSettingsSchema.IsMigratedAsync(connection, transaction, ct)) return MonitoringRoundTimes.Default;
        try
        {
            await using var command = new MySqlCommand($"""
                SELECT TIME_FORMAT(main_local_time, '%H:%i')
                FROM monitoring_round_settings WHERE id = 1{(forShare ? " FOR SHARE" : "")};
                """, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return MonitoringRoundTimes.Default;
            return Parse(reader.GetString(0)) ?? MonitoringRoundTimes.Default;
        }
        // The table was dropped by the 087 rollback after a positive probe: the rollback is equivalent to the defaults.
        catch (MySqlException exception) when (exception.Number == 1146) { return MonitoringRoundTimes.Default; }
    }

    /// <summary>使本进程对该数据库的缓存失效（本进程保存后调用）。</summary>
    internal static void Invalidate(MySqlDatabase database) => Cache.TryRemove(database.CacheKey, out _);

    // A value that breaks the rules (a hand-written UPDATE) never reaches the cycle rules: it reads as the default.
    private static MonitoringRoundTimes? Parse(string main)
        => MonitoringRoundTimes.TryParse(main, out var m) && new MonitoringRoundTimes(m) is var times && times.Validate() is null
            ? times : null;

    /// <inheritdoc />
    public async Task<MonitoringRoundTimesView> GetViewAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await MonitoringRoundSettingsSchema.RequireAsync(connection, null, cancellationToken);
        return await ReadViewAsync(connection, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<MonitoringRoundTimesSaveResult> SaveAsync(MonitoringRoundTimes times, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
        string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(times);
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        if (times.Validate() is { } invalid) throw new CollectorStoreException(MonitoringRoundTimes.InvalidCode, invalid, 400);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await MonitoringRoundSettingsSchema.RequireAsync(connection, null, cancellationToken);
        (int Plans, int Tasks) aligned;
        // One retry after a deadlock (a Worker slot or a plan creation took the rows in between); a second one answers 409.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                aligned = await SaveOnceAsync(connection, times, expectedUpdatedAt, actor, auditReason, cancellationToken);
                break;
            }
            catch (MySqlException exception) when (exception.Number == 1213 && attempt == 1) { }
            catch (MySqlException exception) when (exception.Number == 1213)
            {
                throw new CollectorStoreException(MonitoringRoundTimes.ConflictCode, "保存时与正在执行的采集计划冲突，请稍后重试。", 409);
            }
            // Lock wait timeout: the plan scan waits behind every transaction holding a plan row (collection_schedules.name has
            // no index). The transaction is disposed (rolled back) by SaveOnceAsync; nothing was saved, so answer 409 to retry.
            catch (MySqlException exception) when (exception.Number == 1205)
            {
                throw new CollectorStoreException(MonitoringRoundTimes.ConflictCode, "保存时等待采集计划超时（有采集正在执行），未做任何修改，请稍后重试。", 409);
            }
            // The table was dropped by the 087 rollback after a positive probe.
            catch (MySqlException exception) when (exception.Number == 1146) { throw MonitoringRoundSettingsSchema.Missing(); }
        }
        Invalidate(database);
        return new(await ReadViewAsync(connection, cancellationToken), aligned.Plans, aligned.Tasks);
    }

    private async Task<(int Plans, int Tasks)> SaveOnceAsync(MySqlConnection connection, MonitoringRoundTimes requested,
        DateTimeOffset? expectedUpdatedAt, AdminActor actor, string? reason, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // A missing row runs on the defaults, so they are the "old values" of its first change.
        var current = MonitoringRoundTimes.Default;
        DateTimeOffset? currentAt = null;
        await using (var read = new MySqlCommand("""
            SELECT TIME_FORMAT(main_local_time, '%H:%i'), updated_at
            FROM monitoring_round_settings WHERE id = 1 FOR UPDATE;
            """, connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                current = Parse(reader.GetString(0)) ?? MonitoringRoundTimes.Default;
                currentAt = Utc(reader.GetDateTime(1));
            }
        if (expectedUpdatedAt is { } expected && (currentAt is null || Microseconds(currentAt.Value) != Microseconds(expected)))
            throw new CollectorStoreException(MonitoringRoundTimes.ConflictCode, "监控轮次时刻已被其他管理员修改，请刷新后重试。", 409);
        // Re-sending the current values changes nothing: no plan, no task, no audit stamp.
        if (current == requested)
        {
            await transaction.CommitAsync(ct);
            return (0, 0);
        }
        var now = DateTimeOffset.UtcNow;
        // The only change left is the main round (12-16-monitoring-three-rounds): the main plan, the App plan, the web plan
        // (12-21-web-channel-monitoring) and the domestic platform plan (12-23-domestic-channel-unify) follow it (D3).
        var plans = await AlignPlansAsync(connection, transaction, MonitoringRoundTimes.SystemScheduleNames, requested.Main, now, ct);
        // Moving deadlines needs every plan row whose slot can still create App tasks locked first: the Worker creates App tasks only
        // in a slot transaction that holds its plan row (FOR SHARE) from before it reads the round time until it commits. The App and
        // domestic platform plans are locked by the alignment above; the retired App evening plans are locked here too (an evening slot made before it was
        // retired may still be expanded on the release day). Lock order as in the App reconcile: App plans before App evening plans.
        await LockPlansAsync(connection, transaction, PromptMonitoringIdentity.AppEveningScheduleName, ct);
        var tasks = await MoveAppDeadlinesAsync(connection, transaction, current, requested, ct);
        await using (var write = new MySqlCommand("""
            INSERT INTO monitoring_round_settings (id, main_local_time, updated_at, updated_by)
            VALUES (1, @main, UTC_TIMESTAMP(6), UUID_TO_BIN(@actor))
            ON DUPLICATE KEY UPDATE main_local_time = VALUES(main_local_time), updated_at = VALUES(updated_at), updated_by = VALUES(updated_by);
            """, connection, transaction))
        {
            write.Parameters.AddWithValue("@main", MonitoringRoundTimes.Format(requested.Main));
            write.Parameters.AddWithValue("@actor", actor.UserId.ToString());
            await write.ExecuteNonQueryAsync(ct);
        }
        // Same transaction as the change: the audit row exists exactly when the values changed.
        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.MonitoringRoundTimesUpdate,
            AdminAuditTargetTypes.FeatureFlag, AuditTargetId, null, reason,
            new MonitoringRoundTimesAuditSummary(MonitoringRoundTimes.Format(current.Main)),
            new MonitoringRoundTimesAfterAuditSummary(MonitoringRoundTimes.Format(requested.Main), plans, tasks)), ct);
        await transaction.CommitAsync(ct);
        return (plans, tasks);
    }

    /// <summary>
    /// 把这些名称的全部系统计划（含停用的）的时刻改为 <paramref name="time"/>，按「保留下一个时隙的本地日期、换成新时刻」重算 next_slot_at：
    /// 当天还没执行的当天按新时刻执行（新时刻已过时 Worker 立即补这一次，时隙键仍是当天），当天已执行的从次日新时刻开始；
    /// 每个计划每个本地日期最多一个常规时隙。next_slot_at 为空（停用）的只改时刻。返回改动的计划数。
    /// </summary>
    internal static async Task<int> AlignPlansAsync(MySqlConnection connection, MySqlTransaction transaction, IReadOnlyList<string> names,
        TimeOnly time, DateTimeOffset now, CancellationToken ct)
    {
        var rows = new List<(string Id, string Zone, DateTimeOffset? Next)>();
        await using (var query = new MySqlCommand($"""
            SELECT BIN_TO_UUID(id), time_zone, next_slot_at FROM collection_schedules
            WHERE name IN ({string.Join(", ", names.Select((_, i) => $"@n{i}"))}) ORDER BY id FOR UPDATE;
            """, connection, transaction))
        {
            for (var i = 0; i < names.Count; i++) query.Parameters.AddWithValue($"@n{i}", names[i]);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : Utc(reader.GetDateTime(2))));
        }
        foreach (var batch in rows.Chunk(WriteBatch))
        {
            await using var update = new MySqlCommand($"""
                UPDATE collection_schedules SET local_time = @time,
                    next_slot_at = CASE id {string.Join(" ", batch.Select((_, i) => $"WHEN UUID_TO_BIN(@id{i}) THEN @next{i}"))} END,
                    version = version + 1, updated_at = @now
                WHERE id IN ({string.Join(", ", batch.Select((_, i) => $"UUID_TO_BIN(@id{i})"))});
                """, connection, transaction);
            update.Parameters.AddWithValue("@time", MonitoringRoundTimes.Format(time));
            update.Parameters.AddWithValue("@now", now.UtcDateTime);
            for (var i = 0; i < batch.Length; i++)
            {
                update.Parameters.AddWithValue($"@id{i}", batch[i].Id);
                update.Parameters.AddWithValue($"@next{i}", RetimedNext(batch[i].Next, batch[i].Zone, time, now) is { } next
                    ? next.UtcDateTime : DBNull.Value);
            }
            await update.ExecuteNonQueryAsync(ct);
        }
        return rows.Count;
    }

    /// <summary>锁住这个名称的全部系统计划行（按 id，FOR UPDATE），不修改。用于移动在途截止前锁住已停用的 App 晚间计划。</summary>
    private static async Task LockPlansAsync(MySqlConnection connection, MySqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var query = new MySqlCommand("""
            SELECT id FROM collection_schedules WHERE name = @name ORDER BY id FOR UPDATE;
            """, connection, transaction);
        query.Parameters.AddWithValue("@name", name);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) { }
    }

    /// <summary>
    /// 新时刻下的下一个时隙：<paramref name="next"/> 在计划时区下的本地日期 + <paramref name="time"/>（夏令时规则与计划时隙相同）。
    /// 为空时仍为空；时区不可解析或当日没有有效当地时间时退回「现在之后的第一个新时刻」。
    /// </summary>
    internal static DateTimeOffset? RetimedNext(DateTimeOffset? next, string zoneId, TimeOnly time, DateTimeOffset now)
    {
        if (next is not { } value) return null;
        try
        {
            var zone = CollectionScheduleCalendar.ParseTimeZone(zoneId);
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value, zone).DateTime);
            try { return CollectionScheduleCalendar.Resolve(date, time, zone); }
            catch (InvalidOperationException) { return CollectionScheduleCalendar.NextAfter("daily", null, time, zone, now); }
        }
        // A plan whose zone no longer parses keeps its next slot (it fails the same way in the Worker as before).
        catch (CollectorStoreException) { return value; }
    }

    /// <summary>
    /// D4：App 计划与（已停用、停用前已物化的）App 晚间计划的时隙（常规、即时与补采）所建的 App 任务里，截止还没到的，截止若正好是
    /// 其本地日期的旧每日监控时刻，改到同一本地日期的新时刻；截止为旧 App 晚间轮时刻（21:11 等）的任务不动，按原截止结束。next_attempt_at 等于原截止的（重试预算用尽、停到截止的任务）一并移动。
    /// 不看任务状态：覆盖判断（<see cref="AppCollectionStore.CoveredPairsAsync"/>）不看状态，已完成任务的截止也决定下一轮是否被视为已覆盖。
    /// 网页端计划的时隙所建的网页端任务（consumer_web，12-21-web-channel-monitoring）同样移动：截止正好是旧时刻前 30 分钟的，改为新时刻前 30 分钟。
    /// 国内平台计划的时隙所建的任务（12-23-domestic-channel-unify）两个渠道都移动，记有主备设置（route_version 非空）的一律按提前 30 分钟计算。
    /// 提前 30 分钟截止的任务看它所属的那一轮是否已到：轮次前最后 30 分钟内它们已截止但轮次还没开始，仍须移动，否则改晚时刻后不再算覆盖，会被重采、重复扣费。
    /// 免费体检、管理员发起的网页节点测试运行与其他渠道的任务没有计划时隙，不受影响。返回改动的任务数。
    /// </summary>
    internal static async Task<int> MoveAppDeadlinesAsync(MySqlConnection connection, MySqlTransaction transaction, MonitoringRoundTimes old,
        MonitoringRoundTimes requested, CancellationToken ct)
    {
        if (!await AppChannelSchema.IsMigratedAsync(connection, transaction, ct)) return 0;
        var rows = new List<(string Id, DateTimeOffset Deadline, string Zone, bool Early)>();
        // Same statement for every plan: an App task of the App plan (or the retired App evening plan), a web task of the web plan, or a
        // task of either channel of the domestic platform plan (ordered by id across all, one FOR UPDATE pass). A web task and a task with
        // a route end 30 minutes before the round; route_version exists from 093 on.
        var routed = await PlatformRouteSchema.IsMigratedAsync(connection, transaction, ct) ? " OR task.route_version IS NOT NULL" : "";
        await using (var query = new MySqlCommand($"""
            SELECT BIN_TO_UUID(task.id), task.deadline_at, plan.time_zone, task.channel = @web{routed}
            FROM collector_tasks task
            JOIN schedule_slots slot ON slot.run_id = task.run_id
            JOIN collection_schedules plan ON plan.id = slot.schedule_id
            WHERE ((task.channel = @channel AND plan.name IN (@app, @evening, @domestic)) OR (task.channel = @web AND plan.name IN (@webPlan, @domestic)))
              AND task.deadline_at > UTC_TIMESTAMP(6) - INTERVAL @lead MINUTE
              AND (task.deadline_at > UTC_TIMESTAMP(6) OR task.channel = @web{routed})
            ORDER BY task.id
            FOR UPDATE OF task;
            """, connection, transaction))
        {
            query.Parameters.AddWithValue("@channel", AppChannelDefinition.CollectorChannel);
            query.Parameters.AddWithValue("@app", PromptMonitoringIdentity.AppScheduleName);
            query.Parameters.AddWithValue("@evening", PromptMonitoringIdentity.AppEveningScheduleName);
            query.Parameters.AddWithValue("@web", WebChannelDefinition.CollectorChannel);
            query.Parameters.AddWithValue("@lead", (int)CycleChannelProfile.WebDeadlineLead.TotalMinutes);
            query.Parameters.AddWithValue("@webPlan", PromptMonitoringIdentity.WebScheduleName);
            query.Parameters.AddWithValue("@domestic", PromptMonitoringIdentity.DomesticScheduleName);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetString(0), Utc(reader.GetDateTime(1)), reader.GetString(2), Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture) == 1));
        }
        var moves = new List<(string Id, DateTimeOffset Deadline)>();
        foreach (var (id, deadline, zoneId, early) in rows)
        {
            // Such a task ends 30 minutes before the round: compare and move the round moment, then keep the lead.
            var lead = early ? CycleChannelProfile.WebDeadlineLead : TimeSpan.Zero;
            if (MovedDeadline(deadline + lead, zoneId, old, requested) is { } moved && moved - lead != deadline) moves.Add((id, moved - lead));
        }
        foreach (var batch in moves.Chunk(WriteBatch))
        {
            string Case(string column) => $"CASE id {string.Join(" ", batch.Select((_, i) => $"WHEN UUID_TO_BIN(@id{i}) THEN @d{i}"))} ELSE {column} END";
            // next_attempt_at first: MySQL evaluates the assignments left to right, so it still compares with the old deadline.
            await using var update = new MySqlCommand($"""
                UPDATE collector_tasks SET next_attempt_at = IF(next_attempt_at = deadline_at, {Case("next_attempt_at")}, next_attempt_at),
                    deadline_at = {Case("deadline_at")}, updated_at = UTC_TIMESTAMP(6)
                WHERE id IN ({string.Join(", ", batch.Select((_, i) => $"UUID_TO_BIN(@id{i})"))});
                """, connection, transaction);
            for (var i = 0; i < batch.Length; i++)
            {
                update.Parameters.AddWithValue($"@id{i}", batch[i].Id);
                update.Parameters.AddWithValue($"@d{i}", batch[i].Deadline.UtcDateTime);
            }
            await update.ExecuteNonQueryAsync(ct);
        }
        return moves.Count;
    }

    /// <summary>
    /// 一条 App 任务截止的新值：截止（计划时区）正好是其本地日期的旧每日监控时刻 → 同一日期的新时刻；
    /// 其他（不是常规时隙时刻的截止，含旧 App 晚间轮时刻）返回空，不动。夏令时按计划时隙的同一规则解析两边。
    /// </summary>
    internal static DateTimeOffset? MovedDeadline(DateTimeOffset deadline, string zoneId, MonitoringRoundTimes old, MonitoringRoundTimes requested)
    {
        TimeZoneInfo zone;
        try { zone = CollectionScheduleCalendar.ParseTimeZone(zoneId); }
        catch (CollectorStoreException) { return null; }
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(deadline, zone).DateTime);
        if (old.Main == requested.Main) return null;
        try
        {
            if (CollectionScheduleCalendar.Resolve(date, old.Main, zone) == deadline) return CollectionScheduleCalendar.Resolve(date, requested.Main, zone);
        }
        catch (InvalidOperationException) { }
        return null;
    }

    private static async Task<MonitoringRoundTimesView> ReadViewAsync(MySqlConnection connection, CancellationToken ct)
    {
        try
        {
            await using var command = new MySqlCommand("""
                SELECT TIME_FORMAT(s.main_local_time, '%H:%i'), s.updated_at, BIN_TO_UUID(s.updated_by),
                       COALESCE(NULLIF(TRIM(u.display_name), ''), u.email)
                FROM monitoring_round_settings s LEFT JOIN auth_users u ON u.id = s.updated_by WHERE s.id = 1;
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(MonitoringRoundTimes.Default, null, null, null);
            return new(Parse(reader.GetString(0)) ?? MonitoringRoundTimes.Default,
                Utc(reader.GetDateTime(1)), reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3));
        }
        catch (MySqlException exception) when (exception.Number == 1146) { throw MonitoringRoundSettingsSchema.Missing(); }
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // DATETIME(6) keeps microseconds: compare at that precision (a client may echo the value with or without the 7th digit).
    private static long Microseconds(DateTimeOffset value) => value.UtcTicks / 10;
}

/// <summary>
/// 087 监控轮次时刻表的结构探测。未迁移时所有读取按默认值（每日监控 12:01）运行，
/// 只有后台接口返回 503 <see cref="MonitoringRoundTimes.SchemaNotMigratedCode"/>。
/// </summary>
internal static class MonitoringRoundSettingsSchema
{
    // Only a positive probe is cached: an unmigrated database is re-probed until 087 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> IsMigratedAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}";
        if (Migrated.ContainsKey(key)) return true;
        await using var command = new MySqlCommand("""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'monitoring_round_settings';
            """, connection, transaction);
        var migrated = Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
        if (migrated) Migrated.TryAdd(key, true);
        return migrated;
    }

    /// <summary>后台接口在读写前调用；未执行 087 时返回 503，不做任何写入。</summary>
    internal static async Task RequireAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await IsMigratedAsync(connection, transaction, ct)) throw Missing();
    }

    internal static CollectorStoreException Missing()
        => new(MonitoringRoundTimes.SchemaNotMigratedCode, "监控轮次时刻所需的迁移 087 尚未部署。", 503);
}
