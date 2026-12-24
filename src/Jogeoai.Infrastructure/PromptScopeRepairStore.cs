using System.Data;
using System.Runtime.CompilerServices;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>一条可独立复核的审计记录；目标库以服务器 UUID 与库名共同定位。新增检测按所有当前目标到期的一轮估算。</summary>
public sealed record PromptScopeRepairRow(Guid ServerUuid, string Database, Guid TenantId, Guid SiteId, string Brand,
    Guid PromptId, string PromptPreview, uint ConfigVersion, string Classification, string Reason,
    double? ScopeDelaySeconds, string[] ScopeKeys, string[] AddedTargetKeys, int AddedChecks);

/// <summary>只读盘点存量 custom 范围，并在确认清单后按品牌事务重新核验和修复。</summary>
public sealed class PromptScopeRepairStore(MySqlDatabase database, AppChannelOptions app)
{
    internal const string ConvertScope = "可转", KeepScope = "保留", Review = "人工核对";
    internal sealed record Target(string Key, string Provider, bool Enabled, DateTime Created, DateTime Updated, DateTime? Activated);
    private sealed record Brand(Guid Tenant, Guid Site, string Name);
    private sealed record Prompt(Guid Id, string Preview, string? Source, uint Version, DateTime Created, bool Enabled, bool Archived);

    internal static (string Class, string Reason) Classify(uint version, string? source, DateTime created,
        bool archived, IReadOnlyDictionary<string, DateTime> scope, IReadOnlyList<Target> targets, bool appOpen)
    {
        if (archived || version != 1 || string.IsNullOrWhiteSpace(source))
            return (Review, "已归档、配置版本有变化或缺少创建来源");
        if (scope.Count == 0 || scope.Values.Any(time => Math.Abs((time - created).TotalSeconds) > 5))
            return (Review, "缺少范围或范围写入时间与提问创建相差超过 5 秒");
        // A domestic platform target stands where the App targets stood (12-23-domestic-channel-unify); the targets it replaced are off.
        // A web target counts too: 'all' now takes the platform it became, which the prompt may have left out on purpose.
        static bool Domestic(Target t) => MonitoringProviders.IsPlatformChannel(t.Provider);
        var eligible = targets.Where(t => MonitoringProviders.IsMainPlan(t.Provider) || MonitoringProviders.IsDomesticPlatform(t.Provider) || MonitoringProviders.IsWeb(t.Provider)
            || AnswerProviderDefinition.IsRegistered(t.Provider) || appOpen && MonitoringProviders.IsApp(t.Provider)).ToArray();
        if (scope.Keys.Except(eligible.Where(t => t.Enabled && t.Created <= created).Select(t => t.Key)).Any())
            return (Review, "范围含已停用、已迁移或无法追溯的目标键");

        bool PossiblyOn(Target t) => t.Created <= created && (t.Enabled || t.Updated > created);
        // NULL 激活时间的旧行，仅当最后一次保存早于提问时当前启用状态才可用作历史证据。
        bool CertainlyOn(Target t) => t.Enabled && t.Created <= created &&
            (t.Activated is { } since ? since <= created : t.Updated <= created);
        if (eligible.Any(t => !Domestic(t) && CertainlyOn(t) && !scope.ContainsKey(t.Key)))
            return (KeepScope, "创建时确定启用的 API 目标未全选");
        if (eligible.Any(t => !Domestic(t) && PossiblyOn(t) && !CertainlyOn(t)))
            return (Review, "API 目标在提问创建时的启停状态不确定");
        if (eligible.Any(t => Domestic(t) && PossiblyOn(t) && !scope.ContainsKey(t.Key)))
            return (Review, "范围未覆盖创建时可能启用的国内平台");
        return (ConvertScope, "创建时全选且未编辑");
    }

    /// <summary>在同一只读快照中审计所选品牌，每个 custom 提问输出一条记录。</summary>
    public async IAsyncEnumerable<PromptScopeRepairRow> AuditAsync(Guid? tenant, Guid? site,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, ct);
        var identity = await IdentityAsync(connection, tx, ct);
        var brands = new List<Brand>();
        await using (var query = new MySqlCommand("""
            SELECT BIN_TO_UUID(s.tenant_id), BIN_TO_UUID(s.id), s.display_name FROM sites s
            WHERE (@tenant IS NULL OR s.tenant_id=UUID_TO_BIN(@tenant)) AND (@site IS NULL OR s.id=UUID_TO_BIN(@site))
              AND EXISTS (SELECT 1 FROM prompts p WHERE p.site_id=s.id AND p.target_scope='custom')
            ORDER BY s.tenant_id, s.id;
            """, connection, tx))
        {
            query.Parameters.AddWithValue("@tenant", tenant?.ToString()); query.Parameters.AddWithValue("@site", site?.ToString());
            await using var r = await query.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) brands.Add(new(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), r.GetString(2)));
        }
        foreach (var brand in brands)
            foreach (var row in await ReadBrandAsync(connection, tx, brand, identity, ct)) yield return row;
        await tx.CommitAsync(ct);
    }

    private static async Task<(Guid Server, string Name)> IdentityAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("SELECT @@server_uuid, DATABASE();", c, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (Guid.Parse(reader.GetString(0)), reader.GetString(1));
    }

    private static MySqlCommand Scoped(MySqlConnection c, MySqlTransaction tx, Brand b, string sql)
    {
        var command = new MySqlCommand(sql, c, tx);
        command.Parameters.AddWithValue("@tenant", b.Tenant.ToString());
        command.Parameters.AddWithValue("@site", b.Site.ToString());
        return command;
    }

    private async Task<List<PromptScopeRepairRow>> ReadBrandAsync(MySqlConnection c, MySqlTransaction tx,
        Brand b, (Guid Server, string Name) identity, CancellationToken ct)
    {
        var targets = new List<Target>();
        await using (var cmd = Scoped(c, tx, b, """
            SELECT target_key, provider, enabled, created_at, updated_at, monitoring_enabled_at
            FROM site_targets WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site);
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) targets.Add(new(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetDateTime(3),
                r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetDateTime(5)));

        var prompts = new List<Prompt>();
        await using (var cmd = Scoped(c, tx, b, """
            SELECT BIN_TO_UUID(id), LEFT(content,60), creation_source, config_version, created_at, enabled, archived_at IS NOT NULL
            FROM prompts WHERE site_id=UUID_TO_BIN(@site) AND target_scope='custom' ORDER BY id;
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) prompts.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2), r.GetUInt32(3), r.GetDateTime(4), r.GetBoolean(5), r.GetBoolean(6)));

        var scopes = new Dictionary<Guid, Dictionary<string, DateTime>>();
        await using (var cmd = Scoped(c, tx, b, """
            SELECT BIN_TO_UUID(x.prompt_id), x.target_key, x.created_at FROM prompt_target_scopes x
            JOIN prompts p ON p.id=x.prompt_id AND p.site_id=x.site_id AND p.target_scope='custom'
            WHERE x.tenant_id=UUID_TO_BIN(@tenant) AND x.site_id=UUID_TO_BIN(@site);
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var id = Guid.Parse(r.GetString(0));
                if (!scopes.TryGetValue(id, out var scope)) scopes[id] = scope = new(StringComparer.Ordinal);
                scope.Add(r.GetString(1), r.GetDateTime(2));
            }

        var snapshot = await PromptMonitoringScale.ReadAsync(c, tx, b.Tenant, b.Site, ct);
        var checks = snapshot.Targets.ToDictionary(CollectionIdentity.TargetKey, _ => snapshot.SampleCount, StringComparer.Ordinal);
        var appOpen = app.IsOpen(b.Tenant);
        HashSet<Guid> excludedPrompts = [];
        var domesticKeys = new HashSet<string>(StringComparer.Ordinal);
        if (await PlatformRouteSchema.IsConvertedAsync(c, tx, ct))
        {
            excludedPrompts = await AppCollectionStore.ActiveExclusionsAsync(c, tx, b.Tenant, b.Site, ct);
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(c, tx, b.Tenant, ct);
            var available = await PlatformRouteResolver.AvailableAsync(c, tx, appOpen, ct);
            foreach (var t in await AppMonitoringPlan.TargetsAsync(c, tx, b.Tenant, b.Site, ct, CycleChannel.Platform))
                if (!exclusion.IsExcluded(t.Value) && available.Contains(t.Value.Engine)) domesticKeys.Add(CollectionIdentity.TargetKey(t.Value));
        }
        var rows = new List<PromptScopeRepairRow>(prompts.Count);
        foreach (var p in prompts)
        {
            var scope = scopes.GetValueOrDefault(p.Id) ?? [];
            var decision = Classify(p.Version, p.Source, p.Created, p.Archived, scope, targets, appOpen);
            var currentKeys = excludedPrompts.Contains(p.Id) ? checks.Keys.AsEnumerable() : checks.Keys.Concat(domesticKeys);
            string[] added = p.Enabled && !p.Archived ? currentKeys.Except(scope.Keys).Order(StringComparer.Ordinal).ToArray() : [];
            rows.Add(new(identity.Server, identity.Name, b.Tenant, b.Site, b.Name, p.Id, p.Preview, p.Version,
                decision.Class, decision.Reason, scope.Count == 0 ? null : (scope.Values.Min() - p.Created).TotalSeconds,
                scope.Keys.Order(StringComparer.Ordinal).ToArray(), added, added.Sum(key => checks.GetValueOrDefault(key, 1))));
        }
        return rows;
    }

    /// <summary>先核对整份清单的目标库，再锁定每个品牌、重读证据，仅转换仍与已确认记录一致的可转提问。</summary>
    public async Task<int> ApplyAsync(IReadOnlyList<PromptScopeRepairRow> reviewed, TextWriter diagnostics, CancellationToken ct = default)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        var identity = await IdentityAsync(c, null, ct);
        await diagnostics.WriteLineAsync($"目标库 {identity.Name}，MySQL 服务器 UUID {identity.Server:D}");
        if (reviewed.Any(r => r.ServerUuid != identity.Server || r.Database != identity.Name))
            throw new ArgumentException("清单包含其他目标库，需在当前库重新审计。");
        var total = 0;
        foreach (var group in reviewed.Where(r => r.Classification == ConvertScope).GroupBy(r => (r.TenantId, r.SiteId)))
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            var b = new Brand(group.Key.TenantId, group.Key.SiteId, "");
            await using (var tenantLock = Scoped(c, tx, b, "SELECT id FROM tenants WHERE id=UUID_TO_BIN(@tenant) FOR UPDATE;"))
                await tenantLock.ExecuteScalarAsync(ct);
            await using (var siteLock = Scoped(c, tx, b, "SELECT display_name FROM sites WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@site) FOR UPDATE;"))
            {
                if (await siteLock.ExecuteScalarAsync(ct) is not string name) continue;
                b = b with { Name = name };
            }
            // 在建立事务的一致性读视图前锁定被确认的提问；所有业务写入共用品牌锁。
            foreach (var row in group.OrderBy(r => r.PromptId))
            {
                await using var locked = Scoped(c, tx, b, "SELECT id FROM prompts WHERE site_id=UUID_TO_BIN(@site) AND id=UUID_TO_BIN(@id) FOR UPDATE;");
                locked.Parameters.AddWithValue("@id", row.PromptId.ToString());
                await locked.ExecuteScalarAsync(ct);
            }
            var current = (await ReadBrandAsync(c, tx, b, identity, ct)).ToDictionary(r => r.PromptId);
            foreach (var reviewedRow in group)
            {
                if (!current.TryGetValue(reviewedRow.PromptId, out var row) || !MatchesReviewed(row, reviewedRow)) continue;
                await using var update = Scoped(c, tx, b, """
                    UPDATE prompts SET target_scope='all', config_version=config_version+1, updated_at=UTC_TIMESTAMP(6)
                    WHERE site_id=UUID_TO_BIN(@site) AND id=UUID_TO_BIN(@id) AND config_version=@version AND target_scope='custom';
                    """);
                update.Parameters.AddWithValue("@id", row.PromptId.ToString()); update.Parameters.AddWithValue("@version", row.ConfigVersion);
                if (await update.ExecuteNonQueryAsync(ct) != 1) continue;
                await using var delete = Scoped(c, tx, b, """
                    DELETE FROM prompt_target_scopes WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND prompt_id=UUID_TO_BIN(@id);
                    """);
                delete.Parameters.AddWithValue("@id", row.PromptId.ToString());
                await delete.ExecuteNonQueryAsync(ct);
                total++;
            }
            await tx.CommitAsync(ct);
        }
        return total;
    }

    private static bool MatchesReviewed(PromptScopeRepairRow current, PromptScopeRepairRow reviewed) =>
        current.ScopeKeys.SequenceEqual(reviewed.ScopeKeys) && current.AddedTargetKeys.SequenceEqual(reviewed.AddedTargetKeys) &&
        current with { ScopeKeys = reviewed.ScopeKeys, AddedTargetKeys = reviewed.AddedTargetKeys } == reviewed;
}
