using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>为已就绪的体检生成一次解读。</summary>
public interface IFreeCheckInsightService
{
    /// <summary>
    /// 确保这份体检的解读已有定论：没有生成过就生成一次。多个实例可以同时调用，同一份体检只有一个会调用模型。
    /// 模型不可用、超时或返回的内容不合格都不会抛出异常；第一次没有写全时，在同一次调用里稍后只重做失败的那部分，所以最长约为两倍时限。
    /// </summary>
    /// <param name="checkId">体检标识。</param>
    /// <param name="result">已就绪、含回答全文的结果（unlocked）。</param>
    /// <param name="ct">停机信号：取消后归还领取，不计入尝试次数；停在两次尝试之间时照计，因为第一次已经失败。</param>
    /// <returns>true：已有解读，或确定没有。false：别的实例正在生成，过一会儿再调用。</returns>
    Task<bool> EnsureAsync(Guid checkId, FreeCheckResult result, CancellationToken ct);
}

/// <summary>领取一次解读的结果。</summary>
public enum FreeCheckInsightClaim
{
    /// <summary>由调用方生成，完成后必须保存、放弃或归还。</summary>
    Started,

    /// <summary>别的实例正在生成，或还没到第二次尝试的时间。</summary>
    Busy,

    /// <summary>已有解读，或确定没有。</summary>
    Settled
}

/// <summary>一次领取的凭据：保存、放弃和归还都要带上，租约到期被别的实例接手后就不再有效。</summary>
/// <param name="CheckId">体检标识。</param>
/// <param name="Attempt">这是第几次尝试。</param>
/// <param name="LeaseUntil">本次租约的截止时间（数据库时钟，UTC），同时用来辨认是哪一次领取。</param>
public sealed record FreeCheckInsightTicket(Guid CheckId, int Attempt, DateTime LeaseUntil);

/// <summary>解读的生成状态（迁移 096 的 free_check_insights）。时间一律取数据库时钟。写入返回 false 表示凭据已失效：租约到期后被别的实例接手，什么也没有改。</summary>
public interface IFreeCheckInsightStore
{
    /// <summary>领取一次生成并计入尝试次数；租约到期的由后来者接手，用完次数的记为没有解读。</summary>
    /// <param name="checkId">体检标识。</param>
    /// <param name="lease">租约时长，须长于一次生成。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>领取结果；只在 Started 时有凭据。</returns>
    Task<(FreeCheckInsightClaim Claim, FreeCheckInsightTicket? Ticket)> TryBeginAsync(Guid checkId, TimeSpan lease, CancellationToken ct);

    /// <summary>在同一次领取里开始下一次尝试：计入次数并重新计算租约。</summary>
    /// <param name="ticket">领取的凭据。</param>
    /// <param name="lease">租约时长。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新的凭据；原来的凭据已失效时为空。</returns>
    Task<FreeCheckInsightTicket?> TryRenewAsync(FreeCheckInsightTicket ticket, TimeSpan lease, CancellationToken ct);

    /// <summary>保存解读，之后不再变化。</summary>
    /// <param name="ticket">领取的凭据。</param>
    /// <param name="insight">核对过的解读。</param>
    /// <param name="modelVersion">实际调用的模型。</param>
    /// <param name="promptVersion">提示词版本。</param>
    /// <param name="ct">取消令牌。</param>
    Task<bool> SaveAsync(FreeCheckInsightTicket ticket, FreeCheckInsight insight, string modelVersion, string promptVersion, CancellationToken ct);

    /// <summary>记为没有解读，不再尝试。</summary>
    Task<bool> GiveUpAsync(FreeCheckInsightTicket ticket, string reasonCode, CancellationToken ct);

    /// <summary>归还领取，<paramref name="retryAfter"/> 之后可以再领取。</summary>
    /// <param name="ticket">领取的凭据。</param>
    /// <param name="retryAfter">多久以后可以再领取。</param>
    /// <param name="countAttempt">这次是否计入尝试次数；正在写时停机不计，停在两次尝试之间照计。</param>
    /// <param name="ct">取消令牌。</param>
    Task<bool> ReleaseAsync(FreeCheckInsightTicket ticket, TimeSpan retryAfter, bool countAttempt, CancellationToken ct);
}

/// <summary>调用模型起草解读。返回的内容没有核对过，须经 <see cref="FreeCheckInsightRules.Check"/>。</summary>
public interface IFreeCheckInsightProvider
{
    /// <summary>实际调用的模型。</summary>
    string ModelVersion { get; }

    /// <summary>提示词版本；提示词有任何改动都要换。</summary>
    string PromptVersion { get; }

    /// <summary>起草「AI 是怎么说这个品牌的」与建议。</summary>
    /// <exception cref="FreeCheckInsightException">模型不可用或没有返回可用的格式。</exception>
    Task<FreeCheckPortraitDraft> PortrayAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct);

    /// <summary>起草「买家的需求与提到的品牌」，并请模型只看每段原话再核对一次。</summary>
    /// <exception cref="FreeCheckInsightException">模型不可用或没有返回可用的格式。</exception>
    Task<IReadOnlyList<FreeCheckNeedDraft>> ListNeedsAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct);
}

/// <summary>一次起草没有成功。</summary>
/// <param name="code">有界原因码，可写入日志与 free_check_insights.reason_code。</param>
/// <param name="innerException">原始异常；不得把它的消息写入日志。</param>
public sealed class FreeCheckInsightException(string code, Exception? innerException = null) : Exception(code, innerException)
{
    /// <summary>有界原因码。</summary>
    public string Code { get; } = code;
}
