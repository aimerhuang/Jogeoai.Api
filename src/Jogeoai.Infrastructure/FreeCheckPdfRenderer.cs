using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure.Pdf;
using PdfSharp.Drawing;

namespace Jogeoai.Infrastructure;

/// <summary>体检报告访客摘要版的 PDF 渲染。</summary>
public sealed class FreeCheckPdfRenderer : IFreeCheckPdfRenderer
{
    /// <inheritdoc />
    public byte[] Render(FreeCheckResult result, string reportUrl)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Unlocked || result.Report is not { } report
            || report.Matrix.Any(cell => cell.Answer is not null || cell.Citations is not null || cell.SourcesWithoutUrl is not null))
            throw new ArgumentException("只能渲染已就绪的访客版报告，不能带有全文或引用明细。", nameof(result));
        if (!Uri.TryCreate(reportUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("报告地址必须是完整的网址。", nameof(reportUrl));
        return new Layout(result, report.ForGuest(), url.AbsoluteUri).Render();
    }

    // Loaded with the first report, not at startup: the font takes 10 MB. The colours are those of the web theme, converted to RGB.
    private static class Style
    {
        internal static readonly XFont Title = PdfFonts.Bold(20), Heading = PdfFonts.Bold(14), Strong = PdfFonts.Bold(11), Number = PdfFonts.Bold(26);
        internal static readonly XFont Body = PdfFonts.Regular(10.5), Small = PdfFonts.Regular(9.5), Note = PdfFonts.Regular(9);
        internal static readonly XBrush Ink = Brush(0x13150F), Muted = Brush(0x63645C), Olive = Brush(0x46571D), White = Brush(0xFFFFFF);
        internal static readonly XBrush Rule = Brush(0xE4E4E0), Band = Brush(0xF4F5F2), Soft = Brush(0xEEF3E1);
        internal static readonly XPen Border = new(Color(0xE4E4E0), 0.8);

        private static XBrush Brush(int rgb) => new XSolidBrush(Color(rgb));

        private static XColor Color(int rgb) => XColor.FromArgb(rgb >> 16, rgb >> 8 & 0xFF, rgb & 0xFF);
    }

    private sealed record Figure(string Label, int Value, string Unit, XBrush Background, XBrush Text);

    private sealed class Layout(FreeCheckResult result, FreeCheckReportView report, string url)
    {
        private const string Title = "AI 搜索品牌可见度体检简报";
        private const double Left = PdfFlow.Left, Width = PdfFlow.Width, Right = Left + Width;
        private readonly PdfFlow flow = new();

        internal byte[] Render()
        {
            Header();
            Comparison();
            if (result.Insight is { } insight) Insight(insight);
            Answers();
            if (report.Sentiment is { } sentiment) Sentiment(sentiment);
            Domains();
            FullReport();
            return flow.Save(Title, Footer);
        }

        private void Header()
        {
            flow.Add(new(24, (canvas, y) =>
            {
                canvas.Fill(Style.Olive, Left, y, 24, 24, 6);
                canvas.Text("J", Style.Heading, Style.White, Left + (24 - flow.Measure("J", Style.Heading)) / 2, y, 24);
                canvas.Text("Jogeo AI", Style.Heading, Style.Ink, Left + 33, y, 24);
            }));
            Paragraph(Title, Style.Title, Style.Ink, 30, gap: 16);
            Facts([
                ("品牌", result.BrandName),
                ("核心品类", result.Category),
                ("对比竞品", result.CompetitorName),
                ("提交时间", $"{BeijingTime(result.RequestedAt, "yyyy-MM-dd HH:mm")}（北京时间）"),
                ("检测平台", string.Join('、', result.Platforms.Select(platform => platform.DisplayName))),
                ("有效回答", $"{result.TotalChecks} 条检测中取得 {report.Matrix.Count(cell => cell.Status == "done")} 条回答")]);
            Paragraph("品牌、品类和竞品名称由提交体检的人填写，Jogeo AI 没有核实。", Style.Small, Style.Muted, 16, gap: 8);
        }

        private void Facts((string Label, string Value)[] facts)
        {
            const double column = (Width - 48) / 2, label = 52;
            var values = facts.Select(fact => flow.Wrap(PdfText.Clean(fact.Value), Style.Body, column - label)).ToArray();
            var heights = values.Chunk(2).Select(pair => pair.Max(lines => lines.Count) * 17 + 5).ToArray();
            var height = heights.Sum() + 19;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Border(Style.Border, Left, y, Width, height, 8);
                y += 12;
                for (var index = 0; index < facts.Length; index++)
                {
                    var x = Left + 14 + index % 2 * (column + 20);
                    canvas.Text(facts[index].Label, Style.Small, Style.Muted, x, y, 17);
                    canvas.Lines(values[index], Style.Body, Style.Ink, x + label, y, 17);
                    if (index % 2 == 1) y += heights[index / 2];
                }
            }, Gap: 12));
        }

        private void Comparison()
        {
            Heading("AI 在品类提问中提到了谁？");
            // Without an analysed answer the counts are unknown, which must not read as "mentioned 0 times".
            if (report.Comparison is { EligibleAnswers: > 0 and var answers, BrandMentions: { } brand, CompetitorMentions: { } competitor })
            {
                Paragraph($"{answers} 条品类回答中，{brand} 条提到你的品牌，{competitor} 条提到竞品。", Style.Body, Style.Ink, 18, keep: true);
                Figures([
                    new($"你的品牌 · {result.BrandName}", brand, "条", Style.Soft, Style.Olive),
                    new($"竞品 · {result.CompetitorName}", competitor, "条", Style.Band, Style.Ink)], keep: true);
            }
            else Paragraph("没有取得可以统计的品类回答。", Style.Body, Style.Ink, 18, keep: true);
            Paragraph("只统计两个品类提问，按你填写的名称查找，写成别名或简称的不算；样本较少，只反映本次采集。", Style.Small, Style.Muted, 16, gap: 8);
        }

        // Written by a model from the answers of this check. Parts without content are left out; the note stands below the first heading that is shown.
        private void Insight(FreeCheckInsight insight)
        {
            var noted = false;
            void Section(string title)
            {
                Heading(title);
                if (noted) return;
                Paragraph("由 AI 根据本次回答整理，引号里是回答原话；说法是否属实，以你掌握的资料为准。标有“对比提问”的，提问里已经写出你和竞品的名称。", Style.Small, Style.Muted, 16, keep: true);
                noted = true;
            }

            if (insight.Headline is not null || insight.Praised.Count + insight.Criticized.Count + insight.CompetitorStrengths.Count + insight.ToVerify.Count > 0)
            {
                Section("AI 是怎么说你的？");
                if (insight.Headline is { } headline) Paragraph(PdfText.Clean(headline), Style.Body, Style.Ink, 18, gap: 6);
                Points("说你好的地方", insight.Praised);
                Points("说你不足的地方", insight.Criticized);
                Points($"说{result.CompetitorName}好的地方", insight.CompetitorStrengths);
                Points("说到你的具体事实，请你核对", insight.ToVerify);
            }
            if (insight.Needs.Count + insight.OtherBrands.Count > 0)
            {
                Section("买家看重什么，AI 提到了谁？");
                if (insight.OtherBrands.Count > 0)
                {
                    Paragraph($"除了你和竞品，{insight.OpenAnswers} 条品类回答里还提到了这些品牌，后面是提到它的回答条数（换了写法的可能漏算），最多列 8 个。", Style.Small, Style.Muted, 16, keep: true);
                    // With the unit: "小米 6" would be a phone.
                    Names("还提到的品牌", [.. insight.OtherBrands.Select(brand => (brand.Name, $" {brand.Answers} 条"))]);
                }
                if (insight.Needs.Count > 0)
                    Paragraph("回答里和下面这些需求放在一起说的品牌，只是举例，不一定列全。", Style.Small, Style.Muted, 16, gap: insight.OtherBrands.Count > 0 ? 10 : 0, keep: true);
                foreach (var need in insight.Needs) Names(need.Need, [.. need.Brands.Select(brand => (brand, ""))]);
            }
            if (insight.Actions.Count == 0) return;
            Section("接下来先做什么？");
            for (var index = 0; index < insight.Actions.Count; index++)
            {
                var action = insight.Actions[index];
                Paragraph($"{index + 1}. {PdfText.Clean(action.Title)}", Style.Strong, Style.Ink, 19, gap: index == 0 ? 6 : 12, keep: true);
                Paragraph(PdfText.Clean(action.How), Style.Body, Style.Ink, 18, gap: 2, keep: true);
                Paragraph($"依据：{PdfText.Clean(string.Join('、', action.Platforms))}的回答", Style.Small, Style.Muted, 16, gap: 2);
            }
        }

        private void Points(string label, IReadOnlyList<FreeCheckInsightPoint> points)
        {
            if (points.Count == 0) return;
            Paragraph(PdfText.Clean(label), Style.Strong, Style.Olive, 20, gap: 12, keep: true);
            foreach (var point in points)
            {
                Paragraph(PdfText.Clean(point.Point), Style.Body, Style.Ink, 18, gap: 5, keep: true);
                for (var index = 0; index < point.Quotes.Count; index++)
                {
                    var quote = point.Quotes[index];
                    var lines = flow.Wrap($"{PdfText.Clean(quote.DisplayName)}{(quote.PromptIndex < 2 ? "" : "（对比提问）")}：“{PdfText.Clean(quote.Text)}”", Style.Small, Width - 12);
                    flow.Add(new(lines.Count * 16, (canvas, y) =>
                    {
                        canvas.Fill(Style.Rule, Left, y + 2, 2, lines.Count * 16 - 4, 1);
                        canvas.Lines(lines, Style.Small, Style.Muted, Left + 12, y, 16);
                    }, Gap: 1, KeepWithNext: index < point.Quotes.Count - 1));
                }
            }
        }

        private void Names(string title, (string Name, string Suffix)[] brands)
        {
            const double column = 170;
            var label = flow.Wrap(PdfText.Clean(title), Style.Strong, column - 12);
            var placed = new List<(string Text, bool Own, double X, double Y)>();
            var (x, top) = (Left + column, 7d);
            foreach (var (name, suffix) in brands)
            {
                var own = name == result.BrandName;
                // A name wider than the column continues on the next line.
                foreach (var text in flow.Wrap(PdfText.Clean(name) + suffix, own ? Style.Strong : Style.Body, Width - column))
                {
                    var size = flow.Measure(text, own ? Style.Strong : Style.Body);
                    if (x > Left + column && x + size > Right) (x, top) = (Left + column, top + 18);
                    placed.Add((text, own, x, top));
                    x += size + 18;
                }
            }
            var height = Math.Max(top + 18, 7 + label.Count * 18) + 7;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Lines(label, Style.Strong, Style.Ink, Left, y + 7, 18);
                foreach (var (text, own, left, line) in placed) canvas.Text(text, own ? Style.Strong : Style.Body, own ? Style.Olive : Style.Ink, left, y + line, 18);
                canvas.Rule(Style.Rule, Left, y + height - 0.8, Width, 0.8);
            }));
        }

        private void Answers()
        {
            Heading("逐题查看平台回答");
            for (var index = 0; index < result.Prompts.Count; index++)
            {
                var question = PdfText.Clean(result.Prompts[index]);
                Question(index < 2 ? "品类提问" : "对比提问", question, gap: index == 0 ? 0 : 20);
                var again = flow.Wrap($"{question}（续）", Style.Small, Width);
                var repeat = new PdfRow(again.Count * 16, (canvas, y) => canvas.Lines(again, Style.Small, Style.Muted, Left, y, 16));
                var first = true;
                foreach (var cell in report.Matrix.Where(cell => cell.PromptIndex == index))
                {
                    Answer(cell, first ? null : repeat);
                    first = false;
                }
            }
        }

        private void Question(string kind, string question, double gap)
        {
            var tag = flow.Measure(kind, Style.Note) + 14;
            var lines = flow.Wrap(question, Style.Strong, Width - tag - 34);
            var height = lines.Count * 19 + 14;
            flow.Add(new(height, (canvas, y) =>
            {
                canvas.Fill(Style.Band, Left, y, Width, height, 6);
                canvas.Fill(Style.White, Left + 12, y + 8.5, tag, 16, 3);
                canvas.Border(Style.Border, Left + 12, y + 8.5, tag, 16, 3);
                canvas.Text(kind, Style.Note, Style.Muted, Left + 19, y + 8.5, 16);
                canvas.Lines(lines, Style.Strong, Style.Ink, Left + tag + 22, y + 7, 19);
            }, gap, KeepWithNext: true));
        }

        // repeat is the current question, shown again when this block starts a new page; null for the block right below the question.
        private void Answer(FreeCheckCell cell, PdfRow? repeat)
        {
            List<(string Text, XFont Font, XBrush Brush)> parts =
                [.. flow.Wrap(PdfText.Clean(cell.DisplayName), Style.Strong, Width).Select(name => (name, Style.Strong, Style.Ink))];
            if (cell.Status == "done")
            {
                parts.Add(Mention("你的品牌", cell.BrandMentioned, Style.Olive));
                parts.Add(Mention("竞品", cell.CompetitorMentioned, Style.Ink));
                if (cell is { BrandMentioned: true, CompetitorMentioned: true, BrandRank: 1 or 2 })
                    parts.Add((cell.BrandRank == 1 ? "先于竞品被提到" : "晚于竞品被提到", Style.Small, Style.Ink));
                if (cell.CitationCount is { } citations) parts.Add(($"引用 {citations} 个来源", Style.Small, Style.Muted));
            }
            else parts.Add((cell.Status == "no_answer" ? "平台没有给出回答" : "本次未采集到", Style.Small, Style.Muted));

            var placed = new List<(string Text, XFont Font, XBrush Brush, double X, double Y)>();
            var (x, top) = (Left, 10d);
            foreach (var (text, font, brush) in parts)
            {
                var size = flow.Measure(text, font);
                if (x > Left && x + size > Right) (x, top) = (Left, top + 18);
                placed.Add((text, font, brush, x, top));
                x += size + 16;
            }
            var summary = flow.Wrap(PdfText.Clean(cell.Summary), Style.Body, Width);
            flow.Add(new(top + 18, (canvas, y) =>
            {
                if (repeat is not null) canvas.Rule(Style.Rule, Left, y, Width, 0.8);
                foreach (var part in placed) canvas.Text(part.Text, part.Font, part.Brush, part.X, y + part.Y, 18);
            }, Gap: repeat is null ? 0 : 8, KeepWithNext: summary.Count > 0, Repeat: repeat));
            for (var index = 0; index < summary.Count; index++)
            {
                var line = summary[index];
                flow.Add(new(17.5, (canvas, y) => canvas.Text(line, Style.Body, Style.Ink, Left, y, 17.5),
                    Gap: index == 0 ? 3 : 0, KeepWithNext: index < summary.Count - 1, Repeat: repeat));
            }
        }

        private static (string, XFont, XBrush) Mention(string subject, bool? mentioned, XBrush brush) => mentioned switch
        {
            true => ($"{subject}：提到", Style.Small, brush),
            false => ($"{subject}：未提到", Style.Small, Style.Muted),
            null => ($"{subject}：暂无分析", Style.Small, Style.Muted)
        };

        private void Sentiment(FreeCheckSentiment sentiment)
        {
            Heading("回答如何评价你的品牌");
            Paragraph($"共 {sentiment.Total} 条回答已有情感判定。", Style.Body, Style.Ink, 18, keep: true);
            Figures([
                new("正面", sentiment.Positive, "条", Style.Soft, Style.Olive),
                new("中性", sentiment.Neutral, "条", Style.Band, Style.Ink),
                new("负面", sentiment.Negative, "条", Style.Band, Style.Ink)], keep: false);
        }

        private void Domains()
        {
            Heading("AI 引用的来源网站");
            if (report.Domains.Count == 0) Paragraph("本次回答没有可统计的来源网站。", Style.Body, Style.Ink, 18);
            for (var index = 0; index < report.Domains.Count; index++)
            {
                var number = $"{index + 1}";
                var name = flow.Wrap(PdfText.Clean(report.Domains[index].Domain), Style.Body, Width - 120);
                var count = $"{report.Domains[index].Count} 次引用";
                var height = name.Count * 17 + 11;
                flow.Add(new(height, (canvas, y) =>
                {
                    canvas.Text(number, Style.Small, Style.Muted, Left, y + 5, 17);
                    canvas.Lines(name, Style.Body, Style.Ink, Left + 20, y + 5, 17);
                    canvas.Text(count, Style.Small, Style.Muted, Right - flow.Measure(count, Style.Small), y + 5, 17);
                    canvas.Rule(Style.Rule, Left, y + height - 0.8, Width, 0.8);
                }, KeepWithNext: index < report.Domains.Count - 1 || report.LockedDomainCount > 0));
            }
            if (report.LockedDomainCount > 0) Paragraph($"另有 {report.LockedDomainCount} 个来源网站，注册后可见。", Style.Small, Style.Muted, 16, gap: 8);
        }

        private void FullReport()
        {
            const double inner = Width - 32;
            var text = flow.Wrap("在网页打开这份报告并免费注册，可以查看每条回答的全文和引用链接。", Style.Body, inner);
            // An address too long for one line breaks before its last segment, the report token.
            string[] address = flow.Measure(url, Style.Small) <= inner ? [url]
                : [.. flow.Wrap(url[..(url.LastIndexOf('/') + 1)], Style.Small, inner), .. flow.Wrap(url[(url.LastIndexOf('/') + 1)..], Style.Small, inner)];
            var height = 82 + text.Count * 18 + address.Length * 16;
            flow.Add(new(height, (canvas, y) =>
            {
                const double x = Left + 16;
                canvas.Fill(Style.Soft, Left, y, Width, height, 8);
                canvas.Text("查看完整回答和引用链接", Style.Heading, Style.Ink, x, y + 14, 22);
                canvas.Lines(text, Style.Body, Style.Ink, x, y + 42, 18);
                y += 46 + text.Count * 18;
                foreach (var line in address)
                {
                    var size = flow.Measure(line, Style.Small);
                    canvas.Text(line, Style.Small, Style.Olive, x, y, 16);
                    canvas.Rule(Style.Olive, x, y + 14, size, 0.5);
                    canvas.Link(url, x, y, size, 16);
                    y += 16;
                }
                canvas.Text($"链接在 {BeijingTime(result.ExpiresAt, "yyyy-MM-dd")} 前有效（北京时间）。", Style.Small, Style.Muted, x, y + 6, 16);
            }, Gap: 28));
        }

        private void Footer(PdfCanvas canvas, int page, int pages)
        {
            var number = $"第 {page} / {pages} 页";
            canvas.Rule(Style.Rule, Left, PdfFlow.FooterTop, Width, 0.8);
            canvas.Text("结果来自本次采集，AI 回答会随时间和提问方式变化。", Style.Note, Style.Muted, Left, PdfFlow.FooterTop + 6, 14);
            canvas.Text(number, Style.Note, Style.Muted, Right - flow.Measure(number, Style.Note), PdfFlow.FooterTop + 6, 14);
        }

        private void Heading(string text) =>
            flow.Add(new(28, (canvas, y) => canvas.Text(text, Style.Heading, Style.Ink, Left, y, 22), Gap: 24, KeepWithNext: true));

        private void Paragraph(string text, XFont font, XBrush brush, double lineHeight, double gap = 0, bool keep = false)
        {
            var lines = flow.Wrap(text, font, Width);
            flow.Add(new(lines.Count * lineHeight, (canvas, y) => canvas.Lines(lines, font, brush, Left, y, lineHeight), gap, keep));
        }

        private void Figures(Figure[] figures, bool keep)
        {
            var width = (Width - (figures.Length - 1) * 12) / figures.Length;
            var labels = figures.Select(figure => flow.Wrap(PdfText.Clean(figure.Label), Style.Small, width - 28)).ToArray();
            var numberTop = labels.Max(lines => lines.Count) * 16 + 14;
            var height = numberTop + 46;
            flow.Add(new(height, (canvas, y) =>
            {
                for (var index = 0; index < figures.Length; index++)
                {
                    var (_, value, unit, background, brush) = figures[index];
                    var x = Left + index * (width + 12) + 14;
                    canvas.Fill(background, x - 14, y, width, height, 8);
                    canvas.Lines(labels[index], Style.Small, brush, x, y + 12, 16);
                    canvas.Text($"{value}", Style.Number, brush, x, y + numberTop, 34);
                    canvas.Text(unit, Style.Small, brush, x + flow.Measure($"{value}", Style.Number) + 5, y + numberTop + 15, 16);
                }
            }, Gap: 10, KeepWithNext: keep));
        }

        // China has used one time zone without daylight saving since 1991, so the container needs no time zone data.
        private static string BeijingTime(DateTimeOffset time, string format) =>
            time.ToOffset(TimeSpan.FromHours(8)).ToString(format, CultureInfo.InvariantCulture);
    }
}
