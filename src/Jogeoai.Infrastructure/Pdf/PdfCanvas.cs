using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Jogeoai.Infrastructure.Pdf;

/// <summary>一页的画布。坐标从左上角算起，单位是磅。</summary>
internal sealed class PdfCanvas(PdfPage page, XGraphics graphics)
{
    /// <summary>写一行文字，在行高内上下居中。</summary>
    internal void Text(string text, XFont font, XBrush brush, double x, double y, double lineHeight) =>
        // 0.88 is the ascent of the ideographic em box. The font's own line metrics leave room for tall scripts and would sit too low.
        graphics.DrawString(text, font, brush, x, y + (lineHeight - font.Size) / 2 + font.Size * 0.88);

    /// <summary>写几行左对齐的文字。</summary>
    internal void Lines(IReadOnlyList<string> lines, XFont font, XBrush brush, double x, double y, double lineHeight)
    {
        for (var index = 0; index < lines.Count; index++) Text(lines[index], font, brush, x, y + index * lineHeight, lineHeight);
    }

    /// <summary>画一条细横线，y 是它的上边缘。</summary>
    internal void Rule(XBrush brush, double x, double y, double width, double thickness) => graphics.DrawRectangle(brush, x, y, width, thickness);

    /// <summary>填充一个圆角矩形。</summary>
    internal void Fill(XBrush brush, double x, double y, double width, double height, double radius) =>
        graphics.DrawRoundedRectangle(brush, x, y, width, height, radius * 2, radius * 2);

    /// <summary>画一个圆角矩形的边框。</summary>
    internal void Border(XPen pen, double x, double y, double width, double height, double radius) =>
        graphics.DrawRoundedRectangle(pen, x, y, width, height, radius * 2, radius * 2);

    /// <summary>填充一个扇形，角度从正上方顺时针算。</summary>
    internal void Sector(XBrush brush, double centerX, double centerY, double radius, double start, double sweep) =>
        graphics.DrawPie(brush, centerX - radius, centerY - radius, radius * 2, radius * 2, start - 90, sweep);

    /// <summary>画一个圆的边框。</summary>
    internal void Circle(XPen pen, double centerX, double centerY, double radius) =>
        graphics.DrawEllipse(pen, centerX - radius, centerY - radius, radius * 2, radius * 2);

    /// <summary>填充一个圆。</summary>
    internal void Disc(XBrush brush, double centerX, double centerY, double radius) =>
        graphics.DrawEllipse(brush, centerX - radius, centerY - radius, radius * 2, radius * 2);

    /// <summary>让一块区域可以点击打开网址。</summary>
    internal void Link(string url, double x, double y, double width, double height) =>
        page.AddWebLink(new PdfRectangle(graphics.Transformer.WorldToDefaultPage(new XRect(x, y, width, height))), url);
}
