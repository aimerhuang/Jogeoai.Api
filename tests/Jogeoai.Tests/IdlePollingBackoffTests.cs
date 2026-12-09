using Jogeoai.Worker;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>空闲退避序列（第二批 W3）：连续空轮询时间隔翻倍到上限，领到任务后回到初始间隔；上限不大于初始间隔时间隔固定。</summary>
public sealed class IdlePollingBackoffTests
{
    [Theory]
    [InlineData(2, 10, new[] { 2, 4, 8, 10, 10, 10 })]
    [InlineData(3, 10, new[] { 3, 6, 10, 10, 10 })]
    [InlineData(2, 60, new[] { 2, 4, 8, 16, 32, 60, 60 })]
    public void IdleWaitsDoubleUpToTheCap(int initialSeconds, int maxSeconds, int[] expectedSeconds)
    {
        var backoff = new IdlePollingBackoff(TimeSpan.FromSeconds(initialSeconds), TimeSpan.FromSeconds(maxSeconds));
        var waits = expectedSeconds.Select(_ => backoff.Next()).ToArray();
        Assert.Equal(expectedSeconds.Select(s => TimeSpan.FromSeconds(s)).ToArray(), waits);
    }

    [Fact]
    public void ResetReturnsToTheInitialInterval()
    {
        var backoff = new IdlePollingBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.Equal(new double[] { 2, 4, 8, 10 }, Waits(backoff, 4));
        backoff.Reset();
        Assert.Equal(new double[] { 2, 4 }, Waits(backoff, 2));
        // Reset 之后的第一次等待就是初始间隔，不论之前已退避到哪一级。
        backoff.Reset();
        backoff.Reset();
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.Next());
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(3, 3)]
    public void CapNotAboveTheInitialIntervalKeepsTheIntervalFixed(int initialSeconds, int maxSeconds)
    {
        var backoff = new IdlePollingBackoff(TimeSpan.FromSeconds(initialSeconds), TimeSpan.FromSeconds(maxSeconds));
        Assert.All(Enumerable.Range(0, 6).Select(_ => backoff.Next()).ToArray(), wait => Assert.Equal(TimeSpan.FromSeconds(initialSeconds), wait));
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(10, 10)]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(61, 60)]
    [InlineData(1000, 60)]
    public void ConfiguredCapIsClampedToOneThroughSixtySeconds(int? configured, int expectedSeconds)
    {
        var options = configured is { } value ? new IdlePollingOptions { MaxDelaySeconds = value } : new IdlePollingOptions();
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), options.MaxDelay);
    }

    [Fact]
    public void CreateUsesTheDefaultCapWhenNoOptionsAreBound()
    {
        var unbound = IdlePollingBackoff.Create(TimeSpan.FromSeconds(2), null);
        Assert.Equal(new double[] { 2, 4, 8, 10, 10 }, Waits(unbound, 5));
        // 回滚开关：上限设为 2 时，2 秒的 Worker 回到原来的固定间隔，3 秒的提及分析仍为 3 秒。
        var rollback = Options.Create(new IdlePollingOptions { MaxDelaySeconds = 2 });
        var twoSeconds = IdlePollingBackoff.Create(TimeSpan.FromSeconds(2), rollback);
        var threeSeconds = IdlePollingBackoff.Create(TimeSpan.FromSeconds(3), rollback);
        Assert.Equal(new double[] { 2, 2, 2 }, Waits(twoSeconds, 3));
        Assert.Equal(new double[] { 3, 3, 3 }, Waits(threeSeconds, 3));
    }

    private static double[] Waits(IdlePollingBackoff backoff, int count)
        => Enumerable.Range(0, count).Select(_ => backoff.Next().TotalSeconds).ToArray();

    [Fact]
    public void InitialIntervalMustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdlePollingBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(10)));
    }
}
