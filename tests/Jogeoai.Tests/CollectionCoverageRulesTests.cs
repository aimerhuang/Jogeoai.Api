using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 采集完成度复核的纯函数（不连库）：组合状态的优先级（成功 &gt; 进行中 &gt; 失败 &gt; 未生成 / 未到采集时间）、2次/天 一天按 1 次计、
/// 未到采集时间不算缺失、原因码的取值，以及补采幂等键的摘要与运行键。
/// </summary>
public sealed class CollectionCoverageRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 1, 1, 0, TimeSpan.Zero);
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");
    private static PromptTargetPair Pair(int prompt, string key) => new(Id(prompt), key);

    private static CollectionCoverageCheck Check(PromptTargetPair pair, string status, string? error = null, int minutes = 0)
        => new(pair, status, error, T0.AddMinutes(minutes));

    [Fact]
    public void EachPairTakesOneStatusBySuccessThenInProgressThenFailure()
    {
        PromptTargetPair[] expected = [Pair(1, "a"), Pair(1, "b"), Pair(2, "a"), Pair(2, "b"), Pair(3, "a")];
        CollectionCoverageCheck[] checks =
        [
            // 1×a: a failed and a succeeded check (e.g. instant failed, then the main slot succeeded) → succeeded.
            Check(Pair(1, "a"), "failed", "CLORO_FAILED"), Check(Pair(1, "a"), "succeeded", minutes: 5),
            // 1×b: failed and still running → in progress.
            Check(Pair(1, "b"), "failed", "X"), Check(Pair(1, "b"), "running", minutes: 1),
            // 2×a: pending only → in progress.
            Check(Pair(2, "a"), "pending"),
            // 2×b: two failures → failed, with the error code of the latest one.
            Check(Pair(2, "b"), "failed", "LATEST", minutes: 9), Check(Pair(2, "b"), "failed", "EARLIER", minutes: 2),
            // A check of a pair that is not expected (e.g. a target disabled since) is ignored.
            Check(Pair(9, "z"), "succeeded"),
        ];
        var result = CollectionCoverageRules.Classify(expected, checks, started: true, _ => "NOT_IN_SLOT");

        Assert.Equal(new CollectionCoverageCounts(5, 1, 2, 1, 1, 0), result.Counts);
        Assert.Equal(new CollectionCoverageStatus[]
        {
            CollectionCoverageStatus.Succeeded, CollectionCoverageStatus.InProgress, CollectionCoverageStatus.InProgress,
            CollectionCoverageStatus.Failed, CollectionCoverageStatus.NotGenerated,
        }, result.Pairs.Select(p => p.Status));
        Assert.Equal(new[] { (Pair(2, "b"), "LATEST"), (Pair(3, "a"), "NOT_IN_SLOT") },
            result.Missing.Select(m => (m.Pair, m.ReasonCode!)));
    }

    [Fact]
    public void AppNotCollectedChecksAreFailuresWithTheirReasonCode()
    {
        var result = CollectionCoverageRules.Classify([Pair(1, "doubao")],
            [Check(Pair(1, "doubao"), "cancelled", AppNotCollectedCodes.Capacity)], started: true);
        var missing = Assert.Single(result.Missing);
        Assert.Equal((CollectionCoverageStatus.Failed, AppNotCollectedCodes.Capacity), (missing.Status, missing.ReasonCode));
        // A failed check without an error code keeps a null reason.
        Assert.Null(Assert.Single(CollectionCoverageRules.Classify([Pair(1, "a")], [Check(Pair(1, "a"), "failed")], true).Missing).ReasonCode);
    }

    [Fact]
    public void TwiceDailyCountsOnceADayWhicheverRoundSucceeded()
    {
        // The night run failed, the 09:01 run succeeded (or the other way round): one pair, collected.
        var nightFailed = CollectionCoverageRules.Classify([Pair(1, "a")],
            [Check(Pair(1, "a"), "failed", "E"), Check(Pair(1, "a"), "succeeded", minutes: 540)], true);
        var mainFailed = CollectionCoverageRules.Classify([Pair(1, "a")],
            [Check(Pair(1, "a"), "succeeded"), Check(Pair(1, "a"), "failed", "E", 540)], true);
        Assert.Equal(new CollectionCoverageCounts(1, 1, 0, 0, 0, 0), nightFailed.Counts);
        Assert.Equal(nightFailed.Counts, mainFailed.Counts);
        // Duplicate expected pairs are counted once.
        Assert.Equal(1, CollectionCoverageRules.Classify([Pair(1, "a"), Pair(1, "a")], [], true).Counts.Expected);
    }

    [Fact]
    public void BeforeTheCollectionStartsPairsWithoutChecksAreNotYetScheduledAndNeverMissing()
    {
        var result = CollectionCoverageRules.Classify([Pair(1, "a"), Pair(2, "a")], [Check(Pair(2, "a"), "failed", "E")], started: false,
            _ => throw new InvalidOperationException("no reason is asked for a pair that is not yet scheduled"));
        Assert.Equal(new CollectionCoverageCounts(2, 0, 0, 1, 0, 1), result.Counts);
        // A failed instant check before 09:01 is still a failure; the pair without a check is not missing.
        Assert.Equal(Pair(2, "a"), Assert.Single(result.Missing).Pair);
        Assert.Equal((CollectionCoverageStatus.NotYetScheduled, (string?)null), (result.Pairs[0].Status, result.Pairs[0].ReasonCode));
    }

    [Fact]
    public void AnUnknownCheckStatusIsTreatedAsInProgress()
        => Assert.Equal(CollectionCoverageStatus.InProgress,
            CollectionCoverageRules.Classify([Pair(1, "a")], [Check(Pair(1, "a"), "something_new")], true).Pairs[0].Status);

    // 12-23-domestic-channel-unify design 9.4 / 9.5: only NOT_COLLECTED_*, PLATFORM_UNAVAILABLE or nothing leaves the service. (Was: the slot's own code,
    // NOT_IN_SLOT and NOT_IN_CYCLE.)
    [Theory]
    [InlineData(true, "CREDIT_INSUFFICIENT", 1000, "NOT_COLLECTED_CREDIT")]
    [InlineData(true, "CREDIT_PARTIAL", 1000, "NOT_COLLECTED_CREDIT")]
    [InlineData(true, "CLORO_KEY_POOL_EXHAUSTED", 0, "PLATFORM_UNAVAILABLE")]
    [InlineData(true, "APP_PLATFORM_UNAVAILABLE", 0, "PLATFORM_UNAVAILABLE")]
    [InlineData(true, "APP_CHANNEL_NOT_OPEN", 0, "PLATFORM_UNAVAILABLE")]
    [InlineData(true, "MONITORING_ALREADY_COLLECTED", 0, null)]
    [InlineData(true, null, 0, null)]
    [InlineData(false, null, 9.999, "NOT_COLLECTED_CREDIT")]
    [InlineData(false, null, 10, null)]
    public void ThePairWithoutATaskIsExplainedByItsSlotOrByTheBalance(bool hasSlot, string? code, double credits, string? reason)
        => Assert.Equal(reason, CollectionCoverageRules.NotGeneratedReason(hasSlot, code, (decimal)credits));

    [Fact]
    public void AScheduledPairIsNotMissingUnlessItIsCollectedOrBeingCollected()
    {
        var pairs = Enumerable.Range(1, 5).Select(n => Pair(n, "doubao")).ToArray();
        var result = CollectionCoverageRules.Classify(pairs,
            [Check(pairs[0], "succeeded"), Check(pairs[1], "running"), Check(pairs[2], "cancelled", "E")], true, _ => "R",
            pair => pair != pairs[4]);
        // The written-off pair waits for its backfill slot, the pair without a task for its round; nothing plans the last one.
        Assert.Equal([CollectionCoverageStatus.Succeeded, CollectionCoverageStatus.InProgress, CollectionCoverageStatus.NotYetScheduled,
            CollectionCoverageStatus.NotYetScheduled, CollectionCoverageStatus.NotGenerated], result.Pairs.OrderBy(state => state.Pair.PromptId).Select(state => state.Status));
    }

    // A foreign platform may be asked on two devices: the prompt counts once, by what is still missing.
    [Fact]
    public void TheDevicesOfAPlatformCountAsOnePromptByTheWorseState()
    {
        CollectionCoveragePairState State(int prompt, string key, CollectionCoverageStatus status, string? reason = null) => new(Pair(prompt, key), status, reason);
        var merged = CollectionCoverageRules.ByPrompt(
        [
            State(1, "desktop", CollectionCoverageStatus.Succeeded), State(1, "android", CollectionCoverageStatus.Succeeded),
            State(2, "desktop", CollectionCoverageStatus.Succeeded), State(2, "android", CollectionCoverageStatus.Failed, "E"),
            State(3, "desktop", CollectionCoverageStatus.InProgress), State(3, "android", CollectionCoverageStatus.NotYetScheduled),
        ], "google");
        Assert.Equal([State(1, "google", CollectionCoverageStatus.Succeeded), State(2, "google", CollectionCoverageStatus.Failed, "E"),
            State(3, "google", CollectionCoverageStatus.InProgress)], merged);
    }

    [Fact]
    public void TheKeyDigestIsTenantScopedStableAndNeverContainsTheKey()
    {
        var (tenant, other, site) = (Id(1), Id(2), Id(3));
        const string key = "backfill-key-0001";
        var digest = CollectionCoverageRules.BackfillKeyDigest(tenant, key);
        Assert.Matches("^[0-9a-f]{32}$", digest);
        Assert.Equal(digest, CollectionCoverageRules.BackfillKeyDigest(tenant, key));
        Assert.NotEqual(digest, CollectionCoverageRules.BackfillKeyDigest(other, key));
        Assert.NotEqual(digest, CollectionCoverageRules.BackfillKeyDigest(tenant, key + "x"));
        // Pinned: SHA-256("00000000000040008000000000000001|backfill-key-0001"), first 32 hex digits.
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("00000000000040008000000000000001|backfill-key-0001"))).ToLowerInvariant()[..32], digest);

        var runKey = CollectionCoverageRules.BackfillRunKey(site, digest);
        Assert.Equal($"prompt-backfill:{site:N}:{digest}", runKey);
        Assert.DoesNotContain(key, runKey, StringComparison.Ordinal);
        // Fits visibility_runs.idempotency_key (VARCHAR(191)) and never collides with the instant prefix.
        Assert.True(runKey.Length <= 191);
        Assert.False(runKey.StartsWith(PromptMonitoringIdentity.InstantRequestedBy(site), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("1234567", false)]
    [InlineData("12345678", true)]
    public void IdempotencyKeysAre8To191Characters(string? key, bool valid)
    {
        Assert.Equal(valid, CollectionCoverageRules.IsValidIdempotencyKey(key));
        Assert.True(CollectionCoverageRules.IsValidIdempotencyKey(new string('k', 191)));
        Assert.False(CollectionCoverageRules.IsValidIdempotencyKey(new string('k', 192)));
    }

    [Fact]
    public void StatusEnumsSerializeAsTheirDocumentedStrings()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        Assert.Equal("""["succeeded","in_progress","failed","not_generated","not_yet_scheduled"]""",
            JsonSerializer.Serialize(Enum.GetValues<CollectionCoverageStatus>(), options));
        Assert.Equal("""["active","not_started","paused"]""", JsonSerializer.Serialize(Enum.GetValues<CollectionCoverageState>(), options));
        Assert.Equal("""["queued","partial","nothing_to_backfill","skipped","not_applicable"]""", JsonSerializer.Serialize(Enum.GetValues<CollectionBackfillStatus>(), options));
    }
}
