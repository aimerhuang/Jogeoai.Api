using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>一份到期需要处理的报告邮件。</summary>
/// <param name="CheckId">体检标识。</param>
/// <param name="Token">报告令牌原文，用于读取报告与生成链接；不得写入日志。</param>
/// <param name="Email">收件邮箱；不得写入日志。</param>
/// <param name="AttemptCount">列出时已经尝试发送的次数；本次是第几次以 <see cref="IFreeCheckEmailStore.TryClaimAsync"/> 的返回值为准。</param>
/// <param name="ExpiresAt">报告链接的过期时间。</param>
public sealed record FreeCheckEmailWork(Guid CheckId, string Token, string Email, int AttemptCount, DateTimeOffset ExpiresAt);

/// <summary>
/// 报告邮件的发送状态（迁移 096 的 free_check_emails）。建单时由 <see cref="IFreeCheckStore.CreateAsync"/> 在同一事务里写入一行 waiting；
/// 这里只负责领取、完成、重试与清理。多个 API 实例可以同时调用：<see cref="TryClaimAsync"/> 保证同一份报告只有一个实例发送。
/// 进入终态（sent / failed）时清空令牌；邮箱只在勾选了「愿意让顾问联系我」时保留。
/// </summary>
public interface IFreeCheckEmailStore
{
    /// <summary>迁移 096 是否已执行；未执行时后台服务不做任何事。</summary>
    Task<bool> IsMigratedAsync(CancellationToken ct);

    /// <summary>读取到期（next_attempt_at 已到）的 waiting 行，最早到期的在前。</summary>
    /// <param name="limit">最多读取的条数。</param>
    /// <param name="ct">取消令牌。</param>
    Task<IReadOnlyList<FreeCheckEmailWork>> ListDueAsync(int limit, CancellationToken ct);

    /// <summary>报告还没生成好或暂时读不到：把 waiting 行推后再看，不计入尝试次数。只会推后，不会提前别的实例排好的重试。</summary>
    Task PostponeAsync(Guid checkId, TimeSpan delay, CancellationToken ct);

    /// <summary>
    /// waiting → sending 并增加一次尝试。只领取已经到期的行，所以按旧列表工作的实例不会缩短别的实例排好的重试等待。
    /// </summary>
    /// <param name="checkId">体检标识。</param>
    /// <param name="lease">租约时长；到期仍是 sending 说明发送方已退出。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>领取成功时为这是第几次尝试（从 1 开始）；没有领到（别的实例已领取、已结束或还没到期）时为空。</returns>
    Task<int?> TryClaimAsync(Guid checkId, TimeSpan lease, CancellationToken ct);

    /// <summary>sending → sent，记录发送时间并清空令牌与（未同意联系的）邮箱。</summary>
    Task MarkSentAsync(Guid checkId, CancellationToken ct);

    /// <summary>sending → waiting，等待 <paramref name="retryAfter"/> 后重试。</summary>
    Task RetryAsync(Guid checkId, string errorCode, TimeSpan retryAfter, CancellationToken ct);

    /// <summary>waiting 或 sending → failed，不再发送；清空令牌与（未同意联系的）邮箱。</summary>
    Task FailAsync(Guid checkId, string errorCode, CancellationToken ct);

    /// <summary>
    /// 清理：把租约过期的 sending 记为 failed（无法确认是否已发出，不重发），把过期体检仍在 waiting 的也记为 failed；
    /// 清空两天前的每日名额标识（email_key，以及 free_checks 上由 IP 算出的 client_key）、超过保留期的联系邮箱，以及过期体检的打码邮箱。返回改动的行数。
    /// </summary>
    Task<int> SweepAsync(CancellationToken ct);
}
