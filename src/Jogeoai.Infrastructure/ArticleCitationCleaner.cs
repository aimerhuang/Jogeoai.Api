using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 去掉三种文章类型正文里的引用痕迹：编号（[S1]、[1]、脚注）、参考来源段落、只放资料入口的表格列，以及全部网页链接。
/// 链接只留文字，裸网址整个去掉；页内锚点、站内相对地址、邮箱和电话不动。没有引用痕迹的正文原样返回。
/// 任一匹配超时抛 <see cref="RegexMatchTimeoutException"/>，由调用方处理。
/// </summary>
internal static class ArticleCitationCleaner
{
    // Private-use characters stand for what was found, so that later steps can tell a link or a marker from ordinary text.
    private const char LinkStart = '\uE000';
    private const char LinkEnd = '\uE001';
    private const char Removed = '\uE002';

    private const string SourceId = @"(?:S|来源|资料|文献|参考|Source|Ref)[ \t\-]?\d{1,3}";
    private const string IdSeparator = @"[ \t]*(?:[,，、;；&/~\-–—]|和|至)[ \t]*";
    private const string SourceLabel = @"(?:(?:资料|数据|信息|图片|参考|引用)?来源|出处|参考(?:资料|文献|链接)?|详见|参见|见|官网|官方网站|网址|链接|sources?|references?|see|website|link)";

    private static readonly Regex Private = Create("[\uE000-\uE002]");
    private static readonly Regex Autolink = Create(@"<(?:https?://|www\.)[^\s<>]+>");
    private static readonly Regex Footnote = Create(@"^[ ]{0,3}\[\^[^\[\]\s]{1,20}\]:[^\n]*(?:\n|\z)");
    private static readonly Regex Marker = Create(
        @"\[\^[^\[\]\s]{1,20}\]|[\[【［]" + SourceId + "(?:" + IdSeparator + "(?:" + SourceId + @"|\d{1,3}))*[\]】］]");
    // A number at the start of a line may be a step label, so there it is no marker.
    private static readonly Regex NumberMarker = Create(@"(?<=[^\s\-*+>][ \t]*)[\[【［]\d{1,2}[\]】］]");
    // "[1, 3]" can also be a range of values; it counts only in an article that has a list of sources.
    private static readonly Regex NumberList = Create(@"[\[【［]\d{1,2}(?:" + IdSeparator + @"\d{1,2})+[\]】］]");
    private static readonly Regex MarkerText = Create(@"^[\[【［]?(?:\^|S)?\d{1,3}[\]】］]?$");
    // Brackets are required: "m<sup>2</sup>" is a unit.
    private static readonly Regex Superscript = Create(@"<sup>(?:[\s,，、]*[\[【［]\d{1,3}[\]】］])+\s*</sup>|<sup>[\s\uE002,，、]*\uE002[\s\uE002,，、]*</sup>");

    private static readonly Regex Heading = Create(@"^[ ]{0,3}(?<level>\#{1,6})[ \t]+(?<text>.+?)[ \t]*\#*[ \t]*$");
    private static readonly Regex SourceTitle = Create(
        @"^(?:(?:[一二三四五六七八九十]+|\d+)[、.．)）][ \t]*)?(?:补充说明[与和及])?(?:参考来源|参考资料|参考文献|参考链接|引用来源|资料来源|数据来源|信息来源|来源|来源列表|来源清单|来源链接|来源账本|sources|references)"
        + @"(?:[与和及][^:：]{1,10})?(?:[ \t]*[（(][^（）()]*[）)])?[ \t]*[:：]?$");
    private static readonly Regex ListItem = Create(@"^[ \t]*(?:[-*+]|\d{1,3}[.)、])[ \t]+");
    private static readonly Regex SourceHeader = Create(@"来源|资料|链接|网址|官网|入口|出处|参考|source|link|url|website|reference");
    private static readonly Regex TableSeparator = Create(@"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$");
    private static readonly Regex LinkSpan = Create("\uE000[^\uE001\n]*\uE001");

    private static readonly Regex SourceLine = Create(@"^[ \t>*_]*(?:(?:[-+]|\d{1,3}[.)、])[ \t]+)?[*_]*" + SourceLabel + @"[*_]*[ \t]*[:：]");
    private static readonly Regex Parenthesis = Create(
        @"[ \t]*[（(][ \t]*(?:" + SourceLabel + @"[ \t]*[:：]?[^（）()\n]*[\uE001\uE002][^（）()\n]*|[\uE002\s,，、;；]*\uE002[\uE002\s,，、;；]*)[）)]");
    private static readonly Regex LabelledAddress = Create(@"(?:[ \t]*[，,；;])?[ \t]*" + SourceLabel + @"[ \t]*[:：]?[ \t]*\uE002+");
    private static readonly Regex RemovedRun = Create(@"[ \t]*\uE002(?:[ \t]*[,，、;；]?[ \t]*\uE002)*");
    private static readonly Regex BlankLines = Create(@"\n[ \t]*\n(?:[ \t]*\n)+");
    private static readonly Regex TrailingRule = Create(@"(?:\n[ \t]*(?:-{3,}|\*{3,}|_{3,})[ \t]*)+\s*\z");

    /// <summary>去掉引用痕迹。</summary>
    /// <param name="markdown">模型写的 Markdown。</param>
    internal static string Clean(string markdown)
    {
        var text = Private.Replace(markdown.Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty);
        var marked = Mark(text);
        var lines = marked.Split('\n').ToList();
        var hasSources = RemoveSourceSections(lines);
        if (hasSources) lines = [.. NumberList.Replace(string.Join('\n', lines), Removed.ToString()).Split('\n')];
        if (!hasSources && marked == text) return markdown;

        RemoveSourceColumns(lines);
        var kept = lines.Select(CleanLine).OfType<string>();
        text = BlankLines.Replace(string.Join('\n', kept), "\n\n").Trim();
        return hasSources ? TrailingRule.Replace(text, string.Empty).TrimEnd() : text;
    }

    // Links become their text between two signs; addresses, pictures and markers become one sign.
    private static string Mark(string text)
    {
        var none = Removed.ToString();
        text = ArticleBodyLinks.Image.Replace(text, match => IsWeb(match) ? none : match.Value);
        text = ArticleBodyLinks.Link.Replace(text, match =>
        {
            if (!IsWeb(match)) return match.Value;
            var label = match.Groups["text"].Value.Trim();
            return label.Length == 0 || label.All(character => character == Removed) || MarkerText.IsMatch(label) ? none : LinkStart + label + LinkEnd;
        });
        text = ArticleBodyLinks.HtmlLink.Replace(text, match => match.Value.StartsWith("<img", StringComparison.OrdinalIgnoreCase)
            ? match.Value.Contains("//", StringComparison.Ordinal) ? none : match.Value : string.Empty);
        text = ArticleBodyLinks.Definition.Replace(text, string.Empty);
        text = Footnote.Replace(text, string.Empty);
        text = Autolink.Replace(text, none);
        text = ArticleBodyLinks.BareUrl.Replace(text, match => none + match.Value[ArticleBodyLinks.UrlLength(match.Value)..]);
        text = Marker.Replace(text, none);
        text = Superscript.Replace(text, none);
        return NumberMarker.Replace(text, none);
    }

    private static bool IsWeb(Match match)
    {
        var url = match.Groups["url"].Value;
        return url.StartsWith("//", StringComparison.Ordinal)
            || !(url[0] is '/' or '#' || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("tel:", StringComparison.OrdinalIgnoreCase));
    }

    // A heading takes everything up to the next heading of its level; a plain title line only the entries below it.
    private static bool RemoveSourceSections(List<string> lines)
    {
        var found = false;
        for (var index = 0; index < lines.Count; index++)
        {
            var heading = Heading.Match(lines[index]);
            var title = (heading.Success ? heading.Groups["text"].Value : lines[index]).Trim().Trim('*', '_').Trim();
            if (title.Length is 0 or > 40 || !SourceTitle.IsMatch(title)) continue;
            var end = index + 1;
            if (heading.Success)
                while (end < lines.Count && !(Heading.Match(lines[end]) is { Success: true } next && next.Groups["level"].Length <= heading.Groups["level"].Length)) end++;
            else
            {
                while (end < lines.Count && (string.IsNullOrWhiteSpace(lines[end]) || IsEntry(lines[end]))) end++;
                if (!lines[(index + 1)..end].Any(line => !string.IsNullOrWhiteSpace(line))) continue;
            }
            lines.RemoveRange(index, end - index);
            // Keeps the paragraphs around the section apart.
            lines.Insert(index, string.Empty);
            found = true;
        }
        return found;

        static bool IsEntry(string line) => ListItem.IsMatch(line) || line.TrimStart() is ['[' or Removed or LinkStart, ..];
    }

    private static void RemoveSourceColumns(List<string> lines)
    {
        for (var start = 0; start + 2 < lines.Count; start++)
        {
            if (!IsRow(lines[start]) || !TableSeparator.IsMatch(lines[start + 1])) continue;
            var end = start + 2;
            while (end < lines.Count && IsRow(lines[end])) end++;
            var rows = lines[start..end].Select(Cells).ToArray();
            var drop = Enumerable.Range(1, Math.Max(0, rows[0].Length - 1)).Where(column => IsSourceColumn(rows, column)).ToHashSet();
            if (drop.Count > 0)
                for (var row = 0; row < rows.Length; row++)
                    lines[start + row] = "|" + string.Join('|', rows[row].Where((_, column) => !drop.Contains(column))) + "|";
            start = end - 1;
        }

        static bool IsRow(string line) => line.TrimStart().StartsWith('|');

        static string[] Cells(string line)
        {
            var row = line.Trim()[1..];
            if (row.EndsWith('|') && !row.EndsWith("\\|", StringComparison.Ordinal)) row = row[..^1];
            var cells = new List<string>();
            var from = 0;
            for (var index = 0; index < row.Length; index++)
            {
                if (row[index] == '\\') index++;
                else if (row[index] == '|') { cells.Add(row[from..index]); from = index + 1; }
            }
            cells.Add(row[from..]);
            return [.. cells];
        }
    }

    // Links may also be product names, so a column of links goes only when its header says that it holds sources.
    private static bool IsSourceColumn(string[][] rows, int column)
    {
        var cells = rows.Skip(2).Select(row => column < row.Length ? row[column] : string.Empty).Where(HasContent).ToArray();
        return cells.Length > 0 && (cells.All(cell => !HasContent(cell.Replace(Removed, ' ')))
            || SourceHeader.IsMatch(rows[0][column]) && cells.All(cell => !HasContent(LinkSpan.Replace(cell, " ").Replace(Removed, ' '))));

        static bool HasContent(string value) => value.Any(character => char.IsLetterOrDigit(character) || character == Removed);
    }

    // Null when nothing but a source was on the line.
    private static string? CleanLine(string line)
    {
        if (line.IndexOfAny([LinkStart, Removed]) < 0) return line;
        var isRow = line.TrimStart().StartsWith('|');
        var isItem = ListItem.IsMatch(line);
        if (!isRow && SourceLine.IsMatch(line)) return null;
        var hadAddress = line.Contains(Removed);
        // "[1] Maker: product page" is an entry of a source list, wherever it stands.
        if (!isRow && line.Contains(LinkStart) && ListItem.Replace(line, string.Empty).TrimStart() is [Removed or '[', ..] entry
            && (entry[0] == Removed || MarkerText.IsMatch(entry[..(entry.IndexOf(']') + 1)]))) return null;

        var text = Parenthesis.Replace(line, string.Empty);
        text = LabelledAddress.Replace(text, string.Empty);
        text = RemovedRun.Replace(text, string.Empty);
        text = Private.Replace(text, string.Empty).TrimEnd();
        if (isRow) return text;
        if (hadAddress && text.EndsWith(':') || hadAddress && text.EndsWith('：'))
        {
            // "- Product page: https://…" was only there for its address.
            if (isItem) return null;
            text = text[..^1];
        }
        return text.Any(char.IsLetterOrDigit) && ListItem.Replace(text + " ", string.Empty).Any(char.IsLetterOrDigit) ? text : null;
    }

    private static Regex Create(string pattern) => new(pattern,
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);
}
