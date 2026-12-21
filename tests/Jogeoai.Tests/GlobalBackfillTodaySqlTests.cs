using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.CollectionBackfillAppSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（库名含 _test，已执行 App 渠道迁移与 072）上的后台「全局补采」（task 12-17-backfill-today-regardless-collector）：
/// 多个品牌逐个处理，App 渠道开着的任务原地重新下发、已作废的组合排入补采、设备正在采的跳过；团队冻结、余额不足、监控暂停的品牌按原因码跳过，
/// 不影响其他品牌；同一幂等键重试不重复下发、不写第二条审计；换一个键（同一天第二次）只处理当时仍开着的组合、不新建任务；
/// 实际下发时写一条只含计数的审计。品牌范围用内部重载限定在本用例的租户上。未设置 JOGEOAI_APP_CHANNEL_TEST_CONNECTION 时跳过。
/// API 渠道部分（全部模型）的用例在 <see cref="ModelBackfillTodaySqlTests"/>（需要国内 API / Cloro 的隔离库）。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class GlobalBackfillTodaySqlTests
{
    private static async Task<List<string?[]>> AuditAsync(string cs, Guid actor)
        => await CountAsync(cs, "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_audit_events';") == 1
            ? await RowsAsync(cs, """
                SELECT action, target_type, target_id, BIN_TO_UUID(tenant_id), reason, CAST(before_json AS CHAR), CAST(after_json AS CHAR)
                FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;
                """, ("@actor", actor.ToString()))
            : [];

    // A brand with doubao and kimi, two prompts, monitoring started and its first instant slot expanded.
    private static async Task<(Rig Rig, Guid Site, Guid Plan, Guid Run, Guid[] Prompts)> BrandAsync(string cs, Func<Task<Guid>> seedTenant, string name)
    {
        var rig = Build(cs, await seedTenant());
        var site = await SeedAppBrandAsync(rig, name, "doubao", "kimi");
        var prompts = new[]
        {
            await SeedPromptAsync(cs, site, $"{name}：哪个记账工具好用？", 1),
            await SeedPromptAsync(cs, site, $"{name}：预算管理应用怎么选？", 2),
        };
        var (plan, run) = await StartAndExpandAsync(rig, site);
        return (rig, site, plan, run, prompts);
    }

    [AppChannelMySqlFact]
    public Task EveryBrandIsBackfilledOnItsOwnAndFrozenPoorAndPausedBrandsAreSkippedWithTheirReasons()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var ok = await BrandAsync(cs, seedTenant, "全局补采甲");
        var frozen = await BrandAsync(cs, seedTenant, "全局补采乙");
        var poor = await BrandAsync(cs, seedTenant, "全局补采丙");
        var paused = await BrandAsync(cs, seedTenant, "全局补采丁");
        // ok: doubao 1 written off (queued), doubao 2 waiting out a backoff (requeued), kimi 1 held by a device (left alone),
        // kimi 2 queued (requeued). The others: doubao 1 written off.
        await TaskOfAsync(cs, ok.Run, ok.Prompts[0], "doubao", WrittenOff);
        await TaskOfAsync(cs, ok.Run, ok.Prompts[1], "doubao", "t.status = 'retryable_failed', t.failure_count = 1, t.next_attempt_at = UTC_TIMESTAMP(6) + INTERVAL 30 MINUTE");
        await TaskOfAsync(cs, ok.Run, ok.Prompts[0], "kimi", """
            t.status = 'leased', t.lease_owner = 'node-live', t.lease_until = UTC_TIMESTAMP(6) + INTERVAL 10 MINUTE, t.attempt_count = 1,
            c.status = 'running'
            """);
        foreach (var brand in new[] { frozen, poor, paused }) await TaskOfAsync(cs, brand.Run, brand.Prompts[0], "doubao", WrittenOff);
        await ExecAsync(cs, "UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", frozen.Rig.Tenant.ToString()));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 5 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", poor.Rig.Tenant.ToString()));
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE WHERE id = UUID_TO_BIN(@plan);", ("@plan", paused.Plan.ToString()));
        Guid[] tenants = [ok.Rig.Tenant, frozen.Rig.Tenant, poor.Rig.Tenant, paused.Rig.Tenant];
        var service = new GlobalBackfillTodayService(ok.Rig.Database, ok.Rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(tenants));
        var actor = Guid.NewGuid();
        var untouched = new Dictionary<Guid, string>();
        foreach (var brand in new[] { frozen, poor, paused })
            untouched[brand.Site] = await TaskStateAsync(cs, brand.Site, brand.Prompts[1], "doubao");
        try
        {
            const string key = "global-backfill-key-0001";
            var first = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, " 采集端异常 ", tenants, LaterClock(), default);
            Assert.Equal((4, 0, 1, 2, 1, 1, 2, 0),
                (first.BrandCount, first.ApiStarted, first.AppQueued, first.AppRequeued, first.Leased, first.CreditInsufficient, first.Skipped, first.Replayed));
            var bySite = first.Items.ToDictionary(item => item.SiteId);
            Assert.All(first.Items, item => Assert.Equal(ModelBackfillChannelStatus.NotApplicable, item.Api.Status));
            var app = bySite[ok.Site].App;
            Assert.Equal((ModelBackfillChannelStatus.Queued, (string?)null, 1, 10m, 2, 1, false),
                (app.Status, app.ReasonCode, app.PairCount, app.EstimatedCredits, app.RequeuedCount, app.LeasedCount, app.Replayed));
            Assert.Equal((ModelBackfillChannelStatus.Skipped, TenantFreeze.Code), (bySite[frozen.Site].App.Status, bySite[frozen.Site].App.ReasonCode));
            Assert.Equal((ModelBackfillChannelStatus.Skipped, "CREDIT_INSUFFICIENT"), (bySite[poor.Site].App.Status, bySite[poor.Site].App.ReasonCode));
            Assert.Equal((ModelBackfillChannelStatus.Skipped, "MONITORING_PAUSED"), (bySite[paused.Site].App.Status, bySite[paused.Site].App.ReasonCode));
            // The skipped brands: no slot, their open tasks not requeued.
            foreach (var brand in new[] { frozen, poor, paused })
            {
                Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';",
                    ("@plan", brand.Plan.ToString())));
                Assert.Equal(untouched[brand.Site], await TaskStateAsync(cs, brand.Site, brand.Prompts[1], "doubao"));
            }
            Assert.StartsWith("retryable_failed|0|-|1|", await TaskStateAsync(cs, ok.Site, ok.Prompts[1], "doubao"));

            // One audit row, counts only: no brand, team or prompt.
            // Unconditional: the isolated databases run every migration, so admin_audit_events (072) exists and a missing row is a regression.
            var audit = await AuditAsync(cs, actor);
            {
                var row = Assert.Single(audit);
                Assert.Equal(new string?[] { AdminAuditActions.GlobalBackfillToday, AdminAuditTargetTypes.FeatureFlag, "all", null, "采集端异常", null }, row[..6]);
                var after = JsonDocument.Parse(row[6]!).RootElement;
                // The JSON column normalizes key order, so compare the key set only.
                Assert.Equal(["apiStarted", "appQueued", "appRequeued", "brandCount", "creditInsufficient", "leased", "skipped", "webQueued", "webRequeued"],
                    after.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.Equal((4, 1, 2, 1, 1, 2), (after.GetProperty("brandCount").GetInt32(), after.GetProperty("appQueued").GetInt32(),
                    after.GetProperty("appRequeued").GetInt32(), after.GetProperty("leased").GetInt32(), after.GetProperty("creditInsufficient").GetInt32(),
                    after.GetProperty("skipped").GetInt32()));
                foreach (var text in new[] { ok.Site.ToString(), ok.Rig.Tenant.ToString(), "全局补采", "记账" })
                    Assert.DoesNotContain(text, row[6]!, StringComparison.OrdinalIgnoreCase);
            }

            // The same request retried: the same slot, nothing dispatched, no second audit row.
            var retry = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, tenants, LaterClock(), default);
            Assert.Equal((0, 0, 1), (retry.AppQueued, retry.AppRequeued, retry.Replayed));
            Assert.Equal((ModelBackfillChannelStatus.Queued, app.PairCount, true), (retry.Items.Single(item => item.SiteId == ok.Site).App.Status,
                retry.Items.Single(item => item.SiteId == ok.Site).App.PairCount, retry.Items.Single(item => item.SiteId == ok.Site).App.Replayed));
            Assert.Equal(audit.Count, (await AuditAsync(cs, actor)).Count);

            // A second global backfill the same day, once the Worker has expanded the slot: only what is still open is requeued
            // (the new task of the written-off pair among them), nothing is queued and no task is created.
            Assert.True(await ok.Rig.Schedules.ProcessSlotAsync(await PendingSlotAsync(ok.Rig, ok.Plan), ok.Rig.Runs));
            var tasks = await TaskCountAsync(cs, ok.Site);
            var second = await service.BackfillTodayAsync(TestAudit.Actor(actor), "global-backfill-key-0002", null, tenants, LaterClock(), default);
            Assert.Equal((0, 3, 1, 0), (second.AppQueued, second.AppRequeued, second.Leased, second.Replayed));
            Assert.Equal(tasks, await TaskCountAsync(cs, ok.Site));
            Assert.Equal(audit.Count == 0 ? 0 : 2, (await AuditAsync(cs, actor)).Count);
        }
        finally
        {
            await ExecAsync(cs, "UPDATE tenants SET status = 'active' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", frozen.Rig.Tenant.ToString()));
            await DropAuditAsync(cs, actor);
        }
    });

    [AppChannelMySqlFact]
    public Task AMissingOrMalformedKeyIsRefusedBeforeAnyBrandIsRead()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
    {
        var brand = await BrandAsync(cs, seedTenant, "全局补采戊");
        await TaskOfAsync(cs, brand.Run, brand.Prompts[0], "doubao", WrittenOff);
        var service = new GlobalBackfillTodayService(brand.Rig.Database, brand.Rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(brand.Rig.Tenant));
        var slots = await SlotCountAsync(cs, brand.Plan);
        foreach (var (key, code) in new[] { ((string?)null, "IDEMPOTENCY_KEY_REQUIRED"), ("short", "INVALID_IDEMPOTENCY_KEY") })
        {
            var refused = await Assert.ThrowsAsync<CollectorStoreException>(() =>
                service.BackfillTodayAsync(TestAudit.Actor(Guid.NewGuid()), key, null, [brand.Rig.Tenant], LaterClock(), default));
            Assert.Equal((code, 400), (refused.Code, refused.StatusCode));
        }
        Assert.Equal(slots, await SlotCountAsync(cs, brand.Plan));
    });
}
