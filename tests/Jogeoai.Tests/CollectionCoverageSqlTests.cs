using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（已执行 001–065、库名 jogeoai_answer_mode_*）上国外平台的采集完成度复核与一键补采
/// （task 12-07-collection-completeness-coverage 步骤 2 与 4）：缺失清单恰好是失败与未生成的组合并带原因码；当天主时隙未生成时全部为
/// 未到采集时间；非到期日的 every_three_days 目标不算应采；手动运行不计入；补采只为缺失组合建检测、同键重放返回同一运行、新键没有缺失；
/// 主时隙未生成没有可补、未处理的时隙为定时采集进行中；余额不足、Provider 未配置、暂停与未开始的原因码。
/// 每个用例使用新的租户与品牌，结束时停用计划、搁置时隙与 Provider 任务；与立即采集同一个串行集合。
/// 未配置 JOGEOAI_ANSWER_MODE_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。
/// </summary>
[Collection(InstantCollectionSqlCollection.Name)]
public sealed class CollectionCoverageSqlTests
{
    internal const string Zone = "Asia/Shanghai";
    internal static readonly CloroVisibilityTarget ChatGpt = new("cloro", "chatgpt", "en-US", "US", "{}");
    internal static readonly CloroVisibilityTarget Gemini = new("cloro", "gemini", "en-US", "US", "{}");
    private static readonly CloroVisibilityTarget Doubao = new("doubao_api", "doubao", "zh-CN", "CN", "{}");
    internal static readonly string ChatGptKey = CollectionIdentity.TargetKey(ChatGpt);
    internal static readonly string GeminiKey = CollectionIdentity.TargetKey(Gemini);
    private static readonly string DoubaoKey = CollectionIdentity.TargetKey(Doubao);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_ANSWER_MODE_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_answer_mode_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        return TestCollectionChannels.WithApiOpen(connectionString);
    }

    private static PromptMonitoringService Service(MySqlDatabase database, IAnswerProviderSettingsStore? settings = null)
        => new(database, new ManagementStore(database), new CollectionScheduleStore(database), new CloroVisibilityStore(database), settings);

    // Every platform of the catalog available (or only the given ones): what makes a foreign platform available is the Cloro settings and key pool,
    // which these cases leave alone.
    internal static CollectionCoverageService Coverage(MySqlDatabase database, IPromptMonitoringService? monitoring = null, ILogger<CollectionCoverageService>? logger = null,
        params string[] available) => new(database, monitoring: monitoring, logger: logger, management: StudioFakes.Of<IManagementStore>((method, _) =>
            method == nameof(IManagementStore.GetPlatformCatalogAsync)
                ? Task.FromResult(new CollectionPlatformCatalogView(ModelCatalog.All.Select(entry => new CollectionPlatformView(entry.Engine, entry.DisplayName,
                    PlatformConfigRules.Group(entry.Engine), available.Length == 0 || available.Contains(entry.Engine), null, 10m)).ToArray()))
                : throw new InvalidOperationException(method)));

    // platform:available:expected/succeeded/in progress/failed/not generated/not yet scheduled of every platform.
    internal static string Counts(CollectionCoverageView view) => string.Join(' ', view.Platforms.Select(item =>
        $"{item.PlatformKey}:{item.Available}:{item.Counts.Expected}/{item.Counts.Succeeded}/{item.Counts.InProgress}/{item.Counts.Failed}/{item.Counts.NotGenerated}/{item.Counts.NotYetScheduled}"));

    private static string Digest(Guid tenant, string key) => CollectionCoverageRules.BackfillKeyDigest(tenant, key);
    private static string RunKey(Guid site, string digest) => CollectionCoverageRules.BackfillRunKey(site, digest);

    // The run a backfill created under its key; null when it created none.
    private static async Task<string?> RunOfAsync(string cs, Guid tenant, Guid site, string key) => (await RowsAsync(cs,
        "SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE tenant_id=UUID_TO_BIN(@tenant) AND idempotency_key=@key;",
        ("@tenant", tenant.ToString()), ("@key", RunKey(site, Digest(tenant, key))))).SingleOrDefault()?[0];

    // platform:queued:leased:skipped for credits:reason of every platform listed.
    private static string Platforms(CollectionBackfillView view) => string.Join(' ', view.Platforms.Select(row =>
        $"{row.PlatformKey}:{row.QueuedCount}:{row.LeasedCount}:{row.SkippedForCredits}:{row.ReasonCode ?? "-"}"));

    // ---------------------------------------------------------------- step 2: coverage of the foreign platforms

    // 2001-02-05 (Monday) local; 10:00 local = 02:00 UTC.
    private static readonly DateOnly Day = new(2001, 2, 5);
    private const string DayKey = "20010205T1201";

    [AnswerModeMySqlFact]
    public async Task OneFailedAndOneMissingPairAreExactlyTheMissingListWithTheirReasonCodes()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 3);
        var database = new MySqlDatabase(cs);
        var coverage = Coverage(database);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        try
        {
            // The 09:01 slot of the day ran without prompt 3 × Gemini (e.g. added to its scope later).
            var run = await ProcessSlotAsync(cs, database, plan, tenant, DayKey, WithoutPair(prompts, prompts[2], GeminiKey, ChatGpt, Gemini));
            await MoveRunsAsync(cs, site, "2001-02-05 02:00:00");
            await SetCheckAsync(cs, run, prompts[0], ChatGptKey, "succeeded");
            await SetCheckAsync(cs, run, prompts[0], GeminiKey, "succeeded");
            await SetCheckAsync(cs, run, prompts[1], ChatGptKey, "failed", "CLORO_TASK_FAILED");
            // A manual run that collected the missing pair does not count.
            await ManualRunAsync(database, cs, tenant, site, prompts[2], Gemini, "2001-02-05 02:30:00");

            var view = await coverage.GetAsync(tenant, site, At(Day, 3), default);
            Assert.Equal((CollectionCoverageState.Active, Day, Zone), (view.State, view.LocalDate, view.TimeZone));
            // One item per platform (12-23-domestic-channel-unify design 9.5; was one list per channel with target keys).
            Assert.Equal("chatgpt:True:3/1/1/1/0/0 gemini:True:3/1/1/0/1/0", Counts(view));
            Assert.All(view.Platforms, item => Assert.Equal((PlatformGroup.Global, 0), (item.Group, item.ExcludedPrompts.Count)));
            // 10:00 local on the 5th: the current round is the one of the day before; the next is at 12:01.
            Assert.All(view.Platforms, item => Assert.Equal((new DateTimeOffset(2001, 2, 5, 4, 1, 0, TimeSpan.Zero), 24d), (item.CycleEndsAt!.Value, (item.CycleEndsAt - item.CycleStartsAt)!.Value.TotalHours)));
            // The provider's code is never shown; a pair the slot did not contain has no reason of its own while there are credits.
            Assert.Equal([new CollectionCoverageMissingPrompt(prompts[1], CollectionCoverageStatus.Failed, PublicReasonCodes.Failed)], view.Platforms[0].Missing);
            Assert.Equal([new CollectionCoverageMissingPrompt(prompts[2], CollectionCoverageStatus.NotGenerated, null)], view.Platforms[1].Missing);
            Assert.Equal(20m, view.EstimatedBackfillCredits);
            // Not enough for one check: that is the reason.
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits=9.999 WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            Assert.Equal(PublicReasonCodes.Credit, Assert.Single((await coverage.GetAsync(tenant, site, At(Day, 3), default)).Platforms[1].Missing).ReasonCode);
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits=1000 WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));

            // A platform that is not available now: only what it already has a check for, and nothing of it is estimated.
            var down = await Coverage(database, available: ["chatgpt"]).GetAsync(tenant, site, At(Day, 3), default);
            Assert.Equal("chatgpt:True:3/1/1/1/0/0 gemini:False:2/1/1/0/0/0", Counts(down));
            Assert.Equal(10m, down.EstimatedBackfillCredits);

            // every_three_days Gemini anchored two days before: not due that day (due again the next day), so not expected at all.
            await ExecAsync(cs, "UPDATE site_targets SET frequency='every_three_days', frequency_anchor='2001-02-03' WHERE site_id=UUID_TO_BIN(@site) AND engine='gemini';",
                ("@site", site.ToString()));
            var offDay = await coverage.GetAsync(tenant, site, At(Day, 3), default);
            Assert.Equal("chatgpt:True:3/1/1/1/0/0 gemini:True:0/0/0/0/0/0", Counts(offDay));
            Assert.Equal((new DateTimeOffset(2001, 2, 3, 4, 1, 0, TimeSpan.Zero), new DateTimeOffset(2001, 2, 6, 4, 1, 0, TimeSpan.Zero)),
                (offDay.Platforms[1].CycleStartsAt!.Value, offDay.Platforms[1].CycleEndsAt!.Value));

            // The next day at 08:30 local: no 09:01 slot row and no initial run yet → every pair is not yet scheduled, none missing.
            var nextMorning = await coverage.GetAsync(tenant, site, new DateTimeOffset(2001, 2, 6, 0, 30, 0, TimeSpan.Zero), default);
            Assert.Equal(new DateOnly(2001, 2, 6), nextMorning.LocalDate);
            Assert.Equal("chatgpt:True:3/0/0/0/0/3 gemini:True:3/0/0/0/0/3", Counts(nextMorning));
            Assert.All(nextMorning.Platforms, item => Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null, 0), (item.CycleStartsAt, item.CycleEndsAt, item.Missing.Count)));
            Assert.Equal(0m, nextMorning.EstimatedBackfillCredits);
        }
        finally { await ParkAsync(cs, site); }
    }

    [AnswerModeMySqlFact]
    public async Task ASkippedSlotGivesItsCodeAndABrandWithoutAPlanIsNotStarted()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 2);
        var database = new MySqlDatabase(cs);
        var coverage = Coverage(database);
        try
        {
            var notStarted = await coverage.GetAsync(tenant, site, At(Day, 3), default);
            Assert.Equal((CollectionCoverageState.NotStarted, "chatgpt:True:0/0/0/0/0/0 gemini:True:0/0/0/0/0/0", (decimal?)0m),
                (notStarted.State, Counts(notStarted), notStarted.EstimatedBackfillCredits));

            var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
            // Made and waiting for the Worker: scheduled, not missing.
            var pending = await InsertSlotAsync(cs, tenant, plan, DayKey, new([.. prompts], [ChatGpt, Gemini]));
            Assert.Equal("chatgpt:True:2/0/0/0/0/2 gemini:True:2/0/0/0/0/2", Counts(await coverage.GetAsync(tenant, site, At(Day, 3), default)));
            await ExecAsync(cs, "UPDATE schedule_slots SET status='skipped', skip_code='CREDIT_INSUFFICIENT' WHERE id=UUID_TO_BIN(@id);", ("@id", pending.Id.ToString()));
            var skipped = await coverage.GetAsync(tenant, site, At(Day, 3), default);
            Assert.Equal("chatgpt:True:2/0/0/0/2/0 gemini:True:2/0/0/0/2/0", Counts(skipped));
            Assert.All(skipped.Platforms.SelectMany(item => item.Missing), m => Assert.Equal((CollectionCoverageStatus.NotGenerated, PublicReasonCodes.Credit), (m.Status, m.ReasonCode)));
            await ExecAsync(cs, "UPDATE schedule_slots SET skip_code='CLORO_KEY_POOL_EXHAUSTED' WHERE id=UUID_TO_BIN(@id);", ("@id", pending.Id.ToString()));
            Assert.All((await coverage.GetAsync(tenant, site, At(Day, 3), default)).Platforms.SelectMany(item => item.Missing), m => Assert.Equal(PublicReasonCodes.PlatformUnavailable, m.ReasonCode));

            // Paused: still computed, reported as paused. Another tenant / an unknown brand: 404.
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE, next_slot_at=NULL WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));
            Assert.Equal(CollectionCoverageState.Paused, (await coverage.GetAsync(tenant, site, At(Day, 3), default)).State);
            foreach (var (t, s) in new[] { (Guid.NewGuid(), site), (tenant, Guid.NewGuid()) })
                Assert.Equal(("RESOURCE_NOT_FOUND", 404), await CodeAsync(() => coverage.GetAsync(t, s, At(Day, 3), default)));
        }
        finally { await ParkAsync(cs, site); }
    }

    // ---------------------------------------------------------------- step 4: API backfill (real today)

    [AnswerModeMySqlFact]
    public async Task BackfillCollectsOnlyTheMissingPairsReplaysTheSameRunAndANewKeyFindsNothing()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 3);
        var database = new MySqlDatabase(cs);
        var log = new BackfillLog();
        var service = Service(database);
        // The brand's own backfill: this part under the run key of its idempotency key, one log entry per call.
        var coverage = Coverage(database, service, log);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        try
        {
            var slotRun = await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), WithoutPair(prompts, prompts[2], GeminiKey, ChatGpt, Gemini));
            await SetCheckAsync(cs, slotRun, prompts[1], ChatGptKey, "failed", "CLORO_TASK_FAILED");
            var before = await CountAsync(cs, "SELECT CAST(available_credits AS SIGNED) FROM credit_accounts WHERE tenant_id=UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString()));

            const string key = "backfill-key-first-0001";
            var first = await coverage.BackfillAsync(tenant, site, key);
            Assert.Equal((CollectionBackfillStatus.Queued, 2, 4, 20m, (string?)null, false),
                (first.Status, first.QueuedCount, first.LeasedCount, first.EstimatedCredits, first.ReasonCode, first.Replayed));
            // The failed ChatGPT pair and the Gemini pair without a check, each under its platform; the other four are in progress.
            Assert.Equal("chatgpt:1:2:0:- gemini:1:2:0:-", Platforms(first));
            var runId = (await RunOfAsync(cs, tenant, site, key))!;
            Assert.Equal(new string?[] { PromptMonitoringIdentity.InstantRequestedBy(site), CollectionCoverageRules.BackfillRunKey(site, Digest(tenant, key)) },
                Assert.Single(await RowsAsync(cs, "SELECT requested_by, idempotency_key FROM visibility_runs WHERE id=UUID_TO_BIN(@run);", ("@run", runId))));
            var pairs = (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(c.prompt_id), e.target_key FROM visibility_checks c JOIN run_engines e ON e.id=c.run_target_id
                WHERE c.run_id=UUID_TO_BIN(@run);
                """, ("@run", runId))).Select(r => (Guid.Parse(r[0]!), r[1]!)).Order().ToArray();
            Assert.Equal(new[] { (prompts[1], ChatGptKey), (prompts[2], GeminiKey) }.Order(), pairs);
            Assert.Equal(before - 20, await CountAsync(cs, "SELECT CAST(available_credits AS SIGNED) FROM credit_accounts WHERE tenant_id=UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString())));

            // Same key: the same run, nothing recomputed or created.
            var runs = await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));
            var replay = await coverage.BackfillAsync(tenant, site, key);
            Assert.Equal((CollectionBackfillStatus.Queued, 2, 20m, true), (replay.Status, replay.QueuedCount, replay.EstimatedCredits, replay.Replayed));
            Assert.Equal("chatgpt:1:0:0:- gemini:1:0:0:-", Platforms(replay));
            // Another key: the backfill's checks are pending, so nothing is missing any more.
            var other = await coverage.BackfillAsync(tenant, site, "backfill-key-second-0002");
            Assert.Equal((CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, 6), (other.Status, other.ReasonCode, other.LeasedCount));
            Assert.Equal(runs, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));

            // The coverage counts the backfill run (instant initiator): nothing missing, two pairs in progress.
            var view = await Coverage(database).GetAsync(tenant, site);
            Assert.Equal("chatgpt:True:3/0/3/0/0/0 gemini:True:3/0/3/0/0/0", Counts(view));

            // Logs: one entry per call, the key digest prefix only, never the key.
            Assert.Equal(3, log.Events.Count);
            Assert.All(log.Events, e =>
            {
                Assert.Equal("foreign", e.Fields["Part"]);
                Assert.Equal(8, ((string)e.Fields["KeyDigest"]!).Length);
                Assert.DoesNotContain("backfill-key", string.Join(" ", e.Fields.Values), StringComparison.Ordinal);
            });
            Assert.Equal(new object?[] { false, true, false }, log.Events.Select(e => e.Fields["Replayed"]));
        }
        finally { await ParkAsync(cs, site); }
    }

    [AnswerModeMySqlFact]
    public async Task BackfillWaitsForTheScheduleNeverStartsMonitoringAndReportsWhyNothingWasCreated()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 2);
        var database = new MySqlDatabase(cs);
        var service = Service(database);
        try
        {
            // No main plan: reported, and monitoring is not started.
            var notStarted = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "not-started-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.MonitoringNotStarted), (notStarted.Status, notStarted.ReasonCode));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM collection_schedules WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));

            var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
            // Today's 09:01 slot not generated and no initial run: not due yet, nothing to backfill.
            var early = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "too-early-key"))))!;
            Assert.Equal((CollectionBackfillStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill), (early.Status, early.ReasonCode));

            // Materialized and not processed yet: the scheduled collection is in progress.
            var pending = await InsertSlotAsync(cs, tenant, plan, TodayKey(), new([.. prompts], [ChatGpt, Gemini]));
            var busy = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "pending-slot-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending), (busy.Status, busy.ReasonCode));
            Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));

            // The slot runs; every check fails. Paused → MONITORING_PAUSED; too little credit → CREDIT_INSUFFICIENT; no run either way.
            Assert.True(await new CollectionScheduleStore(database).ProcessSlotAsync(pending, new CloroVisibilityStore(database)));
            await ExecAsync(cs, "UPDATE visibility_checks SET status='failed', error_code='CLORO_TASK_FAILED' WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE WHERE id=UUID_TO_BIN(@plan);", ("@plan", plan.Id.ToString()));
            var paused = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "paused-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, "MONITORING_PAUSED"), (paused.Status, paused.ReasonCode));
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=TRUE WHERE id=UUID_TO_BIN(@plan);", ("@plan", plan.Id.ToString()));
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits=15 WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            var poor = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "credit-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 4, 40m, 0),
                (poor.Status, poor.ReasonCode, poor.SkippedForCredits, poor.EstimatedCredits, poor.QueuedCount));
            Assert.Equal("chatgpt:0:0:2:CREDIT_INSUFFICIENT gemini:0:0:2:CREDIT_INSUFFICIENT", Platforms(poor));
            Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));
            // A brand / tenant mismatch is a 404, not a skipped result.
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), await CodeAsync(() => service.BackfillAsync(Guid.NewGuid(), site, null, "0123456789abcdef0123456789abcdef")));
        }
        finally { await ParkAsync(cs, site); }
    }

    // A materialized 00:05 night slot that the Worker has not processed yet blocks the backfill like a pending main slot (the night plan
    // is retired, but stays a read-only source of this check: the old Worker may have left such a slot on the release day).
    [AnswerModeMySqlFact]
    public async Task APendingNightSlotIsAScheduledCollectionInProgress()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 1);
        var database = new MySqlDatabase(cs);
        var service = Service(database);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        var night = Guid.NewGuid();
        try
        {
            var run = await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), new([.. prompts], [ChatGpt, Gemini]));
            await SetCheckAsync(cs, run, prompts[0], GeminiKey, "failed", "CLORO_TASK_FAILED");
            await ExecAsync(cs, """
                INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone, selection_snapshot,
                    enabled, next_slot_at, missed_slots, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', NULL, '00:05', @zone, @selection,
                    TRUE, '2099-01-01', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, ("@id", night.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", PromptMonitoringIdentity.NightScheduleName),
                ("@zone", Zone), ("@selection", JsonSerializer.Serialize(new CollectionScheduleSelection([.. prompts], [ChatGpt]), Web)));
            var nightSlot = Guid.NewGuid();
            await ExecAsync(cs, """
                INSERT INTO schedule_slots(id,schedule_id,local_slot_key,selection_snapshot,status,missed_slots,created_at)
                VALUES(UUID_TO_BIN(@id),UUID_TO_BIN(@plan),@key,@selection,'pending',0,UTC_TIMESTAMP(6));
                """, ("@id", nightSlot.ToString()), ("@plan", night.ToString()), ("@key", TodayKey()[..9] + "0005"),
                ("@selection", JsonSerializer.Serialize(new CollectionScheduleSelection([.. prompts], [ChatGpt]), Web)));

            var busy = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "night-pending-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, CollectionCoverageCodes.ScheduledSlotPending, 0),
                (busy.Status, busy.ReasonCode, busy.QueuedCount));
            Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));

            // Once the night slot is done, the same backfill goes through for the failed pair.
            await ExecAsync(cs, "UPDATE schedule_slots SET status='skipped', skip_code='TEST_PARKED' WHERE id=UUID_TO_BIN(@id);", ("@id", nightSlot.ToString()));
            var started = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "night-pending-key"))))!;
            Assert.Equal((CollectionBackfillStatus.Queued, 1, false), (started.Status, started.QueuedCount, started.Replayed));
        }
        finally { await ParkAsync(cs, site); }
    }

    // An exhausted Cloro key pool: every missing foreign pair is PLATFORM_UNAVAILABLE, no run, no reservation. (The main plan has no other provider
    // any more: 12-23-domestic-channel-unify design §7.)
    [AnswerModeMySqlFact]
    public async Task AnExhaustedCloroPoolRefusesTheBackfill()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 1);
        var database = new MySqlDatabase(cs);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        var exhausted = new InMemoryCloroKeyPool();
        exhausted.Add("fixture", "fixture", status: "exhausted");
        var service = new PromptMonitoringService(database, new ManagementStore(database), new CollectionScheduleStore(database),
            new CloroVisibilityStore(database), new DeepSeekProviderOrchestrationTests.FakeSettings(), exhausted);
        try
        {
            // The slot collected ChatGPT only: Gemini is missing.
            await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), new([.. prompts], [ChatGpt]));
            var runs = await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));
            var refused = (await service.BackfillAsync(tenant, site, null, RunKey(site, Digest(tenant, "pool-exhausted-01"))))!;
            Assert.Equal((CollectionBackfillStatus.Skipped, "PLATFORM_UNAVAILABLE", 0, 0m), (refused.Status, refused.ReasonCode, refused.QueuedCount, refused.EstimatedCredits));
            Assert.Equal("chatgpt:0:1:0:- gemini:0:0:0:PLATFORM_UNAVAILABLE", Platforms(refused));
            Assert.Equal(runs, await CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString())));
        }
        finally { await ParkAsync(cs, site); }
    }

    // ---------------------------------------------------------------- helpers

    private static DateTimeOffset At(DateOnly day, int hourUtc) => new(day.ToDateTime(new TimeOnly(hourUtc, 0)), TimeSpan.Zero);

    internal static string TodayKey() => ManagementStore.BrandLocalDate(Zone, DateTimeOffset.UtcNow).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "T1201";

    private static async Task<(string, int)> CodeAsync(Func<Task> call)
    {
        var exception = await Assert.ThrowsAsync<CollectorStoreException>(call);
        return (exception.Code, exception.StatusCode);
    }

    // Every prompt × target except one pair, as a frozen slot selection.
    internal static CollectionScheduleSelection WithoutPair(Guid[] prompts, Guid prompt, string key, params CloroVisibilityTarget[] targets)
        => MonitoringMatrix.BuildSelection(prompts.Select(id => id == prompt
            ? new MonitoringPromptScope(id, targets.Select(CollectionIdentity.TargetKey).Where(k => k != key).ToArray())
            : new MonitoringPromptScope(id)).ToArray(), targets, 1);

    internal static Task<CollectionScheduleView> CreatePlanAsync(MySqlDatabase database, Guid tenant, Guid site, Guid[] prompts,
        params CloroVisibilityTarget[] targets)
        => new CollectionScheduleStore(database).CreateAutomaticPlanAsync(new CreateCollectionScheduleCommand(tenant, site, PromptMonitoringIdentity.ScheduleName,
            "daily", null, "12:01", Zone, new CollectionScheduleSelection([.. prompts], targets), Enabled: true));

    internal static async Task<PendingCollectionSlot> InsertSlotAsync(string cs, Guid tenant, CollectionScheduleView plan, string key,
        CollectionScheduleSelection selection, string status = "pending", string? code = null)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO schedule_slots(id,schedule_id,local_slot_key,selection_snapshot,status,skip_code,missed_slots,created_at)
            VALUES(UUID_TO_BIN(@id),UUID_TO_BIN(@plan),@key,@selection,@status,@code,0,UTC_TIMESTAMP(6));
            """, ("@id", id.ToString()), ("@plan", plan.Id.ToString()), ("@key", key), ("@selection", JsonSerializer.Serialize(selection, Web)),
            ("@status", status), ("@code", code));
        return new PendingCollectionSlot(id, plan.Id, tenant, plan.SiteId, key, selection, 0);
    }

    // Inserts the slot and lets the slot store create its run (requested_by schedule:{plan}); returns the run id.
    internal static async Task<Guid> ProcessSlotAsync(string cs, MySqlDatabase database, CollectionScheduleView plan, Guid tenant, string key,
        CollectionScheduleSelection selection)
    {
        var pending = await InsertSlotAsync(cs, tenant, plan, key, selection);
        Assert.True(await new CollectionScheduleStore(database).ProcessSlotAsync(pending, new CloroVisibilityStore(database)));
        var row = Assert.Single(await RowsAsync(cs,
            "SELECT status, BIN_TO_UUID(run_id) FROM schedule_slots WHERE id=UUID_TO_BIN(@id);", ("@id", pending.Id.ToString())));
        Assert.Equal("completed", row[0]);
        return Guid.Parse(row[1]!);
    }

    private static async Task ManualRunAsync(MySqlDatabase database, string cs, Guid tenant, Guid site, Guid prompt, CloroVisibilityTarget target,
        string createdAt)
    {
        var run = await new CloroVisibilityStore(database).CreateRunAsync(new CreateCloroVisibilityRunCommand(tenant, site, [prompt], [target],
            $"manual-{Guid.NewGuid():N}", $"user:{Guid.NewGuid():N}"));
        await ExecAsync(cs, "UPDATE visibility_runs SET created_at=@at WHERE id=UUID_TO_BIN(@run);", ("@at", createdAt), ("@run", run.RunId.ToString()));
        await ExecAsync(cs, "UPDATE visibility_checks SET status='succeeded' WHERE run_id=UUID_TO_BIN(@run);", ("@run", run.RunId.ToString()));
    }

    private static Task MoveRunsAsync(string cs, Guid site, string createdAt)
        => ExecAsync(cs, """
            UPDATE visibility_runs SET created_at=@at WHERE site_id=UUID_TO_BIN(@site);
            UPDATE visibility_checks SET created_at=@at WHERE site_id=UUID_TO_BIN(@site);
            """, ("@at", createdAt), ("@site", site.ToString()));

    internal static Task SetCheckAsync(string cs, Guid run, Guid prompt, string key, string status, string? code = null)
        => ExecAsync(cs, """
            UPDATE visibility_checks c JOIN run_engines e ON e.id=c.run_target_id SET c.status=@status, c.error_code=@code
            WHERE c.run_id=UUID_TO_BIN(@run) AND c.prompt_id=UUID_TO_BIN(@prompt) AND e.target_key=@key;
            """, ("@status", status), ("@code", code), ("@run", run.ToString()), ("@prompt", prompt.ToString()), ("@key", key));

    // Keep rows for inspection, but never leave a due plan, a pending slot or runnable provider tasks behind.
    internal static async Task ParkAsync(string cs, Guid site)
    {
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE, next_slot_at=NULL WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await ExecAsync(cs, """
            UPDATE schedule_slots s JOIN collection_schedules p ON p.id=s.schedule_id SET s.status='skipped', s.skip_code='TEST_PARKED'
            WHERE p.site_id=UUID_TO_BIN(@site) AND s.status='pending';
            """, ("@site", site.ToString()));
        await ExecAsync(cs, "UPDATE provider_tasks t JOIN visibility_runs r ON r.id=t.run_id SET t.next_attempt_at='2099-01-01' WHERE r.site_id=UUID_TO_BIN(@site);",
            ("@site", site.ToString()));
    }

    // Tenant + active brand (Asia/Shanghai) + n enabled 'all' prompts (created in order) + Cloro chatgpt and gemini (daily, enabled
    // since 1980) + 1000 credits.
    internal static async Task<(Guid Tenant, Guid Site, Guid[] Prompts)> SeedAsync(string cs, int promptCount)
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO tenants (id,name,status,created_at,updated_at) VALUES (UUID_TO_BIN(@tenant),'coverage-test','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@host,'Seed','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id,tenant_id,time_zone,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@zone,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO subject_terms (id,tenant_id,site_id,subject_type,subject_id,namespace_key,term_type,display_value,normalized_key,created_at)
              VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'brand',UUID_TO_BIN(@site),'text','name','Seed','seed',UTC_TIMESTAMP(6));
            INSERT INTO site_targets (id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,monitoring_enabled_at,created_at,updated_at)
              VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'cloro','chatgpt','scraped','US','en-US',@chatgptKey,TRUE,'1980-01-01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
                     (UUID_TO_BIN(UUID()),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),'cloro','gemini','scraped','US','en-US',@geminiKey,TRUE,'1980-01-01',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO credit_accounts (tenant_id,available_credits,lifetime_granted,updated_at) VALUES (UUID_TO_BIN(@tenant),1000,1000,UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@host", $"coverage-{site:N}.test"), ("@zone", Zone),
            ("@chatgptKey", ChatGptKey), ("@geminiKey", GeminiKey));
        var prompts = new Guid[promptCount];
        for (var i = 0; i < promptCount; i++)
        {
            var (prompt, version) = (Guid.NewGuid(), Guid.NewGuid());
            await ExecAsync(cs, """
                INSERT INTO prompts (id,site_id,content,locale,enabled,created_at,updated_at)
                  VALUES (UUID_TO_BIN(@prompt),UUID_TO_BIN(@site),@content,'zh-CN',TRUE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO prompt_versions (id,site_id,prompt_id,version,content,locale,branded_status,branded_source,created_at)
                  VALUES (UUID_TO_BIN(@version),UUID_TO_BIN(@site),UUID_TO_BIN(@prompt),1,@content,'zh-CN','unbranded','system',UTC_TIMESTAMP(6));
                UPDATE prompts SET current_version_id=UUID_TO_BIN(@version) WHERE id=UUID_TO_BIN(@prompt);
                """, ("@prompt", prompt.ToString()), ("@site", site.ToString()), ("@version", version.ToString()), ("@content", $"复核测试提问 {i + 1}"));
            prompts[i] = prompt;
        }
        return (tenant, site, prompts);
    }

    private sealed class BackfillLog : ILogger<CollectionCoverageService>
    {
        public List<(LogLevel Level, Dictionary<string, object?> Fields)> Events { get; } = [];
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToDictionary();
            if (fields.ContainsKey("Part")) Events.Add((level, fields));
        }
    }

    internal static async Task<long> CountAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => long.Parse((await RowsAsync(cs, sql, args))[0][0]!, System.Globalization.CultureInfo.InvariantCulture);

    internal static async Task ExecAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task<List<string?[]>> RowsAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync())
        {
            var row = new string?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(row);
        }
        return rows;
    }
}
