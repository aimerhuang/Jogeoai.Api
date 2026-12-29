using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 绑定登记（implement 5.3）：按（节点、设备、平台）登记或更新；账号代号全局唯一；健康状态的转换；运营恢复。
/// 每个节点可登记的不同设备数有上限；迁移 053 起按配置批准配额内的新绑定。
/// 加锁顺序：节点行 → 绑定行。节点行锁让同一个节点的并发上报（以及运营调整设备上限）逐个进行，设备数不会被并发突破；
/// 领取、失败上报、结果提交从不锁节点行，所以与“绑定 → 平台 → 任务”的顺序不冲突。
/// 迁移 054 起整份上报在一个事务里，持有本节点的全部绑定行直到提交。领取按唯一键（节点、设备、平台）的顺序一次锁住一台设备的全部绑定，
/// 所以上报锁住节点行后先按同一顺序一次锁住本节点的全部已有绑定，再逐条处理；两边加锁顺序一致，不会互相等待成死锁。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    /// <summary>账号代号已属于另一个绑定。</summary>
    internal const string AccountAlreadyBoundCode = "APP_ACCOUNT_ALREADY_BOUND";

    private sealed record ValidBinding(string DeviceId, string PlatformCode, string AccountLabel, string AppPackage, string? Reviewed,
        string? Installed, string? Android, AppBindingStopReason? Health, bool AnswerModeControl = false, string Channel = AppBindingChannel);

    /// <inheritdoc />
    public async Task<AppBindingReportResult> ReportBindingsAsync(AppBindingReportCommand command, CancellationToken cancellationToken = default)
    {
        var revision = command.CollectorBuildRevision?.Trim();
        if (revision is not { Length: >= 1 and <= 128 } || command.Bindings is null || command.Bindings.Count > AppPoolRules.MaxReportedBindings
            || command.Bindings.Any(binding => binding is null))
            throw new CollectorStoreException("INVALID_BINDING_REPORT",
                $"collectorBuildRevision 必须为 1–128 个字符，bindings 最多 {AppPoolRules.MaxReportedBindings} 条。", 400);
        var terminal = command.Terminal;
        var terminalAccepted = terminal?.RunId is { Length: >= 16 and <= 64 } runId
            && runId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            && terminal.UptimeSeconds is >= 0 and <= 31536000;
        return Pulsed(await InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            await AppChannelSchema.RequireBindingApprovalAsync(c, t, ct);
            await AppChannelSchema.RequireDeviceStatusAsync(c, t, ct);
            var node = await QuerySingleAsync(c, t, "SELECT max_devices FROM collector_app_nodes WHERE node_id = @node FOR UPDATE;", ct,
                ("@node", command.NodeId)) ?? throw new CollectorStoreException("APP_NODE_NOT_FOUND", "采集终端不存在。", 404);
            var maxDevices = Int(node[0]);
            // 075: every report records the binding's declared answer-mode capability (absent = false, so a later report without
            // it puts it back to 0). Without the column the report is unchanged and the field is ignored.
            var answerModeColumn = await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct);
            // 090: the binding channel column (app / web). Before 090 a web binding is refused per item and App reports are unchanged.
            var webColumn = await HasWebNodeAsync(c, t, ct);
            // Same order as a lease (uq_collector_app_bindings_device), taken before any binding is touched in request order.
            var known = await LockNodeBindingsAsync(c, t, command.NodeId, answerModeColumn, webColumn, ct);
            // The self-reported heartbeat interval (068) is recorded on every report: an older collector, or a value that is
            // not a sane integer, puts the column back to NULL. Without the 068 columns the report is unchanged. The web probe
            // interval column belongs to the web heartbeat and is not touched here. Probed after the node row is locked, so a
            // concurrent ALTER waits for this transaction.
            var reportedHeartbeat = await CollectorRuntimeSettingsSchema.HasNodeReportColumnsAsync(c, t, ct)
                ? ", reported_heartbeat_seconds = @reported_heartbeat" : "";
            await ExecuteAsync(c, t, $"""
                UPDATE collector_app_nodes
                SET process_started_at = CASE WHEN @missing THEN NULL WHEN @valid AND NOT (process_run_id <=> @run)
                        THEN UTC_TIMESTAMP(6) - INTERVAL @uptime SECOND ELSE process_started_at END,
                    process_run_id = CASE WHEN @missing THEN NULL WHEN @valid THEN @run ELSE process_run_id END,
                    device_detail_supported = @supports, last_seen_at = UTC_TIMESTAMP(6), last_seen_ip = @ip,
                    collector_build_revision = @revision, updated_at = UTC_TIMESTAMP(6){reportedHeartbeat}
                WHERE node_id = @node;
                """, ct, ("@ip", command.RemoteIp), ("@revision", revision), ("@node", command.NodeId),
                ("@valid", terminalAccepted), ("@missing", terminal is null), ("@run", terminalAccepted ? terminal!.RunId : null),
                ("@uptime", terminalAccepted ? terminal!.UptimeSeconds : 0), ("@supports", command.Devices is not null),
                ("@reported_heartbeat", CollectorRuntimeSettings.ReportedInterval(terminal?.HeartbeatIntervalSeconds)));
            // 079: the inventory revision of this report (AppInventoryRevision), compared by the terminal heartbeat (tasks/wait mode).
            var waitSchema = await AppChannelSchema.HasCollectorWaitAsync(c, t, ct);
            if (waitSchema)
                await ExecuteAsync(c, t, "UPDATE collector_app_nodes SET inventory_revision = @inventory WHERE node_id = @node;", ct,
                    ("@inventory", AppInventoryRevision.Compute(command.Bindings)), ("@node", command.NodeId));
            var contractReview = (await RetryPolicyAsync(c, t, ct)).Enabled;
            var time = await QuerySingleAsync(c, t, "SELECT DATE_FORMAT(last_seen_at, '%Y-%m-%d %H:%i:%s.%f') FROM collector_app_nodes WHERE node_id = @node;",
                ct, ("@node", command.NodeId));
            var receivedAt = time![0];
            // One node lock orders whole snapshots, including their omissions. Expected binding rejections remain per item.
            var accepted = new List<AppBindingState>();
            var rejected = new List<AppBindingRejection>();
            var observations = new List<ValidBinding>();
            // Written by this report already, under whatever spelling of the device: the row read above no longer tells what is stored.
            var touched = new HashSet<Guid>();
            foreach (var reported in command.Bindings)
            {
                if (Validate(reported, out var binding) is { } invalid) { rejected.Add(invalid); continue; }
                if (binding!.Channel == WebBindingChannel && !webColumn)
                {
                    rejected.Add(new AppBindingRejection(reported.DeviceId, reported.PlatformCode, WebNodeNotMigratedCode, "网页节点所需的迁移 090 尚未执行。"));
                    continue;
                }
                observations.Add(binding!);
                if (UnchangedWebAccount(known, touched, binding!, contractReview) is { } same) { accepted.Add(same); continue; }
                var (state, rejection) = await UpsertBindingAsync(c, t, command.NodeId, maxDevices, binding!, answerModeColumn, contractReview, ct, webColumn);
                if (state is not null) { accepted.Add(state); touched.Add(state.BindingId); }
                else rejected.Add(rejection!);
            }
            await SeenAgainAsync(c, t, known, ct);
            var ignored = await RecordDevicesAsync(c, t, command.NodeId, observations, command.Devices, receivedAt, ct);
            // The intervals the terminal runs on from its next cycle (068; the defaults without it). Cached for 30 seconds.
            var runtime = (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, t, ct)).ToRuntime();
            return Done(new AppBindingReportResult(accepted, rejected)
            {
                TerminalAccepted = terminalAccepted, IgnoredDevices = ignored, Runtime = runtime,
                Capabilities = AppCollectorCapabilities.For(appChannel?.Value.CandidateWait.Enabled == true, waitSchema),
            });
        }, cancellationToken));
    }

    /// <summary>上报开始时该终端已登记的一条绑定，以及本次上报是否原样再次报到它。</summary>
    private sealed record KnownBinding(string Id, string DeviceId, string PlatformCode, string Label, string Package, string Reviewed, string Installed,
        string Android, string Status, string StopReason, bool Approved, string CooldownUntil, bool AnswerMode, string Channel)
    {
        internal bool SeenAgain { get; set; }
    }

    // Locks every binding of the node and reads it, by (device, platform) as they are stored.
    private static async Task<Dictionary<(string Device, string Platform), KnownBinding>> LockNodeBindingsAsync(MySqlConnection c, MySqlTransaction t,
        string nodeId, bool answerModeColumn, bool webColumn, CancellationToken ct)
        => (await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(id), device_id, platform_code, account_label, app_package, reviewed_app_version, installed_app_version, android_version,
                       status, stop_reason, approved_at IS NOT NULL, {Iso("CASE WHEN cooldown_until > UTC_TIMESTAMP(6) THEN cooldown_until ELSE NULL END")},
                       {(answerModeColumn ? "answer_mode_control" : "0")}, {(webColumn ? "channel" : $"'{AppBindingChannel}'")}
                FROM collector_app_bindings FORCE INDEX (uq_collector_app_bindings_device)
                WHERE node_id = @node ORDER BY node_id, device_id, platform_code FOR UPDATE;
                """, ct, ("@node", nodeId)))
            .Select(row => new KnownBinding(row[0], row[1], row[2], row[3], row[4], row[5], row[6], row[7], row[8], row[9], Flag(row[10]), row[11], Flag(row[12]), row[13]))
            .ToDictionary(row => (row.DeviceId, row.PlatformCode));

    /// <summary>
    /// 网页账号的上报与登记内容完全一致、状态也不会变时，返回它的当前状态，只留待 <see cref="SeenAgainAsync"/> 统一刷新出现时间，
    /// 所以号池再大，无变化的上报 SQL 条数也不变。其余情况（新账号、任何变化、同一次上报里已经改过的）返回空值，走逐条处理。
    /// App 绑定始终逐条处理。
    /// </summary>
    private AppBindingState? UnchangedWebAccount(Dictionary<(string Device, string Platform), KnownBinding> known, HashSet<Guid> touched,
        ValidBinding binding, bool contractReview)
    {
        if (!known.TryGetValue((binding.DeviceId, binding.PlatformCode), out var row)) return null;
        AppBindingStopReason? current = AppContractNames.TryParse<AppBindingStopReason>(row.StopReason, out var held) ? held : null;
        if (touched.Contains(Guid.Parse(row.Id)) || binding.Channel != WebBindingChannel || row.Channel != WebBindingChannel || row.StopReason.Length > 0 && current is null
            || contractReview && current == AppBindingStopReason.ContractChanged
            || row.Label != binding.AccountLabel || row.Package != binding.AppPackage || row.Reviewed != (binding.Reviewed ?? "")
            || row.Installed != (binding.Installed ?? "") || row.Android != (binding.Android ?? "") || row.AnswerMode != binding.AnswerModeControl
            || AppPoolRules.StopReasonAfterReport(true, row.Approved, current, binding.Health, appChannel?.Value.AutoApproveBindings ?? true) != current)
            return null;
        row.SeenAgain = true;
        return new AppBindingState(binding.DeviceId, binding.PlatformCode, Guid.Parse(row.Id), current is null ? AppBindingStatus.Active : AppBindingStatus.Stopped,
            current, ParseIsoOrNull(row.CooldownUntil), AppPoolRules.DeviceCooldownSeconds, null);
    }

    private static async Task SeenAgainAsync(MySqlConnection c, MySqlTransaction t, Dictionary<(string Device, string Platform), KnownBinding> known, CancellationToken ct)
    {
        var ids = known.Values.Where(row => row.SeenAgain).Select(row => row.Id).ToArray();
        if (ids.Length > 0)
            await ExecuteAsync(c, t, """
                UPDATE collector_app_bindings b
                JOIN JSON_TABLE(@ids, '$[*]' COLUMNS (id CHAR(36) CHARACTER SET ascii PATH '$')) seen ON b.id = UUID_TO_BIN(seen.id)
                SET b.last_seen_at = UTC_TIMESTAMP(6), b.updated_at = UTC_TIMESTAMP(6);
                """, ct, ("@ids", JsonSerializer.Serialize(ids)));
    }

    /// <summary>
    /// 终端模拟器配额的唯一判定，只用于 App 绑定：设备已在该终端登记过总是允许，新设备只在已登记的不同设备数
    /// 还没有达到 max_devices 时允许。已登记的设备见 <see cref="AppAdminSql.RegisteredDevices"/>，网页账号不算
    /// （<see cref="RegisteredDevicesAsync"/>）。调用方必须已经持有终端行的锁。
    /// </summary>
    internal static async Task<bool> DeviceWithinQuotaAsync(MySqlConnection c, MySqlTransaction t, string nodeId, string deviceId,
        int maxDevices, CancellationToken ct)
    {
        var (count, registered) = await RegisteredDevicesAsync(c, t, nodeId, deviceId, ct);
        return AppPoolRules.DeviceWithinLimit(registered, count, maxDevices);
    }

    /// <summary>
    /// 一个终端已登记的不同设备数，以及其中是否有 <paramref name="deviceId"/> 这一台（传 null 时恒为 false）。口径只有一份
    /// （<see cref="AppAdminSql.RegisteredDevices"/>：App 绑定的设备 ∪ 没有网页账号的设备行），设备配额判定、调低设备上限时的下限与终端视图的设备数
    /// 都用它；比较与去重都在 SQL 里按列的排序规则进行，与唯一键一致。要让计数在事务内不被并发登记改变，调用方必须已经持有终端行的锁。
    /// </summary>
    internal static async Task<(int Count, bool Registered)> RegisteredDevicesAsync(MySqlConnection c, MySqlTransaction t, string nodeId,
        string? deviceId, CancellationToken ct)
    {
        var devices = (await QuerySingleAsync(c, t, $"""
            SELECT COUNT(*), COALESCE(MAX(device_id = @device), 0) FROM ({AppAdminSql.RegisteredDevices(await HasWebNodeAsync(c, t, ct))}) registered WHERE node_id = @node;
            """, ct, ("@node", nodeId), ("@device", deviceId)))!;
        return (Int(devices[0]), Flag(devices[1]));
    }

    private static AppBindingRejection? Validate(AppBindingReport reported, out ValidBinding? binding)
    {
        binding = null;
        AppBindingRejection Bad(string code, string message) => new(reported.DeviceId, reported.PlatformCode, code, message);
        static bool Within(string? value, int max) => value is null || value.Trim().Length <= max;
        static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var (device, label, package) = (reported.DeviceId?.Trim(), reported.AccountLabel?.Trim(), reported.AppPackage?.Trim());
        if (device is not { Length: >= 1 and <= 128 } || label is not { Length: >= 1 and <= 128 } || package is not { Length: >= 1 and <= 255 }
            || !Within(reported.ReviewedAppVersion, 64) || !Within(reported.InstalledAppVersion, 64) || !Within(reported.AndroidVersion, 32))
            return Bad("INVALID_BINDING", "deviceId、accountLabel 必须为 1–128 个字符，appPackage 为 1–255 个字符，版本号最多 64 个字符，androidVersion 最多 32 个字符。");
        var platform = AppChannelDefinition.TryGetPlatform(reported.PlatformCode?.Trim() ?? "");
        if (platform is null) return Bad("INVALID_PLATFORM", "platformCode 不是 App 渠道的平台。");
        var channel = string.IsNullOrWhiteSpace(reported.Channel) ? AppBindingChannel : reported.Channel.Trim().ToLowerInvariant();
        if (channel is not (AppBindingChannel or WebBindingChannel)) return Bad("INVALID_BINDING_CHANNEL", "channel 只能是 app 或 web。");
        AppBindingStopReason? health = null;
        var value = reported.Health?.Trim();
        if (!string.Equals(value, AppContractNames.HealthOk, StringComparison.OrdinalIgnoreCase))
        {
            if (!AppContractNames.TryParse<AppBindingStopReason>(value, out var reason) || reason == AppBindingStopReason.DisabledByOperator)
                return Bad("INVALID_BINDING_HEALTH", "health 必须是 ok，或除 disabled_by_operator 之外的停止原因。");
            health = reason;
        }
        binding = new ValidBinding(device, platform.Code, label, package, Optional(reported.ReviewedAppVersion),
            Optional(reported.InstalledAppVersion), Optional(reported.AndroidVersion), health, reported.AnswerModeControl == true, channel);
        return null;
    }

    // contractReview: AppChannel:RetryPolicy is in force (from 079). A binding the retry policy stopped for a contract review
    // (contract_review_required since it was stopped) is not released by an ok report; only an operator resumes it.
    private async Task<(AppBindingState? State, AppBindingRejection? Rejection)> UpsertBindingAsync(MySqlConnection c, MySqlTransaction t,
        string nodeId, int maxDevices, ValidBinding binding, bool answerModeColumn, bool contractReview, CancellationToken ct, bool webColumn = false)
    {
        var channelColumn = webColumn ? "channel" : $"'{AppBindingChannel}'";
        var (modeColumn, modeValue) = answerModeColumn ? (", answer_mode_control", ", @answer_mode") : ("", "");
        var modeSet = answerModeColumn ? ", answer_mode_control = @answer_mode" : "";
        var actor = NodeActor(nodeId);
        var existing = await QuerySingleAsync(c, t, $"""
            SELECT BIN_TO_UUID(id), account_label, stop_reason, approved_at IS NOT NULL, {channelColumn} FROM collector_app_bindings
            WHERE node_id = @node AND device_id = @device AND platform_code = @platform FOR UPDATE;
            """, ct, ("@node", nodeId), ("@device", binding.DeviceId), ("@platform", binding.PlatformCode));
        // 090: a registered binding keeps its channel; a report that names the other channel for the same slot is refused.
        if (existing is not null && existing[4] != binding.Channel)
            return (null, new AppBindingRejection(binding.DeviceId, binding.PlatformCode, "BINDING_CHANNEL_MISMATCH",
                $"该设备与平台的绑定已登记为 {existing[4]} 渠道，渠道不能改变。"));
        Guid? existingId = existing is null ? null : Guid.Parse(existing[0]);
        var approved = existing is not null && Flag(existing[3]);

        // Devices are compared by the column's collation, as the unique key (node, device, platform) does. An over-cap
        // binding is refused before the account check: nothing is stored and no event is written for it.
        // A web account takes no place of the terminal's devices (12-29-web-account-pool-rotation); only the guard against a leaked terminal credential counts.
        if (existing is null && binding.Channel == WebBindingChannel)
        {
            if (Int((await QuerySingleAsync(c, t, "SELECT COUNT(*) FROM collector_app_bindings WHERE node_id = @node AND channel = @channel;", ct,
                    ("@node", nodeId), ("@channel", WebBindingChannel)))![0]) >= WebAccountRotationRules.MaxAccountsPerNode)
                return (null, new AppBindingRejection(binding.DeviceId, binding.PlatformCode, WebAccountRotationRules.AccountLimitExceededCode,
                    $"该终端登记的网页账号数已达上限（{WebAccountRotationRules.MaxAccountsPerNode} 个）；需要更多账号时请增加终端。"));
        }
        else if (existing is null && !await DeviceWithinQuotaAsync(c, t, nodeId, binding.DeviceId, maxDevices, ct))
            return (null, new AppBindingRejection(binding.DeviceId, binding.PlatformCode, AppPoolRules.DeviceLimitExceededCode,
                $"该节点可登记的设备数已达上限（{maxDevices} 台）；需要接入更多设备时，请系统管理员调高该节点的设备上限。"));

        async Task<AppBindingRejection?> AccountTakenAsync()
        {
            // 090: account labels are unique per channel (uq_collector_app_bindings_account includes channel).
            var owner = await QuerySingleAsync(c, t, $"""
                SELECT BIN_TO_UUID(id), node_id FROM collector_app_bindings WHERE platform_code = @platform AND account_label = @label
                {(webColumn ? "AND channel = @channel" : "")};
                """, ct, ("@platform", binding.PlatformCode), ("@label", binding.AccountLabel), ("@channel", binding.Channel));
            if (owner is null || Guid.Parse(owner[0]) == existingId) return null;
            await InsertEventAsync(c, t, new AppEvent("binding_rejected", actor, nodeId, Guid.Parse(owner[0]), binding.PlatformCode,
                Detail: new { reason = "account_already_bound", deviceId = binding.DeviceId, accountLabel = binding.AccountLabel, ownerNodeId = owner[1] }), ct);
            return new AppBindingRejection(binding.DeviceId, binding.PlatformCode, AccountAlreadyBoundCode,
                "该账号代号已属于另一个绑定；同一个账号只能出现在一个绑定里。");
        }

        if ((existing is null || !string.Equals(existing[1], binding.AccountLabel, StringComparison.Ordinal))
            && await AccountTakenAsync() is { } taken) return (null, taken);

        AppBindingStopReason? current = existing is not null && AppContractNames.TryParse<AppBindingStopReason>(existing[2], out var held) ? held : null;
        var autoApprove = appChannel?.Value.AutoApproveBindings ?? true;
        var next = AppPoolRules.StopReasonAfterReport(existing is not null, approved, current, binding.Health, autoApprove);
        // Only a reason that itself needs an operator (login, verification, emulator rejection, operator stop) replaces the review stop.
        if (contractReview && existingId is { } reviewed && current == AppBindingStopReason.ContractChanged
            && (next is null || AppPoolRules.ClearsOnOkReport(next.Value)) && next != current
            && await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_app_events e JOIN collector_app_bindings b ON b.id = e.binding_id
                WHERE e.binding_id = UUID_TO_BIN(@id) AND e.event_kind = 'contract_review_required'
                  AND b.stopped_at IS NOT NULL AND e.occurred_at >= b.stopped_at
                LIMIT 1;
                """, ct, ("@id", reviewed.ToString())) is not null)
            next = AppBindingStopReason.ContractChanged;
        var reason = next is { } value ? AppContractNames.ToStorage(value) : null;
        var id = existingId ?? Guid.NewGuid();
        object[] columns =
        [
            ("@id", id.ToString()), ("@label", binding.AccountLabel), ("@package", binding.AppPackage), ("@reviewed", binding.Reviewed),
            ("@installed", binding.Installed), ("@android", binding.Android), ("@status", next is null ? "active" : "stopped"), ("@reason", reason),
            ("@answer_mode", binding.AnswerModeControl),
        ];
        if (existing is null)
        {
            try
            {
                await ExecuteAsync(c, t, $"""
                    INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, account_label, app_package,
                        reviewed_app_version, installed_app_version, android_version, status, stop_reason, stopped_at, approved_at,
                        last_seen_at, created_at, updated_at{modeColumn}{(webColumn ? ", channel" : "")})
                    VALUES (UUID_TO_BIN(@id), @node, @device, @platform, @label, @package, @reviewed, @installed, @android, @status, @reason,
                        CASE WHEN @reason IS NULL THEN NULL ELSE UTC_TIMESTAMP(6) END, IF(@auto, UTC_TIMESTAMP(6), NULL), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6){modeValue}{(webColumn ? ", @channel" : "")});
                    """, ct, [.. columns, ("@auto", autoApprove), ("@node", nodeId), ("@device", binding.DeviceId), ("@platform", binding.PlatformCode),
                        ("@channel", binding.Channel)]);
            }
            // A concurrent report took the account label or the same device slot between the checks and the insert.
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
            {
                return (null, await AccountTakenAsync() ?? new AppBindingRejection(binding.DeviceId, binding.PlatformCode,
                    "BINDING_REPORT_CONFLICT", "同一绑定正在被并发上报，请重试。"));
            }
            await InsertEventAsync(c, t, new AppEvent("binding_registered", actor, nodeId, id, binding.PlatformCode,
                Detail: new { deviceId = binding.DeviceId, accountLabel = binding.AccountLabel, stopReason = reason, approvalPending = !autoApprove, approvedBy = !autoApprove ? null : binding.Channel == WebBindingChannel ? "web_account" : "device_quota" }), ct);
        }
        else
        {
            await ExecuteAsync(c, t, $"""
                UPDATE collector_app_bindings
                SET account_label = @label, app_package = @package, reviewed_app_version = @reviewed, installed_app_version = @installed,
                    android_version = @android, status = @status, stop_reason = @reason,
                    stopped_at = CASE WHEN @reason IS NULL THEN NULL ELSE COALESCE(stopped_at, UTC_TIMESTAMP(6)) END,
                    last_seen_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6){modeSet}
                WHERE id = UUID_TO_BIN(@id);
                """, ct, columns);
            if (!string.Equals(existing[1], binding.AccountLabel, StringComparison.Ordinal))
                await InsertEventAsync(c, t, new AppEvent("binding_account_changed", actor, nodeId, id, binding.PlatformCode,
                    Detail: new { from = existing[1], to = binding.AccountLabel }), ct);
            if (next != current)
                await InsertEventAsync(c, t, new AppEvent(next is null ? "binding_resumed" : "binding_stopped", actor, nodeId, id,
                    binding.PlatformCode, Detail: new
                    {
                        from = existing[2].Length == 0 ? null : existing[2], to = reason,
                        // A binding registered by an older build after 052 (active, never approved) is put back to pending here.
                        source = approved ? "health_report" : "approval_required",
                    }), ct);
        }
        return (await ReadBindingStateAsync(c, t, id, binding.DeviceId, binding.PlatformCode, ct), null);
    }

    private static async Task<AppBindingState> ReadBindingStateAsync(MySqlConnection c, MySqlTransaction t, Guid id, string deviceId,
        string platformCode, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, t, $"""
            SELECT status, stop_reason, {Iso("CASE WHEN cooldown_until > UTC_TIMESTAMP(6) THEN cooldown_until ELSE NULL END")}
            FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);
            """, ct, ("@id", id.ToString())) ?? throw new InvalidOperationException("绑定不存在。");
        return new AppBindingState(deviceId, platformCode, id, row[0] == "active" ? AppBindingStatus.Active : AppBindingStatus.Stopped,
            AppContractNames.TryParse<AppBindingStopReason>(row[1], out var reason) ? reason : null, ParseIsoOrNull(row[2]),
            AppPoolRules.DeviceCooldownSeconds, null);
    }

    /// <inheritdoc />
    public Task<bool> ResumeBindingAsync(Guid bindingId, Guid? operatorUserId, CancellationToken cancellationToken = default)
        => PulsedAsync(InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireBindingApprovalAsync(c, t, ct);
            var row = await QuerySingleAsync(c, t, """
                SELECT node_id, platform_code, status, stop_reason, approved_at IS NOT NULL FROM collector_app_bindings
                WHERE id = UUID_TO_BIN(@id) FOR UPDATE;
                """, ct, ("@id", bindingId.ToString()))
                ?? throw new CollectorStoreException("APP_BINDING_NOT_FOUND", "绑定不存在。", 404);
            var approved = Flag(row[4]);
            if (row[2] == "active" && approved) return Done(false);
            // Resuming is approving: the first resume stamps approved_at, later ones keep it.
            await ExecuteAsync(c, t, """
                UPDATE collector_app_bindings
                SET status = 'active', stop_reason = NULL, stopped_at = NULL, approved_at = COALESCE(approved_at, UTC_TIMESTAMP(6)),
                    updated_at = UTC_TIMESTAMP(6)
                WHERE id = UUID_TO_BIN(@id);
                """, ct, ("@id", bindingId.ToString()));
            await InsertEventAsync(c, t, new AppEvent("binding_resumed", Operator(operatorUserId), row[0], bindingId, row[1],
                Detail: new { from = row[3].Length == 0 ? null : row[3], to = (string?)null, source = "operator", approved = !approved }), ct);
            return Done(true);
        }, cancellationToken));
}
