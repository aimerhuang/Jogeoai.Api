using System.Security.Cryptography;
using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 邀请注册奖励的纯规则（无 IO；迁移 082）。2026-12-14 用户修订：前期以获客为主，每个通过邀请链接注册成功的新用户都给邀请方团队
/// 发放奖励，不限次数、不限邀请方套餐；防刷只看「新邮箱」（注册本身拒绝已注册邮箱）与「新 IP」（注册 IP 从未出现在任何会话中）。
/// 判定顺序：活动关闭 → 无法识别 IP → IP 不是新的。
/// </summary>
public static class ReferralRules
{
    /// <summary>迁移 082 未执行时「我的邀请」接口返回的错误码（503）。</summary>
    public const string SchemaNotMigratedCode = "REFERRAL_SCHEMA_NOT_MIGRATED";

    /// <summary>邀请码长度。</summary>
    public const int CodeLength = 8;

    // 去掉 0/O、1/I/L 等易混字符。
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>生成一个新的随机邀请码。</summary>
    public static string GenerateCode()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (var i = 0; i < chars.Length; i++) chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        return new string(chars);
    }

    /// <summary>规范化用户输入的邀请码（去空白与连字符、转大写）；格式不合法时返回空，调用方据此忽略邀请。</summary>
    /// <param name="value">原始输入。</param>
    public static string? NormalizeCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return null;
        var compact = new string(value.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        if (compact.Length is < 6 or > 16) return null;
        return compact.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9') ? compact : null;
    }

    /// <summary>邮箱脱敏：本地部分只保留首字符，域名保留，如 <c>a***@example.com</c>。</summary>
    /// <param name="email">原始邮箱。</param>
    public static string MaskEmail(string email)
    {
        var at = email.LastIndexOf('@');
        if (at <= 0) return "***";
        return $"{email[0]}***{email[at..]}";
    }

    /// <summary>邀请方团队此刻邀请新用户能否获奖（只有活动开关）；可获奖时返回空。</summary>
    /// <param name="rewardCredits">目录中的奖励积分（free_trial.referral_credits）。</param>
    public static ReferralReason? TenantIneligibility(decimal rewardCredits)
        => rewardCredits <= 0 ? ReferralReason.RewardDisabled : null;

    /// <summary>判定一次邀请注册是否发放；发放时返回空，否则返回第一个命中的原因。</summary>
    /// <param name="rewardCredits">目录中的奖励积分。</param>
    /// <param name="ipKnown">是否取得了被邀请人的注册 IP。</param>
    /// <param name="ipSeenBefore">该 IP 是否已出现在任何账号的会话中。</param>
    public static ReferralReason? Decide(decimal rewardCredits, bool ipKnown, bool ipSeenBefore)
        => TenantIneligibility(rewardCredits)
           ?? (!ipKnown ? ReferralReason.IpUnknown : ipSeenBefore ? ReferralReason.IpNotNew : null);

    /// <summary>原因的数据库 / 接口编码。</summary>
    /// <param name="reason">原因。</param>
    public static string ToCode(ReferralReason reason) => reason switch
    {
        ReferralReason.IpNotNew => "ip_not_new",
        ReferralReason.IpUnknown => "ip_unknown",
        ReferralReason.RewardDisabled => "reward_disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>从数据库编码解析原因；未知值返回空。</summary>
    /// <param name="code">数据库编码。</param>
    public static ReferralReason? ParseReason(string? code) => code switch
    {
        "ip_not_new" => ReferralReason.IpNotNew,
        "ip_unknown" => ReferralReason.IpUnknown,
        "reward_disabled" => ReferralReason.RewardDisabled,
        _ => null,
    };
}
