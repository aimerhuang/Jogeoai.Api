using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 安卓网页账号（迁移 070 的全局账号表 collector_android_web_accounts）的派单判断与健康状态，只在共享口径下使用。
/// 账号不属于租户：状态、小时 / 日配额、最小间隔、在途占用和限流冷却都按账号本身计，配额数 collector_android_web_attempts。
/// 规则与上线前读桌面账号池时相同（研究 W 2.3 第 4、5 步）；限流冷却的基数和上限改读 collector_android_web_circuits 的两列，
/// 连击数改记在账号行上（被接受的回答清零）；健康事件写 collector_app_events，actor 为来源终端。
/// 加锁：账号行 FOR UPDATE，调用方此前已锁设备行和绑定行。
/// </summary>
internal static class AndroidWebAccounts
{
    // 与 035 平台默认值相同；熔断表缺行时使用。
    private const int DefaultCooldownBaseSeconds = 1800;
    private const int DefaultCooldownMaxSeconds = 28800;

    private sealed record Account(string Platform, string Status, bool CooldownDue);

    private static CollectorStoreException Forbidden() => new("WEB_BINDING_FORBIDDEN", "网页绑定不存在或不属于当前节点及设备。", 403);

    private static async Task<Account> LockAsync(MySqlConnection c, MySqlTransaction t, Guid id, string platform, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, t, """
            SELECT platform_code,status,(status='cooling' AND cooldown_until<=UTC_TIMESTAMP(6)) IS TRUE
            FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id) FOR UPDATE;
            """, ct, ("@id", id.ToString()));
        if (row is null || row[0] != platform) throw Forbidden();
        return new(row[0], row[1], CollectorSessionDispatch.ParseBool(row[2]));
    }

    private static Task<int> EventAsync(MySqlConnection c, MySqlTransaction t, string kind, string node, Guid binding, string platform,
        object detail, CancellationToken ct)
        => AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent(kind, AppCollectorPoolStore.NodeActor(node), node,
            binding, platform, Detail: detail), ct);

    /// <summary>
    /// 领取前判断账号此刻能否再派一题：冷却到期的账号先恢复为 active（写 web_account_cooldown_expired），
    /// 之后要求状态为 active、近 1 小时和 24 小时的领取数低于配额、距上次领取已过最小间隔、没有未结束的尝试。
    /// </summary>
    internal static async Task<bool> AvailableForLeaseAsync(MySqlConnection c, MySqlTransaction t, string node, Guid binding,
        Guid accountId, string platform, CancellationToken ct)
    {
        var account = await LockAsync(c, t, accountId, platform, ct);
        if (account.Status == "cooling" && account.CooldownDue)
        {
            await ExecuteAsync(c, t, """
                UPDATE collector_android_web_accounts SET status='active',cooldown_until=NULL,status_changed_at=UTC_TIMESTAMP(6),
                  updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
                """, ct, ("@id", accountId.ToString()));
            await EventAsync(c, t, "web_account_cooldown_expired", node, binding, platform,
                new { accountId, fromStatus = "cooling", toStatus = "active" }, ct);
        }
        else if (account.Status != "active") return false;
        var row = await QuerySingleAsync(c, t, """
            SELECT ((SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.account_id=w.id
                       AND a.lease_started_at>UTC_TIMESTAMP(6)-INTERVAL 1 HOUR)<w.hourly_quota
                AND (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.account_id=w.id
                       AND a.lease_started_at>UTC_TIMESTAMP(6)-INTERVAL 24 HOUR)<w.daily_quota
                AND (w.last_leased_at IS NULL OR w.last_leased_at+INTERVAL w.min_interval_seconds SECOND<=UTC_TIMESTAMP(6))
                AND NOT EXISTS (SELECT 1 FROM collector_android_web_attempts a WHERE a.account_id=w.id
                       AND a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6))) IS TRUE
            FROM collector_android_web_accounts w WHERE w.id=UUID_TO_BIN(@id);
            """, ct, ("@id", accountId.ToString()));
        return row is not null && CollectorSessionDispatch.ParseBool(row[0]);
    }

    /// <summary>领取成功后记录账号的最近领取时间（最小间隔由此计算）。</summary>
    internal static Task<int> MarkLeasedAsync(MySqlConnection c, MySqlTransaction t, Guid accountId, CancellationToken ct)
        => ExecuteAsync(c, t, "UPDATE collector_android_web_accounts SET last_leased_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);",
            ct, ("@id", accountId.ToString()));

    /// <summary>回答被接受即证明账号健康，限流连击数清零（上线前由 accepted 领取记录截断计数，口径相同）。</summary>
    internal static Task<int> AcceptedAsync(MySqlConnection c, MySqlTransaction t, Guid task, int leaseVersion, CancellationToken ct)
        => ExecuteAsync(c, t, """
            UPDATE collector_android_web_accounts w JOIN collector_android_web_attempts a ON a.account_id=w.id
            SET w.rate_limit_streak=0 WHERE a.task_id=UUID_TO_BIN(@task) AND a.lease_version=@version AND w.rate_limit_streak<>0;
            """, ct, ("@task", task.ToString()), ("@version", leaseVersion));

    /// <summary>
    /// 探测或执行中报来 rate_limited / challenge_required 时更新账号：challenge_required → needs_verification；
    /// rate_limited → cooling，冷却秒数为 基数 × 2^连击数（最多 2^20），不超过上限。已停用、待人工验证的账号不变；
    /// 冷却未到期时再报限流只返回现有冷却。返回新的冷却截止时间（没有冷却时为 null）。
    /// </summary>
    internal static async Task<DateTimeOffset?> ApplyHealthAsync(MySqlConnection c, MySqlTransaction t, string node, Guid binding,
        Guid accountId, string platform, string state, CancellationToken ct)
    {
        if (state is not ("rate_limited" or "challenge_required")) return null;
        var account = await LockAsync(c, t, accountId, platform, ct);
        if (account.Status is "disabled" or "needs_verification") return null;
        if (state == "rate_limited" && account.Status == "cooling" && !account.CooldownDue)
            return await CooldownAsync(c, t, accountId, ct);
        var next = state == "challenge_required" ? "needs_verification" : "cooling";
        var seconds = 0L;
        if (state == "rate_limited")
        {
            var settings = await QuerySingleAsync(c, t, """
                SELECT rate_limit_cooldown_base_seconds,rate_limit_cooldown_max_seconds FROM collector_android_web_circuits WHERE platform_code=@p;
                """, ct, ("@p", platform));
            var baseSeconds = settings is null ? DefaultCooldownBaseSeconds : int.Parse(settings[0], CultureInfo.InvariantCulture);
            var maxSeconds = settings is null ? DefaultCooldownMaxSeconds : int.Parse(settings[1], CultureInfo.InvariantCulture);
            var streak = int.Parse((await QuerySingleAsync(c, t, "SELECT rate_limit_streak FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id);",
                ct, ("@id", accountId.ToString())))![0], CultureInfo.InvariantCulture);
            seconds = (long)Math.Min(baseSeconds * Math.Pow(2, Math.Min(streak, 20)), maxSeconds);
        }
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_accounts SET status=@next,cooldown_until=IF(@seconds=0,NULL,UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND),
                rate_limit_streak=rate_limit_streak+IF(@seconds=0,0,1),status_changed_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6)
            WHERE id=UUID_TO_BIN(@id);
            """, ct, ("@id", accountId.ToString()), ("@next", next), ("@seconds", seconds));
        await EventAsync(c, t, "web_account_status_changed", node, binding, platform,
            new { accountId, fromStatus = account.Status, toStatus = next, failureCode = state, source = "probe" }, ct);
        return seconds == 0 ? null : await CooldownAsync(c, t, accountId, ct);
    }

    /// <summary>
    /// 账号自动恢复（design 4.4）：账号处于 needs_verification，且这次 ready 探测的观测时间晚于账号状态变化时间时改回 active，
    /// 写 web_account_recovered。管理员停用（disabled）的账号不恢复；冷却中的账号仍按冷却到期恢复。返回是否恢复。
    /// 绑定的验证在报 challenge_required / login_required 时已经清空，恢复后按自动验证重新验证。
    /// </summary>
    internal static async Task<bool> RecoverAsync(MySqlConnection c, MySqlTransaction t, string node, Guid binding, Guid accountId,
        string platform, DateTimeOffset observedAt, CancellationToken ct)
    {
        var recovered = await ExecuteAsync(c, t, """
            UPDATE collector_android_web_accounts SET status='active',cooldown_until=NULL,status_changed_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6)
            WHERE id=UUID_TO_BIN(@id) AND platform_code=@p AND status='needs_verification' AND status_changed_at<@obs;
            """, ct, ("@id", accountId.ToString()), ("@p", platform), ("@obs", observedAt.UtcDateTime)) > 0;
        if (recovered)
            await EventAsync(c, t, "web_account_recovered", node, binding, platform,
                new { accountId, fromStatus = "needs_verification", toStatus = "active", source = "probe" }, ct);
        return recovered;
    }

    private static async Task<DateTimeOffset> CooldownAsync(MySqlConnection c, MySqlTransaction t, Guid accountId, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, t, "SELECT DATE_FORMAT(cooldown_until,'%Y-%m-%dT%H:%i:%s.%fZ') FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@id);",
            ct, ("@id", accountId.ToString()));
        return DateTimeOffset.Parse(row![0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
