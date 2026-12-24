using System.Collections.Concurrent;
using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 模型可见性（迁移 057 model_visibility）的 MySQL 实现，也是运行侧唯一的读取入口：其他模块只通过这里的静态方法取禁用集合
/// 或排除判定（叠加迁移 060 的采集渠道开关，见 <see cref="CollectionChannelStore"/>），不各自查表。缺行视同启用；未迁移时读取为空集合（全部启用）。
/// <list type="bullet">
/// <item><see cref="DisabledAsync(MySqlDatabase, CancellationToken)"/>：进程内缓存 30 秒（API 与 Worker 各自一份），本进程写入后立即失效，
/// 跨进程最多 30 秒延迟；用于目录、品牌目标读取、分析快照等。</item>
/// <item><see cref="ReadDisabledAsync"/>：不走缓存，可在调用方事务内直接读表（普通一致性读，不加锁，不改变锁顺序）；用于 Worker 的时隙处理、
/// 写路径的隐藏行合并与新启用校验。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入（开关实际变化时在同一事务内追加一条记录，迁移 072）。</param>
public sealed class ModelVisibilityStore(MySqlDatabase database, AdminAuditWriter audit) : IModelVisibilityStore
{
    /// <summary>排除判定（禁用模型 + 关闭渠道）的进程内缓存时长。</summary>
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, CollectionExclusion Exclusion)> Cache =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<IReadOnlySet<string>> GetDisabledEnginesAsync(CancellationToken cancellationToken = default)
        => DisabledAsync(database, cancellationToken);

    /// <inheritdoc />
    public Task<CollectionExclusion> GetExclusionAsync(CancellationToken cancellationToken = default)
        => ExclusionAsync(database, cancellationToken);

    /// <inheritdoc />
    public Task<CollectionExclusion> GetTenantExclusionAsync(Guid tenantId, CancellationToken cancellationToken = default)
        => TenantExclusionAsync(database, tenantId, cancellationToken);

    /// <summary>
    /// 租户的排除判定：全系统判定（缓存 30 秒）叠加租户生效套餐不含的模型（<see cref="PlanModelRules"/>，每次直读订阅行，
    /// 兑换 / 指派 / 到期后立即生效）。用于租户侧的目录、读取与预估。
    /// </summary>
    internal static async Task<CollectionExclusion> TenantExclusionAsync(MySqlDatabase database, Guid tenantId, CancellationToken ct)
    {
        var global = await ExclusionAsync(database, ct);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return global.ForPlan(await ReadEffectivePlanAsync(connection, null, tenantId, ct));
    }

    /// <summary>
    /// 不走缓存的租户排除判定（可在调用方事务内使用，普通一致性读，不加锁）：<see cref="ReadExclusionAsync"/> 叠加租户生效套餐不含的模型。
    /// 用于 Worker 时隙、立即采集、写路径的隐藏行合并与新启用校验。
    /// </summary>
    internal static async Task<CollectionExclusion> ReadTenantExclusionAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, CancellationToken ct)
        => (await ReadExclusionAsync(connection, transaction, ct)).ForPlan(await ReadEffectivePlanAsync(connection, transaction, tenantId, ct));

    /// <summary>
    /// 租户生效套餐编码（已到期未降级的付费套餐按 free_trial）；没有订阅行（系统租户）或 024 未迁移时为空，表示不按套餐限制模型。
    /// </summary>
    internal static async Task<string?> ReadEffectivePlanAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId,
        CancellationToken ct)
    {
        try
        {
            await using var command = new MySqlCommand($"""
                SELECT {TenantUsageSql.EffectivePlan(TenantUsageSql.DatabaseClock)} FROM tenant_subscriptions s
                WHERE s.tenant_id = UUID_TO_BIN(@tenant);
                """, connection, transaction);
            command.Parameters.AddWithValue("@tenant", tenantId.ToString());
            return await command.ExecuteScalarAsync(ct) is string code ? code : null;
        }
        catch (MySqlException exception) when (exception.Number == 1146) { return null; }
    }

    /// <summary>当前被禁用的引擎代码，进程内缓存 30 秒；未迁移时为空集合。</summary>
    internal static async Task<IReadOnlySet<string>> DisabledAsync(MySqlDatabase database, CancellationToken ct)
        => (await ExclusionAsync(database, ct)).DisabledEngines;

    /// <summary>
    /// 当前的排除判定（057 禁用模型 + 060 关闭渠道），进程内缓存 30 秒（与 <see cref="DisabledAsync"/> 共用同一缓存与失效点）；
    /// 两张表都未迁移时为 <see cref="CollectionExclusion.None"/>。
    /// </summary>
    internal static async Task<CollectionExclusion> ExclusionAsync(MySqlDatabase database, CancellationToken ct)
    {
        var key = database.CacheKey;
        if (Cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.Exclusion;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var exclusion = await ReadExclusionAsync(connection, null, ct);
        Cache[key] = (DateTimeOffset.UtcNow + CacheDuration, exclusion);
        return exclusion;
    }

    /// <summary>
    /// 不走缓存，直接读当前的排除判定（禁用模型 + 关闭渠道；可在调用方事务内使用，普通一致性读，不加锁、不改变锁顺序）；
    /// 用于 Worker 的时隙处理与 App 计划、写路径的隐藏行合并与新启用校验。未迁移的部分视同全部启用。
    /// </summary>
    internal static async Task<CollectionExclusion> ReadExclusionAsync(MySqlConnection connection, MySqlTransaction? transaction,
        CancellationToken ct)
        => CollectionExclusion.Create(await ReadDisabledAsync(connection, transaction, ct),
            await CollectionChannelStore.ReadDisabledChannelsAsync(connection, transaction, ct));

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
    /// 品牌站点目标中被排除（模型已禁用或渠道已关闭）的目标键（site_targets.target_key，不论是否启用）。<paramref name="exclusion"/>
    /// 为空时不访问数据库。提问平台范围的键就是这些目标键，因此可以用它判定范围里的哪些键被隐藏。<see cref="HiddenTargetKeys.ByModel"/>
    /// 是其中模型已禁用的键（两者同时命中时按模型停用报告）。
    /// </summary>
    internal static async Task<HiddenTargetKeys> HiddenTargetKeysAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, CollectionExclusion exclusion, CancellationToken ct)
    {
        if (exclusion.IsEmpty) return HiddenTargetKeys.None;
        await using var command = new MySqlCommand($"""
            SELECT target_key, provider, engine, {(exclusion.CloroAndroidDisabled ? "device" : "NULL")}, country, locale FROM site_targets
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
            """, connection, transaction);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var byModel = new HashSet<string>(StringComparer.Ordinal);
        var byPlan = new HashSet<string>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var (key, provider, engine) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                var modelHidden = exclusion.IsModelDisabled(engine);
                var planHidden = exclusion.IsPlanExcluded(engine);
                if (exclusion.IsExcluded(engine, provider, reader.IsDBNull(3) ? null : reader.GetString(3)))
                {
                    keys.Add(key);
                    if (modelHidden) byModel.Add(key);
                    if (planHidden) byPlan.Add(key);
                }
                // 063 also expands custom scopes of disabled desktop rows without creating an Android site target.
                if (CloroDeviceRules.SupportsAndroid(provider, engine) && (modelHidden || exclusion.CloroAndroidDisabled))
                {
                    var androidKey = CollectionIdentity.TargetKey(provider, engine, "scraped", reader.GetString(4),
                        reader.GetString(5), null, CloroDeviceRules.Android);
                    keys.Add(androidKey);
                    if (modelHidden) byModel.Add(androidKey);
                    if (planHidden) byPlan.Add(androidKey);
                }
            }
        // App target keys do not depend on the brand: a scope may name the App key of a hidden platform without a stored row.
        foreach (var platform in AppChannelDefinition.Platforms)
        {
            if (!exclusion.IsExcluded(platform.Code, AppChannelDefinition.Provider)) continue;
            var key = CollectionIdentity.AppTargetKey(platform.Code);
            keys.Add(key);
            if (exclusion.IsModelDisabled(platform.Code)) byModel.Add(key);
            if (exclusion.IsPlanExcluded(platform.Code)) byPlan.Add(key);
        }
        // So do the domestic platform keys; only a model disabled system-wide or not in the plan hides one, never a single channel switch.
        foreach (var engine in DomesticPlatformDefinition.Engines.Where(exclusion.IsModelDisabled))
        {
            var key = CollectionIdentity.PlatformTargetKey(engine);
            keys.Add(key);
            byModel.Add(key);
            if (exclusion.IsPlanExcluded(engine)) byPlan.Add(key);
        }
        return new(keys, byModel, byPlan);
    }

    /// <summary>被排除的目标键与其中模型已禁用的键。</summary>
    /// <param name="All">被排除（模型禁用或渠道关闭）的键。</param>
    /// <param name="ByModel">其中模型已禁用的键（含只因套餐不含而排除的模型）。</param>
    /// <param name="ByPlan">其中只因租户套餐不含而排除的模型的键（<see cref="PlanModelRules"/>）。</param>
    internal sealed record HiddenTargetKeys(IReadOnlySet<string> All, IReadOnlySet<string> ByModel, IReadOnlySet<string> ByPlan)
    {
        internal static HiddenTargetKeys None { get; } =
            new(ModelVisibilityRules.NoneDisabled, ModelVisibilityRules.NoneDisabled, ModelVisibilityRules.NoneDisabled);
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
    public async Task<ModelVisibilityView> SetAsync(string engine, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
        string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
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
                write.Parameters.AddWithValue("@actor", actor.UserId.ToString());
                await write.ExecuteNonQueryAsync(cancellationToken);
            }
            // A missing row means enabled: submitting the effective current value is not a change and is not audited.
            var effective = current ?? true;
            if (effective != enabled)
                await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.ModelVisibilitySet,
                    AdminAuditTargetTypes.FeatureFlag, entry.Engine, null, auditReason, new FeatureFlagAuditSummary(effective),
                    new FeatureFlagAuditSummary(enabled)), cancellationToken);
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
