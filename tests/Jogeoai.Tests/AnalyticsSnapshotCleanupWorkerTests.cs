using Jogeoai.Application;
using Jogeoai.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

public sealed class AnalyticsSnapshotCleanupWorkerTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PassStopsAfterMaxBatchesWhenEveryBatchIsFull()
    {
        var store = new FakeCleanupStore(_ => 10);
        var logger = new CapturingLogger();
        var worker = Worker(store, new AnalyticsSnapshotCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 3 }, logger);

        Assert.Equal(30, await worker.RunPassAsync(Now));

        Assert.Equal(3, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal(10, call.BatchSize));
        // 日志只有行数与批数。
        Assert.Equal(["Analytics snapshot cleanup deleted 30 expired snapshots in 3 batches."], logger.Messages);
    }

    [Fact]
    public async Task PassStopsEarlyOnAShortBatchAndLogsNothingWhenNothingWasDeleted()
    {
        var store = new FakeCleanupStore(call => call switch { 0 => 10, 1 => 4, _ => 10 });
        var logger = new CapturingLogger();
        var worker = Worker(store, new AnalyticsSnapshotCleanupOptions { BatchSize = 10, MaxBatchesPerPass = 5 }, logger);

        Assert.Equal(14, await worker.RunPassAsync(Now));
        Assert.Equal(2, store.Calls.Count);
        Assert.Equal(["Analytics snapshot cleanup deleted 14 expired snapshots in 2 batches."], logger.Messages);

        var empty = new FakeCleanupStore(_ => 0);
        var quiet = new CapturingLogger();
        Assert.Equal(0, await Worker(empty, new AnalyticsSnapshotCleanupOptions(), quiet).RunPassAsync(Now));
        Assert.Single(empty.Calls);
        Assert.Empty(quiet.Messages);
    }

    [Fact]
    public async Task EveryBatchOfAPassUsesTheSameCutoffOfNowMinusGrace()
    {
        var store = new FakeCleanupStore(_ => 5);
        var worker = Worker(store, new AnalyticsSnapshotCleanupOptions
        {
            Grace = TimeSpan.FromMinutes(90), BatchSize = 5, MaxBatchesPerPass = 4
        });

        await worker.RunPassAsync(Now);

        Assert.Equal(4, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal(Now.AddMinutes(-90), call.Cutoff));
    }

    [Fact]
    public async Task NonPositiveOptionsFallBackToDocumentedDefaults()
    {
        var defaults = new AnalyticsSnapshotCleanupOptions();
        Assert.True(defaults.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(10), defaults.Interval);
        Assert.Equal(TimeSpan.FromHours(1), defaults.Grace);
        Assert.Equal(500, defaults.BatchSize);
        Assert.Equal(20, defaults.MaxBatchesPerPass);

        var store = new FakeCleanupStore(call => 500);
        var worker = Worker(store, new AnalyticsSnapshotCleanupOptions
        {
            Interval = TimeSpan.Zero, Grace = TimeSpan.FromMinutes(-5), BatchSize = 0, MaxBatchesPerPass = -1
        });

        Assert.Equal(20 * 500, await worker.RunPassAsync(Now));
        Assert.Equal(20, store.Calls.Count);
        Assert.All(store.Calls, call => Assert.Equal((Now.AddHours(-1), 500), (call.Cutoff, call.BatchSize)));
    }

    [Fact]
    public async Task LoopRunsAPassImmediatelySurvivesStoreFailuresAndStopsOnCancellation()
    {
        var store = new FakeCleanupStore(_ => throw new InvalidOperationException("connection lost"));
        var logger = new CapturingLogger();
        var worker = Worker(store, new AnalyticsSnapshotCleanupOptions { Interval = TimeSpan.FromHours(1) }, logger);

        await worker.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (store.Calls.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        await worker.StopAsync(CancellationToken.None);

        // 启动后不等间隔即执行第一轮；异常只记录类型名并退避，不让宿主崩溃。
        Assert.NotEmpty(store.Calls);
        Assert.True(worker.ExecuteTask is null || worker.ExecuteTask.IsCompleted);
        Assert.Contains("Analytics snapshot cleanup loop failed with InvalidOperationException.", logger.Messages);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkerIsRegisteredOnlyInFullModeAndOnlyWhenEnabled()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        var worker = Path.Combine(directory!.FullName, "src", "Jogeoai.Worker");
        var program = File.ReadAllText(Path.Combine(worker, "Program.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);

        // Program.cs 是顶层语句，无法单独构建宿主；按源码断言注册语句受 Enabled 开关保护，且位于完整模式（!monitoringOnly）分支内。
        const string guarded = """
                    if (builder.Configuration.GetValue<bool?>($"{AnalyticsSnapshotCleanupOptions.Section}:Enabled") ?? true)
                        builder.Services.AddHostedService<AnalyticsSnapshotCleanupWorker>();
            """;
        Assert.Equal(1, program.Split("AddHostedService<AnalyticsSnapshotCleanupWorker>").Length - 1);
        var registration = program.IndexOf(guarded, StringComparison.Ordinal);
        Assert.True(registration >= 0, "The cleanup worker registration is guarded by AnalyticsSnapshotCleanup:Enabled.");
        var fullMode = program.IndexOf("    if (!monitoringOnly)\n    {\n", StringComparison.Ordinal);
        var fullModeEnd = program.IndexOf("\n    }\n", fullMode, StringComparison.Ordinal);
        Assert.True(fullMode >= 0 && registration > fullMode && registration < fullModeEnd,
            "The cleanup worker is registered inside the full-mode branch.");

        // 开关的取值：显式 false 时不注册；缺省或 appsettings 默认值时注册。appsettings 写出的默认值与配置类一致。
        static bool Registers(IConfiguration configuration)
            => configuration.GetValue<bool?>($"{AnalyticsSnapshotCleanupOptions.Section}:Enabled") ?? true;
        Assert.False(Registers(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AnalyticsSnapshotCleanup:Enabled"] = "false" }).Build()));
        Assert.True(Registers(new ConfigurationBuilder().Build()));
        var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(worker, "appsettings.json")).Build();
        Assert.True(Registers(settings));
        var bound = settings.GetSection(AnalyticsSnapshotCleanupOptions.Section).Get<AnalyticsSnapshotCleanupOptions>()!;
        var defaults = new AnalyticsSnapshotCleanupOptions();
        Assert.Equal((defaults.Enabled, defaults.Interval, defaults.Grace, defaults.BatchSize, defaults.MaxBatchesPerPass),
            (bound.Enabled, bound.Interval, bound.Grace, bound.BatchSize, bound.MaxBatchesPerPass));
    }

    private static AnalyticsSnapshotCleanupWorker Worker(IAnalyticsSnapshotCleanupStore store,
        AnalyticsSnapshotCleanupOptions options, ILogger<AnalyticsSnapshotCleanupWorker>? logger = null)
        => new(logger ?? NullLogger<AnalyticsSnapshotCleanupWorker>.Instance, store, Options.Create(options));

    private sealed class FakeCleanupStore(Func<int, int> deleted) : IAnalyticsSnapshotCleanupStore
    {
        internal List<(DateTime Cutoff, int BatchSize)> Calls { get; } = [];

        public Task<int> DeleteExpiredBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken = default)
        {
            Calls.Add((cutoff, batchSize));
            return Task.FromResult(deleted(Calls.Count - 1));
        }
    }

    private sealed class CapturingLogger : ILogger<AnalyticsSnapshotCleanupWorker>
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
