using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 已登录用户修改密码（<see cref="AccountPasswordStore"/>，迁移 084）在隔离库 <c>jogeoai_admin_users_test</c> 上的端到端行为：
/// 成功时当前会话保留、其他会话吊销、未使用的重置链接作废、修改密码失败计数清零且登录锁定不动、发送通知；当前密码错误计数、
/// 第 5 次起锁定（429，不校验密码）、到期放行；不查库的校验不计数；事务外读到的哈希在提交前被改掉时 409；两个请求并发改密最多一个成功
/// （25 轮）；通知失败不影响结果且日志无秘密。084 未执行时的 503 见 <c>PasswordResetSqlTests</c> 的迁移用例。
/// 需要 <c>JOGEOAI_ADMIN_USERS_TEST_CONNECTION</c>；未配置时跳过。
/// </summary>
[Collection(AdminUsersSqlCollection.Name)]
public sealed class AccountPasswordSqlTests
{
    private const string OldPassword = "Original-passw0rd";
    private const string NewPassword = "Brand-new-passw0rd";

    [AdminUsersDatabaseFact]
    public async Task ChangeKeepsTheCurrentSessionRevokesTheOthersVoidsLinksAndNotifies()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: OldPassword);
        var current = await f.AddSessionAsync(user.Id);
        var others = new[] { await f.AddSessionAsync(user.Id), await f.AddSessionAsync(user.Id) };
        var bystander = await f.CreateUserAsync(password: OldPassword);
        var bystanderSession = await f.AddSessionAsync(bystander.Id);
        await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        var link = f.Mail.Sent[^1];
        // Two earlier wrong attempts, and a login lock that a password change must leave alone.
        for (var i = 0; i < 2; i++)
            await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
                () => f.Passwords.ChangeAsync(user.Id, current.Id, new("Wrong-passw0rd", NewPassword)));
        Assert.Equal(2, (await f.PasswordChangeThrottleAsync(user.Id))!.Value.Failures);
        await f.SetThrottleAsync(user.Email, 7, null);
        var auditsBefore = (await f.AuditsAsync(user.Id)).Count;
        var hashBefore = await f.PasswordHashAsync(user.Id);

        var result = await f.Passwords.ChangeAsync(user.Id, current.Id, new(OldPassword, NewPassword));

        Assert.Equal(PasswordChangeResult.Success, result);
        var hashAfter = await f.PasswordHashAsync(user.Id);
        Assert.NotEqual(hashBefore, hashAfter);
        Assert.NotNull(await f.Identity.ValidateSessionAsync(current.Token));
        foreach (var other in others) Assert.Null(await f.Identity.ValidateSessionAsync(other.Token));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(bystanderSession.Token));
        Assert.NotNull((await f.ResetRowAsync(link.Token)).VoidedAt);
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(link.Token, "Another-passw0rd")));
        Assert.Equal((0, (DateTime?)null), await f.PasswordChangeThrottleAsync(user.Id));
        Assert.Equal((7, (DateTime?)null), await f.ThrottleAsync(user.Email));
        Assert.Equal("active", await f.StatusAsync(user.Id));
        Assert.Null(await f.Identity.LoginAsync(new(user.Email, OldPassword), new()));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, NewPassword), new()));
        Assert.Equal(auditsBefore, (await f.AuditsAsync(user.Id)).Count);

        var notice = Assert.Single(f.Mail.Changed);
        Assert.Equal(user.Email, notice.Email);
        Assert.Equal(f.Clock.GetUtcNow(), notice.ChangedAt);
        Assert.Equal(2, f.PasswordLog.Entries.Count(e => e.EventId.Id == 4207));
        f.AssertLogsHaveNoSecret([OldPassword, NewPassword, "Wrong-passw0rd", hashBefore, hashAfter, user.Email, link.Token]);
    }

    [AdminUsersDatabaseFact]
    public async Task WrongCurrentPasswordsAreCountedAndTheFifthLocksWithoutCheckingThePassword()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: OldPassword);
        var session = await f.AddSessionAsync(user.Id);
        for (var i = 1; i <= 4; i++)
        {
            await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
                () => f.Passwords.ChangeAsync(user.Id, session.Id, new($"Wrong-passw0rd-{i}", NewPassword)));
            Assert.Equal((i, (DateTime?)null), await f.PasswordChangeThrottleAsync(user.Id));
        }
        await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
            () => f.Passwords.ChangeAsync(user.Id, session.Id, new("Wrong-passw0rd-5", NewPassword)));
        var lockedUntil = (await f.PasswordChangeThrottleAsync(user.Id))!.Value.LockedUntil;
        Assert.Equal((DateTime?)AdminUsersSql.Micro(f.Clock.GetUtcNow().AddMinutes(5).UtcDateTime), lockedUntil);

        // Locked: even the right password is refused, nothing is counted, nothing changes.
        var hashBefore = await f.PasswordHashAsync(user.Id);
        Assert.Equal(PasswordChangeResult.Locked(300), await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));
        f.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(PasswordChangeResult.Locked(60), await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));
        Assert.Equal(5, (await f.PasswordChangeThrottleAsync(user.Id))!.Value.Failures);
        Assert.Equal(hashBefore, await f.PasswordHashAsync(user.Id));
        Assert.Contains(f.PasswordLog.Entries, e => e.EventId.Id == 4207 && e.Text.Contains("reason=locked", StringComparison.Ordinal));

        // The login counter is a different subject and stays untouched.
        Assert.Null(await f.ThrottleAsync(user.Email));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, OldPassword), new()));

        // After the lock: one more wrong password locks for 10 minutes; the right one succeeds and resets the counter.
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
            () => f.Passwords.ChangeAsync(user.Id, session.Id, new("Wrong-passw0rd-6", NewPassword)));
        Assert.Equal(PasswordChangeResult.Locked(600), await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(PasswordChangeResult.Success, await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));
        Assert.Equal((0, (DateTime?)null), await f.PasswordChangeThrottleAsync(user.Id));
    }

    [AdminUsersDatabaseFact]
    public async Task ChecksBeforeTheDatabaseAreNotCountedAndAnAccountWithoutAPasswordIsRefused()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: OldPassword);
        var session = await f.AddSessionAsync(user.Id);
        foreach (var password in new[] { null, "", "1234567", new string('p', 129) })
            await AdminUsersSql.AssertCodeAsync("INVALID_PASSWORD", 400,
                () => f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, password)));
        await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.PasswordUnchangedCode, 400,
            () => f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, OldPassword)));
        foreach (var current in new[] { null, "", new string('c', 129) })
            await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
                () => f.Passwords.ChangeAsync(user.Id, session.Id, new(current, NewPassword)));
        Assert.Null(await f.PasswordChangeThrottleAsync(user.Id));
        // Boundary lengths are accepted.
        Assert.Equal(PasswordChangeResult.Success,
            await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, new string('p', 128))));
        Assert.Equal(PasswordChangeResult.Success,
            await f.Passwords.ChangeAsync(user.Id, session.Id, new(new string('p', 128), "12345678")));

        // No usable password (placeholder hash, e.g. a future Google-only account): refused as a wrong current password, and counted.
        var noPassword = await f.CreateUserAsync();
        var noPasswordSession = await f.AddSessionAsync(noPassword.Id);
        await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
            () => f.Passwords.ChangeAsync(noPassword.Id, noPasswordSession.Id, new("not-a-login", NewPassword)));
        Assert.Equal(1, (await f.PasswordChangeThrottleAsync(noPassword.Id))!.Value.Failures);
        Assert.Equal("not-a-login", await f.PasswordHashAsync(noPassword.Id));

        // An account that is no longer active: 401, nothing counted.
        var disabled = await f.CreateUserAsync(password: OldPassword, status: "disabled");
        await AdminUsersSql.AssertCodeAsync("AUTHENTICATION_REQUIRED", 401,
            () => f.Passwords.ChangeAsync(disabled.Id, Guid.NewGuid(), new(OldPassword, NewPassword)));
        await AdminUsersSql.AssertCodeAsync("AUTHENTICATION_REQUIRED", 401,
            () => f.Passwords.ChangeAsync(Guid.NewGuid(), Guid.NewGuid(), new(OldPassword, NewPassword)));
        Assert.Null(await f.PasswordChangeThrottleAsync(disabled.Id));
    }

    [AdminUsersDatabaseFact]
    public async Task APasswordChangedAfterTheCheckAndBeforeTheCommitAnswers409AndChangesNothing()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: OldPassword);
        var session = await f.AddSessionAsync(user.Id);
        var other = await f.AddSessionAsync(user.Id);
        var elsewhere = IdentityStore.HashPassword("Set-elsewhere-passw0rd");

        // Hold the user row, let the change verify against the old hash and block on the row lock, then change the hash and commit.
        await using (var gate = new MySqlConnection(f.Connection))
        {
            await gate.OpenAsync();
            await using var transaction = await gate.BeginTransactionAsync();
            await using (var lockRow = new MySqlCommand("SELECT id FROM auth_users WHERE id = UUID_TO_BIN(@u) FOR UPDATE;", gate, transaction))
            {
                lockRow.Parameters.AddWithValue("@u", user.Id.ToString());
                await lockRow.ExecuteScalarAsync();
            }
            var change = Task.Run(() => f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));
            await Task.Delay(1500);
            Assert.False(change.IsCompleted, "修改密码应当卡在被锁住的用户行上");
            await using (var update = new MySqlCommand("UPDATE auth_users SET password_hash = @h WHERE id = UUID_TO_BIN(@u);", gate, transaction))
            {
                update.Parameters.AddWithValue("@h", elsewhere);
                update.Parameters.AddWithValue("@u", user.Id.ToString());
                await update.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => change);
            Assert.Equal((PasswordChangeRules.ChangedConcurrentlyCode, 409), (error.Code, error.StatusCode));
        }

        Assert.Equal(elsewhere, await f.PasswordHashAsync(user.Id));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(other.Token));
        Assert.Empty(f.Mail.Changed);
        Assert.Contains(f.PasswordLog.Entries, e => e.EventId.Id == 4207 && e.Text.Contains("reason=changed_concurrently", StringComparison.Ordinal));
        // Not a wrong password: nothing is counted.
        Assert.Null(await f.PasswordChangeThrottleAsync(user.Id));
    }

    [AdminUsersDatabaseFact]
    public async Task TwoConcurrentChangesLetAtMostOneThrough()
    {
        var f = new AdminUsersSql();
        for (var round = 1; round <= 25; round++)
        {
            var user = await f.CreateUserAsync(password: OldPassword); // sessions only validate with a membership
            var first = await f.AddSessionAsync(user.Id);
            var second = await f.AddSessionAsync(user.Id);
            Func<Task<object>> one = async () => await f.Passwords.ChangeAsync(user.Id, first.Id, new(OldPassword, NewPassword + "-a"));
            Func<Task<object>> two = async () => await f.Passwords.ChangeAsync(user.Id, second.Id, new(OldPassword, NewPassword + "-b"));
            var results = await AdminUsersSql.RaceAsync(one, two);

            var winners = results.Select((result, index) => (result, index)).Where(item => item.result is PasswordChangeResult { Changed: true })
                .Select(item => item.index).ToArray();
            Assert.True(winners.Length == 1, $"第 {round} 轮：{string.Join(" | ", results)}");
            var loser = Assert.IsType<CollectorStoreException>(results[1 - winners[0]]);
            Assert.Contains(loser.Code, new[] { PasswordChangeRules.ChangedConcurrentlyCode, PasswordChangeRules.InvalidCurrentPasswordCode });
            var (winnerSession, loserSession, winnerPassword) = winners[0] == 0
                ? (first, second, NewPassword + "-a")
                : (second, first, NewPassword + "-b");
            Assert.NotNull(await f.Identity.ValidateSessionAsync(winnerSession.Token));
            Assert.Null(await f.Identity.ValidateSessionAsync(loserSession.Token));
            Assert.True(IdentityStore.VerifyPassword(winnerPassword, await f.PasswordHashAsync(user.Id)));
        }
    }

    [AdminUsersDatabaseFact]
    public async Task AFailedNotificationKeepsTheChangeAndLogsOnlyTheErrorType()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: OldPassword);
        var session = await f.AddSessionAsync(user.Id);
        f.Mail.OnChanged = () => throw new CollectorStoreException("EMAIL_SEND_FAILED", "密码已修改通知邮件发送失败。", 503);

        Assert.Equal(PasswordChangeResult.Success, await f.Passwords.ChangeAsync(user.Id, session.Id, new(OldPassword, NewPassword)));

        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, NewPassword), new()));
        var warning = Assert.Single(f.PasswordLog.Entries, e => e.EventId.Id == 4206);
        Assert.Equal((LogLevel.Warning, "PasswordChangedNotifyFailed"), (warning.Level, warning.EventId.Name));
        Assert.Contains("CollectorStoreException", warning.Text, StringComparison.Ordinal);
        f.AssertLogsHaveNoSecret([user.Email, OldPassword, NewPassword]);
    }
}
