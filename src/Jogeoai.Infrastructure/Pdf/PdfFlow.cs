using System.Text;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Jogeoai.Infrastructure.Pdf;

/// <summary>版面里的一行，是分页的最小单位。</summary>
/// <param name="Height">高度。</param><param name="Draw">绘制方法，参数是所在页的画布和这一行的上边缘。</param>
/// <param name="Gap">与上一行的间距，排在页首时忽略。</param><param name="KeepWithNext">与下一行排在同一页。</param>
/// <param name="Repeat">从这一行起换页时，先在新页顶端重复的一行（例如当前提问）。</param>
internal sealed record PdfRow(double Height, Action<PdfCanvas, double> Draw, double Gap = 0, bool KeepWithNext = false, PdfRow? Repeat = null);

/// <summary>A4 纵向的单栏文档：先收集全部行，再分页、绘制和保存。</summary>
internal sealed class PdfFlow
{
    /// <summary>正文区域的左边缘。</summary>
    internal const double Left = 48;
    /// <summary>正文区域的宽度。</summary>
    internal const double Width = 499;
    private const double Top = 48;
    private const double Bottom = 780;
    /// <summary>页脚的上边缘。</summary>
    internal const double FooterTop = 794;

    private readonly List<PdfRow> rows = [];
    private readonly XGraphics ruler = XGraphics.CreateMeasureContext(new XSize(1, 1), XGraphicsUnit.Point, XPageDirection.Downwards);

    /// <summary>在末尾加一行。</summary>
    internal void Add(PdfRow row) => rows.Add(row);

    /// <summary>一段文字的宽度。</summary>
    internal double Measure(string text, XFont font) => ruler.MeasureString(text, font).Width;

    /// <summary>按宽度折行，规则见 <see cref="PdfText.Wrap"/>。</summary>
    internal IReadOnlyList<string> Wrap(string text, XFont font, double width) => PdfText.Wrap(text, width, piece => Measure(piece, font));

    /// <summary>分页、绘制并保存。</summary>
    /// <param name="title">写进文件属性的标题。</param>
    /// <param name="footer">绘制页脚，参数是画布、页码和总页数。</param>
    internal byte[] Save(string title, Action<PdfCanvas, int, int> footer)
    {
        using var document = new PdfDocument();
        document.Info.Title = title;
        document.Info.Author = document.Info.Creator = "Jogeo AI";
        document.Language = "zh-CN";
        document.ViewerPreferences.DisplayDocTitle = true;
        var characters = new SortedDictionary<ushort, int>();
        document.RenderEvents.RenderTextEvent += (_, text) =>
        {
            foreach (var pair in text.CodePointGlyphIndexPairs) characters.TryAdd(pair.GlyphIndex, pair.CodePoint);
        };
        var pages = Paginate();
        for (var index = 0; index < pages.Count; index++)
        {
            var page = document.AddPage();
            page.Size = PageSize.A4;
            using var graphics = XGraphics.FromPdfPage(page);
            var canvas = new PdfCanvas(page, graphics);
            foreach (var (row, y) in pages[index]) row.Draw(canvas, y);
            footer(canvas, index + 1, pages.Count);
        }
        MapCharacters(document, characters);
        using var stream = new MemoryStream();
        document.Save(stream);
        return stream.ToArray();
    }

    private List<List<(PdfRow Row, double Y)>> Paginate()
    {
        List<List<(PdfRow Row, double Y)>> pages = [[]];
        var y = Top;
        void Break(PdfRow next)
        {
            pages.Add([]);
            y = Top;
            if (next.Repeat is { } repeat) Place(repeat);
        }
        void Place(PdfRow row)
        {
            if (pages[^1].Count > 0) y += row.Gap;
            pages[^1].Add((row, y));
            y += row.Height;
        }
        bool Overflows(double height) => pages[^1].Count > 0 && y + height > Bottom;
        for (var index = 0; index < rows.Count;)
        {
            var end = index;
            while (rows[end].KeepWithNext && end < rows.Count - 1) end++;
            var group = rows[index..(end + 1)];
            if (Overflows(group.Sum(row => row.Gap + row.Height))) Break(group[0]);
            foreach (var row in group)
            {
                // Only a group longer than a whole page still overflows here; it continues row by row.
                if (Overflows(row.Gap + row.Height)) Break(row);
                Place(row);
            }
            index = end + 1;
        }
        return pages;
    }

    // PDFsharp 6.2.4 writes characters above U+FFFF (rare Han) into its glyph-to-text map as five hex digits instead of UTF-16, so copying or
    // searching them gives other characters. Replace the map; all text uses one font file, so one map serves the whole document.
    private static void MapCharacters(PdfDocument document, SortedDictionary<ushort, int> characters)
    {
        var map = new StringBuilder("""
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /Adobe-Identity-UCS def
            /CMapType 2 def
            1 begincodespacerange
            <0000> <FFFF>
            endcodespacerange

            """);
        // A block may hold at most 100 entries.
        foreach (var block in characters.Chunk(100))
        {
            map.Append(block.Length).Append(" beginbfchar\n");
            foreach (var (glyph, character) in block)
                map.Append($"<{glyph:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(char.ConvertFromUtf32(character)))}>\n");
            map.Append("endbfchar\n");
        }
        map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        foreach (var font in document.Internals.GetAllObjects().OfType<PdfFont>().Where(font => font.Elements.ContainsKey("/ToUnicode")))
        {
            var stream = new PdfDictionary(document);
            stream.CreateStream(Encoding.ASCII.GetBytes(map.ToString())).Zip();
            document.Internals.AddObject(stream);
            font.Elements["/ToUnicode"] = stream.Reference;
        }
    }
}
