using Jogeoai.Domain;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>独立检查补充：清单不能漏报「现在其实没有采集、转换后开始扣积分」的情况，确认之后新出现的停采要重新确认。</summary>
public sealed partial class PlatformConversionSqlTests
{
    [AppChannelMySqlFact]
    public Task AnOpenChannelWithoutAPlanOfItsOwnIsNotCollectedToday() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: true, app: true, web: true);
        var tenant = await seedTenant();
        async Task<Guid> Brand(string name, string plan)
        {
            var site = await BrandAsync(cs, tenant, name);
            await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
            await PlanAsync(cs, tenant, site, plan);
            return site;
        }
        // Monitored through the App plan alone: only the main plan asks the official API, and only the customer's next start would create it.
        var app = await Brand("只有 App 计划", AppPlan);
        await TargetAsync(cs, tenant, app, "app", "doubao", frequency: "weekly");
        await TargetAsync(cs, tenant, app, "api", "doubao", frequency: "daily");
        await TargetAsync(cs, tenant, app, "api", "deepseek");
        // The web plan is made at the next reconcile of the App plan, so a web row does count.
        await TargetAsync(cs, tenant, app, "web", "kimi");
        // Monitored through the web plan alone: neither App nor the official API is asked.
        var web = await Brand("只有网页计划", WebPlan);
        await TargetAsync(cs, tenant, web, "web", "ernie");
        await TargetAsync(cs, tenant, web, "app", "doubao");
        // With a main plan every channel is collected.
        var main = await Brand("主计划", Main);
        foreach (var channel in new[] { "app", "web", "api" }) await TargetAsync(cs, tenant, main, channel, "doubao");
        // An App or web row without an anchor is never due (MonitoringFrequencyRules.IsDue); the conversion gives it one.
        await TargetAsync(cs, tenant, main, "app", "deepseek", anchor: null);
        await TargetAsync(cs, tenant, main, "api", "qwen", anchor: null);

        Assert.Equal("频率提高", (await ItemAsync(cs, app, "doubao"))["类别"]);
        var deepseek = await ItemAsync(cs, app, "deepseek");
        Assert.Equal(("恢复采集", "0", "1", "0.0", "70.0"), (deepseek["类别"], deepseek["转换前提问数"], deepseek["转换后提问数"], deepseek["转换前每周积分"], deepseek["转换后每周积分"]));
        Assert.Contains("现有计划不采集", deepseek["转换前"], StringComparison.Ordinal);
        Assert.Equal("", (await ItemAsync(cs, app, "kimi"))["类别"]);
        Assert.Equal(("", "恢复采集"), ((await ItemAsync(cs, web, "ernie"))["类别"], (await ItemAsync(cs, web, "doubao"))["类别"]));
        Assert.Equal(("", "恢复采集", ""), ((await ItemAsync(cs, main, "doubao"))["类别"], (await ItemAsync(cs, main, "deepseek"))["类别"], (await ItemAsync(cs, main, "qwen"))["类别"]));
        Assert.Contains("4 items", await RefusedAsync(cs), StringComparison.Ordinal);
        await ConfirmAllAsync(cs);
        await RunFileAsync(cs, Migration);
        Assert.Equal(["deepseek:1:daily:2026-06-20", "doubao:1:daily:2026-06-20", "kimi:1:daily:2026-06-20"], await PlatformsAsync(cs, app));
    });

    [AppChannelMySqlFact]
    public Task ATeamAppCellBehindADisabledEntryDoesNotVouchForTheAddedWebCell() => PreparedAsync(async (cs, seedTenant) =>
    {
        // ERNIE today: the App entry was disabled after the default was saved, 091 added the web cell. New brands get neither.
        var team = await seedTenant();
        await CellAsync(cs, team, "app_collector", "ernie", "weekly");
        await CellAsync(cs, team, "web_collector", "ernie", "daily");
        await CellAsync(cs, team, "app_collector", "doubao", "weekly");
        await CellAsync(cs, team, "web_collector", "doubao", "daily");
        var ernie = await ItemAsync(cs, team, "ernie");
        Assert.Equal(("恢复采集", "未确认"), (ernie["类别"], ernie["确认情况"]));
        Assert.Contains("入口已停用", ernie["转换前"], StringComparison.Ordinal);
        Assert.Equal(("", "启用，1周1次"), ((await ItemAsync(cs, team, "doubao"))["类别"], (await ItemAsync(cs, team, "doubao"))["转换后"]));
        Assert.Contains("1 items", await RefusedAsync(cs), StringComparison.Ordinal);
        await ConfirmAsync(cs, ernie, "keep_disabled");
        // The entry decides, so opening it again changes what was confirmed.
        await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = TRUE WHERE platform_code = 'ernie' AND channel = 'consumer_app';");
        Assert.Equal("", (await ItemAsync(cs, team, "ernie"))["类别"]);
        await ExecAsync(cs, "UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'ernie' AND channel = 'consumer_app';");
        await RunFileAsync(cs, Migration);
        Assert.Equal(["doubao|weekly"], await LinesAsync(cs, "SELECT CONCAT_WS('|', engine, frequency) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", team.ToString())));
    });

    [AppChannelMySqlFact]
    public Task AStopThatAppearsAfterTheConfirmationHasToBeConfirmedToo() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        await TargetAsync(cs, tenant, site, "app", "doubao", frequency: "weekly");
        await TargetAsync(cs, tenant, site, "web", "doubao", frequency: "daily");
        await ScopeAsync(cs, tenant, site, await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1), [Key("app", "doubao")]);
        var raised = await ItemAsync(cs, site, "doubao");
        Assert.Equal("频率提高", raised["类别"]);
        await ConfirmAsync(cs, raised, "enable");

        // Only the App account works: the converted platform would be collected by another channel than the one enabled ... and with none left it stops.
        await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = 'login_required' WHERE platform_code = 'doubao';");
        var stopped = await ItemAsync(cs, site, "doubao");
        Assert.Equal(("频率提高、停采", "新增停采，需重新确认"), (stopped["类别"], stopped["确认情况"]));
        Assert.Contains("1 items", await RefusedAsync(cs), StringComparison.Ordinal);
        await ConfirmAsync(cs, stopped, "enable");
        // The other way round nothing new is lost.
        await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'active', stopped_at = NULL, stop_reason = NULL;");
        Assert.Equal("已确认：enable", (await ItemAsync(cs, site, "doubao"))["确认情况"]);
        await RunFileAsync(cs, Migration);
        Assert.Equal(["doubao:1:daily:2026-06-20"], await PlatformsAsync(cs, site));
    });

    [AppChannelMySqlFact]
    public Task AChannelWithoutAWorkingAccountIsPointedOutWhenTheOtherOneTakesOver() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await TargetAsync(cs, tenant, site, "app", "doubao");
        await TargetAsync(cs, tenant, site, "app", "deepseek");
        await TargetAsync(cs, tenant, site, "web", "deepseek");
        const string Note = "现在启用的渠道没有可用账号或已暂停";
        Assert.DoesNotContain(Note, (await ItemAsync(cs, site, "doubao"))["说明"], StringComparison.Ordinal);
        await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code IN ('doubao', 'deepseek');");
        var doubao = await ItemAsync(cs, site, "doubao");
        Assert.Equal(("", "启用，1天1次，由网页端采集"), (doubao["类别"], doubao["转换后"]));
        Assert.Contains(Note, doubao["说明"], StringComparison.Ordinal);
        Assert.DoesNotContain(Note, (await ItemAsync(cs, site, "deepseek"))["说明"], StringComparison.Ordinal);
    });

    [AppChannelMySqlFact]
    public Task TheListRecognisesTheSameScopeKeysAsTheMigration() => PreparedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        await TargetAsync(cs, tenant, site, "app", "doubao");
        string Spelled(string channel, string mode) => CollectionIdentity.TargetKey(Provider(channel, "doubao"), "doubao", channel == "app" ? "app" : "consumer_web", "CN", "zh-CN", mode);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await ScopeAsync(cs, tenant, site, prompt, [Spelled("app", "deep"), Spelled("web", "fast")]);
        var item = Assert.Single(await PreviewAsync(cs));
        Assert.Equal(("范围扩大", "0", "1"), (item["类别"], item["转换前提问数"], item["转换后提问数"]));
        await ConfirmAsync(cs, item, "enable");
        await RunFileAsync(cs, Migration);
        Assert.Equal(Keys(Key("platform", "doubao")), await ScopeOfAsync(cs, prompt));
    });

    private sealed record Row(string Channel, bool Enabled, int Rank, bool Anchored);
    private sealed record Asked(bool Eligible, bool Excluded, bool Custom, HashSet<(string Channel, string Engine)> Scope);

    // Random configurations against the rules of PRD D7 and section 7 written out once more in C#: the list, its numbers and the rows 094 writes.
    [AppChannelMySqlFact]
    public async Task RandomConfigurationsMatchTheRulesWrittenOutAgain()
    {
        foreach (var (api, app, web) in new[] { (false, true, false), (false, true, true), (true, true, true), (true, false, false), (false, false, true) })
            await RandomConfigurationsAsync(api, app, web);
    }

    private static Task RandomConfigurationsAsync(bool api, bool app, bool web) => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api, app, web);
        bool Open(string channel) => channel switch { "api" => api, "app" => app, _ => web };
        var random = new Random(20261223 + (api ? 1 : 0) + (app ? 2 : 0) + (web ? 4 : 0));
        string[] frequencies = ["daily", "every_three_days", "weekly"];
        var tenant = await seedTenant();
        var expected = new Dictionary<(Guid Site, string Engine), (string Category, bool Enabled, int Rank, int Before, int After)>();
        for (var b = 0; b < 14; b++)
        {
            var site = await BrandAsync(cs, tenant, $"品牌 {b}");
            var lead = new[] { null, Main, Main, AppPlan, WebPlan }[random.Next(5)];
            if (lead is not null) await PlanAsync(cs, tenant, site, lead, enabled: random.Next(4) > 0);
            var rows = new Dictionary<string, List<Row>>();
            foreach (var engine in DomesticPlatformDefinition.Engines)
                foreach (var channel in new[] { "app", "web", "api" }.Where(channel => (channel != "api" || engine != "ernie") && random.Next(3) > 0))
                {
                    var row = new Row(channel, random.Next(3) > 0, random.Next(3), random.Next(8) > 0);
                    if (!rows.TryGetValue(engine, out var list)) rows[engine] = list = [];
                    list.Add(row);
                    await TargetAsync(cs, tenant, site, channel, engine, row.Enabled, frequencies[row.Rank], row.Anchored ? "2026-06-20" : null);
                }
            var prompts = new List<Asked>();
            for (var p = 0; p < 4; p++)
            {
                var asked = new Asked(random.Next(5) > 0, random.Next(5) == 0, random.Next(2) == 0, []);
                var id = await SeedPromptAsync(cs, site, asked.Eligible ? $"第 {p} 条，哪个记账工具好用？" : $"第 {p} 条，看 https://a.test", p + 1);
                if (asked.Custom)
                {
                    foreach (var engine in DomesticPlatformDefinition.Engines)
                        foreach (var channel in new[] { "app", "web", "api" }.Where(channel => (channel != "api" || engine != "ernie") && random.Next(4) == 0))
                            asked.Scope.Add((channel, engine));
                    await ScopeAsync(cs, tenant, site, id, [Key("cloro", "chatgpt"), .. asked.Scope.Select(scope => Key(scope.Channel, scope.Engine))]);
                }
                if (asked.Excluded)
                    await ExecAsync(cs, """
                        INSERT INTO prompt_app_exclusions (id, tenant_id, site_id, prompt_id, reason, created_by, created_at)
                        VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), '测试', UUID_TO_BIN(UUID()), UTC_TIMESTAMP(6));
                        """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@prompt", id.ToString()));
                prompts.Add(asked);
            }
            foreach (var (engine, list) in rows)
            {
                bool Collecting(Row row) => row.Enabled && Open(row.Channel) && (row.Channel == "api" || row.Anchored && !(engine == "ernie" && row.Channel == "app"))
                    && (lead is null || lead == Main || row.Channel == "web" || row.Channel == "app" && lead == AppPlan);
                var visible = list.Where(row => row.Enabled && Open(row.Channel)).ToArray();
                var hidden = list.Any(row => Open(row.Channel)) ? [] : list.Where(row => row.Enabled).ToArray();
                var ignored = visible.Length == 0 && hidden.Length == 0 && list.Any(row => row.Enabled);
                var chosen = visible.Length > 0 ? visible : hidden;
                var on = chosen.Length > 0;
                var rank = on ? chosen.Min(row => row.Rank) : -1;
                var (before, after, raised, widened) = (0, 0, false, false);
                foreach (var asked in prompts)
                {
                    var was = list.Where(row => Collecting(row) && (row.Channel == "api" || asked.Eligible) && !(row.Channel == "app" && asked.Excluded)
                        && (!asked.Custom || asked.Scope.Contains((row.Channel, engine)))).Select(row => (int?)row.Rank).Min();
                    var will = on && asked.Eligible && !asked.Excluded && (!asked.Custom || asked.Scope.Any(scope => scope.Engine == engine));
                    before += was is null ? 0 : 1;
                    after += will ? 1 : 0;
                    raised |= will && was > rank;
                    widened |= will && was is null;
                }
                // Every channel has an account; only its switch and (ERNIE's App) its entry can take it away. ERNIE has no backup.
                var usable = web || app && engine != "ernie";
                var collected = list.Any(Collecting);
                var category = string.Join('、', new[]
                {
                    on && !collected ? "恢复采集" : null, raised ? "频率提高" : null, on && collected && widened ? "范围扩大" : null,
                    ignored || on && collected && (!usable || before > 0 && after == 0) ? "停采" : null,
                }.Where(name => name is not null));
                expected[(site, engine)] = (category, on, rank, before, after);
            }
        }

        var listed = (await PreviewAsync(cs)).Where(item => item["对象"] == "品牌").ToDictionary(item => (Guid.Parse(item["对象标识"]), item["平台代码"]));
        Assert.Equal(expected.Count, listed.Count);
        foreach (var (key, value) in expected)
            Assert.Equal((key, value.Category, value.Before, value.After),
                (key, listed[key]["类别"], int.Parse(listed[key]["转换前提问数"], System.Globalization.CultureInfo.InvariantCulture), int.Parse(listed[key]["转换后提问数"], System.Globalization.CultureInfo.InvariantCulture)));
        // More credits than today without a question would be a hole in the list.
        Assert.All(listed.Values.Where(item => !item.NeedsConfirmation), item => Assert.True(
            decimal.Parse(item["转换后每周积分"], System.Globalization.CultureInfo.InvariantCulture) <= decimal.Parse(item["转换前每周积分"], System.Globalization.CultureInfo.InvariantCulture), $"{item["品牌或计划"]} {item["平台"]}"));
        await ConfirmAllAsync(cs);
        await RunFileAsync(cs, Migration);
        Assert.Equal(expected.Where(entry => entry.Value.Enabled).Select(entry => $"{entry.Key.Site}|{entry.Key.Engine}|{frequencies[entry.Value.Rank]}").Order(StringComparer.Ordinal),
            (await LinesAsync(cs, "SELECT CONCAT_WS('|', BIN_TO_UUID(site_id), engine, frequency) FROM site_targets WHERE provider = 'domestic_platform' AND enabled AND frequency_anchor IS NOT NULL;")).Order(StringComparer.Ordinal));
        Assert.Equal("0", await RowAsync(cs, """
            SELECT COUNT(*) FROM prompts p WHERE p.target_scope = 'custom' AND NOT EXISTS (SELECT 1 FROM prompt_target_scopes x WHERE x.prompt_id = p.id);
            """));
    });
}
