using System.Net.Http.Headers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>匿名读取官网文章上传的视频，支持单段字节范围与长缓存。</summary>
/// <param name="store">文章媒体存储。</param>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class BlogVideoController(IBlogStore store) : ControllerBase
{
    /// <summary>按文件名读取视频。GET 支持单段 Range；HEAD 返回完整视频的响应头。</summary>
    /// <param name="file">视频标识与实际扩展名，例如 32 位标识加 .mp4。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("/blog/videos/{file}")]
    [HttpHead("/blog/videos/{file}")]
    public async Task<IActionResult> Video(string file, CancellationToken cancellationToken)
    {
        if (BlogArticleRules.ParseVideoFile(file) is not { } parsed) return VideoNotFound();
        var video = await store.FindVideoAsync(parsed.VideoId, cancellationToken);
        if (video is null || BlogArticleRules.VideoExtension(video.ContentType) != parsed.Extension) return VideoNotFound();
        var head = HttpMethods.IsHead(Request.Method);
        var range = head ? null : SingleRange(Request.Headers.Range.ToString());
        var size = video.ByteSize;
        long start = 0, end = size - 1;
        if (range is not null)
        {
            start = range.From ?? Math.Max(0, size - range.To!.Value);
            end = range.From.HasValue && range.To.HasValue ? Math.Min(range.To.Value, size - 1) : size - 1;
            if (start > end)
            {
                Response.Headers.AcceptRanges = "bytes";
                Response.Headers.ContentRange = $"bytes */{size}";
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }
        }

        var length = end - start + 1;
        var stream = head ? null : await store.OpenVideoAsync(video, start, length, cancellationToken);
        if (!head && stream is null) return VideoNotFound();
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        Response.ContentType = video.ContentType;
        Response.ContentLength = length;
        if (range is not null)
        {
            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers.ContentRange = $"bytes {start}-{end}/{size}";
        }
        return head ? new EmptyResult() : File(stream!, video.ContentType);
    }

    private static RangeItemHeaderValue? SingleRange(string header)
    {
        if (RangeHeaderValue.TryParse(header, out var value)
            && value.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && value.Ranges.Count == 1)
            return value.Ranges.First();
        return null;
    }

    private IActionResult VideoNotFound()
    {
        Response.Headers.CacheControl = "public, max-age=60";
        return NotFound();
    }
}
