using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 计划时隙列表、当天汇总与逾期计划（Trellis 12-12-admin-monitoring-overview，第 4 波）在隔离库上的行为：9 种执行结果与规则层逐条一致、
/// skipCode 只匹配被跳过的时隙、汇总与全量 items 一致、「正常跳过」名单、各筛选项、日期边界、异常租户截断、系统租户、翻页、逾期计划。
/// 「现在」是北京时间 2026-08-20 12:00；每个用例开始时库里只有系统租户的迁移种子。
/// </summary>
[Collection(AdminMonitoringSqlCollection.Name)]
public sealed class AdminMonitoringSlotsSqlTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 20, 4, 0, 0, TimeSpan.Zero);
    // 北京时间 2026-08-20 00:00。
    private static readonly DateTimeOffset Midnight = new(2026, 8, 19, 16, 0, 0, TimeSpan.Zero);
    private const string Main = PromptMonitoringIdentity.ScheduleName;
    private const string Night = PromptMonitoringIdentity.NightScheduleName;
    private const string AppPlan = PromptMonitoringIdentity.AppScheduleName;
    private const string AppEvening = PromptMonitoringIdentity.AppEveningScheduleName;
    private const string WebPlan = PromptMonitoringIdentity.WebScheduleName;

    // 验收标准（9 种执行结果）：每种各造一条时隙（含 15 分钟边界），接口返回的 outcome / problem 与 AdminMonitoringRules 对同一批数据的判定逐条一致；
    // outcome 多值筛选；skipCode 不匹配 completed 时隙上的说明码，说明码出现在 noteCode。
    [AdminMonitoringDatabaseFact]
    public async Task NineOutcomesMatchTheRulesAndSkipCodeOnlyMatchesSkippedSlots()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var f = await Fixture.CreateAsync(s, "执行结果");
        var schedule = await s.ScheduleAsync(f.Tenant, f.Site, Main);
        var expected = new Dictionary<Guid, string>
        {
            [await f.SlotAsync(schedule, "pending", Now.AddMinutes(-5))] = "pending",
            [await f.SlotAsync(schedule, "pending", Now.AddMinutes(-15))] = "overdue",
            [await f.SlotAsync(schedule, "pending", Now.AddMinutes(-15).AddTicks(10))] = "pending",
            [await f.SlotAsync(schedule, "pending", Midnight)] = "overdue",
            [await f.SlotAsync(schedule, "skipped", Now.AddHours(-1), code: "MONITORING_NOT_DUE")] = "skipped",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-1), code: "MONITORING_NOT_DUE", message: "部分目标被裁掉")] = "completed",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-2), run: "queued")] = "running",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-2), run: "running")] = "running",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-3), run: "succeeded")] = "succeeded",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-3), run: "partial_failed")] = "partial_failed",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-4), run: "failed")] = "failed",
            [await f.SlotAsync(schedule, "completed", Now.AddHours(-4), run: "cancelled")] = "not_collected",
        };
        var store = s.Store(Now);
        var page = await store.ListScheduleSlotsAsync(new(Limit: 100));
        Assert.Equal("2026-08-20", page.Date);
        Assert.Equal(expected.Count, page.Items.Count);
        Assert.Equal(AdminMonitoringSlotOutcomes.All.Order(), expected.Values.Distinct().Order());
        foreach (var item in page.Items)
        {
            Assert.Equal(expected[item.SlotId], item.Outcome);
            Assert.Equal(AdminMonitoringRules.SlotOutcome(item.Status, item.CreatedAt, item.Run is not null, item.Run?.Status, Now), item.Outcome);
            Assert.Equal(AdminMonitoringRules.IsProblem(item.Outcome, item.Status, item.SkipCode ?? item.NoteCode), item.Problem);
        }
        Assert.Equal(["failed", "not_collected", "overdue", "overdue", "partial_failed"],
            page.Items.Where(item => item.Problem).Select(item => item.Outcome).Order(StringComparer.Ordinal));

        // 每种执行结果单独筛选，以及多值筛选。
        foreach (var outcome in AdminMonitoringSlotOutcomes.All)
            Assert.Equal(expected.Where(pair => pair.Value == outcome).Select(pair => pair.Key).Order(),
                (await store.ListScheduleSlotsAsync(new(Outcome: [outcome]))).Items.Select(item => item.SlotId).Order());
        Assert.Equal(expected.Where(pair => pair.Value is "running" or "failed").Select(pair => pair.Key).Order(),
            (await store.ListScheduleSlotsAsync(new(Outcome: ["running", " FAILED ", "running"]))).Items.Select(item => item.SlotId).Order());

        // skipCode：只匹配被跳过的时隙；completed 时隙上相同的码在 noteCode 里，不被匹配。
        var skipped = Assert.Single((await store.ListScheduleSlotsAsync(new(SkipCode: "MONITORING_NOT_DUE"))).Items);
        Assert.Equal(("skipped", "MONITORING_NOT_DUE", (string?)null), (skipped.Status, skipped.SkipCode, skipped.NoteCode));
        var noted = page.Items.Single(item => item.Status == "completed" && item.Run is null);
        Assert.Equal(((string?)null, (string?)null, "MONITORING_NOT_DUE", "部分目标被裁掉", false),
            (noted.SkipCode, noted.SkipMessage, noted.NoteCode, noted.NoteMessage, noted.Problem));
        // skipCode 原样比较，大小写不同不匹配。
        Assert.Empty((await store.ListScheduleSlotsAsync(new(SkipCode: "monitoring_not_due"))).Items);

        // 关联轮次的检测汇总取轮次行。
        var withRun = page.Items.Single(item => item.Outcome == "partial_failed");
        Assert.Equal(("partial_failed", new AdminMonitoringSlotRunChecks(4, 2, 1)), (withRun.Run!.Status, withRun.Run.Checks));

        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(Outcome: ["late"])));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(Kind: "weekly")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(SkipCode: new string('X', 65))));
        await AdminUsersSql.AssertCodeAsync("INVALID_LIMIT", 400, () => store.ListScheduleSlotsAsync(new(Limit: 0)));
        await AdminUsersSql.AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListScheduleSlotsAsync(new(Cursor: "nope")));
    }

    // summary 的原因分布、计划类型 × 执行结果、异常租户与不带筛选翻完全部 items 后自行统计的结果一致；「正常跳过」名单内的 4 个码不算异常，
    // 名单外的未知码、空码、MONITORING_SELECTION_EMPTY、MONITORING_ACTIVATION_PENDING 都算异常。
    [AdminMonitoringDatabaseFact]
    public async Task TheSummaryEqualsTheFullItemListAndFollowsTheNormalSkipList()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var a = await Fixture.CreateAsync(s, "汇总甲");
        var b = await Fixture.CreateAsync(s, "汇总乙");
        var aMain = await s.ScheduleAsync(a.Tenant, a.Site, Main);
        var aApp = await s.ScheduleAsync(a.Tenant, a.Site, AppPlan);
        var aCustom = await s.ScheduleAsync(a.Tenant, a.Site, "客户自建");
        var bNight = await s.ScheduleAsync(b.Tenant, b.Site, Night);
        var bEvening = await s.ScheduleAsync(b.Tenant, b.Site, AppEvening);
        var codes = new string?[]
        {
            "MONITORING_NOT_DUE", "MONITORING_ALREADY_COLLECTED", "INITIAL_RUN_ALREADY_EXECUTED", "SCHEDULE_DISABLED", "TENANT_FROZEN",
            "CREDIT_INSUFFICIENT", "SOMETHING_NEW", null, "MONITORING_SELECTION_EMPTY", "MONITORING_ACTIVATION_PENDING",
        };
        var minute = 0;
        DateTimeOffset Next() => Midnight.AddMinutes(++minute);
        foreach (var code in codes)
        {
            await a.SlotAsync(aMain, "skipped", Next(), code: code);
            await b.SlotAsync(bNight, "skipped", Next(), code: code);
        }
        await a.SlotAsync(aMain, "skipped", Next(), code: "MONITORING_NOT_DUE");
        await a.SlotAsync(aApp, "completed", Next(), run: "succeeded");
        await a.SlotAsync(aApp, "completed", Next(), run: "partial_failed");
        await a.SlotAsync(aCustom, "pending", Next());
        await a.SlotAsync(aCustom, "completed", Next());
        await b.SlotAsync(bEvening, "completed", Next(), run: "cancelled");
        await b.SlotAsync(bEvening, "pending", Now.AddMinutes(-1));
        var clock = new AuthLoginThrottleTests.ManualTimeProvider(Now);
        var store = new Jogeoai.Infrastructure.AdminMonitoringStore(s.Database, clock);

        var items = new List<AdminMonitoringSlotItem>();
        AdminMonitoringSlotSummary? summary = null;
        string? cursor = null;
        do
        {
            var page = await store.ListScheduleSlotsAsync(new(Limit: 3, Cursor: cursor));
            items.AddRange(page.Items);
            summary ??= page.Summary;
            Assert.Equal(summary, page.Summary);
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(27, items.Count);
        Assert.Equal(items.Count, items.Select(item => item.SlotId).Distinct().Count());

        // byKind：固定五行（12-23-domestic-channel-unify design 10 新增 domestic），与 items 自行统计一致。
        Assert.Equal(["daily", "domestic", "app", "web", "custom"], summary!.ByKind.Select(row => row.Kind));
        foreach (var row in summary.ByKind)
        {
            var mine = items.Where(item => item.Schedule.Kind == row.Kind).ToArray();
            long Count(string outcome) => mine.Count(item => item.Outcome == outcome);
            Assert.Equal((mine.Length, mine.Count(item => item.Problem)), ((int)row.Total, (int)row.Problem));
            Assert.Equal(new AdminMonitoringSlotOutcomeCounts(Count("pending"), Count("overdue"), Count("skipped"), Count("running"),
                Count("succeeded"), Count("partial_failed"), Count("failed"), Count("not_collected"), Count("completed")), row.Outcomes);
        }
        Assert.Equal([21L, 0L, 4L, 0L, 2L], summary.ByKind.Select(row => row.Total));

        // skipReasons：只统计被跳过的时隙，空码为 UNKNOWN，normal 只对名单内的 4 个码为真。
        var reasons = items.Where(item => item.Outcome == "skipped")
            .GroupBy(item => AdminMonitoringRules.SkipReasonCode(item.SkipCode))
            .Select(group => new AdminMonitoringSkipReason(group.Key, group.Count(), group.Select(item => item.Tenant.TenantId).Distinct().Count(),
                AdminMonitoringRules.NormalSkipCodes.Contains(group.Key)))
            .OrderByDescending(reason => reason.Count).ThenBy(reason => reason.Code, StringComparer.Ordinal).ToArray();
        Assert.Equal(reasons, summary.SkipReasons);
        Assert.Equal(("MONITORING_NOT_DUE", 3L, 2L, true), (summary.SkipReasons[0].Code, summary.SkipReasons[0].Count, summary.SkipReasons[0].Tenants,
            summary.SkipReasons[0].Normal));
        var normal = summary.SkipReasons.Where(reason => reason.Normal).Select(reason => reason.Code).Order(StringComparer.Ordinal);
        Assert.Equal(["INITIAL_RUN_ALREADY_EXECUTED", "MONITORING_ALREADY_COLLECTED", "MONITORING_NOT_DUE", "SCHEDULE_DISABLED"], normal);
        Assert.Equal(["CREDIT_INSUFFICIENT", "MONITORING_ACTIVATION_PENDING", "MONITORING_SELECTION_EMPTY", "SOMETHING_NEW", "TENANT_FROZEN", "UNKNOWN"],
            summary.SkipReasons.Where(reason => !reason.Normal).Select(reason => reason.Code).Order(StringComparer.Ordinal));

        // 每条时隙的 problem：名单内的码为否，其余跳过为是。
        foreach (var item in items.Where(item => item.Outcome == "skipped"))
            Assert.Equal(!AdminMonitoringRules.NormalSkipCodes.Contains(item.SkipCode), item.Problem);

        // 异常租户：两个租户各 6 个异常跳过；甲另有 partial_failed 与 overdue（自建计划的 pending 已超过 15 分钟），乙另有 not_collected。
        // 按异常时隙数倒序；每个原因各 1 条，并列按原因取字典序最小。
        var problems = items.Where(item => item.Problem).GroupBy(item => item.Tenant.TenantId).ToDictionary(group => group.Key, group => group.Count());
        Assert.Equal((8, 7), (problems[a.Tenant], problems[b.Tenant]));
        Assert.Equal(2L, summary.ProblemTenantCount);
        Assert.Equal([(a.Tenant, 8L, "CREDIT_INSUFFICIENT"), (b.Tenant, 7L, "CREDIT_INSUFFICIENT")],
            summary.ProblemTenants.Select(tenant => (tenant.Tenant.TenantId, tenant.ProblemSlots, tenant.TopReason)));

        // problemOnly 返回的正是 problem = true 的那些。
        Assert.Equal(items.Where(item => item.Problem).Select(item => item.SlotId).Order(),
            (await store.ListScheduleSlotsAsync(new(ProblemOnly: true, Limit: 100))).Items.Select(item => item.SlotId).Order());

        // 汇总走 30 秒缓存，items 不缓存：新加一条后 items 立即变化，汇总在 30 秒后才变。
        await a.SlotAsync(aMain, "skipped", Next(), code: "TENANT_FROZEN");
        var cached = await store.ListScheduleSlotsAsync(new(Limit: 100));
        Assert.Equal((28, summary), (cached.Items.Count, cached.Summary));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(summary, (await store.ListScheduleSlotsAsync(new(Limit: 1))).Summary);
        clock.Advance(TimeSpan.FromSeconds(1));
        var later = await store.ListScheduleSlotsAsync(new(Limit: 1));
        Assert.Equal(22L, later.Summary.ByKind[0].Total);
    }

    // kind、outcome、problemOnly、tenantId、siteId 各一例；保留名大小写不同的计划算 custom；variant 与 instant。
    [AdminMonitoringDatabaseFact]
    public async Task FiltersKindsVariantsAndInstantSlots()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var a = await Fixture.CreateAsync(s, "筛选甲");
        var b = await Fixture.CreateAsync(s, "筛选乙");
        var aSecond = await s.BrandAsync(a.Tenant, "筛选甲二");
        var main = await s.ScheduleAsync(a.Tenant, a.Site, Main);
        var night = await s.ScheduleAsync(a.Tenant, aSecond, Night);
        var app = await s.ScheduleAsync(b.Tenant, b.Site, AppPlan);
        var evening = await s.ScheduleAsync(b.Tenant, b.Site, AppEvening);
        var shouting = await s.ScheduleAsync(b.Tenant, b.Site, Main.ToUpperInvariant());
        var web = await s.ScheduleAsync(b.Tenant, b.Site, WebPlan);
        var domestic = await s.ScheduleAsync(b.Tenant, b.Site, PromptMonitoringIdentity.DomesticScheduleName);
        var webShouting = await s.ScheduleAsync(b.Tenant, b.Site, WebPlan.ToUpperInvariant());
        var mainSlot = await a.SlotAsync(main, "completed", Midnight.AddHours(1), run: "succeeded", key: "20260820T0901");
        var nightSlot = await a.SlotAsync(night, "skipped", Midnight.AddHours(2), code: "SCHEDULE_DISABLED", key: "20260820T0005");
        var appSlot = await b.SlotAsync(app, "completed", Midnight.AddHours(3), run: "failed", key: "20260820T0911");
        var instant = await b.SlotAsync(app, "pending", Midnight.AddHours(4), key: "20260820T101530");
        var catchUp = await b.SlotAsync(evening, "completed", Midnight.AddHours(5), key: "20260820T1015");
        var custom = await b.SlotAsync(shouting, "skipped", Midnight.AddHours(6), code: "TENANT_FROZEN", key: "20260820T0901");
        // 12-21-web-channel-monitoring：网页端计划为 web；15 位键同样是即时 / 补采时隙；大小写不同的网页保留名仍算 custom。
        var webSlot = await b.SlotAsync(web, "completed", Midnight.AddHours(7), run: "succeeded", key: "20260820T0901");
        var webInstant = await b.SlotAsync(web, "completed", Midnight.AddHours(8), run: "succeeded", key: "20260820T101530");
        var webCustom = await b.SlotAsync(webShouting, "completed", Midnight.AddHours(9), run: "succeeded", key: "20260820T0901");
        // 12-23-domestic-channel-unify：国内平台计划为 domestic，15 位键是即时 / 补采时隙。
        var domesticSlot = await b.SlotAsync(domestic, "completed", Midnight.AddHours(10), run: "succeeded", key: "20260820T1201");
        var domesticInstant = await b.SlotAsync(domestic, "completed", Midnight.AddHours(11), run: "succeeded", key: "20260820T121530");
        var store = s.Store(Now);
        async Task<Guid[]> Ids(AdminMonitoringSlotsQuery query) => (await store.ListScheduleSlotsAsync(query)).Items.Select(item => item.SlotId).ToArray();

        Assert.Equal([domesticInstant, domesticSlot], await Ids(new(Kind: "domestic")));
        Assert.Equal([nightSlot, mainSlot], await Ids(new(Kind: "daily")));
        Assert.Equal([catchUp, instant, appSlot], await Ids(new(Kind: " APP ")));
        Assert.Equal([webCustom, custom], await Ids(new(Kind: "custom")));
        Assert.Equal([webInstant, webSlot], await Ids(new(Kind: " Web ")));
        Assert.Equal([custom, instant, appSlot], await Ids(new(ProblemOnly: true)));
        Assert.Equal([custom, appSlot], await Ids(new(ProblemOnly: true, Outcome: ["skipped", "failed"])));
        Assert.Equal([nightSlot, mainSlot], await Ids(new(TenantId: a.Tenant)));
        Assert.Equal([nightSlot], await Ids(new(SiteId: aSecond)));
        Assert.Empty(await Ids(new(TenantId: b.Tenant, SiteId: aSecond)));
        Assert.Equal([appSlot], await Ids(new(TenantId: b.Tenant, Kind: "app", Outcome: ["failed"])));

        var rows = (await store.ListScheduleSlotsAsync(new())).Items.ToDictionary(item => item.SlotId);
        Assert.Equal(("daily", "main", false), (rows[mainSlot].Schedule.Kind, rows[mainSlot].Schedule.Variant, rows[mainSlot].Instant));
        Assert.Equal(("daily", "night", false), (rows[nightSlot].Schedule.Kind, rows[nightSlot].Schedule.Variant, rows[nightSlot].Instant));
        Assert.Equal(("app", "app", false), (rows[appSlot].Schedule.Kind, rows[appSlot].Schedule.Variant, rows[appSlot].Instant));
        Assert.Equal(("app", "app", true), (rows[instant].Schedule.Kind, rows[instant].Schedule.Variant, rows[instant].Instant));
        // A 13-character key is a regular slot whatever its minute (12-16-monitoring-round-time-api: round times are configurable);
        // only the 15-character keys of instant and backfill slots are marked.
        Assert.Equal(("app", "app_evening", false), (rows[catchUp].Schedule.Kind, rows[catchUp].Schedule.Variant, rows[catchUp].Instant));
        Assert.Equal(("custom", "custom", false, Main.ToUpperInvariant()),
            (rows[custom].Schedule.Kind, rows[custom].Schedule.Variant, rows[custom].Instant, rows[custom].Schedule.Name));
        Assert.Equal(("web", "web", false), (rows[webSlot].Schedule.Kind, rows[webSlot].Schedule.Variant, rows[webSlot].Instant));
        Assert.Equal(("web", "web", true), (rows[webInstant].Schedule.Kind, rows[webInstant].Schedule.Variant, rows[webInstant].Instant));
        Assert.Equal(("domestic", "domestic", false), (rows[domesticSlot].Schedule.Kind, rows[domesticSlot].Schedule.Variant, rows[domesticSlot].Instant));
        Assert.Equal(("domestic", "domestic", true), (rows[domesticInstant].Schedule.Kind, rows[domesticInstant].Schedule.Variant, rows[domesticInstant].Instant));
        Assert.Equal(("custom", "custom", false), (rows[webCustom].Schedule.Kind, rows[webCustom].Schedule.Variant, rows[webCustom].Instant));
        // 其余字段。
        var item = rows[appSlot];
        Assert.Equal((b.Tenant, "AM 筛选乙", b.Site, "AM 筛选乙品牌", app, "20260820T0911", "Asia/Shanghai", Midnight.AddHours(3), 2),
            (item.Tenant.TenantId, item.Tenant.Name, item.Site.SiteId, item.Site.Name, item.Schedule.ScheduleId, item.LocalSlotKey, item.TimeZone,
                item.CreatedAt, item.MissedSlots));
        // 汇总不受筛选影响（D7）。
        var whole = (await store.ListScheduleSlotsAsync(new())).Summary;
        Assert.Equal(whole, (await store.ListScheduleSlotsAsync(new(Kind: "daily", TenantId: a.Tenant, SiteId: aSecond, ProblemOnly: true))).Summary);
        Assert.Equal([2L, 2L, 3L, 2L, 2L], whole.ByKind.Select(row => row.Total));
    }

    // 日期：北京时间 0 点前后各一条时隙分属两天；最早 30 天前；晚于今天、格式不对报错；缺省为今天。
    [AdminMonitoringDatabaseFact]
    public async Task SlotsAreFiledByBeijingDateWithinThirtyDays()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var f = await Fixture.CreateAsync(s, "日期");
        var schedule = await s.ScheduleAsync(f.Tenant, f.Site, Main);
        var before = await f.SlotAsync(schedule, "completed", Midnight.AddTicks(-10));
        var at = await f.SlotAsync(schedule, "completed", Midnight);
        var oldest = await f.SlotAsync(schedule, "skipped", Midnight.AddDays(-30), code: "TENANT_FROZEN");
        var tooOld = await f.SlotAsync(schedule, "skipped", Midnight.AddDays(-30).AddTicks(-10), code: "TENANT_FROZEN");
        var store = s.Store(Now);
        async Task<Guid[]> Ids(string? date) => (await store.ListScheduleSlotsAsync(new(Date: date))).Items.Select(item => item.SlotId).ToArray();

        Assert.Equal([at], await Ids(null));
        Assert.Equal([at], await Ids("2026-08-20"));
        Assert.Equal([before], await Ids("2026-08-19"));
        Assert.Equal([oldest], await Ids("2026-07-21"));
        Assert.Equal("2026-07-21", (await store.ListScheduleSlotsAsync(new(Date: "2026-07-21"))).Date);
        Assert.Equal(1L, (await store.ListScheduleSlotsAsync(new(Date: "2026-07-21"))).Summary.ProblemTenantCount);
        Assert.NotEqual(Guid.Empty, tooOld);
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(Date: "2026-07-20")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(Date: "2026-08-21")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListScheduleSlotsAsync(new(Date: "2026/08/20")));
        // 北京时间 0 点之前（UTC 已是 19 日 15:59），今天是 19 日。
        Assert.Equal("2026-08-19", (await s.Store(Midnight.AddTicks(-10)).ListScheduleSlotsAsync(new())).Date);
    }

    // 异常租户超过 50 个时截断，problemTenantCount 是真实总数；按异常时隙数倒序；topReason 取最多的原因（并列取字典序最小）。
    [AdminMonitoringDatabaseFact]
    public async Task ProblemTenantsAreTruncatedAtFiftyWithTheRealCount()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var worst = await Fixture.CreateAsync(s, "异常最多");
        var worstPlan = await s.ScheduleAsync(worst.Tenant, worst.Site, Main);
        await worst.SlotAsync(worstPlan, "completed", Midnight.AddHours(1), run: "failed");
        await worst.SlotAsync(worstPlan, "completed", Midnight.AddHours(1), run: "failed");
        await worst.SlotAsync(worstPlan, "skipped", Midnight.AddHours(1), code: "TENANT_FROZEN");
        var tie = await Fixture.CreateAsync(s, "并列");
        var tiePlan = await s.ScheduleAsync(tie.Tenant, tie.Site, AppPlan);
        await tie.SlotAsync(tiePlan, "pending", Midnight.AddHours(1));
        await tie.SlotAsync(tiePlan, "skipped", Midnight.AddHours(1), code: "CREDIT_INSUFFICIENT");
        for (var index = 0; index < 51; index++)
        {
            var other = await Fixture.CreateAsync(s, $"其他{index:D2}");
            await other.SlotAsync(await s.ScheduleAsync(other.Tenant, other.Site, Main), "skipped", Midnight.AddHours(2), code: null);
        }
        // 正常跳过的租户不算异常租户。
        var fine = await Fixture.CreateAsync(s, "正常");
        await fine.SlotAsync(await s.ScheduleAsync(fine.Tenant, fine.Site, Main), "skipped", Midnight.AddHours(2), code: "MONITORING_NOT_DUE");

        var summary = (await s.Store(Now).ListScheduleSlotsAsync(new())).Summary;
        Assert.Equal(53L, summary.ProblemTenantCount);
        Assert.Equal(50, summary.ProblemTenants.Count);
        Assert.Equal((worst.Tenant, 3L, "failed"), (summary.ProblemTenants[0].Tenant.TenantId, summary.ProblemTenants[0].ProblemSlots, summary.ProblemTenants[0].TopReason));
        Assert.Equal((tie.Tenant, 2L, "CREDIT_INSUFFICIENT"), (summary.ProblemTenants[1].Tenant.TenantId, summary.ProblemTenants[1].ProblemSlots, summary.ProblemTenants[1].TopReason));
        Assert.All(summary.ProblemTenants.Skip(2), tenant => Assert.Equal((1L, "UNKNOWN"), (tenant.ProblemSlots, tenant.TopReason)));
        // 同数量按租户名排序：截掉的是名称最大的那一个。
        Assert.Equal(Enumerable.Range(0, 48).Select(index => $"AM 其他{index:D2}"), summary.ProblemTenants.Skip(2).Select(tenant => tenant.Tenant.Name));
        Assert.DoesNotContain(summary.ProblemTenants, tenant => tenant.Tenant.TenantId == fine.Tenant);
        Assert.Equal(new AdminMonitoringSkipReason("UNKNOWN", 51, 51, false), summary.SkipReasons[0]);
    }

    // 系统租户默认不进 summary 和 items；开关打开时进入；显式传系统租户的 tenantId 时 items 照常返回（验收标准 7），summary 只看开关。
    [AdminMonitoringDatabaseFact]
    public async Task SystemTenantsFollowTheSwitchUnlessNamedExplicitly()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var f = await Fixture.CreateAsync(s, "普通");
        var regular = await f.SlotAsync(await s.ScheduleAsync(f.Tenant, f.Site, Main), "completed", Midnight.AddHours(1), run: "succeeded");
        var systemSite = await s.BrandAsync(FreeCheckDefinition.TenantId, "免费体检");
        var systemFixture = new Fixture(s, FreeCheckDefinition.TenantId, systemSite);
        var systemPlan = await s.ScheduleAsync(FreeCheckDefinition.TenantId, systemSite, AppPlan, nextSlotAt: Now.AddHours(-1));
        var system = await systemFixture.SlotAsync(systemPlan, "skipped", Midnight.AddHours(2), code: "APP_CHANNEL_NOT_OPEN");
        // 已删除租户的时隙与逾期计划在任何开关、任何显式 tenantId 下都不出现（下面 closed / open 的计数同时覆盖它）。
        var gone = await Fixture.CreateAsync(s, "已删除");
        await gone.SlotAsync(await s.ScheduleAsync(gone.Tenant, gone.Site, Main, nextSlotAt: Now.AddHours(-2)), "skipped", Midnight.AddHours(3),
            code: "TENANT_FROZEN");
        await s.DeleteTenantAsync(gone.Tenant);
        var store = s.Store(Now);
        Assert.Empty((await store.ListScheduleSlotsAsync(new(TenantId: gone.Tenant, IncludeSystemTenants: true))).Items);
        Assert.Empty((await store.ListOverdueSchedulesAsync(new(TenantId: gone.Tenant, IncludeSystemTenants: true))).Items);

        var closed = await store.ListScheduleSlotsAsync(new());
        Assert.Equal([regular], closed.Items.Select(item => item.SlotId));
        Assert.Equal((1L, 0L, 0L), (closed.Summary.ByKind.Sum(row => row.Total), closed.Summary.ProblemTenantCount, closed.Summary.OverdueSchedules));
        Assert.Empty(closed.Summary.SkipReasons);

        var open = await store.ListScheduleSlotsAsync(new(IncludeSystemTenants: true));
        Assert.Equal([system, regular], open.Items.Select(item => item.SlotId));
        Assert.Equal((2L, 1L, 1L), (open.Summary.ByKind.Sum(row => row.Total), open.Summary.ProblemTenantCount, open.Summary.OverdueSchedules));
        Assert.True(open.Summary.ProblemTenants.Single().Tenant.IsSystemTenant);

        var named = await store.ListScheduleSlotsAsync(new(TenantId: FreeCheckDefinition.TenantId));
        Assert.Equal([system], named.Items.Select(item => item.SlotId));
        Assert.Equal(closed.Summary, named.Summary);
        Assert.Equal([systemPlan], (await store.ListOverdueSchedulesAsync(new(TenantId: FreeCheckDefinition.TenantId))).Items.Select(item => item.ScheduleId));
        Assert.Empty((await store.ListOverdueSchedulesAsync(new())).Items);
        Assert.Equal([systemPlan], (await store.ListOverdueSchedulesAsync(new(IncludeSystemTenants: true))).Items.Select(item => item.ScheduleId));
    }

    // 游标翻页：物化时间相同的多条时隙按标识倒序，不丢不重；最后一页没有游标。
    [AdminMonitoringDatabaseFact]
    public async Task SlotPagingIsStable()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var f = await Fixture.CreateAsync(s, "翻页");
        var schedule = await s.ScheduleAsync(f.Tenant, f.Site, Main);
        var slots = new List<(Guid Id, DateTimeOffset Created)>();
        foreach (var minutes in new[] { 10, 20, 20, 20, 20, 30, 40 })
            slots.Add((await f.SlotAsync(schedule, "completed", Midnight.AddMinutes(minutes)), Midnight.AddMinutes(minutes)));
        var expected = slots.OrderByDescending(slot => slot.Created).ThenByDescending(slot => slot.Id.ToString("N"), StringComparer.Ordinal)
            .Select(slot => slot.Id).ToArray();
        var store = s.Store(Now);

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await store.ListScheduleSlotsAsync(new(Limit: 2, Cursor: cursor));
            seen.AddRange(page.Items.Select(item => item.SlotId));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(expected, seen);
        Assert.Null((await store.ListScheduleSlotsAsync(new(Limit: 7))).NextCursor);
        Assert.NotNull((await store.ListScheduleSlotsAsync(new(Limit: 6))).NextCursor);
    }

    // 逾期计划：启用且 next_slot_at 不晚于 15 分钟前的计划被列出；15 分钟以内的、停用的、没有下一个时隙的不列出；逾期最久的在前；
    // 不带筛选时的总条数等于 summary.overdueSchedules；kind、tenantId、siteId 筛选；variant 与逾期秒数；翻页与参数错误。
    [AdminMonitoringDatabaseFact]
    public async Task OverdueSchedulesAreListedOldestFirstAndMatchTheSummaryCount()
    {
        await using var s = await AdminMonitoringScope.CreateAsync();
        var a = await Fixture.CreateAsync(s, "逾期甲");
        var b = await Fixture.CreateAsync(s, "逾期乙");
        var aSecond = await s.BrandAsync(a.Tenant, "逾期甲二");
        var oldest = await s.ScheduleAsync(a.Tenant, a.Site, Main, nextSlotAt: Now.AddHours(-3));
        var evening = await s.ScheduleAsync(b.Tenant, b.Site, AppEvening, nextSlotAt: Now.AddMinutes(-16), timeZone: "Asia/Tokyo");
        var boundary = await s.ScheduleAsync(a.Tenant, aSecond, "自建计划", nextSlotAt: Now.AddMinutes(-15));
        var sameTime = new[]
        {
            await s.ScheduleAsync(b.Tenant, b.Site, Night, nextSlotAt: Now.AddHours(-1)),
            await s.ScheduleAsync(b.Tenant, b.Site, AppPlan, nextSlotAt: Now.AddHours(-1)),
        }.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();
        await s.ScheduleAsync(a.Tenant, a.Site, AppPlan, nextSlotAt: Now.AddMinutes(-15).AddTicks(10));
        await s.ScheduleAsync(a.Tenant, a.Site, Night, enabled: false, nextSlotAt: Now.AddHours(-5));
        await s.ScheduleAsync(a.Tenant, a.Site, "没有下一个时隙", nextSlotAt: null);
        var store = s.Store(Now);
        var expected = new[] { oldest, sameTime[0], sameTime[1], evening, boundary };

        var seen = new List<AdminMonitoringOverdueSchedule>();
        string? cursor = null;
        do
        {
            var page = await store.ListOverdueSchedulesAsync(new(Limit: 2, Cursor: cursor));
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(expected, seen.Select(item => item.ScheduleId));
        Assert.Equal(seen.Count, (await store.ListScheduleSlotsAsync(new())).Summary.OverdueSchedules);

        var first = seen[0];
        Assert.Equal((Main, "daily", "main", a.Tenant, a.Site, Now.AddHours(-3), 10800L, "Asia/Shanghai"),
            (first.Name, first.Kind, first.Variant, first.Tenant.TenantId, first.Site.SiteId, first.NextSlotAt, first.OverdueSeconds, first.TimeZone));
        var tokyo = seen.Single(item => item.ScheduleId == evening);
        Assert.Equal(("app", "app_evening", 960L, "Asia/Tokyo"), (tokyo.Kind, tokyo.Variant, tokyo.OverdueSeconds, tokyo.TimeZone));
        Assert.Equal(("custom", "custom", 900L), (seen[^1].Kind, seen[^1].Variant, seen[^1].OverdueSeconds));

        async Task<Guid[]> Ids(AdminMonitoringOverdueQuery query) => (await store.ListOverdueSchedulesAsync(query)).Items.Select(item => item.ScheduleId).ToArray();
        Assert.Equal(expected.Where(id => seen.Single(item => item.ScheduleId == id).Kind == "daily"), await Ids(new(Kind: "daily")));
        Assert.Equal(oldest, (await Ids(new(Kind: "daily")))[0]);
        Assert.Equal(expected.Where(id => seen.Single(item => item.ScheduleId == id).Kind == "app"), await Ids(new(Kind: "app")));
        Assert.Equal([boundary], await Ids(new(Kind: "custom")));
        Assert.Equal([oldest, boundary], await Ids(new(TenantId: a.Tenant)));
        Assert.Equal([boundary], await Ids(new(SiteId: aSecond)));
        Assert.Empty(await Ids(new(TenantId: b.Tenant, SiteId: aSecond)));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListOverdueSchedulesAsync(new(Kind: "hourly")));
        await AdminUsersSql.AssertCodeAsync("INVALID_LIMIT", 400, () => store.ListOverdueSchedulesAsync(new(Limit: 101)));
        await AdminUsersSql.AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListOverdueSchedulesAsync(new(Cursor: "x")));
    }

    /// <summary>一个租户与它的一个品牌，加上造时隙的方法（时隙键自动生成，需要关联轮次时按给定状态新建一个）。</summary>
    private sealed class Fixture(AdminMonitoringScope scope, Guid tenant, Guid site)
    {
        private static int keys;

        internal Guid Tenant { get; } = tenant;

        internal Guid Site { get; } = site;

        internal static async Task<Fixture> CreateAsync(AdminMonitoringScope scope, string label)
        {
            var tenant = await scope.TenantAsync(label);
            return new Fixture(scope, tenant, await scope.BrandAsync(tenant, label + "品牌"));
        }

        internal async Task<Guid> SlotAsync(Guid schedule, string status, DateTimeOffset createdAt, string? run = null, string? code = null,
            string? message = null, string? key = null)
        {
            Guid? runId = null;
            if (run is not null)
                runId = (await scope.RunAsync(Tenant, Site, run, createdAt, [AdminMonitoringScope.Api], requestedBy: $"schedule:{schedule:N}",
                    total: 4, succeeded: 2, failed: 1)).Run;
            return await scope.SlotAsync(schedule, key ?? $"k{Interlocked.Increment(ref keys):D8}", status, createdAt, runId, code,
                message ?? (code is null ? null : $"说明：{code}"), missed: 2);
        }
    }
}
