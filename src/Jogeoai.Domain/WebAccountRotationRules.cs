namespace Jogeoai.Domain;

/// <summary>
/// 网页号池的派单规则（Trellis 12-29-web-account-pool-rotation）：网页账号不占终端的模拟器配额；同一条提问优先派给
/// <see cref="WindowDays"/> 个自然日（北京时间，含当天）内没有问过它的账号；一个账号采不到就换另一个，同一任务最多问 <see cref="MaxAsksPerTask"/> 次。
/// 避让只是优先，不会让任务没人能领（用户 2026-12-30）：没有别的在线账号可换，或任务已生成 <see cref="HoldMinutes"/> 分钟，问过的账号隔
/// <see cref="AppPoolRules.SameTaskRetrySeconds"/> 秒就可以再问。
/// 「问过」按最晚可能发题的时刻算：已发出、是否发出不明、租约到期无上报和正在采集都算，明确没有发出的不算。同一条提问按题目文字判断，跨品牌也算同题。
/// </summary>
public static class WebAccountRotationRules
{
    /// <summary>优先避让的自然日数，含当天：周一问过，周四起不再避让。</summary>
    public const int WindowDays = 3;

    /// <summary>任务生成后最多为没有问过的账号保留多久；过后问过的账号也可以领，避免在线却不领取的账号让任务一直排队。</summary>
    public const int HoldMinutes = 30;

    /// <summary>同一任务在网页端最多问几次（同一账号再问也算一次）；达到后转备用渠道，没有备用则记为未采集。</summary>
    public const int MaxAsksPerTask = 3;

    /// <summary>每个平台建议的最少可用网页账号数；少于它时，每天采集的提问会由同一账号在避让期内重复回答。</summary>
    public const int MinimumAccounts = WindowDays;

    /// <summary>每个终端可登记的网页账号数。不是业务上限，只防止终端凭证泄露后被无限登记；需要更多账号时增加终端。</summary>
    public const int MaxAccountsPerNode = AppPoolRules.MaxReportedBindings;

    /// <summary>绑定上报里因为超出 <see cref="MaxAccountsPerNode"/> 而被拒绝的那一条的错误码；这样的绑定不入库。</summary>
    public const string AccountLimitExceededCode = "web_account_limit_exceeded";

    /// <summary>失败之后能否换一个网页账号继续：还没有达到次数上限，并且有可用账号在避让期内没有问过这道题。</summary>
    /// <param name="asks">这个任务在网页端已经问过几次。</param>
    /// <param name="accountAvailable">此刻是否有可用账号没有问过这道题。</param>
    public static bool CanRotate(int asks, bool accountAvailable) => asks < MaxAsksPerTask && accountAvailable;

    /// <summary>不能换号、也不能转备用渠道时，任务是否就此结束；为 false 时留在队列，由问过的账号稍后再问，或等账号恢复登录。</summary>
    /// <param name="asks">这个任务在网页端已经问过几次。</param>
    public static bool Exhausted(int asks) => asks >= MaxAsksPerTask;
}

/// <summary>一个平台的网页账号数，用于终端视图。</summary>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Total">登记的账号数。</param>
/// <param name="Usable">其中可用的账号数：已批准、没有需要人工处理的停止，也不在冷却中；暂时离线的也算。</param>
public sealed record WebAccountCount(string PlatformCode, int Total, int Usable);
