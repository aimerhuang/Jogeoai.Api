using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Tests;

/// <summary>Worker 停止时把正在写的任务立即放回队列，不等租约过期。</summary>
public sealed class ArticleGenerationWorkerStopTests
{
    [Fact]
    public async Task StoppingTheWorkerHandsTheTaskBackForARetry()
    {
        var writing = new TaskCompletionSource();
        var failures = new List<(string Code, bool Retryable, bool Cancelled)>();
        var claimed = false;
        var store = StudioFakes.Of<IContentStore>((method, args) =>
        {
            switch (method)
            {
                case nameof(IContentStore.ClaimGenerationTaskAsync):
                    if (claimed) return Task.FromResult<ArticleGenerationWorkItem?>(null);
                    claimed = true;
                    return Task.FromResult<ArticleGenerationWorkItem?>(StudioFakes.WorkItem(pipeline: ArticleStudioLimits.LegacyPipeline));
                case nameof(IContentStore.FailGenerationTaskAsync):
                    failures.Add(((string)args![1]!, (bool)args[3]!, ((CancellationToken)args[4]!).IsCancellationRequested));
                    return Task.CompletedTask;
                default: throw new InvalidOperationException(method);
            }
        });
        var provider = StudioFakes.Of<IArticleGenerationProvider>((_, args) => Write((CancellationToken)args![^1]!));
        var models = StudioFakes.Of<IArticleModelStore>((_, _) => Task.FromResult<IReadOnlyList<ArticleModelConfiguration>>(
            [new(Guid.NewGuid(), "合成模型", "https://llm.test/v1/chat/completions", "synthetic", "key", 600, false)]));
        using var worker = new ArticleGenerationWorker(store, StudioFakes.Unused<IResearchStore>(), null, provider, models, NullLogger<ArticleGenerationWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal([("ARTICLE_GENERATION_INTERRUPTED", true, false)], failures);

        async Task<ArticleGenerationResult> Write(CancellationToken token)
        {
            writing.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }
}
