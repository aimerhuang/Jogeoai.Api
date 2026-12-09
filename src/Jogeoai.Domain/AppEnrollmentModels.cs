using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>采集终端授权码的用途。</summary>
public enum AppEnrollmentPurpose
{
    /// <summary>首次激活。</summary>
    [JsonStringEnumMemberName("enroll")] Enroll,
    /// <summary>为已激活终端重新签发凭证。</summary>
    [JsonStringEnumMemberName("reauthorize")] Reauthorize,
}

/// <summary>采集终端授权码的状态。</summary>
public enum AppEnrollmentCodeStatus
{
    /// <summary>未使用且仍然有效。</summary>
    [JsonStringEnumMemberName("unused")] Unused,
    /// <summary>已经激活过。</summary>
    [JsonStringEnumMemberName("used")] Used,
    /// <summary>未使用且已经过期。</summary>
    [JsonStringEnumMemberName("expired")] Expired,
    /// <summary>已撤销。</summary>
    [JsonStringEnumMemberName("revoked")] Revoked,
}

/// <summary>采集终端短码的生成、输入规范化与有效性规则。</summary>
public static class AppEnrollmentRules
{
    /// <summary>授权码使用的 32 个字符，每个字符携带 5 位随机数。</summary>
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>创建有 75 位随机数的授权码原值。</summary>
    public static string NewCode() => RandomNumberGenerator.GetString(Alphabet, 15);

    /// <summary>分三段显示已规范化的授权码。</summary>
    public static string Format(string normalized) => $"{normalized[..5]}-{normalized[5..10]}-{normalized[10..]}";

    /// <summary>去掉分隔符、规范化易混字符。长度或字符不合法时返回空值。</summary>
    public static string? Normalize(string? input)
    {
        Span<char> code = stackalloc char[15];
        var length = 0;
        foreach (var c in input ?? string.Empty)
        {
            if (char.IsWhiteSpace(c) || c == '-') continue;
            if (!char.IsAscii(c) || length == code.Length) return null;
            var normalized = char.ToUpperInvariant(c) switch { 'O' => '0', 'I' or 'L' => '1', var value => value };
            if (!Alphabet.Contains(normalized)) return null;
            code[length++] = normalized;
        }
        return length == code.Length ? new string(code) : null;
    }

    /// <summary>有效期是否是支持的分钟数。</summary>
    public static bool TtlValid(int minutes) => minutes is 10 or 30 or 120 or 1440;

    /// <summary>去除首尾空白后的名称是否在允许长度内。</summary>
    public static bool NameValid(string? name) => name?.Trim() is { Length: >= 1 and <= 64 };

    /// <summary>安装标识须为 16–64 个 ASCII 字母、数字、连字符或下划线，区分大小写。</summary>
    public static bool InstallationIdValid(string? id) => id is { Length: >= 16 and <= 64 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>检查激活参数。错误响应不含任何输入值。</summary>
    public static void ValidateActivation(AppActivationRequest request)
    {
        if (Normalize(request.Code) is null || !InstallationIdValid(request.InstallationId)
            || request.Hostname?.Length > 128 || request.CollectorBuildRevision?.Length > 128)
            throw new CollectorStoreException("INVALID_REQUEST", "授权码、安装标识、主机名或采集端版本格式不正确。", 400);
    }
}

/// <summary>为新的采集终端生成授权码。</summary>
/// <param name="Name">全局唯一的终端名称，1–64 个字符。</param>
/// <param name="MaxDevices">模拟器配额，1–64，默认 4。</param>
/// <param name="TtlMinutes">有效期分钟数，可选 10、30、120、1440，默认 30。</param>
/// <param name="Note">备注，最多 255 个字符。</param>
public sealed record AppEnrollRequest(string? Name, int MaxDevices = 4, int TtlMinutes = 30, string? Note = null);

/// <summary>为已有终端重新生成授权码。</summary>
/// <param name="TtlMinutes">有效期分钟数，可选 10、30、120、1440，默认 30。</param>
/// <param name="Note">备注，最多 255 个字符。</param>
public sealed record AppReauthorizeRequest(int TtlMinutes = 30, string? Note = null);

/// <summary>用授权码激活当前安装并换取终端凭证。</summary>
/// <param name="Code">管理员生成的短期授权码。</param>
/// <param name="InstallationId">此安装持久保存的随机标识，区分大小写。</param>
/// <param name="Hostname">采集电脑的主机名，最多 128 个字符。</param>
/// <param name="CollectorBuildRevision">采集端构建版本，最多 128 个字符。</param>
public sealed record AppActivationRequest(string? Code, string? InstallationId, string? Hostname = null, string? CollectorBuildRevision = null);

/// <summary>激活的结果，凭证明文只在此响应里返回。</summary>
/// <param name="NodeId">终端标识。</param>
/// <param name="Name">终端名称，老终端没有名称时返回标识。</param>
/// <param name="Token">新签发的终端凭证明文。</param>
/// <param name="MaxDevices">模拟器配额。</param>
/// <param name="ServerTime">服务器激活时刻（UTC，毫秒）。</param>
public sealed record AppActivationResult(string NodeId, string Name, string Token, int MaxDevices, string ServerTime)
{
    /// <summary>当前的心跳间隔与网页探测间隔；未执行迁移 068 时为默认值 60 / 120。</summary>
    public CollectorRuntimeIntervals Runtime { get; init; } = CollectorRuntimeIntervals.Default;
}

/// <summary>生成授权码的结果，仅本次显示明文。</summary>
/// <param name="Id">授权码记录标识。</param>
/// <param name="Code">三段式授权码明文。</param>
/// <param name="NodeId">终端标识。</param>
/// <param name="Name">终端名称，老终端没有名称时返回标识。</param>
/// <param name="Purpose">首次激活或重新授权。</param>
/// <param name="MaxDevices">模拟器配额。</param>
/// <param name="ExpiresAt">到期时间（UTC）。</param>
/// <param name="CreatedAt">签发时间（UTC）。</param>
public sealed record AppEnrollmentReveal(Guid Id, string Code, string NodeId, string Name, AppEnrollmentPurpose Purpose,
    int MaxDevices, string ExpiresAt, string CreatedAt);

/// <summary>授权码审计记录，不包含明文与摘要。</summary>
/// <param name="Id">授权码记录标识。</param>
/// <param name="NodeId">终端标识。</param>
/// <param name="NodeName">终端名称。</param>
/// <param name="Purpose">用途。</param>
/// <param name="Status">记录状态。</param>
/// <param name="Note">备注。</param>
/// <param name="ExpiresAt">到期时间（UTC）。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="CreatedBy">创建人姓名或邮箱。</param>
/// <param name="UsedAt">最近使用时间（UTC）。</param>
/// <param name="UsedIp">最近使用时的来源地址。</param>
/// <param name="RevokedAt">撤销时间（UTC）。</param>
public sealed record AppEnrollmentCodeView(Guid Id, string NodeId, string? NodeName, AppEnrollmentPurpose Purpose,
    AppEnrollmentCodeStatus Status, string? Note, string ExpiresAt, string CreatedAt, string? CreatedBy,
    string? UsedAt, string? UsedIp, string? RevokedAt);

/// <summary>撤销授权码的结果。</summary>
/// <param name="Changed">是否撤销了仍可使用的授权码。</param>
/// <param name="Code">操作之后的授权码记录。</param>
public sealed record AppEnrollmentMutation(bool Changed, AppEnrollmentCodeView Code);
