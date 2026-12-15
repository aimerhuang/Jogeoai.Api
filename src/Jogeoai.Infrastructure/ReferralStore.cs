using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>团队邀请码与邀请注册记录（迁移 082）。发放逻辑在注册事务里，见 <c>IdentityStore.ApplyReferralAsync</c>。</summary>
public sealed class ReferralStore(MySqlDatabase database) : IReferralStore
{
    private const int CodeInsertAttempts = 5;

    /// <inheritdoc />
    public async Task<ReferralSummaryView> GetSummaryAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default)
    {
        var tenant = tenantId.ToString();
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var code = await EnsureCodeAsync(connection, tenant, userId, cancellationToken);
            await using var command = new MySqlCommand("""
                SELECT
                    COALESCE((SELECT referral_credits FROM subscription_plans WHERE code = 'free_trial'), 0),
                    COALESCE(SUM(status = 'rewarded'), 0),
                    COALESCE(SUM(credits), 0),
                    COUNT(*)
                FROM tenant_referrals WHERE referrer_tenant_id = UUID_TO_BIN(@tenant);
                """, connection);
            command.Parameters.AddWithValue("@tenant", tenant);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var credits = reader.GetDecimal(0);
            var rewarded = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
            var rewardedCredits = Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
            var invited = Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture);
            var reason = ReferralRules.TenantIneligibility(credits);
            return new ReferralSummaryView(code, reason is null, reason, credits, rewarded, rewardedCredits, invited);
        }
        catch (MySqlException exception) when (exception.Number is 1054 or 1146)
        {
            throw SchemaNotMigrated();
        }
    }

    /// <inheritdoc />
    public async Task<ReferralInvitationPage> ListInvitationsAsync(Guid tenantId, string? cursor, int limit,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var after = ParseCursor(cursor);
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var sql = """
                SELECT BIN_TO_UUID(r.id), u.email, r.created_at, r.status, r.reason, r.credits
                FROM tenant_referrals r JOIN auth_users u ON u.id = r.invitee_user_id
                WHERE r.referrer_tenant_id = UUID_TO_BIN(@tenant)
                """;
            if (after is not null)
                sql += " AND (r.created_at < @after OR (r.created_at = @after AND r.id < UUID_TO_BIN(@after_id)))";
            sql += " ORDER BY r.created_at DESC, r.id DESC LIMIT @limit;";
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@tenant", tenantId.ToString());
            command.Parameters.AddWithValue("@after", after?.CreatedAt ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@after_id", after?.Id.ToString() ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@limit", limit + 1);
            var items = new List<(ReferralInvitationView View, DateTime Raw)>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var raw = DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc);
                    var status = reader.GetString(3) == "rewarded" ? ReferralStatus.Rewarded : ReferralStatus.NotRewarded;
                    items.Add((new ReferralInvitationView(Guid.Parse(reader.GetString(0)), ReferralRules.MaskEmail(reader.GetString(1)),
                        new DateTimeOffset(raw), status, ReferralRules.ParseReason(reader.IsDBNull(4) ? null : reader.GetString(4)),
                        reader.GetDecimal(5)), raw));
                }
            }
            var page = items.Take(limit).ToArray();
            var next = items.Count > limit ? EncodeCursor(page[^1].Raw, page[^1].View.Id) : null;
            return new ReferralInvitationPage(page.Select(item => item.View).ToArray(), next);
        }
        catch (MySqlException exception) when (exception.Number is 1054 or 1146)
        {
            throw SchemaNotMigrated();
        }
    }

    private static async Task<string> EnsureCodeAsync(MySqlConnection connection, string tenant, Guid userId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var existing = await ReadCodeAsync(connection, tenant, cancellationToken);
            if (existing is not null) return existing;
            try
            {
                // 主键是 tenant_id：并发首次读取只会有一行成功，其余回到上面读到同一个码。
                await using var insert = new MySqlCommand("""
                    INSERT INTO tenant_referral_codes (tenant_id, code, created_by_user_id, created_at)
                    VALUES (UUID_TO_BIN(@tenant), @code, UUID_TO_BIN(@user), UTC_TIMESTAMP(6));
                    """, connection);
                insert.Parameters.AddWithValue("@tenant", tenant);
                insert.Parameters.AddWithValue("@code", ReferralRules.GenerateCode());
                insert.Parameters.AddWithValue("@user", userId.ToString());
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (MySqlException exception) when (exception.Number == 1062 && attempt < CodeInsertAttempts)
            {
                // 团队已有码（并发）或随机码撞上别的团队：重读，必要时换一个码重试。
            }
        }
    }

    private static async Task<string?> ReadCodeAsync(MySqlConnection connection, string tenant, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(
            "SELECT code FROM tenant_referral_codes WHERE tenant_id = UUID_TO_BIN(@tenant);", connection);
        command.Parameters.AddWithValue("@tenant", tenant);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private sealed record Cursor(DateTime CreatedAt, Guid Id);

    private static string EncodeCursor(DateTime createdAt, Guid id)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{createdAt.Ticks.ToString(CultureInfo.InvariantCulture)}:{id:N}"))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static Cursor? ParseCursor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            if (value.Length > 128) throw new FormatException();
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks || !Guid.TryParseExact(parts[1], "N", out var id))
                throw new FormatException();
            return new Cursor(new DateTime(ticks, DateTimeKind.Utc), id);
        }
        catch (FormatException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "邀请记录游标无效。", 400);
        }
    }

    private static CollectorStoreException SchemaNotMigrated()
        => new(ReferralRules.SchemaNotMigratedCode, "邀请功能尚未启用，请先执行迁移 082。", 503);
}
