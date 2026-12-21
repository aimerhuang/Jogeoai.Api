using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// implement 8.1 / design 6.5（无库）：App 平台容量的公式与边界、按排队顺序的份额、App 周期日历，以及预估的 App 部分
/// （渠道分项、App 单元格、排除的提问、预计首次结果时间）；没有 App 单元格时预估原样返回。
/// </summary>
public sealed class AppEstimateTests
{
    private static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly DateOnly Monday = new(2026, 11, 9);
    // 2026-11-09 08:00 Asia/Shanghai.
    private static readonly DateTimeOffset BeforeMain = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");
    private static readonly string ChatGptKey = CollectionIdentity.TargetKey(new CloroVisibilityTarget("cloro", "chatgpt", "en-US", "US"));
    private static readonly string DoubaoKey = CollectionIdentity.AppTargetKey("doubao");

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

    // ---- the App part of the target estimate ----

    private static IReadOnlyList<PromptMonitoringScale.EstimateCell> Cells(params SiteTargetWrite[] drafts)
        => PromptMonitoringScale.ProjectCells(ManagementStore.ValidateSiteTargetsWrite(new SiteTargetsWrite(0, drafts), false), [], Monday);

    private static AppMonitoringEstimate.BrandPrompt Prompt(IReadOnlyList<string>? scope, string? reason = null)
        => new(new MonitoringPromptScope(Guid.NewGuid(), scope), new AppPromptEligibility(reason is null, reason));

    // all · all TOO_LONG · ChatGPT only · doubao only · all excluded by an operator · ChatGPT only TOO_LONG (not on an App cell).
    private static readonly AppMonitoringEstimate.BrandPrompt[] Mixed =
    [
        Prompt(null), Prompt(null, AppPromptRules.ReasonTooLong), Prompt([ChatGptKey]), Prompt([DoubaoKey]),
        Prompt(null, AppPromptRules.ReasonExcludedByOperator), Prompt([ChatGptKey], AppPromptRules.ReasonTooLong),
    ];

    private static MonitoringTargetsEstimateView ApiEstimate(IReadOnlyList<AppMonitoringEstimate.BrandPrompt> prompts, params SiteTargetWrite[] drafts)
        => PromptMonitoringScale.EstimateTargets(new PromptMonitoringScale.Snapshot(prompts.Select(p => p.Scope).ToArray(), prompts.Count, [], 1),
            Cells(drafts), new HashSet<string>(), BeforeMain, Shanghai, 55m);

    // doubao: one binding (2016 a week) and another brand with 5; kimi: no binding.
    private static AppBrandCapacityShare Share(string engine, long demand) => engine == "doubao"
        ? AppCapacityRules.ForBrand(Input("doubao", bindings: 1), [5], demand)
        : AppCapacityRules.ForBrand(Input(engine), [], demand);

    private static readonly AppMonitoringEstimate.AppCell[] Tomorrow = [new("kimi", Monday.AddDays(1)), new("doubao", Monday.AddDays(1))];

    [Fact]
    public void WithoutAnAppCellTheApiEstimateIsReturnedAsItIs()
    {
        var api = ApiEstimate(Mixed, ChatGpt);
        var same = AppMonitoringEstimate.Combine(api, new(Mixed, false), [], Share, BeforeMain, Shanghai);
        Assert.Same(api, same);
        var json = JsonSerializer.SerializeToNode(same, Api)!.AsObject();
        Assert.Equal(["promptCount", "weeklyChecks", "weeklyCredits", "nextSlotChecks", "nextSlotCredits", "cells", "balance", "shortfall",
            "blockers", "unitPrice", "sampleCount", "nextSlotAt", "nextSlotKind"], json.Select(member => member.Key));
        Assert.Equal(["targetKey", "engine", "answerMode", "frequency", "weeklyRuns", "promptCount"],
            json["cells"]!.AsArray()[0]!.AsObject().Select(member => member.Key));
        // The team row of such a brand is the eight members it always had.
        var row = new TeamMonitoringBrandEstimate(Guid.NewGuid(), "品牌", 1, 7m, 70m, 1, 10m, []);
        Assert.Equal(["siteId", "displayName", "promptCount", "weeklyChecks", "weeklyCredits", "nextSlotChecks", "nextSlotCredits", "blockers"],
            JsonSerializer.SerializeToNode(row, Api)!.AsObject().Select(member => member.Key));
    }

    [Fact]
    public void AppCellsAddTheAppPartAndLeaveEveryApiFigureAsItWas()
    {
        var api = ApiEstimate(Mixed, ChatGpt);
        var estimate = AppMonitoringEstimate.Combine(api, new(Mixed, false), Tomorrow, Share, BeforeMain, Shanghai);

        // API: 5 prompts on ChatGPT (every prompt but the doubao-only one) × 7 = 35 a week. Next slot, shortfall and blockers
        // stay the API figures; channels.api is the API estimate's own weekly figures.
        Assert.Equal((35m, 350m), (api.WeeklyChecks, api.WeeklyCredits));
        Assert.Equal((api.NextSlotChecks, api.NextSlotCredits, api.Shortfall, api.Blockers, api.NextSlotAt, api.NextSlotKind, api.PromptCount),
            (estimate.NextSlotChecks, estimate.NextSlotCredits, estimate.Shortfall, estimate.Blockers, estimate.NextSlotAt, estimate.NextSlotKind, estimate.PromptCount));
        Assert.Equal(new ApiChannelEstimate(1, 35m, 350m), estimate.Channels!.Api);

        // App: doubao has the 'all' prompt and the doubao-only prompt (2), kimi the 'all' prompt (1). The cost is the full demand
        // (3 checks a week) even though only doubao has capacity; kimi's prompt shows as expected uncollected on its platform.
        Assert.Equal([CollectionChannel.Api, CollectionChannel.App, CollectionChannel.App], estimate.Cells.Select(c => c.Channel));
        Assert.Equal(api.Cells[0] with { Channel = CollectionChannel.Api }, estimate.Cells[0]);
        Assert.Equal(new MonitoringTargetCellEstimate(DoubaoKey, "doubao", AnswerMode.Fast, MonitoringFrequency.Weekly, 1m, 2, CollectionChannel.App),
            estimate.Cells[1]);
        Assert.Equal(("kimi", 1), (estimate.Cells[2].Engine, estimate.Cells[2].PromptCount));
        var app = estimate.Channels.App;
        Assert.Equal((2, 3m, 30m), (app.Targets, app.WeeklyChecks, app.WeeklyCredits));
        Assert.Equal([new AppPlatformEstimate("doubao", 6048, 7, 0), new AppPlatformEstimate("kimi", 0, 1, 1)], app.Platforms);
        // Prompts on an App cell that do not enter the App channel; the TOO_LONG prompt scoped to ChatGPT only is not counted.
        Assert.Equal([new AppReasonCount(AppPromptRules.ReasonExcludedByOperator, 1), new AppReasonCount(AppPromptRules.ReasonTooLong, 1)],
            app.ExcludedPrompts);
        // Newly enabled targets start tomorrow: 2026-11-10 12:01 Asia/Shanghai.
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 4, 1, 0, TimeSpan.Zero), app.FirstResultAt);
        // Top level: API plus the whole App demand.
        Assert.Equal((38m, 380m), (estimate.WeeklyChecks, estimate.WeeklyCredits));
    }

    [Fact]
    public void TheCostIsTheWholeDemandWhateverTheCapacityAndNothingScheduledMeansNoFirstResult()
    {
        AppMonitoringEstimate.BrandPrompt[] prompts = [.. Enumerable.Range(0, 10).Select(_ => Prompt(null))];
        var api = ApiEstimate(prompts);
        // 14 a week shared with two brands of 10: the brand gets its first four prompts, but all ten are costed.
        AppBrandCapacityShare Tight(string engine, long demand)
            => AppCapacityRules.ForBrand(Input(engine, bindings: 1, deviceSeconds: OneDevice, taskSeconds: 43200, samples: 20), [10, 10], demand);
        var estimate = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday.AddDays(1))], Tight, BeforeMain, Shanghai);
        Assert.Equal((10m, 100m), (estimate.Channels!.App.WeeklyChecks, estimate.Channels.App.WeeklyCredits));
        Assert.Equal(new AppPlatformEstimate("doubao", 14, 30, 16), Assert.Single(estimate.Channels.App.Platforms));
        Assert.Equal(10, Assert.Single(estimate.Cells).PromptCount);
        // An App-only draft: no API cell, the blocker logic is the API estimate's (tested elsewhere), the totals are the App part.
        Assert.Equal((10m, 100m, 0), (estimate.WeeklyChecks, estimate.WeeklyCredits, estimate.Channels.Api.Targets));

        // An existing anchor: a target anchored on a Monday two weeks ago has its next cycle today (08:00 now, 12:01 slot),
        // and an hour after the slot the one a week later.
        var kept = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday.AddDays(-14))], Share, BeforeMain, Shanghai);
        Assert.Equal(AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, Monday, Shanghai), kept.Channels!.App.FirstResultAt);
        var later = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday.AddDays(-14))], Share, BeforeMain.AddHours(5), Shanghai);
        Assert.Equal(AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, Monday.AddDays(7), Shanghai), later.Channels!.App.FirstResultAt);
        // Nothing expected to be collected (no binding): still costed, but no first result and all of it expected uncollected;
        // a brand over 200 prompts has its App slots skipped, so nothing is costed.
        var none = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("kimi", Monday.AddDays(1))], Share, BeforeMain, Shanghai);
        Assert.Equal((10m, 100m, (DateTimeOffset?)null), (none.Channels!.App.WeeklyChecks, none.Channels.App.WeeklyCredits, none.Channels.App.FirstResultAt));
        Assert.Equal(new AppPlatformEstimate("kimi", 0, 10, 10), Assert.Single(none.Channels.App.Platforms));
        var tooLarge = AppMonitoringEstimate.Combine(api, new(prompts, true), [new("doubao", Monday.AddDays(1))], Share, BeforeMain, Shanghai);
        Assert.Equal((0m, 5L), (tooLarge.Channels!.App.WeeklyChecks, tooLarge.Channels.App.Platforms[0].WeeklyDemand));
    }

    // 12-12-app-answer-mode-deep design 2.6: a deep cell carries its mode and its checks cost 15; fast cells stay at 10, and a
    // draft without a deep cell gives byte-for-byte the figures it gave before.
    [Fact]
    public void ADeepCellIsPricedAtFifteenAndAFastOneStaysAtTen()
    {
        AppMonitoringEstimate.BrandPrompt[] prompts = [.. Enumerable.Range(0, 3).Select(_ => Prompt(null))];
        var api = ApiEstimate(prompts);
        AppBrandCapacityShare Wide(string engine, long demand) => AppCapacityRules.ForBrand(Input(engine, bindings: 1), [], demand);
        AppMonitoringEstimate.AppCell Cell(string engine, AnswerMode mode, MonitoringFrequency frequency = MonitoringFrequency.Weekly)
            => new(engine, Monday, false, frequency, mode);

        var fast = AppMonitoringEstimate.Combine(api, new(prompts, false), [Cell("doubao", AnswerMode.Fast), Cell("kimi", AnswerMode.Fast)], Wide, BeforeMain, Shanghai);
        var unset = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday), new("kimi", Monday)], Wide, BeforeMain, Shanghai);
        Assert.Equal(JsonSerializer.Serialize(unset, Api), JsonSerializer.Serialize(fast, Api));
        Assert.Equal((6m, 60m), (fast.Channels!.App.WeeklyChecks, fast.Channels.App.WeeklyCredits));

        // doubao deep (3 × 15) and kimi fast (3 × 10): the cell says deep, the checks are unchanged, the credits are 75.
        var deep = AppMonitoringEstimate.Combine(api, new(prompts, false), [Cell("doubao", AnswerMode.Deep), Cell("kimi", AnswerMode.Fast)], Wide, BeforeMain, Shanghai);
        Assert.Equal([AnswerMode.Deep, AnswerMode.Fast], deep.Cells.Select(cell => cell.AnswerMode));
        Assert.Equal("deep", (string)JsonSerializer.SerializeToNode(deep, Api)!["cells"]![0]!["answerMode"]!);
        Assert.Equal((6m, 75m), (deep.Channels!.App.WeeklyChecks, deep.Channels.App.WeeklyCredits));
        Assert.Equal((api.WeeklyChecks + 6m, api.WeeklyCredits + 75m), (deep.WeeklyChecks, deep.WeeklyCredits));
        // Unchecking deep thinking gives the fast figure back.
        Assert.Equal(60m, AppMonitoringEstimate.Combine(api, new(prompts, false), [Cell("doubao", AnswerMode.Fast), Cell("kimi", AnswerMode.Fast)],
            Wide, BeforeMain, Shanghai).Channels!.App.WeeklyCredits);
        // Two decimals like the checks: two deep prompts every three days are 4.67 checks, 4.67 × 15 = 70.05 credits.
        var everyThree = AppMonitoringEstimate.Combine(api, new(prompts[..2], false), [Cell("doubao", AnswerMode.Deep, MonitoringFrequency.EveryThreeDays)],
            Wide, BeforeMain, Shanghai).Channels!.App;
        Assert.Equal((4.67m, 70.05m), (everyThree.WeeklyChecks, everyThree.WeeklyCredits));

        // The shared estimate helper (backfill and coverage): without deep checks exactly the monitoring estimate.
        Assert.Equal(PromptMonitoringPricing.Estimate(7L).ToString(System.Globalization.CultureInfo.InvariantCulture),
            AppChannelPricing.Estimate(7, 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(70m + 45m, AppChannelPricing.Estimate(7, 3));
        Assert.Equal((10m, 15m, 15m, 10m, 10m), (AppChannelPricing.UnitPrice(AnswerMode.Fast), AppChannelPricing.UnitPrice(AnswerMode.Deep),
            AppChannelPricing.UnitPrice("deep"), AppChannelPricing.UnitPrice((string?)null), AppChannelPricing.UnitPrice("fast")));
    }

    [Fact]
    public void AppCellsCarryTheirFrequencyAndCountItsWeeklyRuns()
    {
        AppMonitoringEstimate.BrandPrompt[] prompts = [.. Enumerable.Range(0, 3).Select(_ => Prompt(null))];
        var api = ApiEstimate(prompts);
        // Plenty of capacity on doubao: 3 prompts × weekly runs of the cell's frequency.
        AppBrandCapacityShare Wide(string engine, long demand) => AppCapacityRules.ForBrand(Input(engine, bindings: 1), [], demand);
        foreach (var (frequency, runs) in new[] { (MonitoringFrequency.Daily, 7m), (MonitoringFrequency.EveryThreeDays, 7m / 3m), (MonitoringFrequency.Weekly, 1m) })
        {
            var estimate = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday, false, frequency)], Wide, BeforeMain, Shanghai);
            var cell = Assert.Single(estimate.Cells);
            Assert.Equal(new MonitoringTargetCellEstimate(DoubaoKey, "doubao", AnswerMode.Fast, frequency, runs, 3, CollectionChannel.App), cell);
            // Two decimals, like the API figures: every_three_days reads 7 (not 6.99…), the others are exact.
            var checks = Math.Round(3 * runs, 2, MidpointRounding.AwayFromZero);
            Assert.Equal(frequency == MonitoringFrequency.EveryThreeDays ? 7m : 3 * runs, checks);
            Assert.Equal(checks, estimate.Channels!.App.WeeklyChecks);
            Assert.Equal(checks * PromptMonitoringPricing.UnitPrice, estimate.Channels.App.WeeklyCredits);
            Assert.Equal(api.WeeklyChecks + checks, estimate.WeeklyChecks);
            // The capacity sees whole checks a week (7/3 rounded up).
            Assert.Equal(AppMonitoringEstimate.WeeklyDemand(3, frequency), estimate.Channels.App.Platforms[0].WeeklyDemand);
            // Anchored today, before 12:01: the first result is today's 12:01 slot for every frequency.
            Assert.Equal(AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, Monday, Shanghai), estimate.Channels.App.FirstResultAt);
        }
        Assert.Equal((3L, 7L, 21L), (AppMonitoringEstimate.WeeklyDemand(3, MonitoringFrequency.Weekly),
            AppMonitoringEstimate.WeeklyDemand(3, MonitoringFrequency.EveryThreeDays), AppMonitoringEstimate.WeeklyDemand(3, MonitoringFrequency.Daily)));
        Assert.Equal(3L, AppMonitoringEstimate.WeeklyDemand(1, MonitoringFrequency.EveryThreeDays));
        // Two prompts every three days: 14/3 checks a week, reported as 4.67 (credits 46.70), not 28 decimals.
        var twoEveryThree = AppMonitoringEstimate.Combine(api, new(prompts[..2], false),
            [new("doubao", Monday, false, MonitoringFrequency.EveryThreeDays)], Wide, BeforeMain, Shanghai).Channels!.App;
        Assert.Equal((4.67m, 46.70m), (twoEveryThree.WeeklyChecks, twoEveryThree.WeeklyCredits));
        Assert.Equal("4.67", twoEveryThree.WeeklyChecks.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // After 12:01: a daily cell's next slot is tomorrow's 12:01 (one App round a day, no evening slot).
        var afterMorning = BeforeMain.AddHours(5);
        Assert.Equal(AppCycleCalendar.SlotUtc(MonitoringRoundTimes.Default, Monday.AddDays(1), Shanghai), AppMonitoringEstimate.Combine(api, new(prompts, false),
            [new("doubao", Monday, false, MonitoringFrequency.Daily)], Wide, afterMorning, Shanghai).Channels!.App.FirstResultAt);

        // A tight platform: the whole demand is still costed; the shortfall is the platform's expectedUncollected.
        AppBrandCapacityShare Tight(string engine, long demand)
            => AppCapacityRules.ForBrand(Input(engine, bindings: 1, deviceSeconds: OneDevice, taskSeconds: 43200, samples: 20), [10, 10], demand);
        var tight = AppMonitoringEstimate.Combine(api, new(prompts, false), [new("doubao", Monday, false, MonitoringFrequency.Daily)], Tight, BeforeMain, Shanghai);
        Assert.Equal(new AppPlatformEstimate("doubao", 14, 41, 27), tight.Channels!.App.Platforms[0]);
        Assert.Equal(21m, tight.Channels.App.WeeklyChecks);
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

    [Fact]
    public void TheResponseUsesTheContractFieldNames()
    {
        var estimate = AppMonitoringEstimate.Combine(ApiEstimate(Mixed, ChatGpt), new(Mixed, false), Tomorrow, Share, BeforeMain, Shanghai);
        var json = JsonSerializer.SerializeToNode(estimate, Api)!.AsObject();
        Assert.Equal("channels", json.Last().Key);
        Assert.Equal(14, json.Count);
        var channels = json["channels"]!.AsObject();
        Assert.Equal(["targets", "weeklyChecks", "weeklyCredits"], channels["api"]!.AsObject().Select(member => member.Key));
        var app = channels["app"]!.AsObject();
        Assert.Equal(["targets", "weeklyChecks", "weeklyCredits", "excludedPrompts", "platforms", "firstResultAt"], app.Select(member => member.Key));
        Assert.Equal(["reasonCode", "count"], app["excludedPrompts"]!.AsArray()[0]!.AsObject().Select(member => member.Key));
        Assert.Equal(["engine", "weeklyCapacity", "weeklyDemand", "expectedUncollected"], app["platforms"]!.AsArray()[0]!.AsObject().Select(member => member.Key));
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 4, 1, 0, TimeSpan.Zero), app["firstResultAt"]!.GetValue<DateTimeOffset>());
        Assert.All(json["cells"]!.AsArray(), cell => Assert.Contains(cell!["channel"]!.GetValue<string>(), new[] { "api", "app" }));
        // The team row carries the same breakdown as the brand estimate.
        var row = new TeamMonitoringBrandEstimate(Guid.NewGuid(), "品牌", 1, estimate.WeeklyChecks, estimate.WeeklyCredits, 1, 10m, [], estimate.Channels);
        var rowJson = JsonSerializer.SerializeToNode(row, Api)!.AsObject();
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(estimate.Channels, Api), rowJson["channels"]));
    }

    // ---- the web part of the target estimate (12-21-web-channel-monitoring design 7) ----

    private static readonly string ErnieWebKey = CollectionIdentity.WebTargetKey("ernie");
    private static readonly string DeepSeekWebKey = CollectionIdentity.WebTargetKey("deepseek");

    // all · all TOO_LONG · ERNIE web only · doubao App only (not a web key) · ChatGPT only · DeepSeek web only × 2.
    private static readonly AppMonitoringEstimate.BrandPrompt[] WebMixed =
    [
        Prompt(null), Prompt(null, AppPromptRules.ReasonTooLong), Prompt([ErnieWebKey]), Prompt([DoubaoKey]), Prompt([ChatGptKey]),
        Prompt([DeepSeekWebKey]), Prompt([DeepSeekWebKey]),
    ];

    // deepseek: one web binding (6048 a week); ernie: no web binding.
    private static AppBrandCapacityShare WebShare(string engine, long demand) => engine == "deepseek"
        ? AppCapacityRules.ForBrand(Input("deepseek", bindings: 1), [], demand)
        : AppCapacityRules.ForBrand(Input(engine), [], demand);

    private static AppMonitoringEstimate.WebCell W(string engine, MonitoringFrequency frequency = MonitoringFrequency.Daily) => new(engine, frequency);

    private static AppMonitoringEstimate.WebDraft WebDraft(IReadOnlyList<AppMonitoringEstimate.BrandPrompt> prompts, params AppMonitoringEstimate.WebCell[] cells)
        => new(new(prompts, false), cells, WebShare);

    [Fact]
    public void AWebOnlyDraftAddsTheWebPartWithAnEmptyAppPart()
    {
        var api = ApiEstimate(WebMixed, ChatGpt);
        var estimate = AppMonitoringEstimate.Combine(api, null, [], null, BeforeMain, Shanghai, null,
            WebDraft(WebMixed, W("ernie", MonitoringFrequency.Daily), W("deepseek", MonitoringFrequency.EveryThreeDays)));

        // API: the two 'all' prompts and the ChatGPT one × 7 = 21 a week; every API-only figure is unchanged.
        Assert.Equal((21m, 210m), (api.WeeklyChecks, api.WeeklyCredits));
        Assert.Equal((api.NextSlotChecks, api.NextSlotCredits, api.Shortfall, api.Blockers, api.NextSlotAt, api.NextSlotKind, api.PromptCount),
            (estimate.NextSlotChecks, estimate.NextSlotCredits, estimate.Shortfall, estimate.Blockers, estimate.NextSlotAt, estimate.NextSlotKind, estimate.PromptCount));
        Assert.Equal(new ApiChannelEstimate(1, 21m, 210m), estimate.Channels!.Api);
        // No App cell: an App part with zero figures and empty lists.
        var app = estimate.Channels.App;
        Assert.Equal((0, 0m, 0m, 0, 0, (DateTimeOffset?)null), (app.Targets, app.WeeklyChecks, app.WeeklyCredits, app.ExcludedPrompts.Count, app.Platforms.Count, app.FirstResultAt));

        // Web: ernie daily has the 'all' prompt and the ERNIE-only prompt (2 × 7 = 14); deepseek every three days the 'all' prompt and
        // the two DeepSeek-only prompts (3 × 7/3 = 7). The too-long prompt does not pass; the App-key and ChatGPT prompts are out of scope.
        Assert.Equal([CollectionChannel.Api, CollectionChannel.Web, CollectionChannel.Web], estimate.Cells.Select(c => c.Channel));
        Assert.Equal(new MonitoringTargetCellEstimate(DeepSeekWebKey, "deepseek", AnswerMode.Fast, MonitoringFrequency.EveryThreeDays,
            MonitoringFrequencyRules.WeeklyRuns(MonitoringFrequency.EveryThreeDays), 3, CollectionChannel.Web), estimate.Cells[1]);
        Assert.Equal(new MonitoringTargetCellEstimate(ErnieWebKey, "ernie", AnswerMode.Fast, MonitoringFrequency.Daily, 7m, 2, CollectionChannel.Web),
            estimate.Cells[2]);
        var web = estimate.Channels.Web;
        Assert.Equal((2, 21m, 210m), (web.Targets, web.WeeklyChecks, web.WeeklyCredits));
        // The cost is the whole demand; ernie has no web capacity, so its 14 checks are expected uncollected.
        Assert.Equal([new WebPlatformEstimate("deepseek", 6048, 7, 0), new WebPlatformEstimate("ernie", 0, 14, 14)], web.Platforms);
        // Top level: API plus web.
        Assert.Equal((42m, 420m), (estimate.WeeklyChecks, estimate.WeeklyCredits));
    }

    [Fact]
    public void WebCreditsAreChecksTimesRunsTimesTenAndRoundLikeTheApp()
    {
        // 1 prompt × weekly, 2 × daily, 1 × every three days: 1 + 14 + 7/3 = 17.33 (two decimals), 173.3 credits; web is fast only.
        AppMonitoringEstimate.BrandPrompt[] prompts = [Prompt(null), Prompt([DeepSeekWebKey])];
        var estimate = AppMonitoringEstimate.Combine(ApiEstimate(prompts), null, [], null, BeforeMain, Shanghai, null,
            WebDraft([prompts[0]], W("kimi", MonitoringFrequency.Weekly)));
        Assert.Equal((1, 1m, 10m), (estimate.Channels!.Web.Targets, estimate.Channels.Web.WeeklyChecks, estimate.Channels.Web.WeeklyCredits));
        estimate = AppMonitoringEstimate.Combine(ApiEstimate(prompts), null, [], null, BeforeMain, Shanghai, null,
            WebDraft(prompts, W("kimi", MonitoringFrequency.Weekly), W("deepseek", MonitoringFrequency.Daily), W("ernie", MonitoringFrequency.EveryThreeDays)));
        var web = estimate.Channels!.Web;
        Assert.Equal((3, 1m + 14m + 2.33m, 173.3m), (web.Targets, web.WeeklyChecks, web.WeeklyCredits));
        Assert.Equal(web.WeeklyCredits, web.WeeklyChecks * PromptMonitoringPricing.UnitPrice);
        Assert.All(estimate.Cells.Where(c => c.Channel == CollectionChannel.Web), c => Assert.Equal(AnswerMode.Fast, c.AnswerMode));
        // No API cell: the top level is the web part alone.
        Assert.Equal((web.WeeklyChecks, web.WeeklyCredits), (estimate.WeeklyChecks, estimate.WeeklyCredits));
        // A brand whose prompts exceed 200 has every web slot skipped: no demand, no cost.
        var tooLarge = AppMonitoringEstimate.Combine(ApiEstimate(prompts), null, [], null, BeforeMain, Shanghai, null,
            new AppMonitoringEstimate.WebDraft(new(prompts, true), [W("deepseek", MonitoringFrequency.Daily)], WebShare));
        Assert.Equal((0m, 0m), (tooLarge.Channels!.Web.WeeklyChecks, tooLarge.Channels.Web.WeeklyCredits));
    }

    [Fact]
    public void AppAndWebCellsAreSummedAndListedAfterTheApiCells()
    {
        var api = ApiEstimate(Mixed, ChatGpt);
        var appOnly = AppMonitoringEstimate.Combine(api, new(Mixed, false), Tomorrow, Share, BeforeMain, Shanghai);
        // The web prompts are read without the App operator exclusion: the excluded 'all' prompt passes on the web channel.
        AppMonitoringEstimate.BrandPrompt[] webPrompts = [.. Mixed.Select(p => p.Eligibility.ReasonCode == AppPromptRules.ReasonExcludedByOperator
            ? p with { Eligibility = new AppPromptEligibility(true, null) } : p)];
        var both = AppMonitoringEstimate.Combine(api, new(Mixed, false), Tomorrow, Share, BeforeMain, Shanghai, null,
            WebDraft(webPrompts, W("doubao", MonitoringFrequency.Weekly)));
        // The App part is exactly the App-only one; the web doubao cell has the two 'all' prompts that pass (1 + the formerly excluded).
        Assert.Equal(appOnly.Channels!.App.WeeklyCredits, both.Channels!.App.WeeklyCredits);
        Assert.Equal(appOnly.Channels.App.Platforms, both.Channels.App.Platforms);
        Assert.Equal((1, 2m, 20m), (both.Channels.Web.Targets, both.Channels.Web.WeeklyChecks, both.Channels.Web.WeeklyCredits));
        Assert.Equal(appOnly.Cells.Append(new MonitoringTargetCellEstimate(CollectionIdentity.WebTargetKey("doubao"), "doubao", AnswerMode.Fast,
            MonitoringFrequency.Weekly, 1m, 2, CollectionChannel.Web)), both.Cells);
        Assert.Equal((appOnly.WeeklyChecks + 2m, appOnly.WeeklyCredits + 20m), (both.WeeklyChecks, both.WeeklyCredits));
        Assert.Equal(api.WeeklyCredits + both.Channels.App.WeeklyCredits + both.Channels.Web.WeeklyCredits, both.WeeklyCredits);
        // An App-only draft carries an empty web part.
        Assert.Equal((0, 0m, 0m, 0), (appOnly.Channels.Web.Targets, appOnly.Channels.Web.WeeklyChecks, appOnly.Channels.Web.WeeklyCredits,
            appOnly.Channels.Web.Platforms.Count));
        // Web cells without the App inputs are fine; App cells without them are a programming error.
        Assert.Throws<ArgumentException>(() => AppMonitoringEstimate.Combine(api, null, Tomorrow, null, BeforeMain, Shanghai));
    }

    [Fact]
    public void TheWebPartUsesTheContractFieldNames()
    {
        var estimate = AppMonitoringEstimate.Combine(ApiEstimate(WebMixed, ChatGpt), null, [], null, BeforeMain, Shanghai, null,
            WebDraft(WebMixed, W("ernie")));
        var json = JsonSerializer.SerializeToNode(estimate, Api)!.AsObject();
        Assert.Equal(14, json.Count);
        var channels = json["channels"]!.AsObject();
        Assert.Equal(["api", "app", "web"], channels.Select(member => member.Key));
        var web = channels["web"]!.AsObject();
        Assert.Equal(["targets", "weeklyChecks", "weeklyCredits", "platforms"], web.Select(member => member.Key));
        Assert.Equal(["engine", "weeklyCapacity", "weeklyDemand", "expectedUncollected"], web["platforms"]!.AsArray()[0]!.AsObject().Select(member => member.Key));
        Assert.Equal(["api", "web"], json["cells"]!.AsArray().Select(cell => cell!["channel"]!.GetValue<string>()));
        Assert.Equal("fast", json["cells"]!.AsArray()[1]!["answerMode"]!.GetValue<string>());
        Assert.Empty(channels["app"]!["platforms"]!.AsArray());
    }

    [Fact]
    public void TheNewMembersAreDocumentedInChinese()
    {
        var xml = System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Jogeoai.Domain.xml"));
        string Param(string type, string name) => xml.Descendants("member").Single(m => (string?)m.Attribute("name") == $"T:Jogeoai.Domain.{type}")
            .Elements("param").Single(p => (string?)p.Attribute("name") == name).Value;
        foreach (var (type, name) in new[] { ("MonitoringTargetsEstimateView", "Channels"), ("MonitoringTargetCellEstimate", "Channel"),
                     ("TeamMonitoringBrandEstimate", "Channels"), ("AppChannelEstimate", "FirstResultAt"), ("AppPlatformEstimate", "ExpectedUncollected"),
                     ("AppCollectionCycleStatus", "NotCollectedByReason"), ("AppTargetCollectionStatus", "ExpectedFirstResultAt"),
                     ("AppPlatformCapacity", "WeeklyCapacity"), ("WebChannelEstimate", "WeeklyCredits"), ("WebChannelEstimate", "Platforms"),
                     ("WebPlatformEstimate", "ExpectedUncollected"), ("MonitoringEstimateChannels", "Web"), ("PromptMonitoringView", "WebSchedule") })
            Assert.Contains(Param(type, name), c => c is >= '一' and <= '鿿');
    }
}
