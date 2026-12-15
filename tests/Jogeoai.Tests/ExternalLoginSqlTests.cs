using System.Collections.Concurrent;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 谷歌登录（迁移 085）在隔离库 <c>jogeoai_admin_users_test</c> 上的端到端行为（design §3 / §4 / §6 / §8）：
/// 新用户注册与邮箱注册的数据一致（团队、注册积分、体验版订阅、引导）且占位密码不能登录；邀请码按「新 IP」规则发奖；自动关联与它的拒绝分支；
/// 未验证邮箱拒绝且不留数据；绑定 / 解绑与唯一性；流程只能用一次、浏览器绑定与过期；同一谷歌账号并发新建只建一个账号（25 轮）；
/// 后台配置的回落、保存、清除、审计与缓存；自助重置替换占位密码；后台用户的登录方式；085 回滚后密码登录、注册与 /auth/me 不受影响，再执行恢复。
/// 需要 <c>JOGEOAI_ADMIN_USERS_TEST_CONNECTION</c>（库名必须是 jogeoai_admin_users_test，已执行 001–085）；未配置时跳过。
/// </summary>
[Collection(AdminUsersSqlCollection.Name)]
public sealed class ExternalLoginSqlTests
{
    private const string Password = "Original-passw0rd";
    private const string RedirectUri = "https://app.example.com/api/v1/auth/google/callback";

    [AdminUsersDatabaseFact]
    public async Task ANewGoogleUserGetsTheSameAccountAsAnEmailRegistrationAndCannotUsePasswordLogin()
    {
        var g = new GoogleSql();
        var email = $"g-{Guid.NewGuid():N}@gmail.com";
        var subject = Sub();
        var result = await g.CompleteLoginAsync(Claims(subject, email, name: "谷歌 用户"));

        Assert.Equal(ExternalLoginAction.CreateAndSignIn, result.Action);
        var userId = result.UserId!.Value;
        var session = result.Session!;
        Assert.False(session.User.HasPassword);
        Assert.Equal((true, "g***@gmail.com"), (session.User.Google!.Linked, session.User.Google.Email));
        Assert.Equal("谷歌 用户", session.User.DisplayName);
        var context = await g.Sql.Identity.ValidateSessionAsync(session.SessionToken!);
        Assert.NotNull(context);
        Assert.False(context.User.HasPassword);
        Assert.Equal(ExternalLoginRules.PlaceholderPasswordHash, await g.Sql.PasswordHashAsync(userId));
        Assert.Equal(1L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE id = UUID_TO_BIN(@u) AND email_verified_at IS NOT NULL;",
            ("@u", userId.ToString())));
        Assert.Equal(1L, await g.Sql.ScalarAsync("""
            SELECT COUNT(*) FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@u) AND provider = 'google' AND last_login_at IS NOT NULL;
            """, ("@u", userId.ToString())));

        // Same rows as an email registration.
        var registered = await g.RegisterByEmailAsync();
        Assert.Equal(await g.AccountShapeAsync(registered), await g.AccountShapeAsync(userId));
        Assert.True(registered != userId);

        // Password login fails exactly like a wrong password, and a password change is refused as a wrong current password.
        Assert.Null(await g.Sql.Identity.LoginAsync(new(email, "any-passw0rd"), new()));
        Assert.Null(await g.Sql.Identity.LoginAsync(new(email, ExternalLoginRules.PlaceholderPasswordHash), new()));
        await AdminUsersSql.AssertCodeAsync(PasswordChangeRules.InvalidCurrentPasswordCode, 400,
            () => g.Sql.Passwords.ChangeAsync(userId, context.SessionId, new(ExternalLoginRules.PlaceholderPasswordHash, "Brand-new-passw0rd")));

        // Signing in again lands on the same account; no new user or tenant.
        var again = await g.CompleteLoginAsync(Claims(subject, email));
        Assert.Equal((ExternalLoginAction.SignIn, (Guid?)userId), (again.Action, again.UserId));
        Assert.Equal(1L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE email = @e;", ("@e", email)));
        Assert.Empty(g.Mail.Sent);
        g.AssertLogsHaveNoSecret(email, subject, session.SessionToken!);
    }

    [AdminUsersDatabaseFact]
    public async Task AnInviteCodeIsRewardedOnlyForANewIp()
    {
        var g = new GoogleSql();
        var referrer = await g.Sql.CreateUserAsync(password: Password);
        var code = await g.CreateReferralCodeAsync(referrer.TenantId!.Value);
        var credits = await g.AvailableCreditsAsync(referrer.TenantId.Value);
        var reward = Convert.ToDecimal(await g.Sql.ScalarAsync("SELECT referral_credits FROM subscription_plans WHERE code = 'free_trial';"),
            CultureInfo.InvariantCulture);

        var freshIp = $"2001:db8::{Random.Shared.Next(1, 0xffff):x}:{Random.Shared.Next(1, 0xffff):x}";
        var first = await g.CompleteLoginAsync(Claims(Sub(), $"inv-{Guid.NewGuid():N}@gmail.com"), inviteCode: code, ip: freshIp);
        Assert.Equal(ExternalLoginAction.CreateAndSignIn, first.Action);
        Assert.Equal("rewarded", await g.ReferralStatusAsync(first.UserId!.Value));
        Assert.Equal(credits + reward, await g.AvailableCreditsAsync(referrer.TenantId.Value));

        // The same IP now has a session: the next invitee from it is recorded but not rewarded.
        var second = await g.CompleteLoginAsync(Claims(Sub(), $"inv-{Guid.NewGuid():N}@gmail.com"), inviteCode: code, ip: freshIp);
        Assert.Equal("not_rewarded", await g.ReferralStatusAsync(second.UserId!.Value));
        Assert.Equal(credits + reward, await g.AvailableCreditsAsync(referrer.TenantId.Value));

        // An invalid code is ignored and the registration still succeeds.
        var third = await g.CompleteLoginAsync(Claims(Sub(), $"inv-{Guid.NewGuid():N}@gmail.com"), inviteCode: "NOPE00");
        Assert.Equal(ExternalLoginAction.CreateAndSignIn, third.Action);
        Assert.Null(await g.ReferralStatusAsync(third.UserId!.Value));
    }

    [AdminUsersDatabaseFact]
    public async Task AVerifiedEmailOfARegularUserIsLinkedAndBothLoginsKeepWorking()
    {
        var g = new GoogleSql();
        var user = await g.Sql.CreateUserAsync(password: Password);
        await g.Sql.ExecAsync("UPDATE auth_users SET email_verified_at = NULL WHERE id = UUID_TO_BIN(@u);", ("@u", user.Id.ToString()));
        var subject = Sub();

        var result = await g.CompleteLoginAsync(Claims(subject, user.Email.ToUpperInvariant()));

        Assert.Equal((ExternalLoginAction.LinkAndSignIn, (Guid?)user.Id), (result.Action, result.UserId));
        Assert.True(result.Session!.User.HasPassword);
        Assert.True(result.Session.User.Google!.Linked);
        Assert.Equal(1L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE id = UUID_TO_BIN(@u) AND email_verified_at IS NOT NULL;",
            ("@u", user.Id.ToString())));
        Assert.Equal(1L, await g.LinkCountAsync(user.Id));
        Assert.Equal(("linked", user.Email), Assert.Single(g.Mail.Sent));
        Assert.Contains(g.Log.Entries, entry => entry.EventId.Id == 4211);
        Assert.NotNull(await g.Sql.Identity.LoginAsync(new(user.Email, Password), new()));
        var login = await g.Sql.Identity.LoginAsync(new(user.Email, Password), new());
        Assert.True(login!.User.Google!.Linked);
        Assert.Equal(new GoogleLinkView(true, ExternalLoginRules.MaskEmail(user.Email)), await g.Store.GetLinkAsync(user.Id));

        // Signing in with Google again does not link twice or mail again.
        var again = await g.CompleteLoginAsync(Claims(subject, user.Email));
        Assert.Equal((ExternalLoginAction.SignIn, (Guid?)user.Id), (again.Action, again.UserId));
        Assert.Single(g.Mail.Sent);

        // A different Google account with the same verified email cannot take over the link.
        var other = await g.CompleteLoginAsync(Claims(Sub(), user.Email));
        Assert.Equal((ExternalLoginAction.Reject, ExternalLoginCodes.AlreadyLinked), (other.Action, other.ErrorCode));
        g.AssertLogsHaveNoSecret(user.Email, subject);
    }

    [AdminUsersDatabaseFact]
    public async Task AdministratorsInactiveAccountsAndUnverifiedEmailsAreNotLinkedAndLeaveNoData()
    {
        var g = new GoogleSql();
        var admin = await g.Sql.CreateUserAsync(password: Password, admin: true);
        var disabled = await g.Sql.CreateUserAsync(password: Password, status: "disabled");
        var pending = await g.Sql.CreateUserAsync(password: Password, status: "pending");
        var sessionsBefore = await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_sessions;");

        Assert.Equal(ExternalLoginCodes.AdminLinkRequired, (await g.CompleteLoginAsync(Claims(Sub(), admin.Email))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.AccountUnavailable, (await g.CompleteLoginAsync(Claims(Sub(), disabled.Email))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.AccountUnavailable, (await g.CompleteLoginAsync(Claims(Sub(), pending.Email))).ErrorCode);
        foreach (var user in new[] { admin, disabled, pending }) Assert.Equal(0L, await g.LinkCountAsync(user.Id));

        // Unverified or missing email: no user, no tenant, no link.
        var email = $"unverified-{Guid.NewGuid():N}@gmail.com";
        var unverifiedSub = Sub();
        Assert.Equal(ExternalLoginCodes.EmailUnverified, (await g.CompleteLoginAsync(Claims(unverifiedSub, email, verified: false))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.EmailUnverified, (await g.CompleteLoginAsync(Claims(unverifiedSub, null))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.EmailUnverified, (await g.CompleteLoginAsync(Claims(Sub(), "not-an-email"))).ErrorCode);
        Assert.Equal(0L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE email = @e;", ("@e", email)));
        Assert.Equal(0L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_external_identities WHERE subject = @s;", ("@s", unverifiedSub)));
        Assert.Equal(sessionsBefore, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_sessions;"));

        // A linked account that is later disabled cannot sign in with Google either.
        var linked = await g.Sql.CreateUserAsync(password: Password);
        var subject = Sub();
        Assert.Equal(ExternalLoginAction.LinkAndSignIn, (await g.CompleteLoginAsync(Claims(subject, linked.Email))).Action);
        await g.Sql.ExecAsync("UPDATE auth_users SET status = 'disabled' WHERE id = UUID_TO_BIN(@u);", ("@u", linked.Id.ToString()));
        Assert.Equal(ExternalLoginCodes.AccountUnavailable, (await g.CompleteLoginAsync(Claims(subject, linked.Email))).ErrorCode);
        // Only the one link above was mailed; none of the rejected attempts sent anything.
        Assert.Equal([("linked", linked.Email)], g.Mail.Sent);
    }

    [AdminUsersDatabaseFact]
    public async Task LinkAndUnlinkFromTheAccountSettings()
    {
        var g = new GoogleSql();
        var user = await g.Sql.CreateUserAsync(password: Password);
        var other = await g.Sql.CreateUserAsync(password: Password);
        var subject = Sub();

        // The Google email may differ from the login email and need not be verified.
        var linked = await g.CompleteLinkAsync(user.Id, user.Id, Claims(subject, "Someone.Else@gmail.com", verified: false));
        Assert.Equal((ExternalLoginAction.Link, (Guid?)user.Id, (AuthSessionView?)null), (linked.Action, linked.UserId, linked.Session));
        Assert.Equal(new GoogleLinkView(true, "s***@gmail.com"), await g.Store.GetLinkAsync(user.Id));
        Assert.Equal(("linked", user.Email), Assert.Single(g.Mail.Sent));
        Assert.Equal(1L, await g.Sql.ScalarAsync("""
            SELECT COUNT(*) FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@u) AND last_login_at IS NULL;
            """, ("@u", user.Id.ToString())));

        // Already linked: the start is refused, and a second link of another account to the same user too.
        await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.AlreadyLinked, 409, () => g.StartAsync(ExternalLoginIntent.Link, user.Id));
        Assert.Equal(ExternalLoginCodes.AlreadyLinkedOther, (await g.CompleteLinkAsync(other.Id, other.Id, Claims(subject, other.Email))).ErrorCode);
        Assert.Equal(0L, await g.LinkCountAsync(other.Id));
        // The callback session must be the user who started the link.
        Assert.Equal(ExternalLoginCodes.Expired, (await g.CompleteLinkAsync(other.Id, user.Id, Claims(Sub(), other.Email))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.Expired, (await g.CompleteLinkAsync(other.Id, null, Claims(Sub(), other.Email))).ErrorCode);
        Assert.Equal(0L, await g.LinkCountAsync(other.Id));

        // The linked Google account signs the user in.
        Assert.Equal((ExternalLoginAction.SignIn, (Guid?)user.Id), Pair(await g.CompleteLoginAsync(Claims(subject, "someone.else@gmail.com"))));

        await g.Store.UnlinkAsync(user.Id);
        Assert.Equal(GoogleLinkView.NotLinked, await g.Store.GetLinkAsync(user.Id));
        Assert.Equal(("unlinked", user.Email), g.Mail.Sent[^1]);
        Assert.Contains(g.Log.Entries, entry => entry.EventId.Id == 4212);
        await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.NotLinked, 404, () => g.Store.UnlinkAsync(user.Id));
        // After the unlink the same Google account may be linked to the other user.
        Assert.Equal(ExternalLoginAction.Link, (await g.CompleteLinkAsync(other.Id, other.Id, Claims(subject, other.Email))).Action);

        // An account without a password cannot unlink.
        var googleOnly = await g.CompleteLoginAsync(Claims(Sub(), $"only-{Guid.NewGuid():N}@gmail.com"));
        await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.UnlinkRequiresPassword, 409, () => g.Store.UnlinkAsync(googleOnly.UserId!.Value));
        Assert.Equal(1L, await g.LinkCountAsync(googleOnly.UserId!.Value));
    }

    [AdminUsersDatabaseFact]
    public async Task ANotificationFailureDoesNotChangeTheResultAndLogsOnlyTheErrorType()
    {
        var g = new GoogleSql();
        g.Mail.Fail = true;
        var user = await g.Sql.CreateUserAsync(password: Password);
        Assert.Equal(ExternalLoginAction.LinkAndSignIn, (await g.CompleteLoginAsync(Claims(Sub(), user.Email))).Action);
        await g.Store.UnlinkAsync(user.Id);
        Assert.Equal(GoogleLinkView.NotLinked, await g.Store.GetLinkAsync(user.Id));
        var failures = g.Log.Entries.Where(entry => entry.EventId.Id == 4213).ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, entry => Assert.Contains("error=InvalidOperationException", entry.Text, StringComparison.Ordinal));
        g.AssertLogsHaveNoSecret(user.Email);
    }

    [AdminUsersDatabaseFact]
    public async Task AFlowIsUsableOnceOnlyFromItsBrowserAndOnlyForTenMinutes()
    {
        var g = new GoogleSql();
        var start = await g.StartAsync(ExternalLoginIntent.Login, null, returnTo: "/brands", inviteCode: "ABCDEF");
        var stateHash = ExternalLoginRules.Sha256Hex(start.State);
        // Only hashes and the verifier are stored: never the state, the nonce or the browser value.
        var raw = await g.FlowRowTextAsync(stateHash);
        AdminUsersSql.AssertNoSecret(raw, [start.State, start.Nonce, start.BrowserBinding]);

        Assert.Null(await g.Store.ConsumeFlowAsync(start.State, "another-browser"));
        Assert.Null(await g.Store.ConsumeFlowAsync(start.State, null));
        Assert.Null(await g.Store.ConsumeFlowAsync("forged-state", start.BrowserBinding));
        var flow = await g.Store.ConsumeFlowAsync(start.State, start.BrowserBinding);
        Assert.NotNull(flow);
        Assert.Equal((ExternalLoginIntent.Login, "/brands", "ABCDEF", RedirectUri), (flow.Intent, flow.ReturnTo, flow.InviteCode, flow.RedirectUri));
        Assert.Equal(ExternalLoginRules.Sha256Hex(start.Nonce), flow.NonceHash);
        Assert.Equal(start.CodeChallenge, ExternalLoginRules.CodeChallenge(flow.CodeVerifier));
        Assert.DoesNotContain(flow.CodeVerifier, flow.ToString(), StringComparison.Ordinal);
        Assert.Null(await g.Store.ConsumeFlowAsync(start.State, start.BrowserBinding));

        // Ten minutes.
        var late = await g.StartAsync(ExternalLoginIntent.Login, null);
        g.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.Null(await g.Store.ConsumeFlowAsync(late.State, late.BrowserBinding));

        // Concurrent consumption of the same flow: exactly one wins.
        for (var round = 0; round < 10; round++)
        {
            var racing = await g.StartAsync(ExternalLoginIntent.Login, null);
            var results = await AdminUsersSql.RaceAsync(
                async () => (object)(await g.Store.ConsumeFlowAsync(racing.State, racing.BrowserBinding) is not null),
                async () => (object)(await g.Store.ConsumeFlowAsync(racing.State, racing.BrowserBinding) is not null));
            Assert.Equal(1, results.Count(result => result is true));
        }

        // Rows expired for more than a day are removed by the next start.
        g.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(11));
        await g.StartAsync(ExternalLoginIntent.Login, null);
        Assert.Equal(0L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_oauth_flows WHERE state_hash = @h;", ("@h", stateHash)));
    }

    [AdminUsersDatabaseFact]
    public async Task TwoCallbacksForTheSameNewGoogleAccountCreateExactlyOneAccount()
    {
        var g = new GoogleSql();
        for (var round = 0; round < 25; round++)
        {
            var subject = Sub();
            var email = $"race-{Guid.NewGuid():N}@gmail.com";
            var first = await g.ConsumedFlowAsync();
            var second = await g.ConsumedFlowAsync();
            var results = await AdminUsersSql.RaceAsync(
                async () => (object)await g.Store.CompleteAsync(first, Claims(subject, email), null, new SessionMetadata("203.0.113.9", "race")),
                async () => (object)await g.Store.CompleteAsync(second, Claims(subject, email), null, new SessionMetadata("203.0.113.9", "race")));
            var outcomes = results.Select(result => Assert.IsType<ExternalLoginResult>(result)).ToArray();
            var described = $"第 {round + 1} 轮：{string.Join("、", outcomes.Select(outcome => outcome.ToString()))}";
            Assert.True(outcomes.Count(outcome => outcome.Action == ExternalLoginAction.CreateAndSignIn) == 1, described);
            Assert.True(outcomes.Count(outcome => outcome.Action == ExternalLoginAction.SignIn) == 1, described);
            Assert.Equal(outcomes[0].UserId, outcomes[1].UserId);
            Assert.Equal(1L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_users WHERE email = @e;", ("@e", email)));
            Assert.Equal(1L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM auth_external_identities WHERE subject = @s;", ("@s", subject)));
            Assert.Equal(1L, await g.Sql.ScalarAsync("""
                SELECT COUNT(*) FROM tenant_members m JOIN auth_users u ON u.id = m.user_id WHERE u.email = @e;
                """, ("@e", email)));
        }
    }

    [AdminUsersDatabaseFact]
    public async Task SettingsFallBackToTheConfigurationAndSavesAreAuditedWithoutTheSecret()
    {
        var g = new GoogleSql();
        await g.Sql.ExecAsync("DELETE FROM auth_provider_settings;");
        var settings = g.Settings(new GoogleLoginOptions
        {
            Enabled = true, ClientId = "config-id", ClientSecret = "config-secret-1234", RedirectUri = "http://localhost:3000/api/v1/auth/google/callback",
        });
        var actor = g.Sql.ActorFor(Guid.NewGuid());

        // No row: everything from the configuration file.
        var current = await settings.CurrentAsync();
        Assert.True(current.Usable);
        Assert.Equal(("config-id", "config-secret-1234"), (current.ClientId, current.ClientSecret));
        var view = await settings.GetAdminAsync();
        Assert.Null(view.Saved);
        Assert.Equal(("config", "config", "config", "config", true), (view.Effective.EnabledSource, view.Effective.ClientIdSource,
            view.Effective.CredentialSource, view.Effective.RedirectUriSource, view.Effective.Usable));
        Assert.Equal(ExternalLoginRules.CallbackPath, view.ExpectedCallbackPath);

        // Validation errors write nothing.
        await AdminUsersSql.AssertCodeAsync(GoogleLoginRules.InvalidRedirectUriCode, 400,
            () => settings.SaveAsync(new(RedirectUri: "http://app.example.com/api/v1/auth/google/callback"), actor));
        await AdminUsersSql.AssertCodeAsync(GoogleLoginRules.InvalidClientCredentialCode, 400,
            () => settings.SaveAsync(new(ClientId: new string('x', 256)), actor));
        await AdminUsersSql.AssertCodeAsync(GoogleLoginRules.InvalidClientCredentialCode, 400,
            () => settings.SaveAsync(new(ClientSecret: "with space"), actor));
        await AdminUsersSql.AssertCodeAsync("INVALID_REASON", 400, () => settings.SaveAsync(new(Reason: new string('r', 501)), actor));
        Assert.Empty(await g.ProviderAuditsAsync(actor.UserId));

        // Save: admin values override per field; an omitted field keeps the configuration value.
        const string secret = "GOCSPX-admin-secret-abcd";
        view = await settings.SaveAsync(new(true, "admin-id", RedirectUri, secret, "测试域名"), actor);
        Assert.Equal(new GoogleLoginSavedView(true, "admin-id", "****abcd", RedirectUri, view.Saved!.UpdatedAt), view.Saved);
        Assert.Equal(("admin", "admin", "admin", "admin", true), (view.Effective.EnabledSource, view.Effective.ClientIdSource,
            view.Effective.CredentialSource, view.Effective.RedirectUriSource, view.Effective.Usable));
        current = await settings.CurrentAsync();
        Assert.Equal(("admin-id", secret, RedirectUri), (current.ClientId, current.ClientSecret, current.RedirectUri));
        var audit = Assert.Single(await g.ProviderAuditsAsync(actor.UserId));
        Assert.Equal(("auth_provider.google.update", "feature_flag", "auth_provider.google", "测试域名"), (audit.Action, audit.TargetType, audit.TargetId, audit.Reason));
        Assert.Null(audit.Before);
        Assert.Equal(["clientId", "credentialHint", "enabled", "redirectUri"], AdminUsersSql.Keys(audit.After));
        AdminUsersSql.AssertNoSecret(audit.Raw, [secret]);

        // Re-sending the same values changes nothing and writes no audit.
        await settings.SaveAsync(new(true, "admin-id", RedirectUri, secret), actor);
        await settings.SaveAsync(new(), actor);
        Assert.Single(await g.ProviderAuditsAsync(actor.UserId));

        // Null keeps the secret, an empty string clears a field back to the configuration file.
        view = await settings.SaveAsync(new(ClientId: "", ClientSecret: null), actor);
        Assert.Equal(("config", "admin"), (view.Effective.ClientIdSource, view.Effective.CredentialSource));
        view = await settings.SaveAsync(new(ClientSecret: ""), actor);
        Assert.Equal(("config", (string?)null), (view.Effective.CredentialSource, view.Saved!.CredentialHint));
        Assert.Equal("config-secret-1234", (await settings.CurrentAsync()).ClientSecret);
        var audits = await g.ProviderAuditsAsync(actor.UserId);
        Assert.Equal(3, audits.Count);
        Assert.Equal("****abcd", audits[2].Before!.Value.GetProperty("credentialHint").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, audits[2].After!.Value.GetProperty("credentialHint").ValueKind);
        foreach (var row in audits) AdminUsersSql.AssertNoSecret(row.Raw, [secret, "config-secret-1234"]);
        Assert.Equal(0L, await g.Sql.ScalarAsync("SELECT COUNT(*) FROM admin_audit_events WHERE CAST(after_json AS CHAR) LIKE '%GOCSPX%';"));

        // Another instance sees a change only when its 30-second cache expires; the saving instance at once.
        var otherInstance = g.Settings(new GoogleLoginOptions());
        Assert.True((await otherInstance.CurrentAsync()).Enabled);
        await settings.SaveAsync(new(Enabled: false), actor);
        Assert.False((await settings.CurrentAsync()).Enabled);
        Assert.True((await otherInstance.CurrentAsync()).Enabled);
        g.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False((await otherInstance.CurrentAsync()).Enabled);

        await g.Sql.ExecAsync("DELETE FROM auth_provider_settings;");
    }

    [AdminUsersDatabaseFact]
    public async Task ASelfServiceResetReplacesThePlaceholderAndPasswordLoginThenWorks()
    {
        var g = new GoogleSql();
        var email = $"reset-{Guid.NewGuid():N}@gmail.com";
        var created = await g.CompleteLoginAsync(Claims(Sub(), email));
        var userId = created.UserId!.Value;

        Assert.Equal(PasswordResetSelfRequestOutcome.Sent, await g.Sql.Resets.RequestSelfServiceAsync(email));
        await g.Sql.Resets.ConfirmAsync(new(g.Sql.Mail.Sent[^1].Token, "Brand-new-passw0rd"));
        var login = await g.Sql.Identity.LoginAsync(new(email, "Brand-new-passw0rd"), new());
        Assert.NotNull(login);
        Assert.True(login.User.HasPassword);
        Assert.True(login.User.Google!.Linked);
        Assert.True((await g.Sql.Identity.ValidateSessionAsync(login.SessionToken!))!.User.HasPassword);
        // Now both methods work, and unlinking is allowed.
        var detail = await g.Sql.Users.GetAsync(userId, null);
        Assert.Equal([LoginMethods.Password, LoginMethods.Google], detail.LoginMethods);
        await g.Store.UnlinkAsync(userId);
    }

    [AdminUsersDatabaseFact]
    public async Task AdminUserListAndDetailShowTheLoginMethods()
    {
        var g = new GoogleSql();
        var passwordOnly = await g.Sql.CreateUserAsync(password: Password, displayName: "登录方式-密码");
        var both = await g.Sql.CreateUserAsync(password: Password, displayName: "登录方式-两者");
        await g.CompleteLoginAsync(Claims(Sub(), both.Email));
        var googleOnly = await g.CompleteLoginAsync(Claims(Sub(), $"lm-{Guid.NewGuid():N}@gmail.com"));

        var page = await g.Sql.Users.ListAsync(new AdminUserListQuery(Limit: 100));
        Assert.Equal([LoginMethods.Password], page.Items.Single(item => item.UserId == passwordOnly.Id).LoginMethods);
        Assert.Equal([LoginMethods.Password, LoginMethods.Google], page.Items.Single(item => item.UserId == both.Id).LoginMethods);
        Assert.Equal([LoginMethods.Google], page.Items.Single(item => item.UserId == googleOnly.UserId).LoginMethods);

        var detail = await g.Sql.Users.GetAsync(both.Id, null);
        Assert.Equal([LoginMethods.Password, LoginMethods.Google], detail.LoginMethods);
        Assert.Equal(ExternalLoginRules.MaskEmail(both.Email), detail.Google!.Email);
        Assert.NotNull(detail.Google.LastLoginAt);
        Assert.Null((await g.Sql.Users.GetAsync(passwordOnly.Id, null)).Google);
    }

    [AdminUsersDatabaseFact]
    public async Task Migration085RollsBackAndReappliesWhilePasswordLoginRegistrationAndMeKeepWorking()
    {
        var g = new GoogleSql();
        var tables = new[] { "auth_external_identities", "auth_oauth_flows", "auth_provider_settings" };
        var ddl = new List<string>();
        foreach (var table in tables) ddl.Add(await g.Sql.ShowCreateTableAsync(table));
        const string helper = "SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = DATABASE() AND routine_name LIKE 'jogeoai_085%';";
        // 085 never touches the audit table: its target-type whitelist and definition stay exactly as they were.
        var audit = await g.Sql.ShowCreateTableAsync("admin_audit_events");
        var user = await g.Sql.CreateUserAsync(password: Password);
        await g.CompleteLoginAsync(Claims(Sub(), user.Email));

        // Replay: nothing changes.
        await g.Sql.RunMigrationScriptAsync("085_auth_external_identities.sql");
        for (var i = 0; i < tables.Length; i++) Assert.Equal(ddl[i], await g.Sql.ShowCreateTableAsync(tables[i]));
        Assert.Equal(audit, await g.Sql.ShowCreateTableAsync("admin_audit_events"));
        Assert.Equal(0L, await g.Sql.ScalarAsync(helper));

        try
        {
            await g.Sql.RunMigrationScriptAsync("rollback/085_auth_external_identities_rollback.sql");
            foreach (var table in tables) Assert.False(await g.Sql.TableExistsAsync(table));
            Assert.Equal(audit, await g.Sql.ShowCreateTableAsync("admin_audit_events"));
            await g.Sql.RunMigrationScriptAsync("rollback/085_auth_external_identities_rollback.sql"); // the rollback replays too
            Assert.Equal(0L, await g.Sql.ScalarAsync(helper));

            // Password login (with the "not linked" view), /auth/me's reader, session validation and the admin detail keep working.
            var login = await g.Sql.Identity.LoginAsync(new(user.Email, Password), new());
            Assert.NotNull(login);
            Assert.Equal(GoogleLinkView.NotLinked, login.User.Google);
            Assert.NotNull(await g.Sql.Identity.ValidateSessionAsync(login.SessionToken!));
            Assert.Equal(GoogleLinkView.NotLinked, await g.Store.GetLinkAsync(user.Id));
            Assert.Equal([LoginMethods.Password], (await g.Sql.Users.GetAsync(user.Id, null)).LoginMethods);
            Assert.Equal([LoginMethods.Password],
                (await g.Sql.Users.ListAsync(new AdminUserListQuery(Q: user.Email))).Items.Single().LoginMethods);
            var registered = await g.RegisterByEmailAsync();
            Assert.NotEqual(Guid.Empty, registered);

            // The new entry points answer 503, the settings fall back to the configuration file.
            await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.SchemaNotMigrated, 503, () => g.StartAsync(ExternalLoginIntent.Login, null));
            await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.SchemaNotMigrated, 503, () => g.Store.ConsumeFlowAsync("state", "browser"));
            await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.SchemaNotMigrated, 503, () => g.Store.UnlinkAsync(user.Id));
            var settings = g.Settings(new GoogleLoginOptions { Enabled = true, ClientId = "config-id" });
            var current = await settings.CurrentAsync();
            Assert.Equal((true, "config-id", "config"), (current.Enabled, current.ClientId, current.Sources.Enabled));
            await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.SchemaNotMigrated, 503, () => settings.GetAdminAsync());
            await AdminUsersSql.AssertCodeAsync(ExternalLoginCodes.SchemaNotMigrated, 503,
                () => settings.SaveAsync(new(Enabled: false), g.Sql.ActorFor(Guid.NewGuid())));
        }
        finally
        {
            await g.Sql.RunMigrationScriptAsync("085_auth_external_identities.sql");
        }
        for (var i = 0; i < tables.Length; i++) Assert.Equal(ddl[i], await g.Sql.ShowCreateTableAsync(tables[i]));
        Assert.Equal(audit, await g.Sql.ShowCreateTableAsync("admin_audit_events"));
        Assert.Equal(0L, await g.Sql.ScalarAsync(helper));
        // The re-created tables are usable at once.
        Assert.Equal(ExternalLoginAction.LinkAndSignIn, (await g.CompleteLoginAsync(Claims(Sub(), user.Email))).Action);
    }

    private static string Sub() => $"sub-{Guid.NewGuid():N}";

    private static GoogleIdentityClaims Claims(string subject, string? email, bool verified = true, string? name = null)
        => new(subject, email, verified, name);

    private static (ExternalLoginAction, Guid?) Pair(ExternalLoginResult result) => (result.Action, result.UserId);

    /// <summary>谷歌登录 SQL 测试的夹具：在 <see cref="AdminUsersSql"/> 之上加真实的 <see cref="ExternalLoginStore"/> 与可控的通知邮件。</summary>
    private sealed class GoogleSql
    {
        internal GoogleSql()
        {
            Sql = new AdminUsersSql();
            Store = new ExternalLoginStore(Sql.Database, Mail, Clock, Log);
        }

        internal AdminUsersSql Sql { get; }
        internal AuthLoginThrottleTests.ManualTimeProvider Clock => Sql.Clock;
        internal FakeIdentityMail Mail { get; } = new();
        internal AdminUsersSql.CapturingLogger<ExternalLoginStore> Log { get; } = new();
        internal ExternalLoginStore Store { get; }

        internal GoogleLoginSettingsStore Settings(GoogleLoginOptions options)
            => new(Sql.Database, Options.Create(options), Sql.Writer, Clock);

        internal Task<OAuthFlowStart> StartAsync(ExternalLoginIntent intent, Guid? userId, string? returnTo = null, string? inviteCode = null,
            string? ip = "203.0.113.30")
            => Store.StartFlowAsync(new OAuthFlowRequest(intent, userId, RedirectUri, returnTo, inviteCode, ip));

        internal async Task<OAuthFlow> ConsumedFlowAsync(ExternalLoginIntent intent = ExternalLoginIntent.Login, Guid? userId = null,
            string? inviteCode = null)
        {
            var start = await StartAsync(intent, userId, inviteCode: inviteCode);
            return (await Store.ConsumeFlowAsync(start.State, start.BrowserBinding))!;
        }

        internal async Task<ExternalLoginResult> CompleteLoginAsync(GoogleIdentityClaims claims, string? inviteCode = null, string? ip = "203.0.113.31")
            => await Store.CompleteAsync(await ConsumedFlowAsync(inviteCode: inviteCode), claims, null, new SessionMetadata(ip, "GoogleSql/1.0"));

        internal async Task<ExternalLoginResult> CompleteLinkAsync(Guid flowUser, Guid? sessionUser, GoogleIdentityClaims claims)
            => await Store.CompleteAsync(await ConsumedFlowAsync(ExternalLoginIntent.Link, flowUser), claims, sessionUser,
                new SessionMetadata("203.0.113.32", "GoogleSql/1.0"));

        /// <summary>按邮箱验证码注册一个账号（直接写入已送达的验证码行）。</summary>
        internal async Task<Guid> RegisterByEmailAsync()
        {
            var email = $"reg-{Guid.NewGuid():N}@example.test";
            await Sql.ExecAsync("""
                INSERT INTO auth_email_verifications (email, challenge_id, code_hash, expires_at, sent_at, window_started_at, send_count, delivered, attempts)
                VALUES (@email, UUID_TO_BIN(UUID()), @hash, UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1, TRUE, 0);
                """, ("@email", email), ("@hash", IdentityStore.HashPassword("123456")));
            var session = await Sql.Identity.RegisterAsync(new RegisterRequest(email, Password, "123456"), new SessionMetadata("203.0.113.33", "x"));
            Assert.True(session.User.HasPassword);
            Assert.Equal(GoogleLinkView.NotLinked, session.User.Google);
            return session.User.UserId;
        }

        /// <summary>一个账号注册后的数据形态（不含标识与时间）：与邮箱注册逐项比较。</summary>
        internal async Task<string> AccountShapeAsync(Guid userId)
        {
            await using var connection = new MySqlConnector.MySqlConnection(Sql.Connection);
            await connection.OpenAsync();
            await using var command = new MySqlConnector.MySqlCommand("""
                SELECT CONCAT_WS('|',
                    u.status, u.email_verified_at IS NOT NULL, COALESCE(u.is_system_admin, FALSE),
                    (SELECT COUNT(*) FROM tenant_members m WHERE m.user_id = u.id),
                    (SELECT GROUP_CONCAT(CONCAT(m.role, ':', m.status, ':', t.status, ':', t.name = u.display_name)) FROM tenant_members m
                        JOIN tenants t ON t.id = m.tenant_id WHERE m.user_id = u.id),
                    (SELECT COUNT(*) FROM tenant_onboarding o JOIN tenant_members m ON m.tenant_id = o.tenant_id WHERE m.user_id = u.id),
                    (SELECT CONCAT(a.available_credits, ':', a.reserved_credits, ':', a.lifetime_granted) FROM credit_accounts a
                        JOIN tenant_members m ON m.tenant_id = a.tenant_id WHERE m.user_id = u.id),
                    (SELECT GROUP_CONCAT(CONCAT(l.entry_type, ':', l.amount, ':', l.reason, ':', l.external_reference = CONCAT('registration-', LOWER(HEX(u.id)))))
                        FROM credit_ledger l JOIN tenant_members m ON m.tenant_id = l.tenant_id WHERE m.user_id = u.id),
                    (SELECT GROUP_CONCAT(CONCAT(s.plan_code, ':', s.source, ':', s.period_index)) FROM tenant_subscriptions s
                        JOIN tenant_members m ON m.tenant_id = s.tenant_id WHERE m.user_id = u.id),
                    (SELECT GROUP_CONCAT(CONCAT(e.event_type, ':', e.to_plan_code, ':', e.credits_granted, ':', e.reason)) FROM subscription_events e
                        JOIN tenant_members m ON m.tenant_id = e.tenant_id WHERE m.user_id = u.id))
                FROM auth_users u WHERE u.id = UUID_TO_BIN(@u);
                """, connection);
            command.Parameters.AddWithValue("@u", userId.ToString());
            return (string)(await command.ExecuteScalarAsync())!;
        }

        internal async Task<string> CreateReferralCodeAsync(Guid tenantId)
        {
            var code = "G" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant();
            await Sql.ExecAsync("""
                INSERT INTO tenant_referral_codes (tenant_id, code, created_by_user_id, created_at) VALUES (UUID_TO_BIN(@t), @c, NULL, UTC_TIMESTAMP(6));
                """, ("@t", tenantId.ToString()), ("@c", code));
            return code;
        }

        internal async Task<decimal> AvailableCreditsAsync(Guid tenantId)
        {
            await Sql.ExecAsync("""
                INSERT IGNORE INTO credit_accounts (tenant_id, available_credits, reserved_credits, lifetime_granted, lifetime_captured, version, updated_at)
                VALUES (UUID_TO_BIN(@t), 0, 0, 0, 0, 0, UTC_TIMESTAMP(6));
                """, ("@t", tenantId.ToString()));
            await using var connection = new MySqlConnector.MySqlConnection(Sql.Connection);
            await connection.OpenAsync();
            await using var command = new MySqlConnector.MySqlCommand(
                "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@t);", connection);
            command.Parameters.AddWithValue("@t", tenantId.ToString());
            return Convert.ToDecimal(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        internal async Task<string?> ReferralStatusAsync(Guid inviteeUserId)
        {
            await using var connection = new MySqlConnector.MySqlConnection(Sql.Connection);
            await connection.OpenAsync();
            await using var command = new MySqlConnector.MySqlCommand(
                "SELECT status FROM tenant_referrals WHERE invitee_user_id = UUID_TO_BIN(@u);", connection);
            command.Parameters.AddWithValue("@u", inviteeUserId.ToString());
            return await command.ExecuteScalarAsync() as string;
        }

        internal Task<long> LinkCountAsync(Guid userId)
            => Sql.ScalarAsync("SELECT COUNT(*) FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@u);", ("@u", userId.ToString()));

        internal async Task<string> FlowRowTextAsync(string stateHash)
        {
            await using var connection = new MySqlConnector.MySqlConnection(Sql.Connection);
            await connection.OpenAsync();
            await using var command = new MySqlConnector.MySqlCommand("""
                SELECT CONCAT_WS('|', HEX(id), state_hash, browser_hash, provider, intent, nonce_hash, code_verifier, redirect_uri,
                    COALESCE(return_to, ''), COALESCE(invite_code, ''), COALESCE(client_ip, ''))
                FROM auth_oauth_flows WHERE state_hash = @h;
                """, connection);
            command.Parameters.AddWithValue("@h", stateHash);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        internal async Task<List<AdminUsersSql.AuditRow>> ProviderAuditsAsync(Guid actor)
        {
            await using var connection = new MySqlConnector.MySqlConnection(Sql.Connection);
            await connection.OpenAsync();
            await using var command = new MySqlConnector.MySqlCommand("""
                SELECT action, BIN_TO_UUID(actor_user_id), target_type, target_id, tenant_id IS NULL, reason, client_ip, user_agent,
                    CAST(before_json AS CHAR), CAST(after_json AS CHAR), created_at,
                    CONCAT_WS('|', action, target_type, target_id, COALESCE(reason, ''), COALESCE(CAST(before_json AS CHAR), ''),
                        COALESCE(CAST(after_json AS CHAR), ''))
                FROM admin_audit_events WHERE target_type = 'feature_flag' AND target_id = 'auth_provider.google' AND actor_user_id = UUID_TO_BIN(@a) ORDER BY seq;
                """, connection);
            command.Parameters.AddWithValue("@a", actor.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<AdminUsersSql.AuditRow>();
            while (await reader.ReadAsync())
                rows.Add(new AdminUsersSql.AuditRow(reader.GetString(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                    Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) != 0, reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    Json(reader, 8), Json(reader, 9), reader.GetDateTime(10), reader.GetString(11)));
            return rows;

            static System.Text.Json.JsonElement? Json(MySqlConnector.MySqlDataReader reader, int ordinal)
            {
                if (reader.IsDBNull(ordinal)) return null;
                using var document = System.Text.Json.JsonDocument.Parse(reader.GetString(ordinal));
                return document.RootElement.Clone();
            }
        }

        /// <summary>夹具与 Store 的日志里都找不到给定的秘密（邮箱、谷歌 sub、会话令牌等）。</summary>
        internal void AssertLogsHaveNoSecret(params string[] secrets)
        {
            foreach (var entry in Log.Entries) AdminUsersSql.AssertNoSecret(entry.Text, secrets);
            Sql.AssertLogsHaveNoSecret(secrets);
        }
    }

    /// <summary>绑定 / 解绑通知的替身：记录（类型, 收件邮箱）；<see cref="Fail"/> 为真时抛出发送失败。</summary>
    private sealed class FakeIdentityMail : IExternalIdentityEmailSender
    {
        private readonly ConcurrentQueue<(string Kind, string Email)> sent = new();

        internal IReadOnlyList<(string Kind, string Email)> Sent => sent.ToArray();

        internal bool Fail { get; set; }

        public Task SendGoogleLinkedAsync(string email, DateTimeOffset linkedAt, CancellationToken cancellationToken = default)
            => Record("linked", email);

        public Task SendGoogleUnlinkedAsync(string email, DateTimeOffset unlinkedAt, CancellationToken cancellationToken = default)
            => Record("unlinked", email);

        private Task Record(string kind, string email)
        {
            sent.Enqueue((kind, email));
            return Fail ? Task.FromException(new InvalidOperationException($"smtp failed for {email}")) : Task.CompletedTask;
        }
    }
}
