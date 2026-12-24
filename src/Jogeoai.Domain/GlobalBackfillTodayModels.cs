namespace Jogeoai.Domain;

/// <summary>
/// 后台「全局补采」的结果：对全部活动品牌（有任一启用的监控平台，排除内部系统租户）逐个、按当时状态检查当前周期还缺的组合并补采后的明细，
/// 不含汇总。不限次数；同一幂等键重试不重复下发。
/// </summary>
/// <param name="Items">逐品牌结果，按团队名称、品牌名称排序。</param>
public sealed record GlobalBackfillTodayView(IReadOnlyList<ModelBackfillTodayItem> Items);

/// <summary>后台「全局补采」请求（请求体可省略）。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record GlobalBackfillTodayRequest(string? Reason = null);

/// <summary>后台「全局补采」的幂等键规则：每次调用一个幂等键（请求头 Idempotency-Key 必填），运行键 = 品牌 × 调用键摘要。</summary>
public static class GlobalBackfillTodayRules
{
    /// <summary>补采运行幂等键的前缀。</summary>
    public const string RunKeyPrefix = "admin-global-backfill:";

    /// <summary>补采运行（国外平台）的幂等键：<c>admin-global-backfill:{siteId:N}:{调用键摘要}</c>；国内平台补采时隙的键摘要为
    /// <see cref="ModelBackfillTodayRules.KeyDigest"/>（运行键的 SHA-256 前 32 位）。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="callDigest">本次调用幂等键的摘要（<see cref="ModelBackfillTodayRules.CallDigest"/>）。</param>
    public static string RunKey(Guid siteId, string callDigest) => $"{RunKeyPrefix}{siteId:N}:{callDigest}";
}
