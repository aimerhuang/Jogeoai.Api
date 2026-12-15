namespace Jogeoai.Application;

/// <summary>
/// 已登录用户修改密码时「当前密码错误」的频控参数（配置节 <c>Auth:PasswordChange</c>），按账号统计连续失败，存放在迁移 045 的
/// <c>auth_login_throttle</c>（scope = <c>pwd_change</c>，迁移 084 放宽）。第 n 次连续失败（n ≥ <see cref="FailureThreshold"/>）后锁定
/// min(<see cref="BaseBackoff"/> × 2^(n − 阈值), <see cref="MaxBackoff"/>)，默认依次 5、10、20、40、60、60… 分钟；修改成功复位。
/// 默认值比登录锁定（30 次、上限 15 分钟）严格得多，不能配置得比登录锁定更宽松。
/// </summary>
public sealed class PasswordChangeThrottleOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "Auth:PasswordChange";

    /// <summary>连续失败达到该次数后开始锁定，默认 5。</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>第一次锁定的时长，默认 5 分钟；之后每多失败一次翻倍。</summary>
    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>锁定时长上限，默认 60 分钟；不会永久锁定。</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// 参数是否有效：阈值 1–30（不比登录锁定的默认阈值更宽松），首次锁定时长不短于 1 分钟（登录锁定的默认首次时长），上限不小于首次时长，
    /// 且上限不短于 15 分钟（登录锁定的默认上限）。
    /// </summary>
    public bool IsValid() => FailureThreshold is >= 1 and <= 30 && BaseBackoff >= TimeSpan.FromMinutes(1) && MaxBackoff >= BaseBackoff
        && MaxBackoff >= TimeSpan.FromMinutes(15);

    /// <summary>换成 <see cref="LoginThrottleRules"/> 使用的参数形式（规则函数直接复用）。</summary>
    public LoginThrottleOptions AsThrottleOptions() => new()
    {
        AccountFailureThreshold = FailureThreshold,
        AccountBaseBackoff = BaseBackoff,
        AccountMaxBackoff = MaxBackoff,
    };
}
