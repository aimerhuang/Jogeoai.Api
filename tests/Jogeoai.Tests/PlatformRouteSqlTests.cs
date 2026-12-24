using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;
using static Jogeoai.Tests.PlatformCycleSqlTests;
using static Jogeoai.Tests.PlatformTransferSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 主备设置的后台读写（12-23-domestic-channel-unify-api design §10，AC7 / AC11）：初始设置、渠道状态、校验只看改动的渠道、版本冲突与并发、审计、
/// 修改只影响下一轮；网页端的平台暂停与领取；渠道开关的影响品牌数。隔离库须已执行 001–093；用例追加的设置版本与审计记录在结束时删除。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class PlatformRouteSqlTests
{
    private static Task SettingsAsync(Func<Pool, Func<Task<Guid>>, PlatformRouteStore, AdminActor, Task> body) => RoutedAsync(async (pool, seedTenant) =>
    {
        var actor = TestAudit.Actor(Guid.NewGuid());
        try { await body(pool, seedTenant, new PlatformRouteStore(pool.Database, TestAudit.Writer), actor); }
        finally
        {
            await pool.ExecAsync("""
                DELETE FROM platform_collection_routes WHERE version > 1;
                DELETE FROM platform_collection_settings WHERE version > 1;
                DELETE FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor);
                """, ("@actor", actor.UserId.ToString()));
        }
    });

    private static PlatformRouteUpdateRequest Request(PlatformRouteView route, PlatformRouteChannel primary, PlatformRouteChannel? backup, bool? trial = null)
        => new(route.Version, primary, backup, trial ?? route.Trial);

    private static async Task<string> RefusedAsync(Func<Task> call)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(call);
        return $"{error.StatusCode} {error.Code}";
    }

    [AppChannelMySqlFact]
    public Task TheListShowsTheInitialSettingsAndTheStateOfBothChannels() => SettingsAsync(async (pool, _, store, _) =>
    {
        var (node, _) = await pool.NodeAsync("list");
        await AccountsAsync(pool, node, "doubao");
        // Offline accounts recover by themselves and count; one waiting for a login does not.
        await StopAccountAsync(pool.Cs, "app", "doubao", "device_offline");
        await pool.BindAsync(node, "AVD-qwen", "qwen");
        await StopAccountAsync(pool.Cs, "app", "qwen", "login_required");
        await WebBindAsync(pool, node, "web-qwen", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        await PauseAsync(pool.Cs, "web", "qwen");
        var list = await store.ListAsync();
        Assert.Equal((1, 6, (PlatformRouteEditor?)null), (list.Settings.Version, list.Settings.SwitchAfterHours, list.Settings.ChangedBy));
        // PRD 5.1.
        Assert.Equal(
            ["deepseek:App:Web:True", "doubao:App:Web:True", "ernie:Web::False", "kimi:Web:App:False", "qwen:Web:App:False", "tencent_yuanbao:App:Web:True", "zhipu_qingyan:App:Web:True"],
            list.Platforms.Select(item => $"{item.PlatformKey}:{item.PrimaryChannel}:{item.BackupChannel}:{item.Trial}").Order());
        Assert.Equal(AppChannelDefinition.Engines, list.Platforms.Select(item => item.PlatformKey));
        Assert.Equal("千问", list.Platforms.Single(item => item.PlatformKey == "qwen").DisplayName);
        string States(string platform) => string.Join(" ", list.Platforms.Single(item => item.PlatformKey == platform).Channels
            .Select(item => $"{item.Channel}:{item.Available}:{item.UnavailableReason}:{item.UnavailableDetail}:{item.Accounts}"));
        Assert.Equal("App:True:::1 Web:True:::1", States("doubao"));
        Assert.Equal("App:False:NoAccount::0 Web:False:Paused::1", States("qwen"));
        Assert.Equal("App:False:EntryDisabled:APP_CONTENT_UNREADABLE:0 Web:False:NoAccount::0", States("ernie"));
    });

    [AppChannelMySqlFact]
    public Task OnlyTheChangedChannelsAreCheckedAndEveryChangeIsAudited() => SettingsAsync(async (pool, _, store, actor) =>
    {
        async Task<PlatformRouteView> RouteAsync(string platform) => (await store.ListAsync()).Platforms.Single(item => item.PlatformKey == platform);
        var (doubao, ernie) = (await RouteAsync("doubao"), await RouteAsync("ernie"));
        Assert.Equal("400 ROUTE_CHANNEL_SAME", await RefusedAsync(() => store.UpdateAsync("doubao", Request(doubao, PlatformRouteChannel.Web, PlatformRouteChannel.Web), actor)));
        // The App of ernie cannot be read: it cannot become its backup, its other settings can still be changed.
        Assert.Equal("400 ROUTE_ENTRY_DISABLED", await RefusedAsync(() => store.UpdateAsync("ernie", Request(ernie, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor)));
        Assert.Equal("404 PLATFORM_NOT_FOUND", await RefusedAsync(() => store.UpdateAsync("chatgpt", Request(doubao, PlatformRouteChannel.App, null), actor)));

        // Web collection closed: it cannot be chosen anew, what is already there stays valid (a platform has no account here at all: never a reason).
        await pool.ExecAsync("UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';");
        Assert.Equal("400 ROUTE_CHANNEL_SWITCH_OFF", await RefusedAsync(() => store.UpdateAsync("doubao", Request(doubao, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor)));
        var trial = await store.UpdateAsync("doubao", Request(doubao, PlatformRouteChannel.App, PlatformRouteChannel.Web, trial: false), actor);
        Assert.Equal((2, false, actor.UserId), (trial.Version, trial.Trial, trial.ChangedBy!.UserId));
        var alone = await store.UpdateAsync("DOUBAO", Request(trial, PlatformRouteChannel.App, null), actor);
        Assert.Equal((3, (PlatformRouteChannel?)null), (alone.Version, alone.BackupChannel));
        Assert.Equal("400 ROUTE_CHANNEL_SWITCH_OFF", await RefusedAsync(() => store.UpdateAsync("doubao", Request(alone, PlatformRouteChannel.App, PlatformRouteChannel.Web), actor)));
        await pool.ExecAsync("UPDATE collection_channel_switches SET enabled = TRUE WHERE channel = 'web';");
        var swapped = await store.UpdateAsync("doubao", Request(alone, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor);
        Assert.Equal((4, PlatformRouteChannel.Web, PlatformRouteChannel.App), (swapped.Version, swapped.PrimaryChannel, swapped.BackupChannel!.Value));
        // Sent again: nothing is written. An old version is a conflict whatever it asks for.
        Assert.Equal(swapped, (await store.UpdateAsync("doubao", Request(swapped, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor)) with { Channels = swapped.Channels });
        Assert.Equal("409 PLATFORM_ROUTE_CONFLICT", await RefusedAsync(() => store.UpdateAsync("doubao", Request(alone, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor)));

        Assert.Equal("400 INVALID_SWITCH_HOURS", await RefusedAsync(() => store.UpdateSettingsAsync(new(1, 0), actor)));
        Assert.Equal("400 INVALID_SWITCH_HOURS", await RefusedAsync(() => store.UpdateSettingsAsync(new(1, 13), actor)));
        Assert.Equal((1, 6), Figures(await store.UpdateSettingsAsync(new(1, 6), actor)));
        Assert.Equal((2, 12), Figures(await store.UpdateSettingsAsync(new(1, 12), actor)));
        Assert.Equal("409 PLATFORM_ROUTE_CONFLICT", await RefusedAsync(() => store.UpdateSettingsAsync(new(1, 3), actor)));

        var audits = await RowsAsync(pool.Cs, """
            SELECT action, target_type, target_id, CAST(before_json AS CHAR), CAST(after_json AS CHAR) FROM admin_audit_events
            WHERE actor_user_id = UUID_TO_BIN(@actor) ORDER BY seq;
            """, ("@actor", actor.UserId.ToString()));
        Assert.Equal(4, audits.Count);
        Assert.All(audits, row => Assert.Equal("feature_flag", row[1]));
        Assert.Equal(["collection_route.set:doubao", "collection_route.set:doubao", "collection_route.set:doubao", "collection_route_settings.set:collection_route_settings"], audits.Select(row => $"{row[0]}:{row[2]}"));
        Assert.Equal("""{"trial":false,"version":3,"backupChannel":null,"primaryChannel":"app"}""", Compact(audits[2][3]!));
        Assert.Equal("""{"trial":false,"version":4,"backupChannel":"app","primaryChannel":"web"}""", Compact(audits[2][4]!));
        Assert.Equal(("""{"version":1,"switchAfterHours":6}""", """{"version":2,"switchAfterHours":12}"""), (Compact(audits[3][3]!), Compact(audits[3][4]!)));

        static (int, int) Figures(PlatformRouteSettingsView view) => (view.Version, view.SwitchAfterHours);
        static string Compact(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement);
    });

    // Without 093 every call of the administrators' page answers 503 (information_schema never has its tables). Valid requests: the schema is what is missing.
    [AppChannelMySqlFact]
    public async Task WithoutTheMigrationEveryCallAnswers503()
    {
        var database = new MySqlDatabase(new MySqlConnector.MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable(AppChannelMySqlFactAttribute.ConnectionVariable)!)
            { Database = "information_schema" }.ConnectionString);
        var (store, actor) = (new PlatformRouteStore(database, TestAudit.Writer), TestAudit.Actor(Guid.NewGuid()));
        foreach (var call in new Func<Task>[]
                 {
                     () => store.ListAsync(), () => store.UpdateAsync("doubao", new(1, PlatformRouteChannel.App, null, true), actor), () => store.UpdateSettingsAsync(new(1, 6), actor),
                     () => new PlatformRouteMetricsQuery(database).GetAsync(), () => new CitationCheckQuery(database).ListAsync(new("doubao")),
                 })
            Assert.Equal("503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED", await RefusedAsync(call));
    }

    // Two administrators save the same version at once: one new version, one audit row, everybody else a conflict.
    [AppChannelMySqlFact]
    public Task ConcurrentChangesLeaveOneVersionAndConflictsForTheRest() => SettingsAsync(async (pool, _, store, actor) =>
    {
        var kimi = (await store.ListAsync()).Platforms.Single(item => item.PlatformKey == "kimi");
        async Task<string> Try(Func<Task> call)
        {
            try { await call(); return "saved"; }
            catch (CollectorStoreException error) { return error.Code; }
        }
        var routes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Try(() => store.UpdateAsync("kimi", Request(kimi, PlatformRouteChannel.App, null), actor)))));
        var settings = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Try(() => store.UpdateSettingsAsync(new(1, 7 + i % 2), actor)))));
        foreach (var results in new[] { routes, settings })
        {
            Assert.Single(results, "saved");
            Assert.Equal(5, results.Count(result => result == "PLATFORM_ROUTE_CONFLICT"));
        }
        // Many at once, round after round: a waiting save must end as a conflict, never as a deadlock (a 500).
        for (var version = 2; version <= 6; version++)
        {
            var expected = version;
            var crowd = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => Try(() => i % 2 == 0
                ? store.UpdateAsync("deepseek", new(expected - 1, PlatformRouteChannel.App, expected % 2 == 0 ? null : PlatformRouteChannel.Web, true), actor)
                : store.UpdateSettingsAsync(new(expected, 1 + expected), actor)))));
            Assert.Equal((2, 22), (crowd.Count(result => result == "saved"), crowd.Count(result => result == "PLATFORM_ROUTE_CONFLICT")));
        }
        Assert.Equal("2|7|12", await pool.RowAsync("""
            SELECT (SELECT MAX(version) FROM platform_collection_routes WHERE platform_code = 'kimi'), (SELECT MAX(version) FROM platform_collection_settings),
                   (SELECT COUNT(*) FROM admin_audit_events WHERE actor_user_id = UUID_TO_BIN(@actor));
            """, ("@actor", actor.UserId.ToString())));
    });

    // AC7: a change is for the next round. A slot whose nominal time is before the change still uses the old setting; the task keeps what it was created with.
    [AppChannelMySqlFact]
    public Task AChangeTakesEffectForSlotsAfterItOnly() => SettingsAsync(async (pool, seedTenant, store, actor) =>
    {
        var tenant = await seedTenant();
        var (node, _) = await pool.NodeAsync("next");
        await AccountsAsync(pool, node, "doubao");
        var doubao = (await store.ListAsync()).Platforms.Single(item => item.PlatformKey == "doubao");
        await store.UpdateAsync("doubao", Request(doubao, PlatformRouteChannel.Web, PlatformRouteChannel.App), actor);
        await using var c = pool.Database.CreateConnection();
        await c.OpenAsync();
        async Task<string> At(DateTimeOffset at)
        {
            var decision = (await PlatformRouteResolver.ResolveAsync(c, null, at, appOpen: true, default)).Platforms["doubao"];
            return $"{decision.Route.Version}:{decision.Channel}:{decision.Role}";
        }
        Assert.Equal("1:App:Primary", await At(DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal("2:Web:Primary", await At(DateTimeOffset.UtcNow.AddMinutes(1)));
        var (rig, _, _, run) = await PlatformTransferSqlTests.RunAsync(pool, tenant, 1, "doubao");
        // The round of 2000 predates the change: its tasks are on the App, whatever is set now.
        Assert.Equal("doubao:app:primary:web:-", await RoutesAsync(rig, run));
    });

    // AC11: the web channel of a platform is paused on its own: no lease until it is resumed, the App goes on, a new task uses the App.
    [AppChannelMySqlFact]
    public Task PausingTheWebChannelStopsItsLeasesAndNewTasksUseTheBackup() => SettingsAsync(async (pool, seedTenant, store, actor) =>
    {
        var tenant = await seedTenant();
        var ops = AppDailyReportSqlTests.BuildOps(pool, tenant);
        var (node, _) = await pool.NodeAsync("pause");
        var (_, web) = await AccountsAsync(pool, node, "qwen");
        await PlatformTransferSqlTests.RunAsync(pool, tenant, 2, "qwen");
        var paused = AppDailyReportSqlTests.Ok(await ops.Controller.PausePlatform("QWEN", default, "web"));
        Assert.Equal((true, PlatformRouteChannel.Web, true, "operator_paused"), (paused.Changed, paused.Platform.Channel, paused.Platform.Paused, paused.Platform.PauseReason));
        Assert.False(AppDailyReportSqlTests.Ok(await ops.Controller.PausePlatform("qwen", default, "web")).Changed);
        Assert.False(AppDailyReportSqlTests.Ok(await ops.Controller.ListPlatforms(default)).Single(item => item.PlatformCode == "qwen").Paused);
        var refused = await ops.Pool.LeaseAsync(new AppLeaseCommand(node, web, 60));
        Assert.Equal((null, AppLeaseEmptyReason.PlatformPaused), (refused.Task, refused.Reason));
        // What is created now goes to the App.
        var (_, _, _, next) = await PlatformTransferSqlTests.RunAsync(pool, tenant, 1, "qwen");
        Assert.Equal("consumer_app|backup|primary_unavailable", await pool.RowAsync("SELECT DISTINCT channel, route_role, route_reason FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run);", ("@run", next.ToString())));
        // The capacity view and the alerts say so.
        var row = AppDailyReportSqlTests.Ok(await ops.Controller.Capacity(default)).Single(item => item is { PlatformKey: "qwen", Channel: PlatformRouteChannel.Web });
        Assert.Equal((true, "operator_paused", false, 2L, 0L), (row.Paused, row.PauseReason, row.Capacity.Available, row.Queue.Waiting, row.Capacity.WeeklyDemand));
        var alert = Assert.Single((await ops.Alerts.GetAlertsAsync()).Platforms);
        Assert.Equal(("qwen", PlatformRouteChannel.Web, true, false), (alert.PlatformCode, alert.Channel, alert.Paused, alert.Unavailable));

        // A task that reaches its deadline while the platform is paused was not collected because of that, not for want of capacity.
        var overdue = await pool.RowAsync("""
            SELECT BIN_TO_UUID(id) FROM collector_tasks WHERE tenant_id = UUID_TO_BIN(@tenant) AND channel = 'consumer_web' ORDER BY fair_rank DESC LIMIT 1;
            """, ("@tenant", tenant.ToString()));
        async Task<string> ExpireAsync()
        {
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", overdue));
            Assert.Equal(1, await PlatformTransferSqlTests.Sweeper(pool, tenant).ExpireOverdueTasksAsync());
            return await pool.RowAsync("""
                SELECT CONCAT_WS('|', t.last_block_reason, c.status, c.error_code, c.error_message, i.status) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
                JOIN monitoring_credit_items i ON i.check_id = c.id WHERE t.id = UUID_TO_BIN(@id);
                """, ("@id", overdue));
        }
        Assert.Equal("platform_paused|cancelled|APP_NOT_COLLECTED_PLATFORM|未采集：本周期内该平台已暂停采集。|released", await ExpireAsync());
        Assert.Equal("该平台暂不可用，未采集。", PublicReasonCodes.Check("cancelled", "APP_NOT_COLLECTED_PLATFORM").Message);

        var resumed = AppDailyReportSqlTests.Ok(await ops.Controller.ResumePlatform("qwen", default, "web"));
        Assert.Equal((true, false), (resumed.Changed, resumed.Platform.Paused));
        Assert.False(AppDailyReportSqlTests.Ok(await ops.Controller.ResumePlatform("qwen", default, "web")).Changed);
        Assert.NotNull((await ops.Pool.LeaseAsync(new AppLeaseCommand(node, web, 60))).Task);
        Assert.Equal("""platform_paused:{"reason": "operator_paused", "channel": "web"},platform_resumed:{"channel": "web"}""", await pool.RowAsync("""
            SELECT GROUP_CONCAT(CONCAT(event_kind, ':', CAST(detail AS CHAR)) ORDER BY occurred_at) FROM collector_app_events WHERE platform_code = 'qwen' AND event_kind LIKE 'platform\_%';
            """));
        Assert.Empty((await ops.Alerts.GetAlertsAsync()).Platforms);
    });

    // design §10: the brands a closed switch reaches are those with an enabled platform that has the channel as its main or backup channel.
    [AppChannelMySqlFact]
    public Task TheSwitchesCountTheBrandsWhosePlatformsUseTheChannel() => SettingsAsync(async (pool, seedTenant, store, actor) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var channels = new CollectionChannelStore(pool.Database, TestAudit.Writer);
        async Task<(int Api, int App, int Web)> CountsAsync()
        {
            var items = (await channels.ListAsync()).Items.ToDictionary(item => item.Channel, item => item.AffectedBrands);
            return (items[CollectionChannelSwitch.Api], items[CollectionChannelSwitch.App], items[CollectionChannelSwitch.Web]);
        }
        var before = await CountsAsync();
        async Task BrandAsync(string engine) => await SeedTargetsAsync(rig, await SeedBrandAsync(pool.Cs, rig.Tenant, engine, follows: false, locale: "zh-CN", created: "2026-06-20"),
            MonitoringFrequency.Daily, "2000-01-03", engine);
        await BrandAsync("ernie");
        await BrandAsync("doubao");
        Assert.Equal((before.Api, before.App + 1, before.Web + 2), await CountsAsync());
        // No backup any more: closing the web channel no longer reaches the doubao brand.
        var doubao = (await store.ListAsync()).Platforms.Single(item => item.PlatformKey == "doubao");
        await store.UpdateAsync("doubao", Request(doubao, PlatformRouteChannel.App, null), actor);
        Assert.Equal((before.Api, before.App + 1, before.Web + 1), await CountsAsync());
    });
}
