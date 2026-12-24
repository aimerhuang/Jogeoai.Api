using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 补采结果的合并规则（12-23-domestic-channel-unify design §9.5「补采」）：由逐平台明细得到一部分的状态与原因，国内与国外两部分合成一个品牌的结果；
/// 文案不出现采集渠道。不连库。
/// </summary>
public sealed class CollectionBackfillRulesTests
{
    private static readonly DateTimeOffset Deadline = new(2026, 12, 24, 3, 31, 0, TimeSpan.Zero);

    private static CollectionBackfillPlatformView Row(string platform, int queued = 0, int requeued = 0, int leased = 0, int unpaid = 0, string? reason = null)
        => new(platform, queued, requeued, leased, unpaid, reason);

    private static CollectionBackfillPlatformView Unpaid(string platform, int count) => Row(platform, unpaid: count, reason: "CREDIT_INSUFFICIENT");

    [Fact]
    public void SubmittedPairsAreCountedPricedAndListedInCatalogOrder()
    {
        var view = CollectionBackfillRules.Of([Row("kimi"), Unpaid("ernie", 2), Row("doubao", queued: 3), Row("doubao", requeued: 1, leased: 2),
            Row("qwen", reason: "PLATFORM_UNAVAILABLE")], Deadline);
        Assert.Equal((CollectionBackfillStatus.Queued, 3, 1, 2, 2, 30m, (DateTimeOffset?)Deadline, (string?)null, false),
            (view.Status, view.QueuedCount, view.RequeuedCount, view.LeasedCount, view.SkippedForCredits, view.EstimatedCredits, view.DeadlineAt, view.ReasonCode, view.Replayed));
        // Platforms without anything to say are left out.
        Assert.Equal([Row("doubao", 3, 1, 2), Row("qwen", reason: "PLATFORM_UNAVAILABLE"), Unpaid("ernie", 2)], view.Platforms);
        // Only requeued: nothing new is priced and there is no new deadline.
        var requeued = CollectionBackfillRules.Of([Row("doubao", requeued: 2)], Deadline);
        Assert.Equal((CollectionBackfillStatus.Queued, 0m, (DateTimeOffset?)null), (requeued.Status, requeued.EstimatedCredits, requeued.DeadlineAt));
    }

    [Theory]
    [InlineData(2, "PLATFORM_UNAVAILABLE", CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 20)]
    [InlineData(0, "PLATFORM_UNAVAILABLE", CollectionBackfillStatus.Skipped, "PLATFORM_UNAVAILABLE", 0)]
    [InlineData(0, "SCHEDULED_SLOT_PENDING", CollectionBackfillStatus.Skipped, "SCHEDULED_SLOT_PENDING", 0)]
    [InlineData(0, null, CollectionBackfillStatus.NothingToBackfill, "NOTHING_TO_BACKFILL", 0)]
    public void WithoutAnythingSubmittedTheReasonIsTheOneThatHoldsPairsBack(int unpaid, string? other, CollectionBackfillStatus status, string code, int credits)
    {
        var view = CollectionBackfillRules.Of([Row("kimi", leased: 1, reason: other), .. unpaid > 0 ? [Unpaid("doubao", unpaid)] : Array.Empty<CollectionBackfillPlatformView>()], Deadline);
        Assert.Equal((status, code, (decimal)credits, 1, (DateTimeOffset?)null), (view.Status, view.ReasonCode, view.EstimatedCredits, view.LeasedCount, view.DeadlineAt));
        Assert.Contains("1 个组合正在采集中", view.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForeignAndDomesticAreOneResultAndOnlyAnAdministratorSeesPartial()
    {
        var foreign = CollectionBackfillRules.Of([Unpaid("chatgpt", 2)]);
        var domestic = CollectionBackfillRules.Of([Row("doubao", queued: 3)], Deadline);
        var admin = CollectionBackfillRules.Combine(foreign, domestic, admin: true);
        Assert.Equal((CollectionBackfillStatus.Partial, 3, 2, 30m, (DateTimeOffset?)Deadline, "CREDIT_INSUFFICIENT"),
            (admin.Status, admin.QueuedCount, admin.SkippedForCredits, admin.EstimatedCredits, admin.DeadlineAt, admin.ReasonCode));
        Assert.Equal([Row("doubao", queued: 3), Unpaid("chatgpt", 2)], admin.Platforms);
        Assert.Contains("国外平台：积分不足", admin.Message, StringComparison.Ordinal);
        Assert.Equal((CollectionBackfillStatus.Queued, "CREDIT_INSUFFICIENT"), CollectionBackfillRules.Combine(foreign, domestic, admin: false) is var brand ? (brand.Status, brand.ReasonCode) : default);

        // Both refused: what both would have needed. One refused and nothing missing on the other side: the refusal.
        var both = CollectionBackfillRules.Combine(foreign, CollectionBackfillRules.Of([Unpaid("doubao", 3)]), admin: true);
        Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 5, 50m), (both.Status, both.ReasonCode, both.SkippedForCredits, both.EstimatedCredits));
        Assert.Equal(CollectionBackfillStatus.Skipped, CollectionBackfillRules.Combine(foreign, CollectionBackfillRules.Of([]), admin: true).Status);
        Assert.Equal(CollectionBackfillStatus.NothingToBackfill, CollectionBackfillRules.Combine(CollectionBackfillRules.Of([Row("chatgpt", leased: 1)]), CollectionBackfillRules.Of([]), admin: true).Status);
        // An unconfirmed part is what the caller has to know, whatever the other one says.
        var failed = CollectionBackfillRules.Refused(CollectionBackfillStatus.Skipped, "BACKFILL_FAILED", "处理失败。");
        Assert.Equal("BACKFILL_FAILED", CollectionBackfillRules.Combine(foreign, failed, admin: true).ReasonCode);
        Assert.Equal((CollectionBackfillStatus.Partial, "BACKFILL_FAILED"), CollectionBackfillRules.Combine(failed, domestic, admin: true) is var half ? (half.Status, half.ReasonCode) : default);
    }

    [Fact]
    public void OnePartIsReturnedAsItIsAndNoPartIsNotApplicable()
    {
        var domestic = CollectionBackfillRules.Of([Row("doubao", queued: 1)], Deadline);
        Assert.Same(domestic, CollectionBackfillRules.Combine(null, domestic, admin: true));
        Assert.Same(domestic, CollectionBackfillRules.Combine(domestic, null, admin: false));
        Assert.Equal(CollectionBackfillStatus.NotApplicable, CollectionBackfillRules.Combine(null, null, admin: true).Status);
        Assert.Equal((CollectionBackfillStatus.NothingToBackfill, "NOTHING_TO_BACKFILL"), CollectionBackfillRules.Combine(null, null, admin: false) is var none ? (none.Status, none.ReasonCode) : default);
    }

    // A retry is replayed only when it queued nothing new.
    [Fact]
    public void AReplayWithANewlyQueuedPartIsNotAReplay()
    {
        var replay = CollectionBackfillRules.Of([Row("chatgpt", queued: 2)], replayed: true);
        Assert.True(replay.Replayed);
        Assert.False(CollectionBackfillRules.Combine(replay, CollectionBackfillRules.Of([Row("doubao", queued: 1)], Deadline), admin: true).Replayed);
        Assert.True(CollectionBackfillRules.Combine(replay, CollectionBackfillRules.Of([Row("doubao", requeued: 1)]), admin: true).Replayed);
        Assert.True(CollectionBackfillRules.Combine(replay, CollectionBackfillRules.Of([]), admin: true).Replayed);
    }

    // PRD 3.3 / AC1: what a customer reads never names a channel.
    [Fact]
    public void NoTextNamesACollectionChannel()
    {
        string[] codes = ["CREDIT_INSUFFICIENT", "PLATFORM_UNAVAILABLE", "SCHEDULED_SLOT_PENDING"];
        var parts = codes.Select(code => CollectionBackfillRules.Of([Row("doubao", leased: 1, unpaid: code == codes[0] ? 1 : 0, reason: code)]))
            .Append(CollectionBackfillRules.Of([])).Append(CollectionBackfillRules.Of([Row("qwen", 1, 1, 1, 1, codes[0]), Row("kimi", reason: codes[1]), Row("ernie", reason: codes[2])]))
            .Append(CollectionBackfillRules.Of([Row("qwen", queued: 1)], replayed: true)).Append(null).ToArray();
        foreach (var foreign in parts)
        foreach (var domestic in parts)
        foreach (var admin in new[] { true, false })
        {
            var message = CollectionBackfillRules.Combine(foreign, domestic, admin).Message;
            Assert.EndsWith("。", message, StringComparison.Ordinal);
            foreach (var word in new[] { "App", "网页端", "接口", "API", "渠道", "设备" }) Assert.DoesNotContain(word, message, StringComparison.Ordinal);
        }
    }
}
