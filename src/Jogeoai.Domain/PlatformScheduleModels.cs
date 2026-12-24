namespace Jogeoai.Domain;

/// <summary>采集计划的选择：提问 × 平台。</summary>
/// <param name="PromptIds">要采集的提问标识。</param>
/// <param name="PlatformKeys">要采集的平台标识，例如 doubao、chatgpt；每日监控计划里各提问的平台范围可能更小。</param>
/// <param name="SampleCount">每条提问在每个平台上的独立样本数。</param>
public sealed record PlatformScheduleSelection(IReadOnlyList<Guid> PromptIds, IReadOnlyList<string> PlatformKeys, int SampleCount = 1);

/// <summary>采集计划的公开视图；每个品牌的每日监控合成一条，含国内与国外平台。</summary>
/// <param name="Id">计划标识，修改与启停使用它。</param>
/// <param name="SiteId">所属站点。</param>
/// <param name="Name">计划名称；系统维护的计划为「每日监控」。</param>
/// <param name="Cadence">每日 daily 或每周 weekly。</param>
/// <param name="DayOfWeek">每周计划的星期，星期日为 0。</param>
/// <param name="LocalTime">计划的当地时刻，格式 HH:mm。</param>
/// <param name="TimeZone">IANA 时区标识。</param>
/// <param name="Selection">采集选择。</param>
/// <param name="Enabled">是否启用。</param>
/// <param name="NextSlotAt">下次执行的 UTC 时间。</param>
/// <param name="MissedSlots">因停机而跳过的累计时隙数。</param>
/// <param name="Version">配置版本，PATCH 时用作预期版本。</param>
/// <param name="CreatedAt">创建的 UTC 时间。</param>
/// <param name="UpdatedAt">更新的 UTC 时间。</param>
public sealed record PlatformScheduleView(
    Guid Id, Guid SiteId, string Name, string Cadence, int? DayOfWeek,
    string LocalTime, string TimeZone, PlatformScheduleSelection Selection,
    bool Enabled, DateTimeOffset? NextSlotAt, int MissedSlots, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>采集计划对外视图的投影（纯函数，Trellis 12-23-domestic-channel-unify，design §9.3）。</summary>
public static class PlatformSchedules
{
    /// <summary>系统维护的计划对外的名称。</summary>
    public const string MonitoringName = "每日监控";

    /// <summary>
    /// 一条计划的公开视图。每日监控由两条内部计划组成：国外平台的主计划与国内平台计划；两条都有时以主计划为准（标识、启停、时区、版本），
    /// 提问与平台取并集，下次执行取较早的一个。
    /// </summary>
    /// <param name="schedule">计划；品牌同时有主计划与国内平台计划时传主计划。</param>
    /// <param name="domestic">品牌的国内平台计划；<paramref name="schedule"/> 不是主计划或没有时为空。</param>
    public static PlatformScheduleView Of(CollectionScheduleView schedule, CollectionScheduleView? domestic = null)
    {
        var plans = domestic is null ? [schedule] : new[] { schedule, domestic };
        return new(schedule.Id, schedule.SiteId, PromptMonitoringIdentity.ReservedScheduleNames.Contains(schedule.Name) ? MonitoringName : schedule.Name,
            schedule.Cadence, schedule.DayOfWeek, schedule.LocalTime, schedule.TimeZone,
            new(plans.SelectMany(plan => plan.Selection.PromptIds).Distinct().ToArray(),
                PlatformIdentity.InOrder(plans.SelectMany(plan => plan.Selection.Targets).Select(target => PlatformIdentity.Key(target.Engine))
                    .Distinct(StringComparer.Ordinal)).ToArray(), schedule.Selection.SampleCount),
            schedule.Enabled, plans.Min(plan => plan.NextSlotAt), schedule.MissedSlots, schedule.Version, schedule.CreatedAt, schedule.UpdatedAt);
    }
}
