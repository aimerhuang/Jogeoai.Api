using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.SiteReports.SiteReportSql;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>
/// site_reports（迁移 097）与它的积分：reserve / capture / release 流水通过 credit_ledger.site_report_id 关联，外部流水号由报告标识得出，每种只有一笔。
/// 锁顺序：团队 → 报告 → 积分账户。结算与退回不锁团队，只从报告开始；两者都在锁内核对仍是 held，所以清理与结算同时发生时只有一个生效。
/// </summary>
/// <param name="database">应用数据库。</param>
public sealed class SiteReportStore(MySqlDatabase database) : ISiteReportStore
{
    private const int MaxListed = 200;

    private const string RecordSql = """
        SELECT BIN_TO_UUID(id), BIN_TO_UUID(tenant_id), BIN_TO_UUID(site_id), source, status, brand_name, host, url, result_json, diagnosis_json,
               charge_status, credits, error_code, created_at, completed_at, charged_at
        FROM site_reports
        """;

    private sealed record Brand(Guid SiteId, string Name, IReadOnlyList<string> Hosts);

    /// <inheritdoc />
    public async Task<SiteReportRecord> ClaimAsync(Guid tenantId, Guid userId, Guid checkId, Guid? currentSiteId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Finishing the onboarding holds the same lock: a report is either seen there or finds the finished brand here.
        await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
        var brands = await BrandsAsync(connection, transaction, tenantId, null, cancellationToken);
        var current = currentSiteId is null ? null : brands.FirstOrDefault(brand => brand.SiteId == currentSiteId) ?? throw BrandNotFound();
        // Claimed before: the same report again, also after the snapshot has expired.
        if (await OneAsync(connection, transaction, "WHERE tenant_id = UUID_TO_BIN(@tenant) AND snapshot_id = UUID_TO_BIN(@check)", cancellationToken,
            ("@tenant", tenantId), ("@check", checkId)) is { } claimed)
        {
            if (claimed.SiteId is null && Choose(brands, claimed.Result!, current) is { } home)
            {
                await AttachAsync(connection, transaction, tenantId, home.SiteId, home.Name, cancellationToken);
                claimed = claimed with { SiteId = home.SiteId, BrandName = home.Name };
            }
            await transaction.CommitAsync(cancellationToken);
            return claimed;
        }
        var snapshot = (await RowsAsync(connection, transaction, """
            SELECT result_json FROM site_check_snapshots WHERE id = UUID_TO_BIN(@check) AND expires_at > UTC_TIMESTAMP(6);
            """, reader => reader.GetString(0), cancellationToken, ("@check", checkId))).FirstOrDefault() ?? throw CheckNotFound();
        var used = await RowsAsync(connection, transaction, "SELECT 1 FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant) AND free_slot = 1;",
            _ => true, cancellationToken, ("@tenant", tenantId));
        if (used.Count > 0) throw FreeUsed();
        var brand = Choose(brands, Content<SiteCheckResult>(snapshot)!, current);
        await EnsureAccountAsync(connection, transaction, tenantId, cancellationToken);
        var id = Guid.NewGuid();
        try
        {
            // The content is copied inside the database, so the report holds exactly what was saved.
            var copied = await ExecAsync(connection, transaction, """
                INSERT INTO site_reports (id, tenant_id, site_id, source, snapshot_id, free_slot, status, brand_name, host, url, schema_version,
                    result_json, diagnosis_json, charge_status, credits, requested_by, created_at, completed_at)
                SELECT UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'homepage', id, 1, 'ready', @brand, host, url, schema_version,
                    result_json, diagnosis_json, 'none', 0, UUID_TO_BIN(@user), UTC_TIMESTAMP(6), created_at
                FROM site_check_snapshots WHERE id = UUID_TO_BIN(@check);
                """, cancellationToken, ("@id", id), ("@tenant", tenantId), ("@site", brand?.SiteId), ("@brand", brand?.Name), ("@user", userId), ("@check", checkId));
            // Deleted by the cleanup since it was read above.
            if (copied == 0) throw CheckNotFound();
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { throw FreeUsed(); }
        var report = (await OneAsync(connection, transaction, "WHERE id = UUID_TO_BIN(@id)", cancellationToken, ("@id", id)))!;
        await transaction.CommitAsync(cancellationToken);
        return report;
    }

    /// <summary>
    /// 引导完成，或引导之后新建品牌时，在同一个事务里把还没有品牌的报告归到这个品牌，并把它的首页报告改用现在的品牌名称；没有执行 097 时不做任何事。调用方持有团队行锁。
    /// </summary>
    internal static async Task AttachUnassignedAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId, string brandName, CancellationToken ct)
    {
        if (!await SiteReportSchema.IsMigratedAsync(connection, transaction, ct)) return;
        // 097 rolled back while this process had seen it: a failed statement does not end the transaction, and the onboarding goes on.
        try { await AttachAsync(connection, transaction, tenantId, siteId, brandName, ct); }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoSuchTable) { }
    }

    private static Task AttachAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid siteId, string brandName, CancellationToken ct) =>
        ExecAsync(connection, transaction, """
            UPDATE site_reports SET site_id = UUID_TO_BIN(@site), brand_name = @brand WHERE tenant_id = UUID_TO_BIN(@tenant)
                AND (site_id IS NULL OR site_id = UUID_TO_BIN(@site) AND source = 'homepage');
            """, ct, ("@site", siteId), ("@brand", brandName), ("@tenant", tenantId));

    /// <inheritdoc />
    public async Task<SiteReportListView> ListAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var brand = (await BrandsAsync(connection, null, tenantId, siteId, cancellationToken)).FirstOrDefault() ?? throw BrandNotFound();
        // Only what a row shows is taken out of the content, which can be large.
        var items = await RowsAsync(connection, null, $"""
            SELECT BIN_TO_UUID(id), source, status, host, url, JSON_UNQUOTE(JSON_EXTRACT(result_json, '$.checkedAt')),
                   JSON_EXTRACT(diagnosis_json, '$.dimensions[*].key'), JSON_EXTRACT(diagnosis_json, '$.dimensions[*].title'),
                   JSON_EXTRACT(diagnosis_json, '$.dimensions[*].level'), JSON_EXTRACT(diagnosis_json, '$.dimensions[*].factorLevels'),
                   COALESCE(JSON_LENGTH(diagnosis_json, '$.priorities'), 0), charge_status, error_code, created_at
            FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
            ORDER BY created_at DESC, id DESC LIMIT {MaxListed};
            """, reader =>
            {
                var (keys, titles, levels, factors) = (Values<string>(reader.Text(6)), Values<string>(reader.Text(7)), Values<string>(reader.Text(8)), Values<string[]>(reader.Text(9)));
                var status = Parse<SiteReportStatus>(reader.GetString(2));
                return new SiteReportListItem(Guid.Parse(reader.GetString(0)), Parse<SiteReportSource>(reader.GetString(1)), status, reader.GetString(3), reader.GetString(4),
                    reader.Text(5) is { } time ? JsonSerializer.Deserialize<DateTimeOffset>($"\"{time}\"") : null,
                    [.. keys.Select((key, index) => new SiteReportLevel(key, titles[index], levels[index], factors[index]))], Convert.ToInt32(reader.GetValue(10)),
                    reader.GetString(11) == "captured", status == SiteReportStatus.Failed ? SiteReportRules.FailureReason(reader.Text(12)) : null, reader.Time(13)!.Value);
            }, cancellationToken, ("@tenant", tenantId), ("@site", siteId));
        return new SiteReportListView(items, SiteReportRules.UnitPrice, await AvailableAsync(connection, null, tenantId, string.Empty, cancellationToken), brand.Hosts);

        static T[] Values<T>(string? json) => json is null ? [] : JsonSerializer.Deserialize<T[]>(json)!;
    }

    /// <inheritdoc />
    public async Task<SiteReportRecord?> FindAsync(Guid tenantId, Guid siteId, Guid reportId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await OneAsync(connection, null, "WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@id)", cancellationToken,
            ("@tenant", tenantId), ("@site", siteId), ("@id", reportId));
    }

    /// <inheritdoc />
    public async Task<SiteReportHold> ReserveAsync(SiteReportOrder order, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockTenantAsync(connection, transaction, order.TenantId, cancellationToken);
        // A replay is answered before the brand, the balance or a running report is looked at.
        if (await OneAsync(connection, transaction, "WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key", cancellationToken,
            ("@tenant", order.TenantId), ("@key", order.IdempotencyKey)) is { } known)
        {
            if (known.SiteId != order.SiteId || !string.IsNullOrWhiteSpace(order.Host) && Canonical(known.Host) != Canonical(order.Host))
                throw new CollectorStoreException("IDEMPOTENCY_CONFLICT", "幂等键已用于不同的生成请求。", 409);
            await transaction.CommitAsync(cancellationToken);
            return new SiteReportHold(known, false);
        }
        var brand = (await BrandsAsync(connection, transaction, order.TenantId, order.SiteId, cancellationToken)).FirstOrDefault() ?? throw BrandNotFound();
        var host = Allowed(brand, order.Host);
        var running = await RowsAsync(connection, transaction, """
            SELECT BIN_TO_UUID(id), lease_until < UTC_TIMESTAMP(6) FROM site_reports
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND active_slot = 1;
            """, reader => (Id: Guid.Parse(reader.GetString(0)), Expired: Convert.ToInt32(reader.GetValue(1)) == 1), cancellationToken,
            ("@tenant", order.TenantId), ("@site", order.SiteId));
        foreach (var (id, expired) in running)
        {
            if (!expired) throw AlreadyGenerating();
            await ReleaseAsync(connection, transaction, order.TenantId, id, SiteReportErrorCodes.Interrupted, cancellationToken);
        }
        // Every failed run is refunded, but its model calls have been made.
        var failures = await RowsAsync(connection, transaction, $"""
            SELECT COUNT(*) FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant) AND status = 'failed' AND created_at > UTC_TIMESTAMP(6) - INTERVAL 1 DAY
                AND error_code NOT IN ('{SiteReportErrorCodes.SiteUnreachable}', '{SiteReportErrorCodes.Interrupted}', 'QUEUE_FULL');
            """, reader => reader.GetInt32(0), cancellationToken, ("@tenant", order.TenantId));
        if (failures[0] >= SiteReportRules.MaxDailyFailures)
            throw new CollectorStoreException(SiteReportErrorCodes.TooManyFailures, "今天已经多次没有生成成功，积分都已退回，请明天再试。", 429);
        await EnsureAccountAsync(connection, transaction, order.TenantId, cancellationToken);
        if (await AvailableAsync(connection, transaction, order.TenantId, "FOR UPDATE", cancellationToken) < SiteReportRules.UnitPrice) throw Insufficient();
        var report = Guid.NewGuid();
        try
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO site_reports (id, tenant_id, site_id, source, status, active_slot, lease_until, brand_name, host, url, schema_version,
                    charge_status, credits, idempotency_key, requested_by, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'console', 'generating', 1, UTC_TIMESTAMP(6) + INTERVAL @lease SECOND,
                    @brand, @host, CONCAT('https://', @host, '/'), @version, 'held', @credits, @key, UUID_TO_BIN(@user), UTC_TIMESTAMP(6));
                """, cancellationToken, ("@id", report), ("@tenant", order.TenantId), ("@site", order.SiteId), ("@lease", (int)SiteReportRules.Lease.TotalSeconds),
                ("@brand", brand.Name), ("@host", host), ("@version", SiteReportRules.SchemaVersion), ("@credits", SiteReportRules.UnitPrice),
                ("@key", order.IdempotencyKey), ("@user", order.UserId));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { throw AlreadyGenerating(); }
        await HoldCreditsAsync(connection, transaction, order.TenantId, report, order.UserId, SiteReportRules.UnitPrice, cancellationToken);
        var created = (await OneAsync(connection, transaction, "WHERE id = UUID_TO_BIN(@id)", cancellationToken, ("@id", report)))!;
        // Not cancelled by a visitor who leaves: a report that is committed has to be started by the caller.
        await transaction.CommitAsync(CancellationToken.None);
        return new SiteReportHold(created, true);
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(Guid tenantId, Guid reportId, SiteCheckResult result, SiteDiagnosis diagnosis, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await LockHeldAsync(connection, transaction, tenantId, reportId, cancellationToken) is not { } held) return false;
        await ExecAsync(connection, transaction, """
            UPDATE site_reports SET status = 'ready', active_slot = NULL, lease_until = NULL, url = @url, result_json = @result, diagnosis_json = @diagnosis,
                charge_status = 'captured', completed_at = UTC_TIMESTAMP(6), charged_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            """, cancellationToken, ("@url", result.FinalUrl ?? result.Url), ("@result", JsonSerializer.Serialize(result, Json)),
            ("@diagnosis", JsonSerializer.Serialize(diagnosis, Json)), ("@id", reportId));
        await CaptureCreditsAsync(connection, transaction, tenantId, reportId, held.UserId, held.Credits, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> ReleaseAsync(Guid tenantId, Guid reportId, string errorCode, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var released = await ReleaseAsync(connection, transaction, tenantId, reportId, errorCode, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return released;
    }

    /// <inheritdoc />
    public async Task RequireAffordableAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (await AvailableAsync(connection, null, tenantId, string.Empty, cancellationToken) < SiteReportRules.UnitPrice) throw Insufficient();
    }

    /// <inheritdoc />
    public async Task<bool> PurchaseAsync(Guid tenantId, Guid siteId, Guid reportId, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
        var state = (await RowsAsync(connection, transaction, """
            SELECT status, charge_status FROM site_reports
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@id) FOR UPDATE;
            """, reader => $"{reader.GetString(0)}/{reader.GetString(1)}", cancellationToken, ("@tenant", tenantId), ("@site", siteId), ("@id", reportId))).FirstOrDefault()
            ?? throw new CollectorStoreException("RESOURCE_NOT_FOUND", "报告不存在。", 404);
        if (state == "ready/captured") return false;
        if (state != "ready/none") throw new CollectorStoreException(SiteReportErrorCodes.NotReady, "报告还没有生成好。", 409);
        await EnsureAccountAsync(connection, transaction, tenantId, cancellationToken);
        if (await AvailableAsync(connection, transaction, tenantId, "FOR UPDATE", cancellationToken) < SiteReportRules.UnitPrice) throw Insufficient();
        await ExecAsync(connection, transaction, """
            UPDATE site_reports SET charge_status = 'captured', credits = @credits, charged_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);
            """, cancellationToken, ("@credits", SiteReportRules.UnitPrice), ("@id", reportId));
        await HoldCreditsAsync(connection, transaction, tenantId, reportId, userId, SiteReportRules.UnitPrice, cancellationToken);
        await CaptureCreditsAsync(connection, transaction, tenantId, reportId, userId, SiteReportRules.UnitPrice, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(Guid TenantId, Guid ReportId)>> ListInterruptedAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await SiteReportSchema.IsMigratedAsync(connection, null, cancellationToken)) return [];
        return await RowsAsync(connection, null, """
            SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(id) FROM site_reports
            WHERE status = 'generating' AND lease_until < UTC_TIMESTAMP(6) ORDER BY lease_until LIMIT @limit;
            """, reader => (Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))), cancellationToken, ("@limit", limit));
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = database.CreateConnection();
        try
        {
            await connection.OpenAsync(ct);
            await SiteReportSchema.RequireAsync(connection, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // Must be the first statement of a transaction: what is read afterwards then includes everything committed under the same lock.
    private static async Task LockTenantAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, CancellationToken ct)
    {
        var status = (await RowsAsync(connection, transaction, "SELECT status FROM tenants WHERE id = UUID_TO_BIN(@tenant) FOR UPDATE;", reader => reader.GetString(0), ct,
            ("@tenant", tenantId))).FirstOrDefault();
        if (TenantStatuses.IsFrozen(status)) throw TenantFreeze.Error();
        if (status != TenantStatuses.Active) throw new CollectorStoreException("RESOURCE_NOT_FOUND", "租户不存在。", 404);
    }

    private static async Task<(decimal Credits, Guid UserId)?> LockHeldAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid reportId, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, transaction, """
            SELECT credits, BIN_TO_UUID(requested_by), charge_status FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@id) FOR UPDATE;
            """, reader => (Credits: reader.GetDecimal(0), UserId: Guid.Parse(reader.GetString(1)), Charge: reader.GetString(2)), ct, ("@tenant", tenantId), ("@id", reportId));
        return rows is [{ Charge: "held" } row] ? (row.Credits, row.UserId) : null;
    }

    private static async Task<bool> ReleaseAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid reportId, string errorCode, CancellationToken ct)
    {
        if (await LockHeldAsync(connection, transaction, tenantId, reportId, ct) is not { } held) return false;
        await ExecAsync(connection, transaction, """
            UPDATE site_reports SET status = 'failed', active_slot = NULL, lease_until = NULL, charge_status = 'released', error_code = @code, completed_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@id);
            UPDATE credit_accounts SET available_credits = available_credits + @credits, reserved_credits = reserved_credits - @credits, version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@code", errorCode), ("@id", reportId), ("@tenant", tenantId), ("@credits", held.Credits));
        await LedgerAsync(connection, transaction, tenantId, reportId, held.UserId, "release", held.Credits, "官网诊断报告退回", ct);
        return true;
    }

    private static async Task HoldCreditsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid reportId, Guid userId, decimal credits, CancellationToken ct)
    {
        await ExecAsync(connection, transaction, """
            UPDATE credit_accounts SET available_credits = available_credits - @credits, reserved_credits = reserved_credits + @credits, version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@credits", credits), ("@tenant", tenantId));
        await LedgerAsync(connection, transaction, tenantId, reportId, userId, "reserve", -credits, "官网诊断报告预占", ct);
    }

    private static async Task CaptureCreditsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid reportId, Guid userId, decimal credits, CancellationToken ct)
    {
        await ExecAsync(connection, transaction, """
            UPDATE credit_accounts SET reserved_credits = reserved_credits - @credits, lifetime_captured = lifetime_captured + @credits, version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@credits", credits), ("@tenant", tenantId));
        await LedgerAsync(connection, transaction, tenantId, reportId, userId, "capture", 0, "官网诊断报告结算", ct);
    }

    // No INSERT IGNORE: a second entry of the same kind means the report was settled twice, and the transaction has to fail.
    private static Task LedgerAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, Guid reportId, Guid userId, string type, decimal amount, string reason, CancellationToken ct) =>
        ExecAsync(connection, transaction, """
            INSERT INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, site_report_id, actor_user_id, external_reference, reason, created_at)
            SELECT UUID_TO_BIN(UUID()), tenant_id, @type, @amount, available_credits, UUID_TO_BIN(@id), UUID_TO_BIN(@user), CONCAT('site-report-', @type, ':', @id), @reason, UTC_TIMESTAMP(6)
            FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@type", type), ("@amount", amount), ("@id", reportId), ("@user", userId), ("@reason", reason), ("@tenant", tenantId));

    private static Task EnsureAccountAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId, CancellationToken ct) =>
        ExecAsync(connection, transaction, "INSERT IGNORE INTO credit_accounts (tenant_id, updated_at) VALUES (UUID_TO_BIN(@tenant), UTC_TIMESTAMP(6));", ct, ("@tenant", tenantId));

    private static async Task<decimal> AvailableAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId, string locking, CancellationToken ct) =>
        (await RowsAsync(connection, transaction, $"SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant) {locking};",
            reader => reader.GetDecimal(0), ct, ("@tenant", tenantId))).FirstOrDefault();

    private static async Task<SiteReportRecord?> OneAsync(MySqlConnection connection, MySqlTransaction? transaction, string where, CancellationToken ct,
        params (string Name, object? Value)[] parameters) =>
        (await RowsAsync(connection, transaction, $"{RecordSql} {where};", reader => new SiteReportRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
            reader.Text(2) is { } site ? Guid.Parse(site) : null, Parse<SiteReportSource>(reader.GetString(3)), Parse<SiteReportStatus>(reader.GetString(4)), reader.Text(5),
            reader.GetString(6), reader.GetString(7), Content<SiteCheckResult>(reader.Text(8)), Content<SiteDiagnosis>(reader.Text(9)),
            Parse<SiteReportChargeStatus>(reader.GetString(10)), reader.GetDecimal(11), reader.Text(12), reader.Time(13)!.Value, reader.Time(14), reader.Time(15)), ct, parameters)).FirstOrDefault();

    // Active brands with the domains that belong to them, the primary one first; the oldest brand first.
    private static async Task<List<Brand>> BrandsAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid tenantId, Guid? siteId, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, transaction, """
            SELECT BIN_TO_UUID(s.id), s.display_name, s.host, t.normalized_key
            FROM sites s LEFT JOIN subject_terms t ON t.site_id = s.id AND t.subject_type = 'brand' AND t.subject_id = s.id AND t.term_type = 'additional_domain'
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active' AND (@site IS NULL OR s.id = UUID_TO_BIN(@site))
            ORDER BY s.created_at, s.id, t.normalized_key;
            """, reader => (Id: Guid.Parse(reader.GetString(0)), Name: reader.GetString(1), Primary: reader.Text(2), Additional: reader.Text(3)), ct,
            ("@tenant", tenantId), ("@site", siteId));
        return [.. rows.GroupBy(row => row.Id).Select(group => new Brand(group.Key, group.First().Name,
            [.. group.Select(row => row.Additional).Prepend(group.First().Primary).Where(host => !string.IsNullOrWhiteSpace(host)).OfType<string>().Distinct(StringComparer.Ordinal)]))];
    }

    // The brand that owns the website, else the current one, else the oldest: with a brand at hand no report is left without one.
    private static Brand? Choose(IReadOnlyList<Brand> brands, SiteCheckResult result, Brand? current) =>
        new[] { result.FinalUrl, result.Url }.OfType<string>().Select(url => Canonical(Host(url)))
            .Where(host => host is not null)
            .Select(host => brands.FirstOrDefault(brand => brand.Hosts.Any(owned => Canonical(owned) == host))).FirstOrDefault(brand => brand is not null)
        ?? current ?? brands.FirstOrDefault();

    private static string Allowed(Brand brand, string? requested)
    {
        if (brand.Hosts.Count == 0) throw new CollectorStoreException(SiteReportErrorCodes.WebsiteRequired, "这个品牌还没有官网，请先补上官网地址。", 400);
        if (string.IsNullOrWhiteSpace(requested)) return brand.Hosts[0];
        // "www." may be added or left out: it is the same website, and some answer only under one of the two.
        return CitationDomainRules.CanonicalHost(requested, alreadyCanonical: true) is { } host && brand.Hosts.Any(owned => Canonical(owned) == Canonical(host))
            ? host : throw new CollectorStoreException(SiteReportErrorCodes.HostNotAllowed, "只能诊断本品牌的主域名和附加域名。", 400);
    }

    private static string? Canonical(string host) => CitationDomainRules.CanonicalHost(host);

    private static T Parse<T>(string value) where T : struct, Enum => Enum.Parse<T>(value, ignoreCase: true);

    private static CollectorStoreException BrandNotFound() => new("RESOURCE_NOT_FOUND", "品牌不存在。", 404);
    private static CollectorStoreException CheckNotFound() => new(SiteReportErrorCodes.CheckNotFound, "这次检测已过期，请重新检测。", 404);
    private static CollectorStoreException FreeUsed() => new(SiteReportErrorCodes.FreeUsed, "团队已经用过免费的一份，请在报告管理里生成完整报告。", 409);
    private static CollectorStoreException AlreadyGenerating() => new(SiteReportErrorCodes.Generating, "这个品牌已有一份报告正在生成，请等它完成。", 409);
    private static CollectorStoreException Insufficient() => new("CREDIT_INSUFFICIENT", "积分余额不足。", 402);
}
