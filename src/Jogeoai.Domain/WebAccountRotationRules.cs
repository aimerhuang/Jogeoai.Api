namespace Jogeoai.Domain;

/// <summary>
/// 网页号池的派单规则（Trellis 12-29-web-account-pool-rotation）：网页账号不占终端的模拟器配额；同一账号在 <see cref="WindowDays"/> 个自然日
/// （北京时间，含当天）内不重复回答同一条提问；一个账号采不到就换另一个，同一任务最多由 <see cref="MaxAccountsPerTask"/> 个账号问过。
/// 「问过」按最晚可能发题的时刻算：已发出、是否发出不明、租约到期无上报和正在采集都算，明确没有发出的不算。同一条提问按题目文字判断，跨品牌也算同题。
/// </summary>
public static class WebAccountRotationRules
{
    /// <summary>避让的自然日数，含当天：周一问过，周四可以再问。</summary>
    public const int WindowDays = 3;

    /// <summary>同一任务在网页端最多由几个账号问过；达到后转备用渠道，没有备用则记为未采集。</summary>
    public const int MaxAccountsPerTask = 3;

    /// <summary>每个平台建议的最少可用网页账号数；少于它时，每天采集的提问必然有轮不到账号的一天。</summary>
    public const int MinimumAccounts = WindowDays;

    /// <summary>每个终端可登记的网页账号数。不是业务上限，只防止终端凭证泄露后被无限登记；需要更多账号时增加终端。</summary>
    public const int MaxAccountsPerNode = AppPoolRules.MaxReportedBindings;

    /// <summary>绑定上报里因为超出 <see cref="MaxAccountsPerNode"/> 而被拒绝的那一条的错误码；这样的绑定不入库。</summary>
    public const string AccountLimitExceededCode = "web_account_limit_exceeded";

    /// <summary>失败之后能否换一个网页账号继续：还没有达到账号数上限，并且有可用账号在避让期内没有问过这道题。</summary>
    /// <param name="askedAccounts">这个任务在网页端已经由几个不同的账号问过。</param>
    /// <param name="accountAvailable">此刻是否有可用账号没有问过这道题。</param>
    public static bool CanRotate(int askedAccounts, bool accountAvailable) => askedAccounts < MaxAccountsPerTask && accountAvailable;

    /// <summary>不能换号、也不能转备用渠道时，任务是否就此结束；为 false 时留在队列，等账号解除避让、恢复登录或截止。</summary>
    /// <param name="askedAccounts">这个任务在网页端已经由几个不同的账号问过。</param>
    public static bool Exhausted(int askedAccounts) => askedAccounts >= MaxAccountsPerTask;
}

/// <summary>一个平台的网页账号数，用于终端视图。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Total">登记的账号数。</param>
/// <param name="Usable">其中可用的账号数：已批准、没有需要人工处理的停止，也不在冷却中；暂时离线的也算。</param>
public sealed record WebAccountCount(string PlatformCode, int Total, int Usable);
