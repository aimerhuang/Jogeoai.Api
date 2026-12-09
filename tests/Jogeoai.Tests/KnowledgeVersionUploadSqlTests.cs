using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// S2：在已有资料上上传新版本时，对象上传期间不持有租户行锁和资料行锁；配额与版本号仍在入库事务的租户锁内确定；
/// 四种失败路径（资料不存在或停用、条目托管、幂等重放、超配额）不留下对象。
/// 需要已执行 001–067 的隔离库 jogeoai_stage1_20260926；每个用例自建随机租户和品牌，结束时只删除本租户的行。
/// </summary>
[Collection("Knowledge isolated SQL")]
public sealed class KnowledgeVersionUploadSqlTests(ITestOutputHelper output)
{
    private const long QuotaBytes = 1L * 1024 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Stage1MySqlFact]
    public async Task UploadInProgress_HoldsNoTenantOrDocumentLock()
    {
        var f = await Fixture.CreateAsync();
        var gate = f.Storage.BlockNextPuts(0);
        try
        {
            var document = await f.CreateDocumentAsync("锁测试");
            var parent = await f.Store.CreateFolderAsync(f.Tenant, f.Site, new KnowledgeFolderWrite("父文件夹"));
            var child = await f.Store.CreateFolderAsync(f.Tenant, f.Site, new KnowledgeFolderWrite("子文件夹"));
            f.Storage.ResetCounts();

            gate = f.Storage.BlockNextPuts(1);
            var upload = f.UploadVersionAsync(document.DocumentId, "# 第二版\n上传被阻塞。");
            await gate.AllEntered.WaitAsync(Timeout);

            // 另一连接立即锁住同一租户行和资料行。
            var nowait = Stopwatch.StartNew();
            await using (var connection = new MySqlConnection(f.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using (var command = new MySqlCommand("SELECT id FROM tenants WHERE id=UUID_TO_BIN(@tenant) FOR UPDATE NOWAIT;", connection, transaction))
                {
                    command.Parameters.AddWithValue("@tenant", f.Tenant.ToString());
                    Assert.NotNull(await command.ExecuteScalarAsync());
                }
                await using (var command = new MySqlCommand("SELECT id FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@document) FOR UPDATE NOWAIT;", connection, transaction))
                {
                    command.Parameters.AddWithValue("@tenant", f.Tenant.ToString());
                    command.Parameters.AddWithValue("@document", document.DocumentId.ToString());
                    Assert.NotNull(await command.ExecuteScalarAsync());
                }
                await transaction.RollbackAsync();
            }
            output.WriteLine($"FOR UPDATE NOWAIT on tenants + knowledge_documents while Put is blocked: succeeded in {nowait.ElapsedMilliseconds} ms");

            // 同租户的新资料上传和文件夹移动都要锁租户行，5 秒内完成。
            var other = Stopwatch.StartNew();
            var created = await f.CreateDocumentAsync("上传期间新建的资料").WaitAsync(TimeSpan.FromSeconds(5));
            var createMs = other.ElapsedMilliseconds;
            other.Restart();
            var moved = await f.Store.UpdateFolderAsync(f.Tenant, child.FolderId, new KnowledgeFolderUpdate(ParentId: parent.FolderId))
                .WaitAsync(TimeSpan.FromSeconds(5));
            var moveMs = other.ElapsedMilliseconds;
            output.WriteLine($"same-tenant new document upload: {createMs} ms; folder move: {moveMs} ms");
            Assert.Equal(1, created.LatestVersion!.VersionNumber);
            Assert.Equal(parent.FolderId, moved!.ParentId);
            Assert.False(upload.IsCompleted);

            gate.Release();
            var result = await upload.WaitAsync(Timeout);
            Assert.Equal(2, result.LatestVersion!.VersionNumber);
            Assert.Equal([1, 2], await f.VersionNumbersAsync(document.DocumentId));
            Assert.Equal(2, f.Storage.PutCount);
            Assert.Empty(f.Storage.DeletedKeys);
        }
        finally
        {
            gate.Release();
            await f.CleanupAsync();
        }
    }

    [Stage1MySqlFact]
    public async Task MissingDisabledOrOutOfScopeDocument_Returns404WithoutUploading()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var disabled = await f.CreateDocumentAsync("将停用");
            await f.Store.DisableDocumentAsync(f.Tenant, disabled.DocumentId);
            var brandDocument = await f.CreateDocumentAsync("品牌资料");
            f.Storage.ResetCounts();

            // 不存在的资料、已停用的资料、品牌资料按公司级范围上传。
            foreach (var (documentId, companyScope) in new[] { (Guid.NewGuid(), false), (disabled.DocumentId, false), (brandDocument.DocumentId, true) })
            {
                var error = await Assert.ThrowsAsync<CollectorStoreException>(() => f.UploadVersionAsync(documentId, "# 新版本\n", companyScope: companyScope));
                Assert.Equal(("RESOURCE_NOT_FOUND", 404), (error.Code, error.StatusCode));
            }
            Assert.Equal(0, f.Storage.PutCount);
            Assert.Equal([1], await f.VersionNumbersAsync(disabled.DocumentId));
            Assert.Equal([1], await f.VersionNumbersAsync(brandDocument.DocumentId));
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task ItemManagedDocument_RejectsPublicAndProductUploadsWithoutUploading_ItemSyncStillUploads()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var itemId = Guid.NewGuid();
            var item = await f.Store.UploadKnowledgeItemDocumentAsync(f.Tenant, f.Site, itemId, BrandKnowledgeDimension.SellingPoint,
                "一键配网", "# 一键配网\n三秒完成。", null);
            Assert.Equal("item", item.SourceKind);
            f.Storage.ResetCounts();

            var viaUpload = await Assert.ThrowsAsync<CollectorStoreException>(() => f.UploadVersionAsync(item.DocumentId, "# 覆盖\n"));
            Assert.Equal(("KNOWLEDGE_DOCUMENT_MANAGED_BY_ITEM", 409), (viaUpload.Code, viaUpload.StatusCode));
            var viaProduct = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.UploadProductDocumentAsync(f.Tenant, f.Site,
                Guid.NewGuid(), "覆盖", "# 覆盖\n", [], item.DocumentId));
            Assert.Equal(("KNOWLEDGE_DOCUMENT_MANAGED_BY_ITEM", 409), (viaProduct.Code, viaProduct.StatusCode));
            Assert.Equal(0, f.Storage.PutCount);

            var synced = await f.Store.UploadKnowledgeItemDocumentAsync(f.Tenant, f.Site, itemId, BrandKnowledgeDimension.SellingPoint,
                "一键配网", "# 一键配网\n三秒完成，支持双频。", item.DocumentId);
            Assert.Equal(2, synced.LatestVersion!.VersionNumber);
            Assert.Equal(1, f.Storage.PutCount);
            Assert.Empty(f.Storage.DeletedKeys);
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task IdempotentReplay_ReturnsDocumentWithoutUploading_KeyOfOtherDocumentConflicts()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var document = await f.CreateDocumentAsync("幂等");
            var other = await f.CreateDocumentAsync("另一篇");
            var key = $"version-key-{Guid.NewGuid():N}";
            var first = await f.UploadVersionAsync(document.DocumentId, "# 第二版\n", key: key);
            Assert.Equal(2, first.LatestVersion!.VersionNumber);
            f.Storage.ResetCounts();

            var replay = await f.UploadVersionAsync(document.DocumentId, "# 不同的内容\n", key: key);
            Assert.Equal(document.DocumentId, replay.DocumentId);
            Assert.Equal(first.LatestVersion.VersionId, replay.LatestVersion!.VersionId);
            Assert.Equal([1, 2], await f.VersionNumbersAsync(document.DocumentId));

            var conflict = await Assert.ThrowsAsync<CollectorStoreException>(() => f.UploadVersionAsync(other.DocumentId, "# 别的资料\n", key: key));
            Assert.Equal(("KNOWLEDGE_IDEMPOTENCY_CONFLICT", 409), (conflict.Code, conflict.StatusCode));
            Assert.Equal([1], await f.VersionNumbersAsync(other.DocumentId));
            Assert.Equal(0, f.Storage.PutCount);
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task QuotaExceededBeforeUpload_Returns413WithoutUploading()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var document = await f.CreateDocumentAsync("配额");
            await f.FillQuotaLeavingAsync(100);
            Assert.Equal(100, (await f.Store.GetUsageAsync(f.Tenant)).AvailableBytes);
            f.Storage.ResetCounts();

            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => f.UploadVersionAsync(document.DocumentId, "# 超额\n" + new string('x', 200)));
            Assert.Equal(("KNOWLEDGE_QUOTA_EXCEEDED", 413), (error.Code, error.StatusCode));
            Assert.Equal(0, f.Storage.PutCount);
            Assert.Equal([1], await f.VersionNumbersAsync(document.DocumentId));
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task StateChangedDuringUpload_FailsInPublishTransactionAndDeletesObject()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var disabled = await f.CreateDocumentAsync("上传期间停用");
            var managed = await f.CreateDocumentAsync("上传期间改成条目托管");
            var quota = await f.CreateDocumentAsync("上传期间占满配额");
            var cases = new (KnowledgeDocumentView Document, Func<Task> Change, string Code, int Status)[]
            {
                // 停用走公开入口：只锁资料行，上传期间没有人持有它。
                (disabled, async () => Assert.NotNull(await f.Store.DisableDocumentAsync(f.Tenant, disabled.DocumentId)), "RESOURCE_NOT_FOUND", 404),
                (managed, () => f.ExecAsync("UPDATE knowledge_documents SET source_kind='item' WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);",
                    ("@id", managed.DocumentId.ToString())), "KNOWLEDGE_DOCUMENT_MANAGED_BY_ITEM", 409),
                (quota, () => f.FillQuotaLeavingAsync(10), "KNOWLEDGE_QUOTA_EXCEEDED", 413)
            };
            foreach (var (document, change, code, status) in cases)
            {
                f.Storage.ResetCounts();
                f.Storage.OnNextPut(_ => change().WaitAsync(Timeout));
                var error = await Assert.ThrowsAsync<CollectorStoreException>(() => f.UploadVersionAsync(document.DocumentId, "# 上传期间状态变化\n" + new string('y', 100)));
                Assert.Equal((code, status), (error.Code, error.StatusCode));
                var key = Assert.Single(f.Storage.PutKeys);
                Assert.Equal([key], f.Storage.DeletedKeys);
                Assert.False(f.Storage.IsLive(key));
                Assert.Equal([1], await f.VersionNumbersAsync(document.DocumentId));
            }
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task SameKeyCommittedDuringUpload_ReplaysAndDeletesOwnObject()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var document = await f.CreateDocumentAsync("同键并发");
            var key = $"version-key-{Guid.NewGuid():N}";
            f.Storage.ResetCounts();
            KnowledgeDocumentView? inner = null;
            // 第一个请求的上传未完成时，同一个键的第二个请求完整执行并提交。
            f.Storage.OnNextPut(async _ => inner = await f.UploadVersionAsync(document.DocumentId, "# 第二个请求\n", key: key).WaitAsync(Timeout));

            var outer = await f.UploadVersionAsync(document.DocumentId, "# 第一个请求\n", key: key);

            Assert.NotNull(inner);
            Assert.Equal(inner!.DocumentId, outer.DocumentId);
            Assert.Equal(inner.LatestVersion!.VersionId, outer.LatestVersion!.VersionId);
            Assert.Equal([1, 2], await f.VersionNumbersAsync(document.DocumentId));
            Assert.Equal(2, f.Storage.PutKeys.Count);
            var (outerKey, innerKey) = (f.Storage.PutKeys[0], f.Storage.PutKeys[1]);
            Assert.Equal([outerKey], f.Storage.DeletedKeys);
            Assert.False(f.Storage.IsLive(outerKey));
            Assert.True(f.Storage.IsLive(innerKey));
            Assert.Equal(innerKey, await f.ObjectKeyAsync(inner.LatestVersion.VersionId));
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task ConcurrentUploadsOverQuota_ExactlyOneSucceeds()
    {
        var f = await Fixture.CreateAsync();
        var gate = f.Storage.BlockNextPuts(0);
        try
        {
            var first = await f.CreateDocumentAsync("并发超额 A");
            var second = await f.CreateDocumentAsync("并发超额 B");
            await f.FillQuotaLeavingAsync(300);
            f.Storage.ResetCounts();
            var liveBefore = f.Storage.LiveCount;

            // 两个各约 200 字节的上传都通过预检（各自不超过剩余 300 字节），卡在上传，然后同时放行。
            gate = f.Storage.BlockNextPuts(2);
            var uploads = new[] { first, second }.Select(document => Capture(f.UploadVersionAsync(document.DocumentId, "# 并发\n" + new string('z', 190)))).ToArray();
            await gate.AllEntered.WaitAsync(Timeout);
            gate.Release();
            var results = await Task.WhenAll(uploads).WaitAsync(Timeout);

            Assert.Single(results, result => result.Document is not null);
            var failure = Assert.Single(results, result => result.Error is not null).Error!;
            Assert.Equal(("KNOWLEDGE_QUOTA_EXCEEDED", 413), (failure.Code, failure.StatusCode));
            Assert.Equal(2, f.Storage.PutCount);
            Assert.Single(f.Storage.DeletedKeys);
            Assert.Equal(liveBefore + 1, f.Storage.LiveCount);
            Assert.True((await f.Store.GetUsageAsync(f.Tenant)).UsedBytes <= QuotaBytes);
            Assert.Equal(3, (await f.VersionNumbersAsync(first.DocumentId)).Count + (await f.VersionNumbersAsync(second.DocumentId)).Count);
        }
        finally
        {
            gate.Release();
            await f.CleanupAsync();
        }
    }

    [Stage1MySqlFact]
    public async Task ConcurrentUploadsToSameDocument_GetConsecutiveVersions()
    {
        var f = await Fixture.CreateAsync();
        var gate = f.Storage.BlockNextPuts(0);
        try
        {
            var document = await f.CreateDocumentAsync("并发同资料");
            f.Storage.ResetCounts();

            gate = f.Storage.BlockNextPuts(2);
            var uploads = new[] { "# 并发一\n", "# 并发二\n" }.Select(text => f.UploadVersionAsync(document.DocumentId, text)).ToArray();
            await gate.AllEntered.WaitAsync(Timeout);
            gate.Release();
            var results = await Task.WhenAll(uploads).WaitAsync(Timeout);

            Assert.Equal([1, 2, 3], await f.VersionNumbersAsync(document.DocumentId));
            Assert.Equal(2, f.Storage.PutKeys.Count);
            Assert.Empty(f.Storage.DeletedKeys);
            Assert.All(f.Storage.PutKeys, key => Assert.True(f.Storage.IsLive(key)));
            Assert.Equal(f.Storage.PutKeys.Order(StringComparer.Ordinal), (await f.VersionObjectKeysAsync(document.DocumentId, minimumVersion: 2)).Order(StringComparer.Ordinal));
            Assert.All(results, result => Assert.Equal(document.DocumentId, result.DocumentId));
        }
        finally
        {
            gate.Release();
            await f.CleanupAsync();
        }
    }

    private static async Task<(KnowledgeDocumentView? Document, CollectorStoreException? Error)> Capture(Task<KnowledgeDocumentView> task)
    {
        try { return (await task, null); }
        catch (CollectorStoreException exception) { return (null, exception); }
    }

    /// <summary>
    /// 假对象存储：记录每次 PutAsync / DeleteAsync，维护存活对象集合。
    /// PutAsync 写入后执行排队的钩子（每次上传取一个），钩子返回前上传不完成；钩子里可以改库、发起另一个请求或等待放行。
    /// </summary>
    private sealed class GateObjectStorage : IObjectStorage
    {
        private readonly object gate = new();
        private readonly ConcurrentDictionary<string, byte[]> live = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<Func<string, Task>> hooks = new();
        private readonly List<string> putKeys = [];
        private readonly List<string> deletedKeys = [];

        public int PutCount { get { lock (gate) return putKeys.Count; } }
        public IReadOnlyList<string> PutKeys { get { lock (gate) return putKeys.ToArray(); } }
        public IReadOnlyList<string> DeletedKeys { get { lock (gate) return deletedKeys.ToArray(); } }
        public int LiveCount => live.Count;
        public bool IsLive(string key) => live.ContainsKey(key);

        public void ResetCounts()
        {
            lock (gate) { putKeys.Clear(); deletedKeys.Clear(); }
        }

        public void OnNextPut(Func<string, Task> hook) => hooks.Enqueue(hook);

        /// <summary>接下来 count 次上传都卡住，直到 <see cref="PutGate.Release"/>。</summary>
        public PutGate BlockNextPuts(int count)
        {
            var putGate = new PutGate(count);
            for (var i = 0; i < count; i++) hooks.Enqueue(_ => putGate.EnterAsync());
            return putGate;
        }

        public async Task<string> PutAsync(Guid tenantId, Guid versionId, Stream content, CancellationToken cancellationToken = default)
        {
            var key = $"{tenantId:N}/{versionId:N}/source";
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            live[key] = buffer.ToArray();
            lock (gate) putKeys.Add(key);
            if (hooks.TryDequeue(out var hook)) await hook(key);
            return key;
        }

        public Task PutAtAsync(string objectKey, Stream content, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Stream?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(live.TryGetValue(objectKey, out var bytes) ? new MemoryStream(bytes, writable: false) : null);

        public Task<Stream?> OpenReadRangeAsync(string objectKey, long offset, long length, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(live.TryGetValue(objectKey, out var bytes)
                ? new MemoryStream(bytes, (int)Math.Min(offset, bytes.Length), (int)Math.Min(length, Math.Max(0, bytes.Length - offset)), writable: false) : null);

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            live.TryRemove(objectKey, out _);
            lock (gate) deletedKeys.Add(objectKey);
            return Task.CompletedTask;
        }
    }

    private sealed class PutGate(int expected)
    {
        private readonly TaskCompletionSource allEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int entered;

        public Task AllEntered => expected == 0 ? Task.CompletedTask : allEntered.Task;
        public void Release() => release.TrySetResult();

        public async Task EnterAsync()
        {
            if (Interlocked.Increment(ref entered) == expected) allEntered.TrySetResult();
            await release.Task;
        }
    }

    /// <summary>每个用例一个新租户和品牌，结束时只删除本租户的行。</summary>
    private sealed class Fixture
    {
        private Fixture(string connectionString)
        {
            ConnectionString = connectionString;
            Store = new KnowledgeStore(new MySqlDatabase(connectionString), Storage, new DeterministicEmbeddingProvider(), new InMemoryVectorIndex());
        }

        public string ConnectionString { get; }
        public Guid Tenant { get; } = Guid.NewGuid();
        public Guid Site { get; } = Guid.NewGuid();
        public GateObjectStorage Storage { get; } = new();
        public KnowledgeStore Store { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION")!;
            Assert.Equal("jogeoai_stage1_20260926", new MySqlConnectionStringBuilder(connectionString).Database);
            var fixture = new Fixture(connectionString);
            await fixture.ExecAsync("""
                INSERT INTO tenants (id, name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 'knowledge version upload fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO sites (id, tenant_id, host, display_name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), NULL, 'Knowledge version upload fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """);
            return fixture;
        }

        /// <summary>经公开入口新建品牌级资料（第 1 版）。</summary>
        public async Task<KnowledgeDocumentView> CreateDocumentAsync(string title)
        {
            await using var content = new MemoryStream(Encoding.UTF8.GetBytes($"# {title}\n第一版。"), writable: false);
            return await Store.CreateDocumentAsync(Tenant, Site, new KnowledgeUploadCommand(content, "first.md", "text/markdown", title));
        }

        /// <summary>经公开入口（带 DocumentId）上传新版本。</summary>
        public async Task<KnowledgeDocumentView> UploadVersionAsync(Guid documentId, string markdown, string? key = null, bool companyScope = false)
        {
            await Task.Yield();
            await using var content = new MemoryStream(Encoding.UTF8.GetBytes(markdown), writable: false);
            return await Store.CreateDocumentAsync(Tenant, companyScope ? null : Site,
                new KnowledgeUploadCommand(content, "version.md", "text/markdown", "新版本标题", IdempotencyKey: key, DocumentId: documentId));
        }

        /// <summary>在一篇占位资料上插入占位版本（每个不超过 100 MB），使本租户只剩 remaining 字节。</summary>
        public async Task FillQuotaLeavingAsync(long remaining)
        {
            var used = (await Store.GetUsageAsync(Tenant)).UsedBytes;
            var filler = QuotaBytes - remaining - used;
            Assert.True(filler > 0);
            var document = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO knowledge_documents (id, tenant_id, site_id, title, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'quota filler', 'ready', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", document.ToString()));
            for (var number = 1; filler > 0; number++)
            {
                var size = Math.Min(filler, 100L * 1024 * 1024);
                var version = Guid.NewGuid();
                await ExecAsync("""
                    INSERT INTO knowledge_document_versions
                        (id, tenant_id, document_id, version_number, original_file_name, extension, detected_content_type,
                         byte_length, sha256, object_key, status, created_at)
                    VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@document), @number, 'filler.pdf', '.pdf', 'application/pdf',
                            @size, @sha, @object_key, 'ready', UTC_TIMESTAMP(6));
                    """, ("@id", version.ToString()), ("@document", document.ToString()), ("@number", number), ("@size", size),
                    ("@sha", new string('f', 64)), ("@object_key", $"{Tenant:N}/{version:N}/filler"));
                filler -= size;
            }
            Assert.Equal(remaining, (await Store.GetUsageAsync(Tenant)).AvailableBytes);
        }

        public async Task<List<int>> VersionNumbersAsync(Guid document)
        {
            var values = await ColumnAsync("SELECT version_number FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND document_id=UUID_TO_BIN(@id) ORDER BY version_number;", document);
            return values.Select(value => Convert.ToInt32(value, CultureInfo.InvariantCulture)).ToList();
        }

        public async Task<IReadOnlyList<string>> VersionObjectKeysAsync(Guid document, int minimumVersion)
        {
            var values = await ColumnAsync($"SELECT object_key FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND document_id=UUID_TO_BIN(@id) AND version_number >= {minimumVersion} ORDER BY version_number;", document);
            return values.Select(value => (string)value!).ToArray();
        }

        public async Task<string?> ObjectKeyAsync(Guid version)
            => (string?)(await ColumnAsync("SELECT object_key FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", version)).SingleOrDefault();

        private async Task<List<object?>> ColumnAsync(string sql, Guid id)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            command.Parameters.AddWithValue("@id", id.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<object?>();
            while (await reader.ReadAsync()) values.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
            return values;
        }

        /// <summary>只删除本夹具租户的行（外键顺序）。</summary>
        public async Task CleanupAsync()
        {
            foreach (var sql in new[]
                     {
                         "DELETE FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_tags WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "UPDATE knowledge_documents SET current_version_id=NULL, folder_id=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "UPDATE knowledge_folders SET parent_id=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_folders WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM sites WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM tenants WHERE id=UUID_TO_BIN(@tenant);"
                     })
                await ExecAsync(sql);
        }

        /// <summary>执行语句；@tenant 与 @site 始终绑定为本夹具的租户和品牌。</summary>
        public async Task ExecAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new MySqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            command.Parameters.AddWithValue("@site", Site.ToString());
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
    }
}
