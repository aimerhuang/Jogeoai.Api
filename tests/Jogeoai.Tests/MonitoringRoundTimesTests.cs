using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 每日监控时刻（Trellis 12-16-monitoring-round-time-api；12-16-monitoring-three-rounds 改为单轮）的纯规则：默认值、校验、按计划名称取时刻、
/// 非默认时刻下的 App 周期与截止，以及保存时对齐计划与在途截止用的两个纯函数。不需要数据库。
/// </summary>
public sealed class MonitoringRoundTimesTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");

    // 2026-11-27 is a Friday.
    private static readonly DateOnly Friday = new(2026, 11, 27);

    // The daily round moved to 10:30.
    private static readonly MonitoringRoundTimes Changed = new(new TimeOnly(10, 30));

    [Fact]
    public void TheDefaultIsTheFormerFixedTimeAndIsValid()
    {
        Assert.Equal(new TimeOnly(12, 1), MonitoringRoundTimes.Default.Main);
        Assert.Null(MonitoringRoundTimes.Default.Validate());
        Assert.Null(Changed.Validate());
        Assert.Equal("12:01", MonitoringRoundTimes.Format(MonitoringRoundTimes.Default.Main));
    }

    [Theory]
    [InlineData("00:00")]
    [InlineData("00:05")]
    [InlineData("21:11")]
    [InlineData("23:59")]
    public void AnyWholeMinuteIsAccepted(string main)
        => Assert.Null(new MonitoringRoundTimes(TimeOnly.Parse(main, System.Globalization.CultureInfo.InvariantCulture)).Validate());

    [Fact]
    public void SecondsAreRefused()
        => Assert.Equal("时刻须为整分钟（HH:mm）。", new MonitoringRoundTimes(new TimeOnly(12, 1, 30)).Validate());

    [Theory]
    [InlineData("12:01", true)]
    [InlineData(" 09:30 ", true)]
    [InlineData("9:30", false)]
    [InlineData("24:00", false)]
    [InlineData("12:01:00", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyHourColonMinuteParses(string? value, bool parsed) => Assert.Equal(parsed, MonitoringRoundTimes.TryParse(value, out _));

    [Fact]
    public void TheMainAndAppPlansTakeTheRoundTimeAndEveryOtherPlanNone()
    {
        Assert.Equal(Changed.Main, Changed.For(PromptMonitoringIdentity.ScheduleName));
        Assert.Equal(Changed.Main, Changed.For(PromptMonitoringIdentity.AppScheduleName));
        // The web plan (12-21-web-channel-monitoring) runs in the same round.
        Assert.Equal(Changed.Main, Changed.For(PromptMonitoringIdentity.WebScheduleName));
        // And the domestic platform plan that replaces the App and web plans (12-23-domestic-channel-unify).
        Assert.Equal(Changed.Main, Changed.For(PromptMonitoringIdentity.DomesticScheduleName));
        // The retired night and App evening plans follow no round time any more.
        Assert.Null(Changed.For(PromptMonitoringIdentity.NightScheduleName));
        Assert.Null(Changed.For(PromptMonitoringIdentity.AppEveningScheduleName));
        Assert.Null(Changed.For("weekly report"));
        Assert.Null(Changed.For(null));
        Assert.Equal([PromptMonitoringIdentity.ScheduleName, PromptMonitoringIdentity.DomesticScheduleName, PromptMonitoringIdentity.AppScheduleName,
                PromptMonitoringIdentity.WebScheduleName],
            MonitoringRoundTimes.SystemScheduleNames);
    }

    // ---- App cycles under a changed round time (one App slot a day) ----

    [Fact]
    public void TheNextDueAppSlotFollowsTheChangedTime()
    {
        var early = Friday.ToDateTime(new TimeOnly(8, 0));
        Assert.Equal(Friday.ToDateTime(new TimeOnly(10, 30)), AppCycleRules.NextDueLocal(Changed, MonitoringFrequency.Daily, Friday, early));
        // After the round the next one is the next day's (no evening round any more).
        Assert.Equal(Friday.AddDays(1).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.NextDueLocal(Changed, MonitoringFrequency.Daily, Friday, Friday.ToDateTime(new TimeOnly(11, 0))));
        Assert.Equal(Friday.AddDays(3).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.NextDueLocal(Changed, MonitoringFrequency.EveryThreeDays, Friday, Friday.ToDateTime(new TimeOnly(11, 0))));
        Assert.Equal(Friday.AddDays(7).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.NextDueLocal(Changed, MonitoringFrequency.Weekly, Friday, Friday.ToDateTime(new TimeOnly(11, 0))));
        // One period back from a due slot: 1 / 3 / 7 days.
        var due = Friday.AddDays(7).ToDateTime(new TimeOnly(10, 30));
        Assert.Equal(due.AddDays(-1), AppCycleRules.PreviousPatternLocal(Changed, MonitoringFrequency.Daily, due));
        Assert.Equal(due.AddDays(-3), AppCycleRules.PreviousPatternLocal(Changed, MonitoringFrequency.EveryThreeDays, due));
        Assert.Equal(due.AddDays(-7), AppCycleRules.PreviousPatternLocal(Changed, MonitoringFrequency.Weekly, due));
        Assert.Equal(Friday.ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.PreviousDueLocal(Changed, MonitoringFrequency.Daily, Friday, Friday.ToDateTime(new TimeOnly(19, 59))));
    }

    [Fact]
    public void InstantDeadlinesTakeTheNextDayAfterTheInstantDate()
    {
        // Daily before and after the round: the next day's round (the day's own round is covered by the instant cycle).
        Assert.Equal(Friday.AddDays(1).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.InstantDeadlineLocal(Changed, MonitoringFrequency.Daily, Friday, Friday.ToDateTime(new TimeOnly(9, 0))));
        Assert.Equal(Friday.AddDays(1).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.InstantDeadlineLocal(Changed, MonitoringFrequency.Daily, Friday, Friday.ToDateTime(new TimeOnly(20, 30))));
        // every_three_days anchored today: the round three days later.
        Assert.Equal(Friday.AddDays(3).ToDateTime(new TimeOnly(10, 30)),
            AppCycleRules.InstantDeadlineLocal(Changed, MonitoringFrequency.EveryThreeDays, Friday, Friday.ToDateTime(new TimeOnly(9, 0))));
    }

    [Fact]
    public void RegularSlotDeadlinesAreTheNextDueRoundOfTheFrequency()
    {
        // daily → next day, every_three_days → +3 days, weekly → +7 days, all at the round time.
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 30, 0, TimeSpan.Zero),
            AppCycleRules.SlotDeadlineUtc(Changed, "20261127T1030", MonitoringFrequency.Daily, Friday, Shanghai));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 2, 30, 0, TimeSpan.Zero),
            AppCycleRules.SlotDeadlineUtc(Changed, "20261127T1030", MonitoringFrequency.EveryThreeDays, Friday, Shanghai));
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 2, 30, 0, TimeSpan.Zero),
            AppCycleRules.SlotDeadlineUtc(Changed, "20261127T1030", MonitoringFrequency.Weekly, Friday, Shanghai));
    }

    [Fact]
    public void ARegularSlotMadeAtTheFormerTimeEndsAtTheNextSlotOfTheChangedTime()
    {
        // A 12:01 slot still pending when the round moved to 10:30 is a regular slot; its cycle ends at the next 10:30.
        Assert.False(AppCycleRules.IsInstantSlotKey("20261127T1201"));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 30, 0, TimeSpan.Zero),
            AppCycleRules.SlotDeadlineUtc(Changed, "20261127T1201", MonitoringFrequency.Daily, Friday, Shanghai));
        // A leftover evening slot of the retired App evening plan (21:11) also ends at the next day's round.
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 4, 1, 0, TimeSpan.Zero),
            AppCycleRules.SlotDeadlineUtc(MonitoringRoundTimes.Default, "20261127T2111", MonitoringFrequency.Daily, Friday, Shanghai));
        // The cycle calendar under the changed round.
        Assert.Equal("20261127T1030", AppCycleCalendar.SlotKey(Changed, Friday));
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 2, 30, 0, TimeSpan.Zero), AppCycleCalendar.SlotUtc(Changed, Friday, Shanghai));
        Assert.Equal(Friday.ToDateTime(new TimeOnly(10, 30)), AppCycleCalendar.CurrentCycleStart(Changed, MonitoringFrequency.Daily, Friday,
            new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero), Shanghai));
    }

    // ---- Saving: the next slot keeps its local date, the in-flight deadline moves to the same date's new time ----

    [Fact]
    public void TheNextSlotKeepsItsLocalDateAndTakesTheNewTime()
    {
        var now = new DateTimeOffset(2026, 11, 27, 3, 0, 0, TimeSpan.Zero); // 11:00 Shanghai
        var today1201 = new DateTimeOffset(2026, 11, 27, 4, 1, 0, TimeSpan.Zero);
        var tomorrow1201 = today1201.AddDays(1);
        // Not run today yet: today at the new time, even when it has passed (the Worker runs it at once, still today's key).
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 2, 30, 0, TimeSpan.Zero),
            MonitoringRoundSettingsStore.RetimedNext(today1201, "Asia/Shanghai", new TimeOnly(10, 30), now));
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero),
            MonitoringRoundSettingsStore.RetimedNext(today1201, "Asia/Shanghai", new TimeOnly(18, 0), now));
        // Run today already: tomorrow at the new time, whichever way the time moved.
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 30, 0, TimeSpan.Zero),
            MonitoringRoundSettingsStore.RetimedNext(tomorrow1201, "Asia/Shanghai", new TimeOnly(10, 30), now));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero),
            MonitoringRoundSettingsStore.RetimedNext(tomorrow1201, "Asia/Shanghai", new TimeOnly(18, 0), now));
        // A paused plan keeps no next slot; a zone that no longer parses keeps its value.
        Assert.Null(MonitoringRoundSettingsStore.RetimedNext(null, "Asia/Shanghai", new TimeOnly(10, 30), now));
        Assert.Equal(today1201, MonitoringRoundSettingsStore.RetimedNext(today1201, "Not/AZone", new TimeOnly(10, 30), now));
    }

    [Fact]
    public void ADeadlineAtTheFormerRoundMovesToTheSameDatesNewRound()
    {
        var old = MonitoringRoundTimes.Default;
        var at1201 = new DateTimeOffset(2026, 11, 28, 4, 1, 0, TimeSpan.Zero);
        var at2111 = new DateTimeOffset(2026, 11, 28, 13, 11, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 30, 0, TimeSpan.Zero), MonitoringRoundSettingsStore.MovedDeadline(at1201, "Asia/Shanghai", old, Changed));
        // An in-flight deadline at the former App evening round (21:11) is not moved: it ends on its own deadline.
        Assert.Null(MonitoringRoundSettingsStore.MovedDeadline(at2111, "Asia/Shanghai", old, Changed));
        // A later round pushes the deadline later on the same date.
        var later = new MonitoringRoundTimes(new TimeOnly(13, 0));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 5, 0, 0, TimeSpan.Zero), MonitoringRoundSettingsStore.MovedDeadline(at1201, "Asia/Shanghai", old, later));
        // Any other moment, an unchanged round or an unknown zone: not moved.
        Assert.Null(MonitoringRoundSettingsStore.MovedDeadline(at1201.AddMinutes(1), "Asia/Shanghai", old, Changed));
        Assert.Null(MonitoringRoundSettingsStore.MovedDeadline(at1201, "Asia/Shanghai", old, old));
        Assert.Null(MonitoringRoundSettingsStore.MovedDeadline(at1201, "Not/AZone", old, Changed));
        // The plan's zone decides the local date and time: 12:01 in UTC is not 12:01 in Shanghai.
        Assert.Null(MonitoringRoundSettingsStore.MovedDeadline(at1201, "UTC", old, Changed));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 30, 0, TimeSpan.Zero),
            MonitoringRoundSettingsStore.MovedDeadline(new DateTimeOffset(2026, 11, 28, 12, 1, 0, TimeSpan.Zero), "UTC", old, Changed));
    }
}
