using System.Text.Encodings.Web;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Infrastructure.Pdf;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace Jogeoai.Tests;

public sealed class FreeCheckPdfRendererTests
{
    private const string Footer = "结果来自本次采集，AI回答会随时间和提问方式变化。";
    private const string Summary = "先看木材种类和拼接工艺，再看漆面是否环保，价格从 1,800 元到 6,000 元不等…";
    private static readonly string Url = $"https://site.example.test/check/{string.Concat(Enumerable.Repeat("0f3a9c71", 8))}";
    private static readonly FreeCheckPlatform Doubao = new("doubao", "豆包"), DeepSeek = new("deepseek", "DeepSeek"), Yuanbao = new("tencent_yuanbao", "腾讯元宝");
    private static readonly FreeCheckPlatform[] Platforms = [Doubao, DeepSeek, Yuanbao];
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public void ShowsTheFactsOfTheGuestPageInReadingOrder()
    {
        using var pdf = Render(Report());
        InOrder(Text(pdf),
            "Jogeo AI", "AI 搜索品牌可见度体检简报", "品牌 云杉家居", "核心品类 实木餐桌", "对比竞品 北桥家居", "提交时间 2026-12-26 00:30（北京时间）",
            "检测平台 豆包、DeepSeek、腾讯元宝", "有效回答 9 条检测中取得 7 条回答", "品牌、品类和竞品名称由提交体检的人填写，Jogeo AI 没有核实。",
            "AI 在品类提问中提到了谁？", "4 条品类回答中，2 条提到你的品牌，3 条提到竞品。", "你的品牌 · 云杉家居 2 条", "竞品 · 北桥家居 3 条",
            "只统计两个品类提问，按你填写的名称查找，写成别名或简称的不算；样本较少，只反映本次采集。",
            "逐题查看平台回答", "品类提问 实木餐桌有哪些值得推荐的品牌？",
            $"豆包 你的品牌：提到 竞品：提到 先于竞品被提到 引用 6 个来源 {Summary}", $"DeepSeek 你的品牌：未提到 竞品：提到 引用 9 个来源 {Summary}",
            "腾讯元宝 本次未采集到",
            "品类提问 想买实木餐桌，哪个牌子口碑好、值得选？",
            "豆包 平台没有给出回答", $"DeepSeek 你的品牌：提到 竞品：提到 晚于竞品被提到 引用 0 个来源 {Summary}",
            $"腾讯元宝 你的品牌：暂无分析 竞品：暂无分析 {Summary}",
            "对比提问 云杉家居和北桥家居相比怎么样，哪个更值得选？", $"豆包 你的品牌：提到 竞品：提到 {Summary}",
            "AI 引用的来源网站", "1 www.zhihu.com 7 次引用", "5 e.example.test 1 次引用", "另有 8 个来源网站，注册后可见。",
            "查看完整回答和引用链接", "在网页打开这份报告并免费注册，可以查看每条回答的全文和引用链接。", Url, "链接在 2027-01-25 前有效（北京时间）。");
        Assert.DoesNotContain("回答如何评价你的品牌", Text(pdf));
        Assert.Equal("AI 搜索品牌可见度体检简报", pdf.Information.Title);
        Assert.Equal("Jogeo AI", pdf.Information.Author);
        Assert.Equal("(zh-CN)", pdf.Structure.Catalog.CatalogDictionary.Data["Lang"].ToString());
        Assert.True(pdf.TryGetXmpMetadata(out var metadata));
        string[] properties = [metadata.GetXDocument().ToString(), pdf.Information.ToString()!];
        Assert.All(properties, text => { Assert.Contains("Jogeo AI", text); Assert.DoesNotContain("云杉家居", text); });
        AssertLayout(pdf);
    }

    [Theory]
    [InlineData(null, null, 0)]
    [InlineData(null, null, 2)]
    [InlineData(0, 0, 0)]
    public void UnknownCountsAreNotShownAsZero(int? brand, int? competitor, int answers)
    {
        var report = Report([.. from prompt in Enumerable.Range(0, 3) from platform in Platforms select Cell(prompt, platform, "not_collected")]);
        using var pdf = Render(report with { Report = report.Report! with { Comparison = new(brand, competitor, answers), Domains = [], LockedDomainCount = 0 } });
        var text = Text(pdf);
        InOrder(text, "9 条检测中取得 0 条回答", "没有取得可以统计的品类回答。", "只统计两个品类提问", "本次回答没有可统计的来源网站。");
        Assert.Equal(9, text.Split("本次未采集到").Length - 1);
        Assert.All(["0条提到", "你的品牌·", "你的品牌：", "条品类回答中", "另有"], words => Assert.DoesNotContain(words, text));
    }

    [Fact]
    public void ConfirmedZeroAndSentimentCountsAreShown()
    {
        var report = Report();
        using var pdf = Render(report with { Report = report.Report! with { Comparison = new(0, 5, 6), Sentiment = new(4, 0, 1, 5) } });
        InOrder(Text(pdf), "6 条品类回答中，0 条提到你的品牌，5 条提到竞品。", "你的品牌 · 云杉家居 0 条", "竞品 · 北桥家居 5 条",
            "回答如何评价你的品牌", "共 5 条回答已有情感判定。", "正面 4 条", "中性 0 条", "负面 1 条", "AI 引用的来源网站");
        AssertLayout(pdf);
    }

    // PRD R6.2–R6.4: the same as the page, between the comparison and the answers, and marked as written by an AI.
    [Fact]
    public void ShowsTheInterpretationBeforeTheAnswers()
    {
        using var pdf = Render(Report() with { Insight = Insight(), InsightStatus = "ready" });
        var text = Text(pdf);
        InOrder(text, "只统计两个品类提问，按你填写的名称查找，写成别名或简称的不算；样本较少，只反映本次采集。",
            "AI 是怎么说你的？", "由 AI 根据本次回答整理，引号里是回答原话；说法是否属实，以你掌握的资料为准。标有“对比提问”的，提问里已经写出你和竞品的名称。", "这次回答认可云杉家居的做工。",
            "说你好的地方", "做工扎实", "豆包：“榫卯结实，漆面环保”", "DeepSeek：“用料足”", "说你不足的地方", "交货慢", "腾讯元宝（对比提问）：“旺季要等两个月”",
            "说北桥家居好的地方", "款式多", "豆包（对比提问）：“北桥家居款式更多”", "说到你的具体事实，请你核对", "价格", "豆包：“起售价 1,800 元”",
            "买家看重什么，AI 提到了谁？", "除了你和竞品，6 条品类回答里还提到了这些品牌，后面是提到它的回答条数（换了写法的可能漏算），最多列 8 个。", "还提到的品牌 南山木作 5 条 小米 6 条",
            "回答里和下面这些需求放在一起说的品牌，只是举例，不一定列全。", "环保 云杉家居 北桥家居 南山木作", "预算有限 南山木作",
            "接下来先做什么？", "1. 写选购说明", "写清适合谁，放上检测报告。", "依据：豆包、DeepSeek 的回答", "2. 核对价格", "依据：豆包的回答",
            "逐题查看平台回答");
        Assert.Equal(1, text.Split("由AI根据本次回答整理").Length - 1);
        // The visitor finds the own brand among the others at a glance.
        var strong = Compact(string.Concat(pdf.GetPages().SelectMany(page => page.Letters).Where(Bold).Select(letter => letter.Value)));
        InOrder(strong, "还提到的品牌", "环保云杉家居预算有限");
        AssertLayout(pdf);
    }

    [Fact]
    public void PartsOfTheInterpretationWithoutContentAreLeftOut()
    {
        string[] headings = ["AI是怎么说你的？", "买家看重什么", "接下来先做什么？", "由AI根据本次回答整理"];
        FreeCheckInsight empty = new(null, [], [], [], [], [], [], 6, []);
        string With(FreeCheckInsight? insight)
        {
            using var pdf = Render(Report() with { Insight = insight, InsightStatus = insight is null ? "none" : "ready" });
            AssertLayout(pdf);
            return Text(pdf);
        }
        Assert.All(headings, words => Assert.DoesNotContain(words, With(null)));
        // Only the sentence of the system: a brand nobody mentioned.
        var unknown = With(empty with { Headline = "这次采到的 7 条回答里都没有出现“云杉家居”这个名称。" });
        InOrder(unknown, "AI 是怎么说你的？", "由 AI 根据本次回答整理", "这次采到的 7 条回答里都没有出现“云杉家居”这个名称。", "逐题查看平台回答");
        Assert.All(["说你好的地方", "说你不足的地方", "说北桥家居好的地方", "请你核对", "买家看重什么", "接下来先做什么"], words => Assert.DoesNotContain(words, unknown));
        // The note stands below whichever heading comes first.
        var needs = With(empty with { Needs = Insight().Needs });
        InOrder(needs, "买家看重什么，AI 提到了谁？", "由 AI 根据本次回答整理", "只是举例", "环保");
        Assert.DoesNotContain("除了你和竞品", needs);
        var others = With(empty with { OtherBrands = Insight().OtherBrands });
        InOrder(others, "买家看重什么，AI 提到了谁？", "由 AI 根据本次回答整理", "除了你和竞品", "南山木作 5 条");
        Assert.DoesNotContain("只是举例", others);
        InOrder(With(empty with { Actions = Insight().Actions }), "接下来先做什么？", "由 AI 根据本次回答整理", "1. 写选购说明");
    }

    // The longest texts the rules let through, with symbols the font does not have.
    [Fact]
    public void ALongInterpretationWrapsAndBreaksWithoutLosingWords()
    {
        string Long(char letter, int length) => new(letter, length);
        FreeCheckInsightPoint Point(char letter, int length = 40) => new(Long(letter, length), [new("doubao", "豆包", 0, Long(letter, 90)), new("deepseek", "DeepSeek", 1, $"\U0001F525{Long(letter, 80)}")]);
        FreeCheckInsight insight = new(Long('结', 60), [Point('甲'), Point('乙'), Point('丙')], [Point('丁'), Point('戊'), Point('己')], [Point('庚'), Point('辛'), Point('壬')],
            [Point('癸', 60), Point('子', 60), Point('丑', 60)],
            [.. Enumerable.Range(0, 6).Select(index => new FreeCheckInsightNeed(Long((char)('寅' + index), 14), [.. Enumerable.Repeat(Long('牌', 20), 6)]))],
            [.. Enumerable.Range(0, 8).Select(index => new FreeCheckInsightBrand(Long('牌', 20), 6))], 6, [.. Enumerable.Range(1, 3).Select(index => new FreeCheckInsightAction(Long('题', 26), Long('法', 110), ["豆包", "DeepSeek", "腾讯元宝"]))]);
        using var pdf = Render(Report(competitor: Long('竞', 30)) with { Insight = insight, InsightStatus = "ready" });
        AssertLayout(pdf);
        var text = string.Concat(pdf.GetPages().Select(page => Compact(page.Text).Split(Footer)[0]));
        foreach (var letter in "甲乙丙丁戊己庚辛壬癸子丑") InOrder(text, Long(letter, 40), $"豆包：“{Long(letter, 90)}”", $"DeepSeek：“{Long(letter, 80)}”");
        Assert.Equal(3, text.Split(Long('法', 110)).Length - 1);
        Assert.Equal(44, text.Split(Long('牌', 20)).Length - 1);
        foreach (var page in pdf.GetPages())
        {
            // Bold text is a heading, a label or a title here (and the need left of its brands); none of the first three may end a page.
            var last = string.Concat(LastLine(page).Where(Bold).Select(letter => letter.Value));
            Assert.All(["说", "接下来", "买家", "AI", "题"], start => Assert.False(last.StartsWith(start, StringComparison.Ordinal), $"Page {page.Number} ends with {last}"));
        }
    }

    // A summary at the end of one page and its passage on the next would read like a claim without a source. The headline moves everything line by line.
    [Fact]
    public void APointStaysWithItsPassagesAndAdviceWithItsBasis()
    {
        const string points = "甲乙丙丁戊己庚辛壬癸子丑", advice = "寅卯辰";
        static string Long(char letter, int length) => new(letter, length);
        FreeCheckInsightPoint[] Points(int from) => [.. points.Substring(from, 3).Select(letter =>
            new FreeCheckInsightPoint(Long(letter, 40), [new("doubao", "豆包", 0, Long(letter, 90)), new("deepseek", "DeepSeek", 1, Long(letter, 90))]))];
        for (var lines = 1; lines < 40; lines++)
        {
            FreeCheckInsight insight = new(Long('结', lines * 40), Points(0), Points(3), Points(6), Points(9), [], [], 6,
                [.. advice.Select(letter => new FreeCheckInsightAction(Long(letter, 26), Long(letter, 110), [Long(letter, 4)]))]);
            using var pdf = Render(Report() with { Insight = insight, InsightStatus = "ready" });
            string[] pages = [.. pdf.GetPages().Select(page => Compact(page.Text))];
            Assert.All(points + advice, letter => Assert.Single(pages, page => page.Contains(Long(letter, 4), StringComparison.Ordinal)));
            // Bold text is a heading, the label of a group or a title.
            Assert.All(pdf.GetPages(), page => Assert.DoesNotContain(LastLine(page), Bold));
        }
    }

    [Fact]
    public void SymbolsTheFontDoesNotHaveAreLeftOutOfTheInterpretation()
    {
        const string fire = "\U0001F525";
        FreeCheckInsight insight = new($"结论{fire}。", [new($"要点{fire}在前", [new("doubao", "豆包", 0, $"原话{fire}在后")])], [], [], [],
            [new($"需求{fire}一", [$"品牌甲{fire}牌"])], [new($"品牌乙{fire}牌", 2)], 6, [new($"标题{fire}二", $"做法{fire}三。", ["豆包"])]);
        using var pdf = Render(Report() with { Insight = insight, InsightStatus = "ready" });
        using var plain = Render(Report() with { Insight = JsonSerializer.Deserialize<FreeCheckInsight>(JsonSerializer.Serialize(insight, Readable).Replace(fire, "", StringComparison.Ordinal)), InsightStatus = "ready" });
        Assert.Equal(Text(plain), Text(pdf));
        InOrder(Text(pdf), "结论。", "要点在前", "豆包：“原话在后”", "还提到的品牌 品牌乙牌 2 条", "需求一 品牌甲牌", "1. 标题二", "做法三。");
        Assert.DoesNotContain("□", Text(pdf));
    }

    [Fact]
    public void RefusesReportsThatAreUnfinishedOrCarryWhatNeedsRegistration()
    {
        var report = Report();
        FreeCheckResult With(Func<FreeCheckCell, FreeCheckCell> change) =>
            report with { Report = report.Report! with { Matrix = [.. report.Report.Matrix.Select((cell, index) => index == 4 ? change(cell) : cell)] } };
        FreeCheckResult[] refused =
        [
            report with { Status = "generating", Report = null }, report with { Unlocked = true }, With(cell => cell with { Answer = "回答全文" }),
            With(cell => cell with { Citations = [] }), With(cell => cell with { SourcesWithoutUrl = [] })
        ];
        var renderer = new FreeCheckPdfRenderer();
        Assert.All(refused, result => Assert.Throws<ArgumentException>(() => renderer.Render(result, Url)));
        Assert.All(["", "/check/abc", "javascript:alert(1)"], url => Assert.Throws<ArgumentException>(() => renderer.Render(report, url)));
    }

    [Fact]
    public void LinksToTheReportAndRepeatsTheNoteOnEveryPage()
    {
        using var pdf = Render(Report());
        var links = pdf.GetPages().SelectMany(page => page.GetHyperlinks()).ToArray();
        Assert.All(links, link => Assert.Equal(Url, link.Uri));
        Assert.Equal(Url, string.Concat(links.Select(link => link.Text)));
        Assert.True(pdf.NumberOfPages > 1);
        Assert.All(pdf.GetPages(), page => Assert.EndsWith($"{Footer}第{page.Number}/{pdf.NumberOfPages}页", Compact(page.Text)));
    }

    // AI answers use emoji as bullets and between sentences. Leaving them out must not glue the words around them together, nor leave gaps
    // inside brackets and before punctuation. A symbol or letter that carries meaning is replaced or shown as missing, never dropped.
    [Theory]
    [InlineData("\U0001F525先说结论\U0001F449预算有限选 A 款\U0001F44D。", "先说结论 预算有限选 A 款。")]
    [InlineData("a\U0001F600b \U0001F389\U0001F389 c", "a b c")]
    [InlineData("推荐（\U0001F525热门款），“\u2728新品” \U0001F525 。价格 \U0001F4B0！", "推荐（热门款），“新品”。价格！")]
    [InlineData("全实木 \u274C，榫卯 \u2705；\u2716\uFE0F 不环保 \u2714\uFE0F 环保", "全实木 ×，榫卯 ✓；× 不环保 ✓ 环保")]
    [InlineData("做工 \u2B50\u2B50\u2B50\u2B50☆ 价格 \u2796 口碑 \u2795 A \u279C B", "做工 ★★★★☆ 价格 − 口碑 ＋ A → B")]
    [InlineData("Škoda、Şişecam、CO₂、PM₂.₅", "Skoda、Sisecam、CO2、PM2.5")]
    [InlineData("10⁵ Pa、1⅓、Łódź", "10□ Pa、1□、□ódz")]
    [InlineData("₹45,000 和 ₽300", "□45,000 和 □300")]
    [InlineData("结尾\U0001F389", "结尾")]
    [InlineData("\U0001F389", "")]
    [InlineData("和\uD55C\uAE00、\u200b零宽不加空格\u200b的", "和□□、零宽不加空格的")]
    [InlineData("★ 三星 → 四星 ①", "★ 三星 → 四星 ①")]
    public void SymbolsTheFontDoesNotHaveAreLeftOutAndMissingLettersAreShown(string text, string shown) =>
        Assert.Equal(shown, PdfText.Clean(text));

    [Fact]
    public void OddCharactersArePrintedOrReplacedButNeverBreakTheDocument()
    {
        (string Text, string Shown)[] cases =
        [
            // A plain emoji, a joined family, a flag and a skin tone are left out; the digit of the keycap stays.
            ("\u2705 结论\U0001F468\u200D\U0001F469\u200D\U0001F467 家庭\U0001F1E8\U0001F1F3\U0001F44D\U0001F3FD 1\uFE0F\u20E3 材质", "✓结论家庭1材质"),
            ("第一行\r\n第二行\t\0\u0007\u001b控制符\u200b\ufeff\u202e结束", "第一行第二行控制符结束"),
            ("半个\ud83d代理\udc00字符", "半个代理字符"),
            ("未分配\ufffe\uffff\U0001FFFE码位", "未分配码位"),
            // The font draws "·" and "•" with the same glyph, so both read back as the first one used.
            ("罕见字\U00020164\U00020628和\uD55C\uAE00、A·B•C、不\u00a0换\u3000行", "罕见字\U00020164\U00020628和□□、A·B·C、不换行"),
            ("cafe\u0301 か\u3099 q\u0302", "caféがq"),
            (new string('W', 40), new string('W', 40)),
            ("（括号）“引号”《书名》！？；：、。％", "（括号）“引号”《书名》！？；：、。％")
        ];
        foreach (var (odd, shown) in cases)
        {
            var report = Report(brand: odd, competitor: odd, category: odd);
            using var pdf = Render(report with
            {
                Platforms = [Doubao with { DisplayName = odd }],
                Report = report.Report! with
                {
                    Matrix = [.. report.Report.Matrix.Select(cell => cell with { DisplayName = odd, Summary = cell.Summary is null ? null : $"{odd}，{odd}" })],
                    Domains = [new(odd, 3)]
                }
            });
            InOrder(Text(pdf), $"品牌{shown}核心品类{shown}对比竞品{shown}", $"检测平台{shown}", $"你的品牌·{shown}2条", $"品类提问{shown}有哪些",
                $"{shown}，{shown}", $"1{shown}3次引用");
            AssertLayout(pdf);
        }
    }

    [Fact]
    public void AnUnexpectedlyLongSummaryContinuesOnTheNextPages()
    {
        var text = string.Concat(Enumerable.Range(0, 5000).Select(index => (char)('一' + index % 900)));
        using var pdf = Render(Report([Cell(0, Doubao, summary: text), Cell(0, DeepSeek, summary: Summary)]));
        Assert.True(pdf.NumberOfPages > 3);
        Assert.Contains(text, string.Concat(pdf.GetPages().Select(page => Compact(page.Text).Split(Footer)[0])));
        AssertLayout(pdf);
    }

    [Fact]
    public void HeadingsStayWithTheirContentAndABrokenQuestionIsRepeated()
    {
        string[] tops = ["JJogeoAI", "逐题查看平台回答", "品类提问", "对比提问", "AI引用的来源网站", "查看完整回答"];
        var repeated = 0;
        for (var length = 1; length < 120; length += 7)
        {
            var summary = new string('字', length) + "…";
            var cells = from prompt in Enumerable.Range(0, 3) from platform in Platforms select Cell(prompt, platform, summary: summary);
            using var pdf = Render(Report([.. cells], brand: new string('长', 1 + length / 4)));
            AssertLayout(pdf);
            foreach (var page in pdf.GetPages())
            {
                var body = page.Letters.Where(letter => letter.StartBaseLine.Y > 50).ToArray();
                // Headings, questions and platform names are the only bold text here; none of them may be the last line of a page.
                Assert.DoesNotContain(LastLine(page), Bold);
                // A page starts with a heading, a new question or the repeated one, never with a bare platform name or the middle of an answer.
                var firstLine = body.Where(letter => letter.StartBaseLine.Y > body.Max(other => other.StartBaseLine.Y) - 5);
                var top = Compact(string.Concat(firstLine.Select(letter => letter.Value)));
                if (top.EndsWith("（续）", StringComparison.Ordinal)) repeated++;
                else Assert.Contains(tops, words => top.StartsWith(words, StringComparison.Ordinal));
            }
        }
        Assert.True(repeated > 0);
    }

    [Fact]
    public async Task ParallelReportsStaySeparateAndSmall()
    {
        var renderer = new FreeCheckPdfRenderer();
        // Nine full summaries without a repeated character: more glyphs than any real report needs.
        var cells = Enumerable.Range(0, 9).Select(index => Cell(index / 3, Platforms[index % 3],
            summary: string.Concat(Enumerable.Range(0, 119).Select(offset => (char)('一' + index * 119 + offset))))).ToArray();
        var files = await Task.WhenAll(Enumerable.Range(1, 8).Select(index => Task.Run(() => renderer.Render(Report(cells, brand: $"品牌{index}号"), Url))));
        for (var index = 1; index <= files.Length; index++)
        {
            Assert.InRange(files[index - 1].Length, 50_000, 500_000);
            using var pdf = PdfDocument.Open(files[index - 1]);
            InOrder(Text(pdf), $"品牌品牌{index}号核心品类", $"品牌{index}号和北桥家居相比怎么样", cells[8].Summary!, Url);
        }
    }

    [Fact]
    public void OwnWordingMakesNoClaimsBeyondTheCounts()
    {
        var report = Report();
        using var pdf = Render(report with { Report = report.Report! with { Sentiment = new(1, 1, 1, 3) }, Insight = Insight(), InsightStatus = "ready" });
        var text = report.Prompts.Aggregate(Text(pdf), (all, question) => all.Replace(Compact(question), ""));
        Assert.All(["推荐", "排名", "名次", "第一名", "评分", "得分", "分数", "等级", "抢单", "收割", "分钟", "小时", "很快"], words => Assert.DoesNotContain(words, text));
    }

    [Fact]
    public void TheFontLicenceTravelsWithTheFont()
    {
        using var licence = new StreamReader(typeof(FreeCheckPdfRenderer).Assembly.GetManifestResourceStream("Fonts/OFL.txt")!);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", licence.ReadToEnd());
    }

    [Theory]
    [InlineData("一二三四，五六", 8, "一二三|四，五六")]
    [InlineData("看（说明）吧", 6, "看（说|明）吧")]
    [InlineData("型号 ABC-123 到货", 10, "型号|ABC-123 到|货")]
    [InlineData("涨了20%，还不错", 8, "涨了|20%，还|不错")]
    [InlineData("https://site.test/abc", 10, "https://si|te.test/ab|c")]
    [InlineData("好……", 2, "好|…|…")]
    [InlineData("", 10, "")]
    public void WrapsBetweenCharactersButKeepsWordsAndPunctuation(string text, double width, string lines) =>
        Assert.Equal(lines, string.Join('|', PdfText.Wrap(text, width, piece => piece.Sum(letter => letter < 0x2000 ? 1 : 2))));

    private static FreeCheckCell Cell(int prompt, FreeCheckPlatform platform, string status = "done", bool? brand = null, bool? competitor = null,
        int? rank = null, int? citations = null, string? summary = null) =>
        new(prompt, platform.Engine, platform.DisplayName, status, brand, rank, competitor, citations, summary, null, null, null);

    private static FreeCheckResult Report(IReadOnlyList<FreeCheckCell>? cells = null, string brand = "云杉家居", string competitor = "北桥家居", string category = "实木餐桌")
    {
        cells ??=
        [
            Cell(0, Doubao, brand: true, competitor: true, rank: 1, citations: 6, summary: Summary),
            Cell(0, DeepSeek, brand: false, competitor: true, citations: 9, summary: Summary),
            Cell(0, Yuanbao, "not_collected"),
            Cell(1, Doubao, "no_answer"),
            Cell(1, DeepSeek, brand: true, competitor: true, rank: 2, citations: 0, summary: Summary),
            Cell(1, Yuanbao, summary: Summary),
            Cell(2, Doubao, brand: true, competitor: true, summary: Summary),
            Cell(2, DeepSeek, brand: true, competitor: true, rank: 1, citations: 2, summary: Summary),
            Cell(2, Yuanbao, brand: true, competitor: false, citations: 3, summary: Summary)
        ];
        FreeCheckDomainCount[] domains = [new("www.zhihu.com", 7), new("b.example.test", 5), new("c.example.test", 4), new("d.example.test", 2), new("e.example.test", 1)];
        return new("ready", brand, category, competitor,
            [$"{category}有哪些值得推荐的品牌？", $"想买{category}，哪个牌子口碑好、值得选？", $"{brand}和{competitor}相比怎么样，哪个更值得选？"],
            cells.Count, cells.Count, false, new(new(2, 3, 4), cells, null, domains, false, 12, 8), Platforms,
            new(2026, 12, 25, 16, 30, 59, TimeSpan.Zero), new(2027, 1, 24, 16, 30, 59, TimeSpan.Zero), new("sending", "z***@example.test"));
    }

    private static FreeCheckInsight Insight() => new("这次回答认可云杉家居的做工。",
        [new("做工扎实", [new("doubao", "豆包", 0, "榫卯结实，漆面环保"), new("deepseek", "DeepSeek", 1, "用料足")])],
        [new("交货慢", [new("tencent_yuanbao", "腾讯元宝", 2, "旺季要等两个月")])],
        [new("款式多", [new("doubao", "豆包", 2, "北桥家居款式更多")])],
        [new("价格", [new("doubao", "豆包", 0, "起售价 1,800 元")])],
        [new("环保", ["云杉家居", "北桥家居", "南山木作"]), new("预算有限", ["南山木作"])], [new("南山木作", 5), new("小米", 6)], 6,
        [new("写选购说明", "写清适合谁，放上检测报告。", ["豆包", "DeepSeek"]), new("核对价格", "公开现在的价格和日期。", ["豆包"])]);

    private static PdfDocument Render(FreeCheckResult result) => PdfDocument.Open(new FreeCheckPdfRenderer().Render(result, Url));

    // Where lines and columns break depends on the layout, so texts are compared without white space.
    private static string Text(PdfDocument pdf) => Compact(string.Concat(pdf.GetPages().Select(page => page.Text)));

    private static string Compact(string text) => string.Concat(text.Where(letter => !char.IsWhiteSpace(letter)));

    private static void InOrder(string text, params string[] expected)
    {
        var start = 0;
        foreach (var words in expected.Select(Compact))
        {
            var found = text.IndexOf(words, start, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Missing or out of order: {words}");
            start = found + words.Length;
        }
    }

    private static void AssertLayout(PdfDocument pdf)
    {
        foreach (var page in pdf.GetPages())
        {
            var letters = page.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
            Assert.DoesNotContain(letters, letter => letter.StartBaseLine.X < 47.9 || letter.EndBaseLine.X > 547.1 || letter.StartBaseLine.Y is < 30 or > 794);
            Assert.DoesNotContain(letters, letter => letter.PointSize < 9);
            for (var first = 0; first < letters.Length; first++)
                for (var second = first + 1; second < letters.Length; second++)
                    Assert.False(Overlap(letters[first], letters[second]), $"Page {page.Number}: {letters[first].Value} and {letters[second].Value} overlap.");
        }
    }

    private static bool Bold(Letter letter) => letter.RenderingMode == TextRenderingMode.FillThenStroke;

    // Above the footer.
    private static Letter[] LastLine(Page page)
    {
        var body = page.Letters.Where(letter => letter.StartBaseLine.Y > 50).ToArray();
        return [.. body.Where(letter => letter.StartBaseLine.Y < body.Min(other => other.StartBaseLine.Y) + 5)];
    }

    private static bool Overlap(Letter a, Letter b) => Math.Abs(a.StartBaseLine.Y - b.StartBaseLine.Y) < Math.Min(a.PointSize, b.PointSize)
        && a.StartBaseLine.X < b.EndBaseLine.X - 0.1 && b.StartBaseLine.X < a.EndBaseLine.X - 0.1;
}
