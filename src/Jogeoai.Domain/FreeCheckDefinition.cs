using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>免费体检内部租户、提问模板和报告令牌的固定契约。</summary>
public static class FreeCheckDefinition
{
    /// <summary>记录全部免费体检及积分流水的专用租户，种子见迁移 059。</summary>
    public static readonly Guid TenantId = Guid.Parse("e01a0590-0000-4000-8000-000000000059");

    /// <summary>本次使用的固定提问模板版本。</summary>
    public const string TemplateVersion = "free-check-prompts-v1";

    /// <summary>每份体检的固定提问个数。</summary>
    public const int QuestionCount = 3;

    /// <summary>
    /// 免费体检实测的平台：豆包、DeepSeek、腾讯元宝（用户 2026-12-25 决定）。实际参与的平台仍受 App 入口、暂停与模型开关控制；
    /// 某个平台不可用时用其余平台，不拿别的平台顶替。只影响新建的体检，已有报告的平台取自当时的任务。
    /// </summary>
    public static IReadOnlySet<string> EligibleEngines { get; } = new[]
    {
        "doubao", "deepseek", "tencent_yuanbao",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>生成 256 位随机值的小写十六进制表示。</summary>
    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>计算报告令牌原文的 SHA-256 小写十六进制摘要。</summary>
    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>检查令牌是否为服务端签发的格式。</summary>
    public static bool IsToken(string? token) => token is { Length: 64 } && token.All(char.IsAsciiHexDigitLower);
}

/// <summary>体检参数不合规，携带用于表单提示的字段名。</summary>
/// <param name="field">出错的请求字段。</param><param name="message">安全的中文校验提示。</param>
public sealed class FreeCheckInputException(string field, string message)
    : CollectorStoreException("INVALID_FREE_CHECK_REQUEST", message, 400)
{
    /// <summary>出错字段的 JSON 名称。</summary>
    public string Field { get; } = field;
}

/// <summary>体检日配额已经耗尽。</summary>
/// <param name="code">区分全站或单一来源的错误码。</param><param name="message">中文提示。</param>
/// <param name="retryAfterSeconds">距下一配额日的秒数。</param>
public sealed class FreeCheckLimitException(string code, string message, int retryAfterSeconds)
    : CollectorStoreException(code, message, 429)
{
    /// <summary>距允许再次尝试的秒数。</summary>
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}
