using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

internal static class AndroidWebRouting
{
    internal static readonly string[] Codes = ["doubao", "ernie", "deepseek", "qwen", "zhipu_qingyan", "kimi", "tencent_yuanbao"];
    internal static readonly AndroidWebPilot Off = new("off", null, null);
    /// <summary>共享口径（迁移 070）下没有路由行时的路由：开启，不限设备。</summary>
    internal static readonly AndroidWebPilot On = new("on", null, null);
    internal static IReadOnlySet<string>? Devices(string json) => string.IsNullOrEmpty(json) ? null :
        JsonSerializer.Deserialize<string[]>(json)!.ToHashSet(StringComparer.Ordinal);
    internal static DateTime? Utc(string value) => value.Length == 0 ? null :
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    internal static bool Flag(string value) => CollectorSessionDispatch.ParseBool(value);

    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AndroidWebRoutePlan>>> PlanAsync(
        MySqlConnection c, MySqlTransaction tx, Guid tenantId, Guid siteId, IReadOnlyList<CollectorPlatformSelection> platforms,
        int promptCount, CancellationToken ct, AndroidWebFreshness fresh, AndroidWebQueueOptions? options = null)
    {
        options ??= new();
        // 同一品牌的并发建单依次读取最新队列，已有幂等运行的重放在调用方先处理。
        await RequireSite(c, tx, tenantId, siteId, true, ct);
        try
        {
            var snapshot = await Load(c, tx, tenantId, ct, fresh, options);
            return Plan(snapshot, siteId, platforms.Select(p => p.PlatformCode).ToArray(), promptCount, options);
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054)
        { throw new CollectorStoreException("WEB_ANDROID_SCHEMA_REQUIRED", "安卓网页采集需要迁移 066、067。", 503); }
    }

    internal static Dictionary<string, IReadOnlyList<AndroidWebRoutePlan>> Plan(AndroidWebForecast f, Guid site,
        string[] platforms, int count, AndroidWebQueueOptions options)
    {
        var missing = platforms.Where(p => !Codes.Contains(p) || f.Route(site, p).Mode == "off").ToArray();
        if (missing.Length > 0) throw new CollectorStoreException("WEB_ANDROID_ROUTE_UNAVAILABLE",
            $"所选平台未开通安卓网页路由：{string.Join("、", missing)}。", 409);
        if (count < 1 || (long)count * platforms.Length > options.MaxChecks)
            throw new CollectorStoreException("WEB_ANDROID_RUN_LIMIT", $"每单最多 {options.MaxChecks} 条检查，请拆分提交。", 400);
        // Current capacity is also used by the management view. Reserve queue slots only for this forecast.
        foreach (var queued in f.Queue)
            if (f.Route(queued.Site, queued.Platform) is { Mode: not "off" } queuedRoute)
                f.Allocate(queued.Site, queued.Platform, queuedRoute, queued.Candidates, queued.Deadline);
        var rows = platforms.ToDictionary(p => p, _ => new List<AndroidWebRoutePlan>());
        for (var i = 0; i < count; i++)
            foreach (var p in platforms)
            {
                var route = f.Route(site, p);
                var row = f.Allocate(site, p, route, route.Candidates);
                if (row.EstimatedFinishUtc > f.Now.AddHours(options.MaxForecastHours))
                    throw new CollectorStoreException("WEB_ANDROID_FORECAST_LIMIT", $"预计耗时超过 {options.MaxForecastHours} 小时，请拆分或稍后提交。", 409);
                rows[p].Add(row);
            }
        return rows.ToDictionary(x => x.Key, x => (IReadOnlyList<AndroidWebRoutePlan>)x.Value);
    }

    internal static async Task RequireSite(MySqlConnection c, MySqlTransaction tx, Guid tenant, Guid site, bool write, CancellationToken ct)
    {
        if (await QuerySingleAsync(c, tx, "SELECT 1 FROM sites WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@site)" +
            (write ? " FOR UPDATE" : ""), ct, ("@tenant", tenant.ToString()), ("@site", site.ToString())) is null)
            throw new CollectorStoreException("SITE_NOT_FOUND", "找不到该租户下的品牌。", 404);
    }

    /// <summary>
    /// 读取安卓网页容量快照。<paramref name="fresh"/> 由调用方的 Store 在查询前从运行参数（迁移 068）取得：
    /// 设备新鲜度决定 device_offline，探测新鲜度决定 probe_expired，两者不能混用。
    /// <para>
    /// 共享口径（迁移 070 且开关开启，或调用方显式传入 <paramref name="sharedMode"/>）：槽位、账号用量、耗时与排队全局装载
    /// （所有品牌的任务在抢同一批设备），路由全局装载且没有路由行视为开启，租户平台闸门仍按 <paramref name="tenant"/> 装载。
    /// 上线前的口径：全部按 <paramref name="tenant"/> 装载，没有路由行视为关闭。
    /// </para>
    /// </summary>
    internal static async Task<AndroidWebForecast> Load(MySqlConnection c, MySqlTransaction tx, Guid tenant, CancellationToken ct,
        AndroidWebFreshness fresh, AndroidWebQueueOptions? options = null, bool includeQueuedForecast = true, bool? sharedMode = null)
    {
        var migrated = await AndroidWebSharedSchema.IsMigratedAsync(c, tx, ct);
        var shared = sharedMode ?? (migrated && (options?.SharedBindings?.Enabled ?? true));
        return shared
            ? await LoadShared(c, tx, tenant, ct, fresh, options, includeQueuedForecast)
            : await LoadLegacy(c, tx, tenant, ct, fresh, options, includeQueuedForecast, migrated);
    }

    // 上线前的口径（缺 070 或 AndroidWeb:SharedBindings:Enabled=false）。SQL 与迁移 070 之前相同；
    // 绑定按 tenant_id 过滤，070 之后没有原品牌的共享绑定自然不在其中。
    // 已执行 070（migrated）时账号改读全局账号表、用量按账号计，与领取一致（开关只决定派单资格，不决定账号来源）。
    private static async Task<AndroidWebForecast> LoadLegacy(MySqlConnection c, MySqlTransaction tx, Guid tenant, CancellationToken ct,
        AndroidWebFreshness fresh, AndroidWebQueueOptions? options, bool includeQueuedForecast, bool migrated)
    {
        object[] args = [("@tenant", tenant.ToString())];
        var clock = (await QuerySingleAsync(c, tx, "SELECT UTC_TIMESTAMP(6)", ct))!;
        var f = new AndroidWebForecast(Utc(clock[0])!.Value, options ?? new());
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(site_id),platform_code,mode,candidate_devices FROM collector_android_web_routes
            WHERE tenant_id=UUID_TO_BIN(@tenant)
            """, ct, args))
            f.Routes[(Guid.Parse(r[0]), r[1])] = new(r[2], r[3].Length == 0 ? null : r[3], Devices(r[3]));

        var accountJoin = migrated
            ? "JOIN collector_android_web_accounts p ON p.id=b.account_id AND p.platform_code=b.platform_code"
            : "JOIN collector_session_profiles p ON p.id=b.account_id AND p.tenant_id=b.tenant_id AND p.platform_code=b.platform_code AND p.region='cn'";
        foreach (var r in await QueryRowsAsync(c, tx, $"""
            SELECT b.platform_code, BIN_TO_UUID(b.site_id), b.node_id,b.device_id,BIN_TO_UUID(p.id),
              b.qualified_at IS NOT NULL,
              CASE WHEN NOT b.enabled OR node.status<>'active' THEN 'paused'
                   WHEN NOT d.online OR d.last_reported_at IS NULL OR d.last_reported_at < UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND THEN 'device_offline'
                   WHEN d.detail_state IS NOT NULL AND d.detail_state<>'ready' THEN 'device_unavailable'
                   WHEN b.contract_reviewed_at IS NULL THEN 'contract_invalid'
                   WHEN b.session_state <> 'ready' THEN b.session_state
                   WHEN b.observed_at IS NULL OR b.observed_at < UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND THEN 'probe_expired'
                   WHEN p.status NOT IN ('active','cooling') THEN p.status ELSE 'ready' END,
              p.min_interval_seconds,p.hourly_quota,p.daily_quota,p.last_leased_at,p.cooldown_until,b.cooldown_until,
              (SELECT MAX(CASE WHEN a.ended_at IS NULL THEN a.execution_deadline_at
                  WHEN a.intent_at IS NOT NULL THEN a.ended_at+INTERVAL 100 SECOND END) FROM collector_android_web_attempts a
               WHERE a.node_id=b.node_id AND a.device_id=b.device_id AND (a.ended_at IS NULL OR a.ended_at>=UTC_TIMESTAMP(6)-INTERVAL 100 SECOND)),
              (SELECT MAX(CASE WHEN a.sent_at IS NOT NULL THEN a.sent_at WHEN a.send_state='unknown' THEN a.failed_at
                  WHEN a.send_state IS NULL THEN a.lease_until END)+INTERVAL 100 SECOND FROM collector_app_device_attempts a
               WHERE a.node_id=b.node_id AND a.device_id=b.device_id AND a.lease_until>=UTC_TIMESTAMP(6)-INTERVAL 100 SECOND),
              (SELECT MAX(a.execution_deadline_at) FROM collector_android_web_attempts a WHERE a.account_id=p.id AND a.ended_at IS NULL),
              (SELECT MAX(t.lease_until) FROM collector_tasks t JOIN collector_app_bindings ab ON ab.id=t.lease_app_binding_id
               WHERE ab.node_id=b.node_id AND ab.device_id=b.device_id AND t.status IN ('leased','collecting')),
              (SELECT MAX(t.lease_until) FROM collector_tasks t WHERE t.lease_session_profile_id=p.id
               AND t.channel='consumer_web' AND t.status IN ('leased','collecting'))
            FROM collector_android_web_bindings b JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            JOIN collector_app_nodes node ON node.node_id=b.node_id
            {accountJoin}
            WHERE b.tenant_id=UUID_TO_BIN(@tenant)
            """, ct, [.. args, ("@device_fresh", fresh.DeviceSeconds), ("@probe_fresh", fresh.ProbeSeconds)]))
        {
            var account = Guid.Parse(r[4]);
            if (!f.Accounts.TryGetValue(account, out var quota))
                f.Accounts[account] = quota = new(int.Parse(r[7]), int.Parse(r[8]), int.Parse(r[9]), false);
            quota.FreeAt = new DateTime?[] { quota.FreeAt, Utc(r[10])?.AddSeconds(int.Parse(r[7])), Utc(r[11]), Utc(r[12]), Utc(r[15]), Utc(r[17]) }.Max()!.Value;
            f.Devices[(r[2], r[3])] = new DateTime?[] { DateTime.MinValue, Utc(r[13]), Utc(r[14]), Utc(r[16]) }.Max()!.Value;
            f.Slots.Add(new(Guid.Parse(r[1]), r[0], r[2], r[3], account, Flag(r[5]), r[6] == "ready", r[6]));
        }
        foreach (var code in Codes) f.Gates[code] = new(120, int.MaxValue, 120, true);
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT platform_code,min_interval_seconds,daily_cap,last_dispatched_at,paused_at FROM collector_platform_dispatch_states
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND region='cn'
            """, ct, args))
        {
            f.Gates[r[0]] = new(int.Parse(r[1]), int.MaxValue, int.Parse(r[2]), true)
            { FreeAt = Utc(r[3])?.AddSeconds(int.Parse(r[1])) ?? DateTime.MinValue };
            if (r[4].Length > 0) f.Paused.Add(r[0]);
        }
        foreach (var r in await QueryRowsAsync(c, tx, "SELECT platform_code FROM collector_android_web_circuits WHERE paused_at IS NOT NULL", ct))
            f.Paused.Add(r[0]);

        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(a.session_profile_id), t.platform_code, a.created_at FROM collector_attempts a
            JOIN collector_tasks t ON t.id=a.collector_task_id WHERE a.tenant_id=UUID_TO_BIN(@tenant) AND a.event_kind='leased'
              AND t.channel='consumer_web' AND a.region='cn' AND a.created_at > UTC_TIMESTAMP(6)-INTERVAL 24 HOUR
            """, ct, args))
        {
            var at = Utc(r[2])!.Value;
            if (!migrated && Guid.TryParse(r[0], out var id)) f.Accounts.GetValueOrDefault(id)?.AddHistory(at);
            f.Gates.GetValueOrDefault(r[1])?.AddHistory(at);
        }
        if (migrated)
            await AddAccountHistory(c, tx, f, ct);
        if (!includeQueuedForecast) return f;
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT platform_code,AVG(seconds_elapsed) FROM (
              SELECT t.platform_code,TIMESTAMPDIFF(MICROSECOND,a.lease_started_at,a.ended_at)/1000000 AS seconds_elapsed,
                ROW_NUMBER() OVER(PARTITION BY t.platform_code ORDER BY TIMESTAMPDIFF(MICROSECOND,a.lease_started_at,a.ended_at)) AS pos,
                COUNT(*) OVER(PARTITION BY t.platform_code) AS total
              FROM collector_android_web_attempts a JOIN collector_tasks t ON t.id=a.task_id WHERE t.tenant_id=UUID_TO_BIN(@tenant)
                AND a.result_disposition IN ('accepted','review_required') AND a.ended_at>=UTC_TIMESTAMP(6)-INTERVAL 7 DAY
            ) history WHERE pos IN (FLOOR((total+1)/2),FLOOR((total+2)/2)) GROUP BY platform_code
            """, ct, args)) f.DurationSeconds[r[0]] = Math.Max(1, double.Parse(r[1], CultureInfo.InvariantCulture));

        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(v.site_id),t.platform_code,t.web_candidate_devices,t.web_queue_deadline_at
            FROM collector_tasks t JOIN visibility_runs v ON v.id=t.run_id WHERE t.tenant_id=UUID_TO_BIN(@tenant)
              AND t.required_web_executor='android_browser' AND t.status IN ('pending','retryable_failed')
              AND t.web_queue_deadline_at>UTC_TIMESTAMP(6) ORDER BY t.next_attempt_at,t.created_at,t.id
            """, ct, args))
        {
            var queued = new AndroidWebQueued(Guid.Parse(r[0]), r[1], Devices(r[2]), Utc(r[3])!.Value);
            f.Queue.Add(queued);
        }
        return f;
    }

    // 共享口径（迁移 070，design 第 6.4 节）。槽位的账号读全局账号表，账号用量按账号本身计（数 collector_android_web_attempts，不分租户）。
    private static async Task<AndroidWebForecast> LoadShared(MySqlConnection c, MySqlTransaction tx, Guid tenant, CancellationToken ct,
        AndroidWebFreshness fresh, AndroidWebQueueOptions? options, bool includeQueuedForecast)
    {
        object[] args = [("@tenant", tenant.ToString())];
        var clock = (await QuerySingleAsync(c, tx, "SELECT UTC_TIMESTAMP(6)", ct))!;
        var f = new AndroidWebForecast(Utc(clock[0])!.Value, options ?? new()) { DefaultRoute = On };
        // 路由全局装载：全局排队里其他品牌的任务按各自品牌的路由预占容量。品牌标识全局唯一。
        foreach (var r in await QueryRowsAsync(c, tx,
            "SELECT BIN_TO_UUID(site_id),platform_code,mode,candidate_devices FROM collector_android_web_routes", ct))
            f.Routes[(Guid.Parse(r[0]), r[1])] = new(r[2], r[3].Length == 0 ? null : r[3], Devices(r[3]));

        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT b.platform_code, COALESCE(BIN_TO_UUID(b.site_id),''), b.node_id,b.device_id,BIN_TO_UUID(p.id),
              b.qualified_at IS NOT NULL,
              CASE WHEN NOT b.enabled OR b.approved_at IS NULL OR node.status<>'active' THEN 'paused'
                   WHEN b.undeclared_at IS NOT NULL THEN 'not_declared'
                   WHEN NOT d.online OR d.last_reported_at IS NULL OR d.last_reported_at < UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND THEN 'device_offline'
                   WHEN d.detail_state IS NOT NULL AND d.detail_state<>'ready' THEN 'device_unavailable'
                   WHEN b.contract_reviewed_at IS NULL OR b.contract_reviewed_at > UTC_TIMESTAMP(6) THEN 'contract_invalid'
                   WHEN b.session_state <> 'ready' THEN b.session_state
                   WHEN b.observed_at IS NULL OR b.observed_at < UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND THEN 'probe_expired'
                   WHEN p.status NOT IN ('active','cooling') THEN p.status ELSE 'ready' END,
              p.min_interval_seconds,p.hourly_quota,p.daily_quota,p.last_leased_at,p.cooldown_until,b.cooldown_until,
              (SELECT MAX(CASE WHEN a.ended_at IS NULL THEN a.execution_deadline_at
                  WHEN a.intent_at IS NOT NULL THEN a.ended_at+INTERVAL 100 SECOND END) FROM collector_android_web_attempts a
               WHERE a.node_id=b.node_id AND a.device_id=b.device_id AND (a.ended_at IS NULL OR a.ended_at>=UTC_TIMESTAMP(6)-INTERVAL 100 SECOND)),
              (SELECT MAX(CASE WHEN a.sent_at IS NOT NULL THEN a.sent_at WHEN a.send_state='unknown' THEN a.failed_at
                  WHEN a.send_state IS NULL THEN a.lease_until END)+INTERVAL 100 SECOND FROM collector_app_device_attempts a
               WHERE a.node_id=b.node_id AND a.device_id=b.device_id AND a.lease_until>=UTC_TIMESTAMP(6)-INTERVAL 100 SECOND),
              (SELECT MAX(a.execution_deadline_at) FROM collector_android_web_attempts a WHERE a.account_id=p.id AND a.ended_at IS NULL),
              (SELECT MAX(t.lease_until) FROM collector_tasks t JOIN collector_app_bindings ab ON ab.id=t.lease_app_binding_id
               WHERE ab.node_id=b.node_id AND ab.device_id=b.device_id AND t.status IN ('leased','collecting')),
              b.shared
            FROM collector_android_web_bindings b JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            JOIN collector_app_nodes node ON node.node_id=b.node_id
            JOIN collector_android_web_accounts p ON p.id=b.account_id AND p.platform_code=b.platform_code
            """, ct, ("@device_fresh", fresh.DeviceSeconds), ("@probe_fresh", fresh.ProbeSeconds)))
        {
            var account = Guid.Parse(r[4]);
            if (!f.Accounts.TryGetValue(account, out var quota))
                f.Accounts[account] = quota = new(int.Parse(r[7]), int.Parse(r[8]), int.Parse(r[9]), false);
            quota.FreeAt = new DateTime?[] { quota.FreeAt, Utc(r[10])?.AddSeconds(int.Parse(r[7])), Utc(r[11]), Utc(r[12]), Utc(r[15]) }.Max()!.Value;
            f.Devices[(r[2], r[3])] = new DateTime?[] { DateTime.MinValue, Utc(r[13]), Utc(r[14]), Utc(r[16]) }.Max()!.Value;
            f.Slots.Add(new(Guid.TryParse(r[1], out var site) ? site : null, r[0], r[2], r[3], account, Flag(r[5]), r[6] == "ready", r[6], Flag(r[17])));
        }
        foreach (var code in Codes) f.Gates[code] = new(120, int.MaxValue, 120, true);
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT platform_code,min_interval_seconds,daily_cap,last_dispatched_at,paused_at FROM collector_platform_dispatch_states
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND region='cn'
            """, ct, args))
        {
            f.Gates[r[0]] = new(int.Parse(r[1]), int.MaxValue, int.Parse(r[2]), true)
            { FreeAt = Utc(r[3])?.AddSeconds(int.Parse(r[1])) ?? DateTime.MinValue };
            if (r[4].Length > 0) f.Paused.Add(r[0]);
        }
        foreach (var r in await QueryRowsAsync(c, tx, "SELECT platform_code FROM collector_android_web_circuits WHERE paused_at IS NOT NULL", ct))
            f.Paused.Add(r[0]);

        // 租户平台闸门的日上限按租户的领取记录计（口径不变）。
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT t.platform_code, a.created_at FROM collector_attempts a
            JOIN collector_tasks t ON t.id=a.collector_task_id WHERE a.tenant_id=UUID_TO_BIN(@tenant) AND a.event_kind='leased'
              AND t.channel='consumer_web' AND a.region='cn' AND a.created_at > UTC_TIMESTAMP(6)-INTERVAL 24 HOUR
            """, ct, args))
            f.Gates.GetValueOrDefault(r[0])?.AddHistory(Utc(r[1])!.Value);
        await AddAccountHistory(c, tx, f, ct);
        if (!includeQueuedForecast) return f;
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT platform_code,AVG(seconds_elapsed) FROM (
              SELECT t.platform_code,TIMESTAMPDIFF(MICROSECOND,a.lease_started_at,a.ended_at)/1000000 AS seconds_elapsed,
                ROW_NUMBER() OVER(PARTITION BY t.platform_code ORDER BY TIMESTAMPDIFF(MICROSECOND,a.lease_started_at,a.ended_at)) AS pos,
                COUNT(*) OVER(PARTITION BY t.platform_code) AS total
              FROM collector_android_web_attempts a JOIN collector_tasks t ON t.id=a.task_id
              WHERE a.result_disposition IN ('accepted','review_required') AND a.ended_at>=UTC_TIMESTAMP(6)-INTERVAL 7 DAY
            ) history WHERE pos IN (FLOOR((total+1)/2),FLOOR((total+2)/2)) GROUP BY platform_code
            """, ct)) f.DurationSeconds[r[0]] = Math.Max(1, double.Parse(r[1], CultureInfo.InvariantCulture));

        // 全局排队：所有品牌的任务在抢同一批设备。
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(v.site_id),t.platform_code,t.web_candidate_devices,t.web_queue_deadline_at
            FROM collector_tasks t JOIN visibility_runs v ON v.id=t.run_id
            WHERE t.required_web_executor='android_browser' AND t.status IN ('pending','retryable_failed')
              AND t.web_queue_deadline_at>UTC_TIMESTAMP(6) ORDER BY t.next_attempt_at,t.created_at,t.id
            """, ct))
            f.Queue.Add(new AndroidWebQueued(Guid.Parse(r[0]), r[1], Devices(r[2]), Utc(r[3])!.Value));
        return f;
    }

    // 账号的小时 / 日用量按账号本身计，不分租户（迁移 070 之后）。
    private static async Task AddAccountHistory(MySqlConnection c, MySqlTransaction tx, AndroidWebForecast f, CancellationToken ct)
    {
        foreach (var r in await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(account_id), lease_started_at FROM collector_android_web_attempts
            WHERE lease_started_at > UTC_TIMESTAMP(6)-INTERVAL 24 HOUR
            """, ct))
            if (Guid.TryParse(r[0], out var id)) f.Accounts.GetValueOrDefault(id)?.AddHistory(Utc(r[1])!.Value);
    }
}
