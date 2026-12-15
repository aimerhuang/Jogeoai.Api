namespace Jogeoai.Domain;

/// <summary>
/// 谷歌登录相关的稳定错误码（design §5）。登录流程里的错误码出现在跳转地址的 <c>authError</c>（登录页）或 <c>google</c>（账号与安全页）
/// 查询参数里，由前端映射成中文提示；绑定、解绑与后台接口的错误码出现在 JSON 错误体里。
/// </summary>
public static class ExternalLoginCodes
{
    /// <summary>谷歌登录未启用或配置不完整（开关关闭、缺少客户端 ID / 密钥 / 回调地址、回调地址不合法），或暂时连不上谷歌。</summary>
    public const string Unavailable = "GOOGLE_LOGIN_UNAVAILABLE";

    /// <summary>授权流程无效：已过期（10 分钟）、已使用、不是在本浏览器发起，或绑定时登录状态已变化。</summary>
    public const string Expired = "GOOGLE_LOGIN_EXPIRED";

    /// <summary>用户在谷歌授权页取消了授权（或谷歌返回了其他错误）。</summary>
    public const string Cancelled = "GOOGLE_LOGIN_CANCELLED";

    /// <summary>向谷歌兑换令牌失败，或谷歌返回的身份令牌没有通过校验。</summary>
    public const string Failed = "GOOGLE_LOGIN_FAILED";

    /// <summary>谷歌账号没有已验证的邮箱：不能用它注册或自动关联，请改用邮箱注册。</summary>
    public const string EmailUnverified = "GOOGLE_EMAIL_UNVERIFIED";

    /// <summary>同邮箱的账号是系统管理员：不自动关联，请先用密码登录，再到账号设置里绑定谷歌账号。</summary>
    public const string AdminLinkRequired = "GOOGLE_ADMIN_LINK_REQUIRED";

    /// <summary>账号已被禁用或尚未激活，不能登录。</summary>
    public const string AccountUnavailable = "ACCOUNT_UNAVAILABLE";

    /// <summary>绑定时这个谷歌账号已经绑定到另一个用户。</summary>
    public const string AlreadyLinkedOther = "GOOGLE_ALREADY_LINKED_OTHER";

    /// <summary>当前账号已经绑定了谷歌账号（登录时：同邮箱的账号已绑定另一个谷歌账号，请用已绑定的谷歌账号登录）。</summary>
    public const string AlreadyLinked = "GOOGLE_ALREADY_LINKED";

    /// <summary>当前账号没有绑定谷歌账号（解绑时）。</summary>
    public const string NotLinked = "GOOGLE_NOT_LINKED";

    /// <summary>账号没有密码，解绑后将无法登录：请先通过「忘记密码」设置密码。</summary>
    public const string UnlinkRequiresPassword = "GOOGLE_UNLINK_REQUIRES_PASSWORD";

    /// <summary>迁移 085 尚未执行。</summary>
    public const string SchemaNotMigrated = "EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED";

    /// <summary>绑定成功（账号与安全页的 <c>google</c> 查询参数）。</summary>
    public const string Linked = "linked";
}

/// <summary>可用的第三方登录方式（匿名 <c>GET /api/v1/auth/providers</c>），前端据此决定是否显示「使用谷歌账号登录」按钮。</summary>
/// <param name="Google">谷歌登录。</param>
public sealed record AuthProvidersView(AuthProviderStatusView Google);

/// <summary>一种第三方登录方式的状态。</summary>
/// <param name="Enabled">是否可以发起登录：开关打开，且客户端 ID、密钥、回调地址都已配置并有效。</param>
public sealed record AuthProviderStatusView(bool Enabled);

/// <summary>发起绑定谷歌账号的结果：前端整页跳转到 <paramref name="AuthorizationUrl"/>。</summary>
/// <param name="AuthorizationUrl">谷歌授权页地址（含一次性的 state、nonce 与 PKCE 参数），10 分钟内有效，只能在当前浏览器使用一次。</param>
public sealed record GoogleLinkStartView(string AuthorizationUrl);

/// <summary>当前用户的谷歌账号绑定状态。</summary>
/// <param name="Linked">是否已绑定谷歌账号；迁移 085 未执行时为 false。</param>
/// <param name="Email">绑定时谷歌返回的邮箱（脱敏，如 a***@gmail.com）；未绑定时为空。</param>
public sealed record GoogleLinkView(bool Linked, string? Email)
{
    /// <summary>未绑定。</summary>
    public static GoogleLinkView NotLinked { get; } = new(false, null);
}

/// <summary>后台用户详情里的谷歌绑定信息。</summary>
/// <param name="Email">绑定时谷歌返回的邮箱（脱敏）。</param>
/// <param name="LinkedAt">绑定时间（UTC）。</param>
/// <param name="LastLoginAt">最近一次用谷歌登录的时间（UTC）；从未用谷歌登录时为空。</param>
public sealed record AdminUserGoogleLinkView(string? Email, DateTimeOffset LinkedAt, DateTimeOffset? LastLoginAt);

/// <summary>登录方式取值。</summary>
public static class LoginMethods
{
    /// <summary>邮箱 + 密码。</summary>
    public const string Password = "password";

    /// <summary>谷歌账号。</summary>
    public const string Google = "google";
}

/// <summary>谷歌登录配置不可用的一个原因。</summary>
/// <param name="Code">原因码：DISABLED、CLIENT_ID_MISSING、CLIENT_ID_INVALID、CLIENT_SECRET_MISSING、REDIRECT_URI_MISSING、REDIRECT_URI_INVALID。</param>
/// <param name="Message">中文说明。</param>
public sealed record GoogleLoginProblemView(string Code, string Message);

/// <summary>后台「登录方式」页面的谷歌登录配置（不含密钥）。</summary>
/// <param name="Saved">后台保存的值；后台从未保存时为空（全部取配置文件）。</param>
/// <param name="Effective">当前生效的值（后台值逐项覆盖配置文件），各实例最多 30 秒后一致。</param>
/// <param name="ExpectedCallbackPath">回调地址必须使用的路径：/api/v1/auth/google/callback。</param>
public sealed record GoogleLoginAdminView(GoogleLoginSavedView? Saved, GoogleLoginEffectiveView Effective, string ExpectedCallbackPath);

/// <summary>后台保存的谷歌登录配置（不含密钥）。</summary>
/// <param name="Enabled">开关。</param>
/// <param name="ClientId">客户端 ID；为空表示使用配置文件的值。</param>
/// <param name="CredentialHint">客户端密钥提示（'****' + 末 4 位）；为空表示后台没有保存密钥。</param>
/// <param name="RedirectUri">回调地址；为空表示使用配置文件的值。</param>
/// <param name="UpdatedAt">最后保存时间（UTC）。</param>
public sealed record GoogleLoginSavedView(bool Enabled, string? ClientId, string? CredentialHint, string? RedirectUri, DateTimeOffset UpdatedAt);

/// <summary>当前生效的谷歌登录配置（不含密钥）。来源取值：admin（后台）、config（配置文件）、none（两处都没有）。</summary>
/// <param name="Enabled">开关。</param>
/// <param name="EnabledSource">开关的来源：admin 或 config。</param>
/// <param name="ClientIdConfigured">是否有客户端 ID。</param>
/// <param name="ClientIdSource">客户端 ID 的来源。</param>
/// <param name="CredentialConfigured">是否有客户端密钥。</param>
/// <param name="CredentialSource">客户端密钥的来源。</param>
/// <param name="RedirectUri">生效的回调地址；两处都没有时为空。</param>
/// <param name="RedirectUriSource">回调地址的来源。</param>
/// <param name="Usable">是否可以发起登录（开关打开且三项齐全有效）。</param>
/// <param name="Problems">不可用的原因；可用时为空数组。</param>
public sealed record GoogleLoginEffectiveView(bool Enabled, string EnabledSource, bool ClientIdConfigured, string ClientIdSource,
    bool CredentialConfigured, string CredentialSource, string? RedirectUri, string RedirectUriSource, bool Usable,
    IReadOnlyList<GoogleLoginProblemView> Problems);

/// <summary>保存谷歌登录配置。各字段省略（null）表示保留原值；空字符串表示清除后台的值、回落到配置文件。</summary>
/// <param name="Enabled">开关；省略表示保留原值（后台从未保存时保留配置文件的当前值）。</param>
/// <param name="ClientId">客户端 ID，最长 255 个可见 ASCII 字符；不合法返回 400 INVALID_CLIENT_CREDENTIAL。</param>
/// <param name="RedirectUri">回调地址：绝对地址、不带查询和片段、路径为 /api/v1/auth/google/callback，除 localhost / 127.0.0.1 外必须是 https；不合法返回 400 INVALID_REDIRECT_URI。</param>
/// <param name="ClientSecret">客户端密钥（只写不读），最长 512 个可见 ASCII 字符；省略或 null 保留原值，空字符串清除；不合法返回 400 INVALID_CLIENT_CREDENTIAL。</param>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计；超长返回 400 INVALID_REASON。</param>
public sealed record GoogleLoginSettingsUpdateRequest(bool? Enabled = null, string? ClientId = null, string? RedirectUri = null,
    string? ClientSecret = null, string? Reason = null);
