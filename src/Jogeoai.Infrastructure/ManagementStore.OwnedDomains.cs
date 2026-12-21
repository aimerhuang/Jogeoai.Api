using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 信源管理「自有域名」的写入：附加域名的增删复用品牌配置写入（<see cref="UpdateBrandRows"/>：ReplaceTerms 冲突检查 + BumpRevision），
/// 并在同一事务中按新域名集合重算本品牌全部发布链接的 ownership_match（只改这一列）；备注存 089 的 site_owned_domain_notes。
/// 锁顺序与 PATCH 品牌相同：tenants → sites / site_brand_settings → subject_terms → content_publication_links。
/// </summary>
public sealed partial class ManagementStore
{
    private const int OwnershipUpdateChunk = 500;

    /// <inheritdoc />
    public async Task<OwnedDomainWriteResult> AddOwnedDomainAsync(Guid tenantId, Guid siteId, OwnedDomainCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.ExpectedVersion is null) throw Error("CONFIG_VERSION_REQUIRED", "请提供 expectedVersion。", 400);
        var domain = NormalizeDomain(request.Domain ?? "");
        var note = SourceManagementRules.NormalizeNote(request.Note);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockTenant(connection, transaction, tenantId, cancellationToken);
        var current = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
        if (current[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        if (request.ExpectedVersion.Value != uint.Parse(current[6])) throw Error("CONFIG_VERSION_CONFLICT", "品牌配置版本已变化。", 409);
        var terms = await ReadTerms(connection, transaction, siteId, "brand", siteId, cancellationToken);
        var primary = NormalizeOptionalDomain(current[1]);
        var canonical = CitationDomainRules.CanonicalHost(domain);
        // www.example.com and example.com are the same owned host for every ownership rule, so they count as a duplicate.
        if (new[] { primary }.Concat(terms.Domains).Any(existing => existing is not null
                && (existing == domain || canonical is not null && CitationDomainRules.CanonicalHost(existing) == canonical)))
            throw Error("OWNED_DOMAIN_EXISTS", "该域名已是本品牌的自有域名。", 409);
        var domains = terms.Domains.Append(domain).ToArray();
        await UpdateBrandRows(connection, transaction, tenantId, siteId, current[0], primary, current[3], current[4], current[5],
            current[2], null, null, null, null, BrandTerms(current[0], primary, terms.Aliases, domains), cancellationToken);
        if (note is not null) await TryWriteNoteAsync(connection, transaction, tenantId, siteId, domain, note, cancellationToken);
        var changed = await RecomputeOwnershipAsync(connection, transaction, tenantId, siteId, primary, domains, Bool(current[11]),
            cancellationToken);
        var version = await ConfigVersionAsync(connection, transaction, siteId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new OwnedDomainWriteResult(domain, version, changed);
    }

    /// <inheritdoc />
    public async Task<OwnedDomainWriteResult> RemoveOwnedDomainAsync(Guid tenantId, Guid siteId, string domain, uint? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        if (expectedVersion is null) throw Error("CONFIG_VERSION_REQUIRED", "请提供 expectedVersion。", 400);
        var key = NormalizeDomain(domain ?? "");
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockTenant(connection, transaction, tenantId, cancellationToken);
        var current = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
        if (current[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        var terms = await ReadTerms(connection, transaction, siteId, "brand", siteId, cancellationToken);
        var primary = NormalizeOptionalDomain(current[1]);
        if (!terms.Domains.Contains(key, StringComparer.Ordinal))
        {
            var canonical = CitationDomainRules.CanonicalHost(key);
            if (primary is not null && (primary == key || canonical is not null && CitationDomainRules.CanonicalHost(primary) == canonical))
                throw Error("PRIMARY_DOMAIN_LOCKED", "主域名不能在这里删除，请在团队管理的品牌设置中修改。", 400);
            throw Error("RESOURCE_NOT_FOUND", "该域名不是本品牌的附加域名。", 404);
        }
        if (expectedVersion.Value != uint.Parse(current[6])) throw Error("CONFIG_VERSION_CONFLICT", "品牌配置版本已变化。", 409);
        var domains = terms.Domains.Where(existing => existing != key).ToArray();
        await UpdateBrandRows(connection, transaction, tenantId, siteId, current[0], primary, current[3], current[4], current[5],
            current[2], null, null, null, null, BrandTerms(current[0], primary, terms.Aliases, domains), cancellationToken);
        await TryWriteNoteAsync(connection, transaction, tenantId, siteId, key, null, cancellationToken);
        var changed = await RecomputeOwnershipAsync(connection, transaction, tenantId, siteId, primary, domains, Bool(current[11]),
            cancellationToken);
        var version = await ConfigVersionAsync(connection, transaction, siteId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new OwnedDomainWriteResult(key, version, changed);
    }

    /// <inheritdoc />
    public async Task<OwnedDomainNoteView> SetOwnedDomainNoteAsync(Guid tenantId, Guid siteId, string domain, string? note,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeDomain(domain ?? "");
        var value = SourceManagementRules.NormalizeNote(note);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await OwnedDomainNoteSchema.IsMigratedAsync(connection, null, cancellationToken)) throw OwnedDomainNoteSchema.NotMigrated();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // The site row lock serialises the note with a concurrent removal of the same additional domain.
        var current = await LockSite(connection, transaction, tenantId, siteId, cancellationToken);
        if (current[2] != "active") throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        var terms = await ReadTerms(connection, transaction, siteId, "brand", siteId, cancellationToken);
        if (NormalizeOptionalDomain(current[1]) != key && !terms.Domains.Contains(key, StringComparer.Ordinal))
            throw Error("RESOURCE_NOT_FOUND", "该域名不是本品牌的自有域名。", 404);
        if (!await TryWriteNoteAsync(connection, transaction, tenantId, siteId, key, value, cancellationToken))
            throw OwnedDomainNoteSchema.NotMigrated();
        await transaction.CommitAsync(cancellationToken);
        return new OwnedDomainNoteView(key, value);
    }

    /// <summary>写入（note 非空）或删除（note 为 null）一条备注；089 未执行时不写并返回 false。</summary>
    private static async Task<bool> TryWriteNoteAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId,
        string domain, string? note, CancellationToken cancellationToken)
    {
        if (!await OwnedDomainNoteSchema.IsMigratedAsync(connection, transaction, cancellationToken)) return false;
        try
        {
            if (note is null)
                await Exec(connection, transaction,
                    "DELETE FROM site_owned_domain_notes WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND domain = @domain;",
                    cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@domain", domain));
            else
                await Exec(connection, transaction, """
                    INSERT INTO site_owned_domain_notes (site_id, tenant_id, domain, note, created_at, updated_at)
                    VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), @domain, @note, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE note = VALUES(note), updated_at = VALUES(updated_at);
                    """, cancellationToken, ("@site", siteId.ToString()), ("@tenant", tenantId.ToString()), ("@domain", domain),
                    ("@note", note));
            return true;
        }
        // 089 rolled back while this process had cached "migrated": a failed statement does not abort the transaction.
        catch (MySqlException exception) when (OwnedDomainNoteSchema.IsMissingTable(exception))
        {
            OwnedDomainNoteSchema.Forget(connection);
            return false;
        }
    }

    /// <summary>
    /// 按新的品牌域名集合重算本品牌全部发布链接（含已停用的，避免恢复时沿用旧值）的 ownership_match，规则与写入链接时的
    /// <see cref="ContentStore.ComputeOwnership"/> 相同；只更新取值变化的行，返回变化条数。
    /// </summary>
    private static async Task<int> RecomputeOwnershipAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        Guid siteId, string? primary, IReadOnlyList<string> additional, bool includeSubdomains, CancellationToken cancellationToken)
    {
        // ComputeOwnership only reads the domains and the subdomain switch.
        var brand = new BrandView(siteId, "", primary, [], additional, "", "", "", "active", 0, default, default,
            IncludeSubdomains: includeSubdomains);
        var rows = await Rows(connection, transaction, """
            SELECT BIN_TO_UUID(p.id), r.url_normalized, p.ownership_match
            FROM content_publication_links p
            JOIN content_references r ON r.tenant_id = p.tenant_id AND r.id = p.reference_id
            WHERE p.tenant_id = UUID_TO_BIN(@tenant) AND p.site_id = UUID_TO_BIN(@site)
            FOR UPDATE OF p;
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()));
        var changes = rows
            .Select(row => (Id: row[0], Old: row[2].Length == 0 ? (bool?)null : Bool(row[2]),
                New: ContentStore.ComputeOwnership(row[1], brand)))
            .Where(row => row.Old != row.New)
            .ToArray();
        foreach (var group in changes.GroupBy(row => row.New))
        foreach (var chunk in group.Chunk(OwnershipUpdateChunk))
        {
            var placeholders = string.Join(',', chunk.Select((_, index) => $"UUID_TO_BIN(@link{index})"));
            var parameters = new List<(string, object?)>
            {
                ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()), ("@ownership", group.Key)
            };
            parameters.AddRange(chunk.Select((row, index) => ($"@link{index}", (object?)row.Id)));
            await Exec(connection, transaction, $"""
                UPDATE content_publication_links SET ownership_match = @ownership
                WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND id IN ({placeholders});
                """, cancellationToken, [.. parameters]);
        }
        return changes.Length;
    }

    private static async Task<uint> ConfigVersionAsync(MySqlConnection connection, MySqlTransaction transaction, Guid siteId,
        CancellationToken cancellationToken)
    {
        var row = await Row(connection, transaction, "SELECT subject_config_version FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);",
            cancellationToken, ("@site", siteId.ToString()));
        return uint.Parse(row![0]);
    }
}
