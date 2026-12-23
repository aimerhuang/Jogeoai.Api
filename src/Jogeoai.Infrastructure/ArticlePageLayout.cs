using System.Globalization;
using System.Net;
using System.Text;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 把网页转成保留排版的文字（纯函数）：段落、列表项、标题和 br 各占一行，表格一行一行保留、单元格用「 | 」隔开。
/// 表单只去掉标签，里面的正文保留；输入框、下拉框和按钮去掉。逐字扫描一遍，不用正则，不会超时。
/// </summary>
internal static class ArticlePageLayout
{
    // Collected before empty lines and spaces are dropped, so a little more than what is kept.
    private const int MaxScanned = 40_000;
    // A longer row whose cells hold paragraphs, or a cell with more than three lines, is a table used to lay out the page, not a row of data.
    private const int MaxRowLength = 600;
    private const int MaxCellBreaks = 4;
    private const int MaxColumnSpan = 20;
    // Stand for a line break inside a cell and for the border between two cells until the end of the row decides what they become.
    private const char CellBreak = '\u000B';
    private const char CellBorder = '\u001F';

    private static readonly HashSet<string> Removed = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "noscript", "iframe" };
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "select", "option", "datalist", "button", "textarea" };
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "hr", "li", "ul", "ol", "dl", "dt", "dd", "h1", "h2", "h3", "h4", "h5", "h6", "section", "article", "header", "footer", "nav", "aside", "main",
        "figure", "figcaption", "blockquote", "pre", "form", "fieldset", "legend", "address", "caption", "title", "summary", "details"
    };

    /// <summary>读取网页的文字。</summary>
    /// <param name="content">HTML 或纯文本。</param>
    /// <param name="plain">是否纯文本。</param>
    /// <param name="maximum">最多保留的字符数。</param>
    /// <returns>每行一段文字；没有文字时为空字符串。</returns>
    internal static string Read(string content, bool plain, int maximum)
    {
        var output = new StringBuilder();
        if (plain)
        {
            foreach (var line in content.AsSpan(0, Math.Min(content.Length, MaxScanned)).EnumerateLines())
            {
                AppendText(output, line.ToString());
                Break(output, '\n');
            }
            return Tidy(output.ToString(), maximum);
        }

        // Where the open rows start, and how many more columns the cell read last takes up; a table inside a cell adds one.
        var rows = new Stack<(int From, int Span)>();
        // -1 marks a table without an open row, so a row of the table around it is not closed by mistake.
        const int none = -1;
        // Tags whose end was looked for in vain, so that a broken page is not searched to its end again and again.
        var unclosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Behind these places no attribute value can end.
        var (lastDouble, lastSingle) = (content.LastIndexOf('"'), content.LastIndexOf('\''));
        var position = 0;
        while (position < content.Length && output.Length < MaxScanned)
        {
            var open = content.IndexOf('<', position);
            if (open < 0) open = content.Length;
            if (open > position) AppendText(output, content[position..open]);
            if (open == content.Length) break;
            var next = open + 1 < content.Length ? content[open + 1] : '\0';
            if (!char.IsAsciiLetter(next) && next is not ('/' or '!' or '?'))
            {
                output.Append('<');
                position = open + 1;
                continue;
            }
            if (string.CompareOrdinal(content, open, "<!--", 0, 4) == 0 && !unclosed.Contains("!--"))
            {
                // "<!-->" is a whole comment.
                if (content.IndexOf("-->", open + 2, StringComparison.Ordinal) is > 0 and var comment)
                {
                    position = comment + 3;
                    continue;
                }
                unclosed.Add("!--");
            }
            var end = TagEnd(open);
            if (end < 0)
            {
                // Without any ">" left there are no tags left either.
                AppendText(output, content[(open + 1)..Math.Min(content.Length, open + 1 + MaxScanned)]);
                break;
            }
            var closing = next == '/';
            var start = closing ? open + 2 : open + 1;
            var stop = start;
            while (stop < end && char.IsAsciiLetterOrDigit(content[stop])) stop++;
            var name = content[start..stop];
            position = end + 1;
            if (!closing && (Removed.Contains(name) || Controls.Contains(name) && content[end - 1] != '/'))
            {
                var close = unclosed.Contains(name) ? -1 : content.IndexOf("</" + name, position, StringComparison.OrdinalIgnoreCase);
                if (close >= 0) position = close;
                // As in the body text, everything behind an unclosed script is gone. A lost </button> must not take the page with it.
                else if (Removed.Contains(name)) break;
                else unclosed.Add(name);
                Break(output, ' ');
                continue;
            }
            switch (name.ToLowerInvariant())
            {
                case "table":
                    if (closing)
                    {
                        CloseRow();
                        if (rows.Count > 0) rows.Pop();
                    }
                    Break(output, '\n');
                    if (!closing) rows.Push((none, 0));
                    break;
                case "tr" or "thead" or "tbody" or "tfoot":
                    CloseRow();
                    Break(output, '\n');
                    break;
                case "td" or "th":
                    if (closing) break;
                    if (rows.Count == 0) { Break(output, ' '); break; }
                    var row = rows.Pop();
                    if (row.From == none) row = (output.Length, 0);
                    // A cell over several columns keeps their places free, so that the values below a heading still stand below it.
                    output.Append(CellBorder, row.Span + 1);
                    rows.Push((row.From, ColumnSpan(content.AsSpan(stop, end - stop))));
                    break;
                default:
                    Break(output, !Blocks.Contains(name) ? ' ' : InRow() ? CellBreak : '\n');
                    break;
            }
        }
        while (rows.Count > 0)
        {
            CloseRow();
            rows.Pop();
        }
        return Tidy(output.ToString(), maximum);

        bool InRow() => rows.Count > 0 && rows.Peek().From != none;

        // A ">" inside a quoted attribute value does not close the tag. A quotation mark without its partner is ordinary text.
        int TagEnd(int from)
        {
            var first = content.IndexOf('>', from);
            var end = first;
            for (var index = from; end >= 0;)
            {
                var quote = content.AsSpan(index, end - index).IndexOfAny('"', '\'');
                if (quote < 0) return end;
                index += quote;
                var before = index - 1;
                while (before > from && char.IsWhiteSpace(content[before])) before--;
                if (content[before] != '=') { index++; continue; }
                if (index >= (content[index] == '"' ? lastDouble : lastSingle)) return first;
                index = content.IndexOf(content[index], index + 1) + 1;
                if (index > end) end = content.IndexOf('>', index);
            }
            return first;
        }

        void CloseRow()
        {
            if (!InRow()) return;
            var (from, span) = rows.Pop();
            rows.Push((none, 0));
            output.Append(CellBorder, span);
            var row = output.ToString(from, output.Length - from);
            var cells = row.Split(CellBorder);
            var data = !row.Contains('\n', StringComparison.Ordinal) && (row.Length <= MaxRowLength || !row.Contains(CellBreak, StringComparison.Ordinal))
                && cells.Count(cell => cell.AsSpan().ContainsAnyLetterOrDigit()) > 1 && cells.All(cell => cell.Count(character => character == CellBreak) <= MaxCellBreaks);
            output.Length = from;
            // The row starts with the border of its first cell. An empty first cell keeps its place, so the columns still line up.
            row = row[1..];
            // A bar inside a cell would pass for a border.
            if (data) row = row.Replace('|', '/');
            output.Append(row.Replace(CellBorder.ToString(), data ? " | " : "\n", StringComparison.Ordinal).Replace(CellBreak, data ? ' ' : '\n'));
        }
    }

    private static int ColumnSpan(ReadOnlySpan<char> attributes)
    {
        var at = attributes.IndexOf("colspan", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return 0;
        var value = attributes[(at + 7)..].TrimStart(" =\"'\t\r\n");
        var length = 0;
        while (length < Math.Min(value.Length, 4) && char.IsAsciiDigit(value[length])) length++;
        return length > 0 ? Math.Clamp(int.Parse(value[..length], CultureInfo.InvariantCulture), 1, MaxColumnSpan) - 1 : 0;
    }

    // Several breaks in a row are one, so markup without text does not use up the limit.
    private static void Break(StringBuilder output, char kind)
    {
        var last = output.Length > 0 ? output[^1] : '\n';
        if (last == '\n' || last == kind || kind != '\n' && last is CellBreak or CellBorder) return;
        output.Append(kind);
    }

    private static void AppendText(StringBuilder output, string raw)
    {
        // Text between two tags is never that long on a real page; the page is cut there anyway.
        var text = WebUtility.HtmlDecode(raw.Length <= MaxScanned ? raw : raw[..MaxScanned]);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            // An encoded tag must not come out as an active one.
            if (character == '<' && index + 1 < text.Length && (char.IsAsciiLetter(text[index + 1]) || text[index + 1] is '/' or '!') && text.IndexOf('>', index) is > 0 and var end)
            {
                index = end;
                character = ' ';
            }
            if (char.GetUnicodeCategory(character) == UnicodeCategory.Format) continue;
            if (char.IsWhiteSpace(character) || char.IsControl(character)) character = ' ';
            if (character == ' ') Break(output, ' ');
            else output.Append(character);
        }
    }

    private static bool ContainsAnyLetterOrDigit(this ReadOnlySpan<char> text)
    {
        foreach (var character in text) if (char.IsLetterOrDigit(character)) return true;
        return false;
    }

    // A space behind "<" in front of a letter or "/ ! ?": a tag that was encoded, or split by a comment or zero-width characters, must not become active again.
    private static string Inactive(string text)
    {
        if (!text.Contains('<', StringComparison.Ordinal)) return text;
        var result = new StringBuilder(text.Length + 8);
        for (var index = 0; index < text.Length; index++)
        {
            result.Append(text[index]);
            if (text[index] == '<' && index + 1 < text.Length && (char.IsAsciiLetter(text[index + 1]) || text[index + 1] is '/' or '!' or '?')) result.Append(' ');
        }
        return result.ToString();
    }

    private static string Tidy(string text, int maximum)
    {
        var result = new StringBuilder();
        foreach (var raw in text.Split('\n', CellBreak))
        {
            var line = Inactive(string.Join(' ', raw.Replace(CellBorder, ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)));
            if (!line.AsSpan().ContainsAnyLetterOrDigit()) continue;
            if (result.Length > 0) result.Append('\n');
            result.Append(line);
            if (result.Length >= maximum) break;
        }
        if (result.Length <= maximum) return result.ToString();
        // Half a line may end in half a number.
        text = result.ToString(0, maximum);
        var end = text.LastIndexOf('\n');
        if (end > maximum / 2) return text[..end];
        return char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }
}
