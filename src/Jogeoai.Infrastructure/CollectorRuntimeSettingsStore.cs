using System.Collections.Concurrent;
using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 采集端运行参数（迁移 068 collector_runtime_settings，固定一行）的 MySQL 实现，也是运行侧唯一的读取入口：
/// 其他 Store 只通过这里的静态方法取当前参数，再用 <see cref="CollectorRuntimeSettings"/> 推算新鲜度阈值，不各自查表。
/// 未迁移、缺行或表被回滚删除时读取为 <see cref="CollectorRuntimeSettings.Default"/>。
/// <list type="bullet">
/// <item><see cref="CurrentAsync(MySqlDatabase, CancellationToken)"/> 及其带连接的重载：进程内缓存 30 秒（API 与 Worker 各自一份），
/// 本进程保存后立即失效，跨进程最多 30 秒延迟。</item>
/// <item><see cref="ReadAsync"/>：不走缓存，可在调用方事务内直接读表（普通一致性读，不加锁，不改变锁顺序）。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
public sealed class CollectorRuntimeSettingsStore(MySqlDatabase database) : ICollectorRuntimeSettings
{
    /// <summary>运行参数的进程内缓存时长。</summary>
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, CollectorRuntimeSettings Settings)> Cache =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<CollectorRuntimeSettings> GetAsync(CancellationToken cancellationToken = default) => CurrentAsync(database, cancellationToken);

    /// <summary>当前的运行参数，进程内缓存 30 秒；缓存过期时另开一个连接读取。</summary>
    internal static async Task<CollectorRuntimeSettings> CurrentAsync(MySqlDatabase database, CancellationToken ct)
    {
        if (TryGetCached(database, out var cached)) return cached;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return Remember(database, await ReadAsync(connection, null, ct));
    }

    /// <summary>
    /// 当前的运行参数，进程内缓存 30 秒；缓存过期时用调用方已打开的连接（及其事务）读取，不另开连接。
    /// 供已经持有连接的 Store 在查询前取阈值。
    /// </summary>
    internal static async Task<CollectorRuntimeSettings> CurrentAsync(MySqlDatabase database, MySqlConnection connection,
        MySqlTransaction? transaction, CancellationToken ct)
        => TryGetCached(database, out var cached) ? cached : Remember(database, await ReadAsync(connection, transaction, ct));

    /// <summary>不走缓存，直接读当前的运行参数（可在调用方事务内使用；普通一致性读，不加锁）；未迁移或缺行时为默认值。</summary>
    internal static async Task<CollectorRuntimeSettings> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction,
        CancellationToken ct)
    {
        if (!await CollectorRuntimeSettingsSchema.IsMigratedAsync(connection, transaction, ct)) return CollectorRuntimeSettings.Default;
        try
        {
            await using var command = new MySqlCommand(
                "SELECT heartbeat_interval_seconds, web_probe_interval_seconds FROM collector_runtime_settings WHERE id = 1;",
                connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? new(reader.GetInt32(0), reader.GetInt32(1)) : CollectorRuntimeSettings.Default;
        }
        // The table was dropped by the 068 rollback after a positive probe: the rollback is equivalent to the defaults.
        catch (MySqlException exception) when (exception.Number == 1146) { return CollectorRuntimeSettings.Default; }
    }

    /// <summary>使本进程对该数据库的缓存失效（本进程保存后调用）。</summary>
    internal static void Invalidate(MySqlDatabase database) => Cache.TryRemove(database.CacheKey, out _);

    private static bool TryGetCached(MySqlDatabase database, out CollectorRuntimeSettings settings)
    {
        var hit = Cache.TryGetValue(database.CacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow;
        settings = hit ? cached.Settings : CollectorRuntimeSettings.Default;
        return hit;
    }

    private static CollectorRuntimeSettings Remember(MySqlDatabase database, CollectorRuntimeSettings settings)
    {
        Cache[database.CacheKey] = (DateTimeOffset.UtcNow + CacheDuration, settings);
        return settings;
    }

    /// <inheritdoc />
    public async Task<CollectorRuntimeSettingsView> GetViewAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await CollectorRuntimeSettingsSchema.RequireAsync(connection, null, cancellationToken);
        return await ReadViewAsync(connection, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CollectorRuntimeSettingsView> SaveAsync(int heartbeatIntervalSeconds, int? webProbeIntervalSeconds,
        DateTimeOffset? expectedUpdatedAt, Guid actor, CancellationToken cancellationToken = default)
    {
        // 网页探测间隔省略时保留库内原值（安卓网页采集下线后前端不再提交它）；给出时仍按原范围校验。
        if (!CollectorRuntimeSettings.InRange(heartbeatIntervalSeconds,
                webProbeIntervalSeconds ?? CollectorRuntimeSettings.DefaultWebProbeIntervalSeconds))
            throw new CollectorStoreException(CollectorRuntimeSettings.InvalidCode,
                $"心跳间隔须为 {CollectorRuntimeSettings.MinHeartbeatIntervalSeconds}–{CollectorRuntimeSettings.MaxHeartbeatIntervalSeconds} 秒的整数，"
                + $"网页探测间隔可省略，给出时须为 {CollectorRuntimeSettings.MinWebProbeIntervalSeconds}–{CollectorRuntimeSettings.MaxWebProbeIntervalSeconds} 秒的整数。", 400);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await CollectorRuntimeSettingsSchema.RequireAsync(connection, null, cancellationToken);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            // A missing row runs on the defaults, so they are the "old values" of its first change.
            var current = CollectorRuntimeSettings.Default;
            DateTimeOffset? currentAt = null;
            await using (var read = new MySqlCommand("""
                SELECT heartbeat_interval_seconds, web_probe_interval_seconds, updated_at FROM collector_runtime_settings WHERE id = 1 FOR UPDATE;
                """, connection, transaction))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
                if (await reader.ReadAsync(cancellationToken))
                {
                    current = new(reader.GetInt32(0), reader.GetInt32(1));
                    currentAt = Utc(reader.GetDateTime(2));
                }
            if (expectedUpdatedAt is { } expected && (currentAt is null || Microseconds(currentAt.Value) != Microseconds(expected)))
                throw new CollectorStoreException(CollectorRuntimeSettings.VersionConflictCode, "采集参数已被其他管理员修改，请刷新后重试。", 409);
            var requested = new CollectorRuntimeSettings(heartbeatIntervalSeconds, webProbeIntervalSeconds ?? current.WebProbeIntervalSeconds);
            // Re-sending the current values changes nothing: no new audit stamp and no event.
            if (current != requested)
            {
                await using (var write = new MySqlCommand("""
                    INSERT INTO collector_runtime_settings (id, heartbeat_interval_seconds, web_probe_interval_seconds, updated_by, updated_at)
                    VALUES (1, @heartbeat, @probe, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE heartbeat_interval_seconds = VALUES(heartbeat_interval_seconds),
                        web_probe_interval_seconds = VALUES(web_probe_interval_seconds),
                        updated_by = VALUES(updated_by), updated_at = VALUES(updated_at);
                    """, connection, transaction))
                {
                    write.Parameters.AddWithValue("@heartbeat", requested.HeartbeatIntervalSeconds);
                    write.Parameters.AddWithValue("@probe", requested.WebProbeIntervalSeconds);
                    write.Parameters.AddWithValue("@actor", actor.ToString());
                    await write.ExecuteNonQueryAsync(cancellationToken);
                }
                // Same transaction as the change: the audit row exists exactly when the values changed.
                await AppCollectorPoolStore.InsertEventAsync(connection, transaction, new AppCollectorPoolStore.AppEvent(
                    CollectorRuntimeSettings.ChangedEventKind, $"operator:{actor:N}", Detail: new
                    {
                        heartbeatIntervalSeconds = new { from = current.HeartbeatIntervalSeconds, to = requested.HeartbeatIntervalSeconds },
                        webProbeIntervalSeconds = new { from = current.WebProbeIntervalSeconds, to = requested.WebProbeIntervalSeconds },
                    }), cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        // The table was dropped by the 068 rollback after a positive probe.
        catch (MySqlException exception) when (exception.Number == 1146) { throw CollectorRuntimeSettingsSchema.Missing(); }
        Invalidate(database);
        return await ReadViewAsync(connection, cancellationToken);
    }

    private static async Task<CollectorRuntimeSettingsView> ReadViewAsync(MySqlConnection connection, CancellationToken ct)
    {
        try
        {
            await using var command = new MySqlCommand("""
                SELECT s.heartbeat_interval_seconds, s.web_probe_interval_seconds, s.updated_at, BIN_TO_UUID(s.updated_by),
                       COALESCE(NULLIF(TRIM(u.display_name), ''), u.email)
                FROM collector_runtime_settings s LEFT JOIN auth_users u ON u.id = s.updated_by WHERE s.id = 1;
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(CollectorRuntimeSettings.Default, null, null, null);
            return new(new(reader.GetInt32(0), reader.GetInt32(1)), Utc(reader.GetDateTime(2)),
                reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetString(4));
        }
        catch (MySqlException exception) when (exception.Number == 1146) { throw CollectorRuntimeSettingsSchema.Missing(); }
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // DATETIME(6) keeps microseconds: compare at that precision (a client may echo the value with or without the 7th digit).
    private static long Microseconds(DateTimeOffset value) => value.UtcTicks / 10;
}
