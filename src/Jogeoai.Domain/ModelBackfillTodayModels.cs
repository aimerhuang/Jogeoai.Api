using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>管理员补采（按模型「补采今日」与后台「全局补采」）中一个品牌的结果。</summary>
/// <param name="TenantId">团队（租户）标识。</param>
/// <param name="TenantName">团队名称。</param>
/// <param name="SiteId">品牌标识。</param>
/// <param name="SiteName">品牌名称。</param>
/// <param name="Result">该品牌的补采结果，形状与品牌侧补采相同；同一幂等键的重试返回的品牌 Replayed 为 true。</param>
public sealed record ModelBackfillTodayItem(Guid TenantId, string TenantName, Guid SiteId, string SiteName, CollectionBackfillView Result);

/// <summary>管理员「补采今日」的结果：对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个判断后的明细，不含汇总。</summary>
/// <param name="Engine">引擎代码。</param>
/// <param name="Items">逐品牌结果，按团队名称、品牌名称排序。</param>
public sealed record ModelBackfillTodayView(string Engine, IReadOnlyList<ModelBackfillTodayItem> Items);

/// <summary>管理员「补采今日」请求（请求体可省略）。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record ModelBackfillTodayRequest(string? Reason = null);

/// <summary>
/// 管理员按模型「补采今日」的幂等键规则（2026-12-17 起不限次数）：每次调用一个幂等键（请求头 Idempotency-Key，不带时服务端为本次调用生成），
/// 运行键 = 品牌 × 模型 × 调用键摘要。同一次请求超时后用同一个键重试，返回已发起的补采；换一个键按当时状态重新检查。
/// </summary>
public static class ModelBackfillTodayRules
{
    /// <summary>补采运行幂等键的前缀。</summary>
    public const string RunKeyPrefix = "admin-model-backfill:";

    /// <summary>补采运行（国外平台）的幂等键：<c>admin-model-backfill:{siteId:N}:{engine}:{调用键摘要}</c>。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="engine">引擎代码（规范化后的小写）。</param>
    /// <param name="callDigest">本次调用幂等键的摘要（<see cref="CallDigest"/>）。</param>
    public static string RunKey(Guid siteId, string engine, string callDigest)
        => $"{RunKeyPrefix}{siteId:N}:{engine}:{callDigest}";

    /// <summary>
    /// 管理员补采调用幂等键的服务端摘要：SHA-256(<c>admin-backfill|{键}</c>) 的十六进制小写前 32 位。按模型补采与全局补采共用，
    /// 运行键的前缀不同，所以同一个键不会让两者互相重放；不保存键原文。
    /// </summary>
    /// <param name="idempotencyKey">请求头 Idempotency-Key（8–191 个字符）。</param>
    public static string CallDigest(string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        return Hex(Encoding.UTF8.GetBytes($"admin-backfill|{idempotencyKey}"));
    }

    /// <summary>国内平台补采时隙的幂等键摘要：运行幂等键的 SHA-256 十六进制小写前 32 位（与品牌侧补采摘要同长度）。</summary>
    /// <param name="runKey"><see cref="RunKey"/> 或 <see cref="GlobalBackfillTodayRules.RunKey"/> 的结果。</param>
    public static string KeyDigest(string runKey)
    {
        ArgumentNullException.ThrowIfNull(runKey);
        return Hex(Encoding.UTF8.GetBytes(runKey));
    }

    private static string Hex(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant()[..32];
}
