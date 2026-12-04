namespace Jogeoai.Application;

/// <summary>
/// 官网文章对外输出（/blog、/blog/category/{slug}、/blog/{slug}、/blog/{slug}.md、/blog/rss.xml、/sitemap.xml、/robots.txt、/llms.txt）的站点配置，配置节 <c>Blog</c>。
/// </summary>
public sealed class BlogSiteOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "Blog";

    /// <summary>站点绝对地址（canonical、og:url、JSON-LD、sitemap），不带结尾斜杠；与前端 VITE_SITE_URL 取同一个值。默认 https://jogeoai.com。</summary>
    public string SiteUrl { get; set; } = "https://jogeoai.com";

    /// <summary>
    /// 文章页样式表地址：前端打包出的固定文件名 /blog.css（nginx 直接从 dist 返回）。开发环境可指向 Vite 源文件 /src/blog/blog.css。
    /// 可带版本参数以便发布后刷新浏览器缓存。
    /// </summary>
    public string StylesheetUrl { get; set; } = "/blog.css";

    /// <summary>站点名称，用于标题后缀、og:site_name 与 JSON-LD 发布者。</summary>
    public string SiteName { get; set; } = "Jogeo AI";

    /// <summary>站点简介，最多 300 字，用于 RSS 与 llms.txt。</summary>
    public string? SiteDescription { get; set; }

    /// <summary>规范化后的站点地址（去掉结尾斜杠）。</summary>
    public string BaseUrl => (SiteUrl ?? string.Empty).Trim().TrimEnd('/');

    /// <summary>配置是否有效：站点地址必须是带主机名的绝对 http(s) 地址，且不带查询或片段；样式表地址与站点名称不能为空；站点简介最多 300 字。</summary>
    public bool IsValid()
        => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && SiteDescription is not { Length: > 300 }
            && !string.IsNullOrWhiteSpace(StylesheetUrl) && !string.IsNullOrWhiteSpace(SiteName);
}
