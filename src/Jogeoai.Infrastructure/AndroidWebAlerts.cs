using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 安卓网页待办（并入 App 告警视图和每日汇报）。绑定、契约、设备类告警以终端 / 设备 / 平台标识，不带品牌（design 第 9 节：
/// 绑定可能为所有品牌共用）；检查类告警（排队到期未开始）仍带品牌，系统租户的验证题不出现在这里（失败阶段见全局绑定矩阵）。
/// 契约不按时间过期（D13），没有契约到期类告警；契约类只有「缺少复核时间」。迁移 070 之后已撤回声明的绑定不告警。
/// </summary>
internal static class AndroidWebAlerts
{
    internal static async Task<IReadOnlyList<AndroidWebAlert>> Read(MySqlConnection c, CancellationToken ct)
    {
        try
        {
            var declared = await AndroidWebSharedSchema.IsMigratedAsync(c, null, ct) ? "AND b.undeclared_at IS NULL" : "";
            var rows = await QueryRowsAsync(c, null, $"""
                WITH flags AS (
                  SELECT b.id,b.node_id,b.platform_code,b.device_id,b.session_state,b.contract_reviewed_at,
                  d.last_reported_at,d.online,d.status_changed_at FROM collector_android_web_bindings b
                  JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id WHERE b.enabled {declared}
                )
                SELECT 'binding' AS kind,NULL AS site,node_id,platform_code,device_id,session_state AS issue,BIN_TO_UUID(id) AS ref FROM flags
                   WHERE session_state IN ('login_required','challenge_required','contract_invalid','identity_mismatch')
                UNION ALL SELECT 'contract',NULL,node_id,platform_code,device_id,'missing',BIN_TO_UUID(id)
                   FROM flags WHERE contract_reviewed_at IS NULL
                UNION ALL SELECT 'device',NULL,node_id,platform_code,device_id,'offline_15m',BIN_TO_UUID(id) FROM flags
                   WHERE last_reported_at<=UTC_TIMESTAMP(6)-INTERVAL 15 MINUTE OR (NOT online AND status_changed_at<=UTC_TIMESTAMP(6)-INTERVAL 15 MINUTE)
                UNION ALL SELECT 'platform',NULL,NULL,platform_code,NULL,'circuit_open',NULL FROM collector_android_web_circuits WHERE paused_at IS NOT NULL
                UNION ALL SELECT 'check',BIN_TO_UUID(r.site_id),NULL,t.platform_code,NULL,'queue_expired',BIN_TO_UUID(t.check_id)
                   FROM collector_tasks t JOIN visibility_runs r ON r.id=t.run_id WHERE t.required_web_executor='android_browser'
                   AND t.last_error_code='WEB_ANDROID_NOT_STARTED' AND t.completed_at>=UTC_TIMESTAMP(6)-INTERVAL 24 HOUR
                   AND r.tenant_id<>UUID_TO_BIN(@verification)
                ORDER BY kind,site,node_id,platform_code,device_id,ref
                """, ct, ("@verification", CollectorVerificationDefinition.TenantId.ToString()));
            return rows.Select(r => new AndroidWebAlert(r[0], Guid.TryParse(r[1], out var site) ? site : null, r[3],
                r[4].Length == 0 ? null : r[4], r[5], Guid.TryParse(r[6], out var id) ? id : null, r[5] switch
                {
                    "login_required" => "在原设备重新登录后探测",
                    "challenge_required" => "在原设备完成人工验证后探测",
                    "identity_mismatch" or "offline_15m" => "核对宿主节点和设备身份并恢复探测",
                    "circuit_open" => "核对受影响绑定后由系统管理员恢复平台",
                    "queue_expired" => "检查设备和配额，按需单独发起新的运行",
                    _ => "复核移动页面契约并重新探测"
                }, r[2].Length == 0 ? null : r[2])).ToArray();
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054) { return []; } // 旧库的 App 告警继续可读。
    }
}
