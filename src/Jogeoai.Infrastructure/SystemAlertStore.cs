using System.Data;
using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>系统告警（迁移 095 system_alerts）的 MySQL 实现。</summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入。</param>
public sealed class SystemAlertStore(MySqlDatabase database, AdminAuditWriter audit) : ISystemAlertStore
{
    /// <summary>未执行迁移 095 时的错误码。</summary>
    public const string SchemaNotMigratedCode = "SYSTEM_ALERT_SCHEMA_NOT_MIGRATED";

    private const string CursorPrefix = "v1:";

    private const string ViewSql = """
        SELECT a.seq, BIN_TO_UUID(a.id), a.source, a.severity, a.status, a.code, a.message, a.http_method, a.route, a.http_status, a.exception_type,
               a.occurrences, a.first_seen_at, a.last_seen_at, BIN_TO_UUID(a.last_tenant_id), t.name, BIN_TO_UUID(a.last_site_id), s.display_name,
               a.resolved_at, BIN_TO_UUID(a.resolved_by), u.display_name, u.email, a.resolution_note
        FROM system_alerts a
        LEFT JOIN tenants t ON t.id = a.last_tenant_id
        LEFT JOIN sites s ON s.id = a.last_site_id
        LEFT JOIN auth_users u ON u.id = a.resolved_by
        """;

    /// <inheritdoc />
    public async Task<bool> RecordAsync(SystemAlertBatchItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var signal = item.Signal;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Assignments run left to right: status and the "latest" columns read the old last_seen_at, so it is updated last.
        await using var command = new MySqlCommand("""
            INSERT INTO system_alerts (id, fingerprint, source, severity, status, code, message, http_method, route, http_status, exception_type,
                occurrences, first_seen_at, last_seen_at, last_tenant_id, last_site_id)
            VALUES (UUID_TO_BIN(@id), UNHEX(@fingerprint), @source, @severity, 'open', @code, @message, @method, @route, @http, @exception,
                @count, @first, @last, UUID_TO_BIN(@tenant), UUID_TO_BIN(@site)) AS n
            ON DUPLICATE KEY UPDATE
                status = IF(system_alerts.resolved_at IS NULL OR n.last_seen_at > system_alerts.resolved_at, 'open', system_alerts.status),
                severity = n.severity,
                message = IF(n.last_seen_at >= system_alerts.last_seen_at, n.message, system_alerts.message),
                exception_type = IF(n.last_seen_at >= system_alerts.last_seen_at, n.exception_type, system_alerts.exception_type),
                last_tenant_id = IF(n.last_seen_at >= system_alerts.last_seen_at, n.last_tenant_id, system_alerts.last_tenant_id),
                last_site_id = IF(n.last_seen_at >= system_alerts.last_seen_at, n.last_site_id, system_alerts.last_site_id),
                occurrences = system_alerts.occurrences + n.occurrences,
                first_seen_at = LEAST(system_alerts.first_seen_at, n.first_seen_at),
                last_seen_at = GREATEST(system_alerts.last_seen_at, n.last_seen_at);
            """, connection);
        void Add(string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        Add("@id", Guid.NewGuid().ToString());
        Add("@fingerprint", signal.Fingerprint());
        Add("@source", signal.Source);
        Add("@severity", signal.Severity);
        Add("@code", Cut(signal.Code, 80));
        Add("@message", Cut(signal.Message, 300));
        Add("@method", Cut(signal.HttpMethod, 10));
        Add("@route", Cut(signal.Route, 255));
        Add("@http", signal.HttpStatus);
        Add("@exception", Cut(signal.ExceptionType, 160));
        Add("@count", item.Occurrences);
        Add("@first", item.FirstSeenAt.UtcDateTime);
        Add("@last", item.LastSeenAt.UtcDateTime);
        Add("@tenant", signal.TenantId?.ToString());
        Add("@site", signal.SiteId?.ToString());
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<SystemAlertPage> ListAsync(SystemAlertQuery query, CancellationToken cancellationToken = default) => Migrated(async () =>
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 100) throw new CollectorStoreException("INVALID_LIMIT", "limit 必须在 1–100。", 400);
        var status = Known(query.Status, SystemAlertValues.IsStatus, "status 必须是 open 或 resolved。");
        var severity = Known(query.Severity, SystemAlertValues.IsSeverity, "severity 必须是 error 或 warning。");
        var source = Known(query.Source, SystemAlertValues.IsSource, "source 必须是 api 或 analysis。");
        var after = DecodeCursor(query.Cursor);

        var sql = new StringBuilder(ViewSql).Append(" WHERE 1 = 1");
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand { Connection = connection };
        void Where(string condition, string name, object value)
        {
            sql.Append(" AND ").Append(condition);
            command.Parameters.AddWithValue(name, value);
        }
        if (status is not null) Where("a.status = @status", "@status", status);
        if (severity is not null) Where("a.severity = @severity", "@severity", severity);
        if (source is not null) Where("a.source = @source", "@source", source);
        if (after is { } cursor)
        {
            Where("(a.last_seen_at < @seen OR (a.last_seen_at = @seen AND a.seq < @seq))", "@seen", cursor.SeenAt);
            command.Parameters.AddWithValue("@seq", cursor.Seq);
        }
        command.Parameters.AddWithValue("@limit", query.Limit + 1);
        command.CommandText = sql.Append(" ORDER BY a.last_seen_at DESC, a.seq DESC LIMIT @limit;").ToString();
        var rows = await ReadAsync(command, cancellationToken);
        var items = rows.Take(query.Limit).ToArray();
        return new SystemAlertPage([.. items.Select(row => row.View)],
            rows.Count > query.Limit ? EncodeCursor(items[^1].View.LastSeenAt.UtcDateTime, items[^1].Seq) : null);
    });

    /// <inheritdoc />
    public Task<SystemAlertSummary> SummaryAsync(CancellationToken cancellationToken = default) => Migrated(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT COUNT(*), COALESCE(SUM(severity = 'error'), 0) FROM system_alerts WHERE status = 'open';", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new SystemAlertSummary(reader.GetInt64(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
    });

    /// <inheritdoc />
    public Task<SystemAlertView> SetStatusAsync(Guid id, SystemAlertStatusRequest request, AdminActor actor,
        CancellationToken cancellationToken = default) => Migrated(async () =>
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SystemAlertValues.IsStatus(request.Status))
            throw new CollectorStoreException("INVALID_ALERT_STATUS", "status 必须是 open 或 resolved。", 400);
        var note = AdminAuditReason.NormalizeOptional(request.Note);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using (var locked = new MySqlCommand("SELECT seq FROM system_alerts WHERE id = UUID_TO_BIN(@id) FOR UPDATE;", connection, transaction))
        {
            locked.Parameters.AddWithValue("@id", id.ToString());
            if (await locked.ExecuteScalarAsync(cancellationToken) is null)
                throw new CollectorStoreException("SYSTEM_ALERT_NOT_FOUND", "告警不存在。", 404);
        }
        var before = await FindAsync(connection, transaction, id, cancellationToken);
        if (before.Status == request.Status)
        {
            await transaction.RollbackAsync(cancellationToken);
            return before;
        }
        var resolve = request.Status == SystemAlertValues.StatusResolved;
        await using (var update = new MySqlCommand(resolve
            ? """
              UPDATE system_alerts SET status = 'resolved', resolved_at = UTC_TIMESTAMP(6), resolved_by = UUID_TO_BIN(@actor), resolution_note = @note
              WHERE id = UUID_TO_BIN(@id);
              """
            : "UPDATE system_alerts SET status = 'open' WHERE id = UUID_TO_BIN(@id);", connection, transaction))
        {
            update.Parameters.AddWithValue("@id", id.ToString());
            update.Parameters.AddWithValue("@actor", actor.UserId.ToString());
            update.Parameters.AddWithValue("@note", (object?)note ?? DBNull.Value);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor,
            resolve ? AdminAuditActions.SystemAlertResolve : AdminAuditActions.SystemAlertReopen, AdminAuditTargetTypes.SystemAlert, id.ToString("D"),
            null, note, new SystemAlertAuditSummary(before.Status, before.Code, before.Occurrences),
            new SystemAlertAuditSummary(request.Status!, before.Code, before.Occurrences)), cancellationToken);
        var after = await FindAsync(connection, transaction, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after;
    });

    /// <summary>游标：<c>v1:{最近发生时间 ticks}:{seq}</c> 的 base64url（无填充）。</summary>
    /// <param name="seenAt">本页最后一条的最近发生时间（UTC）。</param>
    /// <param name="seq">本页最后一条的序号。</param>
    public static string EncodeCursor(DateTime seenAt, ulong seq)
        => Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{CursorPrefix}{seenAt.Ticks}:{seq}")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>解析游标；为空时返回空，无法解析时抛出 400 INVALID_CURSOR。</summary>
    /// <param name="cursor">游标。</param>
    public static (DateTime SeenAt, ulong Seq)? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var value = cursor.Trim();
            if (value.Length > 96) throw new FormatException();
            var base64 = value.Replace('-', '+').Replace('_', '/');
            var text = Encoding.ASCII.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=')));
            if (!text.StartsWith(CursorPrefix, StringComparison.Ordinal)) throw new FormatException();
            var parts = text[CursorPrefix.Length..].Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks > DateTime.MaxValue.Ticks || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
                throw new FormatException();
            return (new DateTime(ticks, DateTimeKind.Utc), seq);
        }
        catch (FormatException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "告警列表游标无效。", 400);
        }
    }

    private static string? Known(string? value, Func<string?, bool> isKnown, string message)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return isKnown(trimmed) ? trimmed : throw new CollectorStoreException("INVALID_FILTER", message, 400);
    }

    private static string? Cut(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max) return value;
        return value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
    }

    private static async Task<T> Migrated<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw new CollectorStoreException(SchemaNotMigratedCode, "系统告警尚未迁移（095），请先执行迁移。", 503);
        }
    }

    private static async Task<SystemAlertView> FindAsync(MySqlConnection connection, MySqlTransaction transaction, Guid id, CancellationToken ct)
    {
        await using var command = new MySqlCommand(ViewSql + " WHERE a.id = UUID_TO_BIN(@id);", connection, transaction);
        command.Parameters.AddWithValue("@id", id.ToString());
        return (await ReadAsync(command, ct))[0].View;
    }

    private static async Task<List<(ulong Seq, SystemAlertView View)>> ReadAsync(MySqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<(ulong, SystemAlertView)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
            Guid? Id(int i) => Text(i) is { } text ? Guid.Parse(text) : null;
            DateTimeOffset At(int i) => new(DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc));
            rows.Add((Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture), new SystemAlertView(
                Id(1)!.Value, Text(2)!, Text(3)!, Text(4)!, Text(5)!, Text(6), Text(7), Text(8),
                reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetValue(9), CultureInfo.InvariantCulture), Text(10),
                Convert.ToInt64(reader.GetValue(11), CultureInfo.InvariantCulture), At(12), At(13), Id(14), Text(15), Id(16), Text(17),
                reader.IsDBNull(18) ? null : At(18),
                Id(19) is { } user ? new AdminAuditActorView(user, string.IsNullOrWhiteSpace(Text(20)) ? null : Text(20)!.Trim(), Text(21)) : null,
                Text(22))));
        }
        return rows;
    }
}
