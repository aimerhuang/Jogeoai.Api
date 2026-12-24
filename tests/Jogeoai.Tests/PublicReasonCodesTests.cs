using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>采集原因码、检测错误与积分流水说明的对外投影（12-23-domestic-channel-unify design §9.4、PRD 4.3）：库内旧码与原文不改，对外只有中性取值。</summary>
public sealed class PublicReasonCodesTests
{
    [Theory]
    [InlineData("APP_NOT_COLLECTED_CITATIONS", "NOT_COLLECTED_CITATIONS")]
    [InlineData("APP_NOT_COLLECTED_CAPACITY", "NOT_COLLECTED_CAPACITY")]
    [InlineData("APP_NOT_COLLECTED_CREDIT", "NOT_COLLECTED_CREDIT")]
    [InlineData("APP_NOT_COLLECTED_BINDING", "NOT_COLLECTED_BINDING")]
    [InlineData("APP_NOT_COLLECTED_PLATFORM", "NOT_COLLECTED_PLATFORM")]
    [InlineData("APP_NOT_COLLECTED_FAILED", "NOT_COLLECTED_FAILED")]
    [InlineData("CHANNEL_DISABLED", "PLATFORM_UNAVAILABLE")]
    [InlineData("CLORO_TASK_FAILED", "NOT_COLLECTED_FAILED")]
    [InlineData("doubao_rate_limited", "NOT_COLLECTED_FAILED")]
    [InlineData(null, "NOT_COLLECTED_FAILED")]
    public void AnEndedCheckHasANeutralCodeAndItsMessage(string? stored, string code)
    {
        foreach (var status in new[] { "failed", "cancelled" })
            Assert.Equal((code, PublicReasonCodes.Message(code)), PublicReasonCodes.Check(status, stored));
        // An open or collected check may still carry the code of an earlier attempt: nothing to tell.
        foreach (var status in new[] { "pending", "running", "succeeded" })
            Assert.Equal((null, null), PublicReasonCodes.Check(status, stored));
        Assert.Contains(code, PublicReasonCodes.All);
    }

    [Fact]
    public void EveryStoredNotCollectedCodeHasItsOwnPublicOne()
        => Assert.Equal(AppNotCollectedCodes.All.Select(code => code["APP_".Length..]), AppNotCollectedCodes.All.Select(PublicReasonCodes.Code));

    [Theory]
    [InlineData("CREDIT_INSUFFICIENT", "NOT_COLLECTED_CREDIT")]
    [InlineData("CREDIT_PARTIAL", "NOT_COLLECTED_CREDIT")]
    [InlineData("APP_CHANNEL_NOT_OPEN", "PLATFORM_UNAVAILABLE")]
    [InlineData("PROVIDER_TARGETS_SKIPPED", "PLATFORM_UNAVAILABLE")]
    [InlineData("MONITORING_NOT_DUE", null)]
    [InlineData("TENANT_FROZEN", null)]
    [InlineData(null, null)]
    public void ASlotCodeIsOnlyToldWhenItIsAReason(string? stored, string? code) => Assert.Equal(code, PublicReasonCodes.Slot(stored));

    // The wording each version wrote into credit_ledger.reason, as stored.
    [Theory]
    [InlineData(CreditLedgerEntryType.Reserve, "monitoring:reserve:check:1", "App 采集预留", "AI 回答采集预留")]
    [InlineData(CreditLedgerEntryType.Reserve, "monitoring:reserve:1", "网页采集预留", "AI 回答采集预留")]
    [InlineData(CreditLedgerEntryType.Reserve, "monitoring:reserve:1", "每日监控预留", "AI 回答采集预留")]
    [InlineData(CreditLedgerEntryType.Capture, "monitoring:capture:1", "App 采集已提交", "AI 回答采集")]
    [InlineData(CreditLedgerEntryType.Capture, "monitoring:capture:1", "网页采集已提交", "AI 回答采集")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：本周期内 App 采集容量不足，没有排到。", "未采集：本周期内采集容量不足，没有排到。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：本周期内可用积分不足。", "未采集：本周期内可用积分不足。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：本周期内该平台的 App 账号不可用（离线或需要人工处理）。", "未采集：本周期内该平台暂不可用。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：本周期内该平台的 App 采集被暂停或不可用。", "未采集：本周期内该平台已暂停采集。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：本周期内尝试采集但都失败。", "未采集：本周期内尝试采集但都失败。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "未采集：未获取到足够的引用来源。", "未采集：未获取到足够的引用来源。")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", "Cloro 任务失败", "AI 回答未采集，积分已退回")]
    [InlineData(CreditLedgerEntryType.Release, "monitoring:release:1", null, "AI 回答未采集，积分已退回")]
    // Not monitoring: as stored.
    [InlineData(CreditLedgerEntryType.Release, "release:1", "App 文章", "App 文章")]
    [InlineData(CreditLedgerEntryType.Grant, "admin:1", null, null)]
    public void ALedgerEntryOfMonitoringReadsTheSameWhateverCollectedTheAnswer(CreditLedgerEntryType type, string reference, string? stored, string? shown)
        => Assert.Equal(shown, PublicReasonCodes.LedgerReason(type, reference, stored));

    // What this version writes reads back as it is.
    [Fact]
    public void EveryCurrentReturnReasonIsShownUnchanged()
        => Assert.All(AppNotCollectedCodes.All.Select(AppNotCollectedRules.Message), message =>
            Assert.Equal(message, PublicReasonCodes.LedgerReason(CreditLedgerEntryType.Release, "monitoring:release:1", message)));
}
