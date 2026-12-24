namespace Jogeoai.Infrastructure;

/// <summary>
/// 管理员网页节点测试运行的排除条件（Trellis 12-23-domestic-channel-unify，design 9.2）：这类回答不计费，也不属于客户的监控结果，
/// 全部客户侧读取（报表、回答记录、截图、任务状态、文章与信源、MCP）都要带上。判断依据是运行上的网页节点标记，不能按 Provider 整体排除，
/// 否则旧桌面网页的历史回答也会消失。管理员任务监控不使用它。
/// </summary>
internal static class TestRunSql
{
    private const string WebNodeTarget =
        "JSON_UNQUOTE(JSON_EXTRACT(te.request_options, '$.requiredWebExecutor')) = '" + Domain.WebChannelDefinition.Executor + "'";

    /// <summary>检测不属于测试运行。</summary>
    /// <param name="check">visibility_checks 的别名。</param>
    internal static string Exclude(string check) =>
        $"NOT ({check}.provider = 'domestic_collector' AND EXISTS (SELECT 1 FROM run_engines te WHERE te.id = {check}.run_target_id AND {WebNodeTarget}))";

    /// <summary>
    /// 运行不是测试运行。写成标量子查询而不是 NOT EXISTS：后者会被改写成反连接并物化，每次列表都全表扫描所有租户的 run_engines；
    /// 标量子查询逐行按 run_id 索引读取，只读到本页够用为止。
    /// </summary>
    /// <param name="run">visibility_runs 的别名。</param>
    internal static string ExcludeRun(string run) =>
        $"COALESCE((SELECT 1 FROM run_engines te WHERE te.run_id = {run}.id AND te.provider = 'domestic_collector' AND {WebNodeTarget} LIMIT 1), 0) = 0";
}
