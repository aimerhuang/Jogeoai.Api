using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebNodeStore
{
    // 上线前的口径（缺 070 或开关关闭）：账号在桌面账号池里。共享口径见 AndroidWebAccounts.ApplyHealthAsync。
    // Only update the affected account. The desktop and native platform circuit state are separate.
    private static async Task<DateTimeOffset?> ApplyAccountHealth(MySqlConnection c, MySqlTransaction t, Binding b, string state, CancellationToken ct)
    {
        if (state is not ("rate_limited" or "challenge_required")) return null;
        var account = await CollectorSessionDispatch.LockProfileAsync(c, t, b.Tenant, b.Account, "cn", ct);
        if (account.PlatformCode != b.Platform) throw Forbidden();
        if (account.Status is "disabled" or "expired" or "needs_verification") return null;
        if (state == "rate_limited" && account.Status == "cooling" && !account.CooldownDue)
            return await AccountCooldown(c, t, b.Account, ct);
        var next = state == "challenge_required" ? "needs_verification" : "cooling";
        var seconds = 0L;
        if (state == "rate_limited")
        {
            var platform = await CollectorSessionDispatch.LockPlatformAsync(c, t, b.Tenant, "cn", b.Platform, ct);
            var streak = await CollectorSessionPoolStore.RateLimitStreakAsync(c, t, b.Tenant, b.Account, ct);
            seconds = (long)Math.Min(platform.RateLimitCooldownBaseSeconds * Math.Pow(2, Math.Min(streak, 20)), platform.RateLimitCooldownMaxSeconds);
        }
        await ExecuteAsync(c, t, """
            UPDATE collector_session_profiles SET status=@next,cooldown_until=IF(@seconds=0,NULL,UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND),
                consecutive_challenges=consecutive_challenges+IF(@seconds=0,1,0),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
            """, ct, ("@id", b.Account.ToString()), ("@next", next), ("@seconds", seconds));
        await CollectorSessionDispatch.InsertHealthEventAsync(c, t, new(b.Tenant, "cn", b.Platform, b.Account, "failure_reported", account.Status, next, state, "probe", NodeId: b.Node), ct);
        return seconds == 0 ? null : await AccountCooldown(c, t, b.Account, ct);
    }

    private static async Task<DateTimeOffset> AccountCooldown(MySqlConnection c, MySqlTransaction t, Guid account, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, t, "SELECT DATE_FORMAT(cooldown_until,'%Y-%m-%dT%H:%i:%s.%fZ') FROM collector_session_profiles WHERE id=UUID_TO_BIN(@id);", ct, ("@id", account.ToString()));
        return Time(row![0]);
    }
}
