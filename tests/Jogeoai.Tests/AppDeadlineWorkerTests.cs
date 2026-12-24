using System.Reflection;
using Jogeoai.Application;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Tests;

/// <summary>截止后台任务的一遍（12-23-domestic-channel-unify，design §4.3）：先切换扫描、后截止；一步失败不影响另一步。</summary>
public sealed class AppDeadlineWorkerTests
{
    /// <summary>Records the calls and fails those named in <see cref="Failing"/>.</summary>
    public class RecordingStore : DispatchProxy
    {
        internal List<string> Calls { get; } = [];

        internal HashSet<string> Failing { get; } = [];

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return Failing.Contains(targetMethod.Name) ? Task.FromException<int>(new InvalidOperationException("测试")) : Task.FromResult(1);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(nameof(IAppCollectionStore.TransferDueTasksAsync))]
    [InlineData(nameof(IAppCollectionStore.ExpireOverdueTasksAsync))]
    public async Task APassTransfersBeforeItExpiresAndEachStepFailsAlone(string failing)
    {
        var store = DispatchProxy.Create<IAppCollectionStore, RecordingStore>();
        var recorder = (RecordingStore)(object)store;
        recorder.Failing.Add(failing);
        await AppDeadlineWorker.PassAsync(NullLogger.Instance, store, default);
        Assert.Equal([nameof(IAppCollectionStore.TransferDueTasksAsync), nameof(IAppCollectionStore.ExpireOverdueTasksAsync)], recorder.Calls);
    }
}
