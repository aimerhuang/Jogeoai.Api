using System.Collections.Concurrent;
using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 模型可见性（迁移 057 model_visibility）的 MySQL 实现，也是运行侧唯一的读取入口：其他模块只通过这里的静态方法取禁用集合，
/// 不各自查表。缺行视同启用；未迁移时读取为空集合（全部启用）。
/// <list type="bullet">
/// <item><see cref="DisabledAsync(MySqlDatabase, CancellationToken)"/>：进程内缓存 30 秒（API 与 Worker 各自一份），本进程写入后立即失效，
/// 跨进程最多 30 秒延迟；用于目录、品牌目标读取、分析快照等。</item>
/// <item><see cref="ReadDisabledAsync"/>：不走缓存，可在调用方事务内直接读表（普通一致性读，不加锁，不改变锁顺序）；用于 Worker 的时隙处理、
/// 写路径的隐藏行合并与新启用校验。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
public sealed class ModelVisibilityStore(MySqlDatabase database) : IModelVisibilityStore
{
    /// <summary>禁用集合的进程内缓存时长。</summary>
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, IReadOnlySet<string> Disabled)> Cache =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<IReadOnlySet<string>> GetDisabledEnginesAsync(CancellationToken cancellationToken = default)
        => DisabledAsync(database, cancellationToken);

    /// <summary>当前被禁用的引擎代码，进程内缓存 30 秒；未迁移时为空集合。</summary>
    internal static async Task<IReadOnlySet<string>> DisabledAsync(MySqlDatabase database, CancellationToken ct)
    {
        var key = database.CacheKey;
        if (Cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.Disabled;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var disabled = await ReadDisabledAsync(connection, null, ct);
        Cache[key] = (DateTimeOffset.UtcNow + CacheDuration, disabled);
        return disabled;
    }

    /// <summary>不走缓存，直接读当前被禁用的引擎代码（可在调用方事务内使用；普通一致性读，不加锁）；未迁移时为空集合。</summary>
    internal static async Task<IReadOnlySet<string>> ReadDisabledAsync(MySqlConnection connection, MySqlTransaction? transaction,
        CancellationToken ct)
    {
        if (!await ModelVisibilitySchema.IsMigratedAsync(connection, transaction, ct)) return ModelVisibilityRules.NoneDisabled;
        try
        {
            await using var command = new MySqlCommand("SELECT engine FROM model_visibility WHERE enabled = FALSE;", connection, transaction);
            var engines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) engines.Add(reader.GetString(0));
            return ModelVisibilityRules.DisabledSet(engines);
        }
        // The table was dropped by the 057 rollback after a positive probe: the rollback is equivalent to "all enabled".
        catch (MySqlException exception) when (exception.Number == 1146) { return ModelVisibilityRules.NoneDisabled; }
    }

    /// <summary>使本进程对该数据库的缓存失效（本进程写入后调用）。</summary>
    internal static void Invalidate(MySqlDatabase database) => Cache.TryRemove(database.CacheKey, out _);

    /// <summary>
    /// 品牌站点目标中属于已禁用模型的目标键（site_targets.target_key，不论是否启用）。<paramref name="disabled"/> 为空时不访问数据库。
    /// 提问平台范围的键就是这些目标键，因此可以用它判定范围里的哪些键被隐藏。
    /// </summary>
    internal static async Task<IReadOnlySet<string>> HiddenTargetKeysAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, IReadOnlySet<string> disabled, CancellationToken ct)
    {
        if (disabled.Count == 0) return ModelVisibilityRules.NoneDisabled;
        var engines = disabled.ToArray();
        await using var command = new MySqlCommand($"""
            SELECT target_key FROM site_targets
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
              AND engine IN ({string.Join(", ", engines.Select((_, i) => $"@e{i}"))});
            """, connection, transaction);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        for (var i = 0; i < engines.Length; i++) command.Parameters.AddWithValue($"@e{i}", engines[i]);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) keys.Add(reader.GetString(0));
        // App target keys do not depend on the brand: a scope may name the App key of a disabled platform without a stored row.
        foreach (var engine in engines.Where(AppChannelDefinition.SupportsEngine)) keys.Add(CollectionIdentity.AppTargetKey(engine));
        return keys;
    }

    /// <inheritdoc />
    public async Task<ModelVisibilityListView> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await ModelVisibilitySchema.RequireAsync(connection, null, cancellationToken);
        return new(await ReadViewsAsync(connection, null, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<ModelVisibilityView> SetAsync(string engine, bool enabled, DateTimeOffset? expectedUpdatedAt, Guid actor,
        CancellationToken cancellationToken = default)
    {
        var entry = ModelCatalog.TryGet(engine)
            ?? throw new CollectorStoreException(ModelVisibilityRules.ModelNotFoundCode, "模型不存在。", 404);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await ModelVisibilitySchema.RequireAsync(connection, null, cancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            bool? current = null;
            DateTimeOffset? currentAt = null;
            await using (var read = new MySqlCommand(
                "SELECT enabled, updated_at FROM model_visibility WHERE engine = @engine FOR UPDATE;", connection, transaction))
            {
                read.Parameters.AddWithValue("@engine", entry.Engine);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    current = reader.GetBoolean(0);
                    currentAt = Utc(reader.GetDateTime(1));
                }
            }
            if (expectedUpdatedAt is { } expected && (currentAt is null || Microseconds(currentAt.Value) != Microseconds(expected)))
                throw new CollectorStoreException(ModelVisibilityRules.VersionConflictCode, "模型可见性已被其他管理员修改，请刷新后重试。", 409);
            // Re-sending the current state changes nothing (no new audit stamp); a missing row is written so the change is recorded.
            if (current != enabled)
            {
                await using var write = new MySqlCommand("""
                    INSERT INTO model_visibility (engine, enabled, updated_by, updated_at)
                    VALUES (@engine, @enabled, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE enabled = VALUES(enabled), updated_by = VALUES(updated_by), updated_at = VALUES(updated_at);
                    """, connection, transaction);
                write.Parameters.AddWithValue("@engine", entry.Engine);
                write.Parameters.AddWithValue("@enabled", enabled);
                write.Parameters.AddWithValue("@actor", actor.ToString());
                await write.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        Invalidate(database);
        return (await ReadViewsAsync(connection, null, cancellationToken)).First(view => view.Engine == entry.Engine);
    }

    private static async Task<IReadOnlyList<ModelVisibilityView>> ReadViewsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        CancellationToken ct)
    {
        var rows = new Dictionary<string, (bool Enabled, DateTimeOffset UpdatedAt, Guid? UpdatedBy, string? UpdatedByName)>(StringComparer.Ordinal);
        await using (var command = new MySqlCommand("""
            SELECT v.engine, v.enabled, v.updated_at, BIN_TO_UUID(v.updated_by), COALESCE(NULLIF(TRIM(u.display_name), ''), u.email)
            FROM model_visibility v LEFT JOIN auth_users u ON u.id = v.updated_by;
            """, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows[ModelCatalog.Normalize(reader.GetString(0))] = (reader.GetBoolean(1), Utc(reader.GetDateTime(2)),
                    reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetString(4));
        // Active brands with an enabled target of the engine on any channel (API, web or App).
        var affected = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var command = new MySqlCommand("""
            SELECT t.engine, COUNT(DISTINCT t.site_id) FROM site_targets t
            JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
            WHERE t.enabled = TRUE AND s.status = 'active'
            GROUP BY t.engine;
            """, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                affected[ModelCatalog.Normalize(reader.GetString(0))] = Convert.ToInt32(reader.GetValue(1));
        return ModelCatalog.All.Select(entry =>
        {
            var found = rows.TryGetValue(entry.Engine, out var row);
            return new ModelVisibilityView(entry.Engine, entry.DisplayName, entry.Group, entry.Order, !found || row.Enabled,
                found ? row.UpdatedAt : null, found ? row.UpdatedBy : null, found ? row.UpdatedByName : null,
                affected.GetValueOrDefault(entry.Engine));
        }).ToArray();
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // DATETIME(6) keeps microseconds: compare at that precision (a client may echo the value with or without the 7th digit).
    private static long Microseconds(DateTimeOffset value) => value.UtcTicks / 10;
}
