using System.Text.Json;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台审计记录的唯一写入方（迁移 072 admin_audit_events，只追加）：在调用方的连接与事务内执行一条 INSERT，
/// 因此必须在业务事务 <c>CommitAsync</c> 之前调用，审计与业务改动一起提交或回滚。
/// <list type="bullet">
/// <item>表不存在（MySQL 1146，072 未执行）：记一条 Warning（只含动作码与目标）后返回，业务照常提交；语句级错误不会中止 InnoDB 事务。</item>
/// <item>其他任何错误（包括摘要超过 16KB）都向上抛出，调用方的业务改动随事务回滚。</item>
/// </list>
/// 本类只有 INSERT，没有更新或删除审计记录的代码路径。
/// </summary>
/// <param name="logger">日志。</param>
public sealed partial class AdminAuditWriter(ILogger<AdminAuditWriter> logger)
{
    /// <summary>before / after 摘要的最大字节数（与 072 的 CHECK 约束一致）。</summary>
    public const int MaxSummaryBytes = 16384;

    /// <summary>User-Agent 最大长度（字符）。</summary>
    public const int MaxUserAgentLength = 512;

    private const int MaxClientIpLength = 45;
    private const int MaxTargetIdLength = 128;

    // camelCase，与 API 响应一致；摘要只由各动作专用的白名单记录构成。
    private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

    /// <summary>在调用方事务内追加一条审计记录。</summary>
    /// <param name="connection">调用方的连接。</param>
    /// <param name="transaction">调用方的事务。</param>
    /// <param name="entry">审计记录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task AppendAsync(MySqlConnection connection, MySqlTransaction transaction, AdminAuditEntry entry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!AdminAuditTargetTypes.IsKnown(entry.TargetType))
            throw new ArgumentException($"Unknown audit target type '{entry.TargetType}'.", nameof(entry));
        var action = entry.Action?.Trim() ?? "";
        if (action.Length is < 1 or > 64) throw new ArgumentException("Audit action must be 1–64 characters.", nameof(entry));
        if (string.IsNullOrWhiteSpace(entry.TargetId) || entry.TargetId.Length > MaxTargetIdLength)
            throw new ArgumentException("Audit target id must be 1–128 characters.", nameof(entry));
        var before = Serialize(entry.Before);
        var after = Serialize(entry.After);
        // Required reasons (credit grant) are not length-checked upstream; cut at 500 without splitting a surrogate pair.
        var reason = Truncate(entry.Reason?.Trim(), AdminAuditReason.MaxLength);
        await using var command = new MySqlCommand("""
            INSERT INTO admin_audit_events (id, created_at, actor_user_id, action, target_type, target_id, tenant_id, reason,
                client_ip, user_agent, before_json, after_json)
            VALUES (UUID_TO_BIN(@id), UTC_TIMESTAMP(6), UUID_TO_BIN(@actor), @action, @target_type, @target_id, UUID_TO_BIN(@tenant), @reason,
                @ip, @ua, CAST(@before AS JSON), CAST(@after AS JSON));
            """, connection, transaction);
        command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("@actor", entry.Actor.UserId.ToString());
        command.Parameters.AddWithValue("@action", action);
        command.Parameters.AddWithValue("@target_type", entry.TargetType);
        command.Parameters.AddWithValue("@target_id", entry.TargetId);
        command.Parameters.AddWithValue("@tenant", (object?)entry.TenantId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("@ip", (object?)Truncate(entry.Actor.ClientIp, MaxClientIpLength) ?? DBNull.Value);
        command.Parameters.AddWithValue("@ua", (object?)SanitizeUserAgent(entry.Actor.UserAgent) ?? DBNull.Value);
        command.Parameters.AddWithValue("@before", (object?)before ?? DBNull.Value);
        command.Parameters.AddWithValue("@after", (object?)after ?? DBNull.Value);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            // 072 not migrated: the business change goes ahead (PRD rule 6); never log the summaries.
            AuditSchemaMissing(logger, action, entry.TargetType, entry.TargetId);
        }
    }

    /// <summary>去除控制字符、首尾空白并截断到 512 字符（不拆开代理对）；空串视为空。</summary>
    /// <param name="userAgent">原始 User-Agent。</param>
    public static string? SanitizeUserAgent(string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent)) return null;
        var cleaned = new string(userAgent.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return Truncate(cleaned, MaxUserAgentLength);
    }

    private static string? Serialize(object? summary)
    {
        if (summary is null) return null;
        var json = JsonSerializer.SerializeToUtf8Bytes(summary, summary.GetType(), SummaryJson);
        if (json.Length > MaxSummaryBytes)
            throw new InvalidOperationException($"Audit summary exceeds {MaxSummaryBytes} bytes.");
        return System.Text.Encoding.UTF8.GetString(json);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length <= max) return value;
        var cut = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..cut];
    }

    [LoggerMessage(EventId = 7201, Level = LogLevel.Warning,
        Message = "Admin audit table admin_audit_events is missing (migration 072 not applied); {Action} on {TargetType} {TargetId} was not audited.")]
    private static partial void AuditSchemaMissing(ILogger logger, string action, string targetType, string targetId);
}
