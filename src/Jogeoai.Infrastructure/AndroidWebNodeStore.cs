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
public sealed partial class AndroidWebNodeStore(MySqlDatabase database, IOptions<AndroidWebQueueOptions> options) : IAndroidWebNodeStore
{
    // Placeholder sent by Windows nodes that failed before identifying the emulator.
    internal const string UnidentifiedBrowserVersion = "unknown";
    private static readonly string[] Health = ["ready", "login_required", "challenge_required", "rate_limited", "contract_invalid", "device_offline", "identity_mismatch"];
    // Fresh: the thresholds GetBinding read for this transaction; later checks of the same transaction reuse them.
    private sealed record Binding(Guid Id, Guid Tenant, Guid Site, string Node, string Device, string Platform,
        string Package, Guid Account, string Contract, bool Enabled, bool Ready, string SessionState, AndroidWebFreshness Fresh);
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
        if (await LockDevice(c, t, node, device, ct) is null) throw Forbidden();
        // Ready: the device row is compared with the device freshness (heartbeat), the binding probe with the probe freshness.
        var row = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(b.tenant_id),BIN_TO_UUID(b.site_id),b.device_id,b.platform_code,b.browser_package,BIN_TO_UUID(b.account_id),
                b.contract_version,b.enabled,
                (d.online=1 AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND AND (d.detail_state IS NULL OR d.detail_state='ready')
                 AND b.session_state='ready' AND b.observed_at>=UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND
                 AND b.contract_reviewed_at BETWEEN UTC_TIMESTAMP(6)-INTERVAL 7 DAY AND UTC_TIMESTAMP(6)
                 AND (b.cooldown_until IS NULL OR b.cooldown_until<=UTC_TIMESTAMP(6))) IS TRUE,b.session_state
            FROM collector_android_web_bindings b JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            JOIN collector_app_nodes n ON n.node_id=b.node_id
            WHERE b.id=UUID_TO_BIN(@b) AND b.node_id=@n AND b.device_id=@d AND n.status='active' FOR UPDATE;
            """, ct, ("@b", id.ToString()), ("@n", node), ("@d", device),
            ("@device_fresh", fresh.DeviceSeconds), ("@probe_fresh", fresh.ProbeSeconds));
        if (row is null || !string.Equals(row[2], device, StringComparison.Ordinal)) throw Forbidden();
        return new(id, Uuid(row[0]), Uuid(row[1]), node, device, row[3], row[4], Uuid(row[5]), row[6],
            CollectorSessionDispatch.ParseBool(row[7]), CollectorSessionDispatch.ParseBool(row[8]), row[9], fresh);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<AndroidWebNodeBinding>> BindingsAsync(string node, CancellationToken ct) => Transaction<IReadOnlyList<AndroidWebNodeBinding>>(async (c, t, token) =>
    {
        // Paused bindings stay listed: the node still has to finish or hand back a task it already holds.
        var rows = await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(id),BIN_TO_UUID(tenant_id),BIN_TO_UUID(site_id),device_id,platform_code,browser_package,contract_version,enabled
            FROM collector_android_web_bindings WHERE node_id=@n ORDER BY device_id,platform_code,id;
            """, token, ("@n", node));
        return rows.Select(r => new AndroidWebNodeBinding(Uuid(r[0]), Uuid(r[1]), Uuid(r[2]), r[3], r[4], r[5], r[6],
            CollectorSessionDispatch.ParseBool(r[7]))).ToArray();
    }, ct);

    /// <inheritdoc/>
    public Task<string> ProbeAsync(string node, AndroidWebProbe probe, CancellationToken ct) => Transaction(async (c, t, token) =>
    {
        if (!Health.Contains(probe.State) || string.IsNullOrWhiteSpace(probe.BrowserVersion) || probe.BrowserVersion.Length > 128)
            throw Invalid("探测状态或浏览器版本无效。");
        var b = await GetBinding(c, t, node, probe.BindingId, probe.DeviceId, token);
        if (b.Platform != probe.PlatformCode) throw Forbidden();
        if (!b.Enabled) return "paused";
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
        await ReportHealth(c, t, b, state, token);
        await ExecuteAsync(c, t, "UPDATE collector_android_web_bindings SET observed_at=@obs,browser_version=IF(@identified,@v,browser_version) WHERE id=UUID_TO_BIN(@b);",
            token, ("@obs", probe.ObservedAt.UtcDateTime), ("@v", probe.BrowserVersion), ("@identified", identified), ("@b", b.Id.ToString()));
        return "accepted";
    }, ct);

    private static async Task ReportHealth(MySqlConnection c, MySqlTransaction t, Binding b, string state, CancellationToken ct)
    {
        if (!b.Enabled) return;
        bool sensitive = state is "challenge_required" or "login_required";
        bool invalidate = sensitive || state is "identity_mismatch" or "contract_invalid";
        var cooldown = await ApplyAccountHealth(c, t, b, state, ct);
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
