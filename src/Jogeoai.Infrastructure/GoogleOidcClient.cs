using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Jogeoai.Application;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 谷歌 OpenID Connect 客户端（design §5.2–§5.4）：命名 HttpClient <see cref="ClientName"/>（15 秒超时），不读写数据库。
/// <list type="bullet">
/// <item>发现文档与 JWKS：每个发行方一个 <see cref="ConfigurationManager{T}"/>，自动刷新间隔 24 小时；第一次登录时才拉取，启动时不访问谷歌。
/// id_token 因找不到签名密钥或签名无效被拒时，直接重新拉取一次发现文档与 JWKS 再校验一次（同时请求缓存刷新），用于谷歌轮换密钥。</item>
/// <item>兑换：POST 令牌端点，带 client_id / client_secret / code / code_verifier / 发起时的 redirect_uri；只取 id_token，access_token 随响应丢弃。</item>
/// <item>校验：签名（RS256）、iss ∈ {accounts.google.com, https://accounts.google.com}、aud = 客户端 ID、exp（允许 2 分钟时钟偏差）、
/// SHA-256(nonce) = 流程行的 nonce_hash，并要求 sub 为 1–255 字符。</item>
/// <item>日志只有阶段与异常类型（4214 GoogleOidcUnavailable）；授权码、令牌、state、nonce、code_verifier、密钥与响应体都不写日志。</item>
/// </list>
/// </summary>
/// <param name="httpClientFactory">HttpClient 工厂。</param>
/// <param name="logger">日志（可选）。</param>
public sealed class GoogleOidcClient(IHttpClientFactory httpClientFactory, ILogger<GoogleOidcClient>? logger = null) : IGoogleOidcClient
{
    /// <summary>命名 HttpClient。</summary>
    public const string ClientName = "google-oidc";

    /// <summary>令牌端点的超时。</summary>
    public static readonly TimeSpan TokenTimeout = TimeSpan.FromSeconds(15);

    /// <summary>允许的 id_token 发行方。</summary>
    public static readonly IReadOnlyList<string> GoogleIssuers = ["accounts.google.com", "https://accounts.google.com"];

    /// <summary>允许的时钟偏差。</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    private static readonly EventId UnavailableEvent = new(4214, "GoogleOidcUnavailable");

    private readonly ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> managers = new(StringComparer.Ordinal);
    private readonly JsonWebTokenHandler handler = new();

    /// <inheritdoc />
    public async Task<string> BuildAuthorizationUrlAsync(GoogleLoginSettings settings, string redirectUri, string state, string nonce,
        string codeChallenge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var configuration = await GetConfigurationAsync(settings.Authority, cancellationToken);
        if (string.IsNullOrEmpty(configuration.AuthorizationEndpoint)) throw Unavailable("discovery_incomplete", null);
        var query = string.Join('&', new (string Name, string Value)[]
        {
            ("client_id", settings.ClientId ?? string.Empty),
            ("response_type", "code"),
            ("scope", "openid email profile"),
            ("redirect_uri", redirectUri),
            ("state", state),
            ("nonce", nonce),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("prompt", "select_account"),
        }.Select(pair => $"{pair.Name}={Uri.EscapeDataString(pair.Value)}"));
        var endpoint = configuration.AuthorizationEndpoint;
        return endpoint + (endpoint.Contains('?') ? "&" : "?") + query;
    }

    /// <inheritdoc />
    public async Task<GoogleIdentityClaims> RedeemAsync(GoogleLoginSettings settings, string code, string codeVerifier, string redirectUri,
        string expectedNonceHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrEmpty(code) || code.Length > 2048) throw new GoogleOidcException("code_invalid");
        var configuration = await GetConfigurationAsync(settings.Authority, cancellationToken);
        if (string.IsNullOrEmpty(configuration.TokenEndpoint)) throw Unavailable("discovery_incomplete", null);
        var idToken = await ExchangeAsync(configuration.TokenEndpoint, settings, code, codeVerifier, redirectUri, cancellationToken);

        var result = await ValidateAsync(idToken, settings, configuration);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException)
        {
            // Google may have rotated its keys: fetch the discovery document and JWKS once more, bypassing the 24-hour cache.
            var manager = Manager(settings.Authority);
            manager.RequestRefresh();
            OpenIdConnectConfiguration fresh;
            try
            {
                fresh = await OpenIdConnectConfigurationRetriever.GetAsync(MetadataAddress(settings.Authority),
                    Retriever(settings.Authority), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw Unavailable("jwks_refresh_failed", exception);
            }
            result = await ValidateAsync(idToken, settings, fresh);
        }
        if (!result.IsValid) throw new GoogleOidcException(Classify(result.Exception));

        var token = (JsonWebToken)result.SecurityToken;
        if (!token.TryGetPayloadValue<string>("nonce", out var nonce) || string.IsNullOrEmpty(nonce)
            || !ExternalLoginRules.HashEquals(ExternalLoginRules.Sha256Hex(nonce), expectedNonceHash))
            throw new GoogleOidcException("nonce_mismatch");
        var subject = token.Subject;
        if (string.IsNullOrEmpty(subject) || subject.Length > 255) throw new GoogleOidcException("subject_invalid");
        token.TryGetPayloadValue<string>("email", out var email);
        token.TryGetPayloadValue<string>("name", out var name);
        return new GoogleIdentityClaims(subject, string.IsNullOrWhiteSpace(email) ? null : email, EmailVerified(token), name);
    }

    private async Task<string> ExchangeAsync(string tokenEndpoint, GoogleLoginSettings settings, string code, string codeVerifier,
        string redirectUri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TokenTimeout);
        try
        {
            var client = httpClientFactory.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["code_verifier"] = codeVerifier,
                    ["redirect_uri"] = redirectUri,
                    ["client_id"] = settings.ClientId ?? string.Empty,
                    ["client_secret"] = settings.ClientSecret ?? string.Empty,
                }),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, timeout.Token);
            // Never read an error body into a log: it may echo the code.
            if (!response.IsSuccessStatusCode) throw new GoogleOidcException("token_endpoint_rejected");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("id_token", out var element) || element.ValueKind != JsonValueKind.String
                || element.GetString() is not { Length: > 0 } idToken)
                throw new GoogleOidcException("id_token_missing");
            return idToken;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GoogleOidcException("token_endpoint_timeout");
        }
        catch (HttpRequestException exception)
        {
            logger?.LogWarning(UnavailableEvent, "GoogleOidcUnavailable stage={Stage} error={ErrorType}", "token_endpoint",
                exception.GetType().Name);
            throw new GoogleOidcException("token_endpoint_unreachable");
        }
        catch (JsonException)
        {
            throw new GoogleOidcException("token_response_invalid");
        }
    }

    private async Task<TokenValidationResult> ValidateAsync(string idToken, GoogleLoginSettings settings, OpenIdConnectConfiguration configuration)
    {
        var parameters = new TokenValidationParameters
        {
            ValidIssuers = GoogleIssuers,
            ValidateIssuer = true,
            ValidAudience = settings.ClientId,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            IssuerSigningKeys = configuration.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = ClockSkew,
            // The token is used once, here; no replay cache beyond the one-time flow row and nonce.
            ValidateTokenReplay = false,
        };
        return await handler.ValidateTokenAsync(idToken, parameters);
    }

    private static string Classify(Exception? exception) => exception switch
    {
        SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException => "signature_invalid",
        SecurityTokenInvalidIssuerException => "issuer_invalid",
        SecurityTokenInvalidAudienceException => "audience_invalid",
        SecurityTokenExpiredException => "expired",
        SecurityTokenNotYetValidException => "not_yet_valid",
        SecurityTokenNoExpirationException => "expiration_missing",
        SecurityTokenInvalidAlgorithmException => "algorithm_invalid",
        _ => "id_token_invalid",
    };

    private static bool EmailVerified(JsonWebToken token)
    {
        if (token.TryGetPayloadValue<bool>("email_verified", out var flag)) return flag;
        return token.TryGetPayloadValue<string>("email_verified", out var text) && string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string authority, CancellationToken cancellationToken)
    {
        try
        {
            return await Manager(authority).GetConfigurationAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw Unavailable("discovery_failed", exception);
        }
    }

    private ConfigurationManager<OpenIdConnectConfiguration> Manager(string authority)
        => managers.GetOrAdd(authority, key => new ConfigurationManager<OpenIdConnectConfiguration>(MetadataAddress(key),
            new OpenIdConnectConfigurationRetriever(), Retriever(key))
        {
            AutomaticRefreshInterval = TimeSpan.FromHours(24),
        });

    private HttpDocumentRetriever Retriever(string authority)
        => new(httpClientFactory.CreateClient(ClientName)) { RequireHttps = authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase) };

    private static string MetadataAddress(string authority) => authority.TrimEnd('/') + "/.well-known/openid-configuration";

    private GoogleOidcException Unavailable(string reason, Exception? exception)
    {
        logger?.LogWarning(UnavailableEvent, "GoogleOidcUnavailable stage={Stage} error={ErrorType}", reason,
            exception?.GetType().Name ?? "none");
        return new GoogleOidcException(reason, unavailable: true);
    }
}
