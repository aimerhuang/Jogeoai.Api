using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Application;

/// <summary>已登录用户修改密码的纯规则（无 IO）：频控主体、错误码与提示。</summary>
public static class PasswordChangeRules
{
    /// <summary>修改密码失败计数在 <c>auth_login_throttle.scope</c> 中的取值（迁移 084 放宽 CHECK 后才允许写入）。</summary>
    public const string ThrottleScope = "pwd_change";

    /// <summary>当前密码错误，或账号没有可用的密码（400）。</summary>
    public const string InvalidCurrentPasswordCode = "INVALID_CURRENT_PASSWORD";

    /// <summary>新密码与当前密码相同（400）。</summary>
    public const string PasswordUnchangedCode = "PASSWORD_UNCHANGED";

    /// <summary>校验当前密码之后、提交之前，密码已被其他请求修改（409）。</summary>
    public const string ChangedConcurrentlyCode = "PASSWORD_CHANGED_CONCURRENTLY";

    /// <summary>处于修改密码锁定期（429，附 Retry-After）。</summary>
    public const string RateLimitedCode = "RATE_LIMITED";

    /// <summary>当前密码错误时的提示。</summary>
    public const string InvalidCurrentPasswordMessage = "当前密码不正确。";

    /// <summary>锁定期内的提示。</summary>
    public const string RateLimitedMessage = "当前密码输错次数过多，请稍后再试。";

    /// <summary>频控计数主体：用户标识（<c>N</c> 格式，32 位小写 hex）的 SHA-256 小写 hex（64 字符）。库与日志都不保存邮箱。</summary>
    /// <param name="userId">用户标识。</param>
    public static string SubjectHash(Guid userId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToString("N")))).ToLowerInvariant();
}
