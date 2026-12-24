using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>采集频率：三档（1天1次 / 3天1次 / 1周1次）的每周次数、旧存储值映射与时隙到期判定（每天一轮，默认 12:01）。</summary>
public sealed class MonitoringFrequencyTests
{
    private static DateOnly D(string value) => DateOnly.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    private static bool Main(MonitoringFrequency f, string? anchor, string slot)
        => MonitoringFrequencyRules.IsDue(f, anchor is null ? null : D(anchor), D(slot), MonitoringSlotKind.Main);

    [Fact]
    public void WeeklyRunsMatchTheEstimateTable()
    {
        Assert.Equal(7m, MonitoringFrequencyRules.WeeklyRuns(MonitoringFrequency.Daily));
        Assert.Equal(7m / 3m, MonitoringFrequencyRules.WeeklyRuns(MonitoringFrequency.EveryThreeDays));
        Assert.Equal(1m, MonitoringFrequencyRules.WeeklyRuns(MonitoringFrequency.Weekly));
    }

    [Fact]
    public void ThreeFrequenciesInDisplayOrder()
    {
        Assert.Equal([MonitoringFrequency.Daily, MonitoringFrequency.EveryThreeDays, MonitoringFrequency.Weekly], MonitoringFrequencyRules.All);
        // Every defined member is listed exactly once (All drives validation messages, the anchor SQL and the UI order).
        Assert.Equal(Enum.GetValues<MonitoringFrequency>().Order(), MonitoringFrequencyRules.All.Order());
        // The removed members keep their numbers free: a numeric 1 or 2 is not read as another frequency.
        Assert.Equal((0, 3, 4), ((int)MonitoringFrequency.Daily, (int)MonitoringFrequency.EveryThreeDays, (int)MonitoringFrequency.Weekly));
        Assert.False(Enum.IsDefined((MonitoringFrequency)1));
        Assert.False(Enum.IsDefined((MonitoringFrequency)2));
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Assert.Equal("[\"daily\",\"every_three_days\",\"weekly\"]", System.Text.Json.JsonSerializer.Serialize(MonitoringFrequencyRules.All, json));
        Assert.Equal(MonitoringFrequency.EveryThreeDays,
            System.Text.Json.JsonSerializer.Deserialize<MonitoringFrequency>("\"every_three_days\"", json));
    }

    [Theory]
    [InlineData("twice_daily")]
    [InlineData("every_other_day")]
    [InlineData("hourly")]
    public void RetiredFrequenciesAreRejectedOnTheWireLikeAnyUnknownValue(string value)
    {
        // The request DTOs bind frequency through the JSON enum converter (generic model-binding 400 in ASP.NET Core).
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<MonitoringFrequency>($"\"{value}\"", json));
    }

    [Fact]
    public void AnchoredFrequenciesAreEveryThreeDaysAndWeekly()
    {
        Assert.Equal([MonitoringFrequency.EveryThreeDays, MonitoringFrequency.Weekly],
            MonitoringFrequencyRules.All.Where(MonitoringFrequencyRules.IsAnchored));
        // The upsert SQL takes its anchor-move list from the same rule.
        Assert.Equal("'every_three_days', 'weekly'", Jogeoai.Infrastructure.ManagementStore.AnchoredFrequenciesSql);
        // A stored legacy value compares as what it reads as, so re-saving it before 088 never moves the anchor.
        Assert.Equal("CASE frequency WHEN 'twice_daily' THEN 'daily' WHEN 'every_other_day' THEN 'every_three_days' ELSE frequency END",
            Jogeoai.Infrastructure.ManagementStore.CurrentFrequencySql("frequency"));
    }

    [Theory]
    [InlineData(MonitoringFrequency.Daily, "daily")]
    [InlineData(MonitoringFrequency.EveryThreeDays, "every_three_days")]
    [InlineData(MonitoringFrequency.Weekly, "weekly")]
    public void StorageStringsRoundTrip(MonitoringFrequency frequency, string value)
    {
        Assert.Equal(value, MonitoringFrequencyRules.ToStorage(frequency));
        Assert.True(MonitoringFrequencyRules.TryParse($" {value.ToUpperInvariant()} ", out var parsed));
        Assert.Equal(frequency, parsed);
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Assert.Equal($"\"{value}\"", System.Text.Json.JsonSerializer.Serialize(frequency, json));
    }

    [Theory]
    [InlineData("twice_daily", MonitoringFrequency.Daily)]
    [InlineData(" TWICE_DAILY ", MonitoringFrequency.Daily)]
    [InlineData("every_other_day", MonitoringFrequency.EveryThreeDays)]
    [InlineData("Every_Other_Day", MonitoringFrequency.EveryThreeDays)]
    public void RetiredStorageValuesReadAsTheirReplacement(string value, MonitoringFrequency expected)
    {
        // S5: twice_daily → daily, every_other_day → every_three_days (never the caller's daily / weekly fallback).
        Assert.True(MonitoringFrequencyRules.TryParse(value, out var parsed));
        Assert.Equal(expected, parsed);
        Assert.NotEqual(value.Trim().ToLowerInvariant(), MonitoringFrequencyRules.ToStorage(parsed));
    }

    [Fact]
    public void ToStorageNeverEmitsARetiredValue()
    {
        foreach (var frequency in Enum.GetValues<MonitoringFrequency>())
            Assert.Contains(MonitoringFrequencyRules.ToStorage(frequency), new[] { "daily", "every_three_days", "weekly" });
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.ToStorage((MonitoringFrequency)1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.WeeklyRuns((MonitoringFrequency)2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hourly")]
    [InlineData("every_3_days")]
    public void UnknownFrequenciesDoNotParse(string? value) => Assert.False(MonitoringFrequencyRules.TryParse(value, out _));

    [Fact]
    public void DailyIsDueEveryMainSlotRegardlessOfAnchor()
    {
        Assert.True(Main(MonitoringFrequency.Daily, null, "2026-11-09"));
        Assert.True(Main(MonitoringFrequency.Daily, "2026-11-09", "2026-11-10"));
        Assert.True(Main(MonitoringFrequency.Daily, "2026-11-09", "2026-11-08")); // anchor is irrelevant
    }

    [Theory]
    [InlineData("2026-11-09", "2026-11-09", true)]  // anchor day
    [InlineData("2026-11-09", "2026-11-10", false)]
    [InlineData("2026-11-09", "2026-11-11", false)]
    [InlineData("2026-11-09", "2026-11-12", true)]
    [InlineData("2026-11-09", "2026-11-15", true)]
    [InlineData("2026-11-09", "2026-11-16", false)] // a week later is not on the 3-day grid
    [InlineData("2026-11-29", "2026-12-02", true)]  // cross-month (30-day November)
    [InlineData("2026-11-29", "2026-12-01", false)]
    [InlineData("2026-12-30", "2027-01-02", true)]  // cross-year
    [InlineData("2026-12-30", "2027-01-01", false)]
    [InlineData("2028-02-27", "2028-03-01", true)]  // leap day counts as a day
    [InlineData("2027-02-27", "2027-03-02", true)]  // no leap day
    [InlineData("2027-02-27", "2027-03-01", false)]
    [InlineData("2026-11-09", "2026-11-06", false)] // before anchor, even on a multiple of three
    [InlineData("2026-11-09", "2026-11-08", false)]
    public void EveryThreeDaysCountsThreeDaysFromTheAnchor(string anchor, string slot, bool due)
        => Assert.Equal(due, Main(MonitoringFrequency.EveryThreeDays, anchor, slot));

    [Theory]
    [InlineData("2026-11-09", "2026-11-09", true)]  // anchor day (Monday)
    [InlineData("2026-11-09", "2026-11-16", true)]
    [InlineData("2026-11-09", "2026-11-10", false)]
    [InlineData("2026-11-09", "2026-11-15", false)]
    [InlineData("2026-11-26", "2026-12-03", true)]  // cross-month Thursday
    [InlineData("2026-12-28", "2027-01-04", true)]  // cross-year Monday
    [InlineData("2026-12-28", "2027-01-03", false)]
    [InlineData("2026-11-09", "2026-11-02", false)] // same weekday before the anchor
    public void WeeklyAlignsToTheAnchorWeekday(string anchor, string slot, bool due)
        => Assert.Equal(due, Main(MonitoringFrequency.Weekly, anchor, slot));

    [Fact]
    public void NullAnchorBehavesLikeDaily()
    {
        foreach (var slot in new[] { "2026-11-09", "2026-11-10", "2026-11-11" })
        {
            Assert.True(Main(MonitoringFrequency.EveryThreeDays, null, slot));
            Assert.True(Main(MonitoringFrequency.Weekly, null, slot));
        }
    }

    [Fact]
    public void WeeklyHitsOneSeventhOfAFortnightAndEveryThreeDaysSevenTimesInThreeWeeks()
    {
        var anchor = D("2026-11-09");
        var days = Enumerable.Range(0, 14).Select(anchor.AddDays).ToArray();
        Assert.Equal(14, days.Count(d => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Daily, anchor, d, MonitoringSlotKind.Main)));
        Assert.Equal(2, days.Count(d => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Weekly, anchor, d, MonitoringSlotKind.Main)));
        // Three weeks from the anchor: every_three_days runs 7 times, i.e. 7/3 a week (its WeeklyRuns).
        var threeWeeks = Enumerable.Range(0, 21).Select(anchor.AddDays).ToArray();
        var hits = threeWeeks.Where(d => MonitoringFrequencyRules.IsDue(MonitoringFrequency.EveryThreeDays, anchor, d, MonitoringSlotKind.Main)).ToArray();
        Assert.Equal(Enumerable.Range(0, 7).Select(i => anchor.AddDays(3 * i)), hits);
        Assert.Equal(7m, Math.Round(MonitoringFrequencyRules.WeeklyRuns(MonitoringFrequency.EveryThreeDays) * 3, 10));
    }

    [Fact]
    public void ScheduleConstantsAreFixed()
    {
        Assert.Equal("jogeoai:auto-prompt-monitoring:v1", PromptMonitoringIdentity.ScheduleName);
        // The retired night plan keeps its reserved name (historical slots, same-day dedup, name protection).
        Assert.Equal("jogeoai:auto-prompt-monitoring:night:v1", PromptMonitoringIdentity.NightScheduleName);
        // The round time is a setting (migration 087); the default stays 12:01.
        Assert.Equal(new TimeOnly(12, 1), MonitoringRoundTimes.Default.Main);
    }

    // ---- App slot (12:01; 11-16-app-channel-monitoring-api, every frequency since 11-30-monitoring-unified-frequency) ----

    private static bool App(MonitoringFrequency f, string? anchor, string slot)
        => MonitoringFrequencyRules.IsDue(f, anchor is null ? null : D(anchor), D(slot), MonitoringSlotKind.App);

    [Theory]
    [InlineData("2026-11-18", "2026-11-18", true)]  // anchor day (Wednesday)
    [InlineData("2026-11-18", "2026-11-17", false)] // the day before
    [InlineData("2026-11-18", "2026-11-25", true)]  // 7 days later
    [InlineData("2026-11-18", "2026-12-02", true)]  // 14 days later, cross-month
    [InlineData("2026-11-18", "2026-11-19", false)] // a different weekday
    [InlineData("2026-11-18", "2026-11-21", false)]
    [InlineData("2026-11-18", "2026-11-24", false)] // 6 days later
    [InlineData("2026-11-18", "2026-11-26", false)] // 8 days later
    [InlineData("2026-11-18", "2026-11-11", false)] // same weekday before the anchor
    [InlineData("2026-12-30", "2027-01-06", true)]  // cross-year Wednesday
    [InlineData("2026-12-30", "2027-01-05", false)]
    public void AppSlotIsDueWeeklyOnTheAnchorWeekdayFromTheAnchor(string anchor, string slot, bool due)
        => Assert.Equal(due, App(MonitoringFrequency.Weekly, anchor, slot));

    [Fact]
    public void AppSlotWithoutAnAnchorIsNeverDue()
    {
        foreach (var frequency in MonitoringFrequencyRules.All)
            foreach (var slot in new[] { "2026-11-17", "2026-11-18", "2026-11-25" })
                Assert.False(App(frequency, null, slot));
        // Unlike the main slot, where a null anchor behaves like daily.
        Assert.True(Main(MonitoringFrequency.Weekly, null, "2026-11-18"));
    }

    [Fact]
    public void AppSlotIsDueByEachFrequencyFromTheAnchor()
    {
        var anchor = D("2026-11-18");
        foreach (var day in Enumerable.Range(-7, 28).Select(anchor.AddDays))
            foreach (var frequency in MonitoringFrequencyRules.All)
            {
                var expected = day >= anchor && frequency switch
                {
                    MonitoringFrequency.Daily => true,
                    MonitoringFrequency.EveryThreeDays => (day.DayNumber - anchor.DayNumber) % 3 == 0,
                    MonitoringFrequency.Weekly => day.DayOfWeek == anchor.DayOfWeek,
                    _ => throw new InvalidOperationException($"no restatement for {frequency}"),
                };
                Assert.Equal(expected, MonitoringFrequencyRules.IsDue(frequency, anchor, day, MonitoringSlotKind.App));
            }
    }

    [Theory]
    [InlineData("2026-11-18", "2026-11-18", true)]
    [InlineData("2026-11-18", "2026-11-19", false)]
    [InlineData("2026-11-18", "2026-11-20", false)]
    [InlineData("2026-11-18", "2026-11-21", true)]
    [InlineData("2026-11-18", "2026-11-24", true)]
    [InlineData("2026-11-18", "2026-11-15", false)] // a multiple of 3 before the anchor
    [InlineData("2026-12-30", "2027-01-02", true)]  // cross-year
    public void AppSlotEveryThreeDaysCountsFromTheAnchor(string anchor, string slot, bool due)
        => Assert.Equal(due, App(MonitoringFrequency.EveryThreeDays, anchor, slot));

    [Fact]
    public void AppSlotDailyIsDueEveryDayFromTheAnchor()
    {
        var anchor = D("2026-11-18");
        var days = Enumerable.Range(-3, 10).Select(anchor.AddDays).ToArray();
        Assert.Equal(days.Where(d => d >= anchor), days.Where(d => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Daily, anchor, d, MonitoringSlotKind.App)));
    }

    [Fact]
    public void AppSlotHitsOncePerWeek()
    {
        var anchor = D("2026-11-18");
        var days = Enumerable.Range(-7, 28).Select(anchor.AddDays).ToArray();
        Assert.Equal([anchor, anchor.AddDays(7), anchor.AddDays(14)],
            days.Where(d => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Weekly, anchor, d, MonitoringSlotKind.App)));
    }

    [Fact]
    public void MainSlotRulesRestated()
    {
        // Independent restatement of the documented main rules over a fortnight around the anchor.
        var anchor = D("2026-11-18");
        foreach (var day in Enumerable.Range(-7, 21).Select(anchor.AddDays))
            foreach (var frequency in MonitoringFrequencyRules.All)
            {
                var main = frequency switch
                {
                    MonitoringFrequency.Daily => true,
                    MonitoringFrequency.EveryThreeDays => day >= anchor && (day.DayNumber - anchor.DayNumber) % 3 == 0,
                    MonitoringFrequency.Weekly => day >= anchor && day.DayOfWeek == anchor.DayOfWeek,
                    _ => throw new InvalidOperationException($"no restatement for {frequency}"),
                };
                Assert.Equal(main, MonitoringFrequencyRules.IsDue(frequency, anchor, day, MonitoringSlotKind.Main));
                Assert.True(MonitoringFrequencyRules.IsDue(frequency, null, day, MonitoringSlotKind.Main));
            }
        // Undefined values are rejected, including the numbers of the removed night (1) and App evening (3) kinds.
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Weekly, anchor, anchor, (MonitoringSlotKind)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Daily, anchor, anchor, (MonitoringSlotKind)1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.IsDue(MonitoringFrequency.Daily, anchor, anchor, (MonitoringSlotKind)3));
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.IsDue((MonitoringFrequency)99, anchor, anchor, MonitoringSlotKind.App));
        Assert.Throws<ArgumentOutOfRangeException>(() => MonitoringFrequencyRules.IsDue((MonitoringFrequency)1, anchor, anchor, MonitoringSlotKind.Main));
    }

    [Fact]
    public void AppScheduleConstantsAreFixedAndStayOutOfTheMainAndNightHelpers()
    {
        Assert.Equal("jogeoai:auto-prompt-monitoring:app:v1", PromptMonitoringIdentity.AppScheduleName);
        Assert.Equal(new TimeOnly(12, 1), MonitoringRoundTimes.Default.For(PromptMonitoringIdentity.AppScheduleName));
        Assert.True(PromptMonitoringIdentity.IsAppSchedule(PromptMonitoringIdentity.AppScheduleName));
        foreach (var name in new[] { PromptMonitoringIdentity.ScheduleName, PromptMonitoringIdentity.NightScheduleName, null, "",
                     "JOGEOAI:AUTO-PROMPT-MONITORING:APP:V1", " jogeoai:auto-prompt-monitoring:app:v1", "weekly report" })
            Assert.False(PromptMonitoringIdentity.IsAppSchedule(name));
        // The App plan has its own slot path: the existing helpers must keep treating its name like any non-automatic plan.
        Assert.Null(PromptMonitoringIdentity.SlotKind(PromptMonitoringIdentity.AppScheduleName));
        Assert.False(PromptMonitoringIdentity.IsAutomaticSchedule(PromptMonitoringIdentity.AppScheduleName));
        Assert.Equal(MonitoringSlotKind.Main, PromptMonitoringIdentity.SlotKind(PromptMonitoringIdentity.ScheduleName));
        Assert.True(PromptMonitoringIdentity.IsAutomaticSchedule(PromptMonitoringIdentity.ScheduleName));
        // Main and App keep their numbers and wire names; the night (1) and App evening (3) kinds are gone.
        Assert.Equal((0, 2), ((int)MonitoringSlotKind.Main, (int)MonitoringSlotKind.App));
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Assert.Equal("[\"main\",\"app\"]", System.Text.Json.JsonSerializer.Serialize(Enum.GetValues<MonitoringSlotKind>(), json));
    }

    [Fact]
    public void RetiredScheduleNamesStayReservedButHaveNoSlotKindAndNoRoundTime()
    {
        Assert.Equal("jogeoai:auto-prompt-monitoring:app-evening:v1", PromptMonitoringIdentity.AppEveningScheduleName);
        Assert.Equal([PromptMonitoringIdentity.NightScheduleName, PromptMonitoringIdentity.AppEveningScheduleName],
            PromptMonitoringIdentity.RetiredScheduleNames);
        Assert.Equal([PromptMonitoringIdentity.ScheduleName, PromptMonitoringIdentity.NightScheduleName, PromptMonitoringIdentity.AppScheduleName,
            PromptMonitoringIdentity.AppEveningScheduleName, PromptMonitoringIdentity.WebScheduleName, PromptMonitoringIdentity.DomesticScheduleName],
            PromptMonitoringIdentity.ReservedScheduleNames);
        foreach (var name in PromptMonitoringIdentity.RetiredScheduleNames)
        {
            Assert.True(PromptMonitoringIdentity.IsRetiredSchedule(name));
            Assert.Null(PromptMonitoringIdentity.SlotKind(name));
            Assert.Null(PromptMonitoringIdentity.AppSlotKind(name));
            Assert.False(PromptMonitoringIdentity.IsAutomaticSchedule(name));
            Assert.Null(MonitoringRoundTimes.Default.For(name));
            Assert.True(PromptMonitoringIdentity.IsReservedScheduleName(name.ToUpperInvariant()));
        }
        foreach (var name in new[] { PromptMonitoringIdentity.ScheduleName, PromptMonitoringIdentity.AppScheduleName, null, "", "weekly report",
                     "JOGEOAI:AUTO-PROMPT-MONITORING:NIGHT:V1" })
            Assert.False(PromptMonitoringIdentity.IsRetiredSchedule(name));
        // Slots made before the retirement still end on their old path: the night slot as a monitoring run, the evening slot on the App path.
        Assert.True(PromptMonitoringIdentity.IsMonitoringRunPlan(PromptMonitoringIdentity.NightScheduleName));
        Assert.True(PromptMonitoringIdentity.IsMonitoringRunPlan(PromptMonitoringIdentity.ScheduleName));
        Assert.False(PromptMonitoringIdentity.IsMonitoringRunPlan(PromptMonitoringIdentity.AppScheduleName));
        Assert.True(PromptMonitoringIdentity.IsAppChannelPlan(PromptMonitoringIdentity.AppEveningScheduleName));
        Assert.True(PromptMonitoringIdentity.IsAppChannelPlan(PromptMonitoringIdentity.AppScheduleName));
        Assert.False(PromptMonitoringIdentity.IsAppChannelPlan(PromptMonitoringIdentity.NightScheduleName));
        Assert.False(PromptMonitoringIdentity.IsAppSchedule(PromptMonitoringIdentity.AppEveningScheduleName));
    }
}
