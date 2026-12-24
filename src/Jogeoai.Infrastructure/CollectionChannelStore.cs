using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 采集渠道全局开关（迁移 060 collection_channel_switches，062 加 cloro_android，091 加 web）的 MySQL 实现。缺行按
/// <see cref="CollectionChannelRules.EnabledWhenMissing"/>（国内 API 与网页采集关闭，App 与 Cloro 安卓开启）；未迁移 060 或表已回滚时读取为「全部开启」。
/// 运行侧不直接用本类读开关：<see cref="ModelVisibilityStore.ExclusionAsync"/>（缓存）与 <see cref="ModelVisibilityStore.ReadExclusionAsync"/>
/// （事务内直读）把它与 057 模型开关合成一个 <see cref="CollectionExclusion"/>；这里的写入使同一进程缓存失效。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（开关实际变化时在同一事务内追加一条记录，迁移 072）。</param>
public sealed class CollectionChannelStore(MySqlDatabase database, AdminAuditWriter audit) : ICollectionChannelStore
{
    /// <summary>
    /// 不走缓存，直接读当前已关闭的渠道（可在调用方事务内使用；普通一致性读，不加锁）：enabled = FALSE 的行，加上缺行且
    /// <see cref="CollectionChannelRules.EnabledWhenMissing"/> 为关闭的渠道（国内 API、网页采集；未执行 091 时没有 web 行，所以网页采集按关闭）；
    /// 未迁移 060 或表已回滚时为空集合。
    /// </summary>
    internal static async Task<IReadOnlyList<CollectionChannelSwitch>> ReadDisabledChannelsAsync(MySqlConnection connection,
        MySqlTransaction? transaction, CancellationToken ct)
    {
        if (!await CollectionChannelSchema.IsMigratedAsync(connection, transaction, ct)) return [];
        try
        {
            await using var command = new MySqlCommand("SELECT channel, enabled FROM collection_channel_switches;",
                connection, transaction);
            var rows = new Dictionary<CollectionChannelSwitch, bool>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    if (CollectionChannelRules.TryParseSwitchable(reader.GetString(0), out var channel)) rows[channel] = reader.GetBoolean(1);
            return CollectionChannelRules.Switchable
                .Where(channel => !(rows.TryGetValue(channel, out var enabled) ? enabled : CollectionChannelRules.EnabledWhenMissing(channel)))
                .ToArray();
        }
        // The table was dropped by the 060 rollback after a positive probe: the rollback is equivalent to "all enabled".
        catch (MySqlException exception) when (exception.Number == 1146) { return []; }
    }

    /// <inheritdoc />
    public async Task<CollectionChannelListView> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await CollectionChannelSchema.RequireAsync(connection, null, cancellationToken);
        return new(await ReadViewsAsync(connection, null, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<CollectionChannelView> SetAsync(string channel, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
        string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        if (!CollectionChannelRules.TryParseSwitchable(channel, out var parsed))
            throw new CollectorStoreException(CollectionChannelRules.ChannelNotFoundCode, "采集渠道不存在。", 404);
        var code = CollectionChannelRules.Code(parsed);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await CollectionChannelSchema.RequireAsync(connection, null, cancellationToken);
        if (parsed == CollectionChannelSwitch.CloroAndroid) await DeviceSchema.RequireAsync(connection, null, cancellationToken);
        if (parsed == CollectionChannelSwitch.Web) await WebChannelSchema.RequireAsync(connection, null, cancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            bool? current = null;
            DateTimeOffset? currentAt = null;
            await using (var read = new MySqlCommand(
                "SELECT enabled, updated_at FROM collection_channel_switches WHERE channel = @channel FOR UPDATE;", connection, transaction))
            {
                read.Parameters.AddWithValue("@channel", code);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    current = reader.GetBoolean(0);
                    currentAt = Utc(reader.GetDateTime(1));
                }
            }
            if (expectedUpdatedAt is { } expected && (currentAt is null || Microseconds(currentAt.Value) != Microseconds(expected)))
                throw new CollectorStoreException(CollectionChannelRules.VersionConflictCode, "采集渠道开关已被其他管理员修改，请刷新后重试。", 409);
            // Re-sending the stored state changes nothing (no new audit stamp); a missing row is always written so the state is recorded.
            if (current != enabled)
            {
                await using var write = new MySqlCommand("""
                    INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at)
                    VALUES (@channel, @enabled, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE enabled = VALUES(enabled), updated_by = VALUES(updated_by), updated_at = VALUES(updated_at);
                    """, connection, transaction);
                write.Parameters.AddWithValue("@channel", code);
                write.Parameters.AddWithValue("@enabled", enabled);
                write.Parameters.AddWithValue("@actor", actor.UserId.ToString());
                await write.ExecuteNonQueryAsync(cancellationToken);
            }
            // A missing row takes the per-channel default (api / web off, others on): submitting that effective value is not audited.
            var effective = current ?? CollectionChannelRules.EnabledWhenMissing(parsed);
            if (effective != enabled)
                await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.CollectionChannelSet,
                    AdminAuditTargetTypes.FeatureFlag, code, null, auditReason, new FeatureFlagAuditSummary(effective),
                    new FeatureFlagAuditSummary(enabled)), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        // Shared process cache with the model switches (one exclusion read for every reader of this process).
        ModelVisibilityStore.Invalidate(database);
        return (await ReadViewsAsync(connection, null, cancellationToken)).First(view => view.Channel == parsed);
    }

    private static async Task<IReadOnlyList<CollectionChannelView>> ReadViewsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        CancellationToken ct)
    {
        var rows = new Dictionary<CollectionChannelSwitch, (bool Enabled, DateTimeOffset UpdatedAt, Guid? UpdatedBy, string? UpdatedByName)>();
        await using (var command = new MySqlCommand("""
            SELECT v.channel, v.enabled, v.updated_at, BIN_TO_UUID(v.updated_by), COALESCE(NULLIF(TRIM(u.display_name), ''), u.email)
            FROM collection_channel_switches v LEFT JOIN auth_users u ON u.id = v.updated_by;
            """, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                if (CollectionChannelRules.TryParseSwitchable(reader.GetString(0), out var channel))
                    rows[channel] = (reader.GetBoolean(1), Utc(reader.GetDateTime(2)),
                        reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetString(4));
        // Active brands with an enabled target of the channel's providers (the API channel never counts Cloro targets), or with an enabled domestic
        // platform whose current main or backup channel it is (093): those are the brands a closed switch reaches.
        // cloro_android is listed only after 062, web only after 091 (before it the CHECK refuses the row and the channel reads as closed).
        var affected = new Dictionary<CollectionChannelSwitch, int>();
        var deviceSchema = await DeviceSchema.IsMigratedAsync(connection, transaction, ct);
        var webSchema = await WebChannelSchema.IsMigratedAsync(connection, transaction, ct);
        var switches = CollectionChannelRules.Switchable
            .Where(c => (deviceSchema || c != CollectionChannelSwitch.CloroAndroid) && (webSchema || c != CollectionChannelSwitch.Web)).ToArray();
        var routes = await PlatformRouteSchema.IsMigratedAsync(connection, transaction, ct)
            ? (await PlatformRouteResolver.ReadRoutesAsync(connection, transaction, ct)).GroupBy(route => route.Platform, StringComparer.Ordinal)
                .Select(versions => versions.MaxBy(route => route.Version)!).ToArray()
            : [];
        foreach (var channel in switches)
        {
            CycleChannel? cycle = channel switch { CollectionChannelSwitch.App => CycleChannel.App, CollectionChannelSwitch.Web => CycleChannel.Web, _ => null };
            var platforms = routes.Where(route => cycle is { } own && (route.Primary == own || route.Backup == own)).Select(route => route.Platform).ToArray();
            var providers = CollectionChannelRules.ProvidersOf(channel);
            var predicate = channel == CollectionChannelSwitch.CloroAndroid ? "t.provider = 'cloro' AND t.device = 'android'"
                : $"t.provider IN ({string.Join(", ", providers.Select((_, i) => $"@p{i}"))})";
            if (platforms.Length > 0)
                predicate = $"({predicate} OR t.provider = @platform AND t.engine IN ({string.Join(", ", platforms.Select((_, i) => $"@e{i}"))}))";
            await using var command = new MySqlCommand($"""
                SELECT COUNT(DISTINCT t.site_id) FROM site_targets t
                JOIN sites s ON s.id = t.site_id AND s.tenant_id = t.tenant_id
                WHERE t.enabled = TRUE AND s.status = 'active'
                  AND {predicate};
                """, connection, transaction);
            for (var i = 0; i < providers.Count; i++) command.Parameters.AddWithValue($"@p{i}", providers[i]);
            command.Parameters.AddWithValue("@platform", DomesticPlatformDefinition.Provider);
            for (var i = 0; i < platforms.Length; i++) command.Parameters.AddWithValue($"@e{i}", platforms[i]);
            affected[channel] = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        }
        return switches.Select(channel =>
        {
            var found = rows.TryGetValue(channel, out var row);
            return new CollectionChannelView(channel, CollectionChannelRules.DisplayName(channel), CollectionChannelRules.Description(channel),
                found ? row.Enabled : CollectionChannelRules.EnabledWhenMissing(channel), found ? row.UpdatedAt : null, found ? row.UpdatedBy : null, found ? row.UpdatedByName : null,
                affected.GetValueOrDefault(channel));
        }).ToArray();
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    // DATETIME(6) keeps microseconds: compare at that precision (a client may echo the value with or without the 7th digit).
    private static long Microseconds(DateTimeOffset value) => value.UtcTicks / 10;
}
