using Jogeoai.Domain;
using Jogeoai.Infrastructure.SiteReports;
using UglyToad.PdfPig;

namespace Jogeoai.Tests;

/// <summary>官网诊断报告 PDF：内容与网页版一致，长内容不越界、不丢字。</summary>
public sealed class SiteReportPdfTests
{
    [Fact]
    public void ShowsTheWholeReportInReadingOrder()
    {
        using var pdf = Render(SiteReportFakes.Record(brand: "优联科技"));
        InOrder(Text(pdf), "www.example.test", "优联科技官网诊断报告", "总体结论", "2026年12月29日诊断，读取1个页面", "表现良好可以提升明显短板",
            "先做这5件事", "1建议0", "重要维度0", "为什么怎么做怎么做", "参考写法，【】里换成真实信息【补充】", "2建议1", "严重维度1", "5建议4",
            "客户问起你，AI能这样回答", "AI会这样介绍。", "再往下问，官网里就读不出来了", "价格多少",
            "六个维度，逐项看", "维度0可以提升结论0", "细分一", "写明了。原话摘自首页", "细分二", "没有看到。", "这个维度的建议", "建议0（优先事项第1件，做法见前文）",
            "维度5明显短板结论5", "建议5为什么怎么做：怎么做",
            "附录：1项技术检查，通过11项", "正文可读正文320字有问题", "GPTBotOpenAI，模型训练允许", "读取了哪些页面", "首页https://www.example.test/读到320字", "只抽查了部分页面，不代表全站。");
        Assert.DoesNotContain("由AI整理", Text(pdf));
        Assert.Equal("优联科技官网诊断报告", pdf.Information.Title);
        AssertInside(pdf);
    }

    [Fact]
    public void LongTextStaysOnThePageAndNothingIsLost()
    {
        var paragraph = string.Concat(Enumerable.Range(0, 60).Select(index => $"第{index}段说明写在这里，"));
        var report = SiteReportFakes.Record(brand: string.Concat(Enumerable.Repeat("很长的品牌名称", 12)));
        var diagnosis = report.Diagnosis!;
        report = report with
        {
            Diagnosis = diagnosis with
            {
                Conclusion = paragraph[..320], Introduction = paragraph[..320],
                Priorities = [.. diagnosis.Priorities.Select(item => item with { How = paragraph, Example = paragraph })],
                Dimensions = [.. diagnosis.Dimensions.Select(item => item with { Factors = [.. item.Factors.Select(factor => factor with { Finding = paragraph, Quote = paragraph })] })],
            },
            Result = report.Result! with { Pages = [new($"https://www.example.test/{new string('a', 400)}", "home", "read", 320)] },
        };
        using var pdf = Render(report);
        var text = Text(pdf);
        Assert.Contains(new string('a', 400), text);
        // Five ideas with two texts each, six dimensions with two factors of two texts each.
        Assert.Equal(5 * 2 + 6 * 2 * 2, text.Split("第59段说明写在这里，").Length - 1);
        Assert.True(pdf.GetPage(1).Text.Contains("每一片是一个细分项", StringComparison.Ordinal), "The cover takes one page.");
        AssertInside(pdf);
    }

    [Fact]
    public void AVeryLongBrandNameStaysOnTheCover()
    {
        var report = SiteReportFakes.Record(brand: string.Concat(Enumerable.Repeat("品牌", 100)));
        using var pdf = Render(report with { Diagnosis = report.Diagnosis! with { Conclusion = new string('结', 320) } });
        var cover = pdf.GetPage(1);
        Assert.Equal(320, cover.Text.Count(letter => letter == '结'));
        Assert.Contains("每一片是一个细分项", cover.Text);
        Assert.All(cover.Letters.Where(letter => letter.Value == "细"), letter => Assert.True(letter.StartBaseLine.Y > 60));
        AssertInside(pdf);
    }

    [Fact]
    public void WhatIsMissingIsSaid()
    {
        var report = SiteReportFakes.Record();
        var diagnosis = report.Diagnosis!;
        using var pdf = Render(report with { Diagnosis = diagnosis with { Introduction = null, Dimensions = [.. diagnosis.Dimensions.Where(dimension => dimension.Key != "authority")] } });
        InOrder(Text(pdf), "这次只读到了首页，其他页面没有读到或在别的域名，下面的结论只针对首页。", "客户会问，官网里读不出来的", "价格多少", "六个维度，逐项看", "权威与证据这次没有得出可靠的结论，没有列出。");
        Assert.DoesNotContain("AI能这样回答", Text(pdf));
    }

    [Fact]
    public void AReportWithoutABrandOrWithUnknownValuesIsStillRendered()
    {
        var report = SiteReportFakes.Record(brand: null);
        var diagnosis = report.Diagnosis! with { Introduction = null, Unclear = [], Priorities = [] };
        report = report with { Diagnosis = diagnosis, Result = report.Result! with { Pages = [new("https://www.example.test/x", "new-kind", "skipped", null)], Crawlers = [new("X", "Y", "?", null)] } };
        using var pdf = Render(report);
        InOrder(Text(pdf), "www.example.test官网诊断报告", "六个维度，逐项看", "XY，仅供参考没读到", "其他页面https://www.example.test/x没有读取");
        Assert.DoesNotContain("先做这", Text(pdf));
        Assert.Throws<ArgumentException>(() => new SiteReportPdfRenderer().Render(SiteReportFakes.Record(SiteReportStatus.Generating)));
    }

    private static PdfDocument Render(SiteReportRecord report) => PdfDocument.Open(new SiteReportPdfRenderer().Render(report));

    // The footer repeats on every page and would split what runs over two of them.
    private static string Text(PdfDocument pdf) => string.Concat(pdf.GetPages().SelectMany(page => page.Letters)
        .Where(letter => letter.StartBaseLine.Y > 50 && !string.IsNullOrWhiteSpace(letter.Value)).Select(letter => letter.Value));

    private static void InOrder(string text, params string[] expected)
    {
        var start = 0;
        foreach (var words in expected)
        {
            var found = text.IndexOf(words, start, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Missing or out of order: {words}");
            start = found + words.Length;
        }
    }

    private static void AssertInside(PdfDocument pdf)
    {
        foreach (var page in pdf.GetPages())
            Assert.DoesNotContain(page.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)),
                letter => letter.StartBaseLine.X < 47.9 || letter.EndBaseLine.X > 547.1 || letter.StartBaseLine.Y is < 30 or > 794 || letter.PointSize < 9);
    }
}
