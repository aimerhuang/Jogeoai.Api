using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>一个品牌一次补采的处理结果。</summary>
public enum CollectionBackfillStatus
{
    /// <summary>已提交：有组合新排队（QueuedCount），和 / 或把本周期还没结束的任务重新下发（RequeuedCount）；或按同一幂等键返回了已提交的补采。</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,

    /// <summary>部分提交，只在管理员补采中出现：国内平台与国外平台分开判断，一部分已提交、另一部分被跳过，原因见 ReasonCode。</summary>
    [JsonStringEnumMemberName("partial")]
    Partial,

    /// <summary>没有可补的组合：本周期都已采到、正在采集，或还没到定时采集时间。</summary>
    [JsonStringEnumMemberName("nothing_to_backfill")]
    NothingToBackfill,

    /// <summary>未补采：原因见 ReasonCode 与 Message，没有排队，也没有预留积分。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,

    /// <summary>不适用，只在管理员补采中出现：品牌没有可补采的平台。</summary>
    [JsonStringEnumMemberName("not_applicable")]
    NotApplicable,
}

/// <summary>补采结果中一个平台的明细；只列有计数或有原因的平台，按平台目录顺序。</summary>
/// <param name="PlatformKey">平台标识，例如 doubao、chatgpt。</param>
/// <param name="QueuedCount">新排队的组合数（本周期都已结束且未采到，或还没有任务）。</param>
/// <param name="RequeuedCount">重新下发的组合数：只处理本周期还没结束的那个任务，不新建，也不另扣积分。</param>
/// <param name="LeasedCount">正在采集、本次跳过的组合数。</param>
/// <param name="SkippedForCredits">因积分不足未补采的组合数。</param>
/// <param name="ReasonCode">该平台还有组合没有补采的原因：CREDIT_INSUFFICIENT（积分不足）、PLATFORM_UNAVAILABLE（平台暂不可用）、
/// SCHEDULED_SLOT_PENDING（下一轮定时采集即将开始，暂不新排队）或其他业务错误码；没有时为空。</param>
public sealed record CollectionBackfillPlatformView(string PlatformKey, int QueuedCount, int RequeuedCount, int LeasedCount, int SkippedForCredits,
    string? ReasonCode);

/// <summary>一个品牌一次补采的结果：国内平台与国外平台合成一组。各项计数都是「提问 × 平台」组合数，等于 Platforms 各平台之和。</summary>
/// <param name="Status">处理结果。</param>
/// <param name="QueuedCount">新排队的组合数。</param>
/// <param name="RequeuedCount">重新下发的组合数：只处理本周期还没结束的那个任务，不新建，也不另扣积分。</param>
/// <param name="LeasedCount">正在采集、本次跳过的组合数；失败后可以再次补采。</param>
/// <param name="SkippedForCredits">因积分不足未补采的组合数。</param>
/// <param name="EstimatedCredits">新排队的组合预计消耗的积分，采到才扣；因积分不足一条都没有排队时，为补采全部缺失组合所需的积分。</param>
/// <param name="DeadlineAt">新排队的国内平台组合的最晚截止时间（UTC）；没有时为空。</param>
/// <param name="ReasonCode">没有补采的原因码：NOTHING_TO_BACKFILL、SCHEDULED_SLOT_PENDING（定时采集进行中或即将开始）、MONITORING_NOT_STARTED、
/// MONITORING_PAUSED、CREDIT_INSUFFICIENT、PLATFORM_UNAVAILABLE、TENANT_FROZEN、PLAN_MODEL_NOT_INCLUDED（套餐不含该模型）、
/// BACKFILL_FAILED（内部错误，可用同一幂等键重试）或其他业务错误码。已有组合提交时，为国内或国外平台中整体未补采那一部分的原因；没有时为空。</param>
/// <param name="Message">面向用户的中文说明。</param>
/// <param name="Replayed">是否为同一幂等键的重试：返回之前已提交的补采，没有新的组合排队。</param>
/// <param name="Platforms">逐平台明细，按平台目录顺序，只列有计数或有原因的平台。</param>
public sealed record CollectionBackfillView(CollectionBackfillStatus Status, int QueuedCount, int RequeuedCount, int LeasedCount, int SkippedForCredits,
    decimal EstimatedCredits, DateTimeOffset? DeadlineAt, string? ReasonCode, string Message, bool Replayed,
    IReadOnlyList<CollectionBackfillPlatformView> Platforms);

/// <summary>补采结果的纯函数规则（不访问数据库）：由逐平台明细得到一部分（国内或国外平台）的结果，再把两部分合成一个。</summary>
public static class CollectionBackfillRules
{
    /// <summary>积分不足。</summary>
    public const string CreditInsufficientCode = "CREDIT_INSUFFICIENT";

    /// <summary>平台暂不可用：国内平台主备渠道都不可用，或国外平台的服务暂不可用。</summary>
    public const string PlatformUnavailableCode = "PLATFORM_UNAVAILABLE";

    /// <summary>处理时发生内部错误，未能确认结果。</summary>
    public const string FailedCode = "BACKFILL_FAILED";

    /// <summary>没有提交任何组合的结果；计数取自明细。</summary>
    /// <param name="status">处理结果。</param>
    /// <param name="code">原因码。</param>
    /// <param name="message">中文说明。</param>
    /// <param name="platforms">逐平台明细。</param>
    /// <param name="credits">补采全部缺失组合所需的积分；只在积分不足时给出。</param>
    /// <param name="replayed">是否为同一幂等键的重试。</param>
    public static CollectionBackfillView Refused(CollectionBackfillStatus status, string? code, string message,
        IEnumerable<CollectionBackfillPlatformView>? platforms = null, decimal credits = 0m, bool replayed = false)
        => Sum(status, Rows(platforms ?? []), credits, null, code, message, replayed);

    /// <summary>
    /// 一部分平台处理后的结果：有组合排队或重新下发 → 已提交；否则按没有补采的原因给出未补采（积分不足、平台暂不可用、下一轮即将开始，取先出现的一种）；
    /// 都没有 → 没有可补的组合。
    /// </summary>
    /// <param name="platforms">逐平台明细，积分不足、平台暂不可用等原因写在各平台上。</param>
    /// <param name="deadlineAt">新排队的组合的最晚截止时间。</param>
    /// <param name="replayed">是否为同一幂等键的重试。</param>
    public static CollectionBackfillView Of(IEnumerable<CollectionBackfillPlatformView> platforms, DateTimeOffset? deadlineAt = null, bool replayed = false)
    {
        var rows = Rows(platforms);
        var (queued, requeued, leased, unpaid) = (rows.Sum(row => row.QueuedCount), rows.Sum(row => row.RequeuedCount),
            rows.Sum(row => row.LeasedCount), rows.Sum(row => row.SkippedForCredits));
        if (queued + requeued > 0)
            return Sum(CollectionBackfillStatus.Queued, rows, PromptMonitoringPricing.Estimate((long)queued), queued > 0 ? deadlineAt : null, null,
                SubmittedText(rows, replayed), replayed);
        var busy = leased > 0 ? $"另有 {leased} 个组合正在采集中。" : "";
        bool Any(string code) => rows.Any(row => row.ReasonCode == code);
        if (unpaid > 0)
        {
            var needed = PromptMonitoringPricing.Estimate((long)unpaid);
            return Sum(CollectionBackfillStatus.Skipped, rows, needed, null, CreditInsufficientCode,
                $"积分不足，未补采：{unpaid} 个组合需要 {needed:0.###} 积分。{busy}", replayed);
        }
        if (Any(PlatformUnavailableCode))
            return Sum(CollectionBackfillStatus.Skipped, rows, 0m, null, PlatformUnavailableCode, $"缺失的组合所在的平台暂不可用，未补采。{busy}", replayed);
        if (Any(CollectionCoverageCodes.ScheduledSlotPending))
            return Sum(CollectionBackfillStatus.Skipped, rows, 0m, null, CollectionCoverageCodes.ScheduledSlotPending,
                $"下一轮定时采集即将开始，暂不补采缺失的组合，请稍后再试。{busy}", replayed);
        return Sum(CollectionBackfillStatus.NothingToBackfill, rows, 0m, null, CollectionCoverageCodes.NothingToBackfill,
            leased > 0 ? $"当前周期没有缺失的组合，{leased} 个组合正在采集中。" : "当前周期没有缺失的组合，没有可补的组合。", replayed);
    }

    /// <summary>
    /// 把国外平台与国内平台两部分合成一个品牌的结果。空值与「不适用」的部分不参与；只剩一部分时原样返回。
    /// 一部分已提交、另一部分被跳过时，管理员补采为 <see cref="CollectionBackfillStatus.Partial"/>，品牌侧为
    /// <see cref="CollectionBackfillStatus.Queued"/>，原因码都取被跳过的部分。预计积分只含已提交的部分；都没有提交时为各部分所需之和。
    /// </summary>
    /// <param name="foreign">国外平台部分；品牌没有国外平台目标时为空。</param>
    /// <param name="domestic">国内平台部分；品牌没有国内平台目标或旧配置尚未转换时为空。</param>
    /// <param name="admin">是否为管理员补采。</param>
    public static CollectionBackfillView Combine(CollectionBackfillView? foreign, CollectionBackfillView? domestic, bool admin)
    {
        var parts = new[] { (Name: "国外平台", View: foreign), (Name: "国内平台", View: domestic) }
            .Where(part => part.View is not null and not { Status: CollectionBackfillStatus.NotApplicable })
            .Select(part => (part.Name, View: part.View!)).ToArray();
        if (parts.Length == 0)
            return admin ? Refused(CollectionBackfillStatus.NotApplicable, null, "品牌没有可补采的平台。")
                : Refused(CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, "品牌没有启用可采集的平台，没有可补的组合。");
        if (parts.Length == 1) return parts[0].View;

        var rows = Rows(parts.SelectMany(part => part.View.Platforms));
        var submitted = parts.Where(part => part.View.Status == CollectionBackfillStatus.Queued).ToArray();
        var skipped = parts.Where(part => part.View.Status == CollectionBackfillStatus.Skipped).ToArray();
        // An unconfirmed part says so whatever the other one answers: the caller has to retry with the same key.
        var refusal = skipped.OrderBy(part => part.View.ReasonCode == FailedCode ? 0 : 1).Select(part => part.View).FirstOrDefault();
        if (submitted.Length > 0)
        {
            // Nothing new was queued when every part that queued pairs answers from its earlier call.
            var replayed = submitted.Any(part => part.View.Replayed) && submitted.All(part => part.View.Replayed || part.View.QueuedCount == 0);
            var message = SubmittedText(rows, replayed) + string.Concat(skipped.Select(part => $"{part.Name}：{part.View.Message}"));
            return Sum(admin && skipped.Length > 0 ? CollectionBackfillStatus.Partial : CollectionBackfillStatus.Queued, rows,
                submitted.Sum(part => part.View.EstimatedCredits), submitted.Max(part => part.View.DeadlineAt), refusal?.ReasonCode, message, replayed);
        }
        if (refusal is null)
            return Of(rows, replayed: parts.Any(part => part.View.Replayed));
        return Sum(CollectionBackfillStatus.Skipped, rows, skipped.Sum(part => part.View.EstimatedCredits), null, refusal.ReasonCode,
            string.Concat(skipped.Select(part => $"{part.Name}：{part.View.Message}")), skipped.Any(part => part.View.Replayed));
    }

    // One row per platform in catalog order, rows without anything to say left out.
    private static CollectionBackfillPlatformView[] Rows(IEnumerable<CollectionBackfillPlatformView> platforms)
        => platforms.GroupBy(row => row.PlatformKey, StringComparer.Ordinal)
            .Select(group => new CollectionBackfillPlatformView(group.Key, group.Sum(row => row.QueuedCount), group.Sum(row => row.RequeuedCount),
                group.Sum(row => row.LeasedCount), group.Sum(row => row.SkippedForCredits), group.Select(row => row.ReasonCode).FirstOrDefault(code => code is not null)))
            .Where(row => row.QueuedCount + row.RequeuedCount + row.LeasedCount + row.SkippedForCredits > 0 || row.ReasonCode is not null)
            .OrderBy(row => ModelCatalog.TryGet(row.PlatformKey)?.Order ?? int.MaxValue).ThenBy(row => row.PlatformKey, StringComparer.Ordinal).ToArray();

    private static CollectionBackfillView Sum(CollectionBackfillStatus status, CollectionBackfillPlatformView[] rows, decimal credits,
        DateTimeOffset? deadlineAt, string? code, string message, bool replayed)
        => new(status, rows.Sum(row => row.QueuedCount), rows.Sum(row => row.RequeuedCount), rows.Sum(row => row.LeasedCount),
            rows.Sum(row => row.SkippedForCredits), credits, deadlineAt, code, message, replayed, rows);

    private static string SubmittedText(IReadOnlyCollection<CollectionBackfillPlatformView> rows, bool replayed)
    {
        var (queued, requeued, leased, unpaid) = (rows.Sum(row => row.QueuedCount), rows.Sum(row => row.RequeuedCount),
            rows.Sum(row => row.LeasedCount), rows.Sum(row => row.SkippedForCredits));
        var unavailable = rows.Where(row => row.ReasonCode == PlatformUnavailableCode)
            .Select(row => ModelCatalog.TryGet(row.PlatformKey)?.DisplayName ?? row.PlatformKey).ToArray();
        var parts = new List<string>();
        if (queued > 0) parts.Add($"{(replayed ? "这次补采此前已提交" : "已排入补采")}：{queued} 个组合，约 {PromptMonitoringPricing.Estimate((long)queued):0.###} 积分，采到才扣");
        if (requeued > 0) parts.Add($"已重新下发 {requeued} 个还没采到的组合，不另扣积分");
        if (leased > 0) parts.Add($"{leased} 个组合正在采集中");
        if (unpaid > 0) parts.Add($"{unpaid} 个组合积分不足，未补采");
        if (rows.Any(row => row.ReasonCode == CollectionCoverageCodes.ScheduledSlotPending)) parts.Add("下一轮定时采集即将开始，其余缺失的组合暂不补采");
        if (unavailable.Length > 0) parts.Add($"{string.Join("、", unavailable)}暂不可用，未补采");
        return string.Join("；", parts) + "。";
    }
}
