using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 找出一段 Markdown 里的全部网址：链接、图片、HTML 链接、引用定义和裸网址。只读取，不改动文字；
/// 任一匹配超时抛 <see cref="RegexMatchTimeoutException"/>，由调用方处理。
/// </summary>
internal static class ArticleBodyLinks
{
    // Only link-like targets: "[参数](仅供参考)" is ordinary text, not a link. A domain without a scheme counts.
    private const string Target = @"\([ \t]*<?(?<url>(?:https?://|//|www\.|/|\#|mailto:|tel:|(?:[a-z0-9\-]+\.)+[a-z]{2,}(?=[/?\#:>\s)]))[^\s<>()]*(?:\([^\s<>()]*\)[^\s<>()]*)*)>?(?:[ \t]+(?:""[^""\n]*""|'[^'\n]*'|[^()\n]*))?[ \t]*\)";
    private const string BracketText = @"\[(?<text>(?>(?:[^\[\]\n]|\[[^\[\]\n]*\])*))\]";

    internal static readonly Regex Image = Create("!" + BracketText + Target);
    internal static readonly Regex Link = Create(BracketText + Target);
    internal static readonly Regex HtmlLink = Create(@"<a\s[^<>]*?\bhref\s*=[^<>]*>|<img\s[^<>]*?\bsrc\s*=[^<>]*>|</a\s*>");
    internal static readonly Regex Definition = Create(
        @"^[ ]{0,3}\[(?<id>[^\[\]\n]+)\]:[ \t]*<?(?<url>(?:https?://|//|www\.)[^\s<>]+)>?(?:[ \t]+(?:""[^""\n]*""|'[^'\n]*'|\([^()\n]*\)))?[ \t]*\r?(?:\n|\z)");
    // ASCII only, so Chinese text and punctuation right after a URL is never swallowed; "|" is excluded for table cells.
    // The second host form covers internationalised domains, which start with a non-ASCII letter.
    private const string UrlCharacters = @"[A-Za-z0-9\-._~:/?\#@!$&'()*+,;=%]";
    internal static readonly Regex BareUrl = Create(
        @"(?:https?://(?:" + UrlCharacters + @"+|[\p{L}\p{N}\-.]+" + UrlCharacters + @"*)|(?<![A-Za-z0-9@./\-])www\." + UrlCharacters + "+)");

    /// <summary>找出网址。</summary>
    /// <param name="body">Markdown 正文。</param>
    /// <returns>带协议的网址：先是链接和引用定义里的，然后是裸网址；没有归一，也没有去重。</returns>
    internal static IReadOnlyList<string> Find(string body)
    {
        var urls = new List<string>();
        // What was read is taken out, so that no address counts twice.
        // Images first: "[![alt](image)](page)" then becomes an ordinary link around the alt text.
        var text = Image.Replace(body, Take);
        text = Link.Replace(text, Take);
        text = HtmlLink.Replace(text, match => { Collect(match.Value); return " "; });
        text = Definition.Replace(text, match => { Add(match.Groups["url"].Value); return "\n"; });
        Collect(text);
        return urls;

        string Take(Match match)
        {
            Add(match.Groups["url"].Value);
            return match.Groups["text"].Value + " ";
        }

        void Collect(string value)
        {
            foreach (Match match in BareUrl.Matches(value)) Add(match.Value[..UrlLength(match.Value)]);
        }

        void Add(string url)
        {
            var value = url.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
            if (value.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) value = "https://" + value;
            else if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
            if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase)) urls.Add(value);
        }
    }

    // Sentence punctuation, emphasis marks and an unmatched ")" after a URL belong to the text around it.
    internal static int UrlLength(string value)
    {
        var length = value.Length;
        var depth = value.Count(character => character == '(') - value.Count(character => character == ')');
        while (length > 0)
        {
            var last = value[length - 1];
            if (last == ')' && depth < 0) depth++;
            else if (last is not ('.' or ',' or ';' or ':' or '!' or '?' or '\'' or '*' or '_' or '~')) break;
            length--;
        }
        return length;
    }

    private static Regex Create(string pattern) => new(pattern,
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);
}
