using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 邀请注册奖励（迁移 082）的隔离库测试。连接串来自 <c>JOGEOAI_REFERRAL_TEST_CONNECTION</c>，库名必须是
/// <c>jogeoai_referral_test</c>（按顺序执行 001–082 的一次性库），禁止指向业务库。
/// </summary>
public sealed class ReferralSqlTests
{
    internal const string TestDatabase = "jogeoai_referral_test";
    internal const string ConnectionVariable = "JOGEOAI_REFERRAL_TEST_CONNECTION";
    private const string Password = "Referral-test-password-2026!";

    internal static string ConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(ConnectionVariable)!;
            Assert.Equal(TestDatabase, new MySqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    [ReferralDatabaseFact]
    public async Task EveryInviteeFromANewIpRewardsTheReferrerWithoutAnyLimit()
    {
        var referrer = await Party.RegisterAsync(PrivateEmail(), Ip());
        var code = (await referrer.SummaryAsync()).Code;

        var invitees = new List<Party>();
        for (var i = 0; i < 3; i++)
            invitees.Add(await Party.RegisterAsync(PrivateEmail(), Ip(), i == 0 ? code.ToLowerInvariant() : code));
        Assert.Equal(2000m, await BalanceAsync(referrer.TenantId));
        Assert.All(invitees, invitee => Assert.NotEqual(referrer.TenantId, invitee.TenantId));
        Assert.Equal(500m, await BalanceAsync(invitees[0].TenantId));
        Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@a) AND external_reference = @b",
            referrer.TenantId.ToString(), $"referral:{invitees[0].UserId:N}"));
        Assert.Equal(1000m, await DecimalAsync(
            "SELECT balance_after FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@a) AND external_reference = @b",
            referrer.TenantId.ToString(), $"referral:{invitees[0].UserId:N}"));

        var summary = await referrer.SummaryAsync();
        Assert.Equal(code, summary.Code);
        Assert.True(summary.Eligible);
        Assert.Null(summary.IneligibleReason);
        Assert.Equal((500m, 3, 1500m, 3), (summary.RewardCredits, summary.RewardedCount, summary.RewardedCredits, summary.InvitedCount));

        var store = new ReferralStore(new MySqlDatabase(ConnectionString));
        var page1 = await store.ListInvitationsAsync(referrer.TenantId, null, 2);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(ReferralRules.MaskEmail(invitees[2].Email), page1.Items[0].InviteeEmail);
        Assert.DoesNotContain(invitees[2].Email, page1.Items[0].InviteeEmail);
        Assert.All(page1.Items, item => Assert.Equal((ReferralStatus.Rewarded, (ReferralReason?)null, 500m), (item.Status, item.Reason, item.Credits)));
        Assert.NotNull(page1.NextCursor);
        var page2 = await store.ListInvitationsAsync(referrer.TenantId, page1.NextCursor, 2);
        Assert.Equal(ReferralRules.MaskEmail(invitees[0].Email), Assert.Single(page2.Items).InviteeEmail);
        Assert.Null(page2.NextCursor);

        // 被邀请团队看不到邀请方的记录。
        Assert.Empty((await store.ListInvitationsAsync(invitees[0].TenantId, null, 20)).Items);
        await Assert.ThrowsAsync<CollectorStoreException>(() => store.ListInvitationsAsync(referrer.TenantId, "not-a-cursor", 20));
    }

    [ReferralDatabaseFact]
    public async Task UnknownOrMalformedCodesAreIgnoredAndRegistrationStillSucceeds()
    {
        foreach (var code in new[] { "ZZZZ2222", "bad!", "" })
        {
            var invitee = await Party.RegisterAsync(PrivateEmail(), Ip(), code);
            Assert.Equal(500m, await BalanceAsync(invitee.TenantId));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM tenant_referrals WHERE invitee_user_id = UUID_TO_BIN(@a)", invitee.UserId.ToString()));
        }
    }

    [ReferralDatabaseFact]
    public async Task IpsAlreadySeenOnAnySessionOrMissingAreNotRewarded()
    {
        var referrerIp = Ip();
        var referrer = await Party.RegisterAsync(PrivateEmail(), referrerIp);
        var code = (await referrer.SummaryAsync()).Code;

        var sameAsReferrer = await Party.RegisterAsync(PrivateEmail(), referrerIp, code);
        Assert.Equal("ip_not_new", await ReasonAsync(sameAsReferrer.UserId));

        // 与邀请方无关的其他账号用过的 IP 同样不是新 IP。
        var strangerIp = Ip();
        await Party.RegisterAsync(PrivateEmail(), strangerIp);
        var sameAsStranger = await Party.RegisterAsync(PrivateEmail(), strangerIp, code);
        Assert.Equal("ip_not_new", await ReasonAsync(sameAsStranger.UserId));

        // 第一次出现的 IP 发放；之后同一 IP 的下一位被邀请人不再发放。
        var freshIp = Ip();
        var fresh = await Party.RegisterAsync(PrivateEmail(), freshIp, code);
        Assert.Equal("rewarded", await StatusAsync(fresh.UserId));
        var repeat = await Party.RegisterAsync(PrivateEmail(), freshIp, code);
        Assert.Equal("ip_not_new", await ReasonAsync(repeat.UserId));

        var unknown = await Party.RegisterAsync(PrivateEmail(), null, code);
        Assert.Equal("ip_unknown", await ReasonAsync(unknown.UserId));

        Assert.Equal(1000m, await BalanceAsync(referrer.TenantId));
        var summary = await referrer.SummaryAsync();
        Assert.Equal((1, 500m, 5), (summary.RewardedCount, summary.RewardedCredits, summary.InvitedCount));
    }

    [ReferralDatabaseFact]
    public async Task PaidPlanReferrersAreRewardedToo()
    {
        var referrer = await Party.RegisterAsync(PrivateEmail(), Ip());
        var code = (await referrer.SummaryAsync()).Code;
        await ExecuteAsync("UPDATE tenant_subscriptions SET plan_code = 'basic', expires_at = UTC_TIMESTAMP(6) + INTERVAL 30 DAY WHERE tenant_id = UUID_TO_BIN(@a)",
            referrer.TenantId.ToString());
        Assert.True((await referrer.SummaryAsync()).Eligible);
        var invitee = await Party.RegisterAsync(PrivateEmail(), Ip(), code);
        Assert.Equal("rewarded", await StatusAsync(invitee.UserId));
        Assert.Equal(1000m, await BalanceAsync(referrer.TenantId));
    }

    [ReferralDatabaseFact]
    public async Task ConcurrentInviteesKeepTheBalanceExactAndOneNewIpRewardsOnlyOnce()
    {
        var referrer = await Party.RegisterAsync(PrivateEmail(), Ip());
        var code = (await referrer.SummaryAsync()).Code;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Party.RegisterAsync(PrivateEmail(), Ip(), code)));
        Assert.Equal(2500m, await BalanceAsync(referrer.TenantId));
        Assert.Equal(4L, await CountAsync("SELECT COUNT(DISTINCT balance_after) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@a) AND external_reference LIKE 'referral:%'",
            referrer.TenantId.ToString()));
        Assert.Equal(2500m, await DecimalAsync("SELECT MAX(balance_after) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@a) AND external_reference LIKE 'referral:%'",
            referrer.TenantId.ToString()));

        // 同一个新 IP 同时注册两位被邀请人（不同邀请方）：只有一位发放。
        var other = await Party.RegisterAsync(PrivateEmail(), Ip());
        var otherCode = (await other.SummaryAsync()).Code;
        var sharedIp = Ip();
        var pair = await Task.WhenAll(Party.RegisterAsync(PrivateEmail(), sharedIp, code), Party.RegisterAsync(PrivateEmail(), sharedIp, otherCode));
        var statuses = new[] { await StatusAsync(pair[0].UserId), await StatusAsync(pair[1].UserId) };
        Assert.Single(statuses, status => status == "rewarded");
        Assert.Equal(3000m, (await BalanceAsync(referrer.TenantId)) + (await BalanceAsync(other.TenantId)) - 500m);
    }

    [ReferralDatabaseFact]
    public async Task ConcurrentFirstReadsShareOneCode()
    {
        var referrer = await Party.RegisterAsync(PrivateEmail(), Ip());
        var store = new ReferralStore(new MySqlDatabase(ConnectionString));
        var summaries = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => store.GetSummaryAsync(referrer.TenantId, referrer.UserId)));
        Assert.Single(summaries.Select(summary => summary.Code).Distinct());
        Assert.Equal((true, 0, 0m, 0), (summaries[0].Eligible, summaries[0].RewardedCount, summaries[0].RewardedCredits, summaries[0].InvitedCount));
    }

    [ReferralDatabaseFact]
    public async Task ZeroRewardDisablesTheProgramWithoutBlockingRegistration()
    {
        var referrer = await Party.RegisterAsync(PrivateEmail(), Ip());
        var code = (await referrer.SummaryAsync()).Code;
        // 改的是全局目录（注册用自己的连接，无法包进测试事务），finally 里还原；同一测试类内的用例串行执行。
        await ExecuteAsync("UPDATE subscription_plans SET referral_credits = 0 WHERE code = @a", "free_trial");
        try
        {
            Assert.Equal(ReferralReason.RewardDisabled, (await referrer.SummaryAsync()).IneligibleReason);
            var invitee = await Party.RegisterAsync(PrivateEmail(), Ip(), code);
            Assert.Equal("reward_disabled", await ReasonAsync(invitee.UserId));
        }
        finally
        {
            await ExecuteAsync("UPDATE subscription_plans SET referral_credits = 500 WHERE code = @a", "free_trial");
        }
    }

    // ---- helpers ----

    private static string PrivateEmail() => $"user-{Guid.NewGuid():N}@d{Guid.NewGuid():N}.test";

    // 每次调用都是从未出现过的地址（文档用 IPv6 前缀 + 随机后缀），避免与库里历史会话撞上。
    private static string Ip()
    {
        var hex = Guid.NewGuid().ToString("N");
        return $"2001:db8:{hex[..4]}:{hex[4..8]}:{hex[8..12]}:{hex[12..16]}:{hex[16..20]}:{hex[20..24]}";
    }

    internal sealed record Party(Guid UserId, Guid TenantId, string Email)
    {
        internal static async Task<Party> RegisterAsync(string email, string? ip, string? inviteCode = null)
        {
            var sender = new CodeSender();
            var identity = new IdentityStore(new MySqlDatabase(ConnectionString), sender);
            await identity.SendRegistrationCodeAsync(new(email));
            var session = await identity.RegisterAsync(new(email, Password, sender.Code!, "邀请测试", inviteCode), new(ip, "tests"));
            return new Party(session.User.UserId, session.User.Memberships[0].TenantId, session.User.Email);
        }

        internal Task<ReferralSummaryView> SummaryAsync()
            => new ReferralStore(new MySqlDatabase(ConnectionString)).GetSummaryAsync(TenantId, UserId);
    }

    private static Task<decimal> BalanceAsync(Guid tenantId)
        => DecimalAsync("SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@a)", tenantId.ToString());

    private static async Task<string?> ReasonAsync(Guid inviteeUserId)
        => await ScalarAsync("SELECT reason FROM tenant_referrals WHERE invitee_user_id = UUID_TO_BIN(@a)", inviteeUserId.ToString()) as string;

    private static async Task<string?> StatusAsync(Guid inviteeUserId)
        => await ScalarAsync("SELECT status FROM tenant_referrals WHERE invitee_user_id = UUID_TO_BIN(@a)", inviteeUserId.ToString()) as string;

    private static async Task<decimal> DecimalAsync(string sql, string a, string? b = null)
        => Convert.ToDecimal(await ScalarAsync(sql, a, b), CultureInfo.InvariantCulture);

    private static async Task<long> CountAsync(string sql, string a, string? b = null)
        => Convert.ToInt64(await ScalarAsync(sql, a, b), CultureInfo.InvariantCulture);

    internal static async Task<object?> ScalarAsync(string sql, string a, string? b = null)
    {
        await using var connection = new MySqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", a);
        command.Parameters.AddWithValue("@b", b);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private static async Task ExecuteAsync(string sql, string a)
    {
        await using var connection = new MySqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", a);
        await command.ExecuteNonQueryAsync();
    }

    internal sealed class CodeSender : IRegistrationEmailSender
    {
        public string? Code { get; private set; }
        public void EnsureConfigured() { }
        public Task SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        {
            Code = code;
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// 082 未执行时的行为：只在执行过回滚脚本的隔离库上运行（另设 <c>JOGEOAI_REFERRAL_TEST_UNMIGRATED=1</c>），
/// 与 <see cref="ReferralSqlTests"/> 分开跑，避免改写同库结构。
/// </summary>
public sealed class ReferralUnmigratedSqlTests
{
    [ReferralUnmigratedDatabaseFact]
    public async Task RegistrationIgnoresInviteCodesAndReadsReturn503()
    {
        Assert.Null(await ReferralSqlTests.ScalarAsync(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = @a", "tenant_referrals"));
        var invitee = await ReferralSqlTests.Party.RegisterAsync($"u-{Guid.NewGuid():N}@x{Guid.NewGuid():N}.test", "10.9.9.9", "ABCD2345");
        Assert.Equal(500m, Convert.ToDecimal(await ReferralSqlTests.ScalarAsync(
            "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@a)", invitee.TenantId.ToString()), CultureInfo.InvariantCulture));
        var store = new ReferralStore(new MySqlDatabase(ReferralSqlTests.ConnectionString));
        Assert.Equal(ReferralRules.SchemaNotMigratedCode,
            (await Assert.ThrowsAsync<CollectorStoreException>(() => store.GetSummaryAsync(invitee.TenantId, invitee.UserId))).Code);
        Assert.Equal(ReferralRules.SchemaNotMigratedCode,
            (await Assert.ThrowsAsync<CollectorStoreException>(() => store.ListInvitationsAsync(invitee.TenantId, null, 20))).Code);
    }
}

public sealed class ReferralDatabaseFactAttribute : FactAttribute
{
    public ReferralDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReferralSqlTests.ConnectionVariable)))
            Skip = $"需要隔离测试库 {ReferralSqlTests.TestDatabase}（已执行 001–082）；不能使用业务库。";
        else if (Environment.GetEnvironmentVariable("JOGEOAI_REFERRAL_TEST_UNMIGRATED") == "1")
            Skip = "当前隔离库处于 082 回滚状态。";
    }
}

public sealed class ReferralUnmigratedDatabaseFactAttribute : FactAttribute
{
    public ReferralUnmigratedDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReferralSqlTests.ConnectionVariable))
            || Environment.GetEnvironmentVariable("JOGEOAI_REFERRAL_TEST_UNMIGRATED") != "1")
            Skip = "只在执行过 082 回滚脚本的隔离库上运行（JOGEOAI_REFERRAL_TEST_UNMIGRATED=1）。";
    }
}
