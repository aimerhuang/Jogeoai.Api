using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 过期快照清理的隔离库测试（JOGEOAI_STAGE1_TEST_CONNECTION，库名必须是 jogeoai_stage1_20260926，已执行 001–067）。
/// 清理是全库范围的，断言只针对本用例造的行；每个用例新建自己的租户、品牌与分析版本，并在 finally 删除自己留下的行。
/// </summary>
public sealed class AnalyticsSnapshotCleanupSqlTests(ITestOutputHelper output)
{
    private const string DatabaseName = "jogeoai_stage1_20260926";
    private const int DefaultPassCapacity = 500 * 20;

    [Stage1MySqlFact]
    public async Task PassDeletesOnlySnapshotsExpiredBeyondGraceTogetherWithTheirProjectionRows()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var site = await CreateSiteAsync(database, cs);
        try
        {
            var now = DateTime.UtcNow;
            var beyond = await SeedAsync(cs, site, 3, now.AddHours(-2));
            var withinGrace = await SeedAsync(cs, site, 3, now.AddMinutes(-30));
            var live = await SeedAsync(cs, site, 3, now.AddMinutes(10));
            var withChildren = await SeedAsync(cs, site, 2, now.AddHours(-3));
            foreach (var hash in withChildren) await AddProjectionAsync(cs, hash);
            Assert.Equal(2, await CountAsync(cs, "analytics_snapshot_projections", withChildren));

            // 一轮；只有当库里另有超过一轮上限的积压时才继续，保证本用例的行被处理到。
            var worker = Worker(database, new AnalyticsSnapshotCleanupOptions());
            for (var pass = 0; pass < 50 && await worker.RunPassAsync(now) == DefaultPassCapacity; pass++) { }

            Assert.Equal(0, await CountAsync(cs, "analytics_snapshots", beyond));
            Assert.Equal(0, await CountAsync(cs, "analytics_snapshots", withChildren));
            Assert.Equal(0, await CountAsync(cs, "analytics_snapshot_projections", withChildren));
            Assert.Equal(3, await CountAsync(cs, "analytics_snapshots", withinGrace));
            Assert.Equal(3, await CountAsync(cs, "analytics_snapshots", live));
        }
        finally { await CleanupSiteAsync(cs, site); }
    }

    [Stage1MySqlFact]
    public async Task PassIsBoundedByBatchSizeAndBatchCountAndTheNextPassContinues()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var site = await CreateSiteAsync(database, cs);
        try
        {
            // 用远早于真实快照的时钟，截止时间之前只有本用例的行，结果不受库里其他过期快照影响。
            var expires = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var now = expires.AddHours(1).AddSeconds(1);
            Assert.Equal(0, await ScalarAsync(cs, "SELECT COUNT(*) FROM analytics_snapshots WHERE expires_at < @cutoff;",
                ("@cutoff", now.AddHours(-1))));
            var rows = await SeedAsync(cs, site, 35, expires);
            var worker = Worker(database, new AnalyticsSnapshotCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 2 });

            Assert.Equal(20, await worker.RunPassAsync(now));
            Assert.Equal(15, await CountAsync(cs, "analytics_snapshots", rows));
            Assert.Equal(15, await worker.RunPassAsync(now));
            Assert.Equal(0, await CountAsync(cs, "analytics_snapshots", rows));
            Assert.Equal(0, await worker.RunPassAsync(now));
        }
        finally { await CleanupSiteAsync(cs, site); }
    }

    [Stage1MySqlFact]
    public async Task TokenOfADeletedSnapshotStillReturnsSnapshotExpired()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var site = await CreateSiteAsync(database, cs);
        try
        {
            var issued = await new AnalyticsQueryStore(database, new AnalysisStore(database))
                .VisibilityAsync(site.Tenant, site.Id, new AnalyticsFilterRequest(), null);
            var token = issued.Meta.SnapshotToken;
            string[] hash = [TokenHash(token)];
            Assert.Equal(1, await CountAsync(cs, "analytics_snapshots", hash));
            var now = DateTime.UtcNow;
            await ExecuteAsync(cs, "UPDATE analytics_snapshots SET expires_at = @expires WHERE token_hash = @hash AND site_id = UUID_TO_BIN(@site);",
                ("@expires", now.AddHours(-2)), ("@hash", hash[0]), ("@site", site.Id.ToString()));

            // 新的查询存储实例模拟缓存未命中（或另一个 API 实例）；删除前后都返回 409 SNAPSHOT_EXPIRED。
            Assert.Equal(("SNAPSHOT_EXPIRED", 409), await QueryFailureAsync(database, site, token));
            var worker = Worker(database, new AnalyticsSnapshotCleanupOptions());
            for (var pass = 0; pass < 50 && await worker.RunPassAsync(now) == DefaultPassCapacity; pass++) { }
            Assert.Equal(0, await CountAsync(cs, "analytics_snapshots", hash));
            Assert.Equal(("SNAPSHOT_EXPIRED", 409), await QueryFailureAsync(database, site, token));
        }
        finally { await CleanupSiteAsync(cs, site); }
    }

    /// <summary>测量（不设耗时阈值）：积压 20,000 行时，单独签发与边清理边签发各 50 次，记录中位数与最大值。</summary>
    [Stage1MySqlFact]
    public async Task IssuanceLatencyWhileCleaningABacklogOf20000Snapshots()
    {
        const int backlog = 20_000;
        const int issues = 50;
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var site = await CreateSiteAsync(database, cs);
        try
        {
            var now = DateTime.UtcNow;
            var seeding = Stopwatch.StartNew();
            await SeedAsync(cs, site, backlog, now.AddHours(-2));
            seeding.Stop();
            var cutoff = now.AddHours(-1);
            Assert.Equal(backlog, await OwnExpiredAsync(cs, site, cutoff));
            var analytics = new AnalyticsQueryStore(database, new AnalysisStore(database));
            // 预热（连接池、JIT、模型可见性缓存），不计入。
            await analytics.VisibilityAsync(site.Tenant, site.Id, new AnalyticsFilterRequest(), null);

            var alone = new List<double>();
            for (var i = 0; i < issues; i++) alone.Add(await IssueAsync(analytics, site));

            var worker = Worker(database, new AnalyticsSnapshotCleanupOptions());
            var cleanupClock = Stopwatch.StartNew();
            var passes = new List<int>();
            var cleanup = Task.Run(async () =>
            {
                for (var pass = 0; pass < 50; pass++)
                {
                    var deleted = await worker.RunPassAsync(now);
                    passes.Add(deleted);
                    if (deleted < DefaultPassCapacity) break;
                }
                cleanupClock.Stop();
            });
            var during = new List<double>();
            var overlapped = 0;
            for (var i = 0; i < issues; i++)
            {
                if (!cleanup.IsCompleted) overlapped++;
                during.Add(await IssueAsync(analytics, site));
            }
            await cleanup;

            Assert.Equal(0, await OwnExpiredAsync(cs, site, cutoff));
            Assert.Equal(issues * 2 + 1, await ScalarAsync(cs,
                "SELECT COUNT(*) FROM analytics_snapshots WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
                ("@tenant", site.Tenant.ToString()), ("@site", site.Id.ToString())));
            output.WriteLine($"seed {backlog} rows: {seeding.ElapsedMilliseconds} ms");
            output.WriteLine($"issue alone ({alone.Count}): median {Median(alone):F1} ms, max {alone.Max():F1} ms");
            output.WriteLine($"issue during cleanup ({during.Count}, {overlapped} started while cleanup ran): "
                + $"median {Median(during):F1} ms, max {during.Max():F1} ms");
            output.WriteLine($"cleanup: passes [{string.Join(", ", passes)}], {passes.Sum()} rows, {cleanupClock.ElapsedMilliseconds} ms");
        }
        finally { await CleanupSiteAsync(cs, site); }
    }

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_STAGE1_TEST_CONNECTION。");
        Assert.Equal(DatabaseName, new MySqlConnectionStringBuilder(value!).Database);
        return value!;
    }

    private static AnalyticsSnapshotCleanupWorker Worker(MySqlDatabase database, AnalyticsSnapshotCleanupOptions options)
        => new(NullLogger<AnalyticsSnapshotCleanupWorker>.Instance, new AnalyticsSnapshotCleanupStore(database), Options.Create(options));

    private static async Task<double> IssueAsync(AnalyticsQueryStore analytics, Fixture site)
    {
        var clock = Stopwatch.StartNew();
        await analytics.VisibilityAsync(site.Tenant, site.Id, new AnalyticsFilterRequest(), null);
        return clock.Elapsed.TotalMilliseconds;
    }

    private static async Task<(string Code, int Status)> QueryFailureAsync(MySqlDatabase database, Fixture site, string token)
    {
        var fresh = new AnalyticsQueryStore(database, new AnalysisStore(database));
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            fresh.VisibilityAsync(site.Tenant, site.Id, new AnalyticsFilterRequest(), token));
        return (error.Code, error.StatusCode);
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static string TokenHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed record Fixture(Guid Tenant, Guid Id, Guid Release);

    private static async Task<Fixture> CreateSiteAsync(MySqlDatabase database, string cs)
    {
        var tenant = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), 'snapshot cleanup fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()));
        var brand = await new ManagementStore(database).CreateBrandAsync(tenant, new BrandWrite("Cleanup Brand",
            $"{tenant:N}.cleanup.test", TimeZone: "UTC", Description: "测试品牌提供设备与服务。"));
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await AnalysisEnqueue.EnsureSiteStateAsync(connection, transaction, tenant, brand.SiteId, CancellationToken.None);
            await transaction.CommitAsync();
        }
        await using var release = new MySqlCommand(
            "SELECT BIN_TO_UUID(published_release_id) FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site);", connection);
        release.Parameters.AddWithValue("@site", brand.SiteId.ToString());
        return new Fixture(tenant, brand.SiteId, Guid.Parse((string)(await release.ExecuteScalarAsync())!));
    }

    /// <summary>直接插入 count 行快照，第 n 行的过期时间为 expires 减 n 秒；返回各行的 token_hash。</summary>
    private static async Task<IReadOnlyList<string>> SeedAsync(string cs, Fixture site, int count, DateTime expires)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await ExecuteAsync(cs, """
            SET SESSION cte_max_recursion_depth = 100000;
            INSERT INTO analytics_snapshots (token_hash, tenant_id, site_id, release_id, subject_config_version,
                current_subject_config_version, filter_hash, filter_json, arrival_watermark, analysis_watermark, as_of, expires_at)
            WITH RECURSIVE seq (n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM seq WHERE n + 1 < @count)
            SELECT SHA2(CONCAT(@prefix, ':', n), 256), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@release), 1, 1,
                SHA2('{}', 256), JSON_OBJECT(), 0, 0, @expires - INTERVAL n SECOND - INTERVAL 15 MINUTE, @expires - INTERVAL n SECOND
            FROM seq;
            """, ("@count", count), ("@prefix", prefix), ("@tenant", site.Tenant.ToString()), ("@site", site.Id.ToString()),
            ("@release", site.Release.ToString()), ("@expires", expires));
        return Enumerable.Range(0, count).Select(n => TokenHash($"{prefix}:{n}")).ToArray();
    }

    private static Task AddProjectionAsync(string cs, string hash) => ExecuteAsync(cs, """
        INSERT INTO analytics_snapshot_projections (token_hash, projection_kind, tenant_id, site_id, projection_version,
            category_rules_version, ownership_rules_version, placeholder_rules_version, url_normalization_version, created_at, expires_at)
        SELECT token_hash, 'citation-domains', tenant_id, site_id, 'test', 'test', 'test', 'test', 'test', as_of, expires_at
        FROM analytics_snapshots WHERE token_hash = @hash;
        """, ("@hash", hash));

    private static async Task<long> CountAsync(string cs, string table, IReadOnlyList<string> hashes)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        var keys = string.Join(", ", hashes.Select((_, index) => "@h" + index));
        await using var command = new MySqlCommand($"SELECT COUNT(*) FROM {table} WHERE token_hash IN ({keys});", connection);
        for (var index = 0; index < hashes.Count; index++) command.Parameters.AddWithValue("@h" + index, hashes[index]);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static Task<long> OwnExpiredAsync(string cs, Fixture site, DateTime cutoff) => ScalarAsync(cs, """
        SELECT COUNT(*) FROM analytics_snapshots
        WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND expires_at < @cutoff;
        """, ("@tenant", site.Tenant.ToString()), ("@site", site.Id.ToString()), ("@cutoff", cutoff));

    private static async Task<long> ScalarAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CleanupSiteAsync(string cs, Fixture site)
    {
        // 每条语句都限定在本用例新建的租户与品牌上；顺序按外键依赖。
        string[] statements =
        [
            "DELETE FROM analytics_snapshot_projections WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analytics_snapshots WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analysis_jobs WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM site_analysis_state WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM analysis_releases WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM subject_config_revisions WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM subject_terms WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM site_brand_settings WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM onboarding_progress WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);",
            "DELETE FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);",
            "DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant);"
        ];
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (var sql in statements)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@tenant", site.Tenant.ToString());
            command.Parameters.AddWithValue("@site", site.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
