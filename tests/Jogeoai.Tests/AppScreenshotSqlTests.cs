using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppScreenshotRulesTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–086、库名含 _test）上的 App 回答长截图上传（迁移 086，design.md §5）：stored、重复与并发重复、
/// 已存后换文件、哈希不一致、没有声明哈希、stale / 别的节点 / 别的租约版本 / 未提交、任务不存在、上传窗口、存储失败、
/// 写行失败后残留的对象、未迁移的 503；每种拒绝都不写对象、不写存证行；上传前后任务、检测、结果提交与积分完全不变。
/// 未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。每个用例只用自己新建的租户、节点和绑定，
/// 结束时删除它们写下的全部行（存证行带 tenant_id 与 check_id，随租户一起删除）并核对整库每张表的行数。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class AppScreenshotSqlTests
{
    private static (string, int) Code(CollectorStoreException exception) => (exception.Code, exception.StatusCode);

    private static AppScreenshotUploadCommand Upload(string node, AppLeasedTask task, byte[] content, int? leaseVersion = null)
    {
        var (type, width, height) = AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(content));
        return new AppScreenshotUploadCommand(node, task.Id, leaseVersion ?? task.LeaseVersion, Images.Sha(content), type, width, height, content);
    }

    /// <summary>Leases the next doubao task of the binding (moving the device and platform gates out of the way first).</summary>
    private static async Task<AppLeasedTask> LeaseAsync(Pool pool, AppCollectorPoolStore store, string node, Guid binding)
    {
        await pool.AgePlatformAsync("doubao");
        await pool.AgeBindingAsync(binding);
        return (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
    }

    /// <summary>Leases a task and submits an accepted result that declares <paramref name="declared"/> as its screenshot hash.</summary>
    private static async Task<AppLeasedTask> AcceptedAsync(Pool pool, AppCollectorPoolStore store, string node, Guid binding, string? declared)
    {
        var task = await LeaseAsync(pool, store, node, binding);
        var result = Result(node, task, $"shot-{task.Id:N}") with { ScreenshotSha256 = declared };
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(result)).Disposition);
        return task;
    }

    // Everything the upload must leave alone: the tenant's checks, tasks, submissions, attempts and credit rows.
    private static async Task<string> FootprintAsync(Pool pool, Guid tenant)
    {
        var arg = ("@tenant", (object?)tenant.ToString());
        return string.Join("\n",
            await pool.RowAsync("""
                SELECT COUNT(*), COALESCE(SUM(CRC32(CONCAT_WS('|', BIN_TO_UUID(id), status, DATE_FORMAT(updated_at, '%Y%m%d%H%i%s%f'),
                       COALESCE(CAST(result_metadata AS CHAR), '-'), COALESCE(result_hash, '-'), COALESCE(answer, '-')))), 0)
                FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, arg),
            await pool.RowAsync("""
                SELECT COUNT(*), COALESCE(SUM(CRC32(CONCAT_WS('|', BIN_TO_UUID(id), status, lease_version, COALESCE(lease_owner, '-'),
                       DATE_FORMAT(updated_at, '%Y%m%d%H%i%s%f')))), 0)
                FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, arg),
            await pool.RowAsync("""
                SELECT (SELECT COUNT(*) FROM collector_result_submissions WHERE tenant_id = UUID_TO_BIN(@tenant)),
                       (SELECT COUNT(*) FROM collector_attempts WHERE tenant_id = UUID_TO_BIN(@tenant)),
                       (SELECT COUNT(*) FROM collector_app_events);
                """, arg),
            await CreditRowsAsync(pool, tenant), await AccountAsync(pool, tenant));
    }

    private static Task<long> RowsOfAsync(Pool pool, Guid check)
        => pool.CountAsync("SELECT COUNT(*) FROM app_answer_screenshots WHERE check_id = UUID_TO_BIN(@check);", ("@check", check.ToString()));

    [AppChannelMySqlFact]
    public Task AScreenshotIsStoredOnceUnderItsOwnKeyAndNothingElseChanges() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        await CycleAsync(rig, "长截图", 3, "doubao");
        var (node, _) = await pool.NodeAsync("shot");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        var storage = new MemoryObjectStorage();
        var png = Images.Png(1080, 14230, "first");
        var task = await AcceptedAsync(pool, store, node, binding, Images.Sha(png).ToUpperInvariant());
        var before = await FootprintAsync(pool, rig.Tenant);

        var stored = await store.StoreScreenshotAsync(Upload(node, task, png), storage);

        Assert.Equal(new AppScreenshotUploadResult(AppScreenshotUploadDisposition.Stored, task.CheckId, Images.Sha(png), "image/png", png.Length, 1080, 14230),
            stored);
        var key = AppScreenshotKeys.For(rig.Tenant, task.CheckId);
        Assert.Equal(png, Assert.Single(storage.Objects, item => item.Key == key).Value);
        Assert.Equal(string.Join("|", rig.Tenant, task.Id, task.LeaseVersion, node, Images.Sha(png), "image/png", png.Length, 1080, 14230, key, 1),
            await pool.RowAsync("""
                SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(collector_task_id), lease_version, node_id, sha256, content_type, byte_size, width, height,
                       storage_key, stored_at BETWEEN UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE AND UTC_TIMESTAMP(6)
                FROM app_answer_screenshots WHERE check_id = UUID_TO_BIN(@check);
                """, ("@check", task.CheckId.ToString())));

        // The same file again: duplicate, the object is not written a second time.
        Assert.Equal(stored with { Disposition = AppScreenshotUploadDisposition.Duplicate }, await store.StoreScreenshotAsync(Upload(node, task, png), storage));
        Assert.Equal(1, storage.Puts);

        // A different file after one was stored: refused, the stored file and row stay as they are.
        var other = Images.Png(1080, 14230, "second");
        Assert.Equal((AppScreenshotRules.HashMismatchCode, 409),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.StoreScreenshotAsync(Upload(node, task, other), storage))));
        Assert.Equal(png, storage.Objects[key]);
        Assert.Equal(1L, await RowsOfAsync(pool, task.CheckId));
        // Checks, tasks, submissions, attempts, events and credits are exactly as they were after the result was accepted.
        Assert.Equal(before, await FootprintAsync(pool, rig.Tenant));

        // Two uploads of the same file at the same time: one stores, the other is a duplicate; one object write.
        var webp = Images.Webp(1080, 16000, "parallel");
        var second = await AcceptedAsync(pool, store, node, binding, Images.Sha(webp));
        var middle = await FootprintAsync(pool, rig.Tenant);
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => store.StoreScreenshotAsync(Upload(node, second, webp), storage))));
        Assert.Equal([AppScreenshotUploadDisposition.Stored, AppScreenshotUploadDisposition.Duplicate],
            both.Select(item => item.Disposition).Order().ToArray());
        Assert.Equal(2, storage.Puts);
        Assert.Equal(webp, storage.Objects[AppScreenshotKeys.For(rig.Tenant, second.CheckId)]);

        Assert.Equal(middle, await FootprintAsync(pool, rig.Tenant));
    });

    // 12-21-web-channel-monitoring: a web-channel answer (web_collector, a web node through the App protocol) has the same screenshot
    // evidence as an App answer and is read by the same route; another provider's check is not.
    [AppChannelMySqlFact]
    public Task AWebChannelAnswersScreenshotIsReadLikeAnAppAnswers() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var cycle = await CycleAsync(rig, "网页截图", 1, "doubao");
        var (node, _) = await pool.NodeAsync("shot-web");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        var png = Images.Png(1080, 4000, "web");
        var task = await AcceptedAsync(pool, store, node, binding, Images.Sha(png));
        Assert.Equal(AppScreenshotUploadDisposition.Stored, (await store.StoreScreenshotAsync(Upload(node, task, png), new MemoryObjectStorage())).Disposition);
        var analytics = new AnalyticsQueryStore(pool.Database, new AnalysisStore(pool.Database));
        Task ProviderAsync(string provider, string capture) => pool.ExecAsync(
            "UPDATE visibility_checks SET provider = @provider, capture_mode = @capture WHERE id = UUID_TO_BIN(@check);",
            ("@provider", provider), ("@capture", capture), ("@check", task.CheckId.ToString()));

        Assert.NotNull(await analytics.AppScreenshotAsync(rig.Tenant, cycle.Site, task.CheckId));
        await ProviderAsync(WebChannelDefinition.Provider, WebChannelDefinition.ResultCaptureMode);
        Assert.Equal(task.CheckId, (await analytics.AppScreenshotAsync(rig.Tenant, cycle.Site, task.CheckId))?.CheckId);
        await ProviderAsync("cloro", "scraped");
        Assert.Null(await analytics.AppScreenshotAsync(rig.Tenant, cycle.Site, task.CheckId));
    });

    [AppChannelMySqlFact]
    public Task EveryRefusedUploadWritesNoObjectAndNoRow() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        await CycleAsync(rig, "拒绝", 6, "doubao");
        var (node, _) = await pool.NodeAsync("shot");
        var (stranger, _) = await pool.NodeAsync("stranger");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        var storage = new MemoryObjectStorage();
        var png = Images.Png(1080, 2000, "refused");

        var undeclared = await AcceptedAsync(pool, store, node, binding, null);
        var declared = await AcceptedAsync(pool, store, node, binding, Images.Sha(png));
        var mismatched = await AcceptedAsync(pool, store, node, binding, new string('c', 64));
        // A stale result: the lease ran out before the submission.
        var expired = await LeaseAsync(pool, store, node, binding);
        await ExpireLeaseAsync(pool, expired.Id);
        Assert.Equal(CollectorResultDisposition.Stale,
            (await store.SubmitResultAsync(Result(node, expired, $"shot-{expired.Id:N}") with { ScreenshotSha256 = Images.Sha(png) })).Disposition);
        await pool.FinishAsync(expired.Id);
        var late = Images.Jpeg(1080, 2000, "late");
        var aged = await AcceptedAsync(pool, store, node, binding, Images.Sha(late));
        // A task leased and never submitted (it keeps the device busy, so it is the last lease of the case).
        var open = await LeaseAsync(pool, store, node, binding);
        var before = await FootprintAsync(pool, rig.Tenant);

        var cases = new (AppScreenshotUploadCommand Command, string Code, int Status)[]
        {
            (Upload(node, undeclared, png), AppScreenshotRules.NotDeclaredCode, 409),
            (Upload(node, mismatched, png), AppScreenshotRules.HashMismatchCode, 409),
            (Upload(stranger, declared, png), AppScreenshotRules.ResultNotFoundCode, 404),
            (Upload(node, declared, png, declared.LeaseVersion + 1), AppScreenshotRules.ResultNotFoundCode, 404),
            (Upload(node, expired, png), AppScreenshotRules.ResultNotFoundCode, 404),
            (Upload(node, open, png), AppScreenshotRules.ResultNotFoundCode, 404),
            (Upload(node, declared, png) with { TaskId = Guid.NewGuid() }, "TASK_NOT_FOUND", 404),
        };
        foreach (var (command, code, status) in cases)
            Assert.Equal((code, status), Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.StoreScreenshotAsync(command, storage))));

        // The storage is down: 503, no row; the next attempt stores.
        storage.FailWrites = true;
        Assert.Equal((AppScreenshotRules.StorageUnavailableCode, 503),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.StoreScreenshotAsync(Upload(node, declared, png), storage))));
        Assert.Empty(storage.Objects);
        foreach (var task in new[] { undeclared, declared, mismatched, expired, open, aged })
            Assert.Equal(0L, await RowsOfAsync(pool, task.CheckId));
        Assert.Equal(before, await FootprintAsync(pool, rig.Tenant));

        // An object left at the key by an attempt whose row was never written is replaced by the declared file.
        storage.FailWrites = false;
        var key = AppScreenshotKeys.For(rig.Tenant, declared.CheckId);
        storage.Objects[key] = [1, 2, 3];
        Assert.Equal(AppScreenshotUploadDisposition.Stored, (await store.StoreScreenshotAsync(Upload(node, declared, png), storage)).Disposition);
        Assert.Equal(png, storage.Objects[key]);

        // Past the upload window (168 hours after the result was accepted): 410, nothing written.
        await pool.ExecAsync("UPDATE collector_result_submissions SET received_at = received_at - INTERVAL 169 HOUR WHERE collector_task_id = UUID_TO_BIN(@task);",
            ("@task", aged.Id.ToString()));
        Assert.Equal((AppScreenshotRules.UploadWindowClosedCode, 410),
            Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.StoreScreenshotAsync(Upload(node, aged, late), storage))));
        Assert.Equal(0L, await RowsOfAsync(pool, aged.CheckId));
        // 167 hours is still inside the window.
        await pool.ExecAsync("UPDATE collector_result_submissions SET received_at = received_at + INTERVAL 2 HOUR WHERE collector_task_id = UUID_TO_BIN(@task);",
            ("@task", aged.Id.ToString()));
        Assert.Equal(AppScreenshotUploadDisposition.Stored, (await store.StoreScreenshotAsync(Upload(node, aged, late), storage)).Disposition);
    });

    [AppChannelMySqlFact]
    public Task WithoutTheTableTheUploadAndTheReadAnswer503() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (site, _, _) = await CycleAsync(rig, "未迁移", 1, "doubao");
        var (node, _) = await pool.NodeAsync("shot");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        var storage = new MemoryObjectStorage();
        var png = Images.Png(1080, 2000, "unmigrated");
        var task = await AcceptedAsync(pool, store, node, binding, Images.Sha(png));
        var analytics = new AnalyticsQueryStore(rig.Database, new AnalysisStore(rig.Database));
        Assert.Null(await analytics.AppScreenshotAsync(rig.Tenant, site, task.CheckId));

        // The table is renamed away while this process has 086 cached as applied: the first call meets 1146, later calls re-probe.
        await pool.ExecAsync("RENAME TABLE app_answer_screenshots TO app_answer_screenshots_hidden_test;");
        try
        {
            for (var round = 0; round < 2; round++)
            {
                Assert.Equal((AppScreenshotRules.SchemaNotMigratedCode, 503),
                    Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.StoreScreenshotAsync(Upload(node, task, png), storage))));
                Assert.Equal((AppScreenshotRules.SchemaNotMigratedCode, 503),
                    Code(await Assert.ThrowsAsync<CollectorStoreException>(() => analytics.AppScreenshotAsync(rig.Tenant, site, task.CheckId))));
            }
            Assert.Empty(storage.Objects);
        }
        finally
        {
            await pool.ExecAsync("RENAME TABLE app_answer_screenshots_hidden_test TO app_answer_screenshots;");
        }
        Assert.Equal(AppScreenshotUploadDisposition.Stored, (await store.StoreScreenshotAsync(Upload(node, task, png), storage)).Disposition);
        var row = await analytics.AppScreenshotAsync(rig.Tenant, site, task.CheckId);
        Assert.Equal((Images.Sha(png), "image/png", AppScreenshotKeys.For(rig.Tenant, task.CheckId)), (row!.Sha256, row.ContentType, row.StorageKey));
        // Another tenant or another brand does not see it — including a real second brand of the same tenant.
        Assert.Null(await analytics.AppScreenshotAsync(Guid.NewGuid(), site, task.CheckId));
        Assert.Null(await analytics.AppScreenshotAsync(rig.Tenant, Guid.NewGuid(), task.CheckId));
        var sibling = await AppCycleRunSqlTests.SeedAppBrandAsync(rig, "同租户另一品牌", "doubao");
        Assert.NotEqual(site, sibling);
        Assert.Null(await analytics.AppScreenshotAsync(rig.Tenant, sibling, task.CheckId));
    });
}
