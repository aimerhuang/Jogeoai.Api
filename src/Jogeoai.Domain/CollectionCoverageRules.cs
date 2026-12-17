using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>本周期内一个「提问 × 目标」的一条检测（复核的输入）。</summary>
/// <param name="Pair">提问 × 目标键（App 渠道的目标键为平台标识）。</param>
/// <param name="Status">检测状态：pending、running、succeeded、failed 或 cancelled。</param>
/// <param name="ErrorCode">检测的错误码（App 未采集时为 APP_NOT_COLLECTED_*）；没有时为空。</param>
/// <param name="CreatedAt">检测创建时间（UTC），用于取最后一条检测的错误码。</param>
public sealed record CollectionCoverageCheck(PromptTargetPair Pair, string Status, string? ErrorCode, DateTimeOffset CreatedAt);

/// <summary>一个应采组合的分类结果。</summary>
/// <param name="Pair">提问 × 目标键。</param>
/// <param name="Status">状态。</param>
/// <param name="ReasonCode">缺失的原因码（failed 为最后一条检测的错误码，not_generated 为调用方给出的原因码）；其他状态为空。</param>
public sealed record CollectionCoveragePairState(PromptTargetPair Pair, CollectionCoverageStatus Status, string? ReasonCode);

/// <summary>分类结果：计数与全部组合的状态（按提问标识、目标键排序）。</summary>
/// <param name="Counts">计数。</param>
/// <param name="Pairs">每个应采组合的状态。</param>
public sealed record CollectionCoverageClassification(CollectionCoverageCounts Counts, IReadOnlyList<CollectionCoveragePairState> Pairs)
{
    /// <summary>缺失的组合（failed 与 not_generated），顺序同 <see cref="Pairs"/>。</summary>
    public IReadOnlyList<CollectionCoveragePairState> Missing { get; } =
        Pairs.Where(p => p.Status is CollectionCoverageStatus.Failed or CollectionCoverageStatus.NotGenerated).ToArray();
}

/// <summary>
/// 采集完成度复核与补采的纯函数（不访问数据库）：组合状态的优先级、原因码与计数，以及补采幂等键的摘要。
/// </summary>
public static class CollectionCoverageRules
{
    /// <summary>补采幂等键（Idempotency-Key）的最短长度。</summary>
    public const int MinIdempotencyKeyLength = 8;

    /// <summary>补采幂等键（Idempotency-Key）的最长长度。</summary>
    public const int MaxIdempotencyKeyLength = 191;

    /// <summary>补采运行幂等键的前缀；第三批可以按它区分补采运行。</summary>
    public const string BackfillRunKeyPrefix = "prompt-backfill:";

    /// <summary>
    /// 把应采组合按检测状态分类。每个组合取一个状态，优先级从高到低：
    /// <list type="number">
    /// <item>任一检测 succeeded → 已采（当天任一次成功即算，含已停用的凌晨计划在停用前当天跑过的那次）；</item>
    /// <item>任一检测 pending / running → 进行中；</item>
    /// <item>有检测且全部 failed / cancelled → 失败（缺失），原因码取最后创建的那条检测的错误码；</item>
    /// <item>没有检测：本周期的采集还没开始（<paramref name="started"/> 为 false）→ 未到采集时间（不算缺失）；否则 → 未生成（缺失），
    /// 原因码由 <paramref name="notGeneratedReason"/> 给出。</item>
    /// </list>
    /// 不属于应采组合的检测被忽略。不认识的检测状态按进行中处理（偏保守：不判为缺失，补采不会重复采集）。
    /// </summary>
    /// <param name="expected">应采组合（重复的只计一次）。</param>
    /// <param name="checks">本周期内已生成的检测。</param>
    /// <param name="started">本周期的采集是否已经开始。</param>
    /// <param name="notGeneratedReason">没有检测的组合的原因码；为空时不带原因码。</param>
    public static CollectionCoverageClassification Classify(IEnumerable<PromptTargetPair> expected,
        IEnumerable<CollectionCoverageCheck> checks, bool started, Func<PromptTargetPair, string?>? notGeneratedReason = null)
    {
        var byPair = checks.Where(c => c is not null).GroupBy(c => c.Pair).ToDictionary(g => g.Key, g => g.ToArray());
        var states = new List<CollectionCoveragePairState>();
        foreach (var pair in expected.Distinct().OrderBy(p => p.PromptId).ThenBy(p => p.TargetKey, StringComparer.Ordinal))
        {
            if (!byPair.TryGetValue(pair, out var list) || list.Length == 0)
            {
                states.Add(started
                    ? new(pair, CollectionCoverageStatus.NotGenerated, notGeneratedReason?.Invoke(pair))
                    : new(pair, CollectionCoverageStatus.NotYetScheduled, null));
                continue;
            }
            if (list.Any(c => c.Status == "succeeded")) states.Add(new(pair, CollectionCoverageStatus.Succeeded, null));
            else if (list.Any(c => !IsTerminalFailure(c.Status))) states.Add(new(pair, CollectionCoverageStatus.InProgress, null));
            else
            {
                var last = list.OrderBy(c => c.CreatedAt).Last();
                states.Add(new(pair, CollectionCoverageStatus.Failed, string.IsNullOrEmpty(last.ErrorCode) ? null : last.ErrorCode));
            }
        }
        return new(Count(states), states);
    }

    /// <summary>按状态计数；Expected 为组合总数。</summary>
    /// <param name="states">组合状态。</param>
    public static CollectionCoverageCounts Count(IReadOnlyCollection<CollectionCoveragePairState> states)
        => new(states.Count,
            states.Count(s => s.Status == CollectionCoverageStatus.Succeeded),
            states.Count(s => s.Status == CollectionCoverageStatus.InProgress),
            states.Count(s => s.Status == CollectionCoverageStatus.Failed),
            states.Count(s => s.Status == CollectionCoverageStatus.NotGenerated),
            states.Count(s => s.Status == CollectionCoverageStatus.NotYetScheduled));

    /// <summary>
    /// API 渠道「未生成」的原因码，取自当天主时隙（主轮时刻默认 12:01，可在后台系统设置修改）：skipped → 它的跳过原因码；completed 且带说明码 → 说明码；
    /// pending → <see cref="CollectionCoverageCodes.SlotPending"/>；其余（含时隙未生成、已完成但不带说明码）→ <see cref="CollectionCoverageCodes.NotInSlot"/>。
    /// </summary>
    /// <param name="slotStatus">主时隙状态。</param>
    /// <param name="slotCode">主时隙的跳过原因码或说明码。</param>
    public static string ApiNotGeneratedReason(CollectionCoverageSlotStatus slotStatus, string? slotCode) => slotStatus switch
    {
        CollectionCoverageSlotStatus.Skipped when !string.IsNullOrEmpty(slotCode) => slotCode,
        CollectionCoverageSlotStatus.Completed when !string.IsNullOrEmpty(slotCode) => slotCode,
        CollectionCoverageSlotStatus.Pending => CollectionCoverageCodes.SlotPending,
        _ => CollectionCoverageCodes.NotInSlot,
    };

    /// <summary>App 渠道「未生成」的原因码：该品牌最近一个 App 时隙的跳过原因码，没有时为 <see cref="CollectionCoverageCodes.NotInCycle"/>。</summary>
    /// <param name="latestSlotSkipCode">最近一个 App 时隙的跳过原因码。</param>
    public static string AppNotGeneratedReason(string? latestSlotSkipCode)
        => string.IsNullOrEmpty(latestSlotSkipCode) ? CollectionCoverageCodes.NotInCycle : latestSlotSkipCode;

    /// <summary>
    /// 校验补采幂等键：缺少（为空）时抛 400 IDEMPOTENCY_KEY_REQUIRED，长度不在 8–191 之间时抛 400 INVALID_IDEMPOTENCY_KEY。
    /// 品牌侧补采与后台「全局补采」共用；按模型「补采今日」的键可省略，带了才校验。
    /// </summary>
    /// <param name="key">客户端提交的 Idempotency-Key。</param>
    /// <exception cref="CollectorStoreException">见上。</exception>
    public static void RequireIdempotencyKey([NotNull] string? key)
    {
        if (string.IsNullOrEmpty(key))
            throw new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "补采请求必须带 Idempotency-Key。", 400);
        if (!IsValidIdempotencyKey(key))
            throw new CollectorStoreException("INVALID_IDEMPOTENCY_KEY", "Idempotency-Key 长度须为 8–191 个字符。", 400);
    }

    /// <summary>补采幂等键长度是否在 8–191 之间。</summary>
    /// <param name="key">客户端提交的 Idempotency-Key。</param>
    public static bool IsValidIdempotencyKey(string? key)
        => key is { Length: >= MinIdempotencyKeyLength and <= MaxIdempotencyKeyLength };

    /// <summary>
    /// 补采幂等键的服务端摘要：SHA-256(<c>{租户:N}|{键}</c>) 的前 32 位小写十六进制。API 渠道运行的幂等键与 App 补采时隙的标记都用它，
    /// 不保存客户端的键原文。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="key">客户端提交的 Idempotency-Key。</param>
    public static string BackfillKeyDigest(Guid tenantId, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId:N}|{key}"));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    /// <summary>API 渠道补采运行的幂等键：<c>prompt-backfill:{siteId:N}:{摘要}</c>。</summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="keyDigest"><see cref="BackfillKeyDigest"/> 的结果。</param>
    public static string BackfillRunKey(Guid siteId, string keyDigest) => $"{BackfillRunKeyPrefix}{siteId:N}:{keyDigest}";

    // App checks end as cancelled (not collected), API checks as failed; both are a terminal failure of that check.
    private static bool IsTerminalFailure(string status) => status is "failed" or "cancelled";
}
