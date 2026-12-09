using System.Net;
using System.Text;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>K3：Qdrant 集合校验在实例内复用；校验失败不缓存；集合被外部删除后由 404 触发重建并重试一次。</summary>
public sealed class QdrantCollectionCacheTests
{
    private const string Collection = "jogeoai_knowledge_profile-1";
    private static readonly Guid Tenant = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid Version = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Chunk = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task ExistingCollection_FiveSearchesVerifyOnce()
    {
        var qdrant = new FakeQdrant();
        var index = Create(qdrant);

        for (var i = 0; i < 5; i++)
            Assert.Single(await SearchAsync(index));

        Assert.Equal(2, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(0, qdrant.Count("PUT", $"/collections/{Collection}"));
        Assert.Equal(5, qdrant.Count("POST", $"/collections/{Collection}/points/search"));
    }

    [Fact]
    public async Task MissingCollection_IsCreatedOnFirstWriteAndNotCheckedAgain()
    {
        var qdrant = new FakeQdrant { Exists = false };
        var index = Create(qdrant);

        await UpsertAsync(index);
        Assert.Equal([$"GET /collections/{Collection}", $"PUT /collections/{Collection}", $"GET /collections/{Collection}",
            $"PUT /collections/{Collection}/points"], qdrant.Requests);

        await UpsertAsync(index);
        Assert.Single(await SearchAsync(index));
        await index.DeleteVersionAsync(Tenant, Version);

        Assert.Equal(2, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(1, qdrant.Count("PUT", $"/collections/{Collection}"));
        Assert.Equal(7, qdrant.Requests.Count);
    }

    [Fact]
    public async Task FailedCheck_IsNotCachedAndNextCallVerifiesAgain()
    {
        var qdrant = new FakeQdrant();
        qdrant.CollectionGetFailures.Enqueue(HttpStatusCode.InternalServerError);
        var index = Create(qdrant);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchAsync(index));
        Assert.Equal("Qdrant returned HTTP 500.", failure.Message);
        Assert.Equal(1, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(0, qdrant.Count("POST", $"/collections/{Collection}/points/search"));

        Assert.Single(await SearchAsync(index));
        Assert.Single(await SearchAsync(index));
        Assert.Equal(3, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(2, qdrant.Count("POST", $"/collections/{Collection}/points/search"));
    }

    [Fact]
    public async Task DimensionMismatch_ThrowsOnEveryCallAndVerifiesEveryTime()
    {
        var qdrant = new FakeQdrant { Size = 4 };
        var index = Create(qdrant);

        for (var i = 1; i <= 3; i++)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchAsync(index));
            Assert.Equal("Qdrant collection dimension 4 does not match configured 3.", failure.Message);
            Assert.Equal(2 * i, qdrant.Count("GET", $"/collections/{Collection}"));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpsertAsync(index));
        Assert.Equal(8, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(0, qdrant.Count("POST", $"/collections/{Collection}/points/search"));
        Assert.Equal(0, qdrant.Count("PUT", $"/collections/{Collection}/points"));
    }

    [Fact]
    public async Task NotFoundAfterCache_RecreatesAndRetriesOnce_SecondNotFoundThrows()
    {
        var qdrant = new FakeQdrant();
        var index = Create(qdrant);
        Assert.Single(await SearchAsync(index));
        Assert.Equal(2, qdrant.Count("GET", $"/collections/{Collection}"));

        // 集合在运行中被外部删除：检索 404 → 清缓存 → GET 404、PUT 重建、GET 校验 → 重试一次成功。
        qdrant.Exists = false;
        qdrant.Requests.Clear();
        Assert.Single(await SearchAsync(index));
        Assert.Equal([$"POST /collections/{Collection}/points/search", $"GET /collections/{Collection}", $"PUT /collections/{Collection}",
            $"GET /collections/{Collection}", $"POST /collections/{Collection}/points/search"], qdrant.Requests);

        // 重建后的结果重新缓存：下一次检索不再校验。
        qdrant.Requests.Clear();
        Assert.Single(await SearchAsync(index));
        Assert.Equal([$"POST /collections/{Collection}/points/search"], qdrant.Requests);

        // 写入和删除同样重建并重试一次。
        qdrant.Exists = false;
        qdrant.Requests.Clear();
        await UpsertAsync(index);
        Assert.Equal([$"PUT /collections/{Collection}/points", $"GET /collections/{Collection}", $"PUT /collections/{Collection}",
            $"GET /collections/{Collection}", $"PUT /collections/{Collection}/points"], qdrant.Requests);
        qdrant.Exists = false;
        qdrant.Requests.Clear();
        await index.DeleteVersionAsync(Tenant, Version);
        Assert.Equal([$"POST /collections/{Collection}/points/delete", $"GET /collections/{Collection}", $"PUT /collections/{Collection}",
            $"GET /collections/{Collection}", $"POST /collections/{Collection}/points/delete"], qdrant.Requests);

        // 重试后仍然 404：只重试一次，照常抛出（消息与原来相同）。
        qdrant.PointsNotFound = 2;
        qdrant.Requests.Clear();
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SearchAsync(index));
        Assert.Equal("Qdrant returned HTTP 404.", failure.Message);
        Assert.Equal([$"POST /collections/{Collection}/points/search", $"GET /collections/{Collection}",
            $"GET /collections/{Collection}", $"POST /collections/{Collection}/points/search"], qdrant.Requests);
    }

    [Fact]
    public async Task NonNotFoundPointFailure_IsNotRetried()
    {
        var qdrant = new FakeQdrant();
        var index = Create(qdrant);
        Assert.Single(await SearchAsync(index));
        qdrant.PointsFailure = HttpStatusCode.InternalServerError;
        qdrant.Requests.Clear();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchAsync(index));
        Assert.Equal("Qdrant returned HTTP 500.", failure.Message);
        Assert.Equal([$"POST /collections/{Collection}/points/search"], qdrant.Requests);
    }

    [Fact]
    public async Task TenConcurrentColdSearches_VerifyOnce()
    {
        var qdrant = new FakeQdrant { CollectionGetDelay = TimeSpan.FromMilliseconds(150) };
        var index = Create(qdrant);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => SearchAsync(index))));

        Assert.All(results, result => Assert.Single(result));
        Assert.Equal(2, qdrant.Count("GET", $"/collections/{Collection}"));
        Assert.Equal(10, qdrant.Count("POST", $"/collections/{Collection}/points/search"));
    }

    private static QdrantVectorIndex Create(FakeQdrant qdrant)
        => new(new HttpClient(qdrant), "http://qdrant.test", "profile-1", 3);

    private static Task<IReadOnlyList<(Guid ChunkId, double Score)>> SearchAsync(QdrantVectorIndex index)
        => index.SearchAsync(Tenant, new HashSet<Guid> { Version }, [1, 0, 0], 5);

    private static Task UpsertAsync(QdrantVectorIndex index)
        => index.UpsertAsync(Tenant, Version, [new KnowledgeChunk(Chunk, 0, "text", null, "line:1")], [[1f, 0f, 0f]]);

    /// <summary>按路径应答的假 Qdrant：记录每个请求的方法和路径。</summary>
    private sealed class FakeQdrant : HttpMessageHandler
    {
        private readonly object gate = new();

        /// <summary>集合是否存在；点操作在集合不存在时返回 404。</summary>
        public volatile bool Exists = true;
        public int Size { get; set; } = 3;
        public TimeSpan CollectionGetDelay { get; set; }
        public Queue<HttpStatusCode> CollectionGetFailures { get; } = new();
        /// <summary>接下来若干次点操作强制返回 404。</summary>
        public int PointsNotFound { get; set; }
        /// <summary>点操作强制返回的非 404 状态。</summary>
        public HttpStatusCode? PointsFailure { get; set; }
        public List<string> Requests { get; } = [];

        public int Count(string method, string path)
        {
            lock (gate) return Requests.Count(item => item == $"{method} {path}");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (gate) Requests.Add($"{request.Method} {path}");
            if (path == $"/collections/{Collection}")
            {
                if (request.Method == HttpMethod.Put)
                {
                    Exists = true;
                    return Json("{\"result\":true}");
                }
                if (CollectionGetDelay > TimeSpan.Zero) await Task.Delay(CollectionGetDelay, cancellationToken);
                lock (gate)
                    if (CollectionGetFailures.Count > 0) return new HttpResponseMessage(CollectionGetFailures.Dequeue());
                if (!Exists) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json($"{{\"result\":{{\"config\":{{\"params\":{{\"vectors\":{{\"size\":{Size},\"distance\":\"Cosine\"}}}}}}}}}}");
            }
            if (PointsFailure is { } failure) return new HttpResponseMessage(failure);
            lock (gate)
            {
                if (PointsNotFound > 0)
                {
                    PointsNotFound--;
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }
            if (!Exists) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/points/search", StringComparison.Ordinal))
                return Json($"{{\"result\":[{{\"id\":\"{Chunk}\",\"score\":0.9,\"payload\":{{\"chunkId\":\"{Chunk}\"}}}}]}}");
            return Json("{\"result\":{\"status\":\"completed\"}}");
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
