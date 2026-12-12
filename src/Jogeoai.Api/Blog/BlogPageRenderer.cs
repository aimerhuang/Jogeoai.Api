namespace Jogeoai.Api.Blog;

/// <summary>
/// 官网文章页的服务端 HTML（不依赖 JS 即可完整阅读）。只输出结构与类名，样式来自前端打包的 blog.css；不写内联样式。
/// 所有动态文本经 HTML 编码；正文 HTML 已在保存时由 BlogMarkdown 渲染并清洗。
/// </summary>
public static partial class BlogPageRenderer
{
    private static readonly TimeZoneInfo China = ResolveChina();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Keep CJK readable while still escaping <, >, & and quotes so the JSON cannot close the <script> element.
        Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    /// <summary>/blog 列表页。</summary>
    /// <param name="options">站点配置。</param>
    /// <param name="page">已发布文章的一页。</param>
    /// <param name="pageNumber">当前页码（从 1 开始）。</param>
    /// <param name="pageSize">每页篇数。</param>
    /// <param name="categories">可见且非空的分类，用于列表导航。</param>
    /// <param name="category">当前分类，文章总列表为空。</param>
    public static string RenderList(BlogSiteOptions options, BlogPublishedPage page, int pageNumber, int pageSize,
        IReadOnlyList<BlogVisibleCategory>? categories = null, BlogVisibleCategory? category = null)
    {
        var basePath = category is null ? "/blog" : CategoryPath(category.Slug);
        string PagePath(int number) => number <= 1 ? basePath : $"{basePath}?page={number}";
        var canonical = options.BaseUrl + PagePath(pageNumber);
        var name = category?.Name ?? "文章";
        var title = category?.SeoTitle ?? name;
        title += (pageNumber > 1 ? $"（第 {pageNumber} 页）" : "") + $" - {options.SiteName}";
        // 分类简介列为 NOT NULL DEFAULT ''，未填写时是空串而不是 null，须按空白判断后回退。
        var description = category is null
            ? "Jogeo AI 关于 AI 搜索品牌可见度、生成式引擎优化（GEO）与大模型品牌监测的文章。"
            : string.IsNullOrWhiteSpace(category.Description)
                ? $"{options.SiteName}「{category.Name}」分类下的文章。"
                : category.Description;
        var pages = Math.Max(1, (int)Math.Ceiling((double)page.Total / pageSize));
        var crumbs = BaseBreadcrumb();
        if (category is not null) crumbs.Add((name, basePath));
        var body = new StringBuilder("<main id=\"main-content\" class=\"blog-main\"><div class=\"blog-wrap\">");
        AppendBreadcrumb(body, crumbs);
        body.Append("<header class=\"blog-list-header\"><h1 class=\"blog-title\">").Append(Text(name)).Append("</h1>");
        if (!string.IsNullOrEmpty(category?.Description)) body.Append("<p>").Append(Text(category.Description)).Append("</p>");
        body.Append("</header>");
        if (categories is { Count: > 0 })
        {
            body.Append("<nav class=\"blog-categories\" aria-label=\"文章分类\"><ul>");
            foreach (var item in categories)
                body.Append("<li><a href=\"").Append(Attr(CategoryPath(item.Slug))).Append("\">").Append(Text(item.Name)).Append("</a></li>");
            body.Append("</ul></nav>");
        }
        if (page.Items.Count == 0)
            body.Append("<p class=\"blog-empty\">").Append(pageNumber > 1 ? "这一页没有文章。" : "暂时还没有文章。").Append("</p>");
        else
        {
            body.Append("<ul class=\"blog-list\">");
            foreach (var item in page.Items) AppendCard(body, item, headingTag: "h2");
            body.Append("</ul>");
        }
        if (pages > 1)
        {
            body.Append("<nav class=\"blog-pagination\" aria-label=\"分页\">");
            if (pageNumber > 1)
                body.Append("<a rel=\"prev\" href=\"").Append(Attr(PagePath(pageNumber - 1))).Append("\">上一页</a>");
            body.Append("<span class=\"blog-pagination-status\">第 ").Append(pageNumber).Append(" / ").Append(pages).Append(" 页</span>");
            if (pageNumber < pages)
                body.Append("<a rel=\"next\" href=\"").Append(Attr(PagePath(pageNumber + 1))).Append("\">下一页</a>");
            body.Append("</nav>");
        }
        body.Append("</div></main>");

        var jsonLd = new List<object> { Breadcrumb(options, crumbs) };
        if (category is not null)
            jsonLd.Add(new Dictionary<string, object?> { ["@context"] = "https://schema.org", ["@type"] = "CollectionPage",
                ["name"] = name, ["description"] = description, ["url"] = canonical });
        return Layout(options, new PageHead(title, description, canonical, "website", null, jsonLd), body.ToString(), "blog");
    }

    /// <summary>/blog/{slug} 文章页。</summary>
    /// <param name="options">站点配置。</param>
    /// <param name="article">已发布文章。</param>
    /// <param name="recent">最近发布的其他文章（最多 3 篇）。</param>
    public static string RenderArticle(BlogSiteOptions options, BlogPublishedArticle article, IReadOnlyList<BlogPublishedArticle> recent)
    {
        var canonical = $"{options.BaseUrl}/blog/{article.Slug}";
        var title = $"{article.SeoTitle ?? article.Title} - {options.SiteName}";
        var description = article.SeoDescription ?? article.Summary;
        var cover = article.CoverImageUrl is null ? null : options.BaseUrl + article.CoverImageUrl;

        var body = new StringBuilder("<main id=\"main-content\" class=\"blog-main\"><div class=\"blog-wrap\">");
        var crumbs = BaseBreadcrumb();
        if (article.CategorySlug is not null && article.CategoryName is not null)
            crumbs.Add((article.CategoryName, CategoryPath(article.CategorySlug)));
        crumbs.Add((article.Title, "/blog/" + article.Slug));
        AppendBreadcrumb(body, crumbs);
        body.Append("<article class=\"blog-article\">");
        body.Append("<header class=\"blog-article-header\"><h1 class=\"blog-title\">").Append(Text(article.Title)).Append("</h1>");
        body.Append("<p class=\"blog-meta\">");
        AppendTime(body, "发布于", article.PublishedAt);
        if (Date(article.UpdatedAt) != Date(article.PublishedAt))
        {
            body.Append("<span aria-hidden=\"true\">·</span>");
            AppendTime(body, "更新于", article.UpdatedAt);
        }
        if (article.AuthorName is not null)
            body.Append("<span aria-hidden=\"true\">·</span><span>").Append(Text(article.AuthorName)).Append("</span>");
        body.Append("</p></header>");
        if (article.CoverImageUrl is not null)
        {
            body.Append("<img class=\"blog-cover\" src=\"").Append(Attr(article.CoverImageUrl)).Append("\" alt=\"").Append(Attr(article.CoverAlt ?? article.Title)).Append('"');
            AppendSize(body, article.CoverWidth, article.CoverHeight);
            body.Append(" decoding=\"async\">");
        }
        body.Append("<div class=\"blog-prose\">").Append(article.BodyHtml).Append("</div>");
        body.Append("</article>");

        body.Append("<aside class=\"blog-cta\" aria-labelledby=\"blog-cta-title\"><h2 id=\"blog-cta-title\" class=\"blog-cta-title\">看看你的品牌在 AI 回答中排第几</h2>");
        body.Append("<a class=\"blog-button\" href=\"/free-check\">免费体检</a></aside>");

        if (recent.Count > 0)
        {
            body.Append("<section class=\"blog-recent\" aria-labelledby=\"blog-recent-title\"><h2 id=\"blog-recent-title\" class=\"blog-section-title\">最新文章</h2><ul class=\"blog-list\">");
            foreach (var item in recent) AppendCard(body, item, headingTag: "h3");
            body.Append("</ul></section>");
        }
        body.Append("</div></main>");

        var publisher = new Dictionary<string, object?> { ["@type"] = "Organization", ["name"] = options.SiteName, ["url"] = options.BaseUrl + "/" };
        var articleLd = new Dictionary<string, object?>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "Article",
            ["headline"] = article.Title,
            ["description"] = description,
            ["datePublished"] = Iso(article.PublishedAt),
            ["dateModified"] = Iso(article.UpdatedAt),
            ["mainEntityOfPage"] = new Dictionary<string, object?> { ["@type"] = "WebPage", ["@id"] = canonical },
            ["url"] = canonical,
            ["inLanguage"] = "zh-CN",
            ["author"] = article.AuthorName is null ? publisher : new Dictionary<string, object?> { ["@type"] = "Person", ["name"] = article.AuthorName },
            ["wordCount"] = CountWords(article.BodyHtml),
            ["publisher"] = publisher,
        };
        if (cover is not null) articleLd["image"] = new[] { cover };
        if (article.Keywords is { Count: > 0 }) articleLd["keywords"] = article.Keywords;
        if (article.CategoryName is not null) articleLd["articleSection"] = article.CategoryName;
        var videos = VideoObjects(options, article).ToArray();
        if (videos.Length > 0) articleLd["video"] = videos;
        var head = new PageHead(title, description, canonical, "article", cover, [articleLd, Breadcrumb(options, crumbs)])
        {
            PublishedAt = article.PublishedAt,
            ModifiedAt = article.UpdatedAt,
            Keywords = article.Keywords,
            Section = article.CategoryName,
            ImageAlt = article.CoverAlt,
            MarkdownUrl = canonical + ".md",
        };
        return Layout(options, head, body.ToString(), "blog");
    }

    /// <summary>404 页（文章不存在、未发布或已下线）。</summary>
    /// <param name="options">站点配置。</param>
    public static string RenderNotFound(BlogSiteOptions options)
    {
        const string body = """
            <main id="main-content" class="blog-main"><div class="blog-wrap"><section class="blog-not-found">
            <h1 class="blog-title">文章不存在</h1><p class="blog-empty">这篇文章不存在或已下线。</p>
            <p><a class="blog-button" href="/blog">查看全部文章</a></p></section></div></main>
            """;
        return Layout(options, new PageHead($"文章不存在 - {options.SiteName}", "这篇文章不存在或已下线。", null, "website", null, [])
        { NoIndex = true }, body, "blog");
    }

    /// <summary>
    /// sitemap.xml：首页、/blog 与全部已发布文章（带 lastmod），以及公开榜单：/rankings、每张有已发布期的榜单的最新页与各平台页、
    /// 各已发布往期页（往期只列「全部」，不列平台子页）。没有榜单时输出与加入榜单之前逐字节相同。
    /// </summary>
    /// <param name="options">站点配置。</param>
    /// <param name="entries">已发布文章。</param>
    /// <param name="categories">可见且非空的分类与分类下最近更新的时间。</param>
    /// <param name="rankings">有已发布期的公开榜单；为空或读取失败时不输出榜单部分。</param>
    public static string RenderSitemap(BlogSiteOptions options, IReadOnlyList<BlogSitemapEntry> entries,
        IReadOnlyList<BlogVisibleCategory>? categories = null, IReadOnlyList<PublicRankingCatalogEntry>? rankings = null)
    {
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, OmitXmlDeclaration = false };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("urlset", "http://www.sitemaps.org/schemas/sitemap/0.9");
            var latest = entries.Count == 0 ? (DateTimeOffset?)null : entries.Max(entry => entry.UpdatedAt);
            WriteUrl(writer, options.BaseUrl + "/", null);
            WriteUrl(writer, options.BaseUrl + "/blog", latest);
            foreach (var category in categories ?? [])
                WriteUrl(writer, options.BaseUrl + CategoryPath(category.Slug), category.UpdatedAt);
            foreach (var entry in entries) WriteUrl(writer, $"{options.BaseUrl}/blog/{entry.Slug}", entry.UpdatedAt);
            WriteRankingUrls(writer, options, rankings);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>robots.txt：允许抓取，禁止 /api/、/admin、/check/，并指向 sitemap。</summary>
    /// <param name="options">站点配置。</param>
    public static string RenderRobots(BlogSiteOptions options) => $"""
        User-agent: *
        Allow: /
        Disallow: /api/
        Disallow: /admin
        Disallow: /check/

        Sitemap: {options.BaseUrl}/sitemap.xml

        """;

    // ---------- layout ----------

    private sealed record PageHead(string Title, string Description, string? Canonical, string OgType, string? OgImage,
        IReadOnlyList<object> JsonLd)
    {
        public bool NoIndex { get; init; }
        public IReadOnlyList<string>? Keywords { get; init; }
        public string? Section { get; init; }
        public string? ImageAlt { get; init; }
        public string? MarkdownUrl { get; init; }
        public DateTimeOffset? PublishedAt { get; init; }
        public DateTimeOffset? ModifiedAt { get; init; }
    }

    private static string Layout(BlogSiteOptions options, PageHead head, string main, string activeNav)
    {
        var html = new StringBuilder(4096);
        html.Append("<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n");
        html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        html.Append("<title>").Append(Text(head.Title)).Append("</title>\n");
        html.Append("<meta name=\"description\" content=\"").Append(Attr(head.Description)).Append("\">\n");
        if (head.NoIndex) html.Append("<meta name=\"robots\" content=\"noindex\">\n");
        if (head.Canonical is not null)
        {
            html.Append("<link rel=\"canonical\" href=\"").Append(Attr(head.Canonical)).Append("\">\n");
            html.Append("<link rel=\"alternate\" type=\"application/rss+xml\" href=\"").Append(Attr(options.BaseUrl)).Append("/blog/rss.xml\">\n");
            if (head.MarkdownUrl is not null)
                html.Append("<link rel=\"alternate\" type=\"text/markdown\" href=\"").Append(Attr(head.MarkdownUrl)).Append("\">\n");
            if (head.Keywords is { Count: > 0 })
            {
                html.Append("<meta name=\"keywords\" content=\"").Append(Attr(string.Join(", ", head.Keywords))).Append("\">\n");
                foreach (var word in head.Keywords) Meta(html, "article:tag", Attr(word));
            }
            if (head.Section is not null) Meta(html, "article:section", Attr(head.Section));
            if (head.OgImage is not null && head.ImageAlt is not null) Meta(html, "og:image:alt", Attr(head.ImageAlt));
            Meta(html, "og:type", head.OgType);
            Meta(html, "og:site_name", Attr(options.SiteName));
            Meta(html, "og:title", Attr(head.Title));
            Meta(html, "og:description", Attr(head.Description));
            Meta(html, "og:url", Attr(head.Canonical));
            Meta(html, "og:locale", "zh_CN");
            if (head.OgImage is not null) Meta(html, "og:image", Attr(head.OgImage));
            if (head.PublishedAt is { } published) Meta(html, "article:published_time", Iso(published));
            if (head.ModifiedAt is { } modified) Meta(html, "article:modified_time", Iso(modified));
        }
        html.Append("<link rel=\"icon\" type=\"image/svg+xml\" href=\"/favicon.svg\">\n");
        html.Append("<link rel=\"stylesheet\" href=\"").Append(Attr(options.StylesheetUrl)).Append("\">\n");
        foreach (var block in head.JsonLd)
            html.Append("<script type=\"application/ld+json\">").Append(JsonSerializer.Serialize(block, JsonOptions)).Append("</script>\n");
        html.Append("</head>\n<body class=\"blog-body\">\n");
        AppendSiteHeader(html, options, activeNav);
        html.Append(main).Append('\n');
        AppendSiteFooter(html, options);
        html.Append("</body>\n</html>\n");
        return html.ToString();
    }

    /// <summary>
    /// 站点导航（跳转链接与页头），博客与公开榜单页面共用。博客输出逐字节不变由
    /// <c>PublicRankingPagesBlogBaselineTests</c> 对照抽取前的基线保证；改动这里会同时改变两类页面。
    /// </summary>
    /// <param name="html">输出。</param>
    /// <param name="options">站点配置。</param>
    /// <param name="activeNav">当前所在的导航项；为 "blog" 时「文章」带 aria-current。</param>
    internal static void AppendSiteHeader(StringBuilder html, BlogSiteOptions options, string activeNav)
    {
        html.Append("<a class=\"blog-skip\" href=\"#main-content\">跳至主要内容</a>\n");
        html.Append("<header class=\"blog-header\"><nav class=\"blog-wrap blog-header-inner\" aria-label=\"站点导航\">");
        html.Append("<a class=\"blog-logo\" href=\"/\" aria-label=\"").Append(Attr(options.SiteName)).Append(" 首页\">");
        html.Append("<span class=\"blog-logo-mark\" aria-hidden=\"true\">J</span><span class=\"blog-logo-name\">").Append(Text(options.SiteName)).Append("</span></a>");
        html.Append("<div class=\"blog-nav\">");
        html.Append("<a class=\"blog-nav-link\" href=\"/blog\"").Append(activeNav == "blog" ? " aria-current=\"page\"" : string.Empty).Append(">文章</a>");
        html.Append("<a class=\"blog-nav-link\" href=\"/login\">登录</a>");
        html.Append("<a class=\"blog-button\" href=\"/free-check\">免费体检</a>");
        html.Append("</div></nav></header>\n");
    }

    /// <summary>站点页脚，博客与公开榜单页面共用（见 <see cref="AppendSiteHeader"/>）。</summary>
    /// <param name="html">输出。</param>
    /// <param name="options">站点配置。</param>
    internal static void AppendSiteFooter(StringBuilder html, BlogSiteOptions options)
    {
        html.Append("<footer class=\"blog-footer\"><div class=\"blog-wrap\"><div class=\"blog-footer-top\">");
        html.Append("<div class=\"blog-footer-brand\"><a class=\"blog-logo\" href=\"/\"><span class=\"blog-logo-mark\" aria-hidden=\"true\">J</span><span class=\"blog-logo-name\">")
            .Append(Text(options.SiteName)).Append("</span></a><p class=\"blog-footer-tagline\">AI 搜索品牌可见度监测</p></div>");
        html.Append("<nav class=\"blog-footer-nav\" aria-label=\"页脚导航\"><a href=\"/blog\">文章</a><a href=\"/#faq\">常见问题</a><a href=\"/free-check\">免费体检</a><a href=\"/login\">登录</a></nav>");
        html.Append("</div><div class=\"blog-footer-bottom\"><span>© ").Append(DateTime.UtcNow.Year).Append(' ').Append(Text(options.SiteName)).Append("</span></div></div></footer>\n");
    }

    // content 须已编码；与原先逐行拼接的输出逐字节相同。
    private static void Meta(StringBuilder html, string property, string content)
        => html.Append("<meta property=\"").Append(property).Append("\" content=\"").Append(content).Append("\">\n");

    private static void AppendCard(StringBuilder body, BlogPublishedArticle item, string headingTag)
    {
        var href = Attr($"/blog/{item.Slug}");
        body.Append("<li class=\"blog-card\">");
        if (item.CoverImageUrl is not null)
        {
            body.Append("<a class=\"blog-card-cover\" href=\"").Append(href).Append("\" tabindex=\"-1\" aria-hidden=\"true\"><img src=\"")
                .Append(Attr(item.CoverImageUrl)).Append("\" alt=\"\"");
            AppendSize(body, item.CoverWidth, item.CoverHeight);
            body.Append(" loading=\"lazy\" decoding=\"async\"></a>");
        }
        body.Append("<div class=\"blog-card-body\"><").Append(headingTag).Append(" class=\"blog-card-title\"><a href=\"").Append(href).Append("\">")
            .Append(Text(item.Title)).Append("</a></").Append(headingTag).Append('>');
        if (item.Summary.Length > 0) body.Append("<p class=\"blog-card-summary\">").Append(Text(item.Summary)).Append("</p>");
        body.Append("<p class=\"blog-meta\">");
        AppendTime(body, null, item.PublishedAt);
        body.Append("</p></div></li>");
    }

    private static void AppendTime(StringBuilder body, string? label, DateTimeOffset value)
    {
        if (label is not null) body.Append("<span>").Append(label).Append(' ');
        body.Append("<time datetime=\"").Append(Iso(value)).Append("\">").Append(Date(value)).Append("</time>");
        if (label is not null) body.Append("</span>");
    }

    private static void AppendSize(StringBuilder body, int? width, int? height)
    {
        if (width is { } w) body.Append(" width=\"").Append(w.ToString(CultureInfo.InvariantCulture)).Append('"');
        if (height is { } h) body.Append(" height=\"").Append(h.ToString(CultureInfo.InvariantCulture)).Append('"');
    }

    private static string CategoryPath(string slug) => "/blog/category/" + slug;

    private static List<(string Name, string Path)> BaseBreadcrumb() => [("首页", "/"), ("文章", "/blog")];

    private static void AppendBreadcrumb(StringBuilder html, List<(string Name, string Path)> crumbs)
    {
        html.Append("<nav class=\"blog-breadcrumb\" aria-label=\"面包屑\">");
        for (var i = 0; i < crumbs.Count; ++i)
        {
            if (i > 0) html.Append("<span aria-hidden=\"true\">/</span>");
            var (name, path) = crumbs[i];
            if (i == crumbs.Count - 1) html.Append("<span aria-current=\"page\">").Append(Text(name)).Append("</span>");
            else html.Append("<a href=\"").Append(Attr(path)).Append("\">").Append(Text(name)).Append("</a>");
        }
        html.Append("</nav>");
    }

    private static Dictionary<string, object?> Breadcrumb(BlogSiteOptions options, List<(string Name, string Path)> items) => new()
    {
        ["@context"] = "https://schema.org",
        ["@type"] = "BreadcrumbList",
        ["itemListElement"] = items.Select((item, index) => new Dictionary<string, object?>
        {
            ["@type"] = "ListItem",
            ["position"] = index + 1,
            ["name"] = item.Name,
            ["item"] = options.BaseUrl + item.Path,
        }).ToArray(),
    };

    // Count each Han character and each contiguous run of other letters/digits as one unit.
    private static int CountWords(string html)
    {
        var visible = WebUtility.HtmlDecode(HtmlTag().Replace(html, " "));
        int count = 0;
        bool inWord = false;
        foreach (var rune in visible.EnumerateRunes())
        {
            bool han = rune.Value is (>= 0x3400 and <= 0x9fff) or (>= 0x20000 and <= 0x323af);
            bool word = !han && Rune.IsLetterOrDigit(rune);
            if (han || (word && !inWord)) count++;
            inWord = word;
        }
        return count;
    }

    [GeneratedRegex("<[^>]*>", RegexOptions.NonBacktracking)]
    private static partial Regex HtmlTag();

    private static IEnumerable<Dictionary<string, object?>> VideoObjects(BlogSiteOptions site, BlogPublishedArticle article)
    {
        foreach (var link in BlogMarkdown.PublishedLinks(article.BodyMarkdown ?? "", article.BodyHtml))
        {
            if ((link.Poster ?? article.CoverImageUrl) is not { } poster) continue;
            var video = new Dictionary<string, object?>
            {
                ["@type"] = "VideoObject", ["name"] = string.IsNullOrEmpty(link.Title) ? article.Title : link.Title,
                ["thumbnailUrl"] = site.BaseUrl + poster, ["uploadDate"] = Iso(article.PublishedAt),
            };
            if (link.EmbedUrl is not null) video["embedUrl"] = link.EmbedUrl;
            else video["contentUrl"] = link.LocalId is null ? link.WatchUrl : site.BaseUrl + link.WatchUrl;
            if (link.LocalId is { } id && article.Videos?.GetValueOrDefault(id)?.DurationSeconds is { } seconds)
                video["duration"] = XmlConvert.ToString(TimeSpan.FromSeconds(seconds));
            yield return video;
        }
    }

    private static void WriteRankingUrls(XmlWriter writer, BlogSiteOptions options, IReadOnlyList<PublicRankingCatalogEntry>? rankings)
    {
        var published = rankings?.Where(ranking => ranking.Weeks.Count > 0).ToArray() ?? [];
        if (published.Length == 0) return;
        // 只有一张榜单时 /rankings 直接显示它，规范链接指向 /rankings/{slug}：不列这个非规范地址。
        if (published.Length > 1)
            WriteUrl(writer, options.BaseUrl + "/rankings", published.Max(ranking => ranking.Weeks[0].PublishedAt));
        foreach (var ranking in published)
        {
            var latest = ranking.Weeks[0];
            var path = $"{options.BaseUrl}/rankings/{ranking.Slug}";
            WriteUrl(writer, path, latest.PublishedAt);
            foreach (var platform in ranking.Platforms) WriteUrl(writer, $"{path}/{platform}", latest.PublishedAt);
            foreach (var week in ranking.Weeks.Skip(1))
                WriteUrl(writer, $"{path}/weeks/{PublicRankingRules.FormatWeek(week.WeekStart)}", week.PublishedAt);
        }
    }

    private static void WriteUrl(XmlWriter writer, string location, DateTimeOffset? lastModified)
    {
        writer.WriteStartElement("url");
        writer.WriteElementString("loc", location);
        if (lastModified is { } value) writer.WriteElementString("lastmod", value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        writer.WriteEndElement();
    }

    /// <summary>北京时间的日期（页面展示）。</summary>
    private static string Date(DateTimeOffset value)
        => TimeZoneInfo.ConvertTime(value, China).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>带北京时间偏移的 ISO 8601（JSON-LD 与 time[datetime]）。</summary>
    private static string Iso(DateTimeOffset value)
        => TimeZoneInfo.ConvertTime(value, China).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string Text(string value) => WebUtility.HtmlEncode(value);
    private static string Attr(string value) => WebUtility.HtmlEncode(value);

    private static TimeZoneInfo ResolveChina()
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
    }
}
