using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Markdig.Parsers;
using Markdig.Syntax;

namespace Jogeoai.Infrastructure;

/// <summary>正文中的受限视频链接。播放器和观看页均由后端从白名单平台和视频标识生成。</summary>
/// <param name="WatchUrl">文件地址或平台观看页。</param>
/// <param name="EmbedUrl">平台播放器地址，文件视频为空。</param>
/// <param name="Poster">本站封面帧地址。</param>
/// <param name="Title">视频说明。</param>
/// <param name="LocalId">本站上传的视频标识。</param>
public sealed record BlogVideoLink(string WatchUrl, string? EmbedUrl, string? Poster, string? Title, Guid? LocalId);

internal sealed partial class BlogVideoBlock(BlockParser parser, string directive) : LeafBlock(parser)
{
    // Parse during validation, so legacy prose with a now-reserved spelling can still be read.
    public BlogVideoLink ReadLink()
    {
        var text = directive.TrimEnd();
        if (!text.StartsWith("::video{", StringComparison.Ordinal) || !text.EndsWith('}'))
            throw Invalid("请使用 ::video{属性=\"值\"}。");
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var content = text[8..^1].Trim();
        for (var index = 0; index < content.Length;)
        {
            var match = AttributePattern().Match(content, index);
            if (!match.Success || match.Index != index) throw Invalid("属性需要用空格分隔，值须使用双引号。");
            var key = match.Groups[1].Value;
            if (key is not ("src" or "provider" or "id" or "title" or "poster") ||
                !attributes.TryAdd(key, match.Groups[2].Value)) throw Invalid($"未知或重复的属性 {key}。");
            index += match.Length;
        }

        // 空白标题视同未填写：否则会输出空的 iframe title、空观看链接与空 figcaption。
        var title = attributes.GetValueOrDefault("title")?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        var poster = attributes.GetValueOrDefault("poster");
        if (title?.Length > 80) throw Invalid("标题最多 80 字。");
        if (poster is not null && (poster != poster.Trim() || BlogArticleRules.ImageIdFromUrl(poster) is null))
            throw Invalid("封面帧须为本站文章图片。");
        if (attributes.TryGetValue("src", out var src))
        {
            if (attributes.ContainsKey("provider") || attributes.ContainsKey("id")) throw Invalid("src 与平台字段不能同时填写。");
            if (src.StartsWith(BlogArticleRules.VideoUrlPrefix, StringComparison.Ordinal) &&
                BlogArticleRules.ParseVideoFile(src[BlogArticleRules.VideoUrlPrefix.Length..]) is { } file)
                return new(src, null, poster, title, file.VideoId);
            if (src.Length > 2048 || !src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                src.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '<' or '>') ||
                !Uri.TryCreate(src, UriKind.Absolute, out var url) || url.Host.Length == 0 || url.UserInfo.Length != 0)
                throw Invalid("直链须为有效的 HTTPS 地址，或使用本站上传的视频地址。");
            return new(src, null, poster, title, null);
        }

        var id = attributes.GetValueOrDefault("id") ?? "";
        return attributes.GetValueOrDefault("provider") switch
        {
            "bilibili" when BilibiliId().IsMatch(id) =>
                new($"https://www.bilibili.com/video/{id}", $"https://player.bilibili.com/player.html?bvid={id}&autoplay=0", poster, title, null),
            "youtube" when YouTubeId().IsMatch(id) =>
                new($"https://www.youtube.com/watch?v={id}", $"https://www.youtube-nocookie.com/embed/{id}", poster, title, null),
            "tencent" when TencentId().IsMatch(id) =>
                new($"https://v.qq.com/x/page/{id}.html", $"https://v.qq.com/txp/iframe/player.html?vid={id}", poster, title, null),
            _ => throw Invalid("视频平台或视频标识不受支持。")
        };
    }

    public CollectorStoreException Invalid(string detail) => new(BlogArticleRules.VideoInvalidCode, $"正文第 {Line + 1} 行：{detail}", 400);

    [GeneratedRegex("""\G([a-z]+)="([^"\r\n]*)"(?:[ \t]+|\z)""")]
    private static partial Regex AttributePattern();
    [GeneratedRegex(@"\ABV[A-Za-z0-9]{10}\z")]
    private static partial Regex BilibiliId();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z")]
    private static partial Regex YouTubeId();
    [GeneratedRegex(@"\A[a-z0-9]{11}\z")]
    private static partial Regex TencentId();
}

internal sealed class BlogVideoBlockParser : BlockParser
{
    public BlogVideoBlockParser() => OpeningCharacters = [':'];

    public override BlockState TryOpen(BlockProcessor processor)
    {
        if (processor.IsCodeIndent || !processor.Line.AsSpan().StartsWith("::video", StringComparison.Ordinal))
            return BlockState.None;
        var block = new BlogVideoBlock(this, processor.Line.ToString())
        {
            Column = processor.Column,
            Span = new SourceSpan(processor.Start, processor.Line.End),
        };
        processor.NewBlocks.Push(block);
        return BlockState.BreakDiscard;
    }
}
