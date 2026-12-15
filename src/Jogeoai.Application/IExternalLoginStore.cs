using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 谷歌登录的持久化合同（迁移 085）：授权流程行的创建与一次性取出、回调后的账号匹配（单个事务）、解绑与绑定状态读取。
/// 不做任何 HTTP 调用；HTTP 调用由 <see cref="IGoogleOidcClient"/> 在不持有连接时完成。085 未执行时写入方法抛出
/// 503 <see cref="ExternalLoginCodes.SchemaNotMigrated"/>，读取方法按未绑定处理。
/// </summary>
public interface IExternalLoginStore
{
    /// <summary>
    /// 创建一次授权流程：生成 state、nonce、code_verifier 与浏览器绑定值（各 32 字节随机），只把哈希（与 code_verifier）写库，
    /// 同时记下本次使用的回调地址；顺带删除过期超过 1 天的流程行（最多 200 行）。绑定用途下当前用户已绑定时抛出 409 GOOGLE_ALREADY_LINKED。
    /// </summary>
    /// <param name="request">流程参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<OAuthFlowStart> StartFlowAsync(OAuthFlowRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按 state 与浏览器绑定值原子地取出并标记已使用（条件更新 consumed_at）：未过期、未使用且浏览器绑定值相符时返回流程，否则返回空。
    /// 浏览器绑定值不符时不消耗该流程。
    /// </summary>
    /// <param name="state">回调地址里的 state。</param>
    /// <param name="browserBinding">浏览器绑定 Cookie 的值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<OAuthFlow?> ConsumeFlowAsync(string state, string? browserBinding, CancellationToken cancellationToken = default);

    /// <summary>按 design §6 在一个事务里完成账号匹配：登录、自动绑定、新建账号或绑定到当前用户；提交后发送绑定通知（失败只记日志）。</summary>
    /// <param name="flow">已取出的流程。</param>
    /// <param name="claims">校验通过的谷歌身份。</param>
    /// <param name="sessionUserId">回调请求所带会话的用户（绑定用途要求等于流程用户）。</param>
    /// <param name="metadata">回调请求的客户端信息（新会话与邀请奖励的「新 IP」判断）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ExternalLoginResult> CompleteAsync(OAuthFlow flow, GoogleIdentityClaims claims, Guid? sessionUserId, SessionMetadata metadata,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 解绑当前用户的谷歌账号：没有绑定 404 GOOGLE_NOT_LINKED；没有密码 409 GOOGLE_UNLINK_REQUIRES_PASSWORD；提交后发送通知（失败只记日志）。
    /// </summary>
    /// <param name="userId">当前用户。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task UnlinkAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>读取用户的谷歌绑定状态（邮箱脱敏）；085 未执行时为未绑定。</summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<GoogleLinkView> GetLinkAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>创建授权流程的参数。</summary>
/// <param name="Intent">用途。</param>
/// <param name="UserId">绑定用途下发起绑定的用户；登录用途为空。</param>
/// <param name="RedirectUri">本次使用的回调地址（生效配置的值），兑换令牌时必须使用同一个值。</param>
/// <param name="ReturnTo">已校验的回跳路径。</param>
/// <param name="InviteCode">截断后的邀请码。</param>
/// <param name="ClientIp">发起请求的客户端 IP（只用于日志对照）。</param>
public sealed record OAuthFlowRequest(ExternalLoginIntent Intent, Guid? UserId, string RedirectUri, string? ReturnTo, string? InviteCode,
    string? ClientIp);

/// <summary>新建流程交给调用方的一次性值。只出现在跳转地址与 Cookie 里，不得写日志。</summary>
/// <param name="State">state 明文。</param>
/// <param name="Nonce">nonce 明文。</param>
/// <param name="CodeChallenge">PKCE code_challenge（S256）。</param>
/// <param name="BrowserBinding">浏览器绑定 Cookie 的值。</param>
/// <param name="ExpiresAt">流程过期时间。</param>
public sealed record OAuthFlowStart(string State, string Nonce, string CodeChallenge, string BrowserBinding, DateTimeOffset ExpiresAt)
{
    /// <summary>不含一次性值的文本形式。</summary>
    public override string ToString() => $"OAuthFlowStart {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>取出的授权流程。code_verifier 只用于兑换令牌，不得写日志。</summary>
/// <param name="FlowId">流程标识。</param>
/// <param name="Intent">用途。</param>
/// <param name="UserId">绑定用途下发起绑定的用户。</param>
/// <param name="NonceHash">nonce 的 SHA-256。</param>
/// <param name="CodeVerifier">PKCE code_verifier。</param>
/// <param name="RedirectUri">发起时使用的回调地址。</param>
/// <param name="ReturnTo">回跳路径。</param>
/// <param name="InviteCode">邀请码。</param>
public sealed record OAuthFlow(Guid FlowId, ExternalLoginIntent Intent, Guid? UserId, string NonceHash, string CodeVerifier, string RedirectUri,
    string? ReturnTo, string? InviteCode)
{
    /// <summary>不含 code_verifier 与哈希的文本形式。</summary>
    public override string ToString() => $"OAuthFlow {{ FlowId = {FlowId}, Intent = {Intent} }}";
}

/// <summary>校验通过的谷歌身份（id_token 的声明）。</summary>
/// <param name="Subject">谷歌 sub。</param>
/// <param name="Email">邮箱。</param>
/// <param name="EmailVerified">email_verified 是否为 true。</param>
/// <param name="Name">显示名称。</param>
public sealed record GoogleIdentityClaims(string Subject, string? Email, bool EmailVerified, string? Name)
{
    /// <summary>不含 sub 与邮箱的文本形式。</summary>
    public override string ToString() => $"GoogleIdentityClaims {{ EmailVerified = {EmailVerified} }}";
}

/// <summary>账号匹配的结果。</summary>
/// <param name="Action">执行的动作；<see cref="ExternalLoginAction.Reject"/> 时见 <paramref name="ErrorCode"/>。</param>
/// <param name="ErrorCode">拒绝时的错误码。</param>
/// <param name="Session">登录类动作新建的会话（含令牌，只写进 Cookie）；绑定与拒绝时为空。</param>
/// <param name="UserId">涉及的用户。</param>
public sealed record ExternalLoginResult(ExternalLoginAction Action, string? ErrorCode, AuthSessionView? Session, Guid? UserId)
{
    /// <summary>不含会话令牌的文本形式。</summary>
    public override string ToString() => $"ExternalLoginResult {{ Action = {Action}, ErrorCode = {ErrorCode} }}";
}

/// <summary>后台「登录方式」的读写，以及登录流程读取生效配置的唯一入口（design §8）。</summary>
public interface IGoogleLoginSettingsStore
{
    /// <summary>当前生效的配置：进程内缓存 30 秒，本进程保存后立即失效；085 未执行或没有后台行时全部取配置文件。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<GoogleLoginSettings> CurrentAsync(CancellationToken cancellationToken = default);

    /// <summary>后台页面的保存值与生效值（不含密钥）；085 未执行时抛出 503 EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<GoogleLoginAdminView> GetAdminAsync(CancellationToken cancellationToken = default);

    /// <summary>保存后台配置并在同一事务写审计（无变化不写）；保存后使本进程的缓存失效。</summary>
    /// <param name="request">保存请求。</param>
    /// <param name="actor">操作人。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<GoogleLoginAdminView> SaveAsync(GoogleLoginSettingsUpdateRequest request, AdminActor actor, CancellationToken cancellationToken = default);
}

/// <summary>
/// 谷歌 OpenID Connect 客户端（design §5.2–§5.4）：读取发现文档拼授权地址、向令牌端点兑换授权码、完整校验 id_token。
/// 只做 HTTP，不读写数据库；失败抛出 <see cref="GoogleOidcException"/>。授权码、令牌、state、nonce、code_verifier 与密钥都不写日志。
/// </summary>
public interface IGoogleOidcClient
{
    /// <summary>拼出谷歌授权页地址（response_type=code、scope=openid email profile、S256、prompt=select_account）。</summary>
    /// <param name="settings">生效配置。</param>
    /// <param name="redirectUri">回调地址。</param>
    /// <param name="state">state 明文。</param>
    /// <param name="nonce">nonce 明文。</param>
    /// <param name="codeChallenge">PKCE code_challenge。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<string> BuildAuthorizationUrlAsync(GoogleLoginSettings settings, string redirectUri, string state, string nonce, string codeChallenge,
        CancellationToken cancellationToken = default);

    /// <summary>兑换授权码并校验 id_token（签名、iss、aud、exp、nonce）；返回其中的身份声明。谷歌的 access_token 兑换后即丢弃。</summary>
    /// <param name="settings">生效配置（客户端 ID 与密钥）。</param>
    /// <param name="code">授权码。</param>
    /// <param name="codeVerifier">PKCE code_verifier。</param>
    /// <param name="redirectUri">发起时使用的回调地址。</param>
    /// <param name="expectedNonceHash">流程行里的 nonce 哈希。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<GoogleIdentityClaims> RedeemAsync(GoogleLoginSettings settings, string code, string codeVerifier, string redirectUri,
        string expectedNonceHash, CancellationToken cancellationToken = default);
}

/// <summary>谷歌 OIDC 调用失败。<see cref="Reason"/> 是可以写日志的固定原因码，不含任何令牌内容。</summary>
/// <param name="reason">原因码，如 discovery_failed、token_endpoint_failed、signature_invalid、nonce_mismatch。</param>
/// <param name="unavailable">是否为「连不上谷歌」（发现文档 / JWKS 拉取失败）。</param>
public sealed class GoogleOidcException(string reason, bool unavailable = false) : Exception($"Google OIDC failed: {reason}")
{
    /// <summary>原因码。</summary>
    public string Reason { get; } = reason;

    /// <summary>是否为发现文档或 JWKS 拉取失败。</summary>
    public bool Unavailable { get; } = unavailable;
}

/// <summary>谷歌账号绑定与解绑的通知邮件（发送失败由调用方只记日志，不影响结果）。</summary>
public interface IExternalIdentityEmailSender
{
    /// <summary>向注册邮箱发送「已绑定谷歌账号」通知。</summary>
    /// <param name="email">收件邮箱（用户的注册邮箱）。</param>
    /// <param name="linkedAt">绑定时间（UTC），正文按北京时间显示。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendGoogleLinkedAsync(string email, DateTimeOffset linkedAt, CancellationToken cancellationToken = default);

    /// <summary>向注册邮箱发送「已解绑谷歌账号」通知。</summary>
    /// <param name="email">收件邮箱（用户的注册邮箱）。</param>
    /// <param name="unlinkedAt">解绑时间（UTC），正文按北京时间显示。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendGoogleUnlinkedAsync(string email, DateTimeOffset unlinkedAt, CancellationToken cancellationToken = default);
}
