using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.AppResultIntakeSqlTests;
using static Jogeoai.Tests.PlatformTransferSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 引用判定明细（12-23-domestic-channel-unify-api design §10，AC6「后台可查看条数」）：无引用与不足 80%、转备用后仍能看到主渠道那次、不含测试运行、
/// 筛选、分页与参数校验。隔离库须已执行 001–093。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class CitationCheckSqlTests
{
    [AppChannelMySqlFact]
    public Task EveryJudgedAttemptIsListedOnItsOwnChannelWithoutTestRuns() => RoutedAsync(async (pool, seedTenant) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("checks");
        var (app, web) = await AccountsAsync(pool, node, "doubao");
        var (_, site, _, _) = await PlatformTransferSqlTests.RunAsync(pool, tenant, 2, "doubao");
        var store = pool.Store(tenant);
        var query = new CitationCheckQuery(pool.Database);
        Assert.Empty((await query.ListAsync(new("doubao"))).Items);

        // Below the minimum on the App, nothing on the web: two rows of one task. The other task is qualified.
        var first = await PlatformTransferSqlTests.LeaseAsync(store, node, app);
        await store.SubmitResultAsync(Result(node, first, "key-check-1", citations: Links(7)) with { DeviceId = "AVD-doubao", CitationsDisplayed = 10 });
        var second = await PlatformTransferSqlTests.LeaseAsync(store, node, web);
        Assert.Equal(first.Id, second.Id);
        await store.SubmitResultAsync(WebResult(node, "web-doubao", second) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent });
        var good = await PlatformTransferSqlTests.LeaseAsync(store, node, await pool.BindAsync(node, "AVD-good", "doubao"));
        await store.SubmitResultAsync(Result(node, good, "key-check-2", citations: Links(8)) with { DeviceId = "AVD-good", CitationsDisplayed = 10 });
        await PlatformRouteMetricsSqlTests.TestRunAsync(pool, tenant, site, "doubao");
        var test = await PlatformTransferSqlTests.LeaseAsync(store, node, web);
        await store.SubmitResultAsync(WebResult(node, "web-doubao", test) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent });

        var page = await query.ListAsync(new(" DouBao "));
        Assert.Null(page.NextCursor);
        Assert.Equal([(PlatformRouteChannel.Web, CitationVerdict.None, false), (PlatformRouteChannel.App, CitationVerdict.BelowMinimum, true)],
            page.Items.Select(item => (item.Channel, item.Verdict, item.TransferredToBackup)));
        Assert.All(page.Items, item => Assert.Equal((first.Id, first.CheckId, tenant, site, first.PromptId, first.QuestionText, "doubao", "cancelled"),
            (item.TaskId, item.CheckId, item.Tenant.Id, item.Site.Id, item.PromptId, item.PromptText, item.PlatformKey, item.CheckStatus)));
        Assert.Equal((10, 7, CitationBasis.Reported), (page.Items[1].CitationsDisplayed, page.Items[1].CitationsUsable, page.Items[1].Basis!.Value));
        Assert.Equal((0, 0, CitationBasis.Submitted), (page.Items[0].CitationsDisplayed, page.Items[0].CitationsUsable, page.Items[0].Basis!.Value));
        Assert.False(string.IsNullOrEmpty(page.Items[0].Tenant.Name) || string.IsNullOrEmpty(page.Items[0].Site.Name));

        // The task is on the web channel now; its history still has both attempts, each on the channel that made it.
        var history = await store.GetTaskAttemptsAsync(first.Id);
        Assert.Equal(["app:citation_incomplete", "web:citation_incomplete"], history.Attempts.Select(item => $"{item.Channel}:{item.FailureCode}"));

        async Task<Guid[]> Tasks(CitationCheckQueryOptions options) => (await query.ListAsync(options)).Items.Select(item => item.TaskId).ToArray();
        Assert.Equal([good.Id], await Tasks(new("doubao", Verdict: "qualified")));
        Assert.Equal([first.Id], await Tasks(new("doubao", Channel: "APP")));
        Assert.Equal([first.Id], await Tasks(new("doubao", Verdict: "none")));
        Assert.Empty(await Tasks(new("doubao", Channel: "app", Verdict: "none")));
        Assert.Empty(await Tasks(new("qwen")));
        Assert.Empty(await Tasks(new("doubao", To: DateTimeOffset.UtcNow.AddHours(-1))));

        // One row a page; attempts at the same instant are neither lost nor repeated.
        await pool.ExecAsync("UPDATE collector_app_device_attempts SET leased_at = '2026-12-20 01:02:03.456789' WHERE node_id = @node;", ("@node", node));
        var seen = new List<(Guid, PlatformRouteChannel)>();
        string? cursor = null;
        do
        {
            var next = await query.ListAsync(new("doubao", From: new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), To: new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero), Cursor: cursor, Limit: 1));
            seen.AddRange(next.Items.Select(item => (item.TaskId, item.Channel)));
            cursor = next.NextCursor;
        } while (cursor is not null);
        Assert.Equal([(first.Id, PlatformRouteChannel.Web), (first.Id, PlatformRouteChannel.App)], seen);

        var now = DateTimeOffset.UtcNow;
        foreach (var (options, expected) in new (CitationCheckQueryOptions, string)[]
                 {
                     (new(null), "400 INVALID_QUERY"), (new("chatgpt"), "404 PLATFORM_NOT_FOUND"), (new("doubao", Channel: "api"), "400 INVALID_QUERY"), (new("doubao", Verdict: "bad"), "400 INVALID_QUERY"),
                     (new("doubao", From: now, To: now), "400 INVALID_QUERY"), (new("doubao", From: now.AddDays(-31).AddSeconds(-1), To: now), "400 INVALID_QUERY"),
                     (new("doubao", Limit: 0), "400 INVALID_LIMIT"), (new("doubao", Limit: 101), "400 INVALID_LIMIT"), (new("doubao", Cursor: "bad"), "400 INVALID_CURSOR"),
                 })
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => query.ListAsync(options));
            Assert.Equal(expected, $"{error.StatusCode} {error.Code}");
        }
        Assert.Empty((await query.ListAsync(new("doubao", From: now.AddDays(-31), To: now, Channel: "app", Verdict: "none", Limit: 100))).Items);
    });
}
