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
    /// <summary>跨品牌共享绑定的内部开关（配置节 AndroidWeb:SharedBindings）。</summary>
    public AndroidWebSharedBindingsOptions SharedBindings { get; set; } = new();
    /// <summary>自动验证题（配置节 AndroidWeb:Verification）。</summary>
    public AndroidWebVerificationOptions Verification { get; set; } = new();
    /// <summary>验证调度配置。</summary>
    public bool IsValid() => QueueGraceMinutes is >= 1 and <= 1440 && ExecutionMinutes is >= 1 and <= 1440
        && MaxChecks is >= 1 and <= 4000 && MaxForecastHours is >= 1 and <= 168
        && (Verification ?? new()).IntervalSeconds is >= 5 and <= 3600 && (Verification ?? new()).BatchSize is >= 1 and <= 200;
}

/// <summary>
/// 安卓网页自动验证题（design 第 5 节）：Worker 定期为已批准、已声明、探测健康但尚未验证的共享绑定各建一道定向验证题，
/// 入库成功即通过，失败按 5 / 15 / 60 分钟退避重试。关闭后不再建验证题，未验证的绑定停在待验证（用于出问题时止血）。
/// 共享绑定开关关闭或缺迁移 070 / 071 时不运行。
/// </summary>
public sealed class AndroidWebVerificationOptions
{
    /// <summary>是否自动建验证题，默认开启。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>扫描间隔（秒），范围 5–3600，默认 30。</summary>
    public int IntervalSeconds { get; set; } = 30;
    /// <summary>每轮最多建单的绑定数，范围 1–200，默认 20。</summary>
    public int BatchSize { get; set; } = 20;
}

/// <summary>
/// 跨品牌共享绑定的内部开关（迁移 070）。开启且已执行 070 时，账号与配额读全局账号表，领取按任务所属的品牌和租户判断；
/// 关闭或缺 070 时走上线前的逻辑。只用于出问题时回退服务端，保留一个版本后删除。
/// </summary>
public sealed class AndroidWebSharedBindingsOptions
{
    /// <summary>是否启用共享绑定的派单逻辑，默认开启。</summary>
    public bool Enabled { get; set; } = true;
}
