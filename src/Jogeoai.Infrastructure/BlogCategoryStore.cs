using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>官网文章分类存储；修改与删除在分类行锁内检查版本及引用。</summary>
public sealed class BlogCategoryStore(MySqlDatabase database) : IBlogCategoryStore
{
    private const string CategorySelect = """
        SELECT BIN_TO_UUID(c.id), c.slug, c.name, c.description, c.seo_title, c.sort_order, c.is_visible,
            c.created_at, c.updated_at,
            (SELECT COUNT(*) FROM blog_articles a WHERE a.category_id = c.id),
            (SELECT COUNT(*) FROM blog_articles a WHERE a.category_id = c.id AND a.status = 'published')
        FROM blog_categories c
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlogCategoryView>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await BlogCmsSchema.OpenAdminAsync(database, cancellationToken);
        await using var command = new MySqlCommand(CategorySelect + " ORDER BY c.sort_order, c.name;", connection);
        var rows = new List<BlogCategoryView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(Read(reader));
        return rows;
    }

    /// <inheritdoc />
    public Task<BlogCategoryView> CreateAsync(BlogCategorySaveRequest request, Guid actor, CancellationToken cancellationToken = default)
        => SaveAsync(null, request, actor, cancellationToken);

    /// <inheritdoc />
    public Task<BlogCategoryView> UpdateAsync(Guid id, BlogCategorySaveRequest request, Guid actor, CancellationToken cancellationToken = default)
        => SaveAsync(id, request, actor, cancellationToken);

    private async Task<BlogCategoryView> SaveAsync(Guid? existingId, BlogCategorySaveRequest request, Guid actor, CancellationToken ct)
    {
        await using var connection = await BlogCmsSchema.OpenAdminAsync(database, ct);
        var input = Validate(request);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var id = existingId ?? Guid.NewGuid();
        if (existingId.HasValue)
        {
            var current = await ReadAsync(connection, transaction, id, lockRow: true, ct);
            if (input.ExpectedUpdatedAt is { } expected && expected.UtcTicks / 10 != current.UpdatedAt.UtcTicks / 10)
                throw new CollectorStoreException(BlogArticleRules.CategoryConflictCode, "分类已被修改，请刷新后重试。", 409);
            if (current.SlugLocked && current.Slug != input.Slug)
                throw new CollectorStoreException(BlogArticleRules.CategorySlugLockedCode, "分类内已有已发布文章，不能修改 slug。", 409);
        }
        const string insert = """
            INSERT INTO blog_categories (id, slug, name, description, seo_title, sort_order, is_visible, created_at, updated_at, created_by, updated_by)
            VALUES (UUID_TO_BIN(@id), @slug, @name, @desc, @seo, @sort, @visible, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UUID_TO_BIN(@actor), UUID_TO_BIN(@actor));
            """;
        const string update = """
            UPDATE blog_categories SET slug = @slug, name = @name, description = @desc, seo_title = @seo,
                sort_order = @sort, is_visible = @visible, updated_by = UUID_TO_BIN(@actor),
                updated_at = GREATEST(UTC_TIMESTAMP(6), updated_at + INTERVAL 1 MICROSECOND)
            WHERE id = UUID_TO_BIN(@id);
            """;
        await using var command = new MySqlCommand(existingId.HasValue ? update : insert, connection, transaction);
        command.Parameters.AddWithValue("@id", id.ToString());
        command.Parameters.AddWithValue("@actor", actor.ToString());
        command.Parameters.AddWithValue("@slug", input.Slug);
        command.Parameters.AddWithValue("@name", input.Name);
        command.Parameters.AddWithValue("@desc", input.Description);
        command.Parameters.AddWithValue("@seo", (object?)input.SeoTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("@sort", input.SortOrder);
        command.Parameters.AddWithValue("@visible", input.IsVisible);
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (MySqlException ex) when (ex.Number == 1062 && ex.Message.Contains("uq_blog_categories_name", StringComparison.Ordinal))
        { throw new CollectorStoreException(BlogArticleRules.CategoryNameTakenCode, "分类名称已被使用。", 409); }
        catch (MySqlException ex) when (ex.Number == 1062 && ex.Message.Contains("uq_blog_categories_slug", StringComparison.Ordinal))
        { throw new CollectorStoreException(BlogArticleRules.CategorySlugTakenCode, "分类 slug 已被使用。", 409); }
        var saved = await ReadAsync(connection, transaction, id, lockRow: false, ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    /// <inheritdoc />
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await BlogCmsSchema.OpenAdminAsync(database, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var current = await ReadAsync(connection, transaction, id, lockRow: true, cancellationToken);
        if (current.ArticleCount != 0) throw InUse();
        await using var command = new MySqlCommand("DELETE FROM blog_categories WHERE id = UUID_TO_BIN(@id);", connection, transaction);
        command.Parameters.AddWithValue("@id", id.ToString());
        try { await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (MySqlException ex) when (ex.Number == 1451) { throw InUse(); }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<BlogCategoryView> ReadAsync(MySqlConnection connection, MySqlTransaction transaction, Guid id,
        bool lockRow, CancellationToken ct)
    {
        // Acquire the parent lock first. The following READ COMMITTED counts then see any article writer that just released it.
        if (lockRow)
        {
            await using var acquire = new MySqlCommand("SELECT 1 FROM blog_categories WHERE id = UUID_TO_BIN(@id) FOR UPDATE;",
                connection, transaction);
            acquire.Parameters.AddWithValue("@id", id.ToString());
            if (await acquire.ExecuteScalarAsync(ct) is null) throw Missing();
        }
        await using var command = new MySqlCommand(CategorySelect + " WHERE c.id = UUID_TO_BIN(@id);", connection, transaction);
        command.Parameters.AddWithValue("@id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : throw Missing();
    }

    private static BlogCategoryView Read(MySqlDataReader reader)
    {
        var publishedCount = reader.GetInt32(10);
        return new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), reader.GetBoolean(6),
            reader.GetInt32(9), publishedCount, publishedCount > 0,
            new(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)), new(DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)));
    }

    private static BlogCategorySaveRequest Validate(BlogCategorySaveRequest request)
    {
        var slug = request.Slug?.Trim();
        if (!BlogArticleRules.IsValidSlug(slug)) throw Invalid("分类 slug 格式或长度不合法，或使用了保留词。");
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 30) throw Invalid("分类名称不能为空且不能超过 30 字。");
        var description = request.Description?.Trim() ?? string.Empty;
        if (description.Length > 160) throw Invalid("分类简介不能超过 160 字。");
        var seoTitle = string.IsNullOrWhiteSpace(request.SeoTitle) ? null : request.SeoTitle.Trim();
        if (seoTitle?.Length > BlogArticleRules.SeoTitleMax) throw Invalid("分类 SEO 标题不能超过 80 字。");
        return request with { Slug = slug!, Name = name, Description = description, SeoTitle = seoTitle };
    }

    private static CollectorStoreException Missing() => new(BlogArticleRules.CategoryNotFoundCode, "分类不存在。", 404);
    private static CollectorStoreException InUse() => new(BlogArticleRules.CategoryInUseCode, "分类已有文章引用，可隐藏该分类。", 409);
    private static CollectorStoreException Invalid(string message) => new(BlogArticleRules.InvalidCode, message, 400);
}
