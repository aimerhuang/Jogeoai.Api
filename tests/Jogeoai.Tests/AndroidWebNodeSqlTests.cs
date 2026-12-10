using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>已迁移至 071 的隔离库测试（070 起账号在全局账号表），包含实际 MySQL 事务与原生设备互斥。</summary>
public sealed class AndroidWebNodeSqlFactAttribute : FactAttribute
{
    internal const string Variable = "JOGEOAI_ANDROID_WEB_NODE_TEST_CONNECTION";
    public AndroidWebNodeSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))) Skip = "需要显式提供已迁移至 071 的临时测试库。";
    }
}

[Collection(AppChannelSqlCollection.Name)]
public class AndroidWebNodeSqlTests
{
    [AndroidWebNodeSqlFact]
    public async Task LeaseIntentRecoveryAndResultReplayRespectOriginalDevice()
    {
        var cs = Environment.GetEnvironmentVariable(AndroidWebNodeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        var db = new MySqlDatabase(cs);
        var pool = new AppLeaseSqlTests.Pool(cs);
        var web = new AndroidWebNodeStore(db, Options.Create(new AndroidWebQueueOptions()));
        var tenant = await SeedTenantAsync(cs);
        var (node, _) = await pool.NodeAsync("android-web-sql");
        const string device = "emulator-fixture";
        var profile = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var ct = CancellationToken.None;
        try
        {
            var app = await pool.BindAsync(node, device, "qwen");
            var site = await SeedBrandAsync(cs, tenant, "android-node-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "单份真实快照？", 1);
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_accounts (id,platform_code,label,status,status_changed_at,created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@profile),'qwen',@node,'active',UTC_TIMESTAMP(6),'test',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at,approved_at)
                VALUES(UUID_TO_BIN(@b),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@dev,'qwen','com.android.browser',
                  UUID_TO_BIN(@profile),1,'2026-01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'qwen','qualification',JSON_ARRAY(@dev),UTC_TIMESTAMP(6));
                """, ("@profile", profile.ToString()), ("@b", binding.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@node", node), ("@dev", device));
            var probe = new AndroidWebProbe(binding, device, "com.android.browser", "9", "qwen", "2026-01", DateTimeOffset.UtcNow, "ready");
            Assert.Equal("accepted", await web.ProbeAsync(node, probe, ct));
            Assert.Equal("stale", await web.ProbeAsync(node, probe with { ObservedAt = probe.ObservedAt.AddSeconds(-1) }, ct));
            // The node reads its own bindings instead of copying their identifiers into the host configuration.
            Assert.Equal(new AndroidWebNodeBinding(binding, tenant, site, device, "qwen", "com.android.browser", "2026-01", true),
                Assert.Single(await web.BindingsAsync(node, ct)));
            Assert.Empty(await web.BindingsAsync(node + "-other", ct));
            var source = new DomesticCollectorStore(db);
            var run = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            Assert.Equal(1, run.TotalChecks);
            var request = new AndroidWebLeaseRequest(binding, device);
            // The native channel gets the physical device first. A browser claim must wait without touching its task.
            var rig = AppCycleRunSqlTests.Build(cs, tenant);
            await AppLeaseSqlTests.CycleAsync(rig, "physical mutex-" + Guid.NewGuid().ToString("N"), 1, "qwen");
            var nativeLease = await pool.Store(tenant).LeaseAsync(new(node, app, 60), ct);
            Assert.NotNull(nativeLease.Task);
            Assert.Null(await web.LeaseAsync(node, request, ct));
            await pool.FinishAsync(nativeLease.Task.Id);
            var claims = await Task.WhenAll(web.LeaseAsync(node, request, ct), web.LeaseAsync(node, request, ct));
            var task = Assert.Single(claims, x => x is not null)!;
            Assert.False(task.RecoveryOnly);
            var native = await pool.Store(tenant).LeaseAsync(new(node, app, 60), ct);
            Assert.Equal(AppLeaseEmptyReason.DeviceBusy, native.Reason);
            var action = new AndroidWebAction(binding, device, task.LeaseVersion);
            Assert.Equal("accepted", (await web.AdvanceAsync(node, task.TaskId, action, "intent", ct)).Disposition);
            Assert.Equal("duplicate", (await web.AdvanceAsync(node, task.TaskId, action, "intent", ct)).Disposition);
            await Assert.ThrowsAsync<CollectorStoreException>(() => web.AdvanceAsync(node, task.TaskId, action with { SendState = "not_sent", Code = "device_offline", Phase = "open" }, "fail", ct));
            var recoveryAck = await web.AdvanceAsync(node, task.TaskId, action with { SendState = "unknown", Code = "send_unknown", Phase = "send" }, "fail", ct);
            Assert.False(recoveryAck.AttemptEnded);
            var transportFailure = action with { SendState = "sent", Code = "node_request_failed", Phase = "read" };
            Assert.False((await web.AdvanceAsync(node, task.TaskId, transportFailure, "fail", ct)).AttemptEnded);
            var recovery = request with { RecoveryTaskId = task.TaskId, RecoveryLeaseVersion = task.LeaseVersion };
            Assert.Null(await web.LeaseAsync(node, recovery with { RecoveryTaskId = Guid.NewGuid() }, ct));
            Assert.Null(await web.LeaseAsync(node, recovery with { RecoveryLeaseVersion = task.LeaseVersion + 1 }, ct));
            var restored = await web.LeaseAsync(node, recovery, ct);
            Assert.NotNull(restored);
            Assert.True(restored.RecoveryOnly);
            Assert.Equal(task.LeaseVersion, restored.LeaseVersion);
            await web.AdvanceAsync(node, task.TaskId, action, "sent", ct);
            const string expireLease = "UPDATE collector_tasks SET lease_until=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@id);";
            await pool.ExecAsync(expireLease, ("@id", task.TaskId.ToString()));
            var expiredHeartbeat = await Assert.ThrowsAsync<CollectorStoreException>(() => web.AdvanceAsync(node, task.TaskId, action, "heartbeat", ct));
            Assert.Equal(409, expiredHeartbeat.StatusCode);
            var result = new AndroidWebResult(binding, device, task.LeaseVersion, "fixture-" + task.TaskId, "42",
                [new("https://example.org/one"), new("https://example.org/two")], "partial", ReportedCitationCount: 1);
            var invalidSources = await Assert.ThrowsAsync<CollectorStoreException>(() => web.ResultAsync(node, task.TaskId, result with { SourceStatus = "complete" }, ct));
            Assert.Equal(400, invalidSources.StatusCode);
            var first = await web.ResultAsync(node, task.TaskId, result, ct);
            Assert.Equal(CollectorResultDisposition.Accepted, first.Disposition);
            var replay = await web.ResultAsync(node, task.TaskId, result, ct);
            Assert.Equal(CollectorResultDisposition.Duplicate, replay.Disposition);
            Assert.Equal(CollectorResultDisposition.Accepted, replay.OriginalDisposition);
            Assert.Equal(first.ResultHash, replay.ResultHash);
            Assert.Equal("partial|1|2", await pool.RowAsync("""
                SELECT JSON_VALUE(c.result_metadata,'$.webEvidence.sourceStatus'),JSON_VALUE(c.result_metadata,'$.webEvidence.reportedCitationCount'),
                  (SELECT COUNT(*) FROM citations WHERE check_id=c.id) FROM visibility_checks c WHERE c.id=UUID_TO_BIN(@id);
                """, ("@id", task.CheckId.ToString())));
            var conflict = await Assert.ThrowsAsync<CollectorStoreException>(() => web.ResultAsync(node, task.TaskId, result with { AnswerText = "43" }, ct));
            Assert.Equal(409, conflict.StatusCode);
            var markReview = action with { SendState = "sent", Code = "receipt_unverified", Phase = "upload" };
            Assert.Equal("review_required", (await web.AdvanceAsync(node, task.TaskId, markReview, "fail", ct)).ResultDisposition);
            var reviewed = await web.AdvanceAsync(node, task.TaskId, markReview, "fail", ct);
            Assert.Equal(("duplicate", "review_required"), (reviewed.Disposition, reviewed.ResultDisposition));
            var cooldown = await pool.Store(tenant).LeaseAsync(new(node, app, 60), ct);
            Assert.Equal(AppLeaseEmptyReason.DeviceBusy, cooldown.Reason);
            var foreign = await Assert.ThrowsAsync<CollectorStoreException>(() => web.ResultAsync(node + "-other", task.TaskId, result, ct));
            Assert.Equal(403, foreign.StatusCode);

            // Advance the device and quota clocks between synthetic runs instead of sleeping.
            const string resetClocks = """
                UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6)-INTERVAL 2 MINUTE WHERE binding_id=UUID_TO_BIN(@b);
                UPDATE collector_android_web_accounts SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@account);
                UPDATE collector_platform_dispatch_states SET last_dispatched_at=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                """;
            await pool.ExecAsync(resetClocks, ("@b", binding.ToString()), ("@account", profile.ToString()), ("@tenant", tenant.ToString()));
            await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            var rejected = await web.LeaseAsync(node, request, ct);
            Assert.NotNull(rejected);
            var rejection = new AndroidWebAction(binding, device, rejected.LeaseVersion, Code: "result_rejected", Phase: "upload", SendState: "sent");
            await web.AdvanceAsync(node, rejected.TaskId, new(binding, device, rejected.LeaseVersion), "intent", ct);
            await pool.ExecAsync(expireLease, ("@id", rejected.TaskId.ToString()));
            Assert.True((await web.AdvanceAsync(node, rejected.TaskId, rejection, "fail", ct)).AttemptEnded);
            Assert.Equal("terminal_failed|WEB_ANDROID_FAILED", await pool.RowAsync("SELECT status,last_error_code FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", rejected.TaskId.ToString())));
            Assert.Equal("duplicate", (await web.AdvanceAsync(node, rejected.TaskId, rejection, "fail", ct)).Disposition);

            await pool.ExecAsync(resetClocks, ("@b", binding.ToString()), ("@account", profile.ToString()), ("@tenant", tenant.ToString()));
            var pending = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            Assert.Null(await web.LeaseAsync(node, recovery, ct));
            var unknown = await web.LeaseAsync(node, request, ct);
            Assert.NotNull(unknown);
            Assert.Equal(pending.RunId, unknown.RunId);
            var secondAction = new AndroidWebAction(binding, device, unknown.LeaseVersion);
            await web.AdvanceAsync(node, unknown.TaskId, secondAction, "intent", ct);
            await pool.ExecAsync("UPDATE collector_android_web_attempts SET execution_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE task_id=UUID_TO_BIN(@id);", ("@id", unknown.TaskId.ToString()));
            Assert.Equal(CollectorResultDisposition.Stale, (await web.ResultAsync(node, unknown.TaskId,
                result with { LeaseVersion = unknown.LeaseVersion, IdempotencyKey = "expired-before-worker" }, ct)).Disposition);
            Assert.True(await web.ExpireAsync(ct) > 0);
            Assert.Equal("terminal_failed|WEB_ANDROID_SEND_UNKNOWN", await pool.RowAsync("SELECT status,last_error_code FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", unknown.TaskId.ToString())));
            var stale = await web.ResultAsync(node, unknown.TaskId, result with { LeaseVersion = unknown.LeaseVersion }, ct);
            Assert.Equal(CollectorResultDisposition.Stale, stale.Disposition);
            var staleReplay = await web.ResultAsync(node, unknown.TaskId, result with { LeaseVersion = unknown.LeaseVersion }, ct);
            Assert.Equal(CollectorResultDisposition.Stale, staleReplay.OriginalDisposition);
            Assert.Null(staleReplay.CheckId);
            await web.ExpireAsync(ct);
            var queued = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            await pool.ExecAsync("UPDATE collector_tasks SET web_queue_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE run_id=UUID_TO_BIN(@run);", ("@run", queued.RunId.ToString()));
            await web.ExpireAsync(ct);
            Assert.Equal("WEB_ANDROID_NOT_STARTED", await pool.RowAsync("SELECT last_error_code FROM collector_tasks WHERE run_id=UUID_TO_BIN(@run);", ("@run", queued.RunId.ToString())));

            const string idleDevice = "emulator-fixture-b";
            var idleBinding = Guid.NewGuid();
            await pool.BindAsync(node, idleDevice, "qwen");
            await pool.ExecAsync("""
                UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,session_state,contract_version,contract_reviewed_at,observed_at,qualified_at,approved_at)
                SELECT UUID_TO_BIN(@idle),tenant_id,site_id,node_id,@dev,platform_code,browser_package,account_id,
                  enabled,session_state,contract_version,contract_reviewed_at,observed_at,qualified_at,approved_at
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
                UPDATE collector_android_web_routes SET mode='pilot',candidate_devices=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                UPDATE collector_android_web_accounts SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@account);
                UPDATE collector_platform_dispatch_states SET last_dispatched_at=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6)-INTERVAL 2 MINUTE WHERE binding_id=UUID_TO_BIN(@b);
                """, ("@b", binding.ToString()), ("@idle", idleBinding.ToString()), ("@dev", idleDevice),
                ("@tenant", tenant.ToString()), ("@account", profile.ToString()));
            var pilot = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")],
                Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
            Assert.Null(await web.LeaseAsync(node, request, ct));
            var idleLease = await web.LeaseAsync(node, new(idleBinding, idleDevice), ct);
            Assert.NotNull(idleLease);
            Assert.Equal(pilot.RunId, idleLease.RunId);
            await pool.ExecAsync("UPDATE collector_tasks SET web_queue_deadline_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@id);", ("@id", idleLease.TaskId.ToString()));
            var notSent = new AndroidWebAction(idleBinding, idleDevice, idleLease.LeaseVersion,
                Code: "browser_unavailable", Phase: "open", SendState: "not_sent");
            Assert.True((await web.AdvanceAsync(node, idleLease.TaskId, notSent, "fail", ct)).AttemptEnded);
            Assert.True((await web.AdvanceAsync(node, idleLease.TaskId, notSent, "fail", ct)).AttemptEnded);
            Assert.Equal("WEB_ANDROID_FAILED", await pool.RowAsync("SELECT last_error_code FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", idleLease.TaskId.ToString())));

            await pool.ExecAsync("UPDATE collector_android_web_bindings SET enabled=0 WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Equal("paused", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "challenge_required" }, ct));
            Assert.Equal("active", await pool.RowAsync("SELECT status FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString())));
            await pool.ExecAsync("UPDATE collector_android_web_bindings SET enabled=1 WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "identity_mismatch" }, ct));
            Assert.Equal("operator_required", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow }, ct));
            await pool.ExecAsync("UPDATE collector_android_web_bindings SET session_state='unverified' WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "rate_limited" }, ct));
            Assert.Equal("cooling", await pool.RowAsync("SELECT status FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString())));
            await pool.ExecAsync("UPDATE collector_android_web_accounts SET cooldown_until=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "rate_limited" }, ct));
            var seconds = await pool.CountAsync("SELECT TIMESTAMPDIFF(SECOND,UTC_TIMESTAMP(6),cooldown_until) FROM collector_android_web_accounts WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString()));
            Assert.InRange(seconds, 3590, 3600);

            // Two bindings of another brand are distinct. A repeated probe from one binding counts once.
            // 070 起一台设备的一个网站只有一条绑定，第二条绑定放在另一台设备上，用另一个账号。
            var otherSite = await SeedBrandAsync(cs, tenant, "android-circuit-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            var otherBinding = Guid.NewGuid();
            var otherAccount = Guid.NewGuid();
            const string otherDevice = "emulator-fixture-c";
            await pool.BindAsync(node, otherDevice, "qwen");
            await pool.ExecAsync("""
                INSERT INTO collector_android_web_accounts (id,platform_code,label,status,status_changed_at,created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@account),'qwen',CONCAT(@dev,'-',BIN_TO_UUID(UUID_TO_BIN(@account))),'active',UTC_TIMESTAMP(6),'test',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at,approved_at)
                SELECT UUID_TO_BIN(@other),tenant_id,UUID_TO_BIN(@site),node_id,@dev,platform_code,
                    browser_package,UUID_TO_BIN(@account),enabled,contract_version,contract_reviewed_at,approved_at
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@first);
                """, ("@other", otherBinding.ToString()), ("@site", otherSite.ToString()), ("@first", binding.ToString()),
                ("@account", otherAccount.ToString()), ("@dev", otherDevice));
            const string circuitPaused = "SELECT COUNT(*) FROM collector_android_web_circuits WHERE platform_code='qwen' AND paused_at IS NOT NULL;";
            Assert.Equal(0, await pool.CountAsync(circuitPaused));
            // 070 起熔断只计已验证绑定的会话掉线，并按账号去重：两条绑定都先标为已验证，各用一个账号。
            // 统计窗口从这里开始，不受本库里其他用例早先的掉线影响。
            await pool.ExecAsync("""
                UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6) WHERE id IN (UUID_TO_BIN(@a),UUID_TO_BIN(@b));
                UPDATE collector_android_web_circuits SET last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code='qwen';
                """, ("@a", binding.ToString()), ("@b", otherBinding.ToString()));
            var loginProbe = probe with { State = "login_required" };
            await web.ProbeAsync(node, loginProbe with { ObservedAt = DateTimeOffset.UtcNow }, ct);
            await web.ProbeAsync(node, loginProbe with { ObservedAt = DateTimeOffset.UtcNow }, ct);
            Assert.Equal(0, await pool.CountAsync(circuitPaused));
            try
            {
                await web.ProbeAsync(node, loginProbe with { BindingId = otherBinding, DeviceId = otherDevice, ObservedAt = DateTimeOffset.UtcNow }, ct);
                Assert.Equal(1, await pool.CountAsync(circuitPaused));
            }
            finally
            {
                await pool.ExecAsync("UPDATE collector_android_web_circuits SET paused_at=NULL WHERE platform_code='qwen';");
            }
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                DELETE FROM collector_android_web_accounts WHERE label LIKE CONCAT(@n,'%') OR label LIKE CONCAT('emulator-fixture-c-%');
                DELETE FROM collector_app_events WHERE node_id=@n;
                DELETE FROM collector_app_bindings WHERE node_id=@n;
                DELETE FROM collector_app_devices WHERE node_id=@n;
                DELETE FROM collector_app_nodes WHERE node_id=@n;
                """, ("@n", node));
            // Migration 035 makes health audit events append-only. Their owner and related rows are
            // retained with the disposable database so their foreign keys remain valid.
            if (await pool.CountAsync("SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())) == 0)
                await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }

    /// <summary>运行列表的 requiredWebExecutor 筛选：只返回安卓网页运行，非法值 400，且筛选绑定游标。</summary>
    [AndroidWebNodeSqlFact]
    public async Task SiteRunListFiltersAndroidBrowserRunsAndBindsTheFilterToTheCursor()
    {
        var cs = Environment.GetEnvironmentVariable(AndroidWebNodeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        var db = new MySqlDatabase(cs);
        var pool = new AppLeaseSqlTests.Pool(cs);
        var web = new AndroidWebNodeStore(db, Options.Create(new AndroidWebQueueOptions()));
        var tenant = await SeedTenantAsync(cs);
        var (node, _) = await pool.NodeAsync("android-web-list");
        const string device = "emulator-list";
        var profile = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var ct = CancellationToken.None;
        try
        {
            await pool.BindAsync(node, device, "qwen");
            var site = await SeedBrandAsync(cs, tenant, "android-list-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "运行列表筛选？", 1);
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_accounts (id,platform_code,label,status,status_changed_at,created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@profile),'qwen',@node,'active',UTC_TIMESTAMP(6),'test',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at,approved_at)
                VALUES(UUID_TO_BIN(@b),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@dev,'qwen','com.android.browser',
                  UUID_TO_BIN(@profile),1,'2026-01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'qwen','qualification',JSON_ARRAY(@dev),UTC_TIMESTAMP(6));
                """, ("@profile", profile.ToString()), ("@b", binding.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@node", node), ("@dev", device));
            var probe = new AndroidWebProbe(binding, device, "com.android.browser", "9", "qwen", "2026-01", DateTimeOffset.UtcNow, "ready");
            Assert.Equal("accepted", await web.ProbeAsync(node, probe, ct));
            var source = new DomesticCollectorStore(db);
            var desktop = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString()), ct);
            var android = await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(),
                RequiredWebExecutor: "android_browser"), ct);
            var runs = new VisibilityRunQueryStore(db);

            var all = await runs.ListSiteRunsAsync(tenant, site, null, null, null, null, null, 50, cancellationToken: ct);
            Assert.Equal(new[] { desktop.RunId, android.RunId }.Order(), all.Items.Select(item => item.RunId).Order());
            // Values are trimmed and case-folded like the other filters.
            var filtered = await runs.ListSiteRunsAsync(tenant, site, null, null, null, null, null, 50, " Android_Browser ", ct);
            var only = Assert.Single(filtered.Items);
            Assert.Equal(android.RunId, only.RunId);
            Assert.Equal("android_browser", only.RequiredWebExecutor);
            Assert.Null(filtered.NextCursor);
            Assert.Single((await runs.ListSiteRunsAsync(tenant, site, null, "domestic_collector", null, null, null, 50, "android_browser", ct)).Items);

            var invalid = await Assert.ThrowsAsync<CollectorStoreException>(() =>
                runs.ListSiteRunsAsync(tenant, site, null, null, null, null, null, 50, "desktop_browser", ct));
            Assert.Equal(("INVALID_WEB_EXECUTOR", 400), (invalid.Code, invalid.StatusCode));

            // A cursor issued without the filter cannot be reused once the filter changes.
            var firstPage = await runs.ListSiteRunsAsync(tenant, site, null, null, null, null, null, 1, cancellationToken: ct);
            Assert.NotNull(firstPage.NextCursor);
            var mismatch = await Assert.ThrowsAsync<CollectorStoreException>(() =>
                runs.ListSiteRunsAsync(tenant, site, null, null, null, null, firstPage.NextCursor, 1, "android_browser", ct));
            Assert.Equal(("INVALID_CURSOR", 400), (mismatch.Code, mismatch.StatusCode));
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                DELETE FROM collector_android_web_accounts WHERE label LIKE CONCAT(@n,'%') OR label LIKE CONCAT('emulator-fixture-c-%');
                DELETE FROM collector_app_events WHERE node_id=@n;
                DELETE FROM collector_app_bindings WHERE node_id=@n;
                DELETE FROM collector_app_devices WHERE node_id=@n;
                DELETE FROM collector_app_nodes WHERE node_id=@n;
                """, ("@n", node));
            if (await pool.CountAsync("SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())) == 0)
                await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }

    /// <summary>2026-12-07 故障复验报告中由 API 判定的部分：执行截止前的回传、回传被拒、控制面短时失败、未识别虚机的探测和采集时间。</summary>
    [AndroidWebNodeSqlFact]
    public async Task SendsRegisteredBeforeTheExecutionLimitAreJudgedByAttemptOwnership()
    {
        var cs = Environment.GetEnvironmentVariable(AndroidWebNodeSqlFactAttribute.Variable)!;
        Assert.StartsWith("jogeoai_android_web_test", new MySqlConnectionStringBuilder(cs).Database, StringComparison.Ordinal);
        var db = new MySqlDatabase(cs);
        var pool = new AppLeaseSqlTests.Pool(cs);
        var web = new AndroidWebNodeStore(db, Options.Create(new AndroidWebQueueOptions()));
        var tenant = await SeedTenantAsync(cs);
        var (node, _) = await pool.NodeAsync("android-web-fault");
        const string device = "emulator-fault";
        var profile = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var ct = CancellationToken.None;
        try
        {
            await pool.BindAsync(node, device, "qwen");
            var site = await SeedBrandAsync(cs, tenant, "android-fault-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            var prompt = await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "故障复验题？", 1);
            await ExecAsync(cs, """
                INSERT INTO collector_android_web_accounts (id,platform_code,label,status,status_changed_at,created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@profile),'qwen',@node,'active',UTC_TIMESTAMP(6),'test',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at,approved_at)
                VALUES(UUID_TO_BIN(@b),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@dev,'qwen','com.android.browser',
                  UUID_TO_BIN(@profile),1,'2026-01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'qwen','qualification',JSON_ARRAY(@dev),UTC_TIMESTAMP(6));
                """, ("@profile", profile.ToString()), ("@b", binding.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@node", node), ("@dev", device));
            var probe = new AndroidWebProbe(binding, device, "com.android.browser", "9", "qwen", "2026-01", DateTimeOffset.UtcNow, "ready");
            Assert.Equal("accepted", await web.ProbeAsync(node, probe, ct));

            // 问题 5：节点没识别出虚机就上报 contract_invalid（占位版本 unknown），离线设备不能被写成在线，已记录的版本保留。
            const string deviceRow = "SELECT online+0,COALESCE(detail_state,'-') FROM collector_app_devices WHERE node_id=@n AND device_id=@d;";
            const string bindingRow = "SELECT session_state,browser_version FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);";
            await pool.ExecAsync("UPDATE collector_app_devices SET online=0,detail_state='not_running',last_reported_at=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE node_id=@n AND device_id=@d;",
                ("@n", node), ("@d", device));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with
                { BrowserVersion = "unknown", ContractVersion = "unreviewed", State = "contract_invalid", ObservedAt = DateTimeOffset.UtcNow }, ct));
            Assert.Equal("0|not_running", await pool.RowAsync(deviceRow, ("@n", node), ("@d", device)));
            Assert.Equal("contract_invalid|9", await pool.RowAsync(bindingRow, ("@b", binding.ToString())));
            // 已识别虚机的探测照常把设备恢复在线。
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow }, ct));
            Assert.Equal("1|ready", await pool.RowAsync(deviceRow, ("@n", node), ("@d", device)));

            var source = new DomesticCollectorStore(db);
            async Task<AndroidWebLease> SentAsync()
            {
                // Advance the device and quota clocks between synthetic runs instead of sleeping.
                await pool.ExecAsync("""
                    UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6)-INTERVAL 2 MINUTE WHERE binding_id=UUID_TO_BIN(@b) AND ended_at IS NOT NULL;
                    UPDATE collector_android_web_accounts SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@account);
                    UPDATE collector_platform_dispatch_states SET last_dispatched_at=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                    """, ("@b", binding.ToString()), ("@account", profile.ToString()), ("@tenant", tenant.ToString()));
                await source.CreateRunAsync(new(tenant, site, [prompt], [new("qwen", "qwen.consumer_web")], Guid.NewGuid().ToString(), RequiredWebExecutor: "android_browser"), ct);
                var lease = await web.LeaseAsync(node, new AndroidWebLeaseRequest(binding, device), ct);
                Assert.NotNull(lease);
                var action = new AndroidWebAction(binding, device, lease.LeaseVersion);
                Assert.Equal("accepted", (await web.AdvanceAsync(node, lease.TaskId, action, "intent", ct)).Disposition);
                Assert.Equal("accepted", (await web.AdvanceAsync(node, lease.TaskId, action, "sent", ct)).Disposition);
                return lease;
            }
            Task ExpireShortLeaseAsync(Guid task) => pool.ExecAsync(
                "UPDATE collector_tasks SET lease_until=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@id);", ("@id", task.ToString()));
            const string checkRow = """
                SELECT c.status,DATE_FORMAT(c.captured_at,'%Y-%m-%dT%H:%i:%s'),
                  JSON_VALUE(c.result_metadata,'$.webEvidence.capturedAtSource'),
                  COALESCE(JSON_VALUE(c.result_metadata,'$.webEvidence.rejectedCompletedAt'),'-'),
                  (SELECT COUNT(*) FROM citations ci WHERE ci.check_id=c.id)
                FROM visibility_checks c WHERE c.id=UUID_TO_BIN(@ch);
                """;
            string[] links = ["https://news.example.com/a", "https://example.org/b"];
            var citations = links.Select((url, i) => new CollectorCitationInput(url, null, i + 1)).ToArray();

            // 问题 2、3、6：短租约过期、执行截止未到，页面声明 1 个来源但读到 2 个有效链接，5 分钟前取得的回答此时才回传。
            var late = await SentAsync();
            await ExpireShortLeaseAsync(late.TaskId);
            await pool.ExecAsync("UPDATE collector_android_web_attempts SET lease_started_at=UTC_TIMESTAMP(6)-INTERVAL 10 MINUTE WHERE task_id=UUID_TO_BIN(@id);",
                ("@id", late.TaskId.ToString()));
            var heartbeat = await Assert.ThrowsAsync<CollectorStoreException>(() =>
                web.AdvanceAsync(node, late.TaskId, new AndroidWebAction(binding, device, late.LeaseVersion, LeaseSeconds: 60), "heartbeat", ct));
            Assert.Equal(409, heartbeat.StatusCode);
            var capturedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            capturedAt = new DateTimeOffset(capturedAt.Ticks - capturedAt.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            var partial = new AndroidWebResult(binding, device, late.LeaseVersion, "late-" + late.TaskId, "延迟回传的完整回答", citations, "partial",
                CompletedAt: capturedAt, ReportedCitationCount: 1);
            var complete = await Assert.ThrowsAsync<CollectorStoreException>(() =>
                web.ResultAsync(node, late.TaskId, partial with { SourceStatus = "complete" }, ct));
            Assert.Equal(400, complete.StatusCode);
            var accepted = await web.ResultAsync(node, late.TaskId, partial, ct);
            Assert.Equal(CollectorResultDisposition.Accepted, accepted.Disposition);
            Assert.Equal(late.CheckId, accepted.CheckId);
            var expected = $"succeeded|{capturedAt:yyyy-MM-ddTHH:mm:ss}|node|-|2";
            Assert.Equal(expected, await pool.RowAsync(checkRow, ("@ch", late.CheckId.ToString())));
            Assert.Equal("1", await pool.RowAsync("SELECT JSON_VALUE(result_metadata,'$.webEvidence.reportedCitationCount') FROM visibility_checks WHERE id=UUID_TO_BIN(@ch);",
                ("@ch", late.CheckId.ToString())));
            // 同键重放（采集时间不同也不改写）仍只有一条回答。
            var replay = await web.ResultAsync(node, late.TaskId, partial with { CompletedAt = DateTimeOffset.UtcNow }, ct);
            Assert.Equal((CollectorResultDisposition.Duplicate, CollectorResultDisposition.Accepted), (replay.Disposition, replay.OriginalDisposition));
            Assert.Equal(expected, await pool.RowAsync(checkRow, ("@ch", late.CheckId.ToString())));
            Assert.Equal("succeeded", await pool.RowAsync("SELECT status FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", ("@id", late.TaskId.ToString())));

            // 问题 4：/sent 之后控制面短时失败，旧节点上报 node_request_failed。尝试保持可恢复，原设备恢复后回答入库。
            var flaky = await SentAsync();
            var flakyAction = new AndroidWebAction(binding, device, flaky.LeaseVersion);
            var ack = await web.AdvanceAsync(node, flaky.TaskId, flakyAction with { Code = "node_request_failed", Phase = "read", SendState = "sent" }, "fail", ct);
            Assert.False(ack.AttemptEnded);
            var restored = await web.LeaseAsync(node, new AndroidWebLeaseRequest(binding, device, RecoveryTaskId: flaky.TaskId, RecoveryLeaseVersion: flaky.LeaseVersion), ct);
            Assert.NotNull(restored);
            Assert.True(restored.RecoveryOnly);
            Assert.Equal("duplicate", (await web.AdvanceAsync(node, flaky.TaskId, flakyAction, "sent", ct)).Disposition);
            // 节点时钟偏到一小时后：照常接受，采集时间回退为接收时间并留下审计。
            var future = DateTimeOffset.UtcNow.AddHours(1);
            var recovered = await web.ResultAsync(node, flaky.TaskId, new AndroidWebResult(binding, device, flaky.LeaseVersion, "flaky-" + flaky.TaskId,
                "恢复后读到的回答", [], "empty", CompletedAt: future), ct);
            Assert.Equal(CollectorResultDisposition.Accepted, recovered.Disposition);
            var row = (await pool.RowAsync(checkRow, ("@ch", flaky.CheckId.ToString()))).Split('|');
            Assert.Equal(("succeeded", "received", "0"), (row[0], row[2], row[4]));
            Assert.InRange(DateTime.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddSeconds(5));
            Assert.StartsWith(future.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), row[3], StringComparison.Ordinal);

            // 问题 3：短租约过期后节点上报回传被拒，尝试结束、检查失败，绑定不再被占住。
            var rejected = await SentAsync();
            await ExpireShortLeaseAsync(rejected.TaskId);
            var rejectAck = await web.AdvanceAsync(node, rejected.TaskId, new AndroidWebAction(binding, device, rejected.LeaseVersion,
                Code: "result_rejected", Phase: "upload", SendState: "sent"), "fail", ct);
            Assert.True(rejectAck.AttemptEnded);
            Assert.Equal("terminal_failed|WEB_ANDROID_FAILED|upload|result_rejected", await pool.RowAsync("""
                SELECT q.status,q.last_error_code,a.failure_phase,a.failure_code FROM collector_tasks q
                JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version WHERE q.id=UUID_TO_BIN(@id);
                """, ("@id", rejected.TaskId.ToString())));
            Assert.Equal("failed", await pool.RowAsync("SELECT status FROM visibility_checks WHERE id=UUID_TO_BIN(@ch);", ("@ch", rejected.CheckId.ToString())));
            Assert.NotNull(await SentAsync());
        }
        finally
        {
            await ExecAsync(cs, """
                DELETE FROM collector_android_web_attempts WHERE node_id=@n;
                DELETE FROM collector_android_web_bindings WHERE node_id=@n;
                DELETE FROM collector_android_web_accounts WHERE label LIKE CONCAT(@n,'%') OR label LIKE CONCAT('emulator-fixture-c-%');
                DELETE FROM collector_app_events WHERE node_id=@n;
                DELETE FROM collector_app_bindings WHERE node_id=@n;
                DELETE FROM collector_app_devices WHERE node_id=@n;
                DELETE FROM collector_app_nodes WHERE node_id=@n;
                """, ("@n", node));
            if (await pool.CountAsync("SELECT COUNT(*) FROM collector_session_health_events WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString())) == 0)
                await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }
}
