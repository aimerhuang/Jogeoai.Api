using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 全平台任务大盘概览（Trellis 12-12-admin-monitoring-overview，第 2 波）在隔离库上的行为：真实 Store + 真实 SQL。
/// 「现在」由手动时钟给出，检测、轮次、采集任务的时间全部显式写入。每个用例开始与结束时清空本类造的数据（系统租户的迁移种子保留），
/// 所以合计可以精确断言。缓存用例不连数据库。
/// </summary>
[Collection(AdminMonitoringSqlCollection.Name)]
public sealed class AdminMonitoringOverviewSqlTests
{
    // 北京时间 2026-08-20 12:00。
    private static readonly DateTimeOffset Now = new(2026, 8, 20, 4, 0, 0, TimeSpan.Zero);
    // 北京时间 2026-08-20 00:00。
    private static readonly DateTimeOffset Midnight = new(2026, 8, 19, 16, 0, 0, TimeSpan.Zero);

    // 验收标准 1：同一时刻 window=today 的合计与实时合计，等于品牌目录翻完全部页后各行今日检测数之和（系统租户开关开、关各一次）。
    [AdminMonitoringDatabaseFact]
    public async Task TodayAndLiveTotalsEqualTheSumOfTheBrandDirectory()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var main = await s.TenantAsync("主租户");
        var frozen = await s.TenantAsync("冻结租户", TenantStatuses.Frozen);
        var gone = await s.TenantAsync("已删除租户");
        await SeedDayAsync(s, main, await s.BrandAsync(main, "主品牌一"));
        await SeedDayAsync(s, main, await s.BrandAsync(main, "主品牌二"));
        await SeedDayAsync(s, frozen, await s.BrandAsync(frozen, "冻结品牌"));
        await SeedDayAsync(s, gone, await s.BrandAsync(gone, "已删除租户的品牌"));
        await s.DeleteTenantAsync(gone);
        // 系统租户：公开榜单租户正常计数；采集器验证租户不写到达记录，成功检测在开关打开时也不计入已完成。
        await SeedDayAsync(s, SystemTenants.All[2], await s.BrandAsync(SystemTenants.All[2], "公开榜单测试品牌"));
        await SeedDayAsync(s, CollectorVerificationDefinition.TenantId, await s.BrandAsync(CollectorVerificationDefinition.TenantId, "验证题测试品牌"));

        var directory = new AdminSiteDirectoryStore(s.Database, Clock(Now));
        var rows = new List<AdminSiteListItem>();
        string? cursor = null;
        do
        {
            var page = await directory.ListAsync(new(Cursor: cursor, Limit: 2));
            rows.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        foreach (var include in new[] { false, true })
        {
            var overview = await s.Store(Now).GetOverviewAsync(new(Window: "today", IncludeSystemTenants: include));
            var counted = rows.Where(row => include || !SystemTenants.IsSystem(row.TenantId)).Select(row => row.Today).ToArray();
            var window = overview.Window!;
            Assert.Equal((counted.Sum(t => t.Completed), counted.Sum(t => t.Failed), counted.Sum(t => t.NotCollected)),
                (window.Completed, window.Failed, window.NotCollected));
            Assert.Equal((counted.Sum(t => t.Queued), counted.Sum(t => t.Running)), (overview.Live.Queued, overview.Live.Running));
            Assert.Equal(include, overview.IncludeSystemTenants);
            Assert.Equal(AdminSiteRules.BeijingDay(Now), (window.From, window.To));
            // 不是在比较一堆零：每个品牌 2 条已完成、2 条失败、1 条未采集、3 条排队中、3 条执行中。
            var brands = include ? 5 : 3;
            Assert.Equal((2L * brands - (include ? 2 : 0), 2L * brands, 1L * brands, 3L * brands, 3L * brands),
                (window.Completed, window.Failed, window.NotCollected, overview.Live.Queued, overview.Live.Running));
            // 合计等于各组之和。
            Assert.Equal(window.Completed, window.Platforms.SelectMany(platform => platform.Channels).Sum(row => row.Completed));
            Assert.Equal(overview.Live.Queued, overview.Live.Platforms.SelectMany(platform => platform.Channels).Sum(row => row.Queued));
        }
        // 进行中的轮次与租户：已删除租户不计，系统租户只在开关打开时计入。
        var closed = (await s.Store(Now).ReadLiveAsync(new(true), CancellationToken.None));
        var open = (await s.Store(Now).ReadLiveAsync(new(false), CancellationToken.None));
        Assert.Equal((3L, 2L), (closed.ActiveRuns, closed.ActiveTenants));
        Assert.Equal((5L, 4L), (open.ActiveRuns, open.ActiveTenants));
    }

    // 验收标准 2：单个品牌限定范围的实时读取，与租户侧任务透视（collectionScope=all，不套用模型与渠道开关）的排队中、执行中、两项分析中一致；
    // 另有 038 口碑表探测为否时口碑计数为 0。
    [AdminMonitoringDatabaseFact]
    public async Task LiveNumbersOfOneBrandMatchTheTenantTaskStatus()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("任务透视");
        var site = await s.BrandAsync(tenant, "对比品牌");
        var other = await s.BrandAsync(tenant, "旁边的品牌");
        foreach (var brand in new[] { site, other })
        {
            var (published, building) = await s.ReleasesAsync(tenant, brand);
            await SeedDayAsync(s, tenant, brand);
            // 已发布版本：已完成检测各有一条工作项；改出 processing、completed 各一条；未发布（building）版本下的工作项不算分析中。
            var work = await s.WorkAsync(published);
            Assert.True(work.Count >= 2);
            Assert.NotEmpty(await s.WorkAsync(building));
            await s.ExecAsync("UPDATE analysis_check_work SET status = 'processing' WHERE release_id = UUID_TO_BIN(@r) AND check_id = UUID_TO_BIN(@c);",
                ("@r", published.ToString()), ("@c", work[0].ToString()));
            await s.ExecAsync("UPDATE analysis_check_work SET status = 'completed' WHERE release_id = UUID_TO_BIN(@r) AND check_id = UUID_TO_BIN(@c);",
                ("@r", published.ToString()), ("@c", work[1].ToString()));
            // 口碑：pending、retry 计入，completed 不计；未发布版本下的不计。
            await s.ReputationWorkAsync(tenant, brand, published, work[1], "pending");
            await s.ReputationWorkAsync(tenant, brand, published, work[0], "retry");
            if (work.Count > 2) await s.ReputationWorkAsync(tenant, brand, published, work[2], "completed");
        }

        var (from, to) = AdminSiteRules.BeijingDay(Now);
        var analytics = new AnalyticsQueryStore(s.Database, new AnalysisStore(s.Database));
        var expected = (await analytics.MonitoringTaskStatusAsync(tenant, site, new AnalyticsFilterRequest(From: from, To: to, CollectionScope: "all"))).Live;
        var live = await s.Store(Now).ReadLiveAsync(new(true, tenant, site), CancellationToken.None);
        Assert.Equal((expected.Queued, expected.Running, expected.AnalyzingMentions, expected.AnalyzingReputation),
            (live.Queued, live.Running, live.AnalyzingMentions, live.AnalyzingReputation));
        Assert.True(live is { Queued: > 0, Running: > 0, AnalyzingMentions: > 0, AnalyzingReputation: 2 });
        // 只限定租户时是两个品牌之和。
        var both = await s.Store(Now).ReadLiveAsync(new(true, tenant), CancellationToken.None);
        Assert.Equal((2 * live.Queued, 2 * live.Running, 2 * live.AnalyzingMentions, 2 * live.AnalyzingReputation),
            (both.Queued, both.Running, both.AnalyzingMentions, both.AnalyzingReputation));

        // 038 未迁移（探测为否）：口碑计数为 0，其余不变。
        var noReputation = new AdminMonitoringStore(s.Database, Clock(Now), (_, _) => Task.FromResult(false));
        var withoutReputation = await noReputation.ReadLiveAsync(new(true, tenant, site), CancellationToken.None);
        Assert.Equal((live.Queued, live.Running, live.AnalyzingMentions, 0L),
            (withoutReputation.Queued, withoutReputation.Running, withoutReputation.AnalyzingMentions, withoutReputation.AnalyzingReputation));
    }

    // 验收标准 3：分母为 0 的分组和合计，成功率为空；有分母时为已完成 ÷（已完成 + 失败 + 未采集）。
    [AdminMonitoringDatabaseFact]
    public async Task SuccessRateIsNullWhenTheDenominatorIsZero()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("成功率");
        var site = await s.BrandAsync(tenant, "成功率品牌");
        var prompt = await s.PromptAsync(site);
        var range = AdminMonitoringRules.ResolveWindow("today", Now);

        // 什么都没有：合计成功率为空，没有分组。
        var empty = await s.Store(Now).ReadWindowAsync(range, new(true, tenant), CancellationToken.None);
        Assert.Equal((0L, 0L, 0L, (double?)null), (empty.Completed, empty.Failed, empty.NotCollected, empty.SuccessRate));
        Assert.Empty(empty.Platforms);
        Assert.Empty(empty.FailureReasons);

        // 只有桌面网页采集器的失败：web 分组出现，但三个计数都是 0，成功率为空；合计也为空。
        var (web, webTargets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(1), [AdminMonitoringScope.Web]);
        var webCheck = await s.CheckAsync(tenant, site, web, webTargets[0], prompt, AdminMonitoringScope.Web, "pending", Midnight.AddHours(1), null);
        await s.CollectorTaskAsync(tenant, web, webCheck, "deepseek", "consumer_web", "terminal_failed", Midnight.AddHours(2), "LOGIN_REQUIRED");
        var onlyCollector = await s.Store(Now).ReadWindowAsync(range, new(true, tenant), CancellationToken.None);
        var platform = Assert.Single(onlyCollector.Platforms);
        var row = Assert.Single(platform.Channels);
        Assert.Equal(("deepseek", AdminMonitoringChannel.Web, 0L, 0L, 0L, (double?)null, (long?)1),
            (platform.PlatformKey, row.Channel, row.Completed, row.Failed, row.NotCollected, row.SuccessRate, row.CollectorFailedTasks));
        Assert.Equal(((double?)null, 1L), (onlyCollector.SuccessRate, onlyCollector.CollectorFailedTasks));

        // 加上 API 的 3 条成功、1 条失败：API 分组 0.75，合计 0.75（采集器失败不进分母）；web 分组仍为空。
        var (api, apiTargets) = await s.RunAsync(tenant, site, "partial_failed", Midnight.AddHours(1), [AdminMonitoringScope.Api]);
        for (var index = 0; index < 3; index++)
            await s.CheckAsync(tenant, site, api, apiTargets[0], prompt, AdminMonitoringScope.Api, "succeeded", Midnight.AddHours(1), Midnight.AddHours(2));
        await s.CheckAsync(tenant, site, api, apiTargets[0], prompt, AdminMonitoringScope.Api, "failed", Midnight.AddHours(1), Midnight.AddHours(2));
        var mixed = await s.Store(Now).ReadWindowAsync(range, new(true, tenant), CancellationToken.None);
        Assert.Equal(0.75, mixed.SuccessRate);
        AdminMonitoringWindowChannel Row(string channel) => mixed.Platforms.SelectMany(item => item.Channels).Single(item => item.Channel == AdminMonitoringChannels.Of(channel));
        Assert.Equal(0.75, Row("api").SuccessRate);
        Assert.Null(Row("web").SuccessRate);
        Assert.Null(Row("api").CollectorFailedTasks);

        // 公开接口（全平台，只有本用例的租户有数据）得到同样的成功率。
        var overview = await s.Store(Now).GetOverviewAsync(new(Window: "today"));
        Assert.Equal(0.75, overview.Window!.SuccessRate);
    }

    // 分组（12-23-domestic-channel-unify design 9.5「任务监控」，取代原来按 Provider 的分组）：先按平台（模型目录顺序）、再按渠道（api、app、web）；
    // 同一渠道的多个 Provider（web_collector 与 domestic_collector）合并成一行；Provider 为空归到 api。
    [AdminMonitoringDatabaseFact]
    public async Task GroupsAreKeyedByPlatformThenChannel()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("分组");
        var site = await s.BrandAsync(tenant, "分组品牌");
        var prompt = await s.PromptAsync(site);
        var deepseekApi = new AdminMonitoringScope.Source("deepseek_api", "deepseek", "api", "api_response");
        var noProvider = new AdminMonitoringScope.Source(null, "doubao", "api", "api_response");
        var appDeepseek = new AdminMonitoringScope.Source(AppChannelDefinition.Provider, "deepseek", AppChannelDefinition.CaptureMode, "observed_surface");
        var webNode = new AdminMonitoringScope.Source(WebChannelDefinition.Provider, "deepseek", "scraped", "observed_surface");
        var sources = new[] { AdminMonitoringScope.Web, appDeepseek, AdminMonitoringScope.Cloro, deepseekApi, noProvider, webNode };
        var (done, doneTargets) = await s.RunAsync(tenant, site, "succeeded", Midnight.AddHours(1), sources);
        var (active, activeTargets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(1), sources);
        for (var index = 0; index < sources.Length; index++)
        {
            await s.CheckAsync(tenant, site, done, doneTargets[index], prompt, sources[index], "succeeded", Midnight.AddHours(1), Midnight.AddHours(2));
            await s.CheckAsync(tenant, site, active, activeTargets[index], prompt, sources[index], "pending", Midnight.AddHours(1).AddMinutes(index), null);
        }

        var expected = new[] { ("doubao", AdminMonitoringChannel.Api, 1L), ("deepseek", AdminMonitoringChannel.Api, 1L), ("deepseek", AdminMonitoringChannel.App, 1L), ("deepseek", AdminMonitoringChannel.Web, 2L), ("chatgpt", AdminMonitoringChannel.Api, 1L) };
        var window = await s.Store(Now).ReadWindowAsync(AdminMonitoringRules.ResolveWindow("today", Now), new(true, tenant), CancellationToken.None);
        Assert.Equal(["doubao", "deepseek", "chatgpt"], window.Platforms.Select(platform => platform.PlatformKey));
        Assert.Equal(expected, window.Platforms.SelectMany(platform => platform.Channels.Select(row => (platform.PlatformKey, row.Channel, row.Completed))));
        var rows = window.Platforms.SelectMany(platform => platform.Channels).ToArray();
        Assert.All(rows, row => Assert.Equal((1.0, 0L), (row.SuccessRate!.Value, row.BackupTasks)));
        Assert.Equal([null, null, null, 0L, null], rows.Select(row => row.CollectorFailedTasks));

        var live = await s.Store(Now).ReadLiveAsync(new(true, tenant), CancellationToken.None);
        Assert.Equal(expected, live.Platforms.SelectMany(platform => platform.Channels.Select(row => (platform.PlatformKey, row.Channel, row.Queued))));
        // 每行的最早排队时间是该渠道检测的创建时间（web 两个 Provider 取早的一个）；合计取最早的一个。
        Assert.Equal(Midnight.AddHours(1).AddMinutes(4), live.Platforms[0].Channels[0].OldestQueuedAt);
        Assert.Equal(Midnight.AddHours(1), live.Platforms[1].Channels[2].OldestQueuedAt);
        Assert.Equal(Midnight.AddHours(1), live.OldestQueuedAt);
    }

    // 国内平台的任务转备用后只计在最终渠道上；backupTasks 只数已完成、失败与未采集的检测里由备用渠道补采的（12-23-domestic-channel-unify PRD 5.2）。
    [AdminMonitoringDatabaseFact]
    public async Task BackupTasksAreCountedOnTheChannelTheyEndedOn()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("备用补采");
        var site = await s.BrandAsync(tenant, "备用品牌");
        var prompt = await s.PromptAsync(site);
        var (run, targets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(1), [AdminMonitoringScope.Platform("doubao")]);
        async Task Check(string provider, string status, string? role)
        {
            var app = provider == AppChannelDefinition.Provider;
            var check = await s.CheckAsync(tenant, site, run, targets[0], prompt, new(provider, "doubao", app ? "app" : "scraped", "observed_surface"), status,
                Midnight.AddHours(1), status == "pending" ? null : Midnight.AddHours(2));
            await s.CollectorTaskAsync(tenant, run, check, "doubao", app ? "consumer_app" : "consumer_web", status == "succeeded" ? "succeeded" : status == "pending" ? "pending" : "terminal_failed",
                Midnight.AddHours(2), routeRole: role);
        }
        await Check("app_collector", "succeeded", "primary");
        await Check("app_collector", "cancelled", "primary");
        await Check("web_collector", "succeeded", "backup");
        await Check("web_collector", "cancelled", "backup");
        await Check("web_collector", "pending", "backup");
        var window = await s.Store(Now).ReadWindowAsync(AdminMonitoringRules.ResolveWindow("today", Now), new(true, tenant), CancellationToken.None);
        var doubao = Assert.Single(window.Platforms);
        Assert.Equal([(AdminMonitoringChannel.App, 1L, 1L, 0L), (AdminMonitoringChannel.Web, 1L, 1L, 2L)], doubao.Channels.Select(row => (row.Channel, row.Completed, row.NotCollected, row.BackupTasks)));
        // 网页节点任务终态失败时检测已记为未采集，不再算桌面网页采集器的失败。
        Assert.Equal(0L, window.CollectorFailedTasks);
        Assert.Equal([(AdminMonitoringChannel.Web, 1L)], (await s.Store(Now).ReadLiveAsync(new(true, tenant), CancellationToken.None)).Platforms.Single().Channels.Select(row => (row.Channel, row.Queued)));
    }

    // 24h 与 7d 的边界：窗口外的检测不计；轮次创建于窗口前 9 天内、检测落在窗口内的失败与未采集要计入，更早的轮次不再是候选。
    [AdminMonitoringDatabaseFact]
    public async Task RollingWindowsHonourTheirBoundariesAndTheNineDayRunLookback()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("滚动窗口");
        var site = await s.BrandAsync(tenant, "滚动品牌");
        var prompt = await s.PromptAsync(site);
        var day = Now.AddHours(-24);
        var week = Now.AddHours(-168);
        var (run, targets) = await s.RunAsync(tenant, site, "partial_failed", week.AddDays(-1), [AdminMonitoringScope.Api]);
        Task Check(string status, DateTimeOffset? captured, DateTimeOffset created)
            => s.CheckAsync(tenant, site, run, targets[0], prompt, AdminMonitoringScope.Api, status, created, captured);

        await Check("succeeded", day, week);                    // 24h 起点：计入 24h、7d
        await Check("succeeded", day.AddTicks(-10), week);      // 24h 起点前一微秒：只计入 7d
        await Check("succeeded", Now, week);                    // 终点不含：都不计
        await Check("failed", null, day.AddMinutes(1));         // 没有完成时间按创建时间：24h、7d
        await Check("failed", week.AddTicks(-10), week.AddDays(-1)); // 7d 起点前：都不计
        await Check("cancelled", week, week.AddDays(-1));       // 7d 起点：只计入 7d
        // 轮次创建于 7d 窗口起点前 8 天（候选），检测在窗口内取消：计入 7d。
        var (old, oldTargets) = await s.RunAsync(tenant, site, "cancelled", week.AddDays(-8), [AdminMonitoringScope.App]);
        await s.CheckAsync(tenant, site, old, oldTargets[0], prompt, AdminMonitoringScope.App, "cancelled", week.AddDays(-8), week.AddHours(1));
        // 轮次创建于起点前 9 天又 1 秒：不再是候选，即使检测落在窗口内也不计（已知限制）。
        var (ancient, ancientTargets) = await s.RunAsync(tenant, site, "cancelled", week.AddDays(-9).AddSeconds(-1), [AdminMonitoringScope.App]);
        await s.CheckAsync(tenant, site, ancient, ancientTargets[0], prompt, AdminMonitoringScope.App, "cancelled", week.AddDays(-9), week.AddHours(1));

        var store = s.Store(Now);
        var last24 = await store.ReadWindowAsync(AdminMonitoringRules.ResolveWindow("24h", Now), new(true, tenant), CancellationToken.None);
        var last7 = await store.ReadWindowAsync(AdminMonitoringRules.ResolveWindow("7d", Now), new(true, tenant), CancellationToken.None);
        Assert.Equal(("24h", day, Now, 1L, 1L, 0L), (last24.Window, last24.From, last24.To, last24.Completed, last24.Failed, last24.NotCollected));
        Assert.Equal(("7d", week, Now, 2L, 1L, 2L), (last7.Window, last7.From, last7.To, last7.Completed, last7.Failed, last7.NotCollected));
    }

    // 失败原因：failed 与 cancelled 分类别；空码为 UNKNOWN；超过 10 个时截断，并列按原因码；providers 去重并按字典序。
    [AdminMonitoringDatabaseFact]
    public async Task FailureReasonsAreSplitByCategoryTruncatedToTenAndListDistinctProviders()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("失败原因");
        var site = await s.BrandAsync(tenant, "原因品牌");
        var prompt = await s.PromptAsync(site);
        var deepseekApi = new AdminMonitoringScope.Source("deepseek_api", "deepseek", "api", "api_response");
        var (run, targets) = await s.RunAsync(tenant, site, "partial_failed", Midnight.AddHours(1),
            [AdminMonitoringScope.Api, deepseekApi, AdminMonitoringScope.App]);
        Task Fail(int target, AdminMonitoringScope.Source source, string status, string? code)
            => s.CheckAsync(tenant, site, run, targets[target], prompt, source, status, Midnight.AddHours(1), Midnight.AddHours(2), code);

        for (var index = 0; index < 3; index++)
        {
            await Fail(0, AdminMonitoringScope.Api, "failed", "E01");
            await Fail(1, deepseekApi, "failed", "E02");
        }
        await Fail(0, AdminMonitoringScope.Api, "failed", "SAME");
        await Fail(1, deepseekApi, "failed", "SAME");
        await Fail(1, deepseekApi, "failed", "SAME");
        await Fail(2, AdminMonitoringScope.App, "cancelled", "SAME");
        await Fail(2, AdminMonitoringScope.App, "cancelled", "SAME");
        await Fail(0, AdminMonitoringScope.Api, "failed", null);
        for (var index = 3; index <= 12; index++) await Fail(0, AdminMonitoringScope.Api, "failed", $"E{index:D2}");

        var window = await s.Store(Now).ReadWindowAsync(AdminMonitoringRules.ResolveWindow("today", Now), new(true, tenant), CancellationToken.None);
        Assert.Equal(
        [
            ("E01", "failed", 3L, "doubao_api"), ("E02", "failed", 3L, "deepseek_api"), ("SAME", "failed", 3L, "deepseek_api,doubao_api"),
            ("SAME", "not_collected", 2L, "app_collector"), ("E03", "failed", 1L, "doubao_api"), ("E04", "failed", 1L, "doubao_api"),
            ("E05", "failed", 1L, "doubao_api"), ("E06", "failed", 1L, "doubao_api"), ("E07", "failed", 1L, "doubao_api"),
            ("E08", "failed", 1L, "doubao_api"),
        ], window.FailureReasons.Select(r => (r.Code, r.Category, r.Count, string.Join(",", r.Providers))));
        // 截断只影响原因列表，计数不受影响；UNKNOWN 排在第 11 位以后，但仍计入失败数。
        Assert.Equal((20L, 2L), (window.Failed, window.NotCollected));
    }

    // 桌面网页：terminal_failed 的 consumer_web 采集任务按 updated_at 落入窗口，计入 collectorFailedTasks，不进失败和成功率；
    // retryable_failed、窗口外的、App 渠道的采集任务都不计。
    [AdminMonitoringDatabaseFact]
    public async Task DesktopWebCollectorFailuresAreCountedSeparately()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("桌面网页");
        var site = await s.BrandAsync(tenant, "网页品牌");
        var prompt = await s.PromptAsync(site);
        var (web, webTargets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(-1), [AdminMonitoringScope.Web]);
        async Task WebTaskAsync(string status, DateTimeOffset updated)
        {
            var check = await s.CheckAsync(tenant, site, web, webTargets[0], prompt, AdminMonitoringScope.Web, "pending", Midnight.AddHours(-1), null);
            await s.CollectorTaskAsync(tenant, web, check, "deepseek", "consumer_web", status, updated, "PAGE_CHANGED");
        }
        await WebTaskAsync("terminal_failed", Midnight.AddHours(1));
        await WebTaskAsync("terminal_failed", Midnight);
        await WebTaskAsync("terminal_failed", Midnight.AddTicks(-10));
        await WebTaskAsync("retryable_failed", Midnight.AddHours(1));
        await s.CheckAsync(tenant, site, web, webTargets[0], prompt, AdminMonitoringScope.Web, "succeeded", Midnight.AddHours(-1), Midnight.AddHours(3));
        var (app, appTargets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(-1), [AdminMonitoringScope.App]);
        var appCheck = await s.CheckAsync(tenant, site, app, appTargets[0], prompt, AdminMonitoringScope.App, "pending", Midnight.AddHours(-1), null);
        await s.CollectorTaskAsync(tenant, app, appCheck, "qwen", "consumer_app", "terminal_failed", Midnight.AddHours(1), "APP_FAILED");

        var window = await s.Store(Now).ReadWindowAsync(AdminMonitoringRules.ResolveWindow("today", Now), new(true, tenant), CancellationToken.None);
        var row = Assert.Single(Assert.Single(window.Platforms).Channels);
        Assert.Equal((AdminMonitoringChannel.Web, 1L, 0L, 1.0, (long?)2), (row.Channel, row.Completed, row.Failed, row.SuccessRate!.Value, row.CollectorFailedTasks));
        Assert.Equal((1L, 0L, 0L, 1.0, 2L), (window.Completed, window.Failed, window.NotCollected, window.SuccessRate!.Value, window.CollectorFailedTasks));
        Assert.Empty(window.FailureReasons);
        // 实时：检测仍是 pending，终态失败的任务按任务透视的规则算排队中（与租户侧相同）。
        var live = await s.Store(Now).ReadLiveAsync(new(true, tenant), CancellationToken.None);
        Assert.Equal((5L, 0L), (live.Queued, live.Running));
    }

    // 已删除的租户不计；采集器验证租户的成功检测在开关打开时也不计入已完成，失败照常计入；其他系统租户随开关计入。
    [AdminMonitoringDatabaseFact]
    public async Task DeletedTenantsNeverCountAndTheVerificationTenantHasNoCompletedChecks()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var gone = await s.TenantAsync("已删除");
        await SeedDayAsync(s, gone, await s.BrandAsync(gone, "已删除品牌"));
        await s.DeleteTenantAsync(gone);
        var verification = await s.BrandAsync(CollectorVerificationDefinition.TenantId, "验证题品牌");
        await SeedDayAsync(s, CollectorVerificationDefinition.TenantId, verification);
        var ranking = await s.BrandAsync(PublicRankingDefinition.TenantId, "榜单品牌");
        await SeedDayAsync(s, PublicRankingDefinition.TenantId, ranking);

        var range = AdminMonitoringRules.ResolveWindow("today", Now);
        var store = s.Store(Now);
        var closed = await store.ReadWindowAsync(range, new(true), CancellationToken.None);
        Assert.Equal((0L, 0L, 0L), (closed.Completed, closed.Failed, closed.NotCollected));
        var closedLive = await store.ReadLiveAsync(new(true), CancellationToken.None);
        Assert.Equal((0L, 0L, 0L), (closedLive.Queued, closedLive.Running, closedLive.ActiveRuns));

        var open = await store.ReadWindowAsync(range, new(false), CancellationToken.None);
        Assert.Equal((2L, 4L, 2L), (open.Completed, open.Failed, open.NotCollected));
        var verificationOnly = await store.ReadWindowAsync(range, new(false, CollectorVerificationDefinition.TenantId), CancellationToken.None);
        Assert.Equal((0L, 2L, 1L), (verificationOnly.Completed, verificationOnly.Failed, verificationOnly.NotCollected));
        var deletedOnly = await store.ReadWindowAsync(range, new(false, gone), CancellationToken.None);
        Assert.Equal((0L, 0L, 0L), (deletedOnly.Completed, deletedOnly.Failed, deletedOnly.NotCollected));
    }

    // 验收标准 8：part=live 不返回窗口部分；实时分组带 oldestQueuedAt。参数取值错误是 400 INVALID_QUERY。
    [AdminMonitoringDatabaseFact]
    public async Task PartLiveOmitsTheWindowAndInvalidParametersAreRejected()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("实时");
        await SeedDayAsync(s, tenant, await s.BrandAsync(tenant, "实时品牌"));
        var store = s.Store(Now);

        var live = await store.GetOverviewAsync(new(Part: "live"));
        Assert.Null(live.Window);
        Assert.Equal(Now, live.GeneratedAt);
        Assert.Equal((3L, 3L), (live.Live.Queued, live.Live.Running));
        var channels = live.Live.Platforms.SelectMany(platform => platform.Channels).ToArray();
        var queuedGroups = channels.Where(row => row.Queued > 0).ToArray();
        Assert.NotEmpty(queuedGroups);
        Assert.All(queuedGroups, group => Assert.NotNull(group.OldestQueuedAt));
        Assert.All(channels.Where(row => row.Queued == 0), group => Assert.Null(group.OldestQueuedAt));
        Assert.Equal(queuedGroups.Min(group => group.OldestQueuedAt), live.Live.OldestQueuedAt);

        var all = await store.GetOverviewAsync(new(Window: " 7D ", Part: "ALL"));
        Assert.Equal("7d", all.Window!.Window);

        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.GetOverviewAsync(new(Window: "30d")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.GetOverviewAsync(new(Window: "30d", Part: "live")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.GetOverviewAsync(new(Part: "window")));
    }

    // 公开接口走缓存：实时部分 10 秒内、窗口部分 60 秒内复用；today 跨过北京时间 0 点立即失效。
    [AdminMonitoringDatabaseFact]
    public async Task TheOverviewUsesTheCacheWithinItsLifetime()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var tenant = await s.TenantAsync("缓存");
        var site = await s.BrandAsync(tenant, "缓存品牌");
        var prompt = await s.PromptAsync(site);
        var (run, targets) = await s.RunAsync(tenant, site, "running", Midnight.AddMinutes(-30), [AdminMonitoringScope.Api]);
        var clock = Clock(Midnight.AddSeconds(-5));
        var store = new AdminMonitoringStore(s.Database, clock);
        var first = await store.GetOverviewAsync(new());
        Assert.Equal((0L, 0L), (first.Live.Queued, first.Window!.Completed));

        await s.CheckAsync(tenant, site, run, targets[0], prompt, AdminMonitoringScope.Api, "pending", Midnight.AddMinutes(-30), null);
        await s.CheckAsync(tenant, site, run, targets[0], prompt, AdminMonitoringScope.Api, "succeeded", Midnight.AddMinutes(-30), Midnight.AddMinutes(-10));
        clock.Advance(TimeSpan.FromSeconds(4));
        var cached = await store.GetOverviewAsync(new());
        Assert.Equal((0L, 0L), (cached.Live.Queued, cached.Window!.Completed));
        Assert.Equal(first.Live.AsOf, cached.Live.AsOf);

        // 满 10 秒实时部分过期；窗口部分跨过 0 点（today 范围变了）立即重新计算，虽然还不到 60 秒。
        clock.Advance(TimeSpan.FromSeconds(6));
        var later = await store.GetOverviewAsync(new());
        Assert.Equal(1L, later.Live.Queued);
        Assert.Equal(AdminSiteRules.BeijingDay(Midnight), (later.Window!.From, later.Window.To));
        Assert.Equal(0L, later.Window.Completed);
        // 24h 窗口：60 秒内复用。
        var rolling = await store.GetOverviewAsync(new(Window: "24h"));
        Assert.Equal(1L, rolling.Window!.Completed);
        await s.CheckAsync(tenant, site, run, targets[0], prompt, AdminMonitoringScope.Api, "succeeded", Midnight.AddMinutes(-30), Midnight.AddMinutes(-5));
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(1L, (await store.GetOverviewAsync(new(Window: "24h"))).Window!.Completed);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2L, (await store.GetOverviewAsync(new(Window: "24h"))).Window!.Completed);
    }

    // design §7 的待核对项：只读 RepeatableRead 事务里的命令超时抛出什么、事务与连接之后还能不能用（窗口查询的 15 秒超时依赖这个行为）。
    [AdminMonitoringDatabaseFact]
    public async Task CommandTimeoutInsideAReadOnlyTransactionThrowsAndLeavesTheConnectionUsable()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        await using var connection = new MySqlConnection(s.Cs);
        await connection.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, isReadOnly: true))
        {
            // SELECT SLEEP(n) 被超时取消（服务器 KILL QUERY）时只是提前返回 1，不抛异常，所以不能用它模拟慢查询。
            await using (var sleep = new MySqlCommand("SELECT SLEEP(5);", connection, transaction) { CommandTimeout = 1 })
                Assert.Equal(1L, Convert.ToInt64(await sleep.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            // 真正在执行的语句被取消时抛出 MySqlException（CommandTimeoutExpired），约 1 秒后返回。
            await using (var depth = new MySqlCommand("SET SESSION cte_max_recursion_depth = 4294967295;", connection, transaction))
                await depth.ExecuteNonQueryAsync();
            await using var slow = new MySqlCommand("""
                WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2000000000) SELECT COUNT(*) FROM n;
                """, connection, transaction) { CommandTimeout = 1 };
            var started = DateTime.UtcNow;
            var error = await Assert.ThrowsAsync<MySqlException>(() => slow.ExecuteScalarAsync());
            Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, error.ErrorCode);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "超时应在约 1 秒后返回，而不是等语句跑完");
            // 同一个事务里后续语句仍可执行；回滚（释放）不报错。
            await using var next = new MySqlCommand("SELECT 1;", connection, transaction);
            Assert.Equal(1L, Convert.ToInt64(await next.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
        // 事务释放后连接可以继续使用。
        await using var after = new MySqlCommand("SELECT 2;", connection);
        Assert.Equal(2L, Convert.ToInt64(await after.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    // 缓存（不连数据库）：有效期内不重复查询，到期后重新查询；查询抛错不缓存；戳不同视为未命中；并发请求共用一次查询。
    [Fact]
    public async Task TheCacheReusesWithinTheLifetimeAndNeverKeepsFailures()
    {
        var clock = Clock(Now);
        var cache = new AdminMonitoringCache(clock);
        var calls = 0;
        Task<string> Load() => System.Threading.Tasks.Task.FromResult($"v{Interlocked.Increment(ref calls)}");
        var ten = TimeSpan.FromSeconds(10);

        Assert.Equal("v1", await cache.GetAsync("k", "", ten, Load, CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal("v1", await cache.GetAsync("k", "", ten, Load, CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("v2", await cache.GetAsync("k", "", ten, Load, CancellationToken.None));
        // 不同的键各自缓存；戳不同视为未命中。
        Assert.Equal("v3", await cache.GetAsync("other", "", ten, Load, CancellationToken.None));
        Assert.Equal("v4", await cache.GetAsync("k", "next-day", ten, Load, CancellationToken.None));
        Assert.Equal("v4", await cache.GetAsync("k", "next-day", ten, Load, CancellationToken.None));

        // 查询失败：异常原样抛出，不缓存，下一次重新查询。
        var failures = 0;
        Task<string> Broken() => throw new InvalidOperationException($"boom {++failures}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync("broken", "", ten, Broken, CancellationToken.None));
        Assert.Equal("v5", await cache.GetAsync("broken", "", ten, Load, CancellationToken.None));
        Assert.Equal(1, failures);
        var faulted = 0;
        async Task<string> Faulted() { await System.Threading.Tasks.Task.Yield(); faulted++; throw new TimeoutException(); }
        await Assert.ThrowsAsync<TimeoutException>(() => cache.GetAsync("async", "", ten, Faulted, CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() => cache.GetAsync("async", "", ten, Faulted, CancellationToken.None));
        Assert.Equal(2, faulted);
        // 唯一的等待者先取消、查询随后失败：下一位请求重新查询，而不是拿到旧异常。
        // 不用 RunContinuationsAsynchronously：SetException 时缓存里的查询任务同步转为失败，断言不依赖线程调度。
        var failLater = new TaskCompletionSource<string>();
        using (var cancel = new CancellationTokenSource())
        {
            var abandoned = cache.GetAsync("abandoned", "", ten, () => failLater.Task, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        }
        failLater.SetException(new TimeoutException());
        Assert.Equal("v6", await cache.GetAsync("abandoned", "", ten, Load, CancellationToken.None));

        // 并发：同一个键共用一次查询。
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = 0;
        Task<string> Slow() { Interlocked.Increment(ref shared); return gate.Task; }
        var waiting = Enumerable.Range(0, 5).Select(_ => cache.GetAsync("shared", "", ten, Slow, CancellationToken.None)).ToArray();
        gate.SetResult("once");
        Assert.All(await System.Threading.Tasks.Task.WhenAll(waiting), value => Assert.Equal("once", value));
        Assert.Equal(1, shared);

        // 过期项在写入新项时被清掉。
        clock.Advance(TimeSpan.FromMinutes(5));
        await cache.GetAsync("fresh", "", ten, Load, CancellationToken.None);
        Assert.Equal(1, cache.Count);
    }

    /// <summary>
    /// 给品牌造一天的数据（北京时间 2026-08-20）：已结束轮次（2 天前创建）里 2 条今日成功（API、App）、1 条昨日成功、2 条今日失败
    /// （一条有完成时间，一条没有、按创建时间）、1 条今日未采集、1 条遗留的 pending；进行中的轮次里排队 3 条（API pending、App 任务待领取、
    /// 网页任务终态失败）与执行中 3 条（API running、App 采集中、网页已领取）。
    /// </summary>
    internal static async Task SeedDayAsync(AdminMonitoringScope s, Guid tenant, Guid site)
    {
        var prompt = await s.PromptAsync(site);
        var sources = new[] { AdminMonitoringScope.Api, AdminMonitoringScope.App, AdminMonitoringScope.Web };
        var (done, doneTargets) = await s.RunAsync(tenant, site, "partial_failed", Midnight.AddDays(-2), sources);
        var (active, activeTargets) = await s.RunAsync(tenant, site, "running", Midnight.AddHours(-3), sources);
        Task<Guid> Done(int source, string status, DateTimeOffset created, DateTimeOffset? captured)
            => s.CheckAsync(tenant, site, done, doneTargets[source], prompt, sources[source], status, created, captured, status == "succeeded" ? null : "E_TEST");
        Task<Guid> Live(int source, string status)
            => s.CheckAsync(tenant, site, active, activeTargets[source], prompt, sources[source], status, Midnight.AddHours(-3), null);

        await Done(0, "succeeded", Midnight.AddHours(-5), Midnight.AddSeconds(1));
        await Done(1, "succeeded", Midnight.AddHours(-5), Midnight);
        await Done(0, "succeeded", Midnight.AddHours(-5), Midnight.AddSeconds(-1));
        await Done(0, "failed", Midnight.AddHours(-2), Midnight.AddMinutes(10));
        await Done(0, "failed", Midnight.AddMinutes(5), null);
        await Done(1, "cancelled", Midnight.AddHours(1), Midnight.AddHours(1));
        await Done(0, "pending", Midnight.AddHours(-1), null);

        await Live(0, "pending");
        await Live(0, "running");
        await s.CollectorTaskAsync(tenant, active, await Live(1, "pending"), "qwen", "consumer_app", "pending", Midnight.AddHours(-3));
        await s.CollectorTaskAsync(tenant, active, await Live(1, "pending"), "qwen", "consumer_app", "collecting", Midnight.AddHours(-3));
        await s.CollectorTaskAsync(tenant, active, await Live(2, "pending"), "deepseek", "consumer_web", "leased", Midnight.AddHours(-3));
        await s.CollectorTaskAsync(tenant, active, await Live(2, "pending"), "deepseek", "consumer_web", "terminal_failed", Midnight.AddHours(-2));
    }

    private static AuthLoginThrottleTests.ManualTimeProvider Clock(DateTimeOffset now) => new(now);
}

/// <summary>
/// 任务大盘的隔离库用例共用一个集合，顺序执行：大盘的数字是跨租户的合计，并行时会互相看到对方的数据。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdminMonitoringSqlCollection
{
    public const string Name = "Admin monitoring isolated SQL";
}

/// <summary>需要隔离测试库 jogeoai_admin_monitoring_test（已按文件名顺序执行 001–076）；缺少连接串即跳过。</summary>
public sealed class AdminMonitoringDatabaseFactAttribute : FactAttribute
{
    public const string Variable = "JOGEOAI_ADMIN_MONITORING_TEST_CONNECTION";

    public AdminMonitoringDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = "需要隔离测试库 jogeoai_admin_monitoring_test（已执行 001–076）；不能使用业务库。";
    }
}

/// <summary>
/// 任务大盘隔离库用例的作用域：创建时先断言库名正好是 <see cref="TestDatabase"/>（不对直接失败、不删除任何东西），再清空本类造的数据；
/// 结束时再清一次。清理范围：全部非系统租户（连同名下所有表的行），以及系统租户名下名称以 <see cref="SitePrefix"/> 开头的品牌（连同它们的轮次、
/// 检测、计划、时隙）。系统租户行与迁移写入的种子品牌保留。另带造数方法，时间全部由调用方显式给出。
/// </summary>
internal sealed class AdminMonitoringScope : IAsyncDisposable
{
    internal const string TestDatabase = "jogeoai_admin_monitoring_test";
    internal const string SitePrefix = "AM ";

    internal sealed record Source(string? Provider, string Engine, string CaptureMode, string EvidenceClass);

    internal static readonly Source Api = new("doubao_api", "doubao", "api", "api_response");
    internal static readonly Source Cloro = new("cloro", "chatgpt", "scraped", "observed_surface");
    internal static readonly Source App = new(AppChannelDefinition.Provider, "qwen", AppChannelDefinition.CaptureMode, "observed_surface");
    internal static readonly Source Web = new(MonitoringProviders.DomesticWebProvider, "deepseek", "scraped", "observed_surface");

    /// <summary>国内平台计划的轮次目标：只到平台，实际渠道写在检测上。</summary>
    internal static Source Platform(string engine) => new(DomesticPlatformDefinition.Provider, engine, DomesticPlatformDefinition.CaptureMode, "observed_surface");

    private readonly Dictionary<(Guid Run, Guid Target), int> samples = [];

    private AdminMonitoringScope(string connection)
    {
        Cs = connection;
        Database = new MySqlDatabase(connection);
    }

    internal string Cs { get; }

    internal MySqlDatabase Database { get; }

    /// <summary>断言库名后清空本类的数据。</summary>
    internal static async Task<AdminMonitoringScope> CreateAsync()
    {
        var value = Environment.GetEnvironmentVariable(AdminMonitoringDatabaseFactAttribute.Variable)!;
        Assert.Equal(TestDatabase, new MySqlConnectionStringBuilder(value).Database);
        var scope = new AdminMonitoringScope(value);
        await using (var connection = new MySqlConnection(value))
        {
            await connection.OpenAsync();
            await using var command = new MySqlCommand("SELECT DATABASE();", connection);
            Assert.Equal(TestDatabase, (string?)await command.ExecuteScalarAsync());
        }
        await scope.PurgeAsync();
        return scope;
    }

    internal AdminMonitoringStore Store(DateTimeOffset now) => new(Database, new AuthLoginThrottleTests.ManualTimeProvider(now));

    internal async Task<Guid> TenantAsync(string label, string status = TenantStatuses.Active)
    {
        var tenant = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), @name, @status, '2026-06-01', '2026-06-01');
            """, ("@tenant", tenant.ToString()), ("@name", $"AM {label}"), ("@status", status));
        return tenant;
    }

    internal Task DeleteTenantAsync(Guid tenant)
        => ExecAsync("UPDATE tenants SET deleted_at = '2026-07-01' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));

    internal Task<Guid> BrandAsync(Guid tenant, string name)
        => TeamMonitoringConfigSqlTests.SeedBrandAsync(Cs, tenant, SitePrefix + name, null, "zh-CN", "2026-06-01 00:00:00");

    internal async Task<Guid> PromptAsync(Guid site)
    {
        var prompt = Guid.NewGuid();
        var version = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO prompts (id, site_id, content, locale, enabled, created_at, updated_at)
              VALUES (UUID_TO_BIN(@prompt), UUID_TO_BIN(@site), @content, 'zh-CN', TRUE, '2026-06-01', '2026-06-01');
            INSERT INTO prompt_versions (id, site_id, prompt_id, version, content, locale, branded_status, branded_source, created_at)
              VALUES (UUID_TO_BIN(@version), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), 1, @content, 'zh-CN', 'unbranded', 'system', '2026-06-01');
            UPDATE prompts SET current_version_id = UUID_TO_BIN(@version) WHERE id = UUID_TO_BIN(@prompt);
            """, ("@prompt", prompt.ToString()), ("@site", site.ToString()), ("@version", version.ToString()), ("@content", $"哪个好？{prompt:N}"));
        return prompt;
    }

    /// <summary>新建轮次，每个来源一个目标（按给出的顺序写 sort_order）；返回轮次与目标标识。</summary>
    internal async Task<(Guid Run, Guid[] Targets)> RunAsync(Guid tenant, Guid site, string status, DateTimeOffset createdAt,
        Source[] sources, string? requestedBy = null, int total = 0, int succeeded = 0, int failed = 0, DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null)
    {
        var run = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key, requested_by, requested_at, started_at, completed_at,
                total_checks, succeeded_checks, failed_checks, created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @status, @key, @by, @created, @started, @completed,
                @total, @succeeded, @failed, @created, @created);
            """, ("@run", run.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@status", status),
            ("@key", Guid.NewGuid().ToString()), ("@by", requestedBy), ("@created", createdAt.UtcDateTime), ("@started", startedAt?.UtcDateTime),
            ("@completed", completedAt?.UtcDateTime), ("@total", total), ("@succeeded", succeeded), ("@failed", failed));
        var targets = new Guid[sources.Length];
        for (var index = 0; index < sources.Length; index++)
        {
            targets[index] = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode, country, locale, sort_order, created_at)
                VALUES (UUID_TO_BIN(@target), UUID_TO_BIN(@run), @engine, @provider, @targetKey, @mode, 'CN', 'zh-CN', @order, @created);
                """, ("@target", targets[index].ToString()), ("@run", run.ToString()), ("@engine", sources[index].Engine),
                ("@provider", sources[index].Provider), ("@targetKey", Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '0')),
                ("@mode", sources[index].CaptureMode), ("@order", index), ("@created", createdAt.UtcDateTime));
        }
        return (run, targets);
    }

    /// <summary>写入一条检测；终态检测照生产路径登记到达记录与分析工作项（<see cref="AnalysisEnqueue.QueueAsync"/>）。</summary>
    internal async Task<Guid> CheckAsync(Guid tenant, Guid site, Guid run, Guid target, Guid prompt, Source source, string status,
        DateTimeOffset createdAt, DateTimeOffset? capturedAt, string? errorCode = null)
    {
        var check = Guid.NewGuid();
        var sample = samples[(run, target)] = samples.GetValueOrDefault((run, target)) + 1;
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new MySqlCommand("""
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider, status, prompt_snapshot, answer,
                answer_present, captured_at, capture_mode, evidence_class, country, locale, run_target_id, sample_index, prompt_version_id,
                prompt_tags_snapshot, branded_status_snapshot, subject_config_version, error_code, created_at, updated_at)
            SELECT UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), p.id, @engine, @provider, @status,
                p.content, @answer, @present, @captured, @mode, @evidence, 'CN', 'zh-CN', UUID_TO_BIN(@target), @sample, p.current_version_id,
                JSON_ARRAY(), 'unbranded', b.subject_config_version, @error, @created, @created
            FROM prompts p JOIN site_brand_settings b ON b.site_id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, connection, transaction))
        {
            var succeeded = status == "succeeded";
            foreach (var (name, value) in new (string, object?)[]
            {
                ("@check", check.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@run", run.ToString()),
                ("@prompt", prompt.ToString()), ("@target", target.ToString()), ("@sample", sample), ("@engine", source.Engine),
                ("@provider", source.Provider), ("@mode", source.CaptureMode), ("@evidence", source.EvidenceClass), ("@status", status),
                ("@answer", succeeded ? "测试回答" : null), ("@present", succeeded), ("@captured", capturedAt?.UtcDateTime),
                ("@error", errorCode), ("@created", createdAt.UtcDateTime),
            })
                insert.Parameters.AddWithValue(name, value ?? DBNull.Value);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        if (status is "succeeded" or "failed" or "cancelled")
            await AnalysisEnqueue.QueueAsync(connection, transaction, check, CancellationToken.None);
        await transaction.CommitAsync();
        return check;
    }

    internal async Task CollectorTaskAsync(Guid tenant, Guid run, Guid check, string platform, string channel, string status,
        DateTimeOffset updatedAt, string? errorCode = null, string? routeRole = null)
    {
        var leased = status is "leased" or "collecting";
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("""
            INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language, channel,
                question_snapshot, status, lease_owner, lease_until, next_attempt_at, last_error_code, created_at, updated_at,
                route_role, required_web_executor)
            SELECT UUID_TO_BIN(@task), UUID_TO_BIN(@tenant), UUID_TO_BIN(@run), UUID_TO_BIN(@check), e.id, @platform, 'cn', 'zh-CN',
                @channel, '测试提问', @status, @owner, @until, @updated, @error, @updated, @updated, @role, IF(@role IS NOT NULL AND @channel = 'consumer_web', 'web_node', NULL)
            FROM collector_platform_entries e
            WHERE e.platform_code = @platform AND e.channel = @channel
            ORDER BY e.version DESC LIMIT 1;
            """, connection);
        foreach (var (name, value) in new (string, object?)[]
        {
            ("@task", Guid.NewGuid().ToString()), ("@tenant", tenant.ToString()), ("@run", run.ToString()), ("@check", check.ToString()),
            ("@platform", platform), ("@channel", channel), ("@status", status), ("@owner", leased ? "admin-monitoring-test" : null),
            ("@until", leased ? updatedAt.UtcDateTime.AddHours(1) : null), ("@updated", updatedAt.UtcDateTime), ("@error", errorCode), ("@role", routeRole),
        })
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>为品牌建立已发布（版本 1）与构建中（版本 2）两个分析版本；之后写入的成功检测会在两个版本下各得一条工作项。</summary>
    internal async Task<(Guid Published, Guid Building)> ReleasesAsync(Guid tenant, Guid site)
    {
        var published = Guid.NewGuid();
        var building = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO analysis_releases (id, tenant_id, site_id, version, subject_config_version, subject_snapshot, extractor_version,
                metric_version, status, created_at, published_at)
            VALUES (UUID_TO_BIN(@published), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 1, 1, JSON_OBJECT(), 'test', 'mentions-v1', 'published',
                    '2026-06-01', '2026-06-01'),
                   (UUID_TO_BIN(@building), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 2, 1, JSON_OBJECT(), 'test', 'mentions-v1', 'building',
                    '2026-06-02', NULL);
            INSERT INTO site_analysis_state (site_id, tenant_id, published_release_id, updated_at)
            VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), UUID_TO_BIN(@published), '2026-06-01');
            """, ("@published", published.ToString()), ("@building", building.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()));
        return (published, building);
    }

    /// <summary>某个分析版本下全部规则解析工作项的检测标识（按检测创建时间）。</summary>
    internal async Task<List<Guid>> WorkAsync(Guid release)
        => (await TeamMonitoringConfigSqlTests.RowsAsync(Cs, """
                SELECT BIN_TO_UUID(w.check_id) FROM analysis_check_work w JOIN visibility_checks c ON c.id = w.check_id
                WHERE w.release_id = UUID_TO_BIN(@release) ORDER BY c.created_at, c.id;
                """, ("@release", release.ToString())))
            .Select(row => Guid.Parse(row[0]!)).ToList();

    /// <summary>为一条已有规则解析工作项的检测写入口碑判定工作项（外键要求先有 check_analysis 行）。</summary>
    internal Task ReputationWorkAsync(Guid tenant, Guid site, Guid release, Guid check, string status)
        => ExecAsync("""
            INSERT IGNORE INTO check_analysis (release_id, check_id, tenant_id, site_id, status)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'completed');
            INSERT INTO reputation_check_work (release_id, check_id, tenant_id, site_id, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @status, '2026-06-01', '2026-06-01');
            """, ("@release", release.ToString()), ("@check", check.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()),
            ("@status", status));

    /// <summary>新建计划，返回计划标识。</summary>
    internal async Task<Guid> ScheduleAsync(Guid tenant, Guid site, string name, bool enabled = true, DateTimeOffset? nextSlotAt = null,
        string timeZone = "Asia/Shanghai")
    {
        var schedule = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, local_time, time_zone, selection_snapshot, enabled,
                next_slot_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(@schedule), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', '09:01:00', @zone, JSON_OBJECT(), @enabled,
                @next, '2026-06-01', '2026-06-01');
            """, ("@schedule", schedule.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", name),
            ("@zone", timeZone), ("@enabled", enabled), ("@next", nextSlotAt?.UtcDateTime));
        return schedule;
    }

    /// <summary>新建时隙，返回时隙标识。</summary>
    internal async Task<Guid> SlotAsync(Guid schedule, string key, string status, DateTimeOffset createdAt, Guid? run = null,
        string? code = null, string? message = null, int missed = 0)
    {
        var slot = Guid.NewGuid();
        await ExecAsync("""
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, status, run_id, missed_slots, created_at, skip_code, skip_message)
            VALUES (UUID_TO_BIN(@slot), UUID_TO_BIN(@schedule), @key, JSON_OBJECT(), @status, IF(@run IS NULL, NULL, UUID_TO_BIN(@run)), @missed,
                @created, @code, @message);
            """, ("@slot", slot.ToString()), ("@schedule", schedule.ToString()), ("@key", key), ("@status", status), ("@run", run?.ToString()),
            ("@missed", missed), ("@created", createdAt.UtcDateTime), ("@code", code), ("@message", message));
        return slot;
    }

    internal async Task ExecAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// 删除本类造的全部数据（库名已在创建时断言）：非系统租户整体删除；系统租户只删名称以 <see cref="SitePrefix"/> 开头的品牌及其下的数据。
    /// 删除后断言大盘读到的几张表已经空了，保证合计可以精确断言。
    /// </summary>
    private async Task PurgeAsync()
    {
        var system = string.Join(", ", SystemTenants.All.Select(id => $"UUID_TO_BIN('{id}')"));
        async Task<string[]> Ids(string sql) => (await TeamMonitoringConfigSqlTests.RowsAsync(Cs, sql)).Select(row => row[0]!).ToArray();
        var siteFilter = $"(tenant_id NOT IN ({system}) OR display_name LIKE '{SitePrefix}%')";
        var tenants = await Ids($"SELECT BIN_TO_UUID(id) FROM tenants WHERE id NOT IN ({system});");
        var sites = await Ids($"SELECT BIN_TO_UUID(id) FROM sites WHERE {siteFilter};");
        var owners = new (string Column, string[] Ids)[]
        {
            ("tenant_id", tenants),
            ("site_id", sites),
            ("run_id", await Ids($"SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE site_id IN (SELECT id FROM sites WHERE {siteFilter});")),
            ("schedule_id", await Ids($"SELECT BIN_TO_UUID(id) FROM collection_schedules WHERE site_id IN (SELECT id FROM sites WHERE {siteFilter});")),
            ("check_id", await Ids($"SELECT BIN_TO_UUID(id) FROM visibility_checks WHERE site_id IN (SELECT id FROM sites WHERE {siteFilter});")),
            ("prompt_id", await Ids($"SELECT BIN_TO_UUID(id) FROM prompts WHERE site_id IN (SELECT id FROM sites WHERE {siteFilter});")),
            ("release_id", await Ids($"SELECT BIN_TO_UUID(id) FROM analysis_releases WHERE site_id IN (SELECT id FROM sites WHERE {siteFilter});")),
        };
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using (var off = new MySqlCommand("SET SESSION foreign_key_checks = 0;", connection)) await off.ExecuteNonQueryAsync();
        foreach (var (column, ids) in owners.Where(owner => owner.Ids.Length > 0))
        {
            var tables = new List<string>();
            await using (var find = new MySqlCommand("""
                SELECT c.table_name FROM information_schema.columns c
                JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
                WHERE c.table_schema = DATABASE() AND c.column_name = @column AND c.data_type = 'binary' AND t.table_type = 'BASE TABLE';
                """, connection))
            {
                find.Parameters.AddWithValue("@column", column);
                await using var reader = await find.ExecuteReaderAsync();
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            }
            foreach (var chunk in ids.Chunk(500))
            {
                var list = string.Join(",", chunk.Select(id => $"UUID_TO_BIN('{Guid.Parse(id)}')"));
                foreach (var table in tables)
                {
                    await using var delete = new MySqlCommand($"DELETE FROM `{table}` WHERE `{column}` IN ({list});", connection);
                    await delete.ExecuteNonQueryAsync();
                }
            }
        }
        foreach (var (table, ids) in new[] { ("analysis_releases", owners[6].Ids), ("sites", sites), ("tenants", tenants) })
            foreach (var chunk in ids.Chunk(500))
            {
                var list = string.Join(",", chunk.Select(id => $"UUID_TO_BIN('{Guid.Parse(id)}')"));
                await using var delete = new MySqlCommand($"DELETE FROM `{table}` WHERE id IN ({list});", connection);
                await delete.ExecuteNonQueryAsync();
            }
        await using (var on = new MySqlCommand("SET SESSION foreign_key_checks = 1;", connection)) await on.ExecuteNonQueryAsync();

        foreach (var table in new[]
        {
            "visibility_runs", "visibility_checks", "collector_tasks", "analytics_check_arrivals", "analysis_check_work", "reputation_check_work",
            "collection_schedules", "schedule_slots",
        })
        {
            await using var count = new MySqlCommand($"SELECT COUNT(*) FROM `{table}`;", connection);
            Assert.True(Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0, $"{table} 清理后仍有数据");
        }
    }

    public async ValueTask DisposeAsync() => await PurgeAsync();
}
