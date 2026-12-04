using System.Reflection;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Blog;
using Jogeoai.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Tests;

/// <summary>视频文件头、公开读取、Range 和 HEAD 的契约。</summary>
public sealed class BlogVideoTests
{
    [Fact]
    public async Task GeneratedMultipartContractRequiresOnlyTheVideoFile()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(BlogArticlesAdminController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(BlogArticlesAdminController).Assembly);
        builder.Services.AddOpenApi(options => options.AddOperationTransformer<BlogVideoUploadOperationTransformer>());
        await using var app = builder.Build();
        app.MapControllers();
        app.MapOpenApi();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
            var body = document.RootElement.GetProperty("paths").GetProperty("/api/v1/admin/blog-articles/videos")
                .GetProperty("post").GetProperty("requestBody");
            var form = body.GetProperty("content").GetProperty("multipart/form-data").GetProperty("schema");
            Assert.Equal("file", Assert.Single(form.GetProperty("required").EnumerateArray()).GetString());
            Assert.Contains("视频文件", body.GetProperty("description").GetString());
            foreach (var name in new[] { "file", "width", "height", "durationSeconds" })
                Assert.True(form.GetProperty("properties").TryGetProperty(name, out _), name);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task UploadEndpointMapsOversizedBodiesTo413AndRejectsNonAdministratorsFirst()
    {
        var adminId = Guid.NewGuid();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(BlogArticlesAdminController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(BlogArticlesAdminController).Assembly);
        var (blogStore, blogProxy) = McpStoreProxy.Create<IBlogStore>();
        var research = DispatchProxy.Create<IResearchStore, AdminByUserProxy>();
        ((AdminByUserProxy)(object)research).AdminId = adminId;
        builder.Services.AddSingleton(blogStore);
        builder.Services.AddSingleton(research);
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            var user = context.Request.Headers["X-Test-User"].ToString();
            if (user.Length > 0)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(user == "admin" ? adminId : Guid.NewGuid(), "ops@example.test", "Ops", "active", []), Guid.NewGuid(), "session");
            return next(context);
        });
        app.MapControllers();
        await app.StartAsync();
        try
        {
            var uri = new Uri(app.Urls.Single());
            var oversized = new byte[BlogArticleRules.GifMaxBytes + 2 * 1024 * 1024];
            await AssertUpload(uri, "admin", oversized, chunked: false, 413, BlogArticleRules.ImageTooLargeCode);
            await AssertUpload(uri, "admin", oversized, chunked: true, 413, BlogArticleRules.ImageTooLargeCode);
            // 非管理员与未登录同样带着 12 MB 请求体，授权过滤器无需读完请求体就返回。
            await AssertUpload(uri, "member", oversized, chunked: false, 403, "ADMIN_REQUIRED");
            await AssertUpload(uri, "member", oversized, chunked: true, 403, "ADMIN_REQUIRED");
            await AssertUpload(uri, "", oversized, chunked: true, 401, "AUTHENTICATION_REQUIRED");
            Assert.Empty(blogProxy.Calls);
        }
        finally { await app.StopAsync(); }

        // HttpClient 在服务端提前响应、随后重置连接时会抛出写入异常，因此直接用套接字边写边读响应。
        static async Task AssertUpload(Uri uri, string user, byte[] bytes, bool chunked, int status, string code)
        {
            const string boundary = "blog-upload-limit-test";
            var head = System.Text.Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"big.gif\"\r\n" +
                "Content-Type: image/gif\r\n\r\n");
            var tail = System.Text.Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
            var request = $"POST /api/v1/admin/blog-articles/images HTTP/1.1\r\nHost: {uri.Authority}\r\n" +
                $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
                (user.Length > 0 ? $"X-Test-User: {user}\r\n" : "") +
                (chunked ? "Transfer-Encoding: chunked\r\n" : $"Content-Length: {head.Length + bytes.Length + tail.Length}\r\n") + "\r\n";
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(uri.Host, uri.Port);
            var stream = tcp.GetStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var writer = Task.Run(async () =>
            {
                try
                {
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request), timeout.Token);
                    var body = new byte[head.Length + bytes.Length + tail.Length];
                    head.CopyTo(body, 0); bytes.CopyTo(body, head.Length); tail.CopyTo(body, head.Length + bytes.Length);
                    for (var offset = 0; offset < body.Length; offset += 64 * 1024)
                    {
                        var size = Math.Min(64 * 1024, body.Length - offset);
                        if (chunked) await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"{size:x}\r\n"), timeout.Token);
                        await stream.WriteAsync(body.AsMemory(offset, size), timeout.Token);
                        if (chunked) await stream.WriteAsync("\r\n"u8.ToArray(), timeout.Token);
                    }
                    if (chunked) await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), timeout.Token);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException) { }
            });
            var response = new System.Text.StringBuilder();
            var buffer = new byte[8192];
            var expected = $"\"code\":\"{code}\"";
            while (!response.ToString().Contains(expected))
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                response.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
            }
            tcp.Close();
            await writer;
            var text = response.ToString();
            Assert.StartsWith($"HTTP/1.1 {status} ", text);
            Assert.Contains(expected, text);
        }
    }

    public class AdminByUserProxy : DispatchProxy
    {
        public Guid AdminId { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IResearchStore.IsSystemAdministratorAsync) => Task.FromResult(args![0] is Guid id && id == AdminId),
            _ => throw new InvalidOperationException($"Unexpected research store call: {targetMethod?.Name}"),
        };
    }

    [Fact]
    public async Task DetectsMp4AndWebmByContainerHeaders()
    {
        Assert.Equal("video/mp4", await Detect([0, 0, 0, 20, .. "ftyp"u8, .. "isom"u8, 0, 0, 2, 0, .. "isom"u8]));
        Assert.Equal("video/mp4", await Detect([0, 0, 0, 24, .. "ftyp"u8, .. "XAVC"u8, 0, 0, 0, 0, .. "XAVC"u8, .. "mp42"u8]));
        // ftyp 也被 HEIC、AVIF、QuickTime 使用；盒长度越过文件末尾或不足 16 字节同样拒绝。
        Assert.Null(await Detect([0, 0, 0, 24, .. "ftyp"u8, .. "heic"u8, 0, 0, 0, 0, .. "mif1"u8, .. "isom"u8]));
        Assert.Null(await Detect([0, 0, 0, 24, .. "ftyp"u8, .. "avif"u8, 0, 0, 0, 0, .. "avif"u8, .. "mif1"u8]));
        Assert.Null(await Detect([0, 0, 0, 20, .. "ftyp"u8, .. "qt  "u8, 0, 0, 2, 0, .. "qt  "u8]));
        Assert.Null(await Detect([0, 0, 0, 20, .. "ftyp"u8, .. "3gp4"u8, 0, 0, 2, 0, .. "3gp4"u8]));
        Assert.Null(await Detect([0, 0, 0, 64, .. "ftyp"u8, .. "isom"u8, 0, 0, 2, 0, .. "isom"u8]));
        Assert.Null(await Detect([0, 0, 0, 12, .. "ftyp"u8, .. "isom"u8]));
        Assert.Equal("video/webm", await Detect([0x1a, 0x45, 0xdf, 0xa3, 0x8b,
            0x42, 0x86, 0x81, 1, 0x42, 0x82, 0x84, .. "webm"u8]));
        Assert.Null(await Detect([0x1a, 0x45, 0xdf, 0xa3, 0x8b, 0x42, 0x82, 0x88, .. "matroska"u8]));
        Assert.Null(await Detect([0x1a, 0x45, 0xdf, 0xa3, 0x80, 0x42, 0x82, 0x84, .. "webm"u8]));
        Assert.Null(await Detect("fake.webm"u8.ToArray()));

        // 4096 字节的 Void 在 DocType 之前，头部跨过首个读取缓冲。
        Assert.Equal("video/webm", await Detect([0x1a, 0x45, 0xdf, 0xa3, 0x50, 0x0a, 0xec, 0x50, 0x00,
            .. new byte[4096], 0x42, 0x82, 0x84, .. "webm"u8]));

        static async Task<string?> Detect(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return await BlogVideoSniffer.DetectAsync(stream);
        }
    }

    [Theory]
    [InlineData("bytes=0-2", 0, 3, 206)]
    [InlineData("bytes=1-", 1, 4, 206)]
    [InlineData("bytes=-2", 3, 2, 206)]
    [InlineData("bytes=3-99", 3, 2, 206)]
    [InlineData("bytes=-99", 0, 5, 206)]
    [InlineData("bytes=0-0,3-4", 0, 5, 200)]
    [InlineData("", 0, 5, 200)]
    public async Task RequestsOnlySelectedObjectBytes(string range, long offset, long length, int status)
    {
        var (controller, proxy, video) = Controller("GET", range);
        proxy.Handlers[nameof(IBlogStore.OpenVideoAsync)] = args =>
        {
            Assert.Equal(video, args[0]);
            Assert.Equal(offset, args[1]);
            Assert.Equal(length, args[2]);
            return Task.FromResult<Stream?>(Stream.Null);
        };
        var file = Assert.IsType<FileStreamResult>(await controller.Video($"{video.VideoId:N}.mp4", default));
        Assert.Equal("video/mp4", file.ContentType);
        Assert.Equal(status, controller.Response.StatusCode);
        Assert.Equal(length, controller.Response.ContentLength);
        var headers = controller.Response.Headers;
        Assert.Equal("bytes", headers.AcceptRanges);
        Assert.Contains("immutable", headers.CacheControl.ToString());
        Assert.Equal("nosniff", headers["X-Content-Type-Options"]);
        Assert.Contains("sandbox", headers["Content-Security-Policy"].ToString());
        Assert.Equal(status == 206 ? $"bytes {offset}-{offset + length - 1}/5" : "", headers.ContentRange.ToString());
    }

    [Theory]
    [InlineData("bytes=5-100")]
    [InlineData("bytes=-0")]
    public async Task UnsatisfiableRangesDoNotOpenStorage(string range)
    {
        var (controller, _, video) = Controller("GET", range);
        Assert.Equal(416, Assert.IsType<StatusCodeResult>(await controller.Video($"{video.VideoId:N}.mp4", default)).StatusCode);
        Assert.Equal("bytes */5", controller.Response.Headers.ContentRange);
    }

    [Fact]
    public async Task HeadDoesNotDownloadTheVideoAndWrongExtensionIsMissing()
    {
        var (controller, _, video) = Controller("HEAD", "");
        Assert.IsType<EmptyResult>(await controller.Video($"{video.VideoId:N}.mp4", default));
        Assert.Equal(5L, controller.Response.ContentLength);
        Assert.Equal("bytes", controller.Response.Headers.AcceptRanges);
        Assert.IsType<NotFoundResult>(await controller.Video($"{video.VideoId:N}.webm", default));
    }

    private static (BlogVideoController, McpStoreProxy, BlogVideoRecord) Controller(string method, string range)
    {
        var (store, proxy) = McpStoreProxy.Create<IBlogStore>();
        var id = Guid.NewGuid();
        var video = new BlogVideoRecord(id, BlogVideoKeys.For(id), "video/mp4", 5, null, null, null);
        proxy.Handlers[nameof(IBlogStore.FindVideoAsync)] = _ => Task.FromResult<BlogVideoRecord?>(video);
        var controller = new BlogVideoController(store) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        controller.Request.Method = method;
        controller.Request.Headers.Range = range;
        return (controller, proxy, video);
    }
}
