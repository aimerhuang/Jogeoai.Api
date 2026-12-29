using System.Globalization;
using System.Text;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Application;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>运营的读取（implement 8.3）：节点、绑定、平台、队列、审计事件。只读，不加锁，时间取数据库的 UTC_TIMESTAMP(6)。</summary>
public sealed partial class AppCollectorPoolStore
{
    private async Task<MySqlConnection> OpenMigratedAsync(CancellationToken ct)
    {
        var connection = database.CreateConnection();
        try
        {
            await connection.OpenAsync(ct);
            await AppChannelSchema.RequireAsync(connection, null, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // reportedIntervals: whether the two self-reported interval columns of 068 exist; without them both members are read as NULL.
    private static string NodeSelect(string where, bool reportedIntervals, bool webNode) => $"""
        SELECT n.node_id, n.status, {Iso("n.last_seen_at")}, {Iso(AppAdminSql.NodeLastActivity)},
               n.status = 'active' AND ({AppAdminSql.NodeLastActivity} IS NULL
                   OR {AppAdminSql.NodeLastActivity} <= UTC_TIMESTAMP(6) - INTERVAL {AppDailyReportRules.NodeOfflineMinutes} MINUTE),
               n.collector_build_revision, COALESCE(b.total, 0), COALESCE(b.active, 0), {Iso("n.created_at")}, {Iso("n.updated_at")},
               n.max_devices, n.display_name, {AppAdminSql.TerminalState}, n.hostname, n.last_seen_ip, {Iso("n.activated_at")},
               COALESCE(r.devices, 0), COALESCE(d.online_count, 0), ROUND(n.clock_skew_ms / 1000),
               BIN_TO_UUID(e.id), e.purpose, {Iso("e.expires_at")}, {Iso("n.process_started_at")},
               GREATEST(0, TIMESTAMPDIFF(SECOND, {AppAdminSql.NodeLastActivity}, UTC_TIMESTAMP(6))), n.device_detail_supported,
               {(reportedIntervals ? "n.reported_heartbeat_seconds, n.reported_web_probe_seconds" : "NULL, NULL")}
        FROM collector_app_nodes n
        {AppAdminSql.NodeBindingsJoin}
        {AppAdminSql.NodeRegisteredDevicesJoin(webNode)}
        LEFT JOIN (SELECT node_id, SUM(online) AS online_count FROM collector_app_devices GROUP BY node_id) d ON d.node_id = n.node_id
        LEFT JOIN collector_app_enrollment_codes e ON e.id = (
            SELECT id FROM collector_app_enrollment_codes WHERE node_id = n.node_id AND consumed_at IS NULL
              AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6) ORDER BY created_at DESC, id DESC LIMIT 1)
        {where}
        ORDER BY n.node_id;
        """;

    // The web accounts of each terminal by platform, in catalog order; before 090 there are none.
    private static async Task<ILookup<string, WebAccountCount>> WebAccountsAsync(MySqlConnection c, bool webNode, string? nodeId, CancellationToken ct)
        => (webNode ? await QueryRowsAsync(c, null, $"""
                SELECT b.node_id, b.platform_code, COUNT(*), COALESCE(SUM({WebAccountRotationSql.Usable("b", "n")}), 0)
                FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                WHERE b.channel = '{WebBindingChannel}' AND (@node IS NULL OR b.node_id = @node)
                GROUP BY b.node_id, b.platform_code;
                """, ct, ("@node", nodeId)) : [])
            .OrderBy(row => AppAdminSql.PlatformOrder(row[1]))
            .ToLookup(row => row[0], row => new WebAccountCount(row[1], Int(row[2]), Int(row[3])), StringComparer.Ordinal);

    private static AppNodeView NodeView(string[] row, ILookup<string, WebAccountCount> webAccounts)
    {
        if (!AppContractNames.TryParse<AppTerminalState>(row[12], out var state))
            throw new InvalidOperationException("无法识别终端状态。");
        var pending = Guid.TryParse(row[19], out var codeId) && AppContractNames.TryParse<AppEnrollmentPurpose>(row[20], out var purpose)
            ? new AppPendingCodeView(codeId, purpose, ParseIso(row[21])) : null;
        return new(row[0], row[1] == "active" ? AppNodeStatus.Active : AppNodeStatus.Disabled, ParseIsoOrNull(row[2]), ParseIsoOrNull(row[3]),
            Flag(row[4]), AppAdminSql.Text(row[5]), Int(row[6]), Int(row[7]), ParseIso(row[8]), ParseIso(row[9]))
        {
            WebAccounts = [.. webAccounts[row[0]]], MaxDevices = Int(row[10]), Name = AppAdminSql.Text(row[11]), State = state, Hostname = AppAdminSql.Text(row[13]),
            LastSeenIp = AppAdminSql.Text(row[14]), ActivatedAt = ParseIsoOrNull(row[15]), Devices = Int(row[16]),
            OnlineDevices = state == AppTerminalState.Online ? Int(row[17]) : 0,
            ClockSkewSeconds = row[18].Length == 0 ? null : AppAdminSql.Long(row[18]), PendingCode = pending,
            ProcessStartedAt = ParseIsoOrNull(row[22]), SecondsSinceLastActivity = row[23].Length == 0 ? null : AppAdminSql.Long(row[23]),
            DeviceDetailSupported = Flag(row[24]),
            ReportedHeartbeatSeconds = AppAdminSql.IntOrNull(row[25]), ReportedWebProbeSeconds = AppAdminSql.IntOrNull(row[26]),
        };
    }

    /// <summary>
    /// 终端失联阈值（秒）：max(配置的 AppChannel:TerminalStaleSeconds, 3 × 心跳间隔)。心跳间隔取自运行参数（迁移 068，进程内缓存 30 秒）；
    /// 默认 60 秒（未迁移时同样是 60 秒）时为 max(配置值, 180)：配置值不低于 180 时等于配置值，低于 180 时是 180。
    /// </summary>
    private async Task<int> TerminalStaleSecondsAsync(MySqlConnection connection, CancellationToken ct)
        => (await CollectorRuntimeSettingsStore.CurrentAsync(database, connection, null, ct))
            .TerminalStaleSeconds(appChannel?.Value.TerminalStaleSeconds ?? AppChannelOptions.DefaultTerminalStaleSeconds);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppNodeView>> ListNodesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireEnrollmentAsync(connection, null, cancellationToken);
        await AppChannelSchema.RequireDeviceStatusAsync(connection, null, cancellationToken);
        var reported = await CollectorRuntimeSettingsSchema.HasNodeReportColumnsAsync(connection, null, cancellationToken);
        var webNode = await HasWebNodeAsync(connection, null, cancellationToken);
        var webAccounts = await WebAccountsAsync(connection, webNode, null, cancellationToken);
        return (await QueryRowsAsync(connection, null, NodeSelect("", reported, webNode), cancellationToken,
            ("@stale", await TerminalStaleSecondsAsync(connection, cancellationToken)))).Select(row => NodeView(row, webAccounts)).ToArray();
    }

    /// <inheritdoc />
    public async Task<AppNodeView> GetNodeAsync(string nodeId, CancellationToken cancellationToken = default)
    {
        nodeId = RequireNodeId(nodeId);
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireEnrollmentAsync(connection, null, cancellationToken);
        await AppChannelSchema.RequireDeviceStatusAsync(connection, null, cancellationToken);
        var reported = await CollectorRuntimeSettingsSchema.HasNodeReportColumnsAsync(connection, null, cancellationToken);
        var webNode = await HasWebNodeAsync(connection, null, cancellationToken);
        var row = await QuerySingleAsync(connection, null, NodeSelect("WHERE n.node_id = @node", reported, webNode), cancellationToken, ("@node", nodeId),
                ("@stale", await TerminalStaleSecondsAsync(connection, cancellationToken)))
            ?? throw new CollectorStoreException("APP_NODE_NOT_FOUND", "采集节点不存在。", 404);
        return NodeView(row, await WebAccountsAsync(connection, webNode, row[0], cancellationToken));
    }

    // channel: the binding channel expression (AppBindingChannelSql.ChannelColumnAsync; the constant 'app' before 090).
    private static string BindingSelect(string where, string channel) => $"""
        SELECT BIN_TO_UUID(id), node_id, device_id, platform_code, account_label, app_package, reviewed_app_version, installed_app_version,
               android_version, status, stop_reason, {Iso("stopped_at")},
               CASE WHEN stopped_at IS NULL THEN NULL ELSE GREATEST(0, TIMESTAMPDIFF(SECOND, stopped_at, UTC_TIMESTAMP(6))) END,
               {Iso("NULLIF(GREATEST(UTC_TIMESTAMP(6), IFNULL(cooldown_until, UTC_TIMESTAMP(6)), IFNULL(fence.until_at, UTC_TIMESTAMP(6))), UTC_TIMESTAMP(6))")},
               last_seen_at IS NULL OR last_seen_at <= UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.BindingOfflineMinutes} MINUTE,
               {Iso("last_seen_at")}, {Iso("last_leased_at")}, {Iso("last_success_at")}, {AppPoolRules.DeviceCooldownSeconds}, NULL,
               {Iso("created_at")}, {Iso("updated_at")}, approved_at IS NULL, {Iso("approved_at")}, {channel}
        FROM collector_app_bindings
        {DeviceFenceJoin}
          ON fence.fence_node = node_id AND fence.fence_device = device_id
        {where}
        ORDER BY platform_code, node_id, device_id;
        """;

    private static AppBindingAdminView BindingView(string[] row)
        => new(Guid.Parse(row[0]), row[1], row[2], row[3], row[4], row[5], AppAdminSql.Text(row[6]), AppAdminSql.Text(row[7]),
            AppAdminSql.Text(row[8]), row[9] == "active" ? AppBindingStatus.Active : AppBindingStatus.Stopped,
            AppContractNames.TryParse<AppBindingStopReason>(row[10], out var reason) ? reason : null, ParseIsoOrNull(row[11]),
            row[12].Length == 0 ? null : AppAdminSql.Long(row[12]), ParseIsoOrNull(row[13]), Flag(row[14]), ParseIsoOrNull(row[15]),
            ParseIsoOrNull(row[16]), ParseIsoOrNull(row[17]), Int(row[18]), AppAdminSql.IntOrNull(row[19]), ParseIso(row[20]), ParseIso(row[21]))
        { ApprovalPending = Flag(row[22]), ApprovedAt = ParseIsoOrNull(row[23]), Channel = row[24] };

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppBindingAdminView>> ListBindingsAsync(string? nodeId, string? platformCode, AppBindingStatus? status,
        CancellationToken cancellationToken = default)
    {
        var conditions = new List<string>();
        var parameters = new List<object>();
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            conditions.Add("node_id = @node");
            parameters.Add(("@node", RequireNodeId(nodeId)));
        }
        if (!string.IsNullOrWhiteSpace(platformCode))
        {
            conditions.Add("platform_code = @platform");
            parameters.Add(("@platform", AppAdminSql.RequirePlatform(platformCode)));
        }
        if (status is { } value)
        {
            conditions.Add("status = @status");
            parameters.Add(("@status", AppContractNames.ToStorage(value)));
        }
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireDeviceDispatchAsync(connection, null, cancellationToken);
        await AppChannelSchema.RequireBindingApprovalAsync(connection, null, cancellationToken);
        var where = conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", conditions);
        var channel = await AppBindingChannelSql.ChannelColumnAsync(connection, null, "", cancellationToken);
        return (await QueryRowsAsync(connection, null, BindingSelect(where, channel), cancellationToken, [.. parameters])).Select(BindingView).ToArray();
    }

    /// <inheritdoc />
    public async Task<AppBindingAdminView> GetBindingAsync(Guid bindingId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireDeviceDispatchAsync(connection, null, cancellationToken);
        await AppChannelSchema.RequireBindingApprovalAsync(connection, null, cancellationToken);
        var channel = await AppBindingChannelSql.ChannelColumnAsync(connection, null, "", cancellationToken);
        var row = await QuerySingleAsync(connection, null, BindingSelect("WHERE id = UUID_TO_BIN(@id)", channel), cancellationToken,
                ("@id", bindingId.ToString()))
            ?? throw new CollectorStoreException("APP_BINDING_NOT_FOUND", "绑定不存在。", 404);
        return BindingView(row);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPlatformStateView>> ListPlatformsAsync(CancellationToken cancellationToken = default,
        CycleChannel channel = CycleChannel.App)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        if (channel == CycleChannel.Web) return await ListWebPlatformsAsync(connection, cancellationToken);
        var states = (await QueryRowsAsync(connection, null, $"""
                SELECT platform_code, 0, NULL, {Iso("last_dispatched_at")}, paused_at IS NOT NULL, {Iso("paused_at")}, pause_reason
                FROM collector_app_platform_states;
                """, cancellationToken))
            .ToDictionary(row => row[0], StringComparer.Ordinal);
        var entries = (await QueryRowsAsync(connection, null, $"""
                SELECT platform_code, enabled, COALESCE(unavailable_reason, '') FROM collector_platform_entries
                WHERE channel = '{AppChannel}' AND region = 'cn' ORDER BY platform_code, version DESC;
                """, cancellationToken))
            .GroupBy(row => row[0], StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        // 075: each platform's deep-thinking switch and its usable bindings that declared the answer-mode switch (the bindings a
        // switched-on platform hands its tasks to). Before 075 every platform reads as switched off with no such binding.
        var modes = new Dictionary<string, (bool Control, int Capable)>(StringComparer.Ordinal);
        if (await AppChannelSchema.HasAnswerModeControlAsync(connection, null, cancellationToken))
            foreach (var row in await QueryRowsAsync(connection, null, $"""
                    SELECT p.platform_code, p.answer_mode_control,
                           (SELECT COUNT(*) FROM collector_app_bindings b WHERE b.platform_code = p.platform_code AND b.answer_mode_control = 1
                              AND b.status = 'active' AND b.approved_at IS NOT NULL AND b.last_seen_at > UTC_TIMESTAMP(6) - INTERVAL @offline MINUTE
                              {await AppBindingChannelSql.AppOnlyAsync(connection, null, "b", cancellationToken)})
                    FROM collector_app_platform_states p;
                    """, cancellationToken, ("@offline", AppPoolRules.BindingOfflineMinutes)))
                modes[row[0]] = (Flag(row[1]), Int(row[2]));
        var result = new List<AppPlatformStateView>();
        foreach (var platform in AppChannelDefinition.Platforms)
        {
            var (available, reason) = EntryState(entries.GetValueOrDefault(platform.Code, []));
            var (control, capable) = modes.GetValueOrDefault(platform.Code);
            // A missing gate row reads as the column defaults (the lease path creates it the same way).
            if (states.TryGetValue(platform.Code, out var state))
                result.Add(new AppPlatformStateView(platform.Code, platform.DisplayName, Int(state[1]), AppAdminSql.IntOrNull(state[2]),
                    ParseIsoOrNull(state[3]), Flag(state[4]), ParseIsoOrNull(state[5]), AppAdminSql.Text(state[6]), available, reason,
                    !available && reason == AppUnavailableReasons.EmulatorRejected) { AnswerModeControl = control, AnswerModeCapableBindings = capable });
            else
                result.Add(new AppPlatformStateView(platform.Code, platform.DisplayName, 0, null, null, false, null, null, available, reason,
                    !available && reason == AppUnavailableReasons.EmulatorRejected));
        }
        return result;
    }

    // The web channel has a pause and an entry, nothing else the App gate has. Before 093 its platforms cannot be paused.
    private static async Task<IReadOnlyList<AppPlatformStateView>> ListWebPlatformsAsync(MySqlConnection connection, CancellationToken ct)
    {
        var paused = !await PlatformRouteSchema.IsMigratedAsync(connection, null, ct) ? []
            : (await QueryRowsAsync(connection, null, $"""
                SELECT platform_code, {Iso("paused_at")}, pause_reason FROM collector_web_platform_states WHERE paused_at IS NOT NULL;
                """, ct)).ToDictionary(row => row[0], StringComparer.Ordinal);
        var dispatched = (await QueryRowsAsync(connection, null, $"""
            SELECT platform_code, {Iso("MAX(last_leased_at)")} FROM collector_app_bindings
            WHERE TRUE{await AppBindingChannelSql.WebOnlyAsync(connection, null, "", ct)} GROUP BY platform_code;
            """, ct)).ToDictionary(row => row[0], row => ParseIsoOrNull(row[1]), StringComparer.Ordinal);
        var entries = (await QueryRowsAsync(connection, null, $"""
            SELECT platform_code, enabled, COALESCE(unavailable_reason, '') FROM collector_platform_entries
            WHERE channel = '{WebNodeTaskChannel}' AND region = 'cn' ORDER BY platform_code, version DESC;
            """, ct)).ToLookup(row => row[0], StringComparer.Ordinal);
        return AppChannelDefinition.Platforms.Select(platform =>
        {
            var (available, reason) = EntryState([.. entries[platform.Code]]);
            var state = paused.GetValueOrDefault(platform.Code);
            return new AppPlatformStateView(platform.Code, platform.DisplayName, 0, null, dispatched.GetValueOrDefault(platform.Code), state is not null,
                state is null ? null : ParseIsoOrNull(state[1]), state is null ? null : AppAdminSql.Text(state[2]), available, reason, false)
            { Channel = PlatformRouteChannel.Web };
        }).ToArray();
    }

    /// <summary>
    /// 入口是否可用（任一 consumer_app 入口启用，与领取路径的判断相同）；不可用时的原因取版本最高的那条停用入口的原因。
    /// 行按版本倒序：platform_code | enabled | unavailable_reason。
    /// </summary>
    internal static (bool Available, string? Reason) EntryState(IReadOnlyList<string[]> entries)
    {
        if (entries.Any(entry => Flag(entry[1]))) return (true, null);
        return (false, entries.Select(entry => AppAdminSql.Text(entry[2])).FirstOrDefault());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPlatformQueueView>> GetQueueAsync(CancellationToken cancellationToken = default,
        CycleChannel channel = CycleChannel.App)
    {
        // Web: what the web lease could return (an expired web lease is never handed out again).
        var (tasks, waiting) = channel == CycleChannel.Web
            ? ($"channel = '{WebNodeTaskChannel}' AND required_web_executor = '{WebNodeExecutor}'",
                "(deadline_at IS NULL OR deadline_at > UTC_TIMESTAMP(6)) AND status IN ('pending', 'retryable_failed')")
            : ($"channel = '{AppChannel}'", $"deadline_at > UTC_TIMESTAMP(6) AND {LeasableStatus}");
        await using var connection = await OpenMigratedAsync(cancellationToken);
        // Waiting: what a lease could still return (backoff included, any tenant). In progress: an unexpired lease, whatever the deadline.
        var rows = (await QueryRowsAsync(connection, null, $"""
                SELECT platform_code,
                       COALESCE(SUM({waiting}), 0),
                       COALESCE(SUM(status IN ('leased', 'collecting') AND lease_until > UTC_TIMESTAMP(6)), 0)
                FROM collector_tasks
                WHERE {tasks} AND status IN ('pending', 'retryable_failed', 'leased', 'collecting')
                GROUP BY platform_code;
                """, cancellationToken))
            .ToDictionary(row => row[0], StringComparer.Ordinal);
        return AppChannelDefinition.Engines.Select(engine => rows.TryGetValue(engine, out var row)
            ? new AppPlatformQueueView(engine, AppAdminSql.Long(row[1]), AppAdminSql.Long(row[2]))
            : new AppPlatformQueueView(engine, 0, 0)).ToArray();
    }

    /// <inheritdoc />
    public async Task<AppTaskAttemptsView> GetTaskAttemptsAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await AppChannelSchema.RequireDeviceDispatchAsync(connection, null, cancellationToken);
        var id = ("@id", (object)taskId.ToString());
        // The check gives the reason of a task that was not collected; neither the question nor the answer is read.
        var task = await QuerySingleAsync(connection, null, $"""
            SELECT task.platform_code, task.status, task.lease_version, task.last_error_code, {Iso("task.deadline_at")},
                   {Iso("task.completed_at")}, chk.status, chk.error_code
            FROM collector_tasks task
            LEFT JOIN visibility_checks chk ON chk.id = task.check_id
            WHERE task.id = UUID_TO_BIN(@id) AND {NodeTaskSql("task")};
            """, cancellationToken, id);
        // Every task of the node protocol, whichever channel it is on now: a transfer moves a task from one to the other and its attempts on
        // both are here. A task of the old desktop web is not one of them: this route does not say whether it exists.
        if (task is null) throw new CollectorStoreException("APP_TASK_NOT_FOUND", "App 采集任务不存在。", 404);
        // One row per lease. The accepted result is found through its submission, which carries the lease version it was
        // submitted under; a late or repeated submission of another lease is stored as stale or duplicate, never accepted.
        // 079: the optional failure detail; NULL before it.
        var detail = await AppChannelSchema.HasCollectorWaitAsync(connection, null, cancellationToken) ? "a.failure_detail" : "NULL";
        var channel = await AppBindingChannelSql.ChannelColumnAsync(connection, null, "b", cancellationToken);
        var attempts = (await QueryRowsAsync(connection, null, $"""
                SELECT a.lease_version, a.node_id, a.device_id, BIN_TO_UUID(a.binding_id), COALESCE(b.platform_code, @platform), b.account_label,
                       {Iso("a.leased_at")}, {Iso("a.lease_until")}, a.send_state, {Iso("a.sent_at")}, a.failure_code, {Iso("a.failed_at")},
                       EXISTS (SELECT 1 FROM collector_result_submissions s
                               WHERE s.collector_task_id = a.task_id AND s.lease_version = a.lease_version AND s.disposition = 'accepted'),
                       {detail}, COALESCE({channel}, 'app')
                FROM collector_app_device_attempts a
                LEFT JOIN collector_app_bindings b ON b.id = a.binding_id
                WHERE a.task_id = UUID_TO_BIN(@id)
                ORDER BY a.lease_version;
                """, cancellationToken, id, ("@platform", task[0])))
            .Select(row => new AppTaskAttemptView(Int(row[0]), row[1], row[2], Guid.Parse(row[3]), row[4], AppAdminSql.Text(row[5]),
                ParseIso(row[6]), ParseIso(row[7]), AppAdminSql.Text(row[8]), ParseIsoOrNull(row[9]), AppAdminSql.Text(row[10]),
                ParseIsoOrNull(row[11]), Flag(row[12]), AppAdminSql.Text(row[13])) { Channel = row[14] }).ToArray();
        var outcome = task[1] switch
        {
            "succeeded" => AppTaskAttemptsView.OutcomeCollected,
            "terminal_failed" => AppTaskAttemptsView.OutcomeNotCollected,
            _ => null,
        };
        var reason = outcome == AppTaskAttemptsView.OutcomeNotCollected && task[6] == "cancelled" && AppNotCollectedCodes.IsNotCollected(task[7])
            ? task[7]
            : null;
        return new AppTaskAttemptsView(taskId, task[0], task[1], outcome, reason, Int(task[2]), AppAdminSql.Text(task[3]), ParseIsoOrNull(task[4]),
            ParseIsoOrNull(task[5]), attempts);
    }

    /// <inheritdoc />
    public async Task<CursorPage<AppEventView>> ListEventsAsync(AppEventQuery query, string? cursor, int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        static CollectorStoreException Invalid(string message) => new("INVALID_FILTER", message, 400);
        if (limit is < 1 or > AppAdminRules.MaxEventPageSize) throw Invalid($"limit 必须在 1–{AppAdminRules.MaxEventPageSize} 之间。");
        if (query.From is { } from && query.To is { } to && from >= to) throw Invalid("from 必须早于 to。");
        var conditions = new List<string>();
        var parameters = new List<object>();
        if (query.From is { } start)
        {
            conditions.Add("occurred_at >= @from");
            parameters.Add(("@from", start.UtcDateTime));
        }
        if (query.To is { } end)
        {
            conditions.Add("occurred_at < @to");
            parameters.Add(("@to", end.UtcDateTime));
        }
        if (!string.IsNullOrWhiteSpace(query.NodeId))
        {
            if (query.NodeId.Trim().Length > 128) throw Invalid("nodeId 最多 128 个字符。");
            conditions.Add("node_id = @node");
            parameters.Add(("@node", query.NodeId.Trim()));
        }
        if (query.BindingId is { } binding)
        {
            conditions.Add("binding_id = UUID_TO_BIN(@binding)");
            parameters.Add(("@binding", binding.ToString()));
        }
        if (!string.IsNullOrWhiteSpace(query.PlatformCode))
        {
            var platform = AppChannelDefinition.TryGetPlatform(query.PlatformCode)?.Code ?? throw Invalid("platformCode 不是 App 渠道的平台。");
            conditions.Add("platform_code = @platform");
            parameters.Add(("@platform", platform));
        }
        if (!string.IsNullOrWhiteSpace(query.EventKind))
        {
            if (query.EventKind.Trim().Length > 48) throw Invalid("eventKind 最多 48 个字符。");
            conditions.Add("event_kind = @kind");
            parameters.Add(("@kind", query.EventKind.Trim()));
        }
        if (DecodeEventCursor(cursor) is { } position)
        {
            // Strictly after the last row of the previous page in (occurred_at DESC, id DESC) order.
            conditions.Add("(occurred_at < @cursorAt OR (occurred_at = @cursorAt AND id < UUID_TO_BIN(@cursorId)))");
            parameters.Add(("@cursorAt", position.At));
            parameters.Add(("@cursorId", position.Id.ToString()));
        }
        await using var connection = await OpenMigratedAsync(cancellationToken);
        var rows = await QueryRowsAsync(connection, null, $"""
            SELECT BIN_TO_UUID(id), {Iso("occurred_at")}, event_kind, node_id, BIN_TO_UUID(binding_id), platform_code, BIN_TO_UUID(task_id), actor,
                   CAST(detail AS CHAR), DATE_FORMAT(occurred_at, '%Y-%m-%d %H:%i:%s.%f')
            FROM collector_app_events
            {(conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", conditions))}
            ORDER BY occurred_at DESC, id DESC
            LIMIT {limit + 1};
            """, cancellationToken, [.. parameters]);
        var items = rows.Take(limit).Select(row => new AppEventView(Guid.Parse(row[0]), ParseIso(row[1]), row[2], AppAdminSql.Text(row[3]),
            row[4].Length == 0 ? null : Guid.Parse(row[4]), AppAdminSql.Text(row[5]), row[6].Length == 0 ? null : Guid.Parse(row[6]), row[7],
            Detail(row[8]))).ToArray();
        var next = rows.Count > limit ? EncodeEventCursor(rows[limit - 1][9], items[^1].Id) : null;
        return new CursorPage<AppEventView>(items, next);
    }

    private static JsonElement? Detail(string json)
    {
        if (json.Length == 0) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // The cursor carries the full microsecond time of the last row (the response time has milliseconds only) and its id.
    private static string EncodeEventCursor(string occurredAt, Guid id)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{occurredAt}|{id}"));

    private static (DateTime At, Guid Id)? DecodeEventCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|', 2);
            if (parts.Length == 2
                && DateTime.TryParseExact(parts[0], "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                && Guid.TryParse(parts[1], out var id))
                return (at, id);
        }
        catch (FormatException)
        {
        }
        throw new CollectorStoreException("INVALID_CURSOR", "游标无效。", 400);
    }
}
