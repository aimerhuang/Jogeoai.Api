using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>以数据库事务协调安卓浏览器的账号、设备、题文快照与发送边界。</summary>
/// <remarks>
/// 迁移 070 之后账号一律读全局账号表（不论开关）；开关 AndroidWeb:SharedBindings:Enabled 只决定派单资格（共享 / 按原品牌）、
/// 心跳的网站登记、熔断口径和账号自动恢复。<paramref name="appChannel"/> 提供自动批准开关 AppChannel:AutoApproveBindings。
/// </remarks>
public sealed partial class AndroidWebNodeStore(MySqlDatabase database, IOptions<AndroidWebQueueOptions> options,
    IOptions<AppChannelOptions>? appChannel = null) : IAndroidWebNodeStore
{
    /// <summary>服务端支持的网页协议版本（共享口径）；未迁移 070 或开关关闭时响应 1。</summary>
    internal const int WebProtocol = 2;
    // Placeholder sent by Windows nodes that failed before identifying the emulator.
    internal const string UnidentifiedBrowserVersion = "unknown";
    // page_unreadable：本次读页失败（design 4.2），不可派单，但不清空验证。
    private static readonly string[] Health = ["ready", "login_required", "challenge_required", "rate_limited", "contract_invalid", "device_offline",
        "identity_mismatch", "page_unreadable"];
    // Fresh: the thresholds GetBinding read for this transaction; later checks of the same transaction reuse them.
    // SharedMode：本事务使用共享口径（迁移 070 且开关开启），由 GetBinding 判定一次，同一事务的后续步骤沿用。
    // Tenant / Site：绑定的原品牌；终端上报的共享绑定没有原品牌，为 Guid.Empty（只会出现在共享口径下）。
    // Shared：绑定的 shared 列（上线前的口径恒为 false）；Qualified：qualified_at 非空。
    // Migrated：已执行 070，账号在全局账号表（与开关无关）。Pending：共享口径下待批准（approved_at 为空），探测只记录状态、不影响账号和熔断。
    private sealed record Binding(Guid Id, Guid Tenant, Guid Site, string Node, string Device, string Platform,
        string Package, Guid Account, string Contract, bool Enabled, bool Ready, string SessionState, AndroidWebFreshness Fresh,
        bool SharedMode = false, bool Shared = false, bool Qualified = false, bool Migrated = false, bool Pending = false);
    private static CollectorStoreException Invalid(string msg) => new("INVALID_ANDROID_WEB_REQUEST", msg, 400);
    private static CollectorStoreException Forbidden() => new("WEB_BINDING_FORBIDDEN", "网页绑定不存在或不属于当前节点及设备。", 403);
    private static CollectorStoreException Stale() => new("STALE_LEASE", "网页租约已经失效。", 409);
    private static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    private static Guid Uuid(string value) => Guid.Parse(value);
    private async Task<T> Transaction<T>(Func<MySqlConnection, MySqlTransaction, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var c = database.CreateConnection();
            await c.OpenAsync(ct);
            await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            try
            {
                var result = await work(c, t, ct);
                await t.CommitAsync(ct);
                return result;
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.LockDeadlock && attempt < 3) { }
            catch (MySqlException ex) when (ex.Number is 1146 or 1054)
            {
                throw new CollectorStoreException("ANDROID_WEB_SCHEMA_NOT_MIGRATED", "安卓网页控制面需要先执行迁移 066 和 067。", 503);
            }
        }
    }
    // Migrations are forward-only while a process runs (rolling back 067 requires the old build or a restart), so only a
    // positive probe is cached; an unmigrated database is re-probed until 067 is applied.
    private static readonly ConcurrentDictionary<string, bool> Migrated = new(StringComparer.Ordinal);

    internal static async Task<bool> Installed(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (Migrated.ContainsKey(key)) return true;
        var installed = await QuerySingleAsync(c, t,
            "SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='collector_android_web_attempts';", ct) is not null;
        if (installed) Migrated.TryAdd(key, true);
        return installed;
    }

    internal static Task<string[]?> LockDevice(MySqlConnection c, MySqlTransaction t, string node, string device, CancellationToken ct) =>
        QuerySingleAsync(c, t, "SELECT device_id FROM collector_app_devices WHERE node_id=@n AND device_id=@d FOR UPDATE;", ct, ("@n", node), ("@d", device));

    // Called by native and browser paths under the same physical device row lock.
    // Unconfirmed sends stay exclusive until the execution limit, even if a short heartbeat expires.
    internal static async Task<double> BrowserBusySeconds(MySqlConnection c, MySqlTransaction t, string node, string device, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, t, """
            SELECT COALESCE(MAX(TIMESTAMPDIFF(MICROSECOND,UTC_TIMESTAMP(6),
                CASE WHEN a.ended_at IS NULL THEN a.execution_deadline_at
                     WHEN a.intent_at IS NOT NULL THEN a.ended_at + INTERVAL 100 SECOND END))/1000000,0)
            FROM collector_android_web_attempts a WHERE a.node_id=@n AND a.device_id=@d
              AND (a.ended_at IS NULL OR a.ended_at>=UTC_TIMESTAMP(6)-INTERVAL 100 SECOND);
            """, ct, ("@n", node), ("@d", device));
        return CollectorSessionDispatch.ParseDouble(row![0]);
    }

    /// <summary>
    /// 设备与探测的新鲜度阈值，由运行参数（迁移 068，进程内缓存 30 秒）推算；默认参数或未迁移时两者都是 300 秒。
    /// 缓存过期时用当前连接读取，不加锁。
    /// </summary>
    private async Task<AndroidWebFreshness> Freshness(MySqlConnection c, MySqlTransaction t, CancellationToken ct)
        => (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, t, ct)).WebFreshness;

    private async Task<Binding> GetBinding(MySqlConnection c, MySqlTransaction t, string node, Guid id, string device, CancellationToken ct)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(device) || device.Length > 128) throw Forbidden();
        var fresh = await Freshness(c, t, ct);
        var migrated = await AndroidWebSharedSchema.IsMigratedAsync(c, t, ct);
        var shared = migrated && (options.Value.SharedBindings?.Enabled ?? true);
        if (await LockDevice(c, t, node, device, ct) is null) throw Forbidden();
        // Ready: the device row is compared with the device freshness (heartbeat), the binding probe with the probe freshness.
        // 共享口径另要求绑定已批准、未撤回声明；上线前的口径看不到没有原品牌的共享绑定。
        var row = await QuerySingleAsync(c, t, $"""
            SELECT COALESCE(BIN_TO_UUID(b.tenant_id),''),COALESCE(BIN_TO_UUID(b.site_id),''),b.device_id,b.platform_code,b.browser_package,BIN_TO_UUID(b.account_id),
                b.contract_version,b.enabled,
                (d.online=1 AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND AND (d.detail_state IS NULL OR d.detail_state='ready')
                 AND b.session_state='ready' AND b.observed_at>=UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND
                 AND b.contract_reviewed_at<=UTC_TIMESTAMP(6)
                 AND (b.cooldown_until IS NULL OR b.cooldown_until<=UTC_TIMESTAMP(6))
                 {(shared ? "AND b.approved_at IS NOT NULL AND b.undeclared_at IS NULL" : "")}) IS TRUE,b.session_state,
                {(shared ? "b.shared" : "FALSE")},b.qualified_at IS NOT NULL,{(shared ? "b.approved_at IS NULL" : "FALSE")}
            FROM collector_android_web_bindings b JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            JOIN collector_app_nodes n ON n.node_id=b.node_id
            WHERE b.id=UUID_TO_BIN(@b) AND b.node_id=@n AND b.device_id=@d AND n.status='active'
              {(shared ? "" : "AND b.tenant_id IS NOT NULL")} FOR UPDATE;
            """, ct, ("@b", id.ToString()), ("@n", node), ("@d", device),
            ("@device_fresh", fresh.DeviceSeconds), ("@probe_fresh", fresh.ProbeSeconds));
        if (row is null || !string.Equals(row[2], device, StringComparison.Ordinal)) throw Forbidden();
        return new(id, Guid.TryParse(row[0], out var tenant) ? tenant : Guid.Empty, Guid.TryParse(row[1], out var site) ? site : Guid.Empty,
            node, device, row[3], row[4], Uuid(row[5]), row[6],
            CollectorSessionDispatch.ParseBool(row[7]), CollectorSessionDispatch.ParseBool(row[8]), row[9], fresh,
            shared, CollectorSessionDispatch.ParseBool(row[10]), CollectorSessionDispatch.ParseBool(row[11]), migrated,
            CollectorSessionDispatch.ParseBool(row[12]));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<AndroidWebNodeBinding>> BindingsAsync(string node, CancellationToken ct) => Transaction<IReadOnlyList<AndroidWebNodeBinding>>(async (c, t, token) =>
    {
        // Paused bindings stay listed: the node still has to finish or hand back a task it already holds.
        // 共享口径：不列已撤回声明的绑定；共享绑定不带租户和品牌（它们服务所有品牌），存量绑定照旧带原品牌。
        // 上线前的口径：只列有原品牌的绑定，形态与迁移 070 之前相同。
        var shared = await AndroidWebSharedSchema.SharedModeAsync(options.Value, c, t, token);
        var rows = await QueryRowsAsync(c, t, shared ? """
            SELECT BIN_TO_UUID(id),IF(shared,'',BIN_TO_UUID(tenant_id)),IF(shared,'',BIN_TO_UUID(site_id)),device_id,platform_code,
              browser_package,contract_version,enabled
            FROM collector_android_web_bindings WHERE node_id=@n AND undeclared_at IS NULL
            ORDER BY device_id,platform_code,id;
            """ : """
            SELECT BIN_TO_UUID(id),BIN_TO_UUID(tenant_id),BIN_TO_UUID(site_id),device_id,platform_code,browser_package,contract_version,enabled
            FROM collector_android_web_bindings WHERE node_id=@n AND tenant_id IS NOT NULL AND site_id IS NOT NULL
            ORDER BY device_id,platform_code,id;
            """, token, ("@n", node));
        return rows.Select(r => new AndroidWebNodeBinding(Uuid(r[0]), Guid.TryParse(r[1], out var tenant) ? tenant : null,
            Guid.TryParse(r[2], out var site) ? site : null, r[3], r[4], r[5], r[6],
            CollectorSessionDispatch.ParseBool(r[7]))).ToArray();
    }, ct);

    /// <inheritdoc/>
    public Task<string> ProbeAsync(string node, AndroidWebProbe probe, CancellationToken ct) => Transaction(async (c, t, token) =>
    {
        if (!Health.Contains(probe.State) || string.IsNullOrWhiteSpace(probe.BrowserVersion) || probe.BrowserVersion.Length > 128)
            throw Invalid("探测状态或浏览器版本无效。");
        var b = await GetBinding(c, t, node, probe.BindingId, probe.DeviceId, token);
        if (b.Platform != probe.PlatformCode) throw Forbidden();
        // 待批准的绑定照常记录探测（页面显示用），不影响账号和熔断；暂停的绑定不记录。
        if (!b.Enabled && !b.Pending) return "paused";
        // identity_mismatch 粘滞（design 4.1）：只有管理员确认身份后才解除，探测和心跳都不能解除。
        if (b.SessionState == "identity_mismatch" && probe.State != "identity_mismatch") return "operator_required";
        var state = b.Package != probe.BrowserPackage ? "identity_mismatch" : b.Contract != probe.ContractVersion ? "contract_invalid" : probe.State;
        // The acceptance window of a probe timestamp follows the probe freshness (web probe interval), not the device one.
        var admissible = await QuerySingleAsync(c, t, """
            SELECT ( @obs BETWEEN UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND AND UTC_TIMESTAMP(6)+INTERVAL 5 SECOND
                       AND (observed_at IS NULL OR @obs>observed_at)) IS TRUE
            FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b);
            """, token, ("@obs", probe.ObservedAt.UtcDateTime), ("@b", b.Id.ToString()),
            ("@probe_fresh", b.Fresh.ProbeSeconds));
        if (!CollectorSessionDispatch.ParseBool(admissible![0])) return "stale";
        // A probe establishes physical liveness only after the approved instance and package have matched.
        // A newer native observation always wins; a conflicting identity must never turn another device online.
        // The placeholder version means the node never identified the emulator: it can still report it offline,
        // but cannot prove it online or replace the recorded browser version.
        var identified = probe.BrowserVersion != UnidentifiedBrowserVersion;
        if (state != "identity_mismatch" && b.Package == probe.BrowserPackage && (identified || state == "device_offline"))
            await ExecuteAsync(c, t, """
                UPDATE collector_app_devices SET status_changed_at=IF(online<>@online,@obs,status_changed_at),
                  detail_changed_at=IF(NOT(detail_state<=>@detail),@obs,detail_changed_at),online=@online,detail_state=@detail,
                  last_reported_at=@obs,updated_at=UTC_TIMESTAMP(6)
                WHERE node_id=@node AND device_id=@device AND (last_reported_at IS NULL OR last_reported_at<=@obs);
                """, token, ("@obs", probe.ObservedAt.UtcDateTime), ("@node", b.Node), ("@device", b.Device),
                ("@online", state != "device_offline"), ("@detail", state == "device_offline" ? "not_running" : "ready"));
        await ReportHealth(c, t, b, state, false, token);
        await ExecuteAsync(c, t, "UPDATE collector_android_web_bindings SET observed_at=@obs,browser_version=IF(@identified,@v,browser_version) WHERE id=UUID_TO_BIN(@b);",
            token, ("@obs", probe.ObservedAt.UtcDateTime), ("@v", probe.BrowserVersion), ("@identified", identified), ("@b", b.Id.ToString()));
        // 账号自动恢复（design 4.4）：待人工验证的账号，名下任一启用的绑定报来晚于状态变化时间的 ready，改回 active。
        if (b.SharedMode && b.Enabled && state == "ready")
            await AndroidWebAccounts.RecoverAsync(c, t, b.Node, b.Id, b.Account, b.Platform, probe.ObservedAt, token);
        return "accepted";
    }, ct);

    // fromTask：失败来自任务执行中的上报（/fail），而不是周期探测。
    private static async Task ReportHealth(MySqlConnection c, MySqlTransaction t, Binding b, string state, bool fromTask, CancellationToken ct)
    {
        if (!b.Enabled && !b.Pending) return;
        bool sensitive = state is "challenge_required" or "login_required";
        // page_unreadable 不清空验证：读页失败不是契约不符（design 4.2）。
        bool invalidate = sensitive || state is "identity_mismatch" or "contract_invalid";
        var cooldown = !b.Enabled ? null : b.Migrated
            ? await AndroidWebAccounts.ApplyHealthAsync(c, t, b.Node, b.Id, b.Account, b.Platform, state, ct)
            : await ApplyAccountHealth(c, t, b, state, ct);
        if (!b.SharedMode)
        {
            await LegacyCircuit(c, t, b, state, sensitive, invalidate, cooldown, ct);
            return;
        }
        // 熔断只计「会话掉线」（design 4.3）：这次状态变化之前已验证的绑定掉线，或任务执行中报来的失败。
        // 从未验证过的绑定（例如新终端上没登录的网站）报 login_required 只更新状态，不计入。
        bool loss = b.Enabled && sensitive && (b.Qualified || fromTask);
        if (loss)
            await QuerySingleAsync(c, t, "SELECT platform_code FROM collector_android_web_circuits WHERE platform_code=@p FOR UPDATE;", ct, ("@p", b.Platform));
        // 已验证的绑定被清空验证（需登录、需人工验证、身份不符、契约不符）：验证时间起点重置、验证进度归零，
        // 恢复 ready 后进入待验证，由自动验证再验一次（design 第 13 节「登录恢复后重新验证一次」）。
        bool requalify = invalidate && b.Qualified;
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_bindings SET
                validation_since=IF(@requalify OR (@invalid AND session_state<>@s),UTC_TIMESTAMP(6),validation_since),
                qualified_at=IF(@invalid,NULL,qualified_at),
                qualified_short_check_id=IF(@invalid,NULL,qualified_short_check_id),
                qualified_business_check_id=IF(@invalid,NULL,qualified_business_check_id),
                verify_attempts=IF(@requalify,0,verify_attempts),verify_next_at=IF(@requalify,NULL,verify_next_at),
                verify_failed_at=IF(@requalify,NULL,verify_failed_at),verify_failed_stage=IF(@requalify,NULL,verify_failed_stage),
                verify_source_status=IF(@requalify,NULL,verify_source_status),
                cooldown_until=COALESCE(@until,cooldown_until),
                last_challenge_at=IF(@sensitive,UTC_TIMESTAMP(6),last_challenge_at),
                last_session_loss_at=IF(@loss,UTC_TIMESTAMP(6),last_session_loss_at),session_state=@s
            WHERE id=UUID_TO_BIN(@b);
            """, ct, ("@b", b.Id.ToString()), ("@s", state), ("@invalid", invalidate), ("@until", cooldown?.UtcDateTime),
            ("@sensitive", sensitive), ("@loss", loss), ("@requalify", requalify));
        // 60 分钟内（且晚于管理员上次恢复）有 2 个不同账号的会话掉线即暂停平台；同一账号登在多台设备上一起掉线只算一个。恢复仍由管理员确认。
        if (loss)
            await ExecuteAsync(c, t, """
                UPDATE collector_android_web_circuits circuit SET paused_at=UTC_TIMESTAMP(6)
                WHERE platform_code=@p AND paused_at IS NULL AND
                   (SELECT COUNT(DISTINCT b.account_id) FROM collector_android_web_bindings b WHERE b.platform_code=@p
                    AND b.last_session_loss_at>=UTC_TIMESTAMP(6)-INTERVAL 60 MINUTE
                    AND (circuit.last_reset_at IS NULL OR b.last_session_loss_at>circuit.last_reset_at))>=2;
                """, ct, ("@p", b.Platform));
    }

    // 上线前的口径（缺 070 或开关关闭）：与迁移 070 之前相同，按 60 分钟内不同绑定数计。
    private static async Task LegacyCircuit(MySqlConnection c, MySqlTransaction t, Binding b, string state, bool sensitive, bool invalidate,
        DateTimeOffset? cooldown, CancellationToken ct)
    {
        if (sensitive)
            await QuerySingleAsync(c, t, "SELECT platform_code FROM collector_android_web_circuits WHERE platform_code=@p FOR UPDATE;", ct, ("@p", b.Platform));
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_bindings SET
                validation_since=IF(@invalid AND session_state<>@s,UTC_TIMESTAMP(6),validation_since),
                qualified_at=IF(@invalid,NULL,qualified_at),
                qualified_short_check_id=IF(@invalid,NULL,qualified_short_check_id),
                qualified_business_check_id=IF(@invalid,NULL,qualified_business_check_id),
                cooldown_until=COALESCE(@until,cooldown_until),
                last_challenge_at=IF(@sensitive,UTC_TIMESTAMP(6),last_challenge_at),session_state=@s
            WHERE id=UUID_TO_BIN(@b);
            """, ct, ("@b", b.Id.ToString()), ("@s", state), ("@invalid", invalidate), ("@until", cooldown?.UtcDateTime), ("@sensitive", sensitive));
        if (sensitive)
            await ExecuteAsync(c, t, """
                UPDATE collector_android_web_circuits circuit SET paused_at=UTC_TIMESTAMP(6)
                WHERE platform_code=@p AND paused_at IS NULL AND
                   (SELECT COUNT(DISTINCT b.id) FROM collector_android_web_bindings b WHERE b.platform_code=@p
                    AND b.last_challenge_at>=UTC_TIMESTAMP(6)-INTERVAL 60 MINUTE
                    AND (circuit.last_reset_at IS NULL OR b.last_challenge_at>circuit.last_reset_at))>=2;
                """, ct, ("@p", b.Platform));
    }
}
