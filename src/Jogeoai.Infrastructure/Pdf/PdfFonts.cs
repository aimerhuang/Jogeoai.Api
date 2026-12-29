using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Jogeoai.Infrastructure.Pdf;

/// <summary>
/// 生成 PDF 用的中文字体：思源黑体常规体（Noto Sans SC，SIL OFL 1.1，授权见 <c>Fonts/OFL.txt</c>），嵌在程序集里，
/// 不依赖镜像里的系统字体。第一次使用时加载，整个进程只加载一次。
/// </summary>
internal static class PdfFonts
{
    private const string Face = "NotoSansSC-Regular";

    // One Unicode font per document: the automatic mode would embed a second subset for lines that are plain Latin.
    private static readonly XPdfFontOptions Options = new(PdfFontEncoding.Unicode);
    private static readonly XFont Coverage;

    // PDFsharp accepts a font resolver once per process and asks it for the file once; its font caches take their own lock.
    static PdfFonts()
    {
        GlobalFontSettings.FontResolver = new EmbeddedFontResolver();
        Coverage = Regular(10);
    }

    /// <summary>常规体。</summary>
    /// <param name="size">字号（磅）。</param>
    internal static XFont Regular(double size) => new(Face, size, XFontStyleEx.Regular, Options);

    /// <summary>粗体，由常规体加描边得到。</summary>
    /// <param name="size">字号（磅）。</param>
    internal static XFont Bold(double size) => new(Face, size, XFontStyleEx.Bold, Options);

    /// <summary>字体里有没有这个字符。</summary>
    internal static bool Has(Rune rune) => GlyphHelper.GlyphIndexFromCodePoint(rune.Value, Coverage) != 0;

    private sealed class EmbeddedFontResolver : IFontResolver
    {
        // The simulated bold reads as a clean medium weight at every size used here, so a second 10 MB file is not shipped.
        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new(Face, bold, italic);

        public byte[] GetFont(string faceName)
        {
            using var stream = typeof(PdfFonts).Assembly.GetManifestResourceStream($"Fonts/{faceName}.ttf")
                ?? throw new InvalidOperationException($"The font {faceName} is not embedded.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }
}
