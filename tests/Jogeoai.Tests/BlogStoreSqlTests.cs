using System.Collections.Concurrent;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 061 与 065、库名 jogeoai_blog_*）上的官网文章读写：新建草稿 → 保存 → 发布 → 下线的状态流转，slug 唯一与发布后锁定，
/// 草稿与下线文章不出现在对外列表、sitemap 与首页接口，删除只限草稿，图片上传与正文图片宽高。对象存储用内存桩。
/// blog_articles 是全局表：每个用例使用随机 slug，只断言自己的文章。未配置 JOGEOAI_BLOG_TEST_CONNECTION 时跳过；用例保留其测试行。
/// </summary>
public sealed class BlogStoreSqlTests
{
    // 1×1 PNG.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_BLOG_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_blog_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        return connectionString;
    }

    [BlogMySqlFact]
    public async Task DraftPublishUnpublishLifecycleControlsPublicVisibility()
    {
        var storage = new MemoryStorage();
        var store = new BlogStore(new MySqlDatabase(ConnectionString()), storage);
        var actor = Guid.NewGuid();
        var slug = Slug();

        var image = await store.UploadImageAsync(Png, actor);
        Assert.Equal($"/blog/images/{image.ImageId:N}.png", image.Url);
        Assert.Equal((1, 1), (image.Width, image.Height));
        Assert.Single(storage.Objects.Keys, key => key == BlogImageKeys.For(image.ImageId));

        var draft = await store.CreateAsync(new BlogArticleSaveRequest(slug, "标题", "", null, null, null, "# 一级\n\n正文"), actor);
        Assert.Equal(BlogArticleStatus.Draft, draft.Status);
        Assert.False(draft.SlugLocked);
        await AssertHiddenAsync(store, slug);

        // Publishing needs a summary and a body.
        var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() => store.PublishAsync(draft.Id, null, actor));
        Assert.Equal(BlogArticleRules.InvalidCode, invalid.Code);

        // Stale version → 409; the slug may still change before the first publish.
        var stale = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdateAsync(draft.Id,
            new BlogArticleSaveRequest(slug, "标题", "摘要", null, null, null, "x", draft.UpdatedAt.AddSeconds(-1)), actor));
        Assert.Equal(BlogArticleRules.ConflictCode, stale.Code);
        var saved = await store.UpdateAsync(draft.Id, new BlogArticleSaveRequest(slug, "标题", "摘要", "SEO", null, image.Url,
            $"# 一级\n\n正文\n\n![图]({image.Url})", draft.UpdatedAt), actor);
        Assert.Equal(image.Url, saved.CoverImageUrl);

        var published = await store.PublishAsync(saved.Id, saved.UpdatedAt, actor);
        Assert.Equal(BlogArticleStatus.Published, published.Status);
        Assert.True(published.SlugLocked);
        var firstPublishedAt = published.PublishedAt;

        var page = await store.FindPublishedAsync(slug);
        Assert.NotNull(page);
        Assert.Contains("<h2>一级</h2>", page.BodyHtml);
        Assert.Contains("width=\"1\" height=\"1\" loading=\"lazy\"", page.BodyHtml);
        Assert.Equal((1, 1), (page.CoverWidth, page.CoverHeight));
        Assert.Contains(await store.ListSitemapAsync(), entry => entry.Slug == slug);
        Assert.Contains(await store.ListLatestAsync(12), item => item.Slug == slug);
        Assert.DoesNotContain(await store.ListLatestAsync(12, slug), item => item.Slug == slug);

        // After the first publish the slug is locked and the article can no longer be deleted.
        var locked = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdateAsync(saved.Id,
            new BlogArticleSaveRequest(slug + "-x", "标题", "摘要", null, null, null, "正文"), actor));
        Assert.Equal(BlogArticleRules.SlugLockedCode, locked.Code);
        Assert.Equal(BlogArticleRules.InvalidStateCode,
            (await Assert.ThrowsAsync<CollectorStoreException>(() => store.DeleteAsync(saved.Id))).Code);

        var offline = await store.UnpublishAsync(saved.Id, null, actor);
        Assert.Equal(BlogArticleStatus.Unpublished, offline.Status);
        await AssertHiddenAsync(store, slug);

        var again = await store.PublishAsync(saved.Id, null, actor);
        Assert.Equal(firstPublishedAt, again.PublishedAt);
        Assert.NotNull(await store.FindPublishedAsync(slug));
        await store.UnpublishAsync(saved.Id, null, actor);
    }

    [BlogMySqlFact]
    public async Task SlugIsUniqueDraftsDeleteAndListPagesByCursor()
    {
        var store = new BlogStore(new MySqlDatabase(ConnectionString()), new MemoryStorage());
        var actor = Guid.NewGuid();
        var slug = Slug();
        var first = await store.CreateAsync(new BlogArticleSaveRequest(slug, "一", null, null, null, null, null), actor);
        Assert.Equal(BlogArticleRules.SlugTakenCode, (await Assert.ThrowsAsync<CollectorStoreException>(() =>
            store.CreateAsync(new BlogArticleSaveRequest(slug, "二", null, null, null, null, null), actor))).Code);
        Assert.Equal(BlogArticleRules.ImageSourceInvalidCode, (await Assert.ThrowsAsync<CollectorStoreException>(() =>
            store.CreateAsync(new BlogArticleSaveRequest(Slug(), "三", null, null, null, null, $"![x](/blog/images/{Guid.NewGuid():N}.png)"), actor))).Code);
        Assert.Equal(BlogArticleRules.InvalidStateCode, (await Assert.ThrowsAsync<CollectorStoreException>(() =>
            store.UnpublishAsync(first.Id, null, actor))).Code);

        var second = await store.CreateAsync(new BlogArticleSaveRequest(Slug(), "二", null, null, null, null, null), actor);
        var drafts = await store.ListAsync(BlogArticleStatus.Draft, null, 1);
        Assert.Single(drafts.Items);
        Assert.Equal(second.Id, drafts.Items[0].Id);
        Assert.NotNull(drafts.NextCursor);
        var next = await store.ListAsync(BlogArticleStatus.Draft, drafts.NextCursor, 1);
        Assert.Equal(first.Id, Assert.Single(next.Items).Id);
        Assert.DoesNotContain((await store.ListAsync(BlogArticleStatus.Published, null, 100)).Items, i => i.Id == first.Id);

        await store.DeleteAsync(first.Id);
        await store.DeleteAsync(second.Id);
        Assert.Equal(BlogArticleRules.NotFoundCode, (await Assert.ThrowsAsync<CollectorStoreException>(() => store.GetAsync(first.Id))).Code);
    }

    [BlogMySqlFact]
    public async Task CategoryLifecycleAndArticleMetadataRespectPublicVisibility()
    {
        var database = new MySqlDatabase(ConnectionString());
        var categories = new BlogCategoryStore(database);
        var store = new BlogStore(database, new MemoryStorage());
        var actor = Guid.NewGuid();
        var initial = new BlogCategorySaveRequest(Slug(), Slug(), "测试简介", "搜索标题", 17);
        var category = await categories.CreateAsync(initial, actor);
        Assert.Null(await store.FindVisibleCategoryAsync(category.Slug));
        Assert.Equal(BlogArticleRules.CategorySlugTakenCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => categories.CreateAsync(initial with { Name = Slug() }, actor))).Code);
        Assert.Equal(BlogArticleRules.CategoryNameTakenCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => categories.CreateAsync(initial with { Slug = Slug(), Name = initial.Name.ToUpperInvariant() }, actor))).Code);

        var input = new BlogArticleSaveRequest(Slug(), "分类测试", "摘要", null, null, null, "正文",
            Keywords: [" Geo ", "GEO", "", " AI"], CoverAlt: " 封面 ", AuthorName: " 作者 ", CategoryId: category.Id);
        Assert.Equal(BlogArticleRules.CategoryNotFoundCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => store.CreateAsync(input with { CategoryId = Guid.NewGuid() }, actor))).Code);
        var draft = await store.CreateAsync(input, actor);
        Assert.Equal(new[] { "Geo", "AI" }, draft.Keywords);
        Assert.Equal(("封面", "作者", initial.Name), (draft.CoverAlt, draft.AuthorName, draft.CategoryName));
        Assert.Contains((await store.ListAsync(null, null, 10, categoryId: category.Id)).Items,
            article => article.Id == draft.Id && article.CategoryName == initial.Name);

        var inUse = await Assert.ThrowsAsync<CollectorStoreException>(() => categories.DeleteAsync(category.Id));
        Assert.Equal((409, BlogArticleRules.CategoryInUseCode), (inUse.StatusCode, inUse.Code));
        var changed = initial with { Slug = Slug(), ExpectedUpdatedAt = category.UpdatedAt };
        var renamed = await categories.UpdateAsync(category.Id, changed, actor);
        Assert.Equal(BlogArticleRules.CategoryConflictCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => categories.UpdateAsync(category.Id, changed, actor))).Code);

        await store.PublishAsync(draft.Id, draft.UpdatedAt, actor);
        var active = Assert.Single(await categories.ListAsync(), c => c.Id == category.Id);
        Assert.Equal((1, 1, true), (active.ArticleCount, active.PublishedCount, active.SlugLocked));
        Assert.Equal(BlogArticleRules.CategorySlugLockedCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => categories.UpdateAsync(category.Id, initial with { Slug = Slug() }, actor))).Code);
        Assert.Equal(renamed.Slug, (await store.FindVisibleCategoryAsync(renamed.Slug))!.Slug);
        var page = await store.ListByCategoryAsync(category.Id, 1, 12);
        Assert.Equal(draft.Slug, Assert.Single(page.Items).Slug);
        Assert.Empty((await store.ListByCategoryAsync(category.Id, 2, 12)).Items);
        var published = await store.FindPublishedAsync(draft.Slug);
        Assert.Equal((initial.Name, "作者"), (published!.CategoryName, published.AuthorName));

        await categories.UpdateAsync(category.Id, changed with { IsVisible = false, ExpectedUpdatedAt = renamed.UpdatedAt }, actor);
        Assert.DoesNotContain(await store.ListVisibleCategoriesAsync(), c => c.Id == category.Id);
        Assert.Null(await store.FindVisibleCategoryAsync(renamed.Slug));
        Assert.Empty((await store.ListByCategoryAsync(category.Id, 1, 12)).Items);
        Assert.Null((await store.FindPublishedAsync(draft.Slug))!.CategoryName);
        Assert.Null((await store.ListForFeedAsync(20)).First(r => r.Slug == draft.Slug).CategorySlug);
        var saved = await store.UpdateAsync(draft.Id, input with { CategoryId = null, Keywords = null, AuthorName = null, CoverAlt = null }, actor);
        Assert.Null(saved.CategoryId);
        Assert.Null(saved.CoverAlt);
        Assert.Null(saved.AuthorName);
        Assert.Empty(saved.Keywords);
        await categories.DeleteAsync(category.Id);
        Assert.Equal(BlogArticleRules.CategoryNotFoundCode, (await Assert.ThrowsAsync<CollectorStoreException>(
            () => categories.DeleteAsync(category.Id))).Code);
        await store.UnpublishAsync(draft.Id, saved.UpdatedAt, actor);
    }

    [BlogMySqlFact]
    public async Task GifAndVideoUploadRoundTripThroughStorageAndRenderedArticle()
    {
        var store = new BlogStore(new MySqlDatabase(ConnectionString()), new MemoryStorage());
        var actor = Guid.NewGuid();
        var imageBytes = new byte[9 * 1024 * 1024];
        "GIF89a"u8.CopyTo(imageBytes);
        var gif = await store.UploadImageAsync(imageBytes, actor);
        Assert.Equal("image/gif", gif.ContentType);
        Png.CopyTo(imageBytes, 0);
        var large = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UploadImageAsync(imageBytes, actor));
        Assert.Equal((413, BlogArticleRules.ImageTooLargeCode), (large.StatusCode, large.Code));

        byte[] mp4 = [0, 0, 0, 16, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6f, 0x6d, 0, 0, 0, 0];
        byte[] webm = [0x1A, 0x45, 0xDF, 0xA3, 0x87, 0x42, 0x82, 0x84, 0x77, 0x65, 0x62, 0x6D];
        var video = await store.UploadVideoAsync(new MemoryStream(mp4), mp4.Length, 640, 360, 5, actor);
        var second = await store.UploadVideoAsync(new MemoryStream(webm), webm.Length, null, null, null, actor);
        Assert.Equal("video/webm", second.ContentType);
        Assert.Equal("video/mp4", video.ContentType);
        var record = await store.FindVideoAsync(video.VideoId);
        Assert.NotNull(record);
        Assert.Equal((640, 360, 5), (record.Width, record.Height, record.DurationSeconds));
        await using var range = await store.OpenVideoAsync(record, 4, 4);
        Assert.NotNull(range);
        using var bytes = new MemoryStream();
        await range.CopyToAsync(bytes);
        Assert.Equal("ftyp"u8.ToArray(), bytes.ToArray());

        var block = $"::video{{src=\"{video.Url}\" poster=\"{gif.Url}\" title=\"演示\"}}";
        var input = new BlogArticleSaveRequest(Slug(), "视频测试", "摘要", null, null, gif.Url, block);
        var draft = await store.CreateAsync(input, actor);
        var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.UpdateAsync(draft.Id,
            input with { BodyMarkdown = $"::video{{src=\"/blog/videos/{Guid.NewGuid():N}.mp4\"}}" }, actor));
        Assert.Equal((400, BlogArticleRules.VideoInvalidCode), (missing.StatusCode, missing.Code));
        Assert.Equal(block, (await store.GetAsync(draft.Id)).BodyMarkdown);
        await store.PublishAsync(draft.Id, draft.UpdatedAt, actor);
        var detail = await store.FindPublishedAsync(draft.Slug);
        Assert.Contains("<video", detail!.BodyHtml);
        Assert.Equal(5, detail.Videos![video.VideoId].DurationSeconds);
        Assert.Equal(gif.ByteSize, detail.CoverByteSize);
        await store.UnpublishAsync(draft.Id, null, actor);
    }

    private static async Task AssertHiddenAsync(IBlogStore store, string slug)
    {
        Assert.Null(await store.FindPublishedAsync(slug));
        Assert.DoesNotContain(await store.ListSitemapAsync(), entry => entry.Slug == slug);
        Assert.DoesNotContain(await store.ListLatestAsync(12), item => item.Slug == slug);
        var all = await store.ListPublishedAsync(1, 100);
        Assert.DoesNotContain(all.Items, item => item.Slug == slug);
    }

    private static string Slug() => "t-" + Guid.NewGuid().ToString("N")[..12];

    private sealed class MemoryStorage : IObjectStorage
    {
        internal ConcurrentDictionary<string, byte[]> Objects { get; } = new();
        public Task<string> PutAsync(Guid tenantId, Guid versionId, Stream content, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public async Task PutAtAsync(string objectKey, Stream content, CancellationToken cancellationToken = default)
        {
            Assert.True(ServerObjectKeys.IsValid(objectKey));
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            Objects[objectKey] = buffer.ToArray();
        }
        public Task<Stream?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(Objects.TryGetValue(objectKey, out var value) ? new MemoryStream(value) : null);
        public Task<Stream?> OpenReadRangeAsync(string objectKey, long offset, long length, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(Objects.TryGetValue(objectKey, out var value)
                ? new MemoryStream(value, checked((int)offset), checked((int)length), writable: false) : null);
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Objects.TryRemove(objectKey, out _);
            return Task.CompletedTask;
        }
    }
}

public sealed class BlogMySqlFactAttribute : FactAttribute
{
    public BlogMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_BLOG_TEST_CONNECTION")))
            Skip = "需提供已执行 061 与 065 的独立测试库 JOGEOAI_BLOG_TEST_CONNECTION（库名 jogeoai_blog_*）。";
    }
}
