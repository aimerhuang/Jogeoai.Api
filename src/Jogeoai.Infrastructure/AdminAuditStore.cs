using System.Globalization;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台审计日志（迁移 072 admin_audit_events）的只读查询：按 <c>seq</c> 倒序、<c>seq &lt; 游标</c> 翻页，新写入的记录 seq 更大，
/// 不会出现在后续页。本类只有 SELECT。未迁移（1146）时抛出 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="database">业务数据库。</param>
public sealed class AdminAuditStore(MySqlDatabase database) : IAdminAuditStore
{
    /// <summary>未执行迁移 072 时的错误码。</summary>
    public const string SchemaNotMigratedCode = "ADMIN_AUDIT_SCHEMA_NOT_MIGRATED";

    private const string CursorPrefix = "v1:";

    /// <inheritdoc />
    public async Task<AdminAuditLogPage> ListAsync(AdminAuditLogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 100) throw new CollectorStoreException("INVALID_LIMIT", "limit 必须在 1–100。", 400);
        var targetType = string.IsNullOrWhiteSpace(query.TargetType) ? null : query.TargetType.Trim();
        if (targetType is not null && !AdminAuditTargetTypes.IsKnown(targetType))
            throw new CollectorStoreException("INVALID_TARGET_TYPE",
                $"targetType 必须是 {string.Join("、", AdminAuditTargetTypes.All)} 之一。", 400);
        var targetId = string.IsNullOrWhiteSpace(query.TargetId) ? null : query.TargetId.Trim();
        if (targetId is not null && targetType is null)
            throw new CollectorStoreException("INVALID_TARGET_TYPE", "targetId 只能与 targetType 一起使用。", 400);
        if (query.From is { } from && query.To is { } to && from >= to)
            throw new CollectorStoreException("INVALID_TIME_RANGE", "from 必须早于 to。", 400);
        var after = DecodeCursor(query.Cursor);
        var action = string.IsNullOrWhiteSpace(query.Action) ? null : query.Action.Trim();

        var sql = new StringBuilder("""
            SELECT e.seq, BIN_TO_UUID(e.id), e.created_at, BIN_TO_UUID(e.actor_user_id), u.display_name, u.email,
                   e.action, e.target_type, e.target_id, BIN_TO_UUID(e.tenant_id), t.name, e.reason, e.client_ip, e.user_agent,
                   e.before_json, e.after_json
            FROM admin_audit_events e
            LEFT JOIN auth_users u ON u.id = e.actor_user_id
            LEFT JOIN tenants t ON t.id = e.tenant_id
            WHERE 1 = 1
            """);
        var parameters = new List<(string Name, object? Value)> { ("@limit", query.Limit + 1) };
        if (query.ActorUserId is { } actor) { sql.Append(" AND e.actor_user_id = UUID_TO_BIN(@actor)"); parameters.Add(("@actor", actor.ToString())); }
        if (action is not null) { sql.Append(" AND e.action = @action"); parameters.Add(("@action", action)); }
        if (query.TenantId is { } tenant) { sql.Append(" AND e.tenant_id = UUID_TO_BIN(@tenant)"); parameters.Add(("@tenant", tenant.ToString())); }
        if (targetType is not null) { sql.Append(" AND e.target_type = @target_type"); parameters.Add(("@target_type", targetType)); }
        if (targetId is not null) { sql.Append(" AND e.target_id = @target_id"); parameters.Add(("@target_id", targetId)); }
        if (query.From is { } fromAt) { sql.Append(" AND e.created_at >= @from"); parameters.Add(("@from", fromAt.UtcDateTime)); }
        if (query.To is { } toAt) { sql.Append(" AND e.created_at < @to"); parameters.Add(("@to", toAt.UtcDateTime)); }
        if (after is { } seq) { sql.Append(" AND e.seq < @after"); parameters.Add(("@after", seq)); }
        sql.Append(" ORDER BY e.seq DESC LIMIT @limit;");

        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand(sql.ToString(), connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            var rows = new List<(ulong Seq, AdminAuditLogView View)>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add((Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture), ToView(reader)));
            var items = rows.Take(query.Limit).ToArray();
            var next = rows.Count > query.Limit && items.Length > 0 ? EncodeCursor(items[^1].Seq) : null;
            return new AdminAuditLogPage(items.Select(item => item.View).ToArray(), next);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw new CollectorStoreException(SchemaNotMigratedCode, "后台审计日志尚未迁移（072），请先执行迁移。", 503);
        }
    }

    /// <summary>游标：<c>v1:{seq}</c> 的 base64url（无填充）。</summary>
    /// <param name="seq">本页最后一条记录的序号。</param>
    public static string EncodeCursor(ulong seq)
        => Convert.ToBase64String(Encoding.ASCII.GetBytes(CursorPrefix + seq.ToString(CultureInfo.InvariantCulture)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>解析游标；为空时返回空，无法解析时抛出 400 INVALID_CURSOR。</summary>
    /// <param name="cursor">游标。</param>
    public static ulong? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var value = cursor.Trim();
            if (value.Length > 64) throw new FormatException();
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var text = Encoding.ASCII.GetString(Convert.FromBase64String(base64));
            if (!text.StartsWith(CursorPrefix, StringComparison.Ordinal)
                || !ulong.TryParse(text.AsSpan(CursorPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
                || seq == 0)
                throw new FormatException();
            return seq;
        }
        catch (FormatException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "审计日志游标无效。", 400);
        }
    }

    private static AdminAuditLogView ToView(MySqlDataReader reader)
    {
        string? Text(int i) => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
        JsonElement? Json(int i)
        {
            var text = Text(i);
            if (text is null) return null;
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        var displayName = Text(4);
        return new AdminAuditLogView(
            Guid.Parse(Text(1)!),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)),
            new AdminAuditActorView(Guid.Parse(Text(3)!), string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(), Text(5)),
            Text(6)!, Text(7)!, Text(8)!,
            Text(9) is { } tenant ? Guid.Parse(tenant) : null,
            Text(10), Text(11), Text(12), Text(13), Json(14), Json(15));
    }
}
