using System.Diagnostics.CodeAnalysis;
using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 谷歌登录的配置文件回落值（配置节 <c>Auth:Google</c>，design §8.1）。后台「登录方式」页面保存的值（迁移 085 auth_provider_settings）
/// 逐项覆盖这里；后台没有保存或 085 未执行时全部取这里。<see cref="ClientId"/> / <see cref="ClientSecret"/> 只放 User Secrets 或环境变量，不进仓库。
/// </summary>
public sealed class GoogleLoginOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "Auth:Google";

    /// <summary>默认的 OpenID Connect 发行方地址。</summary>
    public const string DefaultAuthority = "https://accounts.google.com";

    /// <summary>是否启用谷歌登录，默认关闭。</summary>
    public bool Enabled { get; set; }

    /// <summary>OAuth 客户端 ID。</summary>
    public string? ClientId { get; set; }

    /// <summary>OAuth 客户端密钥。</summary>
    public string? ClientSecret { get; set; }

    /// <summary>回调地址，例如 <c>http://localhost:3000/api/v1/auth/google/callback</c>；规则见 <see cref="GoogleLoginRules.TryValidateRedirectUri"/>。</summary>
    public string? RedirectUri { get; set; }

    /// <summary>发现文档所在的发行方地址（<c>{Authority}/.well-known/openid-configuration</c>），默认谷歌；只在配置文件里，不进后台。</summary>
    public string Authority { get; set; } = DefaultAuthority;

    /// <summary>
    /// 启动时的格式校验（不访问谷歌）：发行方地址是合法的绝对 https 地址（localhost / 127.0.0.1 允许 http，仅供测试），
    /// 回调地址为空或符合 <see cref="GoogleLoginRules.TryValidateRedirectUri"/>。
    /// </summary>
    public bool IsValid() => Uri.TryCreate(Authority, UriKind.Absolute, out var uri) && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && GoogleLoginRules.IsLoopbackHost(uri.Host)))
        && (string.IsNullOrWhiteSpace(RedirectUri) || GoogleLoginRules.TryValidateRedirectUri(RedirectUri, out _));
}

/// <summary>后台保存的一行谷歌登录配置（迁移 085 auth_provider_settings 的 google 行）。密钥只在 Infrastructure 与生效值之间流转。</summary>
/// <param name="Enabled">开关。</param>
/// <param name="ClientId">客户端 ID；为空表示回落到配置文件。</param>
/// <param name="Credential">客户端密钥明文；为空表示回落到配置文件。</param>
/// <param name="CredentialHint">密钥提示（'****' + 末 4 位）。</param>
/// <param name="RedirectUri">回调地址；为空表示回落到配置文件。</param>
/// <param name="UpdatedAt">最后保存时间（UTC）。</param>
/// <param name="UpdatedBy">最后保存的系统管理员。</param>
public sealed record GoogleLoginSettingsRow(bool Enabled, string? ClientId, string? Credential, string? CredentialHint, string? RedirectUri,
    DateTimeOffset UpdatedAt, Guid? UpdatedBy);

/// <summary>
/// 谷歌登录的生效配置：后台行逐项覆盖配置文件。<see cref="Usable"/> = 开关打开、客户端 ID / 密钥 / 回调地址都有，且回调地址合法。
/// 不要把本对象序列化到响应或日志里（含密钥）。
/// </summary>
/// <param name="Enabled">开关。</param>
/// <param name="ClientId">客户端 ID。</param>
/// <param name="ClientSecret">客户端密钥。</param>
/// <param name="RedirectUri">回调地址。</param>
/// <param name="Authority">发行方地址（只来自配置文件）。</param>
/// <param name="Sources">各项的来源。</param>
public sealed record GoogleLoginSettings(bool Enabled, string? ClientId, string? ClientSecret, string? RedirectUri, string Authority,
    GoogleLoginSettingSources Sources)
{
    /// <summary>生效值是否可以发起登录。</summary>
    public bool Usable => Problems.Count == 0;

    /// <summary>不可用的原因（为空表示可用）。</summary>
    public IReadOnlyList<GoogleLoginProblemView> Problems => GoogleLoginRules.Diagnose(Enabled, ClientId, ClientSecret, RedirectUri);

    /// <summary>不含密钥的文本形式，防止误把密钥写进日志。</summary>
    public override string ToString() => $"GoogleLoginSettings {{ Enabled = {Enabled}, Usable = {Usable} }}";
}

/// <summary>生效配置每一项的来源：admin（后台）、config（配置文件）、none（两处都没有）。</summary>
/// <param name="Enabled">开关的来源（admin 或 config）。</param>
/// <param name="ClientId">客户端 ID 的来源。</param>
/// <param name="ClientSecret">客户端密钥的来源。</param>
/// <param name="RedirectUri">回调地址的来源。</param>
public sealed record GoogleLoginSettingSources(string Enabled, string ClientId, string ClientSecret, string RedirectUri);

/// <summary>谷歌登录配置的合成与校验规则（design §8）。纯函数，不读库、不联网。</summary>
public static class GoogleLoginRules
{
    /// <summary>来源：后台保存的值。</summary>
    public const string SourceAdmin = "admin";

    /// <summary>来源：配置文件或环境变量。</summary>
    public const string SourceConfig = "config";

    /// <summary>来源：两处都没有。</summary>
    public const string SourceNone = "none";

    /// <summary>客户端 ID 最大长度。</summary>
    public const int MaxClientIdLength = 255;

    /// <summary>客户端密钥最大长度。</summary>
    public const int MaxClientSecretLength = 512;

    /// <summary>回调地址最大长度。</summary>
    public const int MaxRedirectUriLength = 512;

    /// <summary>回调地址不合法的错误码（400）。</summary>
    public const string InvalidRedirectUriCode = "INVALID_REDIRECT_URI";

    /// <summary>客户端 ID 或密钥不合法的错误码（400）。</summary>
    public const string InvalidClientCredentialCode = "INVALID_CLIENT_CREDENTIAL";

    /// <summary>合成生效配置：有后台行时开关取行；客户端 ID、密钥、回调地址逐项取行，为空的项回落到配置文件。</summary>
    /// <param name="options">配置文件的值。</param>
    /// <param name="row">后台保存的行；没有行或 085 未执行时为空。</param>
    public static GoogleLoginSettings Compose(GoogleLoginOptions options, GoogleLoginSettingsRow? row)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (clientId, clientIdSource) = Pick(row?.ClientId, options.ClientId);
        var (secret, secretSource) = Pick(row?.Credential, options.ClientSecret);
        var (redirect, redirectSource) = Pick(row?.RedirectUri, options.RedirectUri);
        var authority = string.IsNullOrWhiteSpace(options.Authority) ? GoogleLoginOptions.DefaultAuthority : options.Authority.Trim().TrimEnd('/');
        return new GoogleLoginSettings(row?.Enabled ?? options.Enabled, clientId, secret, redirect, authority,
            new GoogleLoginSettingSources(row is null ? SourceConfig : SourceAdmin, clientIdSource, secretSource, redirectSource));

        static (string? Value, string Source) Pick(string? saved, string? configured)
        {
            if (!string.IsNullOrWhiteSpace(saved)) return (saved.Trim(), SourceAdmin);
            if (!string.IsNullOrWhiteSpace(configured)) return (configured.Trim(), SourceConfig);
            return (null, SourceNone);
        }
    }

    /// <summary>列出生效值不可用的原因；全部满足时为空。</summary>
    /// <param name="enabled">开关。</param>
    /// <param name="clientId">客户端 ID。</param>
    /// <param name="clientSecret">客户端密钥。</param>
    /// <param name="redirectUri">回调地址。</param>
    public static IReadOnlyList<GoogleLoginProblemView> Diagnose(bool enabled, string? clientId, string? clientSecret, string? redirectUri)
    {
        var problems = new List<GoogleLoginProblemView>();
        if (!enabled) problems.Add(new("DISABLED", "谷歌登录开关未打开。"));
        if (string.IsNullOrWhiteSpace(clientId)) problems.Add(new("CLIENT_ID_MISSING", "缺少客户端 ID。"));
        else if (!IsValidClientId(clientId)) problems.Add(new("CLIENT_ID_INVALID", "客户端 ID 格式不正确。"));
        if (string.IsNullOrWhiteSpace(clientSecret)) problems.Add(new("CLIENT_SECRET_MISSING", "缺少客户端密钥。"));
        if (string.IsNullOrWhiteSpace(redirectUri)) problems.Add(new("REDIRECT_URI_MISSING", "缺少回调地址。"));
        else if (!TryValidateRedirectUri(redirectUri, out _))
            problems.Add(new("REDIRECT_URI_INVALID", $"回调地址必须是绝对地址、不带查询和片段、路径为 {ExternalLoginRules.CallbackPath}，除 localhost / 127.0.0.1 外必须是 https。"));
        return problems;
    }

    /// <summary>
    /// 回调地址校验：绝对地址；没有用户信息、查询和片段；路径恰好是 <see cref="ExternalLoginRules.CallbackPath"/>；
    /// 主机是 localhost / 127.0.0.1 时允许 http，否则必须 https；最长 512 字符。合法时返回去掉首尾空白后的原值（谷歌按字符串精确比对）。
    /// </summary>
    /// <param name="value">回调地址。</param>
    /// <param name="normalized">合法时为去掉首尾空白的值。</param>
    public static bool TryValidateRedirectUri(string? value, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxRedirectUriLength || text.Any(char.IsControl) || text.Any(char.IsWhiteSpace)
            || text.Contains('?') || text.Contains('#') || text.Contains('\\')) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Host.Length == 0) return false;
        var secure = uri.Scheme == Uri.UriSchemeHttps;
        if (!secure && !(uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri.Host))) return false;
        if (!string.Equals(uri.AbsolutePath, ExternalLoginRules.CallbackPath, StringComparison.Ordinal)) return false;
        // The raw text must end with the path itself (no encoded variants, no trailing slash).
        if (!text.EndsWith(ExternalLoginRules.CallbackPath, StringComparison.Ordinal)) return false;
        normalized = text;
        return true;
    }

    /// <summary>客户端 ID：1–255 个可见 ASCII 字符。</summary>
    /// <param name="value">客户端 ID。</param>
    public static bool IsValidClientId(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= MaxClientIdLength && value.All(c => c is > ' ' and < '\u007f');

    /// <summary>客户端密钥：1–512 个可见 ASCII 字符。</summary>
    /// <param name="value">客户端密钥。</param>
    public static bool IsValidClientSecret(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= MaxClientSecretLength && value.All(c => c is > ' ' and < '\u007f');

    /// <summary>密钥提示：长度不超过 4 时只显示 ****，否则 '****' + 末 4 位。</summary>
    /// <param name="secret">密钥。</param>
    public static string CredentialHint(string secret) => secret.Length <= 4 ? "****" : $"****{secret[^4..]}";

    /// <summary>主机是否为 localhost 或 127.0.0.1（允许 http 的本机地址）。</summary>
    /// <param name="host">主机名。</param>
    public static bool IsLoopbackHost(string host)
        => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
}
