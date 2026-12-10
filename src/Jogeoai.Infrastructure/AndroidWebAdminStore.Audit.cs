using System.Globalization;
using Jogeoai.Domain;
using static Jogeoai.Infrastructure.AndroidWebRouting;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebAdminStore
{
    /// <summary>查询本品牌某个检查的历史尝试，账号代号按尝试中冻结的账号读取。</summary>
    public Task<IReadOnlyList<AndroidWebAttemptView>> Attempts(Guid tenant, Guid site, Guid check, CancellationToken ct)
        => WithSite<IReadOnlyList<AndroidWebAttemptView>>(tenant, site, false, ct, async (c, tx) =>
        {
            object[] args = [("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@check", check.ToString())];
            if (await QuerySingleAsync(c, tx, """
                SELECT 1 FROM visibility_runs r JOIN collector_tasks t ON t.run_id=r.id
                WHERE r.tenant_id=UUID_TO_BIN(@tenant) AND r.site_id=UUID_TO_BIN(@site)
                  AND t.check_id=UUID_TO_BIN(@check) AND t.required_web_executor='android_browser'
                """, ct, args) is null) throw new CollectorStoreException("CHECK_NOT_FOUND", "找不到该品牌的安卓网页检查。", 404);
            // 已执行 070 时账号代号读全局账号表（存量账号迁入时保留了 id）。
            var account = await AndroidWebSharedSchema.IsMigratedAsync(c, tx, ct) ? "collector_android_web_accounts" : "collector_session_profiles";
            var rows = await QueryRowsAsync(c, tx, $"""
                SELECT a.lease_version,BIN_TO_UUID(t.id),BIN_TO_UUID(a.binding_id),a.node_id,a.device_id,COALESCE(p.label,''),a.contract_version,
                  a.lease_started_at,a.execution_deadline_at,a.ended_at,a.send_state,a.intent_at,a.sent_at,
                  a.failure_phase,a.failure_code,a.source_status,
                  COALESCE(a.result_disposition,(SELECT s.disposition FROM collector_result_submissions s
                     WHERE s.collector_task_id=a.task_id AND s.lease_version=a.lease_version ORDER BY s.received_at LIMIT 1)),a.click_observed_at
                FROM collector_android_web_attempts a JOIN collector_tasks t ON t.id=a.task_id
                  LEFT JOIN {account} p ON p.id=a.account_id WHERE t.tenant_id=UUID_TO_BIN(@tenant) AND t.check_id=UUID_TO_BIN(@check)
                ORDER BY a.lease_version
                """, ct, args);
            return rows.Select(r => new AndroidWebAttemptView(int.Parse(r[0]), Guid.Parse(r[1]), Guid.Parse(r[2]), r[3], r[4], r[5], r[6],
                Utc(r[7])!.Value, Utc(r[8])!.Value, Utc(r[9]), r[10], Utc(r[11]), Utc(r[12]), Empty(r[13]), Empty(r[14]), Empty(r[15]), Empty(r[16]), Utc(r[17]))).ToArray();
        });

    /// <summary>按品牌和平台返回近十四天建单的发送、回传、入库及耗时。重传不增加已入库样本。</summary>
    public Task<IReadOnlyList<AndroidWebPlatformMetrics>> Metrics(Guid tenant, Guid site, CancellationToken ct,
        string? nodeId = null, string? deviceId = null)
        => WithSite<IReadOnlyList<AndroidWebPlatformMetrics>>(tenant, site, false, ct, async (c, tx) =>
        {
            if ((nodeId is not null || deviceId is not null) && (!ValidId(nodeId) || !ValidId(deviceId)))
                throw Invalid("设备指标需要同时提供节点标识和设备标识。");
            object[] args = [("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@node", nodeId), ("@device", deviceId)];
            // 共享口径：设备可服务本品牌的条件是它有共享绑定或本品牌的存量绑定。
            var shared = await AndroidWebSharedSchema.SharedModeAsync(options, c, tx, ct);
            var serving = shared ? "(shared OR (tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)))"
                : "tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)";
            if (nodeId is not null && await QuerySingleAsync(c, tx, $"""
                SELECT 1 FROM collector_android_web_bindings WHERE {serving} AND node_id=@node AND device_id=@device LIMIT 1
                """, ct, args) is null)
                throw new CollectorStoreException("WEB_ANDROID_DEVICE_NOT_FOUND", "找不到该品牌的网页采集设备。", 404);
            var assigned = shared
                ? "(b.shared OR (b.tenant_id=r.tenant_id AND b.site_id=r.site_id))"
                : "b.tenant_id=r.tenant_id AND b.site_id=r.site_id";
            var rows = await QueryRowsAsync(c, tx, $"""
                WITH checks AS (
                  SELECT t.platform_code, t.id, t.status,
                    EXISTS(SELECT 1 FROM collector_result_submissions sub WHERE sub.collector_task_id=t.id AND
                      (@node IS NULL OR EXISTS(SELECT 1 FROM collector_android_web_attempts owner
                        WHERE owner.task_id=t.id AND owner.lease_version=sub.lease_version AND owner.node_id=@node AND owner.device_id=@device))) AS returned,
                    IF(@node IS NULL,t.status='succeeded',MAX(IF(a.result_disposition IN ('accepted','review_required'),1,0))) AS accepted,
                    MAX(a.click_observed_at IS NOT NULL OR a.sent_at IS NOT NULL) AS clicked, MAX(a.intent_at IS NOT NULL) AS intent,
                    MAX(a.sent_at IS NOT NULL) AS sent, SUM(a.failure_code <=> 'login_required') AS logins,
                    SUM(a.failure_code <=> 'challenge_required') AS challenges,
                    TIMESTAMPDIFF(MICROSECOND,t.created_at,MIN(a.lease_started_at))/1000000 AS queue_time,
                    MAX(IF(a.result_disposition IN ('accepted','review_required'), TIMESTAMPDIFF(MICROSECOND,a.sent_at,a.ended_at)/1000000,NULL)) AS send_time,
                    MAX(IF(a.result_disposition IN ('accepted','review_required'), TIMESTAMPDIFF(MICROSECOND,a.lease_started_at,a.ended_at)/1000000,NULL)) AS lease_time
                  FROM collector_tasks t JOIN visibility_runs r ON r.id=t.run_id LEFT JOIN collector_android_web_attempts a ON a.task_id=t.id
                    AND (@node IS NULL OR (a.node_id=@node AND a.device_id=@device))
                  WHERE r.tenant_id=UUID_TO_BIN(@tenant) AND r.site_id=UUID_TO_BIN(@site) AND t.required_web_executor='android_browser'
                    AND (@node IS NULL OR a.task_id IS NOT NULL OR (JSON_LENGTH(t.web_candidate_devices)=1
                      AND JSON_CONTAINS(t.web_candidate_devices,JSON_QUOTE(@device)) AND EXISTS(
                        SELECT 1 FROM collector_android_web_bindings b WHERE {assigned}
                          AND b.platform_code=t.platform_code AND b.device_id=@device
                        HAVING COUNT(*)=1 AND MAX(b.node_id=@node)=1)))
                    AND t.created_at>=UTC_TIMESTAMP(6)-INTERVAL 14 DAY GROUP BY t.id,t.platform_code,t.status,t.created_at
                ), ranks AS (
                  SELECT checks.*,ROW_NUMBER() OVER(PARTITION BY platform_code ORDER BY (queue_time IS NULL),queue_time) AS qi,
                     COUNT(queue_time) OVER(PARTITION BY platform_code) AS nq,
                     ROW_NUMBER() OVER(PARTITION BY platform_code ORDER BY (send_time IS NULL),send_time) AS si,
                     COUNT(send_time) OVER(PARTITION BY platform_code) AS ns,
                     ROW_NUMBER() OVER(PARTITION BY platform_code ORDER BY (lease_time IS NULL),lease_time) AS li,
                     COUNT(lease_time) OVER(PARTITION BY platform_code) AS nl FROM checks
                )
                SELECT platform_code,COUNT(*),SUM(sent),SUM(returned),SUM(accepted),SUM(logins),SUM(challenges),
                  AVG(IF(qi IN (FLOOR((nq+1)/2),FLOOR((nq+2)/2)),queue_time,NULL)),
                  AVG(IF(si IN (FLOOR((ns+1)/2),FLOOR((ns+2)/2)),send_time,NULL)),
                  AVG(IF(li IN (FLOOR((nl+1)/2),FLOOR((nl+2)/2)),lease_time,NULL)),SUM(clicked),SUM(intent=1 AND clicked=0) FROM ranks GROUP BY platform_code
                """, ct, args);
            var counts = rows.ToDictionary(r => r[0], r => new AndroidWebPlatformMetrics(r[0], int.Parse(r[1]), int.Parse(r[2]), int.Parse(r[3]),
                int.Parse(r[4]), int.Parse(r[5]), int.Parse(r[6]), Seconds(r[7]), Seconds(r[8]), Seconds(r[9]), int.Parse(r[10]), int.Parse(r[11])));
            return Codes.Select(code => counts.GetValueOrDefault(code) ?? new(code, 0, 0, 0, 0, 0, 0, null, null)).ToArray();
        });

    private static double? Seconds(string s) => s.Length == 0 ? null : double.Parse(s, CultureInfo.InvariantCulture);
}
