using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页终端在心跳里声明的网站（design 第 3 节）：按设备 × 网站自动登记一条所有品牌共用的绑定。
/// 只在共享口径（迁移 070 且开关开启）、心跳协议 2 及以上时执行；一次心跳是该终端的全量声明。
/// 规则：
///   1. 设备必须在本次心跳里被接受（配额与 App 共用，同一 device_id 只算一台），否则它的网站记入 ignoredSites。
///   2. 平台必须是安卓网页支持的 7 个平台之一。
///   3. 账号：声明了代号就按 (平台, 代号) 找或建（代号不能以保留前缀 auto: 开头，否则该网站记 invalid_site）；没声明时新绑定用设备专属代号 auto:{终端 ID}/{设备}（超过 128 个字符时该网站记
///      invalid_device，不登记），已有绑定保持原账号。
///   4. 没有绑定 → 新建共享绑定（source = node）；自动批准开启时启用并批准，关闭时停用、待批准。
///   5. 已有绑定：浏览器包变了 → 不更新、置 identity_mismatch 等管理员确认（首次进入时清空验证并重置验证起点，报来的包名每变一次写一条事件）；账号或契约版本变了 → 更新并清空验证（契约版本变化时同时写复核时间）；
///      都没变 → 只刷新声明时间。存量绑定被声明后变为共享。上报不改已有绑定的 enabled 和 approved_at。
///   6. 本终端名下本次没有声明的绑定置 undeclared_at：不再出现在绑定列表里，不派单；之后重新声明且三项未变时验证结果保留。
/// 加锁顺序：终端行 → 设备行 → 绑定行 → 账号行，与探测、领取（设备 → 绑定 → 账号）一致。
/// 审计写 collector_app_events，actor 为 node:{nodeId}：web_binding_registered、web_binding_changed、web_binding_undeclared、web_account_registered。
/// </summary>
public sealed partial class AndroidWebNodeStore
{
    /// <summary>每台模拟器一次最多声明的网站数。</summary>
    internal const int MaxSitesPerDevice = 16;
    // 终端行 web_report_summary 最多保存的被拒条目数。
    private const int MaxReportSummaryEntries = 200;
    private static readonly Regex PackagePattern = new(@"\A[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)+\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

    private sealed record SiteDeclaration(string Device, string Platform, string? Label, string Package, string? BrowserVersion,
        string Contract, DateTime? ReviewedAt);

    private async Task<IReadOnlyList<AndroidWebIgnoredSite>> DeclareSitesAsync(MySqlConnection c, MySqlTransaction t, string node,
        IReadOnlyList<AndroidWebHeartbeatDevice?> devices, IReadOnlyList<AppIgnoredDevice> ignoredDevices, CancellationToken ct)
    {
        var ignored = new List<AndroidWebIgnoredSite>();
        var declared = new HashSet<Guid>();
        var autoApprove = appChannel?.Value.AutoApproveBindings ?? true;
        foreach (var item in devices)
        {
            var sites = item?.Sites ?? [];
            if (item is null || sites.Count == 0) continue;
            var rejected = ignoredDevices.FirstOrDefault(d => string.Equals(d.DeviceId, item.DeviceId, StringComparison.Ordinal));
            var reason = rejected is not null
                ? rejected.Code == AppPoolRules.DeviceLimitExceededCode ? "device_over_quota" : "invalid_device"
                : !ValidDeviceId(item.DeviceId) ? "invalid_device" : null;
            string? device = null;
            if (reason is null)
            {
                // 绑定用设备行里登记的标识（设备行的比较按列的排序规则）。
                device = (await QuerySingleAsync(c, t, "SELECT device_id FROM collector_app_devices WHERE node_id=@n AND device_id=@d FOR UPDATE;",
                    ct, ("@n", node), ("@d", item.DeviceId)))?[0];
                if (device is null) reason = "invalid_device";
            }
            if (reason is not null)
            {
                ignored.AddRange(sites.Select(site => new AndroidWebIgnoredSite(item.DeviceId, site?.PlatformCode, reason)));
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var site in sites)
            {
                var platform = site?.PlatformCode?.Trim();
                string? refused = string.IsNullOrEmpty(platform) ? "invalid_site"
                    : !AndroidWebRouting.Codes.Contains(platform) ? "platform_unsupported"
                    : !seen.Add(platform) ? "duplicate_site" : null;
                var declaration = refused is null ? Parse(device!, platform!, site!) : null;
                if (refused is null && declaration is null) refused = "invalid_site";
                if (refused is not null)
                {
                    ignored.Add(new(item.DeviceId, site?.PlatformCode, refused));
                    continue;
                }
                if (await DeclareSiteAsync(c, t, node, declaration!, autoApprove, ct) is { } id) declared.Add(id);
                else ignored.Add(new(item.DeviceId, site?.PlatformCode, "invalid_device"));
            }
        }
        await UndeclareAsync(c, t, node, declared, ct);
        return ignored;
    }

    private static SiteDeclaration? Parse(string device, string platform, AndroidWebSiteDeclaration site)
    {
        var label = site.AccountLabel?.Trim();
        if (label is { Length: 0 }) label = null;
        if (label is { Length: > 128 } || label?.Any(char.IsControl) == true) return null;
        // 前缀 auto: 保留给设备专属代号（AutoLabel），终端不能声明，否则可以挂到另一台终端的专属账号上共用配额。
        if (label?.StartsWith(AutoLabelPrefix, StringComparison.OrdinalIgnoreCase) == true) return null;
        var package = site.BrowserPackage?.Trim();
        if (package is not { Length: > 0 and <= 160 } || !PackagePattern.IsMatch(package)) return null;
        if (!ValidDeviceId(site.ContractVersion)) return null;
        var version = site.BrowserVersion?.Trim();
        if (version is { Length: 0 }) version = null;
        if (version is { Length: > 128 } || version?.Any(char.IsControl) == true) return null;
        // 复核时间晚于现在不拒绝：照常登记，派单条件「复核时间不在未来」会挡住它。
        if (site.ContractReviewedAt is { } reviewed && reviewed.Year < 2000) return null;
        return new(device, platform, label, package, version, site.ContractVersion!, site.ContractReviewedAt?.UtcDateTime);
    }

    // 没声明代号的新绑定使用的设备专属代号：完整终端 ID 加设备标识（终端 ID 的随机部分很短，截断会让不同终端撞到同一个账号）。
    // 超过账号代号的 128 个字符上限时返回空，调用方以 invalid_device 拒绝。
    internal const string AutoLabelPrefix = "auto:";

    internal static string? AutoLabel(string node, string device)
    {
        var label = $"{AutoLabelPrefix}{node}/{device}";
        return label.Length <= 128 ? label : null;
    }

    // 返回登记或更新的绑定；没声明代号且设备专属代号超长、无法新建时返回空。
    private async Task<Guid?> DeclareSiteAsync(MySqlConnection c, MySqlTransaction t, string node, SiteDeclaration d, bool autoApprove,
        CancellationToken ct)
    {
        var prior = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(id),browser_package,BIN_TO_UUID(account_id),contract_version,shared,undeclared_at IS NOT NULL,session_state
            FROM collector_android_web_bindings WHERE node_id=@n AND device_id=@d AND platform_code=@p FOR UPDATE;
            """, ct, ("@n", node), ("@d", d.Device), ("@p", d.Platform));
        if (prior is null)
        {
            var label = d.Label ?? AutoLabel(node, d.Device);
            if (label is null) return null;
            var account = await ResolveAccountAsync(c, t, node, d.Platform, label, d.Label is null, ct);
            var created = Guid.NewGuid();
            await ExecuteAsync(c, t, """
                INSERT INTO collector_android_web_bindings(id,tenant_id,site_id,node_id,device_id,platform_code,browser_package,account_id,
                  enabled,session_state,browser_version,contract_version,contract_reviewed_at,validation_since,shared,source,approved_at,declared_at)
                VALUES(UUID_TO_BIN(@id),NULL,NULL,@n,@d,@p,@package,UUID_TO_BIN(@account),@approve,'unverified',@version,@contract,@reviewed,
                  UTC_TIMESTAMP(6),TRUE,'node',IF(@approve,UTC_TIMESTAMP(6),NULL),UTC_TIMESTAMP(6));
                """, ct, ("@id", created.ToString()), ("@n", node), ("@d", d.Device), ("@p", d.Platform), ("@package", d.Package),
                ("@account", account.ToString()), ("@approve", autoApprove), ("@version", d.BrowserVersion), ("@contract", d.Contract),
                ("@reviewed", d.ReviewedAt));
            await Event(c, t, "web_binding_registered", node, created, d.Platform,
                new { deviceId = d.Device, accountId = account, contractVersion = d.Contract, approved = autoApprove }, ct);
            return created;
        }
        var id = Guid.Parse(prior[0]);
        var wasShared = Flag(prior[4]);
        var wasUndeclared = Flag(prior[5]);
        if (!string.Equals(prior[1], d.Package, StringComparison.Ordinal))
        {
            // 身份基准是首次声明的包名：不更新，进入身份不符（粘滞），等管理员确认后重新验证（design 4.1）。
            // 首次进入身份不符时与探测路径（修复 A）一致：清空验证与检查号，验证起点改为现在，验证进度归零；
            // 在途验证题因此不能在身份不符期间入库通过。已处在身份不符时不再重置（否则每次心跳都推后验证起点）。
            var entering = prior[6] != "identity_mismatch";
            await ExecuteAsync(c, t, """
                UPDATE collector_android_web_bindings SET session_state='identity_mismatch',declared_at=UTC_TIMESTAMP(6),undeclared_at=NULL,
                  shared=TRUE,source='node',
                  qualified_at=IF(@entering,NULL,qualified_at),qualified_short_check_id=IF(@entering,NULL,qualified_short_check_id),
                  qualified_business_check_id=IF(@entering,NULL,qualified_business_check_id),
                  validation_since=IF(@entering,UTC_TIMESTAMP(6),validation_since),
                  verify_attempts=IF(@entering,0,verify_attempts),verify_next_at=IF(@entering,NULL,verify_next_at),
                  verify_failed_at=IF(@entering,NULL,verify_failed_at),verify_failed_stage=IF(@entering,NULL,verify_failed_stage),
                  verify_source_status=IF(@entering,NULL,verify_source_status)
                WHERE id=UUID_TO_BIN(@id);
                """, ct, ("@id", id.ToString()), ("@entering", entering));
            // 每次报来的包名与上一次记录的 declaredPackage 不同时都写事件，确认身份（Reverify）不带包名时取到的是最新声明值；
            // 相同则不重复写。首次进入身份不符、存量绑定变共享、撤回后重新声明也写。
            if (entering || !wasShared || wasUndeclared
                || !string.Equals(await LastDeclaredPackageAsync(c, t, id, ct), d.Package, StringComparison.Ordinal))
                await Event(c, t, "web_binding_changed", node, id, d.Platform,
                    new { deviceId = d.Device, fields = new[] { "browserPackage" }, identityMismatch = true, declaredPackage = d.Package }, ct);
            return id;
        }
        var before = Guid.Parse(prior[2]);
        var account2 = d.Label is null ? before : await ResolveAccountAsync(c, t, node, d.Platform, d.Label, false, ct);
        var accountChanged = account2 != before;
        var contractChanged = !string.Equals(prior[3], d.Contract, StringComparison.Ordinal);
        var reset = accountChanged || contractChanged;
        // 账号或契约版本变化：清空验证与验证进度，自动重新验证。不动 enabled / approved_at / session_state（身份不符保持粘滞）。
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_bindings SET
              contract_reviewed_at=IF(@contract_changed,@reviewed,COALESCE(contract_reviewed_at,@reviewed)),
              account_id=UUID_TO_BIN(@account),contract_version=@contract,browser_version=COALESCE(@version,browser_version),
              qualified_at=IF(@reset,NULL,qualified_at),qualified_short_check_id=IF(@reset,NULL,qualified_short_check_id),
              qualified_business_check_id=IF(@reset,NULL,qualified_business_check_id),
              validation_since=IF(@reset,UTC_TIMESTAMP(6),validation_since),
              verify_attempts=IF(@reset,0,verify_attempts),verify_next_at=IF(@reset,NULL,verify_next_at),
              verify_failed_at=IF(@reset,NULL,verify_failed_at),verify_failed_stage=IF(@reset,NULL,verify_failed_stage),
              verify_source_status=IF(@reset,NULL,verify_source_status),
              declared_at=UTC_TIMESTAMP(6),undeclared_at=NULL,shared=TRUE,source='node'
            WHERE id=UUID_TO_BIN(@id);
            """, ct, ("@id", id.ToString()), ("@contract_changed", contractChanged), ("@reviewed", d.ReviewedAt),
            ("@account", account2.ToString()), ("@contract", d.Contract), ("@version", d.BrowserVersion), ("@reset", reset));
        var fields = new List<string>();
        if (accountChanged) fields.Add("account");
        if (contractChanged) fields.Add("contractVersion");
        if (!wasShared) fields.Add("shared");
        if (wasUndeclared) fields.Add("redeclared");
        if (fields.Count > 0)
            await Event(c, t, "web_binding_changed", node, id, d.Platform,
                new { deviceId = d.Device, fields, verificationReset = reset }, ct);
        return id;
    }

    /// <summary>
    /// 绑定最近一次身份不符事件（web_binding_changed，identityMismatch = true）里终端声明的包名；没有时为空。
    /// 心跳判断是否要再写事件、管理员确认身份（不带包名）时取新基准，都用这一份。
    /// </summary>
    internal static async Task<string?> LastDeclaredPackageAsync(MySqlConnection c, MySqlTransaction t, Guid binding, CancellationToken ct)
        => (await QuerySingleAsync(c, t, """
            SELECT JSON_UNQUOTE(JSON_EXTRACT(detail,'$.declaredPackage')) FROM collector_app_events
            WHERE binding_id=UUID_TO_BIN(@id) AND event_kind='web_binding_changed' AND JSON_EXTRACT(detail,'$.identityMismatch')=TRUE
            ORDER BY occurred_at DESC,id DESC LIMIT 1;
            """, ct, ("@id", binding.ToString())))?[0] is { Length: > 0 } declared ? declared : null;

    private static async Task<Guid> ResolveAccountAsync(MySqlConnection c, MySqlTransaction t, string node, string platform, string label,
        bool autoLabel, CancellationToken ct)
    {
        const string find = "SELECT BIN_TO_UUID(id) FROM collector_android_web_accounts WHERE platform_code=@p AND label=@l FOR UPDATE;";
        if (await QuerySingleAsync(c, t, find, ct, ("@p", platform), ("@l", label)) is { } existing) return Guid.Parse(existing[0]);
        var id = Guid.NewGuid();
        var actor = AppCollectorPoolStore.NodeActor(node);
        try
        {
            await ExecuteAsync(c, t, """
                INSERT INTO collector_android_web_accounts(id,platform_code,label,status,status_changed_at,created_by,created_at,updated_at)
                VALUES(UUID_TO_BIN(@id),@p,@l,'active',UTC_TIMESTAMP(6),@by,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ct, ("@id", id.ToString()), ("@p", platform), ("@l", label), ("@by", actor[..Math.Min(64, actor.Length)]));
        }
        // 另一个终端同时登记了同一个代号：用它建的那一行。
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return Guid.Parse((await QuerySingleAsync(c, t, find, ct, ("@p", platform), ("@l", label)))![0]);
        }
        // 事件不带代号原文（代号可能识别到真实账号）。
        await Event(c, t, "web_account_registered", node, null, platform, new { accountId = id, autoLabel }, ct);
        return id;
    }

    private static async Task UndeclareAsync(MySqlConnection c, MySqlTransaction t, string node, IReadOnlySet<Guid> declared, CancellationToken ct)
    {
        foreach (var row in await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(id),device_id,platform_code FROM collector_android_web_bindings
            WHERE node_id=@n AND undeclared_at IS NULL ORDER BY id FOR UPDATE;
            """, ct, ("@n", node)))
        {
            var id = Guid.Parse(row[0]);
            if (declared.Contains(id)) continue;
            await ExecuteAsync(c, t, "UPDATE collector_android_web_bindings SET undeclared_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);",
                ct, ("@id", id.ToString()));
            await Event(c, t, "web_binding_undeclared", node, id, row[2], new { deviceId = row[1] }, ct);
        }
    }

    // 终端行：自报的网页协议与最近一次心跳里被拒的设备和网站（最多 200 条，供页面显示「未上报」的原因）。
    private static Task<int> RecordWebReportAsync(MySqlConnection c, MySqlTransaction t, string node, int? protocol,
        IReadOnlyList<AppIgnoredDevice> ignoredDevices, IReadOnlyList<AndroidWebIgnoredSite> ignoredSites, CancellationToken ct)
    {
        string? summary = null;
        if (ignoredDevices.Count + ignoredSites.Count > 0)
        {
            var devices = ignoredDevices.Take(MaxReportSummaryEntries).ToArray();
            var sites = ignoredSites.Take(MaxReportSummaryEntries - devices.Length).ToArray();
            summary = JsonSerializer.Serialize(new
            {
                ignoredDevices = devices,
                ignoredSites = sites,
                truncated = devices.Length + sites.Length < ignoredDevices.Count + ignoredSites.Count,
            }, SummaryJson);
        }
        return ExecuteAsync(c, t, "UPDATE collector_app_nodes SET web_protocol=@protocol,web_report_summary=@summary WHERE node_id=@n;",
            ct, ("@n", node), ("@protocol", protocol), ("@summary", summary));
    }

    private static Task<int> Event(MySqlConnection c, MySqlTransaction t, string kind, string node, Guid? binding, string platform, object detail,
        CancellationToken ct)
        => AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent(kind, AppCollectorPoolStore.NodeActor(node), node,
            binding, platform, Detail: detail), ct);
}
