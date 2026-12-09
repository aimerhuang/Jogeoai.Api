using Jogeoai.Application;
using Jogeoai.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>心跳行保留期清理（第二批 W6）的 Worker 单元测试：用假存储，不连数据库。</summary>
public sealed class CollectorHeartbeatCleanupWorkerTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PassStopsAfterMaxBatchesWhenEveryBatchIsFull()
    {
        var store = new FakeCleanupStore(_ => 10);
        var logger = new CapturingLogger();
        var worker = Worker(store, new CollectorHeartbeatCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 3 }, logger);

        Assert.Equal(30, await worker.RunPassAsync(Now));

        Assert.Equal(3, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal(10, call.BatchSize));
        // 日志只有行数与批数。
        Assert.Equal(["Collector heartbeat cleanup deleted 30 expired heartbeat rows in 3 batches."], logger.Messages);
    }

    [Fact]
    public async Task PassStopsEarlyOnAShortBatchAndLogsNothingWhenNothingWasDeleted()
    {
        var store = new FakeCleanupStore(call => call switch { 0 => 10, 1 => 4, _ => 10 });
        var logger = new CapturingLogger();
        var worker = Worker(store, new CollectorHeartbeatCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 5 }, logger);

        Assert.Equal(14, await worker.RunPassAsync(Now));
        Assert.Equal(2, store.Calls.Count);
        Assert.Equal(["Collector heartbeat cleanup deleted 14 expired heartbeat rows in 2 batches."], logger.Messages);

        var empty = new FakeCleanupStore(_ => 0);
        var quiet = new CapturingLogger();
        Assert.Equal(0, await Worker(empty, new CollectorHeartbeatCleanupOptions(), quiet).RunPassAsync(Now));
        Assert.Single(empty.Calls);
        Assert.Empty(quiet.Messages);
    }

    [Fact]
    public async Task EveryBatchOfAPassUsesTheSameCutoffOfNowMinusRetention()
    {
        var store = new FakeCleanupStore(_ => 5);
        var worker = Worker(store, new CollectorHeartbeatCleanupOptions
        {
            Retention = TimeSpan.FromDays(7), BatchSize = 5, MaxBatchesPerPass = 4
        });

        await worker.RunPassAsync(Now);

        Assert.Equal(4, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal(Now.AddDays(-7), call.Cutoff));
    }

    [Fact]
    public async Task NonPositiveOptionsFallBackToDocumentedDefaults()
    {
        var defaults = new CollectorHeartbeatCleanupOptions();
        Assert.True(defaults.Enabled);
        Assert.Equal(TimeSpan.FromHours(1), defaults.Interval);
        Assert.Equal(TimeSpan.FromDays(30), defaults.Retention);
        Assert.Equal(1000, defaults.BatchSize);
        Assert.Equal(20, defaults.MaxBatchesPerPass);

        var store = new FakeCleanupStore(_ => 1000);
        var worker = Worker(store, new CollectorHeartbeatCleanupOptions
        {
            Interval = TimeSpan.Zero, Retention = TimeSpan.FromDays(-1), BatchSize = 0, MaxBatchesPerPass = -1
        });

        Assert.Equal(20 * 1000, await worker.RunPassAsync(Now));
        Assert.Equal(20, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal((Now.AddDays(-30), 1000), (call.Cutoff, call.BatchSize)));
    }

    [Fact]
    public async Task LoopRunsAPassImmediatelySurvivesStoreFailuresAndStopsOnCancellation()
    {
        var store = new FakeCleanupStore(_ => throw new InvalidOperationException("connection lost"));
        var logger = new CapturingLogger();
        var worker = Worker(store, new CollectorHeartbeatCleanupOptions { Interval = TimeSpan.FromHours(1) }, logger);

        await worker.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (store.Calls.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        await worker.StopAsync(CancellationToken.None);

        // 启动后不等间隔即执行第一轮；异常只记录类型名并退避，不让宿主崩溃。
        Assert.NotEmpty(store.Calls);
        Assert.True(worker.ExecuteTask is null || worker.ExecuteTask.IsCompleted);
        Assert.Contains("Collector heartbeat cleanup loop failed with InvalidOperationException.", logger.Messages);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkerIsRegisteredOnlyInFullModeAndOnlyWhenEnabled()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        var worker = Path.Combine(directory!.FullName, "src", "Jogeoai.Worker");
        var program = File.ReadAllText(Path.Combine(worker, "Program.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);

        // Program.cs 是顶层语句，无法单独构建宿主；按源码断言注册语句受 Enabled 开关保护、位于完整模式（!monitoringOnly）分支内、只出现一次，
        // 并紧跟在过期快照清理的注册之后。
        const string guarded = """
                    if (builder.Configuration.GetValue<bool?>($"{CollectorHeartbeatCleanupOptions.Section}:Enabled") ?? true)
                        builder.Services.AddHostedService<CollectorHeartbeatCleanupWorker>();
            """;
        Assert.Equal(1, program.Split("AddHostedService<CollectorHeartbeatCleanupWorker>").Length - 1);
        Assert.Equal(1, program.Split("AddSingleton<ICollectorHeartbeatCleanupStore, CollectorHeartbeatCleanupStore>").Length - 1);
        var registration = program.IndexOf(guarded, StringComparison.Ordinal);
        Assert.True(registration >= 0, "The heartbeat cleanup worker registration is guarded by CollectorHeartbeatCleanup:Enabled.");
        var fullMode = program.IndexOf("    if (!monitoringOnly)\n    {\n", StringComparison.Ordinal);
        var fullModeEnd = program.IndexOf("\n    }\n", fullMode, StringComparison.Ordinal);
        Assert.True(fullMode >= 0 && registration > fullMode && registration < fullModeEnd,
            "The heartbeat cleanup worker is registered inside the full-mode branch.");
        var snapshotCleanup = program.IndexOf("AddHostedService<AnalyticsSnapshotCleanupWorker>", StringComparison.Ordinal);
        Assert.True(snapshotCleanup > fullMode && snapshotCleanup < registration,
            "The heartbeat cleanup is registered after the snapshot cleanup, in the same block.");
        Assert.DoesNotContain(program[snapshotCleanup..registration], character => character is '{' or '}');

        // 开关的取值：显式 false 时不注册；缺省或 appsettings 默认值时注册。appsettings 写出的默认值与配置类一致。
        static bool Registers(IConfiguration configuration)
            => configuration.GetValue<bool?>($"{CollectorHeartbeatCleanupOptions.Section}:Enabled") ?? true;
        Assert.False(Registers(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CollectorHeartbeatCleanup:Enabled"] = "false" }).Build()));
        Assert.True(Registers(new ConfigurationBuilder().Build()));
        var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(worker, "appsettings.json")).Build();
        Assert.True(Registers(settings));
        var bound = settings.GetSection(CollectorHeartbeatCleanupOptions.Section).Get<CollectorHeartbeatCleanupOptions>()!;
        var defaults = new CollectorHeartbeatCleanupOptions();
        Assert.Equal((defaults.Enabled, defaults.Interval, defaults.Retention, defaults.BatchSize, defaults.MaxBatchesPerPass),
            (bound.Enabled, bound.Interval, bound.Retention, bound.BatchSize, bound.MaxBatchesPerPass));
    }

    private static CollectorHeartbeatCleanupWorker Worker(ICollectorHeartbeatCleanupStore store,
        CollectorHeartbeatCleanupOptions options, ILogger<CollectorHeartbeatCleanupWorker>? logger = null)
        => new(logger ?? NullLogger<CollectorHeartbeatCleanupWorker>.Instance, store, Options.Create(options));

    private sealed class FakeCleanupStore(Func<int, int> deleted) : ICollectorHeartbeatCleanupStore
    {
        internal List<(DateTime Cutoff, int BatchSize)> Calls { get; } = [];

        public Task<int> DeleteExpiredBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        {
            Calls.Add((cutoffUtc, batchSize));
            return Task.FromResult(deleted(Calls.Count - 1));
        }
    }

    private sealed class CapturingLogger : ILogger<CollectorHeartbeatCleanupWorker>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }
}
