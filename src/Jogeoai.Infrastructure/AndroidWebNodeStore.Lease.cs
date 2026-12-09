using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebNodeStore
{
    /// <inheritdoc/>
    public Task<AndroidWebLease?> LeaseAsync(string node, AndroidWebLeaseRequest request, CancellationToken ct)
        => Transaction<AndroidWebLease?>(async (c, t, token) =>
        {
            if (request.LeaseSeconds is < 5 or > 900) throw Invalid("租约时长限 5–900 秒。");
            if (request.RecoveryTaskId.HasValue != request.RecoveryLeaseVersion.HasValue ||
                request.RecoveryTaskId == Guid.Empty || request.RecoveryLeaseVersion is <= 0)
                throw Invalid("恢复领取须提供原任务和有效的原租约版本。");
            var b = await GetBinding(c, t, node, request.BindingId, request.DeviceId, token);
            object[] args = [("@b",b.Id.ToString()),("@n",node),("@d",b.Device),("@p",b.Platform),
                ("@tenant",b.Tenant.ToString()),("@site",b.Site.ToString()),("@account",b.Account.ToString()),
                ("@seconds",request.LeaseSeconds),("@minutes",options.Value.ExecutionMinutes),("@contract",b.Contract)];
            // Only this binding, account and contract may recover an existing send. Never offer another send.
            var recovery = await QuerySingleAsync(c, t, """
                SELECT BIN_TO_UUID(q.id) FROM collector_android_web_attempts a
                JOIN collector_tasks q ON q.id=a.task_id AND q.lease_version=a.lease_version
                WHERE a.binding_id=UUID_TO_BIN(@b) AND a.account_id=UUID_TO_BIN(@account) AND a.contract_version=@contract
                AND q.tenant_id=UUID_TO_BIN(@tenant) AND q.status IN ('leased','collecting') AND q.lease_owner=@n
                AND (@recovery IS NULL OR (q.id=UUID_TO_BIN(@recovery) AND a.lease_version=@version))
                AND a.intent_at IS NOT NULL AND a.ended_at IS NULL AND q.lease_until<=UTC_TIMESTAMP(6) AND a.execution_deadline_at>UTC_TIMESTAMP(6)
                ORDER BY a.lease_started_at LIMIT 1 FOR UPDATE;
                """, token, [..args, ("@recovery", (object?)request.RecoveryTaskId?.ToString() ?? DBNull.Value),
                    ("@version", (object?)request.RecoveryLeaseVersion ?? DBNull.Value)]);
            if (recovery is not null && b.SessionState != "identity_mismatch")
            {
                await Extend(c, t, recovery[0], request.LeaseSeconds, token);
                return await ReadLease(c, t, b, recovery[0], true, token);
            }
            if (request.RecoveryTaskId.HasValue || !b.Enabled || !b.Ready || await BrowserBusySeconds(c, t, node, b.Device, token) > 0) return null;
            // The native lease path locks the same collector_app_devices row before checking browser occupancy.
            var native = await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_app_device_attempts a
                JOIN collector_tasks q ON q.id=a.task_id
                WHERE a.node_id=@n AND a.device_id=@d AND (
                  (q.status IN ('leased','collecting') AND q.lease_version=a.lease_version AND q.lease_until>UTC_TIMESTAMP(6))
                  OR (CASE WHEN a.sent_at IS NOT NULL THEN a.sent_at WHEN a.send_state='unknown' THEN a.failed_at
                           WHEN a.send_state IS NULL THEN a.lease_until END) + INTERVAL 100 SECOND > UTC_TIMESTAMP(6)) LIMIT 1;
                """, token, args);
            if (native is not null) return null;
            var gate = await QuerySingleAsync(c, t, """
                SELECT r.mode FROM collector_android_web_routes r JOIN collector_android_web_circuits s ON s.platform_code=r.platform_code
                JOIN collector_android_web_bindings b ON b.id=UUID_TO_BIN(@b)
                WHERE r.tenant_id=b.tenant_id AND r.site_id=b.site_id AND r.platform_code=b.platform_code AND s.paused_at IS NULL
                AND (r.mode='pilot' AND b.qualified_at IS NOT NULL OR r.mode='qualification' AND JSON_LENGTH(r.candidate_devices)=1)
                AND (r.candidate_devices IS NULL OR JSON_CONTAINS(r.candidate_devices,JSON_QUOTE(@d))) FOR UPDATE;
                """, token, args);
            if (gate is null) return null;
            var account = await CollectorSessionDispatch.EvaluateAsync(c, t, b.Tenant, node, "cn", b.Account, [b.Platform], true, token, applyFairness: false);
            if (account.Blocker is not null) return null;
            var occupied = await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_tasks q WHERE q.lease_session_profile_id=UUID_TO_BIN(@account)
                 AND q.status IN ('leased','collecting') AND (q.lease_until>UTC_TIMESTAMP(6)
                  OR EXISTS (SELECT 1 FROM collector_android_web_attempts a WHERE a.task_id=q.id AND a.lease_version=q.lease_version
                    AND a.ended_at IS NULL AND a.intent_at IS NOT NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6))) LIMIT 1;
                """, token, args);
            if (occupied is not null) return null;
            var task = await QuerySingleAsync(c, t, """
                SELECT BIN_TO_UUID(q.id),q.web_candidate_devices FROM collector_tasks q
                JOIN visibility_runs r ON r.id=q.run_id AND r.site_id=UUID_TO_BIN(@site)
                JOIN collector_platform_entries e ON e.id=q.platform_entry_id AND e.enabled=1
                WHERE q.tenant_id=UUID_TO_BIN(@tenant) AND q.region='cn' AND q.platform_code=@p AND q.channel='consumer_web'
                  AND q.required_web_executor='android_browser' AND q.status IN ('pending','retryable_failed')
                  AND q.web_queue_deadline_at>UTC_TIMESTAMP(6) AND q.next_attempt_at<=UTC_TIMESTAMP(6)
                  AND (q.web_candidate_devices IS NULL OR JSON_CONTAINS(q.web_candidate_devices,JSON_QUOTE(@d)))
                  AND (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.task_id=q.id AND a.node_id=@n AND a.device_id=@d AND a.send_state='not_sent')<3
                ORDER BY q.created_at,q.id LIMIT 1 FOR UPDATE SKIP LOCKED;
                """, token, args);
            if (task is null) return null;
            if (gate[0] == "pilot" && await OlderDeviceAvailable(c, t, b, task, b.Fresh, token)) return null;
            object[] claim = [.. args, ("@id", task[0]), ("@audit", Guid.NewGuid().ToString())];
            await ExecuteAsync(c, t, """
                UPDATE collector_tasks SET status='leased',lease_owner=@n,lease_version=lease_version+1,attempt_count=attempt_count+1,
                 lease_session_profile_id=UUID_TO_BIN(@account),started_at=COALESCE(started_at,UTC_TIMESTAMP(6)),
                 lease_until=LEAST(UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND,UTC_TIMESTAMP(6)+INTERVAL @minutes MINUTE),
                 updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
                """, token, claim);
            await ExecuteAsync(c, t, """
                INSERT INTO collector_android_web_attempts(task_id,lease_version,binding_id,node_id,device_id,account_id,
                  contract_version,lease_started_at,execution_deadline_at)
                SELECT id,lease_version,UUID_TO_BIN(@b),@n,@d,UUID_TO_BIN(@account),@contract,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)+INTERVAL @minutes MINUTE
                FROM collector_tasks WHERE id=UUID_TO_BIN(@id);
                """, token, claim);
            await ExecuteAsync(c, t, """
                INSERT INTO collector_attempts(id,tenant_id,collector_task_id,lease_version,node_id,region,event_kind,session_profile_id,created_at)
                SELECT UUID_TO_BIN(@audit),tenant_id,id,lease_version,@n,region,'leased',lease_session_profile_id,UTC_TIMESTAMP(6) FROM collector_tasks WHERE id=UUID_TO_BIN(@id);
                """, token, claim);
            await ExecuteAsync(c, t, "UPDATE collector_session_profiles SET last_leased_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@account);", token, claim);
            await ExecuteAsync(c, t, "UPDATE collector_platform_dispatch_states SET last_dispatched_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE tenant_id=UUID_TO_BIN(@tenant) AND region='cn' AND platform_code=@p;", token, claim);
            return await ReadLease(c, t, b, task[0], false, token);
        }, ct);

    private static async Task<bool> OlderDeviceAvailable(MySqlConnection c, MySqlTransaction t, Binding b, string[] task,
        AndroidWebFreshness fresh, CancellationToken ct)
    {
        var capacity = await AndroidWebRouting.Load(c, t, b.Tenant, ct, fresh, includeQueuedForecast: false);
        var sites = capacity.Eligible(b.Site, b.Platform, capacity.Routes[(b.Site, b.Platform)], AndroidWebRouting.Devices(task[1]))
            .Where(s => capacity.NextStart(s) <= capacity.Now).Select(s => (s.Node, s.Device)).ToHashSet();
        if (sites.Count == 0) return false;
        var lastActivity = await QueryRowsAsync(c, t, """
            SELECT b.node_id,b.device_id,DATE_FORMAT(GREATEST(
              COALESCE((SELECT MAX(COALESCE(a.ended_at,a.lease_started_at)) FROM collector_android_web_attempts a
                        WHERE a.node_id=b.node_id AND a.device_id=b.device_id),'1000-01-01'),
              COALESCE((SELECT MAX(COALESCE(a.sent_at,a.failed_at,a.leased_at)) FROM collector_app_device_attempts a
                        WHERE a.node_id=b.node_id AND a.device_id=b.device_id),'1000-01-01')),'%Y-%m-%dT%H:%i:%s.%f'),
              (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.node_id=b.node_id AND a.device_id=b.device_id
                        AND a.task_id=UUID_TO_BIN(@task) AND a.send_state='not_sent')
            FROM collector_android_web_bindings b WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND platform_code=@platform;
            """, ct, ("@task", task[0]), ("@tenant", b.Tenant.ToString()), ("@site", b.Site.ToString()), ("@platform", b.Platform));
        var current = lastActivity.Single(r => r[0] == b.Node && r[1] == b.Device)[2];
        return lastActivity.Any(r => sites.Contains((r[0], r[1])) && int.Parse(r[3]) < 3 && string.CompareOrdinal(r[2], current) < 0);
    }

    private static Task<int> Extend(MySqlConnection c, MySqlTransaction t, string task, int seconds, CancellationToken ct)
        => ExecuteAsync(c, t, """
            UPDATE collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
            SET q.status='collecting',q.lease_until=LEAST(UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND,a.execution_deadline_at),q.updated_at=UTC_TIMESTAMP(6)
            WHERE q.id=UUID_TO_BIN(@id) AND a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6);
            """, ct, ("@id", task), ("@seconds", seconds));

    private static async Task<AndroidWebLease> ReadLease(MySqlConnection c, MySqlTransaction t, Binding b, string id, bool recover, CancellationToken ct)
    {
        var r = (await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(q.check_id),BIN_TO_UUID(q.run_id),BIN_TO_UUID(ch.prompt_id),BIN_TO_UUID(ch.prompt_version_id),
              q.question_snapshot,e.entry_code,q.lease_version,DATE_FORMAT(q.lease_until,'%Y-%m-%dT%H:%i:%s.%fZ'),
              DATE_FORMAT(a.execution_deadline_at,'%Y-%m-%dT%H:%i:%s.%fZ'),DATE_FORMAT(q.web_queue_deadline_at,'%Y-%m-%dT%H:%i:%s.%fZ')
            FROM collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
             JOIN visibility_checks ch ON ch.id=q.check_id JOIN collector_platform_entries e ON e.id=q.platform_entry_id
            WHERE q.id=UUID_TO_BIN(@id);
            """, ct, ("@id", id)))!;
        return new(Uuid(id), Uuid(r[0]), Uuid(r[1]), b.Tenant, b.Site, Uuid(r[2]), r[3] == "" ? null : Uuid(r[3]), r[4],
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(r[4]))), b.Platform, r[5], b.Id, b.Device, b.Package, b.Contract,
            int.Parse(r[6]), Time(r[7]), Time(r[8]), Time(r[9]), recover);
    }
}
