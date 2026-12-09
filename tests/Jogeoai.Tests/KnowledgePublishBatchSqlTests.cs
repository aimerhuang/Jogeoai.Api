using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// K2：版本发布按批多行写入切片和向量记录，往返次数不随切片数线性增长；写入的行与旧实现（逐行写入）一致，时间戳除外。
/// 需要已执行 001–067 的隔离库 jogeoai_stage1_20260926；每个用例自建随机租户，结束时只删除本租户的行。
/// </summary>
[Collection("Knowledge isolated SQL")]
public sealed class KnowledgePublishBatchSqlTests(ITestOutputHelper output)
{
    [Stage1MySqlFact]
    public async Task ThousandChunks_PublishInAtMostTwentyRoundTrips_AndRepublishMatchesOldRowByRowWrites()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var (document, version) = await f.AddTextDocumentAsync("text");
            var job = await f.AddRunningJobAsync(document, version);
            var chunks = BuildChunks(version, 1000);

            // 首次发布：旧实现的写入在测试控制的事务里执行、读快照、回滚；再执行新实现，比较两表的行。
            var (oldRows, oldRoundTrips, oldElapsed) = await f.RunOldWritesAndRollbackAsync(job, chunks);
            Assert.Equal(1000, oldRows.Chunks.Count);
            Assert.Equal(1000, oldRows.Embeddings.Count);
            var afterRollback = await f.SnapshotAsync(version);
            Assert.Empty(afterRollback.Chunks);
            Assert.Empty(afterRollback.Embeddings);

            var stopwatch = Stopwatch.StartNew();
            int newCommands;
            using (var counter = new SqlRoundTripCounter("k2-publish-1000"))
            {
                await f.Store.PublishIndexedVersionAsync(job, chunks);
                newCommands = counter.CommandCount;
                foreach (var item in counter.Commands)
                    output.WriteLine($"  {item.OperationName}: {(item.Statement ?? string.Empty).ReplaceLineEndings(" ")[..Math.Min(100, (item.Statement ?? string.Empty).Length)]}");
            }
            stopwatch.Stop();
            // 开始事务不发 Activity（见 SqlRoundTripCounter 校准），往返次数 = 计数 + 1。
            var newRoundTrips = newCommands + 1;
            output.WriteLine($"1,000 chunks first publish: new {newRoundTrips} round trips in {stopwatch.ElapsedMilliseconds} ms; "
                + $"old writes (begin + mark-deleted + 2×1,000 rows) {oldRoundTrips} round trips in {oldElapsed} ms");
            Assert.True(newRoundTrips <= 20, $"发布用了 {newRoundTrips} 次往返。");

            var newRows = await f.SnapshotAsync(version);
            AssertSameRows(oldRows, newRows);
            Assert.Equal("ready", await f.ScalarAsync<string>("SELECT status FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", version));
            Assert.Equal(version.ToString(), await f.ScalarAsync<string>("SELECT BIN_TO_UUID(current_version_id) FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", document));
            Assert.Equal("done", await f.ScalarAsync<string>("SELECT status FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", job.JobId));

            // 同一版本重新发布 600 个切片（每 3 个改一段正文，ID 不变）：多出来的 400 个旧切片和向量记录保持 deleted。
            var republish = chunks.Take(600).Select(chunk => chunk.Ordinal % 3 == 0
                ? chunk with { Text = chunk.Text[..600] + "（重新解析后改写的正文 O'Neil \\ \"q\"）" } : chunk).ToArray();
            await f.ResetLeaseAsync(job);
            var (oldRepublish, oldRepublishRoundTrips, oldRepublishElapsed) = await f.RunOldWritesAndRollbackAsync(job, republish);
            AssertSameRows(newRows, await f.SnapshotAsync(version));
            stopwatch.Restart();
            using (var counter = new SqlRoundTripCounter("k2-republish-600"))
            {
                await f.Store.PublishIndexedVersionAsync(job, republish);
                newCommands = counter.CommandCount;
            }
            stopwatch.Stop();
            output.WriteLine($"600 chunks republish: new {newCommands + 1} round trips in {stopwatch.ElapsedMilliseconds} ms; "
                + $"old writes {oldRepublishRoundTrips} round trips in {oldRepublishElapsed} ms");
            var republished = await f.SnapshotAsync(version);
            AssertSameRows(oldRepublish, republished);
            Assert.Equal(1000, republished.Chunks.Count);
            Assert.Equal(600, republished.Chunks.Count(row => (string)row[^1]! == "active"));
            Assert.Equal(400, republished.Chunks.Count(row => (string)row[^1]! == "deleted"));
            Assert.All(republished.Chunks.Where(row => (string)row[^1]! == "deleted"), row => Assert.True(Convert.ToInt32(row[4], CultureInfo.InvariantCulture) >= 600));
            Assert.Equal(600, republished.Embeddings.Count(row => (string)row[^1]! == "indexed"));
            Assert.Equal(400, republished.Embeddings.Count(row => (string)row[^1]! == "deleted"));
            Assert.Equal(200, republished.Chunks.Count(row => ((string)row[5]!).Contains("重新解析后改写的正文", StringComparison.Ordinal)));
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task ZeroChunks_ImageVersionBecomesReady_TextVersionIsRejected()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var (imageDocument, imageVersion) = await f.AddTextDocumentAsync("image");
            var imageJob = await f.AddRunningJobAsync(imageDocument, imageVersion);
            await f.Store.PublishIndexedVersionAsync(imageJob, []);
            Assert.Equal("ready", await f.ScalarAsync<string>("SELECT status FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", imageVersion));
            Assert.Equal("ready", await f.ScalarAsync<string>("SELECT status FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", imageDocument));
            Assert.Equal("done", await f.ScalarAsync<string>("SELECT status FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", imageJob.JobId));
            Assert.Empty((await f.SnapshotAsync(imageVersion)).Chunks);

            var (textDocument, textVersion) = await f.AddTextDocumentAsync("text");
            var textJob = await f.AddRunningJobAsync(textDocument, textVersion);
            var rejected = await Assert.ThrowsAsync<CollectorStoreException>(() => f.Store.PublishIndexedVersionAsync(textJob, []));
            Assert.Equal("KNOWLEDGE_EMPTY_CONTENT", rejected.Code);
            Assert.Equal(422, rejected.StatusCode);
            Assert.Equal("indexing", await f.ScalarAsync<string>("SELECT status FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", textVersion));
            Assert.Equal("running", await f.ScalarAsync<string>("SELECT status FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", textJob.JobId));
        }
        finally { await f.CleanupAsync(); }
    }

    /// <summary>某行违反约束（空白正文）时，新旧实现报同一个错误号，整个事务回滚，什么都不写。</summary>
    [Stage1MySqlFact]
    public async Task ConstraintViolationInBatch_FailsWithSameErrorAndWritesNothing()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var (document, version) = await f.AddTextDocumentAsync("text");
            var job = await f.AddRunningJobAsync(document, version);
            var chunks = BuildChunks(version, 300).ToArray();
            chunks[250] = chunks[250] with { Text = "   " };

            var oldNumber = await f.RunOldWritesExpectingFailureAsync(job, chunks);
            var exception = await Assert.ThrowsAsync<MySqlException>(() => f.Store.PublishIndexedVersionAsync(job, chunks));
            output.WriteLine($"old error {oldNumber}, new error {exception.Number}");
            Assert.Equal(oldNumber, exception.Number);
            Assert.Empty((await f.SnapshotAsync(version)).Chunks);
            Assert.Equal("running", await f.ScalarAsync<string>("SELECT status FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);", job.JobId));
        }
        finally { await f.CleanupAsync(); }
    }

    /// <summary>约 1,200 字中文正文，带标题路径和定位；部分行含需要转义的字符、部分标题和定位为空。</summary>
    private static List<KnowledgeChunk> BuildChunks(Guid version, int count)
    {
        var chunks = new List<KnowledgeChunk>(count);
        for (var index = 0; index < count; index++)
        {
            var text = new StringBuilder(1300);
            for (var k = 0; k < 1200; k++) text.Append((char)(0x4E00 + (index * 31 + k * 7) % 20000));
            if (index % 10 == 3) text.Append(" O'Neil \\ \"quoted\" \n 第二行");
            var heading = index % 17 == 0 ? null : $"第{index / 50 + 1}章 > 第{index % 50 + 1}节 「{version.ToString()[..4]}」";
            var location = index % 23 == 0 ? null : $"page:{index / 4 + 1};range:{index % 4 * 1200}-{(index % 4 + 1) * 1200}";
            chunks.Add(new KnowledgeChunk(Guid.NewGuid(), index, text.ToString(), heading, location));
        }
        return chunks;
    }

    private static void AssertSameRows(Snapshot expected, Snapshot actual)
    {
        Assert.Equal(expected.Chunks.Count, actual.Chunks.Count);
        Assert.Equal(expected.Embeddings.Count, actual.Embeddings.Count);
        for (var i = 0; i < expected.Chunks.Count; i++)
            Assert.Equal(JsonSerializer.Serialize(expected.Chunks[i]), JsonSerializer.Serialize(actual.Chunks[i]));
        for (var i = 0; i < expected.Embeddings.Count; i++)
            Assert.Equal(JsonSerializer.Serialize(expected.Embeddings[i]), JsonSerializer.Serialize(actual.Embeddings[i]));
    }

    private sealed record Snapshot(IReadOnlyList<object?[]> Chunks, IReadOnlyList<object?[]> Embeddings);

    /// <summary>每个用例一个新租户；直接插入资料、版本和运行中的摄取任务，结束时只删除本租户的行。</summary>
    private sealed class Fixture
    {
        private const string LeaseOwner = "knowledge-publish-batch-test";
        private readonly string connectionString;
        private readonly DeterministicEmbeddingProvider embedding = new();
        private readonly string storageRoot = Path.Combine(Path.GetTempPath(), $"jogeoai-knowledge-publish-{Guid.NewGuid():N}");

        private Fixture(string connection)
        {
            connectionString = connection;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Knowledge:StorageRoot"] = storageRoot
            }).Build();
            Store = new KnowledgeStore(new MySqlDatabase(connection), new LocalObjectStorage(configuration), embedding, new InMemoryVectorIndex());
        }

        public Guid Tenant { get; } = Guid.NewGuid();
        public KnowledgeStore Store { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION")!;
            Assert.Equal("jogeoai_stage1_20260926", new MySqlConnectionStringBuilder(connectionString).Database);
            var fixture = new Fixture(connectionString);
            await fixture.ExecAsync("""
                INSERT INTO tenants (id, name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 'knowledge publish batch fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """);
            return fixture;
        }

        public async Task<(Guid Document, Guid Version)> AddTextDocumentAsync(string contentKind)
        {
            var document = Guid.NewGuid();
            var version = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO knowledge_documents (id, tenant_id, site_id, title, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@document), UUID_TO_BIN(@tenant), NULL, 'publish batch fixture', 'processing', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO knowledge_document_versions
                    (id, tenant_id, document_id, version_number, original_file_name, extension, detected_content_type,
                     byte_length, sha256, object_key, status, created_at, content_kind)
                VALUES (UUID_TO_BIN(@version), UUID_TO_BIN(@tenant), UUID_TO_BIN(@document), 1, 'fixture.md', '.md', 'text/markdown',
                        1, @sha, @object_key, 'indexing', UTC_TIMESTAMP(6), @kind);
                """, ("@document", document.ToString()), ("@version", version.ToString()), ("@sha", new string('b', 64)),
                ("@object_key", $"{Tenant:N}/{version:N}/source"), ("@kind", contentKind));
            return (document, version);
        }

        public async Task<KnowledgeIngestJobLease> AddRunningJobAsync(Guid document, Guid version)
        {
            var id = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO knowledge_ingest_jobs
                    (id, tenant_id, document_id, version_id, step, status, attempt_count, lease_owner, lease_until,
                     next_attempt_at, idempotency_key, started_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@document), UUID_TO_BIN(@version), 'chunk', 'running', 1,
                        @owner, UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, UTC_TIMESTAMP(6), @key, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", id.ToString()), ("@document", document.ToString()), ("@version", version.ToString()),
                ("@owner", LeaseOwner), ("@key", $"publish-batch:{id:N}"));
            return new KnowledgeIngestJobLease(id, Tenant, document, version, $"{Tenant:N}/{version:N}/source", "fixture.md", ".md", 1, LeaseOwner);
        }

        /// <summary>模拟同一版本的重试：任务回到运行中并持有新租约。</summary>
        public Task ResetLeaseAsync(KnowledgeIngestJobLease job)
            => ExecAsync("""
                UPDATE knowledge_ingest_jobs SET status='running', step='chunk', lease_owner=@owner, lease_until=UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE,
                    completed_at=NULL
                WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);
                """, ("@id", job.JobId.ToString()), ("@owner", job.LeaseOwner));

        /// <summary>在测试控制的事务里执行改动前的写入（标记删除 + 两个逐行循环），读出两表的行，回滚。返回快照、往返次数与耗时。</summary>
        public async Task<(Snapshot Rows, int RoundTrips, long ElapsedMs)> RunOldWritesAndRollbackAsync(KnowledgeIngestJobLease job, IReadOnlyList<KnowledgeChunk> chunks)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            int commands;
            var stopwatch = Stopwatch.StartNew();
            await using var transaction = await connection.BeginTransactionAsync();
            using (var counter = new SqlRoundTripCounter("k2-old-writes"))
            {
                await OldWritesAsync(connection, transaction, job, chunks);
                commands = counter.CommandCount;
            }
            stopwatch.Stop();
            var rows = await SnapshotAsync(connection, transaction, job.VersionId);
            await transaction.RollbackAsync();
            return (rows, commands + 1, stopwatch.ElapsedMilliseconds);
        }

        public async Task<int> RunOldWritesExpectingFailureAsync(KnowledgeIngestJobLease job, IReadOnlyList<KnowledgeChunk> chunks)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var exception = await Assert.ThrowsAsync<MySqlException>(() => OldWritesAsync(connection, transaction, job, chunks));
            await transaction.RollbackAsync();
            return exception.Number;
        }

        /// <summary>改动前 PublishIndexedVersionAsync 的写入部分副本：标记删除，然后逐行写切片、逐行写向量记录。</summary>
        private async Task OldWritesAsync(MySqlConnection connection, MySqlTransaction transaction, KnowledgeIngestJobLease job, IReadOnlyList<KnowledgeChunk> chunks)
        {
            await ExecuteAsync(connection, transaction, """
                UPDATE knowledge_embeddings e
                JOIN knowledge_document_chunks c ON c.tenant_id=e.tenant_id AND c.id=e.chunk_id
                SET e.status='deleted', e.updated_at=UTC_TIMESTAMP(6)
                WHERE c.tenant_id=UUID_TO_BIN(@tenant) AND c.version_id=UUID_TO_BIN(@version);
                UPDATE knowledge_document_chunks
                SET status='deleted', updated_at=UTC_TIMESTAMP(6)
                WHERE tenant_id=UUID_TO_BIN(@tenant) AND version_id=UUID_TO_BIN(@version);
                """, ("@tenant", job.TenantId.ToString()), ("@version", job.VersionId.ToString()));
            foreach (var chunk in chunks)
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO knowledge_document_chunks
                        (id,tenant_id,document_id,version_id,ordinal,text,heading_path,location_json,character_count,content_hash,status,created_at,updated_at)
                    VALUES (UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@document),UUID_TO_BIN(@version),@ordinal,@text,@heading,@location,@characters,@hash,'active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE text=VALUES(text), heading_path=VALUES(heading_path), location_json=VALUES(location_json),
                        character_count=VALUES(character_count), content_hash=VALUES(content_hash), status='active', updated_at=UTC_TIMESTAMP(6);
                    """, ("@id", chunk.ChunkId.ToString()), ("@tenant", job.TenantId.ToString()),
                    ("@document", job.DocumentId.ToString()), ("@version", job.VersionId.ToString()), ("@ordinal", chunk.Ordinal),
                    ("@text", chunk.Text), ("@heading", chunk.HeadingPath), ("@location", JsonSerializer.Serialize(new { value = chunk.Location })),
                    ("@characters", chunk.Text.Length), ("@hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text))).ToLowerInvariant()));
            foreach (var chunk in chunks)
            {
                var embeddingId = StableGuid($"{job.TenantId:N}:{chunk.ChunkId:N}:{embedding.Profile}");
                var vectorKey = $"{job.TenantId:N}/{job.VersionId:N}/{embedding.Profile}/{chunk.ChunkId:N}";
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO knowledge_embeddings
                        (id,tenant_id,chunk_id,profile,model,dimensions,vector_key,status,created_at,updated_at)
                    VALUES (UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@chunk),@profile,@model,@dimensions,@vector,'indexed',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE model=VALUES(model), dimensions=VALUES(dimensions), vector_key=VALUES(vector_key), status='indexed', updated_at=UTC_TIMESTAMP(6);
                    """, ("@id", embeddingId.ToString()), ("@tenant", job.TenantId.ToString()),
                    ("@chunk", chunk.ChunkId.ToString()), ("@profile", embedding.Profile), ("@model", embedding.Model),
                    ("@dimensions", embedding.Dimensions), ("@vector", vectorKey));
            }
        }

        private static async Task ExecuteAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        private static Guid StableGuid(string value)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return new Guid(hash.AsSpan(0, 16));
        }

        public async Task<Snapshot> SnapshotAsync(Guid version)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            return await SnapshotAsync(connection, null, version);
        }

        /// <summary>两表中本租户本版本的全部列（created_at、updated_at 除外），按主键排序；状态列放在最后。</summary>
        private async Task<Snapshot> SnapshotAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid version)
        {
            var chunks = await RowsAsync(connection, transaction, """
                SELECT BIN_TO_UUID(id), BIN_TO_UUID(tenant_id), BIN_TO_UUID(document_id), BIN_TO_UUID(version_id), ordinal, text, heading_path,
                       CAST(location_json AS CHAR), character_count, token_count, content_hash, status
                FROM knowledge_document_chunks WHERE tenant_id=UUID_TO_BIN(@tenant) AND version_id=UUID_TO_BIN(@version) ORDER BY id;
                """, version);
            var embeddings = await RowsAsync(connection, transaction, """
                SELECT BIN_TO_UUID(e.id), BIN_TO_UUID(e.tenant_id), BIN_TO_UUID(e.chunk_id), e.profile, e.model, e.dimensions, e.vector_key, e.status
                FROM knowledge_embeddings e JOIN knowledge_document_chunks c ON c.tenant_id=e.tenant_id AND c.id=e.chunk_id
                WHERE e.tenant_id=UUID_TO_BIN(@tenant) AND c.version_id=UUID_TO_BIN(@version) ORDER BY e.id;
                """, version);
            return new Snapshot(chunks, embeddings);
        }

        private async Task<IReadOnlyList<object?[]>> RowsAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql, Guid version)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            command.Parameters.AddWithValue("@version", version.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<object?[]>();
            while (await reader.ReadAsync())
            {
                var values = new object?[reader.FieldCount];
                for (var i = 0; i < values.Length; i++) values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(values);
            }
            return rows;
        }

        public async Task<T?> ScalarAsync<T>(string sql, Guid id)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            command.Parameters.AddWithValue("@id", id.ToString());
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? default : (T)value;
        }

        /// <summary>只删除本夹具租户的行（外键顺序）。</summary>
        public async Task CleanupAsync()
        {
            foreach (var sql in new[]
                     {
                         "DELETE FROM knowledge_embeddings WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_chunks WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "UPDATE knowledge_documents SET current_version_id=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM tenants WHERE id=UUID_TO_BIN(@tenant);"
                     })
                await ExecAsync(sql);
            try { if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响断言。 */ }
        }

        /// <summary>执行语句；@tenant 始终绑定为本夹具租户。</summary>
        public async Task ExecAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@tenant", Tenant.ToString());
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
    }
}
