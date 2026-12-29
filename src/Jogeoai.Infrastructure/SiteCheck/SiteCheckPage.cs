using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>不运行脚本时从一个网页里读到的内容。</summary>
internal sealed class SiteCheckPage
{
    internal sealed record Heading(int Level, string Text)
    {
        /// <summary>这个标题之后、下一个标题之前的正文字数。</summary>
        internal int SectionLength { get; set; }
    }

    internal sealed record Link(string Href, string Text);

    /// <summary>折叠问答的标题（summary / dt），只用来识别常见问题。</summary>
    internal const int QuestionLevel = 9;

    internal string? Title { get; private set; }
    internal string? Description { get; private set; }
    internal string? BaseHref { get; private set; }
    /// <summary>对谁写了 noindex：<c>*</c> 是所有爬虫，其余是计入结果的爬虫名称。</summary>
    internal SortedSet<string> NoIndex { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<Heading> Headings { get; } = [];
    internal List<Link> Links { get; } = [];
    internal HashSet<string> JsonLdTypes { get; } = new(StringComparer.Ordinal);
    internal int InvalidJsonLd { get; private set; }
    /// <summary>正文的非空白字符数。</summary>
    internal int TextLength { get; private set; }
    internal int Images { get; private set; }
    internal int ImagesWithAlt { get; private set; }
    internal bool HasCanonical { get; private set; }
    /// <summary>结构化数据里出现过的字段名，例如 logo、sameAs、datePublished。</summary>
    internal HashSet<string> JsonLdFields { get; } = new(StringComparer.Ordinal);
    /// <summary>sameAs 指向的地址。</summary>
    internal List<string> SameAs { get; } = [];

    /// <summary>给模型看的正文：标题行以 # 开头，可去掉另一页已有的文字。</summary>
    internal string Digest(SiteCheckPage? other, int maximum)
    {
        var result = new StringBuilder();
        foreach (var line in Text.Split('\n'))
        {
            if (line.Length == 0 || other is not null && other.segments.ContainsKey(line.TrimStart('#', ' '))) continue;
            if (result.Length + line.Length > maximum)
            {
                // Half a sentence at the end reads as if the site had left it unfinished. Only a page of one endless line is cut inside it.
                if (result.Length == 0)
                {
                    result.Append(line.AsSpan(0, maximum));
                    if (char.IsHighSurrogate(result[^1])) result.Length--;
                    result.Append('\n');
                }
                return result.Append(DigestCut).ToString();
            }
            result.Append(line).Append('\n');
        }
        return result.ToString();
    }

    internal const string DigestCut = "（后面还有内容，没有给出）";

    /// <summary>正文开头部分，供查找联系方式。</summary>
    internal string Text => text.ToString();

    private const int MaxText = 100_000;
    private const int MaxHeadings = 500;
    private const int MaxLinks = 3_000;
    private const int MaxSegments = 20_000;
    private const int MaxJsonLd = 256 * 1024;

    // Everything up to the end tag is not markup. Without the end tag the rest of the page belongs to it, as in a browser.
    private static readonly HashSet<string> RawText = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "textarea", "title", "iframe", "noscript", "xmp" };
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "svg", "select", "template", "math", "datalist" };

    private readonly StringBuilder text = new();
    // Length by text, so that the menu every page repeats can be told apart from what is only on this page.
    private readonly Dictionary<string, int> segments = new(StringComparer.Ordinal);

    /// <summary>本页有、另一页没有的正文字数：去掉每页重复的导航和页脚。</summary>
    internal int TextLengthBeyond(SiteCheckPage other)
    {
        var length = 0;
        foreach (var (segment, count) in segments) if (!other.segments.ContainsKey(segment)) length += count;
        return length;
    }

    /// <summary>逐字扫描一遍，用时只随页面长度增长。</summary>
    internal static SiteCheckPage Read(string html)
    {
        var page = new SiteCheckPage();
        page.Scan(html);
        return page;
    }

    private void Scan(string html)
    {
        var unclosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        (int Level, StringBuilder Text)? heading = null;
        (string Href, StringBuilder Text)? link = null;
        var position = 0;
        while (position < html.Length)
        {
            var open = html.IndexOf('<', position);
            if (open < 0) open = html.Length;
            if (open > position) AddText(html[position..open]);
            if (open + 1 >= html.Length) break;
            var next = html[open + 1];
            if (next is '!' or '?')
            {
                var comment = string.CompareOrdinal(html, open, "<!--", 0, 4) == 0;
                var stop = comment ? html.IndexOf("-->", open + 2, StringComparison.Ordinal) : html.IndexOf('>', open);
                if (stop < 0) break;
                position = stop + (comment ? 3 : 1);
                continue;
            }
            var closing = next == '/';
            var start = open + (closing ? 2 : 1);
            if (start >= html.Length || !char.IsAsciiLetter(html[start]))
            {
                AddText("<");
                position = open + 1;
                continue;
            }
            var end = start;
            while (end < html.Length && (char.IsAsciiLetterOrDigit(html[end]) || html[end] == '-')) end++;
            var name = html[start..end].ToLowerInvariant();
            attributes.Clear();
            position = ReadAttributes(html, end, name is "meta" or "a" or "script" or "base" or "img" or "link" && !closing ? attributes : null);
            if (closing)
            {
                if (name == "a") CloseLink();
                else if (LevelOf(name) > 0) CloseHeading();
                continue;
            }
            if (RawText.Contains(name) || Skipped.Contains(name))
            {
                if (unclosed.Contains(name) || Skipped.Contains(name) && html[position - 1] == '>' && html[position - 2] == '/') continue;
                var close = EndTag(html, name, position);
                if (close < 0)
                {
                    if (RawText.Contains(name)) break;
                    unclosed.Add(name);
                    continue;
                }
                var content = html.AsSpan(position, close - position);
                if (name == "title" && string.IsNullOrEmpty(Title)) Title = Clean(content[..Math.Min(content.Length, 2_000)].ToString(), 500);
                else if (name == "script" && attributes.TryGetValue("type", out var type) && type.Contains("ld+json", StringComparison.OrdinalIgnoreCase)) ReadJsonLd(content);
                position = close;
                continue;
            }
            switch (name)
            {
                case "meta":
                    ReadMeta(attributes);
                    break;
                case "base":
                    BaseHref ??= attributes.GetValueOrDefault("href");
                    break;
                case "link":
                    HasCanonical |= attributes.GetValueOrDefault("rel")?.Equals("canonical", StringComparison.OrdinalIgnoreCase) == true;
                    break;
                case "a":
                    CloseLink();
                    if (attributes.TryGetValue("href", out var href) && href.Length is > 0 and <= 2_000 && Links.Count < MaxLinks)
                        link = (href.Trim(), new StringBuilder(attributes.GetValueOrDefault("title") ?? attributes.GetValueOrDefault("aria-label") ?? string.Empty));
                    if (link is { Text.Length: > 0 } titled) titled.Text.Append('\n');
                    break;
                case "img":
                    Images++;
                    if (!string.IsNullOrWhiteSpace(attributes.GetValueOrDefault("alt"))) ImagesWithAlt++;
                    // A logo is often the only content of the h1.
                    if (attributes.GetValueOrDefault("alt") is { Length: > 0 } alt) { Capture(heading?.Text, alt); Capture(link?.Text, alt); }
                    break;
                default:
                    if (LevelOf(name) is > 0 and var level)
                    {
                        CloseHeading();
                        if (Headings.Count < MaxHeadings) heading = (level, new StringBuilder());
                    }
                    break;
            }
        }
        CloseLink();
        CloseHeading();

        void AddText(string raw)
        {
            var clean = Clean(raw, int.MaxValue);
            if (clean.Length == 0) return;
            Capture(heading?.Text, clean);
            Capture(link?.Text, clean);
            var length = 0;
            foreach (var character in clean) if (!char.IsWhiteSpace(character)) length++;
            TextLength += length;
            if (heading is null && Headings.Count > 0) Headings[^1].SectionLength += length;
            if (text.Length < MaxText && heading is { Text.Length: var captured } && captured == clean.Length) text.Append("# ");
            if (text.Length < MaxText) text.Append(clean.AsSpan(0, Math.Min(clean.Length, MaxText - text.Length))).Append('\n');
            if (segments.Count < MaxSegments) segments[clean] = segments.GetValueOrDefault(clean) + length;
        }

        void CloseLink()
        {
            // The first line is the title attribute; the visible text says more.
            if (link is { } done)
            {
                var parts = done.Text.ToString().Split('\n', 2);
                Links.Add(new Link(done.Href, parts.Length == 2 && parts[1].Length > 0 ? parts[1] : parts[0]));
            }
            link = null;
        }

        void CloseHeading()
        {
            if (heading is { Text.Length: > 0 } done) Headings.Add(new Heading(done.Level, done.Text.ToString()));
            heading = null;
        }
    }

    private static void Capture(StringBuilder? target, string value)
    {
        if (target is { Length: < 200 }) target.Append(value.AsSpan(0, Math.Min(value.Length, 200)));
    }

    private static int LevelOf(string name) => name switch
    {
        "h1" => 1, "h2" => 2, "h3" => 3, "h4" => 4, "h5" => 5, "h6" => 6, "summary" or "dt" => QuestionLevel, _ => 0,
    };

    /// <summary>读到标签结束处，返回其后的位置；引号没有闭合时，剩下的内容都属于这个标签。</summary>
    private static int ReadAttributes(string html, int position, Dictionary<string, string>? attributes)
    {
        while (position < html.Length)
        {
            if (html[position] == '>') return position + 1;
            if (char.IsWhiteSpace(html[position]) || html[position] == '/') { position++; continue; }
            var start = position++;
            while (position < html.Length && html[position] is not ('=' or '>' or '/') && !char.IsWhiteSpace(html[position])) position++;
            var name = (start, position);
            while (position < html.Length && char.IsWhiteSpace(html[position])) position++;
            if (position >= html.Length || html[position] != '=') continue;
            position++;
            while (position < html.Length && char.IsWhiteSpace(html[position])) position++;
            if (position >= html.Length) break;
            int from = position, to;
            if (html[position] is '"' or '\'')
            {
                from++;
                to = html.IndexOf(html[position], from);
                if (to < 0) return html.Length;
                position = to + 1;
            }
            else
            {
                while (position < html.Length && html[position] != '>' && !char.IsWhiteSpace(html[position])) position++;
                to = position;
            }
            if (attributes is { Count: < 40 } && name.position - name.start <= 40 && to - from <= 4_000)
                attributes.TryAdd(html[name.start..name.position], WebUtility.HtmlDecode(html[from..to]));
        }
        return html.Length;
    }

    private static int EndTag(string html, string name, int position)
    {
        var tag = "</" + name;
        while (html.IndexOf(tag, position, StringComparison.OrdinalIgnoreCase) is >= 0 and var found)
        {
            position = found + tag.Length;
            if (position >= html.Length || html[position] is '>' or '/' || char.IsWhiteSpace(html[position])) return found;
        }
        return -1;
    }

    private void ReadMeta(Dictionary<string, string> attributes)
    {
        if (!attributes.TryGetValue("content", out var content)) return;
        var name = (attributes.GetValueOrDefault("name") ?? attributes.GetValueOrDefault("property"))?.Trim().ToLowerInvariant();
        if (name == "description" || name == "og:description" && string.IsNullOrEmpty(Description))
        {
            if (Clean(content, 1_000) is { Length: > 0 } description) Description = description;
        }
        else if (name == "robots") NoIndex.UnionWith(NoIndexFor(content));
        else if (name is not null && SearchCrawlers.TryGetValue(name, out var crawler) && NoIndexFor(content).Count > 0) NoIndex.Add(crawler);
    }

    private static readonly HashSet<string> SearchCrawlers =
        new(AiCrawlers.All.Where(crawler => crawler.Purpose == AiCrawlers.Search).Select(crawler => crawler.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// robots 元标签或 <c>X-Robots-Tag</c> 对谁禁止收录。响应头可以先写爬虫名称（<c>googlebot: noindex, nofollow</c>），名称对后面的指令一直有效。
    /// </summary>
    internal static IReadOnlyCollection<string> NoIndexFor(string value)
    {
        var result = new List<string>();
        var agent = "*";
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries))
        {
            var directive = part;
            if (part.IndexOf(':') is > 0 and var colon)
            {
                var name = part[..colon].Trim();
                // These carry a value of their own: "unavailable_after: 25 Jun 2027".
                if (name.StartsWith("max-", StringComparison.OrdinalIgnoreCase) || name.Equals("unavailable_after", StringComparison.OrdinalIgnoreCase)) continue;
                (agent, directive) = (name, part[(colon + 1)..].Trim());
            }
            if (!directive.Equals("noindex", StringComparison.OrdinalIgnoreCase) && !directive.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
            if (agent == "*") result.Add(agent);
            else if (SearchCrawlers.TryGetValue(agent, out var crawler)) result.Add(crawler);
        }
        return result;
    }

    private void ReadJsonLd(ReadOnlySpan<char> content)
    {
        if (content.IsWhiteSpace()) return;
        if (content.Length > MaxJsonLd) { InvalidJsonLd++; return; }
        try
        {
            using var document = JsonDocument.Parse(content.Trim().ToString(),
                new JsonDocumentOptions { MaxDepth = 32, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            CollectTypes(document.RootElement);
        }
        // InvalidOperationException: half of a surrogate pair, written as \ud800.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { InvalidJsonLd++; }
    }

    private void CollectTypes(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CollectTypes(item);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (!property.NameEquals("@type"))
                {
                    if (JsonLdFields.Count < 300 && property.Name.Length <= 40) JsonLdFields.Add(property.Name);
                    if (property.NameEquals("sameAs"))
                        foreach (var link in property.Value.ValueKind == JsonValueKind.Array ? property.Value.EnumerateArray().ToArray() : [property.Value])
                            if (link.ValueKind == JsonValueKind.String && SameAs.Count < 30) SameAs.Add(link.GetString()!);
                    CollectTypes(property.Value);
                    continue;
                }
                var types = property.Value.ValueKind == JsonValueKind.Array ? property.Value.EnumerateArray().ToArray() : [property.Value];
                foreach (var type in types)
                    if (type.ValueKind == JsonValueKind.String && JsonLdTypes.Count < 50 && type.GetString() is { Length: > 0 and <= 60 } value) JsonLdTypes.Add(value);
            }
        }
    }

    /// <summary>解码实体，去掉零宽和控制字符，连续空白合成一个。</summary>
    internal static string Clean(string raw, int maximum)
    {
        var decoded = raw.Contains('&', StringComparison.Ordinal) ? WebUtility.HtmlDecode(raw) : raw;
        var result = new StringBuilder(Math.Min(decoded.Length, 256));
        var space = false;
        foreach (var character in decoded)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character)) { space = result.Length > 0; continue; }
            if (char.GetUnicodeCategory(character) == UnicodeCategory.Format) continue;
            if (space) result.Append(' ');
            space = false;
            result.Append(character);
            if (result.Length >= maximum) break;
        }
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result.Length--;
        return result.ToString();
    }
}
