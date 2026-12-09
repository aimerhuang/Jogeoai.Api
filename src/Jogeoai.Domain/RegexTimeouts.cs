namespace Jogeoai.Domain;

/// <summary>
/// 处理外部网页、用户输入和模型输出的正则共用的超时值。超时一律按失败处理，不放行。
/// Domain 层 <c>[GeneratedRegex]</c> 上写死的 <c>matchTimeoutMilliseconds: 1000</c> 与 <see cref="MatchTimeout"/> 取值相同，但不引用本类。
/// </summary>
public static class RegexTimeouts
{
    /// <summary>
    /// 单次匹配的超时（1,000 毫秒）。<c>IsMatch</c>、<c>Match</c> 和逐个枚举的 <c>Matches</c> 按单次匹配计时；
    /// .NET 的 <c>Replace</c> 在一次扫描里完成全部替换，这个值约束的是整次替换。
    /// </summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(1_000);

    /// <summary>
    /// 网页读取的文本处理总时长上限（5 秒），Luna 读页的引用标记清理共用同一个值。
    /// 多次替换各自都不超时、但累计超过该值时，同样按超时处理。
    /// </summary>
    public static readonly TimeSpan TextProcessingBudget = TimeSpan.FromSeconds(5);
}
