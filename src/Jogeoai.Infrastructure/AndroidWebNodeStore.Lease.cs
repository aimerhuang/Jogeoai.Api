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
            // 共享口径下任务可以属于任何品牌：恢复只看尝试归属（绑定、账号、契约、持有终端），不再比对绑定的原租户。
            var recovery = await QuerySingleAsync(c, t, $"""
                SELECT BIN_TO_UUID(q.id) FROM collector_android_web_attempts a
                JOIN collector_tasks q ON q.id=a.task_id AND q.lease_version=a.lease_version
                WHERE a.binding_id=UUID_TO_BIN(@b) AND a.account_id=UUID_TO_BIN(@account) AND a.contract_version=@contract
                {(b.SharedMode ? "" : "AND q.tenant_id=UUID_TO_BIN(@tenant)")} AND q.status IN ('leased','collecting') AND q.lease_owner=@n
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
            return b.SharedMode
                ? await SharedLeaseAsync(c, t, b, args, token)
                : await LegacyLeaseAsync(c, t, node, b, args, token);
        }, ct);

    // 上线前的口径（缺 070 或 AndroidWeb:SharedBindings:Enabled=false）：派单资格与迁移 070 之前相同（必须有路由行、只接原品牌）。
    // 已执行 070 时账号改读全局账号表（规则相同），租户闸门用同一份 CollectorSessionDispatch 规则按绑定的原租户判断：
    // 终端声明过、账号已换成只在全局账号表里的存量绑定，关开关后仍能接原品牌的任务，不会因为桌面账号池里没有这个账号而 403。
    private async Task<AndroidWebLease?> LegacyLeaseAsync(MySqlConnection c, MySqlTransaction t, string node, Binding b, object[] args,
        CancellationToken token)
    {
        var gate = await QuerySingleAsync(c, t, """
            SELECT r.mode FROM collector_android_web_routes r JOIN collector_android_web_circuits s ON s.platform_code=r.platform_code
            JOIN collector_android_web_bindings b ON b.id=UUID_TO_BIN(@b)
            WHERE r.tenant_id=b.tenant_id AND r.site_id=b.site_id AND r.platform_code=b.platform_code AND s.paused_at IS NULL
            AND (r.mode='pilot' AND b.qualified_at IS NOT NULL OR r.mode='qualification' AND JSON_LENGTH(r.candidate_devices)=1)
            AND (r.candidate_devices IS NULL OR JSON_CONTAINS(r.candidate_devices,JSON_QUOTE(@d))) FOR UPDATE;
            """, token, args);
        if (gate is null) return null;
        if (b.Migrated)
        {
            if (!await AndroidWebAccounts.AvailableForLeaseAsync(c, t, b.Node, b.Id, b.Account, b.Platform, token)) return null;
            if (await CollectorSessionDispatch.TenantPlatformGateAsync(c, t, b.Tenant, "cn", b.Platform, true, token) is not null) return null;
        }
        else
        {
            var account = await CollectorSessionDispatch.EvaluateAsync(c, t, b.Tenant, node, "cn", b.Account, [b.Platform], true, token, applyFairness: false);
            if (account.Blocker is not null) return null;
            var occupied = await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_tasks q WHERE q.lease_session_profile_id=UUID_TO_BIN(@account)
                 AND q.status IN ('leased','collecting') AND (q.lease_until>UTC_TIMESTAMP(6)
                  OR EXISTS (SELECT 1 FROM collector_android_web_attempts a WHERE a.task_id=q.id AND a.lease_version=q.lease_version
                    AND a.ended_at IS NULL AND a.intent_at IS NOT NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6))) LIMIT 1;
                """, token, args);
            if (occupied is not null) return null;
        }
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
        if (gate[0] == "pilot" && await OlderDeviceAvailable(c, t, b, b.Tenant, b.Site, task[1], task[0], token)) return null;
        object[] claim = [.. args, ("@id", task[0]), ("@audit", Guid.NewGuid().ToString()), ("@migrated", b.Migrated)];
        // 070 之后账号不在桌面账号池的外键范围内，任务行不写租约账号（与共享口径相同）。
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks SET status='leased',lease_owner=@n,lease_version=lease_version+1,attempt_count=attempt_count+1,
             lease_session_profile_id=IF(@migrated,NULL,UUID_TO_BIN(@account)),started_at=COALESCE(started_at,UTC_TIMESTAMP(6)),
             lease_until=LEAST(UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND,UTC_TIMESTAMP(6)+INTERVAL @minutes MINUTE),
             updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
            """, token, claim);
        await InsertAttempt(c, t, claim, token);
        await ExecuteAsync(c, t, """
            INSERT INTO collector_attempts(id,tenant_id,collector_task_id,lease_version,node_id,region,event_kind,session_profile_id,created_at)
            SELECT UUID_TO_BIN(@audit),tenant_id,id,lease_version,@n,region,'leased',UUID_TO_BIN(@account),UTC_TIMESTAMP(6) FROM collector_tasks WHERE id=UUID_TO_BIN(@id);
            """, token, claim);
        if (b.Migrated) await AndroidWebAccounts.MarkLeasedAsync(c, t, b.Account, token);
        else await ExecuteAsync(c, t, "UPDATE collector_session_profiles SET last_leased_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@account);", token, claim);
        await ExecuteAsync(c, t, "UPDATE collector_platform_dispatch_states SET last_dispatched_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE tenant_id=UUID_TO_BIN(@tenant) AND region='cn' AND platform_code=@p;", token, claim);
        return await ReadLease(c, t, b, task[0], false, token);
    }

    // 共享口径下候选任务的公共条件：平台、执行方式、排队截止、设备在任务候选集内、该设备对该任务 not_sent 少于 3 次。
    private const string SharedTaskSql = """
        FROM collector_tasks q
        JOIN visibility_runs r ON r.id=q.run_id
        JOIN collector_platform_entries e ON e.id=q.platform_entry_id AND e.enabled=1
        LEFT JOIN collector_android_web_routes rt ON rt.tenant_id=r.tenant_id AND rt.site_id=r.site_id AND rt.platform_code=q.platform_code
        WHERE q.region='cn' AND q.platform_code=@p AND q.channel='consumer_web'
          AND q.required_web_executor='android_browser' AND q.status IN ('pending','retryable_failed')
          AND q.web_queue_deadline_at>UTC_TIMESTAMP(6) AND q.next_attempt_at<=UTC_TIMESTAMP(6)
          AND (q.web_candidate_devices IS NULL OR JSON_CONTAINS(q.web_candidate_devices,JSON_QUOTE(@d)))
          AND (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.task_id=q.id AND a.node_id=@n AND a.device_id=@d AND a.send_state='not_sent')<3
        """;

    // 正式任务（没有定向）对本绑定的条件（design 第 6.1 节第 5 步）：
    // 存量绑定（shared = FALSE）只接原品牌；任务所属品牌 × 平台的路由不是 off（没有路由行视为开启），路由的存量候选设备集继续限制；
    // 绑定已验证，或存量绑定处在单机验收路由（与上线前相同，未验收也可领取）。
    private const string SharedUntargetedSql = """
        q.web_target_binding_id IS NULL
          AND (@shared OR (r.tenant_id=UUID_TO_BIN(@tenant) AND r.site_id=UUID_TO_BIN(@site)))
          AND COALESCE(rt.mode,'on')<>'off'
          AND (rt.candidate_devices IS NULL OR JSON_CONTAINS(rt.candidate_devices,JSON_QUOTE(@d)))
          AND (@qualified OR (NOT @shared AND rt.mode='qualification' AND JSON_LENGTH(rt.candidate_devices)=1))
        """;

    // 一次领取最多预判的候选租户数；超出的租户留到下一次领取。
    private const int SharedTenantProbeLimit = 20;

    // 共享口径（迁移 070，design 第 6.1、6.2 节）：账号按全局账号表判断，任务按其所属品牌的路由和所属租户的平台闸门判断。
    private async Task<AndroidWebLease?> SharedLeaseAsync(MySqlConnection c, MySqlTransaction t, Binding b, object[] args, CancellationToken token)
    {
        // 平台熔断是全局的；与上线前一样锁熔断行。
        var circuit = await QuerySingleAsync(c, t,
            "SELECT paused_at IS NULL FROM collector_android_web_circuits WHERE platform_code=@p FOR UPDATE;", token, args);
        if (circuit is null || !Flag(circuit[0])) return null;
        if (!await AndroidWebAccounts.AvailableForLeaseAsync(c, t, b.Node, b.Id, b.Account, b.Platform, token)) return null;
        object[] filter = [.. args, ("@shared", b.Shared), ("@qualified", b.Qualified)];
        // 租户平台闸门按候选任务的租户判断，规则沿用 CollectorSessionDispatch：先不加锁预判各候选租户，
        // 只在放行的租户里锁任务，锁到任务后再按领取口径（建行、加锁）复核该租户。一个租户的闸门不挡其他租户的任务。
        var open = new List<string>();
        foreach (var row in await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(q.tenant_id) {SharedTaskSql} AND {SharedUntargetedSql}
            GROUP BY q.tenant_id ORDER BY MIN(q.created_at) LIMIT {SharedTenantProbeLimit};
            """, token, filter))
            if (await CollectorSessionDispatch.TenantPlatformGateAsync(c, t, Guid.Parse(row[0]), "cn", b.Platform, false, token) is null)
                open.Add(row[0]);
        var tenants = open.Count == 0 ? "FALSE"
            : $"q.tenant_id IN ({string.Join(",", open.Select((_, i) => $"UUID_TO_BIN(@open{i})"))})";
        // 验证题（定向到本绑定）不受路由、验证状态和租户闸门限制。
        var task = await QuerySingleAsync(c, t, $"""
            SELECT BIN_TO_UUID(q.id),q.web_candidate_devices,q.web_target_binding_id IS NOT NULL,BIN_TO_UUID(q.tenant_id),BIN_TO_UUID(r.site_id)
            {SharedTaskSql}
              AND (q.web_target_binding_id=UUID_TO_BIN(@b) OR ({SharedUntargetedSql} AND {tenants}))
            ORDER BY q.created_at,q.id LIMIT 1 FOR UPDATE OF q SKIP LOCKED;
            """, token, [.. filter, .. open.Select((id, i) => (object)($"@open{i}", id))]);
        if (task is null) return null;
        var targeted = Flag(task[2]);
        var tenant = Guid.Parse(task[3]);
        if (!targeted)
        {
            if (await CollectorSessionDispatch.TenantPlatformGateAsync(c, t, tenant, "cn", b.Platform, true, token) is not null) return null;
            // 有更久未用的可用设备时让出：对所有正式任务生效；验证题不让出。
            if (await OlderDeviceAvailable(c, t, b, tenant, Guid.Parse(task[4]), task[1], task[0], token)) return null;
        }
        object[] claim = [.. args, ("@id", task[0]), ("@audit", Guid.NewGuid().ToString()), ("@task_tenant", task[3])];
        // 不写 lease_session_profile_id：账号不属于租户，任务行上的外键只对桌面账号池成立；账号在途改从尝试记录判断。
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks SET status='leased',lease_owner=@n,lease_version=lease_version+1,attempt_count=attempt_count+1,
             lease_session_profile_id=NULL,started_at=COALESCE(started_at,UTC_TIMESTAMP(6)),
             lease_until=LEAST(UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND,UTC_TIMESTAMP(6)+INTERVAL @minutes MINUTE),
             updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
            """, token, claim);
        await InsertAttempt(c, t, claim, token);
        // 领取记录照常写账号标识（该列没有外键），租户取任务的租户：租户平台闸门的日上限按它计数。
        await ExecuteAsync(c, t, """
            INSERT INTO collector_attempts(id,tenant_id,collector_task_id,lease_version,node_id,region,event_kind,session_profile_id,created_at)
            SELECT UUID_TO_BIN(@audit),tenant_id,id,lease_version,@n,region,'leased',UUID_TO_BIN(@account),UTC_TIMESTAMP(6) FROM collector_tasks WHERE id=UUID_TO_BIN(@id);
            """, token, claim);
        await AndroidWebAccounts.MarkLeasedAsync(c, t, b.Account, token);
        if (!targeted)
            await ExecuteAsync(c, t, "UPDATE collector_platform_dispatch_states SET last_dispatched_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE tenant_id=UUID_TO_BIN(@task_tenant) AND region='cn' AND platform_code=@p;", token, claim);
        return await ReadLease(c, t, b, task[0], false, token);
    }

    private static Task<int> InsertAttempt(MySqlConnection c, MySqlTransaction t, object[] claim, CancellationToken ct)
        => ExecuteAsync(c, t, """
            INSERT INTO collector_android_web_attempts(task_id,lease_version,binding_id,node_id,device_id,account_id,
              contract_version,lease_started_at,execution_deadline_at)
            SELECT id,lease_version,UUID_TO_BIN(@b),@n,@d,UUID_TO_BIN(@account),@contract,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)+INTERVAL @minutes MINUTE
            FROM collector_tasks WHERE id=UUID_TO_BIN(@id);
            """, ct, claim);

    // 正式任务的让出判断：候选品牌（任务所属）可用、此刻可开始的设备里，若有比本设备更久未用的，本设备让出。
    // 共享口径下槽位全局装载，可为该品牌派单的绑定包括共享绑定和该品牌的存量绑定。
    private async Task<bool> OlderDeviceAvailable(MySqlConnection c, MySqlTransaction t, Binding b, Guid tenant, Guid site,
        string candidatesJson, string taskId, CancellationToken ct)
    {
        var capacity = await AndroidWebRouting.Load(c, t, tenant, ct, b.Fresh, options.Value, includeQueuedForecast: false, sharedMode: b.SharedMode);
        var sites = capacity.Eligible(site, b.Platform, capacity.Route(site, b.Platform), AndroidWebRouting.Devices(candidatesJson))
            .Where(s => capacity.NextStart(s) <= capacity.Now).Select(s => (s.Node, s.Device)).ToHashSet();
        if (sites.Count == 0) return false;
        var scope = b.SharedMode
            ? "platform_code=@platform AND (shared OR (tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)))"
            : "tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND platform_code=@platform";
        var lastActivity = await QueryRowsAsync(c, t, $"""
            SELECT b.node_id,b.device_id,DATE_FORMAT(GREATEST(
              COALESCE((SELECT MAX(COALESCE(a.ended_at,a.lease_started_at)) FROM collector_android_web_attempts a
                        WHERE a.node_id=b.node_id AND a.device_id=b.device_id),'1000-01-01'),
              COALESCE((SELECT MAX(COALESCE(a.sent_at,a.failed_at,a.leased_at)) FROM collector_app_device_attempts a
                        WHERE a.node_id=b.node_id AND a.device_id=b.device_id),'1000-01-01')),'%Y-%m-%dT%H:%i:%s.%f'),
              (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.node_id=b.node_id AND a.device_id=b.device_id
                        AND a.task_id=UUID_TO_BIN(@task) AND a.send_state='not_sent')
            FROM collector_android_web_bindings b WHERE {scope};
            """, ct, ("@task", taskId), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@platform", b.Platform));
        var current = lastActivity.Single(r => r[0] == b.Node && r[1] == b.Device)[2];
        return lastActivity.Any(r => sites.Contains((r[0], r[1])) && int.Parse(r[3]) < 3 && string.CompareOrdinal(r[2], current) < 0);
    }

    private static Task<int> Extend(MySqlConnection c, MySqlTransaction t, string task, int seconds, CancellationToken ct)
        => ExecuteAsync(c, t, """
            UPDATE collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
            SET q.status='collecting',q.lease_until=LEAST(UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND,a.execution_deadline_at),q.updated_at=UTC_TIMESTAMP(6)
            WHERE q.id=UUID_TO_BIN(@id) AND a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6);
            """, ct, ("@id", task), ("@seconds", seconds));

    // 租约里的租户和品牌取自任务和运行（design 第 6.2 节）；存量绑定只领原品牌任务，两者相同。
    private static async Task<AndroidWebLease> ReadLease(MySqlConnection c, MySqlTransaction t, Binding b, string id, bool recover, CancellationToken ct)
    {
        var r = (await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(q.check_id),BIN_TO_UUID(q.run_id),BIN_TO_UUID(ch.prompt_id),BIN_TO_UUID(ch.prompt_version_id),
              q.question_snapshot,e.entry_code,q.lease_version,DATE_FORMAT(q.lease_until,'%Y-%m-%dT%H:%i:%s.%fZ'),
              DATE_FORMAT(a.execution_deadline_at,'%Y-%m-%dT%H:%i:%s.%fZ'),DATE_FORMAT(q.web_queue_deadline_at,'%Y-%m-%dT%H:%i:%s.%fZ'),
              BIN_TO_UUID(q.tenant_id),BIN_TO_UUID(run.site_id)
            FROM collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
             JOIN visibility_checks ch ON ch.id=q.check_id JOIN collector_platform_entries e ON e.id=q.platform_entry_id
             JOIN visibility_runs run ON run.id=q.run_id
            WHERE q.id=UUID_TO_BIN(@id);
            """, ct, ("@id", id)))!;
        return new(Uuid(id), Uuid(r[0]), Uuid(r[1]), Uuid(r[10]), Uuid(r[11]), Uuid(r[2]), r[3] == "" ? null : Uuid(r[3]), r[4],
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(r[4]))), b.Platform, r[5], b.Id, b.Device, b.Package, b.Contract,
            int.Parse(r[6]), Time(r[7]), Time(r[8]), Time(r[9]), recover);
    }
}
