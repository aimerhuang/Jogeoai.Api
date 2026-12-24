using System.Globalization;

namespace Jogeoai.Domain;

/// <summary>
/// 监控轮次时刻（迁移 087 monitoring_round_settings，系统级一行，系统管理员在后台「系统设置」修改）：每天只有一轮监控，
/// 一个整分钟的本地时刻，按各计划自己的时区解释，同时用于每日监控主计划、国内平台计划，以及转换前的 App 计划（同一轮合并判断积分）与网页端计划（单独判断积分）。
/// 未迁移时按 <see cref="Default"/>（12:01）运行。不适用于免费体检、公开品牌榜与用户自建计划。
/// </summary>
/// <param name="Main">每日监控时刻：每日监控主计划与 App 计划。</param>
public sealed record MonitoringRoundTimes(TimeOnly Main)
{
    /// <summary>保存的时刻格式不对或不满足规则：400。</summary>
    public const string InvalidCode = "MONITORING_ROUND_TIMES_INVALID";

    /// <summary>保存时带的 expectedUpdatedAt 与当前最后修改时间不一致：409。</summary>
    public const string ConflictCode = "MONITORING_ROUND_TIMES_CONFLICT";

    /// <summary>迁移 087 未执行时后台接口返回的错误码（503）；其余读取按默认值运行。</summary>
    public const string SchemaNotMigratedCode = "MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED";

    /// <summary>租户经计划接口修改系统监控主计划的时刻：400。</summary>
    public const string ScheduleTimeLockedCode = "SYSTEM_SCHEDULE_TIME_LOCKED";

    /// <summary>默认时刻：每日监控 12:01（未执行迁移 087 或读不到设置时使用）。</summary>
    public static MonitoringRoundTimes Default { get; } = new(new TimeOnly(12, 1));

    /// <summary>第一条不满足的规则（中文说明）；全部满足时为空。规则：时刻是整分钟。</summary>
    public string? Validate() => IsWholeMinute(Main) ? null : "时刻须为整分钟（HH:mm）。";

    /// <summary>系统计划使用的时刻：主计划、国内平台计划、App 计划与网页端计划 → 每日监控时刻；其他计划（已停用的凌晨 / App 晚间计划、用户自建计划等）为空。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public TimeOnly? For(string? scheduleName) => scheduleName switch
    {
        PromptMonitoringIdentity.ScheduleName or PromptMonitoringIdentity.DomesticScheduleName
            or PromptMonitoringIdentity.AppScheduleName or PromptMonitoringIdentity.WebScheduleName => Main,
        _ => null,
    };

    /// <summary>跟随每日监控时刻的系统计划名称：主计划、国内平台计划、App 计划、网页端计划。</summary>
    public static IReadOnlyList<string> SystemScheduleNames { get; } =
        [PromptMonitoringIdentity.ScheduleName, PromptMonitoringIdentity.DomesticScheduleName, PromptMonitoringIdentity.AppScheduleName,
            PromptMonitoringIdentity.WebScheduleName];

    /// <summary>时刻的 <c>HH:mm</c> 写法。</summary>
    /// <param name="time">时刻。</param>
    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>解析 <c>HH:mm</c>（两位小时、两位分钟）；格式不对时返回 false。</summary>
    /// <param name="value">时刻字符串。</param>
    /// <param name="time">解析结果。</param>
    public static bool TryParse(string? value, out TimeOnly time)
        => TimeOnly.TryParseExact(value?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static bool IsWholeMinute(TimeOnly time) => time.Second == 0 && time.Millisecond == 0 && time.Microsecond == 0 && time.Nanosecond == 0;
}

/// <summary>监控轮次时刻的后台视图：当前每日监控时刻与最后修改人、时间。</summary>
/// <param name="Times">当前时刻。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；保存时作为 expectedUpdatedAt 传回。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；从未修改时为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；从未修改或用户不存在时为空。</param>
public sealed record MonitoringRoundTimesView(MonitoringRoundTimes Times, DateTimeOffset? UpdatedAt, Guid? UpdatedBy, string? UpdatedByName);

/// <summary>保存监控轮次时刻的结果。</summary>
/// <param name="View">保存后的设置。</param>
/// <param name="AlignedPlanCount">本次改了时刻的系统计划数（主计划、App 计划、网页端计划，含停用的）；值没变时为 0。</param>
/// <param name="AdjustedTaskCount">本次把截止移到新时刻的在途 App 与网页端任务数（网页端任务的截止为新时刻前 30 分钟）；值没变时为 0。</param>
public sealed record MonitoringRoundTimesSaveResult(MonitoringRoundTimesView View, int AlignedPlanCount, int AdjustedTaskCount);
