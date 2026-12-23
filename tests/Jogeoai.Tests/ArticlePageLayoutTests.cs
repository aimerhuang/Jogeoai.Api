using System.Net;
using System.Text;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>网页转成保留换行的文字：全部使用合成网页。</summary>
public sealed class ArticlePageLayoutTests
{
    private static string Read(string html, int maximum = 20_000) => ArticlePageLayout.Read(html, false, maximum);

    [Fact]
    public void ParagraphsListsHeadingsAndTablesKeepTheirLines()
        => Assert.Equal("管道机器人\nT150 爬行机器人\n线缆 120 米\n防护 IP68\n第一行\n第二行\n型号 | 线缆 | 重量\nT150 | 120 米 | 8 kg\nT300 | | 12 kg\n说明",
            Read("""
                <h1>管道机器人</h1><p>T150 <b>爬行机器人</b></p><ul><li>线缆&nbsp;120 米</li><li>防护 IP68</li></ul><div>第一行<br>第二行</div>
                <table><thead><tr><th>型号</th><th>线缆</th><th>重量</th></tr></thead><tbody><tr><td>T150</td><td><p>120 米</p></td><td>8 kg</td></tr>
                <tr><td>T300</td><td></td><td>12 kg</td></tr></tbody></table><p>说明</p>
                """));

    [Fact]
    public void TextInsideAFormStaysWhileInputsListsButtonsAndScriptsGo()
        => Assert.Equal("公司介绍\n线缆 120 米\n姓名\n页脚",
            Read("""
                <form action="/x"><script>var a = "<p>脚本</p>";</script><p>公司介绍</p><noscript>请开启脚本</noscript><p>线缆 120 米</p><label>姓名</label><input value="输入值">
                <select><option>选项一</option><option>选项二</option></select><button type="submit">提交</button><textarea>留言</textarea><style>p{}</style><iframe>框架</iframe></form><p>页脚</p>
                """));

    [Fact]
    public void ALongPageIsCutBehindAWholeLineAndABrokenPageStillGivesItsText()
    {
        var text = Read(string.Concat(Enumerable.Range(0, 200).Select(index => $"<p>线缆长度为 {index + 1000} 米</p>")), 500);
        Assert.InRange(text.Length, 400, 500);
        Assert.All(text.Split('\n'), line => Assert.EndsWith(" 米", line));
        Assert.StartsWith("甲\n乙 < 丙", Read("<p>甲</p><p>乙 < 丙 <b"));
        Assert.Equal("第一段\n第二段", ArticlePageLayout.Read("第一段\r\n\r\n  第二段 ", true, 100));
    }

    [Theory]
    [InlineData("<p>&lt;<!-- x -->script&gt;alert(1)&lt;/script&gt;</p>")]
    [InlineData("<p>&lt;&#8203;script&gt;alert(1)</p>")]
    [InlineData("<p>&lt;script <b>x</b> &gt;alert(1)</p>")]
    [InlineData("<p>&lt;img src=x onerror=alert(1)</p>")]
    public void AnEncodedTagNeverComesBackAsAnActiveOne(string html)
        => Assert.DoesNotMatch("<[A-Za-z/!?]", Read(html));

    [Theory]
    [InlineData("<!--><p>甲</p><!-- 乙 --><p>丙</p>", "甲\n丙")]
    [InlineData("<!--[if IE]><p>旧</p><![endif]--><p>甲</p>", "甲")]
    [InlineData("<p title=\"量程>30 米\">线缆 60 米</p>", "线缆 60 米")]
    [InlineData("<p data-x='{\"a\":\"<td>30 米</td>\"}'>线缆 60 米</p>", "线缆 60 米")]
    [InlineData("<p title=\"未闭合>线缆 60 米</p>", "线缆 60 米")]
    public void CommentsAndAttributeValuesLeaveNoText(string html, string expected) => Assert.Equal(expected, Read(html));

    [Fact]
    public void ACellOverSeveralColumnsAndABarInACellKeepTheColumnsInLine()
    {
        Assert.Equal("参数 | | T150 | T300\n接口 | USB/HDMI | 有 | 无\n防护 | 等级 | IP68 |",
            Read("<table><tr><th colspan=\"2\">参数</th><th>T150</th><th>T300</th></tr><tr><td>接口</td><td>USB|HDMI</td><td>有</td><td>无</td></tr><tr><td>防护</td><td>等级</td><td colspan=2>IP68</td></tr></table>"));
        // Nested and unclosed tables still give their text.
        Assert.Equal("甲\nT150 | 60 米\n乙", Read("<table><tr><td>甲<table><tr><td>T150</td><td>60 米</td></tr></table></td><td>乙</td></tr></table>"));
        Assert.Equal("T150 | 60 米\n乙", Read("<table><tr><td>T150<td>60 米<tr><td>乙"));
    }

    [Fact]
    public void HostilePagesOfTenMegabytesAreReadInTime()
    {
        const int size = 10 * 1024 * 1024;
        static string Fill(string part) => string.Concat(Enumerable.Repeat(part, size / part.Length));
        foreach (var part in new[] { "<table><tr><td>", "<table><tr><td>x", "<!--", "<button>", "<a b=\"", "<a b='>\"", "<", "&lt;a", "<td colspan=9999>", "<p></p>", "<script", "\"'<a =" })
        {
            var html = Fill(part);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.InRange(Read(html).Length, 0, 20_000);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{part}: {watch.Elapsed}");
        }
    }

    [Fact]
    public void RandomMarkupNeverThrows()
    {
        var random = new Random(8);
        string[] parts = ["<table>", "</table>", "<tr>", "</tr>", "<td>", "<td colspan=3>", "</td>", "<!--", "-->", "<!-->", "<", ">", "\"", "'", "=", "<a b=\"", "&lt;", "&gt;", "&#x1F;", "甲", "T150", "|", " ", "\n", "<br>", "<script>", "</script>", "<button>", "😀"[..1], "<select/>", "</"];
        for (var round = 0; round < 5_000; round++)
        {
            var html = string.Concat(Enumerable.Range(0, random.Next(1, 60)).Select(_ => parts[random.Next(parts.Length)]));
            Assert.DoesNotMatch("<[A-Za-z/!?]", Read(html));
        }
    }

    [Fact]
    public async Task TheReaderAddsTheLayoutTextAndLeavesTheBodyAsItWas()
    {
        var page = await ReadPage("<html><title>产品</title><body><p>线缆 120 米</p><form><p>姓名</p></form><table><tr><td>T150</td><td>8 kg</td></tr></table></body></html>");
        Assert.Equal("ready", page.ReadStatus);
        Assert.DoesNotContain("姓名", page.BodyMarkdown);
        Assert.DoesNotContain("|", page.BodyMarkdown);
        Assert.Contains("线缆 120 米\n姓名\nT150 | 8 kg", page.LayoutText);

        // The whole page sits in one form: still empty for every other caller, readable for the article types.
        var form = await ReadPage("<html><body><form><h1>产品介绍</h1><p>线缆 120 米</p><input value='x'></form></body></html>");
        Assert.Equal(("SOURCE_EMPTY", (string?)null, "产品介绍\n线缆 120 米"), (form.ErrorCode, form.BodyMarkdown, form.LayoutText));
    }

    private static Task<Application.ArticleSourceReadResult> ReadPage(string html)
        => new ArticleSourceReader(new PageFactory(html), new ArticleSourceAddressPolicy(true)).ReadAsync("http://198.18.0.1/page");

    private sealed class PageFactory(string html) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(html));

        private sealed class Handler(string html) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
        }
    }
}
