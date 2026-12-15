using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class IdentityStore
{
    private const string ReferralSavepoint = "referral_082";
    private const string ReferralRewardSavepoint = "referral_082_reward";

    /// <summary>
    /// 在注册事务内处理邀请码（迁移 082）：记录邀请关系，并按 <see cref="ReferralRules"/> 判定是否给邀请方团队发放奖励
    /// （不限次数、不限邀请方套餐；只发给新 IP）。码无效 / 不存在 / 邀请方团队非 active 时什么都不写；
    /// 082 未执行（缺表或缺列）时回到保存点并忽略邀请，注册照常。
    /// 「新邮箱」由注册本身保证（已注册邮箱返回 409）；「新 IP」= 注册 IP 从未出现在任何会话中，且没有被另一条已发放的邀请占用
    /// （<c>tenant_referrals.reward_ip</c> 唯一，同一新 IP 并发注册时只有先提交的一条发放，另一条改记为 ip_not_new）。
    /// 锁住邀请方 <c>credit_accounts</c> 行再记账，同一邀请方并发获奖时余额快照正确。
    /// </summary>
    private static async Task ApplyReferralAsync(MySqlConnection connection, MySqlTransaction transaction, string? inviteCode,
        Guid inviteeUserId, Guid inviteeTenantId, string? inviteeIp, CancellationToken cancellationToken)
    {
        var code = ReferralRules.NormalizeCode(inviteCode);
        if (code is null) return;
        await transaction.SaveAsync(ReferralSavepoint, cancellationToken);
        try
        {
            var referrer = await ScalarAsync(connection, transaction, """
                SELECT BIN_TO_UUID(c.tenant_id) FROM tenant_referral_codes c JOIN tenants t ON t.id = c.tenant_id
                WHERE c.code = @code AND t.status = 'active';
                """, cancellationToken, ("@code", code));
            if (referrer is not string referrerText || !Guid.TryParse(referrerText, out var referrerTenantId)
                || referrerTenantId == inviteeTenantId) return;
            var tenant = referrerTenantId.ToString();

            var rewardCredits = Convert.ToDecimal(await ScalarAsync(connection, transaction,
                "SELECT COALESCE((SELECT referral_credits FROM subscription_plans WHERE code = 'free_trial'), 0);",
                cancellationToken) ?? 0m, CultureInfo.InvariantCulture);
            var ip = Limit(inviteeIp, 64);
            var ipSeen = ip is not null && Convert.ToInt64(await ScalarAsync(connection, transaction,
                "SELECT EXISTS (SELECT 1 FROM auth_sessions WHERE created_ip = @ip);",
                cancellationToken, ("@ip", ip)), CultureInfo.InvariantCulture) == 1;
            var reason = ReferralRules.Decide(rewardCredits, ip is not null, ipSeen);

            if (reason is null)
            {
                await transaction.SaveAsync(ReferralRewardSavepoint, cancellationToken);
                try
                {
                    await RewardReferrerAsync(connection, transaction, tenant, inviteeUserId, inviteeTenantId, code, ip!,
                        rewardCredits, cancellationToken);
                    return;
                }
                catch (MySqlException exception) when (exception.Number == 1062)
                {
                    // 同一新 IP 的另一条邀请已先发放（reward_ip 唯一）：撤销本次记账，改记为未发放。
                    await transaction.RollbackAsync(ReferralRewardSavepoint, CancellationToken.None);
                    reason = ReferralReason.IpNotNew;
                }
            }

            await InsertReferralAsync(connection, transaction, tenant, inviteeUserId, inviteeTenantId, code,
                "not_rewarded", ReferralRules.ToCode(reason.Value), 0m, null, null, cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number is 1054 or 1146)
        {
            // 082 未执行：撤销本步骤已做的任何写入，注册其余部分照常提交。
            await transaction.RollbackAsync(ReferralSavepoint, CancellationToken.None);
        }
    }

    private static async Task RewardReferrerAsync(MySqlConnection connection, MySqlTransaction transaction, string tenant,
        Guid inviteeUserId, Guid inviteeTenantId, string code, string ip, decimal credits, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, """
            INSERT IGNORE INTO credit_accounts (tenant_id, available_credits, reserved_credits, lifetime_granted, lifetime_captured, version, updated_at)
            VALUES (UUID_TO_BIN(@tenant), 0, 0, 0, 0, 0, UTC_TIMESTAMP(6));
            """, cancellationToken, ("@tenant", tenant));
        var available = Convert.ToDecimal(await ScalarAsync(connection, transaction,
            "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;",
            cancellationToken, ("@tenant", tenant)), CultureInfo.InvariantCulture);
        var ledgerId = Guid.NewGuid();
        await ExecuteAsync(connection, transaction, """
            INSERT INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, reservation_id, article_version_id, actor_user_id, external_reference, reason, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), 'grant', @credits, @balance, NULL, NULL, NULL, @ref, '邀请新用户注册奖励', UTC_TIMESTAMP(6));
            UPDATE credit_accounts SET available_credits = available_credits + @credits, lifetime_granted = lifetime_granted + @credits,
                version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, cancellationToken, ("@id", ledgerId.ToString()), ("@tenant", tenant), ("@credits", credits),
            ("@balance", available + credits), ("@ref", $"referral:{inviteeUserId:N}"));
        await InsertReferralAsync(connection, transaction, tenant, inviteeUserId, inviteeTenantId, code,
            "rewarded", null, credits, ledgerId, ip, cancellationToken);
    }

    private static Task InsertReferralAsync(MySqlConnection connection, MySqlTransaction transaction, string tenant,
        Guid inviteeUserId, Guid inviteeTenantId, string code, string status, string? reason, decimal credits, Guid? ledgerId,
        string? rewardIp, CancellationToken cancellationToken)
        => ExecuteAsync(connection, transaction, """
            INSERT INTO tenant_referrals (id, referrer_tenant_id, invitee_user_id, invitee_tenant_id, code, status, reason, credits, ledger_entry_id, reward_ip, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@invitee), UUID_TO_BIN(@invitee_tenant), @code, @status, @reason, @credits,
                UUID_TO_BIN(@ledger), @reward_ip, UTC_TIMESTAMP(6));
            """, cancellationToken, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenant), ("@invitee", inviteeUserId.ToString()),
            ("@invitee_tenant", inviteeTenantId.ToString()), ("@code", code), ("@status", status), ("@reason", reason),
            ("@credits", credits), ("@ledger", ledgerId?.ToString()), ("@reward_ip", rewardIp));

    private static async Task<object?> ScalarAsync(MySqlConnection connection, MySqlTransaction transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull ? null : result;
    }
}
