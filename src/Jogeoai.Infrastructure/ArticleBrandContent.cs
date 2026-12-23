using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>文章创作里与品牌有关的纯函数判断：是否提到某个品牌、网页是否自家发布、网址属于哪些域名。</summary>
internal static class ArticleBrandContent
{
    /// <summary>全半角与大小写归一，比较品牌名前使用。</summary>
    /// <param name="value">原文。</param>
    internal static string Fold(string? value) => Compatible(value ?? string.Empty).ToLowerInvariant().Trim();

    // NFKC. A page cut at the length limit can end in half an emoji; normalizing it directly throws and would fail the whole article.
    private static string Compatible(string value)
    {
        try { return value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var rune in value.EnumerateRunes()) builder.Append(rune.Value == 0xFFFE ? "\uFFFD" : rune.ToString());
            return builder.ToString().Normalize(NormalizationForm.FormKC);
        }
    }

    /// <summary>归一后的文字里是否出现任一叫法；拉丁字母和数字按词边界匹配，少于两个字符的叫法忽略。</summary>
    /// <param name="foldedText">已经 <see cref="Fold"/> 的文字。</param>
    /// <param name="names">品牌名称与别名。</param>
    internal static bool Mentions(string foldedText, IEnumerable<string> names) => names.Any(name => Contains(foldedText, Fold(name)));

    // Latin letters and digits match at word borders only.
    private static bool Contains(string text, string name)
    {
        if (name.Length < 2) return false;
        for (var index = text.IndexOf(name, StringComparison.Ordinal); index >= 0; index = text.IndexOf(name, index + 1, StringComparison.Ordinal))
        {
            var end = index + name.Length;
            if ((index == 0 || !char.IsAsciiLetterOrDigit(name[0]) || !char.IsAsciiLetterOrDigit(text[index - 1]))
                && (end == text.Length || !char.IsAsciiLetterOrDigit(name[^1]) || !char.IsAsciiLetterOrDigit(text[end]))) return true;
        }
        return false;
    }

    /// <summary>
    /// 网页作者是否为品牌自己：标题里按 - _ | 分隔的一段正好是品牌名，或正文出现「作者 / 来源 / 发布者：品牌名」「品牌名 · 日期」「@品牌名」。
    /// 文中普通提到品牌不算；匹配超时按不是处理。
    /// </summary>
    /// <param name="title">网页标题。</param>
    /// <param name="content">网页正文。</param>
    /// <param name="names">品牌名称与别名。</param>
    internal static bool IsAuthoredBy(string? title, string? content, IReadOnlyList<string> names)
    {
        var heading = Fold(title);
        var text = Fold(content);
        foreach (var name in names.Select(Fold).Where(name => name.Length >= 2).Distinct(StringComparer.Ordinal))
        {
            var brand = Regex.Escape(name);
            if (Hits(heading, $@"(?:\A|[-_|–—])\s*{brand}\s*(?:[-_|–—]|\z)")
                || Hits(text, $@"(?<!图片|数据|资料)(?:作者|来源|发布者)\s?:\s?{brand}(?![\p{{L}}\p{{N}}])")
                || Hits(text, $@"(?<![\p{{L}}\p{{N}}]){brand}\s?[·•・]\s?(?:\d{{4}}\s?[-/.年]\s?\d{{1,2}}|\d{{1,2}}\s?[-/月]\s?\d{{1,2}})")
                // The part before "@" keeps e-mail addresses such as info@brand.com out.
                || Hits(text, $@"(?<![a-z0-9._%+\-])@{brand}(?![\p{{L}}\p{{N}}]|\.[a-z])")) return true;
        }
        return false;
    }

    private static bool Hits(string text, string pattern)
    {
        try { return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>主机是否等于某个域名或其子域名（忽略 www.）。</summary>
    /// <param name="host">主机名。</param>
    /// <param name="domains">域名。</param>
    internal static bool MatchesDomain(string host, IReadOnlyList<string> domains)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = BareDomain(host);
        return domains.Select(BareDomain).Any(domain => domain.Length > 0
            && (normalized == domain || normalized.EndsWith("." + domain, StringComparison.Ordinal)));
    }

    private static string BareDomain(string domain)
    {
        var value = domain.Trim().ToLowerInvariant();
        return value.StartsWith("www.", StringComparison.Ordinal) ? value[4..] : value;
    }
}
