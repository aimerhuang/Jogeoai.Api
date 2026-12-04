using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.WebUtilities;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class BlogStore
{
    /// <inheritdoc />
    public async Task<BlogVideoUploadResult> UploadVideoAsync(Stream content, long byteSize, int? width, int? height,
        int? durationSeconds, Guid actor, CancellationToken cancellationToken = default)
    {
        // 先确认迁移再接收对象，但不在写对象存储（最多 100 MB）期间占用数据库连接；插入时再取连接。
        await (await OpenAdminAsync(cancellationToken)).DisposeAsync();
        if (byteSize > BlogArticleRules.VideoMaxBytes) throw VideoTooLarge();
        if (byteSize < 1)
            throw new CollectorStoreException(BlogArticleRules.VideoInvalidCode, "请选择要上传的视频文件。", 400);
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || durationSeconds is <= 0 or > 86400)
            throw new CollectorStoreException(BlogArticleRules.VideoInvalidCode, "宽高须为 1 至 8192，时长须为 1 至 86400 秒。", 400);

        // IFormFile 通常提供已缓冲、可定位的文件切片；其他非定位源只在必要时溢写临时文件。
        await using var buffer = content.CanSeek ? null : new FileBufferingReadStream(content, 64 * 1024,
            BlogArticleRules.VideoMaxBytes + 65536L, Path.GetTempPath);
        var input = buffer ?? content;
        if (buffer is not null)
        {
            var chunk = new byte[65536];
            while (await buffer.ReadAsync(chunk, cancellationToken) > 0)
            {
                if (buffer.Length > BlogArticleRules.VideoMaxBytes) throw VideoTooLarge();
                if (buffer.Length > byteSize) throw VideoLengthMismatch();
            }
            buffer.Position = 0;
        }

        var start = input.Position;
        var available = input.Length - start;
        if (available > BlogArticleRules.VideoMaxBytes) throw VideoTooLarge();
        if (available != byteSize) throw VideoLengthMismatch();
        var contentType = await BlogVideoSniffer.DetectAsync(input, cancellationToken)
            ?? throw new CollectorStoreException(BlogArticleRules.VideoTypeUnsupportedCode, "只支持 MP4 或 WebM 视频。", 415);
        input.Position = start;
        var id = Guid.NewGuid();
        var key = BlogVideoKeys.For(id);
        await storage.PutAtAsync(key, input, cancellationToken);
        try
        {
            await using var connection = await OpenAdminAsync(cancellationToken);
            await using var insert = new MySqlCommand("""
                INSERT INTO blog_videos (id, storage_key, content_type, byte_size, width, height, duration_seconds, created_by, created_at)
                VALUES (UUID_TO_BIN(@id), @key, @type, @size, @width, @height, @duration, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6));
                """, connection);
            insert.Parameters.AddWithValue("@id", id.ToString());
            insert.Parameters.AddWithValue("@key", key);
            insert.Parameters.AddWithValue("@type", contentType);
            insert.Parameters.AddWithValue("@size", byteSize);
            insert.Parameters.AddWithValue("@width", width);
            insert.Parameters.AddWithValue("@height", height);
            insert.Parameters.AddWithValue("@duration", durationSeconds);
            insert.Parameters.AddWithValue("@actor", actor.ToString());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            try { await storage.DeleteAsync(key, CancellationToken.None); } catch { /* best effort compensation */ }
            throw;
        }
        return new BlogVideoUploadResult(id, BlogArticleRules.VideoUrl(id, contentType), contentType, byteSize, width, height, durationSeconds);
    }

    /// <inheritdoc />
    public async Task<BlogVideoRecord?> FindVideoAsync(Guid videoId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenPublicAsync(cancellationToken);
        if (connection is null || !await BlogCmsSchema.HasCmsAsync(database, connection, cancellationToken)) return null;
        var videos = await LoadVideosAsync(connection, null, [videoId], cancellationToken);
        return videos.GetValueOrDefault(videoId);
    }

    /// <inheritdoc />
    public Task<Stream?> OpenVideoAsync(BlogVideoRecord video, long offset, long length, CancellationToken cancellationToken = default)
        => BlogVideoKeys.For(video.VideoId) == video.StorageKey
            ? storage.OpenReadRangeAsync(video.StorageKey, offset, length, cancellationToken)
            : Task.FromResult<Stream?>(null);

    private static async Task<Dictionary<Guid, BlogVideoRecord>> LoadVideosAsync(MySqlConnection connection,
        MySqlTransaction? transaction, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, BlogVideoRecord>();
        if (ids.Count == 0) return result;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var values = new List<string>();
        foreach (var id in ids.Distinct())
        {
            var parameter = $"@id{values.Count}";
            command.Parameters.AddWithValue(parameter, id.ToString());
            values.Add($"UUID_TO_BIN({parameter})");
        }
        command.CommandText = $"""
            SELECT BIN_TO_UUID(id), storage_key, content_type, byte_size, width, height, duration_seconds
            FROM blog_videos WHERE id IN ({string.Join(", ", values)});
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = Guid.Parse(reader.GetString(0));
            result.Add(id, new BlogVideoRecord(id, reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6)));
        }
        return result;
    }

    private static CollectorStoreException VideoTooLarge() => new(BlogArticleRules.VideoTooLargeCode, "视频不能超过 100 MB。", 413);
    private static CollectorStoreException VideoLengthMismatch() => new(BlogArticleRules.VideoInvalidCode, "视频文件长度不一致。", 400);
}
