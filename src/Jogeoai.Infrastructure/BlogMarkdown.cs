using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Markdig.Extensions.CustomContainers;
using Markdig.Extensions.EmphasisExtras;
using Markdig;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Jogeoai.Infrastructure;

/// <summary>官网文章的 Markdown 白名单解析、媒体引用校验与服务端渲染。</summary>
public static partial class BlogMarkdown
{
    /// <summary>正文管线。自定义块参与 Markdown 的块解析，不解释代码示例里的指令。</summary>
    public static MarkdownPipeline Pipeline { get; } = CreatePipeline();

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).DisableHtml();
        builder.BlockParsers.Insert(0, new BlogCalloutParser());
        builder.BlockParsers.Insert(0, new BlogVideoBlockParser());
        return builder.Build();
    }

    /// <summary>保存前校验正文，返回需要从数据库加载的图片（含视频封面帧）与视频标识。</summary>
    /// <param name="markdown">正文原文。</param>
    public static (IReadOnlyList<Guid> ImageIds, IReadOnlyList<Guid> VideoIds) Inspect(string markdown)
    {
        var document = Parse(markdown);
        var images = new HashSet<Guid>();
        var videos = new HashSet<Guid>();
        foreach (var container in document.Descendants<CustomContainer>()) ValidateCallout(container);
        foreach (var block in document.Descendants<BlogVideoBlock>())
        {
            for (var parent = block.Parent; parent is not null; parent = parent.Parent)
                if (parent is CustomContainer) throw block.Invalid("提示框内不能嵌套视频块。");
            var link = block.ReadLink();
            if (link.LocalId is { } id) videos.Add(id);
            if (BlogArticleRules.ImageIdFromUrl(link.Poster) is { } posterId) images.Add(posterId);
        }
        foreach (var inline in document.Descendants<Inline>())
        {
            switch (inline)
            {
                case LiteralInline literal when RawIframe().IsMatch(literal.Content.ToString()):
                    throw new CollectorStoreException(BlogArticleRules.ContentUnsafeCode, "请使用视频块嵌入播放器。", 400);
                case LinkInline { IsImage: true } image:
                    var imageId = BlogArticleRules.ImageIdFromUrl(image.Url);
                    if (imageId is null)
                        throw new CollectorStoreException(BlogArticleRules.ImageSourceInvalidCode,
                            "正文图片只能使用「上传图片」得到的 /blog/images/ 地址。", 400);
                    images.Add(imageId.Value);
                    break;
                case LinkInline link when !IsAllowedLink(link.Url):
                    throw new CollectorStoreException(BlogArticleRules.ContentUnsafeCode,
                        $"链接地址不受支持：{Shorten(link.Url)}。只允许 http(s)、mailto、站内路径与页内锚点。", 400);
                case AutolinkInline autolink when !autolink.IsEmail && !IsAllowedLink(autolink.Url):
                    throw new CollectorStoreException(BlogArticleRules.ContentUnsafeCode,
                        $"链接地址不受支持：{Shorten(autolink.Url)}。只允许 http(s)、mailto、站内路径与页内锚点。", 400);
            }
        }
        return (images.ToArray(), videos.ToArray());
    }

    /// <summary>渲染正文 HTML。</summary>
    /// <param name="markdown">正文 Markdown。</param>
    /// <param name="images">正文引用到的站内图片元数据（用于宽高）；缺失的图片不输出。</param>
    /// <param name="videos">本站上传的视频元数据。</param>
    public static string Render(string markdown, IReadOnlyDictionary<Guid, BlogImageRecord> images,
        IReadOnlyDictionary<Guid, BlogVideoRecord>? videos = null)
    {
        var document = Parse(markdown);
        foreach (var heading in document.Descendants<HeadingBlock>())
            if (heading.Level == 1) heading.Level = 2;
        foreach (var inline in document.Descendants<Inline>().ToArray())
        {
            switch (inline)
            {
                case LinkInline { IsImage: true } image:
                    var imageId = BlogArticleRules.ImageIdFromUrl(image.Url);
                    if (imageId is null || !images.TryGetValue(imageId.Value, out var record))
                    {
                        image.Remove();
                        break;
                    }
                    image.Url = BlogArticleRules.ImageUrl(record.ImageId, record.ContentType);
                    var attributes = image.GetAttributes();
                    if (record.Width is { } width) attributes.AddProperty("width", width.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (record.Height is { } height) attributes.AddProperty("height", height.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    attributes.AddProperty("loading", "lazy");
                    attributes.AddProperty("decoding", "async");
                    break;
                case LinkInline link when !IsAllowedLink(link.Url):
                    link.Url = "#";
                    break;
                case AutolinkInline autolink when !autolink.IsEmail && !IsAllowedLink(autolink.Url):
                    autolink.ReplaceBy(new LiteralInline(autolink.Url));
                    break;
            }
        }
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Insert(0, new BlogCalloutRenderer());
        renderer.ObjectRenderers.Insert(0, new BlogVideoRenderer(images, videos));
        renderer.ObjectRenderers.Insert(0, new CaptionParagraphRenderer());
        renderer.Render(document);
        writer.Flush();
        return writer.ToString();
    }

    // A 061 article may contain examples that only became directives in 065. Its saved HTML
    // is authoritative until the next save; the old renderer could never emit this element.
    private static IEnumerable<BlogVideoBlock> PublishedBlocks(string markdown, string html)
        => html.Contains("<figure class=\"blog-video", StringComparison.Ordinal)
            ? Parse(markdown).Descendants<BlogVideoBlock>() : [];

    /// <summary>从已保存并实际渲染视频的文章中取得站内视频标识，用于加载时长。</summary>
    public static IReadOnlyList<Guid> PublishedVideoIds(string markdown, string html)
        => PublishedLinks(markdown, html).Select(link => link.LocalId).OfType<Guid>().Distinct().ToArray();

    /// <summary>取得已发布文章用于结构化数据的视频。</summary>
    public static IReadOnlyList<BlogVideoLink> PublishedLinks(string markdown, string html)
        => PublishedBlocks(markdown, html).Select(block => block.ReadLink()).ToArray();

    /// <summary>输出文章 Markdown 原文，只把已渲染的视频指令改为可访问链接。</summary>
    public static string ExportMarkdown(string markdown, string html)
    {
        var body = new StringBuilder(markdown.Length);
        var previous = 0;
        foreach (var block in PublishedBlocks(markdown, html))
        {
            var link = block.ReadLink();
            body.Append(markdown, previous, block.Span.Start - previous);
            var label = (link.Title ?? "观看视频").Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");
            var destination = link.WatchUrl.Replace("(", "%28").Replace(")", "%29");
            body.Append("[视频：").Append(label).Append("](").Append(destination).Append(')');
            previous = block.Span.End + 1;
        }
        return body.Append(markdown, previous, markdown.Length - previous).ToString();
    }

    private static void ValidateCallout(CustomContainer block)
    {
        if (block.Info is not ("tip" or "note" or "warning") || !string.IsNullOrEmpty(block.Arguments) ||
            block.OpeningFencedCharCount != 3 || block.ClosingFencedCharCount != 3)
            throw new CollectorStoreException(BlogArticleRules.ContentUnsafeCode,
                $"正文第 {block.Line + 1} 行：提示框仅支持 :::note、:::tip、:::warning，以单独一行 ::: 结束。", 400);
    }

    [GeneratedRegex(@"</?iframe(?:[\s/>]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawIframe();

    private sealed class BlogCalloutParser : CustomContainerParser
    {
        // A literal ::: inside a fenced code sample belongs to the inner code, not the outer callout.
        public override BlockState TryContinue(BlockProcessor processor, Block block)
            => processor.CurrentBlock is FencedCodeBlock ? BlockState.Continue : base.TryContinue(processor, block);
    }

    private sealed class BlogCalloutRenderer : HtmlObjectRenderer<CustomContainer>
    {
        protected override void Write(HtmlRenderer renderer, CustomContainer block)
        {
            ValidateCallout(block);
            renderer.Write("<aside class=\"callout callout-").Write(block.Info).WriteLine("\" role=\"note\">");
            renderer.WriteChildren(block);
            renderer.WriteLine("</aside>");
        }
    }

    private sealed class CaptionParagraphRenderer : ParagraphRenderer
    {
        protected override void Write(HtmlRenderer renderer, ParagraphBlock paragraph)
        {
            if (paragraph.Inline is { FirstChild: LinkInline { IsImage: true, Title.Length: > 0 } image } &&
                image.NextSibling is null)
            {
                renderer.Write("<figure>");
                renderer.Write(image);
                renderer.Write("<figcaption>").WriteEscape(image.Title).WriteLine("</figcaption></figure>");
                return;
            }
            base.Write(renderer, paragraph);
        }
    }

    private sealed class BlogVideoRenderer(IReadOnlyDictionary<Guid, BlogImageRecord> images,
        IReadOnlyDictionary<Guid, BlogVideoRecord>? videos) : HtmlObjectRenderer<BlogVideoBlock>
    {
        protected override void Write(HtmlRenderer renderer, BlogVideoBlock block)
        {
            var link = block.ReadLink();
            if (BlogArticleRules.ImageIdFromUrl(link.Poster) is { } posterId &&
                (!images.TryGetValue(posterId, out var image) ||
                 BlogArticleRules.ImageUrl(image.ImageId, image.ContentType) != link.Poster))
                throw block.Invalid("封面帧不存在或格式不匹配。");
            var title = WebUtility.HtmlEncode(link.Title);
            var url = WebUtility.HtmlEncode(link.WatchUrl);
            if (link.EmbedUrl is not null)
            {
                renderer.Write("<figure class=\"blog-video blog-video--embed\"><iframe src=\"").Write(WebUtility.HtmlEncode(link.EmbedUrl))
                    .Write("\" title=\"").Write(title ?? "视频播放器")
                    .Write("\" loading=\"lazy\" allowfullscreen allow=\"fullscreen; picture-in-picture; encrypted-media\"")
                    .Write(" referrerpolicy=\"strict-origin-when-cross-origin\" sandbox=\"allow-scripts allow-same-origin allow-presentation allow-popups\"></iframe>")
                    .Write("<figcaption><a href=\"").Write(url).Write("\">").Write(title ?? "观看视频").WriteLine("</a></figcaption></figure>");
                return;
            }

            renderer.Write("<figure class=\"blog-video\"><video controls preload=\"metadata\" playsinline src=\"").Write(url).Write("\"");
            if (link.LocalId is { } id)
            {
                if (videos is null || !videos.TryGetValue(id, out var video) ||
                    BlogArticleRules.VideoUrl(id, video.ContentType) != link.WatchUrl)
                    throw block.Invalid("本站视频尚未上传或扩展名与文件格式不符。");
                if (video.Width is { } width) renderer.Write($" width=\"{width}\"");
                if (video.Height is { } height) renderer.Write($" height=\"{height}\"");
            }
            if (link.Poster is not null) renderer.Write(" poster=\"").Write(WebUtility.HtmlEncode(link.Poster)).Write("\"");
            renderer.Write("><a href=\"").Write(url).Write("\">下载视频</a></video>");
            if (title is not null) renderer.Write("<figcaption>").Write(title).Write("</figcaption>");
            renderer.WriteLine("</figure>");
        }
    }

    /// <summary>链接是否允许：http(s) / mailto 绝对地址、站内绝对路径（/ 开头且不是 //）、页内锚点或空地址。</summary>
    /// <param name="url">链接地址。</param>
    public static bool IsAllowedLink(string? url)
    {
        var value = url?.Trim() ?? string.Empty;
        if (value.Length == 0 || value.StartsWith('#')) return true;
        if (value.StartsWith('/')) return !value.StartsWith("//", StringComparison.Ordinal) && !value.StartsWith("/\\", StringComparison.Ordinal);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeMailto
            || (uri.Scheme is "http" or "https" && uri.Host.Length > 0);
    }

    private static MarkdownDocument Parse(string markdown)
    {
        try { return Markdown.Parse(markdown ?? string.Empty, Pipeline); }
        catch (ArgumentException)
        {
            throw new CollectorStoreException(BlogArticleRules.InvalidCode, "正文嵌套层级过深或表格过大，无法解析。", 400);
        }
    }

    private static string Shorten(string? url)
    {
        var value = (url ?? string.Empty).Trim();
        return value.Length <= 40 ? value : value[..40] + "…";
    }
}
