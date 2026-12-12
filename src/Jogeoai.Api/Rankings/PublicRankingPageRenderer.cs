namespace Jogeoai.Api.Rankings;

/// <summary>
/// 公开榜单页面（/rankings 下）的服务端 HTML（design.md 6.3，源 PRD 第 8.2 节与第 10 节）。不依赖 JavaScript：
/// 期数切换与平台筛选都是普通链接。只输出结构与类名，不写内联样式；同时引用博客样式表（导航、页脚等 blog-* 类）
/// 与 <c>PublicRanking:StylesheetUrl</c>（ranking-* 类）。导航与页脚与博客共用 <see cref="BlogPageRenderer"/> 的方法。
/// 所有动态文本经 HTML 编码；比率与平均值由分子分母现算。措辞保持中性，不出现评价性词汇。
/// </summary>
public static class PublicRankingPageRenderer
{
    /// <summary>样本不足的平台页上代替排名表的提示。</summary>
    public const string PlatformInsufficientText = "本期该平台样本不足";

    /// <summary>「全部」范围样本不足时代替排名表的提示（这样的期不能发布，只作兜底）。</summary>
    public const string AllInsufficientText = "本期样本不足";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 中文保持可读；&lt;、&gt;、&amp; 与引号仍被转义，JSON 关不掉 <script> 元素。
        Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    /// <summary>榜单路径的前缀。</summary>
    public const string RootPath = "/rankings";

    /// <summary>一期榜单的页面：「全部」或单个平台。</summary>
    /// <param name="site">站点配置（站点地址、名称、博客样式表）。</param>
    /// <param name="options">公开榜单配置（样式表、申诉邮箱、时区）。</param>
    /// <param name="ranking">目录里的这张榜单（含已发布各期的周，用于期数切换）。</param>
    /// <param name="edition">要显示的一期。</param>
    /// <param name="platform">平台筛选；为空表示「全部」。</param>
    /// <param name="latest">这一期是否是最新一期：最新一期的链接与规范链接都用不带期号的地址。</param>
    public static string RenderEdition(BlogSiteOptions site, PublicRankingOptions options, PublicRankingCatalogEntry ranking,
        PublicRankingPublishedEdition edition, PublicRankingPlatform? platform, bool latest)
    {
        var result = edition.Result;
        var week = PublicRankingRules.FormatWeek(edition.WeekStart);
        var basePath = latest ? RankingPath(ranking.Slug) : WeekPath(ranking.Slug, edition.WeekStart);
        var path = platform is null ? basePath : $"{basePath}/{platform.Slug}";
        var canonical = site.BaseUrl + path;
        var scope = result.Scopes.First(s => s.Platform == platform?.Slug);
        var all = result.Scopes.First(s => s.Platform is null);
        var platformScopes = result.Scopes.Where(s => s.Platform is not null).ToArray();
        var names = result.Brands.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First().DisplayName);
        var rows = scope.Rows.Where(r => names.ContainsKey(r.BrandId)).ToArray();
        var showTable = !scope.Insufficient && rows.Length > 0;

        var heading = platform is null ? ranking.Name : $"{ranking.Name} · {platform.DisplayName}";
        var title = (latest ? heading : $"{heading}（{week} 当周）") + $" - {site.SiteName}";
        var scopeLabel = platform is null ? $" {platformScopes.Length} 个 AI 平台的" : $"{platform.DisplayName}的";
        var description = $"{ranking.Industry}行业 {names.Count} 个品牌在{scopeLabel}回答中的提及率、提及次数与平均提及排名，"
            + $"{week} 当周，基于 {scope.EligibleAnswers} 条合格回答。";

        var body = new StringBuilder("<main id=\"main-content\" class=\"blog-main ranking-main\"><div class=\"blog-wrap\">");
        body.Append("<nav class=\"blog-breadcrumb\" aria-label=\"面包屑\"><a href=\"/\">首页</a><span aria-hidden=\"true\">/</span>")
            .Append("<span aria-current=\"page\">").Append(Text(ranking.Name)).Append("</span></nav>");

        // 2. 标题与一句话说明
        body.Append("<header class=\"ranking-header\"><p class=\"ranking-eyebrow\">").Append(Text(ranking.Industry)).Append(" · ")
            .Append(week).Append(" 当周</p><h1 class=\"blog-title\">").Append(Text(heading)).Append("</h1>");
        body.Append("<p class=\"ranking-lead\">这是各品牌在 AI 平台回答中被提及的情况，不是对产品质量的评价。</p>");
        if (!string.IsNullOrWhiteSpace(ranking.Summary)) body.Append("<p class=\"ranking-summary\">").Append(Text(ranking.Summary)).Append("</p>");
        body.Append("</header>");

        // 3. 本期信息
        body.Append("<section class=\"ranking-period\" aria-labelledby=\"ranking-period-title\"><h2 id=\"ranking-period-title\" class=\"blog-section-title\">本期信息</h2><dl class=\"ranking-facts\">");
        Fact(body, "统计周", WeekRange(edition.WeekStart));
        Fact(body, "采集时间", CollectedRange(options, result));
        Fact(body, "发布时间", Time(options, edition.PublishedAt));
        Fact(body, "合格回答数", Count(all.EligibleAnswers));
        Fact(body, "问题数", Count(result.QuestionCount));
        Fact(body, "平台数", Count(platformScopes.Length));
        body.Append("</dl></section>");

        // 4. 期数切换与平台筛选
        AppendWeekLinks(body, ranking, edition.WeekStart, platform);
        AppendPlatformLinks(body, basePath, platformScopes, platform);

        // 5. 排名表（或样本不足提示）
        body.Append("<section class=\"ranking-table-section\" aria-labelledby=\"ranking-table-title\"><h2 id=\"ranking-table-title\" class=\"blog-section-title\">")
            .Append(Text(platform is null ? "全部平台" : platform.DisplayName)).Append("</h2>");
        body.Append("<p class=\"ranking-scope-note\">本范围合格回答 ").Append(Count(scope.EligibleAnswers)).Append(" 条。</p>");
        if (showTable) AppendTable(body, rows, names, platform);
        else
            body.Append("<p class=\"ranking-insufficient\">").Append(platform is null ? AllInsufficientText : PlatformInsufficientText)
                .Append("。</p>");
        body.Append("</section>");

        // 6. 「提升 AI 曝光」入口
        body.Append("<aside class=\"blog-cta ranking-cta\" aria-labelledby=\"ranking-cta-title\"><h2 id=\"ranking-cta-title\" class=\"blog-cta-title\">了解你的品牌在 AI 回答中被提及的情况</h2>");
        body.Append("<a class=\"blog-button\" href=\"/free-check\">提升 AI 曝光</a></aside>");

        // 7. 方法说明；8. 申诉与更正
        AppendMethod(body, options, ranking, edition, all, platformScopes);
        AppendAppeal(body, options);
        body.Append("</div></main>");

        var jsonLd = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org",
                ["@type"] = "Dataset",
                ["name"] = latest ? heading : $"{heading}（{week} 当周）",
                ["description"] = description,
                ["url"] = canonical,
                ["inLanguage"] = "zh-CN",
                ["temporalCoverage"] = $"{week}/{PublicRankingRules.FormatWeek(edition.WeekStart.AddDays(6))}",
                ["datePublished"] = Iso(options, edition.PublishedAt),
                ["isAccessibleForFree"] = true,
                ["variableMeasured"] = new[] { "提及率", "提及次数", "平均提及排名" },
                ["creator"] = new Dictionary<string, object?> { ["@type"] = "Organization", ["name"] = site.SiteName, ["url"] = site.BaseUrl + "/" },
            },
        };
        if (showTable)
            jsonLd.Add(new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org",
                ["@type"] = "ItemList",
                ["name"] = latest ? heading : $"{heading}（{week} 当周）",
                ["url"] = canonical,
                ["numberOfItems"] = rows.Length,
                ["itemListElement"] = rows.Select((row, index) => new Dictionary<string, object?>
                {
                    ["@type"] = "ListItem", ["position"] = index + 1, ["name"] = names[row.BrandId],
                }).ToArray(),
            });
        return Page(site, options, title, description, canonical, jsonLd, body.ToString(), noIndex: false);
    }

    /// <summary>多张榜单时的 /rankings 目录页：各榜单的名称、行业与最新一期的链接。</summary>
    /// <param name="site">站点配置。</param>
    /// <param name="options">公开榜单配置。</param>
    /// <param name="rankings">有已发布期的榜单。</param>
    public static string RenderDirectory(BlogSiteOptions site, PublicRankingOptions options, IReadOnlyList<PublicRankingCatalogEntry> rankings)
    {
        const string heading = "AI 品牌提及榜";
        var canonical = site.BaseUrl + RootPath;
        var description = "各行业品牌在 AI 平台回答中被提及的情况，每周一期。";
        var body = new StringBuilder("<main id=\"main-content\" class=\"blog-main ranking-main\"><div class=\"blog-wrap\">");
        body.Append("<header class=\"ranking-header\"><h1 class=\"blog-title\">").Append(heading).Append("</h1>");
        body.Append("<p class=\"ranking-lead\">这是各品牌在 AI 平台回答中被提及的情况，不是对产品质量的评价。</p></header>");
        body.Append("<ul class=\"ranking-directory\">");
        foreach (var ranking in rankings)
        {
            body.Append("<li class=\"ranking-directory-item\"><h2 class=\"blog-card-title\"><a href=\"").Append(Attr(RankingPath(ranking.Slug))).Append("\">")
                .Append(Text(ranking.Name)).Append("</a></h2><p class=\"blog-meta\">").Append(Text(ranking.Industry)).Append(" · 最新一期：")
                .Append(PublicRankingRules.FormatWeek(ranking.Weeks[0].WeekStart)).Append(" 当周</p></li>");
        }
        body.Append("</ul>");
        body.Append("<aside class=\"blog-cta ranking-cta\" aria-labelledby=\"ranking-cta-title\"><h2 id=\"ranking-cta-title\" class=\"blog-cta-title\">了解你的品牌在 AI 回答中被提及的情况</h2>");
        body.Append("<a class=\"blog-button\" href=\"/free-check\">提升 AI 曝光</a></aside>");
        AppendAppeal(body, options);
        body.Append("</div></main>");
        var jsonLd = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org", ["@type"] = "CollectionPage", ["name"] = heading, ["description"] = description, ["url"] = canonical,
            },
        };
        return Page(site, options, $"{heading} - {site.SiteName}", description, canonical, jsonLd, body.ToString(), noIndex: false);
    }

    /// <summary>404 页：榜单、平台、期号不存在，或这一期未发布、已下线。不回显请求的地址。</summary>
    /// <param name="site">站点配置。</param>
    /// <param name="options">公开榜单配置。</param>
    public static string RenderNotFound(BlogSiteOptions site, PublicRankingOptions options)
    {
        const string body = """
            <main id="main-content" class="blog-main ranking-main"><div class="blog-wrap"><section class="blog-not-found">
            <h1 class="blog-title">榜单不存在</h1><p class="blog-empty">这个榜单页面不存在或已下线。</p>
            <p><a class="blog-button" href="/">返回首页</a></p></section></div></main>
            """;
        return Page(site, options, $"榜单不存在 - {site.SiteName}", "这个榜单页面不存在或已下线。", null, [], body, noIndex: true);
    }

    /// <summary>榜单最新一期的地址：<c>/rankings/{slug}</c>。</summary>
    /// <param name="slug">榜单地址段。</param>
    public static string RankingPath(string slug) => $"{RootPath}/{slug}";

    /// <summary>某一期的地址：<c>/rankings/{slug}/weeks/{yyyy-MM-dd}</c>。</summary>
    /// <param name="slug">榜单地址段。</param>
    /// <param name="weekStart">统计周的周一。</param>
    public static string WeekPath(string slug, DateOnly weekStart) => $"{RootPath}/{slug}/weeks/{PublicRankingRules.FormatWeek(weekStart)}";

    // ---------- 各段 ----------

    private static void AppendWeekLinks(StringBuilder body, PublicRankingCatalogEntry ranking, DateOnly current, PublicRankingPlatform? platform)
    {
        body.Append("<nav class=\"ranking-filter ranking-weeks\" aria-label=\"期数\"><span class=\"ranking-filter-label\">期数</span><ul>");
        for (var i = 0; i < ranking.Weeks.Count; i++)
        {
            var week = ranking.Weeks[i].WeekStart;
            var href = (i == 0 ? RankingPath(ranking.Slug) : WeekPath(ranking.Slug, week)) + (platform is null ? "" : "/" + platform.Slug);
            body.Append("<li><a href=\"").Append(Attr(href)).Append('"').Append(week == current ? " aria-current=\"page\"" : "").Append('>')
                .Append(PublicRankingRules.FormatWeek(week)).Append(" 当周").Append(i == 0 ? "（最新）" : "").Append("</a></li>");
        }
        body.Append("</ul></nav>");
    }

    private static void AppendPlatformLinks(StringBuilder body, string basePath, IReadOnlyList<PublicRankingScope> platformScopes,
        PublicRankingPlatform? current)
    {
        body.Append("<nav class=\"ranking-filter ranking-platforms\" aria-label=\"AI 平台\"><span class=\"ranking-filter-label\">AI 平台</span><ul>");
        body.Append("<li><a href=\"").Append(Attr(basePath)).Append('"').Append(current is null ? " aria-current=\"page\"" : "").Append(">全部</a></li>");
        foreach (var item in PublicRankingDefinition.Platforms)
        {
            if (!platformScopes.Any(s => s.Platform == item.Slug)) continue;
            body.Append("<li><a href=\"").Append(Attr($"{basePath}/{item.Slug}")).Append('"')
                .Append(current?.Slug == item.Slug ? " aria-current=\"page\"" : "").Append('>').Append(Text(item.DisplayName)).Append("</a></li>");
        }
        body.Append("</ul></nav>");
    }

    private static void AppendTable(StringBuilder body, IReadOnlyList<PublicRankingRow> rows, IReadOnlyDictionary<Guid, string> names,
        PublicRankingPlatform? platform)
    {
        body.Append("<div class=\"ranking-table-wrap\"><table class=\"ranking-table\"><caption>")
            .Append(Text(platform is null ? "全部平台" : platform.DisplayName)).Append("各品牌的提及情况</caption><thead><tr>");
        Header(body, "排名", "按提及率从高到低");
        Header(body, "品牌", null);
        Header(body, "提及率", "提及该品牌的回答占合格回答的比例");
        Header(body, "提及次数", "提及该品牌的合格回答数");
        Header(body, "平均提及排名", "回答中该品牌在名单内品牌里的平均出现顺序，越小越靠前");
        body.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            body.Append("<tr><td class=\"ranking-rank\">").Append(row.Rank.ToString(CultureInfo.InvariantCulture)).Append("</td>");
            body.Append("<th scope=\"row\" class=\"ranking-brand\">").Append(Text(names[row.BrandId])).Append("</th>");
            body.Append("<td>").Append(Percent(row.MentionRate)).Append("</td>");
            body.Append("<td>").Append(Count(row.Mentions)).Append("</td>");
            body.Append("<td>").Append(AverageRank(row)).Append("</td></tr>");
        }
        body.Append("</tbody></table></div>");
    }

    private static void Header(StringBuilder body, string name, string? note)
    {
        body.Append("<th scope=\"col\">").Append(name);
        if (note is not null) body.Append("<span class=\"ranking-th-note\">").Append(note).Append("</span>");
        body.Append("</th>");
    }

    private static void AppendMethod(StringBuilder body, PublicRankingOptions options, PublicRankingCatalogEntry ranking,
        PublicRankingPublishedEdition edition, PublicRankingScope all, IReadOnlyList<PublicRankingScope> platformScopes)
    {
        var result = edition.Result;
        body.Append("<section class=\"ranking-method\" aria-labelledby=\"ranking-method-title\"><h2 id=\"ranking-method-title\" class=\"blog-section-title\">方法说明</h2>");

        body.Append("<h3>数据来源</h3><p>数据是各 AI 平台联网 API 对一组固定问题的回答，与用户在各平台 App 里看到的回答可能不同。</p>");
        body.Append("<p>榜单反映的是品牌在 AI 回答中被提及的情况，不代表产品质量、销量或口碑评价。</p>");

        body.Append("<h3>问题集</h3><p>本期共 ").Append(Count(result.QuestionCount)).Append(" 个问题");
        if (result.Categories.Count > 0)
        {
            body.Append("，分为 ").Append(Count(result.Categories.Count)).Append(" 类：");
            for (var i = 0; i < result.Categories.Count; i++)
            {
                if (i > 0) body.Append('、');
                body.Append(Text(result.Categories[i].Name)).Append(' ').Append(Count(result.Categories[i].QuestionCount)).Append(" 个");
            }
        }
        body.Append("。完整问题集不公开");
        if (result.Examples.Count > 0)
        {
            body.Append("，以下是示例问题。</p><ul class=\"ranking-examples\">");
            foreach (var example in result.Examples) body.Append("<li>").Append(Text(example)).Append("</li>");
            body.Append("</ul>");
        }
        else body.Append("，本期没有公开的示例问题。</p>");

        body.Append("<h3>平台与样本</h3><p>本期统计 ").Append(Count(platformScopes.Count)).Append(" 个平台，合格回答共 ")
            .Append(Count(all.EligibleAnswers)).Append(" 条：</p><ul class=\"ranking-platform-samples\">");
        foreach (var scope in platformScopes)
        {
            var name = PublicRankingDefinition.TryGetBySlug(scope.Platform)?.DisplayName ?? scope.Platform!;
            body.Append("<li>").Append(Text(name)).Append(' ').Append(Count(scope.EligibleAnswers)).Append(" 条")
                .Append(scope.Insufficient ? "（样本不足，不显示该平台的排名）" : "").Append("</li>");
        }
        body.Append("</ul>");

        body.Append("<h3>时间</h3><p>统计周：").Append(WeekRange(edition.WeekStart)).Append("；采集时间：").Append(CollectedRange(options, result))
            .Append("；发布时间：").Append(Time(options, edition.PublishedAt)).Append("。</p>");

        body.Append("<h3>指标定义</h3><dl class=\"ranking-definitions\">");
        Definition(body, "合格回答", "采集成功且有回答正文的回答。平台繁忙提示、空回答和采集失败的不计入。");
        Definition(body, "提及", "回答正文里出现品牌名称或它的常见别称，且这处文字不属于与品牌名重合的其他词（例如游戏名、食品名）。只看回答正文，不看引用的网址和来源标题。");
        Definition(body, "提及次数", "提到该品牌的合格回答数。一条回答里提到多次只算 1 次。");
        Definition(body, "提及率", "提及次数除以合格回答数，显示为百分比，保留 1 位小数。");
        Definition(body, "平均提及排名", "在每条提到该品牌的回答里，看它是第几个出现的名单内品牌（只提到这一个名单内品牌时记第 1 名），再对这些回答取平均，保留 1 位小数。提及次数为 0 时显示「—」。");
        Definition(body, "排名", "按提及率从高到低排列；提及率相同时按平均提及排名从小到大；仍然相同时名次并列，下一名顺延。");
        Definition(body, "全部平台", "把各平台的合格回答合在一起计算，不是各平台结果的平均。单个平台的合格回答数低于门槛时标记为样本不足，不显示该平台的排名，但它的回答仍计入全部平台。");
        body.Append("</dl>");

        body.Append("<h3>收录标准</h3><p>榜单只统计名单内的").Append(Text(ranking.Industry))
            .Append("品牌。名单由本站整理，每期计算前确定；回答里提到名单外的品牌，不影响名单内品牌的数字。未上榜不代表未被 AI 提及。</p>")
            .Append("<p>独立运营的子品牌单独上榜，与母品牌分别统计；一条回答同时提到两者时各计一次。</p>");
        body.Append("<p>排序规则对名单内的所有品牌相同，不接受付费调整排名。</p>");
        body.Append("<h3>样本说明</h3><p>样本量有限，名次相近的品牌之间的差异可能来自随机波动。</p>");
        body.Append("</section>");
    }

    private static void AppendAppeal(StringBuilder body, PublicRankingOptions options)
    {
        body.Append("<section class=\"ranking-appeal\" aria-labelledby=\"ranking-appeal-title\"><h2 id=\"ranking-appeal-title\" class=\"blog-section-title\">申诉与更正</h2>");
        body.Append("<p>如需申请更正品牌的别称、申请将品牌移出榜单，或对数据有异议，");
        if (options.HasContactEmail)
        {
            var email = options.ContactEmail!.Trim();
            body.Append("请发送邮件至 <a href=\"mailto:").Append(Attr(email)).Append("\">").Append(Text(email)).Append("</a>，并注明榜单名称与统计周。</p>");
        }
        else body.Append("请通过官网公布的联系方式与我们联系。</p>");
        body.Append("</section>");
    }

    // ---------- 页面框架 ----------

    private static string Page(BlogSiteOptions site, PublicRankingOptions options, string title, string description, string? canonical,
        IReadOnlyList<object> jsonLd, string main, bool noIndex)
    {
        var html = new StringBuilder(8192);
        html.Append("<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n");
        html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        html.Append("<title>").Append(Text(title)).Append("</title>\n");
        html.Append("<meta name=\"description\" content=\"").Append(Attr(description)).Append("\">\n");
        if (noIndex) html.Append("<meta name=\"robots\" content=\"noindex\">\n");
        if (canonical is not null)
        {
            html.Append("<link rel=\"canonical\" href=\"").Append(Attr(canonical)).Append("\">\n");
            Meta(html, "og:type", "website");
            Meta(html, "og:site_name", site.SiteName);
            Meta(html, "og:title", title);
            Meta(html, "og:description", description);
            Meta(html, "og:url", canonical);
            Meta(html, "og:locale", "zh_CN");
        }
        html.Append("<link rel=\"icon\" type=\"image/svg+xml\" href=\"/favicon.svg\">\n");
        html.Append("<link rel=\"stylesheet\" href=\"").Append(Attr(site.StylesheetUrl)).Append("\">\n");
        html.Append("<link rel=\"stylesheet\" href=\"").Append(Attr(options.StylesheetUrl)).Append("\">\n");
        foreach (var block in jsonLd)
            html.Append("<script type=\"application/ld+json\">").Append(JsonLd(block)).Append("</script>\n");
        html.Append("</head>\n<body class=\"blog-body ranking-body\">\n");
        BlogPageRenderer.AppendSiteHeader(html, site, "rankings");
        html.Append(main).Append('\n');
        BlogPageRenderer.AppendSiteFooter(html, site);
        html.Append("</body>\n</html>\n");
        return html.ToString();
    }

    /// <summary>JSON-LD：编码器已把 &lt; 转成 Unicode 转义；再把 <c>&lt;/</c> 换成 <c>&lt;\/</c> 兜底，内容不能提前关闭 script 元素。</summary>
    internal static string JsonLd(object block) => JsonSerializer.Serialize(block, JsonOptions).Replace("</", "<\\/", StringComparison.Ordinal);

    private static void Meta(StringBuilder html, string property, string content)
        => html.Append("<meta property=\"").Append(property).Append("\" content=\"").Append(Attr(content)).Append("\">\n");

    private static void Fact(StringBuilder body, string name, string value)
        => body.Append("<div><dt>").Append(name).Append("</dt><dd>").Append(value).Append("</dd></div>");

    private static void Definition(StringBuilder body, string name, string value)
        => body.Append("<dt>").Append(name).Append("</dt><dd>").Append(value).Append("</dd>");

    // ---------- 格式 ----------

    /// <summary>提及率：分子 ÷ 分母，百分比保留 1 位小数（四舍五入）；分母为 0 时为「—」。</summary>
    /// <param name="ratio">比率。</param>
    public static string Percent(PublicRankingRatio ratio)
        => ratio.Denominator == 0 ? "—"
            : Math.Round((decimal)ratio.Numerator * 100m / ratio.Denominator, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    /// <summary>平均提及排名：名次之和 ÷ 提及次数，保留 1 位小数（四舍五入）；提及次数为 0 时为「—」。</summary>
    /// <param name="row">排名行。</param>
    public static string AverageRank(PublicRankingRow row)
        => row.Mentions == 0 || row.AverageRank.Count == 0 ? "—"
            : Math.Round((decimal)row.AverageRank.Sum / row.AverageRank.Count, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);

    private static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string WeekRange(DateOnly weekStart)
        => $"{PublicRankingRules.FormatWeek(weekStart)} 至 {PublicRankingRules.FormatWeek(weekStart.AddDays(6))}";

    private static string CollectedRange(PublicRankingOptions options, PublicRankingResult result)
        => result.CollectedFrom is { } from && result.CollectedTo is { } to ? $"{Time(options, from)} 至 {Time(options, to)}" : "—";

    private static string Time(PublicRankingOptions options, DateTimeOffset value)
    {
        var zone = Zone(options);
        var local = TimeZoneInfo.ConvertTime(value, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return zone.Id is "Asia/Shanghai" or "China Standard Time" ? $"{local}（北京时间）" : $"{local}（{Text(zone.Id)}）";
    }

    private static string Iso(PublicRankingOptions options, DateTimeOffset value)
        => TimeZoneInfo.ConvertTime(value, Zone(options)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static TimeZoneInfo Zone(PublicRankingOptions options)
        => TimeZoneInfo.TryFindSystemTimeZoneById(options.TimeZone ?? "", out var zone) ? zone : TimeZoneInfo.Utc;

    private static string Text(string value) => WebUtility.HtmlEncode(value);

    private static string Attr(string value) => WebUtility.HtmlEncode(value);
}
