using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Providers.Abstractions;
using Jogeoai.Providers.Cloro;
using Jogeoai.Providers.Domestic;
using Jogeoai.Worker;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// API 采集 Worker 的过期租约恢复降频（第二批 W3）：启动后第一轮立即恢复，之后每个 Worker 至多每 30 秒一次；
/// 领取每轮照常进行，空闲间隔仍为 2 秒。用虚拟时钟驱动，不真正等待。
/// </summary>
public sealed class ApiTaskWorkerRecoveryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    // 31 次空领取覆盖 0–60 秒（每轮 2 秒），第 32 次领取时挂起。
    private const int LeaseCalls = 31;

    [Fact]
    public async Task CloroWorkerRecoversOnTheFirstLoopAndThenAtMostEveryThirtySeconds()
    {
        var clock = new VirtualTimeProvider(Start);
        var store = new RecordingTaskStore(clock, "cloro");
        var pool = CloroAdapterTestFixture.DefaultPool();
        var refresher = new CloroKeyCreditsRefresher(pool, new FakeCreditsClient(), NullLogger<CloroKeyCreditsRefresher>.Instance);
        var client = KnowledgeExtractWorkerTests.Stub.Create<ICloroTaskClient>((method, _) => throw new NotSupportedException(method.Name));
        using var worker = new CloroTaskWorker(NullLogger<CloroTaskWorker>.Instance, store.Proxy, client,
            Options.Create(new CloroAdapterOptions()), pool, refresher, Options.Create(new CloroKeyPoolOptions())) { Clock = clock };

        await IdlePollingWorkerTests.RunUntilAsync(worker, store.Parked.Task);

        AssertRecoveryCadence(store, clock);
    }

    [Fact]
    public async Task SynchronousApiWorkerRecoversOnTheFirstLoopAndThenAtMostEveryThirtySeconds()
    {
        var clock = new VirtualTimeProvider(Start);
        var store = new RecordingTaskStore(clock, AnswerProviderDefinition.DeepSeekApi.Provider);
        var client = KnowledgeExtractWorkerTests.Stub.Create<IDeepSeekAnswerClient>((method, _) => throw new NotSupportedException(method.Name));
        using var worker = new DeepSeekApiTaskWorker(NullLogger<DeepSeekApiTaskWorker>.Instance, store.Proxy, client,
            Options.Create(new DeepSeekWorkerOptions())) { Clock = clock };

        await IdlePollingWorkerTests.RunUntilAsync(worker, store.Parked.Task);

        AssertRecoveryCadence(store, clock);
    }

    [Fact]
    public async Task EachWorkerInstanceRecoversOnItsOwnFirstLoop()
    {
        // 恢复时刻按 Worker 实例记录：第二个实例启动后第一轮同样立即恢复，不受第一个实例影响。
        var clock = new VirtualTimeProvider(Start);
        var first = new RecordingTaskStore(clock, AnswerProviderDefinition.DeepSeekApi.Provider, leaseCalls: 3);
        var client = KnowledgeExtractWorkerTests.Stub.Create<IDeepSeekAnswerClient>((method, _) => throw new NotSupportedException(method.Name));
        using (var worker = new DeepSeekApiTaskWorker(NullLogger<DeepSeekApiTaskWorker>.Instance, first.Proxy, client,
                   Options.Create(new DeepSeekWorkerOptions())) { Clock = clock })
            await IdlePollingWorkerTests.RunUntilAsync(worker, first.Parked.Task);
        var second = new RecordingTaskStore(clock, AnswerProviderDefinition.DeepSeekApi.Provider, leaseCalls: 1);
        using (var worker = new DeepSeekApiTaskWorker(NullLogger<DeepSeekApiTaskWorker>.Instance, second.Proxy, client,
                   Options.Create(new DeepSeekWorkerOptions())) { Clock = clock })
            await IdlePollingWorkerTests.RunUntilAsync(worker, second.Parked.Task);

        Assert.Equal([TimeSpan.Zero], first.Recoveries.Select(at => at - Start).ToArray());
        Assert.Equal([TimeSpan.FromSeconds(6)], second.Recoveries.Select(at => at - Start).ToArray());
    }

    private static void AssertRecoveryCadence(RecordingTaskStore store, VirtualTimeProvider clock)
    {
        // 第一轮（0 秒）立即恢复；2–28 秒的 14 轮不恢复；30 秒、60 秒各恢复一次。
        Assert.Equal(IdlePollingWorkerTests.Seconds(0, 30, 60), store.Recoveries.Select(at => at - Start).ToArray());
        // 领取不受影响：每轮都领取，空闲间隔仍为固定的 2 秒。
        Assert.Equal(Enumerable.Range(0, LeaseCalls).Select(i => TimeSpan.FromSeconds(2 * i)).ToArray(),
            store.Leases.Select(at => at - Start).ToArray());
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(2), LeaseCalls).ToArray(), clock.Delays);
    }

    /// <summary>记录恢复与领取的虚拟时刻；队列始终为空，第 leaseCalls + 1 次领取挂起到 Worker 停止。</summary>
    private sealed class RecordingTaskStore
    {
        private readonly List<DateTimeOffset> recoveries = [];
        private readonly List<DateTimeOffset> leases = [];

        public RecordingTaskStore(VirtualTimeProvider clock, string provider, int leaseCalls = LeaseCalls)
        {
            Proxy = KnowledgeExtractWorkerTests.Stub.Create<ICloroVisibilityStore>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(ICloroVisibilityStore.RecoverExpiredTasksAsync):
                        Assert.Equal(provider, args![0]);
                        recoveries.Add(clock.GetUtcNow());
                        return Task.FromResult(0);
                    case nameof(ICloroVisibilityStore.LeaseTasksAsync):
                        Assert.Equal(provider, args![3]);
                        if (leases.Count >= leaseCalls)
                        {
                            Parked.TrySetResult();
                            return IdlePollingWorkerTests.ParkAsync<IReadOnlyList<CloroTaskLease>>((CancellationToken)args[4]!);
                        }
                        leases.Add(clock.GetUtcNow());
                        return Task.FromResult<IReadOnlyList<CloroTaskLease>>([]);
                    default:
                        throw new NotSupportedException(method.Name);
                }
            });
        }

        public ICloroVisibilityStore Proxy { get; }
        public TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<DateTimeOffset> Recoveries => recoveries;
        public IReadOnlyList<DateTimeOffset> Leases => leases;
    }
}
