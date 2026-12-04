using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>官网文章状态。</summary>
public enum BlogArticleStatus
{
    /// <summary>草稿：不对外显示，可物理删除。</summary>
    [JsonStringEnumMemberName("draft")]
    Draft,

    /// <summary>已发布：出现在 /blog、sitemap 与首页「最新文章」。</summary>
    [JsonStringEnumMemberName("published")]
    Published,

    /// <summary>已下线：不对外显示，/blog/{slug} 返回 404；可再次发布，不能删除。</summary>
    [JsonStringEnumMemberName("unpublished")]
    Unpublished,
}

/// <summary>官网文章的字段规则与错误码（迁移 061 和 065）。</summary>
public static partial class BlogArticleRules
{
    /// <summary>slug 最短长度。</summary>
    public const int SlugMin = 3;
    /// <summary>slug 最长长度。</summary>
    public const int SlugMax = 80;
    /// <summary>标题最长字数。</summary>
    public const int TitleMax = 80;
    /// <summary>摘要最长字数。</summary>
    public const int SummaryMax = 160;
    /// <summary>SEO 标题最长字数。</summary>
    public const int SeoTitleMax = 80;
    /// <summary>SEO 描述最长字数。</summary>
    public const int SeoDescriptionMax = 160;
    /// <summary>正文 Markdown 最长字符数。</summary>
    public const int BodyMax = 100_000;
    /// <summary>后台列表单页上限。</summary>
    public const int ListLimitMax = 100;
    /// <summary>首页「最新文章」单次上限。</summary>
    public const int LatestLimitMax = 12;
    /// <summary>/blog 每页篇数。</summary>
    public const int PublicPageSize = 12;
    /// <summary>PNG、JPEG 和 WebP 图片的最大字节数。</summary>
    public const int ImageMaxBytes = 5 * 1024 * 1024;
    /// <summary>GIF 图片的最大字节数。</summary>
    public const int GifMaxBytes = 10 * 1024 * 1024;
    /// <summary>本站视频的最大字节数。</summary>
    public const int VideoMaxBytes = 100 * 1024 * 1024;
    /// <summary>本站视频的公开地址前缀。</summary>
    public const string VideoUrlPrefix = "/blog/videos/";
    /// <summary>文章图片的公开地址前缀：/blog/images/{imageId:N}.{ext}。</summary>
    public const string ImageUrlPrefix = "/blog/images/";

    /// <summary>缺少官网文章管理所需的迁移。</summary>
    public const string SchemaNotMigratedCode = "BLOG_SCHEMA_NOT_MIGRATED";
    /// <summary>文章不存在。</summary>
    public const string NotFoundCode = "BLOG_ARTICLE_NOT_FOUND";
    /// <summary>字段校验失败。</summary>
    public const string InvalidCode = "BLOG_ARTICLE_INVALID";
    /// <summary>slug 已被其他文章使用。</summary>
    public const string SlugTakenCode = "BLOG_SLUG_TAKEN";
    /// <summary>已发布过的文章不能修改 slug。</summary>
    public const string SlugLockedCode = "BLOG_SLUG_LOCKED";
    /// <summary>文章已被其他管理员修改。</summary>
    public const string ConflictCode = "BLOG_ARTICLE_CONFLICT";
    /// <summary>当前状态不允许该操作（如删除非草稿、下线未发布文章）。</summary>
    public const string InvalidStateCode = "BLOG_ARTICLE_INVALID_STATE";
    /// <summary>正文含不允许的链接协议。</summary>
    public const string ContentUnsafeCode = "BLOG_CONTENT_UNSAFE";
    /// <summary>图片或封面不是本站上传的文章图片。</summary>
    public const string ImageSourceInvalidCode = "BLOG_IMAGE_SOURCE_INVALID";
    /// <summary>图片超过对应格式的上限。</summary>
    public const string ImageTooLargeCode = "BLOG_IMAGE_TOO_LARGE";
    /// <summary>图片格式不受支持。</summary>
    public const string ImageTypeUnsupportedCode = "BLOG_IMAGE_TYPE_UNSUPPORTED";

    /// <summary>视频来源、说明或尺寸不合法。</summary>
    public const string VideoInvalidCode = "BLOG_VIDEO_INVALID";
    /// <summary>视频超过上传上限。</summary>
    public const string VideoTooLargeCode = "BLOG_VIDEO_TOO_LARGE";
    /// <summary>视频文件头不属于 MP4 或 WebM。</summary>
    public const string VideoTypeUnsupportedCode = "BLOG_VIDEO_TYPE_UNSUPPORTED";
    /// <summary>分类不存在。</summary>
    public const string CategoryNotFoundCode = "BLOG_CATEGORY_NOT_FOUND";
    /// <summary>分类地址已存在。</summary>
    public const string CategorySlugTakenCode = "BLOG_CATEGORY_SLUG_TAKEN";
    /// <summary>分类名称已存在。</summary>
    public const string CategoryNameTakenCode = "BLOG_CATEGORY_NAME_TAKEN";
    /// <summary>有已发布文章的分类不能更改地址。</summary>
    public const string CategorySlugLockedCode = "BLOG_CATEGORY_SLUG_LOCKED";
    /// <summary>仍有文章使用此分类。</summary>
    public const string CategoryInUseCode = "BLOG_CATEGORY_IN_USE";
    /// <summary>分类已被其他管理员修改。</summary>
    public const string CategoryConflictCode = "BLOG_CATEGORY_CONFLICT";

    /// <summary>保留的 slug：与 /blog 下的其他路径同名，避免误解。</summary>
    public static readonly IReadOnlySet<string> ReservedSlugs = new HashSet<string>(StringComparer.Ordinal) { "images", "page", "category", "videos" };

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    /// <summary>slug 是否合法：小写字母、数字与单个连字符（不在首尾、不连续），3–80 字符，且不是保留词。</summary>
    /// <param name="slug">待检查的 slug。</param>
    public static bool IsValidSlug(string? slug)
        => slug is { Length: >= SlugMin and <= SlugMax } && SlugPattern().IsMatch(slug) && !ReservedSlugs.Contains(slug);

    /// <summary>图片内容类型对应的扩展名。</summary>
    /// <param name="contentType">图片 MIME 类型。</param>
    public static string? Extension(string contentType) => contentType switch
    {
        "image/png" => "png",
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => null,
    };

    /// <summary>图片的公开地址。</summary>
    /// <param name="imageId">图片标识。</param>
    /// <param name="contentType">图片 MIME 类型。</param>
    public static string ImageUrl(Guid imageId, string contentType)
        => $"{ImageUrlPrefix}{imageId:N}.{Extension(contentType) ?? "bin"}";

    /// <summary>解析 /blog/images/{imageId:N}.{ext} 的文件名部分；格式不符时返回空。</summary>
    /// <param name="fileName">地址最后一段，如 0f8c…e1.png。</param>
    public static (Guid ImageId, string Extension)? ParseImageFile(string? fileName)
    {
        var media = ParseMediaFile(fileName);
        return media is { Extension: "png" or "jpg" or "webp" or "gif" } ? media : null;
    }

    /// <summary>识别本站视频使用的扩展名。</summary>
    public static string? VideoExtension(string contentType) => contentType switch
    {
        "video/mp4" => "mp4",
        "video/webm" => "webm",
        _ => null,
    };

    /// <summary>根据上传标识和已识别的类型生成公开视频地址。</summary>
    public static string VideoUrl(Guid videoId, string contentType)
        => $"{VideoUrlPrefix}{videoId:N}.{VideoExtension(contentType) ?? throw new ArgumentOutOfRangeException(nameof(contentType))}";

    /// <summary>解析本站视频文件名，仅接受 MP4 和 WebM 扩展名。</summary>
    public static (Guid VideoId, string Extension)? ParseVideoFile(string? fileName)
    {
        var media = ParseMediaFile(fileName);
        return media is { Extension: "mp4" or "webm" } ? media : null;
    }

    private static (Guid Id, string Extension)? ParseMediaFile(string? fileName)
    {
        // 只认规范小写形式：Guid 解析不区分大小写，放行大写会让同一媒体出现第二个地址和缓存键。
        if (fileName is not { Length: > 33 } || fileName[32] != '.' ||
            !Guid.TryParseExact(fileName[..32], "N", out var id) || id == Guid.Empty ||
            !string.Equals(fileName[..32], id.ToString("N"), StringComparison.Ordinal)) return null;
        return (id, fileName[33..]);
    }

    /// <summary>解析站内文章图片地址（/blog/images/{imageId:N}.{ext}）的图片标识；其他地址返回空。</summary>
    /// <param name="url">图片地址。</param>
    public static Guid? ImageIdFromUrl(string? url)
    {
        var value = url?.Trim();
        if (value is null || !value.StartsWith(ImageUrlPrefix, StringComparison.Ordinal)) return null;
        return ParseImageFile(value[ImageUrlPrefix.Length..])?.ImageId;
    }
}

/// <summary>后台文章列表中的一行。</summary>
/// <param name="Id">文章标识。</param>
/// <param name="Slug">地址段。</param>
/// <param name="Title">标题。</param>
/// <param name="Status">状态。</param>
/// <param name="PublishedAt">首次发布时间（UTC）；从未发布为空。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最后保存、发布或下线时间（UTC）。</param>
public sealed record BlogArticleListItem(Guid Id, string Slug, string Title, BlogArticleStatus Status,
    DateTimeOffset? PublishedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>所属分类标识。</summary>
    public Guid? CategoryId { get; init; }
    /// <summary>分类名称。</summary>
    public string? CategoryName { get; init; }
    /// <summary>封面图片地址。</summary>
    public string? CoverImageUrl { get; init; }
}

/// <summary>后台文章详情（编辑页）。</summary>
/// <param name="Id">文章标识。</param>
/// <param name="Slug">地址段；首次发布后不可修改。</param>
/// <param name="Title">标题（≤ 80 字）。</param>
/// <param name="Summary">摘要（≤ 160 字）。</param>
/// <param name="SeoTitle">SEO 标题；为空时页面使用标题。</param>
/// <param name="SeoDescription">SEO 描述；为空时页面使用摘要。</param>
/// <param name="CoverImageUrl">封面图片地址（/blog/images/…）；可空。</param>
/// <param name="BodyMarkdown">正文 Markdown 原文。</param>
/// <param name="Status">状态。</param>
/// <param name="SlugLocked">是否已发布过（slug 只读）。</param>
/// <param name="PublishedAt">首次发布时间（UTC）。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最后保存、发布或下线时间（UTC）；保存时作为并发版本回传。</param>
public sealed record BlogArticleView(Guid Id, string Slug, string Title, string Summary, string? SeoTitle, string? SeoDescription,
    string? CoverImageUrl, string BodyMarkdown, BlogArticleStatus Status, bool SlugLocked, DateTimeOffset? PublishedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>去重后的关键词。</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];
    /// <summary>所属分类标识。</summary>
    public Guid? CategoryId { get; init; }
    /// <summary>分类名称。</summary>
    public string? CategoryName { get; init; }
    /// <summary>封面图片的替代文字。</summary>
    public string? CoverAlt { get; init; }
    /// <summary>作者署名；为空时使用站点组织。</summary>
    public string? AuthorName { get; init; }
}

/// <summary>新建或保存文章。新建时总是草稿；保存不改变状态（已发布文章保存后立即生效）。</summary>
/// <param name="Slug">地址段：小写字母、数字和连字符，3–80 字符，全局唯一；发布过的文章必须与原值一致。</param>
/// <param name="Title">标题，必填，≤ 80 字。</param>
/// <param name="Summary">摘要，≤ 160 字；发布时必填。</param>
/// <param name="SeoTitle">SEO 标题，可空，≤ 80 字。</param>
/// <param name="SeoDescription">SEO 描述，可空，≤ 160 字。</param>
/// <param name="CoverImageUrl">封面，可空；只允许本站上传的 /blog/images/… 地址。</param>
/// <param name="BodyMarkdown">正文 Markdown，≤ 100000 字符；发布时必填。原始 HTML 按文本显示；图片只允许 /blog/images/…，链接只允许 http(s)、mailto 与站内地址。</param>
/// <param name="ExpectedUpdatedAt">可选：编辑页读取时的 updatedAt；与当前值不一致时返回 409 BLOG_ARTICLE_CONFLICT。新建时忽略。</param>
/// <param name="Keywords">最多十个关键词，每个至多二十字，不能含逗号或控制字符；省略或为空时清空。</param>
/// <param name="CategoryId">分类标识，可空；允许引用隐藏分类。</param>
/// <param name="CoverAlt">封面替代文字，至多一百二十字。</param>
/// <param name="AuthorName">作者署名，至多四十字。</param>
public sealed record BlogArticleSaveRequest(string Slug, string Title, string? Summary, string? SeoTitle, string? SeoDescription,
    string? CoverImageUrl, string? BodyMarkdown, DateTimeOffset? ExpectedUpdatedAt = null,
    IReadOnlyList<string>? Keywords = null, Guid? CategoryId = null, string? CoverAlt = null, string? AuthorName = null);

/// <summary>发布或下线时的可选并发检查。</summary>
/// <param name="ExpectedUpdatedAt">可选：页面读取时的 updatedAt；不一致时返回 409 BLOG_ARTICLE_CONFLICT。</param>
public sealed record BlogArticleStateRequest(DateTimeOffset? ExpectedUpdatedAt = null);

/// <summary>首页「最新文章」中的一篇已发布文章。</summary>
/// <param name="Slug">地址段，页面地址为 /blog/{slug}。</param>
/// <param name="Title">标题。</param>
/// <param name="Summary">摘要。</param>
/// <param name="CoverImageUrl">封面地址；可空。</param>
/// <param name="PublishedAt">首次发布时间（UTC）。</param>
/// <param name="CategorySlug">可见分类地址段。</param>
/// <param name="CategoryName">可见分类名称。</param>
/// <param name="CoverAlt">封面替代文字。</param>
public sealed record BlogPublicArticle(string Slug, string Title, string Summary, string? CoverImageUrl, DateTimeOffset PublishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CategorySlug = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CategoryName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverAlt = null);

/// <summary>首页「最新文章」列表；没有已发布文章或未迁移时为空。</summary>
/// <param name="Items">按发布时间倒序。</param>
public sealed record BlogPublicArticleList(IReadOnlyList<BlogPublicArticle> Items);

/// <summary>文章图片上传结果。</summary>
/// <param name="ImageId">图片标识。</param>
/// <param name="Url">可写入 Markdown 或封面字段的公开地址 /blog/images/{imageId}.{ext}。</param>
/// <param name="ContentType">识别出的 MIME 类型。</param>
/// <param name="ByteSize">字节数。</param>
/// <param name="Width">像素宽度；无法识别时为空。</param>
/// <param name="Height">像素高度；无法识别时为空。</param>
public sealed record BlogImageUploadResult(Guid ImageId, string Url, string ContentType, long ByteSize, int? Width, int? Height);

/// <summary>文章图片的元数据（内部使用）。</summary>
/// <param name="ImageId">图片标识。</param>
/// <param name="StorageKey">对象键。</param>
/// <param name="ContentType">MIME 类型。</param>
/// <param name="ByteSize">字节数。</param>
/// <param name="Width">像素宽度。</param>
/// <param name="Height">像素高度。</param>
public sealed record BlogImageRecord(Guid ImageId, string StorageKey, string ContentType, long ByteSize, int? Width, int? Height);

/// <summary>对外页面使用的已发布文章（内部使用）。</summary>
/// <param name="Slug">地址段。</param>
/// <param name="Title">标题。</param>
/// <param name="Summary">摘要。</param>
/// <param name="SeoTitle">SEO 标题。</param>
/// <param name="SeoDescription">SEO 描述。</param>
/// <param name="CoverImageUrl">封面地址。</param>
/// <param name="CoverWidth">封面宽度。</param>
/// <param name="CoverHeight">封面高度。</param>
/// <param name="BodyHtml">已清洗的正文 HTML。</param>
/// <param name="PublishedAt">首次发布时间（UTC）。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）。</param>
public sealed record BlogPublishedArticle(string Slug, string Title, string Summary, string? SeoTitle, string? SeoDescription,
    string? CoverImageUrl, int? CoverWidth, int? CoverHeight, string BodyHtml, DateTimeOffset PublishedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>去重后的关键词。</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];
    /// <summary>分类名称。</summary>
    public string? CategoryName { get; init; }
    /// <summary>分类地址段。</summary>
    public string? CategorySlug { get; init; }
    /// <summary>封面图片的替代文字。</summary>
    public string? CoverAlt { get; init; }
    /// <summary>作者署名；为空时使用站点组织。</summary>
    public string? AuthorName { get; init; }
    /// <summary>详情的正文 Markdown 原文。</summary>
    public string BodyMarkdown { get; init; } = string.Empty;
    /// <summary>封面文件字节数。</summary>
    public long? CoverByteSize { get; init; }
    /// <summary>封面文件的 MIME 类型。</summary>
    public string? CoverContentType { get; init; }
    /// <summary>正文中引用的本站视频及其元数据。</summary>
    public IReadOnlyDictionary<Guid, BlogVideoRecord>? Videos { get; init; }
}

/// <summary>/blog 的一页已发布文章（内部使用）。</summary>
/// <param name="Items">本页文章（不含正文）。</param>
/// <param name="Total">已发布文章总数。</param>
public sealed record BlogPublishedPage(IReadOnlyList<BlogPublishedArticle> Items, int Total);

/// <summary>sitemap 条目（内部使用）。</summary>
/// <param name="Slug">地址段。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）。</param>
public sealed record BlogSitemapEntry(string Slug, DateTimeOffset UpdatedAt);
