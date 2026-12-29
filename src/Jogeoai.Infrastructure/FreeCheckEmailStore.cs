using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 报告邮件发送状态的 MySQL 实现（迁移 096）。每次状态变化都是一条带原状态条件的更新，时间一律取数据库时钟，所以多个 API 实例可以同时调用。
/// </summary>
/// <param name="database">业务数据库。</param>
public sealed class FreeCheckEmailStore(MySqlDatabase database) : IFreeCheckEmailStore
{
    // Entering sent or failed: nothing is needed to send any more, and the address stays only with the visitor's consent.
    private const string Close = "report_token = NULL, email = IF(contact_consent, email, NULL), lease_until = NULL, updated_at = UTC_TIMESTAMP(6)";
    private const string CheckExpired = "EXISTS (SELECT 1 FROM free_checks f WHERE f.id = free_check_emails.check_id AND f.expires_at <= UTC_TIMESTAMP(6))";

    // Rows beyond a limit are taken by the next sweep. email_key and client_key: two days behind the UTC date is a past day in every time zone,
    // whatever FreeCheck:TimeZone is, so no quota can still need them. client_key goes without looking at the mail: checks from before 096 have none.
    // Its ids come from the index first. An UPDATE by date alone locks every old check, and that loads the whole row with its report (up to 1 MiB),
    // also when there is nothing to clear; checks are never deleted, so the sweep would get slower until it times out and undoes all of this.
    private static readonly string SweepSql = $"""
        UPDATE free_check_emails SET status = 'failed', last_error_code = 'FREE_CHECK_EMAIL_UNCERTAIN', {Close}
        WHERE status = 'sending' AND lease_until <= UTC_TIMESTAMP(6) LIMIT 500;
        UPDATE free_check_emails SET status = 'failed', last_error_code = 'FREE_CHECK_EXPIRED', {Close}
        WHERE status = 'waiting' AND {CheckExpired} LIMIT 500;
        UPDATE free_check_emails SET email_key = NULL, updated_at = UTC_TIMESTAMP(6)
        WHERE local_date <= UTC_DATE() - INTERVAL 2 DAY AND email_key IS NOT NULL LIMIT 500;
        UPDATE free_check_emails SET email = NULL, updated_at = UTC_TIMESTAMP(6)
        WHERE status IN ('sent', 'failed') AND email IS NOT NULL
          AND created_at <= UTC_TIMESTAMP(6) - INTERVAL {FreeCheckEmailRules.ContactRetentionDays} DAY LIMIT 500;
        UPDATE free_check_emails SET email_masked = NULL, updated_at = UTC_TIMESTAMP(6)
        WHERE email_masked IS NOT NULL AND {CheckExpired} LIMIT 500;
        UPDATE free_checks SET client_key = NULL
        WHERE client_key IS NOT NULL AND id IN (SELECT id FROM (SELECT id FROM free_checks
          WHERE local_date <= UTC_DATE() - INTERVAL 2 DAY AND client_key IS NOT NULL LIMIT 500) old);
        """;

    /// <inheritdoc />
    public async Task<bool> IsMigratedAsync(CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        return await FreeCheckSchema.HasEmailsAsync(c, null, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FreeCheckEmailWork>> ListDueAsync(int limit, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var cmd = new MySqlCommand("""
            SELECT BIN_TO_UUID(e.check_id), e.report_token, e.email, e.attempt_count, f.expires_at
            FROM free_check_emails e JOIN free_checks f ON f.id = e.check_id
            WHERE e.status = 'waiting' AND e.next_attempt_at <= UTC_TIMESTAMP(6)
            ORDER BY e.next_attempt_at, e.check_id LIMIT @limit;
            """, c);
        cmd.Parameters.AddWithValue("@limit", limit);
        var due = new List<FreeCheckEmailWork>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            due.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt32(3),
                new(DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc))));
        return due;
    }

    /// <inheritdoc />
    public Task PostponeAsync(Guid checkId, TimeSpan delay, CancellationToken ct)
    {
        // Never earlier than planned: another instance may have scheduled a later retry since this row was listed.
        return UpdateAsync("""
            UPDATE free_check_emails SET next_attempt_at = GREATEST(next_attempt_at, UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND),
              updated_at = UTC_TIMESTAMP(6)
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'waiting';
            """, ct, ("@id", checkId.ToString()), ("@delay", (long)delay.TotalMicroseconds));
    }

    /// <inheritdoc />
    public async Task<int?> TryClaimAsync(Guid checkId, TimeSpan lease, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        // Still due, not only still waiting: an instance that listed the row before another one's failed attempt must not cut its retry delay short.
        // LAST_INSERT_ID(expr) returns the new count with the result of the update itself, so there is no second statement that could fail after the claim.
        await using var cmd = new MySqlCommand("""
            UPDATE free_check_emails SET status = 'sending', attempt_count = LAST_INSERT_ID(attempt_count + 1),
              lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND, updated_at = UTC_TIMESTAMP(6)
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'waiting' AND next_attempt_at <= UTC_TIMESTAMP(6);
            """, c);
        cmd.Parameters.AddWithValue("@id", checkId.ToString());
        cmd.Parameters.AddWithValue("@lease", (long)lease.TotalMicroseconds);
        return await cmd.ExecuteNonQueryAsync(ct) == 1 ? (int)cmd.LastInsertedId : null;
    }

    /// <inheritdoc />
    public Task MarkSentAsync(Guid checkId, CancellationToken ct)
        => UpdateAsync($"""
            UPDATE free_check_emails SET status = 'sent', sent_at = UTC_TIMESTAMP(6), last_error_code = NULL, {Close}
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'sending';
            """, ct, ("@id", checkId.ToString()));

    /// <inheritdoc />
    public Task RetryAsync(Guid checkId, string errorCode, TimeSpan retryAfter, CancellationToken ct)
        => UpdateAsync("""
            UPDATE free_check_emails SET status = 'waiting', lease_until = NULL, last_error_code = @code,
              next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND, updated_at = UTC_TIMESTAMP(6)
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'sending';
            """, ct, ("@id", checkId.ToString()), ("@code", errorCode), ("@delay", (long)retryAfter.TotalMicroseconds));

    /// <inheritdoc />
    public Task FailAsync(Guid checkId, string errorCode, CancellationToken ct)
        => UpdateAsync($"""
            UPDATE free_check_emails SET status = 'failed', last_error_code = @code, {Close}
            WHERE check_id = UUID_TO_BIN(@id) AND status IN ('waiting', 'sending');
            """, ct, ("@id", checkId.ToString()), ("@code", errorCode));

    /// <inheritdoc />
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        // Read committed: rows that do not match are not kept locked, and the statements on the mails read free_checks without locks.
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var changed = await ExecuteAsync(c, t, SweepSql, ct);
        await t.CommitAsync(ct);
        return changed;
    }

    private async Task<int> UpdateAsync(string sql, CancellationToken ct, params object[] parameters)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        return await ExecuteAsync(c, null, sql, ct, parameters);
    }
}
