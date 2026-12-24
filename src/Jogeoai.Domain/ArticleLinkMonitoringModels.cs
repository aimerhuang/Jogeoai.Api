namespace Jogeoai.Domain;

/// <summary>品牌时区自然日换算。</summary>
public static class ArticleMonitoringCalendar
{
    /// <summary>自动发现的回溯窗口天数（含今天共 30 个本地自然日）。</summary>
    public const int BackfillDays = 30;

    /// <summary>按时区标识解析时区；无法解析时回退 UTC。</summary>
    public static TimeZoneInfo ResolveZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim()); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        { return TimeZoneInfo.Utc; }
    }

    /// <summary>UTC 时刻对应的本地自然日。</summary>
    public static DateOnly LocalDate(DateTimeOffset utcNow, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, zone).DateTime);

    /// <summary>自动发现首次回溯窗口的 UTC 起点：本地今天 00:00 往前 BackfillDays − 1 天。</summary>
    public static DateTimeOffset BackfillFromUtc(DateTimeOffset utcNow, TimeZoneInfo zone)
        => new(TimeZoneInfo.ConvertTimeToUtc(
            LocalDate(utcNow, zone).AddDays(-(BackfillDays - 1)).ToDateTime(TimeOnly.MinValue), zone));
}

/// <summary>自动发现文章的来源摘要。</summary>
/// <param name="CheckId">最早引用该链接的回答 Check。</param>
/// <param name="DiscoveredAt">自动发现时间（UTC）。</param>
/// <param name="Engine">该回答的平台标识，与 PlatformKey 同值。</param>
public sealed record ArticleDiscoverySummary(Guid CheckId, DateTimeOffset DiscoveredAt, string Engine)
{
    /// <summary>平台标识。</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public string PlatformKey { get => PlatformIdentity.Key(Engine); init => _ = value; }
}

/// <summary>一次发现通过的结果。</summary>
/// <param name="Scanned">本次扫描到的候选 URL 数。</param>
/// <param name="Created">新建的自动发现文章数。</param>
/// <param name="SkippedExisting">因已登记（含已停用）而跳过的 URL 数。</param>
/// <param name="SkipReason">整个品牌被跳过的原因；正常处理时为空。</param>
public sealed record ArticleDiscoveryPassResult(int Scanned, int Created, int SkippedExisting, string? SkipReason = null);

/// <summary>Worker 一轮处理的汇总。</summary>
/// <param name="Sites">处理的品牌数。</param>
/// <param name="Discovered">新建的自动发现文章数。</param>
/// <param name="TitlesRead">本轮读取标题的链接数。</param>
/// <param name="RoundsReleased">退回积分预占的遗留轮次数。</param>
public sealed record ArticleLinkMonitoringPassResult(int Sites, int Discovered, int TitlesRead, int RoundsReleased);
