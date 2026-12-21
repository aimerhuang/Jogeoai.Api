using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.CollectionCoverageSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（库名 jogeoai_answer_mode_*，需已执行 057 与 072）上的管理员「补采今日」API 渠道（task 12-15-model-reenable-admin-backfill）：
/// 模型关闭期间错过当天 12:01 的品牌，只补该模型今天缺失的组合（其他模型失败的组合不补），运行键 = 品牌 × 模型 × 调用键摘要、按每日监控口径扣费、
/// 写一条只含计数的审计；同一个键重试返回同一运行、不再扣费、不写审计；同一天换一个键再点不限次数，正在采集中的组合计数、不重复补采
/// （12-17-backfill-today-regardless-collector）；整轮积分不够不建运行、余额不变，充值后再点照常补；还没到 12:01 没有可补；监控暂停、团队冻结、
/// 今天已采到的品牌各自给出原因。后台「全局补采」的 API 渠道（全部模型）也在这里。品牌范围用内部重载限定在本用例的租户上（隔离库与其他测试类共用）。
/// 未配置 JOGEOAI_ANSWER_MODE_TEST_CONNECTION 时跳过，绝不使用业务库 jogeoai。
/// </summary>
[Collection(InstantCollectionSqlCollection.Name)]
public sealed class ModelBackfillTodaySqlTests
{
    private static PromptMonitoringService Monitoring(MySqlDatabase database)
        => new(database, new ManagementStore(database), new CollectionScheduleStore(database), new CloroVisibilityStore(database));

    private static ModelBackfillTodayService Service(MySqlDatabase database) => new(database, Monitoring(database), TestAudit.Writer);

    private static Task<long> BalanceAsync(string cs, Guid tenant)
        => CountAsync(cs, "SELECT CAST(available_credits AS SIGNED) FROM credit_accounts WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));

    private static Task<long> RunsAsync(string cs, Guid site)
        => CountAsync(cs, "SELECT COUNT(*) FROM visibility_runs WHERE site_id=UUID_TO_BIN(@site);", ("@site", site.ToString()));

    private static async Task<bool> HasAuditTableAsync(string cs)
        => await CountAsync(cs, "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_audit_events';") == 1;

    private static async Task<List<string?[]>> AuditAsync(string cs, Guid actor)
        => await HasAuditTableAsync(cs)
            ? await RowsAsync(cs, """
                SELECT action, target_type, target_id, BIN_TO_UUID(tenant_id), reason, CAST(before_json AS CHAR), CAST(after_json AS CHAR)
                FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;
                """, ("@actor", actor.ToString()))
            : [];

    private static async Task DropAuditAsync(string cs, Guid actor)
    {
        if (await HasAuditTableAsync(cs))
            await ExecAsync(cs, "DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);", ("@actor", actor.ToString()));
    }

    private static string RunKey(Guid site, string engine, string key)
        => ModelBackfillTodayRules.RunKey(site, engine, ModelBackfillTodayRules.CallDigest(key));

    [AnswerModeMySqlFact]
    public async Task AModelMissedAtTwelveIsBackfilledAloneOnceAndASecondCallReplays()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 2);
        var database = new MySqlDatabase(cs);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        var actor = Guid.NewGuid();
        try
        {
            // Today's 12:01 slot ran without Gemini (disabled at the time); ChatGPT of prompt 1 then failed.
            var slotRun = await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), new([.. prompts], [ChatGpt]));
            await SetCheckAsync(cs, slotRun, prompts[0], ChatGptKey, "failed", "CLORO_TASK_FAILED");
            var balance = await BalanceAsync(cs, tenant);

            var first = await Service(database).BackfillTodayAsync("Gemini", TestAudit.Actor(actor), " 重新开启 ", "model-backfill-0001", [tenant], null, default);
            Assert.Equal(("gemini", 1, 1, 0, 0, 0, 0), (first.Engine, first.BrandCount, first.ApiStarted, first.AppQueued, first.CreditInsufficient,
                first.Skipped, first.Replayed));
            var item = Assert.Single(first.Items);
            Assert.Equal((tenant, "coverage-test", site, "Seed"), (item.TenantId, item.TenantName, item.SiteId, item.SiteName));
            Assert.Equal((ModelBackfillChannelStatus.Started, (string?)null, 2, 20m, false),
                (item.Api.Status, item.Api.ReasonCode, item.Api.PairCount, item.Api.EstimatedCredits, item.Api.Replayed));
            // Gemini is not an App platform.
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, item.App.Status);

            // One run under the call's key, with the two Gemini pairs only: the failed ChatGPT pair is not part of it.
            var run = Assert.Single(await RowsAsync(cs, "SELECT BIN_TO_UUID(id), requested_by FROM visibility_runs WHERE idempotency_key=@key AND tenant_id=UUID_TO_BIN(@tenant);",
                ("@key", RunKey(site, "gemini", "model-backfill-0001")), ("@tenant", tenant.ToString())));
            Assert.Equal(PromptMonitoringIdentity.InstantRequestedBy(site), run[1]);
            var pairs = (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(c.prompt_id), e.target_key FROM visibility_checks c JOIN run_engines e ON e.id=c.run_target_id
                WHERE c.run_id=UUID_TO_BIN(@run);
                """, ("@run", run[0]))).Select(r => (Guid.Parse(r[0]!), r[1]!)).Order().ToArray();
            Assert.Equal(new[] { (prompts[0], GeminiKey), (prompts[1], GeminiKey) }.Order(), pairs);
            Assert.Equal(balance - 20, await BalanceAsync(cs, tenant));

            // One audit row with counts only (072 applied on the isolated database).
            if (await HasAuditTableAsync(cs))
            {
                var audit = Assert.Single(await AuditAsync(cs, actor));
                Assert.Equal(new string?[] { AdminAuditActions.ModelBackfillToday, AdminAuditTargetTypes.FeatureFlag, "gemini", null, "重新开启", null },
                    audit[..6]);
                var after = JsonDocument.Parse(audit[6]!).RootElement;
                // The JSON column normalizes key order, so compare the key set only.
                Assert.Equal(["apiStarted", "appQueued", "appRequeued", "brandCount", "creditInsufficient", "skipped", "webQueued", "webRequeued"],
                    after.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.Equal((1, 1, 0), (after.GetProperty("brandCount").GetInt32(), after.GetProperty("apiStarted").GetInt32(), after.GetProperty("appQueued").GetInt32()));
                Assert.DoesNotContain(site.ToString(), audit[6]!, StringComparison.OrdinalIgnoreCase);
            }

            // The same call retried (same key): the same run, nothing created or charged, no second audit row.
            var runs = await RunsAsync(cs, site);
            var second = await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, "model-backfill-0001", [tenant], null, default);
            Assert.Equal((0, 0, 1), (second.ApiStarted, second.Skipped, second.Replayed));
            var replay = Assert.Single(second.Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.Started, 2, true), (replay.Status, replay.PairCount, replay.Replayed));
            Assert.Equal(runs, await RunsAsync(cs, site));
            Assert.Equal(balance - 20, await BalanceAsync(cs, tenant));
            Assert.Equal(await HasAuditTableAsync(cs) ? 1 : 0, (await AuditAsync(cs, actor)).Count);

            // Another click the same day (no key: a new call, no daily limit): the two Gemini pairs are in progress (their checks are
            // pending), so nothing is collected twice; they are counted as in progress.
            var third = await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, null, [tenant], null, default);
            var busy = Assert.Single(third.Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, 2, false),
                (busy.Status, busy.ReasonCode, busy.LeasedCount, busy.Replayed));
            Assert.Equal((0, 2, 1, 0), (third.ApiStarted, third.Leased, third.Skipped, third.Replayed));
            Assert.Equal(runs, await RunsAsync(cs, site));
            Assert.Equal(balance - 20, await BalanceAsync(cs, tenant));

            // The failed ChatGPT pair was left alone by the Gemini call: a ChatGPT call the same day backfills that pair alone.
            var chatGpt = await Service(database).BackfillTodayAsync("chatgpt", TestAudit.Actor(actor), null, null, [tenant], null, default);
            Assert.Equal((ModelBackfillChannelStatus.Started, 1), (Assert.Single(chatGpt.Items).Api.Status, Assert.Single(chatGpt.Items).Api.PairCount));
        }
        finally
        {
            await ParkAsync(cs, site);
            await DropAuditAsync(cs, actor);
        }
    }

    [AnswerModeMySqlFact]
    public async Task TooEarlyAndTooLittleCreditCreateNothingAndATopUpLetsTheSameDayBackfillThrough()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 2);
        var database = new MySqlDatabase(cs);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        var actor = Guid.NewGuid();
        try
        {
            // Before today's 12:01 slot exists: nothing is due yet, nothing is collected ahead of the schedule.
            var early = Assert.Single((await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, null, [tenant], null, default)).Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill), (early.Status, early.ReasonCode));
            Assert.Equal(0, await RunsAsync(cs, site));

            await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), new([.. prompts], [ChatGpt]));
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits=15 WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            var poor = await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, null, [tenant], null, default);
            Assert.Equal((0, 1, 0), (poor.ApiStarted, poor.CreditInsufficient, poor.Skipped));
            var refused = Assert.Single(poor.Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.Skipped, "CREDIT_INSUFFICIENT", 2, 20m), (refused.Status, refused.ReasonCode, refused.PairCount, refused.EstimatedCredits));
            Assert.Equal(1, await RunsAsync(cs, site));
            Assert.Equal(15, await BalanceAsync(cs, tenant));
            Assert.Empty(await AuditAsync(cs, actor));

            // Nothing was written under the key: after a top-up the same day the backfill goes through.
            await ExecAsync(cs, "UPDATE credit_accounts SET available_credits=1000 WHERE tenant_id=UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            var paid = Assert.Single((await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, null, [tenant], null, default)).Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.Started, 2, false), (paid.Status, paid.PairCount, paid.Replayed));
            Assert.Equal(980, await BalanceAsync(cs, tenant));
        }
        finally
        {
            await ParkAsync(cs, site);
            await DropAuditAsync(cs, actor);
        }
    }

    [AnswerModeMySqlFact]
    public async Task PausedFrozenAndAlreadyCollectedBrandsAreSkippedWithTheirReasons()
    {
        var cs = ConnectionString();
        var database = new MySqlDatabase(cs);
        var actor = Guid.NewGuid();
        var (pausedTenant, pausedSite, pausedPrompts) = await SeedAsync(cs, 1);
        var (frozenTenant, frozenSite, frozenPrompts) = await SeedAsync(cs, 1);
        var (doneTenant, doneSite, donePrompts) = await SeedAsync(cs, 1);
        try
        {
            var pausedPlan = await CreatePlanAsync(database, pausedTenant, pausedSite, pausedPrompts, ChatGpt, Gemini);
            await ProcessSlotAsync(cs, database, pausedPlan, pausedTenant, TodayKey(), new([.. pausedPrompts], [ChatGpt]));
            await ExecAsync(cs, "UPDATE collection_schedules SET enabled=FALSE WHERE id=UUID_TO_BIN(@plan);", ("@plan", pausedPlan.Id.ToString()));

            var frozenPlan = await CreatePlanAsync(database, frozenTenant, frozenSite, frozenPrompts, ChatGpt, Gemini);
            await ProcessSlotAsync(cs, database, frozenPlan, frozenTenant, TodayKey(), new([.. frozenPrompts], [ChatGpt]));
            await ExecAsync(cs, "UPDATE tenants SET status='frozen' WHERE id=UUID_TO_BIN(@tenant);", ("@tenant", frozenTenant.ToString()));

            // Gemini was collected at 12:01 (its check is pending): nothing of the model is missing.
            var donePlan = await CreatePlanAsync(database, doneTenant, doneSite, donePrompts, ChatGpt, Gemini);
            await ProcessSlotAsync(cs, database, donePlan, doneTenant, TodayKey(), new([.. donePrompts], [ChatGpt, Gemini]));

            var view = await Service(database).BackfillTodayAsync("gemini", TestAudit.Actor(actor), null, null, [pausedTenant, frozenTenant, doneTenant], null, default);
            Assert.Equal((3, 0, 0, 3), (view.BrandCount, view.ApiStarted, view.CreditInsufficient, view.Skipped));
            var bySite = view.Items.ToDictionary(item => item.SiteId);
            Assert.Equal((ModelBackfillChannelStatus.Skipped, "MONITORING_PAUSED"), (bySite[pausedSite].Api.Status, bySite[pausedSite].Api.ReasonCode));
            Assert.Equal((ModelBackfillChannelStatus.Skipped, TenantFreeze.Code), (bySite[frozenSite].Api.Status, bySite[frozenSite].Api.ReasonCode));
            Assert.Equal((ModelBackfillChannelStatus.NothingToBackfill, CollectionCoverageCodes.NothingToBackfill, 1),
                (bySite[doneSite].Api.Status, bySite[doneSite].Api.ReasonCode, bySite[doneSite].Api.LeasedCount));
            Assert.Equal(1, view.Leased);
            foreach (var site in new[] { pausedSite, frozenSite, doneSite }) Assert.Equal(1, await RunsAsync(cs, site));
            Assert.Empty(await AuditAsync(cs, actor));
        }
        finally
        {
            await ExecAsync(cs, "UPDATE tenants SET status='active' WHERE id=UUID_TO_BIN(@tenant);", ("@tenant", frozenTenant.ToString()));
            foreach (var site in new[] { pausedSite, frozenSite, doneSite }) await ParkAsync(cs, site);
            await DropAuditAsync(cs, actor);
        }
    }

    // 后台「全局补采」的 API 渠道：同一套补采核心、不按模型过滤，运行键 admin-global-backfill:{品牌}:{调用键摘要}；同键重试不重复，
    // 正在采集中的组合计数；审计 collection.global_backfill_today 只含计数。
    [AnswerModeMySqlFact]
    public async Task TheGlobalBackfillCollectsEveryMissingModelOfABrandOnceAndCountsPairsInProgress()
    {
        var cs = ConnectionString();
        var (tenant, site, prompts) = await SeedAsync(cs, 2);
        var database = new MySqlDatabase(cs);
        var plan = await CreatePlanAsync(database, tenant, site, prompts, ChatGpt, Gemini);
        var actor = Guid.NewGuid();
        var service = new GlobalBackfillTodayService(database, Monitoring(database), TestAudit.Writer);
        try
        {
            // Today's 12:01 slot ran without Gemini; ChatGPT of prompt 1 failed, ChatGPT of prompt 2 is still pending.
            var slotRun = await ProcessSlotAsync(cs, database, plan, tenant, TodayKey(), new([.. prompts], [ChatGpt]));
            await SetCheckAsync(cs, slotRun, prompts[0], ChatGptKey, "failed", "CLORO_TASK_FAILED");
            var balance = await BalanceAsync(cs, tenant);

            const string key = "global-backfill-0001";
            var first = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [tenant], null, default);
            Assert.Equal((1, 1, 0, 0, 1, 0, 0, 0), (first.BrandCount, first.ApiStarted, first.AppQueued, first.AppRequeued, first.Leased,
                first.CreditInsufficient, first.Skipped, first.Replayed));
            var api = Assert.Single(first.Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.Started, 3, 30m, 1, false), (api.Status, api.PairCount, api.EstimatedCredits, api.LeasedCount, api.Replayed));
            Assert.Equal(ModelBackfillChannelStatus.NotApplicable, first.Items[0].App.Status);
            var run = Assert.Single(await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM visibility_runs WHERE idempotency_key=@key AND tenant_id=UUID_TO_BIN(@tenant);",
                ("@key", GlobalBackfillTodayRules.RunKey(site, ModelBackfillTodayRules.CallDigest(key))), ("@tenant", tenant.ToString())));
            var pairs = (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(c.prompt_id), e.target_key FROM visibility_checks c JOIN run_engines e ON e.id=c.run_target_id
                WHERE c.run_id=UUID_TO_BIN(@run);
                """, ("@run", run[0]))).Select(r => (Guid.Parse(r[0]!), r[1]!)).Order().ToArray();
            Assert.Equal(new[] { (prompts[0], ChatGptKey), (prompts[0], GeminiKey), (prompts[1], GeminiKey) }.Order(), pairs);
            Assert.Equal(balance - 30, await BalanceAsync(cs, tenant));
            if (await HasAuditTableAsync(cs))
            {
                var audit = Assert.Single(await AuditAsync(cs, actor));
                Assert.Equal(new string?[] { AdminAuditActions.GlobalBackfillToday, AdminAuditTargetTypes.FeatureFlag, "all", null, null, null }, audit[..6]);
                Assert.Equal(["apiStarted", "appQueued", "appRequeued", "brandCount", "creditInsufficient", "leased", "skipped", "webQueued", "webRequeued"],
                    JsonDocument.Parse(audit[6]!).RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.DoesNotContain(site.ToString(), audit[6]!, StringComparison.OrdinalIgnoreCase);
            }

            // The same request retried: the same run, nothing charged, no second audit row. A new call: everything is in progress.
            var runs = await RunsAsync(cs, site);
            var retry = Assert.Single((await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, [tenant], null, default)).Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.Started, 3, true), (retry.Status, retry.PairCount, retry.Replayed));
            var again = Assert.Single((await service.BackfillTodayAsync(TestAudit.Actor(actor), "global-backfill-0002", null, [tenant], null, default)).Items).Api;
            Assert.Equal((ModelBackfillChannelStatus.NothingToBackfill, 4), (again.Status, again.LeasedCount));
            Assert.Equal(runs, await RunsAsync(cs, site));
            Assert.Equal(balance - 30, await BalanceAsync(cs, tenant));
            Assert.Equal(await HasAuditTableAsync(cs) ? 1 : 0, (await AuditAsync(cs, actor)).Count);
        }
        finally
        {
            await ParkAsync(cs, site);
            await DropAuditAsync(cs, actor);
        }
    }
}
