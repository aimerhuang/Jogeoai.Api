using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Domain.InstantCollectionStatus;
using Plan = Jogeoai.Infrastructure.AppMonitoringPlan.InstantPlan;

namespace Jogeoai.Tests;

/// <summary>写接口的立即采集结果（Trellis 12-23-domestic-channel-unify-api，design §6 / §9.5）：国外与国内平台合成一个结果。</summary>
public sealed class InstantCollectionCombineTests
{
    private static readonly Guid Run = Guid.NewGuid();

    private static InstantCollectionView Foreign(int checks) => new(Started, Run, checks, checks * 10m, Message: $"已开始采集：{checks} 次检测，约 {checks * 10} 积分。");

    private static InstantCollectionView Refused(string code, int checks = 0, decimal? shortfall = null)
        => new(Skipped, null, checks, checks * 10m, code, $"[{code}]", shortfall);

    private static (InstantCollectionStatus, Guid?, int, int, decimal, string?, decimal?) Of(InstantCollectionView? view)
        => (view!.Status, view.RunId, view.CheckCount, view.SkippedForCredits, view.EstimatedCredits, view.ReasonCode, view.Shortfall);

    [Fact]
    public void WithoutADomesticPartTheForeignResultStandsAndCreditsAreCountedApart()
    {
        Assert.Null(PromptMonitoringService.Combine(null, null, 0m));
        Assert.Equal(Foreign(3), PromptMonitoringService.Combine(Foreign(3), null, 0m));
        Assert.Equal((Skipped, null, 0, 3, 30m, "CREDIT_INSUFFICIENT", 5m), Of(PromptMonitoringService.Combine(Refused("CREDIT_INSUFFICIENT", 3, 5m), null, 0m)));
        // Other refusals keep the size of the request.
        Assert.Equal((Skipped, null, 2, 0, 20m, "TARGET_UNAVAILABLE", null), Of(PromptMonitoringService.Combine(Refused("TARGET_UNAVAILABLE", 2), null, 0m)));
    }

    [Theory]
    [InlineData(700, 70, 0, null)]
    [InlineData(500, 50, 20, 200)]
    [InlineData(505, 50, 20, 195)]
    [InlineData(10, 1, 69, 690)]
    public void DomesticPlatformsStartWithWhatTheBalanceCovers(int available, int checks, int refused, int? shortfall)
        => Assert.Equal((Started, null, checks, refused, checks * 10m, null, (decimal?)shortfall), Of(PromptMonitoringService.Combine(null, new Plan(70), available)));

    [Fact]
    public void BothPartsAddUp()
    {
        Assert.Equal((Started, Run, 5, 0, 50m, null, null), Of(PromptMonitoringService.Combine(Foreign(2), new Plan(3), 30m)));
        Assert.Equal((Started, Run, 2, 3, 20m, null, 25m), Of(PromptMonitoringService.Combine(Foreign(2), new Plan(3), 5m)));
        // The foreign run needed 300 with 250 left: none of it; ten domestic checks take 100 and the foreign part is 150 short of its 300.
        Assert.Equal((Started, null, 10, 30, 100m, null, 150m), Of(PromptMonitoringService.Combine(Refused("CREDIT_INSUFFICIENT", 30, 50m), new Plan(10), 250m)));
        Assert.Equal((Skipped, null, 0, 5, 50m, "CREDIT_INSUFFICIENT", 45m), Of(PromptMonitoringService.Combine(Refused("CREDIT_INSUFFICIENT", 2, 15m), new Plan(3), 5m)));
        // Nothing missing on the domestic side: the foreign shortfall as it was.
        Assert.Equal((Skipped, null, 0, 2, 20m, "CREDIT_INSUFFICIENT", 15m), Of(PromptMonitoringService.Combine(Refused("CREDIT_INSUFFICIENT", 2, 15m), new Plan(0, "MONITORING_ALREADY_COLLECTED"), 0m)));
    }

    [Fact]
    public void ARefusalOfOneSideDoesNotHideWhatTheOtherStarted()
    {
        var view = PromptMonitoringService.Combine(Refused("MONITORING_PROVIDER_UNAVAILABLE", 2), new Plan(1), 100m);
        Assert.Equal((Started, null, 1, 0, 10m, null, null), Of(view));
        Assert.Equal("已开始采集：1 次检测，约 10 积分。[MONITORING_PROVIDER_UNAVAILABLE]", view!.Message);
        Assert.Equal("已开始采集：2 次检测，约 20 积分。等待", PromptMonitoringService.Combine(Foreign(2), new Plan(0, "SCHEDULED_SLOT_PENDING", "等待"), 0m)!.Message);
        // The note in front of the foreign text stays.
        Assert.Equal("裁剪。已开始采集：3 次检测，约 30 积分。", PromptMonitoringService.Combine(Foreign(2) with { Message = "裁剪。" + Foreign(2).Message }, new Plan(1), 10m)!.Message);
    }

    [Theory]
    [InlineData("MONITORING_ALREADY_COLLECTED", AlreadyCollected, null)]
    [InlineData("APP_PLATFORM_UNAVAILABLE", Skipped, "PLATFORM_UNAVAILABLE")]
    [InlineData("SCHEDULED_SLOT_PENDING", Skipped, "SCHEDULED_SLOT_PENDING")]
    [InlineData("MONITORING_PAUSED", Skipped, "MONITORING_PAUSED")]
    [InlineData("MONITORING_SELECTION_EMPTY", Skipped, "MONITORING_SELECTION_EMPTY")]
    public void NothingMissingIsReportedWithItsReason(string code, InstantCollectionStatus status, string? reason)
    {
        Assert.Equal((status, null, 0, 0, 0m, reason, null), Of(PromptMonitoringService.Combine(null, new Plan(0, code, "x"), 0m)));
        // A prompt without a foreign target has the domestic answer; without either, the foreign one.
        Assert.Equal(code == "MONITORING_SELECTION_EMPTY" ? "MONITORING_TARGETS_REQUIRED" : reason,
            PromptMonitoringService.Combine(Refused("MONITORING_TARGETS_REQUIRED"), new Plan(0, code, "x"), 0m)!.ReasonCode);
    }

    // design §9.4: the service behind a platform (its key pool, its configuration) is never named to a customer.
    [Theory]
    [InlineData("CLORO_KEY_POOL_EXHAUSTED")]
    [InlineData("TARGET_UNAVAILABLE")]
    public void AnUnusableServiceIsToldAsAnUnavailablePlatform(string code)
    {
        var view = PromptMonitoringService.ForCustomer(Refused(code, 2) with { Message = "Cloro 积分池已耗尽，本次立即采集未提交，也未预留积分。" })!;
        Assert.Equal((Skipped, 2, 20m, "PLATFORM_UNAVAILABLE", "所选平台暂不可用，未立即采集。"), (view.Status, view.CheckCount, view.EstimatedCredits, view.ReasonCode, view.Message));
        var other = Refused("CREDIT_INSUFFICIENT", 2, 5m);
        Assert.Same(other, PromptMonitoringService.ForCustomer(other));
        Assert.Null(PromptMonitoringService.ForCustomer(null));
    }
}
