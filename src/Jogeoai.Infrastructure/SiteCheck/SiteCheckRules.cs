using System.Globalization;
using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>robots.txt、网站地图等文件的读取结论。</summary>
internal enum SiteFileState
{
    /// <summary>读到了。</summary>
    Found,
    /// <summary>网站明确没有。</summary>
    Absent,
    /// <summary>服务器拒绝了我们的程序（401、403、429），不能说明有没有。</summary>
    Refused,
    /// <summary>服务器返回 5xx。</summary>
    ServerError,
    /// <summary>超时或网络错误。</summary>
    Unread,
}

/// <summary>抽查的内页；没有读到时 <see cref="Page"/> 为空。</summary>
internal sealed record SiteCheckInnerPage(string Kind, string Url, string Status, SiteCheckPage? Page);

/// <summary>一次检测读到的全部内容。</summary>
internal sealed record SiteCheckFacts
{
    internal required string Url { get; init; }
    internal Uri? FinalUrl { get; init; }
    /// <summary>首页没有打开的原因，写给访客看。</summary>
    internal string? HomeFailure { get; init; }
    internal bool HttpOnly { get; init; }
    internal SiteCheckPage? Home { get; init; }
    /// <summary>首页超过读取上限，只读了前面一部分：没找到不等于没有。</summary>
    internal bool HomeTruncated { get; init; }
    internal IReadOnlyCollection<string> NoIndexHeader { get; init; } = [];
    internal SiteFileState RobotsState { get; init; } = SiteFileState.Unread;
    internal RobotsTxt Robots { get; init; } = RobotsTxt.Empty;
    internal SiteFileState SitemapState { get; init; } = SiteFileState.Unread;
    internal bool? HasLlmsTxt { get; init; }
    internal IReadOnlyList<SiteCheckInnerPage> Pages { get; init; } = [];
}

/// <summary>12 项的判定标准与文案（纯函数）。阈值的校准记录见 Trellis 12-28-homepage-site-readability-check 的 verification.md。</summary>
internal static partial class SiteCheckRules
{
    internal const int MinHomeText = 200;
    internal const int MinPageText = 200;
    internal const int MinSectionText = 100;
    internal const int MinDescription = 20;
    internal const int MinSubheadings = 2;
    internal const int MinQuestions = 3;
    /// <summary>首页的链接少于这个数时，菜单多半由脚本生成。</summary>
    internal const int MinLinks = 10;

    private const string Pass = "pass", Issue = "issue", Unread = "unread";
    private const string NotOpened = "首页没有打开，这一项没有检查。";
    private const string ScriptHint = "首页内容可能由脚本生成，不运行脚本时没有读到。";

    internal static SiteCheckResult Evaluate(SiteCheckFacts facts, DateTimeOffset checkedAt)
    {
        var path = facts.FinalUrl?.PathAndQuery ?? "/";
        var crawlers = AiCrawlers.All.Select(crawler => new SiteCheckCrawler(crawler.Name, crawler.Vendor, crawler.Purpose, facts.RobotsState switch
        {
            SiteFileState.Unread or SiteFileState.Refused => null,
            // RFC 9309: while the server fails to answer, a crawler has to stay away.
            SiteFileState.ServerError => false,
            _ => facts.Robots.IsAllowed(crawler.Name, path),
        })).ToArray();
        var read = facts.Pages.Where(page => page.Page is not null).Select(page => page.Page!).ToArray();
        var items = new[]
        {
            HomeReachable(facts), CrawlerRules(facts, crawlers), Indexable(facts), Sitemap(facts), StaticText(facts), TitleDescription(facts),
            Headings(facts), StructuredData(facts), Content(facts, SiteCheckLinks.About), Content(facts, SiteCheckLinks.Product), Questions(facts, read), Contact(facts, read),
        };
        var pages = new List<SiteCheckPageView>
        {
            new(facts.FinalUrl?.AbsoluteUri ?? facts.Url, "home", facts.Home is null ? "failed" : "read", facts.Home?.TextLength),
        };
        pages.AddRange(facts.Pages.Select(page => new SiteCheckPageView(page.Url, page.Kind, page.Status, page.Page?.TextLength)));
        return new SiteCheckResult(facts.Url, facts.FinalUrl?.AbsoluteUri, checkedAt, facts.Home is not null, items.Count(item => item.Status == Pass),
            items.Count(item => item.Status == Issue), items.Count(item => item.Status == Unread), items, crawlers, pages, facts.HasLlmsTxt);
    }

    private static SiteCheckItem HomeReachable(SiteCheckFacts facts)
    {
        const string key = "home_reachable", title = "首页访问";
        if (facts.Home is null)
            return new(key, "access", title, Issue, $"我们的检测程序没能打开首页：{facts.HomeFailure}",
                "先确认网址能在浏览器里正常打开。如果能，请检查防火墙或 CDN 是否拦截了程序访问，再重新检测。");
        return new(key, "access", title, Pass, facts.HttpOnly ? "首页能打开，但 https 连不上，这次用的是 http。建议启用 https。" : "首页能正常打开。", null);
    }

    private static SiteCheckItem CrawlerRules(SiteCheckFacts facts, SiteCheckCrawler[] crawlers)
    {
        const string key = "crawler_rules", title = "搜索和问答类爬虫";
        switch (facts.RobotsState)
        {
            case SiteFileState.Unread:
                return new(key, "access", title, Unread, "这次没有读到 robots.txt。", null);
            case SiteFileState.Refused:
                return new(key, "access", title, Unread, "服务器拒绝了我们读取 robots.txt，不知道里面怎么写。", null);
            case SiteFileState.ServerError:
                return new(key, "access", title, Issue, "robots.txt 返回服务器错误，按规范爬虫会暂停访问整个网站。", "让 /robots.txt 正常返回；没有这个文件时应返回 404。");
        }
        var blocked = crawlers.Where(crawler => crawler is { Purpose: AiCrawlers.Search, Allowed: false }).Select(crawler => crawler.Name).ToArray();
        if (blocked.Length > 0)
            return new(key, "access", title, Issue, $"robots.txt 不允许这些爬虫访问首页：{string.Join("、", blocked)}。",
                "在 robots.txt 里去掉针对它们的 Disallow，或单独为它们写一组 Allow: /。");
        var training = crawlers.Where(crawler => crawler is { Purpose: AiCrawlers.Training, Allowed: false }).Select(crawler => crawler.Name).ToArray();
        var evidence = facts.RobotsState == SiteFileState.Absent ? "网站没有 robots.txt，等于没有限制。" : "robots.txt 允许搜索和问答类爬虫访问首页。";
        if (training.Length > 0) evidence += $"另外不允许 {string.Join("、", training)} 用于模型训练，这是网站自己的选择，不算问题。";
        return new(key, "access", title, Pass, evidence, null);
    }

    private static SiteCheckItem Indexable(SiteCheckFacts facts)
    {
        const string key = "indexable", title = "收录设置";
        if (facts.Home is null) return new(key, "access", title, Unread, NotOpened, null);
        var (tag, header) = (facts.Home.NoIndex, facts.NoIndexHeader);
        if (tag.Count + header.Count == 0) return new(key, "access", title, Pass, "首页没有对搜索类爬虫写 noindex。", null);
        var agents = tag.Concat(header).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(key, "access", title, Issue, $"首页的{(tag.Count > 0 ? "标签" : "响应头 X-Robots-Tag ")}写了 noindex，"
            + (agents.Contains("*") ? "要求搜索引擎不要收录它。" : $"要求 {string.Join("、", agents)} 不要收录它。"), "如果不是有意隐藏，去掉首页的 noindex。");
    }

    private static SiteCheckItem Sitemap(SiteCheckFacts facts)
    {
        const string key = "sitemap", title = "网站地图";
        return facts.SitemapState switch
        {
            SiteFileState.Found => new(key, "access", title, Pass, "找到了网站地图，爬虫能据此发现页面。", null),
            SiteFileState.Unread => new(key, "access", title, Unread, "这次没有读到网站地图。", null),
            SiteFileState.Refused => new(key, "access", title, Unread, "服务器拒绝了我们读取网站地图。", null),
            _ => new(key, "access", title, Issue, facts.Robots.Sitemaps.Count > 0 ? "robots.txt 里写了网站地图，但打不开，或内容不是网站地图。" : "没有找到网站地图（查了 robots.txt 和 /sitemap.xml）。",
                "生成 sitemap.xml，列出重要页面，并在 robots.txt 里写上它的地址。"),
        };
    }

    private static SiteCheckItem StaticText(SiteCheckFacts facts)
    {
        const string key = "static_text", title = "不运行脚本时的正文";
        if (facts.Home is not { } home) return new(key, "readable", title, Unread, NotOpened, null);
        var count = home.TextLength.ToString("N0", CultureInfo.InvariantCulture);
        return home.TextLength >= MinHomeText
            ? new(key, "readable", title, Pass, $"不运行脚本时，首页能读到 {count} 个字。", null)
            : new(key, "readable", title, Issue, $"不运行脚本时，首页只能读到 {count} 个字。不少爬虫不运行脚本，看到的就是这些。",
                "让服务器直接输出首页的主要文字（服务端渲染或预渲染），不要只靠脚本或图片展示。");
    }

    private static SiteCheckItem TitleDescription(SiteCheckFacts facts)
    {
        const string key = "title_description", title = "标题和描述";
        if (facts.Home is not { } home) return new(key, "readable", title, Unread, NotOpened, null);
        var problems = new List<string>();
        if (string.IsNullOrEmpty(home.Title)) problems.Add("没有页面标题");
        else if (GenericTitle().IsMatch(home.Title)) problems.Add($"页面标题只写了「{home.Title}」");
        if (string.IsNullOrEmpty(home.Description)) problems.Add("没有页面描述");
        else if (home.Description.Length < MinDescription) problems.Add($"页面描述只有 {home.Description.Length} 个字");
        return problems.Count == 0
            ? new(key, "readable", title, Pass, $"标题：{Excerpt(home.Title!)}；描述：{Excerpt(home.Description!)}", null)
            : new(key, "readable", title, Issue, $"{string.Join("，", problems)}。", "标题写清品牌名和主营业务，描述用一两句话说明你是谁、做什么、服务谁。");
    }

    private static SiteCheckItem Headings(SiteCheckFacts facts)
    {
        const string key = "headings", title = "标题层级";
        if (facts.Home is not { } home) return new(key, "content", title, Unread, NotOpened, null);
        var (main, sub) = (home.Headings.Count(heading => heading.Level == 1), home.Headings.Count(heading => heading.Level is 2 or 3));
        if (main > 0 && sub >= MinSubheadings) return new(key, "content", title, Pass, $"首页有 {main} 个一级标题（h1）、{sub} 个二三级标题（h2、h3）。", null);
        return Missing(facts, key, title, Hint(home, $"首页有 {main} 个一级标题（h1）、{sub} 个二三级标题（h2、h3）。"),
            "用一个 h1 说明你是谁、做什么，再用 h2、h3 把产品、优势、案例等内容分段。");
    }

    private static SiteCheckItem StructuredData(SiteCheckFacts facts)
    {
        const string key = "structured_data", title = "结构化数据";
        if (facts.Home is not { } home) return new(key, "content", title, Unread, NotOpened, null);
        if (home.JsonLdTypes.Count > 0) return new(key, "content", title, Pass, $"首页的 JSON-LD 声明了：{string.Join("、", home.JsonLdTypes.Take(5).Select(Excerpt))}。", null);
        return Missing(facts, key, title, home.InvalidJsonLd > 0 ? "首页有 JSON-LD，但格式有误，读不出内容。" : Hint(home, "首页没有 JSON-LD 结构化数据。"),
            "在首页加一段 JSON-LD，用 Organization 写明公司名称、官网、标志和联系方式。");
    }

    private static SiteCheckItem Content(SiteCheckFacts facts, string kind)
    {
        var about = kind == SiteCheckLinks.About;
        var (key, title, name) = about ? ("about", "公司介绍", "公司介绍") : ("product", "产品或服务说明", "产品或服务");
        if (facts.Home is not { } home) return new(key, "content", title, Unread, NotOpened, null);
        var advice = about ? "做一个公司介绍页，用文字写清成立时间、主营业务、服务对象和代表案例，并从首页链接过去。"
            : "为主要产品或服务各做一个页面，用文字写清用途、规格、适用对象和价格范围，并从首页链接过去。";
        var page = facts.Pages.FirstOrDefault(candidate => candidate.Kind == kind);
        var length = page?.Page?.TextLengthBeyond(home) ?? 0;
        if (length >= MinPageText) return new(key, "content", title, Pass, $"{name}页有 {length.ToString("N0", CultureInfo.InvariantCulture)} 个字的内容（不含与首页重复的部分）。", null);
        // Only a section the visitor would call that: a heading and enough text below it.
        if (home.Headings.FirstOrDefault(heading => heading.SectionLength >= MinSectionText && SiteCheckLinks.Names(kind, heading.Text)) is { } section)
            return new(key, "content", title, Pass, $"首页的「{Excerpt(section.Text)}」一节有 {section.SectionLength} 个字。", null);
        if (page is null) return Missing(facts, key, title, Hint(home, $"没有在首页找到{name}的入口。", links: true), advice);
        if (page.Page is null) return new(key, "content", title, Unread, NotRead(page, name), null);
        return new(key, "content", title, Issue, $"{name}页不运行脚本时只有 {length} 个字的内容（不含与首页重复的部分）。", advice);
    }

    private static SiteCheckItem Questions(SiteCheckFacts facts, SiteCheckPage[] read)
    {
        const string key = "faq", title = "常见问题";
        if (facts.Home is not { } home) return new(key, "content", title, Unread, NotOpened, null);
        if (read.Append(home).Any(page => page.JsonLdTypes.Contains("FAQPage"))) return new(key, "content", title, Pass, "找到了常见问题的结构化数据（FAQPage）。", null);
        var questions = read.Append(home).Max(page => page.Headings.Count(heading => Question().IsMatch(heading.Text)));
        if (questions >= MinQuestions) return new(key, "content", title, Pass, $"在抽查的页面里找到 {questions} 个问句标题。", null);
        var page = facts.Pages.FirstOrDefault(candidate => candidate.Kind == SiteCheckLinks.Faq);
        var length = page?.Page?.TextLengthBeyond(home) ?? 0;
        if (length >= MinPageText) return new(key, "content", title, Pass, $"常见问题或帮助页有 {length.ToString("N0", CultureInfo.InvariantCulture)} 个字的内容（不含与首页重复的部分）。", null);
        const string advice = "把客户常问的问题整理成一页，问题用标题，答案直接写在下面。";
        if (page is null) return Missing(facts, key, title, Hint(home, "没有在抽查的页面里找到常见问题。", links: true), advice);
        if (page.Page is null) return new(key, "content", title, Unread, NotRead(page, "常见问题"), null);
        return new(key, "content", title, Issue, $"常见问题或帮助页不运行脚本时只有 {length} 个字的内容（不含与首页重复的部分）。", advice);
    }

    private static SiteCheckItem Contact(SiteCheckFacts facts, SiteCheckPage[] read)
    {
        const string key = "contact", title = "联系方式";
        if (facts.Home is not { } home) return new(key, "content", title, Unread, NotOpened, null);
        var found = new List<string>();
        var pages = read.Append(home).ToArray();
        if (pages.Any(page => Phone().IsMatch(page.Text) || page.Links.Any(link => link.Href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)))) found.Add("电话");
        if (pages.Any(page => Mail().IsMatch(page.Text) || page.Links.Any(link => link.Href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))) found.Add("邮箱");
        if (pages.Any(page => Address().IsMatch(page.Text))) found.Add("地址");
        if (found.Count > 0) return new(key, "content", title, Pass, $"在抽查的页面里找到了{string.Join("、", found)}。", null);
        // The page exists but was not read, so nothing can be said about what is on it.
        if (facts.Pages.FirstOrDefault(page => page.Kind == SiteCheckLinks.Contact) is { Page: null } unread) return new(key, "content", title, Unread, NotRead(unread, "联系方式"), null);
        return Missing(facts, key, title, Hint(home, "没有在抽查的页面里找到电话、邮箱或地址。", links: true), "在页脚和联系页用文字写明电话、邮箱和地址，不要只放图片或二维码。");
    }

    private static string NotRead(SiteCheckInnerPage page, string name) => page.Status == "failed" ? $"首页有{name}的入口，但这次没有读到那个页面。"
        : $"首页有{name}的入口，但那个页面在其他域名，或 robots.txt 不允许读取（或没有读到），没有抽查。";

    private static string Hint(SiteCheckPage home, string text, bool links = false) =>
        home.TextLength < MinHomeText || links && home.Links.Count < MinLinks ? text + ScriptHint : text;

    // The footer with the links and the contact details comes last, in the part that was cut off.
    private static SiteCheckItem Missing(SiteCheckFacts facts, string key, string title, string evidence, string advice) => facts.HomeTruncated
        ? new(key, "content", title, Unread, $"首页超过 {SiteCheckFetcher.MaxBytes / 1024 / 1024} MB，只检查了前面一部分，没有得出结论。", null)
        : new(key, "content", title, Issue, evidence, advice);

    private static string Excerpt(string text)
    {
        const int maximum = 120;
        if (text.Length <= maximum) return text;
        return text[..(char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum)] + "…";
    }

    [GeneratedRegex(@"^\W*(?:首页|主页|网站首页|官网|home|home\s?page|index|welcome|untitled|document|title)\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GenericTitle();

    [GeneratedRegex(@"[?？]\s*$|^(?:\d+[.、]\s*|Q\d*[:：.]?\s*)?(?:如何|怎么|怎样|什么是|为什么|是否|哪些|多久|多少|how |what |why |can |does |is |do )", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Question();

    [GeneratedRegex(@"(?<![\d-])(?:[48]00[- ]?\d{3,4}[- ]?\d{3,4}|\(?0\d{2,3}\)?[- ]?\d{7,8}|1[3-9]\d[- ]?\d{4}[- ]?\d{4}|\+\d{1,3}[- ]?\(?\d{1,4}\)?(?:[- ]?\d{2,4}){2,4})(?![\d-]\d)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Phone();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){1,4}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Mail();

    [GeneratedRegex(@"(?:地址|总部|address)\s*[:：]\s*\S{4,}|[\u4e00-\u9fa5]{2,12}(?:路|街|大道|道)\s?\d{1,5}\s?号", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Address();
}
