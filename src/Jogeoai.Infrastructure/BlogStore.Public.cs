using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class BlogStore
{
    private const string VisibleCategoryJoin = "LEFT JOIN blog_categories c ON c.id = a.category_id AND c.is_visible = 1";
    private const string CategoryFilter = "AND c.id = UUID_TO_BIN(@category)";

    /// <inheritdoc />
    public Task<IReadOnlyList<BlogPublishedArticle>> ListLatestAsync(int limit, string? excludeSlug = null,
        CancellationToken cancellationToken = default)
        => ListRecentAsync(Math.Clamp(limit, 1, BlogArticleRules.LatestLimitMax), excludeSlug, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<BlogPublishedArticle>> ListForFeedAsync(int limit, CancellationToken cancellationToken = default)
        => ListRecentAsync(Math.Clamp(limit, 1, 200), null, cancellationToken);

    private async Task<IReadOnlyList<BlogPublishedArticle>> ListRecentAsync(int limit, string? excludeSlug,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null) return [];
        var cms = await BlogCmsSchema.HasCmsAsync(database, connection, cancellationToken);
        return await ReadPublishedAsync(connection, cms, "AND a.slug <> @exclude", [("@exclude", excludeSlug ?? string.Empty)],
            limit, 0, withBody: false, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BlogPublishedPage> ListPublishedAsync(int page, int pageSize, CancellationToken cancellationToken = default)
        => ListPublishedPageAsync(null, page, pageSize, cancellationToken);

    /// <inheritdoc />
    public Task<BlogPublishedPage> ListByCategoryAsync(Guid categoryId, int page, int pageSize, CancellationToken cancellationToken = default)
        => ListPublishedPageAsync(categoryId, page, pageSize, cancellationToken);

    private async Task<BlogPublishedPage> ListPublishedPageAsync(Guid? categoryId, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, BlogArticleRules.ListLimitMax);
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null) return new([], 0);
        var cms = await BlogCmsSchema.HasCmsAsync(database, connection, cancellationToken);
        if (categoryId.HasValue && !cms) return new([], 0);
        var filter = categoryId.HasValue ? CategoryFilter : string.Empty;
        (string Name, string Value)[] parameters = categoryId.HasValue ? [("@category", categoryId.Value.ToString())] : [];
        int total;
        await using (var count = new MySqlCommand($"""
            SELECT COUNT(*) FROM blog_articles a {(categoryId.HasValue ? VisibleCategoryJoin : string.Empty)}
            WHERE a.status = 'published' {filter};
            """, connection))
        {
            foreach (var (name, value) in parameters) count.Parameters.AddWithValue(name, value);
            total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        if ((long)(page - 1) * pageSize >= total) return new([], total);
        var items = await ReadPublishedAsync(connection, cms, filter, parameters, pageSize, (page - 1) * pageSize,
            withBody: false, cancellationToken);
        return new(items, total);
    }

    /// <inheritdoc />
    public async Task<BlogPublishedArticle?> FindPublishedAsync(string slug, CancellationToken cancellationToken = default)
    {
        // 061 allowed category and videos as article slugs; those rows block deployment of 065.
        if (!BlogArticleRules.IsValidSlug(slug) && slug is not ("category" or "videos")) return null;
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null) return null;
        var cms = await BlogCmsSchema.HasCmsAsync(database, connection, cancellationToken);
        var rows = await ReadPublishedAsync(connection, cms, "AND a.slug = @slug", [("@slug", slug)], 1, 0,
            withBody: true, cancellationToken);
        var row = rows.FirstOrDefault();
        if (!cms || row is null) return row;
        var ids = BlogMarkdown.PublishedVideoIds(row.BodyMarkdown, row.BodyHtml);
        return row with { Videos = await LoadVideosAsync(connection, null, ids, cancellationToken) };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<BlogVisibleCategory>> ListVisibleCategoriesAsync(CancellationToken cancellationToken = default)
        => ReadVisibleCategoriesAsync(null, cancellationToken);

    /// <inheritdoc />
    public async Task<BlogVisibleCategory?> FindVisibleCategoryAsync(string slug, CancellationToken cancellationToken = default)
    {
        if (!BlogArticleRules.IsValidSlug(slug)) return null;
        return (await ReadVisibleCategoriesAsync(slug, cancellationToken)).FirstOrDefault();
    }

    private async Task<IReadOnlyList<BlogVisibleCategory>> ReadVisibleCategoriesAsync(string? slug, CancellationToken cancellationToken)
    {
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null || !await BlogCmsSchema.HasCmsAsync(database, connection, cancellationToken)) return [];
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(c.id), c.slug, c.name, c.description, c.seo_title, MAX(a.updated_at)
            FROM blog_categories c JOIN blog_articles a ON a.category_id = c.id AND a.status = 'published'
            WHERE c.is_visible = 1 {(slug is null ? string.Empty : "AND c.slug = @slug")}
            GROUP BY c.id ORDER BY c.sort_order, c.name;
            """, connection);
        if (slug is not null) command.Parameters.AddWithValue("@slug", slug);
        var rows = new List<BlogVisibleCategory>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new BlogVisibleCategory(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), NullableString(reader, 4), Utc(reader.GetDateTime(5))));
        return rows;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlogSitemapEntry>> ListSitemapAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null) return [];
        await using var command = new MySqlCommand(
            "SELECT slug, updated_at FROM blog_articles WHERE status = 'published' ORDER BY published_at DESC, id DESC LIMIT 50000;",
            connection);
        var entries = new List<BlogSitemapEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            entries.Add(new BlogSitemapEntry(reader.GetString(0), Utc(reader.GetDateTime(1))));
        return entries;
    }

    private static async Task<IReadOnlyList<BlogPublishedArticle>> ReadPublishedAsync(MySqlConnection connection, bool cms,
        string filter, (string Name, string Value)[] parameters, int limit, int offset, bool withBody, CancellationToken cancellationToken)
    {
        var cmsColumns = cms ? "a.keywords, c.slug, c.name, a.cover_alt, a.author_name" : "NULL, NULL, NULL, NULL, NULL";
        await using var command = new MySqlCommand($"""
            SELECT a.slug, a.title, a.summary, a.seo_title, a.seo_description, a.cover_image_url,
                {(withBody ? "a.body_html, a.body_markdown" : "'', ''")}, a.published_at, a.updated_at, {cmsColumns}
            FROM blog_articles a {(cms ? VisibleCategoryJoin : string.Empty)} WHERE a.status = 'published' {filter}
            ORDER BY a.published_at DESC, a.id DESC LIMIT @limit OFFSET @offset;
            """, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("@limit", limit);
        command.Parameters.AddWithValue("@offset", offset);
        var rows = new List<BlogPublishedArticle>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new BlogPublishedArticle(reader.GetString(0), reader.GetString(1), reader.GetString(2), NullableString(reader, 3),
                    NullableString(reader, 4), NullableString(reader, 5), null, null, reader.GetString(6),
                    Utc(reader.GetDateTime(8)), Utc(reader.GetDateTime(9)))
                {
                    BodyMarkdown = reader.GetString(7), Keywords = Keywords(reader, 10), CategorySlug = NullableString(reader, 11),
                    CategoryName = NullableString(reader, 12), CoverAlt = NullableString(reader, 13), AuthorName = NullableString(reader, 14)
                });
        var covers = rows.Select(row => BlogArticleRules.ImageIdFromUrl(row.CoverImageUrl)).OfType<Guid>().Distinct().ToArray();
        if (covers.Length == 0) return rows;
        var images = await LoadImagesAsync(connection, null, covers, cancellationToken);
        return rows.Select(row =>
        {
            if (BlogArticleRules.ImageIdFromUrl(row.CoverImageUrl) is not { } coverId) return row;
            return images.TryGetValue(coverId, out var image)
                ? row with { CoverImageUrl = BlogArticleRules.ImageUrl(image.ImageId, image.ContentType),
                    CoverWidth = image.Width, CoverHeight = image.Height, CoverByteSize = image.ByteSize, CoverContentType = image.ContentType }
                : row with { CoverImageUrl = null };
        }).ToArray();
    }
}
