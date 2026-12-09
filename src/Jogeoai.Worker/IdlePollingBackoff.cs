using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>
/// 后台领取 Worker 空闲轮询的退避参数（配置节 <c>IdlePolling</c>）。连续空轮询时等待时长从各 Worker 的初始间隔起逐次翻倍，
/// 不超过上限；领到任务后回到初始间隔。
/// </summary>
public sealed class IdlePollingOptions
{
    /// <summary>配置节名称。</summary>
    public const string Section = "IdlePolling";

    /// <summary>未配置时的等待上限（秒）。</summary>
    public const int DefaultMaxDelaySeconds = 10;

    /// <summary>
    /// 连续空轮询时等待时长的上限（秒），默认 10，超出 1–60 时按边界取值。上限不大于某个 Worker 的初始间隔时，该 Worker
    /// 的间隔固定为初始间隔，即退避前的行为；设为 2 后重启 Worker 即可关闭退避。
    /// </summary>
    public int MaxDelaySeconds { get; set; } = DefaultMaxDelaySeconds;

    /// <summary>按 1–60 秒取值后的等待上限。</summary>
    public TimeSpan MaxDelay => TimeSpan.FromSeconds(Math.Clamp(MaxDelaySeconds, 1, 60));
}

/// <summary>
/// 一个 Worker 实例的空闲等待序列：<see cref="Next"/> 返回本次等待并把下次翻倍（不超过上限），<see cref="Reset"/> 回到初始间隔。
/// 初始 2 秒、上限 10 秒时为 2、4、8、10、10…；初始 3 秒时为 3、6、10、10…。上限不大于初始间隔时始终返回初始间隔。
/// 不是线程安全的：每个 Worker 循环各持一个。
/// </summary>
internal sealed class IdlePollingBackoff
{
    private readonly TimeSpan initial;
    private readonly TimeSpan max;
    private TimeSpan next;

    internal IdlePollingBackoff(TimeSpan initial, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initial, TimeSpan.Zero);
        this.initial = initial;
        this.max = max > initial ? max : initial;
        next = initial;
    }

    /// <summary>Uses the configured cap, or the default when the host did not bind <see cref="IdlePollingOptions"/>.</summary>
    internal static IdlePollingBackoff Create(TimeSpan initial, IOptions<IdlePollingOptions>? options)
        => new(initial, (options?.Value ?? new IdlePollingOptions()).MaxDelay);

    /// <summary>The wait for this idle poll; the following one doubles, up to the cap.</summary>
    internal TimeSpan Next()
    {
        var current = next;
        next = current.Ticks >= max.Ticks / 2 ? max : current + current;
        return current;
    }

    /// <summary>Work was found: the next idle wait starts again from the initial interval.</summary>
    internal void Reset() => next = initial;
}
