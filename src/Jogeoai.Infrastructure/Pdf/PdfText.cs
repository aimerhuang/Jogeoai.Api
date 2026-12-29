using System.Globalization;
using System.Text;

namespace Jogeoai.Infrastructure.Pdf;

/// <summary>PDF 文字的清理与折行。文字来自访客和 AI 回答，任何内容都不能让它抛出异常。</summary>
internal static class PdfText
{
    /// <summary>字体里没有的文字（谚文、个别生僻字等）显示成这个方框。</summary>
    internal const string Placeholder = "□";

    // Marks that must not start a line, and marks that must not end one.
    private const string Closing = "，。、；：！？）」』》〉】〕〗”’…·—～％‰℃.,;:!?)]}%";
    private const string Opening = "（「『《〈【〔〖“‘([{";

    // Symbols that carry the meaning of a sentence, and the closest ones the font has: without its ❌ "实木 ❌" would say the opposite.
    private static readonly Dictionary<Rune, Rune> Similar = new(
        from pair in new[] { ("⭐🌟", '★'), ("✅✔☑", '✓'), ("❌❎✖✕✗✘☒", '×'), ("➔➜➝➞", '→'), ("➕", '＋'), ("➖", '−') }
        from symbol in pair.Item1.EnumerateRunes()
        select KeyValuePair.Create(symbol, new Rune(pair.Item2)));

    /// <summary>
    /// 去掉控制符和不可见字符，把连续空白（含换行）合并成一个空格。字体里没有的字符先换成最接近的写法（⭐ 印成 ★，❌ 印成 ×，Š 印成 S）；
    /// 换不了的文字、数字、货币和数学符号印成 <see cref="Placeholder"/>，读者能看出少了内容。其余多是表情，AI 回答用来分隔或点缀句子，
    /// 印成一串方框像乱码，所以直接去掉，并在前后文字之间留一个空格。
    /// </summary>
    internal static string Clean(string? text)
    {
        var result = new StringBuilder(text?.Length ?? 0);
        var (space, removed, last) = (false, false, default(Rune));
        // Grapheme clusters: a joined emoji (family, flag, skin tone) is one symbol, and a surrogate pair is never split.
        var clusters = StringInfo.GetTextElementEnumerator(text ?? "");
        while (clusters.MoveNext())
        {
            var runes = clusters.GetTextElement().EnumerateRunes().ToArray();
            space |= runes.Any(Rune.IsWhiteSpace);
            var shown = Shown(runes);
            removed |= shown is null;
            if (string.IsNullOrEmpty(shown)) continue;
            // The space stands for what was left out. Inside a bracket or before a full stop nothing is needed, whatever the source had there.
            var inside = removed && (In(Opening, last) || In(Closing, shown.EnumerateRunes().First()));
            if (result.Length > 0 && (space || removed) && !inside) result.Append(' ');
            (space, removed, last) = (false, false, shown.EnumerateRunes().Last());
            result.Append(shown);
        }
        return result.ToString();
    }

    // null: a symbol the font does not have, left out. Empty: nothing visible.
    private static string? Shown(Rune[] cluster)
    {
        var visible = cluster.Where(rune => !Rune.IsWhiteSpace(rune)
            && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format)).ToArray();
        var letters = visible.Where(rune => !IsMark(rune)).ToArray();
        if (!letters.All(PdfFonts.Has))
        {
            var closest = letters.Select(Closest).ToArray();
            if (closest.All(PdfFonts.Has)) return string.Concat(closest);
            return letters.Any(rune => !PdfFonts.Has(rune) && IsContent(rune)) ? Placeholder : null;
        }
        // PDFsharp does not position combining marks: they would sit on the next character. Use the composed letter, or the bare one.
        var composed = string.Concat(visible).Normalize().EnumerateRunes().Where(rune => !IsMark(rune)).ToArray();
        return string.Concat(composed.All(PdfFonts.Has) ? composed : letters);
    }

    // The closest thing the font has: a similar symbol, a letter without its accent, a lowered digit (CO₂) on the line. Raised digits and fractions
    // stay missing, because on the line they are other numbers: 10⁵ would read 105.
    private static Rune Closest(Rune rune)
    {
        if (PdfFonts.Has(rune)) return rune;
        if (Similar.TryGetValue(rune, out var similar)) return similar;
        if (rune.Value is >= '₀' and <= '₉') return new Rune('0' + rune.Value - '₀');
        if (!Rune.IsLetter(rune)) return rune;
        var parts = rune.ToString().Normalize(NormalizationForm.FormD).EnumerateRunes().Where(part => !IsMark(part)).ToArray();
        return parts is [var letter] ? letter : rune;
    }

    private static bool IsContent(Rune rune) => Rune.IsLetter(rune) || Rune.IsNumber(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.CurrencySymbol or UnicodeCategory.MathSymbol;

    /// <summary>
    /// 按宽度折行：汉字之间都可以换行，外文单词和数字放得下时不拆开，标点不落在行首或行尾；比一整行还长的连续字符逐字拆开。
    /// </summary>
    /// <param name="text">已经清理过的文字。</param>
    /// <param name="width">一行的宽度。</param>
    /// <param name="measure">一段文字的宽度。</param>
    internal static IReadOnlyList<string> Wrap(string text, double width, Func<string, double> measure)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        var used = 0d;
        void Place(string piece, bool spaced)
        {
            var size = measure(piece);
            var gap = spaced && line.Length > 0 ? measure(" ") : 0;
            if (line.Length > 0 && used + gap + size > width)
            {
                lines.Add(line.ToString());
                line.Clear();
                used = gap = 0;
            }
            if (gap > 0) line.Append(' ');
            line.Append(piece);
            used += gap + size;
        }
        foreach (var (piece, spaced) in Pieces(text))
        {
            if (measure(piece) <= width)
            {
                Place(piece, spaced);
                continue;
            }
            var first = spaced;
            foreach (var rune in piece.EnumerateRunes())
            {
                Place(rune.ToString(), first);
                first = false;
            }
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return lines;
    }

    /// <summary>拆成不可再断开的片段；Spaced 表示片段前面有空格。</summary>
    private static IEnumerable<(string Piece, bool Spaced)> Pieces(string text)
    {
        var piece = new StringBuilder();
        var (spaced, space) = (false, false);
        var previous = default(Rune);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                space = true;
                continue;
            }
            var joined = In(Closing, rune) || !space && (In(Opening, previous) || !IsWide(previous) && !IsWide(rune));
            if (joined && space && piece.Length > 0) piece.Append(' ');
            if (!joined && piece.Length > 0)
            {
                yield return (piece.ToString(), spaced);
                piece.Clear();
                spaced = space;
            }
            piece.Append(rune.ToString());
            (previous, space) = (rune, false);
        }
        if (piece.Length > 0) yield return (piece.ToString(), spaced);
    }

    private static bool In(string marks, Rune rune) => rune.IsBmp && marks.Contains((char)rune.Value);

    // From the arrows on: symbols, CJK and everything above. Letters, digits and Latin punctuation stay below.
    private static bool IsWide(Rune rune) => rune.Value >= 0x2190;

    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}
