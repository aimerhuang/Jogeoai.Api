using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>管理员「补采今日」中一个品牌一个渠道的处理结果。</summary>
public enum ModelBackfillChannelStatus
{
    /// <summary>API 渠道已提交：为该模型今天缺失的组合建立了一轮补采运行（或返回了今天已为该品牌该模型建立的运行，见 Replayed）。</summary>
    [JsonStringEnumMemberName("started")]
    Started,

    /// <summary>App 渠道已排队：插入了一个只含该模型组合的补采时隙（或返回了今天已插入的时隙，见 Replayed）。</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,

    /// <summary>没有可补的组合：还没到今天的定时采集时间，或该模型今天的组合已有排队、进行中或成功的检测。</summary>
    [JsonStringEnumMemberName("nothingToBackfill")]
    NothingToBackfill,

    /// <summary>未补采：原因见 ReasonCode 与 Message，没有建立运行或插入时隙，也没有预留积分。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,

    /// <summary>渠道不适用：品牌在该渠道没有该模型的启用目标，或团队未开放 App 渠道（ReasonCode 为 APP_CHANNEL_NOT_OPEN）。</summary>
    [JsonStringEnumMemberName("notApplicable")]
    NotApplicable,
}

/// <summary>管理员「补采今日」中一个品牌一个渠道的结果。</summary>
/// <param name="Status">处理结果。</param>
/// <param name="ReasonCode">原因码：CREDIT_INSUFFICIENT（积分不足）、TENANT_FROZEN（团队已冻结）、PLAN_MODEL_NOT_INCLUDED（套餐不含该模型）、
/// MONITORING_PAUSED（监控已暂停）、MONITORING_NOT_STARTED（还没开启监控）、SCHEDULED_SLOT_PENDING（定时采集进行中）、
/// NOTHING_TO_BACKFILL（没有可补的组合）、APP_CHANNEL_NOT_OPEN（团队未开放 App 渠道）、APP_PLATFORM_PAUSED（App 平台已暂停）、
/// APP_PLATFORM_UNAVAILABLE（App 平台没有可用入口）、BACKFILL_FAILED（处理该品牌时发生内部错误，结果未确认，可重试且不会重复补采）
/// 或其他业务错误码；已提交、已排队时为空。</param>
/// <param name="Message">中文说明。</param>
/// <param name="PairCount">本次补采（或今天已补采）的「提问 × 模型」组合数；未补采时为预计的组合数，无法计算时为 0。</param>
/// <param name="EstimatedCredits">预计积分：API 渠道按每日监控口径（检测次数 × 单价），App 渠道按组合数与回答模式（领取时逐条预留）。</param>
/// <param name="Replayed">是否返回了今天已为该品牌该模型发起的补采（重复点击不会再次补采）。</param>
public sealed record ModelBackfillChannelResult(ModelBackfillChannelStatus Status, string? ReasonCode, string Message, int PairCount,
    decimal EstimatedCredits, bool Replayed);

/// <summary>管理员「补采今日」中一个品牌的结果。</summary>
/// <param name="TenantId">团队（租户）标识。</param>
/// <param name="TenantName">团队名称。</param>
/// <param name="SiteId">品牌标识。</param>
/// <param name="SiteName">品牌名称。</param>
/// <param name="Api">API 渠道（Cloro 与国内 API）的结果。</param>
/// <param name="App">App 渠道的结果。</param>
public sealed record ModelBackfillTodayItem(Guid TenantId, string TenantName, Guid SiteId, string SiteName,
    ModelBackfillChannelResult Api, ModelBackfillChannelResult App);

/// <summary>
/// 管理员「补采今日」的结果：对所有用到该模型的活动品牌（与列表 affectedBrands 同口径，排除内部系统租户）逐个判断后的汇总与明细。
/// 各计数按「品牌 × 渠道」的结果统计，渠道不适用的不计。
/// </summary>
/// <param name="Engine">引擎代码。</param>
/// <param name="BrandCount">判断的品牌数。</param>
/// <param name="ApiStarted">本次新建立的 API 补采运行数（不含重复点击返回的已有运行）。</param>
/// <param name="AppQueued">本次新插入的 App 补采时隙数（不含重复点击返回的已有时隙）。</param>
/// <param name="CreditInsufficient">因积分不足未补采的渠道数。</param>
/// <param name="Skipped">其余未补采的渠道数（含没有可补的组合、监控暂停、团队冻结、套餐不含、定时采集进行中等）。</param>
/// <param name="Replayed">今天已补采过、本次直接返回已有补采的渠道数。</param>
/// <param name="Items">逐品牌结果，按团队名称、品牌名称排序。</param>
public sealed record ModelBackfillTodayView(string Engine, int BrandCount, int ApiStarted, int AppQueued, int CreditInsufficient, int Skipped,
    int Replayed, IReadOnlyList<ModelBackfillTodayItem> Items);

/// <summary>管理员「补采今日」请求（请求体可省略）。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record ModelBackfillTodayRequest(string? Reason = null);

/// <summary>管理员「补采今日」的幂等键规则：每个品牌 × 模型 × 品牌本地日期（主计划时区）最多补采一次。</summary>
public static class ModelBackfillTodayRules
{
    /// <summary>API 补采运行幂等键的前缀。</summary>
    public const string RunKeyPrefix = "admin-model-backfill:";

    /// <summary>API 补采运行的幂等键：<c>admin-model-backfill:{siteId:N}:{engine}:{yyyyMMdd}</c>。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="engine">引擎代码（规范化后的小写）。</param>
    /// <param name="localDate">品牌本地日期（主计划时区）。</param>
    public static string RunKey(Guid siteId, string engine, DateOnly localDate)
        => $"{RunKeyPrefix}{siteId:N}:{engine}:{localDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>App 补采时隙的幂等键摘要：运行幂等键的 SHA-256 十六进制小写前 32 位（与品牌侧补采摘要同长度）。</summary>
    /// <param name="runKey"><see cref="RunKey"/> 的结果。</param>
    public static string KeyDigest(string runKey)
    {
        ArgumentNullException.ThrowIfNull(runKey);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(runKey))).ToLowerInvariant()[..32];
    }
}
