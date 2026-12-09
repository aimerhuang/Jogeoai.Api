using System.Text;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// K1：资料列表一页的补全 SQL 条数与资料数无关，返回内容与旧实现（每篇 3 条 SQL）逐字段一致。
/// 需要已执行 001–067 的隔离库 jogeoai_stage1_20260926；每个用例自建随机租户和品牌，结束时只删除本租户的行。
/// </summary>
[Collection("Knowledge isolated SQL")]
public sealed class KnowledgeDocumentHydrationSqlTests(ITestOutputHelper output)
{
    /// <summary>计数器校准：一次命令执行计 1 条；开始事务不发 Activity，提交计 1 条。</summary>
    [Stage1MySqlFact]
    public async Task CounterCalibration_CountsOneCommandPerExecution()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            using (var counter = new SqlRoundTripCounter("calibration-usage"))
            {
                await f.Store.GetUsageAsync(f.Tenant);
                Log(counter, "GetUsageAsync");
                Assert.Equal(1, counter.CommandCount);
                Assert.Equal(["Execute"], counter.Commands.Select(item => item.OperationName));
            }
            using (var counter = new SqlRoundTripCounter("calibration-transaction"))
            {
                await using (var connection = new MySqlConnection(f.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using (var command = new MySqlCommand("SELECT 1;", connection, transaction)) await command.ExecuteScalarAsync();
                    await transaction.CommitAsync();
                }
                Log(counter, "begin + SELECT 1 + commit");
                Assert.Equal(["Execute", "Commit"], counter.Commands.Select(item => item.OperationName));
            }
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task ListOfHundredDocuments_UsesAtMostFiveCommandsAndMatchesOldHydration()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            var seeded = await f.SeedVariedDocumentsAsync(100);

            CursorPage<KnowledgeDocumentView> page;
            using (var counter = new SqlRoundTripCounter("k1-new-list"))
            {
                page = await f.Store.ListDocumentsAsync(f.Tenant, f.Site, null, 100);
                Log(counter, "new ListDocumentsAsync (100 docs)");
                Assert.True(counter.CommandCount <= 5, $"ListDocumentsAsync 发出 {counter.CommandCount} 条 SQL。");
                Assert.Equal(5, counter.CommandCount);
            }
            Assert.Equal(100, page.Items.Count);
            Assert.Null(page.NextCursor);
            Assert.Equal(seeded.OrderBy(item => item.Order).Select(item => item.Id), page.Items.Select(item => item.DocumentId));

            await using var connection = new MySqlConnection(f.ConnectionString);
            await connection.OpenAsync();
            var rows = await OldHydration.ReadRowsAsync(connection, f.Tenant, page.Items.Select(item => item.DocumentId).ToArray());
            IReadOnlyList<KnowledgeDocumentView> old;
            using (var counter = new SqlRoundTripCounter("k1-old-hydrate"))
            {
                old = await OldHydration.HydrateAsync(connection, rows);
                output.WriteLine($"old hydration (100 docs): {counter.CommandCount} commands");
                Assert.Equal(200 + rows.Count(row => row.Current is not null), counter.CommandCount);
            }
            Assert.Equal(JsonSerializer.Serialize(old), JsonSerializer.Serialize(page.Items));

            // 抽查数据确实覆盖了各种情况，比较才有意义。
            var items = page.Items;
            Assert.Contains(items, item => item.SiteId is null);
            Assert.Contains(items, item => item.SiteId == f.Site);
            Assert.Contains(items, item => item.Tags.Count == 0);
            Assert.Contains(items, item => item.Tags.SequenceEqual(Fixture.MixedTagsBinaryOrder));
            Assert.Contains(items, item => item.CurrentVersionId is null && item.LatestVersion is not null);
            Assert.Contains(items, item => item.CurrentVersionId is null && item.LatestVersion is null);
            Assert.Contains(items, item => item.CurrentVersion is not null && item.LatestVersion is not null
                && item.CurrentVersion.VersionId != item.LatestVersion.VersionId);
            Assert.Contains(items, item => item.LatestVersion?.VersionNumber == 3);
            Assert.Contains(items, item => item.CurrentVersion?.ContentKind == "image");
            Assert.Contains(items, item => item.LatestVersion?.ErrorCode is not null);
            Assert.Contains(items, item => item.CurrentVersion is { ErrorCode: null, CompletedAt: not null, PageCount: not null });

            // 单篇详情（3 条补全 SQL）与旧实现一致。
            foreach (var sample in seeded.Where(item => item.Order % 7 is 0 or 2 or 4 or 5).Take(8))
            {
                var single = await f.Store.GetDocumentAsync(f.Tenant, sample.Id);
                var oldSingle = await OldHydration.HydrateAsync(connection,
                    await OldHydration.ReadRowsAsync(connection, f.Tenant, [sample.Id]));
                Assert.Equal(JsonSerializer.Serialize(oldSingle.Single()), JsonSerializer.Serialize(single));
            }
        }
        finally { await f.CleanupAsync(); }
    }

    [Stage1MySqlFact]
    public async Task EmptyPage_SendsNoHydrationSql_AndPageWithoutCurrentVersionsSendsTwo()
    {
        var f = await Fixture.CreateAsync();
        try
        {
            using (var counter = new SqlRoundTripCounter("k1-empty"))
            {
                var empty = await f.Store.ListDocumentsAsync(f.Tenant, f.Site, null, 100,
                    new KnowledgeDocumentListFilter(Tag: "no-such-tag"));
                Assert.Empty(empty.Items);
                Log(counter, "empty page");
                // 品牌校验 1 + 列表 1，补全 0。
                Assert.Equal(2, counter.CommandCount);
            }

            for (var i = 0; i < 5; i++)
            {
                var document = await f.InsertDocumentAsync(f.Site, $"无当前版本 {i}", i);
                if (i % 2 == 0) await f.InsertVersionAsync(document, 1, "pending");
            }
            using (var counter = new SqlRoundTripCounter("k1-no-current"))
            {
                var page = await f.Store.ListDocumentsAsync(f.Tenant, f.Site, null, 100);
                Assert.Equal(5, page.Items.Count);
                Assert.All(page.Items, item => Assert.Null(item.CurrentVersion));
                Assert.Equal(3, page.Items.Count(item => item.LatestVersion is not null));
                Log(counter, "page without current versions");
                // 品牌校验 1 + 列表 1 + 标签 1 + 最新版本 1。
                Assert.Equal(4, counter.CommandCount);
            }
        }
        finally { await f.CleanupAsync(); }
    }

    private void Log(SqlRoundTripCounter counter, string label)
    {
        output.WriteLine($"{label}: {counter.CommandCount} commands");
        foreach (var item in counter.Commands)
            output.WriteLine($"  {item.OperationName}: {(item.Statement is null ? string.Empty : item.Statement.ReplaceLineEndings(" ")[..Math.Min(120, item.Statement.ReplaceLineEndings(" ").Length)])}");
    }

    /// <summary>改动前的 HydrateDocumentsAsync 副本（每篇 3 条 SQL），只用于对照。</summary>
    internal static class OldHydration
    {
        public static async Task<IReadOnlyList<DocumentRow>> ReadRowsAsync(MySqlConnection connection, Guid tenant, IReadOnlyList<Guid> ids)
        {
            var byId = new Dictionary<Guid, DocumentRow>();
            var list = string.Join(", ", ids.Select((_, index) => $"UUID_TO_BIN(@d{index})"));
            await using var command = new MySqlCommand($"""
                SELECT BIN_TO_UUID(d.id), BIN_TO_UUID(d.tenant_id),
                       CASE WHEN d.site_id IS NULL THEN NULL ELSE BIN_TO_UUID(d.site_id) END,
                       CASE WHEN d.site_id IS NULL THEN 'tenant' ELSE 'site' END,
                       CASE WHEN d.folder_id IS NULL THEN NULL ELSE BIN_TO_UUID(d.folder_id) END,
                       d.title, d.status, d.language, d.document_type, d.product_key, d.effective_at, d.expires_at,
                       CASE WHEN d.current_version_id IS NULL THEN NULL ELSE BIN_TO_UUID(d.current_version_id) END,
                       d.created_at, d.updated_at, d.config_version, d.source_kind, d.source_url
                FROM knowledge_documents d
                WHERE d.tenant_id = UUID_TO_BIN(@tenant) AND d.id IN ({list});
                """, connection);
            command.Parameters.AddWithValue("@tenant", tenant.ToString());
            for (var index = 0; index < ids.Count; index++) command.Parameters.AddWithValue($"@d{index}", ids[index].ToString());
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = new DocumentRow(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), reader.GetString(3),
                    reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetDateTime(10), reader.IsDBNull(11) ? null : reader.GetDateTime(11),
                    reader.IsDBNull(12) ? null : Guid.Parse(reader.GetString(12)), reader.GetDateTime(13), reader.GetDateTime(14), reader.GetInt32(15),
                    reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetString(17));
                byId[row.Id] = row;
            }
            return ids.Select(id => byId[id]).ToArray();
        }

        public static async Task<IReadOnlyList<KnowledgeDocumentView>> HydrateAsync(MySqlConnection connection, IEnumerable<DocumentRow> rows)
        {
            var result = new List<KnowledgeDocumentView>();
            foreach (var row in rows)
            {
                var tags = new List<string>();
                await using (var tagCommand = new MySqlCommand("SELECT tag FROM knowledge_document_tags WHERE tenant_id=UUID_TO_BIN(@tenant) AND document_id=UUID_TO_BIN(@document) ORDER BY tag;", connection))
                { tagCommand.Parameters.AddWithValue("@tenant", row.Tenant.ToString()); tagCommand.Parameters.AddWithValue("@document", row.Id.ToString()); await using var tagReader = await tagCommand.ExecuteReaderAsync(); while (await tagReader.ReadAsync()) tags.Add(tagReader.GetString(0)); }
                KnowledgeVersionView? version = null;
                if (row.Current is not null)
                {
                    await using var versionCommand = new MySqlCommand("""
                        SELECT BIN_TO_UUID(id), version_number, original_file_name, extension, detected_content_type, byte_length, sha256,
                          status, error_code, error_message, character_count, page_count, created_at, completed_at, content_kind
                        FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@version) LIMIT 1;
                        """, connection);
                    versionCommand.Parameters.AddWithValue("@tenant", row.Tenant.ToString()); versionCommand.Parameters.AddWithValue("@version", row.Current.Value.ToString());
                    await using var vr = await versionCommand.ExecuteReaderAsync();
                    if (await vr.ReadAsync()) version = ReadVersion(vr);
                }
                KnowledgeVersionView? latestVersion;
                await using (var latestCommand = new MySqlCommand("""
                    SELECT BIN_TO_UUID(id), version_number, original_file_name, extension, detected_content_type, byte_length, sha256,
                      status, error_code, error_message, character_count, page_count, created_at, completed_at, content_kind
                    FROM knowledge_document_versions
                    WHERE tenant_id=UUID_TO_BIN(@tenant) AND document_id=UUID_TO_BIN(@document)
                    ORDER BY version_number DESC LIMIT 1;
                    """, connection))
                {
                    latestCommand.Parameters.AddWithValue("@tenant", row.Tenant.ToString());
                    latestCommand.Parameters.AddWithValue("@document", row.Id.ToString());
                    await using var latestReader = await latestCommand.ExecuteReaderAsync();
                    latestVersion = await latestReader.ReadAsync() ? ReadVersion(latestReader) : null;
                }
                result.Add(new KnowledgeDocumentView(row.Id, row.Tenant, row.Site, row.Scope, row.Folder, row.Title, row.Status, row.Language, row.Type, row.Product,
                    tags, ToOffset(row.Effective), ToOffset(row.Expires), row.Current, version, ToOffset(row.Created)!.Value, ToOffset(row.Updated)!.Value, row.ConfigVersion, latestVersion,
                    row.SourceKind, row.SourceUrl));
            }
            return result;
        }

        private static KnowledgeVersionView ReadVersion(MySqlDataReader reader) => new(Guid.Parse(reader.GetString(0)), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.IsDBNull(11) ? null : reader.GetInt32(11), ToOffset(reader.GetDateTime(12))!.Value, reader.IsDBNull(13) ? null : ToOffset(reader.GetDateTime(13)),
            reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : "text");

        private static DateTimeOffset? ToOffset(DateTime? value) => value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
    }

    internal sealed record DocumentRow(Guid Id, Guid Tenant, Guid? Site, string Scope, Guid? Folder, string Title, string Status,
        string Language, string Type, string? Product, DateTime? Effective, DateTime? Expires, Guid? Current, DateTime Created, DateTime Updated,
        int ConfigVersion, string SourceKind, string? SourceUrl);

    private sealed record Seeded(Guid Id, int Order);

    /// <summary>每个用例一个新租户和品牌；直接插入资料、版本和标签，结束时只删除本租户的行。</summary>
    private sealed class Fixture
    {
        /// <summary>同一篇资料的混合标签按 utf8mb4_0900_bin 排序后的顺序（数字 &lt; 大写 &lt; 下划线 &lt; 小写 &lt; 中文）。</summary>
        public static readonly string[] MixedTagsBinaryOrder = ["10", "2", "Beta", "Zeta", "_x", "alpha", "中文", "标签"];

        private readonly string storageRoot = Path.Combine(Path.GetTempPath(), $"jogeoai-knowledge-hydration-{Guid.NewGuid():N}");

        private Fixture(string connectionString)
        {
            ConnectionString = connectionString;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Knowledge:StorageRoot"] = storageRoot
            }).Build();
            Store = new KnowledgeStore(new MySqlDatabase(connectionString), new LocalObjectStorage(configuration),
                new DeterministicEmbeddingProvider(), new InMemoryVectorIndex());
        }

        public string ConnectionString { get; }
        public Guid Tenant { get; } = Guid.NewGuid();
        public Guid Site { get; } = Guid.NewGuid();
        public KnowledgeStore Store { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION")!;
            Assert.Equal("jogeoai_stage1_20260926", new MySqlConnectionStringBuilder(connectionString).Database);
            var fixture = new Fixture(connectionString);
            await fixture.ExecAsync("""
                INSERT INTO tenants (id, name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@tenant), 'knowledge hydration fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO sites (id, tenant_id, host, display_name, status, created_at, updated_at)
                VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), NULL, 'Knowledge hydration fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """);
            return fixture;
        }

        /// <summary>
        /// 造 count 篇资料，按序号覆盖：公司级与品牌级、无标签与混合标签、无版本、无当前版本、最新版本不是当前版本、
        /// 多个版本、图片版本、错误字段为空或非空、元数据可空字段。Order 越小 updated_at 越新，即列表顺序。
        /// </summary>
        public async Task<IReadOnlyList<Seeded>> SeedVariedDocumentsAsync(int count)
        {
            var seeded = new List<Seeded>();
            for (var i = 0; i < count; i++)
            {
                var site = i % 10 < 3 ? (Guid?)null : Site;
                var id = await InsertDocumentAsync(site, $"资料 {i:D3} Title", i,
                    product: i % 4 == 0 ? $"SKU-{i}" : null,
                    effective: i % 6 == 1 ? new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc) : null,
                    expires: i % 6 == 1 ? new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc) : null,
                    sourceKind: i % 9 == 4 ? "link" : "upload", sourceUrl: i % 9 == 4 ? $"https://example.test/{i}" : null,
                    status: i % 7 == 0 ? "pending" : "ready");
                seeded.Add(new Seeded(id, i));
                if (i % 5 != 0)
                {
                    var tags = i % 5 == 1 ? MixedTagsBinaryOrder.AsEnumerable().Reverse().ToArray() : [$"tag-{i % 3}", $"Tag{i}"];
                    foreach (var tag in tags) await InsertTagAsync(id, tag);
                }
                switch (i % 7)
                {
                    case 0: // 没有任何版本。
                        break;
                    case 1: // 只有一个待处理版本，没有当前版本。
                        await InsertVersionAsync(id, 1, "pending");
                        break;
                    case 2: // 当前是第 1 版，最新的第 2 版失败。
                        await SetCurrentAsync(id, await InsertVersionAsync(id, 1, "ready", completed: true, characters: 1200, pages: 3));
                        await InsertVersionAsync(id, 2, "failed", errorCode: "KNOWLEDGE_PARSE_FAILED", errorMessage: "解析失败：第 2 页无法读取。");
                        break;
                    case 3: // 三个版本，当前就是最新的第 3 版。
                        await InsertVersionAsync(id, 1, "ready", completed: true);
                        await InsertVersionAsync(id, 2, "ready", completed: true);
                        await SetCurrentAsync(id, await InsertVersionAsync(id, 3, "ready", completed: true, characters: 88));
                        break;
                    case 4: // 图片版本。
                        await SetCurrentAsync(id, await InsertVersionAsync(id, 1, "ready", completed: true, contentKind: "image"));
                        break;
                    case 5: // 当前是第 1 版，后面还有第 2、3 版在处理。
                        await SetCurrentAsync(id, await InsertVersionAsync(id, 1, "ready", completed: true));
                        await InsertVersionAsync(id, 2, "failed", errorCode: "KNOWLEDGE_INDEX_FAILED", errorMessage: null);
                        await InsertVersionAsync(id, 3, "indexing", characters: 10);
                        break;
                    default: // 单个完整版本。
                        await SetCurrentAsync(id, await InsertVersionAsync(id, 1, "ready", completed: true, characters: 500, pages: 1));
                        break;
                }
            }
            return seeded;
        }

        public async Task<Guid> InsertDocumentAsync(Guid? site, string title, int order, string? product = null, DateTime? effective = null,
            DateTime? expires = null, string sourceKind = "upload", string? sourceUrl = null, string status = "ready")
        {
            var id = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO knowledge_documents (id, tenant_id, site_id, title, status, language, document_type, product_key,
                    effective_at, expires_at, source_kind, source_url, config_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@doc_site), @title, @status, 'zh-CN', 'manual', @product,
                    @effective, @expires, @source_kind, @source_url, @config, UTC_TIMESTAMP(6) - INTERVAL 1 DAY,
                    UTC_TIMESTAMP(6) - INTERVAL @order SECOND);
                """, ("@id", id.ToString()), ("@doc_site", site?.ToString()), ("@title", title), ("@status", status), ("@product", product),
                ("@effective", effective), ("@expires", expires), ("@source_kind", sourceKind), ("@source_url", sourceUrl),
                ("@config", 1 + order % 3), ("@order", order + 1));
            return id;
        }

        public async Task<Guid> InsertVersionAsync(Guid document, int number, string status, bool completed = false, int? characters = null,
            int? pages = null, string? errorCode = null, string? errorMessage = null, string contentKind = "text")
        {
            var id = Guid.NewGuid();
            var image = contentKind == "image";
            await ExecAsync("""
                INSERT INTO knowledge_document_versions
                    (id, tenant_id, document_id, version_number, original_file_name, extension, detected_content_type,
                     byte_length, sha256, object_key, status, error_code, error_message, character_count, page_count,
                     completed_at, created_at, content_kind)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@document), @number, @file, @extension, @type,
                        @bytes, @sha, @object_key, @status, @error_code, @error_message, @characters, @pages,
                        CASE WHEN @completed = 1 THEN UTC_TIMESTAMP(6) - INTERVAL @number MINUTE ELSE NULL END,
                        UTC_TIMESTAMP(6) - INTERVAL (10 - @number) MINUTE, @kind);
                """, ("@id", id.ToString()), ("@document", document.ToString()), ("@number", number),
                ("@file", image ? $"图片-{number}.png" : $"资料-{number}.pdf"), ("@extension", image ? ".png" : ".pdf"),
                ("@type", image ? "image/png" : "application/pdf"), ("@bytes", 1000 + number), ("@sha", new string((char)('a' + number), 64)),
                ("@object_key", $"{Tenant:N}/{id:N}/source"), ("@status", status), ("@error_code", errorCode), ("@error_message", errorMessage),
                ("@characters", characters), ("@pages", pages), ("@completed", completed ? 1 : 0), ("@kind", contentKind));
            return id;
        }

        public Task InsertTagAsync(Guid document, string tag)
            => ExecAsync("INSERT INTO knowledge_document_tags (tenant_id, document_id, tag, created_at) VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@document), @tag, UTC_TIMESTAMP(6));",
                ("@document", document.ToString()), ("@tag", tag));

        public Task SetCurrentAsync(Guid document, Guid version)
            => ExecAsync("UPDATE knowledge_documents SET current_version_id=UUID_TO_BIN(@version) WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@document);",
                ("@document", document.ToString()), ("@version", version.ToString()));

        /// <summary>只删除本夹具租户的行（外键顺序）。</summary>
        public async Task CleanupAsync()
        {
            foreach (var sql in new[]
                     {
                         "DELETE FROM knowledge_ingest_jobs WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_tags WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "UPDATE knowledge_documents SET current_version_id=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_document_versions WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM knowledge_documents WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM sites WHERE tenant_id=UUID_TO_BIN(@tenant);",
                         "DELETE FROM tenants WHERE id=UUID_TO_BIN(@tenant);"
                     })
                await ExecAsync(sql);
            try { if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响断言。 */ }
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
