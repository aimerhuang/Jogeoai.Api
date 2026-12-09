using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Jogeoai.Infrastructure;

/// <summary>正则超时的共用处理（任务 S1）：超时一律按失败处理，不放行。</summary>
internal static class RegexGuard
{
    /// <summary>命中或单次匹配超时都返回 true；安全检查据此把超时当作命中，走调用方既有的拒绝路径。</summary>
    /// <param name="regex">已设置匹配超时的正则。</param>
    /// <param name="input">待检查文本。</param>
    internal static bool IsMatchOrTimeout(Regex regex, string input)
    {
        try { return regex.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>统计匹配次数（逐个匹配，每次各自计时）；任一次匹配超时返回 null，由调用方按失败处理，例如把词数视为不达标。</summary>
    /// <param name="regex">已设置匹配超时的正则。</param>
    /// <param name="input">待统计文本。</param>
    internal static int? CountOrNull(Regex regex, string input)
    {
        try { return regex.Matches(input).Count; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>
    /// 把每处匹配替换为固定文本（按字面量，不做 <c>$</c> 替换）；超时返回 null，调用方据此不使用这段文本，例如不回显未完成脱敏的原文。
    /// </summary>
    /// <param name="regex">已设置匹配超时的正则。</param>
    /// <param name="input">待替换文本。</param>
    /// <param name="replacement">替换文本，按字面量插入。</param>
    internal static string? ReplaceOrNull(Regex regex, string input, string replacement)
    {
        try { return regex.Replace(input, _ => replacement); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>
    /// 把每处匹配替换为固定文本（按字面量，不做 <c>$</c> 替换），每次匹配后检查 <paramref name="deadline"/>；
    /// 已超过总时长上限时抛出 <see cref="RegexMatchTimeoutException"/>。单次匹配超时照常抛出。
    /// </summary>
    /// <param name="regex">已设置匹配超时的正则。</param>
    /// <param name="input">待替换文本。</param>
    /// <param name="replacement">替换文本；调用点原来传给 <c>Replace</c> 的字面量，不含 <c>$</c>。</param>
    /// <param name="deadline">本段文本处理共用的总时长计时。</param>
    internal static string Replace(Regex regex, string input, string replacement, TextProcessingDeadline deadline)
        => regex.Replace(input, _ =>
        {
            deadline.ThrowIfExpired(regex);
            return replacement;
        });
}

/// <summary>一段文本处理（可包含多次替换）的总时长上限，从创建时开始计时。</summary>
/// <param name="budget">总时长上限。</param>
internal sealed class TextProcessingDeadline(TimeSpan budget)
{
    private readonly long started = Stopwatch.GetTimestamp();

    /// <summary>已超过总时长上限时抛出 <see cref="RegexMatchTimeoutException"/>，与单次匹配超时同样处理。</summary>
    /// <param name="regex">正在执行的正则，只用于异常里的表达式字段；异常不携带输入文本。</param>
    internal void ThrowIfExpired(Regex regex)
    {
        if (Stopwatch.GetElapsedTime(started) > budget)
            throw new RegexMatchTimeoutException(string.Empty, regex.ToString(), budget);
    }
}
