using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.CollectionBackfillAppSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（库名含 _test，已执行 001–093）上的后台「全局补采」（task 12-17-backfill-today-regardless-collector）的国内平台部分：
/// 多个品牌逐个处理，每个品牌一组结果；团队冻结、余额不足、监控暂停的品牌按原因码跳过，不影响其他品牌；同一幂等键重试不重复下发、不写第二条审计；
/// 换一个键只处理当时仍开着的组合、不新建任务；实际下发时写一条只含计数的审计。品牌范围用内部重载限定在本用例的租户上。
/// 国外平台部分（全部模型）的用例在 <see cref="ModelBackfillTodaySqlTests"/>，两部分合并在 <see cref="CollectionBackfillAppSqlTests"/>。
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

    // A brand with doubao and kimi, two prompts, the tasks of its cycle queued.
    private static async Task<(Rig Rig, Guid Site, Guid Plan, Guid Run, Guid[] Prompts)> StartedBrandAsync(string cs, Func<Task<Guid>> seedTenant)
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, prompts, run) = await StartedAsync(rig, 2, "doubao", "kimi");
        return (rig, site, plan, run, prompts);
    }

    [AppChannelMySqlFact]
    public Task EveryBrandIsBackfilledOnItsOwnAndFrozenPoorAndPausedBrandsAreSkippedWithTheirReasons()
        => PlatformCycleSqlTests.ConvertedAsync(async (cs, seedTenant) =>
    {
        var ok = await StartedBrandAsync(cs, seedTenant);
        var frozen = await StartedBrandAsync(cs, seedTenant);
        var poor = await StartedBrandAsync(cs, seedTenant);
        var paused = await StartedBrandAsync(cs, seedTenant);
        // ok: doubao 1 written off (queued), doubao 2 waiting out a backoff (requeued), kimi 1 held by a device (left alone),
        // kimi 2 queued (requeued). The others: doubao 1 written off.
        await WriteOffAsync(ok.Rig, ok.Run, ok.Prompts[0], "doubao");
        await TaskOfAsync(cs, ok.Run, ok.Prompts[1], "doubao", Waiting);
        await TaskOfAsync(cs, ok.Run, ok.Prompts[0], "kimi", LiveLease);
        foreach (var brand in new[] { frozen, poor, paused }) await WriteOffAsync(brand.Rig, brand.Run, brand.Prompts[0], "doubao");
        await ExecAsync(cs, "UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", frozen.Rig.Tenant.ToString()));
        await ExecAsync(cs, "UPDATE credit_accounts SET available_credits = 5 WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", poor.Rig.Tenant.ToString()));
        await ExecAsync(cs, "UPDATE collection_schedules SET enabled = FALSE WHERE id = UUID_TO_BIN(@plan);", ("@plan", paused.Plan.ToString()));
        Guid[] tenants = [ok.Rig.Tenant, frozen.Rig.Tenant, poor.Rig.Tenant, paused.Rig.Tenant];
        var service = new GlobalBackfillTodayService(ok.Rig.Database, ok.Rig.Service, TestAudit.Writer, AppSiteTargetsSqlTests.OpenFor(tenants));
        var actor = Guid.NewGuid();
        var untouched = new Dictionary<Guid, string>();
        foreach (var brand in new[] { frozen, poor, paused })
            untouched[brand.Site] = await TaskStateAsync(cs, brand.Run, brand.Prompts[1], "doubao");
        try
        {
            const string key = "global-backfill-key-0001";
            var first = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, " 采集端异常 ", tenants, LaterClock(), default);
            var bySite = first.Items.ToDictionary(item => item.SiteId, item => item.Result);
            Assert.Equal(4, bySite.Count);
            var result = bySite[ok.Site];
            Assert.Equal((CollectionBackfillStatus.Queued, (string?)null, 10m, false, "doubao:1:1:0:0:- kimi:0:1:1:0:-"),
                (result.Status, result.ReasonCode, result.EstimatedCredits, result.Replayed, Platforms(result)));
            Assert.Equal((CollectionBackfillStatus.Skipped, TenantFreeze.Code), (bySite[frozen.Site].Status, bySite[frozen.Site].ReasonCode));
            Assert.Equal((CollectionBackfillStatus.Skipped, "CREDIT_INSUFFICIENT", 1), (bySite[poor.Site].Status, bySite[poor.Site].ReasonCode, bySite[poor.Site].SkippedForCredits));
            Assert.Equal((CollectionBackfillStatus.Skipped, "MONITORING_PAUSED"), (bySite[paused.Site].Status, bySite[paused.Site].ReasonCode));
            // The skipped brands: no slot, their open tasks not requeued.
            foreach (var brand in new[] { frozen, poor, paused })
            {
                Assert.Equal(0, await CountAsync(cs, "SELECT COUNT(*) FROM schedule_slots WHERE schedule_id = UUID_TO_BIN(@plan) AND status = 'pending';",
                    ("@plan", brand.Plan.ToString())));
                Assert.Equal(untouched[brand.Site], await TaskStateAsync(cs, brand.Run, brand.Prompts[1], "doubao"));
            }
            Assert.StartsWith("app|primary|∅|retryable_failed|0|∅|1|", await TaskStateAsync(cs, ok.Run, ok.Prompts[1], "doubao"));

            // One audit row, counts only: no brand, team or prompt.
            // Unconditional: the isolated databases run every migration, so admin_audit_events (072) exists and a missing row is a regression.
            var audit = await AuditAsync(cs, actor);
            {
                var row = Assert.Single(audit);
                Assert.Equal(new string?[] { AdminAuditActions.GlobalBackfillToday, AdminAuditTargetTypes.FeatureFlag, "all", null, "采集端异常", null }, row[..6]);
                var after = JsonDocument.Parse(row[6]!).RootElement;
                // The JSON column normalizes key order, so compare the key set only.
                Assert.Equal(ModelBackfillTodaySqlTests.AuditKeys, after.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.Equal("4|1|2|1|1|3|0", string.Join('|', new[] { "brandCount", "queuedCount", "requeuedCount", "leasedCount", "skippedForCredits", "skippedCount", "replayedCount" }
                    .Select(name => after.GetProperty(name).GetInt32())));
                foreach (var text in new[] { ok.Site.ToString(), ok.Rig.Tenant.ToString(), "国内平台", "记账" })
                    Assert.DoesNotContain(text, row[6]!, StringComparison.OrdinalIgnoreCase);
            }

            // The same request retried: the same slot, nothing dispatched, no second audit row.
            var retry = await service.BackfillTodayAsync(TestAudit.Actor(actor), key, null, tenants, LaterClock(), default);
            Assert.Equal((CollectionBackfillStatus.Queued, 1, 0, true), retry.Items.Single(item => item.SiteId == ok.Site).Result is var replay
                ? (replay.Status, replay.QueuedCount, replay.RequeuedCount, replay.Replayed) : default);
            Assert.Equal(audit.Count, (await AuditAsync(cs, actor)).Count);

            // A second global backfill the same day, once the Worker has expanded the slot: only what is still open is requeued
            // (the new task of the written-off pair among them), nothing is queued and no task is created.
            Assert.NotNull((await ExpandAsync(ok.Rig, ok.Plan)).RunId);
            var tasks = await TaskCountAsync(cs, ok.Site);
            var second = await service.BackfillTodayAsync(TestAudit.Actor(actor), "global-backfill-key-0002", null, tenants, LaterClock(), default);
            Assert.Equal((false, "doubao:0:2:0:0:- kimi:0:1:1:0:-"), second.Items.Single(item => item.SiteId == ok.Site).Result is var open ? (open.Replayed, Platforms(open)) : default);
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
        => PlatformCycleSqlTests.ConvertedAsync(async (cs, seedTenant) =>
    {
        var brand = await StartedBrandAsync(cs, seedTenant);
        await WriteOffAsync(brand.Rig, brand.Run, brand.Prompts[0], "doubao");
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
