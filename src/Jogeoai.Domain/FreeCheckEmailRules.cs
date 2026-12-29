namespace Jogeoai.Domain;

/// <summary>报告邮件的发送状态（free_check_emails.status，迁移 096）。</summary>
public static class FreeCheckEmailStatuses
{
    /// <summary>等待发送：报告还在生成，或上一次发送失败后等待重试。</summary>
    public const string Waiting = "waiting";

    /// <summary>某个 API 实例正在发送，持有短租约。</summary>
    public const string Sending = "sending";

    /// <summary>邮件服务器已接受。</summary>
    public const string Sent = "sent";

    /// <summary>不会再发送：重试用尽、报告已过期，或发信途中进程退出而无法确认是否已发出。</summary>
    public const string Failed = "failed";
}

/// <summary>报告邮件的重试、保存期限与打码规则；全部是纯函数或常量。</summary>
public static class FreeCheckEmailRules
{
    /// <summary>勾选「愿意让顾问联系我」的邮箱保留的天数，从提交起算。</summary>
    public const int ContactRetentionDays = 180;

    /// <summary>每次发送失败后的等待时间；用完后不再重试，所以一份报告最多尝试 4 次。</summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    /// <summary>第 <paramref name="attempts"/> 次发送失败后隔多久重试；重试已用尽时为空。</summary>
    /// <param name="attempts">包含刚失败的这一次在内，已经尝试发送的次数，从 1 开始。</param>
    public static TimeSpan? RetryDelay(int attempts)
        => attempts >= 1 && attempts <= RetryDelays.Length ? RetryDelays[attempts - 1] : null;

    /// <summary>
    /// 判断每日名额时使用的邮箱：去掉本地部分里「+」之后的标签，因为带不同标签的地址收件人相同。只用于名额，发信仍用访客填写的地址。
    /// </summary>
    /// <param name="email">已规范化的邮箱。</param>
    public static string QuotaAddress(string email)
    {
        var (tag, at) = (email.IndexOf('+'), email.LastIndexOf('@'));
        return tag > 0 && tag < at ? email[..tag] + email[at..] : email;
    }

    /// <summary>
    /// 邮箱的打码形式：只保留首字符与域名，中间固定为三个星号，不透露长度，例如 <c>z***@163.com</c>。
    /// 报告链接可以转发，持有链接的人都能看到等待页，所以接口只返回这个形式。
    /// </summary>
    /// <param name="email">已规范化的邮箱。</param>
    public static string Mask(string email)
    {
        var at = email.IndexOf('@');
        return at <= 0 ? "***" : $"{email[..1]}***{email[at..]}";
    }
}
