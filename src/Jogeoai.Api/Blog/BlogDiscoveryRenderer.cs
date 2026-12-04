using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Api.Blog;

/// <summary>输出供订阅读者和抓取工具直接读取的已发布文章。</summary>
internal static class BlogDiscoveryRenderer
{
    public static string Rss(BlogSiteOptions site, IReadOnlyList<BlogPublishedArticle> articles)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var channel = new XElement("channel",
            new XElement("title", XmlText(site.SiteName)),
            new XElement("link", site.BaseUrl + "/blog"),
            new XElement("description", XmlText(site.SiteDescription ?? site.SiteName)),
            new XElement("language", "zh-CN"),
            new XElement(atom + "link", new XAttribute("href", site.BaseUrl + "/blog/rss.xml"),
                new XAttribute("rel", "self"), new XAttribute("type", "application/rss+xml")));
        foreach (var article in articles)
        {
            var canonical = $"{site.BaseUrl}/blog/{article.Slug}";
            var item = new XElement("item",
                new XElement("title", XmlText(article.Title)), new XElement("link", canonical),
                new XElement("guid", canonical), new XElement("description", XmlText(article.Summary)),
                new XElement("pubDate", article.PublishedAt.ToString("r", CultureInfo.InvariantCulture)));
            if (article.CategoryName is not null) item.Add(new XElement("category", XmlText(article.CategoryName)));
            if (article.CoverImageUrl is not null && article.CoverContentType is not null && article.CoverByteSize is { } size)
                item.Add(new XElement("enclosure", new XAttribute("url", site.BaseUrl + article.CoverImageUrl),
                    new XAttribute("length", size), new XAttribute("type", article.CoverContentType)));
            channel.Add(item);
        }
        return new XElement("rss", new XAttribute("version", "2.0"), new XAttribute(XNamespace.Xmlns + "atom", atom), channel).ToString();
    }

    public static string Llms(BlogSiteOptions site, IReadOnlyList<BlogVisibleCategory> categories, IReadOnlyList<BlogPublishedArticle> articles)
    {
        var result = new StringBuilder("# ").AppendLine(MarkdownText(site.SiteName));
        if (!string.IsNullOrWhiteSpace(site.SiteDescription)) result.AppendLine().Append("> ").AppendLine(MarkdownText(site.SiteDescription));
        var groups = articles.ToLookup(article => article.CategorySlug);
        foreach (var category in categories)
        {
            // 文章总数有上限，可见分类的文章可能全在上限之外；没有条目的分类不输出空小节。
            if (!groups[category.Slug].Any()) continue;
            result.AppendLine().Append("## ").AppendLine(MarkdownText(category.Name));
            result.AppendLine().Append("[分类页](").Append(site.BaseUrl).Append("/blog/category/").Append(category.Slug).AppendLine(")");
            AppendArticles(result, site, groups[category.Slug]);
        }
        if (groups.Contains(null))
        {
            result.AppendLine().AppendLine("## 其他文章");
            AppendArticles(result, site, groups[null]);
        }
        return result.ToString();
    }

    private static void AppendArticles(StringBuilder result, BlogSiteOptions site, IEnumerable<BlogPublishedArticle> articles)
    {
        result.AppendLine();
        foreach (var article in articles)
            result.Append("- [").Append(MarkdownText(article.Title)).Append("](").Append(site.BaseUrl)
                .Append("/blog/").Append(article.Slug).Append(".md)")
                .AppendLine(string.IsNullOrWhiteSpace(article.Summary) ? "" : ": " + MarkdownText(article.Summary));
    }

    public static string Markdown(BlogSiteOptions site, BlogPublishedArticle article)
    {
        var body = new StringBuilder("# ").AppendLine(MarkdownText(article.Title)).AppendLine();
        if (!string.IsNullOrWhiteSpace(article.Summary)) body.AppendLine(MarkdownLine(article.Summary)).AppendLine();
        body.Append("- Canonical: ").Append(site.BaseUrl).Append("/blog/").AppendLine(article.Slug)
            .Append("- 发布时间：").AppendLine(article.PublishedAt.ToString("O", CultureInfo.InvariantCulture))
            .Append("- 更新时间：").AppendLine(article.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        if (article.CategoryName is not null) body.Append("- 分类：").AppendLine(MarkdownText(article.CategoryName));
        if (article.Keywords is { Count: > 0 }) body.Append("- 关键词：").AppendLine(MarkdownText(string.Join("、", article.Keywords)));
        return body.AppendLine().Append(BlogMarkdown.ExportMarkdown(article.BodyMarkdown ?? "", article.BodyHtml)).ToString();
    }

    // 单独成行的文本还要转义行首的块语法：列表（- + 1. 1)）、表格 |、Setext 标题与分隔线 = -。
    private static string MarkdownLine(string value)
    {
        var text = MarkdownText(value).TrimStart();
        if (text.Length == 0) return text;
        if (text[0] is '-' or '+' or '=' or '|') return "\\" + text;
        var digits = 0;
        while (digits < text.Length && digits < 9 && char.IsAsciiDigit(text[digits])) digits++;
        return digits > 0 && digits < text.Length && text[digits] is '.' or ')'
            ? text[..digits] + "\\" + text[digits..]
            : text;
    }

    private static string MarkdownText(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsControl(c) || c is '\u2028' or '\u2029') { escaped.Append(' '); continue; }
            if (c is '\\' or '[' or ']' or '*' or '_' or '`' or '#' or '<' or '>' or '&' or '~') escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static string XmlText(string value)
    {
        // XML 1.0 forbids most C0 controls, even as escaped character references.
        var clean = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            if (rune.Value is 9 or 10 or 13 or (>= 32 and <= 0xd7ff) or (>= 0xe000 and <= 0xfffd) or >= 0x10000)
                clean.Append(rune);
        return clean.ToString();
    }
}
