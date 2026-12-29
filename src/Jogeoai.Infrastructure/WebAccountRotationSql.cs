using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 网页号池规则（<see cref="WebAccountRotationRules"/>）的 SQL 片段。领取、失败上报、租约扫描、转备用、截止、补采与告警都引用这里，不各写一份。
/// 需要迁移 090（绑定的 channel 列）。
/// </summary>
internal static class WebAccountRotationSql
{
    /// <summary>避让窗口的起点：北京时间今天往前 <see cref="WebAccountRotationRules.WindowDays"/> − 1 天的零点（UTC）。</summary>
    internal static readonly string WindowStart =
        $"({CollectorSessionDispatch.ShanghaiDayStartSql} - INTERVAL {WebAccountRotationRules.WindowDays - 1} DAY)";

    // The rule of PlatformRouteRules.IsEnabledAccount, spelled out for SQL from the rule itself.
    private static readonly string RecoveringReasons = string.Join(", ", Enum.GetValues<AppBindingStopReason>()
        .Where(reason => PlatformRouteRules.IsEnabledAccount(approved: true, nodeActive: true, reason)).Select(reason => $"'{AppContractNames.ToStorage(reason)}'"));

    /// <summary>
    /// 账号可用（<see cref="PlatformRouteRules.IsEnabledAccount"/>，且不在冷却中）；<paramref name="b"/>、<paramref name="n"/> 为绑定与节点的别名。
    /// 暂时离线的账号也算：设备恢复后就能继续，任务等到切换时刻再转备用。
    /// </summary>
    internal static string Usable(string b, string n) => $"""
        ({b}.channel = '{AppCollectorPoolStore.WebBindingChannel}' AND {b}.approved_at IS NOT NULL AND {n}.status = 'active'
         AND ({b}.stop_reason IS NULL OR {b}.stop_reason IN ({RecoveringReasons}))
         AND ({b}.cooldown_until IS NULL OR {b}.cooldown_until <= UTC_TIMESTAMP(6)))
        """;

    /// <summary>
    /// 尝试行 <paramref name="a"/> 在避让窗口内问过题。lease_until 不早于发题时刻（续租时尝试行同步更新），第一个条件只为用上
    /// ix_app_device_unknown (node_id, device_id, lease_until)。
    /// </summary>
    internal static string AskedInWindow(string a)
        => $"{a}.lease_until >= {WindowStart} AND ({AppDispatchSql.LastPossibleSendOf(a)}) >= {WindowStart}";

    /// <summary>
    /// 任务 <paramref name="alias"/> 的题目，用于判断是否同题（列的排序规则，不区分大小写）。转成定长类型是为了让子查询能物化：
    /// 直接比较 TEXT 列时，数据库会对每个任务重算子查询。国内平台的提问最多 200 字，500 字就是全文。
    /// </summary>
    internal static string Question(string alias) => $"CAST({alias}.question_snapshot AS CHAR(500))";

    /// <summary>账号（节点、设备、绑定的 SQL 表达式）在窗口内问过的题（<see cref="Question"/>），作为 IN 的子查询。</summary>
    internal static string AskedQuestions(string node, string device, string binding) => $"""
        SELECT {Question("asked")} FROM collector_app_device_attempts a JOIN collector_tasks asked ON asked.id = a.task_id
        WHERE a.node_id = {node} AND a.device_id = {device} AND a.binding_id = {binding} AND {AskedInWindow("a")}
        """;

    /// <summary>
    /// 账号刚刚没有发出的任务，作为 IN 的子查询：<see cref="AppPoolRules.SameTaskRetrySeconds"/> 秒内先让给别的账号。失败上报只在租约有效时被接受，
    /// 所以 lease_until 的条件不会漏掉任何一条，只为用上 ix_app_device_unknown。
    /// </summary>
    internal static string JustFailedTasks(string node, string device, string binding) => $"""
        SELECT gap.task_id FROM collector_app_device_attempts gap FORCE INDEX (ix_app_device_unknown)
        WHERE gap.node_id = {node} AND gap.device_id = {device} AND gap.binding_id = {binding}
          AND gap.lease_until > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.SameTaskRetrySeconds} SECOND
          AND gap.failed_at > UTC_TIMESTAMP(6) - INTERVAL {AppPoolRules.SameTaskRetrySeconds} SECOND
        """;

    /// <summary>
    /// 平台有一个可用的网页账号在窗口内没有问过任务 <paramref name="task"/> 的题。对每个任务单独计算，找到一个就停，只用于按主键取出的少量任务；
    /// 扫描整个队列用 <see cref="Exhausted"/>。<paramref name="also"/> 是对账号（别名 b）的附加条件，以 AND 开头。
    /// </summary>
    internal static string AccountLeft(string task, string also = "") => $"""
        EXISTS (SELECT 1 FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                WHERE b.platform_code = {task}.platform_code AND {Usable("b", "n")}{also}
                  AND {Question(task)} NOT IN ({AskedQuestions("b.node_id", "b.device_id", "b.id")}))
        """;

    /// <summary>平台有可用的网页账号；<paramref name="task"/> 为任务的别名。</summary>
    internal static string AnyAccount(string task) => $"""
        EXISTS (SELECT 1 FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                WHERE b.platform_code = {task}.platform_code AND {Usable("b", "n")})
        """;

    /// <summary>
    /// 平台有可用的网页账号，但每一个都在窗口内问过任务 <paramref name="task"/> 的题。子查询不依赖外层，只算一次；
    /// 提示让它不随统计信息改成按任务逐条计算。
    /// </summary>
    internal static string Exhausted(string task) => $"""
        ({task}.platform_code, {Question(task)}) IN (
            SELECT /*+ SUBQUERY(MATERIALIZATION) */ asked.platform_code, {Question("asked")}
            FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
            JOIN collector_app_device_attempts a ON a.node_id = b.node_id AND a.device_id = b.device_id AND a.binding_id = b.id
            JOIN collector_tasks asked ON asked.id = a.task_id
            JOIN (SELECT b.platform_code, COUNT(*) AS accounts FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                  WHERE {Usable("b", "n")} GROUP BY b.platform_code) pool ON pool.platform_code = b.platform_code
            WHERE {Usable("b", "n")} AND {AskedInWindow("a")}
            GROUP BY asked.platform_code, asked.question_snapshot, pool.accounts
            HAVING COUNT(DISTINCT b.id) >= pool.accounts)
        """;
}
