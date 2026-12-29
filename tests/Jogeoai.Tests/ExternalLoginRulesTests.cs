using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 谷歌登录的纯规则（design §4 / §6 / §7 / §8，不连数据库、不联网）：账号匹配判定的每个分支、回跳路径校验、占位密码与耗时处理、
/// 邮箱脱敏、显示名称、PKCE，以及生效配置的合成、回调地址校验与不可用原因。
/// </summary>
public sealed class ExternalLoginRulesTests
{
    private const string Sub = "google-sub-1";
    private static readonly Guid UserA = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid UserB = Guid.Parse("b0000000-0000-0000-0000-000000000002");

    // ---- §6 intent = login ----

    [Theory]
    [InlineData("active", ExternalLoginAction.SignIn, null)]
    [InlineData("disabled", ExternalLoginAction.Reject, ExternalLoginCodes.AccountUnavailable)]
    [InlineData("pending", ExternalLoginAction.Reject, ExternalLoginCodes.AccountUnavailable)]
    public void LinkedSubjectSignsInOnlyAnActiveUserWhateverTheEmailSays(string status, ExternalLoginAction action, string? code)
    {
        // Rule 1 wins even when the email is not verified and another account owns the email.
        var decision = ExternalLoginRules.Decide(Login(linked: new(UserA, status, false, Sub), emailVerified: false,
            byEmail: new(UserB, "active", false, null)));
        Assert.Equal((action, code), (decision.Action, decision.ErrorCode));
        if (action == ExternalLoginAction.SignIn) Assert.Equal(UserA, decision.UserId);
    }

    [Fact]
    public void LinkedSystemAdministratorSignsIn()
    {
        // An administrator who linked Google manually (after a password login) may use it.
        var decision = ExternalLoginRules.Decide(Login(linked: new(UserA, "active", true, Sub)));
        Assert.Equal((ExternalLoginAction.SignIn, (Guid?)UserA), (decision.Action, decision.UserId));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void UnverifiedOrMissingEmailIsRejectedBeforeAnyMatch(bool verified, bool hasEmail)
    {
        var decision = ExternalLoginRules.Decide(Login(emailVerified: verified, hasEmail: hasEmail, byEmail: new(UserA, "active", false, null)));
        Assert.Equal((ExternalLoginAction.Reject, ExternalLoginCodes.EmailUnverified), (decision.Action, decision.ErrorCode));
        Assert.Equal(ExternalLoginCodes.EmailUnverified,
            ExternalLoginRules.Decide(Login(emailVerified: verified, hasEmail: hasEmail)).ErrorCode);
    }

    [Fact]
    public void VerifiedEmailOfAnActiveRegularUserLinksAndSignsIn()
    {
        var decision = ExternalLoginRules.Decide(Login(byEmail: new(UserA, "active", false, null)));
        Assert.Equal((ExternalLoginAction.LinkAndSignIn, (Guid?)UserA, (string?)null), (decision.Action, decision.UserId, decision.ErrorCode));
    }

    [Theory]
    [InlineData("disabled", false, ExternalLoginCodes.AccountUnavailable)]
    [InlineData("pending", false, ExternalLoginCodes.AccountUnavailable)]
    [InlineData("disabled", true, ExternalLoginCodes.AccountUnavailable)]
    [InlineData("active", true, ExternalLoginCodes.AdminLinkRequired)]
    public void EmailMatchIsNotLinkedForInactiveUsersOrSystemAdministrators(string status, bool admin, string code)
    {
        var decision = ExternalLoginRules.Decide(Login(byEmail: new(UserA, status, admin, null)));
        Assert.Equal((ExternalLoginAction.Reject, code), (decision.Action, decision.ErrorCode));
    }

    [Fact]
    public void EmailUserAlreadyLinkedToThisSubjectSignsInAndToAnotherIsRejected()
    {
        var same = ExternalLoginRules.Decide(Login(byEmail: new(UserA, "active", false, Sub)));
        Assert.Equal((ExternalLoginAction.SignIn, (Guid?)UserA), (same.Action, same.UserId));
        var other = ExternalLoginRules.Decide(Login(byEmail: new(UserA, "active", false, "another-sub")));
        Assert.Equal((ExternalLoginAction.Reject, ExternalLoginCodes.AlreadyLinked), (other.Action, other.ErrorCode));
        // The subject comparison is ordinal (Google subs are case-sensitive).
        Assert.Equal(ExternalLoginAction.Reject,
            ExternalLoginRules.Decide(Login(byEmail: new(UserA, "active", false, Sub.ToUpperInvariant()))).Action);
    }

    [Fact]
    public void NoLinkAndNoEmailMatchCreatesAnAccount()
    {
        var decision = ExternalLoginRules.Decide(Login());
        Assert.Equal((ExternalLoginAction.CreateAndSignIn, (Guid?)null, (string?)null), (decision.Action, decision.UserId, decision.ErrorCode));
    }

    // ---- §6 intent = link ----

    [Fact]
    public void LinkNeedsTheSessionOfTheUserWhoStartedIt()
    {
        var current = new ExternalAccountState(UserA, "active", false, null);
        Assert.Equal(ExternalLoginCodes.Expired, ExternalLoginRules.Decide(Link(UserA, session: null, current)).ErrorCode);
        Assert.Equal(ExternalLoginCodes.Expired, ExternalLoginRules.Decide(Link(UserA, session: UserB, current)).ErrorCode);
        Assert.Equal(ExternalLoginCodes.Expired, ExternalLoginRules.Decide(Link(UserA, UserA, current: null)).ErrorCode);
        Assert.Equal(ExternalLoginCodes.Expired, ExternalLoginRules.Decide(Link(UserA, UserA, current with { Status = "disabled" })).ErrorCode);
        Assert.Equal(ExternalLoginCodes.Expired, ExternalLoginRules.Decide(Link(null, UserA, current)).ErrorCode);
    }

    [Fact]
    public void LinkRejectsASubjectOwnedByAnyoneAndAUserAlreadyLinked()
    {
        var current = new ExternalAccountState(UserA, "active", false, null);
        Assert.Equal(ExternalLoginCodes.AlreadyLinkedOther,
            ExternalLoginRules.Decide(Link(UserA, UserA, current, owner: new(UserB, "active", false, Sub))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.AlreadyLinked,
            ExternalLoginRules.Decide(Link(UserA, UserA, current with { LinkedSubject = Sub }, owner: new(UserA, "active", false, Sub))).ErrorCode);
        Assert.Equal(ExternalLoginCodes.AlreadyLinked,
            ExternalLoginRules.Decide(Link(UserA, UserA, current with { LinkedSubject = "older-sub" })).ErrorCode);
    }

    [Fact]
    public void LinkDoesNotRequireAVerifiedOrMatchingEmailAndWorksForAdministrators()
    {
        var facts = Link(UserA, UserA, new ExternalAccountState(UserA, "active", true, null)) with { EmailVerified = false, HasEmail = false };
        var decision = ExternalLoginRules.Decide(facts);
        Assert.Equal((ExternalLoginAction.Link, (Guid?)UserA), (decision.Action, decision.UserId));
    }

    // ---- §7 returnTo ----

    [Theory]
    [InlineData("/overview", "/overview")]
    [InlineData("/brands/1/prompts?tab=a#x", "/brands/1/prompts?tab=a#x")]
    [InlineData("/", "/")]
    [InlineData("/login-history", "/login-history")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("overview", null)]
    [InlineData("https://evil.example/x", null)]
    [InlineData("//evil.example/x", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("/a b", null)]
    [InlineData("/a\tb", null)]
    [InlineData("/a\u0000b", null)]
    [InlineData("/login", null)]
    [InlineData("/login/", null)]
    [InlineData("/LOGIN?x=1", null)]
    [InlineData("/register", null)]
    [InlineData("/forgot-password", null)]
    [InlineData("/reset-password#token=x", null)]
    [InlineData("/session-unavailable", null)]
    public void ReturnToAcceptsOnlySafeRelativePaths(string? value, string? expected)
        => Assert.Equal(expected, ExternalLoginRules.SafeReturnTo(value));

    [Fact]
    public void ReturnToHasALengthLimit()
    {
        Assert.Equal("/site-check?url=a.test&check=1", ExternalLoginRules.NewAccountReturnTo("/site-check?url=a.test&check=1"));
        Assert.All([null, "/brands", "/site-checks", "//site-check", "/overview?x=/site-check"], value => Assert.Equal("/onboarding", ExternalLoginRules.NewAccountReturnTo(value)));
        Assert.Equal(512, ExternalLoginRules.SafeReturnTo("/" + new string('a', 511))!.Length);
        Assert.Null(ExternalLoginRules.SafeReturnTo("/" + new string('a', 512)));
    }

    // ---- §4 placeholder password and timing ----

    [Theory]
    [InlineData(ExternalLoginRules.PlaceholderPasswordHash, false)]
    [InlineData("not-a-login", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("pbkdf2-sha256$210000$c2FsdA==$aGFzaA==", true)]
    public void HasPasswordMeansAPbkdf2Hash(string? hash, bool expected) => Assert.Equal(expected, ExternalLoginRules.HasPassword(hash));

    [Theory]
    [InlineData(ExternalLoginRules.PlaceholderPasswordHash)]
    [InlineData("not-a-login")]
    public void AnAccountWithoutAPasswordRunsTheDummyHashOnceLikeAnUnknownAccount(string storedHash)
    {
        var calls = new List<string>();
        var row = new IdentityStore.UserRow(UserA, "g@example.test", storedHash, null, "active", false);
        Assert.False(IdentityStore.CheckCredentials(row, "any-password", (_, hash) => { calls.Add(hash); return true; }));
        Assert.Equal([IdentityStore.DummyPasswordHash], calls);

        // The same helper is used by the password change: one dummy PBKDF2, never a match.
        calls.Clear();
        Assert.False(IdentityStore.VerifyStoredPassword("any-password", storedHash, (_, hash) => { calls.Add(hash); return true; }));
        Assert.Equal([IdentityStore.DummyPasswordHash], calls);
        // The real verifier never accepts the placeholder either.
        Assert.False(IdentityStore.VerifyPassword(ExternalLoginRules.PlaceholderPasswordHash, ExternalLoginRules.PlaceholderPasswordHash));
    }

    // ---- display helpers ----

    [Theory]
    [InlineData("alice@gmail.com", "a***@gmail.com")]
    [InlineData("b@example.test", "b***@example.test")]
    [InlineData("broken", "***")]
    [InlineData(null, null)]
    public void EmailIsMasked(string? email, string? expected) => Assert.Equal(expected, ExternalLoginRules.MaskEmail(email));

    [Fact]
    public void DisplayNameUsesTheGoogleNameOrTheEmailPrefix()
    {
        Assert.Equal("张三", ExternalLoginRules.DisplayName("  张三 ", "zs@example.test"));
        Assert.Equal("zs", ExternalLoginRules.DisplayName("   ", "zs@example.test"));
        Assert.Equal("zs", ExternalLoginRules.DisplayName(null, "zs@example.test"));
        Assert.Equal("zs", ExternalLoginRules.DisplayName(new string('n', 201), "zs@example.test"));
        Assert.Equal("ab", ExternalLoginRules.DisplayName("a\u0007b", "zs@example.test"));
    }

    [Fact]
    public void PkceChallengeIsS256OfTheVerifierAndRandomTokensAreUrlSafe()
    {
        // RFC 7636 appendix B.
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            ExternalLoginRules.CodeChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
        var token = ExternalLoginRules.RandomToken();
        Assert.Equal(43, token.Length);
        Assert.All(token, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.NotEqual(token, ExternalLoginRules.RandomToken());
        Assert.True(ExternalLoginRules.HashEquals(ExternalLoginRules.Sha256Hex("x"), ExternalLoginRules.Sha256Hex("x")));
        Assert.False(ExternalLoginRules.HashEquals(ExternalLoginRules.Sha256Hex("x"), ExternalLoginRules.Sha256Hex("y")));
        Assert.False(ExternalLoginRules.HashEquals(null, "a"));
    }

    [Fact]
    public void InviteCodeIsOnlyTrimmedAndTruncated()
    {
        Assert.Equal("ABC", ExternalLoginRules.TruncateInviteCode(" ABC "));
        Assert.Equal(64, ExternalLoginRules.TruncateInviteCode(new string('x', 100))!.Length);
        Assert.Null(ExternalLoginRules.TruncateInviteCode("  "));
        Assert.Null(ExternalLoginRules.TruncateInviteCode("a\nb"));
    }

    // ---- §8 settings ----

    [Theory]
    [InlineData("https://app.example.com/api/v1/auth/google/callback", true)]
    [InlineData("https://app.example.com:8443/api/v1/auth/google/callback", true)]
    [InlineData("http://localhost:3000/api/v1/auth/google/callback", true)]
    [InlineData("http://127.0.0.1:5260/api/v1/auth/google/callback", true)]
    [InlineData("  https://app.example.com/api/v1/auth/google/callback  ", true)]
    [InlineData("http://app.example.com/api/v1/auth/google/callback", false)]
    [InlineData("http://192.168.1.2/api/v1/auth/google/callback", false)]
    [InlineData("https://app.example.com/api/v1/auth/google/callback/", false)]
    [InlineData("https://app.example.com/api/v1/auth/google/callback?x=1", false)]
    [InlineData("https://app.example.com/api/v1/auth/google/callback#x", false)]
    [InlineData("https://app.example.com/API/v1/auth/google/callback", false)]
    [InlineData("https://app.example.com/other", false)]
    [InlineData("https://user:pw@app.example.com/api/v1/auth/google/callback", false)]
    [InlineData("/api/v1/auth/google/callback", false)]
    [InlineData("ftp://app.example.com/api/v1/auth/google/callback", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RedirectUriRules(string? value, bool valid)
    {
        Assert.Equal(valid, GoogleLoginRules.TryValidateRedirectUri(value, out var normalized));
        if (valid) Assert.Equal(value!.Trim(), normalized);
    }

    [Fact]
    public void ComposeTakesTheSwitchFromTheRowAndFallsBackPerFieldWhenARowValueIsEmpty()
    {
        var options = new GoogleLoginOptions
        {
            Enabled = true, ClientId = "config-id", ClientSecret = "config-secret",
            RedirectUri = "http://localhost:3000/api/v1/auth/google/callback",
        };
        var fromConfig = GoogleLoginRules.Compose(options, null);
        Assert.True(fromConfig.Usable);
        Assert.Equal(new GoogleLoginSettingSources("config", "config", "config", "config"), fromConfig.Sources);
        Assert.Equal(GoogleLoginOptions.DefaultAuthority, fromConfig.Authority);

        var row = new GoogleLoginSettingsRow(false, "admin-id", null, null, "https://app.example.com/api/v1/auth/google/callback",
            DateTimeOffset.UtcNow, null);
        var mixed = GoogleLoginRules.Compose(options, row);
        Assert.Equal((false, "admin-id", "config-secret", "https://app.example.com/api/v1/auth/google/callback"),
            (mixed.Enabled, mixed.ClientId, mixed.ClientSecret, mixed.RedirectUri));
        Assert.Equal(new GoogleLoginSettingSources("admin", "admin", "config", "admin"), mixed.Sources);
        Assert.False(mixed.Usable);
        Assert.Equal(["DISABLED"], mixed.Problems.Select(p => p.Code));
        Assert.DoesNotContain("config-secret", mixed.ToString(), StringComparison.Ordinal);

        var nothing = GoogleLoginRules.Compose(new GoogleLoginOptions(), null);
        Assert.Equal(["DISABLED", "CLIENT_ID_MISSING", "CLIENT_SECRET_MISSING", "REDIRECT_URI_MISSING"], nothing.Problems.Select(p => p.Code));
        Assert.Equal(new GoogleLoginSettingSources("config", "none", "none", "none"), nothing.Sources);
        var badRedirect = GoogleLoginRules.Compose(options, row with { Enabled = true, RedirectUri = "http://evil.example/api/v1/auth/google/callback" });
        Assert.Equal(["REDIRECT_URI_INVALID"], badRedirect.Problems.Select(p => p.Code));
    }

    [Fact]
    public void ConfigurationFileIsValidatedForFormatOnly()
    {
        Assert.True(new GoogleLoginOptions().IsValid());
        Assert.True(new GoogleLoginOptions { RedirectUri = "http://localhost:3000/api/v1/auth/google/callback" }.IsValid());
        Assert.False(new GoogleLoginOptions { RedirectUri = "http://app.example.com/api/v1/auth/google/callback" }.IsValid());
        Assert.False(new GoogleLoginOptions { Authority = "http://accounts.google.com" }.IsValid());
        Assert.False(new GoogleLoginOptions { Authority = "not a url" }.IsValid());
        Assert.Equal("****", GoogleLoginRules.CredentialHint("abc"));
        Assert.Equal("****wxyz", GoogleLoginRules.CredentialHint("secret-wxyz"));
    }

    private static ExternalLoginFacts Login(ExternalAccountState? linked = null, bool emailVerified = true, bool hasEmail = true,
        ExternalAccountState? byEmail = null)
        => new(ExternalLoginIntent.Login, Sub, emailVerified, hasEmail, linked, byEmail);

    private static ExternalLoginFacts Link(Guid? flowUser, Guid? session, ExternalAccountState? current, ExternalAccountState? owner = null)
        => new(ExternalLoginIntent.Link, Sub, true, true, owner, null, flowUser, session, current);
}
