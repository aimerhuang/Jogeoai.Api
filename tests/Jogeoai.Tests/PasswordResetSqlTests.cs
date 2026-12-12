using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 管理员触发的密码重置（<see cref="PasswordResetStore"/>，迁移 073）在隔离库 <c>jogeoai_admin_users_test</c> 上的端到端行为：
/// 发信只返回过期时间且库里只有令牌哈希、60 秒间隔与旧链接作废、发信失败 / 未配置 / 站点地址无效不留痕、发信期间的竞态
/// （账号被禁用 → USER_NOT_ACTIVE；用户用旧链接改了密码 → PASSWORD_RESET_SUPERSEDED，可立即重发）、并发触发只放行一个、
/// 确认成功的全部效果与各种无效令牌、073 / 045 缺表时的降级。需要 <c>JOGEOAI_ADMIN_USERS_TEST_CONNECTION</c>；未配置时跳过。
/// 临时删除或改名的表都在 finally 里按迁移文件恢复，并核对 <c>SHOW CREATE TABLE</c> 与原结构一致。
/// </summary>
[Collection(AdminUsersSqlCollection.Name)]
public sealed class PasswordResetSqlTests
{
    private const string NewPassword = "Brand-new-passw0rd";

    [AdminUsersDatabaseFact]
    public async Task RequestSendsOneLinkReturnsOnlyTheExpiryAndStoresOnlyTheHash()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync(password: "Original-passw0rd");
        var session = await f.AddSessionAsync(user.Id);
        var hashBefore = await f.PasswordHashAsync(user.Id);
        var createdAt = UserAccountSql.Db(f.Clock.GetUtcNow());

        var result = await f.Resets.RequestAsync(user.Id, "  用户来电 ", actor);

        Assert.Equal(createdAt + TimeSpan.FromMinutes(30), result.ExpiresAt);
        Assert.Equal([nameof(AdminUserPasswordResetResult.ExpiresAt)], typeof(AdminUserPasswordResetResult).GetProperties().Select(p => p.Name));
        var mail = Assert.Single(f.Mail.Sent);
        Assert.Equal(user.Email, mail.Email);
        Assert.Equal($"{AdminUsersSql.SiteUrl}/reset-password#token={mail.Token}", mail.Link);
        Assert.Equal(result.ExpiresAt, mail.ExpiresAt);
        Assert.Equal(43, mail.Token.Length); // 32 random bytes, base64url without padding

        // The database holds the SHA-256 of the token only.
        var row = await f.ResetRowAsync(mail.Token);
        Assert.Equal(IdentityStore.TokenHash(mail.Token), row.TokenHash);
        Assert.Equal((createdAt.UtcDateTime, result.ExpiresAt.UtcDateTime), (row.CreatedAt, row.ExpiresAt));
        Assert.NotNull(row.DeliveredAt);
        Assert.Equal(((DateTime?)null, (DateTime?)null), (row.ConsumedAt, row.VoidedAt));
        Assert.DoesNotContain(mail.Token, row.Raw, StringComparison.Ordinal);
        Assert.Equal(1L, await f.ResetCountAsync(user.Id));

        // Triggering neither changes the password nor signs the user out.
        Assert.Equal(hashBefore, await f.PasswordHashAsync(user.Id));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));

        var audit = Assert.Single(await f.AuditsAsync(user.Id));
        Assert.Equal((AdminAuditActions.UserPasswordResetSend, "用户来电", (System.Text.Json.JsonElement?)null), (audit.Action, audit.Reason, audit.Before));
        Assert.Equal(result.ExpiresAt, audit.After!.Value.GetProperty("expiresAt").GetDateTimeOffset());
        var secrets = new[] { mail.Token, IdentityStore.TokenHash(mail.Token), mail.Link, user.Email, hashBefore };
        AdminUsersSql.AssertNoSecret(audit.Raw, secrets);
        f.AssertLogsHaveNoSecret(secrets);
        Assert.Equal(new AdminUserPasswordResetView(createdAt, result.ExpiresAt, PasswordResetRules.Pending),
            (await f.Users.GetAsync(user.Id, null)).PasswordReset);
    }

    [AdminUsersDatabaseFact]
    public async Task RequestIsRefusedForInactiveAccountsAndWithinSixtySeconds()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var disabled = await f.CreateUserAsync(status: "disabled");
        var pending = await f.CreateUserAsync(status: "pending");
        await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => f.Resets.RequestAsync(disabled.Id, null, actor));
        await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => f.Resets.RequestAsync(pending.Id, null, actor));
        Assert.Equal((0L, 0L), (await f.ResetCountAsync(disabled.Id), await f.ResetCountAsync(pending.Id)));
        Assert.Empty(f.Mail.Sent);

        var user = await f.CreateUserAsync();
        await f.Resets.RequestAsync(user.Id, null, actor);
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.RateLimitedCode, 429, () => f.Resets.RequestAsync(user.Id, null, actor));
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.RateLimitedCode, 429, () => f.Resets.RequestAsync(user.Id, null, actor));
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Resets.RequestAsync(user.Id, null, actor);
        Assert.Equal(2, f.Mail.Sent.Count);
        Assert.Equal(2, (await f.AuditsAsync(user.Id)).Count);
        Assert.Equal(2, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public async Task ANewerLinkVoidsTheOlderOne()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        await f.Resets.RequestAsync(user.Id, null, actor);
        var older = f.Mail.Sent[^1];
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        var newer = await f.Resets.RequestAsync(user.Id, null, actor);

        Assert.NotNull((await f.ResetRowAsync(older.Token)).VoidedAt);
        Assert.Null((await f.ResetRowAsync(f.Mail.Sent[^1].Token)).VoidedAt);
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(older.Token, NewPassword)));
        Assert.Equal((newer.ExpiresAt, PasswordResetRules.Pending),
            ((await f.Users.GetAsync(user.Id, null)).PasswordReset!.ExpiresAt, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status));
        await f.Resets.ConfirmAsync(new(f.Mail.Sent[^1].Token, NewPassword));
    }

    [AdminUsersDatabaseFact]
    public async Task FailedOrUnconfiguredSendsLeaveNoUsableLinkKeepTheOldOneAndAllowAnImmediateRetry()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        await f.Resets.RequestAsync(user.Id, null, actor);
        var original = f.Mail.Sent[^1];
        f.Clock.Advance(TimeSpan.FromSeconds(61));

        // 1. SMTP failure: the new row is voided, the error code is kept.
        f.Mail.OnSend = _ =>
        {
            f.Mail.OnSend = null;
            throw new CollectorStoreException("EMAIL_SEND_FAILED", "重置密码邮件发送失败，请稍后重试。", 503);
        };
        await AdminUsersSql.AssertCodeAsync("EMAIL_SEND_FAILED", 503, () => f.Resets.RequestAsync(user.Id, "重试前", actor));
        var failed = f.Mail.Sent[^1];
        Assert.NotEqual(original.Token, failed.Token);
        var failedRow = await f.ResetRowAsync(failed.Token);
        Assert.Null(failedRow.DeliveredAt);
        Assert.NotNull(failedRow.VoidedAt);

        // 2. Mail service not configured (the real sender with blank credentials).
        var unconfigured = f.CreateResetStore(new RegistrationEmailSender(Options.Create(new RegistrationEmailOptions())), AdminUsersSql.SiteUrl);
        await AdminUsersSql.AssertCodeAsync("EMAIL_NOT_CONFIGURED", 503, () => unconfigured.RequestAsync(user.Id, null, actor));
        // The SMTP failure row and this one: both undelivered and voided.
        Assert.Equal(2L, await f.ResetCountAsync(user.Id, "delivered_at IS NULL AND voided_at IS NOT NULL"));

        // 3. Missing or invalid site address: refused before any row or mail.
        var rowsBefore = await f.ResetCountAsync(user.Id);
        var mailsBefore = f.Mail.Sent.Count;
        foreach (var siteUrl in new[] { null, "", "https://example.test?env=test", "/reset" })
            await AdminUsersSql.AssertCodeAsync(PasswordResetRules.NotConfiguredCode, 503,
                () => f.CreateResetStore(f.Mail, siteUrl).RequestAsync(user.Id, null, actor));
        Assert.Equal((rowsBefore, mailsBefore), (await f.ResetCountAsync(user.Id), f.Mail.Sent.Count));

        // No audit for any failure, nothing new is usable, the earlier link still is.
        Assert.Single(await f.AuditsAsync(user.Id));
        Assert.Equal(1L, await f.ResetCountAsync(user.Id, "delivered_at IS NOT NULL AND consumed_at IS NULL AND voided_at IS NULL"));
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(failed.Token, NewPassword)));
        Assert.Equal(PasswordResetRules.Pending, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);
        await f.Resets.ConfirmAsync(new(original.Token, NewPassword));

        // The failed attempts do not count towards the 60 s interval: an immediate retry goes through.
        var retried = await f.Resets.RequestAsync(user.Id, "重试", actor);
        Assert.Equal(UserAccountSql.Db(f.Clock.GetUtcNow()) + PasswordResetRules.LinkLifetime, retried.ExpiresAt);
        Assert.Equal(2, (await f.AuditsAsync(user.Id)).Count);
        f.AssertLogsHaveNoSecret([original.Token, failed.Token, failed.Link, IdentityStore.TokenHash(failed.Token), user.Email]);
    }

    [AdminUsersDatabaseFact]
    public async Task DisablingTheAccountWhileTheMailIsSentAnswersUserNotActive()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var other = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        f.Mail.OnSend = async _ =>
        {
            f.Mail.OnSend = null;
            await f.Users.SetStatusAsync(user.Id, new("disabled", "发送期间封停"), other);
        };

        await AdminUsersSql.AssertCodeAsync("USER_NOT_ACTIVE", 409, () => f.Resets.RequestAsync(user.Id, null, actor));

        var sent = Assert.Single(f.Mail.Sent);
        var row = await f.ResetRowAsync(sent.Token);
        Assert.Null(row.DeliveredAt);
        Assert.NotNull(row.VoidedAt);
        Assert.Equal([AdminAuditActions.UserDisable], (await f.AuditsAsync(user.Id)).Select(audit => audit.Action));
        Assert.Equal(0, await f.AuditCountByActorAsync(actor.UserId));
        Assert.Null((await f.Users.GetAsync(user.Id, null)).PasswordReset);
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(sent.Token, NewPassword)));
    }

    [AdminUsersDatabaseFact]
    public async Task AnOlderLinkUsedWhileTheMailIsSentAnswersSupersededAndAllowsAnImmediateResend()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync(password: "Original-passw0rd");
        await f.Resets.RequestAsync(user.Id, null, actor);
        var older = f.Mail.Sent[^1];
        f.Clock.Advance(TimeSpan.FromSeconds(61));

        // The user completes the older link while the new mail is on its way.
        f.Mail.OnSend = async _ =>
        {
            f.Mail.OnSend = null;
            await f.Resets.ConfirmAsync(new(older.Token, NewPassword));
        };
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.SupersededCode, 409, () => f.Resets.RequestAsync(user.Id, null, actor));
        var superseded = f.Mail.Sent[^1];
        var row = await f.ResetRowAsync(superseded.Token);
        Assert.Null(row.DeliveredAt);
        Assert.NotNull(row.VoidedAt);
        Assert.NotNull((await f.ResetRowAsync(older.Token)).ConsumedAt);
        Assert.Single(await f.AuditsAsync(user.Id));
        Assert.Equal(PasswordResetRules.Used, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, NewPassword), new()));

        // Voided rows do not count towards the interval: resending right away is not rate limited.
        await f.Resets.RequestAsync(user.Id, null, actor);
        var resent = f.Mail.Sent[^1];
        Assert.Equal(2, (await f.AuditsAsync(user.Id)).Count);

        // Disabled and re-enabled while sending: the account is active again, but the new link was voided in between.
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        var other = f.ActorFor(Guid.NewGuid());
        f.Mail.OnSend = async _ =>
        {
            f.Mail.OnSend = null;
            await f.Users.SetStatusAsync(user.Id, new("disabled", "临时封停"), other);
            await f.Users.SetStatusAsync(user.Id, new("active", "解封"), other);
        };
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.SupersededCode, 409, () => f.Resets.RequestAsync(user.Id, null, actor));
        Assert.NotNull((await f.ResetRowAsync(resent.Token)).VoidedAt); // disabling voided the earlier link too
        await f.Resets.RequestAsync(user.Id, null, actor);
        await f.Resets.ConfirmAsync(new(f.Mail.Sent[^1].Token, NewPassword + "2"));
        Assert.Equal(3, await f.AuditCountByActorAsync(actor.UserId));
    }

    [AdminUsersDatabaseFact]
    public async Task TwoAdministratorsTriggeringConcurrentlyLetExactlyOneThrough()
    {
        var f = new AdminUsersSql();
        for (var round = 1; round <= 10; round++)
        {
            var user = await f.CreateUserAsync(tenant: false);
            var first = f.ActorFor(Guid.NewGuid());
            var second = f.ActorFor(Guid.NewGuid());
            var mailsBefore = f.Mail.Sent.Count;

            Func<Task<object>> one = async () => await f.Resets.RequestAsync(user.Id, null, first);
            Func<Task<object>> two = async () => await f.Resets.RequestAsync(user.Id, null, second);
            // Odd rounds make both requests wait on the user row first, so their registration transactions really overlap.
            var results = round % 2 == 1
                ? await f.RaceBehindUserLocksAsync([user.Id], one, two)
                : await AdminUsersSql.RaceAsync(one, two);

            Assert.True(results.Count(result => result is AdminUserPasswordResetResult) == 1, $"第 {round} 轮：{string.Join(" | ", results)}");
            var failure = Assert.IsType<CollectorStoreException>(Assert.Single(results, result => result is Exception));
            Assert.Equal((PasswordResetRules.RateLimitedCode, 429), (failure.Code, failure.StatusCode));
            Assert.Equal(1L, await f.ResetCountAsync(user.Id, "voided_at IS NULL"));
            Assert.Equal(1L, await f.ResetCountAsync(user.Id));
            Assert.Equal(mailsBefore + 1, f.Mail.Sent.Count);
            Assert.Single(await f.AuditsAsync(user.Id));
        }
    }

    [AdminUsersDatabaseFact]
    public async Task ConfirmChangesThePasswordRevokesSessionsClearsTheLockAndConsumesTheLink()
    {
        var f = new AdminUsersSql();
        const string oldPassword = "Original-passw0rd";
        var user = await f.CreateUserAsync(password: oldPassword);
        var sessions = new[] { await f.AddSessionAsync(user.Id), await f.AddSessionAsync(user.Id) };
        var bystander = await f.CreateUserAsync();
        var bystanderSession = await f.AddSessionAsync(bystander.Id);
        await f.SetThrottleAsync(user.Email, 31, f.Clock.GetUtcNow().AddMinutes(5));
        var hashBefore = await f.PasswordHashAsync(user.Id);
        await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        var mail = f.Mail.Sent[^1];
        foreach (var session in sessions) Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));
        var auditsBefore = (await f.AuditsAsync(user.Id)).Count;

        await f.Resets.ConfirmAsync(new(mail.Token, NewPassword));

        var hashAfter = await f.PasswordHashAsync(user.Id);
        Assert.NotEqual(hashBefore, hashAfter);
        Assert.DoesNotContain(NewPassword, hashAfter, StringComparison.Ordinal);
        foreach (var session in sessions) Assert.Null(await f.Identity.ValidateSessionAsync(session.Token));
        Assert.NotNull(await f.Identity.ValidateSessionAsync(bystanderSession.Token));
        Assert.Equal((0, (DateTime?)null), await f.ThrottleAsync(user.Email));
        Assert.True((await f.Throttle.CheckAsync(LoginThrottleRules.AccountSubjectHash(user.Email), f.Clock.GetUtcNow())).IsAllowed);
        Assert.Null(await f.Identity.LoginAsync(new(user.Email, oldPassword), new()));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, NewPassword), new()));
        Assert.NotNull((await f.ResetRowAsync(mail.Token)).ConsumedAt);
        Assert.Equal(PasswordResetRules.Used, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);
        // The token works once; the user's own reset is not a back-office action and writes no audit.
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(mail.Token, NewPassword + "!")));
        Assert.Equal(auditsBefore, (await f.AuditsAsync(user.Id)).Count);
        Assert.Equal("active", await f.StatusAsync(user.Id));
        f.AssertLogsHaveNoSecret([mail.Token, IdentityStore.TokenHash(mail.Token), mail.Link, NewPassword, hashAfter, user.Email]);
    }

    [AdminUsersDatabaseFact]
    public async Task ConfirmRejectsEveryUnusableTokenWithTheSameCodeAndMessage()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        var errors = new List<CollectorStoreException>();
        async Task Rejected(string? token)
            => errors.Add(await Assert.ThrowsAsync<CollectorStoreException>(() => f.Resets.ConfirmAsync(new(token, NewPassword))));

        // Unknown, empty and over-long tokens.
        await Rejected(IdentityStore.CreateToken());
        await Rejected("");
        await Rejected(new string('t', 129));

        // Expired.
        await f.Resets.RequestAsync(user.Id, null, actor);
        var expired = f.Mail.Sent[^1];
        f.Clock.Advance(TimeSpan.FromMinutes(31));
        await Rejected(expired.Token);
        Assert.Equal(PasswordResetRules.Expired, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);

        // Voided by a newer link.
        await f.Resets.RequestAsync(user.Id, null, actor);
        var voided = f.Mail.Sent[^1];
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        await f.Resets.RequestAsync(user.Id, null, actor);
        var current = f.Mail.Sent[^1];
        await Rejected(voided.Token);

        // The account is no longer active (status changed directly, so the link itself stays untouched).
        await f.ExecAsync("UPDATE auth_users SET status = 'disabled' WHERE id = UUID_TO_BIN(@u);", ("@u", user.Id.ToString()));
        await Rejected(current.Token);
        var untouched = await f.ResetRowAsync(current.Token);
        Assert.Equal(((DateTime?)null, (DateTime?)null), (untouched.ConsumedAt, untouched.VoidedAt));
        await f.ExecAsync("UPDATE auth_users SET status = 'active' WHERE id = UUID_TO_BIN(@u);", ("@u", user.Id.ToString()));
        await f.Resets.ConfirmAsync(new(current.Token, NewPassword)); // the status was the only reason

        // Used.
        await Rejected(current.Token);

        // Voided because the account was disabled through the store.
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        await f.Resets.RequestAsync(user.Id, null, actor);
        var beforeDisable = f.Mail.Sent[^1];
        await f.Users.SetStatusAsync(user.Id, new("disabled", "封停"), actor);
        await Rejected(beforeDisable.Token);
        Assert.Equal(PasswordResetRules.Voided, (await f.Users.GetAsync(user.Id, null)).PasswordReset!.Status);

        Assert.Equal(8, errors.Count);
        Assert.All(errors, error => Assert.Equal((PasswordResetRules.TokenInvalidCode, 400, errors[0].Message),
            (error.Code, error.StatusCode, error.Message)));
    }

    [AdminUsersDatabaseFact]
    public async Task AnInvalidNewPasswordKeepsTheTokenUsable()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: "Original-passw0rd");
        await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        var mail = f.Mail.Sent[^1];
        var hashBefore = await f.PasswordHashAsync(user.Id);
        foreach (var password in new[] { null, "", "1234567", new string('p', 129) })
            await AdminUsersSql.AssertCodeAsync("INVALID_PASSWORD", 400, () => f.Resets.ConfirmAsync(new(mail.Token, password)));
        Assert.Equal(hashBefore, await f.PasswordHashAsync(user.Id));
        var row = await f.ResetRowAsync(mail.Token);
        Assert.Equal(((DateTime?)null, (DateTime?)null), (row.ConsumedAt, row.VoidedAt));
        // Boundary lengths are accepted.
        await f.Resets.ConfirmAsync(new(mail.Token, new string('p', 128)));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, new string('p', 128)), new()));
    }

    [AdminUsersDatabaseFact]
    public async Task MigrationReplaysWithoutChangesAndTheRollbackScriptRemovesOnlyItsTable()
    {
        var f = new AdminUsersSql();
        var original = await f.ShowCreateTableAsync("auth_password_resets");
        const string helper = """
            SELECT COUNT(*) FROM information_schema.routines
            WHERE routine_schema = DATABASE() AND routine_name = 'jogeoai_073_auth_password_resets';
            """;

        // Replaying 073 (the whole file, helper procedure included) on a migrated database changes nothing.
        await f.RunMigrationScriptAsync("073_auth_password_resets.sql");
        Assert.Equal(original, await f.ShowCreateTableAsync("auth_password_resets"));
        Assert.Equal(0L, await f.ScalarAsync(helper));
        try
        {
            await f.RunMigrationScriptAsync("rollback/073_auth_password_resets_rollback.sql");
            Assert.False(await f.TableExistsAsync("auth_password_resets"));
            Assert.True(await f.TableExistsAsync("auth_users"));
            await f.RunMigrationScriptAsync("rollback/073_auth_password_resets_rollback.sql"); // the rollback replays too
        }
        finally
        {
            await f.RunMigrationScriptAsync("073_auth_password_resets.sql");
        }
        Assert.Equal(original, await f.ShowCreateTableAsync("auth_password_resets"));
        Assert.Equal(0L, await f.ScalarAsync(helper));
        // The re-created table is usable at once.
        var user = await f.CreateUserAsync();
        await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        await f.Resets.ConfirmAsync(new(f.Mail.Sent[^1].Token, NewPassword));
    }

    [AdminUsersDatabaseFact]
    public async Task MissingResetTableKeepsDisableWorkingEmptiesTheDetailAndAnswers503()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        var session = await f.AddSessionAsync(user.Id);
        var token = await f.AddMcpTokenAsync(user.Id, user.TenantId!.Value);
        var pending = await f.CreateUserAsync(status: "pending");
        var original = await f.ShowCreateTableAsync("auth_password_resets");

        await f.ExecAsync("DROP TABLE auth_password_resets;");
        try
        {
            Assert.Null((await f.Users.GetAsync(user.Id, null)).PasswordReset);

            var disabled = await f.Users.SetStatusAsync(user.Id, new("disabled", "073 未迁移"), actor);
            Assert.Equal(new AdminUserStatusResult(user.Id, "disabled", true, 1, 1), disabled);
            Assert.Null(await f.Identity.ValidateSessionAsync(session.Token));
            Assert.Null(await f.Mcp.FindActiveByHashAsync(McpTokenCodec.Hash(token)));
            var audit = Assert.Single(await f.AuditsAsync(user.Id));
            Assert.Equal((AdminAuditActions.UserDisable, 1, 1), (audit.Action, audit.After!.Value.GetProperty("revokedSessionCount").GetInt32(),
                audit.After!.Value.GetProperty("revokedMcpTokenCount").GetInt32()));
            Assert.True((await f.Users.SetStatusAsync(user.Id, new("active", "恢复"), actor)).Changed);
            Assert.Null((await f.Users.GetAsync(user.Id, null)).PasswordReset);
            Assert.Single((await f.Users.ListAsync(new(Q: user.Email))).Items);

            foreach (var target in new[] { user.Id, pending.Id })
                await AdminUsersSql.AssertCodeAsync(PasswordResetRules.SchemaNotMigratedCode, 503, () => f.Resets.RequestAsync(target, null, actor));
            await AdminUsersSql.AssertCodeAsync(PasswordResetRules.SchemaNotMigratedCode, 503,
                () => f.Resets.ConfirmAsync(new(IdentityStore.CreateToken(), NewPassword)));
            Assert.Empty(f.Mail.Sent);
            Assert.Equal(2, await f.AuditCountByActorAsync(actor.UserId));
        }
        finally
        {
            await f.ExecAsync(AdminUsersSql.MigrationCreateTable("073_auth_password_resets.sql", "auth_password_resets"));
        }
        Assert.Equal(original, await f.ShowCreateTableAsync("auth_password_resets"));
        await f.Resets.RequestAsync(user.Id, null, actor);
    }

    [AdminUsersDatabaseFact]
    public async Task MissingThrottleTableAnswers503AndKeepsTheTokenUsable()
    {
        var f = new AdminUsersSql();
        var user = await f.CreateUserAsync(password: "Original-passw0rd");
        var session = await f.AddSessionAsync(user.Id);
        await f.Resets.RequestAsync(user.Id, null, f.ActorFor(Guid.NewGuid()));
        var mail = f.Mail.Sent[^1];
        var hashBefore = await f.PasswordHashAsync(user.Id);
        var original = await f.ShowCreateTableAsync("auth_login_throttle");

        await f.ExecAsync("DROP TABLE auth_login_throttle;");
        try
        {
            await AdminUsersSql.AssertCodeAsync(LoginThrottleRules.SchemaNotMigratedCode, 503, () => f.Resets.ConfirmAsync(new(mail.Token, NewPassword)));
            // The whole transaction was rolled back.
            Assert.Equal(hashBefore, await f.PasswordHashAsync(user.Id));
            Assert.NotNull(await f.Identity.ValidateSessionAsync(session.Token));
            var row = await f.ResetRowAsync(mail.Token);
            Assert.Equal(((DateTime?)null, (DateTime?)null), (row.ConsumedAt, row.VoidedAt));
            // The other readers of the throttle table answer 503 as well.
            await AdminUsersSql.AssertCodeAsync(LoginThrottleRules.SchemaNotMigratedCode, 503,
                () => f.Users.UnlockLoginAsync(user.Id, null, f.ActorFor(Guid.NewGuid())));
            await AdminUsersSql.AssertCodeAsync(LoginThrottleRules.SchemaNotMigratedCode, 503, () => f.Users.GetAsync(user.Id, null));
            await AdminUsersSql.AssertCodeAsync(LoginThrottleRules.SchemaNotMigratedCode, 503, () => f.Users.ListAsync(new(Q: user.Email)));
        }
        finally
        {
            await f.ExecAsync(AdminUsersSql.MigrationCreateTable("045_auth_login_throttle.sql", "auth_login_throttle"));
        }
        Assert.Equal(original, await f.ShowCreateTableAsync("auth_login_throttle"));

        await f.Resets.ConfirmAsync(new(mail.Token, NewPassword));
        Assert.NotNull(await f.Identity.LoginAsync(new(user.Email, NewPassword), new()));
    }

    [AdminUsersDatabaseFact]
    public async Task AFailedVoidAfterAFailedSendLogsOnlyTheErrorTypeAndKeepsTheOriginalError()
    {
        var f = new AdminUsersSql();
        var actor = f.ActorFor(Guid.NewGuid());
        var user = await f.CreateUserAsync();
        var hidden = $"auth_password_resets_hidden_{Guid.NewGuid():N}"[..48];
        f.Mail.OnSend = async _ =>
        {
            f.Mail.OnSend = null;
            await f.ExecAsync($"RENAME TABLE auth_password_resets TO {hidden};");
            throw new CollectorStoreException("EMAIL_SEND_FAILED", "重置密码邮件发送失败，请稍后重试。", 503);
        };
        try
        {
            await AdminUsersSql.AssertCodeAsync("EMAIL_SEND_FAILED", 503, () => f.Resets.RequestAsync(user.Id, null, actor));
        }
        finally
        {
            if (await f.TableExistsAsync(hidden)) await f.ExecAsync($"RENAME TABLE {hidden} TO auth_password_resets;");
        }
        Assert.True(await f.TableExistsAsync("auth_password_resets"));

        var mail = Assert.Single(f.Mail.Sent);
        var warning = Assert.Single(f.ResetLog.Entries);
        Assert.Equal((LogLevel.Warning, 4204, "PasswordResetVoidFailed"), (warning.Level, warning.EventId.Id, warning.EventId.Name));
        Assert.Contains("MySqlException", warning.Text, StringComparison.Ordinal);
        AdminUsersSql.AssertNoSecret(warning.Text, [mail.Token, IdentityStore.TokenHash(mail.Token), mail.Link, user.Email, user.Id.ToString()]);

        // The row was neither delivered nor voided: unusable, and it holds the next trigger back until 60 s have passed.
        var row = await f.ResetRowAsync(mail.Token);
        Assert.Equal(((DateTime?)null, (DateTime?)null), (row.DeliveredAt, row.VoidedAt));
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.TokenInvalidCode, 400, () => f.Resets.ConfirmAsync(new(mail.Token, NewPassword)));
        await AdminUsersSql.AssertCodeAsync(PasswordResetRules.RateLimitedCode, 429, () => f.Resets.RequestAsync(user.Id, null, actor));
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        await f.Resets.RequestAsync(user.Id, null, actor);
        Assert.Single(await f.AuditsAsync(user.Id));
    }
}
