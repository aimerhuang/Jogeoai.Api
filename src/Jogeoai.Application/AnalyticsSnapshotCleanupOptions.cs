namespace Jogeoai.Application;

/// <summary>过期分析快照清理的运行参数（配置节 AnalyticsSnapshotCleanup）。取值不大于 0 时按默认值。</summary>
public sealed class AnalyticsSnapshotCleanupOptions
{
    /// <summary>配置节名称。</summary>
    public const string Section = "AnalyticsSnapshotCleanup";

    /// <summary>是否注册清理后台服务；false 时 Worker 不注册它（回滚开关）。默认 true。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>两轮清理之间的间隔，默认 10 分钟。</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>宽限期：快照过期超过这个时长才删除，默认 1 小时。</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromHours(1);

    /// <summary>每批最多删除的快照行数，默认 500。</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>每轮最多执行的批数，默认 20，即每轮最多删除 10,000 行快照。</summary>
    public int MaxBatchesPerPass { get; set; } = 20;
}
