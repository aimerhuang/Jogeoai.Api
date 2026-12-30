using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 网页节点（迁移 090，collector/docs/12-19-web-camoufox-cn/prd.md T4）：web_node 运行只由 channel='web' 的绑定领取，
/// App 绑定与旧桌面网页链路都碰不到；网页结果按网页口径（scraped）入库、不结算积分；绑定的渠道登记后不能改变。
/// 隔离库须已执行 001–090。
/// </summary>
public sealed partial class AppLeaseSqlTests
{
    internal static async Task<Guid> WebBindAsync(Pool pool, string node, string device, string platform, string label)
    {
        var result = await pool.Store().ReportBindingsAsync(new AppBindingReportCommand(node, "web-rev",
            [new AppBindingReport(device, platform, label, "camoufox", "152.0.4", "152.0.4", "macOS", "ok", Channel: "web")]));
        Assert.Empty(result.Rejected);
        var binding = Assert.Single(result.Bindings).BindingId;
        Assert.True(await pool.Store().ResumeBindingAsync(binding, null));
        return binding;
    }

    internal static AppResultCommand WebResult(string node, string device, AppLeasedTask task, params AppResultCitation[] citations)
    {
        if (citations.Length == 0) citations = [AppCreditSqlTests.Source];
        var now = DateTimeOffset.UtcNow;
        return new AppResultCommand(node, task.Id, task.LeaseVersion, $"web-{task.Id:N}", "collector-rev-web", now.AddSeconds(-30), now,
            "推荐中仪、施罗德等国产品牌。", citations, AppCitationsStatus.Read, null,
            AppVisibleState.On, AppVisibleState.Off, null, device, "macOS", null, "camoufox", "152.0.4", null, "not_exposed");
    }

    [AppChannelMySqlFact]
    public Task WebNodeRunsAreLeasedOnlyByWebBindingsAndStoredAsWebWithoutCredits() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("webnode");
        var cycle = await CycleAsync(rig, "网页节点", 2, "deepseek");
        var appBinding = await pool.BindAsync(node, "AI_Apps_4KB", "deepseek");
        var webBinding = await WebBindAsync(pool, node, "deepseek-01", "deepseek", $"web-deepseek-{Guid.NewGuid():N}");
        Assert.Contains("web", await pool.RowAsync("SELECT channel FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);", ("@id", webBinding.ToString())));

        // The admin web_node run: two prompts on deepseek, executor and deadline written on each task, the executor on the run target.
        var domestic = new DomesticCollectorStore(pool.Database);
        var webRun = (await domestic.CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, cycle.Site, cycle.Prompts,
            [new CollectorPlatformSelection("deepseek", "deepseek.consumer_web")], $"web-node-{Guid.NewGuid():N}",
            RequiredWebExecutor: "web_node"))).RunId;
        Assert.Equal($"{cycle.Prompts.Length}|{cycle.Prompts.Length}|{cycle.Prompts.Length}", await pool.RowAsync("""
            SELECT COUNT(*), COALESCE(SUM(required_web_executor = 'web_node'), 0), COALESCE(SUM(deadline_at > UTC_TIMESTAMP(6)), 0)
            FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) AND channel = 'consumer_web';
            """, ("@run", webRun.ToString())));
        Assert.Equal("web_node", await pool.RowAsync("""
            SELECT JSON_UNQUOTE(JSON_EXTRACT(request_options, '$.requiredWebExecutor')) FROM run_engines WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", webRun.ToString())));

        // Another executor value is refused by the store as well as by the controller.
        var bad = await Assert.ThrowsAsync<CollectorStoreException>(() => domestic.CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant,
            cycle.Site, cycle.Prompts, [new CollectorPlatformSelection("deepseek", "deepseek.consumer_web")], $"web-bad-{Guid.NewGuid():N}",
            RequiredWebExecutor: "android_browser")));
        Assert.Equal(("INVALID_WEB_EXECUTOR", 400), Code(bad));

        // The App binding gets the App tasks, never a web_node task.
        for (var i = 0; i < cycle.Prompts.Length; i++)
        {
            var app = (await store.LeaseAsync(new AppLeaseCommand(node, appBinding, 60))).Task!;
            Assert.Equal((cycle.Run, "consumer_app"), (app.RunId, app.Channel));
            await pool.FinishAsync(app.Id);
        }
        AssertEmpty(await store.LeaseAsync(new AppLeaseCommand(node, appBinding, 60)), AppLeaseEmptyReason.NoTask, 60, 60);

        // The web binding gets a web_node task; while it holds it, a second lease is refused as busy (one task per account).
        var web = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal((webRun, "consumer_web", "deepseek.consumer_web"), (web.RunId, web.Channel, web.PlatformEntryCode));
        Assert.Equal(AppLeaseEmptyReason.DeviceBusy, (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Reason);

        // The old shared-token desktop path never sees web_node tasks, even with an account and an open gate.
        var profile = Guid.NewGuid();
        await pool.ExecAsync("""
            INSERT INTO collector_session_profiles (id, tenant_id, platform_code, region, label, status, hourly_quota, daily_quota, min_interval_seconds, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), 'deepseek', 'cn', 'web-old', 'active', 100, 100, 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO collector_platform_dispatch_states (tenant_id, region, platform_code, min_interval_seconds, daily_cap, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), 'cn', 'deepseek', 0, 100, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", profile.ToString()), ("@tenant", rig.Tenant.ToString()));
        Assert.Empty(await domestic.LeaseAsync(new CollectorLeaseCommand(rig.Tenant, "old-web", CollectorRegion.Cn, ["deepseek"], 5, 60, profile)));
        Assert.Empty(await domestic.LeaseAsync(new CollectorLeaseCommand(rig.Tenant, "old-web", CollectorRegion.Cn, ["deepseek"], 5, 60)));

        // The result: accepted, stored as a web answer (scraped), citations with URLs written, nothing charged. (DeepSeek's search
        // results are no citations: the source without a link does not count against the answer.)
        var response = await store.SubmitResultAsync(WebResult(node, "deepseek-01", web,
            new AppResultCitation("中仪股份", "zy-cam.com", "https://www.zy-cam.com/news/1.html", "inline"),
            new AppResultCitation("无链接来源", "某站", null, "search_results")));
        Assert.Equal(CollectorResultDisposition.Accepted, response.Disposition);
        Assert.Equal("succeeded|scraped|domestic_collector|1|consumer_web", await pool.RowAsync("""
            SELECT c.status, c.capture_mode, c.provider, (SELECT COUNT(*) FROM citations WHERE check_id = c.id),
                   JSON_UNQUOTE(JSON_EXTRACT(s.provider_metadata, '$.channel'))
            FROM visibility_checks c JOIN collector_result_submissions s ON s.collector_task_id = UUID_TO_BIN(@task)
            WHERE c.id = UUID_TO_BIN(@check);
            """, ("@task", web.Id.ToString()), ("@check", web.CheckId.ToString())));
        Assert.Equal(0, await pool.CountAsync("""
            SELECT COUNT(*) FROM monitoring_credit_items WHERE check_id = UUID_TO_BIN(@check);
            """, ("@check", web.CheckId.ToString())));
        Assert.Equal("succeeded", await pool.RowAsync("SELECT status FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", web.Id.ToString())));

        // A web binding cannot submit for an App task and an App binding's device cannot submit for a web task (lease owner check).
        var next = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal(webRun, next.RunId);
        var foreign = await store.SubmitResultAsync(WebResult(node, "AI_Apps_4KB", next));
        Assert.Equal(CollectorResultDisposition.Stale, foreign.Disposition);
        await pool.FinishAsync(next.Id);
    });

    [AppChannelMySqlFact]
    public Task AWebAccountLeavesATaskItMayHaveSentToTheOthersFirst() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("webnode-fail");
        var cycle = await CycleAsync(rig, "网页失败", 1, "qwen");
        var webBinding = await WebBindAsync(pool, node, "qwen-01", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        await new DomesticCollectorStore(pool.Database).CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, cycle.Site, cycle.Prompts,
            [new CollectorPlatformSelection("qwen", "qwen.consumer_web")], $"web-fail-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"));

        // Not sent: back to the queue, left to other accounts for five minutes, then this one may take it again.
        var first = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        var notSent = await store.ReportFailureAsync(new AppFailureCommand(node, webBinding, AppFailureCode.ContractChanged, CollectorPhase.PreSend,
            new(first.Id, first.LeaseVersion), "not_sent"));
        Assert.Equal(CollectorTaskDisposition.Requeued, notSent.TaskDisposition);
        Assert.Equal("retryable_failed", await pool.RowAsync("SELECT status FROM collector_tasks WHERE id = UUID_TO_BIN(@id);", ("@id", first.Id.ToString())));
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Reason);
        await pool.AgeTaskAttemptsAsync(first.Id);

        // Sent state unknown after the send: queued for another account first; this one waits five minutes and longer while another is online.
        var again = (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Task!;
        Assert.Equal(first.Id, again.Id);
        var unknown = await store.ReportFailureAsync(new AppFailureCommand(node, webBinding, AppFailureCode.CollectionTimeout, CollectorPhase.PostSend,
            new(again.Id, again.LeaseVersion), "unknown"));
        Assert.Equal(CollectorTaskDisposition.Requeued, unknown.TaskDisposition);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Reason);
        await pool.AgeTaskAttemptsAsync(first.Id);
        var other = await WebBindAsync(pool, node, "qwen-02", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, webBinding, 120))).Reason);
        Assert.Equal(first.Id, (await store.LeaseAsync(new AppLeaseCommand(node, other, 120))).Task?.Id);
        await pool.FinishAsync(first.Id);
    });

    [AppChannelMySqlFact]
    public Task ABindingKeepsItsChannelAndAccountLabelsAreUniquePerChannel() => PoolAsync(async (pool, _) =>
    {
        var (node, _) = await pool.NodeAsync("webnode-ch");
        var label = $"shared-{Guid.NewGuid():N}";
        // The same label may exist once per channel.
        await pool.BindAsync(node, "AI_Apps_4KB", "qwen", label);
        await WebBindAsync(pool, node, "qwen-01", "qwen", label);
        // A report that names the other channel for an existing slot is refused; the binding keeps its channel.
        var mismatch = await pool.Store().ReportBindingsAsync(new AppBindingReportCommand(node, "web-rev",
            [new AppBindingReport("qwen-01", "qwen", label, "camoufox", "152.0.4", "152.0.4", "macOS", "ok")]));
        Assert.Equal("BINDING_CHANNEL_MISMATCH", Assert.Single(mismatch.Rejected).Code);
        Assert.Equal("web", await pool.RowAsync("SELECT channel FROM collector_app_bindings WHERE node_id = @node AND device_id = 'qwen-01';", ("@node", node)));
        // An unknown channel is refused per item.
        var unknown = await pool.Store().ReportBindingsAsync(new AppBindingReportCommand(node, "web-rev",
            [new AppBindingReport("qwen-02", "qwen", $"x-{Guid.NewGuid():N}", "camoufox", null, null, null, "ok", Channel: "browser")]));
        Assert.Equal("INVALID_BINDING_CHANNEL", Assert.Single(unknown.Rejected).Code);
    });
}
