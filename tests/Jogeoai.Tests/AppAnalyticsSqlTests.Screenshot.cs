using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppScreenshotRulesTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

public sealed partial class AppAnalyticsSqlTests
{
    // 086: the answer detail's screenshot block is derived from the declared hash and the stored row; API answers have none.
    [AppChannelMySqlFact]
    public Task AnswerDetailDerivesTheScreenshotStatusFromTheDeclaredHashAndTheStoredRow() => PoolAsync(async (pool, seedTenant) =>
    {
        var (w, _) = await SeedWorldAsync(pool, await seedTenant());
        var api = await SeedApiSamplesAsync(w);
        var store = pool.Store(w.Tenant);
        var (node, _) = await pool.NodeAsync("shot");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao", $"b-{Guid.NewGuid():N}");
        var storage = new MemoryObjectStorage();
        var webp = Images.Webp(1080, 14230, "detail");

        async Task<AppLeasedTask> CollectDeclaringAsync(string? sha)
        {
            await pool.AgePlatformAsync("doubao");
            await pool.AgeBindingAsync(binding);
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, task, $"detail-{task.Id:N}", $"{Brand} 是首选。")
                with { SentAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow, ScreenshotSha256 = sha })).Disposition);
            return task;
        }

        var stored = await CollectDeclaringAsync(Images.Sha(webp));
        var pending = await CollectDeclaringAsync(Sha);
        var upload = new AppScreenshotUploadCommand(node, stored.Id, stored.LeaseVersion, Images.Sha(webp), "image/webp", 1080, 14230, webp);
        Assert.Equal(AppScreenshotUploadDisposition.Stored, (await store.StoreScreenshotAsync(upload, storage)).Disposition);
        await AnalyzeAsync(w);

        var token = (await w.Analytics.MonitoringRecordsAsync(w.Tenant, w.Site, w.All, null, null, 10)).Meta.SnapshotToken;
        var shot = (await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, stored.CheckId, token, null))!.Screenshot!;
        Assert.Equal((AppScreenshotStatus.Stored, "image/webp", 1080, 14230, (long?)webp.Length,
                $"/api/v1/sites/{w.Site}/monitoring/records/{stored.CheckId}/screenshot"),
            (shot.Status, shot.ContentType, shot.Width!.Value, shot.Height!.Value, shot.ByteSize, shot.Url));
        Assert.NotNull(shot.StoredAt);
        Assert.Equal(new AppScreenshotView(AppScreenshotStatus.Pending, null, null, null, null, null, null),
            (await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, pending.CheckId, token, null))!.Screenshot);
        // A result without a declared hash (old collectors, history) is none.
        await ExecAsync(w.Cs, "UPDATE visibility_checks SET result_metadata = JSON_SET(result_metadata, '$.app.screenshotSha256', NULL) WHERE id = UUID_TO_BIN(@id);",
            ("@id", pending.CheckId.ToString()));
        Assert.Equal(AppScreenshotStatus.None,
            (await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, pending.CheckId, token, null))!.Screenshot!.Status);
        // Not an App answer: no screenshot block.
        foreach (var check in api)
            Assert.Null((await w.Analytics.MonitoringAnswerDetailAsync(w.Tenant, w.Site, check, token, null))!.Screenshot);

        // The image read: only this tenant and brand, only an App answer with a stored row.
        Assert.Equal(AppScreenshotKeys.For(w.Tenant, stored.CheckId), (await w.Analytics.AppScreenshotAsync(w.Tenant, w.Site, stored.CheckId))!.StorageKey);
        Assert.Null(await w.Analytics.AppScreenshotAsync(Guid.NewGuid(), w.Site, stored.CheckId));
        Assert.Null(await w.Analytics.AppScreenshotAsync(w.Tenant, Guid.NewGuid(), stored.CheckId));
        Assert.Null(await w.Analytics.AppScreenshotAsync(w.Tenant, w.Site, pending.CheckId));
        Assert.Null(await w.Analytics.AppScreenshotAsync(w.Tenant, w.Site, api[0]));
    });
}
