using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.Extensions.Configuration;

namespace Jogeoai.Tests;

/// <summary>对象存储单段读取的本地边界与 S3 请求契约。</summary>
public sealed class ObjectStorageRangeTests
{
    [Fact]
    public async Task LocalReadSeeksAndStopsAtRequestedLength()
    {
        var root = Directory.CreateTempSubdirectory("blog-range-");
        try
        {
            var storage = new LocalObjectStorage(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Knowledge:StorageRoot"] = root.FullName }).Build());
            var key = BlogVideoKeys.For(Guid.NewGuid());
            Assert.Null(await storage.OpenReadRangeAsync(key, 1, 2));
            await storage.PutAtAsync(key, new MemoryStream([0, 1, 2, 3, 4, 5]));
            await using var part = await storage.OpenReadRangeAsync(key, 2, 3);
            Assert.NotNull(part);
            Assert.Equal(2, part.ReadByte());
            using var copy = new MemoryStream();
            await part.CopyToAsync(copy);
            Assert.Equal(new byte[] { 3, 4 }, copy.ToArray());
            Assert.Equal(-1, part.ReadByte());
            // 库内长度与对象漂移：请求范围越过对象末尾时视同缺失，不返回短于 Content-Length 的流。
            Assert.Null(await storage.OpenReadRangeAsync(key, 4, 5));
            Assert.Null(await storage.OpenReadRangeAsync(key, 6, 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.OpenReadRangeAsync(key, -1, 1));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task S3UsesInclusiveByteRangeAndOwnsTheResponseStream()
    {
        var (client, proxy) = McpStoreProxy.Create<IAmazonS3>();
        proxy.Handlers[nameof(IDisposable.Dispose)] = _ => null;
        using var storage = new S3ObjectStorage(client, "test-bucket");
        var key = BlogVideoKeys.For(Guid.NewGuid());
        var inner = new MemoryStream([4, 5, 6]);
        proxy.Handlers[nameof(IAmazonS3.GetObjectAsync)] = args =>
        {
            var request = Assert.IsType<GetObjectRequest>(args[0]);
            Assert.Equal("test-bucket", request.BucketName);
            Assert.Equal(key, request.Key);
            Assert.Equal(4L, request.ByteRange.Start);
            Assert.Equal(6L, request.ByteRange.End);
            return Task.FromResult(new GetObjectResponse { ResponseStream = inner, ContentLength = 3 });
        };
        await using (var range = await storage.OpenReadRangeAsync(key, 4, 3))
        {
            Assert.NotNull(range);
            Assert.Equal(4, range.ReadByte());
        }
        Assert.False(inner.CanRead);
        proxy.Handlers[nameof(IAmazonS3.GetObjectAsync)] = _ =>
            throw new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound };
        Assert.Null(await storage.OpenReadRangeAsync(key, 0, 1));

        // 对象比库内记录短：起点越界时 S3 返回 416，终点越界时返回较短内容；两者都视同缺失并释放响应。
        proxy.Handlers[nameof(IAmazonS3.GetObjectAsync)] = _ =>
            throw new AmazonS3Exception("range") { StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable };
        Assert.Null(await storage.OpenReadRangeAsync(key, 100, 1));
        var shortInner = new MemoryStream([7, 8]);
        proxy.Handlers[nameof(IAmazonS3.GetObjectAsync)] = _ =>
            Task.FromResult(new GetObjectResponse { ResponseStream = shortInner, ContentLength = 2 });
        Assert.Null(await storage.OpenReadRangeAsync(key, 0, 3));
        Assert.False(shortInner.CanRead);
    }
}
