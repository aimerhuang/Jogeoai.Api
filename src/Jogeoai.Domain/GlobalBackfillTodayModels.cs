namespace Jogeoai.Domain;

/// <summary>
/// 后台「全局补采」的结果（task 12-17-backfill-today-regardless-collector）：对全部活动品牌（有任一启用的 API、App 或网页端监控目标，
/// 排除内部系统租户）逐个、按当时状态检查各渠道当前周期还缺的组合并补采，最后汇总。不限次数；同一幂等键重试不重复下发。
/// 渠道不适用的不计入各项计数；Leased、CreditInsufficient、Skipped、Replayed 是 API、App、网页端三个渠道的合计，
/// 排队与重新下发按渠道分列（AppQueued / AppRequeued、WebQueued / WebRequeued）。
/// </summary>
/// <param name="BrandCount">检查的品牌数。</param>
/// <param name="ApiStarted">本次新建立的 API 补采运行数（不含同一幂等键返回的已有运行）。</param>
/// <param name="AppQueued">本次新插入的 App 补采时隙数（不含同一幂等键返回的已有时隙，也不含只重新下发的品牌）。</param>
/// <param name="AppRequeued">App 渠道重新下发的组合数合计：本周期还开着的任务被原地重置为立即可领取（不新建任务、不新增积分预留）。</param>
/// <param name="Leased">正在采集中、本次跳过的组合数合计（三个渠道）：App 与网页端为采集端持有有效租约的任务，API 为今天已有排队或进行中检测的组合。</param>
/// <param name="CreditInsufficient">因积分不足未补采的渠道数（三个渠道合计；网页端单独判断余额，不足时只跳过该品牌的网页端部分）。</param>
/// <param name="Skipped">其余未补采的渠道数（含没有可补的组合、监控暂停或未开启、团队冻结、定时采集进行中、处理失败等）。</param>
/// <param name="Replayed">按同一幂等键直接返回已有补采的渠道数。</param>
/// <param name="Items">逐品牌结果（每个品牌 API、App 与网页端三个渠道），按团队名称、品牌名称排序。</param>
public sealed record GlobalBackfillTodayView(int BrandCount, int ApiStarted, int AppQueued, int AppRequeued, int Leased, int CreditInsufficient,
    int Skipped, int Replayed, IReadOnlyList<ModelBackfillTodayItem> Items)
{
    /// <summary>本次新插入的网页端补采时隙数（不含同一幂等键返回的已有时隙，也不含只重新下发的品牌）。</summary>
    public int WebQueued { get; init; }

    /// <summary>网页端渠道重新下发的组合数合计：从未发出的网页端任务被原地重置为立即可领取（可能已发出的不重置，先收尾再新建任务重问，计入 WebQueued 的时隙）。</summary>
    public int WebRequeued { get; init; }
}

/// <summary>后台「全局补采」请求（请求体可省略）。</summary>
/// <param name="Reason">操作原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record GlobalBackfillTodayRequest(string? Reason = null);

/// <summary>后台「全局补采」的幂等键规则：每次调用一个幂等键（请求头 Idempotency-Key 必填），运行键 = 品牌 × 调用键摘要。</summary>
public static class GlobalBackfillTodayRules
{
    /// <summary>API 补采运行幂等键的前缀。</summary>
    public const string RunKeyPrefix = "admin-global-backfill:";

    /// <summary>API 补采运行的幂等键：<c>admin-global-backfill:{siteId:N}:{调用键摘要}</c>；App 补采时隙的键摘要为
    /// <see cref="ModelBackfillTodayRules.KeyDigest"/>（运行键的 SHA-256 前 32 位）。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="callDigest">本次调用幂等键的摘要（<see cref="ModelBackfillTodayRules.CallDigest"/>）。</param>
    public static string RunKey(Guid siteId, string callDigest) => $"{RunKeyPrefix}{siteId:N}:{callDigest}";
}
