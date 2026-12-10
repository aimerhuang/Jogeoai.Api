using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.AndroidWebRouting;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 安卓网页的全局管理（design 第 8 节，系统管理员）：绑定矩阵、暂停 / 恢复 / 批准、确认身份并重新验证、账号与全局实绩。
/// 依赖迁移 070，缺失时一律 503 ANDROID_WEB_SHARED_SCHEMA_NOT_MIGRATED。写操作只在实际发生变化时写审计事件
/// （collector_app_events，actor 为 operator:{操作人}）。加锁：绑定行或账号行 FOR UPDATE，与探测、领取（设备 → 绑定 → 账号）不冲突。
/// </summary>
public sealed partial class AndroidWebAdminStore
{
    private static readonly Regex PackagePattern = new(@"\A[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)+\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

    /// <summary>缺迁移 070 时全局接口的错误。</summary>
    internal static CollectorStoreException SharedSchemaMissing()
        => new("ANDROID_WEB_SHARED_SCHEMA_NOT_MIGRATED", "安卓网页共享绑定需要先执行迁移 070。", 503);

    private static CollectorStoreException BindingNotFound() => new("WEB_ANDROID_BINDING_NOT_FOUND", "找不到该网页绑定。", 404);

    private async Task<T> Global<T>(bool write, CancellationToken ct, Func<MySqlConnection, MySqlTransaction, Task<T>> operation)
    {
        try
        {
            await using var c = db.CreateConnection();
            await c.OpenAsync(ct);
            if (!await AndroidWebSharedSchema.IsMigratedAsync(c, null, ct)) throw SharedSchemaMissing();
            await using var tx = await c.BeginTransactionAsync(write ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead, ct);
            var result = await operation(c, tx);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054) { throw SharedSchemaMissing(); }
    }

    private sealed record Summary(List<AppIgnoredDevice>? IgnoredDevices, List<AndroidWebIgnoredSiteView>? IgnoredSites);

    /// <summary>
    /// 全局绑定矩阵：全部未吊销凭证的终端（含停用的，状态照实返回）× 模拟器 × 7 个平台，含阶段、验证进度和空格子原因。
    /// 只跑 App 的终端或旧采集端也列出，没有绑定的格子显示 collector_outdated 等原因。
    /// </summary>
    public Task<AndroidWebMatrix> Matrix(CancellationToken ct) => Global(false, ct, async (c, tx) =>
    {
        var fresh = await Freshness(c, tx, ct);
        var stale = (await CollectorRuntimeSettingsStore.CurrentAsync(db, c, tx, ct))
            .TerminalStaleSeconds(appChannel?.Value.TerminalStaleSeconds ?? AppChannelOptions.DefaultTerminalStaleSeconds);
        var now = Utc((await QuerySingleAsync(c, tx, "SELECT UTC_TIMESTAMP(6);", ct))![0])!.Value;
        var nodes = await QueryRowsAsync(c, tx, $"""
            SELECT n.node_id,COALESCE(n.display_name,''),n.status,n.last_seen_at,
              (n.last_seen_at>=UTC_TIMESTAMP(6)-INTERVAL @stale SECOND) IS TRUE,COALESCE(n.web_protocol,''),
              COALESCE(CAST(n.web_report_summary AS CHAR),'')
            FROM collector_app_nodes n WHERE n.credential_revoked_at IS NULL ORDER BY n.node_id;
            """, ct, ("@stale", stale));
        // 设备行与终端视图的设备数同一口径（App 绑定的设备 ∪ 设备行），再并上网页绑定的设备；比较与去重按列的排序规则。
        var devices = (await QueryRowsAsync(c, tx, $"""
            SELECT r.node_id,r.device_id,
              (d.online AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL @device SECOND AND (d.detail_state IS NULL OR d.detail_state='ready')) IS TRUE,
              COALESCE(d.detail_state,''),d.last_reported_at
            FROM ({AppAdminSql.RegisteredDevices} UNION SELECT node_id,device_id FROM collector_android_web_bindings) r
            JOIN collector_app_nodes n ON n.node_id=r.node_id
            LEFT JOIN collector_app_devices d ON d.node_id=r.node_id AND d.device_id=r.device_id
            WHERE n.credential_revoked_at IS NULL
            ORDER BY r.node_id,r.device_id;
            """, ct, ("@device", fresh.DeviceSeconds))).ToLookup(r => r[0], StringComparer.Ordinal);
        var bindings = (await QueryRowsAsync(c, tx, """
            SELECT BIN_TO_UUID(b.id),b.node_id,b.device_id,b.platform_code,b.enabled,b.approved_at IS NOT NULL,b.shared,
              COALESCE(BIN_TO_UUID(b.site_id),''),b.source,BIN_TO_UUID(w.id),w.label,w.status,
              (w.status='cooling' AND w.cooldown_until<=UTC_TIMESTAMP(6)) IS TRUE,
              b.browser_package,COALESCE(b.browser_version,''),b.contract_version,b.contract_reviewed_at,
              (b.contract_reviewed_at IS NOT NULL AND b.contract_reviewed_at<=UTC_TIMESTAMP(6)),
              b.session_state,b.observed_at,(b.observed_at>=UTC_TIMESTAMP(6)-INTERVAL @probe SECOND) IS TRUE,
              b.qualified_at,COALESCE(b.verify_source_status,''),b.declared_at,b.undeclared_at,b.last_success_at,
              NULLIF(GREATEST(COALESCE(b.cooldown_until,'1000-01-01'),COALESCE(w.cooldown_until,'1000-01-01')),'1000-01-01'),
              (b.cooldown_until>UTC_TIMESTAMP(6)) IS TRUE,ci.paused_at IS NOT NULL,b.verify_attempts,b.verify_failed_at,
              COALESCE(b.verify_failed_stage,''),b.verify_next_at,
              EXISTS (SELECT 1 FROM collector_tasks t WHERE t.required_web_executor='android_browser'
                AND t.status IN ('pending','retryable_failed','leased','collecting') AND t.web_target_binding_id=b.id),
              (n.status='active' AND d.online AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL @device SECOND
                AND (d.detail_state IS NULL OR d.detail_state='ready')) IS TRUE
            FROM collector_android_web_bindings b
            JOIN collector_android_web_accounts w ON w.id=b.account_id
            JOIN collector_app_nodes n ON n.node_id=b.node_id
            JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            LEFT JOIN collector_android_web_circuits ci ON ci.platform_code=b.platform_code
            ORDER BY b.node_id,b.device_id,b.platform_code;
            """, ct, ("@probe", fresh.ProbeSeconds), ("@device", fresh.DeviceSeconds)))
            .ToDictionary(r => (r[1], r[2], r[3]), BindingView);

        var terminals = new List<AndroidWebTerminalRow>();
        foreach (var n in nodes)
        {
            var online = Flag(n[4]);
            int? protocol = n[5].Length == 0 ? null : int.Parse(n[5], CultureInfo.InvariantCulture);
            var summary = n[6].Length == 0 ? null : JsonSerializer.Deserialize<Summary>(n[6], SummaryJson);
            var ignoredDevices = summary?.IgnoredDevices ?? [];
            var ignoredSites = summary?.IgnoredSites ?? [];
            var rows = devices[n[0]].Select(d => (Id: d[1], Registered: true, Online: Flag(d[2]), Detail: d[3].Length == 0 ? null : d[3], At: Utc(d[4]))).ToList();
            // 超出终端设备配额、没有登记的模拟器也列出来，格子显示 device_over_quota。
            foreach (var device in ignoredDevices.Where(d => d.Code == AppPoolRules.DeviceLimitExceededCode && d.DeviceId is not null))
                if (!rows.Any(r => string.Equals(r.Id, device.DeviceId, StringComparison.OrdinalIgnoreCase)))
                    rows.Add((device.DeviceId!, false, false, null, null));
            var deviceRows = rows.Select(device => new AndroidWebDeviceRow(device.Id, device.Registered, device.Online, device.Detail, device.At,
                Codes.Select(code =>
                {
                    if (bindings.TryGetValue((n[0], device.Id, code), out var binding)) return new AndroidWebMatrixCell(code, binding, null, null);
                    var ignored = device.Registered
                        ? ignoredSites.FirstOrDefault(s => s.DeviceId == device.Id && s.PlatformCode == code)?.Reason
                        : "device_over_quota";
                    return new AndroidWebMatrixCell(code, null, AndroidWebBindingStages.EmptyReason(online, protocol, ignored), ignored);
                }).ToArray())).ToArray();
            terminals.Add(new(n[0], n[1].Length == 0 ? null : n[1], n[2], online, Utc(n[3]), protocol, deviceRows, ignoredDevices, ignoredSites));
        }
        return new AndroidWebMatrix(now, Codes, terminals);
    });

    private static AndroidWebGlobalBinding BindingView(string[] r)
    {
        var stage = AndroidWebBindingStages.Derive(new(Flag(r[5]), Flag(r[4]), Flag(r[28]), r[24].Length == 0, Flag(r[34]), r[18],
            Flag(r[17]), Flag(r[27]), Flag(r[20]), r[11], Flag(r[12]), r[21].Length > 0));
        var verify = stage == "verifying"
            ? new AndroidWebVerifyProgress(int.Parse(r[29], CultureInfo.InvariantCulture), Flag(r[33]), r[31].Length == 0 ? null : r[31], Utc(r[30]), Utc(r[32]))
            : null;
        return new(Guid.Parse(r[0]), stage, Flag(r[4]), Flag(r[5]), Flag(r[6]), Guid.TryParse(r[7], out var site) ? site : null, r[8],
            Guid.Parse(r[9]), r[10], r[11], r[13], r[14].Length == 0 ? null : r[14], r[15], Utc(r[16]), r[18], Utc(r[19]), Utc(r[21]),
            r[22].Length == 0 ? null : r[22], Utc(r[23]), Utc(r[24]), Utc(r[25]), Utc(r[26]), verify);
    }

    /// <summary>
    /// 暂停或恢复绑定；对待批准的绑定，启用即批准。批准写 web_binding_approved，暂停写 web_binding_paused，
    /// 恢复写 web_binding_resumed（恢复后需要一次新的探测才能派单，身份不符保持）。状态没有变化时不写事件。
    /// </summary>
    public Task<AndroidWebBindingChange> SetBindingEnabled(Guid id, bool enabled, Guid? operatorId, CancellationToken ct)
        => Global(true, ct, async (c, tx) =>
        {
            var row = await QuerySingleAsync(c, tx, """
                SELECT enabled,approved_at IS NOT NULL,node_id,platform_code FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@id) FOR UPDATE;
                """, ct, ("@id", id.ToString())) ?? throw BindingNotFound();
            var (wasEnabled, approved) = (Flag(row[0]), Flag(row[1]));
            string? kind = null;
            if (enabled && !approved)
            {
                await ExecuteAsync(c, tx, "UPDATE collector_android_web_bindings SET enabled=TRUE,approved_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);",
                    ct, ("@id", id.ToString()));
                kind = "web_binding_approved";
            }
            else if (enabled && !wasEnabled)
            {
                await ExecuteAsync(c, tx, """
                    UPDATE collector_android_web_bindings SET enabled=TRUE,observed_at=NULL,
                      session_state=IF(session_state='identity_mismatch',session_state,'unverified') WHERE id=UUID_TO_BIN(@id);
                    """, ct, ("@id", id.ToString()));
                kind = "web_binding_resumed";
            }
            else if (!enabled && wasEnabled)
            {
                await ExecuteAsync(c, tx, "UPDATE collector_android_web_bindings SET enabled=FALSE WHERE id=UUID_TO_BIN(@id);", ct, ("@id", id.ToString()));
                kind = "web_binding_paused";
            }
            if (kind is not null)
                await AppCollectorPoolStore.InsertEventAsync(c, tx, new AppCollectorPoolStore.AppEvent(kind, OperatorActor(operatorId), row[2], id, row[3]), ct);
            return new AndroidWebBindingChange(id, kind is null ? wasEnabled : enabled, approved || kind == "web_binding_approved", kind is not null);
        });

    /// <summary>
    /// 确认身份并重新验证，或立即重试验证。身份不符时解除它（写 web_identity_confirmed）：请求里的包名，或终端最近一次心跳声明的包名，
    /// 成为新的身份基准，需要一次新的探测；否则写 web_binding_reverify_requested。两种情况都清空验证、验证起点改为现在、退避归零，
    /// 由自动验证重新建题。有在途验证题时 409；不是身份不符的存量（非共享）绑定不能自动验证，409。
    /// </summary>
    public Task<AndroidWebBindingChange> Reverify(Guid id, AndroidWebReverifyRequest? request, Guid? operatorId, CancellationToken ct)
        => Global(true, ct, async (c, tx) =>
        {
            var package = request?.BrowserPackage?.Trim();
            if (package is { Length: 0 }) package = null;
            if (package is not null && (package.Length > 160 || !PackagePattern.IsMatch(package)))
                throw Invalid("浏览器包名无效。");
            var row = await QuerySingleAsync(c, tx, """
                SELECT node_id,platform_code,session_state,browser_package,shared,enabled,approved_at IS NOT NULL,qualified_at IS NOT NULL,verify_attempts
                FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@id) FOR UPDATE;
                """, ct, ("@id", id.ToString())) ?? throw BindingNotFound();
            var mismatch = row[2] == "identity_mismatch";
            if (!mismatch && !Flag(row[4]))
                throw new CollectorStoreException("WEB_ANDROID_REVERIFY_UNSUPPORTED", "存量绑定要等采集终端升级并上报后才能自动验证。", 409);
            if (await QuerySingleAsync(c, tx, """
                SELECT 1 FROM collector_tasks WHERE required_web_executor='android_browser' AND web_target_binding_id=UUID_TO_BIN(@id)
                  AND status IN ('pending','retryable_failed','leased','collecting') LIMIT 1;
                """, ct, ("@id", id.ToString())) is not null)
                throw new CollectorStoreException("WEB_ANDROID_VERIFICATION_IN_FLIGHT", "该绑定有进行中的验证题，请等它结束后再试。", 409);
            if (mismatch && package is null)
                package = await AndroidWebNodeStore.LastDeclaredPackageAsync(c, tx, id, ct);
            // 存量绑定只解除身份不符，保留验证（旧采集端无法自动验证）。
            var reset = Flag(row[4]);
            await ExecuteAsync(c, tx, """
                UPDATE collector_android_web_bindings SET browser_package=COALESCE(@package,browser_package),
                  session_state=IF(@mismatch,'unverified',session_state),observed_at=IF(@mismatch,NULL,observed_at),
                  qualified_at=IF(@reset,NULL,qualified_at),qualified_short_check_id=IF(@reset,NULL,qualified_short_check_id),
                  qualified_business_check_id=IF(@reset,NULL,qualified_business_check_id),
                  validation_since=IF(@reset OR @mismatch,UTC_TIMESTAMP(6),validation_since),
                  verify_attempts=IF(@reset,0,verify_attempts),verify_next_at=IF(@reset,NULL,verify_next_at),
                  verify_failed_at=IF(@reset,NULL,verify_failed_at),verify_failed_stage=IF(@reset,NULL,verify_failed_stage),
                  verify_source_status=IF(@reset,NULL,verify_source_status)
                WHERE id=UUID_TO_BIN(@id);
                """, ct, ("@id", id.ToString()), ("@package", package), ("@mismatch", mismatch), ("@reset", reset));
            await AppCollectorPoolStore.InsertEventAsync(c, tx, new AppCollectorPoolStore.AppEvent(
                mismatch ? "web_identity_confirmed" : "web_binding_reverify_requested", OperatorActor(operatorId), row[0], id, row[1],
                Detail: new { packageChanged = package is not null && package != row[3], wasQualified = Flag(row[7]),
                    previousAttempts = int.Parse(row[8], CultureInfo.InvariantCulture) }), ct);
            return new AndroidWebBindingChange(id, Flag(row[5]), Flag(row[6]), true);
        });

    private const string AccountSelect = """
        SELECT BIN_TO_UUID(w.id),w.platform_code,w.label,w.status,w.status_changed_at,w.hourly_quota,w.daily_quota,w.min_interval_seconds,
          w.cooldown_until,w.last_leased_at,
          (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.account_id=w.id AND a.lease_started_at>UTC_TIMESTAMP(6)-INTERVAL 1 HOUR),
          (SELECT COUNT(*) FROM collector_android_web_attempts a WHERE a.account_id=w.id AND a.lease_started_at>UTC_TIMESTAMP(6)-INTERVAL 24 HOUR),
          (SELECT COUNT(*) FROM collector_android_web_bindings b WHERE b.account_id=w.id),w.created_by
        FROM collector_android_web_accounts w
        """;

    private static AndroidWebAccountView AccountView(string[] r) => new(Guid.Parse(r[0]), r[1], r[2], r[3], Utc(r[4])!.Value,
        int.Parse(r[5], CultureInfo.InvariantCulture), int.Parse(r[6], CultureInfo.InvariantCulture), int.Parse(r[7], CultureInfo.InvariantCulture),
        Utc(r[8]), Utc(r[9]), int.Parse(r[10], CultureInfo.InvariantCulture), int.Parse(r[11], CultureInfo.InvariantCulture),
        int.Parse(r[12], CultureInfo.InvariantCulture), r[13]);

    /// <summary>列出安卓网页账号，可按平台筛选；用量为各品牌合计。</summary>
    public Task<IReadOnlyList<AndroidWebAccountView>> Accounts(string? platform, CancellationToken ct)
    {
        if (platform is not null) CheckPlatform(platform);
        return Global<IReadOnlyList<AndroidWebAccountView>>(false, ct, async (c, tx) =>
            (await QueryRowsAsync(c, tx, AccountSelect + " WHERE (@p IS NULL OR w.platform_code=@p) ORDER BY w.platform_code,w.label;", ct, ("@p", platform)))
            .Select(AccountView).ToArray());
    }

    /// <summary>
    /// 停用 / 启用账号或修改配额。启用同时清除冷却和待人工验证；每小时 1–60、每 24 小时 1–1000 且不小于每小时、最小间隔 0–86400 秒。
    /// 有实际变化时写 web_account_changed。
    /// </summary>
    public Task<AndroidWebAccountView> UpdateAccount(Guid id, AndroidWebAccountUpdate? update, Guid? operatorId, CancellationToken ct)
    {
        if (update is null || update is { Status: null, HourlyQuota: null, DailyQuota: null, MinIntervalSeconds: null })
            throw AccountInvalid("至少提供一项要修改的内容。");
        if (update.Status is not (null or "active" or "disabled")) throw AccountInvalid("账号状态只能改为 active 或 disabled。");
        if (update.HourlyQuota is < 1 or > 60 || update.DailyQuota is < 1 or > 1000 || update.MinIntervalSeconds is < 0 or > 86400)
            throw AccountInvalid("每小时次数 1–60，每 24 小时次数 1–1000，最小间隔 0–86400 秒。");
        return Global(true, ct, async (c, tx) =>
        {
            var row = await QuerySingleAsync(c, tx, AccountSelect + " WHERE w.id=UUID_TO_BIN(@id) FOR UPDATE;", ct, ("@id", id.ToString()))
                ?? throw new CollectorStoreException("WEB_ANDROID_ACCOUNT_NOT_FOUND", "找不到该网页账号。", 404);
            var before = AccountView(row);
            var hourly = update.HourlyQuota ?? before.HourlyQuota;
            var daily = update.DailyQuota ?? before.DailyQuota;
            if (daily < hourly) throw AccountInvalid("每 24 小时次数不能小于每小时次数。");
            var status = update.Status ?? before.Status;
            var interval = update.MinIntervalSeconds ?? before.MinIntervalSeconds;
            var fields = new List<string>();
            if (status != before.Status) fields.Add("status");
            if (hourly != before.HourlyQuota) fields.Add("hourlyQuota");
            if (daily != before.DailyQuota) fields.Add("dailyQuota");
            if (interval != before.MinIntervalSeconds) fields.Add("minIntervalSeconds");
            if (fields.Count == 0) return before;
            // MySQL 单表 UPDATE 按从左到右赋值，后面的表达式读到的是已改过的列：status_changed_at 必须在 status 之前比较。
            await ExecuteAsync(c, tx, """
                UPDATE collector_android_web_accounts SET status_changed_at=IF(@status<>status,UTC_TIMESTAMP(6),status_changed_at),status=@status,
                  cooldown_until=IF(@status='active',NULL,cooldown_until),hourly_quota=@hourly,daily_quota=@daily,min_interval_seconds=@interval,
                  updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
                """, ct, ("@id", id.ToString()), ("@status", status), ("@hourly", hourly), ("@daily", daily), ("@interval", interval));
            await AppCollectorPoolStore.InsertEventAsync(c, tx, new AppCollectorPoolStore.AppEvent("web_account_changed", OperatorActor(operatorId),
                PlatformCode: before.PlatformCode, Detail: new { accountId = id, fields, fromStatus = before.Status, toStatus = status,
                    hourlyQuota = hourly, dailyQuota = daily, minIntervalSeconds = interval }), ct);
            return AccountView((await QuerySingleAsync(c, tx, AccountSelect + " WHERE w.id=UUID_TO_BIN(@id);", ct, ("@id", id.ToString())))!);
        });
    }

    private static CollectorStoreException AccountInvalid(string message) => new("INVALID_WEB_ANDROID_ACCOUNT", message, 400);

    /// <summary>全局近十四天实绩，按终端、设备和平台；验证题（系统租户）单列，不计入正式任务的发送和入库。</summary>
    public Task<IReadOnlyList<AndroidWebDeviceMetrics>> GlobalMetrics(CancellationToken ct)
        => Global<IReadOnlyList<AndroidWebDeviceMetrics>>(false, ct, async (c, tx) =>
            (await QueryRowsAsync(c, tx, """
                SELECT a.node_id,a.device_id,t.platform_code,
                  COALESCE(SUM(t.tenant_id<>UUID_TO_BIN(@sys)),0),
                  COALESCE(SUM(t.tenant_id<>UUID_TO_BIN(@sys) AND a.sent_at IS NOT NULL),0),
                  COALESCE(SUM(t.tenant_id<>UUID_TO_BIN(@sys) AND a.result_disposition IN ('accepted','review_required')),0),
                  COALESCE(SUM(t.tenant_id<>UUID_TO_BIN(@sys) AND a.failure_code<=>'login_required'),0),
                  COALESCE(SUM(t.tenant_id<>UUID_TO_BIN(@sys) AND a.failure_code<=>'challenge_required'),0),
                  COALESCE(SUM(t.tenant_id=UUID_TO_BIN(@sys)),0),
                  COALESCE(SUM(t.tenant_id=UUID_TO_BIN(@sys) AND a.result_disposition='accepted'),0)
                FROM collector_android_web_attempts a JOIN collector_tasks t ON t.id=a.task_id
                WHERE a.lease_started_at>=UTC_TIMESTAMP(6)-INTERVAL 14 DAY
                GROUP BY a.node_id,a.device_id,t.platform_code ORDER BY a.node_id,a.device_id,t.platform_code;
                """, ct, ("@sys", CollectorVerificationDefinition.TenantId.ToString())))
            .Select(r => new AndroidWebDeviceMetrics(r[0], r[1], r[2], Int(r[3]), Int(r[4]), Int(r[5]), Int(r[6]), Int(r[7]), Int(r[8]), Int(r[9])))
            .ToArray());

    private static int Int(string value) => (int)decimal.Parse(value, CultureInfo.InvariantCulture);
}
