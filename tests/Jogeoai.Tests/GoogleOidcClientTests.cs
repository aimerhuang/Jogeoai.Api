using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Jogeoai.Tests;

/// <summary>
/// <see cref="GoogleOidcClient"/> 的离线测试（design §5.4）：本地生成的 RSA 密钥、假的发现文档 / JWKS / 令牌端点（<see cref="HttpMessageHandler"/> 替身），
/// 不访问网络。覆盖授权地址的参数、兑换请求的内容（发起时的 redirect_uri、PKCE）、正常校验、签名错误（并强制重新拉取一次 JWKS）、密钥轮换、
/// iss / aud / exp / nonce 错误、令牌端点 400 与超时、发现文档不可达，以及日志与异常里没有任何秘密。
/// </summary>
public sealed class GoogleOidcClientTests
{
    private const string Authority = "https://fake-google.test";
    private const string ClientId = "client-123.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-super-secret-value";
    private const string RedirectUri = "https://app.example.com/api/v1/auth/google/callback";
    private const string Code = "4/0Authorization-code-value";
    private const string Verifier = "pkce-verifier-0123456789-0123456789-0123456789";
    private const string Nonce = "nonce-value-0123456789";

    [Fact]
    public async Task AuthorizationUrlUsesTheDiscoveredEndpointAndCarriesStatePkceNonceAndNoSecret()
    {
        var fake = new FakeGoogle();
        var client = fake.Client();
        var url = await client.BuildAuthorizationUrlAsync(Settings(), RedirectUri, "state-1", Nonce, "challenge-1");

        var uri = new Uri(url);
        Assert.Equal("https://fake-google.test/o/oauth2/v2/auth", uri.GetLeftPart(UriPartial.Path));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal(ClientId, query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("openid email profile", query["scope"]);
        Assert.Equal(RedirectUri, query["redirect_uri"]);
        Assert.Equal("state-1", query["state"]);
        Assert.Equal(Nonce, query["nonce"]);
        Assert.Equal("challenge-1", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("select_account", query["prompt"]);
        Assert.DoesNotContain(ClientSecret, url, StringComparison.Ordinal);
        Assert.False(query.ContainsKey("access_type"));
    }

    [Fact]
    public async Task RedeemPostsTheCodeWithTheFlowsRedirectUriAndReturnsTheVerifiedClaims()
    {
        var fake = new FakeGoogle();
        fake.IdToken = fake.Sign(Claims());
        var claims = await fake.Client().RedeemAsync(Settings(), Code, Verifier, RedirectUri, ExternalLoginRules.Sha256Hex(Nonce));

        Assert.Equal(("sub-123", "user@gmail.com", true, "测试用户"), (claims.Subject, claims.Email, claims.EmailVerified, claims.Name));
        var form = Assert.Single(fake.TokenRequests);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal(Code, form["code"]);
        Assert.Equal(Verifier, form["code_verifier"]);
        Assert.Equal(RedirectUri, form["redirect_uri"]);
        Assert.Equal(ClientId, form["client_id"]);
        Assert.Equal(ClientSecret, form["client_secret"]);
        Assert.DoesNotContain(ClientSecret, claims.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sub-123", claims.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("accounts.google.com")]
    [InlineData("https://accounts.google.com")]
    public async Task BothGoogleIssuerFormsAreAccepted(string issuer)
    {
        var fake = new FakeGoogle();
        fake.IdToken = fake.Sign(Claims(), issuer: issuer);
        Assert.Equal("sub-123", (await Redeem(fake)).Subject);
    }

    [Fact]
    public async Task EmailVerifiedMayArriveAsAStringAndMissingEmailIsAllowed()
    {
        var fake = new FakeGoogle();
        fake.IdToken = fake.Sign(Claims(new() { ["email_verified"] = "true" }));
        Assert.True((await Redeem(fake)).EmailVerified);
        fake.IdToken = fake.Sign(Claims(new() { ["email_verified"] = false }));
        Assert.False((await Redeem(fake)).EmailVerified);
        var noEmail = Claims();
        noEmail.Remove("email");
        noEmail.Remove("email_verified");
        fake.IdToken = fake.Sign(noEmail);
        var claims = await Redeem(fake);
        Assert.Equal(((string?)null, false), (claims.Email, claims.EmailVerified));
    }

    [Fact]
    public async Task AForeignSignatureIsRejectedAfterOneForcedJwksRefresh()
    {
        var fake = new FakeGoogle();
        using var foreign = RSA.Create(2048);
        fake.IdToken = fake.Sign(Claims(), key: new RsaSecurityKey(foreign) { KeyId = fake.KeyId });
        await AssertReasonAsync(fake, "signature_invalid");
        // Discovery + JWKS once through the cache, then at least once more for the forced refresh (the cache may refresh in the background too).
        Assert.True(fake.JwksRequests >= 2, $"JWKS 只拉取了 {fake.JwksRequests} 次");
    }

    [Fact]
    public async Task RotatedKeysAreFetchedOnceAndTheTokenThenValidates()
    {
        var fake = new FakeGoogle();
        // Warm the 24-hour cache with the old key.
        await fake.Client().BuildAuthorizationUrlAsync(Settings(), RedirectUri, "s", Nonce, "c");
        var client = fake.LastClient!;
        await client.BuildAuthorizationUrlAsync(Settings(), RedirectUri, "s", Nonce, "c");
        Assert.Equal(1, fake.JwksRequests);

        using var rotated = RSA.Create(2048);
        var rotatedKey = new RsaSecurityKey(rotated) { KeyId = "rotated-key" };
        fake.Keys = [rotatedKey];
        fake.IdToken = fake.Sign(Claims(), key: rotatedKey);
        var claims = await client.RedeemAsync(Settings(), Code, Verifier, RedirectUri, ExternalLoginRules.Sha256Hex(Nonce));
        Assert.Equal("sub-123", claims.Subject);
        Assert.True(fake.JwksRequests >= 2, $"JWKS 只拉取了 {fake.JwksRequests} 次");
    }

    [Fact]
    public async Task WrongIssuerAudienceExpiryAndNonceAreRejected()
    {
        var fake = new FakeGoogle();
        fake.IdToken = fake.Sign(Claims(), issuer: "https://evil.example");
        await AssertReasonAsync(fake, "issuer_invalid");
        fake.IdToken = fake.Sign(Claims(), audience: "someone-else.apps.googleusercontent.com");
        await AssertReasonAsync(fake, "audience_invalid");
        fake.IdToken = fake.Sign(Claims(), expires: DateTime.UtcNow.AddMinutes(-3));
        await AssertReasonAsync(fake, "expired");
        fake.IdToken = fake.Sign(Claims(new() { ["nonce"] = "another-nonce" }));
        await AssertReasonAsync(fake, "nonce_mismatch");
        var noNonce = Claims();
        noNonce.Remove("nonce");
        fake.IdToken = fake.Sign(noNonce);
        await AssertReasonAsync(fake, "nonce_mismatch");
        var noSubject = Claims();
        noSubject.Remove("sub");
        fake.IdToken = fake.Sign(noSubject);
        await AssertReasonAsync(fake, "subject_invalid");
    }

    [Fact]
    public async Task ExpiryWithinTheTwoMinuteSkewIsAccepted()
    {
        var fake = new FakeGoogle();
        fake.IdToken = fake.Sign(Claims(), expires: DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal("sub-123", (await Redeem(fake)).Subject);
    }

    [Fact]
    public async Task UnsignedOrMalformedTokensAreRejected()
    {
        var fake = new FakeGoogle();
        var header = Base64Url("""{"alg":"none","typ":"JWT"}""");
        var payload = Base64Url(JsonSerializer.Serialize(Claims().ToDictionary(p => p.Key, p => p.Value)));
        fake.IdToken = $"{header}.{payload}.";
        // RequireSignedTokens: an unsigned token is a signature failure (after the one forced JWKS refresh).
        await AssertReasonAsync(fake, "signature_invalid");
        fake.IdToken = "not-a-jwt";
        await AssertReasonAsync(fake, "id_token_invalid");
    }

    [Fact]
    public async Task TokenEndpointFailuresMapToFixedReasonsWithoutEchoingTheBody()
    {
        var fake = new FakeGoogle { TokenStatus = HttpStatusCode.BadRequest, TokenBody = $$"""{"error":"invalid_grant","code":"{{Code}}"}""" };
        var error = await AssertReasonAsync(fake, "token_endpoint_rejected");
        Assert.DoesNotContain(Code, error.Message, StringComparison.Ordinal);

        fake = new FakeGoogle { TokenBody = """{"access_token":"ya29.access"}""" };
        await AssertReasonAsync(fake, "id_token_missing");

        fake = new FakeGoogle { TokenBody = "<html>" };
        await AssertReasonAsync(fake, "token_response_invalid");

        fake = new FakeGoogle { TokenFailure = new TaskCanceledException("timed out") };
        await AssertReasonAsync(fake, "token_endpoint_timeout");

        fake = new FakeGoogle { TokenFailure = new HttpRequestException("unreachable") };
        await AssertReasonAsync(fake, "token_endpoint_unreachable");
    }

    [Fact]
    public async Task UnreachableDiscoveryIsReportedAsUnavailableAndLoggedWithoutSecrets()
    {
        var fake = new FakeGoogle { DiscoveryFailure = true };
        var logger = new AdminUsersSql.CapturingLogger<GoogleOidcClient>();
        var client = new GoogleOidcClient(fake, logger);
        var error = await Assert.ThrowsAsync<GoogleOidcException>(() =>
            client.BuildAuthorizationUrlAsync(Settings(), RedirectUri, "state-secret", Nonce, "challenge"));
        Assert.True(error.Unavailable);
        Assert.Equal("discovery_failed", error.Reason);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(4214, entry.EventId.Id);
        AdminUsersSql.AssertNoSecret(entry.Text, [ClientSecret, "state-secret", Nonce, Code, Verifier]);

        // A reachable discovery document works as usual.
        var healthy = new FakeGoogle();
        healthy.IdToken = healthy.Sign(Claims());
        Assert.Equal("sub-123", (await Redeem(healthy)).Subject);
    }

    [Fact]
    public async Task NothingSecretIsLoggedOnAnyFailure()
    {
        var fake = new FakeGoogle { TokenFailure = new HttpRequestException($"failed for {Code}") };
        var logger = new AdminUsersSql.CapturingLogger<GoogleOidcClient>();
        var client = new GoogleOidcClient(fake, logger);
        await Assert.ThrowsAsync<GoogleOidcException>(() =>
            client.RedeemAsync(Settings(), Code, Verifier, RedirectUri, ExternalLoginRules.Sha256Hex(Nonce)));
        Assert.NotEmpty(logger.Entries);
        foreach (var entry in logger.Entries)
            AdminUsersSql.AssertNoSecret(entry.Text, [ClientSecret, Code, Verifier, Nonce, ExternalLoginRules.Sha256Hex(Nonce)]);
    }

    private static GoogleLoginSettings Settings() => GoogleLoginRules.Compose(new GoogleLoginOptions
    {
        Enabled = true, ClientId = ClientId, ClientSecret = ClientSecret, RedirectUri = RedirectUri, Authority = Authority,
    }, null);

    private static Task<GoogleIdentityClaims> Redeem(FakeGoogle fake)
        => fake.Client().RedeemAsync(Settings(), Code, Verifier, RedirectUri, ExternalLoginRules.Sha256Hex(Nonce));

    private static async Task<GoogleOidcException> AssertReasonAsync(FakeGoogle fake, string reason)
    {
        var error = await Assert.ThrowsAsync<GoogleOidcException>(() => Redeem(fake));
        Assert.Equal(reason, error.Reason);
        Assert.False(error.Unavailable);
        return error;
    }

    private static Dictionary<string, object> Claims(Dictionary<string, object>? overrides = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = "sub-123",
            ["email"] = "user@gmail.com",
            ["email_verified"] = true,
            ["name"] = "测试用户",
            ["nonce"] = Nonce,
        };
        foreach (var (key, value) in overrides ?? []) claims[key] = value;
        return claims;
    }

    private static string Base64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>假的谷歌：发现文档、JWKS 与令牌端点，全部在进程内应答。</summary>
    internal sealed class FakeGoogle : HttpMessageHandler, IHttpClientFactory
    {
        private readonly RSA rsa = RSA.Create(2048);
        private int jwksRequests;

        internal FakeGoogle()
        {
            Key = new RsaSecurityKey(rsa) { KeyId = KeyId };
            Keys = [Key];
        }

        internal string KeyId { get; } = "test-key-1";
        internal RsaSecurityKey Key { get; }
        internal RsaSecurityKey[] Keys { get; set; }
        internal string IdToken { get; set; } = "";
        internal string? TokenBody { get; set; }
        internal HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
        internal Exception? TokenFailure { get; set; }
        internal bool DiscoveryFailure { get; set; }
        internal int JwksRequests => jwksRequests;
        internal ConcurrentQueue<Dictionary<string, string>> TokenRequestQueue { get; } = new();
        internal IReadOnlyList<Dictionary<string, string>> TokenRequests => TokenRequestQueue.ToArray();
        internal GoogleOidcClient? LastClient { get; private set; }

        internal GoogleOidcClient Client() => LastClient = new GoogleOidcClient(this);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        internal string Sign(Dictionary<string, object> claims, string issuer = "https://accounts.google.com", string audience = ClientId,
            DateTime? expires = null, SecurityKey? key = null)
        {
            var expiry = expires ?? DateTime.UtcNow.AddMinutes(30);
            var descriptor = new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                IssuedAt = expiry.AddMinutes(-60),
                NotBefore = expiry.AddMinutes(-60),
                Expires = expiry,
                Claims = claims,
                SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256),
            };
            return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Assert.Equal("fake-google.test", request.RequestUri.Host);
            switch (path)
            {
                case "/.well-known/openid-configuration":
                    if (DiscoveryFailure) throw new HttpRequestException("no route to host");
                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["issuer"] = "https://accounts.google.com",
                        ["authorization_endpoint"] = $"{Authority}/o/oauth2/v2/auth",
                        ["token_endpoint"] = $"{Authority}/token",
                        ["jwks_uri"] = $"{Authority}/certs",
                        ["response_types_supported"] = new[] { "code" },
                        ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                    }));
                case "/certs":
                    Interlocked.Increment(ref jwksRequests);
                    var keys = Keys.Select(item =>
                    {
                        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(item);
                        return new Dictionary<string, string> { ["kty"] = "RSA", ["kid"] = jwk.Kid, ["n"] = jwk.N, ["e"] = jwk.E, ["alg"] = "RS256", ["use"] = "sig" };
                    }).ToArray();
                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { keys }));
                case "/token":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                        .ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
                    TokenRequestQueue.Enqueue(form);
                    if (TokenFailure is not null) throw TokenFailure;
                    return Json(TokenStatus, TokenBody ?? JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["access_token"] = "ya29.access-token", ["expires_in"] = 3599, ["id_token"] = IdToken, ["token_type"] = "Bearer",
                    }));
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override void Dispose(bool disposing)
        {
            if (disposing) rsa.Dispose();
            base.Dispose(disposing);
        }
    }
}
