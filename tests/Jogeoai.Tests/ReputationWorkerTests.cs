using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 情感 Worker：未提及短路、Provider 未配置、复用、重试与耗尽、配置无效释放，以及全量 / 增量登记的调度（可控时钟）；
/// 全部使用测试替身。另锁定入队资格 SQL 的文本。
/// </summary>
public sealed class ReputationWorkerTests
{
    private static readonly ResearchProviderConfiguration Configuration =
        new("openai-compatible", "m", "https://llm.test/v1", "token", false, 30, 1);

    private static ReputationWorkLease Lease(bool mentioned, int attempt = 1) => new(Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), attempt, attempt, Guid.NewGuid(), "Acme", [], [], "Acme 很好。", mentioned, []);

    private static ReputationSentimentWorker Worker(FakeStore store, FakeClassifier classifier,
        ResearchProviderConfiguration? configuration = null, int maxAttempts = 3, bool configured = true)
        => new(store, classifier, new FakeSettings(configured ? configuration ?? Configuration : null),
            Options.Create(new ReputationSentimentWorkerOptions { MaxAttempts = maxAttempts, BatchSize = 10 }),
            NullLogger<ReputationSentimentWorker>.Instance);

    [Fact]
    public async Task NotMentionedIsShortCircuitedWithoutCallingTheClassifier()
    {
        var store = new FakeStore(Lease(false));
        var classifier = new FakeClassifier();
        var result = await Worker(store, classifier).RunPassAsync();

        Assert.Equal(1, result.NotMentioned);
        Assert.Equal(0, classifier.Calls);
        var completed = Assert.Single(store.Completed);
        Assert.Equal(ReputationSentimentState.NotMentioned, completed.State);
        Assert.Equal(ReputationRules.NotMentionedCode, completed.RationaleCode);
    }

    [Fact]
    public async Task ProviderNotConfiguredClaimsOnlyNotMentionedWork()
    {
        var store = new FakeStore(Lease(false));
        var result = await Worker(store, new FakeClassifier(), configured: false).RunPassAsync();
        Assert.False(result.ProviderConfigured);
        Assert.All(store.ClaimIncludeMentioned, include => Assert.False(include));
        Assert.Equal(1, result.NotMentioned);
    }

    [Fact]
    public async Task MentionedAnswerIsClassifiedAndPersisted()
    {
        var store = new FakeStore(Lease(true));
        var classifier = new FakeClassifier
        {
            Result = new(ReputationSentimentState.Positive, 0.9, "PRAISE", 0, 4, [], ReputationRules.ClassifierVersion, "gpt-6-luna")
        };
        var result = await Worker(store, classifier).RunPassAsync();
        Assert.Equal(1, result.Classified);
        Assert.Equal(1, classifier.Calls);
        Assert.Equal(ReputationSentimentState.Positive, Assert.Single(store.Completed).State);
        Assert.Equal(64, Assert.Single(store.CompletedHashes).Length);
    }

    [Fact]
    public async Task ReusedJudgementSkipsTheClassifier()
    {
        var store = new FakeStore(Lease(true)) { Reuse = true };
        var classifier = new FakeClassifier();
        var result = await Worker(store, classifier).RunPassAsync();
        Assert.Equal(1, result.Reused);
        Assert.Equal(0, classifier.Calls);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task RetryableFailuresExhaustAfterMaxAttempts(int attempt, bool terminal)
    {
        var store = new FakeStore(Lease(true, attempt));
        var classifier = new FakeClassifier
        {
            Error = new ReputationClassifierException(ReputationClassifierException.Retryable, "busy", true)
        };
        var result = await Worker(store, classifier).RunPassAsync();
        var failure = Assert.Single(store.Failures);
        Assert.Equal(terminal, failure.Terminal);
        Assert.Equal(ReputationClassifierException.Retryable, failure.Code);
        Assert.Equal(terminal ? 1 : 0, result.Failed);
        Assert.Equal(terminal ? 0 : 1, result.Retried);
        Assert.Empty(store.Completed);
    }

    [Fact]
    public async Task NonRetryableRejectionIsTerminalImmediately()
    {
        var store = new FakeStore(Lease(true, 1));
        var classifier = new FakeClassifier
        {
            Error = new ReputationClassifierException(ReputationClassifierException.Rejected, "rejected", false)
        };
        await Worker(store, classifier).RunPassAsync();
        Assert.True(Assert.Single(store.Failures).Terminal);
    }

    [Fact]
    public async Task InvalidProviderConfigurationReleasesWorkWithoutConsumingAttempts()
    {
        var store = new FakeStore(Lease(true), Lease(true), Lease(false));
        var classifier = new FakeClassifier
        {
            Error = new ReputationClassifierException(ReputationClassifierException.ProviderConfigInvalid, "invalid", false)
        };
        var result = await Worker(store, classifier).RunPassAsync();
        Assert.Equal(1, classifier.Calls);
        Assert.Equal(ReputationClassifierException.ProviderConfigInvalid, Assert.Single(store.Released));
        Assert.Empty(store.Failures);
        // 第一条释放后，本轮只再领取未提及的工作项。
        Assert.Equal(new[] { true, false, false }, store.ClaimIncludeMentioned.Take(3));
        Assert.Equal(1, result.Released);
    }

    [Fact]
    public async Task RejectedProviderCredentialsBackOffAcrossPasses()
    {
        var store = new FakeStore(Lease(true));
        var classifier = new FakeClassifier
        {
            Error = new ReputationClassifierException(ReputationClassifierException.ProviderConfigInvalid, "invalid", false)
        };
        var worker = Worker(store, classifier);
        await worker.RunPassAsync();
        var claimsBefore = store.ClaimIncludeMentioned.Count;
        var second = await worker.RunPassAsync();
        // 退避期内下一轮不再领取已提及的工作项，也不再调用网关；Provider 仍报告为已配置。
        Assert.Equal(1, classifier.Calls);
        Assert.False(store.ClaimIncludeMentioned[claimsBefore]);
        Assert.True(second.ProviderConfigured);
    }

    [Fact]
    public async Task UnexpectedExceptionIsRecordedAsRetry()
    {
        var store = new FakeStore(Lease(true));
        var classifier = new FakeClassifier { Unexpected = new InvalidOperationException("boom") };
        var result = await Worker(store, classifier).RunPassAsync();
        Assert.Equal("REPUTATION_ERROR", Assert.Single(store.Failures).Code);
        Assert.Equal(1, result.Retried);
    }

    [Fact]
    public async Task MissingSchemaKeepsTheWorkerIdle()
    {
        var store = new FakeStore(Lease(false)) { SchemaReady = false };
        var result = await Worker(store, new FakeClassifier()).RunPassAsync();
        Assert.Equal(0, result.Completed);
        Assert.Empty(store.ClaimIncludeMentioned);
    }

    [Fact]
    public void WorkerIsDisabledByDefault() => Assert.False(new ReputationSentimentWorkerOptions().Enabled);

    [Fact]
    public async Task ExhaustedLeasesAreExpiredEvenWithoutAutoEnqueue()
    {
        // 默认不自动登记：仍须收尾最后一次尝试中断的工作项，否则它们永远停在 processing、显示为待判定。
        var store = new FakeStore();
        await Worker(store, new FakeClassifier(), maxAttempts: 2).RunPassAsync();
        Assert.Equal(new[] { 2 }, store.ExpireMaxAttempts);
        Assert.Empty(store.EnqueueMaxAttempts);

        var enqueuing = new FakeStore();
        await new ReputationSentimentWorker(enqueuing, new FakeClassifier(), new FakeSettings(Configuration),
            Options.Create(new ReputationSentimentWorkerOptions { MaxAttempts = 2, AutoEnqueueSinceUtc = DateTimeOffset.UnixEpoch }),
            NullLogger<ReputationSentimentWorker>.Instance).RunPassAsync();
        Assert.Equal(new[] { 2 }, enqueuing.EnqueueMaxAttempts);
        Assert.Empty(enqueuing.ExpireMaxAttempts);
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static ReputationSentimentWorker EnqueueWorker(FakeStore store, ManualClock clock, bool incremental = true,
        int batch = 200, bool autoEnqueue = true)
        => new(store, new FakeClassifier(), new FakeSettings(Configuration),
            Options.Create(new ReputationSentimentWorkerOptions
            {
                AutoEnqueueSinceUtc = autoEnqueue ? DateTimeOffset.UnixEpoch : null, IncrementalEnqueue = incremental,
                EnqueueBatchSize = batch
            }), NullLogger<ReputationSentimentWorker>.Instance) { Clock = clock };

    // 在给定的秒数（相对 Start）各跑一轮；eventIds 为每轮开始时的最大事件序号。
    private static async Task RunPassesAsync(ReputationSentimentWorker worker, FakeStore store, ManualClock clock,
        int[] seconds, long[]? eventIds = null)
    {
        for (var i = 0; i < seconds.Length; i++)
        {
            clock.Now = Start.AddSeconds(seconds[i]);
            if (eventIds is not null) store.MaxEventId = eventIds[i];
            await worker.RunPassAsync();
        }
    }

    [Fact]
    public async Task FirstPassSweepsEverythingAndTheNextPassOnlyReadsNewEvents()
    {
        var store = new FakeStore();
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock), store, clock, [0, 5], [100, 105]);
        // 还没有 2 分钟前的样本：增量从首次全量开始时的样本（100）开始。null 表示全量。
        Assert.Equal(new long?[] { null, 100 }, store.EnqueueStarts);
        Assert.All(store.EnqueueSince, since => Assert.Equal(DateTimeOffset.UnixEpoch, since));
        Assert.Equal(new[] { 3, 3 }, store.EnqueueMaxAttempts);
    }

    [Fact]
    public async Task FullSweepRunsAgainOnceTheIntervalHasElapsed()
    {
        // 第二次全量被条数上限截断（50 = 上限），下一轮继续全量；扫完后回到增量。
        var store = new FakeStore();
        foreach (var inserted in new[] { 0, 50, 0 }) store.FullInserted.Enqueue(inserted);
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock, batch: 50), store, clock, [0, 5, 539, 540, 545, 550]);
        Assert.Equal(new[] { true, false, false, true, true, false }, store.EnqueueStarts.Select(start => start is null));
    }

    [Fact]
    public async Task TruncatedFullSweepRepeatsUntilItFallsBelowTheLimit()
    {
        var store = new FakeStore();
        foreach (var inserted in new[] { 50, 50, 3 }) store.FullInserted.Enqueue(inserted);
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock, batch: 50), store, clock, [0, 5, 10, 15], [10, 20, 30, 40]);
        // 只有第三轮的全量算成功；增量从它开始时的样本（30）开始。
        Assert.Equal(new long?[] { null, null, null, 30 }, store.EnqueueStarts);
    }

    [Fact]
    public async Task DisabledIncrementalEnqueueSweepsEveryPassLikeBefore()
    {
        var store = new FakeStore();
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock, incremental: false), store, clock, [0, 5, 10, 600]);
        Assert.Equal(new long?[] { null, null, null, null }, store.EnqueueStarts);
        Assert.Equal(0, store.MaxEventIdReads);
    }

    [Fact]
    public async Task IncrementalStartIsTheNewestSampleAtLeastTheOverlapOld()
    {
        var store = new FakeStore();
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock), store, clock, [0, 30, 60, 90, 120, 150, 185],
            [10, 20, 30, 40, 50, 60, 70]);
        // 120 秒前（含）最近的样本：t=120 → t=0（10），t=150 → t=30（20），t=185 → t=60（30）。
        Assert.Equal(new long?[] { null, 10, 10, 10, 10, 20, 30 }, store.EnqueueStarts);
        Assert.Equal(7, store.MaxEventIdReads);
    }

    [Fact]
    public async Task ClockMovingBackwardsRestartsWithAFullSweep()
    {
        var store = new FakeStore();
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock), store, clock, [0, 5, -60, -55], [10, 20, 30, 40]);
        Assert.Equal(new long?[] { null, 10, null, 30 }, store.EnqueueStarts);
    }

    [Fact]
    public async Task WithoutAutoEnqueueTheWorkerOnlyExpiresExhaustedWork()
    {
        var store = new FakeStore();
        var clock = new ManualClock(Start);
        await RunPassesAsync(EnqueueWorker(store, clock, autoEnqueue: false), store, clock, [0, 5, 600]);
        Assert.Empty(store.EnqueueStarts);
        Assert.Equal(0, store.MaxEventIdReads);
        Assert.Equal(new[] { 3, 3, 3 }, store.ExpireMaxAttempts);
    }

    [Fact]
    public void EligibilitySqlTextIsUnchangedAndSharedByTheIncrementalEnqueue()
    {
        // 拆分前的 EligibleAnalysisSql 原文（2026-12-08）；全量登记、补录任务、历史补算共用，文本必须逐字节不变。
        const string before = """
            FROM check_analysis a
            JOIN analysis_releases r ON r.id = a.release_id AND r.site_id = a.site_id
            JOIN site_analysis_state s ON s.site_id = a.site_id
            JOIN visibility_checks c ON c.id = a.check_id AND c.tenant_id = a.tenant_id AND c.site_id = a.site_id
            WHERE a.status = 'completed' AND a.configuration_missing = FALSE
              AND (r.id = s.published_release_id OR r.status = 'building')
              AND c.status = 'succeeded' AND COALESCE(c.answer_present, c.answer IS NOT NULL AND TRIM(c.answer) <> '')
              AND NOT EXISTS (SELECT 1 FROM reputation_check_work w WHERE w.release_id = a.release_id AND w.check_id = a.check_id)
            """;
        Assert.Equal(before, ReputationStore.EligibleAnalysisSql);
        Assert.Equal("FROM check_analysis a\n" + ReputationStore.EligibleAnalysisJoinsSql + "\n"
            + ReputationStore.EligibleAnalysisConditionsSql, ReputationStore.EligibleAnalysisSql);
        // 全量登记语句同样逐字节不变（本机验收按它在语句摘要表里的次数比较）。
        Assert.Equal("INSERT IGNORE INTO reputation_check_work (release_id, check_id, tenant_id, site_id, status, created_at, updated_at)\n"
            + "SELECT a.release_id, a.check_id, a.tenant_id, a.site_id, 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)\n"
            + before + "\n  AND a.completed_at >= @since\nORDER BY a.completed_at, a.check_id\nLIMIT @limit;",
            ReputationStore.EnqueueRecentSql);
        // 增量登记先按主键范围读 analysis_events，连接顺序由 STRAIGHT_JOIN 固定。
        Assert.Contains("SELECT STRAIGHT_JOIN a.release_id, a.check_id, a.tenant_id, a.site_id, 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)\n"
            + "FROM analysis_events e\nJOIN check_analysis a ON a.release_id = e.release_id AND a.check_id = e.check_id\n"
            + ReputationStore.EligibleAnalysisJoinsSql + "\n" + ReputationStore.EligibleAnalysisConditionsSql
            + "\n  AND e.id > @afterEvent AND a.completed_at >= @since\nORDER BY e.id\nLIMIT @limit;",
            ReputationStore.EnqueueAfterEventSql);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSettings(ResearchProviderConfiguration? configuration) : IReputationClassifierSettings
    {
        public Task<ResearchProviderConfiguration?> GetAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(configuration);
    }

    private sealed class FakeClassifier : IReputationSentimentClassifier
    {
        public int Calls { get; private set; }
        public ReputationClassification Result { get; init; } = new(ReputationSentimentState.Neutral, 0.8, "FACTUAL_DESCRIPTION",
            null, null, [], ReputationRules.ClassifierVersion, "gpt-6-luna");
        public ReputationClassifierException? Error { get; init; }
        public Exception? Unexpected { get; init; }
        public string ModelName => "gpt-6-luna";

        public Task<ReputationClassification> ClassifyAsync(ReputationClassificationInput input,
            ResearchProviderConfiguration configuration, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Error is not null) throw Error;
            if (Unexpected is not null) throw Unexpected;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeStore(params ReputationWorkLease[] leases) : IReputationStore
    {
        private readonly Queue<ReputationWorkLease> queue = new(leases);
        public bool SchemaReady { get; init; } = true;
        public bool Reuse { get; init; }
        public List<bool> ClaimIncludeMentioned { get; } = [];
        public List<ReputationClassification> Completed { get; } = [];
        public List<string> CompletedHashes { get; } = [];
        public List<string> Released { get; } = [];
        public List<(string Code, bool Terminal)> Failures { get; } = [];

        public Task<bool> SchemaReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(SchemaReady);
        public List<int> EnqueueMaxAttempts { get; } = [];
        public List<int> ExpireMaxAttempts { get; } = [];
        // 每次登记的起点：null 为全量，否则为增量的起点事件序号。
        public List<long?> EnqueueStarts { get; } = [];
        public List<DateTimeOffset> EnqueueSince { get; } = [];
        // 依次作为全量登记的返回条数；耗尽后返回 0。
        public Queue<int> FullInserted { get; } = new();
        public long MaxEventId { get; set; }
        public int MaxEventIdReads { get; private set; }

        public Task<int> EnqueueRecentAsync(DateTimeOffset completedSince, int limit, int maxAttempts,
            CancellationToken cancellationToken = default)
        {
            EnqueueMaxAttempts.Add(maxAttempts);
            EnqueueStarts.Add(null);
            EnqueueSince.Add(completedSince);
            return Task.FromResult(FullInserted.Count > 0 ? FullInserted.Dequeue() : 0);
        }

        public Task<int> EnqueueAfterEventAsync(long afterEventId, DateTimeOffset completedSince, int limit, int maxAttempts,
            CancellationToken cancellationToken = default)
        {
            EnqueueMaxAttempts.Add(maxAttempts);
            EnqueueStarts.Add(afterEventId);
            EnqueueSince.Add(completedSince);
            return Task.FromResult(0);
        }

        public Task<long> GetMaxAnalysisEventIdAsync(CancellationToken cancellationToken = default)
        {
            MaxEventIdReads++;
            return Task.FromResult(MaxEventId);
        }

        public Task<int> ExpireExhaustedAsync(int maxAttempts, CancellationToken cancellationToken = default)
        {
            ExpireMaxAttempts.Add(maxAttempts);
            return Task.FromResult(0);
        }

        public Task<ReputationWorkLease?> ClaimAsync(string workerId, bool includeMentioned, TimeSpan lease, int maxAttempts,
            CancellationToken cancellationToken = default)
        {
            ClaimIncludeMentioned.Add(includeMentioned);
            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                if (includeMentioned || !next.BrandMentioned) return Task.FromResult<ReputationWorkLease?>(next);
            }
            return Task.FromResult<ReputationWorkLease?>(null);
        }

        public Task<bool> TryReuseAsync(ReputationWorkLease lease, string workerId, string inputHash,
            CancellationToken cancellationToken = default) => Task.FromResult(Reuse);

        public Task<bool> CompleteAsync(ReputationWorkLease lease, string workerId, ReputationClassification classification,
            string inputHash, CancellationToken cancellationToken = default)
        {
            Completed.Add(classification);
            CompletedHashes.Add(inputHash);
            return Task.FromResult(true);
        }

        public Task ReleaseAsync(ReputationWorkLease lease, string workerId, string errorCode,
            CancellationToken cancellationToken = default)
        {
            Released.Add(errorCode);
            return Task.CompletedTask;
        }

        public Task FailAsync(ReputationWorkLease lease, string workerId, string errorCode, bool terminal,
            CancellationToken cancellationToken = default)
        {
            Failures.Add((errorCode, terminal));
            return Task.CompletedTask;
        }

        public Task<ReputationJobView> CreateJobAsync(Guid tenantId, Guid siteId, string idempotencyKey,
            ReputationJobRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ReputationJobView?> GetJobAsync(Guid tenantId, Guid siteId, Guid jobId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
