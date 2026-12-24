using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 全平台任务大盘与计划时隙监控的纯规则（Trellis 12-12-admin-monitoring-overview，design §3、§5、§6，不连数据库）：
/// 9 种执行结果与 15 分钟边界、计划类型只认四个保留名且区分大小写、「正常跳过」名单、三种窗口、轮次与时隙参数校验、
/// 成功率、分组排序、失败原因 Top 10。
/// </summary>
public sealed class AdminMonitoringRulesTests
{
    // 北京时间 2026-12-12 12:00。
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 4, 0, 0, TimeSpan.Zero);

    // ---- 执行结果 ----

    public static TheoryData<string, bool, string?, string> Outcomes => new()
    {
        { "skipped", false, null, AdminMonitoringSlotOutcomes.Skipped },
        { "skipped", true, "failed", AdminMonitoringSlotOutcomes.Skipped },
        { "completed", false, null, AdminMonitoringSlotOutcomes.Completed },
        { "completed", true, "queued", AdminMonitoringSlotOutcomes.Running },
        { "completed", true, "running", AdminMonitoringSlotOutcomes.Running },
        { "completed", true, "succeeded", AdminMonitoringSlotOutcomes.Succeeded },
        { "completed", true, "partial_failed", AdminMonitoringSlotOutcomes.PartialFailed },
        { "completed", true, "failed", AdminMonitoringSlotOutcomes.Failed },
        { "completed", true, "cancelled", AdminMonitoringSlotOutcomes.NotCollected },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void SlotsThatAreNotPendingTakeTheirOutcomeFromTheSlotAndTheLinkedRun(string slotStatus, bool hasRun, string? runStatus,
        string expected)
        => Assert.Equal(expected, AdminMonitoringRules.SlotOutcome(slotStatus, Now.AddHours(-3), hasRun, runStatus, Now));

    [Fact]
    public void APendingSlotIsOverdueOnceFifteenMinutesHavePassedSinceItWasMaterialized()
    {
        // 刚物化：pending；14 分 59 秒：仍是 pending；整 15 分钟：overdue（与 SQL 的 created_at <= now − 15 分钟一致）；之后都是 overdue。
        Assert.Equal(AdminMonitoringSlotOutcomes.Pending, AdminMonitoringRules.SlotOutcome("pending", Now, false, null, Now));
        Assert.Equal(AdminMonitoringSlotOutcomes.Pending,
            AdminMonitoringRules.SlotOutcome("pending", Now.AddMinutes(-15).AddSeconds(1), false, null, Now));
        Assert.Equal(AdminMonitoringSlotOutcomes.Overdue,
            AdminMonitoringRules.SlotOutcome("pending", Now.AddMinutes(-15), false, null, Now));
        Assert.Equal(AdminMonitoringSlotOutcomes.Overdue,
            AdminMonitoringRules.SlotOutcome("pending", Now.AddMinutes(-15).AddSeconds(-1), false, null, Now));
        // pending 时隙不看关联轮次。
        Assert.Equal(AdminMonitoringSlotOutcomes.Pending, AdminMonitoringRules.SlotOutcome("pending", Now, true, "failed", Now));
        Assert.Equal(TimeSpan.FromMinutes(15), AdminMonitoringRules.OverdueThreshold);
        Assert.True(AdminMonitoringRules.IsOverdue(Now.AddMinutes(-15), Now));
        Assert.False(AdminMonitoringRules.IsOverdue(Now.AddMinutes(-15).AddTicks(10), Now));
    }

    [Theory]
    [InlineData("archived")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("SUCCEEDED")]
    public void ACompletedSlotWhoseRunStatusIsUnknownFallsBackToCompleted(string? runStatus)
        => Assert.Equal(AdminMonitoringSlotOutcomes.Completed, AdminMonitoringRules.SlotOutcome("completed", Now, true, runStatus, Now));

    [Fact]
    public void TheNineOutcomesAreExactlyTheDocumentedValues()
        => Assert.Equal(
            ["pending", "overdue", "skipped", "running", "succeeded", "partial_failed", "failed", "not_collected", "completed"],
            AdminMonitoringSlotOutcomes.All);

    // ---- 计划类型 ----

    [Theory]
    [InlineData(PromptMonitoringIdentity.ScheduleName, "daily", "main")]
    [InlineData(PromptMonitoringIdentity.NightScheduleName, "daily", "night")]
    [InlineData(PromptMonitoringIdentity.AppScheduleName, "app", "app")]
    [InlineData(PromptMonitoringIdentity.AppEveningScheduleName, "app", "app_evening")]
    [InlineData(PromptMonitoringIdentity.WebScheduleName, "web", "web")]
    [InlineData(PromptMonitoringIdentity.DomesticScheduleName, "domestic", "domestic")]
    [InlineData("每周竞品对比", "custom", "custom")]
    [InlineData("", "custom", "custom")]
    [InlineData(null, "custom", "custom")]
    public void TheKindAndVariantComeOnlyFromTheSixReservedNames(string? name, string kind, string variant)
    {
        Assert.Equal(kind, AdminMonitoringRules.ScheduleKind(name));
        Assert.Equal(variant, AdminMonitoringRules.ScheduleVariant(name));
    }

    [Theory]
    [InlineData("JOGEOAI:AUTO-PROMPT-MONITORING:V1")]
    [InlineData("Jogeoai:auto-prompt-monitoring:night:v1")]
    [InlineData("jogeoai:auto-prompt-monitoring:APP:v1")]
    [InlineData("jogeoai:auto-prompt-monitoring:app-evening:V1")]
    [InlineData("jogeoai:auto-prompt-monitoring:WEB:v1")]
    [InlineData("jogeoai:auto-prompt-monitoring:DOMESTIC:v1")]
    [InlineData(" jogeoai:auto-prompt-monitoring:v1")]
    public void AReservedNameInAnotherCaseOrWithSpacesIsCustom(string name)
    {
        Assert.Equal(AdminMonitoringScheduleKinds.Custom, AdminMonitoringRules.ScheduleKind(name));
        Assert.Equal(AdminMonitoringScheduleVariants.Custom, AdminMonitoringRules.ScheduleVariant(name));
    }

    // ---- 「正常跳过」名单与异常 ----

    [Fact]
    public void TheNormalSkipListHasExactlyFiveCodes()
        => Assert.Equal(
            ["MONITORING_NOT_DUE", "MONITORING_ALREADY_COLLECTED", "INITIAL_RUN_ALREADY_EXECUTED", "SCHEDULE_DISABLED", "PLAN_RETIRED"],
            AdminMonitoringRules.NormalSkipCodes);

    [Theory]
    [InlineData("MONITORING_NOT_DUE")]
    [InlineData("MONITORING_ALREADY_COLLECTED")]
    [InlineData("INITIAL_RUN_ALREADY_EXECUTED")]
    [InlineData("SCHEDULE_DISABLED")]
    public void ASlotSkippedForANormalReasonIsNotAProblem(string code)
    {
        Assert.True(AdminMonitoringRules.IsNormalSkip(code));
        Assert.False(AdminMonitoringRules.IsProblem(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
        Assert.Equal(code, AdminMonitoringRules.ProblemReason(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
    }

    [Theory]
    [InlineData("TENANT_FROZEN")]
    [InlineData("CREDIT_INSUFFICIENT")]
    [InlineData("APP_CHANNEL_NOT_OPEN")]
    [InlineData("CLORO_KEY_POOL_EXHAUSTED")]
    [InlineData("MONITORING_SELECTION_EMPTY")]
    [InlineData("MONITORING_ACTIVATION_PENDING")]
    [InlineData("SOME_CODE_ADDED_LATER")]
    [InlineData("monitoring_not_due")]
    public void ASlotSkippedForAnyOtherReasonIsAProblem(string code)
    {
        Assert.False(AdminMonitoringRules.IsNormalSkip(code));
        Assert.True(AdminMonitoringRules.IsProblem(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
        Assert.Equal(code, AdminMonitoringRules.ProblemReason(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ASlotSkippedWithoutAReasonIsAProblemReportedAsUnknown(string? code)
    {
        Assert.False(AdminMonitoringRules.IsNormalSkip(code));
        Assert.True(AdminMonitoringRules.IsProblem(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
        Assert.Equal("UNKNOWN", AdminMonitoringRules.ProblemReason(AdminMonitoringSlotOutcomes.Skipped, "skipped", code));
        Assert.Equal("UNKNOWN", AdminMonitoringRules.SkipReasonCode(code));
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("overdue", true)]
    [InlineData("running", false)]
    [InlineData("succeeded", false)]
    [InlineData("partial_failed", true)]
    [InlineData("failed", true)]
    [InlineData("not_collected", true)]
    [InlineData("completed", false)]
    public void OnlyOverdueAndFailedRunsMakeANonSkippedSlotAProblem(string outcome, bool problem)
    {
        var slotStatus = outcome is "pending" or "overdue" ? "pending" : "completed";
        // A note code on a completed slot (or a leftover code equal to a skip code) never makes it a problem by itself.
        Assert.Equal(problem, AdminMonitoringRules.IsProblem(outcome, slotStatus, "CREDIT_INSUFFICIENT"));
        Assert.Equal(problem, AdminMonitoringRules.IsProblem(outcome, slotStatus, null));
        Assert.Equal(outcome, AdminMonitoringRules.ProblemReason(outcome, slotStatus, "CHANNEL_TARGETS_SKIPPED"));
    }

    // ---- 窗口 ----

    [Fact]
    public void TodayIsTheBeijingCalendarDayAndTheRollingWindowsEndNow()
    {
        var today = AdminMonitoringRules.ResolveWindow(null, Now);
        Assert.Equal("today", today.Window);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero), today.From);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero), today.To);
        Assert.Equal(AdminSiteRules.BeijingDay(Now), (today.From, today.To));

        var day = AdminMonitoringRules.ResolveWindow("24h", Now);
        Assert.Equal(("24h", Now.AddHours(-24), Now), (day.Window, day.From, day.To));

        var week = AdminMonitoringRules.ResolveWindow("7d", Now);
        Assert.Equal(("7d", Now.AddHours(-168), Now), (week.Window, week.From, week.To));

        // Failure counting looks for runs created nine days before the window and one day after it.
        foreach (var range in new[] { today, day, week })
            Assert.Equal(CollectionTaskStatusRules.FailureRunRange(range.From, range.To), (range.RunFrom, range.RunTo));
        Assert.Equal(Now.AddHours(-168).AddDays(-9), week.RunFrom);
    }

    [Fact]
    public void TodayChangesAtBeijingMidnight()
    {
        // 北京时间 2026-12-12 00:00 = UTC 2026-12-11 16:00。
        var midnight = new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);
        var before = AdminMonitoringRules.ResolveWindow("today", midnight.AddSeconds(-1));
        var after = AdminMonitoringRules.ResolveWindow("today", midnight.AddSeconds(1));

        Assert.Equal((midnight.AddDays(-1), midnight), (before.From, before.To));
        Assert.Equal((midnight, midnight.AddDays(1)), (after.From, after.To));
        // Same instant expressed in Beijing time: same day.
        Assert.Equal(after.From, AdminMonitoringRules.ResolveWindow("today", midnight.AddSeconds(1).ToOffset(TimeSpan.FromHours(8))).From);
    }

    [Theory]
    [InlineData("TODAY", "today")]
    [InlineData(" 7D ", "7d")]
    [InlineData("", "today")]
    public void WindowValuesAreTrimmedAndCaseInsensitive(string value, string expected)
        => Assert.Equal(expected, AdminMonitoringRules.ResolveWindow(value, Now).Window);

    [Theory]
    [InlineData("1d")]
    [InlineData("30d")]
    [InlineData("yesterday")]
    public void AnUnknownWindowIsAnInvalidQuery(string window)
        => AssertInvalidQuery(() => AdminMonitoringRules.ResolveWindow(window, Now));

    [Fact]
    public void PartDefaultsToAllAndOnlyAcceptsAllOrLive()
    {
        Assert.Equal("all", AdminMonitoringRules.NormalizePart(null));
        Assert.Equal("live", AdminMonitoringRules.NormalizePart("live"));
        AssertInvalidQuery(() => AdminMonitoringRules.NormalizePart("window"));
    }

    // ---- 轮次参数 ----

    [Fact]
    public void ActiveRunsHaveNoDefaultTimeRangeWhileFinishedAndAllDefaultToTheLast24Hours()
    {
        var active = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(), Now);
        Assert.Equal(["queued", "running"], active.Statuses);
        Assert.Null(active.From);
        Assert.Null(active.To);
        Assert.True(active.ExcludeSystemTenants);

        foreach (var state in new[] { "finished", "all" })
        {
            var filter = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: state), Now);
            Assert.Equal((Now.AddHours(-24), Now), (filter.From!.Value, filter.To!.Value));
        }
        Assert.Equal(AdminMonitoringRunStatuses.Finished,
            AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "finished"), Now).Statuses);
        Assert.Equal(AdminMonitoringRunStatuses.All,
            AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "all"), Now).Statuses);
    }

    [Fact]
    public void OneEndOfTheTimeRangeIsCompletedWith24Hours()
    {
        var to = Now.AddDays(-3);
        var onlyTo = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(To: to), Now);
        Assert.Equal((to.AddHours(-24), to), (onlyTo.From!.Value, onlyTo.To!.Value));

        var from = Now.AddDays(-3);
        var onlyFrom = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(From: from), Now);
        Assert.Equal((from, from.AddHours(24)), (onlyFrom.From!.Value, onlyFrom.To!.Value));

        // The completed end never goes past now.
        var recent = Now.AddHours(-2);
        var clipped = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(From: recent), Now);
        Assert.Equal((recent, Now), (clipped.From!.Value, clipped.To!.Value));

        // Exactly seven days is allowed.
        var week = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "all", From: Now.AddDays(-7), To: Now), Now);
        Assert.Equal(TimeSpan.FromDays(7), week.To!.Value - week.From!.Value);
    }

    [Fact]
    public void StatusIsIntersectedWithStateAndAnEmptyIntersectionIsAnEmptyPageNotAnError()
    {
        var both = AdminMonitoringRules.NormalizeRunQuery(
            new AdminMonitoringRunsQuery(State: "all", Status: ["failed", "running", "failed", " "]), Now);
        Assert.Equal(["running", "failed"], both.Statuses);
        Assert.False(both.IsEmpty);

        var none = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "active", Status: ["succeeded"]), Now);
        Assert.True(none.IsEmpty);

        var finishedOnly = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "finished", Status: ["CANCELLED", "queued"]), Now);
        Assert.Equal(["cancelled"], finishedOnly.Statuses);
    }

    [Fact]
    public void MinFailureRateKeepsOnlyFinishedStatusesAndStuckMinutesOnlyActiveOnes()
    {
        var rate = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "all", MinFailureRate: 0.5m), Now);
        Assert.Equal(AdminMonitoringRunStatuses.Finished, rate.Statuses);
        Assert.Equal(0.5m, rate.MinFailureRate);
        Assert.Null(rate.CreatedBefore);

        var stuck = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(StuckMinutes: 90), Now);
        Assert.Equal(AdminMonitoringRunStatuses.Active, stuck.Statuses);
        Assert.Equal(Now.AddMinutes(-90), stuck.CreatedBefore);

        // Bounds are inclusive.
        Assert.Equal(0m, AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "finished", MinFailureRate: 0m), Now).MinFailureRate);
        Assert.Equal(1m, AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(State: "finished", MinFailureRate: 1m), Now).MinFailureRate);
        Assert.Equal(Now.AddMinutes(-1), AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(StuckMinutes: 1), Now).CreatedBefore);
        Assert.Equal(Now.AddMinutes(-14_400), AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(StuckMinutes: 14_400), Now).CreatedBefore);

        // A status outside the filter's half leaves nothing: empty page.
        Assert.True(AdminMonitoringRules.NormalizeRunQuery(
            new AdminMonitoringRunsQuery(State: "all", Status: ["running"], MinFailureRate: 0.2m), Now).IsEmpty);
    }

    public static TheoryData<string, AdminMonitoringRunsQuery> InvalidRunQueries => new()
    {
        { "unknown state", new AdminMonitoringRunsQuery(State: "stuck") },
        { "unknown status", new AdminMonitoringRunsQuery(State: "all", Status: ["running", "timeout"]) },
        { "rate below 0", new AdminMonitoringRunsQuery(State: "finished", MinFailureRate: -0.01m) },
        { "rate above 1", new AdminMonitoringRunsQuery(State: "finished", MinFailureRate: 1.01m) },
        { "rate with active", new AdminMonitoringRunsQuery(State: "active", MinFailureRate: 0.5m) },
        { "rate with default state", new AdminMonitoringRunsQuery(MinFailureRate: 0.5m) },
        { "stuck below 1", new AdminMonitoringRunsQuery(StuckMinutes: 0) },
        { "stuck above 14400", new AdminMonitoringRunsQuery(StuckMinutes: 14_401) },
        { "stuck with finished", new AdminMonitoringRunsQuery(State: "finished", StuckMinutes: 30) },
        { "rate with stuck", new AdminMonitoringRunsQuery(State: "all", MinFailureRate: 0.5m, StuckMinutes: 30) },
        { "from equals to", new AdminMonitoringRunsQuery(State: "all", From: Now.AddHours(-1), To: Now.AddHours(-1)) },
        { "from after to", new AdminMonitoringRunsQuery(State: "all", From: Now, To: Now.AddHours(-1)) },
        { "only from, in the future", new AdminMonitoringRunsQuery(State: "all", From: Now.AddHours(1)) },
        { "span over 7 days", new AdminMonitoringRunsQuery(State: "all", From: Now.AddDays(-7).AddSeconds(-1), To: Now) },
        { "span over 7 days on active", new AdminMonitoringRunsQuery(From: Now.AddDays(-8), To: Now) },
        { "unknown provider", new AdminMonitoringRunsQuery(Provider: "openai") },
        { "android provider", new AdminMonitoringRunsQuery(Provider: "android_web") },
    };

    [Theory]
    [MemberData(nameof(InvalidRunQueries))]
    public void EveryInvalidRunParameterIsAnInvalidQuery(string because, AdminMonitoringRunsQuery query)
    {
        Assert.False(string.IsNullOrEmpty(because));
        AssertInvalidQuery(() => AdminMonitoringRules.NormalizeRunQuery(query, Now));
    }

    [Theory]
    [InlineData("cloro", "cloro")]
    [InlineData(" DOUBAO_API ", "doubao_api")]
    [InlineData("packy_yuanbao", "packy_yuanbao")]
    [InlineData("app_collector", "app_collector")]
    [InlineData("domestic_collector", "domestic_collector")]
    [InlineData("web_collector", "web_collector")]
    [InlineData("", null)]
    public void ProviderMustBeAKnownProviderAndIsNormalized(string provider, string? expected)
        => Assert.Equal(expected, AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(Provider: provider), Now).Provider);

    [Fact]
    public void TheProviderWhitelistIsTheSevenApiProvidersPlusAppWebAndDesktopWeb()
        => Assert.Equal(
            ["cloro", "doubao_api", "deepseek_api", "packy_qwen", "packy_glm", "packy_kimi", "packy_yuanbao", "app_collector", "web_collector", "domestic_collector"],
            AdminMonitoringRules.RunProviders);

    [Fact]
    public void AnExplicitTenantOverridesTheSystemTenantSwitch()
    {
        var tenant = Guid.NewGuid();
        Assert.True(AdminMonitoringRules.ExcludesSystemTenants(false, null));
        Assert.False(AdminMonitoringRules.ExcludesSystemTenants(true, null));
        Assert.False(AdminMonitoringRules.ExcludesSystemTenants(false, tenant));
        var filter = AdminMonitoringRules.NormalizeRunQuery(new AdminMonitoringRunsQuery(TenantId: tenant), Now);
        Assert.False(filter.ExcludeSystemTenants);
        Assert.Equal(tenant, filter.TenantId);
    }

    [Fact]
    public void FailureRateCountsEverythingButSuccessAndOnlyForFinishedRuns()
    {
        // 10 checks, 6 succeeded, 2 failed, 2 not collected: rate 0.4 — not collected counts.
        Assert.Equal(0.4, AdminMonitoringRules.RunFailureRate("partial_failed", 10, 6)!.Value, 10);
        Assert.Null(AdminMonitoringRules.RunFailureRate("running", 10, 6));
        Assert.Null(AdminMonitoringRules.RunFailureRate("failed", 0, 0));
        Assert.Equal(1.0, AdminMonitoringRules.RunFailureRate("cancelled", 4, 0));

        // Equal to the bound matches, also for decimals that are not exact in binary floating point.
        Assert.True(AdminMonitoringRules.MeetsMinFailureRate(10, 7, 0.3m));
        Assert.True(AdminMonitoringRules.MeetsMinFailureRate(4, 2, 0.5m));
        Assert.False(AdminMonitoringRules.MeetsMinFailureRate(10, 8, 0.3m));
        Assert.False(AdminMonitoringRules.MeetsMinFailureRate(0, 0, 0m));
    }

    [Fact]
    public void RunChecksDurationAndScheduleOrigin()
    {
        Assert.Equal(new AdminMonitoringRunChecks(10, 5, 2, 1, 2), AdminMonitoringRules.RunChecks(10, 5, 2, 1));
        // A desktop web run counts retryable tasks as failed: open never goes below zero.
        Assert.Equal(0, AdminMonitoringRules.RunChecks(3, 2, 2, 0).Open);

        var created = Now.AddMinutes(-30);
        Assert.Equal(600, AdminMonitoringRules.RunDurationSeconds("succeeded", created, created.AddSeconds(600.9), Now));
        Assert.Equal(1800, AdminMonitoringRules.RunDurationSeconds("running", created, null, Now));
        // A stale completed_at on a run that is running again is ignored.
        Assert.Equal(1800, AdminMonitoringRules.RunDurationSeconds("running", created, created.AddSeconds(5), Now));

        Assert.True(AdminMonitoringRules.IsFromSchedule("schedule:0123456789abcdef0123456789abcdef"));
        Assert.False(AdminMonitoringRules.IsFromSchedule("user:42"));
        Assert.False(AdminMonitoringRules.IsFromSchedule("Schedule:abc"));
        Assert.False(AdminMonitoringRules.IsFromSchedule(null));
    }

    // ---- 时隙参数 ----

    [Fact]
    public void TheSlotDateDefaultsToTodayInBeijingAndMapsToItsUtcRange()
    {
        var today = AdminMonitoringRules.ResolveSlotDate(null, Now);
        Assert.Equal(new DateOnly(2026, 12, 12), today.Date);
        Assert.Equal("2026-12-12", today.Text);
        Assert.Equal((new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero)),
            (today.From, today.To));

        // UTC 2026-12-11 17:00 is already 12-12 in Beijing.
        Assert.Equal(new DateOnly(2026, 12, 12), AdminMonitoringRules.ResolveSlotDate("", new DateTimeOffset(2026, 12, 11, 17, 0, 0, TimeSpan.Zero)).Date);

        var earliest = AdminMonitoringRules.ResolveSlotDate("2026-11-12", Now);
        Assert.Equal((new DateTimeOffset(2026, 11, 11, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 12, 16, 0, 0, TimeSpan.Zero)),
            (earliest.From, earliest.To));
    }

    [Theory]
    [InlineData("2026/12/12")]
    [InlineData("20261212")]
    [InlineData("2026-12-32")]
    [InlineData("2026-12-12T00:00")]
    public void ASlotDateInAnotherFormatIsAnInvalidQuery(string date)
        => AssertInvalidQuery(() => AdminMonitoringRules.ResolveSlotDate(date, Now));

    [Fact]
    public void ASlotDateMoreThan30DaysAgoIsAnInvalidQuery()
        => AssertInvalidQuery(() => AdminMonitoringRules.ResolveSlotDate("2026-11-11", Now));

    [Fact]
    public void ASlotDateAfterTodayInBeijingIsAnInvalidQuery()
    {
        AssertInvalidQuery(() => AdminMonitoringRules.ResolveSlotDate("2026-12-13", Now));
        // Just before Beijing midnight the next day is still in the future.
        AssertInvalidQuery(() => AdminMonitoringRules.ResolveSlotDate("2026-12-13", new DateTimeOffset(2026, 12, 12, 15, 59, 59, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2026, 12, 13),
            AdminMonitoringRules.ResolveSlotDate("2026-12-13", new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero)).Date);
    }

    [Fact]
    public void KindOutcomeAndSkipCodeParameters()
    {
        Assert.Null(AdminMonitoringRules.NormalizeKind(null));
        Assert.Null(AdminMonitoringRules.NormalizeKind(" "));
        Assert.Equal("app", AdminMonitoringRules.NormalizeKind("APP"));
        Assert.Equal("domestic", AdminMonitoringRules.NormalizeKind("Domestic"));
        AssertInvalidQuery(() => AdminMonitoringRules.NormalizeKind("night"));

        Assert.Empty(AdminMonitoringRules.NormalizeOutcomes(null));
        Assert.Equal(["overdue", "not_collected"], AdminMonitoringRules.NormalizeOutcomes(["overdue", "not_collected", "overdue", ""]));
        AssertInvalidQuery(() => AdminMonitoringRules.NormalizeOutcomes(["failed", "cancelled"]));

        Assert.Null(AdminMonitoringRules.NormalizeSkipCode("  "));
        Assert.Equal("TENANT_FROZEN", AdminMonitoringRules.NormalizeSkipCode(" TENANT_FROZEN "));
        Assert.Equal(new string('A', 64), AdminMonitoringRules.NormalizeSkipCode(new string('A', 64)));
        AssertInvalidQuery(() => AdminMonitoringRules.NormalizeSkipCode(new string('A', 65)));
    }

    // ---- 成功率、分组、失败原因 ----

    [Fact]
    public void TheSuccessRateIsEmptyWhenThereIsNothingToDivideBy()
    {
        Assert.Null(AdminMonitoringRules.SuccessRate(0, 0, 0));
        Assert.Equal(1.0, AdminMonitoringRules.SuccessRate(5, 0, 0));
        Assert.Equal(0.0, AdminMonitoringRules.SuccessRate(0, 3, 1));
        Assert.Equal(0.6, AdminMonitoringRules.SuccessRate(6, 3, 1)!.Value, 10);
    }

    [Theory]
    [InlineData("cloro", "api")]
    [InlineData("doubao_api", "api")]
    [InlineData("unknown", "api")]
    [InlineData("app_collector", "app")]
    [InlineData("domestic_collector", "web")]
    [InlineData("web_collector", "web")]
    public void ChannelLabelsFollowMonitoringProviders(string provider, string channel)
        => Assert.Equal(channel, AdminMonitoringRules.Channel(provider));

    // design 14.3 of 12-23-domestic-channel-unify: a platform target has no channel of its own and must not be taken for an official interface.
    [Fact]
    public void APlatformTargetHasNoChannelLabel()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AdminMonitoringRules.Channel(DomesticPlatformDefinition.Provider));
        Assert.DoesNotContain(DomesticPlatformDefinition.Provider, AdminMonitoringRules.RunProviders);
        foreach (var channel in AdminMonitoringChannels.All)
            Assert.All(AdminMonitoringRules.ChannelProviders(channel), provider => Assert.Equal(channel, AdminMonitoringRules.Channel(provider)));
        Assert.Empty(AdminMonitoringRules.ChannelProviders("api"));
    }

    // Platform first, channel below it (12-23-domestic-channel-unify design 10; it was channel, model, provider).
    [Fact]
    public void RowsAreGroupedByPlatformInCatalogOrderThenByChannel()
    {
        Assert.Equal("unknown", AdminMonitoringRules.GroupProvider(null));
        Assert.Equal("unknown", AdminMonitoringRules.GroupProvider("  "));
        Assert.Equal("cloro", AdminMonitoringRules.GroupProvider(" cloro "));

        (string PlatformKey, string Channel, string Row)[] rows =
        [
            ("doubao", "web", "w1"), ("mystery-model", "api", "m"), ("chatgpt", "api", "g"), ("doubao", "api", "a1"), ("kimi", "app", "k"), ("doubao", "app", "p1"),
        ];
        var grouped = AdminMonitoringRules.GroupByPlatform(rows, (platform, channels) => $"{platform}:{string.Join("+", channels)}");
        Assert.Equal(["doubao:a1+p1+w1", "kimi:k", "chatgpt:g", "mystery-model:m"], grouped);
        Assert.Equal(["api", "app", "web"], AdminMonitoringRules.OrderChannels(["web", "app", "web", "api"]));
        Assert.Empty(AdminMonitoringRules.OrderChannels([]));
    }

    [Fact]
    public void FailureReasonsAreMergedByCodeAndCategoryAndCutToTheTopTen()
    {
        var rows = new List<AdminMonitoringFailureRow>
        {
            // Same code and category from two providers merge; providers are deduplicated and sorted.
            new("CLORO_TIMEOUT", "failed", "cloro", 30), new("CLORO_TIMEOUT", "failed", "packy_kimi", 5),
            new("CLORO_TIMEOUT", "failed", "cloro", 1),
            // Same code, other category: a separate row.
            new("CLORO_TIMEOUT", "not_collected", "app_collector", 2),
            // Empty and null codes are both UNKNOWN.
            new(null, "failed", "doubao_api", 4), new("", "failed", "deepseek_api", 4),
            new("ZERO", "failed", "cloro", 0),
        };
        // Nine single-provider codes with 3 each: ties resolved by code.
        for (var index = 9; index >= 1; index--) rows.Add(new($"CODE_{index}", "failed", "cloro", 3));

        var top = AdminMonitoringRules.TopFailureReasons(rows);

        Assert.Equal(10, top.Count);
        Assert.Equal(("CLORO_TIMEOUT", "failed", 36L), (top[0].Code, top[0].Category, top[0].Count));
        Assert.Equal(["cloro", "packy_kimi"], top[0].Providers);
        Assert.Equal(("UNKNOWN", "failed", 8L), (top[1].Code, top[1].Category, top[1].Count));
        Assert.Equal(["deepseek_api", "doubao_api"], top[1].Providers);
        Assert.Equal(["CODE_1", "CODE_2", "CODE_3", "CODE_4", "CODE_5", "CODE_6", "CODE_7", "CODE_8"],
            top.Skip(2).Select(reason => reason.Code));
        // CODE_9 (3) and the not_collected CLORO_TIMEOUT (2) are cut; zero counts never appear.
        Assert.DoesNotContain(top, reason => reason.Code is "CODE_9" or "ZERO");
        Assert.DoesNotContain(top, reason => reason.Category == "not_collected");

        Assert.Equal("failed", AdminMonitoringRules.FailureCategory("failed"));
        Assert.Equal("not_collected", AdminMonitoringRules.FailureCategory("cancelled"));
        Assert.Null(AdminMonitoringRules.FailureCategory("succeeded"));
    }

    [Fact]
    public void TiedFailureReasonsAreOrderedByCodeThenCategory()
    {
        var top = AdminMonitoringRules.TopFailureReasons(
        [
            new("B", "not_collected", "app_collector", 2), new("B", "failed", "cloro", 2), new("A", "not_collected", "app_collector", 2),
        ]);
        Assert.Equal([("A", "not_collected"), ("B", "failed"), ("B", "not_collected")], top.Select(reason => (reason.Code, reason.Category)));
    }

    [Fact]
    public void TheMostFrequentKeyBreaksTiesByCode()
    {
        Assert.Equal("CREDIT_INSUFFICIENT", AdminMonitoringRules.MostFrequent(
            [("TENANT_FROZEN", 2), ("CREDIT_INSUFFICIENT", 2), ("overdue", 1)]));
        // Counts of the same key add up before comparing.
        Assert.Equal("overdue", AdminMonitoringRules.MostFrequent([("failed", 3), ("overdue", 2), ("overdue", 2)]));
        Assert.Null(AdminMonitoringRules.MostFrequent([]));
        Assert.Null(AdminMonitoringRules.MostFrequent([("failed", 0)]));
    }

    private static void AssertInvalidQuery(Action action)
    {
        var exception = Assert.Throws<CollectorStoreException>(action);
        Assert.Equal("INVALID_QUERY", exception.Code);
        Assert.Equal(400, exception.StatusCode);
    }
}
