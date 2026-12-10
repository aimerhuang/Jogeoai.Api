using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;
using static Jogeoai.Infrastructure.AndroidWebRouting;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 管理员查看安卓网页容量并配置品牌路由、绑定和验收证据。迁移 070 且共享绑定开关开启时，绑定由终端上报管理：
/// 按品牌的登记和验收接口返回 410，路由只有开启 / 关闭；全局的绑定矩阵、账号与实绩见 AndroidWebAdminStore.Global.cs。
/// </summary>
public sealed partial class AndroidWebAdminStore(MySqlDatabase db, IOptions<AndroidWebQueueOptions> config,
    IOptions<AppChannelOptions>? appChannel = null)
{
    private readonly AndroidWebQueueOptions options = config.Value;

    /// <summary>
    /// 设备与探测的新鲜度阈值，由运行参数（迁移 068，进程内缓存 30 秒）推算；默认参数或未迁移时两者都是 300 秒。
    /// 缓存过期时用当前连接读取，不加锁。
    /// </summary>
    private async Task<AndroidWebFreshness> Freshness(MySqlConnection c, MySqlTransaction tx, CancellationToken ct)
        => (await CollectorRuntimeSettingsStore.CurrentAsync(db, c, tx, ct)).WebFreshness;

    private async Task<T> WithSite<T>(Guid tenant, Guid site, bool write, CancellationToken ct,
        Func<MySqlConnection, MySqlTransaction, Task<T>> operation)
    {
        try
        {
            await using var c = db.CreateConnection();
            await c.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(write ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead, ct);
            await RequireSite(c, tx, tenant, site, write, ct);
            var result = await operation(c, tx);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054)
        { throw new CollectorStoreException("WEB_ANDROID_SCHEMA_REQUIRED", "安卓网页采集需要迁移 066、067。", 503); }
    }

    /// <summary>按同一台设备、同一账号共用的资源依次估算所选检查。</summary>
    public Task<AndroidWebAvailability> Availability(Guid tenant, Guid site, string[]? selection, int count, CancellationToken ct)
        => WithSite<AndroidWebAvailability>(tenant, site, false, ct, async (c, tx) =>
        {
            var f = await Load(c, tx, tenant, ct, await Freshness(c, tx, ct), options);
            var hidden = await ModelVisibilityStore.ReadDisabledAsync(c, tx, ct);
            var enabledEntries = (await QueryRowsAsync(c, tx, """
                SELECT DISTINCT e.platform_code FROM collector_platform_entries e
                JOIN collector_platforms p ON p.code=e.platform_code AND p.region=e.region
                WHERE e.region='cn' AND e.channel='consumer_web' AND e.enabled AND p.enabled
                  AND e.entry_code=CONCAT(e.platform_code,'.consumer_web')
                """, ct)).Select(row => row[0]).ToHashSet();
            var selected = selection is not { Length: > 0 } ? Codes.Where(p => f.Route(site, p).Mode != "off").ToArray() : selection;
            if (count < 1 || count > 4000 || selected.Distinct().Count() != selected.Length || selected.Except(Codes).Any())
                throw Invalid("平台选择或提问数量无效。");
            var rows = Codes.Select(code =>
            {
                var route = f.Route(site, code);
                var slots = f.Eligible(site, code, route, route.Candidates).ToList();
                var unavailable = hidden.Contains(code) || !enabledEntries.Contains(code);
                var available = route.Mode == "off" || unavailable ? 0 : slots.Count(s => f.NextStart(s) <= f.Now);
                string? reason = hidden.Contains(code) ? "model_disabled" : !enabledEntries.Contains(code) ? "entry_disabled" :
                    route.Mode == "off" ? "route_off" : f.Paused.Contains(code) ? "platform_paused" :
                    slots.Count == 0 ? "binding_unavailable" : available == 0 ?
                    (slots.All(s => f.Devices[(s.Node, s.Device)] > f.Now) ? "device_busy" : "account_or_platform_quota") : null;
                return new AndroidWebPlatformAvailability(code, route.Mode, route.Candidates?.Order().ToArray(), available,
                    f.Queue.Count(q => q.Site == site && q.Platform == code), f.DurationSeconds.GetValueOrDefault(code, 180), reason, null, null);
            }).ToArray();
            var canSubmit = false;
            string? rejection = null;
            DateTime? start = null, finish = null;
            if (selected.Length == 0) rejection = "WEB_ANDROID_ROUTE_UNAVAILABLE";
            else if (selected.Any(hidden.Contains)) rejection = ModelVisibilityRules.DisabledCode;
            else if (selected.Any(code => !enabledEntries.Contains(code))) rejection = "PLATFORM_NOT_AVAILABLE";
            else try
                {
                    var plan = Plan(f, site, selected, count, options);
                    for (var i = 0; i < rows.Length; i++)
                        if (plan.TryGetValue(rows[i].PlatformCode, out var entries))
                            rows[i] = rows[i] with { EstimatedStartUtc = entries[0].EstimatedStartUtc, EstimatedFinishUtc = entries[^1].EstimatedFinishUtc };
                    start = rows.Min(r => r.EstimatedStartUtc);
                    finish = rows.Max(r => r.EstimatedFinishUtc);
                    canSubmit = true;
                }
                catch (CollectorStoreException e) { rejection = e.Code; }
            return new(["android_browser"], count, selected.Length * count, options.MaxChecks, options.MaxForecastHours, false,
                canSubmit, rejection, start, finish, rows);
        });

    /// <summary>
    /// 设置品牌 × 平台的路由。共享口径（迁移 070 且开关开启）：只有开启 / 关闭，旧前端传来的 pilot、qualification 视为 on，
    /// 写入时清空候选设备集；生效值变化时写 web_route_changed（actor 为 operator:{操作人}）。
    /// 上线前的口径：试点要求至少两台设备已通过双题验收（与迁移 070 之前相同）。
    /// </summary>
    public Task<bool> ConfigureRoute(Guid tenant, Guid site, string platform, AndroidWebRouteRequest request, CancellationToken ct,
        Guid? operatorId = null)
        => WithSite(tenant, site, true, ct, async (c, tx) =>
        {
            CheckPlatform(platform);
            if (await AndroidWebSharedSchema.SharedModeAsync(options, c, tx, ct))
                return await SharedRoute(c, tx, tenant, site, platform, request, operatorId, ct);
            var candidates = request.CandidateDevices;
            if (request.Mode is not ("off" or "qualification" or "pilot") ||
                candidates is { Length: 0 or > 100 } || candidates?.Any(s => !ValidId(s)) == true ||
                candidates?.Distinct(StringComparer.Ordinal).Count() != candidates?.Length ||
                request.Mode == "qualification" && candidates?.Length != 1)
                throw Invalid("路由模式或候选设备集合无效，单机验收需要一台指定设备。");
            var f = await Load(c, tx, tenant, ct, await Freshness(c, tx, ct), options);
            var slots = f.Slots.Where(s => s.SiteId == site && s.Platform == platform).ToArray();
            if (candidates?.Any(id => slots.Count(s => s.Device == id) != 1) == true)
                throw Invalid("候选设备必须在该品牌和平台有唯一的网页绑定。");
            if (request.Mode == "qualification" && !slots.Any(s => s.Healthy && s.Device == candidates![0]))
                throw new CollectorStoreException("WEB_ANDROID_PROBE_REQUIRED", "请先在指定设备完成当前契约的探测。");
            if (request.Mode == "pilot" && slots.Count(s => s.Healthy && s.Qualified) < 2)
                throw new CollectorStoreException("WEB_ANDROID_QUALIFICATION_REQUIRED", "试点至少需要两个已验收且健康的绑定。");
            if (request.Mode == "pilot" && candidates is not null && !slots.Any(s => s.Healthy && s.Qualified && candidates.Contains(s.Device)))
                throw Invalid("候选集合至少需要一台已验收的可用设备。");
            await ExecuteAsync(c, tx, """
                INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
                VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@platform,@mode,@devices,UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE mode=@mode,candidate_devices=@devices,updated_at=UTC_TIMESTAMP(6)
                """, ct, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@platform", platform), ("@mode", request.Mode),
                ("@devices", candidates is null ? null : JsonSerializer.Serialize(candidates)));
            return true;
        });

    /// <summary>
    /// 验证账号和设备归属并保存绑定，身份或版本变更需重新探测和验收。共享口径下绑定由终端上报管理，返回 410 WEB_BINDING_MANAGED_BY_NODE。
    /// </summary>
    public Task<AndroidWebBindingSaved> SaveBinding(Guid tenant, Guid site, string platform, AndroidWebBindingRequest request, CancellationToken ct)
        => WithSite(tenant, site, true, ct, async (c, tx) =>
        {
            await RejectWhenManagedByNode(c, tx, ct);
            CheckPlatform(platform);
            if (!ValidId(request.DeviceId) || !ValidId(request.NodeId) || !ValidId(request.ContractVersion) ||
                request.BrowserPackage is null || !Regex.IsMatch(request.BrowserPackage, @"\A[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)+\z") ||
                request.BrowserPackage.Length > 160 || request.ContractReviewedAt > DateTimeOffset.UtcNow || request.ContractReviewedAt.Year < 2000)
                throw Invalid("设备、浏览器包、契约版本或审核时间无效。");
            object[] args = [("@tenant",tenant.ToString()),("@site",site.ToString()),("@platform",platform),("@node",request.NodeId),
                ("@device",request.DeviceId),("@account",request.AccountId.ToString()),("@package",request.BrowserPackage),
                ("@version",request.ContractVersion),("@reviewed",request.ContractReviewedAt.UtcDateTime),("@enabled",request.Enabled)];
            if (await QuerySingleAsync(c, tx, """
                SELECT 1 FROM collector_app_nodes n JOIN collector_session_profiles p ON p.id=UUID_TO_BIN(@account)
                WHERE BINARY n.node_id=BINARY @node AND n.status='active' AND n.activated_at IS NOT NULL
                  AND n.token_hash IS NOT NULL AND p.tenant_id=UUID_TO_BIN(@tenant)
                  AND p.platform_code=@platform AND p.region='cn'
                """, ct, args) is null) throw Invalid("节点尚未激活，或账号不属于该租户、平台和区域。");
            // 仅网页设备也能登记；只有认证节点的新鲜探测才能将新设备标成在线。
            await ExecuteAsync(c, tx, """
                INSERT INTO collector_app_devices(node_id,device_id,online,status_changed_at,last_reported_at,created_at,updated_at)
                VALUES(@node,@device,FALSE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE device_id=collector_app_devices.device_id
                """, ct, args);
            var device = await QuerySingleAsync(c, tx, "SELECT device_id FROM collector_app_devices WHERE node_id=@node AND device_id=@device FOR UPDATE", ct, args);
            if (device?[0] != request.DeviceId) throw Invalid("设备标识与已登记的稳定标识不一致。");
            var migrated070 = await AndroidWebSharedSchema.IsMigratedAsync(c, tx, ct);
            if (migrated070)
            {
                // 迁移 070 之后一台设备的一个网站只有一条绑定，账号外键指向全局账号表：
                // 别的品牌或终端已登记的设备 × 网站不能再登记；所选桌面账号按原 id 复制进全局账号表（已有则不动）。
                if (await QuerySingleAsync(c, tx, """
                    SELECT 1 FROM collector_android_web_bindings WHERE node_id=@node AND device_id=@device AND platform_code=@platform
                      AND NOT (tenant_id <=> UUID_TO_BIN(@tenant) AND site_id <=> UUID_TO_BIN(@site)) FOR UPDATE
                    """, ct, args) is not null)
                    throw new CollectorStoreException("WEB_ANDROID_BINDING_EXISTS", "该设备的这个网站已有其他品牌或终端上报的绑定，不能重复登记。", 409);
                await ExecuteAsync(c, tx, """
                    INSERT INTO collector_android_web_accounts(id,platform_code,label,status,status_changed_at,hourly_quota,daily_quota,
                        min_interval_seconds,cooldown_until,last_leased_at,created_by,created_at,updated_at)
                    SELECT p.id,p.platform_code,
                        IF(EXISTS(SELECT 1 FROM collector_android_web_accounts x WHERE x.platform_code=p.platform_code AND x.label=p.label),
                           CONCAT(LEFT(p.label,119),'#',LOWER(LEFT(HEX(p.id),8))),p.label),
                        CASE p.status WHEN 'expired' THEN 'needs_verification' ELSE p.status END,UTC_TIMESTAMP(6),
                        p.hourly_quota,p.daily_quota,p.min_interval_seconds,IF(p.status='cooling',p.cooldown_until,NULL),p.last_leased_at,
                        'operator',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
                    FROM collector_session_profiles p WHERE p.id=UUID_TO_BIN(@account)
                      AND NOT EXISTS (SELECT 1 FROM collector_android_web_accounts w WHERE w.id=p.id)
                    """, ct, args);
            }
            var prior = await QuerySingleAsync(c, tx, """
                SELECT BIN_TO_UUID(id),browser_package,BIN_TO_UUID(account_id),contract_version,enabled
                FROM collector_android_web_bindings WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
                  AND platform_code=@platform AND node_id=@node AND device_id=@device FOR UPDATE
                """, ct, args);
            var id = prior is null ? Guid.NewGuid() : Guid.Parse(prior[0]);
            var changed = prior is not null && (prior[1] != request.BrowserPackage || Guid.Parse(prior[2]) != request.AccountId || prior[3] != request.ContractVersion);
            object[] values = [.. args, ("@id", id.ToString()), ("@changed", changed), ("@probe", changed || prior is not null && !Flag(prior[4]) && request.Enabled)];
            if (changed && await QuerySingleAsync(c, tx, """
                SELECT 1 FROM collector_android_web_attempts WHERE binding_id=UUID_TO_BIN(@id) AND ended_at IS NULL LIMIT 1
                """, ct, values) is not null) throw new CollectorStoreException("WEB_ANDROID_BINDING_BUSY", "请先暂停绑定，等待在途任务收尾后变更身份。");
            await ExecuteAsync(c, tx, """
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,browser_package,account_id,
                    contract_version,contract_reviewed_at,enabled,validation_since)
                VALUES(UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@node,@device,@platform,@package,UUID_TO_BIN(@account),
                    @version,@reviewed,@enabled,UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE session_state=IF(@probe,'unverified',session_state),observed_at=IF(@probe,NULL,observed_at),
                    qualified_at=IF(@changed,NULL,qualified_at),validation_since=IF(@changed,UTC_TIMESTAMP(6),validation_since),
                    qualified_short_check_id=IF(@changed,NULL,qualified_short_check_id),qualified_business_check_id=IF(@changed,NULL,qualified_business_check_id),
                    last_success_at=IF(@changed,NULL,last_success_at),browser_version=IF(@changed,NULL,browser_version),
                    browser_package=@package,account_id=UUID_TO_BIN(@account),contract_version=@version,contract_reviewed_at=@reviewed,enabled=@enabled
                """, ct, values);
            // 管理员登记即批准（迁移 070 的 approved_at；为空表示待批准，共享口径下不派单）。
            if (migrated070)
                await ExecuteAsync(c, tx, "UPDATE collector_android_web_bindings SET approved_at=COALESCE(approved_at,UTC_TIMESTAMP(6)) WHERE id=UUID_TO_BIN(@id)",
                    ct, values);
            return new AndroidWebBindingSaved(id);
        });

    /// <summary>
    /// 暂停或恢复单个网页绑定（旧流程），已暂停的设备可在宿主离线时管理。共享口径下绑定可能为所有品牌共用，暂停 / 恢复改由全局接口
    /// （保留身份不符、写审计），本接口返回 410 WEB_BINDING_MANAGED_BY_NODE。
    /// </summary>
    public Task<bool> SetEnabled(Guid tenant, Guid site, Guid id, bool enabled, CancellationToken ct)
        => WithSite(tenant, site, true, ct, async (c, tx) =>
        {
            await RejectWhenManagedByNode(c, tx, ct);
            object[] args = [("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@id", id.ToString()), ("@enabled", enabled)];
            var row = await QuerySingleAsync(c, tx, """
                SELECT enabled FROM collector_android_web_bindings WHERE tenant_id=UUID_TO_BIN(@tenant)
                  AND site_id=UUID_TO_BIN(@site) AND id=UUID_TO_BIN(@id) FOR UPDATE
                """, ct, args);
            if (row is null) throw new CollectorStoreException("WEB_ANDROID_BINDING_NOT_FOUND", "找不到该品牌的网页绑定。", 404);
            if (Flag(row[0]) == enabled) return true;
            await ExecuteAsync(c, tx, """
                UPDATE collector_android_web_bindings SET enabled=@enabled, observed_at=NULL, session_state='unverified'
                WHERE id=UUID_TO_BIN(@id)
                """, ct, args);
            return true;
        });

    /// <summary>用当前绑定两条不同提问的入库记录完成验收。共享口径下由自动验证取代，返回 410 WEB_BINDING_MANAGED_BY_NODE。</summary>
    public Task<bool> Qualify(Guid tenant, Guid site, Guid id, AndroidWebQualificationRequest input, CancellationToken ct)
        => WithSite(tenant, site, true, ct, async (c, tx) =>
        {
            await RejectWhenManagedByNode(c, tx, ct);
            if (input.ShortCheckId == input.BusinessCheckId || input.ShortCheckId == Guid.Empty || input.BusinessCheckId == Guid.Empty)
                throw Invalid("验收需要两个不同的检查标识。");
            object[] args = [("@id",id.ToString()),("@tenant",tenant.ToString()),("@site",site.ToString()),
                ("@short",input.ShortCheckId.ToString()),("@business",input.BusinessCheckId.ToString()),("@sources",input.RequireCompleteBusinessSources)];
            // The qualification precondition is a recent probe of this binding: probe freshness, not device freshness.
            if (await QuerySingleAsync(c, tx, """
                SELECT 1 FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@id) AND tenant_id=UUID_TO_BIN(@tenant)
                 AND site_id=UUID_TO_BIN(@site) AND enabled AND session_state='ready' AND observed_at>=UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND
                 AND contract_reviewed_at<=UTC_TIMESTAMP(6) FOR UPDATE
                """, ct, [.. args, ("@probe_fresh", (await Freshness(c, tx, ct)).ProbeSeconds)]) is null)
                throw new CollectorStoreException("WEB_ANDROID_PROBE_REQUIRED", "请先确认本品牌绑定和最新探测。");
            var evidence = await QuerySingleAsync(c, tx, """
                SELECT COUNT(DISTINCT c.id), COUNT(DISTINCT c.prompt_id) FROM collector_android_web_bindings b
                JOIN collector_android_web_attempts a ON a.binding_id=b.id AND a.contract_version=b.contract_version AND a.account_id=b.account_id
                JOIN collector_tasks t ON t.id=a.task_id JOIN visibility_checks c ON c.id=t.check_id JOIN visibility_runs r ON r.id=t.run_id
                WHERE b.id=UUID_TO_BIN(@id) AND r.tenant_id=UUID_TO_BIN(@tenant) AND r.site_id=UUID_TO_BIN(@site)
                    AND a.lease_started_at>=b.validation_since AND a.result_disposition='accepted' AND t.status='succeeded'
                    AND c.answer IS NOT NULL AND CHAR_LENGTH(TRIM(c.answer))>0 AND c.id IN (UUID_TO_BIN(@short),UUID_TO_BIN(@business))
                    AND (NOT @sources OR c.id=UUID_TO_BIN(@short) OR (a.source_status='complete'
                        AND EXISTS (SELECT 1 FROM citations cit WHERE cit.check_id=c.id)))
                """, ct, args);
            if (evidence is not ["2", "2"]) throw new CollectorStoreException("WEB_ANDROID_EVIDENCE_REQUIRED", "两条检查必须来自该绑定的当前账号和契约，且对应不同提问并已入库。");
            await ExecuteAsync(c, tx, """
                UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6),
                    qualified_short_check_id=UUID_TO_BIN(@short),qualified_business_check_id=UUID_TO_BIN(@business) WHERE id=UUID_TO_BIN(@id)
                """, ct, args);
            return true;
        });

    /// <summary>恢复平台的安卓网页熔断，恢复时间作为下一个独立统计窗口的起点。</summary>
    public async Task ResetCircuit(string platform, CancellationToken ct)
    {
        CheckPlatform(platform);
        await using var c = db.CreateConnection();
        await c.OpenAsync(ct);
        await ExecuteAsync(c, null, "UPDATE collector_android_web_circuits SET paused_at=NULL,last_reset_at=UTC_TIMESTAMP(6) WHERE platform_code=@code",
            ct, ("@code", platform));
    }

    internal static CollectorStoreException Invalid(string message) => new("INVALID_WEB_ANDROID_CONFIG", message, 400);

    // 共享口径下绑定由终端上报、验证由系统自动完成，按品牌的登记和验收接口停用。
    private async Task RejectWhenManagedByNode(MySqlConnection c, MySqlTransaction tx, CancellationToken ct)
    {
        if (await AndroidWebSharedSchema.SharedModeAsync(options, c, tx, ct))
            throw new CollectorStoreException("WEB_BINDING_MANAGED_BY_NODE", "网页绑定已改由采集终端上报并自动验证，不再在后台登记或提交验收。", 410);
    }

    private static async Task<bool> SharedRoute(MySqlConnection c, MySqlTransaction tx, Guid tenant, Guid site, string platform,
        AndroidWebRouteRequest request, Guid? operatorId, CancellationToken ct)
    {
        var mode = request.Mode switch
        {
            "on" or "pilot" or "qualification" => "on",
            "off" => "off",
            _ => throw Invalid("路由只能是 on（开启）或 off（关闭）。"),
        };
        object[] args = [("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@platform", platform), ("@mode", mode)];
        var prior = await QuerySingleAsync(c, tx, """
            SELECT mode,candidate_devices IS NOT NULL FROM collector_android_web_routes
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND platform_code=@platform FOR UPDATE
            """, ct, args);
        // 没有路由行等同开启；存量的 pilot / qualification 也视为开启，但带着候选设备集时仍算一次变化（写入会清空它）。
        var before = prior is null || prior[0] != "off" ? "on" : "off";
        var changed = before != mode || prior is not null && Flag(prior[1]);
        await ExecuteAsync(c, tx, """
            INSERT INTO collector_android_web_routes(tenant_id,site_id,platform_code,mode,candidate_devices,updated_at)
            VALUES(UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),@platform,@mode,NULL,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE mode=@mode,candidate_devices=NULL,updated_at=UTC_TIMESTAMP(6)
            """, ct, args);
        if (changed)
            await AppCollectorPoolStore.InsertEventAsync(c, tx, new AppCollectorPoolStore.AppEvent("web_route_changed", OperatorActor(operatorId),
                PlatformCode: platform, Detail: new { siteId = site, fromMode = prior?[0], toMode = mode }), ct);
        return true;
    }

    internal static string OperatorActor(Guid? operatorId) => operatorId is { } id ? $"operator:{id:N}" : "operator";
    private static bool ValidId(string? s) => s is { Length: > 0 and <= 128 } && s.Trim() == s && !s.Any(char.IsControl);
    private static void CheckPlatform(string platform) { if (!Codes.Contains(platform)) throw Invalid("不支持该网页平台。"); }
}
