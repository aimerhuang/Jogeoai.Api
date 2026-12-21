using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 候选探测的只读查询（POST tasks/wait 的后台探测）：无事务、不加锁、不写入，READ COMMITTED 自动提交的普通读。
/// 每轮先用一条 EXISTS 判断开放租户（名单，或开关开启时的全部租户）里是否有此刻可领的 App 任务；有时再用两条聚合查询读出全部等待节点名下的候选绑定和每个平台的可领任务数。
/// 查询次数与等待终端数、绑定数无关。谓词与正式领取共用 <see cref="AppDispatchSql"/>；提示不是租约，正式领取仍在 /leases 内原子校验。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="appChannel">App 渠道的开放范围与重试预算。</param>
public sealed class AppCandidateQuery(MySqlDatabase database, IOptions<AppChannelOptions>? appChannel = null) : IAppCandidateQuery
{
    private const string Channel = AppDispatchSql.Channel;

    /// <inheritdoc />
    public async Task<AppCandidateSnapshot?> ProbeAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken = default)
    {
        var tenants = appChannel?.Value.Scope() ?? AppTenantScope.Closed;
        if (nodeIds.Count == 0 || tenants.IsEmpty) return null;
        await using var c = database.CreateConnection();
        await c.OpenAsync(cancellationToken);
        if (!await AppChannelSchema.IsMigratedAsync(c, null, cancellationToken) || !await AppChannelSchema.HasEnrollmentAsync(c, null, cancellationToken)
            || !await AppChannelSchema.HasBindingApprovalAsync(c, null, cancellationToken)) return null;
        // The list as "task.tenant_id IN (…)" (the text it always was), TRUE when the channel is open to every tenant.
        object[] tenantParameters = [.. tenants.Parameters("tenant").Select(parameter => (object)parameter)];
        var waiting = $"""
            task.channel = '{Channel}' AND {tenants.Filter("task.tenant_id", "tenant")}
              AND task.deadline_at > UTC_TIMESTAMP(6) AND {AppDispatchSql.ReadyForDispatch} AND {AppDispatchSql.LeasableStatus.Replace("status", "task.status").Replace("lease_until", "task.lease_until")}
            """;

        // 1. Cheap pre-check: is anything leasable at all?
        if (await QuerySingleAsync(c, null, $"SELECT 1 FROM collector_tasks task WHERE {waiting} LIMIT 1;", cancellationToken, tenantParameters) is null)
            return null;

        // 2. Leasable tasks per platform, counted up to 64 (only used to trim the hints).
        var counts = (await QueryRowsAsync(c, null, $"""
            SELECT platform_code, LEAST(COUNT(*), {AppCandidateWaitRules.MaxPlatformTaskCount})
            FROM collector_tasks task WHERE {waiting}
            GROUP BY platform_code;
            """, cancellationToken, tenantParameters))
            .ToDictionary(row => row[0], row => int.Parse(row[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);
        if (counts.Count == 0) return null;

        // 3. The bindings of the waiting nodes that could take one now (lease), or that stopped as device_offline and could be
        // rechecked because their platform has work. Same conditions as a lease, without its locks and without its writes.
        var answerModes = await AppChannelSchema.HasAnswerModeControlAsync(c, null, cancellationToken);
        var policy = appChannel?.Value.RetryPolicy is { Enabled: true } options && await AppChannelSchema.HasCollectorWaitAsync(c, null, cancellationToken)
            ? options.ToPolicy()
            : AppRetryPolicy.Disabled;
        var nodes = nodeIds.Distinct(StringComparer.Ordinal).ToArray();
        var nodeList = string.Join(", ", nodes.Select((_, i) => $"@node{i}"));
        var modeFilter = answerModes ? " AND (task.required_answer_mode IS NULL OR (ps.answer_mode_control = 1 AND b.answer_mode_control = 1))" : "";
        // 090: a web account of a waiting node cannot take an App task (TaskMatchesBinding); it is never an App candidate.
        var appOnly = await AppBindingChannelSql.AppOnlyAsync(c, null, "b", cancellationToken);
        var rows = await QueryRowsAsync(c, null, $"""
            SELECT b.node_id, BIN_TO_UUID(b.id), b.device_id, b.platform_code, b.status = 'active'
            FROM collector_app_bindings b
            JOIN collector_app_nodes n ON n.node_id = b.node_id AND n.status = 'active'
            JOIN collector_app_devices d ON d.node_id = b.node_id AND d.device_id = b.device_id
            JOIN collector_app_platform_states ps ON ps.platform_code = b.platform_code AND ps.paused_at IS NULL
            WHERE b.node_id IN ({nodeList}) AND b.approved_at IS NOT NULL{appOnly}
              AND ((b.status = 'active' AND (b.cooldown_until IS NULL OR b.cooldown_until <= UTC_TIMESTAMP(6)))
                   OR (b.status = 'stopped' AND b.stop_reason = 'device_offline'))
              AND EXISTS (SELECT 1 FROM collector_platform_entries e WHERE e.platform_code = b.platform_code AND e.channel = '{Channel}'
                          AND e.region = 'cn' AND e.enabled = TRUE)
              AND NOT {AppDispatchSql.DeviceBusy("b.node_id", "b.device_id")}
              AND NOT {AppDispatchSql.DeviceCoolingDown("b.node_id", "b.device_id")}
              AND EXISTS (SELECT 1 FROM collector_tasks task
                          WHERE task.platform_code = b.platform_code AND {waiting}{modeFilter}
                            AND {AppDispatchSql.DeviceMayTake("b.node_id", "b.device_id", policy.NotSentGap > 0)}
                            AND ({AppDispatchSql.HeldItemExists} OR NOT {AppDispatchSql.TenantLacksCredit(answerModes)}))
            ORDER BY b.node_id, b.device_id, b.platform_code;
            """, cancellationToken, [.. nodes.Select((id, i) => (object)($"@node{i}", id)), .. tenantParameters,
                .. AppDispatchSql.PriceParameters(), .. AppDispatchSql.DeviceMayTakeParameters(policy)]);
        var candidates = rows.Select(row => new AppCandidate(row[0], Guid.Parse(row[1]), row[2], row[3],
            row[4] is "1" or "True" or "true" ? AppCandidateKind.Lease : AppCandidateKind.Recheck)).ToArray();
        return new AppCandidateSnapshot(candidates, counts);
    }
}
