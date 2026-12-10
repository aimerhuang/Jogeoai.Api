using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

[Collection(AppChannelSqlCollection.Name)]
public sealed class AndroidWebAnalysisSqlTests
{
    [AndroidWebNodeSqlFact]
    public async Task PublishedAnalysisCompletesOnceAfterAcceptedResultAndReplay()
    {
        var cs = Environment.GetEnvironmentVariable(AndroidWebNodeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database);
        var database = new MySqlDatabase(cs);
        var queue = Options.Create(new AndroidWebQueueOptions());
        var management = new ManagementStore(database);
        var runs = new DomesticCollectorStore(database, queue);
        var nodeStore = new AndroidWebNodeStore(database, queue);
        var admin = new AndroidWebAdminStore(database, queue);
        // 迁移 070 之后按品牌登记绑定、配置单机验收路由和提交验收只在旧口径（共享绑定开关关闭）下可用；本用例用旧口径布置存量绑定。
        var legacyAdmin = new AndroidWebAdminStore(database, Options.Create(new AndroidWebQueueOptions { SharedBindings = new() { Enabled = false } }));
        var ct = CancellationToken.None;
        var tenant = await SeedTenantAsync(cs);
        var site = (await management.CreateBrandAsync(tenant, new BrandWrite("安卓网页验收",
            $"{Guid.NewGuid():N}.example", Description: "测试网页回答的分析与渠道归属。"))).SiteId;
        var prompt = await management.CreatePromptAsync(tenant, site, new PromptWrite("请说明这个测试品牌的服务。", "zh-CN"));
        var pool = new AppLeaseSqlTests.Pool(cs);
        var (node, _) = await pool.NodeAsync("web-analysis");
        var account = Guid.NewGuid();
        await ExecAsync(cs, """
            UPDATE collector_app_nodes SET activated_at=UTC_TIMESTAMP(6) WHERE node_id=@node;
            INSERT INTO collector_session_profiles(id,tenant_id,platform_code,region,label,created_at,updated_at)
            VALUES(UUID_TO_BIN(@account),UUID_TO_BIN(@tenant),'ernie','cn','qa-analysis',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            """, ("@node", node), ("@tenant", tenant.ToString()), ("@account", account.ToString()));
        const string device = "web-test-device";
        var binding = await legacyAdmin.SaveBinding(tenant, site, "ernie", new(node, device, "com.android.browser", account,
            "test-v1", DateTimeOffset.UtcNow.AddMinutes(-1), true), ct);
        Assert.Equal("accepted", await nodeStore.ProbeAsync(node, new(binding.BindingId, device, "com.android.browser", "9",
            "ernie", "test-v1", DateTimeOffset.UtcNow, "ready"), ct));
        await legacyAdmin.ConfigureRoute(tenant, site, "ernie", new("qualification", [device]), ct);
        var created = await runs.CreateRunAsync(new(tenant, site, [prompt.PromptId], [new("ernie", "ernie.consumer_web")],
            Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
        var fixedDevice = Assert.Single(await admin.Metrics(tenant, site, ct, node, device), m => m.PlatformCode == "ernie");
        Assert.Equal((1, 0), (fixedDevice.PlannedChecks, fixedDevice.SentChecks));
        Assert.Equal(400, (await Assert.ThrowsAsync<CollectorStoreException>(() => admin.Metrics(tenant, site, ct, node))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<CollectorStoreException>(() => admin.Metrics(tenant, site, ct, node, "unbound-device"))).StatusCode);
        // A task from the unrestricted pool has no physical device until the first lease.
        await ExecAsync(cs, "UPDATE collector_tasks SET web_candidate_devices=NULL WHERE run_id=UUID_TO_BIN(@run)", ("@run", created.RunId.ToString()));
        var unassigned = Assert.Single(await admin.Metrics(tenant, site, ct, node, device), m => m.PlatformCode == "ernie");
        Assert.Equal(0, unassigned.PlannedChecks);
        Assert.Equal(1, Assert.Single(await admin.Metrics(tenant, site, ct), m => m.PlatformCode == "ernie").PlannedChecks);
        var lease = Assert.IsType<AndroidWebLease>(await nodeStore.LeaseAsync(node, new(binding.BindingId, device), ct));
        var action = new AndroidWebAction(binding.BindingId, device, lease.LeaseVersion);
        await nodeStore.AdvanceAsync(node, lease.TaskId, action, "intent", ct);
        var intentOnly = Assert.Single(await admin.Metrics(tenant, site, ct), m => m.PlatformCode == "ernie");
        Assert.Equal((0, 1), (intentOnly.ClickedChecks, intentOnly.IntentWithoutConfirmedClick));
        await nodeStore.AdvanceAsync(node, lease.TaskId, action with { ClickObserved = true }, "heartbeat", ct);
        var clicked = Assert.Single(await admin.Metrics(tenant, site, ct), m => m.PlatformCode == "ernie");
        Assert.Equal((1, 0, 0), (clicked.ClickedChecks, clicked.SentChecks, clicked.IntentWithoutConfirmedClick));
        await nodeStore.AdvanceAsync(node, lease.TaskId, action, "sent", ct);
        var result = new AndroidWebResult(binding.BindingId, device, lease.LeaseVersion, Guid.NewGuid().ToString(),
            "安卓网页验收提供网页可见性分析。", [], "empty", DateTimeOffset.UtcNow, SearchQueries: ["测试品牌"], QueryAvailability: "available", ReportedCitationCount: 0);
        Assert.Equal(CollectorResultDisposition.Accepted, (await nodeStore.ResultAsync(node, lease.TaskId, result, ct)).Disposition);
        Assert.Equal(CollectorResultDisposition.Duplicate, (await nodeStore.ResultAsync(node, lease.TaskId, result, ct)).Disposition);
        var deviceResult = Assert.Single(await admin.Metrics(tenant, site, ct, node, device), m => m.PlatformCode == "ernie");
        Assert.Equal((1, 1, 1, 1, 1), (deviceResult.PlannedChecks, deviceResult.ClickedChecks, deviceResult.SentChecks,
            deviceResult.ReturnedChecks, deviceResult.AcceptedChecks));
        const string other = "unused-test-device";
        await legacyAdmin.SaveBinding(tenant, site, "ernie", new(node, other, "com.android.browser", account,
            "test-v1", DateTimeOffset.UtcNow.AddMinutes(-1), false), ct);
        Assert.Equal(0, Assert.Single(await admin.Metrics(tenant, site, ct, node, other), m => m.PlatformCode == "ernie").PlannedChecks);
        var progress = Assert.Single((await runs.GetChecksAsync(tenant, created.RunId, null, 10, null, ct)).Items).WebProgress!;
        Assert.NotNull(progress.StartedAt);
        Assert.True(progress.CompletedAt >= progress.StartedAt);
        Assert.Equal(("plain_text", 0, "available"), (progress.AnswerFormat, progress.ReportedCitationCount, progress.QueryAvailability));
        Assert.Equal(["测试品牌"], progress.SearchQueries);
        Assert.Equal("in_progress", (await runs.GetRunAsync(tenant, created.RunId, ct))!.AnalysisStatus);
        Assert.Equal(1, await pool.CountAsync("SELECT COUNT(*) FROM analysis_check_work WHERE check_id=UUID_TO_BIN(@id)", ("@id", lease.CheckId.ToString())));
        var analyzer = new AnalysisStore(database);
        for (var i = 0; i < 10 && (await runs.GetRunAsync(tenant, created.RunId, ct))!.AnalysisStatus != "completed"; i++)
            await analyzer.ProcessPendingAsync("android-qa-analysis", 10, ct);
        Assert.Equal("completed", (await runs.GetRunAsync(tenant, created.RunId, ct))!.AnalysisStatus);
    }
}
