namespace Jogeoai.Application;

/// <summary>手动安卓网页采集的建单和租约边界。</summary>
public sealed class AndroidWebQueueOptions
{
    /// <summary>每条检查从预计开始到排队截止的余量（分钟）。</summary>
    public int QueueGraceMinutes { get; set; } = 30;
    /// <summary>领取后最长执行时间（分钟），包括原设备恢复。</summary>
    public int ExecutionMinutes { get; set; } = 15;
    /// <summary>每次建单容纳的最大检查数。</summary>
    public int MaxChecks { get; set; } = 100;
    /// <summary>可接受的最晚预计完成时间距现在的小时数。</summary>
    public int MaxForecastHours { get; set; } = 4;
    /// <summary>验证调度配置。</summary>
    public bool IsValid() => QueueGraceMinutes is >= 1 and <= 1440 && ExecutionMinutes is >= 1 and <= 1440
        && MaxChecks is >= 1 and <= 4000 && MaxForecastHours is >= 1 and <= 168;
}
