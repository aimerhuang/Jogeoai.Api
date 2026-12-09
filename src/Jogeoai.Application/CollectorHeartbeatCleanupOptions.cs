namespace Jogeoai.Application;

/// <summary>采集心跳行保留期清理的运行参数（配置节 CollectorHeartbeatCleanup）。取值不大于 0 时按默认值。</summary>
public sealed class CollectorHeartbeatCleanupOptions
{
    /// <summary>配置节名称。</summary>
    public const string Section = "CollectorHeartbeatCleanup";

    /// <summary>是否注册清理后台服务；false 时 Worker 不注册它（回滚开关）。默认 true。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>两轮清理之间的间隔，默认 1 小时。</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>心跳行的保留期：创建时间早于“当前 UTC 减保留期”的心跳行才删除，默认 30 天。</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>每批最多删除的心跳行数，默认 1,000。</summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>每轮最多执行的批数，默认 20，即每轮最多删除 20,000 行心跳。</summary>
    public int MaxBatchesPerPass { get; set; } = 20;
}
