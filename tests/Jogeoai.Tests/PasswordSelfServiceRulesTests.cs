using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;

namespace Jogeoai.Tests;

/// <summary>
/// 自助找回密码与修改密码的纯规则（无 IO）：每日 5 封的边界与滚动 24 小时窗口、修改密码锁定时长序列（5、10、20、40、60 分钟）
/// 与参数校验（不能比登录锁定更宽松）、频控主体哈希、来源与错误码常量。
/// </summary>
public sealed class PasswordSelfServiceRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DailyCapIsFiveDeliveredMailsInARolling24HourWindow()
    {
        Assert.Equal(5, PasswordResetRules.SelfDailyCap);
        Assert.Equal(TimeSpan.FromHours(24), PasswordResetRules.SelfDailyWindow);
        foreach (var delivered in new long[] { 0, 1, 4 }) Assert.False(PasswordResetRules.SelfDailyCapReached(delivered));
        foreach (var delivered in new long[] { 5, 6, 100 }) Assert.True(PasswordResetRules.SelfDailyCapReached(delivered));

        // Rolling, not calendar: the window start is exactly 24 h before now, whatever the time zone or the time of day.
        Assert.Equal(T0.AddHours(-24), PasswordResetRules.SelfDailyWindowStart(T0));
        var nearMidnightBeijing = new DateTimeOffset(2026, 12, 15, 23, 59, 0, TimeSpan.FromHours(8));
        Assert.Equal(nearMidnightBeijing.AddDays(-1), PasswordResetRules.SelfDailyWindowStart(nearMidnightBeijing));
    }

    [Fact]
    public void OriginsResendHintAndCodesAreStable()
    {
        Assert.Equal(("admin", "self"), (PasswordResetRules.OriginAdmin, PasswordResetRules.OriginSelf));
        Assert.Equal(PasswordResetRules.ResendAfterSeconds, (int)PasswordResetRules.MinInterval.TotalSeconds);
        Assert.Equal("PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED", PasswordResetRules.SelfServiceSchemaNotMigratedCode);
        Assert.Equal("重置链接无效或已过期，请重新申请重置密码。", PasswordResetRules.TokenInvalidMessage);
        Assert.Equal(("pwd_change", "INVALID_CURRENT_PASSWORD", "PASSWORD_UNCHANGED", "PASSWORD_CHANGED_CONCURRENTLY", "RATE_LIMITED"),
            (PasswordChangeRules.ThrottleScope, PasswordChangeRules.InvalidCurrentPasswordCode, PasswordChangeRules.PasswordUnchangedCode,
                PasswordChangeRules.ChangedConcurrentlyCode, PasswordChangeRules.RateLimitedCode));
        // The scope fits auth_login_throttle.scope VARCHAR(16).
        Assert.True(PasswordChangeRules.ThrottleScope.Length <= 16);
    }

    [Fact]
    public void PasswordChangeLocksAfterFiveFailuresFor5To60MinutesAndIsStricterThanLogin()
    {
        var options = new PasswordChangeThrottleOptions();
        Assert.Equal("Auth:PasswordChange", PasswordChangeThrottleOptions.SectionName);
        Assert.True(options.IsValid());
        var throttle = options.AsThrottleOptions();
        Assert.Equal([null, null, null, null], Enumerable.Range(1, 4).Select(n => LoginThrottleRules.LockDuration(n, throttle)));
        Assert.Equal(new TimeSpan?[] { TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(40),
                TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(60) },
            Enumerable.Range(5, 6).Select(n => LoginThrottleRules.LockDuration(n, throttle)));
        Assert.Equal(TimeSpan.FromMinutes(60), LoginThrottleRules.LockDuration(int.MaxValue, throttle));

        // Sequence through the shared rule functions: the 5th consecutive failure locks; the lock expires on its own.
        LoginThrottleState? state = null;
        for (var i = 0; i < 4; i++) state = LoginThrottleRules.RecordFailure(state, T0, throttle);
        Assert.True(LoginThrottleRules.Evaluate(state, T0).IsAllowed);
        state = LoginThrottleRules.RecordFailure(state, T0, throttle);
        var locked = LoginThrottleRules.Evaluate(state, T0);
        Assert.Equal((LoginThrottleOutcome.AccountLocked, 300), (locked.Outcome, locked.RetryAfterSeconds));
        Assert.True(LoginThrottleRules.Evaluate(state, T0.AddMinutes(5)).IsAllowed);

        // Stricter than the login defaults on every axis.
        var login = new LoginThrottleOptions();
        Assert.True(throttle.AccountFailureThreshold < login.AccountFailureThreshold);
        Assert.True(throttle.AccountBaseBackoff > login.AccountBaseBackoff);
        Assert.True(throttle.AccountMaxBackoff > login.AccountMaxBackoff);
    }

    [Theory]
    [InlineData(0, 5, 60, false)]
    [InlineData(31, 5, 60, false)]
    [InlineData(5, 0, 60, false)]
    [InlineData(5, 10, 5, false)]
    [InlineData(5, 5, 14, false)]
    [InlineData(1, 1, 15, true)]
    [InlineData(30, 5, 60, true)]
    public void OptionsCannotBeLooserThanTheLoginLock(int threshold, int baseMinutes, int maxMinutes, bool valid)
        => Assert.Equal(valid, new PasswordChangeThrottleOptions
        {
            FailureThreshold = threshold,
            BaseBackoff = TimeSpan.FromMinutes(baseMinutes),
            MaxBackoff = TimeSpan.FromMinutes(maxMinutes),
        }.IsValid());

    [Fact]
    public void FirstLockShorterThanTheLoginDefaultIsRejected()
    {
        // A sub-minute first lock would retry faster than the login lock's default 1-minute first step.
        Assert.False(new PasswordChangeThrottleOptions { BaseBackoff = TimeSpan.FromSeconds(30) }.IsValid());
        Assert.True(new PasswordChangeThrottleOptions { BaseBackoff = new LoginThrottleOptions().AccountBaseBackoff }.IsValid());
    }

    [Fact]
    public void SubjectHashIsTheSha256OfTheUserIdInNFormat()
    {
        var user = Guid.Parse("0b9e3c1a-5d2f-4e6a-8c7b-1a2b3c4d5e6f");
        var hash = PasswordChangeRules.SubjectHash(user);
        Assert.Equal(64, hash.Length);
        Assert.True(hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("0b9e3c1a5d2f4e6a8c7b1a2b3c4d5e6f"))).ToLowerInvariant(), hash);
        Assert.NotEqual(hash, PasswordChangeRules.SubjectHash(Guid.NewGuid()));
        // Never the same subject as a login counter, even for an email that happens to look like the id.
        Assert.NotEqual(hash, LoginThrottleRules.AccountSubjectHash(user.ToString("D")));
    }
}
