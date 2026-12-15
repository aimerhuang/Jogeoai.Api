using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 正式领取（<see cref="AppCollectorPoolStore"/> 的 LeaseAsync）与候选探测（<see cref="AppCandidateQuery"/>）共用的 SQL 谓词片段。
/// 两边必须引用同一份文本，避免「探测说能领、领取却领不到」的口径漂移；领取在事务内加锁执行，探测无事务、不加锁。
/// 任务表别名固定为 <c>task</c>。
/// </summary>
internal static class AppDispatchSql
{
    /// <summary>App 渠道（consumer_app）。</summary>
    internal const string Channel = AppChannelDefinition.CollectorChannel;

    // design 6.4: a lease that ran out with no result and no failure report counts as that attempt's failure, so the task is
    // leasable again; the device that held it is kept away by its attempt row.
    /// <summary>可领取的任务状态（含租约已过期的 leased / collecting）。</summary>
    internal const string LeasableStatus =
        "(status IN ('pending', 'retryable_failed') OR (status IN ('leased', 'collecting') AND lease_until <= UTC_TIMESTAMP(6)))";

    // An unresolved device could have sent until its lease ended; this is a fence, not a fabricated sent_at. The row of an
    // expired lease stays unresolved after the task moved on, so that device's cooldown keeps running from the old lease_until.
    /// <summary>一条设备尝试最晚可能发题的时刻（设备冷却的起点）；确认未发题时为 NULL。</summary>
    internal const string LastPossibleSend =
        "CASE WHEN sent_at IS NOT NULL THEN sent_at WHEN send_state = 'unknown' THEN failed_at WHEN send_state IS NULL THEN lease_until END";

    /// <summary><see cref="LastPossibleSend"/> 的带表别名版本（<paramref name="alias"/> 为别名，不含点）。</summary>
    internal static string LastPossibleSendOf(string alias)
        => $"CASE WHEN {alias}.sent_at IS NOT NULL THEN {alias}.sent_at WHEN {alias}.send_state = 'unknown' THEN {alias}.failed_at "
            + $"WHEN {alias}.send_state IS NULL THEN {alias}.lease_until END";

    /// <summary>检测已有 held 的积分预留（重新排队的任务不需要新的积分）。</summary>
    internal const string HeldItemExists = """
        EXISTS (SELECT 1 FROM monitoring_credit_items held
                WHERE held.tenant_id = task.tenant_id AND held.check_id = task.check_id AND held.status = 'held')
        """;

    /// <summary>
    /// 租户此刻付不起这一次检测（不加锁读取；正式预留时在锁内再查一次）。迁移 075 起价格按任务自身（深度 15，其余 10）。
    /// 参数：@price，075 之后另有 @deepPrice（<see cref="PriceParameters"/>）。
    /// </summary>
    internal static string TenantLacksCredit(bool answerModes)
        => "COALESCE((SELECT account.available_credits FROM credit_accounts account WHERE account.tenant_id = task.tenant_id), 0) < "
            + (answerModes ? $"CASE WHEN task.required_answer_mode = '{AnswerModeRules.Deep}' THEN @deepPrice ELSE @price END" : "@price");

    /// <summary><see cref="TenantLacksCredit"/> 的价格参数（075 之前不引用 @deepPrice）。</summary>
    internal static IEnumerable<object> PriceParameters()
        => [("@price", AppChannelPricing.UnitPrice(AnswerMode.Fast)), ("@deepPrice", AppChannelPricing.UnitPrice(AnswerMode.Deep))];

    /// <summary>
    /// 设备对任务的排除与未发题上限（design 6.4，12-02-app-not-sent-retry-and-coverage）：这台设备（节点 + 虚机）已发题、可能已发题或
    /// 没有回报的尝试排除该任务；确认未发题（not_sent）的尝试不排除，但最多 @maxNotSent 次；@notSentGap 秒（大于 0 时，重试预算开启）内
    /// 有过一次未发题尝试的也暂不派回同一设备。<paramref name="node"/> 与 <paramref name="device"/> 是 SQL 表达式（参数或列）。
    /// </summary>
    internal static string DeviceMayTake(string node, string device, bool notSentGap)
        => $"""
            NOT EXISTS (SELECT 1 FROM collector_app_device_attempts prev WHERE prev.task_id = task.id
                   AND prev.node_id = {node} AND prev.device_id = {device}
                   AND (prev.sent_at IS NOT NULL OR prev.send_state IS NULL OR prev.send_state <> 'not_sent'))
              AND (SELECT COUNT(*) FROM collector_app_device_attempts prev WHERE prev.task_id = task.id
                   AND prev.node_id = {node} AND prev.device_id = {device}
                   AND prev.send_state = 'not_sent' AND prev.sent_at IS NULL) < @maxNotSent
            """
            + (notSentGap
                ? $"""

                  AND NOT EXISTS (SELECT 1 FROM collector_app_device_attempts gap WHERE gap.task_id = task.id
                       AND gap.node_id = {node} AND gap.device_id = {device} AND gap.send_state = 'not_sent' AND gap.sent_at IS NULL
                       AND gap.failed_at > UTC_TIMESTAMP(6) - INTERVAL @notSentGap SECOND)
                  """
                : "");

    /// <summary><see cref="DeviceMayTake"/> 的参数。</summary>
    internal static IEnumerable<object> DeviceMayTakeParameters(AppRetryPolicy policy)
        => [("@maxNotSent", policy.NotSentCap), ("@notSentGap", policy.NotSentGap)];

    /// <summary>
    /// 这台设备此刻在发题冷却中（同一节点同一虚机最近一次可能的发题之后不足 100 秒）：与领取第 5 步「MAX(最晚可能发题) + 100 秒 &gt; 现在」等价。
    /// </summary>
    internal static string DeviceCoolingDown(string node, string device) => $"""
        EXISTS (SELECT 1 FROM collector_app_device_attempts cool
                WHERE cool.node_id = {node} AND cool.device_id = {device}
                  AND cool.lease_until > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.DeviceCooldownSeconds} SECOND
                  AND ({LastPossibleSendOf("cool")}) + INTERVAL {AppPoolRules.DeviceCooldownSeconds} SECOND > UTC_TIMESTAMP(6))
        """;

    /// <summary>这台设备的某个绑定此刻持有未过期的租约（一台设备一次一单）。</summary>
    internal static string DeviceBusy(string node, string device) => $"""
        EXISTS (SELECT 1 FROM collector_app_bindings held_b
                JOIN collector_tasks held_t ON held_t.channel = '{Channel}' AND held_t.platform_code = held_b.platform_code
                    AND held_t.status IN ('leased', 'collecting') AND held_t.lease_app_binding_id = held_b.id
                WHERE held_b.node_id = {node} AND held_b.device_id = {device} AND held_t.lease_until > UTC_TIMESTAMP(6))
        """;
}
