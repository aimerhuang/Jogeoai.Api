using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

// Regex match timeouts on external pages, user input and model output (task 12-08-eff1-s1-regex-timeout).
// Pathological inputs below were measured to need far more than RegexTimeouts.MatchTimeout of work, so every case
// really times out. Pages are served by an in-memory handler on a fake-ip literal host; nothing touches DNS or the network.
public sealed class RegexTimeoutTests(ITestOutputHelper output)
{
    private const string CheckTimedOut = "无法在限定时间内完成安全检查";
    private const string LargePageTitle = "大型页面样本 & Large Page Sample";
    // Body of LargeNormalPage read by the code before the change (2026-12-08); it must stay byte-identical.
    private const string LargePageBodySha256 = "86352542b06a7648e6bca08af1bd1df6dd34e6e959c91db6808bffe4bb5ae097";
    // Upper bound for a pathological case: one match timeout plus the whole text-processing budget.
    private static readonly TimeSpan WorstCase = RegexTimeouts.MatchTimeout + RegexTimeouts.TextProcessingBudget;

    [Fact]
    public async Task LargeNormalPageReadsTheSameBodyAsBeforeTheChange()
    {
        var html = LargeNormalPage.Build();
        var size = Encoding.UTF8.GetByteCount(html);
        Assert.InRange(size, 9_500_000, 10 * 1024 * 1024);
        await WarmUpReaderAsync();

        var reader = new ArticleSourceReader(new PageFactory(html), new ArticleSourceAddressPolicy(true));
        var stopwatch = Stopwatch.StartNew();
        var result = await reader.ReadAsync("http://198.18.0.1/large");
        stopwatch.Stop();

        var sha = Sha256(result.BodyMarkdown ?? string.Empty);
        output.WriteLine($"large page: {size} bytes, body {result.BodyMarkdown?.Length} chars, sha256 {sha}, read {stopwatch.ElapsedMilliseconds} ms");
        Assert.Equal("ready", result.ReadStatus);
        Assert.Equal(LargePageTitle, result.Title);
        Assert.DoesNotContain("console.log", result.BodyMarkdown, StringComparison.Ordinal);
        Assert.Equal(LargePageBodySha256, sha);
        Assert.True(stopwatch.Elapsed <= RegexTimeouts.TextProcessingBudget / 5, $"read took {stopwatch.ElapsedMilliseconds} ms");
    }

    // script: Script.Replace; title: the title Match; tags: Tags.Replace after Script found nothing.
    [Theory]
    [InlineData("script")]
    [InlineData("title")]
    [InlineData("tags")]
    public async Task PathologicalPageReturnsUnreadableInsteadOfThrowing(string shape)
    {
        var html = shape switch
        {
            "script" => "<html><body>" + Repeat("<script ", 400_000),
            "title" => "<html>" + Repeat("<title ", 400_000),
            _ => "<html><body>正文" + Repeat("< ", 800_000),
        };
        await WarmUpReaderAsync();
        var reader = new ArticleSourceReader(new PageFactory(html), new ArticleSourceAddressPolicy(true));

        var stopwatch = Stopwatch.StartNew();
        var result = await reader.ReadAsync("http://198.18.0.1/" + shape);
        output.WriteLine($"{shape}: {html.Length} chars, failed after {stopwatch.ElapsedMilliseconds} ms");

        Assert.Equal("unreadable", result.ReadStatus);
        Assert.Equal("SOURCE_UNREADABLE", result.ErrorCode);
        Assert.Equal("网页暂时无法读取。", result.ErrorMessage);
        Assert.Null(result.BodyMarkdown);
        Assert.True(stopwatch.Elapsed < WorstCase, $"took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task TotalBudgetStopsANormalPageWithManyQuickMatches()
    {
        var html = "<html><title>标签很多的页面</title><body>" + string.Concat(Enumerable.Range(0, 200_000).Select(i => $"<p>段落{i}</p>")) + "</body></html>";
        var policy = new ArticleSourceAddressPolicy(true);
        await WarmUpReaderAsync();

        var stopwatch = Stopwatch.StartNew();
        var normal = await new ArticleSourceReader(new PageFactory(html), policy).ReadAsync("http://198.18.0.1/tags");
        output.WriteLine($"tag-heavy page: {html.Length} chars, default budget read {stopwatch.ElapsedMilliseconds} ms");
        Assert.Equal("ready", normal.ReadStatus);

        // Six reads exceed the four read slots, so each failure must also release its slot.
        var tiny = new ArticleSourceReader(new PageFactory(html), policy) { TextProcessingBudget = TimeSpan.FromMilliseconds(1) };
        for (var attempt = 0; attempt < 6; attempt++)
        {
            stopwatch.Restart();
            var result = await tiny.ReadAsync("http://198.18.0.1/tags");
            output.WriteLine($"1 ms budget attempt {attempt}: {result.ErrorCode} after {stopwatch.ElapsedMilliseconds} ms");
            Assert.Equal("SOURCE_UNREADABLE", result.ErrorCode);
            Assert.True(stopwatch.Elapsed < RegexTimeouts.MatchTimeout, $"took {stopwatch.ElapsedMilliseconds} ms");
        }
        var after = await new ArticleSourceReader(new PageFactory(html), policy).ReadAsync("http://198.18.0.1/tags");
        Assert.Equal("ready", after.ReadStatus);
    }

    [Fact]
    public void FindUnsafeAndValidateTreatATimedOutCheckAsUnsafe()
    {
        // "<" followed by a long whitespace run backtracks quadratically in DangerousTag: about 2.6 s of work at the
        // 100,000-character body cap (see RefineRejectsOutputWhoseSafetyCheckTimesOut); this pure-function case uses
        // 200,000 characters for a wider margin.
        var text = "<" + new string(' ', 199_998) + "x";

        var reason = Timed("FindUnsafe", () => ArticleEditSafety.FindUnsafe(text));
        var error = Timed("Validate body", () => Assert.Throws<CollectorStoreException>(() => ArticleEditSafety.Validate("标题", text)));

        Assert.Equal(CheckTimedOut, reason);
        Assert.Equal(ArticleEditorErrorCodes.ContentUnsafe, error.Code);
        Assert.Equal(400, error.StatusCode);
        Assert.Equal($"正文包含不允许的内容（{CheckTimedOut}）。", error.Message);
    }

    [Fact]
    public void ValidateRejectsANewBodyWhoseImageScanTimesOut()
    {
        // Unclosed "<img" makes HtmlImage rescan to the end from every start. Within the 100,000-character body cap the
        // scan takes about 60 ms, so this pure-function case uses 2,000,000 characters.
        var body = "正文。\n\n" + Repeat("<img", 500_000);

        var error = Timed("Validate new-body images", () => Assert.Throws<CollectorStoreException>(() => ArticleEditSafety.Validate("标题", body)));

        Assert.Equal(ArticleEditorErrorCodes.ContentUnsafe, error.Code);
        Assert.Equal(400, error.StatusCode);
        Assert.Equal($"正文包含不允许的内容（{CheckTimedOut}）。", error.Message);
    }

    [Fact]
    public void BaseBodyWhoseImageScanTimesOutStillLetsANormalEditSave()
    {
        // The stored body keeps its Markdown image exemption but loses the HTML one when the HTML scan times out.
        var baseBody = "![旧图](http://legacy.example/a.png)\n\n<img src=\"http://legacy.example/b.png\">\n\n" + Repeat("<img", 500_000);
        var edited = "改写后的正文。\n\n![旧图](http://legacy.example/a.png)\n\n![新图](https://cdn.example/c.png)";
        var withHtmlImage = edited + "\n\n<img src=\"http://legacy.example/b.png\">";

        var saved = Timed("Validate with pathological base", () => Record.Exception(() => ArticleEditSafety.Validate("标题", edited, baseBody)));
        var rejected = Timed("Validate HTML image of pathological base",
            () => Assert.Throws<CollectorStoreException>(() => ArticleEditSafety.Validate("标题", withHtmlImage, baseBody)));

        Assert.Null(saved);
        Assert.Equal(ArticleEditorErrorCodes.ImageSourceInvalid, rejected.Code);
    }

    [Fact]
    public void GenerationValidationRejectsABodyWhoseSafetyCheckTimesOut()
    {
        // "<" + whitespace backtracks quadratically in DangerousMarkdown's role-tag branch: about 3.2 s of work at the
        // 100,000-character body cap, which Normalize enforces before the regex check.
        var body = "<" + new string(' ', 99_998) + "x";
        var work = new ArticleGenerationWorkItem(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "question", "target", null, null, null, null, "zh-CN", "answer_guide", "medium", "professional", null, [], null, null, null, false, 1, "test", 100);
        var payload = new ArticleGenerationProvider.ArticleGenerationResultPayload("标题", null, body, null, null, [], true, [], [], "披露");

        var error = Timed("Generation Normalize", () => Assert.Throws<CollectorStoreException>(
            () => ArticleGenerationProvider.Validate(payload, work, new HashSet<string>(), "{}")));

        Assert.Equal(100_000, body.Length);
        Assert.Equal("ARTICLE_GENERATION_SCHEMA_INVALID", error.Code);
        Assert.Equal(502, error.StatusCode);
    }

    [Fact]
    public void RefineRejectsOutputWhoseSafetyCheckTimesOut()
    {
        // At the 100,000-character body cap (checked by BuildResult first) FindUnsafe's DangerousTag needs about 2.6 s of work.
        var hold = new ArticleRefineHold(Guid.NewGuid(), "标题", "原正文。", "zh-CN", -1);
        var model = new ArticleRefineModelOutput(null, "<" + new string(' ', 99_998) + "x", null);

        var error = Timed("Refine BuildResult", () => Assert.Throws<CollectorStoreException>(
            () => ArticleRefineRules.BuildResult(hold, ArticleRefineScope.Whole, null, model)));

        Assert.Equal(ArticleEditorErrorCodes.RefineOutputInvalid, error.Code);
        Assert.Equal(502, error.StatusCode);
    }

    // comment: unclosed "<!--" (Comment); attribute: a long attribute-name run inside a <link> rescans from every start
    // (Attribute). Both scans are vectorised, so within the 256 KB home-page cap they need at most about 0.7 s and 1.7 s of
    // work; these pure-function cases use 2,000,000 and 1,000,000 characters.
    [Theory]
    [InlineData("comment")]
    [InlineData("attribute")]
    public void ParseIconLinksReturnsNoIconsWhenParsingTimesOut(string shape)
    {
        var html = "<link rel=\"icon\" href=\"/a.png\">" + (shape == "comment"
            ? Repeat("<!--", 500_000)
            : "<link rel=\"icon\" href=\"/b.png\" " + new string('a', 1_000_000) + ">");

        var icons = Timed($"ParseIconLinks {shape}", () => SiteIconRules.ParseIconLinks(html, new Uri("https://example.com/")));

        Assert.Empty(icons);
        Assert.Single(SiteIconRules.ParseIconLinks("<link rel=\"icon\" href=\"/a.png\">", new Uri("https://example.com/")));
    }

    [Fact]
    public void LunaParseReportsUnparseableWhenCitationCleanupTimesOut()
    {
        // Repeated "([" never closes a citation marker, so every start rescans to the end (800,000 chars, under the 2 MB
        // gateway cap). Leading spaces and tabs before a stray "(" are optimised by .NET and stay linear.
        var raw = JsonSerializer.Serialize(new
        {
            output = new object[]
            {
                new
                {
                    type = "message", role = "assistant",
                    content = new[]
                    {
                        new
                        {
                            type = "output_text", text = Repeat("([", 400_000),
                            annotations = new[] { new { type = "url_citation", url = "https://example.com/", title = "t" } },
                        },
                    },
                },
            },
        });

        var result = Timed("Luna Parse", () => LunaKnowledgePageReader.Parse(raw, new Uri("https://example.com/a")));

        Assert.False(result.Succeeded);
        Assert.Equal("AI 联网读取返回的结果无法解析。", result.ErrorMessage);
    }

    // Shared handling for sites no reachable input can push past the timeout (SecretShape ×2, RoleTag behind FindUnsafe).
    [Fact]
    public void IsMatchOrTimeoutCountsATimeoutAsAMatch()
    {
        var input = new string('a', 40) + "!";
        Assert.Throws<RegexMatchTimeoutException>(() => Catastrophic().IsMatch(input));

        Assert.True(RegexGuard.IsMatchOrTimeout(Catastrophic(), input));
        Assert.True(RegexGuard.IsMatchOrTimeout(Catastrophic(), "aaa"));
        Assert.False(RegexGuard.IsMatchOrTimeout(Catastrophic(), "b"));
    }

    // Shared handling for the replacements (Whitespace and the other ArticleSourceReader passes, CitationMarkdown).
    [Fact]
    public void GuardedReplaceMatchesRegexReplaceAndFailsOnTimeoutOrBudget()
    {
        var tags = new Regex("<[^>]+>", RegexOptions.Singleline, RegexTimeouts.MatchTimeout);
        var whitespace = new Regex("\\s+", RegexOptions.None, RegexTimeouts.MatchTimeout);
        const string sample = "<p class=\"a\">价格 $1 起，$$ 与 ${name}</p>\n\t<br/>  结尾 <";
        var budget = new TextProcessingDeadline(RegexTimeouts.TextProcessingBudget);
        Assert.Equal(tags.Replace(sample, " "), RegexGuard.Replace(tags, sample, " ", budget));
        Assert.Equal(tags.Replace(sample, string.Empty), RegexGuard.Replace(tags, sample, string.Empty, budget));
        Assert.Equal(whitespace.Replace(sample, " "), RegexGuard.Replace(whitespace, sample, " ", budget));

        // A single match timeout propagates unchanged.
        Assert.Throws<RegexMatchTimeoutException>(() => RegexGuard.Replace(Catastrophic(), new string('a', 40) + "!", " ", budget));

        // Each match is quick, but the shared budget is already spent.
        var spent = new TextProcessingDeadline(TimeSpan.Zero);
        var many = Repeat("<b>x", 1_000);
        Assert.Throws<RegexMatchTimeoutException>(() => RegexGuard.Replace(tags, many, " ", spent));
        Assert.Equal("no tags", RegexGuard.Replace(tags, "no tags", " ", spent));
    }

    // Shared handling for ArticleGenerationProvider.ValidateLength (en-US word count; null counts as 0, i.e. too short).
    [Fact]
    public void CountOrNullMatchesRegexCountAndReturnsNullOnTimeout()
    {
        var word = new Regex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);
        const string sample = "The gauge reads 12.5 mm — 中文 词语, don't stop.";
        Assert.Equal(word.Matches(sample).Count, RegexGuard.CountOrNull(word, sample));
        Assert.Equal(0, RegexGuard.CountOrNull(word, " \n\t—"));

        Assert.Null(RegexGuard.CountOrNull(Catastrophic(), new string('a', 40) + "!"));
        Assert.Equal(1, RegexGuard.CountOrNull(Catastrophic(), "aaa"));
    }

    // Shared handling for the redaction before ArticleGenerationProvider echoes model output in a repair prompt
    // (null means the output is not echoed).
    [Fact]
    public void ReplaceOrNullMatchesRegexReplaceAndReturnsNullOnTimeout()
    {
        var secret = new Regex("(?:sk|rk)-[A-Za-z0-9_-]{12,}|Bearer\\s+[A-Za-z0-9._~+/=-]{12,}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);
        const string sample = "{\"bodyMarkdown\":\"key sk-abcdefghijklmnop, header Bearer abcdefghijklmnopqr, price $1 $$ ${name}\"}";
        var redacted = RegexGuard.ReplaceOrNull(secret, sample, "[redacted]");
        Assert.Equal(secret.Replace(sample, "[redacted]"), redacted);
        Assert.DoesNotContain("sk-abcdefghijklmnop", redacted, StringComparison.Ordinal);
        Assert.Equal("no secrets", RegexGuard.ReplaceOrNull(secret, "no secrets", "[redacted]"));

        Assert.Null(RegexGuard.ReplaceOrNull(Catastrophic(), new string('a', 40) + "!", "[redacted]"));
    }

    private static Regex Catastrophic() => new("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));

    private T Timed<T>(string name, Func<T> action)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = action();
        output.WriteLine($"{name}: finished after {stopwatch.ElapsedMilliseconds} ms");
        Assert.True(stopwatch.Elapsed < WorstCase, $"{name} took {stopwatch.ElapsedMilliseconds} ms");
        return result;
    }

    // The first read compiles the reader's static regexes; keep that out of the measured reads.
    private static Task<ArticleSourceReadResult> WarmUpReaderAsync()
        => new ArticleSourceReader(new PageFactory("<html><title>w</title><p>预热正文</p></html>"), new ArticleSourceAddressPolicy(true))
            .ReadAsync("http://198.18.0.1/warmup");

    private static string Repeat(string value, int count) => new StringBuilder(value.Length * count).Insert(0, value, count).ToString();

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    // A deterministic ~9.5 MB ordinary HTML page: closed script/style/noscript/form/iframe blocks, links, images, lists,
    // tables, comments, named and numeric entities, and escaped markup that only the second tag pass removes.
    private static class LargeNormalPage
    {
        private const int TargetBytes = 9_961_472;

        private static readonly string[] Chinese =
        [
            "本节介绍超声波探伤仪在焊缝检测中的常见用法，并给出现场校准的步骤。",
            "根据公开资料，该型号支持多通道同步采集，采样率可达 100 MHz。",
            "用户反馈显示，设备在低温环境下仍能保持稳定的读数与较长的续航。",
            "我们整理了十个常见问题，涵盖安装、维护、软件升级与售后服务。",
            "检测报告需要记录探头型号、耦合剂类型、增益设置以及缺陷当量。",
            "与上一代产品相比，新版本的界面更简洁，菜单层级减少了一半。",
        ];

        private static readonly string[] English =
        [
            "The quick brown fox jumps over the lazy dog while the gauge reads 12.5 mm.",
            "Calibration blocks should be cleaned before each inspection shift begins.",
            "See the manufacturer's guide for the full list of supported probe frequencies.",
            "Results are exported as CSV, PDF or a signed XML report for auditors.",
            "Battery life depends on screen brightness, pulse rate and ambient temperature.",
        ];

        public static string Build()
        {
            var builder = new StringBuilder(TargetBytes + 4096);
            builder.Append("<!DOCTYPE html>\n<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">\n")
                .Append("<title>大型页面样本 &amp; Large <b>Page</b> Sample</title>\n")
                .Append("<style>body { font: 14px/1.6 sans-serif; } .a > .b { margin: 0 } p::before { content: \"<\"; }</style>\n")
                .Append("<script>window.dataLayer = []; if (1 < 2 && 3 > 2) { document.title = \"</b>\"; }</script>\n")
                .Append("</head>\n<body class=\"article\">\n");
            const string footer = "<footer><p>版权所有 &copy; 2026 示例公司</p></footer>\n</body></html>\n";
            var bytes = Encoding.UTF8.GetByteCount(builder.ToString()) + Encoding.UTF8.GetByteCount(footer);
            var state = 20261208u;
            for (var index = 0; ; index++)
            {
                var section = Section(index, ref state);
                var length = Encoding.UTF8.GetByteCount(section);
                if (bytes + length > TargetBytes) break;
                builder.Append(section);
                bytes += length;
            }
            return builder.Append(footer).ToString();
        }

        private static string Section(int index, ref uint state)
        {
            var section = new StringBuilder(1024);
            section.Append("<section class=\"post post-").Append(index).Append("\" data-index=\"").Append(index).Append("\">\n")
                .Append("  <h2 id=\"h").Append(index).Append("\">第 ").Append(index).Append(" 节：").Append(Pick(Chinese, ref state)[..8])
                .Append("</h2>\n  <p>").Append(Pick(Chinese, ref state)).Append(" <a href=\"https://example.com/a/").Append(index)
                .Append("?ref=list&amp;page=").Append(index % 50).Append("\">相关链接 ").Append(index).Append("</a> ")
                .Append(Pick(English, ref state)).Append(" &nbsp;&lt;注意&gt; &#x4E2D;&#25991; &quot;引用&quot;</p>\n")
                .Append("  <img src=\"https://cdn.example.com/img/").Append(index).Append(".png\" alt=\"图片 ").Append(index)
                .Append("\" width=\"640\" height=\"360\">\n")
                .Append("  <ul>\n    <li>").Append(Pick(English, ref state)).Append("</li>\n    <li><strong>要点</strong>：")
                .Append(Pick(Chinese, ref state)).Append("</li>\n  </ul>\n")
                .Append("  <table><tr><th>参数</th><th>数值</th></tr><tr><td>频率</td><td>").Append(Next(ref state) % 20 + 1)
                .Append(" MHz</td></tr></table>\n");
            if (index % 7 == 0)
                section.Append("  <script>var x").Append(index).Append(" = ").Append(Next(ref state) % 100)
                    .Append("; if (x").Append(index).Append(" < 10 && x").Append(index).Append(" > 2) { console.log(\"<p>\"); }</script>\n");
            if (index % 11 == 0)
                section.Append("  <STYLE type=\"text/css\">.post-").Append(index).Append(" { color: #333; } .a > .b { padding: 0 }</STYLE>\n");
            if (index % 13 == 0)
                section.Append("  <noscript><p>请启用脚本查看第 ").Append(index).Append(" 节的互动图表。</p></noscript>\n");
            if (index % 17 == 0)
                section.Append("  <form action=\"/search\" method=\"get\"><input name=\"q\" value=\"").Append(index)
                    .Append("\"><button>搜索</button></form>\n");
            if (index % 19 == 0)
                section.Append("  <iframe src=\"https://video.example.com/embed/").Append(index)
                    .Append("\" width=\"560\" height=\"315\"></iframe>\n");
            if (index % 23 == 0)
                section.Append("  <pre>&lt;div class=&quot;demo&quot;&gt;示例 ").Append(index).Append("&lt;/div&gt;</pre>\n");
            if (index % 29 == 0)
                section.Append("  <!-- section ").Append(index).Append(" end -->\n");
            section.Append("\t\t<br/>\r\n</section>\n");
            return section.ToString();
        }

        private static string Pick(string[] values, ref uint state) => values[Next(ref state) % (uint)values.Length];

        private static uint Next(ref uint state)
        {
            state = state * 1_664_525u + 1_013_904_223u;
            return state >> 8;
        }
    }

    private sealed class PageFactory(string body, string mediaType = "text/html") : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("research-web", name);
            return new HttpClient(new Handler(body, mediaType));
        }

        private sealed class Handler(string body, string mediaType) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
        }
    }
}
