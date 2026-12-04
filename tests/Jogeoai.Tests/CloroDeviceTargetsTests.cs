using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

public sealed class CloroDeviceTargetsTests
{
    [Theory]
    [InlineData("chatgpt")]
    [InlineData("perplexity")]
    [InlineData("copilot")]
    [InlineData("gemini")]
    public void BrandAndTeamRejectUnsupportedAndroidEngines(string engine)
    {
        var brand = Assert.Throws<CollectorStoreException>(() => ManagementStore.NormalizeTarget(new("cloro", engine, Device: "android")));
        var team = Assert.Throws<CollectorStoreException>(() => ManagementStore.ValidateTeamCells([new("cloro", engine, Device: "android")]));
        Assert.Equal(("DEVICE_NOT_SUPPORTED", 400), (brand.Code, brand.StatusCode));
        Assert.Equal((brand.Code, brand.StatusCode), (team.Code, team.StatusCode));
    }

    [Fact]
    public void TwoDevicesFormSeparateSelectionsAndOnlyMobileIsTrimmed()
    {
        var cells = ManagementStore.ValidateTeamCells([new("cloro", "google-ai-mode", Device: "desktop"),
            new("cloro", "google-ai-mode", Device: "android")]);
        Assert.Equal(2, cells.Select(c => c.Signature).Distinct().Count());
        var targets = ManagementStore.MaterializeCells(cells, [], "en-US", null).Select(ManagementStore.NormalizeTarget).ToArray();
        Assert.Equal(2, targets.Select(t => t.Key).Distinct().Count());
        var now = DateTimeOffset.UtcNow;
        var estimates = PromptMonitoringScale.ProjectCells(targets, [], DateOnly.FromDateTime(now.UtcDateTime));
        var snapshot = new PromptMonitoringScale.Snapshot([new(Guid.NewGuid(), null)], 1, estimates.Select(c => c.Target).ToArray(), 1);
        var view = PromptMonitoringScale.EstimateTargets(snapshot, estimates, new HashSet<string>(), now, TimeZoneInfo.Utc, 1000);
        Assert.Equal(2, view.NextSlotChecks);
        Assert.Equal(20m, view.NextSlotCredits);
        Assert.Equal(140m, view.WeeklyCredits);
        Assert.Contains(view.Cells, c => c.Device == "android" && c.PromptCount == 1);
        var selection = new CollectionScheduleSelection([snapshot.Prompts[0].PromptId], snapshot.Targets, 1);
        var trimmed = CollectionChannelRules.Trim(selection, CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid]));
        Assert.Equal(CollectionChannelRules.TargetsSkippedCode, trimmed.NoteCode);
        Assert.Contains("Cloro 手机 App（安卓）", trimmed.NoteMessage);
        Assert.Null(Assert.Single(trimmed.Selection.Targets).Device);
    }

    [Theory]
    [InlineData(MonitoringSlotKind.Main)]
    [InlineData(MonitoringSlotKind.Night)]
    public void ClosedAndroidDoesNotDisplaceOneThousandDesktopChecks(MonitoringSlotKind kind)
    {
        var date = new DateOnly(2026, 12, 2);
        var now = DateTimeOffset.UtcNow;
        var prompts = Enumerable.Range(0, 200).Select(_ => new MonitoringPromptScope(Guid.NewGuid())).ToArray();
        var targets = new[] { "google-ai-mode", "google-ai-overview", "chatgpt", "gemini", "perplexity" }
            .Select(engine => new CloroVisibilityTarget("cloro", engine, "en-US", "US")).ToList();
        targets.Add(targets[0] with { Device = "android" });
        var cells = targets.Select(t => new AutomaticMonitoringSelection.Target(Guid.NewGuid(), t, now.AddDays(-1),
            MonitoringFrequency.TwiceDaily)).ToArray();
        var previous = new CollectionScheduleSelection([], targets);
        var closed = CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid]);
        var plan = AutomaticMonitoringSelection.PlanSlot(kind, previous, prompts, cells, date, now, closed);
        Assert.Null(plan.SkipCode);
        Assert.Contains("安卓", plan.ChannelMessage);
        Assert.Equal(1000, MonitoringMatrix.CountChecks(plan.Selected));
        Assert.Equal(1200, MonitoringMatrix.CountChecks(plan.Current));
        Assert.DoesNotContain(plan.Selected.Targets, t => t.Device == "android");
        Assert.DoesNotContain(AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, plan.ChannelMessage);
        // Reopening the switch: Android alone pushes the brand over 1000 checks, so this slot runs desktop only with a note.
        var reopened = AutomaticMonitoringSelection.PlanSlot(kind, plan.Current, prompts, cells, date, now, CollectionExclusion.None);
        Assert.Null(reopened.SkipCode);
        Assert.Equal(1000, MonitoringMatrix.CountChecks(reopened.Selected));
        Assert.DoesNotContain(reopened.Selected.Targets, t => t.Device == "android");
        Assert.Equal(1200, MonitoringMatrix.CountChecks(reopened.Current));
        Assert.Contains(reopened.Current.Targets, t => t.Device == "android");
        Assert.Equal(AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, reopened.ChannelMessage);
        Assert.DoesNotContain("已在全系统关闭", reopened.ChannelMessage);
    }

    private static readonly string[] Countries = "US GB CA DE FR JP KR CN TW HK SG AU NZ IT ES AT CH BE IE NL BR".Split(' ');

    private static CloroVisibilityTarget[] Desktop(int count)
        => Countries.Take(count).Select(country => new CloroVisibilityTarget("cloro", "google-ai-mode", "en-US", country)).ToArray();

    private static CloroVisibilityTarget[] Android()
        => [new("cloro", "google-ai-mode", "en-US", "US", Device: "android"), new("cloro", "google-ai-overview", "en-US", "US", Device: "android")];

    private static AutomaticMonitoringSelection.Target[] Cells(IEnumerable<CloroVisibilityTarget> targets, DateTimeOffset now,
        Func<CloroVisibilityTarget, MonitoringFrequency>? frequency = null)
        => targets.Select(t => new AutomaticMonitoringSelection.Target(Guid.NewGuid(), t, now.AddDays(-1),
            frequency?.Invoke(t) ?? MonitoringFrequency.TwiceDaily, new DateOnly(2026, 12, 1))).ToArray();

    private static MonitoringPromptScope[] AllScope(int count)
        => Enumerable.Range(0, count).Select(_ => new MonitoringPromptScope(Guid.NewGuid())).ToArray();

    [Theory]
    [InlineData(MonitoringSlotKind.Main, false)]
    [InlineData(MonitoringSlotKind.Main, true)]
    [InlineData(MonitoringSlotKind.Night, false)]
    public void AndroidPushingTargetCountOverTwentyIsDroppedFromTheSlot(MonitoringSlotKind kind, bool noExclusionRead)
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(19).Concat(Android()).ToArray();
        var plan = AutomaticMonitoringSelection.PlanSlot(kind, new([], targets), AllScope(1), Cells(targets, now), new(2026, 12, 2), now,
            noExclusionRead ? null : CollectionExclusion.None);
        Assert.Null(plan.SkipCode);
        Assert.Equal(19, plan.Selected.Targets.Count);
        Assert.DoesNotContain(plan.Selected.Targets, AutomaticMonitoringSelection.IsCloroAndroid);
        Assert.Equal(21, plan.Current.Targets.Count);
        Assert.Equal(AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, plan.ChannelMessage);
    }

    [Fact]
    public void AndroidNotDueInThisSlotIsNotReportedAsDropped()
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(19).Concat(Android()).ToArray();
        // 2026-12-02 is not a weekly due day for an anchor of 2026-12-01; the plan itself is still over 20 targets.
        var cells = Cells(targets, now, t => t.Device is null ? MonitoringFrequency.Daily : MonitoringFrequency.Weekly);
        var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(1), cells, new(2026, 12, 2), now);
        Assert.Null(plan.SkipCode);
        Assert.Equal(19, plan.Selected.Targets.Count);
        Assert.Null(plan.ChannelMessage);
        Assert.Equal(21, plan.Current.Targets.Count);
    }

    [Fact]
    public void OnlyAndroidDueOverTheLimitIsNotDueInsteadOfTooLarge()
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(19).Concat(Android()).ToArray();
        // Weekly desktop cells anchored 2026-12-01 are off on 2026-12-02; the daily Android cells are due but dropped for capacity.
        var cells = Cells(targets, now, t => t.Device is null ? MonitoringFrequency.Weekly : MonitoringFrequency.Daily);
        var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(1), cells, new(2026, 12, 2), now,
            CollectionExclusion.None);
        Assert.Equal(AutomaticMonitoringSelection.NotDueCode, plan.SkipCode);
        Assert.Equal(AutomaticMonitoringSelection.CloroAndroidOverLimitNotDueMessage, plan.ChannelMessage);
        Assert.Equal(21, plan.Current.Targets.Count);
        // Nothing due at all: the plain NotDue skip (the materializer's default text), no Android note.
        var idle = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(1),
            Cells(targets, now, _ => MonitoringFrequency.Weekly), new(2026, 12, 2), now, CollectionExclusion.None);
        Assert.Equal((AutomaticMonitoringSelection.NotDueCode, (string?)null), (idle.SkipCode, idle.ChannelMessage));
    }

    [Theory]
    [InlineData(201, 5)]
    [InlineData(1, 21)]
    [InlineData(200, 6)]
    public void DesktopOverTheLimitByItselfStillSkipsTheWholeSlot(int promptCount, int desktopCount)
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(desktopCount).Concat(Android()).ToArray();
        foreach (var exclusion in new[] { CollectionExclusion.None, CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid]) })
        {
            var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(promptCount),
                Cells(targets, now), new(2026, 12, 2), now, exclusion);
            Assert.Equal("MONITORING_TOO_LARGE", plan.SkipCode);
            Assert.Null(plan.ChannelMessage);
            Assert.Equal(exclusion.IsEmpty, plan.Selected.Targets.Any(AutomaticMonitoringSelection.IsCloroAndroid));
        }
    }

    [Fact]
    public void AndroidWithinTheLimitIsSelectedWithoutANote()
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(18).Concat(Android()).ToArray();
        var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(1), Cells(targets, now),
            new(2026, 12, 2), now, CollectionExclusion.None);
        Assert.Null(plan.SkipCode);
        Assert.Equal(20, plan.Selected.Targets.Count);
        Assert.Equal(2, plan.Selected.Targets.Count(AutomaticMonitoringSelection.IsCloroAndroid));
        Assert.Null(plan.ChannelMessage);
    }

    [Fact]
    public void ClosedAndroidOverTheLimitKeepsOnlyTheClosedChannelNote()
    {
        var now = DateTimeOffset.UtcNow;
        var targets = Desktop(19).Concat(Android()).ToArray();
        var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), AllScope(1), Cells(targets, now),
            new(2026, 12, 2), now, CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid]));
        Assert.Null(plan.SkipCode);
        Assert.Equal(19, plan.Selected.Targets.Count);
        Assert.Contains("已在全系统关闭", plan.ChannelMessage);
        Assert.DoesNotContain(AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, plan.ChannelMessage);
    }

    [Fact]
    public void AndroidOnlyCustomPromptsLeaveTheSlotWithTheirAndroidTargets()
    {
        var now = DateTimeOffset.UtcNow;
        var desktop = Desktop(5);
        var android = Android();
        var desktopKeys = desktop.Select(CollectionIdentity.TargetKey).ToArray();
        var androidKeys = android.Select(CollectionIdentity.TargetKey).ToArray();
        // 195 prompts × (5 desktop + 2 Android) + 5 Android-only prompts × 2 = 1375 checks; without Android 195 × 5 = 975.
        var prompts = Enumerable.Range(0, 200).Select(i => new MonitoringPromptScope(Guid.NewGuid(),
            i < 195 ? [.. desktopKeys, .. androidKeys] : androidKeys)).ToArray();
        var targets = desktop.Concat(android).ToArray();
        var plan = AutomaticMonitoringSelection.PlanSlot(MonitoringSlotKind.Main, new([], targets), prompts, Cells(targets, now),
            new(2026, 12, 2), now, CollectionExclusion.None);
        Assert.Null(plan.SkipCode);
        Assert.Equal(195, plan.Selected.PromptIds.Count);
        Assert.Equal(975, MonitoringMatrix.CountChecks(plan.Selected));
        Assert.DoesNotContain(plan.Selected.Targets, AutomaticMonitoringSelection.IsCloroAndroid);
        Assert.DoesNotContain(plan.Selected.PromptTargets!, p => p.TargetKeys.Any(androidKeys.Contains));
        Assert.Equal(200, plan.Current.PromptIds.Count);
        Assert.Equal(1375, MonitoringMatrix.CountChecks(plan.Current));
        Assert.Equal(AutomaticMonitoringSelection.CloroAndroidOverLimitMessage, plan.ChannelMessage);
    }

    [Fact]
    public void CapacitySelectionMatchesTheSlotRule()
    {
        var prompts = AllScope(1).Select(p => p.PromptId).ToArray();
        var fits = new CollectionScheduleSelection(prompts, [.. Desktop(18), .. Android()]);
        Assert.Same(fits, AutomaticMonitoringSelection.CapacitySelection(fits, CollectionExclusion.None));
        var over = new CollectionScheduleSelection(prompts, [.. Desktop(19), .. Android()]);
        Assert.True(AutomaticMonitoringSelection.OverLimitOnlyByCloroAndroid(over));
        Assert.Equal(19, AutomaticMonitoringSelection.CapacitySelection(over, null).Targets.Count);
        Assert.Equal(19, AutomaticMonitoringSelection.CapacitySelection(over,
            CollectionExclusion.Create(null, [CollectionChannelSwitch.CloroAndroid])).Targets.Count);
        var desktopOver = new CollectionScheduleSelection(prompts, [.. Desktop(21), .. Android()]);
        Assert.False(AutomaticMonitoringSelection.OverLimitOnlyByCloroAndroid(desktopOver));
        Assert.Same(desktopOver, AutomaticMonitoringSelection.CapacitySelection(desktopOver, CollectionExclusion.None));
        var noAndroid = new CollectionScheduleSelection(prompts, Desktop(21));
        Assert.False(AutomaticMonitoringSelection.OverLimitOnlyByCloroAndroid(noAndroid));
        Assert.Same(noAndroid, AutomaticMonitoringSelection.CapacitySelection(noAndroid, null));
    }

    [Fact]
    public void ResumingAPausedPlanKeepsItsAndroidTargetsAndOnlyNewAndroidTargetsCount()
    {
        var web = new CloroVisibilityTarget("cloro", "google-ai-mode", "en-US", "US");
        var android = web with { Device = "android" };
        var overview = new CloroVisibilityTarget("cloro", "google-ai-overview", "en-US", "US", Device: "android");
        // Resume without a selection change: the paused plan's own Android target is kept, nothing is new.
        Assert.Empty(CollectionScheduleStore.NewAndroidTargets([web, android], [web, android]));
        // A desktop target added on the same request is never refused by the Android switch.
        Assert.Empty(CollectionScheduleStore.NewAndroidTargets([web, android, web with { Country = "GB" }], [web, android]));
        // An Android target the plan did not have is new, also on resume; the desktop key does not cover the Android key.
        Assert.Equal([overview], CollectionScheduleStore.NewAndroidTargets([web, android, overview], [web, android]));
        Assert.Equal([android], CollectionScheduleStore.NewAndroidTargets([web, android], [web]));
        // A new plan has no previous targets, so every Android target is new.
        Assert.Equal([android], CollectionScheduleStore.NewAndroidTargets([web, android], []));
    }
}
