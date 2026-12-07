using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

public sealed class AndroidWebReadbackTests
{
    [Fact]
    public void AnalysisMilestoneFollowsPublishedWorkInsteadOfAnswerArrival()
    {
        var run = new VisibilityRunSummary(Guid.NewGuid(), Guid.NewGuid(), "completed", 2, 1, 1,
            DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, null, null, RequiredWebExecutor: "android_browser");
        Assert.Equal("not_started", run.AnalysisStatus);
        Assert.Equal("in_progress", VisibilityRunQueryStore.ApplyAndroidAnalysis(run, (0, 0)).AnalysisStatus);
        Assert.Equal("failed", VisibilityRunQueryStore.ApplyAndroidAnalysis(run, (0, 1)).AnalysisStatus);
        var finished = VisibilityRunQueryStore.ApplyAndroidAnalysis(run, (1, 0));
        Assert.Equal(("completed", 1), (finished.AnalysisStatus, finished.AnalyzedChecks));
    }

    [Fact]
    public void ReplayedReceiptKeepsOriginalDispositionAndNeverAttributesAStaleAnswerToACheck()
    {
        var check = Guid.NewGuid();
        var accepted = DomesticCollectorStore.ReplayReceipt("accepted", check, "hash", "hash", "key");
        Assert.Equal((CollectorResultDisposition.Duplicate, CollectorResultDisposition.Accepted, (Guid?)check, "hash", "key"),
            (accepted.Disposition, accepted.OriginalDisposition, accepted.CheckId, accepted.ResultHash, accepted.IdempotencyKey));
        var stale = DomesticCollectorStore.ReplayReceipt("stale", check, "hash", "hash", "key");
        Assert.Equal(CollectorResultDisposition.Stale, stale.OriginalDisposition);
        Assert.Null(stale.CheckId);
        var desktop = DomesticCollectorStore.ReplayReceipt("stale", check, "hash", "hash", null);
        Assert.Equal(check, desktop.CheckId);
        Assert.Null(desktop.OriginalDisposition);
        Assert.Equal("RESULT_IDEMPOTENCY_CONFLICT", Assert.Throws<CollectorStoreException>(() =>
            DomesticCollectorStore.ReplayReceipt("accepted", check, "hash", "new", "key")).Code);
    }

    [Fact]
    public void RetryHashCoversEvidenceAndIgnoresSubmissionTime()
    {
        var cmd = new CollectorResultCommand(Guid.NewGuid(), Guid.NewGuid(), "node", CollectorRegion.Cn, 1, "key", "CN", "test",
            "中文回答", [new("https://example.com", "甲", 1), new("https://example.org", "乙", 2)],
            DateTimeOffset.UtcNow, SearchQueries: ["词"], QueryAvailability: "available", ReportedCitationCount: 2, SourceStatus: "complete");
        var hash = DomesticCollectorStore.AndroidResultHash(cmd);
        Assert.Equal("71e6a597bf71faeacc716dc96032fb8c300077ef5bbf89f866637282b564ec8c", hash);
        Assert.Equal(hash, DomesticCollectorStore.AndroidResultHash(cmd with { CompletedAt = cmd.CompletedAt.AddSeconds(10) }));
        foreach (var altered in new[] { cmd with { SourceStatus = "partial" }, cmd with { ReportedCitationCount = 3 },
                     cmd with { Citations = cmd.Citations.Reverse().ToArray() }, cmd with { SearchQueries = ["别词"] },
                     cmd with { Citations = [cmd.Citations[0] with { Title = "不同标题" }, cmd.Citations[1]] } })
            Assert.NotEqual(hash, DomesticCollectorStore.AndroidResultHash(altered));
    }

    [Fact]
    public void PendingReasonUsesCurrentCapacityAndFrozenCandidateDevices()
    {
        var now = DateTime.UtcNow;
        var pool = new AndroidWebForecast(now, new());
        var site = Guid.NewGuid();
        var account = Guid.NewGuid();
        pool.Routes[(site, "ernie")] = new("pilot", null, null);
        pool.Slots.Add(new(site, "ernie", "node", "vm", account, true, true, "ready"));
        pool.Accounts[account] = new(0, 5, 5, false);
        pool.Gates["ernie"] = new(0, 5, 5, true);
        pool.Devices[("node", "vm")] = now;
        Assert.Equal("queued", pool.WaitReason(site, "ernie", null));
        Assert.Equal("binding_unavailable", pool.WaitReason(site, "ernie", new HashSet<string> { "other" }));
        pool.Accounts[account].FreeAt = now.AddMinutes(1);
        Assert.Equal("account_cooldown", pool.WaitReason(site, "ernie", null));
        pool.Devices[("node", "vm")] = now.AddMinutes(1);
        Assert.Equal("device_busy", pool.WaitReason(site, "ernie", null));
        pool.Paused.Add("ernie");
        Assert.Equal("platform_paused", pool.WaitReason(site, "ernie", null));
        pool.Routes.Clear();
        Assert.Equal("route_off", pool.WaitReason(site, "ernie", null));
    }
}
