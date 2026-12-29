using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure.Pdf;
using Jogeoai.Infrastructure.SiteCheck;
using PdfSharp.Drawing;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>官网诊断报告的 PDF，内容与网页版一致，样式见任务 12-28-site-report-management 的样稿。</summary>
public sealed class SiteReportPdfRenderer : ISiteReportPdfRenderer
{
    /// <inheritdoc />
    public byte[] Render(SiteReportRecord report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report is not { Result: { } result, Diagnosis: { } diagnosis }) throw new ArgumentException("只能渲染已完成的报告。", nameof(report));
        return new Layout($"{PdfText.Clean(report.BrandName ?? report.Host)}官网诊断报告", result, diagnosis).Render();
    }

    // Loaded with the first report, not at startup: the font takes 10 MB. The colours are those of the web theme, converted to RGB.
    private static class Style
    {
        internal static readonly XFont Cover = PdfFonts.Bold(24), Title = PdfFonts.Bold(18), Heading = PdfFonts.Bold(16), Strong = PdfFonts.Bold(12);
        internal static readonly XFont Lead = PdfFonts.Regular(11.5), Body = PdfFonts.Regular(10.5), Small = PdfFonts.Regular(9.5), Note = PdfFonts.Regular(9);
        internal static readonly XBrush Ink = Brush(0x13150F), Muted = Brush(0x63645C), Olive = Brush(0x46571D), White = Brush(0xFFFFFF);
        internal static readonly XBrush Rule = Brush(0xE4E4E0), Band = Brush(0xF4F5F2), Soft = Brush(0xEEF3E1), Mark = Brush(0xE3EDBE);
        internal static readonly XBrush Deep = Brush(0x303A18), Pale = Brush(0xF0F2EA), Dim = Brush(0xB9C0A6);
        internal static readonly XPen Ring = new(Color(0x55623A), 0.8);
        // Tag text, its colours, how far the wedge reaches, and the wedge's colour on the dark cover.
        private static readonly Level Good = new("表现良好", Soft, Olive, 3, Brush(0xC9E07D)), Fair = new("可以提升", Brush(0xFDF3E0), Brush(0x744A12), 2, Brush(0xD9B777)),
            Poor = new("明显短板", Brush(0xFCEBE9), Brush(0x99282A), 1, Brush(0xDD6E5C));
        internal static readonly Level[] Levels = [Good, Fair, Poor];

        internal static Level LevelOf(string level) => level switch { "strong" => Good, "weak" => Poor, _ => Fair };

        private static XBrush Brush(int rgb) => new XSolidBrush(Color(rgb));

        private static XColor Color(int rgb) => XColor.FromArgb(rgb >> 16, rgb >> 8 & 0xFF, rgb & 0xFF);
    }

    private sealed record Level(string Text, XBrush Back, XBrush Fore, int Steps, XBrush Wedge);

    private sealed class Layout(string title, SiteCheckResult result, SiteDiagnosis diagnosis)
    {
        private const double Left = PdfFlow.Left, Width = PdfFlow.Width, Right = Left + Width, PageHeight = 732;
        private readonly PdfFlow flow = new();

        internal byte[] Render()
        {
            Cover();
            if (result.Pages.Count(page => page.Status == "read") == 1)
                Paragraph("这次只读到了首页，其他页面没有读到或在别的域名，下面的结论只针对首页。", Style.Body, Style.Ink, 18, 14);
            Priorities();
            Introduction();
            var missing = SiteDiagnosisRules.Dimensions.Where(known => diagnosis.Dimensions.All(dimension => dimension.Key != known.Key)).Select(known => known.Title).ToArray();
            Section("六个维度，逐项看", missing.Length == 0 ? null : $"{string.Join("、", missing)}这次没有得出可靠的结论，没有列出。");
            foreach (var dimension in diagnosis.Dimensions) Dimension(dimension);
            Appendix();
            return flow.Save(title, Footer);
        }

        private void Cover()
        {
            const double inner = Width - 64, x = Left + 32;
            // A brand name may have 200 characters.
            var (font, line) = flow.Wrap(title, Style.Cover, inner).Count <= 3 ? (Style.Cover, 34d) : (Style.Heading, 24d);
            var name = flow.Wrap(title, font, inner);
            var lead = flow.Wrap(PdfText.Clean(diagnosis.Conclusion), Style.Lead, inner);
            var above = 62 + name.Count * line + lead.Count * 21 + 34;
            // The figure gives way when the text is long; the cover always fits one page.
            var figure = Math.Clamp(PageHeight - above - 52, 200, 330);
            var height = above + figure + 52;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Fill(Style.Deep, Left, y, Width, height, 14);
                canvas.Text(PdfText.Clean(new Uri(result.FinalUrl ?? result.Url).Host), Style.Body, Style.Dim, x, y + 28, 16);
                canvas.Lines(name, font, Style.White, x, y + 48, line);
                var top = y + 58 + name.Count * line;
                canvas.Lines(lead, Style.Lead, Style.Pale, x, top, 21);
                top += lead.Count * 21 + 8;
                var date = result.CheckedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture);
                canvas.Text($"{date}诊断，读取 {result.Pages.Count(page => page.Status == "read")} 个页面", Style.Note, Style.Dim, x, top, 16);
                Overview(canvas, Left + Width / 2, top + 20 + figure / 2, figure / 330);
                top += figure + 24;
                var legend = Left + Width / 2 - 118;
                foreach (var level in Style.Levels)
                {
                    canvas.Fill(level.Wedge, legend, top + 4, 8, 8, 1.5);
                    canvas.Text(level.Text, Style.Note, Style.Pale, legend + 13, top, 16);
                    legend += 82;
                }
                const string note = "每一片是一个细分项，越长越好";
                canvas.Text(note, Style.Note, Style.Dim, Left + (Width - flow.Measure(note, Style.Note)) / 2, top + 16, 16);
            }));
        }

        // Six sectors, one wedge for every factor; its length and colour are the level. The same figure as on the page.
        private void Overview(PdfCanvas canvas, double x, double y, double scale)
        {
            const double sector = 60, gap = 3;
            var (hole, step) = (34 * scale, 35 * scale);
            for (var ring = 1; ring <= 3; ring++) canvas.Circle(Style.Ring, x, y, hole + ring * step);
            for (var index = 0; index < diagnosis.Dimensions.Count; index++)
            {
                var dimension = diagnosis.Dimensions[index];
                var levels = dimension.FactorLevels;
                var sweep = (sector - 2 * gap) / Math.Max(1, levels.Count);
                for (var order = 0; order < levels.Count; order++)
                {
                    var level = Style.LevelOf(levels[order]);
                    canvas.Sector(level.Wedge, x, y, hole + level.Steps * step, index * sector - sector / 2 + gap + order * sweep + 0.7, sweep - 1.4);
                }
                var angle = index * sector * Math.PI / 180;
                var name = ShortTitle(dimension);
                var size = flow.Measure(name, Style.Body);
                var far = hole + 3 * step + 16;
                var start = (index % 6) switch { 0 or 3 => size / 2, 1 or 2 => 6, _ => size - 6 };
                canvas.Text(name, Style.Body, Style.White, x + far * Math.Sin(angle) - start, y - far * Math.Cos(angle) - 8, 16);
            }
            canvas.Disc(Style.Deep, x, y, hole);
        }

        private static string ShortTitle(SiteDimension dimension) => dimension.Key switch
        {
            "quotable" => "可引用性", "authority" => "权威证据", "coverage" => "客户问题", "distinct" => "差异时效", _ => dimension.Title
        };

        private void Priorities()
        {
            if (diagnosis.Priorities.Count == 0) return;
            Section($"先做这 {diagnosis.Priorities.Count} 件事", "最值得做的排在前面。");
            for (var index = 0; index < diagnosis.Priorities.Count; index++)
            {
                const double pad = 34;
                var item = diagnosis.Priorities[index];
                var name = flow.Wrap(PdfText.Clean(item.Title), Style.Strong, Width - pad);
                var number = $"{index + 1}";
                flow.Add(new(name.Count * 20, (canvas, y) =>
                {
                    canvas.Disc(Style.Olive, Left + 11, y + 10, 11);
                    canvas.Text(number, Style.Strong, Style.White, Left + 11 - flow.Measure(number, Style.Strong) / 2, y - 1, 22);
                    canvas.Lines(name, Style.Strong, Style.Ink, Left + pad, y, 20);
                }, index == 0 ? 12 : 24, KeepWithNext: true));
                var dimension = diagnosis.Dimensions.FirstOrDefault(dimension => dimension.Key == item.Dimension)?.Title;
                Paragraph($"{SiteDiagnosisRules.SeverityOf(item, diagnosis.Dimensions) switch { 0 => "严重", 1 => "重要", _ => "一般" }}{(dimension is null ? "" : $"　{dimension}")}", Style.Small, Style.Olive, 16, 1, true, pad);
                Paragraph(PdfText.Clean(item.Why), Style.Body, Style.Muted, 17.5, 4, true, pad);
                Paragraph("怎么做", Style.Small, Style.Muted, 16, 8, true, pad);
                Paragraph(PdfText.Clean(item.How), Style.Body, Style.Ink, 17.5, 0, item.Example is not null, pad);
                if (item.Example is { } example) Reference(PdfText.Clean(example), pad);
            }
        }

        private void Introduction()
        {
            if (diagnosis.Introduction is not { } introduction)
            {
                if (diagnosis.Unclear.Count > 0) Section("客户会问，官网里读不出来的", "只凭这次读到的官网内容整理。");
                Unclear();
                return;
            }
            Section("客户问起你，AI 能这样回答", "只凭这次读到的官网内容整理。");
            var lines = flow.Wrap(PdfText.Clean(introduction), Style.Lead, Width - 36);
            var height = lines.Count * 20 + 32;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Fill(Style.Soft, Left, y, Width, height, 8);
                canvas.Lines(lines, Style.Lead, Style.Ink, Left + 18, y + 16, 20);
            }, 10));
            if (diagnosis.Unclear.Count > 0) Paragraph("再往下问，官网里就读不出来了", Style.Strong, Style.Ink, 20, 16, true);
            Unclear();
        }

        private void Unclear()
        {
            foreach (var item in diagnosis.Unclear)
            {
                var text = flow.Wrap(PdfText.Clean(item), Style.Body, Width - 14);
                flow.Add(new(text.Count * 18, (canvas, y) =>
                {
                    canvas.Disc(Style.Olive, Left + 3, y + 9, 1.8);
                    canvas.Lines(text, Style.Body, Style.Ink, Left + 14, y, 18);
                }, 3));
            }
        }

        private void Dimension(SiteDimension dimension)
        {
            var name = PdfText.Clean(dimension.Title);
            flow.Add(new(26, (canvas, y) =>
            {
                canvas.Text(name, Style.Heading, Style.Ink, Left, y, 26);
                Tag(canvas, dimension.Level, Left + flow.Measure(name, Style.Heading) + 12, y + 5);
            }, 30, KeepWithNext: true));
            Paragraph(PdfText.Clean(dimension.Conclusion), Style.Body, Style.Ink, 18, 6, true);
            foreach (var factor in dimension.Factors) Factor(factor);
            if (dimension.Improvements.Count == 0) return;
            Paragraph("这个维度的建议", Style.Strong, Style.Olive, 20, 8, true);
            foreach (var item in dimension.Improvements)
            {
                var order = 1 + diagnosis.Priorities.TakeWhile(priority => priority.Dimension != item.Dimension || priority.Title != item.Title).Count();
                if (order <= diagnosis.Priorities.Count)
                {
                    Paragraph($"{PdfText.Clean(item.Title)}（优先事项第 {order} 件，做法见前文）", Style.Body, Style.Ink, 18, 8);
                    continue;
                }
                Paragraph(PdfText.Clean(item.Title), Style.Strong, Style.Ink, 19, 10, true);
                Paragraph(PdfText.Clean(item.Why), Style.Body, Style.Muted, 17.5, 1, true);
                Paragraph($"怎么做：{PdfText.Clean(item.How)}", Style.Body, Style.Ink, 17.5, 3, item.Example is not null);
                if (item.Example is { } example) Reference(PdfText.Clean(example), 0);
            }
        }

        private void Factor(SiteFactor factor)
        {
            const double column = 112;
            var name = flow.Wrap(PdfText.Clean(factor.Name), Style.Strong, column - 12);
            var finding = flow.Wrap(PdfText.Clean(factor.Finding), Style.Body, Width - column);
            var quote = factor.Quote is null ? [] : flow.Wrap(PdfText.Clean(factor.Quote), Style.Body, Width - column - 6);
            var source = quote.Count > 0 && result.Pages.FirstOrDefault(page => page.Url == factor.Page) is { } page ? $"摘自{PageKind(page.Kind)}" : null;
            var height = Math.Max(name.Count * 18 + 24, finding.Count * 17.5 + (quote.Count > 0 ? quote.Count * 18.5 + 6 : 0) + (source is null ? 0 : 15)) + 20;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Rule(Style.Rule, Left, y, Width, 0.8);
                y += 10;
                canvas.Lines(name, Style.Strong, Style.Ink, Left, y, 18);
                Tag(canvas, factor.Level, Left, y + name.Count * 18 + 3);
                canvas.Lines(finding, Style.Body, Style.Ink, Left + column, y, 17.5);
                y += finding.Count * 17.5 + 6;
                foreach (var line in quote)
                {
                    canvas.Fill(Style.Mark, Left + column - 2, y + 2, flow.Measure(line, Style.Body) + 5, 14.5, 1);
                    canvas.Text(line, Style.Body, Style.Ink, Left + column, y, 18.5);
                    y += 18.5;
                }
                if (source is not null) canvas.Text(source, Style.Note, Style.Muted, Left + column, y, 15);
            }, 8));
        }

        private void Appendix()
        {
            Section($"附录：{result.Items.Count} 项技术检查，通过 {result.Passed} 项");
            foreach (var item in result.Items)
                Row(item.Title, item.Evidence, item.Status switch { "pass" => "通过", "issue" => "有问题", _ => "没读到" });
            Paragraph("各家爬虫能不能进来", Style.Strong, Style.Ink, 20, 22, true);
            Paragraph("只看 robots.txt 的规则，看不出防火墙有没有拦截。标“仅供参考”的名称没有查到官方说明。", Style.Small, Style.Muted, 16, 0, true);
            foreach (var crawler in result.Crawlers)
                Row(crawler.Name, $"{crawler.Vendor}，{crawler.Purpose switch { "search" => "搜索和问答", "training" => "模型训练", _ => "仅供参考" }}",
                    crawler.Allowed switch { true => "允许", false => "不允许", null => "没读到" });
            Paragraph("读取了哪些页面", Style.Strong, Style.Ink, 20, 22, true);
            foreach (var page in result.Pages)
                Row(PageKind(page.Kind), page.Url, page.Status switch
                {
                    "read" => string.Create(CultureInfo.InvariantCulture, $"读到 {page.TextLength ?? 0:N0} 字"), "skipped" => "没有读取", _ => "没读到"
                });
            Paragraph("只抽查了部分页面，不代表全站。", Style.Small, Style.Muted, 16, 16);
        }

        private static string PageKind(string kind) => kind switch
        {
            "home" => "首页", "about" => "公司介绍", "product" => "产品或服务", "proof" => "资质或案例", "article" => "文章栏目",
            "detail" => "产品详情", "post" => "文章", "faq" => "常见问题", "contact" => "联系方式", _ => "其他页面"
        };

        private void Row(string name, string detail, string state)
        {
            var left = flow.Wrap(PdfText.Clean(name), Style.Body, 118);
            var middle = flow.Wrap(PdfText.Clean(detail), Style.Small, Width - 210);
            var height = Math.Max(left.Count * 17, middle.Count * 16) + 12;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Lines(left, Style.Body, Style.Ink, Left, y + 6, 17);
                canvas.Lines(middle, Style.Small, Style.Muted, Left + 128, y + 6, 16);
                canvas.Text(state, Style.Small, Style.Ink, Right - flow.Measure(state, Style.Small), y + 6, 17);
                canvas.Rule(Style.Rule, Left, y + height - 0.8, Width, 0.8);
            }));
        }

        private static void Tag(PdfCanvas canvas, string level, double x, double y)
        {
            var (text, back, fore, _, _) = Style.LevelOf(level);
            canvas.Fill(back, x, y, 50, 17, 3);
            canvas.Text(text, Style.Note, fore, x + 7, y, 17);
        }

        private void Reference(string text, double pad)
        {
            var lines = flow.Wrap(text, Style.Body, Width - pad - 28);
            var height = lines.Count * 17.5 + 34;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Fill(Style.Band, Left + pad, y, Width - pad, height, 3);
                canvas.Rule(Style.Olive, Left + pad, y, 2.5, height);
                canvas.Text("参考写法，【】里换成真实信息", Style.Note, Style.Muted, Left + pad + 14, y + 8, 16);
                canvas.Lines(lines, Style.Body, Style.Ink, Left + pad + 14, y + 25, 17.5);
            }, 9));
        }

        private void Section(string text, string? note = null)
        {
            flow.Add(new(28, (canvas, y) => canvas.Text(text, Style.Title, Style.Ink, Left, y, 28), 38, KeepWithNext: true));
            if (note is not null) Paragraph(note, Style.Small, Style.Muted, 16, 2, true);
        }

        private void Paragraph(string text, XFont font, XBrush brush, double lineHeight, double gap, bool keep = false, double pad = 0)
        {
            var lines = flow.Wrap(text, font, Width - pad);
            flow.Add(new(lines.Count * lineHeight, (canvas, y) => canvas.Lines(lines, font, brush, Left + pad, y, lineHeight), gap, keep));
        }

        private void Footer(PdfCanvas canvas, int page, int pages)
        {
            var number = $"第 {page} / {pages} 页";
            var name = $"Jogeo AI　{title}";
            canvas.Rule(Style.Rule, Left, PdfFlow.FooterTop, Width, 0.8);
            canvas.Text(flow.Wrap(name, Style.Note, Width - 80)[0], Style.Note, Style.Muted, Left, PdfFlow.FooterTop + 6, 14);
            canvas.Text(number, Style.Note, Style.Muted, Right - flow.Measure(number, Style.Note), PdfFlow.FooterTop + 6, 14);
        }
    }
}
