namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>从首页链接里为每类内容选一个页面抽查：先看链接文字，再看路径。</summary>
internal static class SiteCheckLinks
{
    internal const string About = "about", Product = "product", Faq = "faq", Contact = "contact", Proof = "proof", Article = "article", Detail = "detail", Post = "post";

    /// <summary>选中的页面；<see cref="OtherHost"/> 表示入口在同一网站的其他子域名，不抽查。</summary>
    internal sealed record Target(string Kind, Uri Url, bool OtherHost);

    private sealed record Words(string Kind, string[] Texts, string[] Paths);

    // The first words name the page best. Order of the kinds: a page is used for one kind only.
    private static readonly Words[] Kinds =
    [
        new(About, ["公司介绍", "公司简介", "企业介绍", "企业简介", "集团介绍", "集团简介", "品牌介绍", "品牌故事", "关于我们", "关于", "了解我们", "走进", "about us", "about", "who we are", "our story", "company"],
            ["about", "company", "profile", "intro", "aboutus", "about-us", "gongsi", "brand-story"]),
        new(Faq, ["常见问题", "常见问答", "问题解答", "faq", "帮助中心", "帮助", "help center", "help", "服务支持", "支持"],
            ["faq", "faqs", "help", "support", "question", "questions"]),
        new(Proof, ["证书与资质", "资质证书", "荣誉资质", "资质荣誉", "荣誉", "资质", "证书", "认证", "客户案例", "成功案例", "工程案例", "应用案例", "案例", "合作客户", "certifications", "certificates", "case studies", "customers", "cases"],
            ["certificate", "certificates", "certification", "honor", "honors", "case", "cases", "case-studies", "customers", "zizhi", "anli"]),
        new(Article, ["选型指南", "选购指南", "采购指南", "知识库", "知识", "指南", "技术文章", "博客", "行业资讯", "资讯", "新闻", "blog", "guides", "resources", "insights", "news"],
            ["blog", "blogs", "article", "articles", "knowledge", "guide", "guides", "news", "resources", "insights", "learn"]),
        new(Contact, ["联系我们", "联系方式", "联系", "contact us", "contact"], ["contact", "contacts", "contactus", "contact-us", "lianxi"]),
        new(Product, ["产品中心", "全部产品", "产品介绍", "全部商品", "产品", "商品", "解决方案", "服务项目", "业务", "方案", "服务", "功能", "products", "product", "solutions", "services", "features", "platform", "shop all", "shop"],
            ["product", "products", "solution", "solutions", "service", "services", "feature", "features", "business", "collections", "shop"]),
    ];

    private static readonly string[] Unwanted = ["协议", "条款", "隐私", "政策", "声明", "登录", "注册", "投诉", "我的", "购物车", "招聘", "my ", "account", "cart", "registration", "privacy", "terms", "policy", "login", "sign"];
    private static readonly string[] Files = [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".zip", ".rar", ".apk", ".exe", ".dmg", ".jpg", ".jpeg", ".png", ".gif", ".svg", ".webp", ".mp4", ".mp3", ".xml"];
    // English needs more letters for the same words.
    private static int MaxText(string text) => text.Length > 0 && char.IsAscii(text[0]) ? 40 : 24;

    internal static IReadOnlyList<Target> Pick(SiteCheckPage page, Uri home)
    {
        var root = home;
        if (page.BaseHref is { Length: <= 1_000 } href && Uri.TryCreate(home, href, out var declared) && IsWeb(declared)) root = declared;
        var links = new List<(Uri Url, string Text, string[] Path, bool OtherHost)>();
        foreach (var link in page.Links)
        {
            if (Resolve(root, link.Href) is not { } clean) continue;
            if (SamePage(clean, home) || Files.Any(file => clean.AbsolutePath.EndsWith(file, StringComparison.OrdinalIgnoreCase))) continue;
            var (own, host) = (Host(home), Host(clean));
            if (host == own) links.Add((clean, link.Text, Segments(clean), false));
            else if (host.EndsWith("." + own, StringComparison.Ordinal)) links.Add((clean, link.Text, Segments(clean), true));
        }

        var targets = new List<Target>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in Kinds)
        {
            (int Rank, int Length, Uri Url, bool OtherHost)? best = null;
            foreach (var (url, text, path, otherHost) in links)
            {
                if (used.Contains(url.AbsoluteUri) || Rank(kind, path, text) is not { } rank) continue;
                // A page on this host can be read, so it always comes before one that cannot.
                if (otherHost) rank += 1_000;
                if (best is { } current && (rank, text.Length).CompareTo((current.Rank, current.Length)) >= 0) continue;
                best = (rank, text.Length, url, otherHost);
            }
            if (best is not { } chosen) continue;
            used.Add(chosen.Url.AbsoluteUri);
            targets.Add(new Target(kind.Kind, chosen.Url, chosen.OtherHost));
        }
        return targets;
    }

    /// <summary>从列表页里选一个详情页：地址在列表页之下，或首页没有链接过的同站页面。</summary>
    internal static Uri? PickDetail(SiteCheckPage list, Uri listUrl, SiteCheckPage home, Uri homeUrl)
    {
        var known = home.Links.Select(link => Resolve(homeUrl, link.Href)?.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
        var prefix = listUrl.AbsolutePath.TrimEnd('/') + "/";
        Uri? other = null;
        foreach (var link in list.Links)
        {
            if (link.Text.Length < 4 || Resolve(listUrl, link.Href) is not { } url || Host(url) != Host(homeUrl) || SamePage(url, homeUrl) || url.AbsolutePath.TrimEnd('/') == listUrl.AbsolutePath.TrimEnd('/')) continue;
            if (Files.Any(file => url.AbsolutePath.EndsWith(file, StringComparison.OrdinalIgnoreCase)) || Rank(Kinds[0], [], link.Text) is not null) continue;
            if (Unwanted.Any(word => link.Text.Contains(word, StringComparison.OrdinalIgnoreCase)) || url.Query.Contains("page", StringComparison.OrdinalIgnoreCase)) continue;
            if (prefix.Length > 1 && url.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return url;
            if (other is null && !known.Contains(url.AbsoluteUri)) other = url;
        }
        return other;
    }

    /// <summary>标题是否像某类内容的标题，例如首页上的「关于我们」一节。</summary>
    internal static bool Names(string kind, string heading) => heading.Length <= MaxText(heading)
        && Kinds.First(words => words.Kind == kind).Texts.Any(word => Contains(heading, word));

    private static int? Rank(Words kind, string[] segments, string text)
    {
        if (Unwanted.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)) || segments.Any(segment => segment is "account" or "login" or "cart" or "user")) return null;
        if (text.Length > 0 && text.Length <= MaxText(text))
            for (var index = 0; index < kind.Texts.Length; index++)
                if (Contains(text, kind.Texts[index])) return index;
        for (var index = 0; index < kind.Paths.Length; index++)
            if (segments.Any(segment => IsNamed(segment, kind.Paths[index]))) return 100 + index;
        return null;
    }

    // "about", or "about.html".
    private static bool IsNamed(string segment, string name) => segment.StartsWith(name, StringComparison.Ordinal)
        && (segment.Length == name.Length || segment[name.Length] == '.');

    private static string[] Segments(Uri url) => url.AbsolutePath.ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);

    // A host made of invisible characters passes TryCreate and throws only when its name is read.
    private static Uri? Resolve(Uri root, string href)
    {
        try
        {
            if (!Uri.TryCreate(root, href, out var url) || !IsWeb(url) || url.AbsoluteUri.Length > 1_000 || url.IdnHost.Length == 0) return null;
            return new UriBuilder(url) { Fragment = string.Empty }.Uri;
        }
        catch (UriFormatException) { return null; }
    }

    // An English word has to stand alone: "about" is not part of "roundabout".
    private static bool Contains(string text, string word)
    {
        var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || !char.IsAsciiLetter(word[0])) return at >= 0;
        return (at == 0 || !char.IsAsciiLetter(text[at - 1])) && (at + word.Length == text.Length || !char.IsAsciiLetter(text[at + word.Length]));
    }

    private static bool IsWeb(Uri url) => url.Scheme is "http" or "https" && url.IsDefaultPort && url.UserInfo.Length == 0;

    private static bool SamePage(Uri url, Uri home) => Host(url) == Host(home)
        && url.PathAndQuery.TrimEnd('/') is var path && (path.Length == 0 || path == home.PathAndQuery.TrimEnd('/'));

    internal static string Host(Uri url)
    {
        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
