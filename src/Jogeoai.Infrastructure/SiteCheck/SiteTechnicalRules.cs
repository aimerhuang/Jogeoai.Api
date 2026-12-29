using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>技术基础维度：全部由程序从页面事实得出，比 12 项通过与否更细，做得规范的网站也能看到下一步（纯函数）。</summary>
internal static partial class SiteTechnicalRules
{
    internal const string Key = "technical";
    internal const string Readable = "正文可读性";
    /// <summary>内页去掉与首页重复的文字后少于这么多字，就是不运行脚本时读不到。</summary>
    internal const int MinOwnText = 30;
    internal const int GoodDescription = 50;
    internal const int LongDescription = 160;
    internal const int LongTitle = 40;

    internal static SiteDimension Evaluate(SiteCheckFacts facts, SiteCheckResult result)
    {
        var home = facts.Home!;
        var factors = new List<SiteFactor>();
        var ideas = new List<SiteImprovement>();

        string Status(string key) => result.Items.First(item => item.Key == key).Status;
        string Evidence(string key) => result.Items.First(item => item.Key == key).Evidence;
        void Factor(string name, string level, string finding) => factors.Add(new SiteFactor(name, level, finding, null, null));
        // An idea belongs to the factor written just before it.
        void Idea(string title, string why, string how, bool high = false) => ideas.Add(new SiteImprovement(Key, factors[^1].Name, title, why, how, null, high ? "high" : "medium"));

        // Crawling and indexing.
        var problems = new[] { "crawler_rules", "indexable", "sitemap" }.Where(key => Status(key) == "issue").ToArray();
        var unknown = new[] { "crawler_rules", "sitemap" }.Where(key => Status(key) == "unread").ToArray();
        Factor("抓取与收录", problems.Length == 0 ? unknown.Length == 0 ? SiteDiagnosisRules.Strong : SiteDiagnosisRules.Improve : problems.Contains("sitemap") && problems.Length == 1 ? SiteDiagnosisRules.Improve : SiteDiagnosisRules.Weak,
            problems.Length == 0 ? unknown.Length == 0 ? "没有发现拦截搜索和问答类爬虫的规则，也没有禁止收录。" : string.Concat(unknown.Select(Evidence)) + "这部分没有得出结论。" : string.Concat(problems.Concat(unknown).Select(Evidence)));
        if (problems.Length == 0 && unknown.Length > 0) Idea("确认爬虫能读到规则文件", "robots.txt 或网站地图读不到时，有的爬虫会暂停抓取整个网站。", "在服务器和 CDN 上确认这两个文件对普通访问返回正常内容，没有被防火墙拦截，再重新检测。");
        foreach (var key in problems)
        {
            var item = result.Items.First(item => item.Key == key);
            Idea(key switch { "crawler_rules" => "放行搜索和问答类爬虫", "indexable" => "去掉首页的 noindex", _ => "补上网站地图" },
                key == "sitemap" ? "没有网站地图时，爬虫只能顺着链接找页面，层级深的产品页和文章容易漏掉。" : "爬虫进不来或不能收录，后面的内容写得再好也用不上。", item.Advice!, high: key != "sitemap");
        }

        // What is there without running scripts.
        var readable = Status("static_text") == "pass";
        // The homepage may be written out while every page behind it is an empty shell.
        var inner = facts.Pages.Where(page => page.Page is not null).ToArray();
        var empty = inner.Count(page => IsEmpty(page.Page!, home));
        var hollow = readable && empty >= 2 && empty * 2 >= inner.Length;
        Factor(Readable, readable && !hollow ? SiteDiagnosisRules.Strong : SiteDiagnosisRules.Weak,
            Evidence("static_text") + (hollow ? $"但抽查的 {inner.Length} 个内页里，有 {empty} 个不运行脚本时几乎读不到自己的内容。" : string.Empty));
        if (hollow) Idea("让内页正文不依赖脚本", "产品、案例和常见问题写得再全，不运行脚本的 AI 爬虫也只能看到空页面，客户问到细节时就用不上。", "用服务端渲染或预渲染直接输出内页的标题、正文、参数和问答；先做产品页和常见问题页，做完后再诊断一次，才能看出内容本身还缺什么。", high: true);
        if (!readable) Idea("让首页正文不依赖脚本", "不少 AI 爬虫不运行脚本，现在它们看到的首页几乎是空的，产品和公司信息都进不了回答。", "用服务端渲染或预渲染直接输出首页的公司介绍、产品名称、主要参数和链接；先做首页，再做产品页。", high: true);

        // Title and description.
        var (title, description) = (Width(home.Title), Width(home.Description));
        var texts = new List<string>();
        if (Status("title_description") == "issue") texts.Add(Evidence("title_description"));
        if (title > LongTitle) texts.Add($"标题有 {title} 个字，偏长，后半部分容易被截掉。");
        if (description is >= SiteCheckRules.MinDescription and < GoodDescription) texts.Add($"描述有 {description} 个字，偏短，只够说一件事。");
        if (description > LongDescription) texts.Add($"描述有 {description} 个字，偏长，重点不突出。");
        Factor("标题与描述", texts.Count == 0 ? SiteDiagnosisRules.Strong : Status("title_description") == "issue" ? SiteDiagnosisRules.Weak : SiteDiagnosisRules.Improve,
            texts.Count == 0 ? $"标题 {title} 个字、描述 {description} 个字，长度合适。" : string.Concat(texts));
        if (texts.Count > 0) Idea("重写首页标题和描述", "标题和描述是 AI 判断页面讲什么的第一处依据，也常被直接引用。", $"标题控制在 {LongTitle} 字以内，写“品牌 + 主营产品”；描述写 {GoodDescription} 到 {LongDescription} 字，说清主要产品、适用场景、服务对象和一个可核对的优势。");

        // Structured data: having some is not the same as describing the company with it.
        var pages = facts.Pages.Where(page => page.Page is not null).Select(page => page.Page!).Append(home).ToArray();
        if (home.JsonLdTypes.Count == 0 && facts.HomeTruncated)
            Factor("结构化数据", SiteDiagnosisRules.Improve, "首页太大，只读了前面一部分，这部分里没有看到 JSON-LD。");
        else if (home.JsonLdTypes.Count == 0)
        {
            Factor("结构化数据", SiteDiagnosisRules.Weak, "首页没有可用的 JSON-LD 结构化数据，AI 只能从正文里猜公司信息。");
            Idea("用 JSON-LD 写明公司信息", "没有结构化数据时，公司全称、别名、官网和联系方式要靠猜，容易和同名公司混在一起。", "在首页加 Organization：写全称、品牌名和英文名、标志、成立时间、地址、电话，并用 sameAs 指向官方账号和百科等页面。", high: true);
        }
        else
        {
            var missing = new[] { ("logo", "标志"), ("description", "公司简介"), ("foundingDate", "成立时间"), ("telephone", "电话"), ("address", "地址") }
                .Where(field => !home.JsonLdFields.Contains(field.Item1)).Select(field => field.Item2).ToList();
            var own = SiteCheckLinks.Host(facts.FinalUrl!);
            var profiles = home.SameAs.Count(link => Uri.TryCreate(link, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && SiteCheckLinks.Host(url) != own);
            var absent = new List<string>();
            if (facts.Pages.Any(page => page is { Kind: SiteCheckLinks.Faq, Page: not null }) && !pages.Any(page => page.JsonLdTypes.Contains("FAQPage"))) absent.Add("常见问题页没有 FAQPage");
            // A page linked under "products" may also be a story or an events list; its address tells.
            if (facts.Pages.Any(page => page is { Kind: SiteCheckLinks.Detail, Page: not null } && ProductAddress().IsMatch(new Uri(page.Url).AbsolutePath)) && !pages.Any(page => page.JsonLdTypes.Contains("Product"))) absent.Add("抽查的产品页没有 Product");
            var findings = new List<string>();
            if (missing.Count > 0) findings.Add($"公司信息缺少{string.Join("、", missing)}");
            if (profiles < 2) findings.Add(profiles == 0 ? "sameAs 没有指向其他官方页面" : "sameAs 只指向 1 个其他官方页面");
            findings.AddRange(absent);
            Factor("结构化数据", findings.Count == 0 ? SiteDiagnosisRules.Strong : SiteDiagnosisRules.Improve,
                findings.Count == 0 ? "公司信息、官方账号和页面类型都用 JSON-LD 写清楚了。" : $"已有 JSON-LD（{string.Join("、", home.JsonLdTypes.Order(StringComparer.Ordinal).Take(4))}），但{string.Join("；", findings)}。");
            if (findings.Count > 0)
            {
                var how = new List<string>();
                if (missing.Count > 0) how.Add($"在 Organization 里补{string.Join("、", missing)}");
                if (profiles < 2) how.Add("用 sameAs 列出百科、公众号主页、行业平台店铺等能证明同一家公司的页面");
                if (absent.Any(text => text.Contains("FAQPage", StringComparison.Ordinal))) how.Add("给常见问题页加 FAQPage，逐条写问题和答案");
                if (absent.Any(text => text.Contains("Product", StringComparison.Ordinal))) how.Add("给产品页加 Product，写名称、型号、参数和图片");
                Idea("把结构化数据补完整", "字段不全时，AI 难以确认公司身份，也难以把型号和参数对应起来。", string.Join("；", how) + "。");
            }
        }

        // Headings.
        var main = home.Headings.Count(heading => heading.Level == 1);
        var clear = Status("headings") == "pass";
        Factor("标题层级", clear && main == 1 ? SiteDiagnosisRules.Strong : SiteDiagnosisRules.Improve, main > 1 ? $"首页有 {main} 个一级标题，AI 分不清哪个是主题。" : Evidence("headings"));
        if ((!clear || main != 1) && !facts.HomeTruncated) Idea("理顺首页标题层级", "AI 按标题切分内容，层级不清时摘出来的段落会缺少上下文。", "首页只留一个 h1，写清公司和主营业务；产品、优势、案例各用一个 h2，具体条目用 h3。");

        // Pictures say nothing without a text.
        if (home.Images >= 3)
        {
            var share = home.ImagesWithAlt * 100 / home.Images;
            Factor("图片说明", share >= 90 ? SiteDiagnosisRules.Strong : share >= 50 ? SiteDiagnosisRules.Improve : SiteDiagnosisRules.Weak, $"首页 {home.Images} 张图片里，{home.ImagesWithAlt} 张有文字说明（alt）。");
            if (share < 90) Idea("给图片补文字说明", "参数图、资质图、案例图里的信息，AI 爬虫大多读不到。", "给产品图、证书图、参数图写 alt，说明型号、用途和图里的关键信息；重要参数同时用文字写在页面上。");
        }

        // Dates a machine can read.
        var articles = facts.Pages.Where(page => page is { Kind: SiteCheckLinks.Article or SiteCheckLinks.Post or SiteCheckLinks.Detail, Page: not null }).Select(page => page.Page!).ToArray();
        if (articles.Length > 0)
        {
            var marked = articles.Any(page => page.JsonLdFields.Contains("dateModified") || page.JsonLdFields.Contains("datePublished"));
            var visible = articles.Any(page => Date().IsMatch(page.Text));
            Factor("更新时间标记", marked ? SiteDiagnosisRules.Strong : SiteDiagnosisRules.Improve,
                marked ? "抽查的内页用结构化数据写了发布或更新时间。" : visible ? "抽查的内页正文里有日期，但没有用结构化数据标明发布或更新时间。" : "抽查的内页没有看到发布或更新时间。");
            if (!marked) Idea("标明发布和更新时间", "AI 回答选型和价格类问题时偏向较新的内容，没有日期就无法判断是否过时。", "在文章和产品页写明发布与更新日期，并在 JSON-LD 里加 datePublished 和 dateModified；内容真正修改时才更新日期。");
        }

        var level = SiteDiagnosisRules.LevelOf(factors);
        var good = factors.Where(factor => factor.Level == SiteDiagnosisRules.Strong).Select(factor => factor.Name).ToArray();
        var rest = factors.Where(factor => factor.Level != SiteDiagnosisRules.Strong).Select(factor => factor.Name).ToArray();
        var conclusion = rest.Length == 0 ? "抓取、可读性、标题和结构化数据都比较规范，技术上不影响 AI 读取，提升重点应放在内容上。"
            : $"{(good.Length > 0 ? $"{string.Join("、", good)}做得规范。" : string.Empty)}{string.Join("、", rest)}{(level == SiteDiagnosisRules.Weak ? "是明显短板，会直接影响 AI 能读到多少内容。" : "还可以做得更完整，让 AI 更准确地识别公司和产品。")}";
        return new SiteDimension(Key, "技术基础", level, conclusion, factors, [.. ideas.OrderBy(idea => idea.Impact == "high" ? 0 : 1).Take(4)]);
    }

    [GeneratedRegex(@"/(?:products?|goods|items?|chanpin|cp|shop)(?:/|[-_.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProductAddress();

    internal static bool IsEmpty(SiteCheckPage page, SiteCheckPage home) => page.TextLengthBeyond(home) < MinOwnText;

    // Latin letters take about half the room of a Chinese character.
    private static int Width(string? text) => text is null ? 0 : (text.Sum(character => character < 0x2E80 ? 1 : 2) + 1) / 2;

    [GeneratedRegex(@"20[12]\d\s?[-/.年]\s?(?:0?[1-9]|1[0-2])\s?[-/.月]|(?<!\d)\d{1,2}[-/.]\d{1,2}[-/.]20[12]\d(?!\d)|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.?\s+\d{1,2},?\s+20[12]\d", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Date();
}
