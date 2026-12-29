using System.Text.Encodings.Web;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>体检解读生成状态的 MySQL 实现（迁移 096 的 free_check_insights）。每次状态变化都是带条件的单条语句，多个 API 实例可以同时调用。</summary>
/// <param name="database">业务数据库。</param>
public sealed class FreeCheckInsightStore(MySqlDatabase database) : IFreeCheckInsightStore
{
    private const string InterruptedCode = "INTERRUPTED";
    // Stored in MySQL and returned by the report, never embedded in HTML. Keep Chinese in UTF-8.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <inheritdoc />
    public async Task<(FreeCheckInsightClaim Claim, FreeCheckInsightTicket? Ticket)> TryBeginAsync(Guid checkId, TimeSpan lease, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        (string, object?)[] parameters = [("@id", checkId.ToString()), ("@lease", (long)lease.TotalMicroseconds), ("@max", FreeCheckInsightRules.MaxAttempts)];
        // The primary key lets exactly one instance start the first attempt. The second one starts after a failure, or when the instance that held the lease is gone.
        if (await ExecuteAsync(c, null, """
            INSERT IGNORE INTO free_check_insights (check_id, status, attempt_count, lease_until, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), 'running', 1, UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ct, [.. parameters]) == 1
            || await ExecuteAsync(c, null, """
            UPDATE free_check_insights SET attempt_count = attempt_count + 1, lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND, updated_at = UTC_TIMESTAMP(6)
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'running' AND lease_until <= UTC_TIMESTAMP(6) AND attempt_count < @max;
            """, ct, [.. parameters]) == 1)
        {
            return await ReadTicketAsync(c, checkId) is { } ticket ? (FreeCheckInsightClaim.Started, ticket) : (FreeCheckInsightClaim.Settled, null);
        }
        await ExecuteAsync(c, null, $"""
            UPDATE free_check_insights SET status = 'none', reason_code = '{InterruptedCode}', lease_until = NULL, updated_at = UTC_TIMESTAMP(6)
            WHERE check_id = UUID_TO_BIN(@id) AND status = 'running' AND lease_until <= UTC_TIMESTAMP(6) AND attempt_count >= @max;
            """, ct, [.. parameters]);
        var running = await QuerySingleAsync(c, null, "SELECT status FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);", ct, ("@id", checkId.ToString()));
        return (running is ["running"] ? FreeCheckInsightClaim.Busy : FreeCheckInsightClaim.Settled, null);
    }

    /// <inheritdoc />
    public async Task<FreeCheckInsightTicket?> TryRenewAsync(FreeCheckInsightTicket ticket, TimeSpan lease, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        return await UpdateAsync(c, ticket, "UPDATE free_check_insights SET attempt_count = attempt_count + 1, lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND, updated_at = UTC_TIMESTAMP(6)",
            ct, ("@lease", (long)lease.TotalMicroseconds)) ? await ReadTicketAsync(c, ticket.CheckId) : null;
    }

    /// <inheritdoc />
    public Task<bool> SaveAsync(FreeCheckInsightTicket ticket, FreeCheckInsight insight, string modelVersion, string promptVersion, CancellationToken ct)
        => UpdateAsync(ticket, """
            UPDATE free_check_insights SET status = 'ready', insight = CAST(@insight AS JSON), reason_code = NULL, lease_until = NULL, model_version = @model,
              prompt_version = @prompt, updated_at = UTC_TIMESTAMP(6)
            """, ct, ("@insight", JsonSerializer.Serialize(insight, Json)), ("@model", modelVersion), ("@prompt", promptVersion));

    /// <inheritdoc />
    public Task<bool> GiveUpAsync(FreeCheckInsightTicket ticket, string reasonCode, CancellationToken ct)
        => UpdateAsync(ticket, "UPDATE free_check_insights SET status = 'none', reason_code = @reason, lease_until = NULL, updated_at = UTC_TIMESTAMP(6)", ct, ("@reason", reasonCode));

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(FreeCheckInsightTicket ticket, TimeSpan retryAfter, bool countAttempt, CancellationToken ct)
        => UpdateAsync(ticket, """
            UPDATE free_check_insights SET lease_until = UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND, attempt_count = attempt_count - @uncounted, updated_at = UTC_TIMESTAMP(6)
            """, ct, ("@delay", (long)retryAfter.TotalMicroseconds), ("@uncounted", countAttempt ? 0 : 1));

    /// <summary>读取保存的解读；内容读不出来时按没有处理，不影响报告。</summary>
    internal static FreeCheckInsight? Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<FreeCheckInsight>(json, Json); }
        catch (JsonException) { return null; }
    }

    // Read right after the claim, when nobody else can change the row before the lease ends. Not stopped by a shutdown: without the ticket the claim could not be given back.
    private static async Task<FreeCheckInsightTicket?> ReadTicketAsync(MySqlConnection c, Guid checkId)
    {
        await using var cmd = new MySqlCommand("SELECT attempt_count, lease_until FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);", c);
        cmd.Parameters.AddWithValue("@id", checkId.ToString());
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new(checkId, r.GetInt32(0), r.GetDateTime(1)) : null;
    }

    private async Task<bool> UpdateAsync(FreeCheckInsightTicket ticket, string change, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        return await UpdateAsync(c, ticket, change, ct, parameters);
    }

    // Only the claim that is still in force may write: an instance that was held up longer than its lease has been replaced.
    private static async Task<bool> UpdateAsync(MySqlConnection c, FreeCheckInsightTicket ticket, string change, CancellationToken ct, params (string, object?)[] parameters)
        => await ExecuteAsync(c, null, $"{change} WHERE check_id = UUID_TO_BIN(@id) AND status = 'running' AND lease_until = @claimed AND attempt_count = @attempt;", ct,
            [.. parameters, ("@id", ticket.CheckId.ToString()), ("@claimed", ticket.LeaseUntil), ("@attempt", ticket.Attempt)]) > 0;
}
