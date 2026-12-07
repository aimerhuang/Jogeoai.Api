using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>已迁移至 067 的隔离库测试，包含实际 MySQL 事务与原生设备互斥。</summary>
public sealed class AndroidWebNodeSqlFactAttribute : FactAttribute
{
    internal const string Variable = "JOGEOAI_ANDROID_WEB_NODE_TEST_CONNECTION";
    public AndroidWebNodeSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))) Skip = "需要显式提供已迁移至 067 的临时测试库。";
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
                INSERT INTO collector_session_profiles (id,tenant_id,platform_code,region,label,status,created_at,updated_at)
                VALUES(UUID_TO_BIN(@profile),UUID_TO_BIN(@tenant),'qwen','cn',@node,'active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at)
                VALUES(UUID_TO_BIN(@b),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@dev,'qwen','com.android.browser',
                  UUID_TO_BIN(@profile),1,'2026-01',UTC_TIMESTAMP(6));
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'qwen','qualification',JSON_ARRAY(@dev),UTC_TIMESTAMP(6));
                """, ("@profile", profile.ToString()), ("@b", binding.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@node", node), ("@dev", device));
            var probe = new AndroidWebProbe(binding, device, "com.android.browser", "9", "qwen", "2026-01", DateTimeOffset.UtcNow, "ready");
            Assert.Equal("accepted", await web.ProbeAsync(node, probe, ct));
            Assert.Equal("stale", await web.ProbeAsync(node, probe with { ObservedAt = probe.ObservedAt.AddSeconds(-1) }, ct));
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
            var recovery = request with { RecoveryTaskId = task.TaskId, RecoveryLeaseVersion = task.LeaseVersion };
            Assert.Null(await web.LeaseAsync(node, recovery with { RecoveryTaskId = Guid.NewGuid() }, ct));
            Assert.Null(await web.LeaseAsync(node, recovery with { RecoveryLeaseVersion = task.LeaseVersion + 1 }, ct));
            var restored = await web.LeaseAsync(node, recovery, ct);
            Assert.NotNull(restored);
            Assert.True(restored.RecoveryOnly);
            Assert.Equal(task.LeaseVersion, restored.LeaseVersion);
            await web.AdvanceAsync(node, task.TaskId, action, "sent", ct);
            var result = new AndroidWebResult(binding, device, task.LeaseVersion, "fixture-" + task.TaskId, "42", [], "empty");
            var first = await web.ResultAsync(node, task.TaskId, result, ct);
            Assert.Equal(CollectorResultDisposition.Accepted, first.Disposition);
            var replay = await web.ResultAsync(node, task.TaskId, result, ct);
            Assert.Equal(CollectorResultDisposition.Duplicate, replay.Disposition);
            Assert.Equal(CollectorResultDisposition.Accepted, replay.OriginalDisposition);
            Assert.Equal(first.ResultHash, replay.ResultHash);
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
            await pool.ExecAsync("""
                UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6)-INTERVAL 2 MINUTE WHERE binding_id=UUID_TO_BIN(@b);
                UPDATE collector_session_profiles SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@account);
                UPDATE collector_platform_dispatch_states SET last_dispatched_at=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                """, ("@b", binding.ToString()), ("@account", profile.ToString()), ("@tenant", tenant.ToString()));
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
                  browser_package,account_id,enabled,session_state,contract_version,contract_reviewed_at,observed_at,qualified_at)
                SELECT UUID_TO_BIN(@idle),tenant_id,site_id,node_id,@dev,platform_code,browser_package,account_id,
                  enabled,session_state,contract_version,contract_reviewed_at,observed_at,qualified_at
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
                UPDATE collector_android_web_routes SET mode='pilot',candidate_devices=NULL WHERE tenant_id=UUID_TO_BIN(@tenant);
                UPDATE collector_session_profiles SET last_leased_at=NULL WHERE id=UUID_TO_BIN(@account);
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
            Assert.Equal("active", await pool.RowAsync("SELECT status FROM collector_session_profiles WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString())));
            await pool.ExecAsync("UPDATE collector_android_web_bindings SET enabled=1 WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "identity_mismatch" }, ct));
            Assert.Equal("operator_required", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow }, ct));
            await pool.ExecAsync("UPDATE collector_android_web_bindings SET session_state='unverified' WHERE id=UUID_TO_BIN(@b);", ("@b", binding.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "rate_limited" }, ct));
            Assert.Equal("cooling", await pool.RowAsync("SELECT status FROM collector_session_profiles WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString())));
            await pool.ExecAsync("UPDATE collector_session_profiles SET cooldown_until=UTC_TIMESTAMP(6)-INTERVAL 1 SECOND WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString()));
            Assert.Equal("accepted", await web.ProbeAsync(node, probe with { ObservedAt = DateTimeOffset.UtcNow, State = "rate_limited" }, ct));
            var seconds = await pool.CountAsync("SELECT TIMESTAMPDIFF(SECOND,UTC_TIMESTAMP(6),cooldown_until) FROM collector_session_profiles WHERE id=UUID_TO_BIN(@p);", ("@p", profile.ToString()));
            Assert.InRange(seconds, 3590, 3600);

            // Two tenant/brand bindings on one physical device are distinct. A repeated probe from one binding counts once.
            var otherSite = await SeedBrandAsync(cs, tenant, "android-circuit-" + Guid.NewGuid().ToString("N"), null, "zh-CN", "2026-01-01");
            var otherBinding = Guid.NewGuid();
            await pool.ExecAsync("""
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,
                  browser_package,account_id,enabled,contract_version,contract_reviewed_at)
                SELECT UUID_TO_BIN(@other),tenant_id,UUID_TO_BIN(@site),node_id,device_id,platform_code,
                    browser_package,account_id,enabled,contract_version,contract_reviewed_at
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@first);
                """, ("@other", otherBinding.ToString()), ("@site", otherSite.ToString()), ("@first", binding.ToString()));
            const string circuitPaused = "SELECT COUNT(*) FROM collector_android_web_circuits WHERE platform_code='qwen' AND paused_at IS NOT NULL;";
            Assert.Equal(0, await pool.CountAsync(circuitPaused));
            var loginProbe = probe with { State = "login_required" };
            await web.ProbeAsync(node, loginProbe with { ObservedAt = DateTimeOffset.UtcNow }, ct);
            await web.ProbeAsync(node, loginProbe with { ObservedAt = DateTimeOffset.UtcNow }, ct);
            Assert.Equal(0, await pool.CountAsync(circuitPaused));
            try
            {
                await web.ProbeAsync(node, loginProbe with { BindingId = otherBinding, ObservedAt = DateTimeOffset.UtcNow }, ct);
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
}
