using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// App 即时时隙的纯规则（11-27-app-first-cycle-now）：即时时隙键的识别、名义时刻、按平台锚点计算的首个周期截止时点。
/// 不需要数据库。
/// </summary>
public sealed class AppInstantSlotRulesTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");

    // 2026-11-27 is a Friday.
    private static readonly DateOnly Friday = new(2026, 11, 27);

    // An instant slot on Friday after both regular slot times, and one before 12:01.
    private static readonly DateTime FridayAfternoon = Friday.ToDateTime(new TimeOnly(15, 42, 5));
    private static readonly DateTime FridayEarly = Friday.ToDateTime(new TimeOnly(8, 0, 0));

    [Theory]
    [InlineData("20261127T154201", true)]
    [InlineData("20261127T120100", true)]
    [InlineData("20261127T156001", false)]
    [InlineData("20261127T1542", true)]
    [InlineData("20261127T0000", true)]
    [InlineData("20261127T0910", true)]
    [InlineData("20261127T1201", false)]
    [InlineData("20261127T0911", false)] // the morning slot before migration 080 (12-14-monitoring-round-1201): still a regular slot
    [InlineData("20261127T2111", false)] // the App evening plan's regular slot (11-30-monitoring-unified-frequency)
    [InlineData("20261127T2110", true)]
    [InlineData("20261127T211100", true)]
    [InlineData("20261127T091", false)]
    [InlineData("2026112T15420", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAWellFormedKeyOffThe1201And2111MinutesIsAnInstantSlot(string? key, bool expected)
        => Assert.Equal(expected, AppCycleRules.IsInstantSlotKey(key));

    [Fact]
    public void AnInstantKeyIsTheLocalSecondAndNeverEqualsARegularKey()
    {
        var key = AppCycleRules.InstantSlotKey(new DateTime(2026, 11, 27, 12, 1, 0));
        Assert.Equal("20261127T120100", key);
        Assert.NotEqual(AppCycleCalendar.SlotKey(Friday), key);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 7, 42, 5, TimeSpan.Zero), AppCycleRules.NominalUtc("20261127T154205", Shanghai));
    }

    [Fact]
    public void TheNominalMomentIsTheKeysLocalMinuteInThePlanZone()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 7, 42, 0, TimeSpan.Zero), AppCycleRules.NominalUtc("20261127T1542", Shanghai));
        // A regular key: its nominal moment is the moment its previous cycle ends (that cycle's deadline).
        Assert.Equal(AppCycleRules.DeadlineUtc("20261120T1201", Shanghai), AppCycleRules.NominalUtc("20261127T1201", Shanghai));
    }

    [Fact]
    public void ATargetAnchoredOnTheInstantDayRunsItsFirstCycleToTheSameWeekdayNextWeek()
        => Assert.Equal(AppCycleCalendar.SlotUtc(Friday.AddDays(7), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai));

    [Fact]
    public void ANewPromptOnAnExistingTargetIsCoveredUpToThatTargetsNextRegularSlot()
    {
        // Anchored on a Tuesday: the next regular slot after Friday is the coming Tuesday.
        var tuesday = new DateOnly(2026, 11, 10);
        Assert.Equal(AppCycleCalendar.SlotUtc(new DateOnly(2026, 12, 1), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, tuesday, Shanghai));
        // Anchored on a Saturday: tomorrow's regular slot; the instant cycle never runs past it.
        var saturday = new DateOnly(2026, 11, 14);
        Assert.Equal(AppCycleCalendar.SlotUtc(Friday.AddDays(1), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, saturday, Shanghai));
    }

    [Fact]
    public void AnAnchorInTheFutureIsItsOwnFirstRegularSlotAndNoAnchorMeansSevenDays()
    {
        // Anchors written before this change (enabling day + 1) are in the future on the enabling day.
        Assert.Equal(AppCycleCalendar.SlotUtc(Friday.AddDays(1), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday.AddDays(1), Shanghai));
        Assert.Equal(AppCycleCalendar.SlotUtc(Friday.AddDays(10), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday.AddDays(10), Shanghai));
        Assert.Equal(AppCycleCalendar.SlotUtc(Friday.AddDays(7), Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, null, Shanghai));
    }

    [Fact]
    public void ARegularCycleEndsExactlyAtTheNextRegularSlotSoItNeverCoversThatSlot()
    {
        // The coverage check is deadline > slot moment: equal means not covered, so steady weekly cycles are unchanged.
        var deadline = AppCycleRules.DeadlineUtc("20261120T1201", Shanghai);
        Assert.False(deadline > AppCycleRules.NominalUtc("20261127T1201", Shanghai));
        // An instant cycle started before 12:01 on its anchor day covers that day's regular slot.
        Assert.True(AppCycleRules.InstantDeadlineUtc(FridayEarly, Friday, Shanghai) > AppCycleRules.NominalUtc("20261127T1201", Shanghai));
        // ...and ends exactly at next week's regular slot.
        Assert.False(AppCycleRules.InstantDeadlineUtc(FridayEarly, Friday, Shanghai) > AppCycleRules.NominalUtc("20261204T1201", Shanghai));
    }

    // ---- Every frequency (11-30-monitoring-unified-frequency) ----

    private static DateTimeOffset At(DateOnly date, string time)
        => AppCycleRules.LocalToUtc(date.ToDateTime(TimeOnly.Parse(time, System.Globalization.CultureInfo.InvariantCulture)), Shanghai);

    [Fact]
    public void AnAfternoonInstantCycleRunsToTheNextDueSlotOfTheTargetsFrequencyOnALaterDate()
    {
        // Anchored on the instant day (a newly enabled target): the next due slot after that day.
        Assert.Equal(At(Friday.AddDays(1), "12:01"), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.Daily));
        // twice_daily: the same day's 21:11 is covered by the instant cycle too; it ends at the next morning's slot.
        Assert.Equal(At(Friday.AddDays(1), "12:01"), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.TwiceDaily));
        Assert.Equal(At(Friday.AddDays(2), "12:01"), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.EveryOtherDay));
        Assert.Equal(At(Friday.AddDays(3), "12:01"), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.EveryThreeDays));
        Assert.Equal(At(Friday.AddDays(7), "12:01"), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.Weekly));
        // The weekly default of the optional parameter is the historical result.
        Assert.Equal(AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai), AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday, Shanghai, MonitoringFrequency.Weekly));
        // every_three_days anchored two days earlier: due on the anchor + 3 = tomorrow.
        Assert.Equal(At(Friday.AddDays(1), "12:01"),
            AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday.AddDays(-2), Shanghai, MonitoringFrequency.EveryThreeDays));
    }

    [Theory]
    [InlineData("20261127T1201", "daily", "20261128T1201")]
    [InlineData("20261127T1201", "twice_daily", "20261127T2111")]
    [InlineData("20261127T2111", "twice_daily", "20261128T1201")]
    [InlineData("20261127T1201", "every_other_day", "20261129T1201")]
    [InlineData("20261127T1201", "every_three_days", "20261130T1201")]
    [InlineData("20261127T1201", "weekly", "20261204T1201")]
    public void ARegularSlotsDeadlineIsTheNextDueSlotOfTheTargetsFrequency(string key, string frequency, string next)
    {
        Assert.True(MonitoringFrequencyRules.TryParse(frequency, out var parsed));
        // Anchored on the slot day.
        Assert.Equal(AppCycleRules.NominalUtc(next, Shanghai), AppCycleRules.SlotDeadlineUtc(key, parsed, Friday, Shanghai));
        Assert.Equal(AppCycleRules.NominalUtc(next, Shanghai), AppCycleRules.NextDueUtc(parsed, Friday, AppCycleRules.SlotLocal(key), Shanghai));
    }

    [Fact]
    public void WeeklyRegularDeadlinesStayTheSlotPlusSevenDaysIncludingDaylightSaving()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        foreach (var (key, zone) in new[] { ("20261120T1201", Shanghai), ("20261026T1201", newYork), ("20000103T1201", Shanghai) })
        {
            var anchor = DateOnly.FromDateTime(AppCycleRules.SlotLocal(key)).AddDays(-14);
            Assert.Equal(AppCycleRules.DeadlineUtc(key, zone), AppCycleRules.SlotDeadlineUtc(key, MonitoringFrequency.Weekly, anchor, zone));
            // A platform whose target is no longer enabled reads as weekly without an anchor: slot + 7 days as well.
            Assert.Equal(AppCycleRules.DeadlineUtc(key, zone), AppCycleRules.SlotDeadlineUtc(key, MonitoringFrequency.Weekly, null, zone));
        }
        // Instant keys keep the date-based weekly deadline.
        Assert.Equal(AppCycleRules.InstantDeadlineUtc(FridayAfternoon, Friday.AddDays(-7), Shanghai),
            AppCycleRules.SlotDeadlineUtc("20261127T154205", MonitoringFrequency.Weekly, Friday.AddDays(-7), Shanghai));
    }

    [Fact]
    public void PreviousDueAndPatternSlotsWalkBackByTheFrequency()
    {
        var friday1201 = Friday.ToDateTime(new TimeOnly(12, 1));
        var friday2111 = Friday.ToDateTime(new TimeOnly(21, 11));
        Assert.Equal(friday2111, AppCycleRules.PreviousDueLocal(MonitoringFrequency.TwiceDaily, Friday, Friday.ToDateTime(new TimeOnly(23, 0))));
        Assert.Equal(friday1201, AppCycleRules.PreviousDueLocal(MonitoringFrequency.TwiceDaily, Friday, Friday.ToDateTime(new TimeOnly(21, 10))));
        Assert.Null(AppCycleRules.PreviousDueLocal(MonitoringFrequency.Daily, Friday, Friday.ToDateTime(new TimeOnly(9, 10))));
        Assert.Null(AppCycleRules.PreviousDueLocal(MonitoringFrequency.Daily, null, friday2111));
        Assert.Equal(friday1201.AddDays(-3), AppCycleRules.PreviousDueLocal(MonitoringFrequency.EveryThreeDays, Friday.AddDays(-9), friday1201.AddTicks(-1)));
        Assert.Equal(friday1201.AddDays(-1).Date.AddHours(21).AddMinutes(11), AppCycleRules.PreviousPatternLocal(MonitoringFrequency.TwiceDaily, friday1201));
        Assert.Equal(friday1201, AppCycleRules.PreviousPatternLocal(MonitoringFrequency.TwiceDaily, friday2111));
        Assert.Equal(friday1201.AddDays(-7), AppCycleRules.PreviousPatternLocal(MonitoringFrequency.Weekly, friday1201));
        Assert.Equal(friday1201.AddDays(-3), AppCycleRules.PreviousPatternLocal(MonitoringFrequency.EveryThreeDays, friday1201));
    }

    // ---- Instant slot deadline by time of day (same-date rule) ----

    // The date-based rule before the same-date fix: the next due slot on a later date than the instant slot.
    private static DateTimeOffset DateBasedDeadline(MonitoringFrequency frequency, DateOnly? anchor, DateTime instantLocal, TimeZoneInfo zone)
    {
        var date = DateOnly.FromDateTime(instantLocal);
        return AppCycleRules.NextDueUtc(frequency, anchor ?? date, date.ToDateTime(TimeOnly.MaxValue), zone);
    }

    public static TheoryData<string> OnlyMorningFrequencies => new() { "daily", "every_other_day", "every_three_days", "weekly" };

    [Theory]
    [MemberData(nameof(OnlyMorningFrequencies))]
    public void FrequenciesWithoutAnEveningSlotKeepTheDateBasedInstantDeadline(string frequency)
    {
        Assert.True(MonitoringFrequencyRules.TryParse(frequency, out var parsed));
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        TimeOnly[] times = [new(0, 0, 1), new(8, 0), new(12, 0, 59), new(12, 1, 0), new(12, 1, 1), new(15, 42, 5), new(21, 10, 59), new(21, 11, 0), new(23, 59, 59)];
        // Asia/Shanghai, plus a zone with daylight saving around its 2026-11-01 change.
        foreach (var (start, zone) in new[] { (Friday, Shanghai), (new DateOnly(2026, 10, 29), newYork) })
            for (var day = 0; day < 8; day++)
            {
                var date = start.AddDays(day);
                foreach (var time in times)
                {
                    var instant = date.ToDateTime(time);
                    foreach (DateOnly? anchor in new DateOnly?[] { null, date, date.AddDays(-1), date.AddDays(-2), date.AddDays(-5), date.AddDays(1), date.AddDays(10) })
                    {
                        var expected = DateBasedDeadline(parsed, anchor, instant, zone);
                        Assert.Equal(expected, AppCycleRules.InstantDeadlineUtc(instant, anchor, zone, parsed));
                        Assert.Equal(expected, AppCycleRules.SlotDeadlineUtc(AppCycleRules.InstantSlotKey(instant), parsed, anchor, zone));
                    }
                }
            }
    }

    [Theory]
    // Before 12:01: today's 12:01 is covered, the cycle ends at today's 21:11 (which collects).
    [InlineData("20261127T000001", "20261127T2111")]
    [InlineData("20261127T080000", "20261127T2111")]
    [InlineData("20261127T091059", "20261127T2111")]
    // From 12:01 to before 21:11: today's 21:11 is covered, the cycle ends at tomorrow's 12:01.
    [InlineData("20261127T120100", "20261128T1201")]
    [InlineData("20261127T154205", "20261128T1201")]
    [InlineData("20261127T211059", "20261128T1201")]
    // From 21:11: the next due slot is tomorrow's 12:01 itself.
    [InlineData("20261127T211100", "20261128T1201")]
    [InlineData("20261127T235959", "20261128T1201")]
    public void ATwiceDailyInstantSlotCoversOnlyTheNextSameDaySlot(string instantKey, string deadlineKey)
    {
        var expected = AppCycleRules.NominalUtc(deadlineKey, Shanghai);
        foreach (DateOnly? anchor in new DateOnly?[] { Friday, Friday.AddDays(-3), null })
        {
            Assert.Equal(expected, AppCycleRules.SlotDeadlineUtc(instantKey, MonitoringFrequency.TwiceDaily, anchor, Shanghai));
            Assert.Equal(expected, AppCycleRules.InstantDeadlineUtc(AppCycleRules.SlotLocal(instantKey), anchor, Shanghai, MonitoringFrequency.TwiceDaily));
        }
    }

    [Fact]
    public void AnEarlyTwiceDailyInstantSlotCoversTheMorningSlotButNotTheEveningSlot()
    {
        var deadline = AppCycleRules.SlotDeadlineUtc("20261127T080000", MonitoringFrequency.TwiceDaily, Friday, Shanghai);
        // Coverage is deadline > slot moment, bounded by the slot's own deadline (AppCollectionStore.CoverBoundFunc).
        var morningBound = AppCycleRules.SlotDeadlineUtc("20261127T1201", MonitoringFrequency.TwiceDaily, Friday, Shanghai);
        Assert.True(deadline > AppCycleRules.NominalUtc("20261127T1201", Shanghai) && deadline <= morningBound);
        Assert.False(deadline > AppCycleRules.NominalUtc("20261127T2111", Shanghai));
        // The status query's instant cycle start: one twice_daily period before the deadline, today's 12:01.
        Assert.Equal(Friday.ToDateTime(AppCycleRules.MorningSlotTime), AppCycleRules.PreviousPatternLocal(MonitoringFrequency.TwiceDaily,
            AppCycleRules.InstantDeadlineLocal(MonitoringFrequency.TwiceDaily, Friday, AppCycleRules.SlotLocal("20261127T080000"))));
    }

    [Fact]
    public void ATwiceDailyInstantSlotWithAFutureAnchorRunsToTheAnchorsFirstSlot()
    {
        // Anchor tomorrow: nothing is due today, the first due slot (tomorrow 12:01) is the deadline whatever the time of day.
        foreach (var key in new[] { "20261127T080000", "20261127T154205" })
            Assert.Equal(AppCycleRules.NominalUtc("20261128T1201", Shanghai),
                AppCycleRules.SlotDeadlineUtc(key, MonitoringFrequency.TwiceDaily, Friday.AddDays(1), Shanghai));
    }

    // 12-02-app-not-sent-retry-and-coverage R3: the creation floor of a covering task is the bound moved back two periods, so
    // every task of the current cycle (an instant slot ends at most one period after its next due slot) is at or after it, and
    // a task left by an earlier cycle under another frequency is before it.
    [Theory]
    [InlineData(MonitoringFrequency.Daily, "20261203T1201", "20261201T1201")]
    [InlineData(MonitoringFrequency.EveryOtherDay, "20261203T1201", "20261129T1201")]
    [InlineData(MonitoringFrequency.EveryThreeDays, "20261203T1201", "20261127T1201")]
    [InlineData(MonitoringFrequency.TwiceDaily, "20261203T1201", "20261202T1201")]
    [InlineData(MonitoringFrequency.TwiceDaily, "20261203T2111", "20261202T2111")]
    [InlineData(MonitoringFrequency.Weekly, "20261203T1201", "20261119T1201")]
    public void TheCoverCreationFloorIsTwoPeriodsBeforeTheBound(MonitoringFrequency frequency, string bound, string floor)
        => Assert.Equal(AppCycleRules.NominalUtc(floor, Shanghai),
            AppCycleRules.CoverCreatedFromUtc(frequency, AppCycleRules.NominalUtc(bound, Shanghai), Shanghai));

    // Every task of the current cycle is at or after the floor: an instant slot at 08:00 whose deadline is the bound (the
    // same-day rule pushes it one period past the 12:01 slot) and the regular slot one period before the bound.
    [Theory]
    [InlineData(MonitoringFrequency.Daily)]
    [InlineData(MonitoringFrequency.TwiceDaily)]
    [InlineData(MonitoringFrequency.EveryOtherDay)]
    [InlineData(MonitoringFrequency.EveryThreeDays)]
    public void AnEarlyInstantSlotOfTheCurrentCycleIsNotBeforeTheFloor(MonitoringFrequency frequency)
    {
        var instant = Friday.ToDateTime(new TimeOnly(8, 0));
        var bound = AppCycleRules.InstantDeadlineUtc(instant, Friday, Shanghai, frequency);
        Assert.True(AppCycleRules.LocalToUtc(instant, Shanghai) >= AppCycleRules.CoverCreatedFromUtc(frequency, bound, Shanghai));
    }
}
