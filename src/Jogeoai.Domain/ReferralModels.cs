using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>邀请记录的奖励状态。</summary>
public enum ReferralStatus
{
    /// <summary>已向邀请方团队发放奖励积分。</summary>
    [JsonStringEnumMemberName("rewarded")] Rewarded,
    /// <summary>已记录邀请关系，但按规则未发放奖励（原因见 reason）。</summary>
    [JsonStringEnumMemberName("not_rewarded")] NotRewarded,
}

/// <summary>邀请未发放奖励、或当前团队不可获奖的原因。</summary>
public enum ReferralReason
{
    /// <summary>被邀请人的注册 IP 此前已在本平台出现过（不是新 IP）。仅出现在邀请记录中。</summary>
    [JsonStringEnumMemberName("ip_not_new")] IpNotNew,
    /// <summary>未能取得被邀请人的注册 IP，无法确认是新 IP。仅出现在邀请记录中。</summary>
    [JsonStringEnumMemberName("ip_unknown")] IpUnknown,
    /// <summary>邀请奖励已关闭（目录中的奖励积分为 0）。</summary>
    [JsonStringEnumMemberName("reward_disabled")] RewardDisabled,
}

/// <summary>当前团队的邀请概况。邀请奖励不限次数、不限邀请方套餐。</summary>
/// <param name="Code">团队邀请码；前端据此拼出注册链接。首次读取时生成，之后不变。</param>
/// <param name="Eligible">邀请奖励当前是否开启（新 IP 判定按被邀请人进行，不在此反映）。</param>
/// <param name="IneligibleReason">未开启时为 reward_disabled；开启时为空。</param>
/// <param name="RewardCredits">每邀请一位新用户注册成功奖励的积分（读目录 free_trial.referral_credits）。</param>
/// <param name="RewardedCount">已获奖次数。</param>
/// <param name="RewardedCredits">累计获得的邀请奖励积分。</param>
/// <param name="InvitedCount">通过本团队邀请码注册的账号总数（含未发放）。</param>
public sealed record ReferralSummaryView(string Code, bool Eligible, ReferralReason? IneligibleReason, decimal RewardCredits,
    int RewardedCount, decimal RewardedCredits, int InvitedCount);

/// <summary>一条邀请注册记录。</summary>
/// <param name="Id">记录标识。</param>
/// <param name="InviteeEmail">被邀请人邮箱（脱敏，如 a***@example.com）。</param>
/// <param name="RegisteredAt">被邀请人注册时间。</param>
/// <param name="Status">奖励状态：rewarded / not_rewarded。</param>
/// <param name="Reason">未发放原因；已发放时为空。</param>
/// <param name="Credits">本条发放给邀请方团队的积分；未发放为 0。</param>
public sealed record ReferralInvitationView(Guid Id, string InviteeEmail, DateTimeOffset RegisteredAt, ReferralStatus Status,
    ReferralReason? Reason, decimal Credits);

/// <summary>邀请记录分页结果，按注册时间倒序。</summary>
/// <param name="Items">本页记录。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record ReferralInvitationPage(IReadOnlyList<ReferralInvitationView> Items, string? NextCursor);
