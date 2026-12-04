using System.Data;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 官网文章的 MySQL 实现。管理需要 061 与 065；公开读取兼容 061，未部署 061 时视同没有文章。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="storage">平台对象存储（与知识库、编辑器图片共用；文章图片使用 blog/images/ 前缀）。</param>
public sealed partial class BlogStore(MySqlDatabase database, IObjectStorage storage) : IBlogStore
{
    private const string ArticleColumns = """
        BIN_TO_UUID(id), slug, title, summary, seo_title, seo_description, cover_image_url, body_markdown, status,
        published_at, created_at, updated_at, keywords, BIN_TO_UUID(category_id),
        (SELECT c.name FROM blog_categories c WHERE c.id = blog_articles.category_id), cover_alt, author_name
        """;

    private sealed record ListCursor(long UpdatedTicks, Guid Id);

    /// <inheritdoc />
    public async Task<CursorPage<BlogArticleListItem>> ListAsync(BlogArticleStatus? status, string? cursor, int limit,
        CancellationToken cancellationToken = default, Guid? categoryId = null)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        limit = Math.Clamp(limit, 1, BlogArticleRules.ListLimitMax);
        var position = ParseCursor(cursor);
        var where = new List<string>();
        await using var command = new MySqlCommand { Connection = connection };
        if (status is { } filter)
        {
            where.Add("status = @status");
            command.Parameters.AddWithValue("@status", StatusCode(filter));
        }
        if (categoryId.HasValue)
        {
            where.Add("category_id = UUID_TO_BIN(@category)");
            command.Parameters.AddWithValue("@category", categoryId.Value.ToString());
        }
        if (position is not null)
        {
            where.Add("(updated_at < @at OR (updated_at = @at AND id < UUID_TO_BIN(@id)))");
            command.Parameters.AddWithValue("@at", new DateTime(position.UpdatedTicks, DateTimeKind.Utc));
            command.Parameters.AddWithValue("@id", position.Id.ToString());
        }
        command.CommandText = $"""
            SELECT BIN_TO_UUID(id), slug, title, status, published_at, created_at, updated_at,
                BIN_TO_UUID(category_id), (SELECT c.name FROM blog_categories c WHERE c.id = blog_articles.category_id), cover_image_url
            FROM blog_articles
            {(where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where))}
            ORDER BY updated_at DESC, id DESC LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@limit", limit + 1);
        var items = new List<BlogArticleListItem>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new BlogArticleListItem(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    ParseStatus(reader.GetString(3)), reader.IsDBNull(4) ? null : Utc(reader.GetDateTime(4)),
                    Utc(reader.GetDateTime(5)), Utc(reader.GetDateTime(6)))
                {
                    CategoryId = NullableId(reader, 7), CategoryName = NullableString(reader, 8), CoverImageUrl = NullableString(reader, 9)
                });
        string? next = null;
        if (items.Count > limit)
        {
            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new ListCursor(last.UpdatedAt.UtcTicks, last.Id)));
        }
        return new CursorPage<BlogArticleListItem>(items, next);
    }

    /// <inheritdoc />
    public async Task<BlogArticleView> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        return await ReadViewAsync(connection, null, id, forUpdate: false, cancellationToken) ?? throw NotFound();
    }

    /// <inheritdoc />
    public async Task<BlogArticleView> CreateAsync(BlogArticleSaveRequest request, Guid actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        var input = Normalize(request);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await RequireCategoryAsync(connection, transaction, input.CategoryId, cancellationToken);
        var bodyHtml = await RenderAsync(connection, transaction, input, cancellationToken);
        var id = Guid.NewGuid();
        await using var insert = new MySqlCommand("""
            INSERT INTO blog_articles (id, slug, title, summary, seo_title, seo_description, cover_image_url, body_markdown, body_html,
                status, published_at, created_at, updated_at, created_by, updated_by, keywords, category_id, cover_alt, author_name)
            VALUES (UUID_TO_BIN(@id), @slug, @title, @summary, @seoTitle, @seoDescription, @cover, @markdown, @html,
                'draft', NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UUID_TO_BIN(@actor), UUID_TO_BIN(@actor),
                @keywords, UUID_TO_BIN(@category), @coverAlt, @authorName);
            """, connection, transaction);
        insert.Parameters.AddWithValue("@id", id.ToString());
        AddContent(insert, input, bodyHtml);
        insert.Parameters.AddWithValue("@actor", actor.ToString());
        try { await insert.ExecuteNonQueryAsync(cancellationToken); }
        catch (MySqlException exception) when (exception.Number == 1062) { throw SlugTaken(); }
        var saved = await ReadViewAsync(connection, transaction, id, forUpdate: false, cancellationToken) ?? throw NotFound();
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    /// <inheritdoc />
    public async Task<BlogArticleView> UpdateAsync(Guid id, BlogArticleSaveRequest request, Guid actor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        var input = Normalize(request);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var current = await ReadViewAsync(connection, transaction, id, forUpdate: true, cancellationToken) ?? throw NotFound();
        CheckVersion(current, request.ExpectedUpdatedAt);
        if (current.SlugLocked && !string.Equals(current.Slug, input.Slug, StringComparison.Ordinal))
            throw new CollectorStoreException(BlogArticleRules.SlugLockedCode, "文章发布过后不能修改 slug；需要新地址请下线后新建文章。", 400);
        if (current.Status == BlogArticleStatus.Published) RequirePublishable(input.Summary, input.BodyMarkdown);
        await RequireCategoryAsync(connection, transaction, input.CategoryId, cancellationToken);
        var bodyHtml = await RenderAsync(connection, transaction, input, cancellationToken);
        await using (var update = new MySqlCommand("""
            UPDATE blog_articles SET slug = @slug, title = @title, summary = @summary, seo_title = @seoTitle,
                seo_description = @seoDescription, cover_image_url = @cover, body_markdown = @markdown, body_html = @html,
                keywords = @keywords, category_id = UUID_TO_BIN(@category), cover_alt = @coverAlt, author_name = @authorName,
                updated_at = GREATEST(UTC_TIMESTAMP(6), updated_at + INTERVAL 1 MICROSECOND), updated_by = UUID_TO_BIN(@actor)
            WHERE id = UUID_TO_BIN(@id);
            """, connection, transaction))
        {
            AddContent(update, input, bodyHtml);
            update.Parameters.AddWithValue("@actor", actor.ToString());
            update.Parameters.AddWithValue("@id", id.ToString());
            try { await update.ExecuteNonQueryAsync(cancellationToken); }
            catch (MySqlException exception) when (exception.Number == 1062) { throw SlugTaken(); }
        }
        var saved = await ReadViewAsync(connection, transaction, id, forUpdate: false, cancellationToken) ?? throw NotFound();
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    /// <inheritdoc />
    public Task<BlogArticleView> PublishAsync(Guid id, DateTimeOffset? expectedUpdatedAt, Guid actor,
        CancellationToken cancellationToken = default)
        => ChangeStatusAsync(id, expectedUpdatedAt, actor, publish: true, cancellationToken);

    /// <inheritdoc />
    public Task<BlogArticleView> UnpublishAsync(Guid id, DateTimeOffset? expectedUpdatedAt, Guid actor,
        CancellationToken cancellationToken = default)
        => ChangeStatusAsync(id, expectedUpdatedAt, actor, publish: false, cancellationToken);

    /// <inheritdoc />
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var current = await ReadViewAsync(connection, transaction, id, forUpdate: true, cancellationToken) ?? throw NotFound();
        if (current.Status != BlogArticleStatus.Draft)
            throw new CollectorStoreException(BlogArticleRules.InvalidStateCode, "只能删除草稿；已发布过的文章请使用下线。", 409);
        await using (var delete = new MySqlCommand("DELETE FROM blog_articles WHERE id = UUID_TO_BIN(@id) AND status = 'draft';",
            connection, transaction))
        {
            delete.Parameters.AddWithValue("@id", id.ToString());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BlogImageUploadResult> UploadImageAsync(ReadOnlyMemory<byte> content, Guid actor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        if (content.IsEmpty) throw new CollectorStoreException("INVALID_REQUEST", "请选择要上传的图片文件。", 400);
        var detected = ContentImageSniffer.Detect(content.Span);
        if (detected is not { } image)
            throw new CollectorStoreException(BlogArticleRules.ImageTypeUnsupportedCode, "只支持 PNG、JPEG、WebP 或 GIF 图片。", 415);

        var limit = image.ContentType == "image/gif" ? BlogArticleRules.GifMaxBytes : BlogArticleRules.ImageMaxBytes;
        if (content.Length > limit)
            throw new CollectorStoreException(BlogArticleRules.ImageTooLargeCode, $"{image.ContentType} 图片不能超过 {limit / (1024 * 1024)} MB。", 413);

        var imageId = Guid.NewGuid();
        var key = BlogImageKeys.For(imageId);
        using (var stream = new MemoryStream(content.ToArray(), writable: false))
            await storage.PutAtAsync(key, stream, cancellationToken);
        try
        {
            await using var insert = new MySqlCommand("""
                INSERT INTO blog_images (id, storage_key, content_type, byte_size, width, height, created_by, created_at)
                VALUES (UUID_TO_BIN(@id), @key, @type, @size, @width, @height, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6));
                """, connection);
            insert.Parameters.AddWithValue("@id", imageId.ToString());
            insert.Parameters.AddWithValue("@key", key);
            insert.Parameters.AddWithValue("@type", image.ContentType);
            insert.Parameters.AddWithValue("@size", content.Length);
            insert.Parameters.AddWithValue("@width", (object?)image.Width ?? DBNull.Value);
            insert.Parameters.AddWithValue("@height", (object?)image.Height ?? DBNull.Value);
            insert.Parameters.AddWithValue("@actor", actor.ToString());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            // The object is unreachable without its row; remove it so it is not orphaned.
            try { await storage.DeleteAsync(key, CancellationToken.None); } catch { /* compensation only */ }
            throw;
        }
        return new BlogImageUploadResult(imageId, BlogArticleRules.ImageUrl(imageId, image.ContentType), image.ContentType,
            content.Length, image.Width, image.Height);
    }

    /// <inheritdoc />
    public async Task<BlogImageRecord?> FindImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null) return null;
        var images = await LoadImagesAsync(connection, null, [imageId], cancellationToken);
        return images.GetValueOrDefault(imageId);
    }

    /// <inheritdoc />
    public Task<Stream?> OpenImageAsync(BlogImageRecord image, CancellationToken cancellationToken = default)
        => BlogImageKeys.IsValid(image.StorageKey) ? storage.OpenReadAsync(image.StorageKey, cancellationToken) : Task.FromResult<Stream?>(null);

    // ---------- internals ----------

    private sealed record ArticleInput(string Slug, string Title, string Summary, string? SeoTitle, string? SeoDescription,
        string? CoverImageUrl, string BodyMarkdown, IReadOnlyList<string> Keywords, Guid? CategoryId, string? CoverAlt, string? AuthorName);

    private async Task<BlogArticleView> ChangeStatusAsync(Guid id, DateTimeOffset? expectedUpdatedAt, Guid actor, bool publish,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAdminAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var current = await ReadViewAsync(connection, transaction, id, forUpdate: true, cancellationToken) ?? throw NotFound();
        CheckVersion(current, expectedUpdatedAt);
        var target = publish ? BlogArticleStatus.Published : BlogArticleStatus.Unpublished;
        if (current.Status == target)
        {
            await transaction.CommitAsync(cancellationToken);
            return current;
        }
        if (publish)
        {
            RequirePublishable(current.Summary, current.BodyMarkdown);
            await RequireCategoryAsync(connection, transaction, current.CategoryId, cancellationToken);
        }
        else if (current.Status != BlogArticleStatus.Published)
            throw new CollectorStoreException(BlogArticleRules.InvalidStateCode, "只有已发布的文章可以下线。", 409);
        await using (var update = new MySqlCommand("""
            UPDATE blog_articles SET status = @status, published_at = COALESCE(published_at, UTC_TIMESTAMP(6)),
                updated_at = GREATEST(UTC_TIMESTAMP(6), updated_at + INTERVAL 1 MICROSECOND), updated_by = UUID_TO_BIN(@actor)
            WHERE id = UUID_TO_BIN(@id);
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("@status", StatusCode(target));
            update.Parameters.AddWithValue("@actor", actor.ToString());
            update.Parameters.AddWithValue("@id", id.ToString());
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        var saved = await ReadViewAsync(connection, transaction, id, forUpdate: false, cancellationToken) ?? throw NotFound();
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    private static ArticleInput Normalize(BlogArticleSaveRequest? request)
    {
        if (request is null) throw Invalid("请求体不能为空。");
        var slug = (request.Slug ?? string.Empty).Trim();
        if (!BlogArticleRules.IsValidSlug(slug))
            throw Invalid($"slug 只能包含小写字母、数字和连字符（不在首尾、不连续），长度 {BlogArticleRules.SlugMin}–{BlogArticleRules.SlugMax}，且不能是 images、page、category、videos。");
        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0) throw Invalid("标题不能为空。");
        if (title.Length > BlogArticleRules.TitleMax) throw Invalid($"标题不能超过 {BlogArticleRules.TitleMax} 字。");
        var summary = (request.Summary ?? string.Empty).Trim();
        if (summary.Length > BlogArticleRules.SummaryMax) throw Invalid($"摘要不能超过 {BlogArticleRules.SummaryMax} 字。");
        var seoTitle = Optional(request.SeoTitle);
        if (seoTitle?.Length > BlogArticleRules.SeoTitleMax) throw Invalid($"SEO 标题不能超过 {BlogArticleRules.SeoTitleMax} 字。");
        var seoDescription = Optional(request.SeoDescription);
        if (seoDescription?.Length > BlogArticleRules.SeoDescriptionMax)
            throw Invalid($"SEO 描述不能超过 {BlogArticleRules.SeoDescriptionMax} 字。");
        var cover = Optional(request.CoverImageUrl);
        if (cover is not null && BlogArticleRules.ImageIdFromUrl(cover) is null)
            throw new CollectorStoreException(BlogArticleRules.ImageSourceInvalidCode, "封面只能使用「上传图片」得到的 /blog/images/ 地址。", 400);
        var body = (request.BodyMarkdown ?? string.Empty).Replace("\r\n", "\n");
        if (body.Length > BlogArticleRules.BodyMax) throw Invalid($"正文不能超过 {BlogArticleRules.BodyMax} 字符。");
        var keywords = NormalizeKeywords(request.Keywords);
        var coverAlt = Optional(request.CoverAlt);
        if (coverAlt?.Length > 120) throw Invalid("封面替代文字不能超过 120 字。");
        var authorName = Optional(request.AuthorName);
        if (authorName?.Length > 40) throw Invalid("作者署名不能超过 40 字。");
        return new ArticleInput(slug, title, summary, seoTitle, seoDescription, cover, body,
            keywords, request.CategoryId, coverAlt, authorName);
    }

    /// <summary>关键词：去首尾空白、丢弃空项、不区分大小写去重；最多 10 个、每个 20 字，不能含逗号或控制字符。</summary>
    internal static string[] NormalizeKeywords(IEnumerable<string?>? values)
    {
        var keywords = (values ?? []).Where(word => !string.IsNullOrWhiteSpace(word)).Select(word => word!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keywords.Length > 10 || keywords.Any(word => word.Length > 20))
            throw Invalid("关键词最多 10 个，每个不能超过 20 字。");
        // meta keywords 以逗号分隔，词内的逗号会把一个关键词拆成两个；控制字符会破坏各收录输出。
        if (keywords.Any(word => word.Any(c => c is ',' or '，' || char.IsControl(c))))
            throw Invalid("关键词不能包含逗号或控制字符，请分成多个关键词填写。");
        return keywords;
    }

    private static void RequirePublishable(string summary, string body)
    {
        if (string.IsNullOrWhiteSpace(summary)) throw Invalid("发布前请填写摘要。");
        if (string.IsNullOrWhiteSpace(body)) throw Invalid("发布前请填写正文。");
    }

    private static async Task<string> RenderAsync(MySqlConnection connection, MySqlTransaction? transaction, ArticleInput input,
        CancellationToken cancellationToken)
    {
        var references = BlogMarkdown.Inspect(input.BodyMarkdown);
        var ids = references.ImageIds.ToList();
        if (input.CoverImageUrl is not null && BlogArticleRules.ImageIdFromUrl(input.CoverImageUrl) is { } cover && !ids.Contains(cover))
            ids.Add(cover);
        var images = await LoadImagesAsync(connection, transaction, ids, cancellationToken);
        var videos = await LoadVideosAsync(connection, transaction, references.VideoIds, cancellationToken);
        // The video renderer reports a missing poster with its directive's line number.
        var html = BlogMarkdown.Render(input.BodyMarkdown, images, videos);
        if (ids.Any(id => !images.ContainsKey(id)))
            throw new CollectorStoreException(BlogArticleRules.ImageSourceInvalidCode, "图片不存在，请重新上传后再插入。", 400);
        return html;
    }

    private static void AddContent(MySqlCommand command, ArticleInput input, string bodyHtml)
    {
        command.Parameters.AddWithValue("@slug", input.Slug);
        command.Parameters.AddWithValue("@title", input.Title);
        command.Parameters.AddWithValue("@summary", input.Summary);
        command.Parameters.AddWithValue("@seoTitle", (object?)input.SeoTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("@seoDescription", (object?)input.SeoDescription ?? DBNull.Value);
        command.Parameters.AddWithValue("@cover", (object?)input.CoverImageUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@markdown", input.BodyMarkdown);
        command.Parameters.AddWithValue("@html", bodyHtml);
        command.Parameters.AddWithValue("@keywords", input.Keywords.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(input.Keywords));
        command.Parameters.AddWithValue("@category", (object?)input.CategoryId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("@coverAlt", (object?)input.CoverAlt ?? DBNull.Value);
        command.Parameters.AddWithValue("@authorName", (object?)input.AuthorName ?? DBNull.Value);
    }

    private static async Task<BlogArticleView?> ReadViewAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid id,
        bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(
            $"SELECT {ArticleColumns} FROM blog_articles WHERE id = UUID_TO_BIN(@id){(forUpdate ? " FOR UPDATE" : string.Empty)};",
            connection, transaction);
        command.Parameters.AddWithValue("@id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var publishedAt = reader.IsDBNull(9) ? (DateTimeOffset?)null : Utc(reader.GetDateTime(9));
        return new BlogArticleView(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            NullableString(reader, 4), NullableString(reader, 5), NullableString(reader, 6), reader.GetString(7),
            ParseStatus(reader.GetString(8)), publishedAt is not null, publishedAt, Utc(reader.GetDateTime(10)),
            Utc(reader.GetDateTime(11)))
        {
            Keywords = Keywords(reader, 12), CategoryId = NullableId(reader, 13), CategoryName = NullableString(reader, 14),
            CoverAlt = NullableString(reader, 15), AuthorName = NullableString(reader, 16)
        };
    }

    private static async Task<Dictionary<Guid, BlogImageRecord>> LoadImagesAsync(MySqlConnection connection, MySqlTransaction? transaction,
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, BlogImageRecord>();
        var distinct = ids.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinct.Length == 0) return result;
        await using var command = new MySqlCommand(
            $"""
            SELECT BIN_TO_UUID(id), storage_key, content_type, byte_size, width, height FROM blog_images
            WHERE id IN ({string.Join(',', distinct.Select((_, index) => $"UUID_TO_BIN(@id{index})"))});
            """, connection, transaction);
        for (var index = 0; index < distinct.Length; index++) command.Parameters.AddWithValue($"@id{index}", distinct[index].ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var record = new BlogImageRecord(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture));
            result[record.ImageId] = record;
        }
        return result;
    }

    private Task<MySqlConnection> OpenAdminAsync(CancellationToken cancellationToken)
        => BlogCmsSchema.OpenAdminAsync(database, cancellationToken);

    /// <summary>对外读取的连接；未迁移时返回空（视同没有文章）。</summary>
    private async Task<MySqlConnection?> OpenPublicAsync(CancellationToken cancellationToken)
    {
        var connection = database.CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (await BlogCmsSchema.HasBaseAsync(database, connection, cancellationToken)) return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return null;
    }

    // Assignment and publication serialize with category renames/deletes on the same parent row.
    private static async Task RequireCategoryAsync(MySqlConnection connection, MySqlTransaction transaction, Guid? id,
        CancellationToken cancellationToken)
    {
        if (!id.HasValue) return;
        await using var command = new MySqlCommand("SELECT 1 FROM blog_categories WHERE id = UUID_TO_BIN(@id) FOR SHARE;",
            connection, transaction);
        command.Parameters.AddWithValue("@id", id.Value.ToString());
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new CollectorStoreException(BlogArticleRules.CategoryNotFoundCode, "所选文章分类不存在。", 400);
    }

    private static Guid? NullableId(MySqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : Guid.Parse(reader.GetString(ordinal));

    private static string[] Keywords(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(ordinal)) ?? [];

    private static void CheckVersion(BlogArticleView current, DateTimeOffset? expected)
    {
        if (expected is { } value && current.UpdatedAt.UtcTicks / 10 != value.UtcTicks / 10)
            throw new CollectorStoreException(BlogArticleRules.ConflictCode, "文章已被其他管理员修改，请刷新后重试。", 409);
    }

    private static ListCursor? ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<ListCursor>(Convert.FromBase64String(cursor));
            if (parsed is not null && parsed.Id != Guid.Empty && parsed.UpdatedTicks > 0) return parsed;
        }
        catch (Exception exception) when (exception is FormatException or JsonException) { }
        throw new CollectorStoreException("INVALID_CURSOR", "分页游标无效，请重新加载。", 400);
    }

    private static string StatusCode(BlogArticleStatus status) => status switch
    {
        BlogArticleStatus.Published => "published",
        BlogArticleStatus.Unpublished => "unpublished",
        _ => "draft",
    };

    private static BlogArticleStatus ParseStatus(string value) => value switch
    {
        "published" => BlogArticleStatus.Published,
        "unpublished" => BlogArticleStatus.Unpublished,
        _ => BlogArticleStatus.Draft,
    };

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? NullableString(MySqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static CollectorStoreException NotFound() => new(BlogArticleRules.NotFoundCode, "文章不存在。", 404);
    private static CollectorStoreException SlugTaken() => new(BlogArticleRules.SlugTakenCode, "slug 已被其他文章使用。", 409);
    private static CollectorStoreException Invalid(string message) => new(BlogArticleRules.InvalidCode, message, 400);
}
