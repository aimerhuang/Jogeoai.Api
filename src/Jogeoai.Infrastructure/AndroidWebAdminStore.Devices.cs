using Jogeoai.Domain;
using static Jogeoai.Infrastructure.AndroidWebRouting;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebAdminStore
{
    /// <summary>
    /// 返回品牌设备与网站绑定、占机任务、账号代号以及最近十四天的实绩。
    /// 共享口径（迁移 070 且开关开启）：只读，返回本品牌可用的绑定（共享绑定和本品牌的存量绑定，不含已撤回声明的）；
    /// 实绩只计本品牌的任务。已执行 070 时账号代号和状态读全局账号表。
    /// </summary>
    public Task<IReadOnlyList<AndroidWebBindingView>> Bindings(Guid tenant, Guid site, CancellationToken ct)
        => WithSite<IReadOnlyList<AndroidWebBindingView>>(tenant, site, false, ct, async (c, tx) =>
        {
            var migrated = await AndroidWebSharedSchema.IsMigratedAsync(c, tx, ct);
            var shared = migrated && (options.SharedBindings?.Enabled ?? true);
            var account = migrated ? "collector_android_web_accounts p ON p.id=b.account_id" : "collector_session_profiles p ON p.id=b.account_id";
            var scope = shared ? "(b.shared OR (b.tenant_id=UUID_TO_BIN(@tenant) AND b.site_id=UUID_TO_BIN(@site))) AND b.undeclared_at IS NULL"
                : "b.tenant_id=UUID_TO_BIN(@tenant) AND b.site_id=UUID_TO_BIN(@site)";
            // 'unverified' uses the device freshness for the device row and the probe freshness for the binding probe.
            // The 15-minute device_offline rule in the same CASE is a separate constant and does not follow the intervals.
            var fresh = await Freshness(c, tx, ct);
            // 计数只取本品牌任务的尝试：存量绑定只接本品牌任务，结果与迁移前相同；共享绑定不混入其他品牌。
            var rows = await QueryRowsAsync(c, tx, $"""
                WITH counts AS (
                  SELECT a.binding_id,SUM(a.sent_at IS NOT NULL) AS sent,SUM(a.result_disposition IN ('accepted','review_required')) AS accepted,
                     SUM(a.failure_code IN ('login_required','challenge_required')) AS interventions
                  FROM collector_android_web_attempts a JOIN collector_tasks ct ON ct.id=a.task_id JOIN visibility_runs cr ON cr.id=ct.run_id
                  WHERE cr.tenant_id=UUID_TO_BIN(@tenant) AND cr.site_id=UUID_TO_BIN(@site) AND a.lease_started_at>=UTC_TIMESTAMP(6)-INTERVAL 14 DAY
                  GROUP BY a.binding_id
                ), occupied AS (
                  SELECT a.node_id,a.device_id,a.task_id,t.platform_code,r.tenant_id,r.site_id FROM collector_android_web_attempts a
                  JOIN collector_tasks t ON t.id=a.task_id AND t.lease_version=a.lease_version
                  JOIN visibility_runs r ON r.id=t.run_id
                  WHERE a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6)
                  UNION ALL
                  SELECT ab.node_id,ab.device_id,t.id,t.platform_code,r.tenant_id,r.site_id FROM collector_tasks t JOIN collector_app_bindings ab ON ab.id=t.lease_app_binding_id
                  JOIN visibility_runs r ON r.id=t.run_id
                  WHERE t.status IN ('leased','collecting') AND t.lease_until>UTC_TIMESTAMP(6)
                )
                SELECT BIN_TO_UUID(b.id),b.node_id,b.device_id,b.platform_code,b.browser_package,b.browser_version,b.enabled,
                  (d.online AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL 15 MINUTE),
                  CASE WHEN NOT b.enabled OR node.status<>'active' OR cb.paused_at IS NOT NULL THEN 'paused'
                    WHEN NOT d.online OR d.last_reported_at<UTC_TIMESTAMP(6)-INTERVAL 15 MINUTE THEN 'device_offline'
                    WHEN b.contract_reviewed_at IS NULL THEN 'contract_invalid'
                    WHEN b.session_state<>'ready' THEN b.session_state
                    WHEN p.status='cooling' AND p.cooldown_until>UTC_TIMESTAMP(6) THEN 'rate_limited'
                    WHEN p.status<>'active' AND p.status<>'cooling' THEN p.status
                    WHEN d.last_reported_at IS NULL OR d.last_reported_at<UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND
                      OR (d.detail_state IS NOT NULL AND d.detail_state<>'ready')
                      OR b.observed_at IS NULL OR b.observed_at<UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND OR b.qualified_at IS NULL THEN 'unverified'
                    ELSE 'ready' END,p.label,b.contract_version,b.contract_reviewed_at,b.observed_at,b.last_success_at,b.qualified_at,
                  NULLIF(GREATEST(COALESCE(p.cooldown_until,'1000-01-01'),COALESCE(b.cooldown_until,'1000-01-01')),'1000-01-01'),
                  IF(o.tenant_id=UUID_TO_BIN(@tenant) AND o.site_id=UUID_TO_BIN(@site),BIN_TO_UUID(o.task_id),NULL),
                  IF(o.tenant_id=UUID_TO_BIN(@tenant) AND o.site_id=UUID_TO_BIN(@site),o.platform_code,NULL),
                  COALESCE(n.sent,0),COALESCE(n.accepted,0),COALESCE(n.interventions,0),o.task_id IS NOT NULL
                FROM collector_android_web_bindings b JOIN {account}
                JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
                JOIN collector_app_nodes node ON node.node_id=b.node_id
                LEFT JOIN collector_android_web_circuits cb ON cb.platform_code=b.platform_code
                LEFT JOIN occupied o ON o.node_id=b.node_id AND o.device_id=b.device_id
                LEFT JOIN counts n ON n.binding_id=b.id
                WHERE {scope} ORDER BY b.node_id,b.device_id,b.platform_code
                """, ct, ("@tenant", tenant.ToString()), ("@site", site.ToString()),
                ("@device_fresh", fresh.DeviceSeconds), ("@probe_fresh", fresh.ProbeSeconds));
            return rows.Select(r => new AndroidWebBindingView(Guid.Parse(r[0]), r[1], r[2], r[3], r[4], Empty(r[5]), Flag(r[6]),
                Flag(r[7]), r[8], r[9], r[10], Utc(r[11]), Utc(r[12]), Utc(r[13]), Utc(r[14]), Utc(r[15]),
                Guid.TryParse(r[16], out var id) ? id : null, Empty(r[17]), int.Parse(r[18]), int.Parse(r[19]), int.Parse(r[20]), Flag(r[21]))).ToArray();
        });
    private static string? Empty(string s) => s.Length == 0 ? null : s;
}
