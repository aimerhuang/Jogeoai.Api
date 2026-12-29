using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>把 AI 回答整理成可以展示的纯文字：去掉代码块、Markdown 标记、链接、网址、邮箱与引用编号。访客摘要与体检解读共用。</summary>
public static class FreeCheckAnswerText
{
    /// <summary><see cref="Lines"/> 里表头与表格内容之间的一行。</summary>
    public const string TableRuleLine = "|---|";

    /// <summary>不带协议的网址只认这些结尾，否则「Dr.Martens」「A.O.Smith」会被当成网址去掉。</summary>
    internal const string TopLevelDomains =
        "com|cn|net|org|gov|edu|top|xyz|vip|cc|shop|store|site|online|info|club|link|ai|io|co|me|tv|app|tech|ltd|ly|pro|fun|wang|hk|tw|jp|kr|uk|us|de|fr|eu";

    private const string UrlCharacters = @"[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static Regex Pattern(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.CultureInvariant, Timeout);
    // Fenced blocks (code, mermaid diagrams) are not prose. An unclosed fence runs to the end of the text. Tildes in the middle of a line are a tone of voice.
    private static readonly Regex FencedBlock = Pattern(@"```.*?(?:```|\z)|^[ \t]*~~~.*?(?:^[ \t]*~~~|\z)", RegexOptions.Singleline | RegexOptions.Multiline);
    private static readonly Regex MarkdownLink = Pattern(@"!?\[([^\]\n]*)\]\([^)\n]*\)");
    // "4K@60fps" is none.
    private static readonly Regex EmailAddress = Pattern(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+");
    private static readonly Regex SchemeUrl = Pattern($@"(?:https?://|ftp://|www\.){UrlCharacters}*", RegexOptions.IgnoreCase);
    // The colon of a port has a number behind it, the one in "Booking.com: 民宿多" has not.
    // A bare host such as "shop.example.cn"; with any other ending only when it is written in lower case ("example.cloud/a"), as names with a dot hardly ever are.
    // The number in "2.Booking.com" belongs to the list, the one in "58.com" does not.
    private static readonly Regex BareHost = Pattern(
        $@"(?<![A-Za-z0-9-])(?!\d{{1,2}}\.[A-Za-z][A-Za-z0-9-]*\.[A-Za-z])(?:[A-Za-z0-9-]+[.\uFF0E])+(?:{TopLevelDomains})(?![A-Za-z0-9])(?:(?::\d|[/?#]){UrlCharacters}*)?"
        + $@"|(?-i:(?<![A-Za-z0-9.-])(?:[a-z0-9-]{{2,}}\.)+[a-z]{{2,}})(?![A-Za-z0-9])(?:(?::\d|[/?#]){UrlCharacters}*)?", RegexOptions.IgnoreCase);
    // "Booking.com", "Beautiful.ai": a brand that is called like its address.
    private static readonly Regex NameLikeHost = Pattern(@"^([A-Z][A-Za-z0-9-]*)\.[A-Za-z]{2,}$");
    // One dash is enough where there are several cells.
    private static readonly Regex TableRule = Pattern(@"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)+\|?[ \t]*$|^[ \t]*\|?[ \t]*:?-{3,}:?[ \t]*\|?[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex HorizontalRule = Pattern(@"^[ \t]*([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex LineLead = Pattern(@"^[ \t]*(?:#{1,6}[ \t]+|>+[ \t]*|[-*+\u2022\u00B7][ \t]+)", RegexOptions.Multiline);
    private static readonly Regex HtmlTag = Pattern(@"</?[a-z][a-z0-9]{0,9}(?:\s[^<>\n]{0,200})?/?>", RegexOptions.IgnoreCase);
    // An asterisk between two digits is a multiplication sign ("1400*800").
    private static readonly Regex InlineMarkup = Pattern(@"(?<![0-9])\*+|\*+(?![0-9])|__|~~|`+");
    private static readonly Regex Whitespace = Pattern(@"\s+");
    private static readonly Regex SpaceBeforePunctuation = Pattern(@"\s+(?=[\uFF0C\u3002\u3001\uFF1B\uFF1A\uFF01\uFF1F\uFF09\u3011\u300B,.;:!?)])");
    // What the platforms put in place of a picture or a source: "[图片]", "[citation:3]", "[^2]", "[4]", "[1,2]", "【1】", "【2†source】".
    private static readonly Regex Marker = Pattern(@"\[(?:图片|image|citation:\s*\d{1,3}|\^?\d{1,3}(?:\s*[,，、-]\s*\d{1,3})*)\]|【\d{1,3}(?:†[^】\n]{0,40})?】", RegexOptions.IgnoreCase);

    /// <summary>合并成一行的纯文字。</summary>
    /// <param name="answer">回答原文或其开头。</param>
    /// <exception cref="RegexMatchTimeoutException">极端文本处理超时；调用方须能不依赖这段文字继续。</exception>
    public static string OneLine(string answer) => SpaceBeforePunctuation.Replace(Whitespace.Replace(Marker.Replace(Strip(answer), " ").Replace('|', ' '), " "), "").Trim();

    /// <summary>
    /// 保留分行的纯文字：小标题和列表项各占一行，没有空行；表格行保留单元格之间的竖线（第一格为空时以竖线开头），表头下面是 <see cref="TableRuleLine"/>。
    /// 模型和核对规则据此判断一段话说的是哪个品牌。
    /// </summary>
    /// <param name="answer">回答原文。</param>
    /// <param name="maxLength">最多处理的原文长度（UTF-16）；更长的在一句话或一行的结尾处截断。</param>
    /// <param name="names">不当成网址去掉的名称，例如「Booking.com」。</param>
    /// <exception cref="RegexMatchTimeoutException">极端文本处理超时；调用方须能不依赖这段文字继续。</exception>
    public static string Lines(string answer, int maxLength, params IReadOnlyList<string> names)
    {
        var length = Math.Min(answer.Length, maxLength);
        if (length > 0 && length < answer.Length)
        {
            var end = answer.LastIndexOfAny(['\n', '。', '！', '？', '；'], length - 1, Math.Min(length, 500));
            if (end >= 0) length = end + 1;
            // Neither a number nor a pair of surrogates is cut in half.
            else while (length > 0 && (char.IsHighSurrogate(answer[length - 1]) || char.IsAsciiDigit(answer[length - 1]) && char.IsAsciiDigit(answer[length]))) length--;
        }
        var result = new StringBuilder(length);
        foreach (var line in Marker.Replace(Strip(answer[..length], TableRuleLine, names), " ").ReplaceLineEndings("\n").Split('\n'))
        {
            var text = SpaceBeforePunctuation.Replace(Whitespace.Replace(line, " "), "").Trim();
            if (text != TableRuleLine)
            {
                if (text.StartsWith('|')) text = text[1..].TrimStart();
                if (text.EndsWith('|')) text = text[..^1].TrimEnd();
            }
            if (text.Trim(' ', '|').Length == 0) continue;
            if (result.Length > 0) result.Append('\n');
            result.Append(text);
        }
        return result.ToString();
    }

    // "3. **draw.io**：完全免费", "三、draw.io": a bare host that opens its line. For the model only; it counts as an address wherever something is shown.
    private static bool IsHeading(string text, Match host) => host.Value.Count(value => value == '.') == 1 && !host.ValueSpan.ContainsAny("/?#:")
        && !text.AsSpan((host.Index == 0 ? 0 : text.LastIndexOf('\n', host.Index - 1) + 1)..host.Index).ToString().Any(value => char.IsLetter(value) && !"一二三四五六七八九十".Contains(value) || value == '|');

    private static string Strip(string text, string tableRule = " ", IReadOnlyList<string>? names = null)
    {
        text = FencedBlock.Replace(text, " ");
        // "1999[1](https://…)": the number of a source is no part of the sentence.
        text = MarkdownLink.Replace(text, link => link.Groups[1].Value.Trim('^', ' ') is var label && label.Length > 0 && label.All(char.IsAsciiDigit) ? "" : link.Groups[1].Value);
        text = EmailAddress.Replace(text, " ");
        text = SchemeUrl.Replace(text, " ");
        // Read line by line, a brand must not disappear with its address, or what stands below it would seem to be said of the brand above.
        text = BareHost.Replace(text, host => names is null ? " " : names.Contains(host.Value, StringComparer.OrdinalIgnoreCase) ? host.Value
            : NameLikeHost.Match(host.Value) is { Success: true } name ? name.Groups[1].Value : IsHeading(text, host) ? host.Value : " ");
        text = HtmlTag.Replace(text, " ");
        text = TableRule.Replace(text, rule => rule.Value.Contains('|') ? tableRule : " ");
        text = HorizontalRule.Replace(text, " ");
        text = LineLead.Replace(text, "");
        return InlineMarkup.Replace(text, "");
    }
}
