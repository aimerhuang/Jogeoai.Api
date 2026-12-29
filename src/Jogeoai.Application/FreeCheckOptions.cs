namespace Jogeoai.Application;

/// <summary>首页免费体检的开关、额度和报告时效。</summary>
public sealed class FreeCheckOptions
{
    /// <summary>是否接受新体检。</summary>
    public bool Enabled { get; set; }
    /// <summary>每日全站可建体检数。</summary>
    public int DailyLimit { get; set; } = 20;
    /// <summary>每日每个可确定来源的体检数。</summary>
    public int PerIpDailyLimit { get; set; } = 1;
    /// <summary>每个 App 采集任务的有效窗口（分钟）。</summary>
    public int CollectWindowMinutes { get; set; } = 90;
    /// <summary>自建单起保留报告的天数。</summary>
    public int ReportRetentionDays { get; set; } = 30;
    /// <summary>分析结束后等待口碑判定的最长时间（分钟）。</summary>
    public int SentimentGraceMinutes { get; set; } = 5;
    /// <summary>
    /// 剩余任务都已尝试失败、且整份体检连续这么多分钟没有任何采集活动时，不再等到采集窗口结束，提前把它们记为未采集并出报告。
    /// 0 表示关闭，始终等到采集窗口结束。
    /// </summary>
    public int StallMinutes { get; set; } = 10;
    /// <summary>是否用模型生成体检解读；关闭后报告和邮件照常，只是没有解读。</summary>
    public bool InsightEnabled { get; set; } = true;
    /// <summary>生成一次解读最多等待的秒数。报告邮件在解读之后发出，最多尝试两次。</summary>
    public int InsightTimeoutSeconds { get; set; } = 90;
    /// <summary>每日额度的自然日时区。</summary>
    public string TimeZone { get; set; } = "Asia/Shanghai";

    /// <summary>校验额度、窗口和时区。</summary>
    public bool IsValid() => DailyLimit is >= 1 and <= 10000 && PerIpDailyLimit is >= 1 and <= 100
        && CollectWindowMinutes is >= 15 and <= 1440 && ReportRetentionDays is >= 1 and <= 365
        && SentimentGraceMinutes is >= 0 and <= 60 && StallMinutes is >= 0 and <= 240
        && InsightTimeoutSeconds is >= 10 and <= 300 && !string.IsNullOrWhiteSpace(TimeZone)
        && TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone) && zone.HasIanaId;
}
