using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Worker;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 领取 Worker 的空闲退避（第二批 W3），用虚拟时钟观察每次等待：连续空轮询时等待增长到上限，领到任务后回到初始间隔；
/// 空闲期间到达的任务在上限之内被领取；提及分析有待补的进度统计时保持 3 秒。
/// </summary>
public sealed class IdlePollingWorkerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnalysisWorkerKeepsThreeSecondsWhileAProgressCountIsDeferredAndBacksOffOtherwise()
    {
        // 每次调用的（处理数，调用结束时是否有被节流跳过、待补做的进度统计）。
        var store = new ScriptedAnalysisStore([(0, false), (0, false), (0, false), (0, false), (2, false), (0, true), (0, true), (0, false), (0, false)]);
        var clock = new VirtualTimeProvider(Start);
        using var worker = new AnalysisWorker(store, NullLogger<AnalysisWorker>.Instance) { Clock = clock };

        await RunUntilAsync(worker, store.Exhausted.Task);

        // 空闲 3、6、10、10；处理到回答后不等待并复位；有待补统计时两次都等 3 秒；之后从 3 秒重新退避。
        Assert.Equal(Seconds(3, 6, 10, 10, 3, 3, 3, 6), clock.Delays);
    }

    [Fact]
    public async Task AnalysisWorkerWithTheRollbackCapStaysAtThreeSeconds()
    {
        var store = new ScriptedAnalysisStore([(0, false), (0, false), (0, false), (0, true)]);
        var clock = new VirtualTimeProvider(Start);
        using var worker = new AnalysisWorker(store, NullLogger<AnalysisWorker>.Instance,
            Options.Create(new IdlePollingOptions { MaxDelaySeconds = 2 })) { Clock = clock };

        await RunUntilAsync(worker, store.Exhausted.Task);

        Assert.Equal(Seconds(3, 3, 3, 3), clock.Delays);
    }

    [Fact]
    public async Task ResearchWorkerBacksOffWhileIdleAndResetsAfterAJob()
    {
        var clock = new VirtualTimeProvider(Start);
        var store = new ScriptedResearchStore(clock, arrival: TimeSpan.FromSeconds(25), parkAfterCalls: 8);
        using var worker = new BrandResearchWorker(store.Proxy, [], new NoHttpClients(), NullLogger<BrandResearchWorker>.Instance) { Clock = clock };

        await RunUntilAsync(worker, store.Parked.Task);

        // 轮询于 0、2、6、14、24 秒均为空；34 秒领到 25 秒到达的任务（滞后 9 秒）；处理后立即再领，从 2 秒重新退避。
        Assert.Equal(Seconds(0, 2, 6, 14, 24, 34, 34, 36), store.Polls.Select(at => at - Start).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(34), store.ClaimedAt - Start);
        Assert.Equal(Seconds(2, 4, 8, 10, 10, 2, 4), clock.Delays);
    }

    [Theory]
    [InlineData(10.5)]
    [InlineData(24.001)]
    [InlineData(34)]
    [InlineData(57.25)]
    [InlineData(120)]
    public async Task AJobArrivingAfterALongIdlePeriodIsClaimedWithinTheTenSecondCap(double arrivalSeconds)
    {
        var clock = new VirtualTimeProvider(Start);
        var arrival = TimeSpan.FromSeconds(arrivalSeconds);
        var store = new ScriptedResearchStore(clock, arrival, parkAfterCalls: null);
        using var worker = new BrandResearchWorker(store.Proxy, [], new NoHttpClients(), NullLogger<BrandResearchWorker>.Instance) { Clock = clock };

        await RunUntilAsync(worker, store.Parked.Task);

        var lag = store.ClaimedAt - Start - arrival;
        Assert.InRange(lag, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        // 空闲期间等待只增不减、从不超过 10 秒；空闲足够久时已到达上限。
        var delays = clock.Delays;
        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)));
        Assert.Equal(delays.Order().ToArray(), delays);
        if (arrivalSeconds > 24) Assert.Equal(TimeSpan.FromSeconds(10), delays[^1]);
    }

    [Theory]
    [InlineData(null, new[] { 2, 4, 8, 10, 10, 10 })]
    [InlineData(2, new[] { 2, 2, 2, 2, 2, 2 })]
    [InlineData(0, new[] { 2, 2, 2, 2, 2, 2 })]
    [InlineData(60, new[] { 2, 4, 8, 16, 32, 60 })]
    [InlineData(1000, new[] { 2, 4, 8, 16, 32, 60 })]
    public async Task ItemSyncWorkerIdleWaitsFollowTheConfiguredCap(int? maxDelaySeconds, int[] expectedSeconds)
    {
        var clock = new VirtualTimeProvider(Start);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var store = KnowledgeExtractWorkerTests.Stub.Create<IBrandKnowledgeItemStore>((method, args) =>
        {
            Assert.Equal(nameof(IBrandKnowledgeItemStore.ClaimSyncAsync), method.Name);
            if (++calls <= expectedSeconds.Length) return Task.FromResult<BrandKnowledgeSyncLease?>(null);
            parked.TrySetResult();
            return ParkAsync<BrandKnowledgeSyncLease?>((CancellationToken)args![2]!);
        });
        var knowledge = KnowledgeExtractWorkerTests.Stub.Create<IKnowledgeStore>((method, _) => throw new NotSupportedException(method.Name));
        var options = maxDelaySeconds is { } max ? Options.Create(new IdlePollingOptions { MaxDelaySeconds = max }) : null;
        using var worker = new KnowledgeItemSyncWorker(store, knowledge, NullLogger<KnowledgeItemSyncWorker>.Instance, options) { Clock = clock };

        await RunUntilAsync(worker, parked.Task);

        Assert.Equal(Seconds(expectedSeconds.Select(s => (double)s).ToArray()), clock.Delays);
    }

    internal static async Task RunUntilAsync(BackgroundService worker, Task condition)
    {
        await worker.StartAsync(CancellationToken.None);
        try { await condition.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    internal static async Task<T> ParkAsync<T>(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    internal static TimeSpan[] Seconds(params double[] seconds) => seconds.Select(TimeSpan.FromSeconds).ToArray();

    /// <summary>按脚本返回处理数与「是否有待补统计」；脚本用完后发出信号并挂起到 Worker 停止。</summary>
    private sealed class ScriptedAnalysisStore((int Processed, bool Deferred)[] script) : IAnalysisStore
    {
        private int calls;
        public TaskCompletionSource Exhausted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasDeferredProgressRefresh { get; private set; }

        public async Task<int> ProcessPendingAsync(string workerId, int limit = 10, CancellationToken cancellationToken = default)
        {
            if (calls < script.Length)
            {
                var (processed, deferred) = script[calls++];
                HasDeferredProgressRefresh = deferred;
                return processed;
            }
            Exhausted.TrySetResult();
            return await ParkAsync<int>(cancellationToken);
        }

        public Task<AnalysisJobView> CreateJobAsync(Guid tenantId, Guid siteId, string idempotencyKey, AnalysisJobRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AnalysisRebuildCandidate>> FindSitesNeedingRebuildAsync(int limit,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AnalysisJobView?> GetJobAsync(Guid tenantId, Guid siteId, Guid jobId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<CheckAnalysisView?> GetCheckAnalysisAsync(Guid tenantId, Guid checkId, Guid? releaseId = null,
            long? analysisWatermark = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// 研究任务在虚拟时刻 arrival 入队；每次领取记录虚拟时间。领到的任务续租失败，Worker 立即放弃（不调用 Provider）。
    /// parkAfterCalls 为空时在领到任务后的下一次领取挂起，否则在第 parkAfterCalls + 1 次领取挂起。
    /// </summary>
    private sealed class ScriptedResearchStore
    {
        private readonly List<DateTimeOffset> polls = [];
        private bool claimed;

        public ScriptedResearchStore(VirtualTimeProvider clock, TimeSpan arrival, int? parkAfterCalls)
        {
            Proxy = KnowledgeExtractWorkerTests.Stub.Create<IResearchStore>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IResearchStore.LeaseAsync):
                        var now = clock.GetUtcNow();
                        if ((parkAfterCalls is { } limit && polls.Count >= limit) || (parkAfterCalls is null && claimed))
                        {
                            Parked.TrySetResult();
                            return ParkAsync<ResearchWorkItem?>((CancellationToken)args![2]!);
                        }
                        polls.Add(now);
                        if (claimed || now - Start < arrival) return Task.FromResult<ResearchWorkItem?>(null);
                        claimed = true;
                        ClaimedAt = now;
                        return Task.FromResult<ResearchWorkItem?>(new ResearchWorkItem(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                            Guid.NewGuid(), new StartBrandResearchRequest("https://example.com", "退避测试品牌", 10), 1, "research-test:lease", null));
                    case nameof(IResearchStore.RenewLeaseAsync):
                        return Task.FromResult(false);
                    default:
                        throw new NotSupportedException(method.Name);
                }
            });
        }

        public IResearchStore Proxy { get; }
        public TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<DateTimeOffset> Polls => polls;
        public DateTimeOffset ClaimedAt { get; private set; }
    }

    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException("no HTTP in idle polling tests");
    }
}

/// <summary>
/// 虚拟时钟：每创建一个计时器（Worker 的 Task.Delay）就把当前时间推进到期时长并立即触发，记录每次等待；测试不真正睡眠。
/// 只适用于单个顺序循环的 Worker。
/// </summary>
internal sealed class VirtualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly object gate = new();
    private readonly List<TimeSpan> delays = [];
    private DateTimeOffset now = start;

    public IReadOnlyList<TimeSpan> Delays { get { lock (gate) return delays.ToArray(); } }

    public override DateTimeOffset GetUtcNow() { lock (gate) return now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (gate)
        {
            now += dueTime;
            delays.Add(dueTime);
        }
        ThreadPool.UnsafeQueueUserWorkItem(s => callback(s), state);
        return new FiredTimer();
    }

    private sealed class FiredTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
