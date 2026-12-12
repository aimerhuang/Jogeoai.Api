namespace Jogeoai.Application;

/// <summary>后台品牌目录的纯规则：每日监控状态的取值，以及「今日」所用的北京时间自然日区间。不读库。</summary>
public static class AdminSiteRules
{
    /// <summary>每日监控开启：有主计划且启用；或没有主计划、租户已开放 App 渠道且 App 计划启用。</summary>
    public const string MonitoringEnabled = "enabled";

    /// <summary>每日监控已暂停：用于判断的那个计划存在但未启用。</summary>
    public const string MonitoringPaused = "paused";

    /// <summary>每日监控从未建立：没有主计划，也没有可用于判断的 App 计划。</summary>
    public const string MonitoringNone = "none";

    /// <summary>每日监控状态的全部取值。</summary>
    public static IReadOnlyList<string> MonitoringStates { get; } = [MonitoringEnabled, MonitoringPaused, MonitoringNone];

    /// <summary>北京时间相对 UTC 的固定偏移（UTC+8，没有夏令时）。</summary>
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    /// <summary>
    /// <paramref name="now"/> 所在的北京时间自然日，以 UTC 表示的左闭右开区间 [当日 0 点, 次日 0 点)。
    /// </summary>
    /// <param name="now">当前时间（任意偏移）。</param>
    /// <returns>区间起点（含）与终点（不含），偏移均为 UTC。</returns>
    public static (DateTimeOffset From, DateTimeOffset To) BeijingDay(DateTimeOffset now)
    {
        var local = now.ToOffset(BeijingOffset);
        var start = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, BeijingOffset);
        return (start.ToUniversalTime(), start.AddDays(1).ToUniversalTime());
    }
}
