using System.Collections.Concurrent;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.CollectorSessionDispatch;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页节点（迁移 090，collector/docs/12-19-web-camoufox-cn/prd.md）：网页节点用 App 节点协议工作，一个浏览器账号 × 平台是一条
/// channel='web' 的绑定。它只领取 web_node 任务（channel='consumer_web' 且 required_web_executor='web_node'）：管理员发起的测试运行，
/// 以及网页端监控计划的周期任务（12-21-web-channel-monitoring，积分已在时隙展开时整批预留）。不经过 App 的开放租户范围、领取时预留、
/// 回答模式闸门、重试预算和设备冷却；App 绑定的行为完全不变。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    /// <summary>网页节点任务的渠道（与旧桌面网页相同，靠执行器区分）。</summary>
    internal const string WebNodeTaskChannel = "consumer_web";

    /// <summary>网页节点任务的执行器标记（collector_tasks.required_web_executor）。</summary>
    internal const string WebNodeExecutor = "web_node";

    /// <summary>网页节点回答的采集方式：与旧桌面网页相同记为 scraped，统计口径归「网页」（AnalyticsCollectionScope）。</summary>
    internal const string WebNodeCaptureMode = "scraped";

    /// <summary>绑定渠道：网页。</summary>
    internal const string WebBindingChannel = "web";

    /// <summary>绑定渠道：App（默认）。</summary>
    internal const string AppBindingChannel = "app";

    /// <summary>090 未执行时，网页绑定上报与网页领取返回的错误码。</summary>
    internal const string WebNodeNotMigratedCode = "WEB_NODE_SCHEMA_NOT_MIGRATED";

    /// <summary>节点协议可以处理的任务（App 任务，或网页节点任务）；<paramref name="alias"/> 为表别名，可为空。</summary>
    internal static string NodeTaskSql(string alias = "")
    {
        var p = alias.Length == 0 ? "" : alias + ".";
        return $"({p}channel = '{AppChannel}' OR ({p}channel = '{WebNodeTaskChannel}' AND {p}required_web_executor = '{WebNodeExecutor}'))";
    }

    /// <summary>网页节点任务（<see cref="IsWebNodeTask"/> 的 SQL 形式）；<paramref name="alias"/> 为表别名。</summary>
    internal static string WebNodeTaskSql(string alias)
        => $"({alias}.channel = '{WebNodeTaskChannel}' AND {alias}.required_web_executor = '{WebNodeExecutor}')";

    /// <summary>任务是否属于这条绑定的渠道：App 绑定只碰 App 任务，网页绑定只碰网页节点任务。</summary>
    internal static bool TaskMatchesBinding(string bindingChannel, string taskChannel, string? executor)
        => bindingChannel == WebBindingChannel
            ? taskChannel == WebNodeTaskChannel && executor == WebNodeExecutor
            : taskChannel == AppChannel;

    /// <summary>任务是否是网页节点任务。</summary>
    internal static bool IsWebNodeTask(string taskChannel, string? executor)
        => taskChannel == WebNodeTaskChannel && executor == WebNodeExecutor;

    private static readonly ConcurrentDictionary<string, bool> WebNodeMigrated = new(StringComparer.Ordinal);

    /// <summary>
    /// 090 是否已执行：collector_app_bindings.channel 存在，并且 ck_android_web_executor 已放宽到 web_node（090 的第一步）。
    /// 肯定的结果按「数据源 / 库名」缓存，否定的结果每次重新探测。
    /// </summary>
    internal static async Task<bool> HasWebNodeAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        var key = $"{c.DataSource}/{c.Database}";
        if (WebNodeMigrated.ContainsKey(key)) return true;
        await using var query = new MySqlCommand("""
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE()
                      AND table_name = 'collector_app_bindings' AND column_name = 'channel')
                 + (SELECT COUNT(*) FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                      AND constraint_name = 'ck_android_web_executor' AND check_clause LIKE '%web\_node%');
            """, c, t);
        if (Convert.ToInt32(await query.ExecuteScalarAsync(ct)) != 2) return false;
        WebNodeMigrated.TryAdd(key, true);
        return true;
    }

    internal static CollectorStoreException WebNodeMissing()
        => new(WebNodeNotMigratedCode, "网页节点所需的迁移 090 尚未执行。", 503);

    /// <summary>
    /// 网页绑定的领取（绑定已加锁、已批准、active、不在冷却中）。一个账号同一时刻最多一单；平台的 consumer_web 入口必须启用
    /// （否则返回 platform_unavailable），且该平台的网页端没有被运营暂停（否则返回 platform_paused）；只领 pending / retryable_failed、到了下次尝试时间、未过截止时间的网页节点任务，
    /// 按排队序号（fair_rank，每个品牌的第 1 条提问先于任何品牌的第 2 条）再按创建时间排。先找这个账号在避让窗口内
    /// 没有问过的题（<see cref="WebAccountRotationRules"/>，按题目文字，跨品牌）；一条都没有时，再从问过的题里领没有别的在线账号可换、
    /// 或已经等得够久的，所以避让不会让任务没人能领。刚刚问过或刚刚没有发出的那一题先让给别的账号。
    /// 租约已过期的任务由 Worker 的租约扫描放回队列、转备用或结束（<see cref="WebAccountRotation"/>），领取本身不接手。
    /// 领取时不预留积分：网页端监控任务在时隙展开时已整批预留，管理员测试运行不计费。
    /// </summary>
    private static async Task<Outcome<AppLeaseResult>> WebLeaseAsync(MySqlConnection c, MySqlTransaction t, AppLeaseCommand command,
        BindingRow binding, CancellationToken ct)
    {
        var id = ("@id", (object)binding.Id.ToString());
        var busy = await QuerySingleAsync(c, t, $"""
            SELECT COALESCE(MAX(TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), lease_until)) / 1000000, 0)
            FROM collector_tasks
            WHERE lease_app_binding_id = UUID_TO_BIN(@id) AND {NodeTaskSql()}
              AND status IN ('leased', 'collecting') AND lease_until > UTC_TIMESTAMP(6);
            """, ct, id);
        if (busy is not null && ParseDouble(busy[0]) > 0) return Empty(AppLeaseEmptyReason.DeviceBusy, ParseDouble(busy[0]));
        // The platform's web entry must be enabled (12-21-web-channel-monitoring), as the App lease requires its consumer_app entry.
        if (!await EntryEnabledAsync(c, t, binding.PlatformCode, ct, WebNodeTaskChannel)) return Empty(AppLeaseEmptyReason.PlatformUnavailable, null);
        // Paused by an operator (093). A plain read: the pause need not wait for a lease that is under way, the next one sees it.
        if (await PlatformRouteSchema.IsMigratedAsync(c, t, ct) && await QuerySingleAsync(c, t,
                "SELECT 1 FROM collector_web_platform_states WHERE platform_code = @platform AND paused_at IS NOT NULL;", ct,
                ("@platform", binding.PlatformCode)) is not null)
            return Empty(AppLeaseEmptyReason.PlatformPaused, null);

        if (await PickWebTaskAsync(c, t, binding, ct) is not { } picked) return Empty(AppLeaseEmptyReason.NoTask, AppPoolRules.NoTaskRetrySeconds);

        var task = ("@task", (object)picked);
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks
            SET status = 'leased', lease_version = lease_version + 1, lease_owner = @owner,
                lease_until = UTC_TIMESTAMP(6) + INTERVAL @seconds SECOND, lease_app_binding_id = UUID_TO_BIN(@id),
                attempt_count = attempt_count + 1, started_at = COALESCE(started_at, UTC_TIMESTAMP(6)),
                last_block_reason = NULL, updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@task);
            """, ct, task, id, ("@owner", command.NodeId), ("@seconds", command.LeaseSeconds));
        await ExecuteAsync(c, t, """
            INSERT INTO collector_attempts (id, tenant_id, collector_task_id, lease_version, node_id, region, event_kind, app_binding_id, created_at)
            SELECT UUID_TO_BIN(@attempt), tenant_id, id, lease_version, @node, region, 'leased', lease_app_binding_id, UTC_TIMESTAMP(6)
            FROM collector_tasks WHERE id = UUID_TO_BIN(@task);
            """, ct, task, ("@attempt", Guid.NewGuid().ToString()), ("@node", command.NodeId));
        await ExecuteAsync(c, t, """
            UPDATE collector_app_bindings SET last_leased_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);
            """, ct, id);
        // The device attempt row is what the sent and failure reports verify (one per lease), exactly as for App bindings.
        await ExecuteAsync(c, t, """
            INSERT INTO collector_app_device_attempts(task_id, lease_version, binding_id, node_id, device_id, leased_at, lease_until)
            SELECT id, lease_version, lease_app_binding_id, lease_owner, @device, UTC_TIMESTAMP(6), lease_until
            FROM collector_tasks WHERE id = UUID_TO_BIN(@task);
            """, ct, task, ("@device", binding.DeviceId));
        var leased = await ReadLeasedTaskAsync(c, t, Guid.Parse(picked), binding.Id, await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct), ct);
        await AppCollectionStore.UpdateRunStatusAsync(c, t, leased.RunId, ct);
        return Done(new AppLeaseResult(leased, null, null));
    }

    // How many candidates one read takes, and how often it is read again when other accounts hold every one of them.
    private const int WebCandidates = 50;
    private const int WebCandidateReads = 3;

    // The next web node task this account may take, locked. Found without a lock and then locked by primary key: a locking read of the queue index
    // would keep the index entries of the tasks it passes over, which the sweeps of these tasks wait for. The caller holds the binding row, so what
    // the account has asked cannot change in between; the state of the task can, and is checked again under its lock.
    private static async Task<string?> PickWebTaskAsync(MySqlConnection c, MySqlTransaction t, BindingRow binding, CancellationToken ct)
    {
        var ready = $"""
            {WebNodeTaskSql("task")} AND task.platform_code = @platform
              AND task.status IN ('pending', 'retryable_failed') AND task.next_attempt_at <= UTC_TIMESTAMP(6)
              AND (task.deadline_at IS NULL OR task.deadline_at > UTC_TIMESTAMP(6))
            """;
        for (var read = 0; read < WebCandidateReads; read++)
        {
            var candidates = await QueryRowsAsync(c, t, $"""
                SELECT BIN_TO_UUID(task.id) FROM collector_tasks task
                WHERE {ready}
                  AND {WebAccountRotationSql.Question("task")} NOT IN ({WebAccountRotationSql.AskedQuestions("@node", "@device", "UUID_TO_BIN(@id)")})
                  AND task.id NOT IN ({WebAccountRotationSql.JustFailedTasks("@node", "@device", "UUID_TO_BIN(@id)")})
                ORDER BY task.fair_rank, task.created_at, task.id
                LIMIT {WebCandidates};
                """, ct, ("@platform", binding.PlatformCode), ("@node", binding.NodeId), ("@device", binding.DeviceId), ("@id", binding.Id.ToString()));
            foreach (var candidate in candidates)
                if (await LockAsync(candidate[0])) return candidate[0];
            if (candidates.Count < WebCandidates) break;
        }
        // Nothing new for this account. A question it has asked is its again when no other account that is online could take it, or when the task has
        // waited long enough for one. Only the head of the queue is looked at: what is held back there is taken by the others, or free in a while.
        // One by one, so that the first that may be taken ends the search: comparing a question with every account is the costly part.
        var again = await QueryRowsAsync(c, t, $"""
            SELECT BIN_TO_UUID(task.id), task.created_at <= UTC_TIMESTAMP(6) - INTERVAL {WebAccountRotationRules.HoldMinutes} MINUTE FROM collector_tasks task
            WHERE {ready}
              AND {WebAccountRotationSql.Question("task")} NOT IN ({WebAccountRotationSql.JustAskedQuestions("@node", "@device", "UUID_TO_BIN(@id)")})
              AND task.id NOT IN ({WebAccountRotationSql.JustFailedTasks("@node", "@device", "UUID_TO_BIN(@id)")})
            ORDER BY task.fair_rank, task.created_at, task.id
            LIMIT {WebCandidates};
            """, ct, ("@platform", binding.PlatformCode), ("@node", binding.NodeId), ("@device", binding.DeviceId), ("@id", binding.Id.ToString()));
        foreach (var candidate in again)
            if ((Flag(candidate[1]) || !await AnotherMayAskAsync(candidate[0])) && await LockAsync(candidate[0])) return candidate[0];
        return null;

        async Task<bool> AnotherMayAskAsync(string task) => await QuerySingleAsync(c, t, $"""
            SELECT 1 FROM collector_tasks task WHERE task.id = UUID_TO_BIN(@task)
              AND {WebAccountRotationSql.AccountLeft("task", $" AND {WebAccountRotationSql.Online("b")}")};
            """, ct, ("@task", task)) is not null;

        async Task<bool> LockAsync(string task) => await QuerySingleAsync(c, t, $"""
            SELECT 1 FROM collector_tasks task FORCE INDEX (PRIMARY) WHERE task.id = UUID_TO_BIN(@task) AND {ready} FOR UPDATE SKIP LOCKED;
            """, ct, ("@task", task), ("@platform", binding.PlatformCode)) is not null;
    }
}
