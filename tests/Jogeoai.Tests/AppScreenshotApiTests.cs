using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using static Jogeoai.Tests.AppScreenshotRulesTests;

namespace Jogeoai.Tests;

/// <summary>
/// 内存对象存储：与本地实现一样，已存在的键不能直接覆盖（PutAtAsync 抛 IOException），只接受服务端生成的对象键。
/// <see cref="FailWrites"/> 为真时写入抛 IOException（模拟存储不可用）。
/// </summary>
internal sealed class MemoryObjectStorage : IObjectStorage
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public int Puts;
    public int Reads;
    public bool FailWrites { get; set; }

    public Task<string> PutAsync(Guid tenantId, Guid versionId, Stream content, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Knowledge objects are not used here.");

    public async Task PutAtAsync(string objectKey, Stream content, CancellationToken cancellationToken = default)
    {
        if (!ServerObjectKeys.IsValid(objectKey)) throw new InvalidOperationException("Invalid object key.");
        if (FailWrites) throw new IOException("simulated storage failure");
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        if (!Objects.TryAdd(objectKey, buffer.ToArray())) throw new IOException("The object already exists.");
        Interlocked.Increment(ref Puts);
    }

    public Task<Stream?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Reads);
        return Task.FromResult<Stream?>(Objects.TryGetValue(objectKey, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
    }

    public Task<Stream?> OpenReadRangeAsync(string objectKey, long offset, long length, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Range reads are not used here.");

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        Objects.TryRemove(objectKey, out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// 长截图的两个接口（迁移 086），直接构造 Controller、Store 用桩，不连数据库：上传接口在调用 Store 之前的全部校验（参数、哈希、格式伪装、
/// 大小、尺寸）与错误码，读取接口的租户解析、404、ETag / 304、nosniff 与缓存头。
/// </summary>
public sealed class AppScreenshotApiTests
{
    private const string Token = "node-token";
    private const string NodeId = "mac-1";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Site = Guid.NewGuid();
    private static readonly Guid Check = Guid.NewGuid();

    private sealed class Upload
    {
        public Upload()
        {
            (Store, Pool) = McpStoreProxy.Create<IAppCollectorPoolStore>();
            Pool.Handlers[nameof(IAppCollectorPoolStore.AuthenticateNodeAsync)] = args =>
                Task.FromResult<AppNodeIdentity?>((string?)args[0] == Token ? new AppNodeIdentity(NodeId, AppNodeStatus.Active) : null);
            Pool.Handlers[nameof(IAppCollectorPoolStore.StoreScreenshotAsync)] = args =>
            {
                var command = (AppScreenshotUploadCommand)args[0]!;
                return Task.FromResult(new AppScreenshotUploadResult(AppScreenshotUploadDisposition.Stored, Check, command.Sha256, command.ContentType,
                    command.Content.Length, command.Width, command.Height));
            };
        }

        public IAppCollectorPoolStore Store { get; }
        public McpStoreProxy Pool { get; }
        public MemoryObjectStorage Storage { get; } = new();

        public int Work => Pool.Calls.Count(call => call.Method != nameof(IAppCollectorPoolStore.AuthenticateNodeAsync));

        public AppScreenshotUploadCommand Command => (AppScreenshotUploadCommand)Pool.Calls
            .Single(call => call.Method == nameof(IAppCollectorPoolStore.StoreScreenshotAsync)).Args[0]!;

        public async Task<ObjectResult> SendAsync(byte[] body, string? sha, string? taskId = null, string? leaseVersion = "1", string token = Token,
            string contentType = "image/png", bool declareLength = true)
        {
            var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IObjectStorage>(Storage).BuildServiceProvider() };
            context.Request.Method = "PUT";
            context.Request.Headers.Authorization = "Bearer " + token;
            context.Request.ContentType = contentType;
            context.Request.Body = new MemoryStream(body);
            if (declareLength) context.Request.ContentLength = body.Length;
            var controller = new AppCollectorController(Store) { ControllerContext = new() { HttpContext = context } };
            var result = await controller.UploadScreenshot(taskId ?? Guid.NewGuid().ToString(), leaseVersion, sha, CancellationToken.None);
            return Assert.IsAssignableFrom<ObjectResult>(result.Result);
        }
    }

    private static (string Code, int Status) Error(ObjectResult result)
    {
        var payload = JsonSerializer.SerializeToElement(result.Value);
        return (payload.GetProperty("error").GetProperty("code").GetString()!, result.StatusCode ?? 0);
    }

    [Fact]
    public async Task AValidUploadReachesTheStoreWithTheServerComputedHashAndTheFormatFromTheFileHeader()
    {
        var upload = new Upload();
        var png = Images.Png(1080, 14230, "a");
        var task = Guid.NewGuid();

        // Declared as JPEG, the bytes are a PNG: the header decides.
        var result = await upload.SendAsync(png, Images.Sha(png).ToUpperInvariant(), task.ToString(), "3", contentType: "image/jpeg");

        Assert.Equal(200, result.StatusCode);
        var body = Assert.IsType<AppScreenshotUploadResult>(result.Value);
        Assert.Equal((AppScreenshotUploadDisposition.Stored, "image/png", 1080, 14230), (body.Disposition, body.ContentType, body.Width, body.Height));
        var command = upload.Command;
        Assert.Equal((NodeId, task, 3, Images.Sha(png), "image/png", png.Length), (command.NodeId, command.TaskId, command.LeaseVersion, command.Sha256,
            command.ContentType, command.Content.Length));
        Assert.Same(upload.Storage, upload.Pool.Calls.Single(call => call.Method == nameof(IAppCollectorPoolStore.StoreScreenshotAsync)).Args[1]);
        Assert.Equal(1, upload.Work);

        // A JPEG sent as image/png is kept as a JPEG; a chunked body without a declared length is read the same way.
        var jpeg = Images.Jpeg(720, 9000, "b");
        Assert.Equal(200, (await upload.SendAsync(jpeg, Images.Sha(jpeg), declareLength: false)).StatusCode);
        Assert.Equal("image/jpeg", ((AppScreenshotUploadCommand)upload.Pool.Calls.Last().Args[0]!).ContentType);
    }

    [Fact]
    public async Task EveryRequestCheckFailsBeforeTheStoreWithItsOwnCode()
    {
        var upload = new Upload();
        var png = Images.Png(1080, 2000);
        var sha = Images.Sha(png);
        var gif = Images.Gif(100, 100);
        var tall = Images.Png(1080, 30001);
        var wide = Images.Jpeg(4097, 100);
        var cases = new (Func<Task<ObjectResult>> Send, string Code, int Status)[]
        {
            (() => upload.SendAsync(png, sha, taskId: "not-a-uuid"), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha, taskId: Guid.Empty.ToString()), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha, leaseVersion: null), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha, leaseVersion: "0"), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha, leaseVersion: "-1"), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha, leaseVersion: "1.0"), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, null), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, sha[..63]), AppScreenshotRules.InvalidCode, 400),
            (() => upload.SendAsync(png, new string('z', 64)), AppScreenshotRules.InvalidCode, 400),
            // Transport damage: the bytes are not what the collector hashed.
            (() => upload.SendAsync([.. png, 0], sha), AppScreenshotRules.CorruptedCode, 400),
            (() => upload.SendAsync(png, Images.Sha([1])), AppScreenshotRules.CorruptedCode, 400),
            // Disguised formats: a GIF or a text file sent as image/png.
            (() => upload.SendAsync(gif, Images.Sha(gif)), AppScreenshotRules.UnsupportedTypeCode, 415),
            (() => upload.SendAsync("not an image"u8.ToArray(), Images.Sha("not an image"u8.ToArray())), AppScreenshotRules.UnsupportedTypeCode, 415),
            (() => upload.SendAsync([], Images.Sha([])), AppScreenshotRules.UnsupportedTypeCode, 415),
            (() => upload.SendAsync(tall, Images.Sha(tall)), AppScreenshotRules.DimensionsExceededCode, 400),
            (() => upload.SendAsync(wide, Images.Sha(wide)), AppScreenshotRules.DimensionsExceededCode, 400),
            (() => upload.SendAsync(png, sha, token: "wrong"), "UNAUTHORIZED", 401),
        };
        foreach (var (send, code, status) in cases)
            Assert.Equal((code, status), Error(await send()));
        Assert.Equal(0, upload.Work);
        Assert.Empty(upload.Storage.Objects);
    }

    [Fact]
    public async Task ABodyOverTwentyMebibytesIs413WhetherOrNotItsLengthIsDeclared()
    {
        var upload = new Upload();
        var big = new byte[AppScreenshotRules.MaxBytes + 1];
        Images.Png(1080, 2000).CopyTo(big, 0);
        var sha = Images.Sha(big);

        Assert.Equal((AppScreenshotRules.TooLargeCode, 413), Error(await upload.SendAsync(big, sha)));
        Assert.Equal((AppScreenshotRules.TooLargeCode, 413), Error(await upload.SendAsync(big, sha, declareLength: false)));
        Assert.Equal(0, upload.Work);

        // Exactly 20 MiB is accepted.
        var limit = big[..AppScreenshotRules.MaxBytes];
        Assert.Equal(200, (await upload.SendAsync(limit, Images.Sha(limit))).StatusCode);
    }

    [Theory]
    [InlineData(AppScreenshotRules.SchemaNotMigratedCode, 503)]
    [InlineData("TASK_NOT_FOUND", 404)]
    [InlineData(AppScreenshotRules.ResultNotFoundCode, 404)]
    [InlineData(AppScreenshotRules.UploadWindowClosedCode, 410)]
    [InlineData(AppScreenshotRules.NotDeclaredCode, 409)]
    [InlineData(AppScreenshotRules.HashMismatchCode, 409)]
    [InlineData(AppScreenshotRules.StorageUnavailableCode, 503)]
    public async Task StoreErrorsKeepTheirCodeAndStatus(string code, int status)
    {
        var upload = new Upload();
        upload.Pool.Handlers[nameof(IAppCollectorPoolStore.StoreScreenshotAsync)] = _ =>
            Task.FromException<AppScreenshotUploadResult>(new CollectorStoreException(code, "x", status));
        var png = Images.Png(1080, 2000);

        Assert.Equal((code, status), Error(await upload.SendAsync(png, Images.Sha(png))));
    }

    // ---- 读取接口 ----

    private sealed class StubEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Read
    {
        public Read(Func<object?[], object?> handler, bool signedIn = true)
        {
            (Queries, Proxy) = McpStoreProxy.Create<IAnalyticsQueryStore>();
            Proxy.Handlers[nameof(IAnalyticsQueryStore.AppScreenshotAsync)] = handler;
            Context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IObjectStorage>(Storage).BuildServiceProvider() };
            if (signedIn)
                Context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new AuthUserView(Guid.NewGuid(), "viewer@example.test", "Viewer", "active",
                        [new TenantMembershipView(Tenant, "Team", "viewer", "active")]), Guid.NewGuid(), "test-token");
        }

        public IAnalyticsQueryStore Queries { get; }
        public McpStoreProxy Proxy { get; }
        public MemoryObjectStorage Storage { get; } = new();
        public DefaultHttpContext Context { get; }

        public Task<IActionResult> SendAsync()
            => new AnalyticsController(Queries, null!, new TenantContextResolver(new StubEnvironment())) { ControllerContext = new() { HttpContext = Context } }
                .MonitoringAnswerScreenshot(Site, Check, CancellationToken.None);
    }

    private static AppScreenshotRecord Record(byte[] bytes)
        => new(Tenant, Check, Images.Sha(bytes), "image/webp", bytes.Length, 1080, 14230, AppScreenshotKeys.For(Tenant, Check), DateTimeOffset.UtcNow);

    [Fact]
    public async Task TheImageIsServedWithAnETagNosniffAndAPrivateCacheAndARepeatedETagIs304()
    {
        var bytes = Images.Webp(1080, 14230);
        var record = Record(bytes);
        var read = new Read(args =>
        {
            Assert.Equal(new object?[] { Tenant, Site, Check }, args[..3]);
            return Task.FromResult<AppScreenshotRecord?>(record);
        });
        read.Storage.Objects[record.StorageKey] = bytes;

        var file = Assert.IsType<FileStreamResult>(await read.SendAsync());
        Assert.Equal("image/webp", file.ContentType);
        using (var copy = new MemoryStream())
        {
            await file.FileStream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        var headers = read.Context.Response.Headers;
        Assert.Equal($"\"{record.Sha256}\"", headers.ETag.ToString());
        Assert.Equal("nosniff", headers["X-Content-Type-Options"].ToString());
        Assert.Equal("private, max-age=86400", headers.CacheControl.ToString());
        Assert.Equal("inline", headers.ContentDisposition.ToString());

        var again = new Read(_ => Task.FromResult<AppScreenshotRecord?>(record));
        again.Context.Request.Headers.IfNoneMatch = $"\"{record.Sha256}\"";
        Assert.Equal(304, Assert.IsType<StatusCodeResult>(await again.SendAsync()).StatusCode);
        Assert.Equal(0, again.Storage.Reads);
        Assert.Equal($"\"{record.Sha256}\"", again.Context.Response.Headers.ETag.ToString());

        // A different ETag reads the file again.
        var other = new Read(_ => Task.FromResult<AppScreenshotRecord?>(record));
        other.Storage.Objects[record.StorageKey] = bytes;
        other.Context.Request.Headers.IfNoneMatch = $"\"{new string('0', 64)}\"";
        Assert.IsType<FileStreamResult>(await other.SendAsync());
    }

    [Fact]
    public async Task NoRowAnotherTenantsCheckOrAMissingObjectIs404AndNoSessionIs401()
    {
        // The store scopes the read to the caller's tenant and brand: another tenant's check comes back as null.
        var none = new Read(_ => Task.FromResult<AppScreenshotRecord?>(null));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), Error(Assert.IsAssignableFrom<ObjectResult>(await none.SendAsync())));

        var record = Record(Images.Webp(1080, 2000));
        var lost = new Read(_ => Task.FromResult<AppScreenshotRecord?>(record));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), Error(Assert.IsAssignableFrom<ObjectResult>(await lost.SendAsync())));
        Assert.False(lost.Context.Response.Headers.ContainsKey("ETag"));

        var anonymous = new Read(_ => throw new InvalidOperationException("no store call without a session"), signedIn: false);
        Assert.Equal(("AUTHENTICATION_REQUIRED", 401), Error(Assert.IsAssignableFrom<ObjectResult>(await anonymous.SendAsync())));
        Assert.Empty(anonymous.Proxy.Calls);

        var stranger = new Read(_ => throw new InvalidOperationException("no store call for a non-member"));
        stranger.Context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();
        Assert.Equal(("TENANT_FORBIDDEN", 403), Error(Assert.IsAssignableFrom<ObjectResult>(await stranger.SendAsync())));
        Assert.Empty(stranger.Proxy.Calls);

        var unmigrated = new Read(_ => Task.FromException<AppScreenshotRecord?>(AppScreenshotRules.NotMigrated()));
        Assert.Equal((AppScreenshotRules.SchemaNotMigratedCode, 503), Error(Assert.IsAssignableFrom<ObjectResult>(await unmigrated.SendAsync())));
    }
}
