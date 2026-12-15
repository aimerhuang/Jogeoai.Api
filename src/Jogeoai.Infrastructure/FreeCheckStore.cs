using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>在免费体检专用租户中检查名额、建立采集任务、归档过期品牌及登记首次认领。</summary>
/// <param name="database">业务数据库。</param>
/// <param name="options">免费体检配置。</param>
/// <param name="time">时钟。</param>
/// <param name="dispatchSignal">进程内派单信号：建单提交后通知候选探测提前一轮（只在 API 进程注册）。</param>
public sealed class FreeCheckStore(MySqlDatabase database, IOptions<FreeCheckOptions> options, TimeProvider? time = null,
    IAppDispatchSignal? dispatchSignal = null)
    : IFreeCheckStore
{
    private const string DisabledCode = "FREE_CHECK_DISABLED";
    private const string UnavailableCode = "FREE_CHECK_UNAVAILABLE";
    private const string DailyLimitCode = "FREE_CHECK_DAILY_LIMIT";
    private const string IpLimitCode = "FREE_CHECK_IP_LIMIT";
    private readonly FreeCheckOptions settings = options.Value;
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    internal static CollectorStoreException Unavailable() => new(UnavailableCode, "暂时没有可用的体检平台。", 503);

    /// <inheritdoc />
    public async Task<FreeCheckAvailability> AvailabilityAsync(string? clientIp, CancellationToken ct)
    {
        if (!settings.Enabled) return new(false, DisabledCode, [], FreeCheckDefinition.QuestionCount, 0);
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        if (!await FreeCheckSchema.IsMigratedAsync(c, null, ct) || !await AppChannelSchema.IsMigratedAsync(c, null, ct))
            return new(false, FreeCheckSchema.NotMigratedCode, [], FreeCheckDefinition.QuestionCount, 0);
        var quota = await ReadQuotaAsync(c, null, clientIp, clock.GetUtcNow(), ct);
        var platforms = await AppCollectionStore.FreeCheckPlatformsAsync(c, null, ct);
        var reason = quota.Reason ?? (platforms.Length == 0 ? UnavailableCode : null);
        return new(reason is null, reason, platforms, FreeCheckDefinition.QuestionCount, quota.Remaining);
    }

    /// <inheritdoc />
    public async Task<FreeCheckCreated> CreateAsync(FreeCheckInput input, string? clientIp, CancellationToken ct)
    {
        if (!settings.Enabled) throw new CollectorStoreException(DisabledCode, "免费体检暂未开放。", 503);
        input = FreeCheckRules.Normalize(input.BrandName, input.Category, input.CompetitorName);
        var questions = FreeCheckRules.Prompts(input);
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await FreeCheckSchema.RequireAsync(c, null, ct);
        if (!await AppChannelSchema.IsMigratedAsync(c, null, ct)) throw FreeCheckSchema.Missing();
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (await QuerySingleAsync(c, t, "SELECT id FROM tenants WHERE id = UUID_TO_BIN(@tenant) AND status = 'active' FOR UPDATE;",
            ct, ("@tenant", FreeCheckDefinition.TenantId.ToString())) is null) throw FreeCheckSchema.Missing();
        // Determine the quota day after acquiring the lock: a queued request can cross local midnight.
        var now = clock.GetUtcNow();
        var quota = await ReadQuotaAsync(c, t, clientIp, now, ct);
        if (quota.Reason is { } reason)
        {
            var nextDay = CollectionScheduleCalendar.NextAfter("daily", null, TimeOnly.MinValue, quota.Zone, now);
            var retry = Math.Max(1, (int)Math.Ceiling((nextDay - now).TotalSeconds));
            throw new FreeCheckLimitException(reason,
                reason == DailyLimitCode ? "今天的免费体检名额已用完。" : "当前来源今天的免费体检名额已用完。", retry);
        }
        var available = await AppCollectionStore.FreeCheckPlatformsAsync(c, t, ct);
        if (available.Length == 0) throw Unavailable();
        var site = Guid.NewGuid();
        var id = Guid.NewGuid();
        var token = FreeCheckDefinition.NewToken();
        var deadline = now.AddMinutes(settings.CollectWindowMinutes);
        var expires = now.AddDays(settings.ReportRetentionDays);
        var ids = await ManagementStore.CreateFreeCheckSubjectsAsync(c, t, site, input, questions, ct);
        var (run, platforms) = await AppCollectionStore.CreateFreeCheckRunAsync(c, t, id, site, ids, available, now, deadline, ct);
        var total = platforms.Length * ids.Count;
        await ArchiveExpiredAsync(c, t, now, ct);
        await ExecuteAsync(c, t, """
            INSERT INTO free_checks (id, token_hash, brand_name, category, competitor_name, prompt_template_version,
                client_key, local_date, site_id, run_id, total_checks, collect_deadline_at, expires_at, created_at)
            VALUES (UUID_TO_BIN(@id), @hash, @brand, @category, @competitor, @template, @client, @day,
                    UUID_TO_BIN(@site), UUID_TO_BIN(@run), @total, @deadline, @expires, @now);
            """, ct, ("@id", id.ToString()), ("@hash", FreeCheckDefinition.HashToken(token)), ("@brand", input.BrandName),
            ("@category", input.Category), ("@competitor", input.CompetitorName), ("@template", FreeCheckDefinition.TemplateVersion),
            ("@client", quota.ClientKey), ("@day", quota.Day), ("@site", site.ToString()), ("@run", run.ToString()),
            ("@total", total), ("@deadline", deadline.UtcDateTime), ("@expires", expires.UtcDateTime), ("@now", now.UtcDateTime));
        await t.CommitAsync(ct);
        dispatchSignal?.Pulse();
        return new(token, total, platforms, deadline, expires);
    }

    private sealed record Quota(string Day, string? ClientKey, TimeZoneInfo Zone, int Remaining, string? Reason);

    private async Task<Quota> ReadQuotaAsync(MySqlConnection c, MySqlTransaction? t, string? clientIp,
        DateTimeOffset now, CancellationToken ct)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone);
        var day = TimeZoneInfo.ConvertTime(now, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var client = string.IsNullOrWhiteSpace(clientIp) ? null : Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{day}|{clientIp}")));
        var counts = await QuerySingleAsync(c, t, """
            SELECT COUNT(*), COUNT(CASE WHEN client_key = @client THEN 1 END) FROM free_checks WHERE local_date = @day;
            """, ct, ("@day", day), ("@client", client));
        var remaining = Math.Max(settings.DailyLimit - int.Parse(counts![0], CultureInfo.InvariantCulture), 0);
        var reason = remaining == 0 ? DailyLimitCode
            : client is not null && int.Parse(counts[1], CultureInfo.InvariantCulture) >= settings.PerIpDailyLimit ? IpLimitCode : null;
        return new(day, client, zone, remaining, reason);
    }

    private static async Task ArchiveExpiredAsync(MySqlConnection c, MySqlTransaction t, DateTimeOffset now, CancellationToken ct)
    {
        // The internal tenant row serializes creation/archiving. Only these expired registrations may archive a site.
        var expired = await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(id), BIN_TO_UUID(site_id) FROM free_checks
            WHERE expires_at <= @now AND site_archived_at IS NULL ORDER BY expires_at, id LIMIT 20;
            """, ct, ("@now", now.UtcDateTime));
        foreach (var row in expired)
            await ExecuteAsync(c, t, """
                UPDATE sites SET status = 'archived', updated_at = @now WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);
                UPDATE free_checks SET site_archived_at = @now WHERE id = UUID_TO_BIN(@id);
                """, ct, ("@now", now.UtcDateTime), ("@tenant", FreeCheckDefinition.TenantId.ToString()), ("@site", row[1]), ("@id", row[0]));
    }

    /// <inheritdoc />
    public async Task ClaimAsync(string token, Guid userId, CancellationToken ct)
    {
        if (!FreeCheckDefinition.IsToken(token)) throw NotFound();
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await FreeCheckSchema.RequireAsync(c, null, ct);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var tokenHash = FreeCheckDefinition.HashToken(token);
        await using var read = new MySqlCommand("SELECT expires_at, claimed_user_id FROM free_checks WHERE token_hash = @hash FOR UPDATE;", c, t);
        read.Parameters.AddWithValue("@hash", tokenHash);
        DateTime now;
        bool claimed;
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw NotFound();
            now = clock.GetUtcNow().UtcDateTime;
            if (reader.GetDateTime(0) <= now) throw Expired();
            claimed = !reader.IsDBNull(1);
        }
        if (!claimed)
            await ExecuteAsync(c, t, "UPDATE free_checks SET claimed_user_id = UUID_TO_BIN(@user), claimed_at = @now WHERE token_hash = @hash;",
                ct, ("@user", userId.ToString()), ("@now", now), ("@hash", tokenHash));
        await t.CommitAsync(ct);
    }

    internal static CollectorStoreException Expired() => new("FREE_CHECK_EXPIRED", "这份体检报告已过期。", 410);
    internal static CollectorStoreException NotFound() => new("FREE_CHECK_NOT_FOUND", "未找到这份体检报告。", 404);
}
