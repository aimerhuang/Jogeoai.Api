using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;
using static Jogeoai.Tests.TestRunExclusionSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 客户读取按平台返回（12-23-domestic-channel-unify design §9.3、§9.5）：国内平台计划的运行与检测、合成一条的采集计划与 prompt-monitoring、
/// 积分用量与流水说明、按平台选择的采集预览与自定义计划。与 <see cref="PlatformCycleSqlTests"/> 同库同夹具。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformReadSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");

    private static async Task<(string Code, int Status)> CodeAsync(Func<Task> call)
        => await Assert.ThrowsAsync<CollectorStoreException>(call) is var exception ? (exception.Code, exception.StatusCode) : default;

    // A run of the platform plan holds checks of both channels; before the change its provider had no branch: no count and a 400 for the engine filter.
    [AppChannelMySqlFact]
    public Task ARunOfThePlatformPlanIsReadByPlatform() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (site, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 2, "doubao", "qwen");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        var (runs, _) = Controllers(rig);
        var summary = (await RunAsync(runs, run))!;
        Assert.Equal(("queued", 4, 0, 0, null), (summary.Status, summary.TotalChecks, summary.CancelledChecks, summary.CollectionCompletedChecks, summary.ErrorCode));
        Assert.Equal(["doubao", "qwen"], summary.PlatformKeys);
        async Task<CursorPage<CloroVisibilityCheckView>> ChecksAsync(string? engine = null, string? status = null)
            => Assert.IsType<CursorPage<CloroVisibilityCheckView>>(Assert.IsType<OkObjectResult>(await runs.Checks(run, null, status: status, engine: engine)).Value);
        Assert.Equal(["app_collector", "app_collector", "web_collector", "web_collector"], (await ChecksAsync()).Items.Select(check => check.Provider).Order(StringComparer.Ordinal));
        Assert.All((await ChecksAsync("qwen")).Items, check => Assert.Equal("qwen", check.PlatformKey));

        // One answer with ten of twelve sources read, the rest not collected on either channel: both are counted, with a neutral reason.
        await ExecAsync(cs, """
            UPDATE visibility_checks c JOIN collector_tasks t ON t.check_id = c.id
              SET c.status = 'succeeded', c.answer = '回答', c.answer_present = TRUE, c.captured_at = UTC_TIMESTAMP(6), t.status = 'succeeded',
                  c.result_metadata = JSON_OBJECT('app', JSON_OBJECT('citationsStatus', 'read', 'citationsTotal', 12, 'citationsWithUrl', 10))
              WHERE c.run_id = UUID_TO_BIN(@run) AND c.engine = 'doubao' AND t.fair_rank = 1;
            UPDATE collector_tasks SET deadline_at = '2000-01-04' WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));
        Assert.Equal(3, await rig.App.ExpireOverdueTasksAsync());
        summary = (await RunAsync(runs, run))!;
        Assert.Equal(("partial_failed", 1, 0, 3, 4), (summary.Status, summary.SucceededChecks, summary.FailedChecks, summary.CancelledChecks, summary.CollectionCompletedChecks));
        Assert.Equal(3, Assert.Single((await ListAsync(runs, site)).Items).CancelledChecks);
        Assert.All((await ChecksAsync(status: "cancelled")).Items, check => Assert.Equal((PublicReasonCodes.Capacity, "本周期内没有排到采集。"), (check.ErrorCode, check.ErrorMessage)));
        var json = JsonSerializer.Serialize(await ChecksAsync(), Web) + JsonSerializer.Serialize(summary, Web);
        foreach (var word in new[] { "app_collector", "web_collector", "domestic_platform", "APP_", "\"provider\"", "\"captureMode\"", "\"evidenceClass\"", "\"device\"" })
            Assert.DoesNotContain(word, json, StringComparison.Ordinal);
        Assert.Equal(new CitationSummaryView(12, 10, CitationSummaryStatus.Read), Assert.Single((await ChecksAsync(status: "succeeded")).Items).CitationSummary);

        // Another tenant sees nothing of it.
        Assert.Null(await RunAsync(Controllers(rig, tenant: await seedTenant()).Runs, run));
    });

    [AppChannelMySqlFact]
    public Task TheBrandHasOneSchedule() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        // Domestic platforms only: their plan is the brand's plan. (GET used to say 「未开始」: it only knew the main plan.)
        var (domestic, plan, prompts) = await BrandAsync(rig, MonitoringFrequency.Daily, 2, "doubao", "ernie");
        await ExecAsync(cs, "UPDATE site_targets SET monitoring_enabled_at = '1999-01-01' WHERE site_id = UUID_TO_BIN(@site);", ("@site", domestic.ToString()));
        var view = await rig.Service.GetAsync(rig.Tenant, domestic);
        await ParkAsync(rig, domestic);
        Assert.Equal((plan, "每日监控", "daily", "12:01", true), (view.Schedule!.Id, view.Schedule.Name, view.Schedule.Cadence, view.Schedule.LocalTime, view.Schedule.Enabled));
        Assert.Equal(["doubao", "ernie"], view.Schedule.Selection.PlatformKeys);
        Assert.Equal(prompts.Order(), view.PromptIds.Order());
        // Two prompts on two platforms in the next round; a platform nobody can collect costs nothing.
        Assert.Equal((2, 2, 4L, 40m, "ready"), (view.Billing!.ActivePromptCount, view.Billing.TargetCount, view.Billing.CheckCount, view.Billing.EstimatedCredits, view.Billing.Status));
        await StopAccountAsync(cs, "web", "ernie", "login_required");
        Assert.Equal((1, 2L), (await rig.Service.ReadAsync(rig.Tenant, domestic)).Billing is { } less ? (less.TargetCount, less.CheckCount) : default);
        // The run of the domestic plan is the progress of the brand; its reservation is what the billing settles.
        var run = (await InstantAsync(rig, domestic, plan))!.RunId!.Value;
        view = await rig.Service.ReadAsync(rig.Tenant, domestic);
        Assert.Equal((run, 2, 20m), (view.Run!.RunId, view.Run.TotalChecks, view.Billing!.HeldCredits));
        Assert.Equal(["doubao"], view.Run.PlatformKeys);
        // A round skipped for credits is told without naming what was judged.
        await ExecAsync(cs, """
            UPDATE visibility_runs SET created_at = '2001-01-01' WHERE id = UUID_TO_BIN(@run);
            INSERT INTO schedule_slots (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
              SELECT UUID_TO_BIN(UUID()), id, '20010102T1201', selection_snapshot, NULL, 0, UTC_TIMESTAMP(6), 'skipped', 'CREDIT_INSUFFICIENT', 'App 本轮预计需要 20 积分' FROM collection_schedules WHERE id = UUID_TO_BIN(@plan);
            """, ("@run", run.ToString()), ("@plan", plan.ToString()));
        var short_ = (await rig.Service.ReadAsync(rig.Tenant, domestic)).Billing!;
        Assert.Equal("insufficient", short_.Status);
        Assert.StartsWith("最近一轮因可用积分不足已整轮跳过", short_.Reason, StringComparison.Ordinal);

        // Both kinds: one plan under the main plan's identity, with the prompts and platforms of both.
        var site = await SeedBrandAsync(cs, rig.Tenant, "国内国外", follows: false, locale: "zh-CN", created: "2026-06-22");
        await rig.PutAsync(site, ChatGpt);
        await SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        var ok = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var started = await rig.Service.EnsureAsync(rig.Tenant, site);
        await ParkAsync(rig, site);
        Assert.Equal(await PlanAsync(rig, site, PromptMonitoringIdentity.ScheduleName), started.Schedule!.Id);
        Assert.Equal(["doubao", "chatgpt"], started.Schedule.Selection.PlatformKeys);
        Assert.Equal([ok], started.PromptIds);
        // The list has the same one, and none of the internal or retired plans.
        await ExecAsync(cs, """
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, local_time, time_zone, selection_snapshot, enabled, missed_slots, created_at, updated_at)
            SELECT UUID_TO_BIN(UUID()), tenant_id, site_id, n.name, 'daily', local_time, time_zone, selection_snapshot, FALSE, 0, '1999-01-01', '1999-01-01'
            FROM collection_schedules s JOIN (SELECT @app AS name UNION ALL SELECT @web UNION ALL SELECT @night UNION ALL SELECT @evening) n WHERE s.id = UUID_TO_BIN(@main);
            """, ("@main", started.Schedule.Id.ToString()), ("@app", PromptMonitoringIdentity.AppScheduleName), ("@web", PromptMonitoringIdentity.WebScheduleName),
            ("@night", PromptMonitoringIdentity.NightScheduleName), ("@evening", PromptMonitoringIdentity.AppEveningScheduleName));
        var listed = await rig.Schedules.ListPlatformSchedulesAsync(rig.Tenant, site, null, 1);
        Assert.Null(listed.NextCursor);
        Assert.Equal((started.Schedule.Id, "每日监控"), (Assert.Single(listed.Items).Id, listed.Items[0].Name));
        Assert.Equal(started.Schedule.Selection.PlatformKeys, listed.Items[0].Selection.PlatformKeys);
        Assert.DoesNotContain("jogeoai:", JsonSerializer.Serialize(listed, Web), StringComparison.Ordinal);
        Assert.Equal([plan], (await rig.Schedules.ListPlatformSchedulesAsync(rig.Tenant, domestic, null, 50)).Items.Select(item => item.Id));

        // Selections by platform: the enabled foreign rows; a domestic platform is refused, an unknown or disabled one as well.
        var expanded = await rig.Schedules.ExpandSelectionAsync(rig.Tenant, site, new([ok], [" ChatGPT "], 2));
        Assert.Equal(("cloro", "chatgpt", 2), (Assert.Single(expanded.Targets).Provider, expanded.Targets[0].Engine, expanded.SampleCount));
        Assert.Equal(("PLATFORM_MANUAL_RUN_UNSUPPORTED", 400), await CodeAsync(() => rig.Schedules.ExpandSelectionAsync(rig.Tenant, site, new([ok], ["chatgpt", "doubao"]))));
        Assert.Equal(("TARGET_NOT_ALLOWED", 400), await CodeAsync(() => rig.Schedules.ExpandSelectionAsync(rig.Tenant, site, new([ok], ["app"]))));
        Assert.Equal(("TARGET_NOT_ENABLED", 404), await CodeAsync(() => rig.Schedules.ExpandSelectionAsync(rig.Tenant, site, new([ok], ["gemini"]))));
        var custom = await rig.Schedules.CreateAsync(new(rig.Tenant, site, "每周对比", "weekly", 1, "09:00", "Asia/Shanghai", expanded));
        Assert.Equal(("每周对比", 1), (await rig.Schedules.DescribeAsync(rig.Tenant, custom)) is var described ? (described.Name, described.Selection.PlatformKeys.Count) : default);
        var preview = await rig.Store.CreatePreviewAsync(rig.Tenant, site, new CollectionSelection([ok], null, null, PlatformKeys: ["chatgpt"]));
        Assert.Equal(["chatgpt"], preview.PlatformKeys);
        Assert.DoesNotContain("cloro", JsonSerializer.Serialize(preview, Web), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(("PLATFORM_MANUAL_RUN_UNSUPPORTED", 400), await CodeAsync(() => rig.Store.CreatePreviewAsync(rig.Tenant, site, new CollectionSelection([ok], null, null, PlatformKeys: ["doubao"]))));
    });

    // PRD 4.3: the same platform collected in three ways is one figure, and every entry of monitoring reads the same.
    [AppChannelMySqlFact]
    public Task CreditsAreShownByPlatform() => ConvertedAsync(async (cs, seedTenant) =>
    {
        var rig = Build(cs, await seedTenant());
        var (_, plan, _) = await BrandAsync(rig, MonitoringFrequency.Daily, 3, "doubao");
        var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
        await ExecAsync(cs, """
            UPDATE visibility_checks c JOIN collector_tasks t ON t.check_id = c.id SET c.provider = ELT(t.fair_rank, 'app_collector', 'web_collector', 'doubao_api') WHERE c.run_id = UUID_TO_BIN(@run);
            UPDATE monitoring_credit_items SET status = 'captured', captured_at = UTC_TIMESTAMP(6) WHERE run_id = UUID_TO_BIN(@run);
            INSERT INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, monitoring_reservation_id, monitoring_check_id, external_reference, reason, created_at)
              SELECT UUID_TO_BIN(UUID()), i.tenant_id, 'capture', 0, 970, i.reservation_id, i.check_id, CONCAT('monitoring:capture:', BIN_TO_UUID(i.check_id)), 'App 采集已提交', UTC_TIMESTAMP(6)
              FROM monitoring_credit_items i WHERE i.run_id = UUID_TO_BIN(@run);
            """, ("@run", run.ToString()));
        var credits = new CreditStore(rig.Database, TestAudit.Writer);
        var usage = await credits.UsageAsync(rig.Tenant, null, new CreditUsageRequest(TimeZone: "UTC"));
        Assert.Equal([new CreditUsageItem(CreditUsageType.PromptMonitoring, 30m, 3, "doubao")], usage.Totals);
        Assert.Equal("doubao", usage.Latest!.PlatformKey);
        var reasons = (await credits.ListLedgerAsync(rig.Tenant, null, null, 100)).Items.Where(entry => entry.ExternalReference.StartsWith("monitoring:", StringComparison.Ordinal))
            .Select(entry => entry.Reason).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(new[] { "AI 回答采集", "AI 回答采集预留" }.Order(StringComparer.Ordinal), reasons);
        // The stored rows are history and stay as they are.
        Assert.Equal("3", await RowAsync(cs, "SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND reason = 'App 采集已提交';", ("@tenant", rig.Tenant.ToString())));
    });
}
