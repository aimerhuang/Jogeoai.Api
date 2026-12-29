using System.Security.Cryptography;
using System.Text;
using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>授权流程的用途。</summary>
public enum ExternalLoginIntent
{
    /// <summary>登录或注册（匿名发起）。</summary>
    Login,

    /// <summary>已登录用户绑定谷歌账号。</summary>
    Link,
}

/// <summary>账号匹配时读到的一个用户（已在事务内加锁）。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Status">账号状态：active / disabled / pending。</param>
/// <param name="IsSystemAdmin">是否为系统管理员。</param>
/// <param name="LinkedSubject">该用户已绑定的谷歌 sub；未绑定时为空。</param>
public sealed record ExternalAccountState(Guid UserId, string Status, bool IsSystemAdmin, string? LinkedSubject);

/// <summary><see cref="ExternalLoginRules.Decide"/> 的输入：一次回调里与判定有关的全部事实。</summary>
/// <param name="Intent">流程用途。</param>
/// <param name="Subject">谷歌 sub。</param>
/// <param name="EmailVerified">谷歌返回的 email_verified 是否为 true。</param>
/// <param name="HasEmail">谷歌是否返回了可规范化的邮箱。</param>
/// <param name="LinkedUser">已绑定该 sub 的用户；没有时为空。</param>
/// <param name="EmailUser">规范化邮箱相同的用户（只在登录用途且 sub 未绑定时读取）；没有时为空。</param>
/// <param name="FlowUserId">绑定流程发起时的用户（流程行的 user_id）。</param>
/// <param name="SessionUserId">回调请求所带会话的用户；没有会话时为空。</param>
/// <param name="CurrentUser">绑定用途下流程用户的当前状态；读不到时为空。</param>
public sealed record ExternalLoginFacts(ExternalLoginIntent Intent, string Subject, bool EmailVerified, bool HasEmail,
    ExternalAccountState? LinkedUser, ExternalAccountState? EmailUser, Guid? FlowUserId = null, Guid? SessionUserId = null,
    ExternalAccountState? CurrentUser = null);

/// <summary>判定结果的动作。</summary>
public enum ExternalLoginAction
{
    /// <summary>登录已绑定（或已与该 sub 绑定）的用户。</summary>
    SignIn,

    /// <summary>自动绑定同邮箱的普通用户并登录。</summary>
    LinkAndSignIn,

    /// <summary>新建账号、绑定并登录。</summary>
    CreateAndSignIn,

    /// <summary>把谷歌账号绑定到当前登录用户（不新建会话）。</summary>
    Link,

    /// <summary>拒绝，见错误码。</summary>
    Reject,
}

/// <summary>账号匹配的判定结果。</summary>
/// <param name="Action">动作。</param>
/// <param name="UserId">目标用户（新建账号与拒绝时为空）。</param>
/// <param name="ErrorCode">拒绝时的错误码（<see cref="ExternalLoginCodes"/>）。</param>
public sealed record ExternalLoginDecision(ExternalLoginAction Action, Guid? UserId = null, string? ErrorCode = null)
{
    internal static ExternalLoginDecision Reject(string code) => new(ExternalLoginAction.Reject, null, code);
}

/// <summary>
/// 谷歌登录的纯规则（design §6 / §7，无 IO）：账号匹配判定、回跳地址校验、占位密码、邮箱脱敏、显示名称与哈希。
/// Store 只负责读、加锁和执行这里的决定。
/// </summary>
public static class ExternalLoginRules
{
    /// <summary>提供方标识：谷歌。</summary>
    public const string GoogleProvider = "google";

    /// <summary>
    /// 没有密码的账号（只用谷歌注册）存入 <c>auth_users.password_hash</c> 的占位值。不是 PBKDF2 格式，任何密码都不会通过校验；
    /// 自助重置密码会把它替换成真实哈希。
    /// </summary>
    public const string PlaceholderPasswordHash = "!external-only";

    /// <summary>回调路径；后台与配置文件里的回调地址必须使用它。</summary>
    public const string CallbackPath = "/api/v1/auth/google/callback";

    /// <summary>浏览器绑定 Cookie 的名称（HttpOnly、SameSite=Lax、Path=/api/v1/auth/google、10 分钟）。</summary>
    public const string FlowCookieName = "jogeoai_oauth";

    /// <summary>浏览器绑定 Cookie 的路径。</summary>
    public const string FlowCookiePath = "/api/v1/auth/google";

    /// <summary>授权流程有效期。</summary>
    public static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    /// <summary>邀请码保存的最大长度（只截断，注册时再按 082 规则校验）。</summary>
    public const int MaxInviteCodeLength = 64;

    /// <summary>回跳路径最大长度。</summary>
    public const int MaxReturnToLength = 512;

    /// <summary>新注册账号的落点。</summary>
    public const string NewAccountLanding = "/onboarding";

    /// <summary>引导没有完成时也能打开的页面：新账号从这里来的，先回到原处。官网诊断结果登录后才显示全部内容。</summary>
    private const string SiteCheckPage = "/site-check";

    /// <summary>已有账号缺省的落点。</summary>
    public const string DefaultLanding = "/overview";

    /// <summary>登录失败的落点（附 <c>?authError=代码</c>）。</summary>
    public const string LoginPage = "/login";

    /// <summary>绑定流程的落点（附 <c>?google=代码</c>）。</summary>
    public const string SecurityPage = "/account/security";

    private static readonly string[] ForbiddenReturnPaths = ["/login", "/register", "/forgot-password", "/reset-password", "/session-unavailable"];

    /// <summary>密码哈希是否为可用的 PBKDF2 格式（是否有密码）。占位值与任何非 PBKDF2 值都视为没有密码。</summary>
    /// <param name="passwordHash">auth_users.password_hash。</param>
    public static bool HasPassword(string? passwordHash)
        => passwordHash is not null && passwordHash.StartsWith("pbkdf2-sha256$", StringComparison.Ordinal);

    /// <summary>
    /// 账号匹配判定（design §6）。登录用途：sub 已绑定 → 该用户 active 则登录，否则 ACCOUNT_UNAVAILABLE；未绑定时 email_verified 不为 true
    /// 或没有邮箱 → GOOGLE_EMAIL_UNVERIFIED；同邮箱用户不是 active → ACCOUNT_UNAVAILABLE，是系统管理员 → GOOGLE_ADMIN_LINK_REQUIRED，
    /// 已绑定同一个 sub → 登录，已绑定另一个谷歌账号 → GOOGLE_ALREADY_LINKED，否则自动绑定并登录；没有同邮箱用户 → 新建账号。
    /// 绑定用途：回调会话必须是发起绑定的用户且 active，否则 GOOGLE_LOGIN_EXPIRED；sub 已属于别人 → GOOGLE_ALREADY_LINKED_OTHER；
    /// 当前用户已绑定 → GOOGLE_ALREADY_LINKED；不要求 email_verified。
    /// </summary>
    /// <param name="facts">判定所需的事实。</param>
    public static ExternalLoginDecision Decide(ExternalLoginFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Intent == ExternalLoginIntent.Link)
        {
            if (facts.FlowUserId is not { } flowUser || facts.SessionUserId != flowUser || facts.CurrentUser is not { } current
                || current.UserId != flowUser || current.Status != "active")
                return ExternalLoginDecision.Reject(ExternalLoginCodes.Expired);
            if (facts.LinkedUser is { } owner)
                return ExternalLoginDecision.Reject(owner.UserId == current.UserId ? ExternalLoginCodes.AlreadyLinked : ExternalLoginCodes.AlreadyLinkedOther);
            if (current.LinkedSubject is not null) return ExternalLoginDecision.Reject(ExternalLoginCodes.AlreadyLinked);
            return new ExternalLoginDecision(ExternalLoginAction.Link, current.UserId);
        }

        if (facts.LinkedUser is { } linked)
            return linked.Status == "active"
                ? new ExternalLoginDecision(ExternalLoginAction.SignIn, linked.UserId)
                : ExternalLoginDecision.Reject(ExternalLoginCodes.AccountUnavailable);
        if (!facts.EmailVerified || !facts.HasEmail) return ExternalLoginDecision.Reject(ExternalLoginCodes.EmailUnverified);
        if (facts.EmailUser is not { } byEmail) return new ExternalLoginDecision(ExternalLoginAction.CreateAndSignIn);
        if (byEmail.Status != "active") return ExternalLoginDecision.Reject(ExternalLoginCodes.AccountUnavailable);
        if (byEmail.IsSystemAdmin) return ExternalLoginDecision.Reject(ExternalLoginCodes.AdminLinkRequired);
        if (byEmail.LinkedSubject is { } subject)
            return string.Equals(subject, facts.Subject, StringComparison.Ordinal)
                ? new ExternalLoginDecision(ExternalLoginAction.SignIn, byEmail.UserId)
                : ExternalLoginDecision.Reject(ExternalLoginCodes.AlreadyLinked);
        return new ExternalLoginDecision(ExternalLoginAction.LinkAndSignIn, byEmail.UserId);
    }

    /// <summary>
    /// 回跳路径校验（design §7，与前端 safeRedirect 一致）：只接受以单个 <c>/</c> 开头、不以 <c>//</c> 开头、不含 <c>\</c>、控制字符与空白、
    /// 长度不超过 512 的相对路径，且路径部分不是登录、注册、忘记密码、重置密码或会话不可用页。不合法时返回空（当作没有传）。
    /// </summary>
    /// <param name="value">前端传入的回跳路径。</param>
    public static string? SafeReturnTo(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxReturnToLength) return null;
        if (value[0] != '/' || value.StartsWith("//", StringComparison.Ordinal)) return null;
        if (value.Any(c => c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))) return null;
        var end = value.IndexOfAny(['?', '#']);
        var path = (end < 0 ? value : value[..end]).TrimEnd('/');
        if (path.Length == 0) path = "/";
        foreach (var forbidden in ForbiddenReturnPaths)
            if (string.Equals(path, forbidden, StringComparison.OrdinalIgnoreCase)) return null;
        return value;
    }

    /// <summary>新账号的落点：从官网诊断结果来的回到那份结果，其余进入引导（其他页面在引导完成前打不开）。</summary>
    /// <param name="returnTo">前端传入的回跳路径。</param>
    public static string NewAccountReturnTo(string? returnTo) =>
        SafeReturnTo(returnTo) is { } path && path.Split('?', '#')[0] == SiteCheckPage ? path : NewAccountLanding;

    /// <summary>邀请码按长度截断保存（去首尾空白，空串为空）；是否有效在注册时按 082 规则判断。</summary>
    /// <param name="value">原始邀请码。</param>
    public static string? TruncateInviteCode(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)) return null;
        return text.Length <= MaxInviteCodeLength ? text : text[..MaxInviteCodeLength];
    }

    /// <summary>邮箱脱敏：保留本地部分首字符与完整域名，如 <c>a***@gmail.com</c>；无法解析时返回 <c>***</c>。</summary>
    /// <param name="email">邮箱。</param>
    public static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1) return "***";
        return $"{email[0]}***{email[at..]}";
    }

    /// <summary>
    /// 新账号的显示名称：谷歌返回的 name 去首尾空白、去控制字符、NFKC 后为 1–200 字符时使用，否则用邮箱 @ 之前的部分（最多 200 字符）。
    /// </summary>
    /// <param name="name">谷歌返回的 name。</param>
    /// <param name="email">规范化邮箱。</param>
    public static string DisplayName(string? name, string email)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim().Normalize(NormalizationForm.FormKC).Trim();
                if (cleaned.Length is >= 1 and <= 200) return cleaned;
            }
            catch (ArgumentException)
            {
                // Invalid Unicode: fall back to the email prefix.
            }
        }
        var prefix = email[..Math.Max(1, email.IndexOf('@'))].Normalize(NormalizationForm.FormKC);
        return prefix.Length <= 200 ? prefix : prefix[..200];
    }

    /// <summary>小写十六进制 SHA-256（state、nonce、浏览器绑定值入库前的哈希）。</summary>
    /// <param name="value">原值。</param>
    public static string Sha256Hex(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>PKCE S256：<c>BASE64URL(SHA-256(code_verifier))</c>。</summary>
    /// <param name="codeVerifier">code_verifier。</param>
    public static string CodeChallenge(string codeVerifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

    /// <summary>32 字节随机值的 base64url（无填充，43 字符）。</summary>
    public static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>两个十六进制哈希的常量时间比较。</summary>
    /// <param name="left">哈希 1。</param>
    /// <param name="right">哈希 2。</param>
    public static bool HashEquals(string? left, string? right)
        => left is not null && right is not null && left.Length == right.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
