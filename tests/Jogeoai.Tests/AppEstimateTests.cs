using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// implement 8.1 / design 6.5（无库）：App 平台容量的公式与边界、按排队顺序的份额，以及 App 周期日历。
/// 预估的渠道分项随平台级契约取消（12-23-domestic-channel-unify design §9.3），平台级预估见 PlatformConfigTests。
/// </summary>
public sealed class AppEstimateTests
{
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly DateOnly Monday = new(2026, 11, 9);
    // 2026-11-09 08:00 Asia/Shanghai.
    private static readonly DateTimeOffset BeforeMain = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);

    // A week of one device: 604 800 seconds. taskSeconds × samples are the successful task durations of the platform.
    private const decimal OneDevice = AppCapacityRules.DeviceSecondsPerWeek;

    private static AppPlatformCapacityInput Input(string platform = "doubao", int bindings = 0, bool available = true, int platformInterval = 30,
        int? platformCap = null, decimal? deviceSeconds = null, double taskSeconds = 0, int samples = 0, long demand = 0)
        => new(platform, available, Enumerable.Range(0, bindings).Select(_ => new AppBindingRate(300)).ToArray(), platformInterval, platformCap,
            deviceSeconds ?? OneDevice * bindings, Enumerable.Repeat(taskSeconds, samples).ToArray(), demand);

    private static AppPoolBinding Binding(string node, string device, string platform, bool active = true, bool nodeActive = true)
        => new(node, device, platform, 300, null, active, nodeActive);

    private static AppPlatformCapacity Capacity(string platform, IEnumerable<AppPoolBinding> bindings, double taskSeconds, int samples = 20)
        => AppCapacityRules.Compute(AppCapacityRules.Inputs([platform], bindings, new Dictionary<string, (int, int?)>(),
            bindings.Select(b => b.Platform).ToHashSet(), new Dictionary<string, IReadOnlyList<double>> { [platform] = Enumerable.Repeat(taskSeconds, samples).ToArray() },
            new Dictionary<string, long>())[0]);

    // ---- design 6.5: the capacity formula and its edges ----

    [Fact]
    public void WithoutABindingThereIsNoCapacityAndTheWholeDemandIsExpectedUncollected()
    {
        var capacity = AppCapacityRules.Compute(Input(demand: 48));
        Assert.Equal(new AppPlatformCapacity("doubao", true, 0, 0, null, 0, 48, 48), capacity);
        // A measurement does not create capacity without a binding: the smaller of the two is taken.
        Assert.Equal(0, AppCapacityRules.Compute(Input(deviceSeconds: OneDevice, taskSeconds: 60, samples: 20, demand: 48)).WeeklyCapacity);
    }

    [Fact]
    public void DeviceTimeDeterminesCapacityRegardlessOfLegacyBindingAndPlatformLimits()
    {
        var one = AppCapacityRules.Compute(Input(bindings: 1, demand: 48));
        Assert.Equal((1, 6048L, (long?)null, 6048L, 48L, 0L),
            (one.ActiveBindings, one.RateLimitWeekly, one.MeasuredWeekly, one.WeeklyCapacity, one.WeeklyDemand, one.ExpectedUncollected));
        Assert.Equal(12096, AppCapacityRules.Compute(Input(bindings: 2, platformCap: 1)).WeeklyCapacity);
        Assert.Equal(6048, AppCapacityRules.Compute(Input(bindings: 11, deviceSeconds: OneDevice, platformInterval: 9999)).RateLimitWeekly);
    }

    [Fact]
    public void FewerThanTwentyTaskDurationsAreNotUsed()
    {
        foreach (var samples in new[] { 0, 1, 19 })
        {
            var capacity = AppCapacityRules.Compute(Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 8640, samples: samples, demand: 100));
            Assert.Equal(((long?)null, 6048L, 0L, samples), (capacity.MeasuredWeekly, capacity.WeeklyCapacity, capacity.ExpectedUncollected,
                capacity.TaskDurationSamples));
        }
        // The median is reported even below 20 samples; from 20 samples on it is used (604 800 / 8640 = 70).
        Assert.Equal(8640d, AppCapacityRules.Compute(Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 8640, samples: 19)).MedianTaskSeconds);
        Assert.Equal(70, AppCapacityRules.Compute(Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 8640, samples: 20)).MeasuredWeekly);
        // Durations that are not positive are not samples.
        Assert.Null(AppCapacityRules.MeasuredWeekly(OneDevice, [.. Enumerable.Repeat(60d, 19), 0d, -5d]));
        // The median of an even count is the mean of the middle two; the order of the samples does not matter.
        Assert.Equal(25d, AppCapacityRules.Median([40, 10, 30, 20]));
        Assert.Equal(20d, AppCapacityRules.Median([30, 10, 20]));
        Assert.Null(AppCapacityRules.Median([]));
        // ⌊604 800 / 7⌋ = 86 400: rounded down.
        Assert.Equal(86400, AppCapacityRules.MeasuredWeekly(OneDevice, [.. Enumerable.Repeat(7d, 20)]));
        Assert.Equal(86399, AppCapacityRules.MeasuredWeekly(OneDevice, [.. Enumerable.Repeat(7.00001d, 20)]));
    }

    [Fact]
    public void DeviceTimeIsAWeekPerDeviceSplitEquallyOverItsPlatforms()
    {
        // One device on one platform: the whole week. 604 800 s / 60 s = 10 080 measured; the rate limit (2016) is smaller.
        var one = Capacity("doubao", [Binding("node-a", "AVD_1", "doubao")], 60);
        Assert.Equal((6048L, (long?)10080L, 6048L, 60d, 20), (one.RateLimitWeekly, one.MeasuredWeekly, one.WeeklyCapacity, one.MedianTaskSeconds!.Value,
            one.TaskDurationSamples));
        // One device shared by three platforms: a third of the week each (201 600 s); 201 600 / 60 = 3360 on doubao.
        AppPoolBinding[] shared = [Binding("node-a", "AVD_1", "doubao"), Binding("node-a", "AVD_1", "kimi"), Binding("node-a", "AVD_1", "qwen")];
        Assert.Equal(new Dictionary<string, decimal> { ["doubao"] = 201600m, ["kimi"] = 201600m, ["qwen"] = 201600m },
            AppCapacityRules.DeviceSecondsByPlatform(shared));
        Assert.Equal(3360, Capacity("doubao", shared, 60).MeasuredWeekly);
        // Two devices on one platform (the same device name on two nodes is two devices): two weeks.
        AppPoolBinding[] two = [Binding("node-a", "AVD_1", "doubao"), Binding("node-b", "AVD_1", "doubao")];
        Assert.Equal(1209600m, AppCapacityRules.DeviceSecondsByPlatform(two)["doubao"]);
        Assert.Equal(20160, Capacity("doubao", two, 60).MeasuredWeekly);
        // A device whose other binding is stopped gives this platform its whole week.
        Assert.Equal(604800m, AppCapacityRules.DeviceSecondsByPlatform([Binding("node-a", "AVD_1", "doubao"), Binding("node-a", "AVD_1", "kimi", active: false)])["doubao"]);
    }

    [Fact]
    public void BindingsOnADisabledNodeCountForNeitherTheRateLimitNorTheDeviceTime()
    {
        AppPoolBinding[] bindings = [Binding("node-a", "AVD_1", "doubao"), Binding("node-off", "AVD_2", "doubao", nodeActive: false),
            Binding("node-off", "AVD_2", "kimi", nodeActive: false)];
        var capacity = Capacity("doubao", bindings, 60);
        Assert.Equal((1, 6048L, (long?)10080L), (capacity.ActiveBindings, capacity.RateLimitWeekly, capacity.MeasuredWeekly));
        Assert.False(AppCapacityRules.DeviceSecondsByPlatform(bindings).ContainsKey("kimi"));
        var off = Capacity("kimi", bindings, 60);
        Assert.Equal((0, 0L, (long?)0L, 0L), (off.ActiveBindings, off.RateLimitWeekly, off.MeasuredWeekly, off.WeeklyCapacity));
        // A missing legacy gate has no platform interval or daily cap.
        var defaults = AppCapacityRules.Inputs(["doubao"], bindings, new Dictionary<string, (int, int?)>(), new HashSet<string>(),
            new Dictionary<string, IReadOnlyList<double>>(), new Dictionary<string, long>())[0];
        Assert.Equal((0, (int?)null, false), (defaults.PlatformIntervalSeconds, defaults.PlatformDailyCap, defaults.Available));
    }

    [Fact]
    public void AMeasurementBelowTheRateLimitIsTheCapacityAndOneAboveItIsNot()
    {
        // One device, 2.4 hours a task: 70 a week measured, 288 a day allowed — the devices are the bottleneck.
        var below = AppCapacityRules.Compute(Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 8640, samples: 20, demand: 100));
        Assert.Equal((6048L, (long?)70L, 70L, 100L, 30L),
            (below.RateLimitWeekly, below.MeasuredWeekly, below.WeeklyCapacity, below.WeeklyDemand, below.ExpectedUncollected));
        var above = AppCapacityRules.Compute(Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 60, samples: 20));
        Assert.Equal((10080L, 6048L), (above.MeasuredWeekly!.Value, above.WeeklyCapacity));
    }

    [Fact]
    public void AnUnavailablePlatformHasNoCapacity()
    {
        var capacity = AppCapacityRules.Compute(Input(bindings: 2, available: false, demand: 5));
        Assert.Equal((false, 0L, 0L, 5L), (capacity.Available, capacity.RateLimitWeekly, capacity.WeeklyCapacity, capacity.ExpectedUncollected));
    }

    [Fact]
    public void CapacityIsSharedInQueueOrderSoALargeBrandOnlyWaitsWithItsOwnTail()
    {
        Assert.Equal([3L, 5L], AppCapacityRules.AllocateByFairRank([3, 5], 100));
        Assert.Equal([0L, 0L], AppCapacityRules.AllocateByFairRank([3, 5], 0));
        // 14 a week for 10 + 10 + 2: the small brand complete, the large ones their first six prompts each.
        Assert.Equal([6L, 6L, 2L], AppCapacityRules.AllocateByFairRank([10, 10, 2], 14));
        // 14 a week for three brands of 10: ranks 1–4 of every brand (12); who gets the two checks of rank 5 depends on creation
        // times, so they are not counted for anyone.
        Assert.Equal([4L, 4L, 4L], AppCapacityRules.AllocateByFairRank([10, 10, 10], 14));
        Assert.Equal([0L, 6L], AppCapacityRules.AllocateByFairRank([-1, 6], 6));

        // One brand's share: the other brands' demand plus the brand's own (the draft in an estimate).
        var input = Input(bindings: 1, deviceSeconds: OneDevice, taskSeconds: 43200, samples: 20, demand: 999);
        var share = AppCapacityRules.ForBrand(input, [10, 10], 10);
        Assert.Equal((14L, 30L, 16L, 4L), (share.Capacity.WeeklyCapacity, share.Capacity.WeeklyDemand, share.Capacity.ExpectedUncollected, share.Scheduled));
        Assert.Equal(2, AppCapacityRules.ForBrand(input, [10, 10], 2).Scheduled);
        Assert.Equal(0, AppCapacityRules.ForBrand(input with { Available = false }, [], 2).Scheduled);
    }

    // ---- the App cycle calendar ----

    [Fact]
    public void TheCycleCalendarFollowsTheAnchorAndTheTwelveOhOneSlot()
    {
        var anchor = new DateOnly(2026, 11, 10);
        Assert.Equal("20261110T1201", AppCycleCalendar.SlotKey(MonitoringRoundTimes.Default, anchor));
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 4, 1, 0, TimeSpan.Zero), AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, anchor, Shanghai));
        // Before the anchor's slot: no current cycle, the first one is next.
        foreach (var now in new[] { BeforeMain, new DateTimeOffset(2026, 11, 10, 4, 0, 59, TimeSpan.Zero) })
            Assert.Equal(((DateOnly?)null, (DateOnly?)anchor), (AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, anchor, now, Shanghai),
                AppCycleCalendar.NextCycleStart(MonitoringRoundTimes.Default, anchor, now, Shanghai)));
        var at = new DateTimeOffset(2026, 11, 10, 4, 1, 0, TimeSpan.Zero);
        Assert.Equal(((DateOnly?)anchor, (DateOnly?)anchor.AddDays(7)), (AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, anchor, at, Shanghai),
            AppCycleCalendar.NextCycleStart(MonitoringRoundTimes.Default, anchor, at, Shanghai)));
        // A week later, a minute before the slot, the first cycle is still the current one; a few weeks later the latest.
        Assert.Equal(anchor, AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, anchor, new DateTimeOffset(2026, 11, 17, 4, 0, 0, TimeSpan.Zero), Shanghai));
        Assert.Equal(anchor.AddDays(14), AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, anchor, new DateTimeOffset(2026, 11, 25, 2, 0, 0, TimeSpan.Zero), Shanghai));
        Assert.Null(AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, null, at, Shanghai));
        Assert.Null(AppCycleCalendar.NextCycleStart(MonitoringRoundTimes.Default, null, at, Shanghai));
        // The deadline of a cycle run is the next cycle's slot.
        Assert.Equal(AppCycleRules.DeadlineUtc(AppCycleCalendar.SlotKey(MonitoringRoundTimes.Default, anchor), Shanghai), AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, anchor.AddDays(7), Shanghai));
    }


    [Fact]
    public void TheFrequencyAwareCalendarMatchesTheWeeklyOneForWeeklyTargets()
    {
        var anchor = Monday.AddDays(-14);
        foreach (var now in new[] { BeforeMain, BeforeMain.AddHours(2), BeforeMain.AddDays(3), BeforeMain.AddDays(-20) })
        {
            Assert.Equal(AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, anchor, now, Shanghai),
                AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, MonitoringFrequency.Weekly, anchor, now, Shanghai) is { } current ? DateOnly.FromDateTime(current) : null);
            Assert.Equal(AppCycleCalendar.NextCycleStart(MonitoringRoundTimes.Default, anchor, now, Shanghai),
                AppCycleCalendar.NextCycleStart(MonitoringRoundTimes.Default, MonitoringFrequency.Weekly, anchor, now, Shanghai) is { } next ? DateOnly.FromDateTime(next) : null);
        }
        // After 21:11 the current daily cycle is still the one that started at the day's round (no evening cycle any more).
        var night = new DateTimeOffset(2026, 11, 9, 14, 0, 0, TimeSpan.Zero); // 22:00 Shanghai
        Assert.Equal(Monday.ToDateTime(new TimeOnly(12, 1)), AppCycleCalendar.CurrentCycleStart(MonitoringRoundTimes.Default, MonitoringFrequency.Daily, Monday, night, Shanghai));
        Assert.Equal("20261109T2111", AppCycleCalendar.SlotKey(Monday.ToDateTime(new TimeOnly(21, 11))));
        Assert.Equal(AppCycleCalendar.SlotKey(MonitoringRoundTimes.Default, Monday), AppCycleCalendar.SlotKey(Monday.ToDateTime(new TimeOnly(12, 1))));
    }
}
