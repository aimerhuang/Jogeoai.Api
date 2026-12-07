using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>任务透视的纯函数：检测阶段分类（design §3.1）、计数归并、Active 与失败统计的轮次范围。</summary>
public sealed class CollectionTaskStatusRulesTests
{
    [Theory]
    // API 检测：pending 排队、running 执行（含可重试失败后仍保持 running）。
    [InlineData("pending", "api", null, CollectionTaskPhase.Queued)]
    [InlineData("running", "api", null, CollectionTaskPhase.Running)]
    // API 检测不经采集任务执行：即使有同检测的采集任务状态也只看检测自身。
    [InlineData("pending", "api", "leased", CollectionTaskPhase.Queued)]
    // App 与国内网页：领取后检测仍是 pending，只能从采集任务判断执行中。
    [InlineData("pending", "app", "pending", CollectionTaskPhase.Queued)]
    [InlineData("pending", "app", "retryable_failed", CollectionTaskPhase.Queued)]
    [InlineData("pending", "app", "leased", CollectionTaskPhase.Running)]
    [InlineData("pending", "app", "collecting", CollectionTaskPhase.Running)]
    [InlineData("pending", "scraped", "leased", CollectionTaskPhase.Running)]
    [InlineData("pending", "scraped", "collecting", CollectionTaskPhase.Running)]
    [InlineData("pending", "scraped", "pending", CollectionTaskPhase.Queued)]
    // Cloro（scraped、没有采集任务）与采集方式缺失的历史数据按检测状态判断。
    [InlineData("pending", "scraped", null, CollectionTaskPhase.Queued)]
    [InlineData("pending", null, null, CollectionTaskPhase.Queued)]
    [InlineData("pending", null, "collecting", CollectionTaskPhase.Running)]
    [InlineData("running", "app", "pending", CollectionTaskPhase.Running)]
    [InlineData("running", null, null, CollectionTaskPhase.Running)]
    // 已结束或不认识的检测状态不计入实时采集。
    [InlineData("succeeded", "api", null, CollectionTaskPhase.None)]
    [InlineData("failed", "app", "terminal_failed", CollectionTaskPhase.None)]
    [InlineData("cancelled", "app", "terminal_failed", CollectionTaskPhase.None)]
    [InlineData("succeeded", "app", "collecting", CollectionTaskPhase.None)]
    [InlineData("unknown_state", "api", null, CollectionTaskPhase.None)]
    [InlineData(null, "api", null, CollectionTaskPhase.None)]
    public void ClassifyCoversEveryBranch(string? checkStatus, string? captureMode, string? taskStatus, CollectionTaskPhase expected)
        => Assert.Equal(expected, CollectionTaskStatusRules.Classify(checkStatus, captureMode, taskStatus));

    [Fact]
    public void TallySumsGroupCountsByPhaseAndIgnoresFinishedChecks()
    {
        var (queued, running) = CollectionTaskStatusRules.Tally(
        [
            new("pending", "api", null, 4),
            new("running", "api", null, 3),
            new("pending", "app", "pending", 2),
            new("pending", "app", "leased", 1),
            new("pending", "app", "collecting", 5),
            new("pending", "scraped", "retryable_failed", 6),
            new("succeeded", "api", null, 100),
            new("cancelled", "app", "terminal_failed", 7),
        ]);
        Assert.Equal(4 + 2 + 6, queued);
        Assert.Equal(3 + 1 + 5, running);
        Assert.Equal((0L, 0L), CollectionTaskStatusRules.Tally([]));
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 0, 0, true)]
    [InlineData(0, 1, 0, true)]
    [InlineData(0, 0, 1, true)]
    public void ActiveIsTheSumOfTheThreeLiveCounts(long queued, long running, long analyzing, bool active)
    {
        // 区间计数（已完成、失败、未采集）不影响 Active。
        var view = CollectionTaskStatusRules.Compose(DateTimeOffset.UnixEpoch, queued, running, analyzing,
            analyzing, 0, 50, 3, 2);
        Assert.Equal(active, view.Active);
        Assert.Equal(new MonitoringTaskStatusLive(queued, running, analyzing, analyzing, 0), view.Live);
        Assert.Equal(new MonitoringTaskStatusWindow(50, 3, 2), view.Window);
        Assert.Equal(DateTimeOffset.UnixEpoch, view.AsOf);
    }

    [Fact]
    public void ComposeKeepsTheTwoAnalysisStagesSeparateFromTheDeduplicatedTotal()
    {
        // 同一检测同时缺两段时 analyzing 只计 1（去重在 SQL 中完成），两段各自仍计 1。
        var view = CollectionTaskStatusRules.Compose(DateTimeOffset.UnixEpoch, 0, 0, 1, 1, 1, 0, 0, 0);
        Assert.True(view.Active);
        Assert.Equal(1, view.Live.Analyzing);
        Assert.Equal(1, view.Live.AnalyzingMentions);
        Assert.Equal(1, view.Live.AnalyzingReputation);
    }

    [Fact]
    public void FailureRunRangeCoversTheWeeklyAppDeadline()
    {
        var from = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        var (runFrom, runTo) = CollectionTaskStatusRules.FailureRunRange(from, to);
        Assert.Equal(from.AddDays(-9), runFrom);
        Assert.Equal(to.AddDays(1), runTo);
        // App 1次/周 的截止最长约八天：今天判定未采集的检测，其轮次最早创建于八天前，仍在候选范围内。
        Assert.True(from.AddDays(-8) >= runFrom);
    }
}
