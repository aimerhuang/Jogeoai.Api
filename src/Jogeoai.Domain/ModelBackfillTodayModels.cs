using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>管理员补采（按模型「补采今日」与后台「全局补采」）中一个品牌一个渠道的处理结果。</summary>
public enum ModelBackfillChannelStatus
{
    /// <summary>API 渠道已提交：为今天缺失的组合建立了一轮补采运行（或按同一幂等键返回了已建立的运行，见 Replayed）。</summary>
    [JsonStringEnumMemberName("started")]
    Started,

    /// <summary>App / 网页端渠道已排队：插入了一个补采时隙（PairCount 为新排队的组合数），和 / 或把本周期还开着的任务重新下发为立即可领取
    /// （RequeuedCount）；或按同一幂等键返回了已插入的时隙（见 Replayed）。</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,

    /// <summary>没有可补的组合：还没到今天的定时采集时间、组合都已采到，或剩下的组合正在采集中（见 LeasedCount）。</summary>
    [JsonStringEnumMemberName("nothingToBackfill")]
    NothingToBackfill,

    /// <summary>未补采：原因见 ReasonCode 与 Message，没有建立运行或插入时隙，也没有预留积分。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,

    /// <summary>渠道不适用：品牌在该渠道没有该模型的启用目标（网页端渠道含「网页采集」开关关闭），或团队未开放 App 渠道（ReasonCode 为 APP_CHANNEL_NOT_OPEN）。</summary>
    [JsonStringEnumMemberName("notApplicable")]
    NotApplicable,
}

/// <summary>管理员补采（按模型「补采今日」与后台「全局补采」）中一个品牌一个渠道的结果。</summary>
/// <param name="Status">处理结果。</param>
/// <param name="ReasonCode">原因码：CREDIT_INSUFFICIENT（积分不足）、TENANT_FROZEN（团队已冻结）、PLAN_MODEL_NOT_INCLUDED（套餐不含该模型）、
/// MONITORING_PAUSED（监控已暂停）、MONITORING_NOT_STARTED（还没开启监控）、SCHEDULED_SLOT_PENDING（定时采集进行中）、
/// NOTHING_TO_BACKFILL（没有可补的组合）、APP_CHANNEL_NOT_OPEN（团队未开放 App 渠道）、
/// APP_PLATFORM_UNAVAILABLE（App 平台没有可用入口）、BACKFILL_FAILED（处理该品牌时发生内部错误，结果未确认，可用同一幂等键重试且不会重复补采）
/// 或其他业务错误码；已提交、已排队时为空。平台暂停不再跳过补采（见 PausedPlatforms）。</param>
/// <param name="Message">中文说明。</param>
/// <param name="PairCount">本次新补采（或同一幂等键已补采）的「提问 × 模型」组合数，App 渠道不含重新下发的任务；未补采时为预计的组合数，无法计算时为 0。</param>
/// <param name="EstimatedCredits">预计积分：API 渠道按每日监控口径（检测次数 × 单价），App 渠道按新排队的组合数与回答模式（领取时逐条预留），
/// 网页端渠道为新排队的组合数 × 10（只有快速回答，补采时隙展开时整批预留）。</param>
/// <param name="Replayed">是否按同一幂等键返回了之前发起的补采（同一次请求重试不会再次补采）。</param>
public sealed record ModelBackfillChannelResult(ModelBackfillChannelStatus Status, string? ReasonCode, string Message, int PairCount,
    decimal EstimatedCredits, bool Replayed)
{
    /// <summary>重新下发的组合数：App 渠道为本周期还开着的任务（排队未领取、失败后等待重试、被重试预算暂停、租约已过期）被原地重置为立即可领取；
    /// 网页端渠道只重置从未发出的任务（从未被领取，或每次失败都是「未发送」），可能已发出的（租约过期未提交、已发送或发送状态未知）
    /// 绝不原地重置，而是先按未采集收尾、退回积分，再计入 PairCount 新建任务重问一次。不新建任务、不新增或释放积分预留。API 渠道恒为 0。</summary>
    public int RequeuedCount { get; init; }

    /// <summary>正在采集中、本次跳过的组合数：App 与网页端渠道为采集端正持有有效租约的任务，API 渠道为今天已有排队或进行中检测的组合。
    /// 它们失败或租约过期后再次补采即可补上。</summary>
    public int LeasedCount { get; init; }

    /// <summary>本次排队或重新下发、但当前处于暂停（运营暂停或验证熔断）的 App 平台标识：任务照常下发，平台恢复后才会被领取。API 与网页端渠道恒为空。</summary>
    public IReadOnlyList<string> PausedPlatforms { get; init; } = [];
}

/// <summary>管理员补采（按模型「补采今日」与后台「全局补采」）中一个品牌的结果。</summary>
/// <param name="TenantId">团队（租户）标识。</param>
/// <param name="TenantName">团队名称。</param>
/// <param name="SiteId">品牌标识。</param>
/// <param name="SiteName">品牌名称。</param>
/// <param name="Api">API 渠道（Cloro 与国内 API）的结果。</param>
/// <param name="App">App 渠道的结果。</param>
/// <param name="Web">网页端渠道（国内大模型网页端，网页节点采集）的结果，形态同 App；品牌没有（该模型的）网页端目标或「网页采集」开关关闭时为 notApplicable。</param>
public sealed record ModelBackfillTodayItem(Guid TenantId, string TenantName, Guid SiteId, string SiteName,
    ModelBackfillChannelResult Api, ModelBackfillChannelResult App, ModelBackfillChannelResult Web);

/// <summary>
/// 管理员「补采今日」的结果：对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个判断后的汇总与明细。
/// 各计数按「品牌 × 渠道」的结果统计，渠道不适用的不计；CreditInsufficient、Skipped、Replayed 与 Leased 是 API、App、网页端三个渠道的合计，
/// 排队与重新下发按渠道分列（AppQueued / AppRequeued、WebQueued / WebRequeued）。
/// </summary>
/// <param name="Engine">引擎代码。</param>
/// <param name="BrandCount">判断的品牌数。</param>
/// <param name="ApiStarted">本次新建立的 API 补采运行数（不含同一幂等键返回的已有运行）。</param>
/// <param name="AppQueued">本次新插入的 App 补采时隙数（不含同一幂等键返回的已有时隙，也不含只重新下发的渠道）。</param>
/// <param name="CreditInsufficient">因积分不足未补采的渠道数。</param>
/// <param name="Skipped">其余未补采的渠道数（含没有可补的组合、监控暂停、团队冻结、套餐不含、定时采集进行中等）。</param>
/// <param name="Replayed">按同一幂等键直接返回已有补采的渠道数。</param>
/// <param name="Items">逐品牌结果，按团队名称、品牌名称排序。</param>
public sealed record ModelBackfillTodayView(string Engine, int BrandCount, int ApiStarted, int AppQueued, int CreditInsufficient, int Skipped,
    int Replayed, IReadOnlyList<ModelBackfillTodayItem> Items)
{
    /// <summary>App 渠道重新下发的组合数合计（各品牌 RequeuedCount 之和）。</summary>
    public int AppRequeued { get; init; }

    /// <summary>正在采集中、本次跳过的组合数合计（API、App、网页端三个渠道各品牌 LeasedCount 之和）。</summary>
    public int Leased { get; init; }

    /// <summary>本次新插入的网页端补采时隙数（不含同一幂等键返回的已有时隙，也不含只重新下发的渠道）。</summary>
    public int WebQueued { get; init; }

    /// <summary>网页端渠道重新下发的组合数合计（各品牌网页端 RequeuedCount 之和，只含从未发出的任务）。</summary>
    public int WebRequeued { get; init; }
}

/// <summary>管理员「补采今日」请求（请求体可省略）。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record ModelBackfillTodayRequest(string? Reason = null);

/// <summary>
/// 管理员按模型「补采今日」的幂等键规则（2026-12-17 起不限次数）：每次调用一个幂等键（请求头 Idempotency-Key，不带时服务端为本次调用生成），
/// 运行键 = 品牌 × 模型 × 调用键摘要。同一次请求超时后用同一个键重试，返回已发起的补采；换一个键按当时状态重新检查。
/// </summary>
public static class ModelBackfillTodayRules
{
    /// <summary>API 补采运行幂等键的前缀。</summary>
    public const string RunKeyPrefix = "admin-model-backfill:";

    /// <summary>API 补采运行的幂等键：<c>admin-model-backfill:{siteId:N}:{engine}:{调用键摘要}</c>。</summary>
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

    /// <summary>App 补采时隙的幂等键摘要：运行幂等键的 SHA-256 十六进制小写前 32 位（与品牌侧补采摘要同长度）。</summary>
    /// <param name="runKey"><see cref="RunKey"/> 或 <see cref="GlobalBackfillTodayRules.RunKey"/> 的结果。</param>
    public static string KeyDigest(string runKey)
    {
        ArgumentNullException.ThrowIfNull(runKey);
        return Hex(Encoding.UTF8.GetBytes(runKey));
    }

    private static string Hex(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant()[..32];
}
